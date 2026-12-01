using System;
using Pieced.Input;
using UnityEngine;

namespace Pieced.Tracking
{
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

        public PunchDetectorParams Clone() => (PunchDetectorParams)MemberwiseClone();
    }

    /// <summary>A punch the detector fired, with the numbers it decided on (for debugging and tuning).</summary>
    public readonly struct DetectedPunch
    {
        public readonly double time, startTime;
        public readonly PunchType type;
        public readonly float intensity;
        /// <summary>Attack velocity at onset, m/s: forward (toward the camera), up, across the body.</summary>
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

        public PunchDetector(PunchDetectorParams prm, PunchHand hand) { Params = prm; Hand = hand; }

        public void Reset()
        {
            Armed = true;
            lastFire = double.NegativeInfinity;
            startTime = double.NaN;
            peakYaw = 0;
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
            double horizontal = Math.Sqrt(f * f + s * s);
            PunchType type;
            if (u >= p.uppercutRatio * horizontal) type = PunchType.Uppercut;
            else if (s >= p.hookRatio * f || (peakYaw >= p.hookYawRate && s >= p.hookMinAcross * f)) type = PunchType.Hook;
            else type = PunchType.Straight;
            double intensity = Math.Min(Math.Max(along / p.referenceAccel, p.minIntensity), p.maxIntensity);
            punch = new DetectedPunch(t, startTime, type, (float)intensity, f, u, s, peakYaw);
            return true;
        }
    }
}
