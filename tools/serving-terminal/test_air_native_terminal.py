import io
import os
import socket
import struct
import tempfile
import threading
import unittest
from concurrent.futures import ThreadPoolExecutor
from types import SimpleNamespace

from air_native_terminal import SO_COOKIE, SerialWorker, Use, _read_exact


class NativeTerminalTests(unittest.TestCase):
    def setUp(self):
        self.peer, self.proof = socket.socketpair()
        self.addCleanup(self.peer.close)
        self.addCleanup(self.proof.close)
        self.grant = bytes(range(16))
        self.use = Use(self.peer, self.grant, 4)
        self.cancel = threading.Event()
        self.process = SimpleNamespace(pid=os.getpid(), poll=lambda: None, stdin=io.StringIO())
        self.worker = SerialWorker(self.process)

    def test_register_drain_and_native_release_precede_the_one_receipt(self):
        first = self.worker.start_leg(self.use, "GEN 1 42\n", self.cancel)
        self.worker.drained(first, True)
        self.worker.native_release(object(), first.tag)
        self.worker.native_release(self.process, first.tag + "0")
        self.assert_unpublished()
        self.worker.stop(first)
        self.assertEqual(f"AIRGEN {first.tag} GEN 1 42\nAIRSTOP {first.tag}\n", self.process.stdin.getvalue())
        self.worker.native_release(self.process, first.tag)
        self.assert_unpublished()

        second = self.worker.start_leg(self.use, "GEN 1 43\n", self.cancel)
        self.worker.native_release(self.process, first.tag)
        self.use.seal()
        self.assert_unpublished()
        self.worker.native_release(self.process, second.tag)
        self.assert_unpublished()
        self.worker.drained(second, True)
        self.assertEqual(self.grant + struct.pack(">iQI", self.worker.pid, self.worker.start, 2),
                         _read_exact(self.proof, 32))
        self.assertEqual(b"", self.proof.recv(1))
        self.worker.native_release(self.process, second.tag)
        self.use.seal()

    def test_lost_pipe_never_becomes_a_positive_terminal(self):
        leg = self.worker.start_leg(self.use, "GEN 1 42\n", self.cancel)
        self.worker.drained(leg, False)
        self.worker.native_release(self.process, leg.tag)
        self.use.seal()
        self.assertEqual(b"", self.proof.recv(32))
        with self.assertRaises(OSError):
            self.worker.start_leg(self.use, "GEN 1 43\n", self.cancel)

    def test_zero_leg_cancellation_cannot_retire_an_application(self):
        self.cancel.set()
        self.assertIsNone(self.worker.start_leg(self.use, "GEN 1 42\n", self.cancel))
        self.use.seal()
        self.assertEqual("", self.process.stdin.getvalue())
        self.assertEqual(b"", self.proof.recv(32))

    def test_broker_v1_probe_joins_the_actual_accepted_socket(self):
        with tempfile.TemporaryDirectory() as directory, socket.socket(socket.AF_UNIX) as broker:
            path = os.path.join(directory, "terminal")
            broker.bind(path)
            broker.listen()
            broker.settimeout(2)
            with socket.socket() as listener, socket.socket() as client:
                listener.bind(("127.0.0.1", 0))
                listener.listen()
                client.connect(listener.getsockname())
                accepted, _ = listener.accept()
                with accepted, ThreadPoolExecutor(max_workers=1) as pool:
                    result = pool.submit(Use.begin, accepted, path, 2)
                    peer, _ = broker.accept()
                    with peer:
                        peer.settimeout(2)
                        cookie, = struct.unpack("=Q", accepted.getsockopt(socket.SOL_SOCKET, SO_COOKIE, 8))
                        self.assertEqual((1, 2, os.fstat(accepted.fileno()).st_ino, cookie),
                                         struct.unpack(">BBQQ", _read_exact(peer, 18)))
                        peer.sendall(self.grant[:5])
                        peer.sendall(self.grant[5:])
                        result.result(timeout=2).seal()
                        self.assertEqual(self.grant + bytes(16), _read_exact(peer, 32))

    def assert_unpublished(self):
        self.proof.setblocking(False)
        try:
            with self.assertRaises(BlockingIOError):
                self.proof.recv(32)
        finally:
            self.proof.setblocking(True)


if __name__ == "__main__":
    unittest.main()
