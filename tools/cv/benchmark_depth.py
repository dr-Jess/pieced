#!/usr/bin/env python3
"""Benchmark: score fist-depth estimates against a side camera.

    .venv/bin/python benchmark_depth.py recordings/session-<ts> [--estimate fused.csv] [--forearm 0.26]

Needs a session recorded with --side-camera (a camera on the phone hand's side, looking across your
punches; --hand left puts both on your left),
then fuse_session.py run on it (it writes fused.csv, the default estimate).

The side camera sees a punch's depth ("fwd": toward the main camera) as motion ACROSS its image,
which MediaPipe tracks to ~1-2 cm, so it serves as the reference. Nothing being scored ever sees it.

  scale    from your forearm length (--forearm: elbow to wrist, metres). The side view's longest
           elbow-to-wrist span (90th percentile) is taken as the forearm seen square-on.
  axis     the image horizontal (keep the side camera level), signed so forward points from your
           shoulder toward your guard fist. The filter's forward axis is horizontal too, so up/down
           motion (uppercuts, a dropped hand) must not count as depth.
  trusted  only frames with the wrist inside the image and MediaPipe visibility > 0.7: a hand that
           drops out of frame or behind your body is guessed, not seen
  timing   the side camera's lag is measured against the phone's own forward acceleration (not
           against the estimate being scored), or set with --side-lag

Each estimate is what the game would have shown at each moment, compared with where the side
camera saw the fist at that moment, so lag counts as error. Scored:
  fusion filter      --estimate (any CSV with columns t, fwd in metres, fwd = 0 at guard)
  camera only        MediaPipe depth x 2.5 relative to the shoulder, as PoseHandDriver does in the game
  always at guard    fwd = 0: the score of knowing nothing
Metrics:
  depth error   |estimate - side camera|, over the punching steps and during free punching
  punches       at each punch peak (side camera >20 cm out): estimated reach as a % of the real
                reach, and the spread of reach errors (how consistent hits would feel)
  return        the lowest point in the 0.8 s after each punch peak vs the side camera's: how far
                the estimate pulls back behind where the fist really went
  timing        how far the estimate trails real motion (velocity cross-correlation)
Writes benchmark.txt and benchmark.png into the session folder.
"""
import argparse
import csv
import json
import sys
from pathlib import Path

import numpy as np

from compat import landmarks_file  # noqa: E402

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
from fuse_session import in_steps, load  # noqa: E402
from render_session import phone_hand  # noqa: E402
from fusion import Params  # noqa: E402

# side_punch and turn are left out: turned side-on, punches run along the side camera's line of sight
BENCH_STEPS = ("sync_start", "calib_slide", "calib_push", "free", "sync_end")
CAMERA_ONLY_GAIN = 2.5   # PoseHandDriver's default depth gain
INFERENCE_S = 0.010      # live MediaPipe time before a camera frame reaches the game
PUNCH_M = 0.20           # a punch peak is >20 cm out on the side camera
PEAK_WINDOW_S = 0.15     # the estimate's peak is searched within +-150 ms of the real peak
RETURN_WINDOW_S = 0.8    # the return after a punch: lowest point within 0.8 s after the peak
MIN_VISIBILITY = 0.7     # MediaPipe visibility below this is a guess (often a hand out of view)
EDGE_PX = 10             # wrist positions this close to the image edge or beyond are guesses


def bench_steps(steps):
    return [s["step"] for s in steps if s["step"] in BENCH_STEPS or s["step"].startswith("touch_")]


def landmarks(path: Path, frames_json: Path):
    frames = json.loads(frames_json.read_text())["frames"]
    rows = list(csv.DictReader(open(path)))
    t = np.array([f["t"] for f in frames])[:len(rows)]

    def col(key):
        return np.array([float(r[key]) if r["detected"] == "True" else np.nan for r in rows])
    return t, col


def smooth3(x):
    """3-frame moving average that leaves gaps (NaN) as gaps."""
    out = x.copy()
    out[1:-1] = (x[:-2] + x[1:-1] + x[2:]) / 3
    return out


def side_reference(run: Path, steps, forearm_m: float, h: str):
    t, col = landmarks(landmarks_file(run, "heavy_gpu", "side_landmarks"), run / "side_frames.json")
    wrist, elbow, shoulder = (np.stack([col(f"{h}{j}_px"), col(f"{h}{j}_py")], 1) for j in "wes")
    cam = json.loads((run / "side_frames.json").read_text())["camera"]
    width, height = cam.get("width", 1280), cam.get("height", 720)
    detected = np.isfinite(wrist).all(1)
    inside = ((wrist[:, 0] > EDGE_PX) & (wrist[:, 0] < width - EDGE_PX) &
              (wrist[:, 1] > EDGE_PX) & (wrist[:, 1] < height - EDGE_PX))
    seen = detected & inside & (col(f"{h}w_vis") > MIN_VISIBILITY)
    wrist[~seen] = np.nan
    ok = seen
    act = in_steps(t, steps, bench_steps(steps)) & ok
    push = in_steps(t, steps, ("calib_push",)) & ok
    axis = np.array([1.0, 0.0])
    guard = in_steps(t, steps, ("guard",)) & ok & np.isfinite(shoulder).all(1)
    if np.median((wrist[guard] - shoulder[guard]) @ axis) < 0:
        axis = -axis
    span_px = np.nanpercentile(np.linalg.norm(wrist - elbow, axis=1)[act], 90)
    m_per_px = forearm_m / span_px
    origin = np.median(wrist[guard], 0)
    fwd = smooth3((wrist - origin) @ axis * m_per_px)
    # reference noise: wobble while holding each guard, around that guard's own median
    wobble = [fwd[in_steps(t, [s], ("guard",)) & np.isfinite(fwd)] for s in steps if s["step"] == "guard"]
    noise = np.median(np.concatenate([np.abs(w - np.median(w)) for w in wobble if len(w) > 5]))
    push_tilt = None
    if push.sum() > 30:  # diagnostic: how level your calibration push was, as the side camera saw it
        d = np.linalg.svd(wrist[push] - wrist[push].mean(0), full_matrices=False)[2][0]
        push_tilt = float(np.degrees(np.arctan2(abs(d[1]), abs(d[0]))))
    return {"t": t, "fwd": fwd, "ok": ok & np.isfinite(fwd), "m_per_px": m_per_px, "span_px": span_px,
            "push_tilt": push_tilt, "noise": noise, "detected": detected.mean(), "seen": ok.mean(),
            "origin": origin, "axis": axis, "wrist": wrist}


def phone_forward_velocity(D, tau=0.3):
    """Phone acceleration toward the camera, leakily integrated: velocity without long-term drift."""
    a = np.einsum("nij,nj->ni", D["M"], D["a_dev"])[:, 2]
    t = D["phone_t"]
    v = np.zeros_like(a)
    for k in range(1, len(a)):
        dt = t[k] - t[k - 1]
        v[k] = 0.0 if D["still"][k] else (v[k - 1] + a[k] * dt) * np.exp(-dt / tau)
    return v


def velocity(t, x):
    v = np.gradient(x, t)
    v[~np.isfinite(v)] = np.nan
    return v


def best_lag(t_ref, v_ref, t_est, v_est, lags):
    """Lag L maximising corr(v_est(t - L), v_ref(t)): how far the estimate trails the reference."""
    ok = np.isfinite(v_ref)
    good = np.isfinite(v_est)
    corr = [np.corrcoef(np.interp(t_ref[ok] - L, t_est[good], v_est[good]), v_ref[ok])[0, 1] for L in lags]
    i = int(np.nanargmax(corr))
    return lags[i], corr[i]


def peaks(t, x, ok, min_height, half_window=0.25):
    out = []
    for i in np.where(ok & (x > min_height))[0]:
        near = ok & (np.abs(t - t[i]) <= half_window)
        if x[i] >= np.nanmax(x[near]):
            out.append(i)
    return out


def score(name, est_t, est_fwd, ref, tc, masks, out):
    good = np.isfinite(est_fwd)
    e = np.interp(tc, est_t[good], est_fwd[good])
    err = (e - ref["fwd"]) * 100
    out.append(f"\n[{name}]")
    for label, m in masks.items():
        m = m & np.isfinite(err)
        out.append(f"  depth error, {label}: median {np.median(np.abs(err[m])):.1f} cm, "
                   f"p90 {np.percentile(np.abs(err[m]), 90):.1f} cm  ({m.sum()} frames)")
    m = masks["punching steps"] & np.isfinite(err)
    pk = peaks(tc, ref["fwd"], m, PUNCH_M)
    if pk:
        est_peak = np.array([np.max(e[(tc >= tc[i] - PEAK_WINDOW_S) & (tc <= tc[i] + PEAK_WINDOW_S)]) for i in pk])
        real = ref["fwd"][pk]
        reach_err = (est_peak - real) * 100
        out.append(f"  punches ({len(pk)} peaks, real reach median {np.median(real) * 100:.0f} cm): "
                   f"estimated reach {np.median(est_peak / real) * 100:.0f}% of real, "
                   f"error median {np.median(reach_err):+.1f} cm, spread (std) {np.std(reach_err):.1f} cm")
        # the return: lowest point in the 0.8 s after each peak, where both are known
        dips = []
        for i in pk:
            w = m & (tc > tc[i]) & (tc <= tc[i] + RETURN_WINDOW_S)
            if w.sum() >= 5:
                dips.append((np.min(e[w]) - np.min(ref["fwd"][w])) * 100)
        if dips:
            out.append(f"  return after a punch ({len(dips)}): lowest point off by median {np.median(dips):+.1f} cm "
                       f"(negative = estimate pulls back too far), |error| median {np.median(np.abs(dips)):.1f} cm")
    if np.std(e[m]) > 1e-6:
        out.append(f"  correlation with the side camera: {np.corrcoef(e[m], ref['fwd'][m])[0, 1]:.2f}")
        lag, c = best_lag(tc, np.where(m, velocity(tc, ref["fwd"]), np.nan), est_t[good],
                          velocity(est_t[good], est_fwd[good]), np.arange(-0.1, 0.3, 0.005))
        out.append(f"  timing: trails real motion by {lag * 1000:.0f} ms (velocity correlation {c:.2f})")
    return e


def plot(ref, tc, series, steps, path):
    import matplotlib
    matplotlib.use("Agg")
    import matplotlib.pyplot as plt
    free = [s for s in steps if s["step"] == "free"][0]
    lo, hi = free["start"], min(free["start"] + 10, free["end"])
    m = (tc >= lo) & (tc <= hi)
    fig, ax = plt.subplots(figsize=(15, 5))
    ax.plot(tc[m] - lo, ref["fwd"][m] * 100, ".", color="0.2", ms=5, label="side camera (reference)")
    for (name, e), color in zip(series.items(), ["tab:orange", "tab:purple"]):
        ax.plot(tc[m] - lo, e[m] * 100, color=color, lw=1.6, label=name)
    ax.axhline(0, color="0.6", lw=0.8)
    ax.set_xlabel("seconds into free punching")
    ax.set_ylabel("fist toward the camera, from guard (cm)")
    ax.legend(loc="upper right", fontsize=9)
    ax.grid(alpha=0.3)
    fig.tight_layout()
    fig.savefig(path, dpi=80)


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("run", type=Path)
    ap.add_argument("--estimate", default="fused.csv", help="CSV in the session folder with columns t, fwd (m)")
    ap.add_argument("--forearm", type=float, default=0.26, help="your forearm, elbow to wrist, m (sets the scale)")
    ap.add_argument("--side-lag", type=float, help="side camera lag, ms (default: measured against the phone)")
    ap.add_argument("--lag", type=float, default=80, help="main camera lag, ms (as in fuse_session.py)")
    args = ap.parse_args()
    run = args.run
    for needed, hint in ((landmarks_file(run, "heavy_gpu", "side_landmarks"), "record with --side-camera"),
                         (landmarks_file(run), "record_session.py writes it"),
                         (run / args.estimate, "run fuse_session.py first")):
        if not needed.exists():
            raise SystemExit(f"{needed} is missing ({hint}).")

    steps = json.loads((run / "session.json").read_text())["timeline"]
    h = phone_hand(run)
    ref = side_reference(run, steps, args.forearm, h)
    D, _ = load(run, args.lag / 1000, Params())

    if args.side_lag is not None:
        side_lag, lag_note = args.side_lag / 1000, "set with --side-lag"
    else:
        v_phone = phone_forward_velocity(D)
        act = in_steps(ref["t"], steps, bench_steps(steps)) & ref["ok"]
        v_side = np.where(act, velocity(ref["t"], ref["fwd"]), np.nan)
        # the side frame read at t was captured at t - lag: find the lag that best matches the phone
        side_lag, c = best_lag(ref["t"], v_side, D["phone_t"], v_phone, np.arange(0, 0.4, 0.005))
        lag_note = f"measured against the phone (correlation {c:.2f}{', WEAK: check with --side-lag' if c < 0.5 else ''})"
    tc = ref["t"] - side_lag   # when each side frame actually happened

    bench = in_steps(tc, steps, bench_steps(steps)) & ref["ok"]
    masks = {"punching steps": bench, "free punching": bench & in_steps(tc, steps, ("free",))}

    out = [f"session {run.name}: depth benchmark against the side camera, phone in the {'left' if h == 'l' else 'right'} fist",
           f"side camera: wrist detected in {ref['detected'] * 100:.0f}% of frames, trusted (in frame, visible) in "
           f"{ref['seen'] * 100:.0f}%; scale {ref['m_per_px'] * 1000:.2f} mm/px (forearm {args.forearm * 100:.0f} cm = "
           f"{ref['span_px']:.0f} px)" + (f"; your calibration push went {ref['push_tilt']:.0f} deg off horizontal"
                                          if ref["push_tilt"] is not None else ""),
           f"side camera lag {side_lag * 1000:.0f} ms, {lag_note}",
           f"reference noise (wobble while holding guard): {ref['noise'] * 100:.1f} cm median"]

    rows = list(csv.DictReader(open(run / args.estimate)))
    est_t = np.array([float(r["t"]) for r in rows])
    est_fwd = np.array([float(r["fwd"]) for r in rows])
    series = {f"fusion filter ({args.estimate})": score(f"fusion filter: {args.estimate}", est_t, est_fwd, ref, tc, masks, out)}

    t_main, col = landmarks(landmarks_file(run), run / "frames.json")
    depth = -(col(f"{h}w_wz") - col(f"{h}s_wz"))   # MediaPipe: -z = toward the camera
    guard = in_steps(t_main, steps, ("guard",)) & np.isfinite(depth)
    cam_only = (depth - np.median(depth[guard])) * CAMERA_ONLY_GAIN
    series[f"camera only (MediaPipe depth x {CAMERA_ONLY_GAIN})"] = score(
        f"camera only: MediaPipe depth x {CAMERA_ONLY_GAIN}, shown when each frame arrives",
        t_main + INFERENCE_S, cam_only, ref, tc, masks, out)
    score("always at guard: fwd = 0", np.array([tc[0], tc[-1]]), np.zeros(2), ref, tc, masks, out)

    text = "\n".join(out)
    print(text)
    (run / "benchmark.txt").write_text(text + "\n")
    plot(ref, tc, series, steps, run / "benchmark.png")
    print(f"\nWrote benchmark.txt and benchmark.png to {run}")


if __name__ == "__main__":
    main()
