"""Exercise the installed sensitivity commands and policy bridge through real Pi RPC."""
from contextlib import contextmanager
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import errno
import json
import os
import socket
from pathlib import Path
from queue import Queue
import ssl
import subprocess
import tempfile
import threading
import time
import unittest
from unittest.mock import ANY
import uuid

from install import extension_source
from test_turn_selection import FakeRouter, MODELS, Pi, RouterHandler, WINDOWS, context_records, pi_session


ROOT = Path(__file__).parent.resolve()
UNKNOWN = {"sensitivity": "unknown"}
CONSERVATIVE_ON = {"sensitivity": "sensitive", "scope": "session", "revision": ANY}
SESSION_OFF = {"sensitivity": "insensitive", "scope": "session", "revision": 1}
SESSION_ON = {"sensitivity": "sensitive", "scope": "session", "revision": 2}
GROUP = "a" * 32
STORE = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"
OTHER_STORE = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"
PROOF = "R" * 43
ESCALATE = "E" * 43
LOWER = "L" * 43
INFER = "I" * 43
BOOTSTRAP = "B" * 43


def protected_write(path, content):
    staging = path.with_suffix(".new")
    with os.fdopen(os.open(staging, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600), "w") as stream:
        stream.write(content)
    staging.replace(path)


class ScopedStatus(ThreadingHTTPServer):
    def __init__(self, directory, tls=None):
        super().__init__(("127.0.0.1", 0), StatusHandler)
        self.certificate = directory / "fixture-ca.pem"
        if tls is None:
            key = directory / "fixture-tls-key.pem"
            subprocess.run(["openssl", "req", "-x509", "-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:P-256",
                            "-nodes", "-subj", "/CN=fixture", "-addext", "subjectAltName=IP:127.0.0.1", "-days", "1",
                            "-keyout", str(key), "-out", str(self.certificate)], check=True, capture_output=True)
            self.certificate.chmod(0o644)
            tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
            tls.load_cert_chain(self.certificate, key)
        self.tls = tls
        self.socket = tls.wrap_socket(self.socket, server_side=True)
        self.status = (11, False, "confirmed")
        self.store = STORE
        self.requests = Queue()
        self.catalog_reads = []
        self.catalog_denied = False
        self.catalog = {"Instance": "scoped", "Generation": 1, "DefaultModel": MODELS[0],
                        "Engines": [{"Name": "maya", "Models": [
                            {"Id": model, "DefaultProfile": "standard", "Aliases": [],
                             "Profiles": [{"Name": name, "MaxContext": window, "MaxSlots": 1}
                                          for name, window in WINDOWS.items()]} for model in MODELS]}]}
        self.mutations = []
        self.intents = []
        self.user_lowerings = []
        self.intent_result = None
        self.chats = []
        self.roots = []
        self.fail = None
        self.call_tool = False
        self.outcomes = {}
        self.cost_scenario = None
        self.cost_tickets = {}
        self.cost_reads = []
        self.change_binding = None
        self.redirect_receipt = None
        self.chat_dispatch = threading.Event()
        self.hold_chat = threading.Event()
        self.hold = threading.Event()
        self.hold.set()

    @contextmanager
    def running(self):
        with self:
            worker = threading.Thread(target=self.serve_forever)
            worker.start()
            try:
                yield self
            finally:
                self.hold.set()
                self.hold_chat.set()
                self.shutdown()
                worker.join()


class StatusHandler(BaseHTTPRequestHandler):
    def log_message(self, *_args):
        pass

    def do_GET(self):
        proof = self.headers.get("Authorization")
        group = self.headers.get("X-Inference-Policy-Group")
        if self.path == "/admin/catalog":
            self.server.catalog_reads.append((proof == f"Bearer {PROOF}", group))
            if self.server.catalog_denied or proof != f"Bearer {PROOF}" or group != GROUP:
                self.send_error(403)
                return
            payload = self.server.catalog
            if not isinstance(payload, bytes):
                payload = json.dumps(payload).encode()
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)
            return
        if self.path.startswith("/admin/tickets/"):
            self.server.cost_reads.append((self.path, proof == f"Bearer {PROOF}", group))
            ticket = self.path.rsplit("/", 1)[-1]
            item = self.server.cost_tickets.get(ticket)
            if proof != f"Bearer {PROOF}" or group != GROUP or item is None or item[0] == "denied":
                self.send_error(403)
                return
            fault, state = item
            if fault == "redirect":
                self.send_response(307)
                self.send_header("Location", self.server.redirect_receipt)
                self.end_headers()
                return
            if fault in {"rotate-on-read", "rotate-inference-on-read", "change-role-on-read"}:
                self.server.change_binding(fault)
            payload = json.dumps(state).encode()
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)
            return
        status = self.server.status
        store = self.server.store
        self.server.requests.put((self.path, proof == f"Bearer {PROOF}", group))
        if self.path != "/admin/status" or proof != f"Bearer {PROOF}" or group != GROUP:
            self.send_error(403)
            return
        self.server.hold.wait(6)
        policy = {"Revision": 1, "Sensitive": False}
        if status is not None:
            revision, sensitive, admission = status
            policy["Effective"] = {"Revision": revision, "Sensitive": sensitive, "AdmissionState": admission}
            if store is not None:
                policy["Effective"]["PolicyStore"] = store
        payload = json.dumps({"Policy": policy, "Threads": [{"FixtureOtherData": "must not appear in replies"}]}).encode()
        try:
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)
        except (BrokenPipeError, ConnectionResetError, ssl.SSLError):
            pass

    def do_POST(self):
        server = self.server
        wire_body = self.rfile.read(int(self.headers.get("Content-Length", 0)))
        group = self.headers.get("X-Inference-Policy-Group")
        proof = self.headers.get("Authorization")
        def reply(code, value, mime="application/json", *, ticket="private-ticket", cost_group=None):
            payload = value if isinstance(value, bytes) else json.dumps(value).encode()
            self.send_response(code)
            if mime == "text/event-stream":
                self.send_header("X-Inference-Ticket", ticket)
                if cost_group:
                    self.send_header("X-Air-Cost-Protocol", "usd-micro-v1")
                    self.send_header("X-Inference-Policy-Group", cost_group)
            if self.path == "/admin/policy/root" and code == 200:
                self.send_header("X-Inference-Policy-Group", GROUP)
            self.send_header("Content-Type", mime)
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)
        if self.path == "/admin/policy/root":
            server.roots.append((proof == "Bearer " + BOOTSTRAP, group, wire_body))
            if group is not None or wire_body or proof != "Bearer " + BOOTSTRAP:
                return reply(403, {"error": {"code": "verified_scope_required"}})
            revision, sensitive, admission = server.status
            return reply(200, {"PolicyStore": server.store, "Group": GROUP,
                "Revision": revision, "Sensitive": sensitive, "AdmissionState": admission})
        body = json.loads(wire_body)
        if self.path == "/v1/chat/completions":
            server.chats.append((proof == "Bearer " + INFER, group, self.headers.get("X-Inference-Thread"), body))
            if group != GROUP or proof != "Bearer " + INFER:
                return reply(403, {})
            if server.cost_scenario == "drain-lookalike":
                return reply(503, {"error": {"code": "service_draining", "message": "AIR is draining"}})
            if server.cost_scenario in {"lost-headers", "abort-before-headers"}:
                server.chat_dispatch.set()
                if server.cost_scenario == "abort-before-headers":
                    server.hold_chat.wait(6)
                try:
                    self.connection.shutdown(socket.SHUT_RDWR)
                except OSError as error:
                    if error.errno != errno.ENOTCONN:
                        raise
                self.close_connection = True
                return
            if server.call_tool:
                server.call_tool = False
                delta = {"role": "assistant", "tool_calls": [{"index": 0, "id": "sensitive", "type": "function",
                    "function": {"name": "set_thread_sensitivity", "arguments": '{"sensitivity":"sensitive"}'}}]}
                finish = "tool_calls"
            else:
                delta = {"role": "assistant", "content": "ok"}
                finish = "stop"
            chunk = json.dumps({"choices": [{"index": 0, "delta": delta, "finish_reason": finish}]}).encode()
            stream = b"data: " + chunk + b"\n\ndata: [DONE]\n\n"
            if fault := server.cost_scenario:
                ticket_sequence = 1 if fault == "reused-ticket" else len(server.chats)
                ticket = f"t{ticket_sequence:08x}-1234"
                state = {"Id": ticket, "ThreadId": self.headers["X-Inference-Thread"], "Model": body["model"],
                         "Engine": "fixture-hosted", "State": "Completed"}
                attempt = f"{len(server.chats):032x}"
                cost = {"Attempt": attempt, "Route": state["Engine"], "Currency": "USD", "Unit": "microusd",
                        "Kind": "provider_reported", "Amount": 27000, "ProviderReported": 27000,
                        "ReportedSource": "json"}
                if fault == "reused-ticket":
                    cost.update(Amount=31000, ProviderReported=31000)
                state["CommercialLiability"] = {"Attempt": "e" * 32 if fault == "wrong-attempt" else attempt,
                                                "Disposition": "unresolved"}
                if fault in {"local", "local-never-sent", "local-contradiction"}:
                    # Ordinary local responses omit DestinationTrust and unused commercial fields.
                    state["Engine"] = "fixture-unmetered"
                    state.pop("CommercialLiability")
                    cost = {"Attempt": ticket, "Route": state["Engine"], "Currency": "USD", "Unit": "microusd",
                            "Kind": "local", "Amount": 0}
                    if fault == "local-never-sent":
                        state["CommercialAttemptState"] = "never_sent"
                        state["CommercialLiability"] = {"Attempt": STORE, "MaximumMicroUsd": 100,
                                                        "Disposition": "never_sent"}
                    if fault == "local-contradiction":
                        state["CommercialLiability"] = {"Attempt": STORE, "MaximumMicroUsd": 100,
                                                        "Disposition": "settled", "SettledMicroUsd": 80}
                if fault == "wrong-thread":
                    state["ThreadId"] = "another-conversation"
                if fault == "wrong-ticket":
                    state["Id"] = "tffffffff-1234"
                if fault == "cancelled":
                    state["State"] = "Cancelled"
                state["InferenceCost"] = cost
                server.cost_tickets[ticket] = (fault, state)
                if fault in {"rebound", "changed-proof", "changed-inference"}:
                    server.change_binding(fault)
                return reply(200, stream, "text/event-stream", ticket=ticket,
                             cost_group="b" * 32 if fault == "wrong-group" else GROUP)
            return reply(200, stream, "text/event-stream")
        if self.path == "/admin/policy/sensitivity/lower":
            server.user_lowerings.append((proof == "Bearer " + LOWER, group, body))
            if group != GROUP or proof != "Bearer " + LOWER:
                return reply(403, {"error": {"code": "verified_scope_required"}})
            revision, sensitive, _ = server.status
            if not sensitive or body.get("expectedRevision") != revision or body.get("sensitive") is not False:
                return reply(409, {"error": {"code": "policy_revision_conflict"}})
            if server.intent_result == "lost-before":
                return reply(503, {"error": {"code": "authority_unavailable"}})
            if server.intent_result != "deferred":
                server.status = (revision + 1, False, "confirmed")
            if server.intent_result == "lost-after":
                return reply(503, {"error": {"code": "authority_unavailable"}})
            return reply(202, {"Operation": body["operation"], "PolicyStore": server.store, "Group": GROUP,
                               "ExpectedRevision": revision, "Sensitive": False})
        if self.path == "/admin/policy/sensitivity/intent":
            server.intents.append((proof == "Bearer " + ESCALATE, group, body))
            if group != GROUP or proof != "Bearer " + ESCALATE or server.intent_result in {"refused", "withdrawn"}:
                return reply(403, {"error": {"code": "verified_scope_required"}})
            revision, sensitive, _ = server.status
            if not sensitive or body != {"operation": body["operation"], "expectedRevision": revision, "sensitive": False}:
                return reply(409, {"error": {"code": "policy_revision_conflict"}})
            if server.intent_result == "lost":
                return reply(503, {"error": {"code": "policy_group_unavailable"}})
            store = OTHER_STORE if server.intent_result == "unmatched" else server.store
            if server.intent_result == "advanced":
                server.status = (revision + 1, False, "confirmed")
            if server.intent_result == "hold-check":
                server.hold.clear()
            return reply(202, {"Operation": body["operation"], "PolicyStore": store, "Group": group,
                "ExpectedRevision": revision, "Sensitive": False})
        if self.path != "/admin/policy/sensitivity":
            return reply(404, {})
        server.mutations.append((proof == "Bearer " + ESCALATE, group, body))
        if group != GROUP or proof != "Bearer " + ESCALATE:
            return reply(403, {"error": {"code": "verified_scope_required"}})
        if server.fail == "stale":
            return reply(409, {"error": {"code": "policy_revision_conflict"}})
        revision, _, _ = server.status
        operation = body["operation"]
        if operation not in server.outcomes:
            if body != {"operation": operation, "expectedRevision": revision, "sensitive": True}:
                return reply(409, {"error": {"code": "policy_revision_conflict"}})
            server.status = (revision + 1, True, "confirmed")
            if server.cost_scenario == "tool-then-local":
                server.cost_scenario = "local"
            server.outcomes[operation] = {"Operation": operation, "Revision": revision + 1, "Sensitive": True,
                "CurrentRevision": revision + 1, "CurrentSensitive": True, "PossibleExposures": 0}
        if server.fail == "lost":
            return reply(503, {"error": {"code": "policy_group_unavailable"}})
        return reply(200, server.outcomes[operation])


@contextmanager
def pi_process(directory, env, extensions, session_file=None, enable_tool=False, root_id=None):
    if session_file:
        session_options = ["--session", str(session_file)]
    elif root_id:
        session_options = ["--session-id", root_id, "--session-dir", str(directory / "sessions")]
    else:
        session_options = ["--no-session"]
    command = ["pi", "--mode", "rpc", "--no-extensions", *(["--tools", "set_thread_sensitivity"] if enable_tool else ["--no-tools"]), "--no-skills", "--no-context-files",
               *session_options, "--provider", "air", "--model", MODELS[0]]
    for extension in extensions:
        command += ["-e", str(extension)]
    with subprocess.Popen(command, env=env, cwd=directory, stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True) as process:
        pi = Pi(process)
        try:
            yield pi
        finally:
            pi.close()


def wait_for_result(path, labels, session, result=None, after=0):
    deadline = time.monotonic() + 10
    while time.monotonic() < deadline:
        if path.exists():
            lines = path.read_text().splitlines(keepends=True)
            for line in lines[after:]:
                if not line.endswith("\n"):
                    continue
                value = json.loads(line)
                if value["label"] in labels and value["sessionId"] == session and (result is None or value["result"] == result):
                    return value["result"]
        time.sleep(0.01)
    raise AssertionError(f"No matching sensitivity result for {labels}: {path.read_text() if path.exists() else "no callbacks"}")


def sensitivity_footer(pi):
    pi.send("get_state")
    return [event["statusText"] for event in pi.seen if event.get("method") == "setStatus" and
            event.get("statusKey") == "air-sensitivity" and event.get("statusText")][-1]


class SessionSensitivityTest(unittest.TestCase):
    def test_protected_drain_lookalike_has_no_loopback_retry_permission(self):
        with tempfile.TemporaryDirectory() as scratch, ScopedStatus(Path(scratch)).running() as scoped, FakeRouter().running() as router:
            directory = Path(scratch)
            bindings, saved = directory / "bindings.json", directory / "session.jsonl"
            protected_write(bindings, '{"version":1,"bindings":[]}')
            protected_write(directory / "read", PROOF)
            protected_write(directory / "infer", INFER)
            with pi_session(router, session=saved, extra_env={"PI_AIR_SENSITIVITY_BINDINGS_FILE": str(bindings)}) as pi:
                pi.prompt("seed the local session")
                pi.settled()
                session = pi.send("get_state")["sessionId"]
                protected_write(bindings, json.dumps({"version": 1, "bindings": [{"sessionId": session,
                    "sessionFile": str(saved), "group": GROUP, "origin": f"https://127.0.0.1:{scoped.server_port}",
                    "readProofFile": str(directory / "read"), "inferenceProofFile": str(directory / "infer"),
                    "caFile": str(scoped.certificate)}]}))
                pi.prompt("/fixture-reload")
                scoped.cost_scenario = "drain-lookalike"
                pi.prompt("a protected response that looks like a local drain")
                pi.settled()
                self.assertEqual(1, len(router.snapshot()))
                self.assertEqual(1, len(scoped.chats))
                self.assertFalse(any("Waiting for AIR restart" in (e.get("statusText") or "") for e in pi.seen))

    def test_binding_change_during_tool_run_registration_blocks_both_ordinary_routes(self):
        for guarded in (False, True):
            with self.subTest(guarded=guarded), tempfile.TemporaryDirectory(prefix="air-run-binding-") as scratch:
                directory = Path(scratch)
                bindings = directory / "bindings.json"
                session = directory / "session.jsonl"
                protected_write(bindings, json.dumps({"version": 1, "bindings": []}))
                protected_write(directory / "read-proof", PROOF)
                protected_write(directory / "infer-proof", INFER)
                with ScopedStatus(directory).running() as scoped, FakeRouter(tool_runs=True).running() as router:
                    router.private_catalog = True
                    router.private_protocol = "private-only-v1"
                    env = {"PI_AIR_SENSITIVITY_BINDINGS_FILE": str(bindings), "AIR_API_KEY": "ordinary-fixture"}
                    with pi_session(router, session=session, extra_env=env) as pi:
                        if guarded:
                            pi.prompt("/sensitive on")
                            self.assertTrue(router.private_catalog_read.wait(8))
                            deadline = time.monotonic() + 8
                            while MODELS[0] not in {model["id"] for model in pi.send("get_available_models")["models"]}:
                                self.assertLess(time.monotonic(), deadline)
                                time.sleep(0.01)
                        router.release_run_open.clear()
                        pi.prompt("Change the binding before this payload leaves")
                        try:
                            thread, capability = router.opened_runs.get(timeout=8)
                            row = {"sessionId": thread, "sessionFile": str(session), "group": GROUP,
                                   "origin": f"https://127.0.0.1:{scoped.server_port}", "caFile": str(scoped.certificate),
                                   "readProofFile": str(directory / "read-proof"),
                                   "inferenceProofFile": str(directory / "infer-proof")}
                            protected_write(bindings, json.dumps({"version": 1, "bindings": [row]}))
                        finally:
                            router.release_run_open.set()
                        pi.settled()
                        self.assertEqual((thread, capability, "settled"), router.ended_runs.get(timeout=3))
                        self.assertEqual(0, len(router.snapshot()))
                        self.assertEqual(0, len(scoped.chats))
                        self.assertEqual(int(guarded), len(router.private_preflights))

    def test_ordinary_sensitive_chat_and_compaction_negotiate_trusted_route(self):
        ordinary_catalog = "/admin/catalog"
        private_catalog = "/admin/catalog/private"
        initial_marker = "initial-ordinary.fixture"
        private_marker = "private-catalog.fixture"
        restored_marker = "restored-ordinary.fixture"
        markers = {ordinary_catalog: initial_marker, private_catalog: private_marker}
        all_markers = {initial_marker, private_marker, restored_marker}
        gates = {path: threading.Event() for path in markers}
        gates[ordinary_catalog].set()

        class CatalogPublicationHandler(RouterHandler):
            def write_response(self, status, mime, body, ticket=None, headers=None):
                if status == 200 and self.path in markers:
                    marker = markers[self.path]
                    if not gates[self.path].wait(10):
                        self.send_error(504)
                        return
                    snapshot = json.loads(body)
                    models = snapshot["Engines"][0]["Models"]
                    models.append({**models[0], "Id": marker})
                    body = json.dumps(snapshot).encode()
                super().write_response(status, mime, body, ticket=ticket, headers=headers)

        with tempfile.TemporaryDirectory(prefix="air-sensitive-routing-") as scratch, \
                FakeRouter(numeric=True, handler=CatalogPublicationHandler).running() as router:
            directory = Path(scratch)
            entry = directory / "air.mjs"
            entry.write_bytes(extension_source())
            agent_dir = directory / "agent"
            agent_dir.mkdir()
            (agent_dir / "settings.json").write_text(json.dumps({
                "retry": {"enabled": True, "maxRetries": 1, "baseDelayMs": 1, "provider": {"maxRetries": 0}},
                "compaction": {"enabled": False, "keepRecentTokens": 1},
            }))
            env = {"HOME": scratch, "PATH": os.environ["PATH"], "PI_OFFLINE": "1", "PI_CODING_AGENT_DIR": str(agent_dir),
                   "PI_AIR_BASE_URL": f"http://127.0.0.1:{router.server_port}/v1", "AIR_API_KEY": "fixture"}
            router.private_catalog = True
            private_path = "/v1/chat/completions/private"

            def available_air_models(pi):
                return {model["id"] for model in pi.send("get_available_models")["models"] if model["provider"] == "air"}

            def wait_for_catalog(pi, marker):
                deadline = time.monotonic() + 5
                while marker not in (available := available_air_models(pi)):
                    self.assertLess(time.monotonic(), deadline, f"Pi did not publish catalog marker {marker}")
                    time.sleep(0.01)
                self.assertIn(MODELS[0], available)
                self.assertEqual({marker}, all_markers & available)

            def release_catalog_transition(pi, path, read):
                try:
                    self.assertTrue(read.wait(5), f"Pi did not request {path}")
                    # The new response is still held. Pi clears the old picker but retains its selected model.
                    self.assertEqual(set(), available_air_models(pi))
                    self.assertEqual(MODELS[0], pi.send("get_state")["model"]["id"])
                finally:
                    gates[path].set()
                wait_for_catalog(pi, markers[path])

            with pi_process(directory, env, [entry], directory / "session.jsonl") as pi:
                wait_for_catalog(pi, initial_marker)
                pi.prompt("ordinary seed")
                pi.settled()
                pi.prompt("/sensitive on")
                release_catalog_transition(pi, private_catalog, router.private_catalog_read)
                pi.prompt("unsupported listener")
                pi.settled()
                self.assertEqual([(private_path, None)] * 2, router.private_preflights)
                self.assertEqual(["/v1/chat/completions"], [post["path"] for post in router.snapshot()])

                router.private_protocol = "private-only-v1"
                pi.prompt("use a trusted route")
                pi.settled()
                pi.send("compact")
                posts = router.snapshot()
                self.assertGreaterEqual(len(posts), 3)
                self.assertEqual("use a trusted route", posts[1]["user"])
                self.assertTrue(all(post["summary"] for post in posts[2:]))
                self.assertTrue(all(post["path"] == private_path for post in posts[1:]))
                checks = [(private_path, None)] * (len(posts) + 1)
                self.assertEqual(checks, router.private_preflights)

                gates[ordinary_catalog].clear()
                markers[ordinary_catalog] = restored_marker
                router.ordinary_catalog_read.clear()
                pi.prompt("/sensitivity off")
                release_catalog_transition(pi, ordinary_catalog, router.ordinary_catalog_read)
                pi.prompt("ordinary after off")
                pi.settled()
                self.assertEqual("/v1/chat/completions", router.snapshot()[-1]["path"])
                self.assertEqual(checks, router.private_preflights)

    def test_ordinary_user_commands_persist_the_latest_session_guard(self):
        with tempfile.TemporaryDirectory(prefix="air-ordinary-sensitivity-") as scratch, FakeRouter(numeric=True).running() as router:
            directory = Path(scratch)
            entry = directory / "air.mjs"
            entry.write_bytes(extension_source())
            results, saved = directory / "results.jsonl", directory / "session.jsonl"
            agent_dir = directory / "agent"
            agent_dir.mkdir()
            env = {"HOME": scratch, "PATH": os.environ["PATH"], "PI_OFFLINE": "1", "PI_CODING_AGENT_DIR": str(agent_dir),
                   "PI_AIR_BASE_URL": f"http://127.0.0.1:{router.server_port}/v1", "AIR_API_KEY": "fixture",
                   "PI_AIR_SENSITIVITY_FIXTURE_RESULTS": str(results)}
            extensions = [entry, ROOT / "sensitivity-reader-fixture.mjs"]
            def read(pi, label, expected):
                pi.prompt("/fixture-read-sensitivity " + label)
                session = pi.send("get_state")["sessionId"]
                self.assertEqual(wait_for_result(results, {label}, session, expected), expected)
            with pi_process(directory, env, extensions, saved) as pi:
                read(pi, "new", SESSION_OFF)
                pi.prompt("ordinary seed")
                pi.settled()
                pi.prompt("/sensitivity on")
                read(pi, "on", SESSION_ON)
            # Last custom entry in file order is an off on a sibling, while the selected leaf descends from on.
            entries = [json.loads(line) for line in saved.read_text().splitlines()]
            guard = next(row for row in reversed(entries) if row.get("data", {}).get("sessionSetting", {}).get("sensitive"))
            unrelated_off = {**guard, "id": "abcdd001", "parentId": guard["parentId"],
                             "data": {"required": False, "sessionSetting": {"sensitive": False, "revision": 3}}}
            leaf = {**guard, "id": "abcdd002", "parentId": guard["id"], "customType": "fixture-active-leaf", "data": {}}
            with saved.open("a") as output:
                for row in (unrelated_off, leaf):
                    output.write(json.dumps(row) + "\n")
            before = len(router.snapshot())
            with pi_process(directory, env, extensions, saved) as pi:
                read(pi, "resumed-on", SESSION_ON)
                pi.prompt("blocked while sensitive")
                pi.settled()
                self.assertEqual(before, len(router.snapshot()))
                pi.prompt("/sensitive off")
                read(pi, "off", {**SESSION_OFF, "revision": 3})
            with pi_process(directory, env, extensions, saved) as pi:
                read(pi, "resumed-off", {**SESSION_OFF, "revision": 3})
                pi.prompt("ordinary again")
                pi.settled()
                self.assertEqual(before + 1, len(router.snapshot()))

    def test_direct_user_lowering_confirms_store_and_revision_without_prompt(self):
        with tempfile.TemporaryDirectory(prefix="air-direct-user-lowering-") as scratch:
            directory = Path(scratch)
            agent = directory / "agent"
            agent.mkdir()
            entry, bindings, saved = directory / "air.mjs", directory / "bindings.json", directory / "session.jsonl"
            entry.write_bytes(extension_source())
            protected_write(bindings, json.dumps({"version": 1, "bindings": []}))
            for name, value in (("read", PROOF), ("escalate", ESCALATE), ("lower", LOWER)):
                protected_write(directory / name, value)
            with ScopedStatus(directory).running() as status, FakeRouter(numeric=True).running() as ordinary:
                env = {"HOME": scratch, "PATH": os.environ["PATH"], "PI_OFFLINE": "1", "PI_CODING_AGENT_DIR": str(agent),
                       "AIR_API_KEY": "fixture", "PI_AIR_BASE_URL": f"http://127.0.0.1:{ordinary.server_port}/v1",
                       "PI_AIR_SENSITIVITY_BINDINGS_FILE": str(bindings)}
                with pi_process(directory, env, [entry], saved) as pi:
                    pi.prompt("ordinary seed")
                    pi.settled()
                    session = pi.send("get_state")["sessionId"]
                row = {"sessionId": session, "sessionFile": str(saved), "origin": f"https://127.0.0.1:{status.server_port}",
                       "group": GROUP, "readProofFile": str(directory / "read"), "escalateProofFile": str(directory / "escalate"),
                       "lowerProofFile": str(directory / "lower"), "caFile": str(status.certificate)}
                protected_write(bindings, json.dumps({"version": 1, "bindings": [row]}))
                status.status = (12, True, "confirmed")
                with pi_process(directory, env, [entry], saved) as pi:
                    def notice(command, text):
                        offset = len(pi.seen)
                        pi.prompt(command)
                        match = lambda event: event.get("method") == "notify" and text in event.get("message", "")
                        if not any(match(event) for event in pi.seen[offset:]):
                            pi.wait(match)
                    status.intent_result = "lost-before"
                    notice("/sensitive off", "did not confirm receipt")
                    status.intent_result = None
                    notice("/sensitivity off", "AIR confirmed off at policy revision 13")
                    self.assertEqual(status.user_lowerings[0], status.user_lowerings[1])
                    status.status = (14, True, "confirmed")
                    status.intent_result = "lost-after"
                    notice("/sensitive off", "did not confirm receipt")
                    notice("/sensitive off", "Already off.")
                    self.assertEqual(3, len(status.user_lowerings))
                    status.status = (16, True, "confirmed")
                    status.intent_result = "lost-before"
                    notice("/sensitive off", "did not confirm receipt")
                    status.status = (18, True, "confirmed")
                    notice("/sensitive off", "group or revision changed")
                    self.assertEqual(4, len(status.user_lowerings))
                    notice("/sensitive on", "already confirms this policy group is sensitive")
                    status.status = (19, False, "confirmed")
                    offset = len(pi.seen)
                    notice("/sensitive off", "Already off.")
                    events = pi.seen[offset:]
                    acknowledged = next(i for i, event in enumerate(events) if event.get("method") == "notify"
                                        and "Already off." in event.get("message", ""))
                    labels = [event.get("statusText") for event in events[:acknowledged]
                              if event.get("method") == "setStatus" and event.get("statusKey") == "air-sensitivity"]
                    self.assertEqual("s: n", labels[-1])
                    self.assertFalse(any("approval" in event.get("message", "") for event in pi.seen if event.get("method") == "notify"))
                authorized, group, operation = status.user_lowerings[0]
                self.assertTrue(authorized)
                self.assertEqual(GROUP, group)
                self.assertEqual(12, operation["expectedRevision"])
                self.assertFalse(operation["sensitive"])
                self.assertEqual([], status.intents)
                self.assertEqual([], status.chats)
                self.assertEqual(1, len(ordinary.snapshot()))

    def test_enrolled_commands_order_delayed_off_and_peer_delivery(self):
        with tempfile.TemporaryDirectory(prefix="air-sensitivity-order-") as scratch:
            directory = Path(scratch)
            agent = directory / "agent"
            agent.mkdir()
            (agent / "settings.json").write_text(json.dumps({"retry": {"enabled": False}}))
            entry, bindings, saved = directory / "air.mjs", directory / "bindings.json", directory / "session.jsonl"
            results = directory / "results.jsonl"
            entry.write_bytes(extension_source())
            protected_write(bindings, json.dumps({"version": 1, "bindings": []}))
            for name, proof in (("read", PROOF), ("raise", ESCALATE), ("lower", LOWER), ("infer", INFER)):
                protected_write(directory / name, proof)
            with ScopedStatus(directory).running() as status, FakeRouter(numeric=True).running() as ordinary:
                env = {"HOME": scratch, "PATH": os.environ["PATH"], "PI_OFFLINE": "1", "PI_CODING_AGENT_DIR": str(agent),
                       "AIR_API_KEY": "fixture", "PI_AIR_BASE_URL": f"http://127.0.0.1:{ordinary.server_port}/v1",
                       "PI_AIR_SENSITIVITY_BINDINGS_FILE": str(bindings), "PI_AIR_SENSITIVITY_FIXTURE_RESULTS": str(results)}
                def start():
                    return pi_process(directory, env, [entry, ROOT / "sensitivity-reader-fixture.mjs"], saved)
                def notice(pi, cmd, text):
                    start_at = len(pi.seen)
                    pi.prompt(cmd)
                    match = lambda row: row.get("method") == "notify" and text in row.get("message", "")
                    if not any(match(row) for row in pi.seen[start_at:]):
                        pi.wait(match)
                def check_peer(pi, label, expected):
                    pi.prompt("/fixture-read-sensitivity " + label)
                    self.assertEqual(wait_for_result(results, {label}, session), expected)
                with start() as pi:
                    pi.prompt("ordinary seed")
                    pi.settled()
                    session = pi.send("get_state")["sessionId"]
                    wait_for_result(results, {"refresh", "load"}, session, SESSION_OFF)
                    row = {"sessionId": session, "sessionFile": str(saved), "origin": f"https://127.0.0.1:{status.server_port}",
                           "group": GROUP, "caFile": str(status.certificate), "readProofFile": str(directory / "read"),
                           "escalateProofFile": str(directory / "raise"), "lowerProofFile": str(directory / "lower"),
                           "inferenceProofFile": str(directory / "infer")}
                    protected_write(bindings, json.dumps({"version": 1, "bindings": [row]}))
                    status.status = (12, True, "confirmed")
                    status.hold.clear()
                    pi.prompt("/fixture-read-sensitivity held-before-on")
                    self.assertEqual(("/admin/status", True, GROUP), status.requests.get(timeout=3))
                    req = pi.request("prompt", message="/sensitive on")
                    def requested():
                        return any(json.loads(line).get("data", {}).get("required") is True
                                   for line in saved.read_text().splitlines())
                    deadline = time.monotonic() + 2
                    while not requested() and time.monotonic() < deadline:
                        time.sleep(.01)
                    try:
                        self.assertTrue(requested())
                    finally:
                        status.hold.set()
                    pi.response(req)
                    self.assertEqual(wait_for_result(results, {"held-before-on"}, session), CONSERVATIVE_ON)
                    check_peer(pi, "confirmed-on", {"sensitivity": "sensitive", "revision": 12})
                    # A different authorized actor lowers first. This user explicitly accepts the confirmed state.
                    status.status = (13, False, "confirmed")
                    check_peer(pi, "old-guard", CONSERVATIVE_ON)
                    notice(pi, "/sensitive off", "Already off.")
                    check_peer(pi, "accepted-off", {"sensitivity": "insensitive", "revision": 13})
                    self.assertFalse(status.user_lowerings)
                with start() as pi:
                    check_peer(pi, "restored-off", {"sensitivity": "insensitive", "revision": 13})
                    notice(pi, "/sensitive on", "confirmed sensitive at policy revision 14")
                    status.intent_result = "deferred"
                    notice(pi, "/sensitive off", "Waiting for the confirmed policy revision.")
                    notice(pi, "/sensitive on", "earlier off command could still commit")
                with start() as pi:
                    status.status = (15, False, "confirmed")
                    check_peer(pi, "late-off-after-reload", CONSERVATIVE_ON)
                    begin = len(pi.seen)
                    pi.prompt("blocked after delayed lowering")
                    pi.settled()
                    self.assertTrue(any(event["type"] == "message_end" and event["message"].get("stopReason") == "error"
                                        for event in pi.seen[begin:]))
                    self.assertEqual([], status.chats)
                    notice(pi, "/sensitive on", "confirmed sensitive at policy revision 16")
                    check_peer(pi, "restored-on", {"sensitivity": "sensitive", "revision": 16})
                    pi.prompt("after confirmed escalation")
                    pi.settled()
                    self.assertEqual(1, len(status.chats))
                    status.intent_result = "lost-before"
                    notice(pi, "/sensitive off", "did not confirm receipt")
                    notice(pi, "/sensitive on", "earlier off command could still commit")
                    self.assertEqual(2, len(status.mutations))
                    self.assertEqual(2, len(status.user_lowerings))
                    self.assertEqual(1, len(ordinary.snapshot()))

    def test_scoped_picker_withdraws_all_rows_on_failed_bind_and_refresh(self):
        with tempfile.TemporaryDirectory(prefix="air-pi-scoped-catalog-") as scratch:
            directory = Path(scratch)
            entry = directory / "installed.mjs"
            entry.write_bytes(extension_source())
            agent = directory / "agent"
            agent.mkdir()
            bindings = directory / "bindings.json"
            read_proof = directory / "read"
            inference_proof = directory / "infer"
            protected_write(read_proof, PROOF)
            protected_write(inference_proof, INFER)
            protected_write(bindings, json.dumps({"version": 1, "bindings": []}))
            saved = directory / "session.jsonl"
            with ScopedStatus(directory).running() as status, FakeRouter().running() as ordinary:
                ordinary_reads = []

                class CatalogTrace(RouterHandler):
                    def do_GET(self):
                        ordinary_reads.append(self.path)
                        super().do_GET()

                ordinary.RequestHandlerClass = CatalogTrace
                wire = directory / "wire-capabilities.json"
                wire.write_text('{"engines":{}}')
                env = {"PATH": os.environ["PATH"], "PI_OFFLINE": "1", "PI_CODING_AGENT_DIR": str(agent),
                       "PI_AIR_BASE_URL": f"http://127.0.0.1:{ordinary.server_port}/v1",
                       "PI_AIR_WIRE_CAPABILITIES_FILE": str(wire),
                       "PI_AIR_SENSITIVITY_BINDINGS_FILE": str(bindings)}
                with pi_process(directory, env, [entry], saved) as pi:
                    pi.prompt("/context 32k")
                    pi.prompt("Open fixture session")
                    pi.settled()
                    session = pi.send("get_state")["sessionId"]
                saved_choices = context_records(saved)
                self.assertEqual(32768, saved_choices[-1]["window"])
                ordinary.engines_override = [{"Name": "ordinary-fixture", "Models": [
                    {"Id": MODELS[0], "Aliases": [], "Profiles": [], "ConfiguredContextWindow": 262144}]}]
                row = {"sessionId": session, "sessionFile": str(saved), "origin": f"https://127.0.0.1:{status.server_port}",
                       "group": GROUP, "readProofFile": str(read_proof), "inferenceProofFile": str(inference_proof),
                       "caFile": str(status.certificate)}
                protected_write(bindings, json.dumps({"version": 1, "bindings": [row]}))
                visible = status.catalog["Engines"][0]["Models"][0]
                visible.update({"Aliases": ["private-shared"], "LogicalSelectors": ["private-shared"],
                                "ObservedContextWindow": 131072})
                status.catalog["Engines"].append({"Name": "metered-fixture", "Models": [
                    {"Id": "fixture-paid", "Aliases": [], "Profiles": [], "ConfiguredContextWindow": 1048576}]})
                status.catalog_denied = True

                def available(pi):
                    return {model["id"] for model in pi.send("get_available_models")["models"] if model["provider"] == "air"}

                def wait_for_picker(pi, predicate):
                    cutoff = time.monotonic() + 8
                    while time.monotonic() < cutoff:
                        items = available(pi)
                        if predicate(items):
                            return items
                        time.sleep(0.05)
                    raise AssertionError(f"AIR picker had {available(pi)}")

                with pi_process(directory, env, [entry]) as pi:
                    self.assertIn(MODELS[0], available(pi))
                    self.assertFalse(pi.send("switch_session", sessionPath=str(saved))["cancelled"])
                    self.assertEqual(session, pi.send("get_state")["sessionId"])
                    self.assertEqual(set(), available(pi))
                    with self.assertRaises(AssertionError):
                        pi.model(MODELS[0])
                    self.assertGreaterEqual(len(status.catalog_reads), 1)
                    self.assertEqual([], status.chats)
                    self.assertEqual(saved_choices, context_records(saved))

                    status.catalog_denied = False
                    wait_for_picker(pi, lambda models: {"fixture-paid", "private-shared"} <= models)
                    pi.model("private-shared")
                    pi.prompt("/context")
                    self.assertTrue(any("private-shared · Pi ceiling" in item.get("message", "") for item in pi.seen))
                    pi.prompt("Use the scoped shared model")
                    pi.settled()
                    self.assertEqual(["private-shared"], [request[3]["model"] for request in status.chats])

                    authorized = status.catalog
                    malformed_row = {**authorized, "Engines": [{"Name": "scope", "Models": [
                        {"Id": "invalid", "Aliases": "one", "Profiles": []}]}]}
                    baseline = list(ordinary_reads)
                    for bad in (None, False, "", [], b"{", malformed_row):
                        with self.subTest(scoped_payload=bad):
                            before = len(status.catalog_reads)
                            status.catalog = bad
                            pi.prompt("/sensitive off")
                            wait_for_picker(pi, lambda models: not models)
                            self.assertGreater(len(status.catalog_reads), before)
                            self.assertEqual(baseline, ordinary_reads)
                            status.catalog = authorized
                            pi.prompt("/sensitive off")
                            wait_for_picker(pi, lambda models: {"fixture-paid", "private-shared"} <= models)

                    status.catalog_denied = True
                    wait_for_picker(pi, lambda models: not models)
                    for removed in (MODELS[0], "fixture-paid", "private-shared"):
                        with self.assertRaises(AssertionError):
                            pi.model(removed)
                    self.assertGreaterEqual(len(status.catalog_reads), 3)
                    self.assertTrue(all(verified and group == GROUP for verified, group in status.catalog_reads))
                    self.assertEqual(1, len(ordinary.snapshot()))
                    self.assertEqual(saved_choices, context_records(saved))

    def test_workstation_approval_fallback_requires_the_current_exact_intent(self):
        with tempfile.TemporaryDirectory(prefix="air-pi-approval-") as scratch:
            directory = Path(scratch)
            agent = directory / "agent"
            agent.mkdir()
            (agent / "settings.json").write_text(json.dumps({"retry": {"enabled": False}}))
            entry = directory / "installed.mjs"
            entry.write_text(extension_source().decode().replace(
                '"/etc/arboreal-air/workstation-pi.json"', json.dumps(str(directory / "not-installed.json"))))
            bindings = directory / "bindings.json"
            protected_write(bindings, json.dumps({"version": 1, "bindings": []}))
            for name, proof in [("read", PROOF), ("change", ESCALATE)]:
                protected_write(directory / name, proof)
            saved = directory / "saved.jsonl"
            other = directory / "other.jsonl"
            with ScopedStatus(directory).running() as status, FakeRouter().running() as ordinary:
                env = {"HOME": scratch, "PATH": os.environ["PATH"], "PI_OFFLINE": "1", "PI_CODING_AGENT_DIR": str(agent),
                       "PI_AIR_BASE_URL": f"http://127.0.0.1:{ordinary.server_port}/v1", "AIR_API_KEY": "ordinary-key",
                       "PI_AIR_SENSITIVITY_BINDINGS_FILE": str(bindings),
                       "TMUX": str(directory / "unrelated.sock") + ",1,0", "TMUX_PANE": "%1"}
                with pi_process(directory, env, [entry], other) as pi:
                    pi.prompt("Seed unrelated fixture session.")
                    pi.settled()
                ordinary_posts = len(ordinary.snapshot())
                with pi_process(directory, env, [entry], saved) as pi:
                    session = pi.send("get_state")["sessionId"]
                    protected_write(bindings, json.dumps({"version": 1, "bindings": [{
                        "sessionId": session, "sessionFile": str(saved), "origin": f"https://127.0.0.1:{status.server_port}",
                        "group": GROUP, "readProofFile": str(directory / "read"), "escalateProofFile": str(directory / "change"),
                        "caFile": str(status.certificate)}]}))

                    def notice(command, text):
                        offset = len(pi.seen)
                        self.assertEqual("handled", pi.prompt(command)["disposition"])
                        matches = lambda event: event.get("method") == "notify" and text in event.get("message", "")
                        return next((event for event in pi.seen[offset:] if matches(event)), None) or pi.wait(matches)

                    def require_no_approval(offset):
                        self.assertFalse(any("/usr/bin/sudo" in event.get("message", "") or
                            "Opening OS approval" in event.get("message", "") for event in pi.seen[offset:]))

                    offset = len(pi.seen)
                    notice("/sensitive off", "Already off.")
                    require_no_approval(offset)
                    self.assertEqual([], status.intents)

                    status.status = (12, True, "confirmed")
                    for outcome, warning in (("unmatched", "unmatched approval receipt"),
                                             ("withdrawn", "refused the request for human approval")):
                        offset = len(pi.seen)
                        status.intent_result = outcome
                        notice("/sensitive off", warning)
                        notice("/sensitivity", "on (policy revision 12)")
                        require_no_approval(offset)

                    offset = len(pi.seen)
                    status.intent_result = "advanced"
                    notice("/sensitivity off", "accepted the request for separate human approval")
                    notice("/sensitive", "off (policy revision 13)")
                    require_no_approval(offset)

                    status.status = (14, True, "confirmed")
                    status.intent_result = None
                    offset = len(pi.seen)
                    notice("/sensitive off", "accepted the request for separate human approval")
                    exact = "/usr/bin/sudo -k -- /usr/local/libexec/arboreal-air/air-policy serve "
                    exact += f"--workstation-policy-control /run/arboreal-air-policy approve {STORE} {GROUP} 14 "
                    exact += status.intents[-1][2]["operation"]
                    matches = lambda event: event.get("method") == "notify" and exact in event.get("message", "")
                    if not any(matches(event) for event in pi.seen[offset:]):
                        pi.wait(matches)
                    self.assertNotIn("Opening OS approval", "\n".join(event.get("message", "") for event in pi.seen[offset:]))
                    self.assertEqual((14, True, "confirmed"), status.status)

                    status.intent_result = "hold-check"
                    offset = len(pi.seen)
                    notice("/sensitive off", "accepted the request for separate human approval")
                    try:
                        self.assertFalse(pi.send("switch_session", sessionPath=str(other))["cancelled"])
                    finally:
                        status.hold.set()
                    notice("/sensitive", "AIR sensitivity: off for this Pi session.")
                    require_no_approval(offset)
                    self.assertEqual(ordinary_posts, len(ordinary.snapshot()))
                    self.assertEqual([], status.chats)
                    self.assertEqual([], status.mutations)

    def test_root_bootstrap_and_late_binding_read_before_inference(self):
        with tempfile.TemporaryDirectory(prefix="air-pi-root-") as scratch:
            directory = Path(scratch)
            entry = directory / "installed.mjs"
            entry.write_bytes(extension_source())
            reader = ROOT / "sensitivity-reader-fixture.mjs"
            results = directory / "results"
            agent = directory / "agent"
            agent.mkdir()
            (agent / "settings.json").write_text(json.dumps({"retry": {"enabled": False}}))
            (directory / ".config" / "arboreal").mkdir(parents=True)
            default_bindings = directory / ".config" / "arboreal" / "pi-sensitivity-bindings.json"
            root_file = directory / "root.json"
            root_state = directory / "root-state.json"
            for name, proof in [("read", PROOF), ("infer", INFER), ("bootstrap", BOOTSTRAP)]:
                protected_write(directory / name, proof)
            with ScopedStatus(directory).running() as status, FakeRouter().running() as ordinary:
                env = {"HOME": scratch, "PATH": os.environ["PATH"], "PI_OFFLINE": "1", "PI_CODING_AGENT_DIR": str(agent),
                       "PI_AIR_SENSITIVITY_FIXTURE_RESULTS": str(results),
                       "PI_AIR_BASE_URL": f"http://127.0.0.1:{ordinary.server_port}/v1", "AIR_API_KEY": "ordinary-key"}
                binding = {"origin": f"https://127.0.0.1:{status.server_port}", "caFile": str(status.certificate),
                           "readProofFile": str(directory / "read"), "inferenceProofFile": str(directory / "infer")}
                legacy_file = directory / "legacy.jsonl"
                expected = {"sensitivity": "insensitive", "revision": 11}
                with pi_process(directory, env, [reader, entry], legacy_file) as pi:
                    state = pi.send("get_state")
                    session = state["sessionId"]
                    self.assertEqual(wait_for_result(results, {"load", "refresh"}, session, SESSION_OFF), SESSION_OFF)
                    pi.prompt("existing ordinary transcript")
                    pi.settled()
                    self.assertTrue(legacy_file.exists())
                    baseline = ordinary.snapshot()
                    self.assertEqual(1, len(baseline))
                    protected_write(default_bindings, json.dumps({"version": 1, "bindings": [
                        {**binding, "sessionId": session, "sessionFile": state["sessionFile"], "group": GROUP}]}))
                    pi.prompt("/fixture-read-sensitivity late")
                    self.assertEqual(wait_for_result(results, {"late"}, session), expected)
                    self.assertEqual(baseline, ordinary.snapshot())
                    self.assertEqual([], status.roots)

                root_id = "11111111-1111-4111-8111-111111111111"
                root = {**binding, "version": 1, "sessionId": root_id, "sessionDirectory": str(directory / "sessions"),
                        "stateFile": str(root_state), "bootstrapProofFile": str(directory / "bootstrap")}
                protected_write(root_file, json.dumps(root))
                env["PI_AIR_SENSITIVITY_ROOT_FILE"] = str(root_file)
                for wrong_root in ("22222222-2222-4222-8222-222222222222", None):
                    with self.subTest(wrong_root=wrong_root), pi_process(directory, env, [entry], root_id=wrong_root) as pi:
                        pi.prompt("explicit root without authorization")
                        pi.settled()
                        self.assertEqual(baseline, ordinary.snapshot())
                        self.assertEqual([], status.roots)
                        self.assertEqual([], status.chats)
                with pi_process(directory, env, [reader, entry], root_id=root_id) as pi:
                    session_file = Path(pi.send("get_state")["sessionFile"])
                    self.assertFalse(session_file.exists())
                    self.assertEqual(wait_for_result(results, {"load", "refresh"}, root_id, expected), expected)
                    self.assertEqual([(True, None, b"")], status.roots)
                    self.assertEqual([], status.chats)
                    self.assertEqual(baseline, ordinary.snapshot())
                    status.cost_scenario = "local"
                    pi.prompt("first protected root turn")
                    pi.settled()
                    self.assertEqual((True, GROUP, root_id), status.chats[0][:3])
                    self.assertEqual([("/admin/tickets/t00000001-1234", True, GROUP)], status.cost_reads)
                    self.assertTrue(session_file.exists())
                    entries = [json.loads(line) for line in session_file.read_text().splitlines()]
                    assistant = next(item["message"] for item in entries if item.get("message", {}).get("role") == "assistant")
                    details = next(item["details"] for item in assistant["diagnostics"] if item["type"] == "air-cost")
                    self.assertEqual(("local", 0), (details["kind"], details["amount"]))
                    fork_at = next(item["id"] for item in entries if item.get("message", {}).get("role") == "user")
                    self.assertFalse(pi.send("fork", entryId=fork_at)["cancelled"])
                    fork = pi.send("get_state")["sessionId"]
                    self.assertEqual(wait_for_result(results, {"load", "refresh"}, fork, CONSERVATIVE_ON), CONSERVATIVE_ON)
                    self.assertEqual([(True, None, b"")], status.roots)
                offset = len(results.read_text().splitlines())
                with pi_process(directory, env, [reader, entry], session_file) as pi:
                    self.assertEqual(wait_for_result(results, {"load", "refresh"}, root_id, expected, after=offset), expected)
                root_state.unlink()
                offset = len(results.read_text().splitlines())
                with pi_process(directory, env, [reader, entry], session_file) as pi:
                    self.assertEqual(wait_for_result(results, {"load", "refresh"}, root_id, CONSERVATIVE_ON, after=offset), CONSERVATIVE_ON)
                    pi.prompt("a resumed transcript cannot take a fresh root")
                    pi.settled()
                self.assertEqual([(True, None, b"")], status.roots)
                self.assertEqual(1, len(status.chats))
                self.assertEqual(baseline, ordinary.snapshot())

    def test_confirmed_escalation_guards_the_original_and_auxiliary_transports(self):
        with tempfile.TemporaryDirectory(prefix="air-pi-escalate-") as scratch:
            directory = Path(scratch)
            entry = directory / "installed.mjs"
            entry.write_bytes(extension_source())
            fixtures = [entry, ROOT / "sensitivity-reader-fixture.mjs"]
            agent = directory / "agent"
            agent.mkdir()
            (agent / "settings.json").write_text(json.dumps({"retry": {"enabled": False},
                "compaction": {"enabled": False, "keepRecentTokens": 1}}))
            bindings = directory / "bindings.json"
            def publish(*rows):
                protected_write(bindings, json.dumps({"version": 1, "bindings": rows}))
            publish()
            for name, proof in [("read", PROOF), ("escalate", ESCALATE), ("infer", INFER)]:
                protected_write(directory / name, proof)
            saved = directory / "session.jsonl"
            other = directory / "unrelated.jsonl"
            with ScopedStatus(directory).running() as status, FakeRouter().running() as ordinary:
                ticket_reads = []
                class TicketCapture(RouterHandler):
                    def do_GET(self):
                        if self.path.startswith("/admin/tickets/"):
                            ticket_reads.append(self.path)
                        super().do_GET()
                    def do_DELETE(self):
                        ticket_reads.append(self.path)
                        self.send_error(404)
                ordinary.RequestHandlerClass = TicketCapture
                env = {"PI_AIR_OTHER_FIXTURE_URL": f"http://127.0.0.1:{ordinary.server_port}/v1", "HOME": scratch, "PATH": os.environ["PATH"], "PI_OFFLINE": "1", "PI_CODING_AGENT_DIR": str(agent),
                       "PI_AIR_SENSITIVITY_FIXTURE_RESULTS": str(directory / "results"),
                       "PI_AIR_BASE_URL": f"http://127.0.0.1:{ordinary.server_port}/v1", "AIR_API_KEY": "ordinary-key",
                       "PI_AIR_SENSITIVITY_BINDINGS_FILE": str(bindings)}
                def start(path):
                    return pi_process(directory, env, fixtures, path, enable_tool=True)
                def notice(pi, command, part):
                    index = len(pi.seen)
                    response = pi.prompt(command)
                    if command.split()[0] in ("/sensitive", "/sensitivity"):
                        self.assertEqual(response["disposition"], "handled")
                    def match(event):
                        return event.get("method") == "notify" and part in event.get("message", "")
                    if not any(match(event) for event in pi.seen[index:]):
                        pi.wait(match)
                def prompt(pi, text):
                    pi.prompt(text)
                    pi.settled()
                with start(saved) as pi:
                    prompt(pi, "seed first")
                    prompt(pi, "seed second")
                    session = pi.send("get_state")["sessionId"]
                row = {"sessionId": session, "sessionFile": str(saved), "origin": f"https://127.0.0.1:{status.server_port}",
                       "group": GROUP, "readProofFile": str(directory / "read"), "caFile": str(status.certificate)}
                with start(saved) as pi:
                    notice(pi, "/sensitive on", "AIR can use trusted routes only.")
                    self.assertEqual([], status.mutations)
                    publish(row)
                    notice(pi, "/sensitivity on", "No separate escalation proof")
                    notice(pi, "/sensitive off", "Dependent AIR inference is blocked")
                    self.assertEqual([], status.mutations)
                    prompt(pi, "blocked before confirmation")
                    self.assertEqual(2, len(ordinary.snapshot()))
                row["escalateProofFile"] = str(directory / "escalate")
                row["inferenceProofFile"] = str(directory / "infer")
                publish(row)
                with start(saved) as pi:
                    status.fail = "stale"
                    notice(pi, "/sensitivity sensitive", "revision changed")
                    pi.prompt("/fixture-read-sensitivity guarded-after-refusal")
                    self.assertEqual(wait_for_result(Path(env["PI_AIR_SENSITIVITY_FIXTURE_RESULTS"]),
                        {"guarded-after-refusal"}, session), CONSERVATIVE_ON)
                    notice(pi, "/fixture-sensitivity-auxiliary", "error")
                    response = pi.request("compact")
                    pi.wait(lambda event: event.get("id") == response and event["type"] == "response")
                    prompt(pi, "blocked after stale revision")
                    self.assertEqual([], status.chats)
                    self.assertEqual(2, len(ordinary.snapshot()))
                    pi.send("set_model", provider="fixture-commercial", modelId="outside")
                    notice(pi, "guarded outside prompt", "requires the bound AIR provider")
                    response = pi.request("compact")
                    pi.wait(lambda event: event.get("id") == response and event["type"] == "response")
                    self.assertEqual(2, len(ordinary.snapshot()))
                    pi.model(MODELS[0])
                    status.fail = "lost"
                    notice(pi, "/sensitivity on", "did not confirm")
                legacy_pending = directory / "pre-store-escalation.jsonl"
                entries = [json.loads(line) for line in saved.read_text().splitlines()]
                for entry in entries:
                    if entry.get("customType") == "air-sensitivity-required-v1":
                        entry["data"].pop("observation", None)
                        if pending := entry["data"].get("pending"):
                            pending.pop("store", None)
                legacy_pending.write_text("".join(json.dumps(entry) + "\n" for entry in entries))
                publish({**row, "sessionFile": str(legacy_pending)})
                with start(legacy_pending) as pi:
                    count = len(status.mutations)
                    notice(pi, "/sensitive on", "unresolved escalation predates policy store identification")
                    self.assertEqual(count, len(status.mutations))
                    prompt(pi, "legacy unresolved escalation blocks inference")
                    self.assertEqual([], status.chats)
                    self.assertEqual(2, len(ordinary.snapshot()))
                publish(row)
                with start(saved) as pi:
                    prompt(pi, "blocked across restart after lost acknowledgment")
                    self.assertEqual([], status.chats)
                    mutations_before_replay = list(status.mutations)
                    status.fail = None
                    status.store = OTHER_STORE
                    notice(pi, "/sensitive on", "AIR sensitivity: on for this Pi session.")
                    self.assertEqual(mutations_before_replay, status.mutations)
                    status.store = STORE
                    notice(pi, "/sensitive on", "confirmed sensitive at policy revision 12")
                    self.assertEqual(status.mutations[-2], status.mutations[-1])
                    self.assertTrue(all(valid and group == GROUP for valid, group, _ in status.mutations))
                    notice(pi, "/sensitivity", "on (policy revision 12)")
                    self.assertEqual([], status.chats)
                    prompt(pi, "private ordinary")
                    notice(pi, "/fixture-sensitivity-auxiliary", "stop")
                    pi.send("compact")
                    self.assertTrue(all(valid and group == GROUP for valid, group, _, _ in status.chats))
                    self.assertIn(session, [thread for _, _, thread, _ in status.chats])
                    before = len(status.chats)
                    notice(pi, "/fixture-sensitivity-auxiliary foreign", "error")
                    self.assertEqual(before, len(status.chats))
                    self.assertNotIn("fixture-auxiliary", [thread for _, _, thread, _ in status.chats])
                    self.assertTrue(any("context summarization assistant" in json.dumps(body)
                                        for _, _, _, body in status.chats))
                    self.assertEqual(2, len(ordinary.snapshot()))
                    before = len(status.chats)
                    publish({key: value for key, value in row.items() if key != "inferenceProofFile"})
                    notice(pi, "/sensitivity on", "This binding grants control only")
                    prompt(pi, "control only cannot route")
                    self.assertEqual(before, len(status.chats))
                    publish()
                    prompt(pi, "no fallback on lost binding")
                    self.assertEqual(before, len(status.chats))
                    self.assertEqual(2, len(ordinary.snapshot()))
                    publish(row)
                    mutations = list(status.mutations)
                    status.intent_result = "refused"
                    notice(pi, "/sensitive off", "AIR refused the request for human approval.")
                    status.intent_result = "unmatched"
                    notice(pi, "/sensitivity off", "AIR returned an unmatched approval receipt.")
                    status.intent_result = "lost"
                    notice(pi, "/sensitive off", "AIR did not confirm receipt of the request.")
                    self.assertEqual([status.intents[0]] * 3, status.intents)
                    self.assertEqual((True, GROUP, {"operation": status.intents[0][2]["operation"],
                        "expectedRevision": 12, "sensitive": False}), status.intents[0])
                    self.assertEqual(mutations, status.mutations)
                    self.assertEqual((12, True, "confirmed"), status.status)
                    self.assertEqual(before, len(status.chats))
                with start(saved) as pi:
                    status.intent_result = None
                    notice(pi, "/sensitive off", "AIR accepted the request for separate human approval.")
                    self.assertEqual([status.intents[0]] * 4, status.intents)
                    notice(pi, "/sensitive", "on (policy revision 12)")
                    before = len(status.chats)
                    for store, revision in ((None, 13), (OTHER_STORE, 13), (STORE, 11), (STORE, 12)):
                        with self.subTest(store=store, revision=revision):
                            status.store = store
                            status.status = (revision, False, "confirmed")
                            notice(pi, "/sensitivity off", "AIR sensitivity: on for this Pi session.")
                            prompt(pi, "unverified lowering")
                            self.assertEqual(before, len(status.chats))
                    results = directory / "results"
                    offset = len(results.read_text().splitlines())
                    status.status = (13, False, "confirmed")
                    self.assertEqual(wait_for_result(results, {"refresh"}, session,
                        {"sensitivity": "insensitive", "revision": 13}, after=offset),
                        {"sensitivity": "insensitive", "revision": 13})
                    notice(pi, "/sensitive off", "Already off.")
                    self.assertEqual([status.intents[0]] * 4, status.intents)
                    self.assertEqual(mutations, status.mutations)
                    prompt(pi, "private routing after approved change")
                    self.assertEqual(before + 1, len(status.chats))
                    valid, group, thread, _ = status.chats[-1]
                    self.assertEqual((True, GROUP, session), (valid, group, thread))
                    self.assertEqual(2, len(ordinary.snapshot()))
                publish()
                with start(other) as pi:
                    prompt(pi, "independent session")
                    self.assertEqual(3, len(ordinary.snapshot()))
                    other_session = pi.send("get_state")["sessionId"]
                    publish({**row, "sessionId": other_session, "sessionFile": str(other)})
                    status.status = (20, False, "confirmed")
                    status.call_tool = True
                    status.fail = "stale"
                    before = len(status.chats)
                    prompt(pi, "call sensitivity tool")
                    self.assertEqual(before + 1, len(status.chats))
                    self.assertEqual([], ticket_reads)
                    self.assertEqual(20, status.mutations[-1][2]["expectedRevision"])
                    self.assertTrue(any(tool["function"]["name"] == "set_thread_sensitivity"
                                        for tool in status.chats[-1][3]["tools"]))
                    self.assertEqual(3, len(ordinary.snapshot()))

                    # A held observation from this file must not submit a mutation after switching sessions.
                    before = len(status.mutations)
                    while not status.requests.empty():
                        status.requests.get_nowait()
                    status.hold.clear()
                    pi.request("prompt", message="/sensitivity on")
                    self.assertEqual(status.requests.get(timeout=5), ("/admin/status", True, GROUP))
                    try:
                        self.assertFalse(pi.send("switch_session", sessionPath=str(saved))["cancelled"])
                    finally:
                        status.hold.set()
                    self.assertEqual(session, pi.send("get_state")["sessionId"])
                    self.assertEqual(before, len(status.mutations))

    def test_protected_cost_uses_only_the_bound_ticket_reader(self):
        with tempfile.TemporaryDirectory(prefix="air-pi-protected-cost-") as scratch:
            directory = Path(scratch)
            entry = directory / "installed.mjs"
            entry.write_bytes(extension_source())
            agent = directory / "agent"
            agent.mkdir()
            (agent / "settings.json").write_text(json.dumps({"retry": {"enabled": False}, "compaction": {"enabled": False}}))
            capabilities = directory / "wire.json"
            capabilities.write_text('{"engines":{}}')
            bindings = directory / "bindings.json"
            read_proof = directory / "read"
            inference_proof = directory / "infer"
            escalation_proof = directory / "change"
            protected_write(read_proof, PROOF)
            protected_write(inference_proof, INFER)
            protected_write(escalation_proof, ESCALATE)
            saved = directory / "session.jsonl"

            def publish(*rows):
                protected_write(bindings, json.dumps({"version": 1, "bindings": rows}))

            publish()
            with (ScopedStatus(directory).running() as status, ScopedStatus(directory, status.tls).running() as foreign,
                  FakeRouter().running() as ordinary):
                ordinary_reads = []

                class TicketCapture(RouterHandler):
                    def do_GET(self):
                        if self.path.startswith("/admin/tickets/"):
                            ordinary_reads.append(self.path)
                        super().do_GET()

                ordinary.RequestHandlerClass = TicketCapture
                ordinary_origin = f"http://127.0.0.1:{ordinary.server_port}"
                foreign_origin = f"https://127.0.0.1:{foreign.server_port}"
                status.redirect_receipt = foreign_origin + "/admin/tickets/foreign"
                env = {"PATH": os.environ["PATH"], "PI_OFFLINE": "1", "PI_CODING_AGENT_DIR": str(agent),
                       "PI_AIR_BASE_URL": ordinary_origin + "/v1", "AIR_API_KEY": "ordinary-key",
                       "PI_AIR_WIRE_CAPABILITIES_FILE": str(capabilities), "PI_AIR_SENSITIVITY_BINDINGS_FILE": str(bindings)}

                def send(pi, text):
                    pi.prompt(text)
                    pi.settled()

                with pi_process(directory, env, [entry], saved) as pi:
                    send(pi, "create fixture session")
                    session = pi.send("get_state")["sessionId"]
                row = {"sessionId": session, "sessionFile": str(saved), "origin": f"https://127.0.0.1:{status.server_port}",
                       "group": GROUP, "readProofFile": str(read_proof), "inferenceProofFile": str(inference_proof),
                       "caFile": str(status.certificate), "escalateProofFile": str(escalation_proof)}

                def change_binding(fault):
                    if fault == "rebound":
                        publish({**row, "origin": foreign_origin})
                    elif fault in {"changed-inference", "rotate-inference-on-read"}:
                        protected_write(inference_proof, "C" * 43)
                    elif fault == "change-role-on-read":
                        protected_write(escalation_proof, PROOF)
                    else:
                        protected_write(read_proof, "C" * 43)

                status.change_binding = change_binding
                publish(row)
                scenarios = ("available", "reused-ticket", "local", "local-never-sent", "local-contradiction", "wrong-group",
                             "wrong-thread", "wrong-ticket", "wrong-attempt", "cancelled", "denied", "redirect",
                             "rebound", "changed-proof", "changed-inference", "rotate-on-read",
                             "rotate-inference-on-read", "change-role-on-read")
                known = ("available", "reused-ticket", "local", "local-never-sent")
                unpriced = len(scenarios) - len(known)
                with pi_process(directory, env, [entry], saved, enable_tool=True) as pi:
                    for scenario in scenarios:
                        status.cost_scenario = scenario
                        index = len(pi.seen)
                        send(pi, "protected fixture " + scenario)
                        notices = [event.get("message", "") for event in pi.seen[index:] if event.get("method") == "notify"]
                        self.assertEqual(scenario not in known,
                                         any("could not attribute a cost" in notice for notice in notices))
                        publish(row)
                        protected_write(read_proof, PROOF)
                        protected_write(inference_proof, INFER)
                        protected_write(escalation_proof, ESCALATE)
                    # The agent's protected tool result is followed by another protected stream.
                    status.call_tool = True
                    status.cost_scenario = "tool-then-local"
                    send(pi, "protected tool and continuation")
                    self.assertAlmostEqual(0.085, pi.send("get_session_stats")["cost"])
                stored_entries = [record for line in saved.read_text().splitlines()
                                  if (record := json.loads(line)).get("message", {}).get("role") == "assistant"]
                stored = [record["message"] for record in stored_entries[-(len(scenarios)+2):]]
                self.assertEqual([0.027, 0.031, 0, 0] + [0] * unpriced + [0.027, 0],
                                 [message["usage"]["cost"]["total"] for message in stored])
                details = [next(diagnostic["details"] for diagnostic in message["diagnostics"] if diagnostic["type"] == "air-cost")
                           for message in stored]
                self.assertEqual(["provider_reported", "provider_reported", "local", "local"] + ["unknown"] * unpriced +
                                 ["provider_reported", "local"], [detail["kind"] for detail in details])
                self.assertEqual(details[0]["ticket"], details[1]["ticket"])
                self.assertEqual([f"{1:032x}", f"{2:032x}"], [item["attempt"] for item in details[:2]])
                self.assertEqual(len(details), len({uuid.UUID(item["invocation"]) for item in details}))
                self.assertEqual(0, details[2]["amount"])
                no_read = ("wrong-group", "rebound", "changed-proof", "changed-inference")
                read_indices = [index for index, fault in enumerate(scenarios, 1) if fault not in no_read]
                read_indices += [len(scenarios) + 1, len(scenarios) + 2]
                self.assertEqual([(f"/admin/tickets/t{(1 if index == 2 else index):08x}-1234", True, GROUP)
                                  for index in read_indices], status.cost_reads)
                self.assertEqual("tool", status.chats[-1][3]["messages"][-1]["role"])
                self.assertEqual([], ordinary_reads)
                self.assertEqual([], foreign.cost_reads)
                self.assertTrue(foreign.requests.empty())
                self.assertEqual(1, len(ordinary.snapshot()))
                self.assertEqual(len(scenarios) + 2, len(status.chats))

                def displayed_cost(pi, text):
                    index = len(pi.seen)
                    self.assertEqual("handled", pi.prompt("/air-cost")["disposition"])
                    match = lambda event: event.get("method") == "notify" and event.get("message") == text
                    if not any(match(event) for event in pi.seen[index:]):
                        pi.wait(match)

                with pi_process(directory, env, [entry], saved) as pi:
                    self.assertAlmostEqual(0.085, pi.send("get_session_stats")["cost"])
                    displayed_cost(pi, f"AIR known subtotal $0.085000 · {unpriced} unpriced requests · all saved branches in this session")
                # A copied assistant entry repeats the same invocation, unlike a distinct request with a reused ticket.
                original = stored_entries[-(len(scenarios)+2)]
                duplicate = {**original, "id": "c0fefeed"}

                def saved_receipt(entry_id, *, legacy=False, **fields):
                    entry = json.loads(json.dumps({**original, "id": entry_id}))
                    receipt = next(item["details"] for item in entry["message"]["diagnostics"] if item["type"] == "air-cost")
                    receipt.update(fields)
                    if legacy:
                        del receipt["invocation"]
                    else:
                        receipt["invocation"] = str(uuid.uuid4())
                    return entry

                large = saved_receipt("c0fefeee", amount=9_007_199_254_740_991, kind="estimate")
                fraction = saved_receipt("c0fefee1", amount=0.125)
                legacy_attempt = saved_receipt("c0fefee2", legacy=True, attempt="a" * 32, amount=2)
                legacy_copy = {**legacy_attempt, "id": "c0fefee3"}
                legacy_ordinary = saved_receipt("c0fefee4", legacy=True, attempt=details[0]["ticket"], amount=3)
                legacy_reused = saved_receipt("c0fefee5", legacy=True, attempt=details[0]["ticket"], amount=4)
                with saved.open("a") as transcript:
                    for record in (duplicate, large, fraction, legacy_attempt, legacy_copy, legacy_ordinary, legacy_reused):
                        transcript.write(json.dumps(record) + "\n")
                with pi_process(directory, env, [entry], saved) as pi:
                    displayed_cost(pi, f"AIR known subtotal $9007199254.826000125 (includes $9007199254.740991 estimated)"
                                       f" · {unpriced} unpriced requests · all saved branches in this session")
                self.assertEqual(len(scenarios) + 2, len(status.chats))
                self.assertEqual(len(read_indices), len(status.cost_reads))

    def test_protected_cost_records_dispatch_without_response_headers(self):
        with tempfile.TemporaryDirectory(prefix="air-pi-cost-dispatch-") as scratch:
            directory = Path(scratch)
            entry = directory / "installed.mjs"
            entry.write_bytes(extension_source())
            agent = directory / "agent"
            agent.mkdir()
            (agent / "settings.json").write_text(json.dumps({"retry": {"enabled": False}, "compaction": {"enabled": False}}))
            bindings = directory / "bindings.json"
            protected_write(bindings, json.dumps({"version": 1, "bindings": []}))
            for name, proof in [("read", PROOF), ("infer", INFER)]:
                protected_write(directory / name, proof)
            saved = directory / "session.jsonl"
            with ScopedStatus(directory).running() as status, FakeRouter().running() as ordinary:
                env = {"HOME": scratch, "PATH": os.environ["PATH"], "PI_OFFLINE": "1", "PI_CODING_AGENT_DIR": str(agent),
                       "PI_AIR_BASE_URL": f"http://127.0.0.1:{ordinary.server_port}/v1",
                       "PI_AIR_SENSITIVITY_BINDINGS_FILE": str(bindings)}
                with pi_process(directory, env, [entry], saved) as pi:
                    pi.prompt("Save this fixture transcript")
                    pi.settled()
                    session = pi.send("get_state")["sessionId"]
                    row = {"sessionId": session, "sessionFile": str(saved),
                           "origin": f"https://127.0.0.1:{status.server_port}", "group": GROUP,
                           "readProofFile": str(directory / "read"), "inferenceProofFile": str(directory / "infer"),
                           "caFile": str(status.certificate)}
                    protected_write(bindings, json.dumps({"version": 1, "bindings": [row]}))

                    status.cost_scenario = "lost-headers"
                    pi.prompt("Connection closes before headers")
                    pi.settled()
                    self.assertTrue(status.chat_dispatch.is_set())
                    status.chat_dispatch.clear()

                    status.cost_scenario = "abort-before-headers"
                    index = len(pi.seen)
                    pi.prompt("Cancel while protected headers are pending")
                    self.assertTrue(status.chat_dispatch.wait(5))
                    try:
                        pi.send("abort")
                    finally:
                        status.hold_chat.set()
                    if not any(event["type"] == "agent_settled" for event in pi.seen[index:]):
                        pi.settled()

                    (directory / "infer").unlink()
                    pi.prompt("Local refusal before opening protected transport")
                    pi.settled()
                rows = [record for line in saved.read_text().splitlines()
                        if (record := json.loads(line)).get("message", {}).get("role") == "assistant"][-3:]
                diagnostics = [[item["details"] for item in record["message"].get("diagnostics", []) if item["type"] == "air-cost"]
                               for record in rows]
                self.assertEqual([1, 1, 0], [len(items) for items in diagnostics])
                ambiguous = [items[0] for items in diagnostics if items]
                self.assertEqual(2, len({uuid.UUID(item["invocation"]) for item in ambiguous}))
                self.assertTrue(all(item["kind"] == "unknown" and "ticket" not in item and "amount" not in item
                                    for item in ambiguous))
                with saved.open("a") as transcript:
                    transcript.write(json.dumps({**rows[0], "id": "c0fefeed"}) + "\n")
                with pi_process(directory, env, [entry], saved) as pi:
                    self.assertEqual(0, pi.send("get_session_stats")["cost"])
                    index = len(pi.seen)
                    self.assertEqual("handled", pi.prompt("/air-cost")["disposition"])
                    match = lambda event: event.get("method") == "notify" and "2 unpriced requests" in event.get("message", "")
                    if not any(match(event) for event in pi.seen[index:]):
                        pi.wait(match)
                self.assertEqual(2, len(status.chats))
                self.assertEqual([], status.cost_reads)
                self.assertEqual(1, len(ordinary.snapshot()))

    def test_scoped_read_current_session_in_both_load_orders(self):
        for order in ("reader-first", "air-first"):
            with self.subTest(order=order), tempfile.TemporaryDirectory(prefix="air-pi-sensitivity-") as directory:
                self.exercise(Path(directory), order)

    def exercise(self, directory, order):
        session_file = directory / "approved.jsonl"
        unbound_file = directory / "unbound.jsonl"
        bindings = directory / "bindings.json"
        protected_write(bindings, json.dumps({"version": 1, "bindings": []}))
        proof_file = directory / "read-proof"
        protected_write(proof_file, PROOF + "\n")
        results = directory / "results.jsonl"
        entry = directory / "installed-air.mjs"
        entry.write_bytes(extension_source())
        reader = ROOT / "sensitivity-reader-fixture.mjs"
        agent_dir = directory / "agent"
        agent_dir.mkdir()
        (agent_dir / "settings.json").write_text(json.dumps({"retry": {"enabled": False}, "compaction": {"enabled": False}}))

        with ScopedStatus(directory).running() as status, FakeRouter(numeric=True).running() as inference:
            env = {"HOME": str(directory), "PATH": os.environ["PATH"], "PI_OFFLINE": "1", "PI_CODING_AGENT_DIR": str(agent_dir),
                   "PI_AIR_BASE_URL": f"http://127.0.0.1:{inference.server_port}/v1", "AIR_API_KEY": "ordinary-fixture-key",
                   "PI_AIR_NUMERIC_CONTEXT_PREVIEW": "1",
                   "PI_AIR_SENSITIVITY_BINDINGS_FILE": str(bindings), "PI_AIR_SENSITIVITY_FIXTURE_RESULTS": str(results)}

            def seed(path):
                with pi_process(directory, env, [entry], path) as pi:
                    pi.prompt("saved fixture turn")
                    pi.settled()
                    state = pi.send("get_state")
                    self.assertEqual(Path(state["sessionFile"]), path)
                    persisted = json.loads(path.read_text().splitlines()[0])
                    self.assertEqual(state["sessionId"], persisted["id"])
                    return state["sessionId"]

            session = seed(session_file)
            unbound = seed(unbound_file)
            baseline_posts = len(inference.snapshot())
            binding = {"sessionId": session, "sessionFile": str(session_file), "origin": f"https://127.0.0.1:{status.server_port}",
                       "group": GROUP, "readProofFile": str(proof_file), "caFile": str(status.certificate)}

            def publish(row):
                protected_write(bindings, json.dumps({"version": 1, "bindings": [row]}))

            publish(binding)
            original_bindings = bindings.read_bytes()
            extensions = [reader, entry] if order == "reader-first" else [entry, reader]
            status.store = None
            with pi_process(directory, env, extensions, session_file) as pi:
                state = pi.send("get_state")
                self.assertEqual(state["sessionId"], session)
                self.assertEqual(Path(state["sessionFile"]), session_file)
                commands = pi.send("get_commands")["commands"]
                for command in ("sensitive", "sensitivity"):
                    self.assertEqual(sum(row["name"] == command for row in commands), 1)

                def display(expected, command="/sensitivity"):
                    before = len(pi.seen)
                    posts = len(inference.snapshot())
                    self.assertEqual(pi.prompt(command)["disposition"], "handled")
                    def matches(event):
                        return event.get("method") == "notify" and event.get("message") == expected
                    if not any(matches(event) for event in pi.seen[before:]):
                        pi.wait(matches)
                    self.assertEqual(len(inference.snapshot()), posts)

                insensitive = {"sensitivity": "insensitive", "revision": 11}
                sensitive = {"sensitivity": "sensitive", "revision": 12}
                self.assertEqual(wait_for_result(results, {"load", "refresh"}, session, insensitive), insensitive)
                self.assertEqual(status.requests.get(timeout=5), ("/admin/status", True, GROUP))
                scope = "Applies to the AIR policy group bound to this Pi session."
                for command in ("/sensitive", "/sensitivity"):
                    display(f"AIR sensitivity: off (policy revision 11). {scope}", command)
                    offset = len(results.read_text().splitlines())
                    display(f"AIR sensitivity: off (policy revision 11). {scope} Already off.", command + " off")
                    self.assertEqual(wait_for_result(results, {"refresh"}, session, insensitive, after=offset), insensitive)
                self.assertEqual([], status.mutations)
                self.assertEqual([], status.intents)
                self.assertEqual([], status.chats)
                # Read-only control cannot authorize the first inference, even before a status read has finished.
                pi.prompt("no ordinary inference on a bound session")
                pi.settled()
                self.assertEqual(baseline_posts, len(inference.snapshot()))
                self.assertEqual(bindings.read_bytes(), original_bindings)

                def read(label, expected, source=session):
                    pi.prompt("/fixture-read-sensitivity " + label)
                    self.assertEqual(wait_for_result(results, {label}, source), expected)

                status.store = STORE
                status.status = (12, True, "confirmed")
                read("changed", sensitive)
                display("AIR sensitivity: on (policy revision 12). Applies to the AIR policy group bound to this Pi session.")
                rotated = directory / "rotated-read-proof"
                protected_write(rotated, PROOF)
                publish({**binding, "readProofFile": str(rotated)})
                status.status = (11, False, "confirmed")
                read("stale-after-proof-path-rotation", CONSERVATIVE_ON)
                publish(binding)
                status.status = (11, False, "confirmed")
                read("stale", CONSERVATIVE_ON)
                status.status = (12, False, "confirmed")
                read("conflict", CONSERVATIVE_ON)
                status.store = None
                status.status = (13, True, "confirmed")
                read("store-identity-removed", CONSERVATIVE_ON)
                status.store = STORE
                status.status = (13, False, "pending")
                read("pending", CONSERVATIVE_ON)
                self.assertEqual("s: y", sensitivity_footer(pi))
                display("AIR sensitivity: on for this Pi session. AIR has not confirmed the group policy.")
                status.status = None
                read("legacy-status", CONSERVATIVE_ON)
                status.status = (12, True, "confirmed")
                while not status.requests.empty():
                    status.requests.get_nowait()
                publish({key: value for key, value in binding.items() if key != "caFile"})
                read("untrusted-certificate", CONSERVATIVE_ON)
                self.assertTrue(status.requests.empty())
                publish({**binding, "group": "b" * 32})
                read("wrong-group", CONSERVATIVE_ON)
                self.assertTrue(status.requests.empty())
                publish(binding)
                pi.prompt("/fixture-read-other-sensitivity " + unbound)
                self.assertEqual(wait_for_result(results, {"other"}, unbound), UNKNOWN)
                self.assertTrue(status.requests.empty())

                sampled = {"sensitivity": "insensitive", "revision": 13}
                sensitive = {"sensitivity": "sensitive", "revision": 14}
                status.status = (13, False, "confirmed")
                status.hold.clear()
                pi.prompt("/fixture-read-sensitivity earlier-sample")
                self.assertEqual(status.requests.get(timeout=5), ("/admin/status", True, GROUP))
                status.status = (14, True, "confirmed")
                pi.prompt("/fixture-read-sensitivity after-change")
                self.assertTrue(status.requests.empty())
                self.assertNotIn("after-change", results.read_text())
                status.hold.set()
                self.assertEqual(wait_for_result(results, {"after-change"}, session), sensitive)
                self.assertEqual(status.requests.get(timeout=5), ("/admin/status", True, GROUP))
                replies = [json.loads(line) for line in results.read_text().splitlines()]
                race = [(row["label"], row["result"], row["presented"]) for row in replies
                        if row["label"] in {"earlier-sample", "after-change"}]
                self.assertEqual(race, [("earlier-sample", sampled, False), ("after-change", sensitive, True)])

                status.hold.clear()
                pi.prompt("/fixture-read-sensitivity held")
                self.assertEqual(status.requests.get(timeout=5), ("/admin/status", True, GROUP))
                pi.prompt("/fixture-read-sensitivity read-in-flight")
                self.assertTrue(status.requests.empty())
                self.assertFalse(pi.send("switch_session", sessionPath=str(unbound_file))["cancelled"])
                self.assertEqual(wait_for_result(results, {"held"}, session), UNKNOWN)
                self.assertEqual(wait_for_result(results, {"read-in-flight"}, session), UNKNOWN)
                status.hold.set()
                read("unbound", SESSION_OFF, unbound)
                for index, command in enumerate(("/sensitive", "/sensitivity")):
                    display("AIR sensitivity: off for this Pi session.", command)
                    display("AIR sensitivity: on for this Pi session. AIR can use trusted routes only.", command + " on")
                    read("unbound-on-" + command, {**SESSION_ON, "revision": 2 + index * 2}, unbound)
                    pi.prompt("sensitive query must stay inside this process")
                    pi.settled()
                    self.assertEqual(baseline_posts, len(inference.snapshot()))
                    display("AIR sensitivity: off for this Pi session.", command + " off")
                    read("unbound-off-" + command, {**SESSION_OFF, "revision": 3 + index * 2}, unbound)
                self.assertTrue(status.requests.empty())
                self.assertEqual([], status.mutations)
                self.assertEqual([], status.intents)
                self.assertEqual([], status.chats)
                self.assertEqual(baseline_posts, len(inference.snapshot()))
                self.assertFalse(pi.send("switch_session", sessionPath=str(session_file))["cancelled"])
                self.assertEqual(wait_for_result(results, {"load", "refresh"}, session, sensitive), sensitive)
                read("restored", sensitive)
                self.assertEqual(status.requests.get(timeout=5), ("/admin/status", True, GROUP))
                while not status.requests.empty():
                    status.requests.get_nowait()
                entries = [json.loads(line) for line in session_file.read_text().splitlines()]
                fork_at = next(entry["id"] for entry in reversed(entries) if entry.get("message", {}).get("role") == "user")
                self.assertFalse(pi.send("fork", entryId=fork_at)["cancelled"])
                forked = pi.send("get_state")["sessionId"]
                self.assertNotEqual(forked, session)
                read("fork", CONSERVATIVE_ON, forked)
                self.assertTrue(status.requests.empty())

            publish({**binding, "readProofFile": str(rotated)})
            status.status = (13, False, "confirmed")
            with pi_process(directory, env, extensions, session_file) as pi:
                pi.prompt("/fixture-read-sensitivity stale-after-reload")
                self.assertEqual(wait_for_result(results, {"stale-after-reload"}, session), CONSERVATIVE_ON)
                status.status = (14, False, "confirmed")
                pi.prompt("/fixture-read-sensitivity conflict-after-reload")
                self.assertEqual(wait_for_result(results, {"conflict-after-reload"}, session), CONSERVATIVE_ON)


if __name__ == "__main__":
    unittest.main()
