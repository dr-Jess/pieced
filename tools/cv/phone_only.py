"""Phone-only inputs for the punch detector: no camera, no fusion filter, no position.

The idea: a punch's TYPE shows in how the fist accelerates and turns in its first ~100 ms, not in how far
it goes. So the detector (punch_detect.py) can run on the phone alone, in a frame relative to your body:

  up        straight from the phone's attitude (CoreMotion knows gravity)
  forward   the average direction of a few straight punches thrown at the start (a calibration: "throw
            3 straights"; in recordings, the sync_start jabs). CoreMotion's heading is arbitrary
            (xArbitraryZVertical), so this is the only thing needing a calibration.
  side      up x forward, pointing to your right (same convention as fusion.py's camera frame)

  velocity  the phone's acceleration integrated over a short leaky window (tau, default 0.5 s), reset to
            zero whenever the phone is still (the same still rule as the filter). Over a punch's first
            100 ms the drift is tiny, and only its direction is used, not where the fist ends up.

Nothing here uses the camera, so the camera is free for body pose (dodges, ducking, guard).
"""
import json
from pathlib import Path

import numpy as np

from fusion import G, Params

TAU = 0.5  # s, velocity leak


def quat_to_matrix(q):
    x, y, z, w = q.T
    return np.stack([
        np.stack([1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w)], -1),
        np.stack([2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w)], -1),
        np.stack([2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y)], -1)], 1)


def load_world(run: Path, prm: Params = Params()):
    """Phone samples on the laptop clock with acceleration (m/s^2) and rotation rate (rad/s) in CoreMotion's
    world frame (z up, arbitrary heading), plus the filter's still flag."""
    recv, rows = [], []
    for line in open(run / "phone.jsonl"):
        t, payload = line.split("\t", 1)
        m = json.loads(payload)
        if m.get("type") == "motion":
            recv.append(float(t))
            rows.append([m["t"], m["ax"], m["ay"], m["az"], m["gx"], m["gy"], m["gz"], m["qx"], m["qy"], m["qz"], m["qw"],
                         m.get("grx", 0), m.get("gry", 0), m.get("grz", -1)])
    recv, d = np.array(recv), np.array(rows)
    t = d[:, 0] + np.min(recv - d[:, 0])
    q, grav = d[:, 7:11], d[:, 11:14]
    # attitude convention: whichever way round maps gravity to world down
    R = quat_to_matrix(q)
    R_inv = quat_to_matrix(q * np.array([-1, -1, -1, 1]))
    down = np.array([0, 0, -1.0])
    if np.mean(np.linalg.norm(np.einsum("nij,nj->ni", R_inv, grav) - down, axis=1)) < \
            np.mean(np.linalg.norm(np.einsum("nij,nj->ni", R, grav) - down, axis=1)):
        R = R_inv
    a = np.einsum("nij,nj->ni", R, -d[:, 1:4] * G)  # userAcceleration points opposite to the motion
    w = np.einsum("nij,nj->ni", R, d[:, 4:7])
    calm = (np.linalg.norm(d[:, 1:4], axis=1) < prm.still_accel) & (np.linalg.norm(d[:, 4:7], axis=1) < prm.still_gyro)
    still, n = np.zeros(len(t), bool), 0
    for k, c in enumerate(calm):
        n = n + 1 if c else 0
        still[k] = n >= prm.still_samples
    return t, a, w, still


def velocity(t, a, still, tau=TAU):
    """Short-memory velocity, m/s: leaky integral of acceleration, zeroed while still. Causal (live-safe)."""
    v = np.zeros_like(a)
    for k in range(1, len(t)):
        dt = min(max(t[k] - t[k - 1], 0.0), 0.05)
        v[k] = 0.0 if still[k] else v[k - 1] * np.exp(-dt / tau) + a[k] * dt
    return v


def forward_from_straights(t, v, still, windows, min_speed=0.8):
    """Forward (unit, world horizontal) from straight punches thrown in the given (start, end) time windows:
    the speed-weighted axial mean of the horizontal velocity at each speed peak, signed so a punch leaving
    guard moves forward. Returns (forward, number of punches used)."""
    vh = v[:, :2]
    hs = np.linalg.norm(vh, axis=1)
    inside = np.any([(t >= a) & (t < b) for a, b in windows], axis=0)
    peaks = [k for k in range(1, len(hs) - 1)
             if inside[k] and hs[k] > min_speed and hs[k] >= hs[k - 1] and hs[k] >= hs[k + 1]]
    if not peaks:
        raise ValueError("no punches found in the calibration window")
    z = np.sum(hs[peaks] * np.exp(2j * np.arctan2(vh[peaks, 1], vh[peaks, 0])))  # axial: +/- the same line
    ang = np.angle(z) / 2
    fwd = np.array([np.cos(ang), np.sin(ang)])
    # sign: a punch leaves a RESTING guard moving forward. The retraction also starts from ~zero speed, but
    # only for an instant at full extension, so rest = still, or slow (< 0.15 m/s) for at least 0.1 s.
    # First horizontal speed over 0.6 m/s within 0.3 s of leaving rest:
    slow, n = np.zeros(len(t), bool), 0
    for k in range(len(t)):
        n = n + 1 if np.linalg.norm(v[k]) < 0.15 else 0
        slow[k] = n >= 10
    rest = still | slow
    signs = []
    for k in range(1, len(t)):
        if inside[k] and rest[k - 1] and not rest[k]:
            j = k
            while j < len(t) and t[j] - t[k] < 0.3 and hs[j] < 0.6:
                j += 1
            if j < len(t) and hs[j] >= 0.6:
                signs.append(np.sign(vh[j] @ fwd))
    if not signs:
        raise ValueError("no punch from a still guard in the calibration window")
    if np.sum(signs) < 0:
        fwd = -fwd
    return fwd, len(peaks)


def body_frame(fwd):
    """World -> body (side = your right, up, forward) matrix, same axis order as fusion.py's camera frame."""
    side = np.array([fwd[1], -fwd[0]])  # forward x up: your right (z up, right-handed)
    return np.array([[side[0], side[1], 0], [0, 0, 1], [fwd[0], fwd[1], 0]])


def phone_inputs(run: Path, calib_steps=("sync_start",), tau=TAU):
    """Everything punch_detect.detect needs, from the phone alone: t, v, a, w in the body frame (N x 3 each),
    plus a description of the calibration."""
    steps = json.loads((run / "session.json").read_text())["timeline"]
    t, a, w, still = load_world(run)
    v = velocity(t, a, still, tau)
    windows = [(s["start"], s["end"]) for s in steps if s["step"] in calib_steps]
    fwd, n = forward_from_straights(t, v, still, windows)
    B = body_frame(fwd)
    return t, v @ B.T, a @ B.T, w @ B.T, f"forward from {n} straights in {'/'.join(calib_steps)}"
