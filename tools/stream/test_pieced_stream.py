"""Tests for pieced_stream.py: python3 -m unittest discover tools/stream"""
import json
import random
import socket
import threading
import time
import unittest

import pieced_stream as ps


def motion(seq):
    return {"seq": seq, "t": seq * 0.01, "ax": 0.0, "ay": 0.0, "az": 0.0, "gx": 0.0, "gy": 0.0, "gz": 0.0,
            "qx": 0.0, "qy": 0.0, "qz": 0.0, "qw": 1.0}


def packet(*seqs):
    """A motion packet's sample list: newest first, like the sender builds it."""
    return [motion(s) for s in seqs]


def wait_for(condition, timeout=3.0):
    deadline = time.monotonic() + timeout
    while not condition():
        if time.monotonic() > deadline:
            return False
        time.sleep(0.01)
    return True


class ClientSessionTests(unittest.TestCase):
    def setUp(self):
        self.session = ps.ClientSession(("udp", ("127.0.0.1", 1)), "udp", 1)

    def seqs(self, samples):
        return [s["seq"] for s in self.session.accept_motion(samples)]

    def test_repeated_samples_are_handled_once(self):
        self.assertEqual(self.seqs(packet(1)), [1])
        self.assertEqual(self.seqs(packet(2, 1)), [2])
        self.assertEqual(self.seqs(packet(3, 2, 1)), [3])
        self.assertEqual((self.session.received, self.session.dropped, self.session.recovered), (3, 0, 0))

    def test_lost_packet_is_recovered_from_the_next(self):
        self.seqs(packet(3, 2, 1))
        # packet 4 lost
        self.assertEqual(self.seqs(packet(5, 4, 3)), [4, 5])
        self.assertEqual((self.session.dropped, self.session.recovered), (0, 1))

    def test_three_lost_packets_lose_one_sample(self):
        self.seqs(packet(3, 2, 1))
        # packets 4, 5, 6 lost; 7 carries 7, 6, 5
        self.assertEqual(self.seqs(packet(7, 6, 5)), [5, 6, 7])
        self.assertEqual((self.session.dropped, self.session.recovered), (1, 2))

    def test_duplicate_or_late_packet_is_ignored(self):
        self.seqs(packet(5, 4, 3))
        self.assertEqual(self.seqs(packet(5, 4, 3)), [])
        self.assertEqual(self.seqs(packet(2, 1)), [])
        self.assertEqual(self.session.received, 3)

    def test_first_packet_is_not_counted_as_recovered(self):
        self.assertEqual(self.seqs(packet(12, 11, 10)), [10, 11, 12])
        self.assertEqual((self.session.dropped, self.session.recovered), (0, 0))

    def test_older_pose_is_ignored(self):
        self.assertTrue(self.session.accept_pose(2))
        self.assertFalse(self.session.accept_pose(1))
        self.assertFalse(self.session.accept_pose(2))
        self.assertTrue(self.session.accept_pose(5))


class EndToEndTests(unittest.TestCase):
    def setUp(self):
        self.samples, self.poses, self.events = [], [], []
        self.receiver = ps.StreamReceiver(
            port=0,
            on_sample=lambda c, s, t: self.samples.append(s["seq"]),
            on_pose=lambda c, m, t: self.poses.append(m["seq"]),
            on_client=lambda c, up: self.events.append((c.role, up)))

    def tearDown(self):
        self.receiver.close()

    def stream(self, transport, count, loss=0.0):
        sender = ps.StreamSender("127.0.0.1", self.receiver.port, role="phone", name="test",
                                 transport=transport, loss=loss)
        if transport == "tcp":
            self.assertTrue(sender.transport.connected.wait(3.0), "TCP sender never connected")
        for seq in range(1, count + 1):
            sender.send_motion(motion(seq))
            if seq % 50 == 0:
                time.sleep(0.005)  # let the receiver drain; per-packet sleeps are ~25 ms on macOS
        return sender

    def check_stream(self, transport):
        sender = self.stream(transport, 200)
        self.assertTrue(wait_for(lambda: len(self.samples) == 200), f"got {len(self.samples)} samples")
        self.assertEqual(self.samples, list(range(1, 201)))
        self.assertTrue(wait_for(lambda: sender.last_ack is not None and sender.last_ack["last"] == 200),
                        f"no ack covering all samples: {sender.last_ack}")
        client = next(iter(self.receiver.clients.values()))
        self.assertEqual((client.role, client.name, client.transport), ("phone", "test", transport))
        sender.close()
        self.assertTrue(wait_for(lambda: not self.receiver.clients), "bye did not remove the client")
        self.assertEqual(self.events, [("phone", True), ("phone", False)])

    def test_udp_stream_with_ack_and_bye(self):
        self.check_stream("udp")

    def test_tcp_stream_with_ack_and_bye(self):
        self.check_stream("tcp")

    def test_udp_loss_is_mostly_recovered(self):
        random.seed(7)
        sender = self.stream("udp", 1000, loss=0.2)
        self.assertTrue(wait_for(lambda: self.receiver.clients and
                                 next(iter(self.receiver.clients.values())).last_seq >= 995))
        client = next(iter(self.receiver.clients.values()))
        lost_packets = sender.transport.dropped_on_purpose
        self.assertGreater(lost_packets, 100)
        self.assertGreater(client.recovered, 100)
        self.assertLess(client.dropped, 30, "with 3 samples per packet only 3 losses in a row lose a sample")
        self.assertEqual(len(self.samples), len(set(self.samples)), "a sample was delivered twice")
        self.assertEqual(self.samples, sorted(self.samples))
        sender.close()

    def test_pose_over_udp_drops_stale_frames(self):
        sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        for seq in (1, 3, 2, 4):
            sock.sendto(ps.encode({"type": "pose", "v": 2, "sid": 9, "seq": seq, "t": 0, "world": [0] * 18}),
                        ("127.0.0.1", self.receiver.port))
        self.assertTrue(wait_for(lambda: self.poses == [1, 3, 4]), self.poses)
        sock.close()

    def test_new_session_id_from_same_address_is_a_new_client(self):
        sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        address = ("127.0.0.1", self.receiver.port)
        sock.sendto(ps.encode({"type": "hello", "v": 2, "sid": 1, "role": "phone", "name": "a"}), address)
        sock.sendto(ps.encode({"type": "motion", "v": 2, "sid": 1, "samples": packet(50)}), address)
        sock.sendto(ps.encode({"type": "hello", "v": 2, "sid": 2, "role": "phone", "name": "a"}), address)
        sock.sendto(ps.encode({"type": "motion", "v": 2, "sid": 2, "samples": packet(1)}), address)
        self.assertTrue(wait_for(lambda: self.samples == [50, 1]), self.samples)
        self.assertEqual(next(iter(self.receiver.clients.values())).sid, 2)
        sock.close()

    def test_silent_udp_client_times_out(self):
        old = ps.CLIENT_TIMEOUT, ps.ACK_INTERVAL
        ps.CLIENT_TIMEOUT, ps.ACK_INTERVAL = 0.3, 0.1
        try:
            sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            sock.sendto(ps.encode({"type": "hello", "v": 2, "sid": 3, "role": "cv", "name": "x"}),
                        ("127.0.0.1", self.receiver.port))
            self.assertTrue(wait_for(lambda: len(self.receiver.clients) == 1))
            self.assertTrue(wait_for(lambda: not self.receiver.clients, timeout=2.0), "client never timed out")
            sock.close()
        finally:
            ps.CLIENT_TIMEOUT, ps.ACK_INTERVAL = old

    def test_bad_packets_are_rejected(self):
        sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        address = ("127.0.0.1", self.receiver.port)
        sock.sendto(b"not json", address)
        sock.sendto(ps.encode({"type": "motion", "seq": 1}), address)            # v1 is TCP only
        sock.sendto(ps.encode({"type": "hello", "v": 3, "sid": 1}), address)     # unknown version
        sock.sendto(b"{" + b" " * 1300 + b"}", address)                          # oversized
        self.assertTrue(wait_for(lambda: self.receiver.rejected == 4), self.receiver.rejected)
        self.assertFalse(self.receiver.clients)
        sock.close()

    def test_legacy_v1_tcp_sender_still_works(self):
        conn = socket.create_connection(("127.0.0.1", self.receiver.port))
        lines = [{"type": "hello", "role": "phone", "name": "old app", "protocol": 1},
                 {"type": "motion", **motion(1)}, {"type": "motion", **motion(3)}]
        conn.sendall(b"".join(json.dumps(m).encode() + b"\n" for m in lines))
        self.assertTrue(wait_for(lambda: self.samples == [1, 3]), self.samples)
        client = next(iter(self.receiver.clients.values()))
        self.assertEqual((client.name, client.dropped), ("old app", 1))
        conn.close()
        self.assertTrue(wait_for(lambda: not self.receiver.clients))

    def test_browser_gets_reachability_page(self):
        conn = socket.create_connection(("127.0.0.1", self.receiver.port))
        conn.sendall(b"GET / HTTP/1.1\r\nHost: x\r\n\r\n")
        reply = conn.makefile("rb").read()
        self.assertTrue(reply.startswith(b"HTTP/1.1 200 OK"), reply)
        conn.close()
        self.assertTrue(wait_for(lambda: not self.receiver.clients))


if __name__ == "__main__":
    unittest.main()
