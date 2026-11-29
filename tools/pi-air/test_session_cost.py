"""Check persisted costs and /session in installed Pi against disposable, priced AIR responses."""
from contextlib import contextmanager
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import pty
import re
import select
import shutil
import subprocess
import tempfile
import termios
import threading
import time
import unittest
import uuid


MODEL = "mixed-cost-fixture"


class Router(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def reply(self, data, content_type="application/json", headers=None):
        self.send_response(200)
        self.send_header("Content-Type", content_type)
        if headers:
            for name, value in headers.items():
                self.send_header(name, value)
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        if self.path == "/admin/catalog":
            item = {"Id": MODEL, "DefaultProfile": "short", "Aliases": [],
                    "Profiles": [{"Name": "short", "MaxContext": 32768, "MaxSlots": 1}]}
            data = {"Instance": "fixture", "Generation": 1, "DefaultModel": MODEL,
                    "Engines": [{"Name": engine, "Models": [item]} for engine in ("maya", "hosted")]}
        elif self.path == "/admin/status":
            data = {"Engines": []}
        elif self.path.startswith("/admin/tickets/"):
            ticket = self.path.rsplit("/", 1)[-1]
            self.server.ticket_reads.append(ticket)
            entry = self.server.tickets.get(ticket)
            if entry is None:
                self.send_error(404)
                return
            state, available_at = entry
            data = state if time.monotonic() >= available_at else {
                key: value if key != "State" else "Executing" for key, value in state.items() if key != "InferenceCost"}
        else:
            self.send_error(404)
            return
        self.reply(json.dumps(data).encode())

    def do_POST(self):
        if self.path != "/v1/chat/completions":
            self.send_error(404)
            return
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        thread = self.headers["X-Inference-Thread"]
        messages = body["messages"]
        user_message = [message["content"] for message in messages if message["role"] == "user"][-1]
        if isinstance(user_message, list):
            user_message = "".join(item.get("text", "") for item in user_message)
        continuation = messages[-1]["role"] == "tool"
        with self.server.lock:
            self.server.requests.append((body["model"], thread, user_message, continuation, body.get("stream_options")))
            ticket = f"t{len(self.server.requests):08x}-1111"
        delta = {"role": "assistant", "content": "fixture " + ticket}
        finish = "stop"
        engine = "hosted"
        evidence = {"Attempt": ticket, "Route": engine, "Currency": "USD", "Unit": "microusd"}
        status = {}
        if user_message in ("priced", "cancelled tool") and not continuation:
            delta = {"role": "assistant", "tool_calls": [{
                "index": 0, "id": "read_fixture", "type": "function",
                "function": {"name": "read", "arguments": '{"path":"fixture.txt"}'},
            }]}
            finish = "tool_calls"
            evidence.update(Kind="provider_reported", Amount=12000, ProviderReported=12000, ReportedSource="json")
        elif continuation:
            evidence.update(Kind="estimate", Amount=19000, Estimated=19000, EstimateSource="configured_provider_rates",
                            RatesAsOf="2026-11-29T03:33:39Z")
        elif user_message.startswith("prior "):
            engine = "maya"
            evidence.update(Kind="local", Amount=0, Route=engine)
            liability = {"Attempt": "12233445-6677-4889-8aab-bbccddeeff00",
                         "MaximumMicroUsd": 10, "Disposition": "never_sent"}
            status = {"CommercialLiability": liability, "CommercialAttemptState": "never_sent"}
            match user_message:
                case "prior settled":
                    liability.update(Disposition="settled", SettledMicroUsd=7)
                case "prior conflicting settlement":
                    liability.update(SettledMicroUsd=0)
                case "prior possible send":
                    status.update(CommercialMayHaveSent=True)
                case "prior malformed":
                    liability.update(Attempt=[liability["Attempt"]])
        elif user_message == "private":
            engine = "maya"
            evidence.update(Kind="local", Amount=0, Route=engine)
        elif user_message in ("wrong", "protected"):
            evidence.update(Kind="provider_reported", Amount=29000, ProviderReported=29000, ReportedSource="header")
            if user_message == "wrong":
                thread = "different-session"
        else:
            evidence.update(Kind="unknown")

        if user_message == "cancelled tool" or user_message.startswith("failed "):
            engine = "maya"
            evidence = {"Attempt": ticket, "Route": engine, "Currency": "USD", "Unit": "microusd", "Kind": "local", "Amount": 0}
            status["State"] = "Cancelled" if user_message == "cancelled tool" and not continuation else "Failed"
            if user_message == "failed paid":
                engine = "hosted"
                evidence.update(Kind="provider_reported", Route=engine, Amount=725, ProviderReported=725, ReportedSource="header")
            elif user_message == "failed wrong route":
                evidence["Route"] = "other"
            elif user_message == "failed prior charge":
                status["CommercialMayHaveSent"] = True

        self.server.tickets[ticket] = ({"Id": ticket, "ThreadId": thread, "Model": MODEL,
                                        "Engine": engine, "State": "Completed", "InferenceCost": evidence, **status},
                                       time.monotonic() + 0.20)
        events = [{"choices": [{"index": 0, "delta": delta, "finish_reason": finish}]},
                  {"choices": [], "usage": {"prompt_tokens": 100, "completion_tokens": 4,
                                            "prompt_tokens_details": {"cached_tokens": 20}}}]
        output = b"".join(b"data: " + json.dumps(event).encode() + b"\n\n" for event in events) + b"data: [DONE]\n\n"
        headers = {"X-Inference-Ticket": ticket, "X-Air-Cost-Protocol": "usd-micro-v1"}
        if user_message == "protected":
            headers["X-Inference-Policy-Group"] = "a" * 32
        self.reply(output, "text/event-stream", headers)


@unittest.skipUnless(shutil.which("pi"), "requires an installed Pi terminal")
class SessionCostTest(unittest.TestCase):
    def test_tool_continuation_and_mixed_routes_survive_reopen(self):
        with ThreadingHTTPServer(("127.0.0.1", 0), Router) as router, tempfile.TemporaryDirectory() as work:
            router.requests = []
            router.tickets = {}
            router.ticket_reads = []
            router.lock = threading.Lock()
            worker = threading.Thread(target=router.serve_forever)
            worker.start()
            try:
                self.exercise(router, Path(work))
            finally:
                router.shutdown()
                worker.join()

    def exercise(self, router, work):
        session_dir = work / "sessions"
        (work / "fixture.txt").write_text("Disposable tool output.")
        (work / "settings.json").write_text(json.dumps({
            "retry": {"enabled": False},
            "compaction": {"enabled": False},
            "cacheWarming": {"mode": "off"},
        }))
        wire = work / "wire-capabilities.json"
        wire.write_text(json.dumps({"engines": {name: {"dialect": dialect, "models": {
            MODEL: {"optionalParameters": ["stream_options"]}}} for name, dialect in (("maya", "llama"), ("hosted", "openai"))}}))
        # Pi runs with the fixture as its only configuration directory and inference origin.
        env = {key: value for key, value in os.environ.items() if key in {"PATH", "LANG", "LC_ALL", "TERM"}}
        env.update(PI_CODING_AGENT_DIR=str(work), PI_OFFLINE="1", TERM="xterm-256color",
                   PI_AIR_BASE_URL=f"http://127.0.0.1:{router.server_port}/v1", PI_AIR_WIRE_CAPABILITIES_FILE=str(wire))
        entry = Path(__file__).resolve().with_name("index.mjs")
        notifications = work / "notifications.jsonl"
        notifications.touch()
        wrapper = work / "observe-notifications.mjs"
        wrapper.write_text('import air from ' + json.dumps(str(entry)) + ';\n' + r"""
import {appendFileSync} from "node:fs";
export default function observe(pi) {
    return air({...pi, on(event, handler) {
        pi.on(event, (payload, context) => {
            const notify = (message, severity) => {
                appendFileSync(process.env.FIXTURE_NOTIFICATIONS, JSON.stringify({message, severity}) + "\n");
                return context.ui.notify(message, severity);
            };
            const ui = Object.create(context.ui, {notify: {value: notify}});
            return handler(payload, Object.create(context, {ui: {value: ui}}));
        });
    }});
}
""")
        env["FIXTURE_NOTIFICATIONS"] = str(notifications)
        def cost_warnings():
            return [row for line in notifications.read_text().splitlines()
                    if (row := json.loads(line))["severity"] == "warning" and "could not attribute" in row["message"]]

        args = ["pi", "--no-extensions", "-e", str(wrapper), "--no-skills", "--no-context-files", "--no-mcp",
                "--tools", "read", "--provider", "air", "--model", MODEL, "--session-dir", str(session_dir)]

        @contextmanager
        def interactive(*extra):
            master, slave = pty.openpty()
            termios.tcsetwinsize(slave, (45, 140))
            with subprocess.Popen([*args, *extra], stdin=slave, stdout=slave, stderr=slave, env=env, cwd=work) as process:
                try:
                    yield master
                finally:
                    process.terminate()
                    try:
                        process.wait(timeout=4)
                    except subprocess.TimeoutExpired:
                        process.kill()
                        process.wait()
                    os.close(master)
                    os.close(slave)

        def expect(fd, value):
            screen = b""
            deadline = time.monotonic() + 20
            while time.monotonic() < deadline:
                if select.select([fd], [], [], max(0, deadline - time.monotonic()))[0]:
                    screen = (screen + os.read(fd, 32768))[-100_000:]
                    plain = re.sub(rb"\x1b\[[0-?]*[ -/]*[@-~]", b"", screen)
                    if value in plain:
                        return
            self.fail(f"Pi did not render {value!r}: {screen[-3000:]!r}")

        def messages():
            sessions = list(session_dir.glob("*.jsonl"))
            if not sessions:
                return []
            self.assertEqual(1, len(sessions))
            return [entry["message"] for line in sessions[0].read_text().splitlines()
                    if (entry := json.loads(line)).get("message", {}).get("role") == "assistant"]

        def wait_saved(count):
            deadline = time.monotonic() + 10
            while time.monotonic() < deadline:
                try:
                    if len(messages()) == count:
                        return
                except (FileNotFoundError, json.JSONDecodeError):
                    pass
                time.sleep(0.06)
            self.fail(f"Pi did not persist {count} assistant messages")

        prompts = ("private", "unknown", "wrong", "protected", "prior never sent", "prior settled",
                   "prior conflicting settlement", "prior possible send", "prior malformed",
                   "failed paid", "failed wrong route", "failed prior charge")
        count = 4 + len(prompts)
        with interactive("priced") as terminal:
            expect(terminal, b"fixture t00000002-1111")
            wait_saved(2)
            for index, prompt in enumerate(prompts, 3):
                before = len(cost_warnings())
                os.write(terminal, prompt.encode() + b"\r")
                expect(terminal, f"fixture t{index:08x}-1111".encode())
                wait_saved(index)
                if prompt == "unknown":
                    self.assertEqual(before + 1, len(cost_warnings()))
            before_tool = cost_warnings()
            os.write(terminal, b"cancelled tool\r")
            expect(terminal, f"fixture t{count:08x}-1111".encode())
            wait_saved(count)
            self.assertEqual(before_tool, cost_warnings())
            os.write(terminal, b"/session\r")
            expect(terminal, b"Total: $0.031")

        answers = messages()
        self.assertEqual([0.012, 0.019] + [0] * (count - 2), [message["usage"]["cost"]["total"] for message in answers])
        self.assertEqual([20] * count, [message["usage"]["cacheRead"] for message in answers])
        evidence = [next(item["details"] for item in message["diagnostics"] if item["type"] == "air-cost")
                    for message in answers]
        self.assertEqual(count, len({uuid.UUID(item["invocation"]) for item in evidence}))
        self.assertEqual(["provider_reported", "estimate", "local", "unknown", "unknown", "unknown",
                          "local", "unknown", "unknown", "unknown", "unknown", "unknown", "unknown", "unknown", "local", "local"],
                         [item["kind"] for item in evidence])
        self.assertEqual(0, evidence[6]["amount"])
        self.assertEqual("t00000007-1111", evidence[6]["attempt"])
        self.assertEqual("toolUse", answers[-2]["stopReason"])
        self.assertEqual([0, 0], [item["amount"] for item in evidence[-2:]])
        for unknown in evidence[7:-2]:
            self.assertNotIn("amount", unknown)
        self.assertEqual("configured_provider_rates", evidence[1]["source"])
        self.assertEqual("2026-11-29T03:33:39Z", evidence[1]["ratesAsOf"])
        self.assertNotIn("t00000006-1111", router.ticket_reads)
        self.assertEqual([MODEL] * count, [request[0] for request in router.requests])
        self.assertEqual(1, len({request[1] for request in router.requests}))
        self.assertEqual([False, True] + [False] * len(prompts) + [False, True], [request[3] for request in router.requests])
        self.assertEqual([{"include_usage": True}] * count, [request[4] for request in router.requests])

        with interactive("--continue") as terminal:
            expect(terminal, f"fixture t{count:08x}-1111".encode())
            os.write(terminal, b"/session\r")
            expect(terminal, b"Total: $0.031")
        self.assertEqual(answers, messages())
        self.assertEqual(count, len(router.requests))


if __name__ == "__main__":
    unittest.main()
