#!/usr/bin/env python3
"""Review video: fist depth from the side camera vs the filter, before and after the guard fixes.

    .venv/bin/python render_benchmark.py recordings/session-<ts> [--forearm 0.29] [--speed 0.5]
                                         [--start free] [--seconds 20]

Needs a session recorded with --side-camera (see benchmark_depth.py).

Side camera (top left), where depth runs ACROSS the image:
  white ring  where the side camera sees the phone fist (the reference; dashed when it can't see it)
  red dot     the ORIGINAL filter's depth (no return to guard)
  green dot   the CURRENT filter's depth (returns to guard over 1 s, 0.3 s from behind)
  Both dots are drawn at the fist's height; only their left-right position (depth) is the filter's.
  Grey lines: guard depth, and the filter's reach limit (55 cm in front of guard).
Main camera (top right): what the filter actually uses, with the phone wrist marked.
Status (right): which of the filter's rules is acting on depth right now, for each version.
Graph (bottom): depth over the last 4 s. Grey bands = phone still; green bands = still AND at the guard
  spot, where depth is snapped to guard. Labels at punch peaks: real reach / filter reach.
Writes recordings/<session>/benchmark_review.mp4.
"""
import argparse
import json
import sys
from dataclasses import replace
from pathlib import Path

import cv2
import numpy as np

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
from benchmark_depth import bench_steps, best_lag, peaks, phone_forward_velocity, side_reference, velocity  # noqa: E402
from fuse_session import fit_leak, go, in_steps, load  # noqa: E402
from fusion import Params  # noqa: E402
from render_session import phone_hand  # noqa: E402

W, H = 1920, 1080
SIDE_W, SIDE_H = 1152, 648
RIGHT_X, RIGHT_W = SIDE_W, W - SIDE_W
MAIN_H = 432
GRAPH = (0, SIDE_H, W, H - SIDE_H)
PAST, FUTURE = 4.0, 1.0
WHITE, RED, GREEN, GREY, DIM = (255, 255, 255), (60, 60, 235), (80, 210, 80), (150, 150, 150), (90, 90, 90)
VERSIONS = {"original": ({"depth_tau": 0.0, "behind_tau": 0.0, "guard_check": "filter"}, RED),
            "current": ({}, GREEN)}


def text(img, s, xy, color=WHITE, scale=0.6, thick=1):
    cv2.putText(img, s, xy, cv2.FONT_HERSHEY_SIMPLEX, scale, (0, 0, 0), thick + 3, cv2.LINE_AA)
    cv2.putText(img, s, xy, cv2.FONT_HERSHEY_SIMPLEX, scale, color, thick, cv2.LINE_AA)


def dashed_vline(img, x, y0, y1, color, dash=12):
    for y in range(y0, y1, 2 * dash):
        cv2.line(img, (x, y), (x, min(y + dash, y1)), color, 2, cv2.LINE_AA)


def rule(prm, x, still, near_guard):
    """Which rule is driving depth at this sample, in words."""
    if still and near_guard:
        return "STILL AT GUARD: depth snapped to guard", (80, 210, 80)
    if still:
        return "STILL, away from guard: velocity zeroed, depth kept", (0, 200, 255)
    if x[2] >= prm.reach - 0.005:
        return "AT REACH LIMIT: depth clamped at 55 cm", (60, 60, 235)
    if x[2] <= -prm.behind + 0.005:
        return "AT BEHIND LIMIT: depth clamped at -20 cm", (60, 60, 235)
    if prm.depth_tau > 0:
        tau = prm.behind_tau if (prm.behind_tau > 0 and x[2] < 0) else prm.depth_tau
        where = "behind guard" if x[2] < 0 else "in front"
        return f"MOVING: phone integration + return to guard ({tau:g} s, {where})", WHITE
    return "MOVING: phone integration only (nothing pulls depth back)", WHITE


def draw_graph(img, now, tc, ref_fwd, ref_ok, series, phone_t, still, anchored, peak_labels, step):
    x0, y0, w, h = GRAPH
    cv2.rectangle(img, (x0, y0), (x0 + w, y0 + h), (25, 25, 25), -1)
    lo, hi = -40.0, 70.0
    t0, t1 = now - PAST, now + FUTURE

    def X(t):
        return (x0 + 60 + (np.asarray(t) - t0) / (t1 - t0) * (w - 80)).astype(np.int32)

    def Y(v):
        return (y0 + 30 + (hi - np.clip(np.asarray(v), lo, hi)) / (hi - lo) * (h - 60)).astype(np.int32)

    m = (phone_t >= t0) & (phone_t <= t1)
    xs = X(phone_t[m])
    for flags, color, top in ((still[m], (55, 55, 55), Y(hi)), (anchored[m], (40, 90, 40), Y(hi))):
        for k in np.where(flags)[0]:
            cv2.line(img, (int(xs[k]), int(top)), (int(xs[k]), int(Y(lo))), color, 1)
    for v, label in ((0, "guard"), (55, "reach limit"), (-20, "behind limit")):
        y = int(Y(v))
        cv2.line(img, (x0 + 60, y), (x0 + w - 20, y), DIM if v else GREY, 1)
        text(img, label, (x0 + w - 150, y - 5), GREY, 0.5)
    for v in (-40, -20, 0, 20, 40, 60):
        text(img, f"{v:+d}", (x0 + 8, int(Y(v)) + 5), GREY, 0.5)
    for name, (t, v, color) in series.items():
        mm = (t >= t0) & (t <= t1)
        if mm.sum() > 1:
            pts = np.stack([X(t[mm]), Y(v[mm] * 100)], 1)
            cv2.polylines(img, [pts.reshape(-1, 1, 2)], False, color, 2, cv2.LINE_AA)
    mm = (tc >= t0) & (tc <= t1) & ref_ok
    for x, y in zip(X(tc[mm]), Y(ref_fwd[mm] * 100)):
        cv2.circle(img, (int(x), int(y)), 3, WHITE, -1, cv2.LINE_AA)
    for t, v, label in peak_labels:
        if t0 <= t <= t1:
            text(img, label, (int(X(t)) - 60, int(Y(v)) - 12), WHITE, 0.5)
    xn = int(X(now))
    cv2.line(img, (xn, y0), (xn, y0 + h), WHITE, 1)
    text(img, f"fist depth toward the camera, cm from guard     step: {step}", (x0 + 60, y0 + 22), WHITE, 0.6)
    lx = x0 + 60
    for label, color in (("side camera (real)", WHITE), ("original filter", RED), ("current filter", GREEN),
                         ("phone still", (110, 110, 110)), ("still at guard: depth snapped", (80, 170, 80))):
        text(img, label, (lx, y0 + h - 10), color, 0.5)
        lx += 25 + 10 * len(label)


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("run", type=Path)
    ap.add_argument("--forearm", type=float, default=0.26)
    ap.add_argument("--lag", type=float, default=80, help="main camera lag, ms")
    ap.add_argument("--speed", type=float, default=0.5)
    ap.add_argument("--start", default=None, help="step name to start at (e.g. free); default: the beginning")
    ap.add_argument("--seconds", type=float, default=None, help="how many seconds of the session to render")
    args = ap.parse_args()
    run = args.run
    steps = json.loads((run / "session.json").read_text())["timeline"]
    h = phone_hand(run)
    ref = side_reference(run, steps, args.forearm, h)
    D, prm = load(run, args.lag / 1000, Params())
    prm = replace(prm, model="perspective")
    prm = replace(prm, leak=fit_leak(D, prm))

    v_phone = phone_forward_velocity(D)
    act = in_steps(ref["t"], steps, bench_steps(steps)) & ref["ok"]
    side_lag, _ = best_lag(ref["t"], np.where(act, velocity(ref["t"], ref["fwd"]), np.nan), D["phone_t"], v_phone,
                           np.arange(0, 0.4, 0.005))
    tc = ref["t"] - side_lag

    t, still = D["phone_t"], D["still"]
    out = {}
    for name, (kw, color) in VERSIONS.items():
        p = replace(prm, **kw)
        live, _, diag = go(D, p)
        near = diag["near_guard"]
        out[name] = {"prm": p, "live": live, "near": near, "color": color,
                     "at_tc": np.interp(tc, t, live[:, 2])}
    anchored = still & out["current"]["near"]

    bench = in_steps(tc, steps, bench_steps(steps)) & ref["ok"]
    peak_labels = []
    for i in peaks(tc, ref["fwd"], bench, 0.20):
        w = (tc >= tc[i] - 0.15) & (tc <= tc[i] + 0.15)
        o, c = (np.max(out[n]["at_tc"][w]) * 100 for n in ("original", "current"))
        peak_labels.append((tc[i], max(ref["fwd"][i] * 100, o, c),
                            f"real {ref['fwd'][i] * 100:.0f} / orig {o:.0f} / now {c:.0f}"))

    t_start = tc[0]
    if args.start:
        match = [s for s in steps if s["step"] == args.start]
        if not match:
            raise SystemExit(f"No step named {args.start}; steps: {', '.join(s['step'] for s in steps)}")
        t_start = match[0]["start"] - 1.0
    t_end = t_start + args.seconds if args.seconds else tc[-1]

    main_frames = np.array([f["t"] for f in json.loads((run / "frames.json").read_text())["frames"]])
    side_cap, main_cap = cv2.VideoCapture(str(run / "side.avi")), cv2.VideoCapture(str(run / "clip.avi"))
    main_i, main_frame = -1, None
    path = run / "benchmark_review.mp4"
    writer = cv2.VideoWriter(str(path), cv2.VideoWriter_fourcc(*"avc1"), 30 * args.speed, (W, H))
    sw = None
    series = {n: (t, o["live"][:, 2], o["color"]) for n, o in out.items()}
    for i in range(len(tc)):
        ok, frame = side_cap.read()
        if not ok:
            break
        now = tc[i]
        # main camera frame showing the same moment (it arrives ~lag after capture)
        while main_i + 1 < len(main_frames) and main_frames[main_i + 1] <= now + args.lag / 1000:
            ok_m, f_m = main_cap.read()
            main_i += 1
            if ok_m:
                main_frame = f_m
        if now < t_start:
            continue
        if now > t_end:
            break
        img = np.zeros((H, W, 3), np.uint8)
        fh, fw = frame.shape[:2]
        sw = SIDE_W / fw
        k = int(np.clip(np.searchsorted(t, now), 0, len(t) - 1))

        # side camera with depth markers along the image horizontal
        view = cv2.resize(frame, (SIDE_W, SIDE_H))
        ox, oy = ref["origin"] * sw
        sign = ref["axis"][0]
        px_per_m = sw / ref["m_per_px"]
        dashed_vline(view, int(ox), 0, SIDE_H, GREY)
        text(view, "guard", (int(ox) + 6, 24), GREY, 0.6)
        reach_x = int(ox + sign * prm.reach * px_per_m)
        dashed_vline(view, reach_x, 0, SIDE_H, (60, 60, 160))
        text(view, "reach limit", (reach_x + 6, 24), (120, 120, 235), 0.6)
        wrist = ref["wrist"][i]
        y = int(wrist[1] * sw) if np.isfinite(wrist).all() else int(oy)
        for name, o in out.items():
            x = int(ox + sign * o["at_tc"][i] * px_per_m)
            cv2.circle(view, (x, y), 13, (0, 0, 0), -1, cv2.LINE_AA)
            cv2.circle(view, (x, y), 10, o["color"], -1, cv2.LINE_AA)
        if np.isfinite(wrist).all():
            cv2.circle(view, (int(wrist[0] * sw), y), 18, WHITE, 3, cv2.LINE_AA)
        else:
            text(view, "side camera can't see the fist here", (20, SIDE_H - 20), (0, 200, 255), 0.7, 2)
        text(view, "SIDE CAMERA (benchmark only): depth runs left-right here", (20, 60), WHITE, 0.7, 2)
        img[:SIDE_H, :SIDE_W] = view

        # main camera
        if main_frame is not None:
            mh, mw = main_frame.shape[:2]
            mview = cv2.resize(main_frame, (RIGHT_W, int(mh * RIGHT_W / mw)))[:MAIN_H]
            img[:mview.shape[0], RIGHT_X:RIGHT_X + RIGHT_W] = mview
            text(img, "MAIN CAMERA (what the filter uses)", (RIGHT_X + 12, 28), WHITE, 0.6, 2)

        # status panel
        py = MAIN_H + 30
        step = next((s["step"] for s in steps if s["start"] <= now < s["end"]), "")
        text(img, f"t = {now - tc[0]:5.1f} s   phone {'STILL' if still[k] else 'moving'}", (RIGHT_X + 12, py), WHITE, 0.6)
        real = ref["fwd"][i] * 100 if ref["ok"][i] else None
        text(img, f"real depth: {'%+.0f cm' % real if real is not None else 'not visible'}", (RIGHT_X + 12, py + 28),
             WHITE, 0.6)
        for j, (name, o) in enumerate(out.items()):
            x = o["live"][k]
            msg, color = rule(o["prm"], x, still[k], o["near"][k])
            yy = py + 66 + j * 58
            text(img, f"{name}: {x[2] * 100:+.0f} cm", (RIGHT_X + 12, yy), o["color"], 0.65, 2)
            text(img, msg, (RIGHT_X + 12, yy + 24), color, 0.5)
        img_graph = img
        draw_graph(img_graph, now, tc, ref["fwd"], ref["ok"], series, t, still, anchored, peak_labels, step)
        writer.write(img)
    writer.release()
    print(f"Wrote {path} ({args.speed:g}x speed)")


if __name__ == "__main__":
    main()
