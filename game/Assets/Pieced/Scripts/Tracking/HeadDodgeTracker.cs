using System;
using Pieced.Networking;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Pieced.Tracking
{
    public enum DodgeState { Neutral, SlipLeft, SlipRight, Duck }

    /// <summary>
    /// Head dodges from the camera: where your nose is in the image relative to where it was when you calibrated
    /// (C, in guard, with <see cref="PoseHandDriver"/>), in shoulder widths so it doesn't depend on your distance from
    /// the camera. Sideways and down are what a webcam sees well; leaning back is depth, so it isn't a dodge here.
    /// Generous thresholds with hysteresis give a discrete <see cref="State"/> (for gameplay) alongside the continuous
    /// <see cref="Offset"/> (for showing the motion, e.g. swaying the first-person camera).
    ///
    /// Needs a protocol-2 CV client (tools/cv/live_pose.py sends the nose and ears); stays Neutral otherwise.
    /// The offset is in the image, so stepping sideways counts as a slip too.
    /// </summary>
    public sealed class HeadDodgeTracker : MonoBehaviour
    {
        [SerializeField] private MotionStreamServer server;
        [SerializeField] private Vector2 imageSize = new Vector2(1280, 720);
        [Tooltip("Sideways head offset, in shoulder widths, that counts as a slip (~0.35 = 14 cm).")]
        [SerializeField] private float slipThreshold = 0.35f;
        [Tooltip("Downward head offset, in shoulder widths, that counts as a duck.")]
        [SerializeField] private float duckThreshold = 0.3f;
        [Tooltip("A dodge ends once the offset falls below this fraction of its threshold (hysteresis).")]
        [SerializeField, Range(0.3f, 1f)] private float releaseFraction = 0.7f;
        [Tooltip("Ignore head landmarks the model is less sure about than this.")]
        [SerializeField] private float minVisibility = 0.5f;
        [Tooltip("Smoothing time constant for the continuous offset, s (pose frames come at ~30 Hz).")]
        [SerializeField] private float smoothing = 0.05f;
        [Tooltip("Dodges reset to Neutral if no head pose arrives for this long, s.")]
        [SerializeField] private float staleAfter = 0.5f;

        [Header("First-person sway")]
        [Tooltip("Moved with the head offset (usually the main camera; the guard poses are its children so the gloves follow).")]
        [SerializeField] private Transform swayTarget;
        [SerializeField] private bool sway = true;
        [Tooltip("Game metres per shoulder width of head offset: x sideways, y up.")]
        [SerializeField] private Vector2 swayGain = new Vector2(0.35f, 0.3f);
        [SerializeField] private float maxSway = 0.3f;

        public event Action<DodgeState> StateChanged;

        /// <summary>Current dodge (Neutral until calibrated).</summary>
        public DodgeState State { get; private set; }
        /// <summary>Smoothed head offset from neutral in shoulder widths: x = your right, y = up.</summary>
        public Vector2 Offset { get; private set; }
        public bool Calibrated { get; private set; }
        public bool HasHeadData => Time.realtimeSinceStartupAsDouble - lastHeadTime < staleAfter;

        private Vector2 neutralPx, rawOffset;
        private float shoulderPx = 1f;
        private bool calibrateNext = true;
        private double lastHeadTime = double.NegativeInfinity;
        private Vector3 swayBase;
        private bool swayBaseSet;
        private InputAction swayAction;

        /// <summary>Use this server (subscribes if enabled).</summary>
        public void Attach(MotionStreamServer motionServer)
        {
            if (server == motionServer) return;
            if (server != null) server.PoseReceived -= OnPose;
            server = motionServer;
            if (isActiveAndEnabled && server != null) { server.PoseReceived -= OnPose; server.PoseReceived += OnPose; }
        }

        public void SetSwayTarget(Transform target) { if (swayTarget == null) swayTarget = target; }

        /// <summary>Take the next head pose as neutral (hold guard, looking at the screen).</summary>
        public void Calibrate() => calibrateNext = true;

        private void Awake()
        {
            swayAction = new InputAction("Toggle Head Sway", InputActionType.Button, "<Keyboard>/v");
            swayAction.performed += _ => sway = !sway;
        }

        private void OnEnable()
        {
            swayAction.Enable();
            if (server != null) { server.PoseReceived -= OnPose; server.PoseReceived += OnPose; }
        }

        private void OnDisable()
        {
            swayAction.Disable();
            if (server != null) server.PoseReceived -= OnPose;
            SetState(DodgeState.Neutral);
        }

        private void OnDestroy() => swayAction?.Dispose();

        private void OnPose(PoseSample pose)
        {
            if (!pose.HasHead || pose.image == null) return;
            if (pose.visibility[PoseSample.LeftShoulder] < minVisibility || pose.visibility[PoseSample.RightShoulder] < minVisibility) return;
            Vector2 head;
            if (pose.visibility[PoseSample.Nose] >= minVisibility) head = Px(pose.image[PoseSample.Nose]);
            else if (pose.visibility[PoseSample.LeftEar] >= minVisibility && pose.visibility[PoseSample.RightEar] >= minVisibility)
                head = (Px(pose.image[PoseSample.LeftEar]) + Px(pose.image[PoseSample.RightEar])) / 2;
            else return;
            float shoulders = (Px(pose.image[PoseSample.LeftShoulder]) - Px(pose.image[PoseSample.RightShoulder])).magnitude;
            if (shoulders < 10f) return;

            if (calibrateNext)
            {
                neutralPx = head;
                shoulderPx = shoulders;
                calibrateNext = false;
                Calibrated = true;
                Offset = rawOffset = Vector2.zero;
            }
            lastHeadTime = Time.realtimeSinceStartupAsDouble;
            // image x grows to YOUR left (the camera faces you, unmirrored) and y grows downward
            rawOffset = new Vector2(-(head.x - neutralPx.x), -(head.y - neutralPx.y)) / shoulderPx;
            SetState(Classify(rawOffset, State));
        }

        /// <summary>Generous thresholds with hysteresis; whichever dodge is further past its threshold wins.</summary>
        private DodgeState Classify(Vector2 offset, DodgeState current)
        {
            float slip = Mathf.Abs(offset.x) / slipThreshold, duck = -offset.y / duckThreshold;
            float enter = 1f, hold = releaseFraction;
            bool ducking = duck >= (current == DodgeState.Duck ? hold : enter);
            bool slipping = slip >= (current == DodgeState.SlipLeft || current == DodgeState.SlipRight ? hold : enter);
            if (ducking && (!slipping || duck >= slip)) return DodgeState.Duck;
            if (slipping) return offset.x > 0 ? DodgeState.SlipRight : DodgeState.SlipLeft;
            return DodgeState.Neutral;
        }

        private void SetState(DodgeState next)
        {
            if (next == State) return;
            State = next;
            StateChanged?.Invoke(next);
        }

        private Vector2 Px(Vector2 normalized) => Vector2.Scale(normalized, imageSize);

        private void Update()
        {
            if (!HasHeadData)
            {
                rawOffset = Vector2.zero;
                SetState(DodgeState.Neutral);
            }
            float k = smoothing > 0f ? 1f - Mathf.Exp(-Time.deltaTime / smoothing) : 1f;
            Offset = Vector2.Lerp(Offset, rawOffset, k);
        }

        private void LateUpdate()
        {
            if (swayTarget == null) return;
            if (!swayBaseSet) { swayBase = swayTarget.localPosition; swayBaseSet = true; }
            var shift = sway ? Vector2.ClampMagnitude(Vector2.Scale(Offset, swayGain), maxSway) : Vector2.zero;
            swayTarget.localPosition = swayBase + swayTarget.localRotation * new Vector3(shift.x, shift.y, 0f);
        }

        public string Status => !Calibrated || !HasHeadData
            ? "Head: no head landmarks (needs live_pose.py protocol 2)"
            : $"Head: {State} (offset {Offset.x:+0.00;-0.00} side, {Offset.y:+0.00;-0.00} up, shoulder widths). V = sway {(sway ? "on" : "off")}";
    }
}
