using System;
using System.Collections.Generic;
using Pieced.Input;
using UnityEngine;

namespace Pieced.Tracking
{
    /// <summary>When the detector names the punch (punch_detect.py's "decide").</summary>
    public enum PunchDecision
    {
        /// <summary>At onset, from the attack direction then (the original rules). Fast, but a wound-up punch still
        /// heads elsewhere at onset: on the labelled recording it called every hook a straight and uppercuts hooks.</summary>
        Onset,
        /// <summary>At the attack speed's peak (~100 ms after onset), by the leading direction there: forward =
        /// straight, across = hook, up = uppercut. What each punch IS, whatever the technique. 24/24 on the labelled
        /// recording (fused).</summary>
        Peak,
        /// <summary>EXPERIMENTAL, likely overfit: at onset, from the wind-up just before (a dip = uppercut, a swing
        /// out = hook); else waits for a dominant direction. Fits one beginner's wound-up punches.</summary>
        Windup,
    }

    /// <summary>
    /// Settings for <see cref="PunchDetector"/>. Defaults match tools/cv/punch_detect.py (PunchParams), where they
    /// were picked on the recorded sessions (tools/cv/benchmark_punches.py). Velocities are the fused fist's, m/s.
    /// </summary>
    [Serializable]
    public sealed class PunchDetectorParams
    {
        [Tooltip("Attack speed (forward + up + across the body), m/s, that fires a punch while accelerating along it...")]
        public double onsetSpeed = 0.3;
        [Tooltip("...at least this hard, m/s².")]
        public double onsetAccel = 10.0;
        [Tooltip("Attack speed, m/s, that fires a punch however gently it accelerates (slow pushes).")]
        public double fireSpeed = 1.0;
        [Tooltip("Never fire while moving back/down/outward faster than this x the attack speed (retractions, wind-ups).")]
        public double retreatRatio = 1.0;
        [Tooltip("Below this attack speed, m/s, the fist isn't punching yet (starts the yaw window).")]
        public double startSpeed = 0.1;
        [Tooltip("Uppercut if up >= this x horizontal (forward + across) attack speed.")]
        public double uppercutRatio = 1.0;
        [Tooltip("Hook if across >= this x forward attack speed.")]
        public double hookRatio = 0.8;
        [Tooltip("...or if the phone yawed this fast (rad/s, about the vertical) since the punch started...")]
        public double hookYawRate = 6.0;
        [Tooltip("...and across >= this x forward.")]
        public double hookMinAcross = 0.3;
        [Tooltip("Acceleration along the punch at onset, m/s², that counts as intensity 1.")]
        public double referenceAccel = 20.0;
        public double minIntensity = 0.5;
        public double maxIntensity = 1.5;
        [Tooltip("Re-arm once the attack speed drops below this, m/s...")]
        public double rearmSpeed = 0.3;
        [Tooltip("...and at least this long after the last punch, s (a punch rebounds off full extension ~0.2 s in).")]
        public double minInterval = 0.3;
        [Header("Naming the punch")]
        [Tooltip("When the punch type is decided. Peak is the most reliable; Onset is fastest. N cycles in play.")]
        public PunchDecision decide = PunchDecision.Peak;
        [Tooltip("Peak: give up waiting for the peak after this long, s.")]
        public double peakTimeout = 0.3;
        [Tooltip("Windup fallback: the leading attack component must be this x the next...")]
        public double dominance = 1.5;
        [Tooltip("...at attack speed of at least this, m/s...")]
        public double commitSpeed = 1.5;
        [Tooltip("...or name it by the largest component after this long, s.")]
        public double maxWait = 0.15;
        [Tooltip("Windup: seconds before onset searched for a wind-up.")]
        public double windupWindow = 0.25;
        [Tooltip("Windup: downward speed, m/s, that marks an uppercut's dip.")]
        public double windupDrop = 2.0;
        [Tooltip("Windup: outward speed, m/s, that marks a hook's swing out.")]
        public double windupOut = 1.8;

        public PunchDetectorParams Clone() => (PunchDetectorParams)MemberwiseClone();
    }

    /// <summary>A punch the detector fired, with the numbers it decided on (for debugging and tuning).</summary>
    public readonly struct DetectedPunch
    {
        /// <summary>When the punch was named (= onset for <see cref="PunchDecision.Onset"/>), and when the motion started.</summary>
        public readonly double time, startTime;
        public readonly PunchType type;
        public readonly float intensity;
        /// <summary>Attack velocity it was named by, m/s: forward (toward the camera), up, across the body.</summary>
        public readonly double forward, up, across;
        /// <summary>Peak yaw rate since the punch started, rad/s.</summary>
        public readonly double yaw;

        public DetectedPunch(double time, double startTime, PunchType type, float intensity, double forward, double up, double across, double yaw)
        {
            this.time = time; this.startTime = startTime; this.type = type; this.intensity = intensity;
            this.forward = forward; this.up = up; this.across = across; this.yaw = yaw;
        }
    }

    /// <summary>
    /// Punch onsets from the phone fist: "detect intent discretely, show motion continuously". A port of
    /// tools/cv/punch_detect.py; keep the two in step (PunchDetectorParityTests replays a recording through both).
    ///
    /// Per phone sample, in the fusion filter's camera frame (x = your right, y = up, z = toward the camera):
    /// the live fused velocity, the phone's acceleration and its rotation rate rotated into that frame.
    /// <list type="bullet">
    /// <item>Attack velocity: the parts that point where punches go (forward, up, across the body). The rest (back,
    /// down, outward) is "retreat": pulling back after a punch or winding up never fires.</item>
    /// <item>Fire when armed and attack speed ≥ onsetSpeed while accelerating along it ≥ onsetAccel, or attack speed ≥
    /// fireSpeed. On the recorded sync jabs that is a median ~50 ms after the push starts.</item>
    /// <item>Type from the attack direction at onset (mostly up: uppercut; mostly across, or across with a fast yaw:
    /// hook; else straight). Intensity from the acceleration at onset.</item>
    /// <item>Re-arm when the attack speed drops below rearmSpeed, at least minInterval after firing.</item>
    /// </list>
    /// </summary>
    public sealed class PunchDetector
    {
        public PunchDetectorParams Params { get; set; }
        public PunchHand Hand { get; set; }
        public bool Armed { get; private set; } = true;

        private double lastFire = double.NegativeInfinity;
        private double startTime = double.NaN;
        private double peakYaw;
        // a punch whose onset fired but whose type isn't decided yet (Peak / Windup)
        private bool pending;
        private double pendingStart, pendingOnset, pendingBest;
        private float pendingIntensity;
        private readonly double[] pendingV = new double[3];
        private readonly Queue<(double t, double up, double outward)> recent = new Queue<(double, double, double)>();

        /// <summary>A punch has started but its type isn't decided yet.</summary>
        public bool Deciding => pending;

        public PunchDetector(PunchDetectorParams prm, PunchHand hand) { Params = prm; Hand = hand; }

        public void Reset()
        {
            Armed = true;
            lastFire = double.NegativeInfinity;
            startTime = double.NaN;
            peakYaw = 0;
            pending = false;
            recent.Clear();
        }

        /// <summary>One phone sample: time (s), fused velocity (m/s), acceleration (m/s²), rotation rate (rad/s),
        /// all camera frame. Returns true and the punch when one fires.</summary>
        public bool Step(double t, double[] v, double[] a, double[] w, out DetectedPunch punch)
        {
            punch = default;
            var p = Params;
            double across = Hand == PunchHand.Left ? v[0] : -v[0];
            double f = Math.Max(v[2], 0), u = Math.Max(v[1], 0), s = Math.Max(across, 0);
            double rb = Math.Min(v[2], 0), ru = Math.Min(v[1], 0), rs = Math.Min(across, 0);
            double retreat = Math.Sqrt(rb * rb + ru * ru + rs * rs);
            double speed = Math.Sqrt(f * f + u * u + s * s);
            if (speed < p.startSpeed || double.IsNaN(startTime)) { startTime = t; peakYaw = 0; }
            peakYaw = Math.Max(peakYaw, Math.Abs(w[1]));
            recent.Enqueue((t, v[1], Hand == PunchHand.Left ? -v[0] : v[0]));
            while (recent.Count > 0 && t - recent.Peek().t > p.windupWindow) recent.Dequeue();
            if (pending) return Commit(t, v, out punch);
            if (!Armed)
            {
                if (speed < p.rearmSpeed && t - lastFire >= p.minInterval) Armed = true;
                return false;
            }
            // acceleration along the attack direction (the side axis signed toward "across")
            double sx = Hand == PunchHand.Left ? s : -s;
            double along = speed > 1e-9 ? (a[0] * sx + a[1] * u + a[2] * f) / speed : 0;
            if (!((speed >= p.onsetSpeed && along >= p.onsetAccel) || speed >= p.fireSpeed)) return false;
            if (retreat > p.retreatRatio * speed) return false;
            Armed = false;
            lastFire = t;
            double intensity = Math.Min(Math.Max(along / p.referenceAccel, p.minIntensity), p.maxIntensity);
            if (p.decide == PunchDecision.Windup)
            {
                double drop = double.NegativeInfinity, swing = double.NegativeInfinity;
                foreach (var r in recent) { drop = Math.Max(drop, -r.up); swing = Math.Max(swing, r.outward); }
                if (drop >= p.windupDrop || swing >= p.windupOut)
                {
                    punch = new DetectedPunch(t, startTime, drop >= p.windupDrop ? PunchType.Uppercut : PunchType.Hook,
                        (float)intensity, f, u, s, peakYaw);
                    return true;
                }
            }
            if (p.decide != PunchDecision.Onset)
            {
                pending = true;
                pendingStart = startTime; pendingOnset = t; pendingBest = 0; pendingIntensity = (float)intensity;
                return Commit(t, v, out punch);
            }
            double horizontal = Math.Sqrt(f * f + s * s);
            PunchType type;
            if (u >= p.uppercutRatio * horizontal) type = PunchType.Uppercut;
            else if (s >= p.hookRatio * f || (peakYaw >= p.hookYawRate && s >= p.hookMinAcross * f)) type = PunchType.Hook;
            else type = PunchType.Straight;
            punch = new DetectedPunch(t, startTime, type, (float)intensity, f, u, s, peakYaw);
            return true;
        }

        /// <summary>Peak / Windup: name the pending punch once it's clear (punch_detect.py's commit).</summary>
        private bool Commit(double t, double[] v, out DetectedPunch punch)
        {
            punch = default;
            var p = Params;
            double f, u, s, speed;
            Split(v, out f, out u, out s);
            speed = Math.Sqrt(f * f + u * u + s * s);
            if (p.decide == PunchDecision.Peak)
            {
                // the first sample slower than the best so far is just past the peak
                if (speed >= pendingBest && t - pendingOnset < p.peakTimeout)
                {
                    pendingBest = speed;
                    Array.Copy(v, pendingV, 3);
                    return false;
                }
                Split(pendingV, out f, out u, out s);
                speed = Math.Sqrt(f * f + u * u + s * s);
            }
            // largest component; ties as Python's reverse sort by name: uppercut, straight, hook
            PunchType type = PunchType.Uppercut; double top = u, second = Math.Max(f, s);
            if (f > top) { type = PunchType.Straight; top = f; second = Math.Max(u, s); }
            if (s > top) { type = PunchType.Hook; top = s; second = Math.Max(u, f); }
            bool clear = speed >= p.commitSpeed && top >= p.dominance * second;
            if (p.decide != PunchDecision.Peak && !clear && t - pendingOnset < p.maxWait) return false;
            pending = false;
            lastFire = t;
            punch = new DetectedPunch(t, pendingStart, type, pendingIntensity, f, u, s, peakYaw);
            return true;
        }

        private void Split(double[] v, out double f, out double u, out double s)
        {
            double across = Hand == PunchHand.Left ? v[0] : -v[0];
            f = Math.Max(v[2], 0); u = Math.Max(v[1], 0); s = Math.Max(across, 0);
        }
    }
}
