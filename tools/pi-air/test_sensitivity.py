"""Exercise the shipped read-only sensitivity bridge with two real Pi extensions."""
from contextlib import contextmanager
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
from queue import Queue
import ssl
import subprocess
import tempfile
import threading
import time
import unittest

from install import extension_source
from test_turn_selection import FakeRouter, MODELS, Pi, RouterHandler


ROOT = Path(__file__).parent.resolve()
UNKNOWN = {"sensitivity": "unknown"}
GROUP = "a" * 32
PROOF = "R" * 43
ESCALATE = "E" * 43
INFER = "I" * 43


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
        self.requests = Queue()
        self.mutations = []
        self.chats = []
        self.fail = None
        self.call_tool = False
        self.outcomes = {}
        self.cost_scenario = None
        self.cost_tickets = {}
        self.cost_reads = []
        self.change_binding = None
        self.redirect_receipt = None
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
                self.shutdown()
                worker.join()


class StatusHandler(BaseHTTPRequestHandler):
    def log_message(self, *_args):
        pass

    def do_GET(self):
        proof = self.headers.get("Authorization")
        group = self.headers.get("X-Inference-Policy-Group")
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
            payload = json.dumps(state).encode()
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)
            return
        status = self.server.status
        self.server.requests.put((self.path, proof == f"Bearer {PROOF}", group))
        if self.path != "/admin/status" or proof != f"Bearer {PROOF}" or group != GROUP:
            self.send_error(403)
            return
        self.server.hold.wait(6)
        policy = {"Revision": 1, "Sensitive": False}
        if status is not None:
            revision, sensitive, admission = status
            policy["Effective"] = {"Revision": revision, "Sensitive": sensitive, "AdmissionState": admission}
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
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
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
            self.send_header("Content-Type", mime)
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)
        if self.path == "/v1/chat/completions":
            server.chats.append((proof == "Bearer " + INFER, group, self.headers.get("X-Inference-Thread"), body))
            if group != GROUP or proof != "Bearer " + INFER:
                return reply(403, {})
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
                ticket = f"t{len(server.chats):08x}-1234"
                attempt = "d" * 32
                state = {"Id": ticket, "ThreadId": self.headers["X-Inference-Thread"], "Model": body["model"],
                         "Engine": "fixture-hosted", "State": "Completed", "CommercialLiability": {
                             "Attempt": ("e" if fault == "wrong-attempt" else "d") * 32, "Disposition": "unresolved",
                         }, "InferenceCost": {"Attempt": attempt, "Route": "fixture-hosted", "Currency": "USD",
                             "Unit": "microusd", "Kind": "provider_reported", "Amount": 27000,
                             "ProviderReported": 27000, "ReportedSource": "json"}}
                server.cost_tickets[ticket] = (fault, state)
                if fault in {"rebound", "changed-proof"}:
                    server.change_binding(fault)
                return reply(200, stream, "text/event-stream", ticket=ticket,
                             cost_group="b" * 32 if fault == "wrong-group" else GROUP)
            return reply(200, stream, "text/event-stream")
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
            server.outcomes[operation] = {"Operation": operation, "Revision": revision + 1, "Sensitive": True,
                "CurrentRevision": revision + 1, "CurrentSensitive": True, "PossibleExposures": 0}
        if server.fail == "lost":
            return reply(503, {"error": {"code": "policy_group_unavailable"}})
        return reply(200, server.outcomes[operation])


@contextmanager
def pi_process(directory, env, extensions, session_file, enable_tool=False):
    command = ["pi", "--mode", "rpc", "--no-extensions", *(["--tools", "set_thread_sensitivity"] if enable_tool else ["--no-tools"]), "--no-skills", "--no-context-files",
               "--session", str(session_file), "--provider", "air", "--model", MODELS[0]]
    for extension in extensions:
        command += ["-e", str(extension)]
    with subprocess.Popen(command, env=env, cwd=directory, stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True) as process:
        pi = Pi(process)
        try:
            yield pi
        finally:
            pi.close()


def wait_for_result(path, labels, session, result=None):
    deadline = time.monotonic() + 10
    while time.monotonic() < deadline:
        if path.exists():
            lines = path.read_text().splitlines(keepends=True)
            for line in lines:
                if not line.endswith("\n"):
                    continue
                value = json.loads(line)
                if value["label"] in labels and value["sessionId"] == session and (result is None or value["result"] == result):
                    return value["result"]
        time.sleep(0.01)
    raise AssertionError(f"No matching sensitivity result for {labels}: {path.read_text() if path.exists() else "no callbacks"}")


class SessionSensitivityTest(unittest.TestCase):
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
                    pi.prompt(command)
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
                    notice(pi, "/sensitivity on", "unknown")
                    self.assertEqual([], status.mutations)
                    publish(row)
                    notice(pi, "/sensitivity on", "No separate escalation proof")
                    prompt(pi, "blocked before confirmation")
                    self.assertEqual(2, len(ordinary.snapshot()))
                row["escalateProofFile"] = str(directory / "escalate")
                row["inferenceProofFile"] = str(directory / "infer")
                publish(row)
                with start(saved) as pi:
                    status.fail = "stale"
                    notice(pi, "/sensitivity sensitive", "revision changed")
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
                with start(saved) as pi:
                    prompt(pi, "blocked across restart after lost acknowledgment")
                    self.assertEqual([], status.chats)
                    status.fail = None
                    notice(pi, "/sensitivity on", "confirmed sensitive at policy revision 12")
                    self.assertEqual(status.mutations[-2], status.mutations[-1])
                    self.assertTrue(all(valid and group == GROUP for valid, group, _ in status.mutations))
                    notice(pi, "/sensitivity", "sensitive (policy revision 12)")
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
            protected_write(read_proof, PROOF)
            protected_write(inference_proof, INFER)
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
                       "caFile": str(status.certificate)}

                def change_binding(fault):
                    if fault == "rebound":
                        publish({**row, "origin": foreign_origin})
                    else:
                        protected_write(read_proof, "C" * 43)

                status.change_binding = change_binding
                publish(row)
                scenarios = ("available", "wrong-group", "wrong-attempt", "denied", "redirect", "rebound", "changed-proof")
                with pi_process(directory, env, [entry], saved) as pi:
                    for scenario in scenarios:
                        status.cost_scenario = scenario
                        send(pi, "protected fixture " + scenario)
                        publish(row)
                        protected_write(read_proof, PROOF)
                    self.assertEqual(0.027, pi.send("get_session_stats")["cost"])
                stored = [record["message"] for line in saved.read_text().splitlines()
                          if (record := json.loads(line)).get("message", {}).get("role") == "assistant"][-len(scenarios):]
                self.assertEqual([0.027] + [0] * 6, [message["usage"]["cost"]["total"] for message in stored])
                details = [next(diagnostic["details"] for diagnostic in message["diagnostics"] if diagnostic["type"] == "air-cost")
                           for message in stored]
                self.assertEqual(["provider_reported"] + ["unknown"] * 6, [detail["kind"] for detail in details])
                self.assertEqual("d" * 32, details[0]["attempt"])
                self.assertEqual([(f"/admin/tickets/t{index:08x}-1234", True, GROUP) for index in (1, 3, 4, 5)],
                                 status.cost_reads)
                self.assertEqual([], ordinary_reads)
                self.assertEqual([], foreign.cost_reads)
                self.assertTrue(foreign.requests.empty())
                self.assertEqual(1, len(ordinary.snapshot()))
                self.assertEqual(len(scenarios), len(status.chats))
                with pi_process(directory, env, [entry], saved) as pi:
                    self.assertEqual(0.027, pi.send("get_session_stats")["cost"])
                self.assertEqual(len(scenarios), len(status.chats))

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
            with pi_process(directory, env, extensions, session_file) as pi:
                state = pi.send("get_state")
                self.assertEqual(state["sessionId"], session)
                self.assertEqual(Path(state["sessionFile"]), session_file)
                commands = pi.send("get_commands")["commands"]
                self.assertEqual(sum(row["name"] == "sensitivity" for row in commands), 1)

                def display(expected, command="/sensitivity"):
                    before = len(pi.seen)
                    posts = len(inference.snapshot())
                    pi.prompt(command)
                    def matches(event):
                        return event.get("method") == "notify" and event.get("message") == expected
                    if not any(matches(event) for event in pi.seen[before:]):
                        pi.wait(matches)
                    self.assertEqual(len(inference.snapshot()), posts)

                insensitive = {"sensitivity": "insensitive", "revision": 11}
                sensitive = {"sensitivity": "sensitive", "revision": 12}
                self.assertEqual(wait_for_result(results, {"load", "refresh"}, session, insensitive), insensitive)
                self.assertEqual(status.requests.get(timeout=5), ("/admin/status", True, GROUP))
                display("AIR sensitivity: insensitive (policy revision 11). Applies to the AIR policy group bound to this Pi session.")
                display("Lowering sensitivity is unavailable here. It requires separate, externally verified human authority.", "/sensitivity off")
                # Read-only control cannot authorize the first inference, even before a status read has finished.
                pi.prompt("no ordinary inference on a bound session")
                pi.settled()
                self.assertEqual(baseline_posts, len(inference.snapshot()))
                self.assertEqual(bindings.read_bytes(), original_bindings)

                def read(label, expected, source=session):
                    pi.prompt("/fixture-read-sensitivity " + label)
                    self.assertEqual(wait_for_result(results, {label}, source), expected)

                status.status = (12, True, "confirmed")
                read("changed", sensitive)
                display("AIR sensitivity: sensitive (policy revision 12). Applies to the AIR policy group bound to this Pi session.")
                status.status = (11, False, "confirmed")
                read("stale", UNKNOWN)
                status.status = (12, False, "confirmed")
                read("conflict", UNKNOWN)
                status.status = (13, False, "pending")
                read("pending", UNKNOWN)
                status.status = None
                read("legacy-status", UNKNOWN)
                status.status = (12, True, "confirmed")
                while not status.requests.empty():
                    status.requests.get_nowait()
                publish({key: value for key, value in binding.items() if key != "caFile"})
                read("untrusted-certificate", UNKNOWN)
                self.assertTrue(status.requests.empty())
                publish({**binding, "group": "b" * 32})
                read("wrong-group", UNKNOWN)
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
                read("unbound", UNKNOWN, unbound)
                display("AIR sensitivity: unknown. No verified policy group binding or confirmed status is available for this Pi session.")
                self.assertTrue(status.requests.empty())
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
                read("fork", UNKNOWN, forked)
                self.assertTrue(status.requests.empty())



if __name__ == "__main__":
    unittest.main()
