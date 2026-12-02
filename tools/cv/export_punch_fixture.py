#!/usr/bin/env python3
"""Export punch_detect.py's events on the fusion parity fixture, as a test fixture for the C# port.

    .venv/bin/python export_punch_fixture.py [--fusion PATH] [--hand left|right] [--decide onset|peak|...] [--out PATH]

Reads the fusion fixture (export_fusion_fixture.py: raw phone samples, heading, and fusion.py's live
output), runs the punch detector on that live velocity with the phone's acceleration and rotation rate
rotated into the camera frame, and writes the events. The Unity test PunchDetectorParityTests replays the
same fixture through the C# fusion filter and Tracking/PunchDetector.cs and checks it fires the same
punches. Re-export after changing punch_detect.py (and port the change to PunchDetector.cs).

Format (tab-separated):
  hand <left|right>
  param <name> <value>         C# PunchDetectorParams field
  E t type intensity           expected event (phone clock, s)
"""
import argparse
import json
import sys
from dataclasses import fields
from pathlib import Path

import numpy as np

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
from fuse_session import quat_to_matrix  # noqa: E402
from fusion import G  # noqa: E402
from punch_detect import PunchParams, detect  # noqa: E402

FIXTURES = HERE.parent.parent / "game/Assets/Pieced/Tests/PlayMode/Fixtures"


def camel(name):
    head, *rest = name.split("_")
    return head + "".join(w.capitalize() for w in rest)


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--fusion", type=Path, default=FIXTURES / "fusion_parity.txt")
    ap.add_argument("--hand", choices=["left", "right"], help="phone hand (default: from the recording's session.json)")
    ap.add_argument("--out", type=Path, default=FIXTURES / "punch_parity.txt")
    ap.add_argument("--decide", default=None, help="PunchParams.decide (default: punch_detect.py's default)")
    args = ap.parse_args()

    header, side, inverse, rows = "", (1.0, 0.0), False, []
    for line in open(args.fusion):
        f = line.rstrip("\n").split("\t")
        if line.startswith("#"):
            header = line
        elif f[0] == "heading":
            side = (float(f[1]), float(f[2]))
        elif f[0] == "attitude_inverse":
            inverse = f[1] == "1"
        elif f[0] == "P":
            bar = f.index("|")
            rows.append([float(v) for v in f[1:bar]] + [float(v) for v in f[bar + 2:bar + 8]])
    hand = args.hand
    if hand is None:
        session = header.split(":")[1].split(",")[0].strip()
        info = HERE / "recordings" / session / "session.json"
        if not info.exists():
            raise SystemExit(f"{info} not found; pass --hand")
        hand = json.loads(info.read_text())["hand"]
    r = np.array(rows)  # t, ax, ay, az, gx, gy, gz, qx, qy, qz, qw, x0..x5 (fusion.py's live state)
    q = r[:, 7:11] * (np.array([-1, -1, -1, 1]) if inverse else 1)
    C = np.array([[side[0], side[1], 0], [0, 0, 1], [-side[1], side[0], 0]])
    M = C @ quat_to_matrix(q)
    a_cam = np.einsum("nij,nj->ni", M, -r[:, 1:4] * G)
    w_cam = np.einsum("nij,nj->ni", M, r[:, 4:7])
    prm = PunchParams() if args.decide is None else PunchParams(decide=args.decide)
    events = detect(r[:, 0], r[:, 14:17], a_cam, w_cam, hand, prm)

    out = [f"# punch parity fixture: {args.fusion.name} ({header[2:].strip()}); written by tools/cv/export_punch_fixture.py",
           f"hand\t{hand}"]
    out += [f"param\t{camel(f.name)}\t" + (getattr(prm, f.name) if isinstance(getattr(prm, f.name), str)
                                            else repr(float(getattr(prm, f.name)))) for f in fields(PunchParams)]
    out += [f"E\t{float(e['t'])!r}\t{e['type']}\t{float(e['intensity'])!r}" for e in events]
    args.out.write_text("\n".join(out) + "\n")
    print(f"Wrote {args.out}: {len(events)} punches ({', '.join(e['type'] for e in events)})")


if __name__ == "__main__":
    main()
