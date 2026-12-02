using System;

namespace Pieced.Networking
{
    /// <summary>Which transports MotionStreamServer listens on.</summary>
    public enum StreamTransportMode { Udp, Tcp, Both }

    public enum TransportEventKind
    {
        /// <summary>A connection opened (TCP only; UDP senders appear with their first message).</summary>
        Connected,
        /// <summary>One whole message (a datagram, or a line).</summary>
        Message,
        /// <summary>A connection closed (TCP only; UDP senders are timed out by the server).</summary>
        Disconnected,
        /// <summary>A browser checked reachability and was answered (TCP only).</summary>
        Browser,
        /// <summary>A packet was dropped before parsing (e.g. an oversized datagram).</summary>
        Rejected,
    }

    public readonly struct TransportEvent
    {
        public readonly TransportEventKind kind;
        /// <summary>Identifies the remote sender within its transport, e.g. "udp 10.0.0.5:52311".</summary>
        public readonly string clientKey;
        public readonly string endpoint;
        /// <summary>The message text for Message, a reason for Rejected, else null.</summary>
        public readonly string payload;

        public TransportEvent(TransportEventKind kind, string clientKey, string endpoint, string payload)
        {
            this.kind = kind; this.clientKey = clientKey; this.endpoint = endpoint; this.payload = payload;
        }
    }

    /// <summary>
    /// Moves whole messages between the game and its senders. Implementations receive on background threads and
    /// queue events; the server drains them on the main thread. Framing (datagrams, newlines) is the transport's job;
    /// the protocol is not.
    /// </summary>
    public interface IStreamTransport : IDisposable
    {
        /// <summary>"udp" or "tcp".</summary>
        string Name { get; }
        int BoundPort { get; }
        /// <summary>Starts listening. 0 lets the OS pick a port (see BoundPort). Throws SocketException on failure.</summary>
        void Start(int port);
        void Stop();
        bool TryDequeue(out TransportEvent e);
        /// <summary>Sends one message to a sender; silently does nothing if it is gone.</summary>
        void Send(string clientKey, string message);
        /// <summary>Forgets a sender (TCP closes its connection).</summary>
        void Disconnect(string clientKey);
    }
}
