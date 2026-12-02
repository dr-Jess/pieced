using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Pieced.Networking;

namespace Pieced.Tests
{
    /// <summary>The v2 bookkeeping without sockets: repeated samples, drops, recoveries, stale poses, parsing.</summary>
    public sealed class StreamSessionTests
    {
        private StreamSession session;
        private readonly List<MotionWire> fresh = new List<MotionWire>();

        [SetUp]
        public void SetUp() => session = new StreamSession();

        /// <summary>One packet's sample list, newest first, like senders build it.</summary>
        private static MotionWire[] Packet(params long[] seqs) => seqs.Select(s => new MotionWire { seq = s }).ToArray();

        private long[] Accept(params long[] seqs)
        {
            session.AcceptMotion(Packet(seqs), fresh);
            return fresh.Select(s => s.seq).ToArray();
        }

        [Test]
        public void RepeatedSamples_AreHandledOnce()
        {
            Assert.That(Accept(1), Is.EqualTo(new long[] { 1 }));
            Assert.That(Accept(2, 1), Is.EqualTo(new long[] { 2 }));
            Assert.That(Accept(3, 2, 1), Is.EqualTo(new long[] { 3 }));
            Assert.That((session.Received, session.Dropped, session.Recovered), Is.EqualTo((3L, 0L, 0L)));
        }

        [Test]
        public void LostPacket_IsRecoveredFromTheNext()
        {
            Accept(3, 2, 1);
            // packet 4 lost
            Assert.That(Accept(5, 4, 3), Is.EqualTo(new long[] { 4, 5 }));
            Assert.That((session.Dropped, session.Recovered), Is.EqualTo((0L, 1L)));
        }

        [Test]
        public void ThreeLostPackets_LoseOneSample()
        {
            Accept(3, 2, 1);
            // packets 4, 5, 6 lost; 7 carries 7, 6, 5
            Assert.That(Accept(7, 6, 5), Is.EqualTo(new long[] { 5, 6, 7 }));
            Assert.That((session.Dropped, session.Recovered), Is.EqualTo((1L, 2L)));
        }

        [Test]
        public void DuplicateOrLatePacket_IsIgnored()
        {
            Accept(5, 4, 3);
            Assert.That(Accept(5, 4, 3), Is.Empty);
            Assert.That(Accept(2, 1), Is.Empty);
            Assert.That(session.Received, Is.EqualTo(3));
        }

        [Test]
        public void FirstPacket_IsNotCountedAsRecovered()
        {
            Assert.That(Accept(12, 11, 10), Is.EqualTo(new long[] { 10, 11, 12 }));
            Assert.That((session.Dropped, session.Recovered), Is.EqualTo((0L, 0L)));
        }

        [Test]
        public void OlderPose_IsIgnored()
        {
            Assert.That(session.AcceptPose(2), Is.True);
            Assert.That(session.AcceptPose(1), Is.False);
            Assert.That(session.AcceptPose(2), Is.False);
            Assert.That(session.AcceptPose(5), Is.True);
            Assert.That(session.LastPoseSequence, Is.EqualTo(5));
        }

        [Test]
        public void Parse_V2Motion_ReadsSamplesNewestFirst()
        {
            var m = StreamProtocol.Parse(
                "{\"type\":\"motion\",\"v\":2,\"sid\":42,\"samples\":[{\"seq\":2,\"ax\":0.5},{\"seq\":1,\"gx\":1.5}]}",
                legacyAllowed: false, out var error);
            Assert.That(error, Is.Null);
            Assert.That((m.v, m.sid, m.samples.Length), Is.EqualTo((2, 42L, 2)));
            Assert.That(m.samples[0].seq, Is.EqualTo(2));
            Assert.That(m.samples[0].ax, Is.EqualTo(0.5f));
            Assert.That(m.samples[1].gx, Is.EqualTo(1.5f));
        }

        [Test]
        public void Parse_V1Motion_BecomesItsOwnSample_OnlyWhereLegacyIsAllowed()
        {
            const string v1 = "{\"type\":\"motion\",\"seq\":7,\"ax\":1.25}";
            var m = StreamProtocol.Parse(v1, legacyAllowed: true, out var error);
            Assert.That(error, Is.Null);
            Assert.That(m.v, Is.EqualTo(StreamProtocol.LegacyVersion));
            Assert.That(m.samples.Single().seq, Is.EqualTo(7));
            Assert.That(m.samples.Single().ax, Is.EqualTo(1.25f));

            Assert.That(StreamProtocol.Parse(v1, legacyAllowed: false, out error), Is.Null);
            Assert.That(error, Does.Contain("v1"));
        }

        [TestCase("not json")]
        [TestCase("{}")]
        [TestCase("{\"type\":\"hello\",\"v\":3,\"sid\":1}")]
        public void Parse_RejectsBadMessages(string json)
        {
            Assert.That(StreamProtocol.Parse(json, legacyAllowed: true, out var error), Is.Null);
            Assert.That(error, Is.Not.Null);
        }

        [Test]
        public void Ack_ReportsSessionCounters()
        {
            Accept(3, 2, 1);
            Accept(6, 5, 4); // packets 4 and 5 were lost; their samples arrive as repeats
            Assert.That(StreamProtocol.Ack(9, session),
                Is.EqualTo("{\"type\":\"ack\",\"v\":2,\"sid\":9,\"last\":6,\"rx\":6,\"dropped\":0,\"recovered\":2}"));
        }
    }
}
