"""Client side of the Pieced motion stream (protocol v2, see README.md in this folder).

    from pieced_stream import StreamSender
    with StreamSender("127.0.0.1", role="phone", name="fake_phone.py", transport="udp") as sender:
        sender.send_motion({"seq": 1, "t": 0.0, "ax": 0.0, ...})

StreamSender holds the protocol (session id, hello heartbeat, the last few motion samples
repeated in each packet, acks, bye). The transport classes only move bytes, so UDP and TCP
are interchangeable. Standard library only (Python 3.8+).
"""
import json
import random
import socket
import threading
import time
from collections import deque
from typing import Callable, Optional

PROTOCOL = 2
DEFAULT_PORT = 7777
MAX_DATAGRAM = 1200      # bytes; the game drops larger UDP packets
HELLO_INTERVAL = 1.0     # seconds between hellos (the heartbeat that registers us with the game)
ACK_TIMEOUT = 3.0        # no ack for this long = the game isn't responding
REDUNDANCY = 3           # motion samples per packet: the newest plus the previous two

Receiver = Callable[[dict], None]


def encode(message: dict) -> bytes:
    return json.dumps(message, separators=(",", ":")).encode()


class Transport:
    """Moves whole JSON messages to and from the game. Subclasses handle framing and sockets."""
    name = "?"

    def __init__(self):
        self._receiver: Optional[Receiver] = None

    def set_receiver(self, receiver: Receiver) -> None:
        """Called with each message the game sends back (acks), on a background thread."""
        self._receiver = receiver

    def send(self, data: bytes) -> None:
        raise NotImplementedError

    def close(self) -> None:
        raise NotImplementedError

    def _deliver(self, raw: bytes) -> None:
        try:
            message = json.loads(raw)
        except ValueError:
            return
        if isinstance(message, dict) and self._receiver:
            self._receiver(message)


class UdpTransport(Transport):
    """One message per datagram. `loss` drops that fraction of outgoing packets, to test recovery."""
    name = "udp"

    def __init__(self, host: str, port: int = DEFAULT_PORT, loss: float = 0.0):
        super().__init__()
        self.loss = loss
        self.sent = self.dropped_on_purpose = 0
        self._sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self._sock.connect((host, port))  # fixes the destination; no packets are exchanged
        self._sock.settimeout(0.5)
        self._running = True
        self._thread = threading.Thread(target=self._receive_loop, name="pieced-udp-rx", daemon=True)
        self._thread.start()

    def send(self, data: bytes) -> None:
        if len(data) > MAX_DATAGRAM:
            raise ValueError(f"{len(data)}-byte message exceeds the {MAX_DATAGRAM}-byte datagram limit")
        if self.loss > 0 and random.random() < self.loss:
            self.dropped_on_purpose += 1
            return
        try:
            self._sock.send(data)
            self.sent += 1
        except OSError:
            pass  # e.g. ICMP port unreachable from an earlier packet: the game isn't up yet; keep going

    def _receive_loop(self) -> None:
        while self._running:
            try:
                raw = self._sock.recv(65535)
            except socket.timeout:
                continue
            except OSError:
                if not self._running:
                    return
                time.sleep(0.1)  # ICMP errors surface here too; nothing to do but wait for the game
                continue
            self._deliver(raw)

    def close(self) -> None:
        self._running = False
        self._sock.close()
        self._thread.join(1.0)


class TcpTransport(Transport):
    """Newline-delimited messages over one TCP connection, reconnecting in the background.
    Messages sent while disconnected are dropped, like UDP packets."""
    name = "tcp"

    def __init__(self, host: str, port: int = DEFAULT_PORT, on_connect: Optional[Callable[[], None]] = None):
        super().__init__()
        self.host, self.port = host, port
        self.on_connect = on_connect
        self.connected = threading.Event()
        self._sock: Optional[socket.socket] = None
        self._lock = threading.Lock()
        self._running = True
        self._thread = threading.Thread(target=self._connection_loop, name="pieced-tcp", daemon=True)
        self._thread.start()

    def send(self, data: bytes) -> None:
        with self._lock:
            sock = self._sock
            if sock is None:
                return
            try:
                sock.sendall(data + b"\n")
            except OSError:
                self._drop(sock)

    def _drop(self, sock: socket.socket) -> None:
        if self._sock is sock:
            self._sock = None
            self.connected.clear()
        try:
            sock.close()
        except OSError:
            pass

    def _connection_loop(self) -> None:
        while self._running:
            try:
                sock = socket.create_connection((self.host, self.port), timeout=2)
            except OSError:
                time.sleep(1.0)
                continue
            sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            sock.settimeout(None)
            with self._lock:
                self._sock = sock
                self.connected.set()
            if self.on_connect:
                self.on_connect()
            try:
                for line in sock.makefile("rb"):
                    if line.strip():
                        self._deliver(line)
            except OSError:
                pass
            with self._lock:
                self._drop(sock)

    def close(self) -> None:
        self._running = False
        with self._lock:
            if self._sock is not None:
                try:
                    self._sock.shutdown(socket.SHUT_RDWR)
                except OSError:
                    pass
                self._drop(self._sock)
        self._thread.join(1.0)


class StreamSender:
    """Protocol v2 sender over either transport."""

    def __init__(self, host: str, port: int = DEFAULT_PORT, role: str = "phone", name: str = "python",
                 transport: str = "udp", loss: float = 0.0, redundancy: int = REDUNDANCY):
        self.role, self.name = role, name
        self.sid = random.randint(1, 2**31 - 1)
        self._recent = deque(maxlen=redundancy)
        self._lock = threading.Lock()  # serializes sends from the caller and the hello thread
        self.last_ack: Optional[dict] = None
        self.last_ack_time = 0.0
        self._running = True  # set before the transport exists: TCP may call _send_hello on connect
        if transport == "udp":
            self.transport: Transport = UdpTransport(host, port, loss=loss)
        elif transport == "tcp":
            if loss:
                raise ValueError("--loss only applies to UDP")
            self.transport = TcpTransport(host, port, on_connect=self._send_hello)
        else:
            raise ValueError(f"unknown transport {transport!r} (use 'udp' or 'tcp')")
        self.transport.set_receiver(self._on_message)
        self._stopped = threading.Event()
        self._send_hello()  # before any data, so the game knows our role from the first packet (UDP)
        self._hello_thread = threading.Thread(target=self._hello_loop, name="pieced-hello", daemon=True)
        self._hello_thread.start()

    # ---- sending

    def send_motion(self, sample: dict) -> None:
        """`sample` holds seq, t, ax..az, gx..gz, qx..qw and optionally grx..grz."""
        with self._lock:
            self._recent.appendleft(sample)
            self._send({"type": "motion", "samples": list(self._recent)})

    def send_pose(self, fields: dict) -> None:
        """`fields` holds seq, t, model, world, image, vis (see README.md)."""
        with self._lock:
            self._send({"type": "pose", **fields})

    def close(self) -> None:
        with self._lock:
            if not self._running:
                return
            self._running = False  # under the lock, so no hello can follow the bye
            self._stopped.set()
            self._send({"type": "bye"})
        self.transport.close()

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        self.close()

    # ---- status

    @property
    def game_responding(self) -> bool:
        return self.last_ack is not None and time.monotonic() - self.last_ack_time < ACK_TIMEOUT

    def status(self) -> str:
        if self.last_ack is None:
            return f"{self.transport.name}: waiting for the game to answer"
        if not self.game_responding:
            return f"{self.transport.name}: game not responding"
        a = self.last_ack
        return (f"{self.transport.name}: game has {a.get('rx', 0)} samples, "
                f"{a.get('dropped', 0)} dropped, {a.get('recovered', 0)} recovered")

    # ---- internals

    def _send(self, message: dict) -> None:
        message["v"], message["sid"] = PROTOCOL, self.sid
        self.transport.send(encode(message))

    def _send_hello(self) -> None:
        with self._lock:
            if self._running:
                self._send({"type": "hello", "role": self.role, "name": self.name})

    def _hello_loop(self) -> None:
        while not self._stopped.wait(HELLO_INTERVAL):
            self._send_hello()

    def _on_message(self, message: dict) -> None:
        if message.get("type") == "ack" and message.get("sid") == self.sid:
            self.last_ack, self.last_ack_time = message, time.monotonic()


# ================================================================ receiving side
# The game implements this in C# (MotionStreamServer); this Python version backs record_session.py
# and the protocol tests. Both follow the rules in README.md.

CLIENT_TIMEOUT = 2.0   # seconds without packets before a client counts as gone
ACK_INTERVAL = 1.0


class ClientSession:
    """What the receiver knows about one sender: identity, counters, and which samples it already handled."""

    def __init__(self, key, transport: str, sid):
        self.key, self.transport, self.sid = key, transport, sid
        self.role, self.name = "unknown", ""
        self.protocol = None        # version of the last message (1 = legacy TCP sender)
        self.reply = None           # sends bytes back to this sender
        self.last_seq = -1          # highest motion seq handled
        self.last_pose_seq = -1
        self.received = self.dropped = self.recovered = 0
        self.last_heard = time.monotonic()

    def accept_motion(self, samples: list) -> list:
        """Returns the samples not handled before, oldest first, updating drop and recovery counts.
        `samples` is a packet's list, newest first; a sample other than the newest that is new to us
        was only received because it was repeated, i.e. its own packet was lost."""
        if not samples:
            return []
        newest = samples[0]
        started = self.last_seq >= 0  # on a session's first packet, older samples aren't recoveries
        fresh = []
        for sample in sorted(samples, key=lambda s: s.get("seq", 0)):
            seq = int(sample.get("seq", 0))
            if seq <= self.last_seq:
                continue
            if started:
                self.dropped += seq - self.last_seq - 1
                if sample is not newest:
                    self.recovered += 1
            self.last_seq = seq
            self.received += 1
            fresh.append(sample)
        return fresh

    def accept_pose(self, seq: int) -> bool:
        """True if this pose is newer than the last one used."""
        if seq <= self.last_pose_seq:
            return False
        self.last_pose_seq = seq
        self.received += 1
        return True

    def ack(self) -> dict:
        return {"type": "ack", "v": PROTOCOL, "sid": self.sid, "last": self.last_seq,
                "rx": self.received, "dropped": self.dropped, "recovered": self.recovered}


class StreamReceiver:
    """Listens for senders on UDP and/or TCP on one port, tracks a ClientSession per sender, sends acks,
    and calls back on a background thread (calls are serialized):
        on_sample(client, sample, arrival)   each new motion sample, oldest first (v1-shaped dict + "type")
        on_pose(client, message, arrival)    each pose newer than the last
        on_client(client, connected)         a sender appeared (after its first packet) or went away
    `arrival` is time.perf_counter() when the packet arrived."""

    def __init__(self, port: int = DEFAULT_PORT, transports=("udp", "tcp"), on_sample=None, on_pose=None,
                 on_client=None, http_reply: str = "Pieced stream receiver is up\n"):
        self.on_sample, self.on_pose, self.on_client = on_sample, on_pose, on_client
        self.http_reply = http_reply
        self.clients = {}            # key -> ClientSession
        self.rejected = 0            # invalid, oversized or wrong-version packets
        self._lock = threading.RLock()
        self._running = True
        self._stopped = threading.Event()
        self._threads = []
        self._connections = set()    # open TCP connections, closed on shutdown
        self._udp = self._tcp = None
        if "udp" in transports:
            self._udp = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            self._udp.bind(("", port))
            self._udp.settimeout(0.5)
            port = self._udp.getsockname()[1]  # with port 0, TCP takes the same number the OS gave UDP
            self._spawn(self._udp_loop)
        if "tcp" in transports:
            self._tcp = socket.create_server(("", port))
            self._tcp.settimeout(0.5)
            port = self._tcp.getsockname()[1]
            self._spawn(self._accept_loop)
        self.port = port
        self._spawn(self._housekeeping_loop)

    def _spawn(self, target, *args):
        thread = threading.Thread(target=target, args=args, daemon=True)
        thread.start()
        self._threads.append(thread)

    # ---- transports

    def _udp_loop(self):
        while self._running:
            try:
                raw, address = self._udp.recvfrom(65535)
            except socket.timeout:
                continue
            except OSError:
                if not self._running:
                    return
                continue
            arrival = time.perf_counter()
            if len(raw) > MAX_DATAGRAM:
                with self._lock:
                    self.rejected += 1
                continue
            self._handle(("udp", address), "udp", raw, arrival, lambda data, a=address: self._udp.sendto(data, a))

    def _accept_loop(self):
        while self._running:
            try:
                conn, address = self._tcp.accept()
            except socket.timeout:
                continue
            except OSError:
                return
            conn.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            with self._lock:
                self._connections.add(conn)
            self._spawn(self._tcp_read, conn, address)

    def _tcp_read(self, conn, address):
        key = ("tcp", address)
        reply = lambda data: conn.sendall(data + b"\n")
        try:
            for i, raw in enumerate(conn.makefile("rb")):
                arrival = time.perf_counter()
                if i == 0 and raw.startswith((b"GET ", b"HEAD ", b"POST ")):  # a browser checking reachability
                    body = self.http_reply.encode()
                    conn.sendall(b"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nConnection: close\r\n"
                                 b"Content-Length: %d\r\n\r\n%s" % (len(body), body))
                    return
                if raw.strip():
                    self._handle(key, "tcp", raw, arrival, reply)
        except OSError:
            pass
        finally:
            with self._lock:
                self._connections.discard(conn)
            conn.close()
            self._remove(key)

    # ---- protocol

    def _handle(self, key, transport, raw, arrival, reply):
        try:
            message = json.loads(raw)
        except ValueError:
            message = None
        version = message.get("v", 1) if isinstance(message, dict) else None
        with self._lock:
            if version not in (1, PROTOCOL) or (version == 1 and transport != "tcp"):
                self.rejected += 1
                return
            client = self.clients.get(key)
            sid = message.get("sid")
            if client is not None and sid is not None and client.sid != sid:
                self._remove(key)  # the sender restarted: a new session
                client = None
            joined = client is None
            if joined:
                client = ClientSession(key, transport, sid)
                client.reply = reply
                self.clients[key] = client
            client.last_heard = time.monotonic()
            client.protocol = version
            kind = message.get("type")
            if kind == "hello":
                client.role = message.get("role") or "unknown"
                client.name = message.get("name") or ""
            if joined and self.on_client:
                self.on_client(client, True)  # after a hello is read, so the callback sees the role
            if kind == "bye":
                self._remove(key)
            elif kind == "motion":
                samples = message.get("samples") if version == PROTOCOL else [message]
                for sample in client.accept_motion(samples if isinstance(samples, list) else []):
                    if self.on_sample:
                        self.on_sample(client, {"type": "motion", **sample}, arrival)
            elif kind == "pose":
                if client.accept_pose(int(message.get("seq", 0))) and self.on_pose:
                    self.on_pose(client, message, arrival)

    def _remove(self, key):
        with self._lock:
            client = self.clients.pop(key, None)
            if client is not None and self.on_client:
                self.on_client(client, False)

    def _housekeeping_loop(self):
        while not self._stopped.wait(ACK_INTERVAL):
            now = time.monotonic()
            with self._lock:
                for key, client in list(self.clients.items()):
                    if client.protocol == 1:
                        continue  # legacy senders have no heartbeat or acks; their TCP close removes them
                    if now - client.last_heard > CLIENT_TIMEOUT:
                        self._remove(key)
                    else:
                        try:
                            client.reply(encode(client.ack()))
                        except OSError:
                            pass

    def close(self):
        self._running = False
        self._stopped.set()
        for sock in (self._udp, self._tcp):
            if sock is not None:
                sock.close()
        with self._lock:
            for conn in self._connections:
                try:
                    conn.shutdown(socket.SHUT_RDWR)  # wakes the reader blocked on it
                except OSError:
                    pass
        for thread in self._threads:
            thread.join(1.0)
