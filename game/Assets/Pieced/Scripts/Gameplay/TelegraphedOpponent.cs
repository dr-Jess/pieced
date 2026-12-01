using Pieced.Tracking;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Pieced.Gameplay
{
    /// <summary>
    /// DRAFT: a minimal telegraphed opponent to try the head dodges and blocks. Every few seconds it calls an incoming
    /// punch, telegraphs it for 300-600 ms, then checks what you're doing as it lands:
    /// <list type="bullet">
    /// <item>JAB (straight down the middle): slip either way or duck to dodge it; both hands up blocks it.</item>
    /// <item>HOOK from the left or right: duck under it; both hands up blocks it; slipping doesn't help.</item>
    /// </list>
    /// Off by default; O starts and stops it. No visuals beyond the on-screen readout.
    /// </summary>
    public sealed class TelegraphedOpponent : MonoBehaviour
    {
        private enum Attack { Jab, HookFromLeft, HookFromRight }
        private enum Outcome { None, Dodged, Blocked, Hit }

        [SerializeField] private HeadDodgeTracker head;
        [Tooltip("Tracked hand targets and guard poses (same space), for the block check.")]
        [SerializeField] private Transform leftTarget, rightTarget, leftGuard, rightGuard;
        [SerializeField] private bool runOnStart;
        [Tooltip("Seconds between incoming punches (random in range).")]
        [SerializeField] private Vector2 interval = new Vector2(2.5f, 4.5f);
        [Tooltip("Telegraph time before a punch lands, s (random in range).")]
        [SerializeField] private Vector2 telegraph = new Vector2(0.3f, 0.6f);
        [Tooltip("Both hands at least this far above their guard pose (m) counts as a block...")]
        [SerializeField] private float blockRaise = 0.06f;
        [Tooltip("...and no further out to the sides than this beyond guard (m).")]
        [SerializeField] private float blockWidth = 0.05f;
        [SerializeField] private float damagePerHit = 10f;

        public bool Running { get; private set; }
        public float Health { get; private set; } = 100f;
        public int Dodged { get; private set; }
        public int Blocked { get; private set; }
        public int Hits { get; private set; }

        private Attack attack;
        private float nextAttackAt, landsAt, telegraphStart, outcomeUntil;
        private bool incoming;
        private Outcome lastOutcome;
        private InputAction toggleAction;
        private GUIStyle big, small;

        public void Configure(HeadDodgeTracker dodge, Transform left, Transform right, Transform leftGuardPose, Transform rightGuardPose)
        {
            head = dodge; leftTarget = left; rightTarget = right; leftGuard = leftGuardPose; rightGuard = rightGuardPose;
        }

        private void Awake()
        {
            toggleAction = new InputAction("Toggle Opponent", InputActionType.Button, "<Keyboard>/o");
            toggleAction.performed += _ => SetRunning(!Running);
        }

        private void Start() { if (runOnStart) SetRunning(true); }
        private void OnEnable() => toggleAction.Enable();
        private void OnDisable() { toggleAction.Disable(); SetRunning(false); }
        private void OnDestroy() => toggleAction?.Dispose();

        public void SetRunning(bool value)
        {
            Running = value;
            incoming = false;
            if (value) { Health = 100f; Dodged = Blocked = Hits = 0; nextAttackAt = Time.time + 1.5f; }
        }

        /// <summary>Both tracked hands raised from guard and kept in front of the face.</summary>
        public bool IsBlocking =>
            leftTarget != null && rightTarget != null && leftGuard != null && rightGuard != null &&
            Raised(leftTarget, leftGuard) && Raised(rightTarget, rightGuard);

        private bool Raised(Transform hand, Transform guard) =>
            hand.localPosition.y >= guard.localPosition.y + blockRaise &&
            Mathf.Abs(hand.localPosition.x) <= Mathf.Abs(guard.localPosition.x) + blockWidth;

        private void Update()
        {
            if (!Running) return;
            float now = Time.time;
            if (!incoming && now >= nextAttackAt)
            {
                attack = (Attack)Random.Range(0, 3);
                telegraphStart = now;
                landsAt = now + Random.Range(telegraph.x, telegraph.y);
                incoming = true;
            }
            if (incoming && now >= landsAt)
            {
                incoming = false;
                lastOutcome = Resolve();
                outcomeUntil = now + 0.8f;
                nextAttackAt = now + Random.Range(interval.x, interval.y);
            }
        }

        private Outcome Resolve()
        {
            var state = head != null ? head.State : DodgeState.Neutral;
            bool dodged = attack == Attack.Jab ? state != DodgeState.Neutral : state == DodgeState.Duck;
            if (dodged) { Dodged++; return Outcome.Dodged; }
            if (IsBlocking) { Blocked++; return Outcome.Blocked; }
            Hits++;
            Health = Mathf.Max(0f, Health - damagePerHit);
            return Outcome.Hit;
        }

        private void OnGUI()
        {
            if (!Running) return;
            big ??= new GUIStyle(GUI.skin.label) { fontSize = 48, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
            small ??= new GUIStyle(GUI.skin.label) { fontSize = 16, alignment = TextAnchor.UpperCenter, normal = { textColor = Color.white } };
            var center = new Rect(0, Screen.height * 0.3f, Screen.width, 80);
            if (incoming)
            {
                string text = attack switch { Attack.Jab => "JAB!", Attack.HookFromLeft => "◀ HOOK", _ => "HOOK ▶" };
                big.normal.textColor = new Color(1f, 0.8f, 0.1f);
                GUI.Label(center, text, big);
                float left = Mathf.Clamp01((landsAt - Time.time) / Mathf.Max(landsAt - telegraphStart, 1e-3f));
                GUI.color = new Color(1f, 0.8f, 0.1f, 0.9f);
                GUI.DrawTexture(new Rect(Screen.width / 2f - 150f * left, center.yMax, 300f * left, 8), Texture2D.whiteTexture);
                GUI.color = Color.white;
            }
            else if (Time.time < outcomeUntil)
            {
                big.normal.textColor = lastOutcome == Outcome.Hit ? new Color(1f, 0.25f, 0.2f) : new Color(0.4f, 1f, 0.5f);
                GUI.Label(center, lastOutcome == Outcome.Hit ? "HIT!" : lastOutcome == Outcome.Blocked ? "BLOCKED" : "DODGED", big);
                if (lastOutcome == Outcome.Hit)
                {
                    GUI.color = new Color(1f, 0f, 0f, 0.18f);
                    GUI.DrawTexture(new Rect(0, 0, Screen.width, Screen.height), Texture2D.whiteTexture);
                    GUI.color = Color.white;
                }
            }
            string state = head != null ? head.State.ToString() : "no head tracking";
            GUI.Label(new Rect(0, Screen.height - 70, Screen.width, 24),
                $"DRAFT opponent (O to stop)   health {Health:0}   dodged {Dodged}  blocked {Blocked}  hit {Hits}   " +
                $"you: {state}{(IsBlocking ? " + BLOCK" : "")}", small);
        }
    }
}
