using System;
using Pieced.Input;
using Pieced.Networking;
using Pieced.Player;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Serialization;

namespace Pieced.Tracking
{
    /// <summary>
    /// Drives both tracked hands from the CV client's MediaPipe pose (tools/cv/live_pose.py). Each wrist is
    /// placed relative to its own shoulder, so stepping around doesn't move the hands. The first pose received
    /// is taken as your guard (press C to recalibrate while holding guard): that wrist position maps onto the
    /// scene's guard pose and movement from there is scaled by <see cref="gain"/>. MediaPipe badly under-reads
    /// motion toward the camera, so depth is multiplied (2.5x by default; [ and ] adjust it live).
    ///
    /// A fist holding a phone switches to <see cref="PhoneFistFusion"/> (phone + camera, real depth) once it's
    /// calibrated: press C in guard with the phone(s) streaming, then slide the phone fist(s) side to side. Up to two
    /// phones, one per hand: the first to connect goes to <see cref="firstPhoneHand"/>, the second to the other hand,
    /// and H swaps them (or moves a lone phone to the other hand). A fist without a phone, or whose phone drops out,
    /// is camera-only.
    ///
    /// Discrete punches (default; M toggles): each phone fist runs <see cref="PunchDetector"/> (via
    /// <see cref="PhonePunchEventSource"/>). When it detects a punch, that hand's <see cref="PlayerPunchController"/>
    /// throws the scripted punch of that type from wherever the hand is, so it always reaches the bag, then the hand
    /// blends back to tracking. With M off, the phone fist just follows the fused tracking (real reach).
    ///
    /// While pose data is arriving the controllers ignore their usual sources (keyboard, demo); they come back if
    /// the CV client stops. The physics gloves keep chasing the targets as before.
    /// Show the tracked (bare) fists with F1.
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
        [Tooltip("Seconds between pressing C and calibrating, to get from the keyboard into guard.")]
        [SerializeField] private float calibrationDelay = 3f;
        [SerializeField] private bool showStatus = true;
        [Tooltip("Phone + camera tracking per fist (added at runtime if empty).")]
        [SerializeField] private PhoneFistFusion leftPhone;
        [FormerlySerializedAs("phoneFusion")]
        [SerializeField] private PhoneFistFusion rightPhone;
        [Tooltip("Punch detection per phone fist (added at runtime if empty).")]
        [SerializeField] private PhonePunchEventSource leftPunches, rightPunches;
        [Tooltip("On: a detected punch throws the scripted punch of that type at the bag. Off: tracked motion only. M toggles.")]
        [SerializeField] private bool discretePunches = true;
        [Tooltip("After a scripted punch, time to blend back to the tracked hand, s.")]
        [SerializeField] private float handBackTime = 0.12f;
        [Tooltip("The hand the first phone to connect goes to; a second phone goes to the other hand.")]
        [SerializeField] private PunchHand firstPhoneHand = PunchHand.Right;
        [Tooltip("Game metres per real metre for the fused (phone) fist: x sideways, y up, z forward.")]
        [SerializeField] private Vector3 fusedGain = Vector3.one;

        private struct Hand
        {
            public Transform target, guard;
            public PlayerPunchController controller;
            public int shoulder, wrist;
            public Vector3 neutral;   // wrist - shoulder (game axes) at guard calibration
            public Vector3 from, to;  // glide between pose frames, in the target's parent space
            public bool scripted;     // a detected punch is playing on the controller
            public float handBackStart;
            public Vector3 handBackFrom;
            public Quaternion handBackRotation;
            public string lastPunch;
        }

        private Hand[] hands;
        private PhoneFistFusion[] phones; // [left, right]
        private bool calibrated, driving, calibrateNext;
        private double lastPoseTime = double.NegativeInfinity;
        private double calibrateAt = double.PositiveInfinity; // countdown after C
        private float glideStart;
        private long poses;
        private InputAction calibrateAction, depthUpAction, depthDownAction, phoneHandAction, punchModeAction, punchRuleAction;
        private GUIStyle style;

        public bool IsDriving => driving;
        public PhoneFistFusion LeftPhone => leftPhone;
        public PhoneFistFusion RightPhone => rightPhone;
        private bool Fused(int i) => phones[i].IsTracking;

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
            calibrateAction.performed += _ => calibrateAt = Time.realtimeSinceStartupAsDouble + calibrationDelay;
            phoneHandAction = new InputAction("Switch Phone Hand", InputActionType.Button, "<Keyboard>/h");
            phoneHandAction.performed += _ => SwapPhones();
            punchModeAction = new InputAction("Toggle Discrete Punches", InputActionType.Button, "<Keyboard>/m");
            punchModeAction.performed += _ => discretePunches = !discretePunches;
            punchRuleAction = new InputAction("Cycle Punch Type Rule", InputActionType.Button, "<Keyboard>/n");
            punchRuleAction.performed += _ =>
            {
                var next = (PunchDecision)(((int)rightPunches.Detection.decide + 1) % Enum.GetValues(typeof(PunchDecision)).Length);
                leftPunches.Detection.decide = rightPunches.Detection.decide = next;
            };
            SetUpPhones();
            depthUpAction = new InputAction("Depth Gain Up", InputActionType.Button, "<Keyboard>/rightBracket");
            depthUpAction.performed += _ => gain.z = Mathf.Min(gain.z + 0.25f, 6f);
            depthDownAction = new InputAction("Depth Gain Down", InputActionType.Button, "<Keyboard>/leftBracket");
            depthDownAction.performed += _ => gain.z = Mathf.Max(gain.z - 0.25f, 0.25f);
        }

        private void OnEnable()
        {
            calibrateAction.Enable(); depthUpAction.Enable(); depthDownAction.Enable(); phoneHandAction.Enable(); punchModeAction.Enable(); punchRuleAction.Enable();
            leftPunches.PunchPerformed += OnDetectedPunch; rightPunches.PunchPerformed += OnDetectedPunch;
            if (server != null)
            {
                server.PoseReceived += OnPose;
                server.SampleReceived += OnPhoneSample;
                server.ClientDisconnected += OnClientGone;
            }
        }

        private void OnDisable()
        {
            calibrateAction.Disable(); depthUpAction.Disable(); depthDownAction.Disable(); phoneHandAction.Disable(); punchModeAction.Disable(); punchRuleAction.Disable();
            leftPunches.PunchPerformed -= OnDetectedPunch; rightPunches.PunchPerformed -= OnDetectedPunch;
            if (server != null)
            {
                server.PoseReceived -= OnPose;
                server.SampleReceived -= OnPhoneSample;
                server.ClientDisconnected -= OnClientGone;
            }
            SetDriving(false);
        }

        private void OnDestroy()
        {
            calibrateAction?.Dispose(); depthUpAction?.Dispose(); depthDownAction?.Dispose(); phoneHandAction?.Dispose(); punchModeAction?.Dispose(); punchRuleAction?.Dispose();
        }

        private void SetUpPhones()
        {
            // explicit null checks: Unity's destroyed-object null doesn't work with ??
            var existing = GetComponents<PhoneFistFusion>();
            foreach (var f in existing)
            {
                if (f == leftPhone || f == rightPhone) continue;
                if (leftPhone == null && f.PhoneHand == PunchHand.Left) leftPhone = f;
                else if (rightPhone == null) rightPhone = f;
                else if (leftPhone == null) leftPhone = f;
            }
            if (leftPhone == null) leftPhone = gameObject.AddComponent<PhoneFistFusion>();
            if (rightPhone == null) rightPhone = gameObject.AddComponent<PhoneFistFusion>();
            leftPhone.PhoneHand = PunchHand.Left;
            rightPhone.PhoneHand = PunchHand.Right;
            phones = new[] { leftPhone, rightPhone };
            foreach (var phone in phones) phone.Attach(server);
            if (leftPunches == null) leftPunches = gameObject.AddComponent<PhonePunchEventSource>();
            if (rightPunches == null) rightPunches = gameObject.AddComponent<PhonePunchEventSource>();
            leftPunches.Attach(leftPhone);
            rightPunches.Attach(rightPhone);
        }

        private void OnDetectedPunch(PunchEvent punch)
        {
            int i = punch.hand == PunchHand.Left ? 0 : 1;
            hands[i].lastPunch = $"{punch.type} {punch.intensity:0.0}";
            var controller = hands[i].controller;
            if (!discretePunches || !driving || controller == null || !Fused(i)) return;
            controller.Request(punch);
            hands[i].scripted = controller.IsPunching;
        }

        /// <summary>A phone we haven't seen goes to the first free hand (<see cref="firstPhoneHand"/> first).</summary>
        private void OnPhoneSample(MotionSample s)
        {
            if (s.role != "phone" || leftPhone.PhoneId == s.clientId || rightPhone.PhoneId == s.clientId) return;
            int first = firstPhoneHand == PunchHand.Left ? 0 : 1;
            int free = phones[first].PhoneId < 0 ? first : phones[1 - first].PhoneId < 0 ? 1 - first : -1;
            if (free < 0) return; // two phones already
            phones[free].Bind(s.clientId, ClientName(s.clientId));
            Debug.Log($"[PoseHandDriver] Phone #{s.clientId} '{phones[free].PhoneName}' is the {(free == 0 ? "left" : "right")} fist. H swaps hands.");
        }

        private void OnClientGone(StreamClientInfo client)
        {
            foreach (var phone in phones)
                if (phone.PhoneId == client.Id) phone.Bind(-1);
        }

        /// <summary>H: swap the two phones between hands (one phone moves to the other hand). Both need calibrating again.</summary>
        private void SwapPhones()
        {
            int leftId = leftPhone.PhoneId, rightId = rightPhone.PhoneId;
            string leftName = leftPhone.PhoneName, rightName = rightPhone.PhoneName;
            leftPhone.Bind(-1); rightPhone.Bind(-1); // so neither keeps the other's clock and convention
            leftPhone.Bind(rightId, rightName);
            rightPhone.Bind(leftId, leftName);
        }

        private string ClientName(int id)
        {
            if (server != null)
                foreach (var c in server.Clients)
                    if (c.Id == id) return string.IsNullOrEmpty(c.Name) ? $"#{id}" : c.Name;
            return $"#{id}";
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
                hand.from = hand.target.localPosition;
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

        private void Update()
        {
            if (Time.realtimeSinceStartupAsDouble < calibrateAt) return;
            calibrateAt = double.PositiveInfinity;
            calibrateNext = true; // camera-only guard: the next pose frame
            foreach (var phone in phones) if (phone.PhoneConnected) phone.BeginCalibration();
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
                if (hand.scripted)
                {
                    if (hand.controller != null && hand.controller.IsPunching) continue; // the punch moves the target
                    hand.scripted = false;
                    hand.handBackStart = Time.time;
                    hand.handBackFrom = hand.target.localPosition;
                    hand.handBackRotation = hand.target.localRotation;
                    hand.from = hand.to = hand.target.localPosition;
                }
                if (Fused(i))
                {
                    // phone + camera: updated at the phone's 100 Hz, no gliding needed
                    hand.target.localPosition = hand.to = hand.guard.localPosition + Vector3.Scale(fusedGain, phones[i].Offset);
                    hand.from = hand.to;
                }
                else hand.target.localPosition = Vector3.Lerp(hand.from, hand.to, t);
                hand.target.localRotation = hand.guard.localRotation;
                float back = handBackTime > 0f ? (Time.time - hand.handBackStart) / handBackTime : 1f;
                if (back < 1f)
                {
                    float eased = back * back * (3f - 2f * back);
                    hand.target.localPosition = Vector3.Lerp(hand.handBackFrom, hand.target.localPosition, eased);
                    hand.target.localRotation = Quaternion.Slerp(hand.handBackRotation, hand.target.localRotation, eased);
                }
            }
        }

        private void SetDriving(bool value)
        {
            if (driving == value || hands == null) return;
            driving = value;
            for (int i = 0; i < hands.Length; i++)
            {
                ref var hand = ref hands[i];
                hand.scripted = false;
                if (hand.controller != null)
                {
                    hand.controller.ListenToSources = !value; // keyboard/demo punches would fight over the target
                    hand.controller.ResetPunch();             // back to guard
                }
                if (hand.target != null) hand.from = hand.to = hand.target.localPosition;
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
            double countdown = calibrateAt - Time.realtimeSinceStartupAsDouble;
            if (driving)
                text += $"\nPunches: {(discretePunches ? "DISCRETE (phone fists throw scripted punches)" : "TRACKED (real reach)")}. M = toggle. " +
                        $"Type rule: {rightPunches.Detection.decide} (N = cycle)" +
                        $"   last: L {hands[0].lastPunch ?? "-"}, R {hands[1].lastPunch ?? "-"}";
            if (countdown < double.PositiveInfinity) text += $"\nGET INTO GUARD: calibrating in {Math.Ceiling(countdown):0}...";
            bool anyPhone = leftPhone.PhoneId >= 0 || rightPhone.PhoneId >= 0;
            if (driving || anyPhone)
            {
                text += "\n" + leftPhone.Status + "\n" + rightPhone.Status;
                if (anyPhone) text += "\nC = calibrate phone fists, H = swap phone hands";
            }
            var size = style.CalcSize(new GUIContent(text));
            var rect = new Rect(Screen.width - size.x - 12, Screen.height - size.y - 12, size.x + 4, size.y + 4);
            GUI.color = new Color(0, 0, 0, 0.55f);
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = Color.white;
            GUI.Label(new Rect(rect.x + 2, rect.y + 2, size.x, size.y), text, style);
        }
    }
}
