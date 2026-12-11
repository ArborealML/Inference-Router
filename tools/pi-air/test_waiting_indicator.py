"""Drive the installed interactive Pi composer through a queued AIR ticket."""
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
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


@unittest.skipUnless(shutil.which("pi"), "requires an installed Pi terminal")
class WaitingIndicatorTest(unittest.TestCase):
    def test_queued_recovers_after_repeated_outages_and_truncated_json(self):
        self.exercise(503)

    def test_refused_admin_access_stops_polling_and_the_stream_completes(self):
        self.exercise(403)

    def test_streaming_usage_updates_decode_before_final_event(self):
        self.exercise(403, engine="hyper_classic")

    def test_restart_wait_composer_and_interactive_reload_guard(self):
        self.exercise(403, restart=True)

    def exercise(self, failure_status, engine="maya", restart=False):
        release = threading.Event()
        restart_completed = threading.Event()
        first_ticket_requested = threading.Event()
        allow_ticket_snapshot = threading.Event()
        generating = threading.Event()
        late = threading.Event()
        finish = threading.Event()
        payloads = []
        executing = threading.Event()
        polls = []
        polled_again = threading.Event()
        first_queue_marker = "fixture-q1"
        model = {"Id": "composer-fixture", "DefaultProfile": "short", "Aliases": [],
                 "Profiles": [{"Name": "short", "MaxContext": 32768, "MaxSlots": 1}]}

        class Router(BaseHTTPRequestHandler):
            def log_message(self, *args):
                pass

            def do_GET(self):
                if self.path.startswith("/admin/events?"):
                    self.send_response(200)
                    self.end_headers()
                    release.wait(30)
                    return
                if self.path == "/admin/catalog":
                    result = {"Instance": "fixture", "Generation": 1, "DefaultModel": model["Id"],
                              "Engines": [{"Name": engine, "Models": [model]}]}
                elif self.path == "/admin/status":
                    result = {"Engines": []}
                elif self.path == "/admin/tickets/test-ticket":
                    polls.append(1)
                    if restart and len(polls) == 1:
                        first_ticket_requested.set()
                        if not allow_ticket_snapshot.wait(8):
                            return
                    if len(polls) > 2:
                        polled_again.set()
                    if len(polls) == 2 or (failure_status == 503 and 3 <= len(polls) <= 5):
                        self.send_error(failure_status)
                        return
                    if failure_status == 503 and len(polls) == 6:
                        self.send_response(200)
                        self.end_headers()
                        self.wfile.write(b'{"Id":"test-ticket",')
                        return
                    result = {"Id": "test-ticket", "ThreadId": self.server.thread_id,
                              "Model": model["Id"], "State": "Executing" if executing.is_set() else "Queued"}
                    if restart and len(polls) == 1:
                        result["Engine"] = first_queue_marker
                    elif len(polls) >= 3 and not executing.is_set():
                        result["Engine"] = "fixture-reobserved"
                else:
                    self.send_error(404)
                    return
                self.send_response(200)
                self.end_headers()
                self.wfile.write(json.dumps(result).encode())

            def do_POST(self):
                payloads.append(json.loads(self.rfile.read(int(self.headers["Content-Length"]))))
                self.server.thread_id = self.headers["X-Inference-Thread"]
                if restart and not restart_completed.is_set():
                    self.send_response(503)
                    self.send_header("Content-Type", "application/json")
                    self.send_header("Retry-After", "1")
                    self.end_headers()
                    self.wfile.write(b'{"error":{"code":"service_draining"}}')
                    return
                self.send_response(200)
                self.send_header("Content-Type", "text/event-stream")
                self.send_header("X-Inference-Ticket", "test-ticket")
                self.end_headers()
                self.wfile.write(b": waiting for admission\n\n")
                self.wfile.flush()
                release.wait(30)
                try:
                    if payloads[-1].get("return_progress"):
                        self.wfile.write(b'data: {"choices":[],"prompt_progress":{"cache":175,"processed":475,"total":1000,"time_ms":1500}}\n\n')
                        self.wfile.flush()
                    generating.wait(35)
                    def send_delta(delta, tokens):
                        event = {"choices": [{"index": 0, "delta": delta}]}
                        if engine == "hyper_classic":
                            event["usage"] = {"completion_tokens": tokens}
                        self.wfile.write(b"data: " + json.dumps(event).encode() + b"\n\n")

                    send_delta({"reasoning_content": "thinking"}, 1)
                    self.wfile.flush()
                    time.sleep(0.65)
                    send_delta({"content": "streamed answer"}, 11)
                    self.wfile.flush()
                    if engine == "maya":
                        late.wait(35)
                        self.wfile.write(b'data: {"choices":[],"prompt_progress":{"cache":0,"processed":5,"total":10,"time_ms":1000}}\n\n')
                        self.wfile.flush()
                    finish.wait(35)
                    self.wfile.write(b'data: {"timings":{"prompt_per_second":314.25,"predicted_per_second":22.5},"choices":[{"index":0,"delta":{"content":"finished"},'
                                     b'"finish_reason":"stop"}]}\n\ndata: [DONE]\n\n')
                except OSError:
                    pass

        with ThreadingHTTPServer(("127.0.0.1", 0), Router) as server, tempfile.TemporaryDirectory() as tmp:
            threading.Thread(target=server.serve_forever, daemon=True).start()
            master, slave = pty.openpty()
            termios.tcsetwinsize(slave, (40, 130))

            def expect(text, forbidden=None):
                deadline = time.monotonic() + 30
                screen = b""
                matches = (lambda line: text in line) if isinstance(text, bytes) else text.search
                while not matches(screen):
                    remaining = deadline - time.monotonic()
                    if remaining <= 0 or not select.select([master], [], [], remaining)[0]:
                        rendered = re.sub(rb"\x1b\[[0-9;?]*[a-zA-Z]", b"", screen)
                        self.fail(f"Pi did not render {text!r}: {rendered.decode(errors='replace')[-2000:]}")
                    screen = (screen + os.read(master, 32768))[-64000:]
                    if forbidden:
                        self.assertNotIn(forbidden, screen, "composer changed before AIR confirmed dispatch")
                return next(row for row in reversed(screen.split(b"\x1b[2K")) if matches(row))

            pending = b""
            rows = {}
            frame_end = b"\x1b[?2026l"
            row_update = re.compile(rb"\x1b\[(\d+);1H\x1b\[2K(.*?)(?=\x1b\[\d+;\d+H|$)", re.S)
            control = re.compile(rb"\x1b\[[0-9;?]*[a-zA-Z]|\x1b\]8;;\x07")
            composer = re.compile(r"^── [\u2800-\u28ff] (.+?) ─")

            def read_composer_frame(deadline):
                nonlocal pending
                while frame_end not in pending:
                    remaining = deadline - time.monotonic()
                    if remaining <= 0 or not select.select([master], [], [], remaining)[0]:
                        return False
                    pending += os.read(master, 32768)
                frame, _, pending = pending.partition(frame_end)
                if b"\x1b[2J" in frame:
                    rows.clear()
                for row, text in row_update.findall(frame):
                    rows[int(row)] = control.sub(b"", text).decode(errors="replace")
                return True

            def displayed_composer():
                return next((match[1] for row in rows.values() if (match := composer.match(row))), None)

            def expect_composer(label, marker=None, *, until_marker=None, hold_first_ticket=False):
                deadline = time.monotonic() + 30
                reached_marker = False
                while True:
                    displayed = displayed_composer()
                    if marker is None and displayed == label:
                        return
                    if marker is not None and any(marker in row for row in rows.values()):
                        self.assertEqual(label, displayed, f"composer when Pi displayed {marker!r}")
                        if not hold_first_ticket or (reached_marker and first_ticket_requested.is_set()):
                            return
                        # Observe another frame while the first ticket lookup remains held.
                        reached_marker = True
                    elif until_marker is not None:
                        self.assertEqual(label if reached_marker else until_marker, displayed,
                                         f"composer while awaiting {marker!r}")
                    if not read_composer_frame(deadline):
                        self.fail(f"Pi did not display composer {label!r} and {marker!r}. Current composer: {displayed!r}")

            wire = Path(tmp) / "wire-capabilities.json"
            dialect = "llama" if engine == "maya" else "hyper"
            wire.write_text(json.dumps({"engines": {engine: {"dialect": dialect}}}))
            env = {"PATH": os.environ["PATH"], "PI_CODING_AGENT_DIR": tmp, "PI_OFFLINE": "1",
                   "PI_AIR_BASE_URL": f"http://127.0.0.1:{server.server_port}/v1",
                   "PI_AIR_WIRE_CAPABILITIES_FILE": str(wire), "TERM": "xterm-256color"}
            entry = Path(__file__).resolve().with_name("index.mjs")
            args = ["pi", "--no-extensions", "-e", str(entry), "--no-tools", "--no-session",
                    "--no-mcp", "--no-skills", "--no-context-files", "--provider", "air", "--model", model["Id"], "Say hello"]
            try:
                with subprocess.Popen(args, stdin=slave, stdout=slave, stderr=slave, env=env, cwd=tmp) as pi:
                    try:
                        if restart:
                            restart_label = "Waiting for AIR restart"
                            expect_composer(restart_label)
                            os.write(master, b"/reload\r")
                            expect_composer(restart_label, "Wait for the current response to finish before reloading.",
                                            until_marker=restart_label)
                            self.assertFalse(polls, "Pi polled a ticket during the restart wait")
                            restart_completed.set()
                            expect_composer("Working", "AIR · admitted", until_marker=restart_label, hold_first_ticket=True)
                            allow_ticket_snapshot.set()
                            expect_composer("Waiting", first_queue_marker, until_marker="Working")
                        else:
                            expect(b"Waiting")
                        if failure_status == 503:
                            expect(b"status unavailable (last known Queued)", forbidden=b"Working")
                            recovered = expect(b"fixture-reobserved", forbidden=b"Working")
                            self.assertNotIn(b"status unavailable", recovered)
                            executing.set()
                            expect(b"Working")
                        else:
                            if restart:
                                expect_composer("Waiting", "status unavailable (Ticket HTTP 403)", until_marker="Waiting")
                                no_repoll_deadline = time.monotonic() + 1.7
                                while read_composer_frame(no_repoll_deadline):
                                    self.assertEqual("Waiting", displayed_composer(), "composer after ticket access refusal")
                                self.assertFalse(polled_again.is_set(), "access refusal restarted ticket polling")
                            else:
                                expect(b"status unavailable (Ticket HTTP 403)", forbidden=b"Working")
                                self.assertFalse(polled_again.wait(1.7), "access refusal restarted ticket polling")
                        release.set()
                        if engine == "maya":
                            progress_row = expect(b"prefill 200.0")
                            self.assertIn(b"Reading Context (47.5%)", progress_row)
                            self.assertLess(progress_row.index(b"prefill"), progress_row.index(b"Reading Context"))
                            self.assertLess(progress_row.index(b"decode"), progress_row.index(b"composer-fixture"))
                            self.assertTrue(payloads[-1]["timings_per_token"])
                        else:
                            self.assertTrue(payloads[-1]["stream_options"]["continuous_usage_stats"])
                            self.assertNotIn("return_progress", payloads[-1])
                        generating.set()
                        expect(b"Reasoning")
                        if engine == "maya":
                            response_row = expect(b"decode ~")
                            self.assertIn(b"Responding", response_row)
                            self.assertNotIn(b"%", response_row)
                            late.set()
                            late_row = expect(b"prefill 5.0")
                            self.assertIn(b"Responding", late_row)
                        else:
                            # Ten new tokens in roughly 650 ms; assert a measured rate before releasing the final event.
                            expect(re.compile(rb"decode [0-9]+\.[0-9] tok/s"))
                        finish.set()
                        rates = expect(b"decode 22.5 tok/s")
                        self.assertIn(b"prefill 314.3", rates)
                        self.assertNotIn(b"test-ticket", rates)
                        if restart:
                            self.assertGreaterEqual(len(payloads), 2)
                            self.assertTrue(all(body == payloads[0] for body in payloads))
                    finally:
                        allow_ticket_snapshot.set()
                        generating.set()
                        finish.set()
                        late.set()
                        pi.terminate()
                        release.set()
            finally:
                os.close(slave)
                os.close(master)
                server.shutdown()


if __name__ == "__main__":
    unittest.main()
