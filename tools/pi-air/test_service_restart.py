"""Run the installed Pi against disposable listeners that refuse admission during restart."""
from contextlib import ExitStack
import hashlib
from itertools import product
from pathlib import Path
from queue import Empty, Queue
import socket
import subprocess
import sys
import tempfile
import threading
import time
import unittest

from install import extension_source
from test_turn_selection import FakeRouter, MODELS, RouterHandler, ROOT, pi_session


DRAIN = b'{"error":{"code":"service_draining","message":"AIR is draining for a restart."}}'
CLOCK = {"PI_AIR_FIXTURE_RESTART_CLOCK": "1"}
INCOMPLETE_REFUSAL = "AIR returned an incomplete refusal. Check whether AIR accepted the request before submitting again."


class RestartHandler(RouterHandler):
    def do_GET(self):
        if self.path.startswith("/admin/catalog") and self.headers.get("Cache-Control") == "no-cache":
            self.server.catalog_checks.put(self.path)
            if not self.server.release_catalog.wait(8):
                return
        try:
            super().do_GET()
        except (BrokenPipeError, ConnectionResetError):
            pass  # Pi can abort a held catalog read.

    def reply_to_inference(self, prompt, count):
        try:
            reply = self.server.replies.get_nowait()
        except Empty:
            return False
        if reply == "lost":
            self.connection.shutdown(socket.SHUT_RDWR)
            self.close_connection = True
        elif reply in ("truncated", "held"):
            self.send_response(503)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(DRAIN) + 1))
            if reply == "held":
                self.send_header("X-Fixture-Held-Refusal", "1")
            self.end_headers()
            self.wfile.write(DRAIN[:-1] if reply == "held" else DRAIN)
            if reply == "held":
                self.wfile.flush()
                self.server.release_refusal.wait(10)
        else:
            status, mime, body, headers = reply
            self.write_response(status, mime, body, headers=headers)
        self.server.replied.put(count)
        return True


def restart_router(*replies, port=0, instance="original", tools=True):
    router = FakeRouter(port=port, handler=RestartHandler, tool_runs=tools)
    router.instance = instance
    router.replies = Queue()
    router.replied = Queue()
    router.catalog_checks = Queue()
    router.release_catalog = threading.Event()
    router.release_catalog.set()
    router.release_refusal = threading.Event()
    for reply in replies:
        router.replies.put(reply)
    return router


def rejection(body=DRAIN, status=503, mime="application/json", **headers):
    return status, mime, body, {"Retry-After": "1", **headers}


def waiting(pi):
    event = pi.wait(lambda e: is_assistant_end(e) or
                    e.get("statusKey") == "air-ticket" and "Waiting for AIR restart" in (e.get("statusText") or ""))
    if is_assistant_end(event):
        raise AssertionError(f"Pi ended before reporting the restart wait: {event['message'].get('errorMessage')}")
    return event


def assistant_end(pi):
    return pi.wait(is_assistant_end)["message"]


def settled_assistant_since(pi, start):
    ended = next((event["message"] for event in pi.seen[start:] if is_assistant_end(event)), None) or assistant_end(pi)
    if not any(event["type"] == "agent_settled" for event in pi.seen[start:]):
        pi.settled()
    return ended


def is_assistant_end(event):
    return event["type"] == "message_end" and event["message"]["role"] == "assistant"


def notification_starts_with(event, prefix):
    return event.get("method") == "notify" and isinstance(event.get("message"), str) and event["message"].startswith(prefix)


def waiting_request_id(pi):
    start = len(pi.seen)
    pi.prompt("/air-status")
    notification = next(event["message"] for event in pi.seen[start:] if notification_starts_with(event, "request-"))
    if "Waiting for AIR restart" not in notification:
        raise AssertionError(notification)
    return notification.split()[0]


class ServiceRestartTest(unittest.TestCase):
    def assert_no_agent_retry(self, pi):
        self.assertFalse(any(e["type"] == "auto_retry_start" for e in pi.seen))

    def assert_restart_status_cleared(self, pi, start):
        updates = [e.get("statusText") or "" for e in pi.seen[start:] if e.get("statusKey") == "air-ticket"]
        self.assertTrue(updates, "Pi did not update the AIR status after the restart wait ended")
        self.assertNotIn("Waiting for AIR restart", updates[-1])

    def test_repeated_drain_then_real_listener_loss_and_new_run(self):
        for enabled in (False, True):
            with self.subTest(pi_retry=enabled), ExitStack() as old, ExitStack() as sessions:
                original = old.enter_context(restart_router(rejection(), rejection()).running())
                pi = sessions.enter_context(pi_session(original, retry_enabled=enabled))
                pi.prompt("/context 8k")
                pi.prompt("/priority high")
                pi.prompt("interrupt Hy4")
                waiting(pi)
                client = waiting_request_id(pi)
                pi.prompt("/context 128k")
                pi.prompt("/priority low")
                self.assertEqual(1, original.replied.get(timeout=4))
                self.assertEqual(2, original.replied.get(timeout=4))
                self.assertTrue(original.catalog_checks.get(timeout=1).endswith("/catalog"))
                thread, stale = original.opened_runs.get(timeout=2)
                port = original.server_port
                old.close()
                with self.assertRaises(ConnectionRefusedError):
                    socket.create_connection(("127.0.0.1", port), timeout=1).close()
                # The next scheduled catalog read must run while the port is closed.
                threading.Event().wait(2.2)
                self.assertEqual(client, waiting_request_id(pi))
                successor = sessions.enter_context(restart_router(port=port, instance="successor").running())
                pi.wait(lambda e: e.get("message") == "Tool held")
                new_thread, current = successor.opened_runs.get(timeout=2)
                self.assertEqual(thread, new_thread)
                self.assertNotEqual(stale, current)
                first, repeated = original.snapshot()
                recovered, = successor.snapshot()
                for key in ("raw_body", "thread", "model", "context", "floor", "priority"):
                    self.assertEqual(first[key], repeated[key], key)
                    self.assertEqual(first[key], recovered[key], key)
                self.assertEqual([stale, stale, current], [first["tool_run"], repeated["tool_run"], recovered["tool_run"]])
                pi.prompt("/fixture-release")
                self.assertEqual("stop", assistant_end(pi)["stopReason"])
                pi.settled()
                self.assertEqual((thread, current, "settled"), successor.ended_runs.get(timeout=2))
                self.assertEqual([current, current], [post["tool_run"] for post in successor.snapshot()])
                self.assert_no_agent_retry(pi)
                statuses = [e.get("statusText") or "" for e in pi.seen if e.get("statusKey") == "air-ticket"]
                self.assertNotIn("Waiting for AIR restart", statuses[-1])

    def test_cancelled_restart_reopens_same_instance(self):
        with restart_router(rejection()).running() as router, pi_session(router, retry_enabled=False) as pi:
            pi.prompt("drain aborts on the server")
            waiting(pi)
            self.assertEqual("stop", assistant_end(pi)["stopReason"])
            pi.settled()
            first, accepted = router.snapshot()
            self.assertEqual(first["raw_body"], accepted["raw_body"])
            self.assertIsNotNone(first["tool_run"])
            self.assertEqual(first["tool_run"], accepted["tool_run"])
            self.assertEqual(1, router.opened_runs.qsize())

    def test_replacement_without_tool_run_support_still_admits(self):
        with restart_router(rejection()).running() as router, pi_session(router, retry_enabled=False) as pi:
            pi.prompt("successor without tool registration")
            waiting(pi)
            router.instance = "successor"
            router.tool_runs = False
            self.assertEqual("stop", assistant_end(pi)["stopReason"])
            pi.settled()
            original, accepted = router.snapshot()
            self.assertIsNotNone(original["tool_run"])
            self.assertIsNone(accepted["tool_run"])

    def test_accepted_stream_outlives_restart_timer(self):
        with restart_router(rejection(), tools=False).running() as router, pi_session(router, extra_env=CLOCK) as pi:
            # This fixture attaches a ticket and pauses its stream at flush.
            pi.prompt("held speed")
            waiting(pi)
            self.assertTrue(router.held_response_started.wait(5))
            try:
                pi.prompt("/fixture-fire-restart-deadline")
            finally:
                router.release_held_response.set()
            self.assertEqual("stop", assistant_end(pi)["stopReason"])
            pi.settled()
            self.assertEqual(2, len(router.snapshot()))

    def test_cancel_original_call_while_catalog_get_is_pending(self):
        for command, enabled in product(("abort", "air-cancel"), (False, True)):
            with self.subTest(cancel=command, pi_retry=enabled), restart_router(rejection()).running() as router, \
                    pi_session(router, retry_enabled=enabled) as pi:
                router.release_catalog.clear()
                pi.prompt("cancel restart wait")
                waiting(pi)
                router.catalog_checks.get(timeout=4)
                start = len(pi.seen)
                try:
                    if command == "abort":
                        pi.send("abort")
                    else:
                        pi.prompt("/air-cancel " + waiting_request_id(pi))
                    ended = next((e["message"] for e in pi.seen[start:] if is_assistant_end(e)), None) or assistant_end(pi)
                    self.assertEqual("aborted", ended["stopReason"])
                    if not any(e["type"] == "agent_settled" for e in pi.seen[start:]):
                        pi.settled()
                finally:
                    router.release_catalog.set()
                self.assertEqual(1, len(router.snapshot()))
                self.assert_no_agent_retry(pi)
                self.assert_restart_status_cleared(pi, start)

    def test_deadline_cancels_pending_catalog_read(self):
        for enabled in (False, True):
            with self.subTest(pi_retry=enabled), restart_router(rejection()).running() as router, \
                    pi_session(router, extra_env=CLOCK, retry_enabled=enabled) as pi:
                router.release_catalog.clear()
                pi.prompt("deadline during restart catalog read")
                waiting(pi)
                router.catalog_checks.get(timeout=4)
                start = len(pi.seen)
                try:
                    pi.prompt("/fixture-fire-restart-deadline")
                    ended = next((e["message"] for e in pi.seen[start:] if is_assistant_end(e)), None) or assistant_end(pi)
                    self.assertIn("five minutes", ended["errorMessage"])
                    if not any(e["type"] == "agent_settled" for e in pi.seen[start:]):
                        pi.settled()
                finally:
                    router.release_catalog.set()
                self.assertEqual(1, len(router.snapshot()))
                self.assert_no_agent_retry(pi)
                self.assert_restart_status_cleared(pi, start)

    def test_held_refusal_reports_uncertain_admission(self):
        for trigger, enabled in product(("inspection timeout", "restart deadline"), (False, True)):
            expire_restart = trigger == "restart deadline"
            replies = (rejection(), "held") if expire_restart else ("held",)
            env = {**CLOCK, "PI_AIR_FIXTURE_REFUSAL_INSPECTION": "hold" if expire_restart else "observe"}
            with self.subTest(trigger=trigger, pi_retry=enabled), restart_router(*replies, tools=False).running() as router, \
                    pi_session(router, extra_env=env, retry_enabled=enabled) as pi:
                pi.prompt("AIR sends a partial refusal and leaves the connection open")
                try:
                    pi.wait(lambda e: notification_starts_with(e, "Inspecting held refusal"))
                    start = len(pi.seen)
                    if expire_restart:
                        pi.prompt("/fixture-fire-restart-deadline")
                    ended = settled_assistant_since(pi, start)
                    self.assertEqual("error", ended["stopReason"])
                    self.assertEqual(INCOMPLETE_REFUSAL, ended.get("errorMessage"))
                    self.assertEqual(len(replies), len(router.snapshot()))
                    self.assert_no_agent_retry(pi)
                finally:
                    router.release_refusal.set()

    def test_cancel_during_refusal_inspection_does_not_replay(self):
        env = {"PI_AIR_FIXTURE_REFUSAL_INSPECTION": "hold"}
        for command, enabled in product(("abort", "air-cancel"), (False, True)):
            replies = ("held",) if command == "abort" else (rejection(), "held")
            with self.subTest(cancel=command, pi_retry=enabled), restart_router(*replies, tools=False).running() as router, \
                    pi_session(router, extra_env=env, retry_enabled=enabled) as pi:
                pi.prompt("cancel while Pi inspects a partial refusal")
                try:
                    pi.wait(lambda e: notification_starts_with(e, "Inspecting held refusal"))
                    start = len(pi.seen)
                    if command == "abort":
                        pi.send("abort")
                    else:
                        pi.prompt("/air-cancel " + waiting_request_id(pi))
                    ended = settled_assistant_since(pi, start)
                    self.assertEqual("aborted", ended["stopReason"])
                    self.assertEqual(len(replies), len(router.snapshot()))
                    self.assert_no_agent_retry(pi)
                finally:
                    router.release_refusal.set()

    def test_repeated_refusal_keeps_original_deadline(self):
        for enabled in (False, True):
            with self.subTest(pi_retry=enabled), restart_router(rejection(), rejection()).running() as router, \
                    pi_session(router, extra_env=CLOCK, retry_enabled=enabled) as pi:
                pi.prompt("repeat until the original clock expires")
                waiting(pi)
                pi.prompt("/fixture-advance-clock 295000")
                self.assertEqual(1, router.replied.get(timeout=4))
                self.assertEqual(2, router.replied.get(timeout=4))
                pi.prompt("/fixture-advance-clock 6000")
                self.assertIn("five minutes", assistant_end(pi)["errorMessage"])
                pi.settled()
                self.assertEqual(2, len(router.snapshot()))
                self.assert_no_agent_retry(pi)

    def test_deadline_wins_after_new_tool_run_registration(self):
        for enabled in (False, True):
            with self.subTest(pi_retry=enabled), restart_router(rejection()).running() as router, \
                    pi_session(router, extra_env=CLOCK, retry_enabled=enabled) as pi:
                pi.prompt("clock expires at dispatch")
                waiting(pi)
                router.opened_runs.get(timeout=2)
                router.instance = "successor"
                router.release_run_open.clear()
                try:
                    thread, capability = router.opened_runs.get(timeout=4)
                    pi.prompt("/fixture-advance-clock 301000")
                finally:
                    router.release_run_open.set()
                self.assertIn("five minutes", assistant_end(pi)["errorMessage"])
                pi.settled()
                self.assertEqual((thread, capability, "settled"), router.ended_runs.get(timeout=2))
                self.assertEqual(1, len(router.snapshot()))
                self.assert_no_agent_retry(pi)

    def test_sensitive_local_route_is_reproved_and_never_downgrades(self):
        for change in (None, "protocol", "sensitivity", "model"):
            with self.subTest(change=change), restart_router(rejection()).running() as router, pi_session(router) as pi:
                router.private_catalog = True
                router.private_protocol = "private-only-v1"
                pi.prompt("/sensitive on")
                self.assertTrue(router.private_catalog_read.wait(5))
                deadline = time.monotonic() + 5
                while MODELS[0] not in {model["id"] for model in pi.send("get_available_models")["models"]}:
                    self.assertLess(time.monotonic(), deadline, "Pi did not publish the private catalog")
                    time.sleep(0.01)
                pi.prompt("private restart wait")
                waiting(pi)
                start = len(pi.seen)
                if change == "protocol":
                    router.private_protocol = None
                elif change == "sensitivity":
                    pi.prompt("/sensitive off")
                elif change == "model":
                    router.engines_override = []
                ended = next((e["message"] for e in pi.seen[start:] if is_assistant_end(e)), None) or assistant_end(pi)
                self.assertEqual("error" if change else "stop", ended["stopReason"], ended.get("errorMessage"))
                if not any(e["type"] == "agent_settled" for e in pi.seen[start:]):
                    pi.settled()
                self.assertEqual(["/v1/chat/completions/private"] * (1 if change else 2),
                                 [post["path"] for post in router.snapshot()])
                if not change:
                    self.assertEqual(2, len(router.private_preflights))
                    self.assertIn("/admin/catalog/private", list(router.catalog_checks.queue))

    def test_denied_and_ambiguous_responses_never_grant_another_post(self):
        cases = {
            "generic": (rejection(b'{"error":{"message":"busy"}}'),),
            "other-code": (rejection(b'{"error":{"code":"ingress_unavailable"}}'),),
            "malformed": (rejection(DRAIN[:-1]),),
            "over-limit": (rejection(DRAIN + b" " * 4096),),
            "html": (rejection(DRAIN, mime="text/html"),),
            "ticket": (rejection(**{"X-Inference-Ticket": "t00000001-1234"}),),
            "accepted": (rejection(**{"X-Air-Accepted-Ticket": "t00000001-1234"}),),
            "forwarded": (rejection(**{"X-Air-Admission-Refused": "1"}),),
            "retry-after-only": (rejection(DRAIN, status=429),),
            "request-timeout": (rejection(DRAIN, status=408),),
            "unknown": (rejection(DRAIN, status=502),),
            "redirect": (rejection(DRAIN, status=307, Location="/v1/chat/completions"),),
            "truncated": ("truncated",),
            "partial-stream": (rejection(b'data: {"choices":[{"index":0,"delta":{"content":"partial"}}]}\n\n',
                                          status=200, mime="text/event-stream"),),
            "no-headers": ("lost",),
            "ambiguous-after-drain": (rejection(), "lost"),
            "truncated-after-drain": (rejection(), "truncated"),
            "generic-after-drain": (rejection(), rejection(b'{"error":{"message":"busy"}}')),
        }
        for mode, replies in cases.items():
            # Generic errors outside the restart wait remain eligible for Pi's own configured retry.
            guarded = mode in {"partial-stream", "ticket", "accepted", "no-headers", "truncated", "unknown",
                               "ambiguous-after-drain", "truncated-after-drain", "generic-after-drain", "redirect"}
            for enabled in (False, True) if guarded else (False,):
                with self.subTest(mode=mode, pi_retry=enabled), restart_router(*replies, tools=False).running() as router, \
                        pi_session(router, retry_enabled=enabled) as pi:
                    pi.prompt("no restart retry " + mode)
                    ended = assistant_end(pi)
                    if mode in {"truncated", "truncated-after-drain"}:
                        self.assertEqual("error", ended["stopReason"])
                        self.assertEqual(INCOMPLETE_REFUSAL, ended.get("errorMessage"))
                    else:
                        self.assertIn(ended["stopReason"], {"error", "stop"})
                    pi.settled()
                    self.assertEqual(len(replies), len(router.snapshot()))
                    self.assert_no_agent_retry(pi)

    def test_pi_preserves_deliberate_agent_retry_outside_restart_wait(self):
        for enabled in (False, True):
            with self.subTest(pi_retry=enabled), restart_router(rejection(b'{"error":{"message":"fixture overloaded"}}')).running() as router, \
                    pi_session(router, retry_enabled=enabled) as pi:
                pi.prompt("generic provider error outside restart")
                pi.settled()
                replies = [e["message"]["stopReason"] for e in pi.seen if is_assistant_end(e)]
                self.assertEqual(["error", "stop"] if enabled else ["error"], replies)
                self.assertEqual(2 if enabled else 1, len(router.snapshot()))
                self.assertEqual(int(enabled), sum(e["type"] == "auto_retry_start" for e in pi.seen))
                self.assertFalse(any("Waiting for AIR restart" in (e.get("statusText") or "") for e in pi.seen))

    def test_installed_entry_takes_effect_on_reload_and_child_load(self):
        with tempfile.TemporaryDirectory() as tmp:
            launcher = Path(tmp) / "launcher.py"
            launcher.write_text("from pi_air_launcher import router_provider\n")
            entry = Path(tmp) / "pi-air" / "index.mjs"
            entry.parent.mkdir()
            # Start a process with the same entry path but a distinguishable pre-update implementation.
            generated = extension_source()
            assignment = b'if (refusal?.error?.code === "service_draining") return "drain";'
            self.assertEqual(1, generated.count(assignment))
            entry.write_bytes(generated.replace(assignment, b"return;"))
            with restart_router(rejection(), rejection(), tools=False).running() as router, \
                    pi_session(router, retry_enabled=False, entry=entry) as pi:
                pi.prompt("before disposable installation")
                self.assertEqual("error", assistant_end(pi)["stopReason"])
                pi.settled()
                subprocess.run([sys.executable, str(ROOT / "install.py"), str(launcher)], check=True)
                self.assertEqual(hashlib.sha256(generated).digest(), hashlib.sha256(entry.read_bytes()).digest())
                pi.prompt("/fixture-reload")
                pi.prompt("after disposable reload")
                waiting(pi)
                self.assertEqual("stop", assistant_end(pi)["stopReason"])
                pi.settled()
                router.replies.put(rejection())
                pi.prompt("/fixture-child restart")
                started_child = lambda e: notification_starts_with(e, "Child thread restart ")
                if not any(map(started_child, pi.seen)):
                    pi.wait(started_child)
                posts = router.snapshot()
                first_child, retried_child = [post for post in posts if post["user"] == "child during restart"]
                self.assertEqual(first_child["raw_body"], retried_child["raw_body"])
                self.assertEqual(first_child["thread"], retried_child["thread"])
                self.assertNotEqual(posts[0]["thread"], retried_child["thread"])


if __name__ == "__main__":
    unittest.main()
