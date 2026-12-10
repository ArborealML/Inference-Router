"""Exercise Pi 1.3's request and automatic compaction paths against a loopback fake."""
import json
import os
from pathlib import Path
import queue
import sys
import subprocess
import tempfile
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import unittest


class PromptBudgetTest(unittest.TestCase):
    def test_launcher_output_matches_registered_model_budget(self):
        from contextlib import nullcontext
        from types import SimpleNamespace
        from unittest.mock import Mock, patch

        source = Path(__file__).resolve().parent
        def engine(name, id, window, **fields):
            return {"Name": name, "Models": [{"Id": id, "DefaultProfile": "default", "Aliases": [],
                    "Profiles": [{"Name": "default", "MaxContext": window, "MaxSlots": 1}], **fields}]}

        cases = [
            ("renamed", [engine("route", "renamed", 262144)], {"route": {"dialect": "llama", "models": {
                "renamed": {"maxOutputTokens": 65536},
            }}}, [], 262144, 65536),
            ("DeepSeek-lookalike", [engine("route", "DeepSeek-lookalike", 262144)], {}, [], 262144, 32768),
            ("other", [engine("route", "other", 262144), engine("backup", "variant", 262144, Aliases=["OTHER"])],
             {"route": {"dialect": "llama", "models": {"other": {"maxOutputTokens": 65536}}}}, [], 262144, 32768),
            ("small", [engine("route", "small", 8192)], {"route": {"dialect": "openai", "models": {
                "small": {"maxOutputTokens": 3000},
            }}}, [], 8192, 2048),
            ("observed", [engine("route", "observed", 1, Profiles=[], DefaultProfile=None)], {},
             [{"Engine": "route", "Healthy": True, "LoadedModels": ["observed"], "ActiveContextWindow": 40960}], 40960, 10240),
            ("hosted", [engine("route", "hosted", 1, Profiles=[], DefaultProfile=None, ConfiguredContextWindow=262144)],
             {"route": {"dialect": "openai", "models": {"hosted": {"maxOutputTokens": 2048}}}}, [], 262144, 2048),
        ]
        script = '''
            import { parseCatalog, parseWireCapabilities, piModel } from "./catalog.mjs";
            const [catalog, status, caps] = JSON.parse(process.argv[1]);
            const row = parseCatalog(catalog, parseWireCapabilities(caps)).models.get(catalog.DefaultModel);
            const model = piModel(row, null, status);
            console.log(JSON.stringify([model.contextWindow, model.maxTokens]));
            '''
        provider = SimpleNamespace(RefuseRedirect=Mock(), read_json=lambda response, _limit: response)
        with patch.dict(sys.modules, air_provider=provider), tempfile.TemporaryDirectory() as directory:
            import pi_air_launcher
            path = Path(directory) / "router.toml"
            path.write_text('listen = "http://127.0.0.1:8321"')
            capabilities = Path(directory) / "wire.json"
            for model, engines, offers, status, window, limit in cases:
                with self.subTest(model=model):
                    catalog = {"DefaultModel": model, "Engines": engines}
                    caps = {"engines": offers}
                    capabilities.write_text(json.dumps(caps))
                    extension = subprocess.check_output(["node", "--input-type=module", "-e", script,
                                                         json.dumps([catalog, status, caps])], cwd=source, text=True)
                    self.assertEqual([window, limit], json.loads(extension))
                    opener = Mock()
                    opener.open.side_effect = [nullcontext(catalog), nullcontext({"Engines": status})]
                    with patch.dict(os.environ, PI_AIR_WIRE_CAPABILITIES_FILE=str(capabilities)), \
                            patch("urllib.request.build_opener", return_value=opener):
                        self.assertEqual((model, window, limit), pi_air_launcher.router_provider(path)[3:6])
            with patch.dict(os.environ, PI_AIR_WIRE_CAPABILITIES_FILE=str(capabilities.with_suffix(".missing"))):
                with self.assertRaises(FileNotFoundError):
                    pi_air_launcher.router_provider(path)

    def test_running_upgrade_then_oversized_prompt_after_downgrade(self):
        posts = []
        old_entry_markers = []
        shutdown = threading.Event()
        profiles = [{"Name": name, "MaxContext": window, "MaxSlots": 1}
                    for name, window in [("short", 32768), ("long", 262144)]]
        model = {"Id": "demo", "DefaultProfile": "short", "Aliases": [], "Profiles": profiles}

        class Router(BaseHTTPRequestHandler):
            def log_message(self, *args):
                pass

            def do_GET(self):
                if self.path.startswith("/admin/events?"):
                    self.send_response(200)
                    self.send_header("Content-Type", "text/event-stream")
                    self.end_headers()
                    shutdown.wait(30)
                    return
                if self.path == "/admin/catalog":
                    data = {"Instance": "fixture", "Generation": 1, "DefaultModel": "demo",
                            "Engines": [{"Name": "remote", "Models": [model]}]}
                else:
                    if self.path != "/admin/status":
                        self.send_error(404)
                        return
                    data = {"Engines": []}
                self.send_response(200)
                self.end_headers()
                self.wfile.write(json.dumps(data).encode())

            def do_POST(self):
                old_entry_markers.append(self.headers.get("X-Fixture-Old-Entry"))
                posts.append((self.headers["X-Inference-Required-Context"], self.headers["X-Inference-Thread"]))
                self.rfile.read(int(self.headers["Content-Length"]))
                self.send_response(200)
                self.send_header("Content-Type", "text/event-stream")
                self.end_headers()
                self.wfile.write(b'data: {"choices":[{"index":0,"delta":{"content":"ok"},'
                                 b'"finish_reason":"stop"}]}\n\ndata: [DONE]\n\n')

        with ThreadingHTTPServer(("127.0.0.1", 0), Router) as server, tempfile.TemporaryDirectory() as tmp:
            threading.Thread(target=server.serve_forever, daemon=True).start()
            directory = Path(tmp)
            (directory / "settings.json").write_text(json.dumps({"retry": {"enabled": False}}))
            source = Path(__file__).resolve().parent
            installation = directory / "pi-air"
            installation.mkdir()
            entry = installation / "index.mjs"
            helper = installation / "catalog.mjs"
            # The earlier installation used a separate catalog helper and predated the sensitivity bridge.
            old_entry = (source / entry.name).read_text().replace("requestFits", "previousFits")
            old_entry = old_entry.replace('import { attachSessionSensitivity, sensitivityRefreshEvent } from "./sensitivity.mjs";\n', "")
            old_entry = old_entry.replace("const {captureInference: captureSensitivityGuard, readCatalog: readScopedCatalog} = attachSessionSensitivity(pi);", "const captureSensitivityGuard = () => async (input, init, send) => ({response: await send(input, init)}); const readScopedCatalog = undefined, sensitivityRefreshEvent = 'fixture-no-sensitivity';")
            entry.write_text(old_entry.replace("const headers = new Headers(init.headers);",
                                               'const headers = new Headers(init.headers); headers.set("X-Fixture-Old-Entry", "yes");'))
            helper.write_text((source / helper.name).read_text().replace("requestFits", "previousFits"))
            (installation / "restart.mjs").write_bytes((source / "restart.mjs").read_bytes())
            launcher = directory / "launcher.py"
            launcher.write_text("from pi_air_launcher import router_provider\n")
            reload_command = directory / "reload.mjs"
            reload_command.write_text('export default pi => pi.registerCommand("fixture-reload", '
                                      '{handler: async (_, ctx) => ctx.reload()});')
            args = ["pi", "--no-extensions", "-e", str(entry), "-e", str(reload_command),
                    "--mode", "rpc", "--no-tools", "--no-session", "--provider", "air", "--model", "demo"]
            wire = directory / "wire.json"
            wire.write_text('{"engines":{}}')
            env = {**os.environ, "PI_CODING_AGENT_DIR": tmp, "PI_OFFLINE": "1",
                   "PI_AIR_WIRE_CAPABILITIES_FILE": str(wire),
                   "PI_AIR_BASE_URL": f"http://127.0.0.1:{server.server_port}/v1"}
            with subprocess.Popen(args, stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True,
                                  env=env, cwd=tmp) as pi:
                events = queue.Queue()

                def read():
                    for line in pi.stdout:
                        events.put(json.loads(line))

                def wait(predicate):
                    while True:
                        event = events.get(timeout=10)
                        self.assertNotEqual(event["type"], "extension_error", event)
                        if predicate(event):
                            return event

                def prompt(message):
                    pi.stdin.write(json.dumps({"type": "prompt", "message": message}) + "\n")
                    pi.stdin.flush()
                    reply = wait(lambda e: e["type"] == "response" and e["command"] == "prompt")
                    self.assertTrue(reply["success"], reply)

                threading.Thread(target=read, daemon=True).start()
                try:
                    prompt("/context 32k")
                    prompt("first")
                    wait(lambda e: e["type"] == "agent_settled")
                    subprocess.run([sys.executable, str(source / "install.py"), str(launcher)], check=True)
                    prompt("/fixture-reload")
                    prompt("/context 256k")
                    prompt("fits")
                    wait(lambda e: e["type"] == "agent_settled")
                    prompt("/context 32k")
                    prompt("z" * 150000)
                    failure = wait(lambda e: e["type"] == "message_end" and e["message"]["role"] == "assistant")
                    self.assertEqual("error", failure["message"]["stopReason"])
                    self.assertIn("reserve", failure["message"]["errorMessage"])
                    wait(lambda e: e["type"] == "agent_settled")
                    self.assertEqual(["32768", "262144"], [window for window, _ in posts])
                    self.assertEqual(["yes", None], old_entry_markers)
                    self.assertTrue(posts[0][1])
                    self.assertEqual(posts[0][1], posts[1][1])
                finally:
                    pi.terminate()
                    shutdown.set()
                    server.shutdown()


if __name__ == "__main__":
    unittest.main()
