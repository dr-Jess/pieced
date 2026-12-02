"""What differs between macOS and Windows (and Linux) for the CV tools, in one place.

  camera      AVFoundation on macOS; DirectShow on Windows, asking for MJPG (a C920 only does 30 fps at 720p in
              MJPG there; the default YUY2 gives ~10 fps)
  delegate    MediaPipe's GPU delegate isn't available in the Windows Python package, so Windows defaults to CPU,
              where the heavy model is too slow to run live (~60 ms/frame on an M2): live_pose.py defaults to full
  landmarks   the analysis scripts read landmarks_heavy_gpu.csv; a Windows recording has landmarks_heavy_cpu.csv
              (same model, CPU), which they fall back to
  beep        afplay on macOS, winsound on Windows
"""
import sys
from pathlib import Path

import cv2

IS_MAC = sys.platform == "darwin"
IS_WINDOWS = sys.platform.startswith("win")
DEFAULT_DELEGATE = "CPU" if IS_WINDOWS else "GPU"
DEFAULT_LIVE_MODEL = "full" if DEFAULT_DELEGATE == "CPU" else "heavy"


def open_camera(index: int) -> "cv2.VideoCapture":
    """Opens a webcam with the platform's low-latency backend. Set the size and fps afterwards as usual."""
    if IS_MAC:
        return cv2.VideoCapture(index, cv2.CAP_AVFOUNDATION)
    if IS_WINDOWS:
        cap = cv2.VideoCapture(index, cv2.CAP_DSHOW)
        if cap.isOpened():
            cap.set(cv2.CAP_PROP_FOURCC, cv2.VideoWriter_fourcc(*"MJPG"))
        return cap
    return cv2.VideoCapture(index)


def landmarks_file(run: Path, name: str = "heavy_gpu", prefix: str = "landmarks") -> Path:
    """The run's landmarks CSV for e.g. "heavy_gpu"; falls back to the same model on the other device."""
    path = run / f"{prefix}_{name}.csv"
    if path.exists():
        return path
    model, _, device = name.rpartition("_")
    other = run / f"{prefix}_{model}_{'cpu' if device == 'gpu' else 'gpu'}.csv"
    return other if other.exists() else path


def beep() -> None:
    """A short cue sound that doesn't block the camera loop."""
    try:
        if IS_MAC:
            import subprocess
            subprocess.Popen(["afplay", "/System/Library/Sounds/Tink.aiff"],
                             stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            return
        if IS_WINDOWS:
            import winsound
            winsound.MessageBeep(winsound.MB_OK)  # asynchronous
            return
    except Exception:
        pass
    print("\a", end="", flush=True)
