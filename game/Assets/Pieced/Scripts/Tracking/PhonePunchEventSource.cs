using System;
using Pieced.Input;
using UnityEngine;

namespace Pieced.Tracking
{
    /// <summary>
    /// Punch events for the fist holding the phone, from <see cref="PunchDetector"/> on the fused tracking
    /// (<see cref="PhoneFistFusion"/>). Only works once the phone fist is calibrated (C); until then the placeholder
    /// <see cref="PhoneMotionPunchDetector"/> still throws straights on acceleration spikes in scripted mode.
    /// </summary>
    public sealed class PhonePunchEventSource : MonoBehaviour, IPunchEventSource
    {
        [SerializeField] private PhoneFistFusion fusion;
        [Tooltip("Detection thresholds; defaults match tools/cv/punch_detect.py.")]
        [SerializeField] private PunchDetectorParams detection = new PunchDetectorParams();
        [SerializeField] private bool logPunches = true;

        public event Action<PunchEvent> PunchPerformed;
        /// <summary>The same punches with the detector's numbers (attack velocity, yaw), for HUDs and tuning.</summary>
        public event Action<DetectedPunch> Detected;

        public DetectedPunch? LastPunch { get; private set; }
        public int Count { get; private set; }
        public PunchDetectorParams Detection => detection;

        private PunchDetector detector;

        /// <summary>Use this fusion (subscribes if enabled).</summary>
        public void Attach(PhoneFistFusion phoneFusion)
        {
            if (fusion == phoneFusion) return;
            if (fusion != null) fusion.Fused -= OnFused;
            fusion = phoneFusion;
            if (isActiveAndEnabled && fusion != null) { fusion.Fused -= OnFused; fusion.Fused += OnFused; }
        }

        private void OnEnable() { if (fusion != null) { fusion.Fused -= OnFused; fusion.Fused += OnFused; } }
        private void OnDisable() { if (fusion != null) fusion.Fused -= OnFused; }

        private void OnFused(FusedPhoneSample s)
        {
            var hand = fusion.PhoneHand;
            if (detector == null || detector.Hand != hand) detector = new PunchDetector(detection, hand);
            detector.Params = detection; // live inspector tweaks
            var v = new[] { s.state[3], s.state[4], s.state[5] };
            if (!detector.Step(s.time, v, s.acceleration, s.rotationRate, out var punch)) return;
            LastPunch = punch;
            Count++;
            if (logPunches)
                Debug.Log($"[PhonePunch] {hand} {punch.type} intensity {punch.intensity:0.00} " +
                          $"({(punch.time - punch.startTime) * 1000:0} ms in; attack fwd {punch.forward:0.00} up {punch.up:0.00} " +
                          $"across {punch.across:0.00} m/s, yaw {punch.yaw:0.0} rad/s)");
            Detected?.Invoke(punch);
            PunchPerformed?.Invoke(new PunchEvent(hand, punch.type, punch.intensity, Time.realtimeSinceStartupAsDouble));
        }
    }
}
