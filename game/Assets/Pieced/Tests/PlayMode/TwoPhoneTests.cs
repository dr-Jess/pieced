using System.Collections;
using System.Net.Sockets;
using System.Text;
using NUnit.Framework;
using Pieced.Networking;
using Pieced.Tracking;
using UnityEngine;
using UnityEngine.TestTools;

namespace Pieced.Tests
{
    /// <summary>Two phones over real localhost sockets: one per fist, swappable, and a phone that leaves frees its hand.</summary>
    public sealed class TwoPhoneTests
    {
        private static void Send(TcpClient client, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            client.GetStream().Write(bytes, 0, bytes.Length);
        }

        private static string Hello(string name) => $"{{\"type\":\"hello\",\"role\":\"phone\",\"name\":\"{name}\",\"protocol\":1}}\n";

        private static string Motion(long seq) => System.FormattableString.Invariant(
            $"{{\"type\":\"motion\",\"seq\":{seq},\"t\":{100 + seq * 0.01},\"ax\":0,\"ay\":0,\"az\":0,\"gx\":0,\"gy\":0,\"gz\":0,\"qx\":0,\"qy\":0,\"qz\":0,\"qw\":1,\"grx\":0,\"gry\":0,\"grz\":-1}}\n");

        private static IEnumerator WaitUntil(System.Func<bool> condition, string failure)
        {
            float deadline = Time.realtimeSinceStartup + 3f;
            while (!condition())
            {
                if (Time.realtimeSinceStartup > deadline) Assert.Fail(failure);
                yield return null;
            }
        }

        [UnityTest]
        public IEnumerator TwoPhones_GetOneFistEach_SwapAndRelease()
        {
            var go = new GameObject("Two Phone Test");
            go.SetActive(false);
            var server = go.AddComponent<MotionStreamServer>();
            server.Port = 0;
            var driver = go.AddComponent<PoseHandDriver>();
            typeof(PoseHandDriver).GetField("server", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .SetValue(driver, server);
            go.SetActive(true);
            Assert.That(server.IsRunning, server.LastError);
            var left = driver.LeftPhone;
            var right = driver.RightPhone;
            Assert.That(left.PhoneId, Is.EqualTo(-1));
            Assert.That(right.PhoneId, Is.EqualTo(-1));

            using var a = new TcpClient { NoDelay = true };
            a.Connect("127.0.0.1", server.BoundPort);
            Send(a, Hello("Phone A") + Motion(1) + Motion(2));
            yield return WaitUntil(() => right.PhoneId >= 0, "the first phone should go to the right fist");
            Assert.That(right.PhoneName, Is.EqualTo("Phone A"));
            Assert.That(left.PhoneId, Is.EqualTo(-1));

            using var b = new TcpClient { NoDelay = true };
            b.Connect("127.0.0.1", server.BoundPort);
            Send(b, Hello("Phone B") + Motion(1) + Motion(2));
            yield return WaitUntil(() => left.PhoneId >= 0, "the second phone should go to the left fist");
            Assert.That(left.PhoneName, Is.EqualTo("Phone B"));
            Assert.That(left.PhoneId, Is.Not.EqualTo(right.PhoneId));

            // each fist only listens to its own phone
            Send(a, Motion(3)); Send(b, Motion(3));
            yield return WaitUntil(() => left.PhoneConnected && right.PhoneConnected, "both fists should see their phone");

            int idA = right.PhoneId, idB = left.PhoneId;
            driver.SendMessage("SwapPhones");
            Assert.That(left.PhoneId, Is.EqualTo(idA));
            Assert.That(right.PhoneId, Is.EqualTo(idB));
            Assert.That(right.PhoneName, Is.EqualTo("Phone B"));

            b.Close(); // phone B (now right) leaves; its fist goes camera-only
            yield return WaitUntil(() => right.PhoneId == -1, "the right fist should be freed when its phone disconnects");
            Assert.That(left.PhoneId, Is.EqualTo(idA));

            // a phone that connects now takes the free hand
            using var c = new TcpClient { NoDelay = true };
            c.Connect("127.0.0.1", server.BoundPort);
            Send(c, Hello("Phone C") + Motion(1));
            yield return WaitUntil(() => right.PhoneId >= 0, "a new phone should take the free fist");
            Assert.That(right.PhoneName, Is.EqualTo("Phone C"));

            Object.Destroy(go);
        }
    }
}
