using System;
using System.Collections.Generic;
using Pieced.Input;
using Pieced.Networking;
using UnityEngine;

namespace Pieced.Tracking
{
    /// <summary>One phone sample in the fusion filter's camera frame (x = your right, y = up, z = toward the camera).</summary>
    public readonly struct FusedPhoneSample
    {
        /// <summary>Phone sample time on the local clock, s.</summary>
        public readonly double time;
        /// <summary>Live filter state: position relative to guard (m), then velocity (m/s).</summary>
        public readonly double[] state;
        /// <summary>The phone's true acceleration (m/s²) and rotation rate (rad/s), rotated into the camera frame.</summary>
        public readonly double[] acceleration, rotationRate;

        public FusedPhoneSample(double time, double[] state, double[] acceleration, double[] rotationRate)
        {
            this.time = time; this.state = state; this.acceleration = acceleration; this.rotationRate = rotationRate;
        }
    }

    /// <summary>
    /// Tracks one fist holding a phone by fusing the phone's motion (100 Hz) with the camera's wrist pixel (30 Hz):
    /// the live version of tools/cv/fusion.py (see <see cref="FistFusionRunner"/>). Unlike camera-only tracking it
    /// gets depth (toward the camera) from the phone, so punches reach their real length.
    ///
    /// Needs a one-time calibration (<see cref="BeginCalibration"/>, the C key via <see cref="PoseHandDriver"/>):
    ///   1. hold guard still (1 s): where the wrist sits in the image, and how far you are from the camera
    ///   2. slide the phone fist side to side (4 s): which way the camera faces in the phone's compass frame
    /// <see cref="Offset"/> is then the fist's position relative to guard, in metres: x = your right, y = up,
    /// z = toward the camera.
    ///
    /// Each instance follows one hand and one phone (<see cref="Bind"/>); with two phones, use one per hand
    /// (<see cref="PoseHandDriver"/> hands out phones as they connect).
    /// </summary>
    public sealed class PhoneFistFusion : MonoBehaviour
    {
        [SerializeField] private MotionStreamServer server;
        [Tooltip("The hand holding this phone.")]
        [SerializeField] private PunchHand phoneHand = PunchHand.Right;
        [Tooltip("Filter settings; defaults match tools/cv/fusion.py. Camera geometry is set by calibration.")]
        [SerializeField] private FistFusionParams filterSettings = new FistFusionParams();
        [Header("Camera (tools/cv/live_pose.py)")]
        [SerializeField] private Vector2 imageSize = new Vector2(1280, 720);
        [Tooltip("Horizontal field of view, degrees (Logitech C920: ~70).")]
        [SerializeField] private float horizontalFov = 70.4f;
        [Tooltip("How long after the camera captures a frame the CV client reads it (measured: ~80 ms).")]
        [SerializeField] private float cameraLag = 0.08f;
        [Tooltip("Fastest time from frame read to its pose arriving here (inference + network).")]
        [SerializeField] private float minPoseDelay = 0.02f;
        [Header("You")]
        [Tooltip("Shoulder width, m; sets your distance from the camera.")]
        [SerializeField] private float shoulderWidth = 0.39f;
        [SerializeField] private float guardInFrontOfShoulders = 0.30f;
        [Header("Calibration")]
        [SerializeField] private float guardHoldTime = 1f;
        [SerializeField] private float slideTime = 4f;
        [Tooltip("Tracking stops if no phone sample arrives for this long.")]
        [SerializeField] private float staleAfter = 0.5f;

        private enum Phase { Uncalibrated, HoldGuard, Slide, Tracking }

        private Phase phase = Phase.Uncalibrated;
    private int phoneId = -1;
    private string phoneName = "";
        private double phaseStart;
        private FistFusionRunner runner;
        private readonly StillDetector still = new StillDetector();
        private double phoneOffset = double.PositiveInfinity, poseOffset = double.PositiveInfinity; // sender → local clock
        private double lastPhoneLocal = double.NegativeInfinity, lastPoseLocal = double.NegativeInfinity;
        private double gravityErrorDirect, gravityErrorInverse;
        private bool attitudeInverse;
        private double sideX = 1, sideY;
        private string note = "";

        // calibration samples
        private readonly List<Vector2> guardWrist = new List<Vector2>();
        private readonly List<float> guardShoulders = new List<float>();
        private readonly List<(double t, double vx, double vy)> phoneVelocity = new List<(double, double, double)>();
        private readonly List<(double t, double u)> slideWrist = new List<(double, double)>();
        private double leakyVx, leakyVy, lastPhoneT = double.NaN;

        public PunchHand PhoneHand { get => phoneHand; set { if (value != phoneHand) { phoneHand = value; Uncalibrate("Phone hand changed"); } } }
        public bool IsTracking => phase == Phase.Tracking && runner != null &&
                                  Time.realtimeSinceStartupAsDouble - lastPhoneLocal < staleAfter;
        public bool IsCalibrating => phase == Phase.HoldGuard || phase == Phase.Slide;
        public bool PhoneConnected => phoneId >= 0 && Time.realtimeSinceStartupAsDouble - lastPhoneLocal < staleAfter;
    /// <summary>Stream client id of the phone this fist follows; -1 if none.</summary>
    public int PhoneId => phoneId;
    public string PhoneName => phoneName;
        /// <summary>Fist position relative to guard, metres, game axes (x = your right, y = up, z = toward the camera).</summary>
        public Vector3 Offset => runner == null ? Vector3.zero : new Vector3((float)runner.State[0], (float)runner.State[1], (float)runner.State[2]);
        public bool AtGuard => runner != null && runner.NearGuard;
        public FistFusionRunner Runner => runner;
        /// <summary>Every phone sample once calibrated, after the filter has taken it (feeds <see cref="PunchDetector"/>).</summary>
        public event Action<FusedPhoneSample> Fused;

        public string Status
        {
            get
            {
                string hand = phoneHand == PunchHand.Left ? "Left" : "Right";
                if (phoneId < 0) return $"{hand} fist: camera only (no phone)";
                hand += $" fist, phone '{phoneName}'";
                switch (phase)
                {
                    case Phase.HoldGuard: return $"{hand}: HOLD GUARD STILL...";
                    case Phase.Slide: return $"{hand}: SLIDE YOUR FIST SIDE TO SIDE ({Math.Max(0, slideTime - (Time.realtimeSinceStartupAsDouble - phaseStart)):0.0} s)";
                    case Phase.Tracking:
                        return IsTracking
                            ? $"{hand}: fused, depth {Offset.z * 100:+0;-0} cm{(AtGuard ? " (guard)" : "")}"
                            : $"{hand}: waiting for the phone (camera only)";
                    default:
                        return !PhoneConnected ? $"{hand}: waiting for the phone (camera only)"
                             : $"{hand}: press C in guard to calibrate{note}";
                }
            }
        }

        /// <summary>Use this server (subscribes if enabled).</summary>
        public void Attach(MotionStreamServer motionServer)
        {
            if (server == motionServer) return;
            Unsubscribe();
            server = motionServer;
            if (isActiveAndEnabled) Subscribe();
        }

        /// <summary>Follow this stream client's phone (or none, with -1). A different phone needs calibrating again.</summary>
        public void Bind(int clientId, string name = "")
        {
            phoneName = name ?? "";
            if (clientId == phoneId) return;
            phoneId = clientId;
            // the clock offset, attitude convention and still detector all belong to the old phone
            phoneOffset = double.PositiveInfinity;
            lastPhoneLocal = double.NegativeInfinity;
            gravityErrorDirect = gravityErrorInverse = 0;
            attitudeInverse = false;
            still.Reset();
            leakyVx = leakyVy = 0; lastPhoneT = double.NaN;
            if (clientId < 0) { phase = Phase.Uncalibrated; runner = null; note = ""; }
            else Uncalibrate("new phone");
        }

        /// <summary>Start calibrating: hold guard, then slide. Needs the phone and the camera.</summary>
        public void BeginCalibration()
        {
            if (!PhoneConnected) { note = " (no phone yet)"; return; }
            guardWrist.Clear(); guardShoulders.Clear();
            SetPhase(Phase.HoldGuard);
        }

        private void OnEnable() => Subscribe();
        private void OnDisable() => Unsubscribe();

        private void Subscribe()
        {
            if (server == null) return;
            server.SampleReceived -= OnPhone; server.PoseReceived -= OnPose;
            server.SampleReceived += OnPhone; server.PoseReceived += OnPose;
        }

        private void Unsubscribe()
        {
            if (server == null) return;
            server.SampleReceived -= OnPhone; server.PoseReceived -= OnPose;
        }

        private void SetPhase(Phase p) { phase = p; phaseStart = Time.realtimeSinceStartupAsDouble; }

        private void Uncalibrate(string why)
        {
            phase = Phase.Uncalibrated;
            runner = null;
            note = $" ({why})";
        }

        private void OnPhone(MotionSample s)
        {
            if (s.role != "phone" || s.clientId != phoneId) return;
            lastPhoneLocal = s.receivedTime;
            phoneOffset = Math.Min(phoneOffset, s.receivedTime - s.deviceTime); // fastest sample ≈ no network delay
            double t = s.deviceTime + phoneOffset;

            var g = s.gravity;
            if (g.sqrMagnitude > 0.25f)
            {
                gravityErrorDirect += PhoneInputs.GravityError(PhoneInputs.Rotation(s.attitude.x, s.attitude.y, s.attitude.z, s.attitude.w), g.x, g.y, g.z);
                gravityErrorInverse += PhoneInputs.GravityError(PhoneInputs.Rotation(s.attitude.x, s.attitude.y, s.attitude.z, s.attitude.w, true), g.x, g.y, g.z);
                attitudeInverse = gravityErrorInverse < gravityErrorDirect;
            }
            var R = PhoneInputs.Rotation(s.attitude.x, s.attitude.y, s.attitude.z, s.attitude.w, attitudeInverse);
            var a = PhoneInputs.DeviceAcceleration(s.userAcceleration.x, s.userAcceleration.y, s.userAcceleration.z);
            var u = s.userAcceleration; var w = s.rotationRate;
            bool isStill = still.Add(filterSettings, u.x, u.y, u.z, w.x, w.y, w.z);

            // horizontal velocity in CoreMotion's world frame, leaky so it shows each motion without drift (heading)
            double dt = double.IsNaN(lastPhoneT) ? 0 : Math.Min(Math.Max(s.deviceTime - lastPhoneT, 0), 0.05);
            lastPhoneT = s.deviceTime;
            double decay = Math.Exp(-dt / 0.4);
            leakyVx = leakyVx * decay + (R[0, 0] * a[0] + R[0, 1] * a[1] + R[0, 2] * a[2]) * dt;
            leakyVy = leakyVy * decay + (R[1, 0] * a[0] + R[1, 1] * a[1] + R[1, 2] * a[2]) * dt;
            if (phase == Phase.Slide)
            {
                phoneVelocity.Add((t, leakyVx, leakyVy));
                if (Time.realtimeSinceStartupAsDouble - phaseStart >= slideTime) FinishSlide();
            }

            if (runner == null) return;
            var M = PhoneInputs.ToCamera(R, sideX, sideY);
            runner.AddPhone(t, a, M, isStill);
            Fused?.Invoke(new FusedPhoneSample(t, (double[])runner.State.Clone(), Mat.Mul(M, a), Mat.Mul(M, new double[] { w.x, w.y, w.z })));
        }

        private void OnPose(PoseSample pose)
        {
            if (pose.image == null) return;
            lastPoseLocal = pose.receivedTime;
            poseOffset = Math.Min(poseOffset, pose.receivedTime - pose.captureTime);
            // CV client clock → local, then back from when the frame was read to when it was captured
            double capture = pose.captureTime + poseOffset - minPoseDelay - cameraLag;
            int wi = phoneHand == PunchHand.Left ? PoseSample.LeftWrist : PoseSample.RightWrist;
            var wrist = Vector2.Scale(pose.image[wi], imageSize);
            var shoulders = Vector2.Scale(pose.image[PoseSample.LeftShoulder] - pose.image[PoseSample.RightShoulder], imageSize).magnitude;

            switch (phase)
            {
                case Phase.HoldGuard:
                    guardWrist.Add(wrist); guardShoulders.Add(shoulders);
                    if (Time.realtimeSinceStartupAsDouble - phaseStart >= guardHoldTime) FinishGuard();
                    break;
                case Phase.Slide:
                    slideWrist.Add((capture, wrist.x));
                    break;
                case Phase.Tracking:
                    runner?.AddCamera(capture, wrist.x, wrist.y);
                    break;
            }
        }

        private void FinishGuard()
        {
            if (guardWrist.Count < 10) { Uncalibrate("camera didn't see you; try again"); return; }
            phoneVelocity.Clear(); slideWrist.Clear();
            SetPhase(Phase.Slide);
        }

        private void FinishSlide()
        {
            // the slide's main direction in the phone's horizontal plane = the camera's sideways axis
            double sxx = 0, sxy = 0, syy = 0;
            foreach (var (_, vx, vy) in phoneVelocity) { sxx += vx * vx; sxy += vx * vy; syy += vy * vy; }
            int n = Math.Max(phoneVelocity.Count, 1);
            double angle = 0.5 * Math.Atan2(2 * sxy, sxx - syy);
            double ax = Math.Cos(angle), ay = Math.Sin(angle);
            double tr = (sxx + syy) / n, det = (sxx * syy - sxy * sxy) / (n * (double)n);
            double l1 = tr / 2 + Math.Sqrt(Math.Max(tr * tr / 4 - det, 0)), l2 = tr - l1;
            // thresholds from the recorded calib_slide steps: 0.09-0.13 m/s rms along the slide, 2-6x straighter than wide
            if (Math.Sqrt(l1) < 0.06) { Uncalibrate("slide wasn't fast or wide enough; try again"); return; }
            if (l2 > l1 / 2) { Uncalibrate("slide wasn't straight side to side; try again"); return; }

            // sign: sliding to your right moves the wrist LEFT in the image
            double agree = 0;
            for (int i = 1; i < slideWrist.Count; i++)
            {
                double dtc = slideWrist[i].t - slideWrist[i - 1].t;
                if (dtc <= 0) continue;
                double camSide = -(slideWrist[i].u - slideWrist[i - 1].u) / dtc;
                var (vx, vy) = PhoneVelocityAt(slideWrist[i].t);
                agree += (vx * ax + vy * ay) * camSide;
            }
            if (agree < 0) { ax = -ax; ay = -ay; }
            sideX = ax; sideY = ay;

            var prm = filterSettings.Clone();
            prm.fx = imageSize.x / 2 / Math.Tan(horizontalFov * Math.PI / 360);
            prm.cx = imageSize.x / 2; prm.cy = imageSize.y / 2;
            prm.guardU = Median(guardWrist, v => v.x); prm.guardV = Median(guardWrist, v => v.y);
            double shoulderPx = Median(guardShoulders, v => v);
            prm.guardZ = Math.Max(prm.fx * shoulderWidth / shoulderPx - guardInFrontOfShoulders, 0.5);
            runner = new FistFusionRunner(prm);
            still.Reset();
            note = "";
            SetPhase(Phase.Tracking);
            Debug.Log($"[PhoneFistFusion] Calibrated {phoneHand} hand (phone #{phoneId} '{phoneName}'): guard pixel ({prm.guardU:0}, {prm.guardV:0}), guard " +
                      $"{prm.guardZ:0.00} m from the camera, heading ({sideX:0.00}, {sideY:0.00}), slide straightness {l1 / Math.Max(l2, 1e-9):0}x");
        }

        private (double vx, double vy) PhoneVelocityAt(double t)
        {
            for (int i = phoneVelocity.Count - 1; i >= 0; i--)
                if (phoneVelocity[i].t <= t) return (phoneVelocity[i].vx, phoneVelocity[i].vy);
            return phoneVelocity.Count > 0 ? (phoneVelocity[0].vx, phoneVelocity[0].vy) : (0, 0);
        }

        private static double Median<T>(List<T> items, Func<T, double> f)
        {
            var v = new double[items.Count];
            for (int i = 0; i < v.Length; i++) v[i] = f(items[i]);
            Array.Sort(v);
            return v.Length == 0 ? double.NaN : v.Length % 2 == 1 ? v[v.Length / 2] : (v[v.Length / 2 - 1] + v[v.Length / 2]) / 2;
        }
    }
}
