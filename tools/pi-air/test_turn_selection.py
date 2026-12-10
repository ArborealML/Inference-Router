"""Check AIR turn selection with the installed Pi and a loopback router fixture."""
from contextlib import contextmanager
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
from queue import Empty, Queue
import subprocess
import tempfile
import threading
import time
import unittest
from uuid import uuid4


ROOT = Path(__file__).resolve().parent
WINDOWS = {"compact": 8192, "narrow": 32768, "standard": 65536, "wide": 131072}
MODELS = ["hy4.fixture", "qwen.fixture", "child.fixture", "mixed.fixture", "qwen-3.8-27b"]
DEEPSEEK = "deepseek-v4.1-flash-1017-maya-xs-v2"
FIXTURE_CAPABILITIES = {
    "maya": {"dialect": "llama", "models": {
        "qwen-3.8-27b": {"templateReasoningEfforts": ["low", "medium", "xhigh"]},
    }},
    "strata": {"dialect": "llama"},
    "hyper_classic": {"dialect": "hyper"},
}
EFFORT_TOOLS = "Call two tools and retry the continuation"
EFFORT_HISTORY = {"maya": {"dialect": "llama", "models": {DEEPSEEK: {"effortHistory": "deepseek-v1"}}}}

LARGE_PROMPT = "Large input " + "x" * 35000
CAP_PROMPT = "Start capped turn"
CAP_FIT_PROMPT = "Near window with cap " + "x" * 26000
THRESHOLD_PROMPT = "Cross only the pending threshold " + "x" * 16000
HELD_PROMPTS = {"start Hy4", "interrupt Hy4", "independent child", "start Hy4 compact",
                "mixed default turn", LARGE_PROMPT, CAP_PROMPT, THRESHOLD_PROMPT, "hold through abort"}


def message_text(content):
    if isinstance(content, str):
        return content
    return "".join(part["text"] for part in content if part["type"] == "text")


def context_records(session):
    return [entry["data"] for entry in map(json.loads, session.read_text().splitlines())
            if entry.get("customType") == "air-context"]


class FakeRouter(ThreadingHTTPServer):
    def __init__(self, retry_summaries=False, numeric=False, parallel_tiers=False, tool_runs=False, *, port=0, handler=None):
        super().__init__(("127.0.0.1", port), handler or RouterHandler)
        self.instance = "fixture"
        self.posts = []
        self.lock = threading.Lock()
        self.stop_feed = threading.Event()
        self.held_response_started = threading.Event()
        self.release_held_response = threading.Event()
        self.held_abort_started = threading.Event()
        self.release_held_abort = threading.Event()
        self.tool_runs = tool_runs
        self.reject_next_run_open = False
        self.reject_next_run_end = False
        self.opened_runs = Queue()
        self.ended_runs = Queue()
        self.run_end_attempts = Queue()
        self.release_run_open = threading.Event()
        self.release_run_open.set()
        self.retry_summaries = retry_summaries
        self.numeric = numeric
        self.parallel_tiers = parallel_tiers
        self.engines_override = None
        self.catalog_status = 200
        self.status_engines = []
        self.private_catalog = False
        self.ordinary_catalog_read = threading.Event()
        self.private_catalog_read = threading.Event()
        self.private_protocol = None
        self.private_preflights = []

    @contextmanager
    def running(self):
        with self:
            worker = threading.Thread(target=self.serve_forever)
            worker.start()
            try:
                yield self
            finally:
                self.stop_feed.set()
                self.release_held_response.set()
                self.release_held_abort.set()
                self.release_run_open.set()
                self.shutdown()
                worker.join()

    def record(self, request):
        with self.lock:
            self.posts.append(request)
            return sum(post["thread"] == request["thread"] and post["user"] == request["user"]
                       for post in self.posts)

    def snapshot(self):
        with self.lock:
            return list(self.posts)


class RouterHandler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_OPTIONS(self):
        if self.path != "/v1/chat/completions/private":
            self.send_error(404)
            return
        self.server.private_preflights.append((self.path, self.headers.get("Content-Length")))
        self.send_response(204)
        if self.server.private_protocol is not None:
            self.send_header("X-Air-Private-Route-Protocol", self.server.private_protocol)
        self.end_headers()

    def do_GET(self):
        if self.path == "/v1/fixture/held-abort":
            self.server.held_abort_started.set()
            self.server.release_held_abort.wait(10)
            self.send_response(204)
            self.end_headers()
            return
        if self.path.startswith("/admin/events?"):
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.end_headers()
            self.server.stop_feed.wait()
            return
        if self.path == "/admin/catalog/private" and not self.server.private_catalog:
            self.write_response(404, "application/json", b"")
            return
        if self.path in {"/admin/catalog", "/admin/catalog/private"}:
            if self.path.endswith("/private"):
                self.server.private_catalog_read.set()
            else:
                self.server.ordinary_catalog_read.set()
            if self.server.catalog_status != 200:
                self.write_response(self.server.catalog_status, "application/json", b"")
                return
            profiles = [{"Name": name, "MaxContext": window, "MaxSlots": 1}
                        for name, window in WINDOWS.items()]
            if self.server.numeric:
                profiles.extend([{"Name": name, "MaxContext": 1048576, "MaxSlots": slots}
                                 for name, slots in [("large-one", 1), ("large-two", 2)]])
            models = [{"Id": model, "DefaultProfile": "standard", "Aliases": [], "Profiles": profiles}
                      for model in MODELS]
            if self.server.parallel_tiers:
                models[0]["DefaultProfile"] = "256k-4"
                models[0]["Profiles"] = [
                    {"Name": "256k-1", "MaxContext": 262144, "MaxSlots": 1},
                    {"Name": "256k-4", "MaxContext": 262144, "MaxSlots": 4},
                    {"Name": "1m-1", "MaxContext": 1048576, "MaxSlots": 1},
                ]
            headers = {}
            if self.server.numeric:
                headers["X-Air-Context-Protocol"] = "numeric-floor-v1"
            if self.server.tool_runs:
                headers["X-Air-Tool-Run-Protocol"] = "tool-run-v1"
            self.write_response(200, "application/json", json.dumps({
                "Instance": self.server.instance, "Generation": 1, "DefaultModel": MODELS[0],
                "Engines": self.server.engines_override if self.server.engines_override is not None else [
                    {"Name": "maya", "Models": models},
                    {"Name": "hyper_classic", "Models": [
                        {"Id": "mixed.fixture", "DefaultProfile": "wide", "Aliases": [], "Profiles": profiles},
                    ]},
                ],
            }).encode(), headers=headers)
        elif self.path in {"/admin/tickets/cancel-test", "/admin/tickets/fail-test"}:
            cancelled = self.path.endswith("cancel-test")
            state = {"Id": self.path.split("/")[-1], "ThreadId": self.server.snapshot()[-1]["thread"],
                     "State": "Cancelled" if cancelled else "Failed",
                     "ErrorCode": "cancelled" if cancelled else "switch_failed"}
            self.write_response(200, "application/json", json.dumps(state).encode())
        elif self.path == "/admin/status":
            self.write_response(200, "application/json", json.dumps({"Engines": self.server.status_engines}).encode())
        else:
            self.send_error(404)

    def do_POST(self):
        if self.path == "/v1/air/tool-run":
            if not self.server.tool_runs:
                self.send_error(404)
                return
            if self.server.reject_next_run_open:
                self.server.reject_next_run_open = False
                self.send_error(503)
                return
            capability = uuid4().hex
            self.server.opened_runs.put((self.headers["X-Inference-Thread"], capability))
            self.server.release_run_open.wait(10)
            self.send_response(204)
            self.send_header("X-Inference-Tool-Run", capability)
            self.end_headers()
            return
        raw_body = self.rfile.read(int(self.headers["Content-Length"]))
        body = json.loads(raw_body)
        messages = body.get("messages", [])
        summary = any(message["role"] == "system" and
                      message_text(message["content"]).startswith("You are a context summarization assistant.")
                      for message in messages)
        users = [message_text(message["content"]) for message in messages if message["role"] == "user"]
        last_user = users[-1] if users else None
        count = self.server.record({
            "body": body, "raw_body": raw_body, "template": body.get("chat_template_kwargs", {}),
            "progress": body.get("return_progress"), "usage_stats": body.get("stream_options", {}).get("continuous_usage_stats"),
            "path": self.path, "model": body.get("model"), "user": last_user, "users": users,
            "thread": self.headers["X-Inference-Thread"], "profile": self.headers["X-Inference-Profile"],
            "context": self.headers["X-Inference-Required-Context"], "output_limit": body.get("max_tokens"),
            "floor": self.headers["X-Inference-Context"], "priority": self.headers["X-Inference-Priority"],
            "preferred": self.headers["X-Inference-Preferred-Profile"],
            "tool_run": self.headers["X-Inference-Tool-Run"],
            "tool_run_end": self.headers["X-Inference-Tool-Run-End"],
            "has_tool_result": any(message["role"] == "tool" for message in messages), "summary": summary,
        })
        if self.path != "/v1/chat/completions" and not (
                self.path == "/v1/chat/completions/private" and self.server.private_protocol == "private-only-v1"):
            self.send_error(404)
            return
        if self.reply_to_inference(last_user, count):
            return
        if (last_user in {"start Hy4", CAP_PROMPT, EFFORT_TOOLS} and count == 2) or (summary and self.server.retry_summaries and count == 1):
            self.write_response(503, "application/json", b'{"error":{"message":"fixture overloaded"}}')
            return
        if last_user == EFFORT_TOOLS and count == 1:
            delta = {"role": "assistant", "tool_calls": [
                {"index": i, "id": "call_effort_" + str(i), "type": "function",
                 "function": {"name": "fixture_hold", "arguments": json.dumps({"immediate": i == 1})}}
                for i in range(2)
            ]}
            finish = "tool_calls"
        elif last_user in HELD_PROMPTS and count == 1:
            delta = {"role": "assistant", "tool_calls": [{
                "index": 0, "id": "call_fixture", "type": "function",
                "function": {"name": "fixture_hold", "arguments": json.dumps({"holdOnAbort": True})
                             if last_user == "hold through abort" else "{}"},
            }]}
            finish = "tool_calls"
        else:
            delta = {"role": "assistant", "content": "ok"}
            finish = "stop"
        event = {"choices": [{"index": 0, "delta": delta, "finish_reason": finish}]}
        if last_user in {"held speed", "second speed"}:
            rate = 111 if last_user == "held speed" else 222
            event["timings"] = {"prompt_per_second": rate, "predicted_per_second": rate / 10}
        chunk = json.dumps(event).encode()
        tickets = {"held speed": "speed-ticket", "inherited child": "inherited-ticket", "direct registry call": "registry-ticket"}
        self.write_response(200, "text/event-stream", b"data: " + chunk + b"\n\ndata: [DONE]\n\n",
                            ticket={**tickets, "cancel status": "cancel-test", "fail status": "fail-test"}.get(last_user))

    def reply_to_inference(self, _prompt, _count):
        return False

    def do_DELETE(self):
        if self.path != "/v1/air/tool-run" or not self.server.tool_runs:
            self.send_error(404)
            return
        end = (self.headers["X-Inference-Thread"], self.headers["X-Inference-Tool-Run"], self.headers["X-Inference-Tool-Run-End"])
        self.server.run_end_attempts.put(end)
        if self.server.reject_next_run_end:
            self.server.reject_next_run_end = False
            self.send_error(503)
            return
        self.server.ended_runs.put(end)
        self.send_response(204)
        self.end_headers()

    def write_response(self, status, mime, body, ticket=None, headers=None):
        self.send_response(status)
        self.send_header("Content-Type", mime)
        for name, value in (headers or {}).items():
            self.send_header(name, value)
        if ticket:
            self.send_header("X-Inference-Ticket", ticket)
        self.end_headers()
        if ticket:
            self.wfile.flush()
            self.server.held_response_started.set()
            self.server.release_held_response.wait(12)
        self.wfile.write(body)


class Pi:
    def __init__(self, process):
        self.process = process
        self.events = Queue()
        self.seen = []
        self.counter = 0
        self.reader = threading.Thread(target=self.read_events)
        self.reader.start()

    def read_events(self):
        for line in self.process.stdout:
            self.events.put(json.loads(line))
        self.events.put({"type": "fixture_eof"})

    def wait(self, predicate):
        deadline = time.monotonic() + 12
        try:
            while True:
                event = self.events.get(timeout=max(0, deadline - time.monotonic()))
                if event["type"] in {"extension_error", "fixture_eof"}:
                    raise AssertionError(event)
                self.seen.append(event)
                if predicate(event):
                    return event
                if time.monotonic() >= deadline:
                    raise Empty
        except Empty:
            raise AssertionError(f"Pi event timed out. Recent event types: "
                                 f"{[event['type'] for event in self.seen[-20:]]}") from None

    def request(self, command, **kwargs):
        self.counter += 1
        request_id = str(self.counter)
        self.process.stdin.write(json.dumps({"type": command, "id": request_id, **kwargs}) + "\n")
        self.process.stdin.flush()
        return request_id

    def response(self, request_id):
        response = self.wait(lambda event: event["type"] == "response" and event["id"] == request_id)
        if not response["success"]:
            raise AssertionError(response)
        return response.get("data")

    def send(self, command, **kwargs):
        return self.response(self.request(command, **kwargs))

    def prompt(self, message):
        return self.send("prompt", message=message)

    def hold(self, message):
        self.prompt(message)
        self.wait(lambda event: event.get("message") == "Tool held")

    def model(self, model):
        self.send("set_model", provider="air", modelId=model)

    def settled(self):
        return self.wait(lambda event: event["type"] == "agent_settled")

    def close(self):
        self.process.terminate()
        try:
            self.process.wait(timeout=5)
        except subprocess.TimeoutExpired:
            self.process.kill()
            self.process.wait()
        self.reader.join()


@contextmanager
def pi_session(router, compaction=None, numeric_preview=False, session=None, capabilities=None, retry_delay_ms=10,
               extra_env=None, *, retry_enabled=True, entry=None):
    with tempfile.TemporaryDirectory() as directory:
        (Path(directory) / "settings.json").write_text(json.dumps({
            "retry": {"enabled": retry_enabled, "maxRetries": 1, "baseDelayMs": retry_delay_ms, "provider": {"maxRetries": 0}},
            "compaction": compaction or {"enabled": False},
        }))
        entry = str(entry) if entry is not None else os.environ.get("AIR_PI_TEST_ENTRY", str(ROOT / "index.mjs"))
        env = {**os.environ, "PI_CODING_AGENT_DIR": directory, "PI_OFFLINE": "1",
               "PI_AIR_BASE_URL": f"http://127.0.0.1:{router.server_port}/v1",
               "PI_AIR_FIXTURE_EXTENSION": entry}
        wire_file = Path(directory) / "wire-capabilities.json"
        wire_file.write_text(json.dumps({"engines": {**FIXTURE_CAPABILITIES, **(capabilities or {})}}))
        env["PI_AIR_WIRE_CAPABILITIES_FILE"] = str(wire_file)
        env.pop("AIR_API_KEY", None)
        env.pop("PI_AIR_NUMERIC_CONTEXT_PREVIEW", None)
        if numeric_preview:
            env["PI_AIR_NUMERIC_CONTEXT_PREVIEW"] = "1"
        env.update(extra_env or {})
        args = ["pi", "--no-extensions", "-e", entry, "-e", str(ROOT / "turn-fixture.mjs"),
                "--mode", "rpc", "--tools", "fixture_hold", "--provider", "air", "--model", MODELS[0]]
        args.extend(["--no-session"] if session is None else ["--session", str(session)])
        with subprocess.Popen(args, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                              text=True, env=env, cwd=session.parent if session else directory) as process:
            pi = Pi(process)
            try:
                yield pi
            finally:
                pi.close()


class ToolRunTest(unittest.TestCase):
    def test_held_tool_abort_ends_the_run_before_the_tool_can_finish(self):
        with FakeRouter(tool_runs=True).running() as router, pi_session(router) as pi:
            pi.hold("hold through abort")
            thread, capability = router.opened_runs.get(timeout=3)
            self.assertEqual(capability, router.snapshot()[0]["tool_run"])
            abort = pi.request("abort")
            try:
                self.assertTrue(router.held_abort_started.wait(3))
                self.assertEqual((thread, capability, "user_cancelled"), router.ended_runs.get(timeout=3))
                self.assertFalse(any(event["type"] == "agent_settled" for event in pi.seen))
            finally:
                router.release_held_abort.set()
            self.assertTrue(pi.settled()["aborted"])
            pi.response(abort)
            self.assertTrue(router.ended_runs.empty())
            self.assertEqual(1, len(router.snapshot()))

    def test_retries_and_tool_returns_reuse_a_run_while_children_and_fresh_prompts_are_isolated(self):
        with FakeRouter(tool_runs=True).running() as router, pi_session(router) as pi:
            pi.hold("start Hy4")
            thread, parent = router.opened_runs.get(timeout=3)
            router.release_held_response.set()
            pi.prompt("/fixture-registry tool-run-header")
            self.assertEqual(thread, router.snapshot()[-1]["thread"])
            self.assertIsNone(router.snapshot()[-1]["tool_run"])
            self.assertIsNone(router.snapshot()[-1]["tool_run_end"])
            self.assertTrue(router.opened_runs.empty())
            pi.prompt("/fixture-child independent")
            child_thread, child = router.opened_runs.get(timeout=3)
            self.assertNotEqual(thread, child_thread)
            self.assertNotEqual(parent, child)
            self.assertEqual((child_thread, child, "settled"), router.ended_runs.get(timeout=3))
            pi.prompt("/fixture-release")
            self.assertFalse(pi.settled()["aborted"])
            self.assertEqual((thread, parent, "settled"), router.ended_runs.get(timeout=3))
            self.assertEqual([parent, None, child, child, parent, parent], [post["tool_run"] for post in router.snapshot()])

            pi.prompt("fresh run")
            pi.settled()
            fresh_thread, fresh = router.opened_runs.get(timeout=3)
            self.assertEqual(thread, fresh_thread)
            self.assertNotEqual(parent, fresh)
            self.assertEqual((thread, fresh, "settled"), router.ended_runs.get(timeout=3))

    def test_abort_during_registration_ends_the_handle_without_posting_inference(self):
        with FakeRouter(tool_runs=True).running() as router, pi_session(router) as pi:
            router.release_run_open.clear()
            pi.prompt("interrupt tool registration")
            thread, capability = router.opened_runs.get(timeout=3)
            abort = pi.request("abort")
            try:
                pi.wait(lambda event: event.get("message") == "Run signal aborted")
            finally:
                router.release_run_open.set()
            self.assertTrue(pi.settled()["aborted"])
            pi.response(abort)
            self.assertEqual((thread, capability, "user_cancelled"), router.ended_runs.get(timeout=3))
            self.assertEqual([], router.snapshot())

    def test_cloned_tool_history_keeps_the_established_run(self):
        for clone_from_start in (False, True):
            with self.subTest(clone_from_start=clone_from_start), FakeRouter(tool_runs=True).running() as router, pi_session(router) as pi:
                if clone_from_start:
                    pi.prompt("/fixture-clone-context")
                pi.hold("interrupt Hy4")
                thread, capability = router.opened_runs.get(timeout=3)
                pi.prompt("/fixture-clone-context")
                pi.prompt("/fixture-release")
                self.assertFalse(pi.settled()["aborted"])
                self.assertEqual((thread, capability, "settled"), router.ended_runs.get(timeout=3))
                self.assertGreaterEqual(len(router.snapshot()), 2)
                self.assertTrue(all(post["tool_run"] == capability for post in router.snapshot()))

    def test_dequeued_same_model_user_message_retires_the_previous_tool_run(self):
        with FakeRouter(tool_runs=True).running() as router, pi_session(router) as pi:
            pi.hold("interrupt Hy4")
            thread, first = router.opened_runs.get(timeout=3)
            self.assertEqual("queued", pi.send("follow_up", message="queued user message")["disposition"])
            pi.prompt("/fixture-release")
            self.assertFalse(pi.settled()["aborted"])
            fresh_thread, fresh = router.opened_runs.get(timeout=3)
            self.assertEqual(thread, fresh_thread)
            self.assertNotEqual(first, fresh)
            self.assertEqual((thread, first, "superseded"), router.ended_runs.get(timeout=3))
            self.assertEqual((thread, fresh, "settled"), router.ended_runs.get(timeout=3))
            posts = router.snapshot()
            self.assertEqual([first, first, fresh], [post["tool_run"] for post in posts])
            self.assertEqual(["hy4.fixture"] * 3, [post["model"] for post in posts])

    def test_lost_end_retries_the_same_proof_and_failed_open_uses_a_legacy_request(self):
        with FakeRouter(tool_runs=True).running() as router, pi_session(router) as pi:
            pi.hold("interrupt Hy4")
            thread, capability = router.opened_runs.get(timeout=3)
            router.reject_next_run_end = True
            router.reject_next_run_open = True
            self.assertEqual("queued", pi.send("follow_up", message="fallback user message")["disposition"])
            pi.prompt("/fixture-release")
            self.assertFalse(pi.settled()["aborted"])
            expected = (thread, capability, "superseded")
            self.assertEqual(expected, router.run_end_attempts.get(timeout=3))
            self.assertEqual(expected, router.run_end_attempts.get(timeout=3))
            self.assertEqual(expected, router.ended_runs.get(timeout=3))
            self.assertTrue(router.run_end_attempts.empty())
            self.assertTrue(router.opened_runs.empty())
            self.assertEqual([capability, capability, None], [post["tool_run"] for post in router.snapshot()])


class EffortHistoryTest(unittest.TestCase):
    @staticmethod
    def model(model_id, aliases=()):
        return {"Id": model_id, "Aliases": list(aliases), "DefaultProfile": "standard",
                "Profiles": [{"Name": "standard", "MaxContext": 65536, "MaxSlots": 2}]}

    def router(self, **kwargs):
        router = FakeRouter(**kwargs)
        router.engines_override = [{"Name": "maya", "Models": [self.model(MODELS[0]), self.model(DEEPSEEK)]}]
        return router

    def run_prompt(self, pi, prompt):
        pi.prompt(prompt)
        pi.settled()

    def markers(self, post):
        messages = post["body"]["messages"]
        return [(i, message["content"]) for i, message in enumerate(messages)
                if message["role"] == "system" and message["content"].startswith("Reasoning Effort: ")]

    def expect_markers(self, post, *expected):
        self.assertEqual("v1", post["template"].get("air_effort_history"))
        messages = post["body"]["messages"]
        self.assertEqual(list(expected), [
            (message_text(messages[i - 1]["content"]), content)
            for i, content in self.markers(post)
        ])

    @staticmethod
    def marker(budget):
        return f"Reasoning Effort: {budget} (range 1-100, the higher the value, the more thorough the reasoning)\n\n"

    def test_stock_pi_records_only_the_first_boundary_and_effort_transitions(self):
        with self.router().running() as router, pi_session(router, capabilities=EFFORT_HISTORY) as pi:
            pi.model(DEEPSEEK)
            for prompt, level in [("one", "high"), ("two", "high"), ("three", "max"), ("four", "max")]:
                pi.send("set_thinking_level", level=level)
                self.run_prompt(pi, prompt)
            one, two, three, four = router.snapshot()
            high = ("one", self.marker(75))
            maximum = ("three", self.marker(100))
            for post, scalar, markers in [(one, "high", [high]), (two, "high", [high]),
                                          (three, "max", [high, maximum]), (four, "max", [high, maximum])]:
                self.expect_markers(post, *markers)
                self.assertEqual(scalar, post["template"]["reasoning_effort"])
            for earlier, later in [(one, two), (three, four)]:
                prefix = earlier["body"]["messages"]
                self.assertEqual(prefix, later["body"]["messages"][:len(prefix)])

    def test_parallel_tool_results_and_retry_keep_the_effective_effort(self):
        with self.router().running() as router, pi_session(router, capabilities=EFFORT_HISTORY, retry_delay_ms=800) as pi:
            pi.model(DEEPSEEK)
            pi.send("set_thinking_level", level="high")
            pi.hold(EFFORT_TOOLS)
            pi.send("set_thinking_level", level="max")
            pi.prompt("/fixture-release")
            pi.wait(lambda event: event["type"] == "auto_retry_start")
            pi.send("set_thinking_level", level="off")
            pi.settled()
            self.run_prompt(pi, "Now off")
            first, continuation, retry, last = router.snapshot()
            initial = (EFFORT_TOOLS, self.marker(75))
            self.expect_markers(first, initial)
            self.assertEqual(continuation["raw_body"], retry["raw_body"])
            self.assertEqual("max", retry["template"]["reasoning_effort"])
            messages = retry["body"]["messages"]
            position, marker = self.markers(retry)[-1]
            self.assertEqual(self.marker(100), marker)
            self.assertEqual(2, len(self.markers(retry)))
            self.assertEqual(["assistant", "tool", "tool", "system"],
                             [message["role"] for message in messages[position - 3:position + 1]])
            self.assertEqual(["call_effort_0", "call_effort_1"],
                             [message["tool_call_id"] for message in messages[position - 2:position]])
            previous = message_text(messages[position - 1]["content"])
            self.expect_markers(last, initial, (previous, self.marker(100)), ("Now off", "Reasoning Effort: off\n\n"))
            self.assertIs(last["template"]["enable_thinking"], False)
            self.assertNotIn("reasoning_effort", last["template"])

    def test_resume_and_fork_keep_only_projected_history_with_known_effort(self):
        with tempfile.TemporaryDirectory() as directory, self.router().running() as router:
            session = Path(directory) / "session.jsonl"
            with pi_session(router, session=session, capabilities=EFFORT_HISTORY) as pi:
                pi.model(DEEPSEEK)
                for prompt, level in [("unknown old turn", "high"), ("legacy setting", "low"), ("abandoned branch", "max")]:
                    pi.send("set_thinking_level", level=level)
                    self.run_prompt(pi, prompt)
            entries = [json.loads(line) for line in session.read_text().splitlines()]
            assistants = [entry for entry in entries if entry.get("message", {}).get("role") == "assistant"]
            self.assertEqual(["high", "low", "max"], [entry["message"].get("providerThinkingLevel") for entry in assistants])
            for entry in entries[:entries.index(assistants[0])]:
                if entry["type"] == "thinking_level_change":
                    entry.update(type="custom", customType="fixture-unknown-setting", data={})
                    del entry["thinkingLevel"]
            for old in assistants[:2]:
                old["message"].pop("providerThinkingLevel")
                old["message"].pop("thinkingLevel")
            # Capture a projected content edit before the fork point. The older assistant
            # now lacks both native metadata and raw object identity in the prepared request.
            fork_entry = next(entry for entry in entries if entry.get("message", {}).get("role") == "user" and
                              message_text(entry["message"]["content"]) == "abandoned branch")
            edit = {"type": "context_edit", "id": "ed17ed17", "parentId": fork_entry["parentId"],
                    "timestamp": fork_entry["timestamp"], "targetId": assistants[1]["id"],
                    "replacement": {"content": [{"type": "text", "text": "retained edit"}]}}
            late_setting = {"type": "thinking_level_change", "id": "1a7e1a7e", "parentId": assistants[1]["parentId"],
                            "timestamp": fork_entry["timestamp"], "thinkingLevel": "high"}
            entries.insert(entries.index(assistants[1]), late_setting)
            assistants[1]["parentId"] = late_setting["id"]
            entries.insert(entries.index(fork_entry), edit)
            fork_entry["parentId"] = edit["id"]
            session.write_text("".join(json.dumps(entry) + "\n" for entry in entries))
            with pi_session(router, session=session, capabilities=EFFORT_HISTORY) as pi:
                pi.model(DEEPSEEK)
                pi.send("set_thinking_level", level="max")
                self.run_prompt(pi, "Resumed")
                resumed = router.snapshot()[-1]
                self.expect_markers(resumed, ("legacy setting", self.marker(50)), ("abandoned branch", self.marker(100)))
                self.assertIn({"role": "assistant", "content": "retained edit"}, resumed["body"]["messages"])
                pi.send("fork", entryId=fork_entry["id"])
                pi.model(DEEPSEEK)
                pi.send("set_thinking_level", level="high")
                self.run_prompt(pi, "Forked")
                forked = router.snapshot()[-1]
                self.expect_markers(forked, ("legacy setting", self.marker(50)), ("Forked", self.marker(75)))
                self.assertNotEqual(resumed["thread"], forked["thread"])
                self.assertNotIn("abandoned branch", forked["users"])
                self.assertIn("unknown old turn", forked["users"])

    def test_retained_legacy_effort_survives_large_compacted_ancestry_and_clock_reordering(self):
        with tempfile.TemporaryDirectory() as directory, self.router().running() as router:
            session = Path(directory) / "session.jsonl"
            with pi_session(router, session=session, capabilities=EFFORT_HISTORY) as pi:
                pi.model(DEEPSEEK)
                self.run_prompt(pi, "Seed the saved session")
            entries = [json.loads(line) for line in session.read_text().splitlines()]
            assistant = next(entry["message"].copy() for entry in reversed(entries)
                             if entry.get("message", {}).get("role") == "assistant")
            assistant.pop("thinkingLevel", None)
            assistant.pop("providerThinkingLevel", None)
            epoch = 1900000000

            def append(kind, seconds, **data):
                entry_id = f"{len(entries) + 0x10000000:08x}"
                entries.append({"type": kind, "id": entry_id, "parentId": entries[-1]["id"],
                                "timestamp": datetime.fromtimestamp(epoch + seconds, timezone.utc).isoformat(), **data})
                return entry_id

            for i in range(16000):
                append("thinking_level_change", 100 + i, thinkingLevel="high" if i % 2 else "max")
                append("message", 100 + i, message={**assistant, "timestamp": (epoch + i + 100) * 1000})
            # Later branch entries can have earlier clocks. Equal timestamps prefer the
            # later setting, and settings made during the response are skipped.
            for level, seconds in [("high", 60), ("high", 30), ("low", 30), ("max", 80)]:
                append("thinking_level_change", seconds, thinkingLevel=level)
            retained = append("message", 40, message={"role": "user", "content": "Retained user", "timestamp": (epoch + 40) * 1000})
            append("message", 85, message={**assistant, "timestamp": (epoch + 50) * 1000})
            append("compaction", 90, firstKeptEntryId=retained, tokensBefore=32000, summary="Summarized older turns")
            session.write_text("".join(json.dumps(entry) + "\n" for entry in entries))
            with pi_session(router, session=session, capabilities=EFFORT_HISTORY) as pi:
                pi.model(DEEPSEEK)
                pi.send("set_thinking_level", level="high")
                self.run_prompt(pi, "Live after the cut")
            post = router.snapshot()[-1]
            self.expect_markers(post, ("Retained user", self.marker(50)), ("Live after the cut", self.marker(75)))
            self.assertEqual(["Retained user", "Live after the cut"], post["users"][-2:])
            self.assertEqual(1, sum(message["role"] == "assistant" for message in post["body"]["messages"]))
            self.assertNotIn("Seed the saved session", post["users"])

    def test_context_warning_precedes_pending_effort_at_the_same_boundary(self):
        with self.router().running() as router, pi_session(router, capabilities=EFFORT_HISTORY) as pi:
            pi.model(DEEPSEEK)
            pi.send("set_thinking_level", level="high")
            self.run_prompt(pi, "Near the selected context ceiling " + "x" * 135000)
            post = router.snapshot()[-1]
            messages = post["body"]["messages"]
            self.assertEqual("v1", post["template"].get("air_effort_history"))
            self.assertEqual([(len(messages) - 1, self.marker(75))], self.markers(post))
            self.assertEqual("system", messages[-2]["role"])
            self.assertTrue(messages[-2]["content"].startswith("AIR reduced the output limit"))
            self.assertLess(post["output_limit"], 32768)

    def test_payload_changes_cannot_send_effort_history_to_an_unqualified_target(self):
        with self.router().running() as router, pi_session(router, capabilities=EFFORT_HISTORY) as pi:
            pi.model(DEEPSEEK)
            pi.send("set_thinking_level", level="high")
            for change in ["model", "effort"]:
                pi.prompt("/fixture-change-payload " + change)
                pi.prompt("Try replacement " + change)
                event = pi.wait(lambda event: event["type"] == "message_end" and
                                event["message"].get("stopReason") == "error")
                self.assertIn("model or thinking controls changed", event["message"]["errorMessage"])
                pi.settled()
            self.assertEqual([], router.snapshot())
            self.run_prompt(pi, "Successful after refusal")
            self.expect_markers(router.snapshot()[-1], ("Successful after refusal", self.marker(75)))

    def test_middleware_cannot_remove_rewrite_or_move_a_historical_marker(self):
        with self.router().running() as router, pi_session(router, capabilities=EFFORT_HISTORY) as pi:
            pi.model(DEEPSEEK)
            pi.send("set_thinking_level", level="high")
            self.run_prompt(pi, "Original high")
            pi.send("set_thinking_level", level="max")
            for change in ["drop-marker", "rewrite-marker", "move-marker"]:
                pi.prompt("/fixture-change-payload " + change)
                pi.prompt("Attempt " + change)
                error = pi.wait(lambda event: event["type"] == "message_end" and
                                event["message"].get("stopReason") == "error")
                self.assertIn("effort history markers or boundaries changed", error["message"]["errorMessage"])
                pi.settled()
                self.assertEqual(1, len(router.snapshot()), change)
            pi.prompt("/fixture-change-payload temperature")
            self.run_prompt(pi, "Unrelated sampling change")
            post = router.snapshot()[-1]
            self.expect_markers(post, ("Original high", self.marker(75)), ("Unrelated sampling change", self.marker(100)))
            self.assertEqual(0.25, post["body"]["temperature"])

    def test_middleware_cannot_move_a_marker_into_results_or_retarget_result_ids(self):
        for change in ["move-inside-results", "swap-tool-ids"]:
            with self.subTest(change=change), self.router().running() as router, pi_session(router, capabilities=EFFORT_HISTORY) as pi:
                pi.model(DEEPSEEK)
                pi.send("set_thinking_level", level="high")
                pi.hold(EFFORT_TOOLS)
                pi.send("set_thinking_level", level="max")
                pi.prompt("/fixture-change-payload " + change)
                pi.prompt("/fixture-release")
                pi.settled()
                self.assertEqual(1, len(router.snapshot()))
                self.assertTrue(any("effort history markers or boundaries changed" in event.get("message", {}).get("errorMessage", "")
                                    for event in pi.seen if event["type"] == "message_end"))

    def test_unqualified_alias_auxiliary_and_floor_requests_omit_the_dialect(self):
        with self.router().running() as router:
            router.engines_override.append({"Name": "gateway", "Models": [self.model("hosted", [DEEPSEEK])]})
            with pi_session(router, capabilities=EFFORT_HISTORY) as pi:
                pi.model(DEEPSEEK)
                self.run_prompt(pi, "Hosted alias exists")
                self.assertNotIn("chat_template_kwargs", router.snapshot()[-1]["body"])
                self.assertFalse(self.markers(router.snapshot()[-1]))
            router.engines_override.pop()
            router.numeric = True
            with pi_session(router, {"enabled": False, "keepRecentTokens": 1}, capabilities=EFFORT_HISTORY,
                            numeric_preview=True) as pi:
                pi.model(DEEPSEEK)
                pi.send("set_thinking_level", level="high")
                self.run_prompt(pi, "Qualified prompt")
                self.expect_markers(router.snapshot()[-1], ("Qualified prompt", self.marker(75)))
                self.run_prompt(pi, "Retained recent prompt")
                router.release_held_response.set()
                pi.prompt("/fixture-child inherited-effort")
                inherited = router.snapshot()[-1]
                self.assertEqual(DEEPSEEK, inherited["model"])
                self.assertEqual("inherited child", inherited["user"])
                self.assertNotIn("air_effort_history", inherited["template"])
                self.assertFalse(self.markers(inherited))
                pi.send("compact")
                summary = router.snapshot()[-1]
                self.assertTrue(summary["summary"])
                self.assertNotIn("air_effort_history", summary["template"])
                self.assertFalse(self.markers(summary))
                self.run_prompt(pi, "After compaction")
                compacted = router.snapshot()[-1]
                self.assertEqual("v1", compacted["template"].get("air_effort_history"))
                self.assertEqual([(2, self.marker(75))], self.markers(compacted))
                self.assertEqual({"role": "assistant", "content": "ok"}, compacted["body"]["messages"][3])
                self.assertNotIn("Qualified prompt", compacted["users"])
                pi.prompt("/context floor 32768")
                pi.send("set_thinking_level", level="off")
                self.run_prompt(pi, "Numeric floor")
                floor = router.snapshot()[-1]
                self.assertEqual("32768", floor["floor"])
                self.assertNotIn("air_effort_history", floor["template"])
                self.assertFalse(self.markers(floor))


class NumericContextTest(unittest.TestCase):
    def test_ceiling_is_local_and_one_floor_reaches_the_original_only(self):
        with FakeRouter(numeric=True).running() as router, pi_session(router, numeric_preview=True) as pi:
            pi.prompt("Use the ordinary default before selecting a preview ceiling")
            pi.settled()
            pi.prompt("/context 1m")
            pi.prompt("/context floor auto")
            self.assertTrue(any("Automatic exact fit is unavailable" in event.get("message", "") for event in pi.seen))
            pi.prompt("/context")
            window = next(e["message"] for e in reversed(pi.seen) if "configured windows" in e.get("message", ""))
            self.assertEqual(1, window.split("configured windows ", 1)[1].count("1048576"))
            pi.prompt("Wait for ordinary auto")
            pi.settled()
            pi.prompt("/context floor 64k")
            pi.prompt("/priority high")
            pi.prompt("Send one independent floor")
            pi.settled()
            pi.prompt("/context floor off")
            pi.prompt("Return to the preview ceiling without a floor")
            pi.settled()
            posts = router.snapshot()
            self.assertEqual([None, None, "65536", None], [post["floor"] for post in posts])
            self.assertEqual(["65536", None, None, None], [post["context"] for post in posts])
            self.assertEqual([None, None, "high", "high"], [post["priority"] for post in posts])
            self.assertEqual([32768] * 4, [post["output_limit"] for post in posts])
            for request in posts:
                self.assertIsNone(request["profile"])
                self.assertIsNone(request["preferred"])

    def test_reload_keeps_floor_separate_from_a_legacy_ceiling(self):
        with FakeRouter().running() as router, pi_session(router, numeric_preview=True) as pi:
            pi.prompt("/context 128k")
            router.numeric = True
            pi.prompt("/fixture-reload")
            pi.prompt("Inherited ceiling only")
            pi.settled()
            pi.prompt("/context floor 64k")
            pi.prompt("/fixture-reload")
            pi.prompt("Restored explicit floor")
            pi.settled()
            self.assertEqual(131072, pi.send("get_state")["model"]["contextWindow"])
            self.assertEqual([None, "65536"], [post["floor"] for post in router.snapshot()])
            first, second = router.snapshot()
            self.assertEqual((None, "131072"), (first["profile"], first["context"]))
            self.assertEqual((None, None), (second["profile"], second["context"]))

    def test_saved_floor_blocks_when_preview_is_removed_until_explicitly_cleared(self):
        with tempfile.TemporaryDirectory() as directory, FakeRouter(numeric=True).running() as router:
            session = Path(directory) / "session.jsonl"
            with pi_session(router, numeric_preview=True, session=session) as pi:
                pi.prompt("/context 1m")
                pi.prompt("/context floor 64k")
                pi.prompt("With preview")
                pi.settled()
                thread = pi.send("get_state")["sessionId"]
            with pi_session(router, session=session) as pi:
                self.assertEqual(thread, pi.send("get_state")["sessionId"])
                pi.prompt("/context 32k")
                pi.prompt("Requires an explicit decision")
                error = pi.wait(lambda e: e["type"] == "message_end" and e["message"].get("stopReason") == "error")
                self.assertIn("A saved AIR context floor is active", error["message"]["errorMessage"])
                pi.settled()
                self.assertEqual(1, len(router.snapshot()))
                pi.prompt("/context floor off")
                pi.prompt("Restored legacy selection")
                pi.settled()
            first, second = router.snapshot()
            self.assertEqual("65536", first["floor"])
            self.assertIsNone(second["floor"])
            self.assertEqual((None, "65536"), (second["profile"], second["context"]))

    def test_saved_ceiling_alone_does_not_activate_preview_when_disabled(self):
        with tempfile.TemporaryDirectory() as directory, FakeRouter(numeric=True).running() as router:
            session = Path(directory) / "session.jsonl"
            with pi_session(router, numeric_preview=True, session=session) as pi:
                pi.prompt("/context 1m")
                pi.prompt("Numeric ceiling only")
                pi.settled()
            with pi_session(router, session=session) as pi:
                pi.prompt("Legacy ceiling restored")
                pi.settled()
            first, second = router.snapshot()
            self.assertEqual((None, None, None), (first["profile"], first["context"], first["floor"]))
            self.assertEqual((None, "65536", None), (second["profile"], second["context"], second["floor"]))

    def test_unadvertised_ingress_cannot_receive_numeric_request(self):
        with FakeRouter(numeric=True).running() as router, pi_session(router, numeric_preview=True) as pi:
            pi.prompt("/context 1m")
            pi.prompt("/context floor 65536")
            router.numeric = False
            pi.prompt("Never reach older ingress")
            pi.settled()
            self.assertEqual([], router.snapshot())

    def test_registry_and_summary_keep_scoped_numeric_choices(self):
        settings = {"enabled": False, "keepRecentTokens": 1}
        with FakeRouter(numeric=True).running() as router, pi_session(router, settings, numeric_preview=True) as pi:
            pi.model("child.fixture")
            pi.prompt("/context 1m")
            pi.prompt("/context floor 64k")
            pi.prompt("/priority high")
            pi.hold("interrupt Hy4")
            pi.prompt("/context floor 32k")
            pi.prompt("/priority low")
            router.release_held_response.set()
            pi.prompt("/fixture-registry same-session")
            pi.prompt("/fixture-release")
            pi.settled()
            pi.prompt("another regular user question")
            pi.settled()
            pi.send("compact", customInstructions="preserve original")
            posts = router.snapshot()
            self.assertEqual(6, len(posts))
            self.assertEqual(["65536", "32768", "65536", "32768", "32768", "32768"], [post["floor"] for post in posts])
            self.assertEqual(["high", "low", "high", "low", "low", "low"], [post["priority"] for post in posts])
            self.assertTrue(all(post["thread"] == posts[0]["thread"] for post in posts[:4]))
            for summary in posts[4:]:
                self.assertNotEqual(posts[0]["thread"], summary["thread"])
                self.assertTrue(summary["summary"])


    def test_priority_preserves_registry_override_and_other_session_default(self):
        with FakeRouter(numeric=True).running() as router, pi_session(router) as pi:
            pi.prompt("/priority high")
            pi.hold("interrupt Hy4")
            router.release_held_response.set()
            pi.prompt("/fixture-registry caller-priority")
            pi.prompt("/fixture-child inherited")
            pi.prompt("/fixture-release")
            pi.settled()
            pi.prompt("/priority default")
            pi.prompt("Ordinary configured priority")
            pi.settled()
            posts = router.snapshot()
            self.assertEqual(["high", "interactive:3", None, "high", None], [post["priority"] for post in posts])


    def test_discovery_alone_keeps_ordinary_default_dispatch(self):
        with FakeRouter(numeric=True).running() as router, pi_session(router) as pi:
            pi.prompt("/context floor 64k")
            self.assertTrue(any("numeric floor preview requires" in e.get("message", "") for e in pi.seen))
            pi.prompt("Using the legacy selection")
            pi.settled()
            post, = router.snapshot()
            self.assertEqual((None, "65536", None), (post["profile"], post["context"], post["floor"]))


class TurnSelectionTest(unittest.TestCase):
    def test_obsolete_saved_ceiling_restores_the_current_configured_default(self):
        for preview, floor, default in [(False, None, 262144), (True, None, 524288), (True, 65536, 262144)]:
            with self.subTest(preview=preview, floor=floor), tempfile.TemporaryDirectory() as directory, \
                    FakeRouter(numeric=preview).running() as router:
                session = Path(directory) / "session.jsonl"
                with pi_session(router, numeric_preview=preview, session=session) as pi:
                    pi.prompt("/context 32k")
                    if floor:
                        pi.prompt("/context floor " + str(floor))
                    pi.prompt("Use the saved window before the catalog change")
                    pi.settled()
                    thread = pi.send("get_state")["sessionId"]
                old, = router.snapshot()
                self.assertEqual((None if preview else "32768", str(floor) if floor else None, 8192),
                                 (old["context"], old["floor"], old["output_limit"]))

                profiles = [{"Name": str(window), "MaxContext": window, "MaxSlots": 4}
                            for window in (262144, 524288, 1048576)]
                model = {"Id": MODELS[0], "DefaultProfile": str(default), "Aliases": [], "Profiles": profiles}
                router.engines_override = [{"Name": "maya", "Models": [model]}]
                # Runtime observations do not make a withdrawn configured choice valid.
                router.status_engines = [{"Engine": "maya", "Healthy": True, "LoadedModels": [MODELS[0]],
                                          "ActiveContextWindow": 32768}]
                before_request = context_records(session)
                with pi_session(router, numeric_preview=preview, session=session) as pi:
                    self.assertEqual(thread, pi.send("get_state")["sessionId"])
                    self.assertEqual(before_request, context_records(session))
                    pi.prompt("First request after restoring the branch")
                    pi.settled()
                    self.assertEqual(2, len(router.snapshot()))
                    restored = router.snapshot()[-1]
                    self.assertEqual((thread, None if preview else str(default), str(floor) if floor else None,
                                      32768, None, None), (restored["thread"], restored["context"], restored["floor"],
                                                            restored["output_limit"], restored["profile"], restored["preferred"]))
                    self.assertEqual(default, pi.send("get_state")["model"]["contextWindow"])
                after_request = context_records(session)
                self.assertEqual(before_request, after_request[:-1])
                self.assertEqual(len(before_request) + 1, len(after_request))

                # Read the saved correction after the original window returns.
                profiles.append({"Name": "safe", "MaxContext": 32768, "MaxSlots": 1})
                with pi_session(router, numeric_preview=preview, session=session) as pi:
                    pi.prompt("Keep the restored default after reopening")
                    pi.settled()
                    self.assertEqual(default, pi.send("get_state")["model"]["contextWindow"])
                self.assertEqual(after_request, context_records(session))

                with pi_session(router, numeric_preview=preview) as pi:
                    pi.prompt("A fresh session still uses the configured default")
                    pi.settled()
                fresh = router.snapshot()[-1]
                self.assertEqual((str(default), None, 32768), (fresh["context"], fresh["floor"], fresh["output_limit"]))

    def test_indecisive_catalog_keeps_the_saved_ceiling(self):
        with tempfile.TemporaryDirectory() as directory, FakeRouter().running() as router:
            session = Path(directory) / "session.jsonl"
            with pi_session(router, session=session) as pi:
                pi.prompt("/context 32k")
                pi.prompt("Save the choice before losing catalog evidence")
                pi.settled()
            saved = context_records(session)
            for status, engines in [(503, None), (200, [])]:
                with self.subTest(status=status), pi_session(router) as pi:
                    pi.send("get_state")
                    router.catalog_status, router.engines_override = status, engines
                    try:
                        self.assertFalse(pi.send("switch_session", sessionPath=str(session))["cancelled"])
                        self.assertEqual([], [m for m in pi.send("get_available_models")["models"] if m["provider"] == "air"])
                        with self.assertRaisesRegex(AssertionError, "No API key found"):
                            pi.prompt("Unavailable catalog cannot supply a fallback")
                        self.assertEqual(saved, context_records(session))
                        self.assertEqual(1, len(router.snapshot()))
                    finally:
                        router.catalog_status, router.engines_override = 200, None

            model = {"Id": MODELS[0], "Aliases": [], "Profiles": [], "ObservedContextWindow": 262144}
            router.engines_override = [{"Name": "maya", "Models": [model]}]
            with pi_session(router, session=session) as pi:
                pi.prompt("An observed window supplies fit without retiring the saved choice")
                pi.settled()
                self.assertEqual(32768, pi.send("get_state")["model"]["contextWindow"])
            _, observed = router.snapshot()
            self.assertEqual(("32768", 8192), (observed["context"], observed["output_limit"]))
            self.assertEqual(saved, context_records(session))

    def test_verified_restore_survives_transient_refresh_but_not_denial(self):
        for failure in (503, 403):
            with self.subTest(failure=failure), tempfile.TemporaryDirectory() as directory, FakeRouter().running() as router:
                change, connected, reconnected = (threading.Event() for _ in range(3))
                feeds = 0

                class CatalogRefresh(RouterHandler):
                    def do_GET(self):
                        nonlocal feeds
                        if not self.path.startswith("/admin/events?"):
                            return super().do_GET()
                        feeds += 1
                        self.send_response(200)
                        self.send_header("Content-Type", "text/event-stream")
                        self.end_headers()
                        if feeds == 2:
                            connected.set()
                            if change.wait(8):
                                self.wfile.write(b'data: {"Kind":"catalog.changed"}\n\n')
                                self.wfile.flush()
                        elif feeds == 3:
                            reconnected.set()
                        self.server.stop_feed.wait()

                router.RequestHandlerClass = CatalogRefresh
                session = Path(directory) / "session.jsonl"
                with pi_session(router, session=session) as pi:
                    pi.prompt("/context 32k")
                    pi.prompt("Save the small configured ceiling")
                    pi.settled()
                self.assertEqual(1, feeds)
                saved = context_records(session)
                model = {"Id": MODELS[0], "Aliases": [], "Profiles": [], "ConfiguredContextWindow": 262144}
                router.engines_override = [{"Name": "maya", "Models": [model]}]
                with pi_session(router, session=session) as pi:
                    self.assertEqual(262144, pi.send("get_state")["model"]["contextWindow"])
                    self.assertTrue(connected.wait(8))
                    router.catalog_status = failure
                    change.set()
                    self.assertTrue(reconnected.wait(8))
                    self.assertEqual(saved, context_records(session))
                    pi.prompt("/context")
                    if failure == 403:
                        self.assertEqual([], [m for m in pi.send("get_available_models")["models"] if m["provider"] == "air"])
                        self.assertTrue(any("Select an available AIR model" in e.get("message", "") for e in pi.seen))
                        pi.prompt("Do not send after catalog authorization is denied")
                        error = pi.wait(lambda e: e["type"] == "message_end" and e["message"].get("stopReason") == "error")
                        self.assertIn("no usable context window", error["message"]["errorMessage"])
                        pi.settled()
                        self.assertEqual(1, len(router.snapshot()))
                        self.assertEqual(saved, context_records(session))
                    else:
                        self.assertTrue(any("Pi ceiling 262144" in e.get("message", "") for e in pi.seen))
                        registered = next(m for m in pi.send("get_available_models")["models"]
                                          if m["provider"] == "air" and m["id"] == MODELS[0])
                        self.assertEqual((262144, 32768), (registered["contextWindow"], registered["maxTokens"]))
                        pi.prompt("Send the last verified fallback")
                        pi.settled()
                        _, post = router.snapshot()
                        self.assertEqual(("262144", 32768, None, None),
                                         (post["context"], post["output_limit"], post["profile"], post["preferred"]))
                        self.assertEqual([*saved, {"kind": "window-reset-v1", "model": MODELS[0], "window": None}],
                                         context_records(session))

    def test_configured_default_matches_explicit_window_with_a_smaller_resident(self):
        with FakeRouter().running() as router:
            model = {"Id": MODELS[0], "DefaultProfile": "512k-1", "Aliases": [], "Profiles": [
                {"Name": "128k-4", "MaxContext": 131072, "MaxSlots": 4},
                {"Name": "512k-1", "MaxContext": 524288, "MaxSlots": 1},
                {"Name": "512k-2", "MaxContext": 524288, "MaxSlots": 2},
            ]}
            router.engines_override = [{"Name": "maya", "Models": [model]}]
            router.status_engines = [{"Engine": "maya", "Healthy": True, "LoadedModels": [MODELS[0]],
                                      "ActiveContextWindow": 131072}]
            with pi_session(router) as pi:
                thread = pi.send("get_state")["sessionId"]
                for choice, window in [(None, 524288), ("512k", 524288), ("128k", 131072), ("default", 524288)]:
                    if choice:
                        pi.prompt("/context " + choice)
                    self.assertEqual(window, pi.send("get_state")["model"]["contextWindow"])
                    pi.prompt("Check " + (choice or "inherited default"))
                    pi.settled()
                notice = next(event["message"] for event in reversed(pi.seen)
                              if "AIR minimum" in event.get("message", ""))
                self.assertEqual(f"{MODELS[0]} · Pi ceiling 524288 · AIR minimum 524288", notice)
                posts = router.snapshot()
                self.check_requests(posts, thread, [
                    (MODELS[0], 524288, "Check inherited default", False),
                    (MODELS[0], 524288, "Check 512k", False),
                    (MODELS[0], 131072, "Check 128k", False),
                    (MODELS[0], 524288, "Check default", False),
                ])
                self.assertTrue(all(post["floor"] is None for post in posts))

    def test_unknown_placement_default_keeps_an_observed_ceiling_without_a_minimum(self):
        with FakeRouter().running() as router:
            shared = "fixture-shared"
            model = {"Id": MODELS[0], "Aliases": [shared], "LogicalSelectors": [shared], "Profiles": [
                {"Name": "512k-1", "MaxContext": 524288, "MaxSlots": 1},
            ]}
            router.engines_override = [
                {"Name": "maya", "Models": [{**model, "DefaultProfile": "512k-1"}]},
                {"Name": "strata", "Models": [model]},
            ]
            router.status_engines = [{"Engine": "strata", "Healthy": True, "LoadedModels": [MODELS[0]],
                                      "ActiveContextWindow": 131072}]
            with pi_session(router) as pi:
                thread = pi.send("get_state")["sessionId"]
                self.assertEqual(131072, pi.send("get_state")["model"]["contextWindow"])
                pi.prompt("Use the observed exact model window")
                pi.settled()
                pi.model(shared)
                self.assertEqual(131072, pi.send("get_state")["model"]["contextWindow"])
                pi.prompt("Use the observed selector window")
                pi.settled()
                self.check_requests(router.snapshot(), thread, [
                    (MODELS[0], None, "Use the observed exact model window", False),
                    (shared, 131072, "Use the observed selector window", False),
                ])

    def test_explicit_shared_selector_uses_variant_context(self):
        with FakeRouter().running() as router:
            shared = "fixture-shared"
            local = {"Id": MODELS[0], "Aliases": [shared], "LogicalSelectors": [shared], "Profiles": []}
            hosted = {**local, "Id": "fixture-hosted", "ConfiguredContextWindow": 1048576}
            router.engines_override = [{"Name": name, "Models": [model]} for name, model in
                                       (("local", local), ("hosted", hosted))]
            router.status_engines = [{"Engine": "local", "Healthy": True, "LoadedModels": [MODELS[0], "unlisted"],
                                      "ObservedModelWindows": {MODELS[0]: 8192, "unlisted": 2097152}}]
            caps = {"local": {"dialect": "llama", "models": {MODELS[0]: {"maxOutputTokens": 4096}}},
                    "hosted": {"dialect": "openai", "models": {"fixture-hosted": {"maxOutputTokens": 52000}}}}
            with pi_session(router, capabilities=caps) as pi:
                pi.model(shared)
                pi.prompt("/context")
                self.assertTrue(any("configured windows 8192, 1048576" in e.get("message", "") for e in pi.seen))
                pi.prompt("/context 1m")
                pi.prompt("Use the configured long window")
                pi.settled()
                post, = router.snapshot()
                self.assertEqual((shared, "1048576", 4096), (post["model"], post["context"], post["output_limit"]))

    def test_saved_parallel_profile_survives_removal_after_window_restore(self):
        with tempfile.TemporaryDirectory() as directory, FakeRouter(parallel_tiers=True).running() as router:
            session = Path(directory) / "session.jsonl"
            with pi_session(router, session=session) as pi:
                pi.prompt("Create the disposable session")
                pi.settled()
                pi.prompt("/fixture-record-legacy-context 256k-4")
                thread = pi.send("get_state")["sessionId"]
            with pi_session(router, session=session) as pi:
                self.assertEqual(thread, pi.send("get_state")["sessionId"])
                pi.prompt("/context")
                notice = next(event["message"] for event in reversed(pi.seen)
                              if "configured windows" in event.get("message", ""))
                self.assertEqual("262144, 1048576", notice.split("configured windows ", 1)[1])
                pi.prompt("Use the restored minimum")
                pi.settled()
                pi.prompt("/fixture-record-stale-window")

            model = {"Id": MODELS[0], "DefaultProfile": "1m-1", "Aliases": [], "Profiles": [
                {"Name": "256k-1", "MaxContext": 262144, "MaxSlots": 1},
                {"Name": "1m-1", "MaxContext": 1048576, "MaxSlots": 1},
            ]}
            router.engines_override = [{"Name": "maya", "Models": [model]}]
            with pi_session(router, session=session) as pi:
                self.assertEqual(thread, pi.send("get_state")["sessionId"])
                pi.prompt("Use the saved window after the tier is removed")
                pi.settled()
                pi.prompt("/context default")
                pi.prompt("Use the ordinary default")
                pi.settled()
                pi.prompt("/context 256k")
                pi.prompt("Use a new minimum")
                pi.settled()
            posts = router.snapshot()
            self.assertEqual(["262144", "262144", "262144", "1048576", "262144"], [post["context"] for post in posts])
            for post in posts:
                self.assertEqual(thread, post["thread"])
                self.assertIsNone(post["profile"])
                self.assertIsNone(post["preferred"])
                self.assertIsNone(post["floor"])
            entries = [json.loads(line) for line in session.read_text().splitlines()]
            records = [entry for entry in entries if entry.get("customType") == "air-context"]
            self.assertEqual([
                {"model": MODELS[0], "profile": "256k-4"},
                {"model": MODELS[0], "kind": "window-migration-v1", "source": records[0]["id"], "window": 262144},
                {"model": MODELS[0], "kind": "window-migration-v1", "source": records[0]["id"], "window": 131072},
                {"model": MODELS[0], "kind": "window-v1", "window": None},
                {"model": MODELS[0], "kind": "window-v1", "window": 262144},
            ], [entry["data"] for entry in records])

    def test_saved_minimum_considers_each_healthy_catalog_resident(self):
        with FakeRouter().running() as router, pi_session(router) as pi:
            pi.prompt("/context 64k")
            model = {"Id": MODELS[0], "DefaultProfile": None, "Aliases": [], "Profiles": []}
            router.engines_override = [{"Name": name, "Models": [model]} for name in ("low", "high")]
            router.status_engines = [
                {"Engine": "low", "Healthy": True, "LoadedModels": [MODELS[0]], "ActiveContextWindow": 32768},
                {"Engine": "high", "Healthy": True, "LoadedModels": [MODELS[0]], "ActiveContextWindow": 131072},
            ]
            pi.prompt("/fixture-reload")
            pi.prompt("/context")
            self.assertTrue(any("observed window 32768" in event.get("message", "") for event in pi.seen))
            self.assertEqual("off", pi.send("get_state")["thinkingLevel"])
            pi.prompt("One resident fits the saved minimum")
            pi.settled()
            posts = router.snapshot()
            self.assertEqual(1, len(posts))
            post, = posts
            self.assertEqual("65536", post["context"])
            self.assertNotIn("reasoning_effort", post["body"])
            self.assertIsNone(post["profile"])
            self.assertIsNone(post["preferred"])

            # An unhealthy catalog resident and a healthy status-only route cannot attest fit.
            router.status_engines[1]["Healthy"] = False
            router.status_engines.append(
                {"Engine": "unrelated", "Healthy": True, "LoadedModels": [MODELS[0]], "ActiveContextWindow": 131072})
            pi.prompt("/fixture-reload")
            pi.prompt("No observed catalog resident fits")
            error = pi.wait(lambda event: event["type"] == "message_end" and
                            event["message"].get("stopReason") == "error")
            self.assertTrue(error["message"]["errorMessage"])
            pi.settled()
            self.assertEqual(1, len(router.snapshot()))

    def test_mixed_route_omits_family_specific_request_flags(self):
        with FakeRouter().running() as router, pi_session(router) as pi:
            pi.model("mixed.fixture")
            pi.prompt("Mixed route flags")
            pi.settled()
            post, = router.snapshot()
            self.assertIsNone(post["progress"])
            self.assertIsNone(post["usage_stats"])

    def test_overlapping_sessions_and_next_request_keep_rates_separate(self):
        def rates(pi, offset=0):
            return [event["statusText"] for event in pi.seen[offset:]
                    if event.get("method") == "setStatus" and "prefill" in (event.get("statusText") or "")]

        with FakeRouter().running() as router, pi_session(router) as first, pi_session(router) as second:
            first.prompt("held speed")
            self.assertTrue(router.held_response_started.wait(5))
            second.prompt("second speed")
            second.settled()
            self.assertIn("prefill 222.0 · decode 22.2", rates(second)[-1])
            router.release_held_response.set()
            first.settled()
            self.assertIn("prefill 111.0 · decode 11.1", rates(first)[-1])
            self.assertFalse(any("222.0" in row for row in rates(first)))
            offset = len(first.seen)
            first.prompt("no timing data")
            first.settled()
            self.assertTrue(rates(first, offset))
            self.assertTrue(all("prefill — · decode —" in row for row in rates(first, offset)))

    def test_tool_preparation_and_execution_have_distinct_status(self):
        with FakeRouter().running() as router, pi_session(router) as pi:
            pi.hold("start Hy4")
            status = [e.get("statusText", "") for e in pi.seen if e.get("method") == "setStatus"]
            labels = [s for s in status if s]
            self.assertTrue(any("Preparing Tool" in s for s in labels), labels)
            self.assertIn("Executing Tool", labels[-1])

    def test_cancelled_ticket_visible_without_error_notification(self):
        with FakeRouter().running() as router, pi_session(router) as pi:
            router.release_held_response.set()
            pi.prompt("cancel status")
            pi.settled()
            pi.prompt("/air-status")
            self.assertTrue(any(e.get("method") == "notify" and "Cancelled" in e.get("message", "") for e in pi.seen))
            self.assertFalse(any(e.get("notifyType") == "error" for e in pi.seen))
            pi.prompt("fail status")
            pi.wait(lambda e: e.get("notifyType") == "error" and "switch_failed" in e.get("message", ""))
            self.assertFalse(any(e.get("notifyType") == "error" and "Cancelled" in e.get("message", "")
                                 for e in pi.seen))

    def test_qualified_hosted_wire_across_turn_retry_and_auxiliary(self):
        deepseek = "deepseek-fast"
        glm = "glm-5.3-flash"
        def offer(model, aliases=()):
            return {"Id": model, "Aliases": list(aliases), "DefaultProfile": "standard",
                    "Profiles": [{"Name": "standard", "MaxContext": 65536, "MaxSlots": 1}]}
        caps = {"gateway": {"dialect": "openai", "models": {
            deepseek: {"reasoningEfforts": ["none", "low", "high", "max"]},
            glm: {"reasoningEfforts": ["low", "high", "max"], "optionalParameters": ["temperature"]},
            "child.fixture": {"reasoningEfforts": ["high"]},
        }}}
        with FakeRouter().running() as router:
            router.engines_override = [{"Name": "gateway", "Models": [offer(deepseek), offer(glm), offer("child.fixture")]},
                                       {"Name": "maya", "Models": [offer(MODELS[0])]}]
            with pi_session(router, capabilities=caps) as pi:
                for model, levels in [(deepseek, ["off", "low", "high", "max"]), (glm, ["low", "high", "max"])]:
                    pi.model(model)
                    self.assertEqual(levels, pi.send("get_available_thinking_levels")["levels"])
                    pi.send("set_thinking_level", level="high")
                    pi.prompt("check hosted effort")
                    pi.settled()
                    body = router.snapshot()[-1]["body"]
                    self.assertEqual("high", body["reasoning_effort"])
                    self.assertEqual(model, body["model"])
                    self.assertTrue(body["tools"])
                    self.assertFalse(set(body) - {"model", "messages", "stream", "max_tokens", "tools", "reasoning_effort",
                                                  *(["temperature"] if model == glm else [])})
                pi.model(deepseek)
                pi.send("set_thinking_level", level="high")
                pi.hold("start Hy4")
                router.release_held_response.set()
                pi.prompt("/fixture-registry same-session")
                pi.prompt("/fixture-release")
                pi.settled()
                captures = router.snapshot()[2:]
                self.assertEqual([deepseek, "child.fixture", deepseek, deepseek], [p["model"] for p in captures])
                for post in captures:
                    self.assertNotIn("chat_template_kwargs", post["body"])
                    self.assertNotIn("return_progress", post["body"])
                    self.assertNotIn("temperature", post["body"])
                    if post["model"] == deepseek:
                        self.assertEqual("high", post["body"]["reasoning_effort"])
                self.assertTrue(captures[-1]["has_tool_result"])

            for hosts, private in [(["maya"], True), (["gateway", "maya"], False), (["unknown"], False)]:
                with self.subTest(hosts=hosts):
                    router.engines_override = [{"Name": host, "Models": [offer(glm)]} for host in hosts]
                    router.engines_override.append({"Name": "strata", "Models": [offer(MODELS[0])]})
                    with pi_session(router, capabilities=caps) as pi:
                        pi.send("set_thinking_level", level="high")
                        self.assertEqual("high", pi.send("get_state")["thinkingLevel"])
                        pi.model(glm)
                        if private:
                            pi.send("set_thinking_level", level="high")
                        else:
                            self.assertEqual(["off"], pi.send("get_available_thinking_levels")["levels"])
                        before = len(router.snapshot())
                        pi.prompt("check common request body")
                        pi.settled()
                        self.assertEqual(before + 1, len(router.snapshot()))
                        body = router.snapshot()[-1]["body"]
                        self.assertEqual("check common request body", router.snapshot()[-1]["user"])
                        self.assertEqual(glm, body["model"])
                        self.assertEqual(private, "chat_template_kwargs" in body)
                        self.assertEqual(private, "return_progress" in body)
                        self.assertNotIn("reasoning_effort", body)
                        if private:
                            self.assertEqual({"enable_thinking": True, "preserve_thinking": True,
                                              "reasoning_effort": "high"}, body["chat_template_kwargs"])

    def test_arbitrary_model_and_renamed_engine_keep_the_configured_controls(self):
        for host, model in [("fixture-host", "first-model"), ("renamed-host", "arbitrary-new-model")]:
            with self.subTest(engine=host, model=model), FakeRouter().running() as router:
                profile = {"MaxContext": 262144, "Name": "standard", "MaxSlots": 1}
                router.engines_override = [{"Name": host, "Models": [
                    {"Id": id, "DefaultProfile": "standard", "Aliases": [], "Profiles": [profile]}
                    for id in (MODELS[0], model)
                ]}]
                caps = {host: {"dialect": "llama", "models": {
                    model: {"maxOutputTokens": 50000, "templateReasoningEfforts": ["low", "xhigh"]},
                }}}
                with pi_session(router, capabilities=caps) as pi:
                    pi.model(model)
                    self.assertEqual(50000, pi.send("get_state")["model"]["maxTokens"])
                    self.assertEqual(["off", "low", "xhigh"], pi.send("get_available_thinking_levels")["levels"])
                    pi.send("set_thinking_level", level="xhigh")
                    for change, cap in [("cap-raise", 50000), ("cap-omit", 50000), ("cap-lower", 128),
                                        ("cap-getter", 50000), ("cap-serializer", 50000)]:
                        with self.subTest(change=change):
                            pi.prompt("/fixture-change-payload " + change)
                            pi.prompt("Check " + change)
                            pi.settled()
                            body = json.loads(router.snapshot()[-1]["raw_body"])
                            self.assertEqual((model, cap), (body["model"], body["max_tokens"]))
                            self.assertEqual("xhigh", body["chat_template_kwargs"]["reasoning_effort"])
                    pi.prompt("/fixture-change-payload cap-alias")
                    pi.prompt("Conflicting cap")
                    failure = pi.wait(lambda event: event["type"] == "message_end" and
                                      event["message"].get("stopReason") == "error")
                    self.assertIn("one positive integer output limit", failure["message"]["errorMessage"])
                    pi.settled()
                    self.assertEqual(5, len(router.snapshot()))

    def check_requests(self, requests, thread, expected):
        self.assertTrue(thread)
        self.assertEqual([
            ("/v1/chat/completions", thread, model, None, None, str(window) if window else None, user, has_tool)
            for model, window, user, has_tool in expected
        ], [
            (post["path"], post["thread"], post["model"], post["profile"], post["preferred"], post["context"],
             post["user"], post["has_tool_result"])
            for post in requests
        ])

    def test_qwen_27b_high_uses_xhigh_template_effort(self):
        with FakeRouter().running() as router, pi_session(router) as pi:
            pi.model("hy4.fixture")
            pi.send("set_thinking_level", level="high")
            for model, expected, levels in [
                ("qwen-3.8-27b", "xhigh", ["off", "low", "medium", "xhigh"]),
                ("hy4.fixture", "high", ["off", "minimal", "low", "medium", "high"]),
            ]:
                pi.model(model)
                self.assertEqual(levels, pi.send("get_available_thinking_levels")["levels"])
                self.assertEqual(expected, pi.send("get_state")["thinkingLevel"])
                pi.prompt("Check effort")
                pi.settled()
                self.assertEqual(expected, router.snapshot()[-1]["template"]["reasoning_effort"])

    def test_held_tool_retry_and_native_follow_up(self):
        with FakeRouter().running() as router, pi_session(router) as pi:
            thread = pi.send("get_state")["sessionId"]
            pi.prompt("/context 8k")
            pi.hold("start Hy4")
            pi.prompt("/context 128k")
            pi.model("qwen.fixture")
            self.assertEqual("queued", pi.send("follow_up", message="next user")["disposition"])
            pi.prompt("/context 128k")
            self.check_requests(router.snapshot(), thread, [("hy4.fixture", 8192, "start Hy4", False)])
            pi.prompt("/fixture-release")
            self.assertFalse(pi.settled()["aborted"])
            requests = router.snapshot()
            self.check_requests(requests, thread, [
                ("hy4.fixture", 8192, "start Hy4", False),
                ("hy4.fixture", 131072, "start Hy4", True),
                ("hy4.fixture", 131072, "start Hy4", True),
                ("qwen.fixture", 131072, "next user", True),
            ])
            self.assertEqual([2048, 32768, 32768, 32768], [post["output_limit"] for post in requests])
            self.assertEqual(["start Hy4", "next user"], requests[-1]["users"])
            self.assertEqual(1, sum(event["type"] == "auto_retry_start" for event in pi.seen))

    def test_abort_releases_selection_and_keeps_other_session_independent(self):
        with FakeRouter().running() as router, pi_session(router) as pi, pi_session(router) as other:
            thread = pi.send("get_state")["sessionId"]
            other_thread = other.send("get_state")["sessionId"]
            self.assertNotEqual(thread, other_thread)
            pi.hold("interrupt Hy4")
            pi.model("qwen.fixture")
            pi.prompt("/context 128k")
            other.model("child.fixture")
            other.prompt("/context 32k")
            other.prompt("parallel user")
            other.settled()
            pi.send("abort")
            self.assertTrue(any(event["type"] == "agent_settled" and event["aborted"] for event in pi.seen))
            self.assertEqual(2, len(router.snapshot()))
            pi.prompt("/fixture-custom")
            pi.settled()
            requests = router.snapshot()
            self.check_requests(requests[1:2], other_thread, [("child.fixture", 32768, "parallel user", False)])
            self.check_requests(requests[:1] + requests[2:], thread, [
                ("hy4.fixture", 65536, "interrupt Hy4", False),
                ("qwen.fixture", 131072, "Run a custom turn", True),
            ])

    def test_same_model_increase_reaches_tool_return_and_identical_follow_up(self):
        with FakeRouter().running() as router, pi_session(router) as pi:
            thread = pi.send("get_state")["sessionId"]
            prompt = "start Hy4 compact"
            pi.prompt("/context 8k")
            pi.hold(prompt)
            pi.send("follow_up", message=prompt)
            pi.prompt("/context 128k")
            self.assertEqual(1, len(router.snapshot()))
            pi.prompt("/fixture-release")
            pi.settled()
            requests = router.snapshot()
            self.check_requests(requests, thread, [
                ("hy4.fixture", 8192, prompt, False),
                ("hy4.fixture", 131072, prompt, True),
                ("hy4.fixture", 131072, prompt, True),
            ])
            self.assertEqual([2048, 32768, 32768], [post["output_limit"] for post in requests])
            self.assertEqual([prompt, prompt], requests[-1]["users"])

    def test_increase_after_two_tools_is_captured_before_retry_and_preserves_run(self):
        for continuation_window in (32768, 8192):
            with self.subTest(window=continuation_window), FakeRouter(tool_runs=True).running() as router, \
                    pi_session(router, retry_delay_ms=1500) as pi:
                thread = pi.send("get_state")["sessionId"]
                pi.prompt("/context 8k")
                pi.hold(EFFORT_TOOLS)
                if continuation_window > 8192:
                    pi.prompt("/context 128k")
                    pi.prompt("/context 32k")
                    self.assertTrue(any("selected Pi ceiling 32768" in event.get("message", "") and
                                        "active Pi ceiling 8192" in event["message"] and
                                        "next tool continuation" in event["message"] for event in pi.seen))
                pi.prompt("/fixture-release")
                pi.wait(lambda event: event["type"] == "auto_retry_start")
                pi.prompt("/context 128k")
                pi.settled()
                requests = router.snapshot()
                self.check_requests(requests, thread, [
                    ("hy4.fixture", 8192, EFFORT_TOOLS, False),
                    ("hy4.fixture", continuation_window, EFFORT_TOOLS, True),
                    ("hy4.fixture", continuation_window, EFFORT_TOOLS, True),
                ])
                self.assertEqual([2048, continuation_window // 4, continuation_window // 4],
                                 [post["output_limit"] for post in requests])
                self.assertEqual(2, sum(message["role"] == "tool" for message in requests[1]["body"]["messages"]))
                self.assertEqual(requests[1]["raw_body"], requests[2]["raw_body"])
                run = requests[0]["tool_run"]
                self.assertTrue(run)
                self.assertEqual([run] * 3, [post["tool_run"] for post in requests])

    def test_selecting_active_window_before_tool_return_clears_pending_increase(self):
        for command, next_window in (("8k", 8192), ("default", 65536)):
            with self.subTest(command=command), FakeRouter().running() as router, pi_session(router) as pi:
                thread = pi.send("get_state")["sessionId"]
                pi.prompt("/context 8k")
                pi.hold("interrupt Hy4")
                pi.prompt("/context 128k")
                pi.prompt("/context " + command)
                pi.send("follow_up", message="Next context selection")
                pi.prompt("/fixture-release")
                pi.settled()
                self.check_requests(router.snapshot(), thread, [
                    ("hy4.fixture", 8192, "interrupt Hy4", False),
                    ("hy4.fixture", 8192, "interrupt Hy4", True),
                    ("hy4.fixture", next_window, "Next context selection", True),
                ])

    def test_pending_downgrade_revalidates_at_dispatch(self):
        with FakeRouter().running() as router, pi_session(router) as pi:
            thread = pi.send("get_state")["sessionId"]
            pi.prompt("/context 128k")
            pi.hold(LARGE_PROMPT)
            pi.prompt("/context 8k")
            self.assertTrue(any("selected Pi ceiling 8192" in event.get("message", "") and
                                "active Pi ceiling 131072" in event["message"] and
                                "next user turn" in event["message"] for event in pi.seen))
            pi.send("follow_up", message="Too large for the newly selected window")
            pi.prompt("/fixture-release")
            pi.settled()
            self.check_requests(router.snapshot(), thread, [
                ("hy4.fixture", 131072, LARGE_PROMPT, False),
                ("hy4.fixture", 131072, LARGE_PROMPT, True),
            ])
            failures = [event["message"]["errorMessage"] for event in pi.seen
                        if event["type"] == "message_end" and event["message"].get("stopReason") == "error"]
            self.assertEqual(1, len(failures))
            self.assertIn("prompt and output reserve exceed this window", failures[0])

    def test_mixed_default_windows_send_the_common_minimum_without_pinning(self):
        with FakeRouter().running() as router, pi_session(router) as pi:
            thread = pi.send("get_state")["sessionId"]
            pi.model("mixed.fixture")
            pi.hold("mixed default turn")
            pi.prompt("/context 128k")
            pi.send("follow_up", message="explicit minimum turn")
            pi.prompt("/fixture-release")
            pi.settled()
            requests = router.snapshot()
            self.assertEqual(["mixed.fixture"] * 3, [post["model"] for post in requests])
            self.assertEqual([thread] * 3, [post["thread"] for post in requests])
            self.assertEqual([None, None, None], [post["profile"] for post in requests])
            self.assertEqual([None, None, None], [post["preferred"] for post in requests])
            self.assertEqual(["65536", "131072", "131072"], [post["context"] for post in requests])

    def test_pending_smaller_window_cannot_trigger_compaction_before_follow_up(self):
        settings = {"enabled": True, "reserveTokens": 7000, "keepRecentTokens": 1}
        with FakeRouter().running() as router, pi_session(router, settings) as pi:
            thread = pi.send("get_state")["sessionId"]
            pi.model("qwen.fixture")
            pi.prompt("/context 8k")
            pi.model("hy4.fixture")
            pi.prompt("/context 128k")
            pi.prompt("Earlier user message")
            pi.settled()
            pi.hold(THRESHOLD_PROMPT)
            pi.model("qwen.fixture")
            follow_up = "Use the narrower selection"
            pi.send("follow_up", message=follow_up)
            pi.prompt("/fixture-release")
            pi.settled()
            skipped = next(index for index, event in enumerate(pi.seen)
                           if event["type"] == "compaction_end" and event["reason"] == "threshold" and event["aborted"])
            dispatched = next(index for index, event in enumerate(pi.seen) if event["type"] == "message_start"
                              and event["message"]["role"] == "user"
                              and message_text(event["message"]["content"]) == follow_up)
            self.assertLess(skipped, dispatched)
            requests = router.snapshot()
            self.assertEqual([False, False, False, False, True, True], [post["summary"] for post in requests])
            self.check_requests(requests[:4], thread, [
                ("hy4.fixture", 131072, "Earlier user message", False),
                ("hy4.fixture", 131072, THRESHOLD_PROMPT, False),
                ("hy4.fixture", 131072, THRESHOLD_PROMPT, True),
                ("qwen.fixture", 8192, follow_up, True),
            ])
            self.assertEqual([32768, 32768, 32768], [post["output_limit"] for post in requests[:3]])
            self.assertLessEqual(requests[3]["output_limit"], 2048)
            summary_threads = {post["thread"] for post in requests[4:]}
            self.assertTrue(all(summary_threads))
            self.assertEqual(3, len(summary_threads | {thread}))
            for post in requests[4:]:
                self.assertEqual(("qwen.fixture", None, "8192"),
                                 (post["model"], post["profile"], post["context"]))

    def test_active_window_can_compact_before_tool_continuation_with_its_own_thread(self):
        settings = {"enabled": True, "reserveTokens": 30000, "keepRecentTokens": 1,
                    "modelOverrides": {"air/hy4.fixture": {"reserveTokens": 62000, "keepRecentTokens": 6000}}}
        with FakeRouter(retry_summaries=True).running() as router, pi_session(router, settings) as pi:
            thread = pi.send("get_state")["sessionId"]
            pi.model("qwen.fixture")
            pi.prompt("/context 32k")
            pi.model("hy4.fixture")
            pi.prompt("Earlier user message")
            pi.settled()
            pi.hold(LARGE_PROMPT)
            pi.model("qwen.fixture")
            pi.prompt("/fixture-release")
            pi.settled()
            pi.prompt("/fixture-compaction-boundary")
            boundary = next(event["message"].split()[-2:] for event in pi.seen if event.get("method") == "notify"
                            and event["message"].startswith("Compaction boundary "))
            self.assertEqual(boundary[1], boundary[0], "The held user message should be the first retained entry")
            self.assertTrue(any(event["type"] == "compaction_end" and event["reason"] == "threshold"
                                and event.get("result") for event in pi.seen))
            requests = router.snapshot()
            self.assertEqual([False, False, True, True, False], [post["summary"] for post in requests])
            self.check_requests(requests[:2] + requests[-1:], thread, [
                ("hy4.fixture", 65536, "Earlier user message", False),
                ("hy4.fixture", 65536, LARGE_PROMPT, False),
                ("hy4.fixture", 65536, LARGE_PROMPT, True),
            ])
            summaries = requests[2:4]
            self.assertTrue(summaries[0]["thread"])
            self.assertNotEqual(thread, summaries[0]["thread"])
            self.assertEqual(summaries[0], summaries[1])
            for post in summaries:
                self.assertEqual(("hy4.fixture", None, "65536"),
                                 (post["model"], post["profile"], post["context"]))
                self.assertIn("Earlier user message", post["user"])
                self.assertNotIn(LARGE_PROMPT, post["user"])
            self.assertNotIn("Earlier user message", requests[-1]["users"])

    def test_pi_can_skip_hook_when_only_active_threshold_is_crossed(self):
        settings = {"enabled": True, "reserveTokens": 30000, "keepRecentTokens": 1,
                    "modelOverrides": {"air/hy4.fixture": {"reserveTokens": 62000}}}
        with FakeRouter().running() as router, pi_session(router, settings) as pi:
            thread = pi.send("get_state")["sessionId"]
            pi.prompt("Earlier user message")
            pi.settled()
            pi.hold(LARGE_PROMPT)
            # Both models have a 65536-token window. Only Hy4's reserve puts this input above threshold.
            pi.model("qwen.fixture")
            self.assertEqual(65536, pi.send("get_state")["model"]["contextWindow"])
            pi.prompt("/fixture-release")
            pi.settled()
            self.assertFalse(any(event["type"] == "compaction_start" for event in pi.seen))
            self.check_requests(router.snapshot(), thread, [
                ("hy4.fixture", 65536, "Earlier user message", False),
                ("hy4.fixture", 65536, LARGE_PROMPT, False),
                ("hy4.fixture", 65536, LARGE_PROMPT, True),
            ])

    def test_manual_compaction_uses_selected_window_and_separate_thread(self):
        settings = {"enabled": False, "keepRecentTokens": 1}
        with FakeRouter().running() as router, pi_session(router, settings) as pi:
            thread = pi.send("get_state")["sessionId"]
            for prompt in ("Earlier user message", "Recent user message"):
                pi.prompt(prompt)
                pi.settled()
            pi.model("qwen.fixture")
            pi.prompt("/context 32k")
            pi.send("compact")
            requests = router.snapshot()
            self.assertEqual([False, False, True, True], [post["summary"] for post in requests])
            self.check_requests(requests[:2], thread, [
                ("hy4.fixture", 65536, "Earlier user message", False),
                ("hy4.fixture", 65536, "Recent user message", False),
            ])
            summaries = requests[2:]
            for post in summaries:
                self.assertTrue(post["summary"])
                self.assertTrue(post["thread"])
                self.assertNotEqual(thread, post["thread"])
                self.assertEqual(("qwen.fixture", None, "32768"),
                                 (post["model"], post["profile"], post["context"]))

    def test_sdk_children_inherit_callback_or_load_air_independently(self):
        with FakeRouter().running() as router, pi_session(router) as pi:
            thread = pi.send("get_state")["sessionId"]
            pi.model("child.fixture")
            pi.prompt("/context 128k")
            pi.model("hy4.fixture")
            pi.prompt("/context 8k")
            pi.hold("interrupt Hy4")
            pi.model("qwen.fixture")
            offset = len(pi.seen)
            command = pi.request("prompt", message="/fixture-child inherited")
            try:
                self.assertTrue(router.held_response_started.wait(5), "Inherited child did not submit while parent was held")
                pi.prompt("/air-cancel")
                self.assertTrue(any(event.get("message") == "No matching active AIR request to cancel."
                                    for event in pi.seen[offset:]))
                pi.prompt("/fixture-child independent")
            finally:
                router.release_held_response.set()
            pi.response(command)
            self.assertFalse(any(event.get("method") == "setStatus" for event in pi.seen[offset:]))
            children = dict(event["message"].removeprefix("Child thread ").split(" ") for event in pi.seen
                            if isinstance(event.get("message"), str) and event["message"].startswith("Child thread "))
            self.assertEqual({"inherited", "independent"}, children.keys())
            self.assertEqual(3, len({thread, *children.values()}))
            pi.prompt("/fixture-release")
            pi.settled()
            requests = router.snapshot()
            self.check_requests(requests[:1] + requests[-1:], thread, [
                ("hy4.fixture", 8192, "interrupt Hy4", False),
                ("hy4.fixture", 8192, "interrupt Hy4", True),
            ])
            self.check_requests(requests[1:2], children["inherited"], [
                ("child.fixture", 65536, "inherited child", False),
            ])
            self.check_requests(requests[2:-1], children["independent"], [
                ("child.fixture", 32768, "independent child", False),
                ("child.fixture", 32768, "independent child", True),
            ])

    def test_direct_registry_call_keeps_session_routing_without_parent_status_or_cancel(self):
        with FakeRouter().running() as router, pi_session(router) as pi:
            thread = pi.send("get_state")["sessionId"]
            pi.model("child.fixture")
            pi.prompt("/context 128k")
            pi.model("hy4.fixture")
            pi.prompt("/context 8k")
            pi.hold("interrupt Hy4")
            offset = len(pi.seen)
            command = pi.request("prompt", message="/fixture-registry same-session")
            try:
                self.assertTrue(router.held_response_started.wait(5), "Direct registry call did not submit")
                pi.prompt("/air-cancel")
                self.assertTrue(any(event.get("message") == "No matching active AIR request to cancel."
                                    for event in pi.seen[offset:]))
                status_offset = len(pi.seen)
                pi.prompt("/air-status")
                self.assertTrue(any(event.get("method") == "notify" and "hy4.fixture" in event["message"]
                                    for event in pi.seen[status_offset:]))
            finally:
                router.release_held_response.set()
            pi.response(command)
            self.assertFalse(any(event.get("method") == "setStatus" for event in pi.seen[offset:]))
            pi.prompt("/fixture-registry missing-session")
            requests = router.snapshot()
            self.check_requests(requests, thread, [
                ("hy4.fixture", 8192, "interrupt Hy4", False),
                ("child.fixture", 131072, "direct registry call", False),
            ])
            self.assertEqual([2048, 32768], [post["output_limit"] for post in requests])
            replies = [event["message"] for event in pi.seen
                       if event.get("method") == "notify" and event["message"].startswith("Registry call ")]
            self.assertEqual(["Registry call stop", "Registry call error: AIR needs a Pi session identity"], replies)

    def test_registry_call_with_real_loop_options_cannot_take_active_turn_selection(self):
        with FakeRouter().running() as router, pi_session(router) as pi:
            pi.prompt("/fixture-child registry-options")
            prefix = "Child thread registry-options "
            thread = next(event["message"].removeprefix(prefix) for event in pi.seen
                          if event.get("method") == "notify" and event["message"].startswith(prefix))
            requests = router.snapshot()
            self.check_requests(requests, thread, [
                ("hy4.fixture", 8192, "interrupt Hy4", False),
                ("child.fixture", 131072, "registry with loop options", False),
                ("hy4.fixture", 8192, "interrupt Hy4", True),
            ])
            self.assertEqual([2048, 32768, 2048], [post["output_limit"] for post in requests])

    def test_explicit_output_cap_controls_fit_and_survives_retry(self):
        with FakeRouter().running() as router, pi_session(router) as pi:
            pi.prompt("/fixture-child capped")
            request_thread = next(event["message"].removeprefix("Child thread capped ") for event in pi.seen
                                  if event.get("method") == "notify" and
                                  event["message"].startswith("Child thread capped "))
            requests = router.snapshot()
            self.check_requests(requests, request_thread, [
                ("hy4.fixture", 8192, CAP_PROMPT, False),
                ("hy4.fixture", 8192, CAP_PROMPT, True),
                ("hy4.fixture", 8192, CAP_PROMPT, True),
                ("hy4.fixture", 8192, CAP_FIT_PROMPT, True),
            ])
            self.assertEqual([512, 512, 512], [post["output_limit"] for post in requests[:3]])
            self.assertLessEqual(requests[-1]["output_limit"], 512)


if __name__ == "__main__":
    unittest.main()
