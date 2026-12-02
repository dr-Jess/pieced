#!/usr/bin/env python3
"""Pretend to be the phone: stream synthetic IMU samples to the game (protocol v2).

Useful for testing the game's motion stream without an iPhone. Every
--punch-every seconds it sends a short acceleration spike, which the
game's PhoneMotionPunchDetector turns into a right straight.

    python3 tools/stream/fake_phone.py                         # game on this laptop, UDP
    python3 tools/stream/fake_phone.py --transport tcp
    python3 tools/stream/fake_phone.py --loss 0.2              # drop 20% of packets to test recovery
    python3 tools/stream/fake_phone.py --host 192.168.1.20 --punch-every 1.5

Standard library only (Python 3.8+).
"""
import argparse
import math
import time

from pieced_stream import DEFAULT_PORT, StreamSender


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=DEFAULT_PORT)
    parser.add_argument("--transport", choices=["udp", "tcp"], default="udp")
    parser.add_argument("--loss", type=float, default=0.0, help="fraction of UDP packets to drop on purpose (0-1)")
    parser.add_argument("--hz", type=float, default=100.0)
    parser.add_argument("--punch-every", type=float, default=2.0, help="seconds between fake punches (0 = never)")
    parser.add_argument("--name", default="fake_phone.py", help="shown in the game (run two with different names to test two phones)")
    parser.add_argument("--seconds", type=float, default=0.0, help="stop after this long (0 = run until Ctrl+C)")
    args = parser.parse_args()

    sender = StreamSender(args.host, args.port, role="phone", name=args.name,
                          transport=args.transport, loss=args.loss)
    print(f"streaming to {args.host}:{args.port} over {args.transport} at {args.hz:g} Hz (Ctrl+C to stop)")

    period = 1.0 / args.hz
    start = time.monotonic()
    next_status = start + 2.0
    seq = 0
    try:
        while args.seconds <= 0 or time.monotonic() - start < args.seconds:
            seq += 1
            t = time.monotonic() - start
            ax, ay, az = (0.02 * math.sin(t * 3), 0.02 * math.cos(t * 2), 0.01)
            # A ~60 ms spike shaped like a punch's acceleration burst.
            if args.punch_every > 0:
                phase = t % args.punch_every
                if phase < 0.06:
                    ay += 3.0 * math.sin(math.pi * phase / 0.06)
            sender.send_motion({"seq": seq, "t": round(t, 4),
                                "ax": round(ax, 4), "ay": round(ay, 4), "az": round(az, 4),
                                "gx": 0.0, "gy": 0.0, "gz": 0.0,
                                "qx": 0.0, "qy": 0.0, "qz": 0.0, "qw": 1.0,
                                "grx": 0.0, "gry": 0.0, "grz": -1.0})
            now = time.monotonic()
            if now >= next_status:
                print(f"  sent {seq} samples | {sender.status()}")
                next_status = now + 2.0
            time.sleep(max(0.0, start + seq * period - time.monotonic()))
    except KeyboardInterrupt:
        pass
    time.sleep(1.2)  # let the game's next ack arrive so the final line is up to date
    print(f"sent {seq} samples | {sender.status()}")
    sender.close()


if __name__ == "__main__":
    main()
