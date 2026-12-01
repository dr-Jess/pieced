"""Punch events from the phone fist: detect intent discretely, show motion continuously.

The game's C# port is game/Assets/Pieced/Scripts/Tracking/PunchDetector.cs. Keep the two in step (same
rules, same constants); PunchDetectorParityTests replays a recording through both (fixture written by
export_punch_fixture.py).

Input per phone sample (100 Hz), all in the fusion filter's camera frame (side = your right, up,
fwd = toward the camera; see fusion.py):
    v   the fused fist velocity, m/s (the LIVE filter state: what the game has at that moment)
    a   the phone's true acceleration rotated into that frame, m/s^2 (M @ a_dev)
    w   the phone's rotation rate rotated into that frame, rad/s (M @ gyro). Only |w_up| is used, so the
        sign convention (the camera frame is mirrored) doesn't matter.

Rules (all thresholds in PunchParams):
  attack velocity  the parts of v that point where punches go: forward, up, and ACROSS the body (toward
                   your right for the left hand, your left for the right hand). The rest (back, down,
                   outward) is the "retreat" velocity.
  motion start     the last sample with attack speed below start_speed (for latency and the yaw window).
  onset (fire)     armed, and attack speed >= onset_speed while accelerating along it at >= onset_accel,
                   or attack speed >= fire_speed (slower pushes); never while the retreat speed is larger
                   than retreat_ratio x attack speed (pulling back after a punch, winding up).
  type             from the attack velocity's direction at onset and the yaw rate seen since motion start:
                     uppercut  up >= uppercut_ratio x horizontal (forward + across)
                     hook      across >= hook_ratio x forward, or yaw rate >= hook_yaw_rate with
                               across >= hook_min_across x forward
                     straight  otherwise
  intensity        acceleration along the punch at onset / reference_accel, clamped (recorded sync jabs
                   0.6-0.9; hard free punches hit the 1.5 cap)
  re-arm           once attack speed drops below rearm_speed and min_interval has passed since firing
"""
from dataclasses import dataclass, field
import math

TYPES = ("straight", "hook", "uppercut")


@dataclass
class PunchParams:
    onset_speed: float = 0.3        # m/s attack speed, with...
    onset_accel: float = 10.0       # m/s^2 acceleration along the attack velocity
    fire_speed: float = 1.0         # m/s attack speed that fires regardless of acceleration
    retreat_ratio: float = 1.0      # never fire while pulling back/down/outward faster than this x attack speed
    start_speed: float = 0.1        # m/s attack speed below which the fist isn't punching yet (motion start)
    uppercut_ratio: float = 1.0     # up / horizontal attack speed
    hook_ratio: float = 0.8         # across / forward
    hook_yaw_rate: float = 6.0      # rad/s about the vertical axis since motion start
    hook_min_across: float = 0.3    # across / forward needed for the yaw rule
    reference_accel: float = 20.0   # m/s^2 along the punch at onset that counts as intensity 1
    min_intensity: float = 0.5
    max_intensity: float = 1.5
    rearm_speed: float = 0.3        # m/s attack speed
    min_interval: float = 0.3       # s between punches (a punch rebounds off full extension ~0.2 s in)


@dataclass
class PunchDetector:
    params: PunchParams = field(default_factory=PunchParams)
    hand: str = "right"             # which fist holds the phone
    armed: bool = True
    last_fire: float = -math.inf
    start_t: float = math.nan
    peak_yaw: float = 0.0

    def split(self, v):
        """(forward, up, across) parts of v that point where punches go, and the speed of the rest
        (back, down, outward)."""
        across = v[0] if self.hand == "left" else -v[0]
        f, u, s = max(v[2], 0.0), max(v[1], 0.0), max(across, 0.0)
        rb, ru, rs = min(v[2], 0.0), min(v[1], 0.0), min(across, 0.0)
        return f, u, s, math.sqrt(rb * rb + ru * ru + rs * rs)

    def step(self, t, v, a, w):
        """One phone sample. Returns a punch event dict when one fires, else None."""
        p = self.params
        f, u, s, retreat = self.split(v)
        speed = math.sqrt(f * f + u * u + s * s)
        if speed < p.start_speed or math.isnan(self.start_t):
            self.start_t, self.peak_yaw = t, 0.0
        self.peak_yaw = max(self.peak_yaw, abs(w[1]))
        if not self.armed:
            if speed < p.rearm_speed and t - self.last_fire >= p.min_interval:
                self.armed = True
            return None
        # acceleration along the attack direction (the side axis signed toward "across")
        sx = s if self.hand == "left" else -s
        along = (a[0] * sx + a[1] * u + a[2] * f) / speed if speed > 1e-9 else 0.0
        if not ((speed >= p.onset_speed and along >= p.onset_accel) or speed >= p.fire_speed):
            return None
        if retreat > p.retreat_ratio * speed:
            return None
        self.armed = False
        self.last_fire = t
        horizontal = math.sqrt(f * f + s * s)
        if u >= p.uppercut_ratio * horizontal:
            kind = "uppercut"
        elif s >= p.hook_ratio * f or (self.peak_yaw >= p.hook_yaw_rate and s >= p.hook_min_across * f):
            kind = "hook"
        else:
            kind = "straight"
        intensity = min(max(along / p.reference_accel, p.min_intensity), p.max_intensity)
        return {"t": t, "start": self.start_t, "type": kind, "intensity": intensity,
                "forward": f, "up": u, "across": s, "yaw": self.peak_yaw,
                "direction": (sx / speed, u / speed, f / speed)}  # camera frame unit vector


def detect(t, v, a, w, hand="right", params=None):
    """Runs the detector over arrays (N), (N,3), (N,3), (N,3); returns the list of events."""
    d = PunchDetector(params or PunchParams(), hand)
    events = []
    for k in range(len(t)):
        e = d.step(float(t[k]), v[k], a[k], w[k])
        if e is not None:
            events.append(e)
    return events
