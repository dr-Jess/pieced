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

decide = "dominant" doesn't name the punch at onset.
Wound-up punches start in another direction (an uppercut dips and turns in, a hook swings out and forward),
so at onset they look like hooks and straights. Instead, after onset it waits until one attack direction
clearly leads (largest >= dominance x the next, at attack speed >= commit_speed), or max_wait passes, and
names the punch by it: forward = straight, across = hook, up = uppercut. The event fires then (later, by
the wait; on the labelled recording it still called hooks straights). decide = "onset" is the original
rule set above (the default, and what the game runs).

decide = "peak" waits for the attack speed's peak and names the punch by the largest component there.
decide = "windup" names it AT onset (no wait) from the wind-up in the last windup_window seconds: a drop
faster than windup_drop m/s = uppercut, an outward swing faster than windup_out m/s = hook; with neither, it
falls back to "dominant".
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
    decide: str = "onset"           # "onset" (the C# port), "dominant", "peak" or "windup" (best on the labelled
                                    # recording 20261201-212839: 24/24 types; see the docstring)
    dominance: float = 1.5          # leading attack component / the next one
    commit_speed: float = 1.5       # m/s attack speed before the direction counts
    max_wait: float = 0.15          # s after onset: name it by the largest component then, regardless
    windup_window: float = 0.25     # s before onset searched for a wind-up (decide="windup")
    windup_drop: float = 2.0        # m/s downward = an uppercut's dip
    windup_out: float = 1.8         # m/s outward (away from the body's centre) = a hook's swing out


@dataclass
class PunchDetector:
    params: PunchParams = field(default_factory=PunchParams)
    hand: str = "right"             # which fist holds the phone
    armed: bool = True
    last_fire: float = -math.inf
    start_t: float = math.nan
    peak_yaw: float = 0.0
    pending: dict = None            # decide="dominant"/"peak": onset seen, type not yet decided
    recent: list = field(default_factory=list)  # (t, up velocity, outward velocity), last windup_window s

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
        out = -v[0] if self.hand == "left" else v[0]
        self.recent.append((t, v[1], out))
        while self.recent and t - self.recent[0][0] > p.windup_window:
            self.recent.pop(0)
        if self.pending is not None:
            return self.commit(t, v)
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
        intensity = min(max(along / p.reference_accel, p.min_intensity), p.max_intensity)
        if p.decide == "windup":
            drop = -min(r[1] for r in self.recent)
            swing = max(r[2] for r in self.recent)
            kind = "uppercut" if drop >= p.windup_drop else "hook" if swing >= p.windup_out else None
            if kind:
                sx = s if self.hand == "left" else -s
                return {"t": t, "start": self.start_t, "onset": t, "type": kind, "intensity": intensity,
                        "forward": f, "up": u, "across": s, "yaw": self.peak_yaw, "windup": (drop, swing),
                        "direction": (sx / speed, u / speed, f / speed)}
        if p.decide in ("dominant", "windup", "peak"):
            self.pending = {"onset": t, "start": self.start_t, "intensity": intensity, "best": 0.0, "v": v}
            return self.commit(t, v)
        horizontal = math.sqrt(f * f + s * s)
        if u >= p.uppercut_ratio * horizontal:
            kind = "uppercut"
        elif s >= p.hook_ratio * f or (self.peak_yaw >= p.hook_yaw_rate and s >= p.hook_min_across * f):
            kind = "hook"
        else:
            kind = "straight"
        return {"t": t, "start": self.start_t, "type": kind, "intensity": intensity,
                "forward": f, "up": u, "across": s, "yaw": self.peak_yaw,
                "direction": (sx / speed, u / speed, f / speed)}  # camera frame unit vector


    def commit(self, t, v):
        """decide="dominant": the event, once one attack direction leads (or max_wait is up), else None."""
        p = self.params
        f, u, s, _ = self.split(v)
        speed = math.sqrt(f * f + u * u + s * s)
        if p.decide == "peak":
            # name it at the attack speed's peak: the first sample slower than the best so far
            if speed >= self.pending["best"] and t - self.pending["onset"] < 0.3:
                self.pending["best"], self.pending["v"] = speed, v
                return None
            f, u, s, _ = self.split(self.pending["v"])
            speed = math.sqrt(f * f + u * u + s * s)
        comps = sorted([(f, "straight"), (s, "hook"), (u, "uppercut")], reverse=True)
        clear = speed >= p.commit_speed and comps[0][0] >= p.dominance * comps[1][0]
        if p.decide != "peak" and not clear and t - self.pending["onset"] < p.max_wait:
            return None
        e, self.pending = self.pending, None
        self.last_fire = t
        sx = s if self.hand == "left" else -s
        return {"t": t, "start": e["start"], "onset": e["onset"], "type": comps[0][1], "intensity": e["intensity"],
                "forward": f, "up": u, "across": s, "yaw": self.peak_yaw,
                "direction": (sx / speed, u / speed, f / speed) if speed > 1e-9 else (0.0, 0.0, 1.0)}


def detect(t, v, a, w, hand="right", params=None):
    """Runs the detector over arrays (N), (N,3), (N,3), (N,3); returns the list of events."""
    d = PunchDetector(params or PunchParams(), hand)
    events = []
    for k in range(len(t)):
        e = d.step(float(t[k]), v[k], a[k], w[k])
        if e is not None:
            events.append(e)
    return events
