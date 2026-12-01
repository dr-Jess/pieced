using Pieced.Environment;
using Pieced.Gameplay;
using Pieced.Input;
using Pieced.Networking;
using Pieced.Player;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Pieced.Tracking
{
    /// <summary>
    /// Drives both tracked hands from the CV client's MediaPipe pose (tools/cv/live_pose.py). Each wrist is
    /// placed relative to its own shoulder, so stepping around doesn't move the hands. The first pose received
    /// is taken as your guard (press C to recalibrate while holding guard): that wrist position maps onto the
    /// scene's guard pose and movement from there is scaled by <see cref="gain"/>. MediaPipe badly under-reads
    /// motion toward the camera, so depth is multiplied (2.5x by default; [ and ] adjust it live).
    ///
    /// The fist holding the phone switches to <see cref="PhoneFistFusion"/> (phone + camera, real depth) once it's
    /// calibrated: press C in guard with the phone streaming, then slide that fist side to side. H switches which
    /// hand holds the phone. Until then, and whenever the phone drops out, it's camera-only like the other hand.
    ///
    /// While pose data is arriving, the scripted punch controllers are disabled so they don't fight over the
    /// targets; they come back if the CV client stops. The physics gloves keep chasing the targets as before.
    /// Show the tracked (bare) fists with F1.
    ///
    /// Gameplay on top of tracking (all added at runtime if the scene doesn't have them):
    /// <see cref="PhonePunchEventSource"/> turns the fused phone fist's motion into punch events,
    /// <see cref="HybridPunchDriver"/> plays each punch event as an authored path from the tracked hand (M toggles
    /// back to pure physics), <see cref="HeadDodgeTracker"/> reads head slips and ducks (C also sets its neutral), and
    /// a DRAFT <see cref="TelegraphedOpponent"/> (O) calls incoming punches to slip, duck or block.
    /// </summary>
    [DefaultExecutionOrder(-10)] // move the tracked hands before the gloves chase them
    public sealed class PoseHandDriver : MonoBehaviour
    {
        [SerializeField] private MotionStreamServer server;
        [SerializeField] private Transform leftTarget, rightTarget;
        [SerializeField] private Transform leftGuard, rightGuard;
        [SerializeField] private PlayerPunchController leftController, rightController;
        [Tooltip("Game metres per MediaPipe metre: x sideways, y up, z forward. MediaPipe under-reads depth, so z > 1.")]
        [SerializeField] private Vector3 gain = new Vector3(1f, 1f, 2.5f);
        [Tooltip("Ignore a wrist the model is less sure about than this, keeping its last position.")]
        [SerializeField] private float minVisibility = 0.5f;
        [Tooltip("Hand control goes back to the scripted punches if no pose arrives for this long.")]
        [SerializeField] private float staleAfter = 0.5f;
        [Tooltip("Pose frames arrive at ~30 Hz; the target glides to each new one over this time so the physics " +
                 "gloves see smooth motion instead of 30 Hz jumps (adds about half this in latency).")]
        [SerializeField] private float glideTime = 1f / 30f;
        [SerializeField] private bool showStatus = true;
        [Tooltip("Phone + camera tracking for the fist holding the phone (added at runtime if empty).")]
        [SerializeField] private PhoneFistFusion phoneFusion;
        [Tooltip("Game metres per real metre for the fused (phone) fist: x sideways, y up, z forward.")]
        [SerializeField] private Vector3 fusedGain = Vector3.one;
        [Header("Gameplay (added at runtime if empty)")]
        [Tooltip("Punch events from the fused phone fist.")]
        [SerializeField] private PhonePunchEventSource phonePunches;
        [Tooltip("Plays punch events as authored paths from the tracked hands (hybrid mode).")]
        [SerializeField] private HybridPunchDriver hybrid;
        [Tooltip("Head slips and ducks from the camera.")]
        [SerializeField] private HeadDodgeTracker head;
        [Tooltip("DRAFT telegraphed opponent (O starts it) to practise dodges and blocks.")]
        [SerializeField] private TelegraphedOpponent opponent;

        private struct Hand
        {
            public Transform target, guard;
            public PlayerPunchController controller;
            public int shoulder, wrist;
            public Vector3 neutral;   // wrist - shoulder (game axes) at guard calibration
            public Vector3 from, to;  // glide between pose frames, in the target's parent space
            public Vector3 tracked;   // last tracked position (before any hybrid punch blending)
        }

        private Hand[] hands;
        private bool calibrated, driving, calibrateNext;
        private double lastPoseTime = double.NegativeInfinity;
        private float glideStart;
        private long poses;
        private InputAction calibrateAction, depthUpAction, depthDownAction, phoneHandAction;
        private GUIStyle style;

        public bool IsDriving => driving;
        public PhoneFistFusion PhoneFusion => phoneFusion;
        public PhonePunchEventSource PhonePunches => phonePunches;
        public HybridPunchDriver Hybrid => hybrid;
        public HeadDodgeTracker Head => head;
        private int PhoneHandIndex => phoneFusion != null && phoneFusion.PhoneHand == PunchHand.Left ? 0 : 1;
        private bool Fused(int i) => phoneFusion != null && phoneFusion.IsTracking && i == PhoneHandIndex;

        private void Awake()
        {
            hands = new[]
            {
                new Hand { target = leftTarget, guard = leftGuard, controller = leftController,
                           shoulder = PoseSample.LeftShoulder, wrist = PoseSample.LeftWrist },
                new Hand { target = rightTarget, guard = rightGuard, controller = rightController,
                           shoulder = PoseSample.RightShoulder, wrist = PoseSample.RightWrist },
            };
            calibrateAction = new InputAction("Calibrate Guard", InputActionType.Button, "<Keyboard>/c");
            calibrateAction.performed += _ =>
            {
                calibrateNext = true;
                if (head != null) head.Calibrate();
                if (phoneFusion != null && phoneFusion.PhoneConnected) phoneFusion.BeginCalibration();
            };
            phoneHandAction = new InputAction("Switch Phone Hand", InputActionType.Button, "<Keyboard>/h");
            phoneHandAction.performed += _ =>
            {
                if (phoneFusion != null)
                    phoneFusion.PhoneHand = phoneFusion.PhoneHand == PunchHand.Left ? PunchHand.Right : PunchHand.Left;
            };
            if (phoneFusion == null) phoneFusion = GetComponent<PhoneFistFusion>();
            if (phoneFusion == null) phoneFusion = gameObject.AddComponent<PhoneFistFusion>();
            phoneFusion.Attach(server);
            AddGameplay();
            depthUpAction = new InputAction("Depth Gain Up", InputActionType.Button, "<Keyboard>/rightBracket");
            depthUpAction.performed += _ => gain.z = Mathf.Min(gain.z + 0.25f, 6f);
            depthDownAction = new InputAction("Depth Gain Down", InputActionType.Button, "<Keyboard>/leftBracket");
            depthDownAction.performed += _ => gain.z = Mathf.Max(gain.z - 0.25f, 0.25f);
        }

        private void OnEnable()
        {
            calibrateAction.Enable(); depthUpAction.Enable(); depthDownAction.Enable(); phoneHandAction.Enable();
            if (server != null) server.PoseReceived += OnPose;
        }

        private void OnDisable()
        {
            calibrateAction.Disable(); depthUpAction.Disable(); depthDownAction.Disable(); phoneHandAction.Disable();
            if (server != null) server.PoseReceived -= OnPose;
            SetDriving(false);
        }

        private void OnDestroy()
        {
            calibrateAction?.Dispose(); depthUpAction?.Dispose(); depthDownAction?.Dispose(); phoneHandAction?.Dispose();
        }

        private void AddGameplay()
        {
            if (phonePunches == null) phonePunches = GetComponent<PhonePunchEventSource>();
            if (phonePunches == null) phonePunches = gameObject.AddComponent<PhonePunchEventSource>();
            phonePunches.Attach(phoneFusion);
            if (head == null) head = GetComponent<HeadDodgeTracker>();
            if (head == null) head = gameObject.AddComponent<HeadDodgeTracker>();
            head.Attach(server);
            var space = leftTarget != null ? leftTarget.parent : null;
            head.SetSwayTarget(space);
            if (hybrid == null) hybrid = GetComponent<HybridPunchDriver>();
            if (hybrid == null)
            {
                // the scene's keyboard / demo sources live on this object; the old acceleration-spike placeholder
                // (PhoneMotionPunchDetector) is left out: the fused detector replaces it while tracking
                hybrid = gameObject.AddComponent<HybridPunchDriver>();
                hybrid.Configure(new MonoBehaviour[] { GetComponent<KeyboardInputProvider>(), GetComponent<DemoComboInputProvider>(), phonePunches },
                                 space, FindAnyObjectByType<PunchingBag>());
            }
            if (opponent == null) opponent = GetComponent<TelegraphedOpponent>();
            if (opponent == null) opponent = gameObject.AddComponent<TelegraphedOpponent>();
            opponent.Configure(head, leftTarget, rightTarget, leftGuard, rightGuard);
        }

        /// <summary>MediaPipe world axes (+x your left, +y down, -z toward camera) to game camera axes.</summary>
        private static Vector3 ToGame(Vector3 v) => new Vector3(-v.x, -v.y, -v.z);

        private void OnPose(PoseSample pose)
        {
            poses++;
            lastPoseTime = Time.realtimeSinceStartupAsDouble;
            if (!calibrated || calibrateNext)
            {
                for (int i = 0; i < hands.Length; i++)
                    hands[i].neutral = ToGame(pose.world[hands[i].wrist] - pose.world[hands[i].shoulder]);
                calibrated = true;
                calibrateNext = false;
            }
            SetDriving(true);
            for (int i = 0; i < hands.Length; i++)
            {
                ref var hand = ref hands[i];
                if (hand.target == null || hand.guard == null) continue;
                hand.from = hand.tracked;
                if (pose.visibility[hand.wrist] < minVisibility)
                {
                    hand.to = hand.from; // keep the last trusted position
                    continue;
                }
                var offset = ToGame(pose.world[hand.wrist] - pose.world[hand.shoulder]) - hand.neutral;
                hand.to = hand.guard.localPosition + Vector3.Scale(gain, offset);
            }
            glideStart = Time.time;
        }

        private void FixedUpdate()
        {
            if (driving && Time.realtimeSinceStartupAsDouble - lastPoseTime > staleAfter) SetDriving(false);
            if (!driving) return;
            float t = glideTime > 0f ? Mathf.Clamp01((Time.time - glideStart) / glideTime) : 1f;
            for (int i = 0; i < hands.Length; i++)
            {
                ref var hand = ref hands[i];
                if (hand.target == null) continue;
                if (Fused(i))
                {
                    // phone + camera: updated at the phone's 100 Hz, no gliding needed
                    hand.tracked = hand.to = hand.guard.localPosition + Vector3.Scale(fusedGain, phoneFusion.Offset);
                    hand.from = hand.to;
                }
                else hand.tracked = Vector3.Lerp(hand.from, hand.to, t);
                var position = hand.tracked;
                var rotation = hand.guard.localRotation;
                if (hybrid != null && hybrid.isActiveAndEnabled) hybrid.Blend(i == 0 ? PunchHand.Left : PunchHand.Right, ref position, ref rotation);
                hand.target.localPosition = position;
                hand.target.localRotation = rotation;
            }
        }

        private void SetDriving(bool value)
        {
            if (driving == value || hands == null) return;
            driving = value;
            if (hybrid != null) { hybrid.TrackingActive = value; hybrid.ResetAll(); }
            for (int i = 0; i < hands.Length; i++)
            {
                ref var hand = ref hands[i];
                if (hand.target != null) hand.from = hand.to = hand.tracked = hand.target.localPosition;
                if (hand.controller == null) continue;
                hand.controller.enabled = !value;          // scripted punches would fight over the target
                if (!value) hand.controller.ResetPunch();  // back to guard when the CV client stops
            }
        }

        private void OnGUI()
        {
            if (!showStatus) return;
            style ??= new GUIStyle(GUI.skin.label) { fontSize = 14, normal = { textColor = Color.white } };
            string text = driving
                ? $"Hands: camera pose ({poses} frames). Depth gain {gain.z:0.00}x ([ / ] to change). " +
                  "C = recalibrate guard. F1 = show tracked fists"
                : "Hands: scripted (keyboard). Start tools/cv/live_pose.py to track your arms.";
            if (phoneFusion != null && (driving || phoneFusion.PhoneConnected)) text += "\n" + phoneFusion.Status;
            if (driving && phonePunches != null && phonePunches.LastPunch.HasValue)
            {
                var p = phonePunches.LastPunch.Value;
                text += $"\nPhone punches: {phonePunches.Count}, last {p.type} x{p.intensity:0.0} ({(p.time - p.startTime) * 1000:0} ms in)";
            }
            if (driving && head != null) text += "\n" + head.Status;
            var size = style.CalcSize(new GUIContent(text));
            var rect = new Rect(Screen.width - size.x - 12, Screen.height - size.y - 12, size.x + 4, size.y + 4);
            GUI.color = new Color(0, 0, 0, 0.55f);
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = Color.white;
            GUI.Label(new Rect(rect.x + 2, rect.y + 2, size.x, size.y), text, style);
        }
    }
}
