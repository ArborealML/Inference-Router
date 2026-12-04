"""Exercise air top row boundaries and repaints in an isolated tmux terminal."""
import argparse
from contextlib import suppress
from concurrent.futures import ThreadPoolExecutor
import http.client
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
from pathlib import Path
import re
import shlex
import socket
import subprocess
import tempfile
import threading
import time


class Router(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def deny_mutation(self):
        self.server.mutations.append((self.command, self.path))
        self.send_error(405)

    do_POST = do_PUT = do_PATCH = do_DELETE = deny_mutation

    def catalog(self):
        phase = self.server.catalog_phase
        generation = {"initial": 1, "updated": 2, "empty": 3}.get(phase)
        tag = f'"fixture-{generation}"'
        match = self.headers.get("If-None-Match")
        self.server.catalog_tags.append(match)
        if phase == "denied":
            self.send_response(403)
            self.end_headers()
            return
        self.send_response(304 if match == tag else 200)
        self.send_header("ETag", tag)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        if match == tag:
            return

        def profile(name, context, slots):
            return dict(Name=name, MaxContext=context, MaxSlots=slots)

        def model(name, *profiles):
            return dict(Id=name, Aliases=[], DefaultProfile=None, Profiles=profiles)

        engines = [] if phase == "empty" else [
            dict(Name="catalog-west", Models=[model("shared-model", profile("west-exact", 524288, 2))]),
            dict(Name="catalog-east", Models=[model("cold-model"), model("shared-model",
                profile("quarter-one", 262144, 1), profile("quarter-four", 262144, 4),
                profile("half", 524288, 2), profile("one-million", 1048576, 1))]),
        ]
        if phase == "updated":
            engines.reverse()
            engines[0]["Models"].append(model("added-model"))
        with suppress(BrokenPipeError, ConnectionResetError):
            self.wfile.write(json.dumps(dict(Instance="fixture", Generation=generation, DefaultModel="shared-model",
                                             Engines=engines)).encode())

    def do_GET(self):
        self.server.paths.append(self.path)
        if self.path == "/admin/catalog":
            self.catalog()
            return
        if self.path.startswith("/admin/status"):
            self.server.status_reads += 1
            if self.server.host_phase == "stale":
                self.send_response(503)
                self.end_headers()
                return
        self.send_response(200)
        if self.path.startswith("/admin/events"):
            self.send_header("Content-Type", "text/event-stream")
            self.end_headers()
            with suppress(BrokenPipeError, ConnectionResetError):
                for seq in range(1, 121):
                    event = dict(Seq=seq, Timestamp="2026-01-01T00:00:00Z", Kind="engine.health", Engine="alpha")
                    self.wfile.write(f"data: {json.dumps(event)}\n\n".encode())
                    self.wfile.flush()
                    time.sleep(.1)
        elif self.path == "/admin/tickets/fixture-ticket":
            self.end_headers()
            self.wfile.write(json.dumps(dict(Id="fixture-ticket", ThreadId="fixture-thread", Model="fixture-model",
                                             QueuedAt="2026-01-01T00:00:00Z", State="Executing")).encode())
        elif self.path.startswith("/admin/thread-previews"):
            self.end_headers()
            self.server.preview_reads += 1
            rows = [dict(ThreadId=name, Title=name, TicketId=name, Model="model", State="Executing")
                    for name in ("first", "second")]
            ticket = "second" if self.path.endswith("ticket=second") else "first"
            detail = dict(TicketId=ticket, User=ticket + " prompt", Reply=f"live reply {self.server.preview_reads}")
            self.wfile.write(json.dumps(dict(Threads=rows, Detail=detail)).encode())
        else:
            self.end_headers()
            engines = [dict(Engine=name, Healthy=True, SwitchingToward=None, Inflight=0,
                            LoadedModels=[name + "-model"]) for name in ("alpha", "zulu")]
            payload = dict(Engines=engines, QueueDepths={"fixture-model": 1} if self.server.queue_ready else {})
            if self.server.host_phase:
                engines.extend([
                    dict(Engine="cloud", Healthy=True, Inflight=1, LoadedModels=["provider-model"]),
                    dict(Engine="loose-a", Healthy=True, Inflight=2, LoadedModels=["loose-model"]),
                    dict(Engine="loose-z", Healthy=True, Inflight=3, LoadedModels=["switching-model"], SwitchingToward="next"),
                    dict(Engine="cold-retained", Healthy=False, Inflight=0, LoadedModels=["offline-model"]),
                ])
                parts = [f"part-{index:02}" for index in range(12)]
                engines.extend(dict(Engine=part, Healthy=True, SwitchingToward=None, Inflight=0,
                                    LoadedModels=[part + "-model"], ActiveContextWindow=8192,
                                    ActiveSlots=self.server.status_reads) for part in parts)
                payload["Hosts"] = [
                    dict(Kind="machine", Provenance="configured-hint", Id="one", Name="First host",
                         Locality="local", Engines=["alpha", "cold-retained"]),
                    dict(Kind="machine", Provenance="enrollment", Id="two", Name="Second host",
                         Locality="remote", Engines=["zulu", *parts], ManagerLinks=[
                             dict(State="unavailable" if self.server.host_phase == "reordered" else "reachable",
                                  ObservedAt="2026-01-01T00:00:00Z")]),
                    dict(Kind="provider", Provenance="provider-declaration", Id="cloud", Name="Example provider",
                         Engines=["cloud"]),
                    dict(Kind="unassigned", Provenance="unassigned", Id="loose-z", Name="loose-z", Engines=["loose-z"],
                         ManagerLinks=[dict(State="not-accepting" if self.server.host_phase == "reordered" else "reachable",
                                            ObservedAt="2026-01-01T00:00:00Z")]),
                    dict(Kind="unassigned", Provenance="unassigned", Id="loose-a", Name="loose-a", Engines=["loose-a"]),
                ]
                if self.server.host_phase == "reordered":
                    rows = payload["Hosts"]
                    payload["Hosts"] = [rows[2], rows[4], rows[3], *rows[:2]]
                elif self.server.host_phase == "removed":
                    del payload["Hosts"][1]
            self.wfile.write(json.dumps(payload).encode())


def check(binary):
    with tempfile.TemporaryDirectory() as directory, ThreadingHTTPServer(("127.0.0.1", 0), Router) as server:
        server.preview_reads = 0
        server.status_reads = 0
        server.host_phase = None
        server.queue_ready = False
        server.paths = []
        server.mutations = []
        server.catalog_phase = "initial"
        server.catalog_tags = []
        target = "monitor"
        threading.Thread(target=server.serve_forever, daemon=True).start()
        def tmux(*args):
            return subprocess.check_output(["tmux", "-S", directory + "/socket", *args], text=True)

        def screen():
            return tmux("capture-pane", "-pt", target)

        def key(name):
            tmux("send-keys", "-t", target, name)

        def expect(*parts, absent=()):
            for _ in range(100):
                text = screen()
                if all(part in text for part in parts) and all(part not in text for part in absent):
                    return text
                time.sleep(.05)
            raise AssertionError((parts, text))

        def expect_host_row(name, *columns):
            for _ in range(100):
                text = screen()
                rows = [[cell.strip() for cell in line.strip("│").split("│")] for line in text.splitlines()]
                matches = [row for row in rows if len(row) == 5 and row[0] == name]
                if len(matches) == 1 and matches[0][1:] == list(columns):
                    return
                time.sleep(.05)
            raise AssertionError((name, columns, text))

        def styled_lines():
            lines = tmux("capture-pane", "-ept", "monitor").splitlines()
            style = re.compile(r"\x1b\[[0-9;:]*m")
            return [(style.sub("", line).strip(" │"), tuple(style.findall(line))) for line in lines]

        def host_detail_window():
            labels = ("Engine part-", "Engine readiness", "Reported models", "Router in flight", "Slots ")
            return [(re.sub(r"Slots \d+", "Slots current", line), style)
                    for line, style in styled_lines() if any(label in line for label in labels)]

        def expect_host_start(heading, selection_style):
            for _ in range(100):
                lines = styled_lines()
                if (heading, selection_style) in lines:
                    return
                time.sleep(.05)
            raise AssertionError(("Expected focused first line of host detail", heading, lines))

        def scroll_host_details():
            key("Tab")
            tmux("send-keys", "-t", "monitor", *(["Down"] * 30))
            expect("Engine part-", absent=("Engine zulu",))

        def expect_host_poll(after, *labels):
            for _ in range(100):
                current = server.status_reads
                text = screen()
                if current > after and f"Slots {current} " in text and all(label in text for label in labels):
                    return current, text
                time.sleep(.05)
            raise AssertionError("Expected a refreshed host poll at the scrolled detail position.")

        url = f"http://127.0.0.1:{server.server_port}"
        try:
            tmux("new-session", "-d", "-s", "monitor", "-x", "80", "-y", "24",
                 shlex.join([str(binary.resolve()), "top", "-s", url]))
            expect("[1 Hosts]", "2 Engines", "3 Queues", "4 Events", "5 Threads", "6 Models", "Host inventory unavailable")
            key("2")
            initial = expect("[2 Engines]", "alpha  healthy", "zulu-model")
            key("Up")
            time.sleep(.2)
            assert "alpha  healthy" in screen(), screen()
            key("Down")
            expect("zulu  healthy")
            key("Down")
            # Span multiple status polls while the event feed is also changing.
            for _ in range(30):
                time.sleep(.2)
                text = screen()
                assert "zulu  healthy" in text and "zulu-model" in text, text
                assert initial.splitlines()[1:4] == text.splitlines()[1:4], text
            key("Tab")
            key("Up")
            key("Down")
            expect("zulu  healthy")
            key("3")
            expect("[3 Queues]", "No queued requests")
            key("Up")
            key("Down")
            time.sleep(.2)
            assert "No queued requests" in screen(), screen()
            key("4")
            expect("[4 Events]", "engine.health")
            key("Left")
            key("Left")
            expect("zulu  healthy")
            # SGR mouse coordinates are one-based and include the window border.
            column = screen().splitlines()[1].index("3 Queues") + 1
            for edge in ("M", "m"):
                click = f"\x1b[<0;{column};2{edge}".encode()
                tmux("send-keys", "-t", "monitor", "-H", *(f"{byte:02x}" for byte in click))
            expect("[3 Queues]", "No queued requests")
            assert server.preview_reads == 0
            key("Left")
            key("Left")
            expect("[1 Hosts]", "Host inventory unavailable")
            tmux("resize-window", "-t", "monitor", "-x", "100", "-y", "40")
            server.host_phase = "ready"
            expect("[1 Hosts]", "Engine alpha")
            expect_host_row("Host", "Kind", "Availability", "In flight", "Serving")
            expect_host_row("First host", "Local machine", "1/2 engines ready", "0", "alpha-model")
            expect_host_row("Example provider", "Provider", "Unknown", "1", "Configured provider-model")
            expect_host_row("Unassigned", "—", "1/2 engines ready", "5", "loose-model")
            key("Down")
            expect("Enrolled execution host", "Engine zulu", "Manager reachable")
            scroll_host_details()
            detail_before_poll = host_detail_window()
            selection_styles = [style for _, style in detail_before_poll if style]
            assert len(selection_styles) == 1, detail_before_poll
            [selection_style] = selection_styles
            read = server.status_reads
            for _ in range(2):
                read, text = expect_host_poll(read)
                window = host_detail_window()
                assert window == detail_before_poll, (detail_before_poll, window, text)
            server.host_phase = "reordered"
            _, text = expect_host_poll(read, "Engine part-", "Example provider")
            window = host_detail_window()
            assert window == detail_before_poll, (detail_before_poll, window, text)
            anchor = [line.strip(" │") for line in text.splitlines() if "Engine part-" in line][-1]
            tmux("resize-window", "-t", "monitor", "-x", "96", "-y", "38")
            expect(anchor)
            key("Escape")
            key("Up")
            expect("Engine alpha", absent=("Engine part-",))
            key("Tab")
            expect_host_start("First host  Local machine", selection_style)
            key("Escape")
            key("Down")
            expect("Engine zulu", "Manager link unavailable")
            server.host_phase = "stale"
            expect("Engine zulu", "Stale status received")
            expect_host_row("Second host", "Remote machine", "Stale", "0", "part-00-model, part-01-model +11")
            server.host_phase = "ready"
            expect("Engine zulu", "Manager reachable")
            scroll_host_details()
            server.host_phase = "removed"
            expect("Configured commercial provider", "Configured models provider-model", absent=("Second host",))
            expect_host_start("Example provider  Provider", selection_style)
            key("Escape")
            server.host_phase = "ready"
            expect("Second host", "Configured commercial provider")
            key("Up")
            expect("Engine zulu", "Manager reachable")
            assert server.preview_reads == 0
            key("Tab")
            key("5")
            expect("[5 Threads]", "first prompt", "live reply")
            key("Down")
            expect("second prompt", "live reply")
            reads = server.preview_reads
            expect("second prompt", f"live reply {reads + 1}")
            key("Tab")
            key("1")
            expect("[1 Hosts]", "Engine zulu")
            time.sleep(.3)
            reads = server.preview_reads
            time.sleep(.8)
            assert server.preview_reads == reads, "Preview polling continued outside Threads."
            key("Down")
            key("Down")
            expect("Execution host unknown for these engines", "Engine loose-a")
            key("Enter")
            tmux("send-keys", "-t", "monitor", *(["Down"] * 14))
            expect("Engine loose-z", "Switch target next", "Reported models switching-model")
            server.host_phase = "reordered"
            expect_host_row("Unassigned", "—", "1/2 engines ready", "5", "loose-model")
            expect("Engine loose-z", "Switch target next", "Manager not accepting work at")
            tmux("resize-window", "-t", "monitor", "-x", "80", "-y", "32")
            expect_host_row("Unassigned", "—", "1/2 engines ready", "5", "loose-model")
            key("Right")
            expect("[2 Engines]", "zulu  healthy")
            server.queue_ready = True
            key("3")
            expect("[3 Queues]", "│fixture-model│1")
            key("Enter")
            expect("[4 Events]", "reported model fixture-model")
            key("Escape")
            expect("[3 Queues]", "fixture-model")

            assert not server.catalog_tags, "The hidden Models tab fetched the catalog."
            key("6")
            expect("[6 Models]", "cold-model", "No profiles", "256k × 1/4 · 512k × 2 · 1M × 1")
            key("Down")
            expect("Engine catalog-east", "one-million", "1,048,576 × 1")
            key("Down")
            expect("Engine catalog-west", "west-exact")
            server.catalog_phase = "updated"
            expect("added-model", "Engine catalog-west", "west-exact")
            assert '"fixture-1"' in server.catalog_tags
            tmux("resize-window", "-t", "monitor", "-x", "64", "-y", "30")
            expect("[6 Models]", "Engine catalog-west", "west-exact")
            key("Right")
            expect("[1 Hosts]")
            reads = len(server.catalog_tags)
            time.sleep(2.2)
            assert len(server.catalog_tags) == reads, "The catalog was fetched outside Models."
            key("Left")
            expect("[6 Models]", "Engine catalog-west", "west-exact")
            server.catalog_phase = "denied"
            expect("Catalog unavailable (HTTP 403)", absent=("shared-model", "west-exact"))
            server.catalog_phase = "empty"
            expect("No configured model placements.")
            assert not server.mutations, server.mutations

            tmux("new-window", "-d", "-t", "monitor:", "-n", "ticket",
                 shlex.join([str(binary.resolve()), "top", "-s", url, "--ticket", "fixture-ticket"]))
            target = "monitor:ticket"
            expect("[4 Events]", "Following fixture-ticket", "State Executing")
            key("Escape")
            expect("[1 Hosts]", "Example provider")
            key("q")
            target = "monitor"
            assert all(path.startswith(("/admin/events?", "/admin/status?", "/admin/thread-previews")) or
                       path in ("/admin/catalog", "/admin/tickets/fixture-ticket") for path in server.paths), server.paths
            key("q")
        finally:
            subprocess.run(["tmux", "-S", directory + "/socket", "kill-server"], check=False)
            server.shutdown()


def event(delta):
    return (f"data: {json.dumps(dict(choices=[dict(index=0, delta=delta)]))}\r\n\r\n").encode()


class Provider(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_GET(self):
        if self.path.endswith("/models"):
            body = json.dumps(dict(data=[dict(id="qwen-3.8-flash-next", meta=dict(n_ctx=131072))])).encode()
        else:
            body = b'{"n_ctx":131072,"total_slots":8}'
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(body)

    def do_POST(self):
        self.rfile.read(int(self.headers["Content-Length"]))
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.end_headers()
        with suppress(BrokenPipeError, ConnectionResetError):
            for ready, frame in zip(self.server.gates, self.server.frames, strict=True):
                if not ready.wait(15):
                    return
                split = len(frame) // 2
                self.wfile.write(frame[:split])
                self.wfile.flush()
                self.wfile.write(frame[split:])
                self.wfile.flush()


def check_relay(binary, credit):
    with tempfile.TemporaryDirectory(prefix="air-top-preview-") as directory, \
            ThreadingHTTPServer(("127.0.0.1", 0), Provider) as provider, ThreadPoolExecutor() as pool:
        provider.frames = [
            b": fixture provider comment\r\n" + event(dict(reasoning_content="\x1b[31mplanning")),
            event(dict(tool_calls=[dict(index=0, id="fixture-call", function=dict(name="look\u202eup"))])),
            event(dict(tool_calls=[dict(index=0, function=dict(arguments='{"path":"fixture\\\\notes"}'))])),
            event(dict(content="fixture answer")),
            event(dict(content="x" * (70 * 1024))),
            b"data: [DONE]\r\n\r\n",
        ]
        provider.gates = [threading.Event() for _ in provider.frames]
        threading.Thread(target=provider.serve_forever, daemon=True).start()
        with socket.socket() as free:
            free.bind(("127.0.0.1", 0))
            port = free.getsockname()[1]
        tmux_socket = str(Path(directory) / "socket")
        route = f"http://127.0.0.1:{port}"
        config = Path(directory) / "router.toml"
        safe = Path(__file__).resolve().parents[2] / "samples/router.safe-smoke.toml"
        config.write_text(
            f"stream_buffer_limit_bytes = {credit}\n"
            + safe.read_text().split("\n[engine.hyperqwen]", 1)[0]
            .replace("http://127.0.0.1:8399", route)
            .replace("http://127.0.0.1:18021/v1", f"http://127.0.0.1:{provider.server_port}/v1")
        )

        def tmux(*args):
            return subprocess.check_output(["tmux", "-S", tmux_socket, *args], text=True)

        def read(path):
            connection = http.client.HTTPConnection("127.0.0.1", port, timeout=2)
            try:
                connection.request("GET", path)
                reply = connection.getresponse()
                return reply.status, reply.getheader("Cache-Control"), reply.read()
            finally:
                connection.close()

        def wait_for(check, name):
            deadline = time.monotonic() + 8
            while time.monotonic() < deadline:
                with suppress(ConnectionError, http.client.HTTPException):
                    if check():
                        return
                time.sleep(.05)
            raise AssertionError(f"Timed out waiting for {name}.")

        def ready():
            status, _, response = read("/admin/status")
            return status == 200 and any(
                engine["Healthy"] and "qwen-3.8-flash-next" in engine["LoadedModels"]
                and engine["ActiveProfile"] == "128k" and engine["ActiveContextWindow"] == 131072
                for engine in json.loads(response)["Engines"]
            )

        def post():
            body = json.dumps(dict(model="qwen-3.8-flash-next", stream=True, messages=[
                dict(role="user", content="previous prompt"), dict(role="user", content="latest prompt"),
                dict(role="tool", content="previous tool result"),
            ]))
            connection = http.client.HTTPConnection("127.0.0.1", port, timeout=12)
            try:
                connection.request("POST", "/v1/chat/completions", body,
                                   {"Content-Type": "application/json", "X-Inference-Thread": "preview-fixture"})
                reply = connection.getresponse()
                assert reply.status == 200, reply.status
                return reply.read()
            finally:
                connection.close()

        first = ["[5 Threads]", "User", "latest prompt", "Reasoning", "[31mplanning"]
        stages = [first, first + ["Tool calls", "look up", "fixture-call"],
                  first + ['{"path":"fixture\\\\notes"}'], first + ["Assistant", "fixture answer"],
                  first + ["Some preview details were omitted."]]

        with (Path(directory) / "router.log").open("wb") as log:
            router = subprocess.Popen([str(binary), "serve", "--foreground", "--config", str(config)],
                                      stdout=log, stderr=subprocess.STDOUT)
            try:
                wait_for(ready, "the healthy fixture model and its verified serving profile")
                tmux("new-session", "-d", "-s", "monitor", "-x", "100", "-y", "48",
                     shlex.join([str(binary), "top", "-s", route]))
                wait_for(lambda: "[1 Hosts]" in tmux("capture-pane", "-pt", "monitor"), "the Hosts tab")
                tmux("send-keys", "-t", "monitor", "5")
                in_flight = pool.submit(post)
                for gate, words in zip(provider.gates[:-1], stages, strict=True):
                    gate.set()

                    def drawn():
                        rendered = tmux("capture-pane", "-pt", "monitor")
                        assert "\u202e" not in rendered and "\x1b" not in rendered
                        return all(word in rendered for word in words)

                    wait_for(drawn, ", ".join(words))
                    assert not in_flight.done(), "Expected an in-flight preview."
                status, cache, preview = read("/admin/thread-previews")
                detail = json.loads(preview)["Detail"]
                assert status == 200 and cache == "no-store"
                assert detail["User"] == "latest prompt" and detail["Reply"] == "fixture answer" and detail["Omitted"]
                assert detail["Choices"][0]["ToolCalls"][0]["Arguments"] == '{"path":"fixture\\\\notes"}'
                provider.gates[-1].set()
                wire = in_flight.result(timeout=12)
                while wire.startswith(b": [router keepalive "):
                    wire = wire.split(b"\n\n", 1)[1]
                assert wire == b"".join(provider.frames), "The router changed the provider stream."
            finally:
                for gate in provider.gates:
                    gate.set()
                subprocess.run(["tmux", "-S", tmux_socket, "kill-server"], check=False, stderr=subprocess.DEVNULL)
                router.terminate()
                try:
                    router.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    router.kill()
                    router.wait()
                provider.shutdown()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("binary", type=Path)
    parser.add_argument("--relay", action="store_true", help="Check live preview over a disposable native relay.")
    args = parser.parse_args()
    if args.relay:
        for credit in (0, 262_144):
            check_relay(args.binary.resolve(), credit)
    else:
        check(args.binary)
