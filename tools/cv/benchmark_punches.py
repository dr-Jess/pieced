#!/usr/bin/env python3
"""Score the punch detector (punch_detect.py, ported to the game) on a recorded session.

    .venv/bin/python benchmark_punches.py recordings/session-<timestamp> [--set onset_speed=0.5 ...] [--list]

Runs the fusion filter (fusion.py) live over the recording, exactly as the game does, feeds every phone
sample to the detector and compares its events with the session's steps:

  labelled sessions (record_session.py --protocol punch_types): every "punch_<type>" step is one prompt.
    detected      the prompt's step has at least one event (the first one is the prompt's punch)
    type          confusion matrix, prompted type vs detected type
    extra         further events in a prompt's step (double fires, retractions)
    latency       event - prompt (your reaction + the detector) and event - motion start: the last
                  sample before the event where the phone's acceleration along the punch was under
                  3 m/s^2, looking back at most 0.4 s (how long
                  into the punch the game learns about it; the target is under ~50 ms)
  any session: events per step and type. sync_start / sync_end are 5 straight jabs each; guard and ready
    should have none (false positives).

Writes punches.txt (this report) and punches.csv (every event) into the session folder.
"""
import argparse
import csv
import json
import sys
from collections import Counter
from dataclasses import fields, replace
from pathlib import Path

import numpy as np

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
from fuse_session import go, load  # noqa: E402
from fusion import Params  # noqa: E402
from punch_detect import TYPES, PunchParams, detect  # noqa: E402

START_ACCEL = 3.0  # m/s^2 along the punch: motion start for the latency report
SYNC_JABS = 5


def phone_gyro(run: Path):
    """Raw rotation rate (rad/s, device frame) per motion sample, in the order fuse_session.load reads them."""
    rows = []
    for line in open(run / "phone.jsonl"):
        m = json.loads(line.split("\t", 1)[1])
        if m.get("type") == "motion":
            rows.append([m["gx"], m["gy"], m["gz"]])
    return np.array(rows)


def parse_overrides(pairs):
    prm = PunchParams()
    names = {f.name for f in fields(PunchParams)}
    for pair in pairs or []:
        key, value = pair.split("=", 1)
        if key not in names:
            raise SystemExit(f"unknown parameter {key}; one of: {', '.join(sorted(names))}")
        prm = replace(prm, **{key: float(value)})
    return prm


def run_detector(run: Path, prm: PunchParams, lag=0.08):
    D, fprm = load(run, lag, Params())
    live, _, _ = go(D, fprm)
    M = D["M"]
    a_cam = np.einsum("nij,nj->ni", M, D["a_dev"])
    w_cam = np.einsum("nij,nj->ni", M, phone_gyro(run))
    hand = json.loads((run / "session.json").read_text()).get("hand", "right")
    events = detect(D["phone_t"], live[:, 3:6], a_cam, w_cam, hand, prm)
    t = D["phone_t"]
    for e in events:
        k = int(np.searchsorted(t, e["t"]))
        acc = a_cam @ np.array(e["direction"])  # acceleration along the punch (a wind-up doesn't count)
        j = k
        while j > 0 and acc[j] >= START_ACCEL and t[k] - t[j] < 0.4:
            j -= 1
        e["motion_start"] = float(t[j]) if acc[j] < START_ACCEL else float("nan")
    return D, hand, events


def step_of(t, steps):
    for i, s in enumerate(steps):
        if s["start"] <= t < s["end"]:
            return i
    return None


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("run", type=Path)
    ap.add_argument("--set", nargs="*", metavar="NAME=VALUE", help="override PunchParams, e.g. onset_speed=0.5")
    ap.add_argument("--lag", type=float, default=80, help="camera lag, ms (as fuse_session.py)")
    ap.add_argument("--list", action="store_true", help="print every event")
    args = ap.parse_args()

    prm = parse_overrides(args.set)
    D, hand, events = run_detector(args.run, prm, args.lag / 1000)
    steps = D["steps"]
    t0 = steps[0]["start"]
    out = [f"session {args.run.name}: phone in the {hand} hand, {len(events)} punch events",
           "params: " + ", ".join(f"{f.name}={getattr(prm, f.name):g}" for f in fields(PunchParams))]

    by_step = [[] for _ in steps]
    for e in events:
        i = step_of(e["t"], steps)
        e["step"] = steps[i]["step"] if i is not None else "-"
        if i is not None:
            by_step[i].append(e)

    onset = np.array([e["t"] - e["motion_start"] for e in events]) * 1000
    onset = onset[np.isfinite(onset)]
    if len(onset):
        out.append(f"onset latency (event - motion start, all events): median {np.median(onset):.0f} ms, "
                   f"p90 {np.percentile(onset, 90):.0f} ms, under 50 ms: {np.mean(onset <= 50) * 100:.0f}%")

    # every session: events per step name and type
    out.append("\nevents per step (straight / hook / uppercut):")
    names = list(dict.fromkeys(s["step"] for s in steps if not s["step"].startswith("punch_")))
    for name in names:
        ev = [e for i, s in enumerate(steps) if s["step"] == name for e in by_step[i]]
        c = Counter(e["type"] for e in ev)
        n_steps = sum(s["step"] == name for s in steps)
        note = ""
        if name.startswith("sync"):
            note = f"   expected {SYNC_JABS * n_steps} straights"
        elif name in ("guard", "ready"):
            note = "   expected none (false positives)"
        elif name == "side_punch":
            note = "   straights thrown side-on: they cross the camera's view, so in its frame they look like hooks"
        out.append(f"  {name:12s} {len(ev):3d}  ({c['straight']} / {c['hook']} / {c['uppercut']}){note}")

    # labelled prompts
    prompts = [(i, s["step"][len("punch_"):]) for i, s in enumerate(steps) if s["step"].startswith("punch_")]
    if prompts:
        confusion = {a: Counter() for a in TYPES}
        missed, extra, react, lat = Counter(), 0, [], []
        for i, kind in prompts:
            ev = by_step[i]
            if not ev:
                missed[kind] += 1
                continue
            first = ev[0]
            confusion[kind][first["type"]] += 1
            extra += len(ev) - 1
            react.append((first["t"] - steps[i]["start"]) * 1000)
            if np.isfinite(first["motion_start"]):
                lat.append((first["t"] - first["motion_start"]) * 1000)
        n = len(prompts)
        hits = n - sum(missed.values())
        out.append(f"\nlabelled prompts: {n}, detected {hits} ({hits / n * 100:.0f}%), extra events in prompt steps {extra}")
        out.append("confusion (rows: prompted, columns: detected; then missed):")
        out.append("  " + " " * 10 + "".join(f"{k:>10s}" for k in TYPES) + f"{'missed':>10s}")
        for k in TYPES:
            out.append(f"  {k:10s}" + "".join(f"{confusion[k][d]:10d}" for d in TYPES) + f"{missed[k]:10d}")
        correct = sum(confusion[k][k] for k in TYPES)
        out.append(f"type accuracy (of detected): {correct / max(hits, 1) * 100:.0f}%")
        if react:
            out.append(f"prompt -> event: median {np.median(react):.0f} ms (your reaction + detection)")
        if lat:
            lat = np.array(lat)
            out.append(f"motion start -> event: median {np.median(lat):.0f} ms, p90 {np.percentile(lat, 90):.0f} ms")
    else:
        out.append("\n(no labelled punch prompts in this session; record one with record_session.py --protocol punch_types)")

    if args.list:
        out.append("\nevents:")
        for e in events:
            ms = (e["t"] - e["motion_start"]) * 1000
            out.append(f"  {e['t'] - t0:7.2f} s  {e['step']:12s} {e['type']:8s} intensity {e['intensity']:.2f}  "
                       f"onset +{ms:3.0f} ms  attack fwd {e['forward']:.2f} up {e['up']:.2f} across {e['across']:.2f} m/s  "
                       f"yaw {e['yaw']:.1f} rad/s")

    text = "\n".join(out)
    print(text)
    (args.run / "punches.txt").write_text(text + "\n")
    with open(args.run / "punches.csv", "w", newline="") as f:
        w = csv.writer(f)
        w.writerow(["t", "t_session", "step", "type", "intensity", "motion_start", "forward", "up", "across", "yaw"])
        for e in events:
            w.writerow([f"{e['t']:.4f}", f"{e['t'] - t0:.3f}", e["step"], e["type"], f"{e['intensity']:.3f}",
                        f"{e['motion_start']:.4f}", f"{e['forward']:.3f}", f"{e['up']:.3f}", f"{e['across']:.3f}",
                        f"{e['yaw']:.2f}"])
    print(f"\nWrote punches.txt, punches.csv to {args.run}")


if __name__ == "__main__":
    main()
