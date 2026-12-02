#!/usr/bin/env python3
"""Where the camera pipeline's latency comes from, measured on a recorded session (no live camera needed).

    .venv/bin/python cv_latency.py recordings/session-<timestamp> [--models lite full heavy] [--cpu]

Runs each MediaPipe model over the session's recorded video (the same frames for every model), in two modes:
  video   RunningMode.VIDEO, what live_pose.py uses: tracks between frames and SMOOTHS the landmarks over time
  image   RunningMode.IMAGE: every frame on its own, no temporal smoothing
and measures, per run:
  lag      how far the phone fist's wrist (in the image) trails the phone's own acceleration, found by
           cross-correlating the two over the punching steps (as analyze_session.py does). The phone is the
           reference (~5-15 ms network). Frame timestamps are when OpenCV returned each frame, so:
             image-mode lag            = camera latency (exposure, USB, macOS, OpenCV buffering)
             video-mode lag - image    = MediaPipe's temporal smoothing
  infer    time inside MediaPipe per frame (median, p95): added after the frame is read
  jitter   wrist wobble while holding guard, px (detrended): what the smoothing buys
  seen     fraction of frames with the wrist found

Writes cv_latency.txt into the session folder.
"""
import argparse
import json
import os
import time
from pathlib import Path

os.environ.setdefault("GLOG_minloglevel", "2")
os.environ.setdefault("TF_CPP_MIN_LOG_LEVEL", "2")

import cv2
import mediapipe as mp
import numpy as np
from mediapipe.tasks.python import BaseOptions, vision

from compat import DEFAULT_DELEGATE  # noqa: E402

HERE = Path(__file__).resolve().parent
ACTIVE = ("sync_start", "sync_end", "free", "calib_slide", "side_punch")  # plus every punch_* prompt
WRIST = {"left": 15, "right": 16}
SHOULDERS = (11, 12)


def load_phone(run: Path):
    recv, dev, acc = [], [], []
    for line in open(run / "phone.jsonl"):
        t, payload = line.split("\t", 1)
        m = json.loads(payload)
        if m.get("type") == "motion":
            recv.append(float(t)); dev.append(m["t"]); acc.append(np.linalg.norm([m["ax"], m["ay"], m["az"]]))
    recv, dev, acc = map(np.array, (recv, dev, acc))
    return dev + np.min(recv - dev), acc  # laptop clock via the fastest-arriving sample


def run_model(run: Path, frames, model: str, delegate: str, mode: str, hand: str):
    landmarker = vision.PoseLandmarker.create_from_options(vision.PoseLandmarkerOptions(
        base_options=BaseOptions(model_asset_path=str(HERE / "models" / f"pose_landmarker_{model}.task"),
                                 delegate=getattr(BaseOptions.Delegate, delegate)),
        running_mode=vision.RunningMode.VIDEO if mode == "video" else vision.RunningMode.IMAGE, num_poses=1))
    cap = cv2.VideoCapture(str(run / "clip.avi"))
    fmt, conv = (mp.ImageFormat.SRGBA, cv2.COLOR_BGR2RGBA) if delegate == "GPU" else (mp.ImageFormat.SRGB, cv2.COLOR_BGR2RGB)
    wrist = np.full((len(frames), 2), np.nan)
    shoulder = np.full(len(frames), np.nan)
    infer = []
    t0 = frames[0]["t"]
    for k, meta in enumerate(frames):
        ok, frame = cap.read()
        if not ok:
            break
        h, w = frame.shape[:2]
        image = mp.Image(image_format=fmt, data=cv2.cvtColor(frame, conv))
        s = time.perf_counter()
        result = (landmarker.detect_for_video(image, int((meta["t"] - t0) * 1000)) if mode == "video"
                  else landmarker.detect(image))
        infer.append((time.perf_counter() - s) * 1000)
        if result.pose_landmarks:
            lm = result.pose_landmarks[0]
            wrist[k] = (lm[WRIST[hand]].x * w, lm[WRIST[hand]].y * h)
            a, b = lm[SHOULDERS[0]], lm[SHOULDERS[1]]
            shoulder[k] = np.hypot((a.x - b.x) * w, (a.y - b.y) * h)
    cap.release()
    landmarker.close()
    return wrist, shoulder, np.array(infer[5:])  # skip warm-up


def lag_ms(t_cam, wrist, shoulder, active, t_phone, accel):
    """Best lag of the wrist's image acceleration behind the phone's |acceleration|, ms, and its correlation."""
    px = wrist / np.nanmedian(shoulder)
    px = np.apply_along_axis(lambda c: np.convolve(c, np.ones(3) / 3, "same"), 0, px)
    dt = np.gradient(t_cam)
    cam_acc = np.linalg.norm(np.gradient(np.gradient(px, axis=0), axis=0), axis=1) / dt ** 2
    envelope = np.convolve(accel, np.ones(5) / 5, "same")
    mask = active & np.isfinite(cam_acc)
    lags = np.arange(-0.05, 0.25, 0.002)
    scores = [np.corrcoef(np.interp(t_cam[mask] - L, t_phone, envelope), cam_acc[mask])[0, 1] for L in lags]
    i = int(np.argmax(scores))
    return lags[i] * 1000, scores[i]


def jitter_px(wrist, guard):
    """Median detrended wobble of the wrist while holding guard, px."""
    w = wrist[guard]
    w = w[np.isfinite(w).all(1)]
    if len(w) < 20:
        return float("nan")
    trend = np.apply_along_axis(lambda c: np.convolve(c, np.ones(9) / 9, "same"), 0, w)
    return float(np.median(np.linalg.norm((w - trend)[4:-4], axis=1)))


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("run", type=Path)
    ap.add_argument("--models", nargs="+", default=["lite", "full", "heavy"])
    ap.add_argument("--cpu", action="store_true", help="also run on the CPU delegate")
    args = ap.parse_args()

    session = json.loads((args.run / "session.json").read_text())
    hand = session.get("hand", "right")
    frames = json.loads((args.run / "frames.json").read_text())["frames"]
    t_cam = np.array([f["t"] for f in frames])
    steps = session["timeline"]

    def in_steps(pred):
        return np.any([(t_cam >= s["start"]) & (t_cam < s["end"]) for s in steps if pred(s["step"])] or
                      [np.zeros(len(t_cam), bool)], axis=0)

    active = in_steps(lambda n: n in ACTIVE or n.startswith("punch_"))
    guard = in_steps(lambda n: n == "guard")
    t_phone, accel = load_phone(args.run)

    out = [f"session {args.run.name}: {len(frames)} frames, phone in the {hand} hand",
           "lag = wrist in the image behind the phone (camera + MediaPipe smoothing; inference comes on top)",
           f"{'model':6s} {'device':6s} {'mode':6s} {'lag ms':>7s} {'corr':>5s} {'infer p50/p95 ms':>17s} "
           f"{'jitter px':>9s} {'seen':>5s}"]
    print("\n".join(out))
    for model in args.models:
        for delegate in ([DEFAULT_DELEGATE] + (["CPU"] if args.cpu and DEFAULT_DELEGATE != "CPU" else [])):
            for mode in ("video", "image"):
                wrist, shoulder, infer = run_model(args.run, frames, model, delegate, mode, hand)
                lag, corr = lag_ms(t_cam, wrist, shoulder, active, t_phone, accel)
                line = (f"{model:6s} {delegate:6s} {mode:6s} {lag:7.0f} {corr:5.2f} "
                        f"{np.median(infer):8.1f} / {np.percentile(infer, 95):5.1f} "
                        f"{jitter_px(wrist, guard):9.2f} {np.isfinite(wrist).all(1).mean() * 100:4.0f}%")
                print(line, flush=True)
                out.append(line)
    (args.run / "cv_latency.txt").write_text("\n".join(out) + "\n")


if __name__ == "__main__":
    main()
