using System;
using System.Collections.Generic;

namespace Pieced.Networking
{
    /// <summary>
    /// Per-sender bookkeeping, independent of transport and of Unity: which motion samples were already handled
    /// (v2 senders repeat recent samples in every packet), drops, recoveries, and which pose is newest.
    /// Mirrors ClientSession in tools/stream/pieced_stream.py.
    /// </summary>
    public sealed class StreamSession
    {
        public long LastSequence { get; private set; } = -1;
        public long LastPoseSequence { get; private set; } = -1;
        /// <summary>Samples and poses handled (each counted once).</summary>
        public long Received { get; private set; }
        /// <summary>Motion samples never received: gaps in seq.</summary>
        public long Dropped { get; private set; }
        /// <summary>Motion samples received only as a repeat because their own packet was lost.</summary>
        public long Recovered { get; private set; }

        private readonly List<MotionWire> sorted = new List<MotionWire>(4);
        private static readonly Comparison<MotionWire> BySequence = (a, b) => a.seq.CompareTo(b.seq);

        /// <summary>
        /// Fills <paramref name="fresh"/> with the samples not handled before, oldest first.
        /// <paramref name="samples"/> is one packet's list, newest first.
        /// </summary>
        public void AcceptMotion(IReadOnlyList<MotionWire> samples, List<MotionWire> fresh)
        {
            fresh.Clear();
            if (samples == null || samples.Count == 0) return;
            var newest = samples[0];
            bool started = LastSequence >= 0; // on the first packet, older samples aren't recoveries
            sorted.Clear();
            for (int i = 0; i < samples.Count; i++)
                if (samples[i] != null) sorted.Add(samples[i]);
            sorted.Sort(BySequence);
            foreach (var sample in sorted)
            {
                if (sample.seq <= LastSequence) continue;
                if (started)
                {
                    Dropped += sample.seq - LastSequence - 1;
                    if (!ReferenceEquals(sample, newest)) Recovered++;
                }
                LastSequence = sample.seq;
                Received++;
                fresh.Add(sample);
            }
        }

        /// <summary>True if this pose is newer than the last one used.</summary>
        public bool AcceptPose(long seq)
        {
            if (seq <= LastPoseSequence) return false;
            LastPoseSequence = seq;
            Received++;
            return true;
        }
    }
}
