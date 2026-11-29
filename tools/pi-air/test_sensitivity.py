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
from test_turn_selection import FakeRouter, MODELS, Pi


ROOT = Path(__file__).parent.resolve()
UNKNOWN = {"sensitivity": "unknown"}
GROUP = "a" * 32
PROOF = "R" * 43


def protected_write(path, content):
    staging = path.with_suffix(".new")
    with os.fdopen(os.open(staging, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600), "w") as stream:
        stream.write(content)
    staging.replace(path)


class ScopedStatus(ThreadingHTTPServer):
    def __init__(self, directory):
        super().__init__(("127.0.0.1", 0), StatusHandler)
        self.certificate = directory / "fixture-ca.pem"
        key = directory / "fixture-tls-key.pem"
        subprocess.run(["openssl", "req", "-x509", "-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:P-256",
                        "-nodes", "-subj", "/CN=fixture", "-addext", "subjectAltName=IP:127.0.0.1", "-days", "1",
                        "-keyout", str(key), "-out", str(self.certificate)], check=True, capture_output=True)
        self.certificate.chmod(0o644)
        tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        tls.load_cert_chain(self.certificate, key)
        self.socket = tls.wrap_socket(self.socket, server_side=True)
        self.status = (11, False, "confirmed")
        self.requests = Queue()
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


@contextmanager
def pi_process(directory, env, extensions, session_file):
    command = ["pi", "--mode", "rpc", "--no-extensions", "--no-tools", "--no-skills", "--no-context-files",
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
    def test_scoped_read_current_session_in_both_load_orders(self):
        for order in ("reader-first", "air-first"):
            with self.subTest(order=order), tempfile.TemporaryDirectory(prefix="air-pi-sensitivity-") as directory:
                self.exercise(Path(directory), order)

    def exercise(self, directory, order):
        session_file = directory / "approved.jsonl"
        unbound_file = directory / "unbound.jsonl"
        bindings = directory / "bindings.json"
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
                display("Use /sensitivity to show this session’s policy. Changes require separate AIR authorization.", "/sensitivity sensitive")
                pi.prompt("/context 1m")
                pi.prompt("first ordinary message")
                pi.settled()
                pi.prompt("/context floor 64k")
                pi.prompt("second ordinary message")
                pi.settled()
                posts = inference.snapshot()[baseline_posts:]
                self.assertEqual([row["user"] for row in posts], ["first ordinary message", "second ordinary message"])
                self.assertEqual([row["floor"] for row in posts], [None, "65536"])
                self.assertTrue(all(row["profile"] is None and row["context"] is None for row in posts))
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
                observed = []
                while not status.requests.empty():
                    observed.append(status.requests.get_nowait())
                self.assertIn(("/admin/status", True, "b" * 32), observed)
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
