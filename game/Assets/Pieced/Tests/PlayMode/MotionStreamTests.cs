using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using Pieced.Input;
using Pieced.Networking;
using Pieced.Player;
using Pieced.Tracking;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Pieced.Tests
{
    /// <summary>Talks to the motion stream server over real localhost sockets, the same way the phone app does.</summary>
    public sealed class MotionStreamTests
    {
        private const float Timeout = 3f;
        public static readonly string[] Transports = { "udp", "tcp" };

        /// <summary>A sender over either transport: one datagram per message, or one line per message.</summary>
        private sealed class TestSender : IDisposable
        {
            private readonly UdpClient udp;
            private readonly TcpClient tcp;
            private readonly StreamReader reader;

            public TestSender(string transport, int port)
            {
                if (transport == "udp")
                {
                    udp = new UdpClient();
                    udp.Connect("127.0.0.1", port);
                }
                else
                {
                    tcp = new TcpClient { NoDelay = true };
                    tcp.Connect("127.0.0.1", port);
                    reader = new StreamReader(tcp.GetStream(), Encoding.UTF8);
                }
            }

            public void Send(string message)
            {
                if (udp != null) SendRaw(Encoding.UTF8.GetBytes(message));
                else SendRaw(Encoding.UTF8.GetBytes(message + "\n"));
            }

            public void SendRaw(byte[] bytes)
            {
                if (udp != null) udp.Send(bytes, bytes.Length);
                else tcp.GetStream().Write(bytes, 0, bytes.Length);
            }

            public async Task<string> ReceiveAsync() =>
                udp != null ? Encoding.UTF8.GetString((await udp.ReceiveAsync()).Buffer) : await reader.ReadLineAsync();

            public void Dispose()
            {
                udp?.Dispose();
                reader?.Dispose();
                tcp?.Dispose();
            }
        }

        private static string Sample(long seq, float ax, float ay = 0f, float az = 0f) => FormattableString.Invariant(
            $"{{\"seq\":{seq},\"t\":{100 + seq * 0.01},\"ax\":{ax},\"ay\":{ay},\"az\":{az},\"gx\":0.5,\"gy\":0,\"gz\":0,\"qx\":0,\"qy\":0,\"qz\":0,\"qw\":1}}");

        /// <summary>A v2 motion message carrying these samples, newest first.</summary>
        private static string Motion(long sid, params string[] samples) =>
            $"{{\"type\":\"motion\",\"v\":2,\"sid\":{sid},\"samples\":[{string.Join(",", samples)}]}}";

        private static string Hello(long sid, string role = "phone", string name = "Test Phone") =>
            $"{{\"type\":\"hello\",\"v\":2,\"sid\":{sid},\"role\":\"{role}\",\"name\":\"{name}\"}}";

        private static string Bye(long sid) => $"{{\"type\":\"bye\",\"v\":2,\"sid\":{sid}}}";

        private static IEnumerator WaitUntil(Func<bool> condition, string failure, float timeout = Timeout)
        {
            float deadline = Time.realtimeSinceStartup + timeout;
            while (!condition())
            {
                if (Time.realtimeSinceStartup > deadline) Assert.Fail(failure);
                yield return null;
            }
        }

        private static MotionStreamServer StartServer(StreamTransportMode mode = StreamTransportMode.Both)
        {
            var go = new GameObject("Test Stream Server");
            go.SetActive(false);
            var server = go.AddComponent<MotionStreamServer>();
            server.Port = 0;
            server.Transport = mode;
            go.SetActive(true);
            Assert.That(server.IsRunning, server.LastError);
            return server;
        }

        [UnityTest]
        public IEnumerator Server_HandlesRepeatedSamples_CountsDropsAndRecoveries_AndBye([ValueSource(nameof(Transports))] string transport)
        {
            var server = StartServer();
            var samples = new List<MotionSample>();
            server.SampleReceived += samples.Add;
            using var client = new TestSender(transport, server.BoundPort);

            client.Send(Hello(7));
            client.Send(Motion(7, Sample(1, 0.1f)));
            client.Send(Motion(7, Sample(2, 0.2f), Sample(1, 0.1f)));
            // packet 3 lost
            client.Send(Motion(7, Sample(4, 0.4f, 0.5f, -0.6f), Sample(3, 0.3f), Sample(2, 0.2f)));
            // packets 5 to 7 lost: sample 5 is gone for good
            client.Send(Motion(7, Sample(8, 0.8f), Sample(7, 0.7f), Sample(6, 0.6f)));

            yield return WaitUntil(() => samples.Count == 7, $"Expected 7 samples, got {samples.Count}.");
            Assert.That(samples.Select(s => s.sequence), Is.EqualTo(new long[] { 1, 2, 3, 4, 6, 7, 8 }));
            var info = server.Clients.Single();
            Assert.That((info.Role, info.Name, info.Transport, info.SessionId), Is.EqualTo(("phone", "Test Phone", transport, 7L)));
            Assert.That(info.SamplesDropped, Is.EqualTo(1), "seq 5 never arrived");
            Assert.That(info.SamplesRecovered, Is.EqualTo(3), "3, 6 and 7 only arrived as repeats");
            var four = samples.Single(s => s.sequence == 4);
            Assert.That(four.userAcceleration, Is.EqualTo(new Vector3(0.4f, 0.5f, -0.6f)));
            Assert.That(four.rotationRate.x, Is.EqualTo(0.5f).Within(1e-6));
            Assert.That(four.role, Is.EqualTo("phone"));

            client.Send(Bye(7));
            yield return WaitUntil(() => server.Clients.Count == 0, "bye did not remove the client.");
            Object.Destroy(server.gameObject);
        }

        [UnityTest]
        public IEnumerator Server_SendsAcks([ValueSource(nameof(Transports))] string transport)
        {
            var server = StartServer();
            using var client = new TestSender(transport, server.BoundPort);
            client.Send(Hello(11));
            client.Send(Motion(11, Sample(3, 0f), Sample(2, 0f), Sample(1, 0f)));

            var ack = client.ReceiveAsync();
            yield return WaitUntil(() => ack.IsCompleted, "No ack within 3 s.");
            StringAssert.Contains("\"type\":\"ack\"", ack.Result);
            StringAssert.Contains("\"sid\":11", ack.Result);
            StringAssert.Contains("\"last\":3", ack.Result);
            StringAssert.Contains("\"rx\":3", ack.Result);
            Object.Destroy(server.gameObject);
        }

        [UnityTest]
        public IEnumerator SilentClient_TimesOut([ValueSource(nameof(Transports))] string transport)
        {
            var server = StartServer();
            server.ClientTimeout = 0.3f;
            var gone = new List<StreamClientInfo>();
            server.ClientDisconnected += gone.Add;
            using var client = new TestSender(transport, server.BoundPort);
            client.Send(Hello(5, "cv", "silent"));
            yield return WaitUntil(() => server.Clients.Count == 1, "Client never appeared.");
            yield return WaitUntil(() => server.Clients.Count == 0, "Silent client was not timed out.");
            Assert.That(gone.Single().Name, Is.EqualTo("silent"));
            Object.Destroy(server.gameObject);
        }

        [UnityTest]
        public IEnumerator NewSessionId_FromSameAddress_IsANewClient()
        {
            var server = StartServer(StreamTransportMode.Udp);
            var samples = new List<MotionSample>();
            server.SampleReceived += samples.Add;
            using var client = new TestSender("udp", server.BoundPort);
            client.Send(Hello(1));
            client.Send(Motion(1, Sample(50, 0f)));
            yield return WaitUntil(() => samples.Count == 1, "First session's sample never arrived.");
            int firstId = server.Clients.Single().Id;

            client.Send(Hello(2)); // the app restarted: new session, seq starts over
            client.Send(Motion(2, Sample(1, 0f)));
            yield return WaitUntil(() => samples.Count == 2, "Restarted session's sample was dropped as stale.");
            var info = server.Clients.Single();
            Assert.That((info.SessionId, info.SamplesDropped), Is.EqualTo((2L, 0L)));
            Assert.That(info.Id, Is.Not.EqualTo(firstId));
            Object.Destroy(server.gameObject);
        }

        [UnityTest]
        public IEnumerator BadPackets_AreRejected()
        {
            var server = StartServer(StreamTransportMode.Udp);
            using var client = new TestSender("udp", server.BoundPort);
            client.Send("not json");
            client.Send("{\"type\":\"motion\",\"seq\":1}");                  // v1 is TCP only
            client.Send("{\"type\":\"hello\",\"v\":3,\"sid\":1}");           // unknown version
            client.SendRaw(Encoding.UTF8.GetBytes("{" + new string(' ', 1300) + "}")); // oversized
            yield return WaitUntil(() => server.RejectedPackets == 4, $"Rejected {server.RejectedPackets} of 4.");
            Assert.That(server.Clients, Is.Empty);
            Object.Destroy(server.gameObject);
        }

        [UnityTest]
        public IEnumerator LegacyV1TcpSender_StillWorks_IncludingSplitWrites()
        {
            var server = StartServer(StreamTransportMode.Tcp);
            var samples = new List<MotionSample>();
            server.SampleReceived += samples.Add;
            using var client = new TestSender("tcp", server.BoundPort);
            string Line(long seq) => "{\"type\":\"motion\"," + Sample(seq, seq * 0.1f).Substring(1) + "\n";
            const string hello = "{\"type\":\"hello\",\"role\":\"phone\",\"name\":\"Old App\",\"protocol\":1}\n";
            // Split one message across writes to check line reassembly.
            client.SendRaw(Encoding.UTF8.GetBytes(hello + Line(1) + Line(2).Substring(0, 20)));
            client.SendRaw(Encoding.UTF8.GetBytes(Line(2).Substring(20) + Line(4)));

            yield return WaitUntil(() => samples.Count == 3, $"Expected 3 samples, got {samples.Count}.");
            var info = server.Clients.Single();
            Assert.That((info.Name, info.Protocol, info.SamplesDropped), Is.EqualTo(("Old App", 1, 1L)));
            Assert.That(samples[2].sequence, Is.EqualTo(4));

            client.Dispose();
            yield return WaitUntil(() => server.Clients.Count == 0, "Server did not notice the disconnect.");
            Object.Destroy(server.gameObject);
        }

        [UnityTest]
        public IEnumerator BrowserRequest_GetsReachabilityPage_AndIsNotAClient()
        {
            var server = StartServer();
            using var client = new TcpClient();
            client.Connect("127.0.0.1", server.BoundPort);
            var request = Encoding.UTF8.GetBytes("GET / HTTP/1.1\r\nHost: localhost\r\n\r\n");
            client.GetStream().Write(request, 0, request.Length);
            var reader = new StreamReader(client.GetStream());
            var readTask = reader.ReadToEndAsync();
            yield return WaitUntil(() => readTask.IsCompleted, "Server never answered the browser.");
            StringAssert.StartsWith("HTTP/1.1 200 OK", readTask.Result);
            StringAssert.Contains("reachable", readTask.Result);
            yield return WaitUntil(() => server.Clients.Count == 0, "Browser should not stay listed as a client.");
            Object.Destroy(server.gameObject);
        }

        /// <summary>A pose frame in MediaPipe world coordinates with the right wrist moved by (dx, dy, dz).</summary>
        private static string Pose(long sid, long seq, float dx, float dy, float dz)
        {
            // shoulders, elbows, wrists (left, right); MediaPipe: +x = your left, +y = down, -z = toward camera
            float[] w = { 0.18f, -0.5f, 0f, -0.18f, -0.5f, 0f, 0.25f, -0.3f, -0.1f, -0.25f, -0.3f, -0.1f,
                          0.1f, -0.45f, -0.25f, -0.1f + dx, -0.45f + dy, -0.25f + dz };
            var joined = string.Join(",", Array.ConvertAll(w, v => v.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            return FormattableString.Invariant(
                $"{{\"type\":\"pose\",\"v\":2,\"sid\":{sid},\"seq\":{seq},\"t\":{seq * 0.033},\"model\":\"test\",\"world\":[{joined}],\"vis\":[1,1,1,1,1,1]}}");
        }

        [UnityTest]
        public IEnumerator PoseFromCvClient_MovesTrackedHand_AndPausesScriptedPunches([ValueSource(nameof(Transports))] string transport)
        {
            yield return SceneManager.LoadSceneAsync("PunchingBagPrototype", LoadSceneMode.Single);
            yield return null;
            var server = Object.FindAnyObjectByType<MotionStreamServer>();
            var driver = Object.FindAnyObjectByType<PoseHandDriver>();
            Assert.That(driver != null, "Scene has no PoseHandDriver; rebuild it with Pieced > Build Prototype Scene.");
            var right = Object.FindObjectsByType<PlayerPunchController>().Single(c => c.Hand == PunchHand.Right);
            var target = GameObject.Find("Right Tracked Hand").transform;
            var guard = GameObject.Find("Right Guard Pose").transform;

            using var client = new TestSender(transport, server.BoundPort);
            client.Send(Hello(3, "cv", "test"));
            client.Send(Pose(3, 1, 0, 0, 0));
            yield return WaitUntil(() => driver.IsDriving, "Driver never took over the hands.");
            Assert.That(right.ListenToSources, Is.False, "Keyboard/demo punches should pause while the camera drives the hands.");

            // Right wrist 20 cm toward the camera (MediaPipe -z) and 10 cm to the player's right (MediaPipe -x).
            client.Send(Pose(3, 2, -0.10f, 0f, -0.20f));
            client.Send(Pose(3, 1, 0, 0, 0)); // stale: must not move the hand back
            yield return WaitUntil(() => target.localPosition.z - guard.localPosition.z > 0.25f, "Hand didn't move forward.");
            yield return new WaitForSeconds(0.1f);
            var moved = target.localPosition - guard.localPosition;
            Assert.That(moved.z, Is.EqualTo(0.50f).Within(0.02f), "20 cm forward x depth gain 2.5");
            Assert.That(moved.x, Is.EqualTo(0.10f).Within(0.02f), "10 cm to the player's right");

            client.Send(Bye(3));
            yield return WaitUntil(() => !driver.IsDriving, "Driver should hand control back when poses stop.");
            Assert.That(right.ListenToSources, Is.True);
        }

        [UnityTest]
        public IEnumerator PhoneAccelerationSpike_ThrowsRightPunch_InPrototypeScene([ValueSource(nameof(Transports))] string transport)
        {
            yield return SceneManager.LoadSceneAsync("PunchingBagPrototype", LoadSceneMode.Single);
            yield return null;
            var server = Object.FindAnyObjectByType<MotionStreamServer>();
            Assert.That(server != null && server.IsRunning, "Scene has no running MotionStreamServer.");
            var right = Object.FindObjectsByType<PlayerPunchController>().Single(c => c.Hand == PunchHand.Right);

            using var client = new TestSender(transport, server.BoundPort);
            client.Send(Hello(4));
            client.Send(Motion(4, Sample(1, 0.05f)));
            yield return WaitUntil(() => server.Clients.Any(c => c.SamplesReceived == 1), "Server never got the idle sample.");
            Assert.That(right.IsPunching, Is.False, "Idle motion should not punch.");

            client.Send(Motion(4, Sample(2, 2.6f, 0.4f, 0.2f), Sample(1, 0.05f)));
            yield return WaitUntil(() => right.IsPunching, "A phone acceleration spike did not throw a punch.");
        }
    }
}
