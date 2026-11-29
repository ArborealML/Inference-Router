#!/usr/bin/env python3
"""Capture the exact disposable backend processes and listener for the broker trial."""

import argparse
import ctypes
import errno
import json
import os
from pathlib import Path
import platform
import socket
import struct


def process(pid):
    proc = Path(f"/proc/{pid}")
    fields = (proc / "stat").read_text().rsplit(")", 1)[1].split()
    if fields[0] in ("X", "Z"):
        raise ValueError("disposable backend process has exited")
    return {"ProcessId": pid, "StartTicks": int(fields[19])}


def capture_listener(pid, port):
    libc = ctypes.CDLL(None, use_errno=True)
    pidfd_getfd = 438
    process_fd = os.pidfd_open(pid)
    matches = []
    try:
        for entry in Path(f"/proc/{pid}/fd").iterdir():
            try:
                target = os.readlink(entry)
            except FileNotFoundError:
                continue
            if not target.startswith("socket:["):
                continue
            fd = libc.syscall(pidfd_getfd, process_fd, int(entry.name), 0)
            if fd < 0:
                code = ctypes.get_errno()
                if code == errno.EBADF:
                    continue
                raise OSError(code, os.strerror(code))
            with socket.socket(fileno=fd) as listener:
                if listener.family != socket.AF_INET or not listener.getsockopt(socket.SOL_SOCKET, socket.SO_ACCEPTCONN):
                    continue
                address, bound_port = listener.getsockname()
                if address in ("127.0.0.1", "0.0.0.0") and bound_port == port:
                    cookie, = struct.unpack("=Q", listener.getsockopt(socket.SOL_SOCKET, 57, 8))
                    matches.append({"Number": int(entry.name), "Bound": {"Address": address, "Port": port},
                                    "Inode": os.fstat(fd).st_ino, "Cookie": cookie})
    finally:
        os.close(process_fd)
    if len(matches) != 1:
        raise ValueError("expected one owned IPv4 loopback listener")
    return matches[0]


def effective_uid(pid):
    return next(int(line.split()[2]) for line in Path(f"/proc/{pid}/status").read_text().splitlines()
                if line.startswith("Uid:"))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mode", choices=("baseline", "baseline-buffered", "native-held", "fd-held", "cancel", "prefill-cancel",
                                         "retirement-held", "bad-worker", "lost-proof"))
    parser.add_argument("handler_pid", type=int)
    parser.add_argument("worker_pid", type=int)
    parser.add_argument("port", type=int)
    parser.add_argument("model")
    parser.add_argument("profile")
    parser.add_argument("context", type=int)
    parser.add_argument("control_directory", type=Path)
    parser.add_argument("terminal_socket", type=Path)
    parser.add_argument("witness_file", type=Path)
    parser.add_argument("--operation-timeout-ms", type=int, default=120_000,
                        help="budget from checkout through retirement for each application (default: 120000)")
    args = parser.parse_args()
    if not 0 < args.operation_timeout_ms <= 2_147_483_647:
        parser.error("operation timeout must be a positive 32-bit millisecond duration")
    if os.geteuid() != 0 or platform.system() != "Linux" or platform.machine() != "x86_64":
        parser.error("requires disposable Linux x64 namespace with root pidfd access")
    if socket.if_nameindex() != [(1, "lo")]:
        parser.error("requires a network namespace with only loopback")
    namespaces = [os.stat(f"/proc/{pid}/ns/net") for pid in ("self", args.handler_pid, args.worker_pid)]
    if len({(ns.st_dev, ns.st_ino) for ns in namespaces}) != 1:
        parser.error("both backend processes must be in the disposable broker namespace")
    handler = process(args.handler_pid)
    worker = process(args.worker_pid)
    uid = effective_uid(args.handler_pid)
    if uid == 0 or uid != effective_uid(args.worker_pid):
        parser.error("both backend roles must have the same non-root UID")
    listener = capture_listener(args.handler_pid, args.port)
    if handler != process(args.handler_pid) or worker != process(args.worker_pid):
        parser.error("the backend lifetime changed during capture")
    control = args.control_directory.resolve(strict=True)
    terminal = args.terminal_socket.parent.resolve(strict=True) / args.terminal_socket.name
    if not control.is_dir() or terminal.exists() or any(control.iterdir()) or len(os.fsencode(terminal)) > 107:
        parser.error("use a fresh control directory and unused Unix path")
    witness = {"Mode": args.mode, "Model": args.model, "Profile": args.profile, "Context": args.context,
               "OperationTimeoutMs": args.operation_timeout_ms,
               "BackendUid": uid, "ControlDirectory": str(control), "TerminalSocket": str(terminal),
               "Backend": {"Handler": handler, "Worker": worker, "Listener": listener,
                           "Namespace": {"Device": namespaces[0].st_dev, "Inode": namespaces[0].st_ino}}}
    with args.witness_file.open("x") as destination:
        json.dump(witness, destination, indent=2)
        destination.write("\n")


if __name__ == "__main__":
    main()
