using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Pieced.Networking
{
    /// <summary>
    /// Receives the phone app's and the CV pipeline's streams (protocol v2, legacy v1 over TCP) on one port, over UDP,
    /// TCP or both. Transports receive on background threads; messages are parsed and dispatched on the main thread
    /// in Update, before other scripts run. Each sender gets an ack once a second; silent senders time out.
    /// See tools/stream/README.md.
    /// </summary>
    [DefaultExecutionOrder(-100)] // drain the network before input providers and punch controllers run
    public sealed class MotionStreamServer : MonoBehaviour
    {
        [Tooltip("0 lets the OS pick a free port (used by tests); see BoundPort.")]
        [SerializeField] private int port = 7777;
        [Tooltip("Which transports to listen on. Both share the port number.")]
        [SerializeField] private StreamTransportMode transport = StreamTransportMode.Both;
        [Tooltip("Seconds without packets before a v2 sender is dropped.")]
        [SerializeField] private float clientTimeout = StreamProtocol.DefaultClientTimeout;
        [SerializeField] private bool showStatus = true;

        public event Action<MotionSample> SampleReceived;
        public event Action<PoseSample> PoseReceived;
        public event Action<StreamClientInfo> ClientConnected;
        public event Action<StreamClientInfo> ClientDisconnected;

        public int Port { get => port; set { ThrowIfRunning(); port = value; } }
        public StreamTransportMode Transport { get => transport; set { ThrowIfRunning(); transport = value; } }
        public float ClientTimeout { get => clientTimeout; set => clientTimeout = value; }
        public int BoundPort { get; private set; }
        public bool IsRunning => transports.Count > 0;
        public IReadOnlyCollection<StreamClientInfo> Clients => clients.Values;
        public string LastError { get; private set; }
        /// <summary>Packets dropped as invalid, oversized or of an unknown protocol version.</summary>
        public long RejectedPackets { get; private set; }

        private readonly List<IStreamTransport> transports = new List<IStreamTransport>();
        private readonly Dictionary<string, StreamClientInfo> clients = new Dictionary<string, StreamClientInfo>(); // by transport key
        private readonly HashSet<string> warnedKeys = new HashSet<string>();
        private readonly List<MotionWire> freshSamples = new List<MotionWire>(4);
        private readonly List<StreamClientInfo> scratch = new List<StreamClientInfo>();
        private int nextClientId;
        private double nextAckTime;
        private GUIStyle style;
        private InputAction toggleAction;

        private void Awake()
        {
            toggleAction = new InputAction("Toggle Stream Status", InputActionType.Button, "<Keyboard>/f2");
            toggleAction.performed += _ => showStatus = !showStatus;
        }

        private void OnEnable() { toggleAction?.Enable(); StartServer(); }
        private void OnDisable() { toggleAction?.Disable(); StopServer(); }
        private void OnDestroy() => toggleAction?.Dispose();

        private void ThrowIfRunning()
        {
            if (IsRunning) throw new InvalidOperationException("Server already running.");
        }

        private static IEnumerable<IStreamTransport> CreateTransports(StreamTransportMode mode)
        {
            // UDP first: with port 0 it picks the number, and TCP binds the same one.
            if (mode != StreamTransportMode.Tcp) yield return new UdpStreamTransport();
            if (mode != StreamTransportMode.Udp) yield return new TcpStreamTransport();
        }

        private void StartServer()
        {
            try
            {
                int bindPort = port;
                foreach (var t in CreateTransports(transport))
                {
                    t.Start(bindPort);
                    transports.Add(t);
                    bindPort = t.BoundPort;
                }
                BoundPort = bindPort;
                LastError = null;
                Debug.Log($"[MotionStream] Listening on {TransportLabel()} port {BoundPort}. Senders should use {LocalAddressHint()}:{BoundPort}");
            }
            catch (SocketException e)
            {
                foreach (var t in transports) t.Stop();
                transports.Clear();
                LastError = e.Message;
                Debug.LogError($"[MotionStream] Could not listen on port {port}: {e.Message}", this);
            }
        }

        private void StopServer()
        {
            foreach (var t in transports) t.Stop();
            transports.Clear();
            foreach (var info in clients.Values) ClientDisconnected?.Invoke(info);
            clients.Clear();
            warnedKeys.Clear();
        }

        private void Update()
        {
            double now = Time.realtimeSinceStartupAsDouble;
            foreach (var t in transports)
                while (t.TryDequeue(out var e)) Handle(t, e, now);
            TimeOutSilentClients(now);
            if (now >= nextAckTime)
            {
                nextAckTime = now + StreamProtocol.AckInterval;
                SendAcks();
            }
            UpdateRates();
        }

        private void Handle(IStreamTransport source, TransportEvent e, double now)
        {
            switch (e.kind)
            {
                case TransportEventKind.Connected:
                    AddClient(source, e.clientKey, e.endpoint, sessionId: 0, now);
                    break;
                case TransportEventKind.Disconnected:
                    RemoveClient(e.clientKey, "disconnected");
                    break;
                case TransportEventKind.Browser:
                    if (clients.Remove(e.clientKey, out var browser))
                        Debug.Log($"[MotionStream] Browser at {browser.Endpoint} checked the server (reachable). Use the phone app to stream.");
                    break;
                case TransportEventKind.Rejected:
                    Reject(e.clientKey, e.payload);
                    break;
                case TransportEventKind.Message:
                    HandleMessage(source, e, now);
                    break;
            }
        }

        private void HandleMessage(IStreamTransport source, TransportEvent e, double now)
        {
            var message = StreamProtocol.Parse(e.payload, legacyAllowed: source is TcpStreamTransport, out var error);
            if (message == null) { Reject(e.clientKey, $"{error}: {Truncate(e.payload)}"); return; }

            clients.TryGetValue(e.clientKey, out var client);
            if (client != null && message.v == StreamProtocol.Version && client.SessionId != 0 && client.SessionId != message.sid)
            {
                RemoveClient(e.clientKey, "restarted"); // same address, new session: the sender restarted
                client = null;
            }
            bool joined = false;
            if (client == null)
            {
                client = AddClient(source, e.clientKey, e.endpoint, message.sid, now, announce: false);
                joined = true;
            }
            if (client.SessionId == 0) client.SessionId = message.sid; // TCP clients exist before their first message
            client.Protocol = message.v;
            client.LastHeard = now;

            if (message.type == "hello")
            {
                client.Role = string.IsNullOrEmpty(message.role) ? "unknown" : message.role;
                client.Name = message.name ?? "";
                Debug.Log($"[MotionStream] Client {client.Id} is {client.Role} '{client.Name}' over {client.Transport} (protocol {message.v})");
            }
            if (joined) ClientConnected?.Invoke(client); // after a hello is read, so handlers see the role

            switch (message.type)
            {
                case "hello":
                    break;
                case "bye":
                    RemoveClient(e.clientKey, "said bye");
                    break;
                case "motion":
                    client.Session.AcceptMotion(message.samples, freshSamples);
                    foreach (var s in freshSamples)
                    {
                        client.RateWindowCount++;
                        SampleReceived?.Invoke(new MotionSample(client.Id, client.Role, s.seq, s.t, now,
                            new Vector3(s.ax, s.ay, s.az),
                            new Vector3(s.gx, s.gy, s.gz),
                            new Quaternion(s.qx, s.qy, s.qz, s.qw),
                            new Vector3(s.grx, s.gry, s.grz)));
                    }
                    break;
                case "pose":
                    if (message.world == null || message.world.Length < 18) break;
                    if (!client.Session.AcceptPose(message.seq)) break;
                    client.RateWindowCount++;
                    var points = new Vector3[6];
                    for (int i = 0; i < 6; i++)
                        points[i] = new Vector3(message.world[3 * i], message.world[3 * i + 1], message.world[3 * i + 2]);
                    Vector2[] image = null;
                    if (message.image != null && message.image.Length >= 12)
                    {
                        image = new Vector2[6];
                        for (int i = 0; i < 6; i++) image[i] = new Vector2(message.image[2 * i], message.image[2 * i + 1]);
                    }
                    PoseReceived?.Invoke(new PoseSample(client.Id, message.seq, message.t, now, points,
                        message.vis != null && message.vis.Length >= 6 ? message.vis : new[] { 1f, 1f, 1f, 1f, 1f, 1f }, image));
                    break;
                default:
                    Warn(e.clientKey, $"[MotionStream] Client {client.Id} sent unknown message type '{message.type}'");
                    break;
            }
        }

        private StreamClientInfo AddClient(IStreamTransport source, string key, string endpoint, long sessionId, double now, bool announce = true)
        {
            var info = new StreamClientInfo
            {
                Id = ++nextClientId, Endpoint = endpoint, Transport = source.Name, SessionId = sessionId,
                Source = source, Key = key, LastHeard = now, RateWindowStart = Time.realtimeSinceStartup,
            };
            clients[key] = info;
            Debug.Log($"[MotionStream] Client {info.Id} connected from {endpoint} over {source.Name}");
            if (announce) ClientConnected?.Invoke(info);
            return info;
        }

        private void RemoveClient(string key, string reason)
        {
            if (!clients.Remove(key, out var gone)) return;
            warnedKeys.Remove(key);
            gone.Source.Disconnect(key);
            Debug.Log($"[MotionStream] Client {gone.Id} ({gone.Role} {gone.Name}) {reason} after {gone.SamplesReceived} samples " +
                      $"({gone.SamplesDropped} dropped, {gone.SamplesRecovered} recovered)");
            ClientDisconnected?.Invoke(gone);
        }

        private void TimeOutSilentClients(double now)
        {
            scratch.Clear();
            foreach (var c in clients.Values)
                if (c.Protocol == StreamProtocol.Version && now - c.LastHeard > clientTimeout) scratch.Add(c);
            foreach (var c in scratch) RemoveClient(c.Key, "timed out");
        }

        private void SendAcks()
        {
            foreach (var c in clients.Values)
                if (c.Protocol == StreamProtocol.Version) c.Source.Send(c.Key, StreamProtocol.Ack(c.SessionId, c.Session));
        }

        private void Reject(string key, string reason)
        {
            RejectedPackets++;
            Warn(key, $"[MotionStream] Ignored a packet from {key}: {reason}");
        }

        /// <summary>Logs a warning once per sender, so a misbehaving one can't flood the console.</summary>
        private void Warn(string key, string text)
        {
            if (warnedKeys.Add(key)) Debug.LogWarning(text);
        }

        private void UpdateRates()
        {
            float now = Time.realtimeSinceStartup;
            foreach (var info in clients.Values)
            {
                if (now - info.RateWindowStart < 1f) continue;
                info.SampleRate = info.RateWindowCount / (now - info.RateWindowStart);
                info.RateWindowStart = now;
                info.RateWindowCount = 0;
            }
        }

        private string TransportLabel() => transport switch
        {
            StreamTransportMode.Udp => "UDP",
            StreamTransportMode.Tcp => "TCP",
            _ => "UDP+TCP",
        };

        private void OnGUI()
        {
            if (!showStatus) return;
            style ??= new GUIStyle(GUI.skin.label) { fontSize = 14, normal = { textColor = Color.white } };
            var text = new StringBuilder();
            if (!IsRunning) text.Append($"Motion stream: NOT LISTENING ({LastError})");
            else
            {
                text.Append($"Motion stream: {LocalAddressHint()}:{BoundPort} {TransportLabel()}  [F2]");
                if (clients.Count == 0) text.Append("\n  waiting for phone...");
                foreach (var c in clients.Values)
                    text.Append($"\n  #{c.Id} {c.Role} {c.Name} [{c.Transport}]: {c.SampleRate:0} Hz, {c.SamplesReceived} rx, " +
                                $"{c.SamplesDropped} dropped, {c.SamplesRecovered} recovered");
                if (RejectedPackets > 0) text.Append($"\n  {RejectedPackets} bad packets ignored");
            }
            var content = new GUIContent(text.ToString());
            var size = style.CalcSize(content);
            var rect = new Rect(Screen.width - size.x - 12, 8, size.x + 4, size.y + 4);
            GUI.color = new Color(0, 0, 0, 0.55f);
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = Color.white;
            GUI.Label(new Rect(rect.x + 2, rect.y + 2, size.x, size.y), content, style);
        }

        private static string cachedAddress;

        /// <summary>Best guess at this machine's LAN IPv4 address, for telling the phone where to connect.</summary>
        public static string LocalAddressHint()
        {
            if (cachedAddress != null) return cachedAddress;
            try
            {
                // No packets are sent: connecting a UDP socket just asks the OS which interface it would route through.
                using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                probe.Connect("8.8.8.8", 53);
                cachedAddress = ((IPEndPoint)probe.LocalEndPoint).Address.ToString();
            }
            catch (Exception) { cachedAddress = "<laptop IP>"; }
            return cachedAddress;
        }

        private static string Truncate(string s) => s == null ? "" : s.Length <= 120 ? s : s.Substring(0, 120) + "...";
    }
}
