using System;
using Pieced.Environment;
using Pieced.Input;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Pieced.Player
{
    /// <summary>A punch scored from its event (type, intensity, timing), not from physics contact.</summary>
    public readonly struct ScoredPunch
    {
        public readonly PunchHand hand;
        public readonly PunchType type;
        public readonly float intensity, damage;
        public readonly bool landed;
        public readonly int combo;
        public readonly double time;

        public ScoredPunch(PunchHand hand, PunchType type, float intensity, float damage, bool landed, int combo, double time)
        {
            this.hand = hand; this.type = type; this.intensity = intensity; this.damage = damage;
            this.landed = landed; this.combo = combo; this.time = time;
        }
    }

    /// <summary>
    /// Hybrid tracked gloves: "detect intent discretely, show motion continuously". Between punches the hand follows
    /// tracking (guard, feints, slips). When a punch event arrives (the phone detector, keyboard, demo), the tracked
    /// target blends into the authored <see cref="PunchPaths"/> path from wherever the hand is, aimed at the bag with
    /// light aim assist, holds briefly at impact, then blends back to the live tracked position. Scoring comes from the
    /// event; physics only makes the bag react.
    ///
    /// <see cref="PoseHandDriver"/> calls <see cref="Blend"/> once per hand per physics step. M toggles between
    /// hybrid and the old pure-physics tracked mode (hands follow tracking only, hits are contact only), to compare.
    /// </summary>
    public sealed class HybridPunchDriver : MonoBehaviour
    {
        private enum Phase { Tracking, Extend, Hold, Return }

        [Tooltip("Off = the pure-physics tracked mode (hands follow tracking only). M toggles in play.")]
        [SerializeField] private bool hybrid = true;
        [SerializeField] private MonoBehaviour[] punchEventSources;
        [Tooltip("The space the hand targets live in (the camera); paths are authored in it.")]
        [SerializeField] private Transform space;
        [SerializeField] private PunchingBag bag;
        [SerializeField] private float impactHold = 0.05f;
        [Tooltip("Time to blend from the impact pose back to the live tracked hand, s.")]
        [SerializeField] private float returnDuration = 0.18f;
        [Tooltip("Punch speed multiplier from the event's intensity is clamped to this range.")]
        [SerializeField] private Vector2 speedRange = new Vector2(0.7f, 1.5f);
        [Header("Aim assist")]
        [Tooltip("Fraction of the bag's movement from its rest spot (swing, your head slips) the punch path follows.")]
        [SerializeField, Range(0f, 1f)] private float aimAssist = 0.6f;
        [SerializeField] private float maxAimAssist = 0.25f;
        [Header("Scoring (from the event)")]
        [Tooltip("Damage per punch type at intensity 1: straight, hook, uppercut.")]
        [SerializeField] private Vector3 damage = new Vector3(6f, 9f, 10f);
        [Tooltip("A punch lands if its impact point is within this distance of the bag's surface, m.")]
        [SerializeField] private float landSlack = 0.15f;
        [Tooltip("Punches landed within this long of each other build a combo, s.")]
        [SerializeField] private float comboWindow = 1.2f;
        [SerializeField] private bool showStatus = true;

        private struct Hand
        {
            public Phase phase;
            public float time, speed;
            public PunchEvent punch;
            public PunchPath path;
            public Vector3 start, aim, returnFrom;
            public Quaternion startRotation, returnFromRotation;
            public PunchEvent? pending;
        }

        private readonly Hand[] hands = new Hand[2];
        private IPunchEventSource[] sources;
        private Collider bagCollider;
        private Vector3 bagRest;
        private bool bagRestSet;
        private InputAction modeAction;
        private GUIStyle style;
        private int combo;
        private double lastLanded = double.NegativeInfinity;

        public event Action<ScoredPunch> Scored;
        public bool IsHybrid => hybrid;
        public float Score { get; private set; }
        public int Landed { get; private set; }
        public int Thrown { get; private set; }
        public ScoredPunch? LastScored { get; private set; }
        /// <summary>Set by <see cref="PoseHandDriver"/>: hybrid punches only play while tracking drives the hands.</summary>
        public bool TrackingActive { get; set; }

        public void Configure(MonoBehaviour[] eventSources, Transform handSpace, PunchingBag punchingBag)
        {
            bool wasEnabled = isActiveAndEnabled;
            if (wasEnabled) OnDisable();
            punchEventSources = eventSources; space = handSpace; bag = punchingBag;
            if (wasEnabled) OnEnable();
        }

        public bool IsPunching(PunchHand hand) => hands[(int)hand].phase != Phase.Tracking;

        private void Awake()
        {
            modeAction = new InputAction("Toggle Hybrid Punches", InputActionType.Button, "<Keyboard>/m");
            modeAction.performed += _ => { hybrid = !hybrid; ResetAll(); };
        }

        private void OnEnable()
        {
            modeAction?.Enable();
            var list = punchEventSources ?? Array.Empty<MonoBehaviour>();
            sources = new IPunchEventSource[list.Length];
            for (int i = 0; i < list.Length; i++)
            {
                sources[i] = list[i] as IPunchEventSource;
                if (sources[i] != null) sources[i].PunchPerformed += OnPunch;
            }
        }

        private void OnDisable()
        {
            modeAction?.Disable();
            if (sources != null) foreach (var s in sources) if (s != null) s.PunchPerformed -= OnPunch;
            ResetAll();
        }

        private void OnDestroy() => modeAction?.Dispose();

        public void ResetAll()
        {
            for (int i = 0; i < hands.Length; i++) hands[i] = default;
        }

        private void OnPunch(PunchEvent punch)
        {
            if (!hybrid || !TrackingActive) return;
            Thrown++;
            // starts on the next physics step from wherever the hand is; mid-punch it's buffered until the return
            hands[(int)punch.hand].pending = punch;
        }

        /// <summary>
        /// Called by the tracking driver every physics step for each hand: takes the tracked pose (in <see cref="space"/>)
        /// and returns the pose to drive the glove's target with.
        /// </summary>
        public void Blend(PunchHand which, ref Vector3 position, ref Quaternion rotation)
        {
            ref var h = ref hands[(int)which];
            if (!hybrid) return;
            float dt = Time.fixedDeltaTime;
            if (h.pending.HasValue && (h.phase == Phase.Tracking || h.phase == Phase.Return))
                Begin(ref h, which, h.pending.Value, h.phase == Phase.Return ? CurrentPose(h, position, rotation) : (position, rotation));
            h.time += dt;
            switch (h.phase)
            {
                case Phase.Extend:
                {
                    float t = Mathf.Clamp01(h.time * h.speed / h.path.extensionDuration);
                    float eased = t * t * (3f - 2f * t);
                    position = h.path.Evaluate(h.start, eased) + h.aim * eased;
                    rotation = Quaternion.Slerp(h.startRotation, h.path.endRotation, eased);
                    if (t >= 1f) { Impact(ref h, which); h.phase = Phase.Hold; h.time = 0f; }
                    break;
                }
                case Phase.Hold:
                    position = h.path.end + h.aim;
                    rotation = h.path.endRotation;
                    if (h.time >= impactHold) { h.phase = Phase.Return; h.time = 0f; h.returnFrom = position; h.returnFromRotation = rotation; }
                    break;
                case Phase.Return:
                {
                    var (p, r) = CurrentPose(h, position, rotation);
                    position = p; rotation = r;
                    if (h.time >= returnDuration) h.phase = Phase.Tracking;
                    break;
                }
            }
        }

        private (Vector3, Quaternion) CurrentPose(in Hand h, Vector3 tracked, Quaternion trackedRotation)
        {
            if (h.phase != Phase.Return) return (tracked, trackedRotation);
            float t = Mathf.Clamp01(h.time / returnDuration);
            float eased = t * t * (3f - 2f * t);
            return (Vector3.Lerp(h.returnFrom, tracked, eased), Quaternion.Slerp(h.returnFromRotation, trackedRotation, eased));
        }

        private void Begin(ref Hand h, PunchHand which, PunchEvent punch, (Vector3 position, Quaternion rotation) from)
        {
            h.punch = punch;
            h.pending = null;
            h.path = PunchPaths.For(which, punch.type);
            h.speed = Mathf.Clamp(punch.intensity, speedRange.x, speedRange.y);
            h.start = from.position;
            h.startRotation = from.rotation;
            h.aim = AimOffset();
            h.phase = Phase.Extend;
            h.time = 0f;
        }

        /// <summary>Light aim assist: follow part of the bag's movement (swing, camera sway) from where it hung at start.</summary>
        private Vector3 AimOffset()
        {
            if (!BagReady()) return Vector3.zero;
            var now = space.InverseTransformPoint(bagCollider.bounds.center);
            var delta = now - bagRest;
            delta.y = 0f;
            return Vector3.ClampMagnitude(delta * aimAssist, maxAimAssist);
        }

        private bool BagReady()
        {
            if (bag == null || space == null) return false;
            if (bagCollider == null) bagCollider = bag.GetComponentInChildren<Collider>();
            if (bagCollider == null) return false;
            if (!bagRestSet) { bagRest = space.InverseTransformPoint(bagCollider.bounds.center); bagRestSet = true; }
            return true;
        }

        private void Impact(ref Hand h, PunchHand which)
        {
            bool landed = false;
            if (BagReady())
            {
                var point = space.TransformPoint(h.path.end + h.aim);
                landed = Vector3.Distance(bagCollider.ClosestPoint(point), point) <= landSlack;
            }
            double now = Time.timeAsDouble;
            float dmg = 0f;
            if (landed)
            {
                combo = now - lastLanded <= comboWindow ? combo + 1 : 1;
                lastLanded = now;
                float baseDamage = h.punch.type == PunchType.Hook ? damage.y : h.punch.type == PunchType.Uppercut ? damage.z : damage.x;
                dmg = baseDamage * h.punch.intensity * (1f + 0.1f * (combo - 1));
                Score += dmg;
                Landed++;
            }
            var scored = new ScoredPunch(which, h.punch.type, h.punch.intensity, dmg, landed, landed ? combo : 0, now);
            LastScored = scored;
            Scored?.Invoke(scored);
        }

        private void OnGUI()
        {
            if (!showStatus || !TrackingActive) return;
            style ??= new GUIStyle(GUI.skin.label) { fontSize = 16, alignment = TextAnchor.UpperCenter, normal = { textColor = Color.white } };
            string text = hybrid
                ? $"HYBRID punches (M = pure physics)   score {Score:0}   landed {Landed}/{Thrown}"
                : "PURE PHYSICS tracked hands (M = hybrid punches)";
            if (hybrid && LastScored.HasValue)
            {
                var s = LastScored.Value;
                text += s.landed
                    ? $"\nlast: {s.hand} {s.type} x{s.intensity:0.0} = {s.damage:0} dmg{(s.combo > 1 ? $"  COMBO {s.combo}" : "")}"
                    : $"\nlast: {s.hand} {s.type} missed";
            }
            var size = style.CalcSize(new GUIContent(text));
            var rect = new Rect((Screen.width - size.x) / 2 - 6, 8, size.x + 12, size.y + 4);
            GUI.color = new Color(0, 0, 0, 0.55f);
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = Color.white;
            GUI.Label(new Rect(rect.x + 6, rect.y + 2, size.x, size.y), text, style);
        }
    }
}
