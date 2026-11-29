"""Test-only fd activation and an instrumented loopback fixture backend."""

import fcntl
import hashlib
import json
import os
import socket
import struct
import sys
import threading
import time
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path


def activate(uid, group, paths, command):
    listeners = []
    for name in paths:
        listener = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        listener.bind(name)
        os.chown(name, int(uid), int(group))
        os.chmod(name, 0o660)
        listener.listen(16)
        # Keep Python's descriptor object away from the activation descriptor range.
        listeners.append(fcntl.fcntl(listener, fcntl.F_DUPFD_CLOEXEC, 16))
        listener.close()

    for index, listener in enumerate(listeners):
        os.dup2(listener, 3 + index, inheritable=True)
    for listener in listeners:
        if listener < 3 or listener >= 3 + len(paths):
            os.close(listener)
    os.environ["LISTEN_FDS"] = str(len(paths))
    os.environ["LISTEN_PID"] = str(os.getpid())
    os.setgroups([])
    os.setgid(int(group))
    os.setuid(int(uid))
    os.execv(command[0], command)


def fixture_cgroup(directory):
    # Owned by the disposable test process. The scope never touches an existing group.
    import ctypes
    import re
    if not re.fullmatch(r"/sys/fs/cgroup/air-first-resident-test-[0-9a-f]{32}", directory):
        raise ValueError("bad disposable cgroup")
    root = Path(directory)
    root.mkdir()
    (root / "cgroup.procs").write_text(str(os.getpid()))
    libc = ctypes.CDLL(None, use_errno=True)
    group = os.open(root, os.O_DIRECTORY | os.O_CLOEXEC)

    def bpf(operation, arguments):
        value = libc.syscall(321, operation, ctypes.byref(arguments), ctypes.sizeof(arguments))
        if value < 0:
            error = ctypes.get_errno()
            raise OSError(error, f"fixture BPF operation {operation}: {os.strerror(error)}")
        return value

    def attach(program_type, attach_type, result):
        instructions = ctypes.create_string_buffer(struct.pack("=BBhiBBhi", 0xb7, 0, 0, result, 0x95, 0, 0, 0))
        license_name = ctypes.create_string_buffer(b"GPL")
        load = ctypes.create_string_buffer(120)
        struct.pack_into("=IIQQ", load, 0, program_type, 2, ctypes.addressof(instructions), ctypes.addressof(license_name))
        struct.pack_into("=I", load, 68, attach_type)
        fd = bpf(5, load)
        try:
            request = ctypes.create_string_buffer(struct.pack("=IIIIIII", group, fd, attach_type, 2, 0, 0, 0))
            bpf(8, request)
        finally:
            os.close(fd)

        identities = (ctypes.c_uint32 * 16)()
        query = ctypes.create_string_buffer(40)
        struct.pack_into("=IIIIQI", query, 0, group, attach_type, 1, 0, ctypes.addressof(identities), 16)
        bpf(16, query)
        count = struct.unpack_from("=I", query, 24)[0]
        return list(identities)[:count]

    def identity(path):
        status = os.stat(path)
        return {"Device": status.st_dev, "Inode": status.st_ino}

    try:
        policy = {"BootId": Path("/proc/sys/kernel/random/boot_id").read_text().strip(),
                  "Enforcer": process_identity(os.getpid()), "NetworkNamespace": identity("/proc/self/ns/net"),
                  "Cgroup": directory, "CgroupIdentity": identity(root),
                  "DevicePrograms": attach(15, 6, 0), "IngressPrograms": attach(8, 0, 1),
                  "EgressPrograms": attach(8, 1, 1)}
        print(json.dumps(policy), flush=True)
        while True:
            time.sleep(30)
    finally:
        os.close(group)


def move_before_exec(directory, uid, gid, command):
    (Path(directory) / "cgroup.procs").write_text(str(os.getpid()))
    os.setgroups([])
    os.setgid(int(gid))
    os.setuid(int(uid))
    os.execv(command[0], command)


def process_identity(pid):
    fields = Path(f"/proc/{pid}/stat").read_text().rsplit(")", 1)[1].split()
    return {"ProcessId": pid, "StartTicks": int(fields[19])}


def cookie(sock):
    return struct.unpack("=Q", sock.getsockopt(socket.SOL_SOCKET, 57, 8))[0]


def exact(peer, count):
    data = b""
    while len(data) < count:
        more = peer.recv(count - len(data))
        if not more:
            raise OSError("terminal peer refused the exact accepted socket")
        data += more
    return data


def render(application, context):
    request = json.loads(application)
    prepared = ("fixture native template: " + request["messages"][0]["content"] + "\nassistant:").encode("utf-8")
    tokens = len(prepared) // 2
    return {"BodySha256": hashlib.sha256(application).hexdigest().upper(),
            "RenderedTokensSha256": hashlib.sha256(prepared).hexdigest().upper(),
            "PromptTokens": tokens, "OutputAllowance": request["max_tokens"], "Context": context, "ContextReserve": 8}


def backend(port, model, context, slots, terminal, release, receipts, stop, tuning_path=None, split=None):
    port, context, slots = map(int, (port, context, slots))
    # This CPU child stands in for one completed worker leg. It never receives weights.
    dispatch, compute = socket.socketpair()
    worker = os.fork()
    if worker == 0:
        dispatch.close()
        if split == "separate-worker":
            os.dup2(compute.fileno(), 99, inheritable=True)
            os.execv(sys.executable, [sys.executable, "-I", __file__, "fixture-worker"])
        while command := compute.recv(1):
            if command == b"H":
                compute.sendall(b"A")
                for _ in range(3000):
                    if Path(release).exists():
                        break
                    threading.Event().wait(0.01)
                else:
                    os._exit(1)
            compute.sendall(b"R")
        os._exit(0)
    compute.close()
    worker_identity = process_identity(worker)
    worker_lock = threading.Lock()
    native_lock = threading.Lock()
    tune_active = set()
    tune_samples = {}
    bad_release_leases = set()

    def native_leg():
        with worker_lock:
            dispatch.sendall(b"W")
            if exact(dispatch, 1) != b"R":
                raise OSError("fixture worker did not complete the leg")

    def log_tuning(action, use, detail):
        with open(receipts + ".tuning", "a", encoding="utf-8") as target:
            target.write(json.dumps({"action": action, "use": use, **detail}) + "\n")

    def tuning_mode():
        try:
            return Path(release + ".tuning-mode").read_text().strip()
        except FileNotFoundError:
            return ""

    def known(value):
        return {"Kind": "known", "Value": value}

    def fixture_target(profile, recipe, capability):
        digest = "a" * 64
        return {"Model": known(model), "Tier": known(profile), "Quantization": known("fixture"),
                "RuntimeBuild": known("disposable-fixture"), "WeightsSha256": known(digest), "ExecutableSha256": known(digest),
                "TokenizerSha256": known(digest), "TemplateSha256": known(digest), "RecipeSha256": known(recipe.lower()),
                "SharedSettingsSha256": known(digest), "CachePolicySha256": known(digest), "DeadlinePolicySha256": known(digest),
                "AdapterSha256": known(capability.lower()), "NominalContext": known(context), "ObservedContext": known(context),
                "UsableContext": known(context - 8), "ConfiguredSlots": known(slots), "ObservedSlots": known(slots)}

    def fixture_hardware():
        unknown = {"Kind": "unknown"}
        unlimited = {"Kind": "unlimited"}
        return {"PhysicalRamBytes": known(1073741824), "PhysicalSwapBytes": known(0), "RamLimitBytes": unlimited,
                "RamPlusSwapLimitBytes": unlimited, "SwapOnlyLimitBytes": unlimited, "LimitSource": known("fixture"),
                "CpuModel": known("fixture"), "CpuAffinitySha256": known("b" * 64), "CpuQuota": unlimited, "Gpus": known([]),
                "Os": known("linux"), "Driver": unknown, "Power": unknown, "Thermals": unknown, "Background": unknown}

    def wait_for_release():
        for _ in range(3000):
            if Path(release).exists():
                return True
            threading.Event().wait(0.01)
        return False

    def mark_terminal_cut(stage, use, inode, accepted_cookie):
        path = Path(receipts + ".terminal-cut")
        path.write_bytes(json.dumps({"Stage": stage, "Use": use, "Inode": inode, "Cookie": accepted_cookie}).encode())

    class Handler(BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"

        def log_message(self, *args):
            pass

        def answer(self, kind, value, application=None, stream=False, tune_sample=False):
            with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as peer:
                peer.settimeout(30)
                inode = os.fstat(self.connection.fileno()).st_ino
                accepted_cookie = cookie(self.connection)
                peer.connect(terminal)
                peer.sendall(struct.pack(">BBQQ", 1, kind, inode, accepted_cookie))
                use = exact(peer, 16)
                native_id = str(uuid.UUID(bytes_le=use))
                legs = 0
                if application is not None:
                    with open(receipts, "a", encoding="utf-8") as target:
                        target.write(json.dumps({
                            "pid": os.getpid(), "inode": inode, "cookie": accepted_cookie,
                            "use": use.hex(), "sha256": hashlib.sha256(application).hexdigest()
                        }) + "\n")
                held_count = kind == 6 and tuning_mode() == "hold-count"
                terminal_cut = next((mode for mode in ("fd-first", "native-first", "cancel")
                                     if application and ("terminal-cut-" + mode).encode() in application), None)
                held_response = held_count or (application is not None and
                    (b"hold-inference-response" in application or (tune_sample and tuning_mode() == "stall")))
                if terminal_cut in ("fd-first", "cancel"):
                    with worker_lock:
                        dispatch.sendall(b"H")
                        if exact(dispatch, 1) != b"A":
                            raise OSError("fixture worker did not enter its controlled leg")
                if held_count:
                    log_tuning("count-held", native_id, {"sha256": ""})
                if tune_sample:
                    measured = render(application, context)
                    with native_lock:
                        tune_active.add(native_id)
                    log_tuning("sample-begin", native_id, {"sha256": measured["BodySha256"]})
                    if held_response:
                        wait_for_release()
                    attempts = 2 if tuning_mode() == "retry" else 1
                    for _ in range(attempts):
                        native_leg()
                    legs = attempts
                    with native_lock:
                        tune_active.remove(native_id)
                        tune_samples[native_id] = (measured, attempts)
                    log_tuning("sample-end", native_id, {"attempts": attempts, "sha256": measured["BodySha256"]})
                    value["usage"] = {"prompt_tokens": measured["PromptTokens"], "completion_tokens": measured["OutputAllowance"]}
                    value["choices"][0]["finish_reason"] = "length"
                elif held_response and not wait_for_release():
                    return
                if kind in (5, 6):
                    native_leg()
                    legs = 1
                    value = value(native_id)
                if stream:
                    result = b"\n".join(b"data: " + line for line in json.dumps(value, indent=2).encode().splitlines())
                    result += b"\n\n" if terminal_cut == "cancel" else b"\n\ndata: [DONE]\n\n"
                else:
                    result = json.dumps(value, separators=(",", ":")).encode()
                try:
                    self.send_response(200)
                    self.send_header("Content-Type", "text/event-stream" if stream else "application/json")
                    if terminal_cut != "cancel":
                        self.send_header("Content-Length", str(len(result)))
                    self.send_header("Connection", "close")
                    self.end_headers()
                    self.wfile.write(result)
                    self.wfile.flush()
                    if kind == 6:
                        log_tuning("count-response-flushed", native_id, {"sha256": ""})
                except (BrokenPipeError, ConnectionResetError):
                    if not held_response:
                        raise
                if terminal_cut is not None:
                    if terminal_cut != "native-first":
                        if terminal_cut == "cancel":
                            self.connection.settimeout(15)
                            try:
                                if self.connection.recv(1, socket.MSG_PEEK) != b"":
                                    raise OSError("controlled client had not departed")
                            except ConnectionResetError:
                                pass
                        self.rfile.close()
                        self.connection.close()
                        mark_terminal_cut("fd-closed", native_id, inode, accepted_cookie)
                        with worker_lock:
                            if exact(dispatch, 1) != b"R":
                                raise OSError("fixture worker did not finish the controlled leg")
                    else:
                        native_leg()
                    peer.sendall(use + struct.pack(">IQI", worker, worker_identity["StartTicks"], 1))
                    if terminal_cut == "native-first":
                        mark_terminal_cut("native-sent", native_id, inode, accepted_cookie)
                        if not wait_for_release():
                            return
                    self.close_connection = True
                    return
                if application is not None and (b"held-original" in application or b"queued-original" in application):
                    if not wait_for_release():
                        return
                if kind == 4 and not tune_sample:
                    native_leg()
                    legs = 1
                identity = (worker, worker_identity["StartTicks"], legs) if legs else (0, 0, 0)
                peer.sendall(use + struct.pack(">IQI", *identity))
                if kind == 6:
                    log_tuning("count-terminal-sent", native_id, {"sha256": ""})
            self.close_connection = True

        def tune(self, body):
            profile, recipe, capability, exclusion, incarnation = Path(tuning_path).read_text().splitlines()
            lease = str(uuid.UUID(self.headers["X-Air-Tune-Lease"]))
            challenge = str(uuid.UUID(self.headers["X-Air-Tune-Challenge"]))
            if self.path.endswith("/count"):
                requested_use = str(uuid.UUID(self.headers["X-Air-Tune-Use"]))
                log_tuning("count-received", requested_use, {"sha256": hashlib.sha256(body).hexdigest().upper()})
                receipt = render(body, context)
                if tuning_mode() == "count-reserve-drift":
                    receipt["ContextReserve"] = 0

                def counted(native_id):
                    log_tuning("count", native_id, {"sha256": receipt["BodySha256"], "body_bytes": len(body),
                                                    "prompt_tokens": receipt["PromptTokens"], "reserve": receipt["ContextReserve"]})
                    if receipt["ContextReserve"] == 0:
                        log_tuning("count-reserve-drift", native_id, {"sha256": receipt["BodySha256"]})
                    return {"Lease": lease, "Challenge": challenge, "Use": native_id, "CapabilitySha256": capability,
                            "ExclusionSha256": exclusion, "MediaInputs": 0, "ExactFinalPreparation": True, "Count": receipt}

                self.answer(6, counted)
                return

            def observed(native_id):
                probe_challenge = challenge
                drain = self.headers.get("X-Air-Tune-Drain") == "1"
                log_tuning("drain-observe" if drain else "observe", native_id, {"sha256": exclusion})
                with native_lock:
                    active = len(tune_active)
                    if drain and tuning_mode() == "malformed-release" and lease not in bad_release_leases:
                        bad_release_leases.add(lease)
                        probe_challenge = str(uuid.uuid4())
                        log_tuning("malformed-release", native_id, {"sha256": exclusion})
                    measured = tune_samples.get(str(uuid.UUID(self.headers["X-Air-Tune-Original-Use"]))) if self.headers.get(
                        "X-Air-Tune-Original-Use") else None
                sample = None
                if measured is not None and tuning_mode() != "missing-metric":
                    count, attempts = measured
                    sample = {"Request": str(uuid.UUID(self.headers["X-Air-Tune-Original"])),
                              "Use": str(uuid.UUID(self.headers["X-Air-Tune-Original-Use"])),
                              "BodySha256": count["BodySha256"], "RenderedTokensSha256": count["RenderedTokensSha256"],
                              "Complete": True, "Admitted": True, "Attempts": attempts, "Errors": attempts - 1,
                              "PromptTokens": count["PromptTokens"], "OutputAllowance": count["OutputAllowance"], "ReusedTokens": 0,
                              "ServedOutputTokens": count["OutputAllowance"], "DecodeWorkTokens": count["OutputAllowance"],
                              "PrefillMicroseconds": 10000, "DecodeMicroseconds": 20000, "ContextReserve": count["ContextReserve"]}
                return {"Lease": lease, "Use": native_id,
                        "Idle": {"Challenge": probe_challenge, "CapabilitySha256": capability, "ExclusionSha256": exclusion,
                                 "Active": active, "Queued": 0, "Context": context, "Slots": slots, "RouteIncarnation": int(incarnation)},
                        "ContextReserve": 8, "ExactSettings": True, "Target": fixture_target(profile, recipe, capability),
                        "Hardware": fixture_hardware(), "Measurement": sample}

            self.answer(5, observed)

        def do_GET(self):
            if self.path.endswith("/models"):
                self.answer(2, {"data": [{"id": model, "status": {"value": "loaded"}}]})
            else:
                self.answer(3, {"n_ctx": context, "total_slots": slots,
                                "default_generation_settings": {"n_ctx": context}})

        def do_POST(self):
            body = self.rfile.read(int(self.headers["Content-Length"]))
            if tuning_path and self.path in ("/_air/tuning/v1/observe", "/_air/tuning/v1/count"):
                self.tune(body)
                return
            request = json.loads(body)
            if request.get("stream"):
                self.answer(4, {"id": "fixture-successor", "object": "chat.completion.chunk", "model": model,
                                "choices": [{"index": 0, "delta": {"content": "successor-only"},
                                             "finish_reason": "stop"}]}, body, stream=True,
                            tune_sample=bool(tuning_path and request.get("reasoning_effort") == "none"))
            else:
                self.answer(4, {"id": "fixture-incumbent", "object": "chat.completion", "model": model,
                                "choices": [{"index": 0, "message": {"role": "assistant", "content": "incumbent-only"},
                                             "finish_reason": "stop"}]}, body)

    with ThreadingHTTPServer(("127.0.0.1", port), Handler) as server:
        ns = os.stat("/proc/self/ns/net")
        identity = {
            "Handler": process_identity(os.getpid()), "Worker": worker_identity,
            "Namespace": {"Device": ns.st_dev, "Inode": ns.st_ino},
            "Listener": {"Number": server.socket.fileno(), "Bound": {"Address": "127.0.0.1", "Port": port},
                         "Inode": os.fstat(server.socket.fileno()).st_ino, "Cookie": cookie(server.socket)}
        }
        print(json.dumps(identity), flush=True)
        server.timeout = 0.1
        try:
            while not Path(stop).exists():
                server.handle_request()
        finally:
            dispatch.close()
            os.waitpid(worker, 0)


def stale_listener(port, receipts):
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as listener:
        listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        listener.bind(("127.0.0.1", int(port)))
        listener.listen(16)
        print(os.getpid(), flush=True)
        while True:
            peer, _ = listener.accept()
            with peer:
                peer.settimeout(15)
                payload = peer.recv(65536)
                if payload:
                    with open(receipts, "a", encoding="utf-8") as target:
                        target.write(f"{len(payload)}\n")


if sys.argv[1] == "activate":
    cut = sys.argv.index("--")
    activate(sys.argv[2], sys.argv[3], sys.argv[4:cut], sys.argv[cut + 1:])
elif sys.argv[1] == "backend":
    backend(*sys.argv[2:])
elif sys.argv[1] == "fixture-cgroup":
    fixture_cgroup(sys.argv[2])
elif sys.argv[1] == "fixture-cgroup-exec":
    move_before_exec(sys.argv[2], sys.argv[3], sys.argv[4], sys.argv[5:])
elif sys.argv[1] == "fixture-worker":
    with socket.socket(fileno=99) as worker_socket:
        while worker_socket.recv(1):
            worker_socket.sendall(b"R")
elif sys.argv[1] == "render-count":
    for body in sys.stdin.buffer:
        print(json.dumps(render(body.rstrip(b"\n"), int(sys.argv[2]))), flush=True)
elif sys.argv[1] == "stale":
    stale_listener(*sys.argv[2:])
else:
    raise SystemExit(2)
