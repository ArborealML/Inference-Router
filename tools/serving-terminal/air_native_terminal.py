"""Broker v1 and the private serial HIP worker terminal exchange."""

import os
import socket
import struct
import threading


SO_COOKIE = 57
BEGIN_TIMEOUT = 5.0


def endpoint():
    return os.environ.get("AIR_SERVING_TERMINAL_SOCKET")


def _read_exact(peer, length):
    data = bytearray()
    while len(data) < length:
        part = peer.recv(length - len(data))
        if not part:
            raise OSError("native terminal authority closed")
        data.extend(part)
    return bytes(data)


def _process_start(pid):
    with open(f"/proc/{pid}/stat", encoding="ascii") as stat:
        fields = stat.read().rsplit(")", 1)[1].split()
    if fields[0] in ("X", "Z"):
        raise OSError("native worker exited")
    return int(fields[19])


class Use:
    @classmethod
    def begin(cls, connection, address, kind):
        fd = connection.fileno()
        inode = os.fstat(fd).st_ino
        cookie, = struct.unpack("=Q", connection.getsockopt(socket.SOL_SOCKET, SO_COOKIE, 8))
        peer = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        try:
            peer.settimeout(BEGIN_TIMEOUT)
            peer.connect(address)
            peer.sendall(struct.pack(">BBQQ", 1, kind, inode, cookie))
            grant = _read_exact(peer, 16)
            return cls(peer, grant, kind)
        except BaseException:
            peer.close()
            raise

    def __init__(self, peer, grant, kind):
        self._gate = threading.Lock()
        self._peer = peer
        self._grant = grant
        self._kind = kind
        self._worker = None
        self._pending = set()
        self._issued = 0
        self._sealed = False

    def register(self, worker):
        with self._gate:
            if self._kind != 4 or self._sealed or self._peer is None:
                raise OSError("native terminal use cannot dispatch")
            if self._worker is not None and self._worker is not worker:
                raise OSError("native terminal worker changed")
            self._worker = worker
            self._issued += 1
            if self._issued > 0xffffffff:
                raise OSError("too many native terminal legs")
            tag = f"{self._grant.hex()}:{self._issued}"
            self._pending.add(tag)
            return tag

    def released(self, tag):
        with self._gate:
            if tag not in self._pending:
                return
            self._pending.remove(tag)
            publication = self._collect()
        self._publish(publication)

    def seal(self):
        with self._gate:
            self._sealed = True
            publication = self._collect()
        self._publish(publication)

    def fail(self):
        with self._gate:
            peer, self._peer = self._peer, None
        if peer is not None:
            peer.close()

    def _collect(self):
        if not self._sealed or self._pending or self._peer is None:
            return None
        peer, self._peer = self._peer, None
        if self._kind in (2, 3):
            return peer, (0, 0, 0)
        if self._issued == 0:
            peer.close()
            return None
        return peer, (self._worker.pid, self._worker.start, self._issued)

    def _publish(self, publication):
        if publication is None:
            return
        peer, evidence = publication
        with peer:
            try:
                if self._worker is None or self._worker.is_live():
                    peer.sendall(self._grant + struct.pack(">iQI", *evidence))
            except OSError:
                # The existing broker retains the unresolved use.
                pass


class SerialWorker:
    """One private pipe owner through response drain and native device release."""

    def __init__(self, process):
        self._process = process
        self.pid = process.pid
        self.start = _process_start(self.pid)
        self._gate = threading.Condition()
        self._active = None
        self._failed = False

    def is_live(self):
        try:
            return self._process.poll() is None and _process_start(self.pid) == self.start
        except (OSError, IndexError, ValueError):
            return False

    def start_leg(self, use, command, cancel):
        with self._gate:
            while self._active is not None and not self._failed and not cancel.is_set():
                self._gate.wait(0.1)
            if cancel.is_set():
                return None
            if self._failed or not self.is_live():
                raise OSError("native terminal worker unavailable")
            leg = _Leg(use, use.register(self))
            self._active = leg
            try:
                self._write(f"AIRGEN {leg.tag} {command}")
            except OSError:
                self._poison()
                raise
            return leg

    def stop(self, leg):
        with self._gate:
            if self._active is leg and not self._failed and not leg.native_released:
                try:
                    self._write(f"AIRSTOP {leg.tag}\n")
                except OSError:
                    self._poison()

    def drained(self, leg, converged):
        with self._gate:
            if self._active is not leg or self._failed:
                return
            if not converged:
                self._poison()
                return
            leg.drained = True
            self._finish(leg)

    def native_release(self, process, tag):
        with self._gate:
            leg = self._active
            if (not self._failed and self._process is process and leg is not None
                    and leg.tag == tag and not leg.native_released and self.is_live()):
                leg.native_released = True
                self._finish(leg)

    def eof(self, process):
        with self._gate:
            if self._process is process:
                self._poison()

    def _finish(self, leg):
        if leg.drained and leg.native_released:
            leg.use.released(leg.tag)
            self._active = None
            self._gate.notify_all()

    def _poison(self):
        self._failed = True
        if self._active is not None:
            self._active.use.fail()
        self._gate.notify_all()

    def _write(self, command):
        if self._process.stdin.write(command) != len(command):
            raise OSError("partial native terminal command")
        self._process.stdin.flush()


class _Leg:
    def __init__(self, use, tag):
        self.use = use
        self.tag = tag
        self.drained = False
        self.native_released = False
