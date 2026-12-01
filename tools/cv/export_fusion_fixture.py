#!/usr/bin/env python3
"""Export a slice of a recorded session, with fusion.py's live output, as a test fixture for the C# port.

    .venv/bin/python export_fusion_fixture.py recordings/session-<timestamp> [--from 54] [--to 72] [--out PATH]

The Unity test FistFusionParityTests runs the C# filter (game/.../Tracking/FistFusion.cs) on the same raw inputs
and checks it matches. Re-export after changing fusion.py's defaults (and port the change to FistFusion.cs).

Format (tab-separated, one record per line):
  param <name> <value>              C# FistFusionParams field
  heading <side_x> <side_y>         camera sideways axis in CoreMotion's horizontal plane
  attitude_inverse <0|1>            attitude quaternion maps world -> device (so invert it)
  P t ax ay az gx gy gz qx qy qz qw | still x0..x5     phone sample (raw, g and rad/s), then expected output
                                    (all P lines first, then all C lines)
  C capture arrival u v             camera frame: capture/arrival time on the phone clock, wrist pixel
"""
import argparse
import json
import sys
from dataclasses import replace
from pathlib import Path

import numpy as np

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
from fuse_session import load, quat_to_matrix  # noqa: E402
from fusion import G, Params, run  # noqa: E402
from render_session import heading, load_camera, load_phone  # noqa: E402

DEFAULT_OUT = HERE.parent.parent / "game/Assets/Pieced/Tests/PlayMode/Fixtures/fusion_parity.txt"


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("run", type=Path)
    ap.add_argument("--from", dest="t0", type=float, default=54.0, help="seconds after the session starts")
    ap.add_argument("--to", dest="t1", type=float, default=72.0)
    ap.add_argument("--lag", type=float, default=80)
    ap.add_argument("--leak", type=float, nargs=2, default=(-0.1, 0.08), help="nonzero, so the test covers it")
    ap.add_argument("--out", type=Path, default=DEFAULT_OUT)
    args = ap.parse_args()

    D, prm = load(args.run, args.lag / 1000, Params())
    prm = replace(prm, leak=tuple(args.leak))
    raw = []
    for line in open(args.run / "phone.jsonl"):
        m = json.loads(line.split("\t", 1)[1])
        if m.get("type") == "motion":
            raw.append([m["ax"], m["ay"], m["az"], m["gx"], m["gy"], m["gz"], m["qx"], m["qy"], m["qz"], m["qw"]])
    raw = np.array(raw)
    ph = load_phone(args.run, args.lag / 1000)
    inverse = not np.allclose(ph["q"][:, :3], raw[:, 6:9])
    cam, _ = load_camera(args.run, "heavy_gpu")
    steps = json.loads((args.run / "session.json").read_text())["timeline"]
    side, fwd, _ = heading(ph, cam, steps)
    assert np.allclose(fwd, [-side[1], side[0]]), "forward isn't up x side; FistFusion.cs assumes it is"

    start = steps[0]["start"]
    keep = (D["phone_t"] >= start + args.t0) & (D["phone_t"] < start + args.t1)
    t = np.round(D["phone_t"][keep], 6)
    r = raw[keep]
    q = r[:, 6:10] * (np.array([-1, -1, -1, 1]) if inverse else 1)
    C = np.array([[side[0], side[1], 0], [0, 0, 1], [-side[1], side[0], 0]])
    M = C @ quat_to_matrix(q)
    a_dev = -r[:, 0:3] * G
    calm = (np.linalg.norm(r[:, 0:3], axis=1) < prm.still_accel) & (np.linalg.norm(r[:, 3:6], axis=1) < prm.still_gyro)
    still, n = np.zeros(len(t), bool), 0
    for k, c in enumerate(calm):
        n = n + 1 if c else 0
        still[k] = n >= prm.still_samples

    cm = (D["capture"] >= t[0]) & (D["arrival"] < t[-1]) & np.isfinite(D["cam_px"]).all(1)
    cap, arr, px = np.round(D["capture"][cm], 6), np.round(D["arrival"][cm], 6), np.round(D["cam_px"][cm], 3)
    live, _, _ = run(t, a_dev, M, still, cap, arr, px, prm, np.zeros(3))

    p = {"accelNoise": prm.accel_noise, "velocityTau": prm.velocity_tau, "depthTau": prm.depth_tau,
         "behindTau": prm.behind_tau, "camSigma": prm.cam_sigma, "camSigmaPerSpeed": prm.cam_sigma_per_speed,
         "leakSide": prm.leak[0], "leakUp": prm.leak[1], "gate": prm.gate, "stillAccel": prm.still_accel,
         "stillGyro": prm.still_gyro, "stillSamples": prm.still_samples, "zuptSigma": prm.zupt_sigma,
         "guardSigma": prm.guard_sigma, "guardRadius": prm.guard_radius,
         "guardCheckPixel": int(prm.guard_check == "pixel"), "guardPxAge": prm.guard_px_age, "reach": prm.reach,
         "behind": prm.behind, "fx": prm.fx, "cx": prm.cx, "cy": prm.cy, "guardU": prm.guard_px[0],
         "guardV": prm.guard_px[1], "guardZ": prm.guard_z}
    assert not prm.estimate_bias and prm.model == "perspective", "the C# port has no bias state / ortho model"
    out = [f"# fusion parity fixture: {args.run.name}, {args.t0:g}-{args.t1:g} s; written by tools/cv/export_fusion_fixture.py"]
    out += [f"param\t{k}\t{float(v)!r}" for k, v in p.items()]
    out += [f"heading\t{float(side[0])!r}\t{float(side[1])!r}", f"attitude_inverse\t{int(inverse)}"]
    # the test replays them as fusion.run does: after phone sample k, every frame that has arrived by t[k]
    out += [f"P\t{float(t[k])!r}\t" + "\t".join(repr(float(v)) for v in r[k]) + "\t|\t" + str(int(still[k])) + "\t" +
            "\t".join(f"{v:.9g}" for v in live[k, :6]) for k in range(len(t))]
    out += [f"C\t{float(cap[j])!r}\t{float(arr[j])!r}\t{float(px[j, 0])!r}\t{float(px[j, 1])!r}" for j in range(len(cap))]
    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text("\n".join(out) + "\n")
    print(f"Wrote {args.out} ({keep.sum()} phone samples, {cm.sum()} camera frames, "
          f"depth range {live[:, 2].min() * 100:.0f} to {live[:, 2].max() * 100:.0f} cm, still {still.mean() * 100:.0f}%)")


if __name__ == "__main__":
    main()
