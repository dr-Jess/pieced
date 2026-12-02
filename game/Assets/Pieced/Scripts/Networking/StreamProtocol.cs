using System;
using UnityEngine;

namespace Pieced.Networking
{
    /// <summary>Protocol constants, parsing and the ack message. Knows nothing about transports. See tools/stream/README.md.</summary>
    public static class StreamProtocol
    {
        public const int Version = 2;
        public const int LegacyVersion = 1;
        /// <summary>Largest UDP datagram the game accepts, in bytes.</summary>
        public const int MaxDatagram = 1200;
        public const float DefaultClientTimeout = 2f;
        public const float AckInterval = 1f;

        /// <summary>
        /// Parses one message. Returns null and sets <paramref name="error"/> if it is invalid, has an unknown version,
        /// or is a legacy v1 message on a transport other than TCP. A v1 motion message gets itself as its only sample,
        /// so callers can treat every motion message alike.
        /// </summary>
        public static WireMessage Parse(string json, bool legacyAllowed, out string error)
        {
            WireMessage message;
            try { message = JsonUtility.FromJson<WireMessage>(json); }
            catch (Exception) { message = null; }
            if (message == null || string.IsNullOrEmpty(message.type)) { error = "invalid JSON"; return null; }

            if (message.v == 0) message.v = LegacyVersion;
            if (message.v == LegacyVersion)
            {
                if (!legacyAllowed) { error = "protocol v1 is only accepted over TCP"; return null; }
                if (message.type == "motion") message.samples = new MotionWire[] { message };
            }
            else if (message.v != Version) { error = $"unknown protocol version {message.v}"; return null; }

            error = null;
            return message;
        }

        public static string Ack(long sid, StreamSession session) => FormattableString.Invariant(
            $"{{\"type\":\"ack\",\"v\":{Version},\"sid\":{sid},\"last\":{session.LastSequence},\"rx\":{session.Received},\"dropped\":{session.Dropped},\"recovered\":{session.Recovered}}}");
    }
}
