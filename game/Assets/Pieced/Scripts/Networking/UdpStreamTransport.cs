using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace Pieced.Networking
{
    /// <summary>One message per datagram. Senders have no connection: the server times them out.</summary>
    public sealed class UdpStreamTransport : IStreamTransport
    {
        public string Name => "udp";
        public int BoundPort { get; private set; }

        private readonly ConcurrentQueue<TransportEvent> inbox = new ConcurrentQueue<TransportEvent>();
        private readonly ConcurrentDictionary<string, IPEndPoint> endpoints = new ConcurrentDictionary<string, IPEndPoint>();
        private const int PollMicroseconds = 100_000;
        private UdpClient socket;
        private Thread thread;
        private volatile bool running;

        public void Start(int port)
        {
            if (socket != null) throw new InvalidOperationException("Already started.");
            var udp = new UdpClient(new IPEndPoint(IPAddress.Any, port));
            IgnoreConnectionResets(udp);
            socket = udp;
            BoundPort = ((IPEndPoint)udp.Client.LocalEndPoint).Port;
            running = true;
            thread = new Thread(() => ReceiveLoop(udp)) { IsBackground = true, Name = "Pieced Stream UDP" };
            thread.Start();
        }

        public void Stop()
        {
            running = false;
            thread?.Join(1000); // the loop polls, so it notices within PollMicroseconds
            thread = null;
            socket?.Close();    // only after the thread is done: closing a socket doesn't unblock Receive on every runtime
            socket = null;
            endpoints.Clear();
            while (inbox.TryDequeue(out _)) { }
        }

        public void Dispose() => Stop();

        public bool TryDequeue(out TransportEvent e) => inbox.TryDequeue(out e);

        public void Send(string clientKey, string message)
        {
            var udp = socket;
            if (udp == null || !endpoints.TryGetValue(clientKey, out var endpoint)) return;
            var bytes = Encoding.UTF8.GetBytes(message);
            try { udp.Send(bytes, bytes.Length, endpoint); }
            catch (SocketException) { } // e.g. no route; the sender will notice the missing acks
            catch (ObjectDisposedException) { }
        }

        public void Disconnect(string clientKey) => endpoints.TryRemove(clientKey, out _);

        private void ReceiveLoop(UdpClient udp)
        {
            var remote = new IPEndPoint(IPAddress.Any, 0);
            while (running)
            {
                byte[] data;
                try
                {
                    if (!udp.Client.Poll(PollMicroseconds, SelectMode.SelectRead)) continue;
                    data = udp.Receive(ref remote);
                }
                catch (SocketException) // closed, or an ICMP error caused by an ack
                {
                    if (!running) return;
                    Thread.Sleep(1);
                    continue;
                }
                catch (ObjectDisposedException) { return; }

                string endpoint = remote.ToString();
                string key = "udp " + endpoint;
                endpoints[key] = new IPEndPoint(remote.Address, remote.Port);
                if (data.Length > StreamProtocol.MaxDatagram)
                {
                    inbox.Enqueue(new TransportEvent(TransportEventKind.Rejected, key, endpoint,
                        $"{data.Length}-byte datagram exceeds {StreamProtocol.MaxDatagram} bytes"));
                    continue;
                }
                string text;
                try { text = Encoding.UTF8.GetString(data); }
                catch (ArgumentException) { text = ""; }
                inbox.Enqueue(new TransportEvent(TransportEventKind.Message, key, endpoint, text));
            }
        }

        /// <summary>
        /// On Windows, an ack sent to a sender that has quit makes the next Receive throw ConnectionReset.
        /// Turn that off where supported; elsewhere the receive loop just retries.
        /// </summary>
        private static void IgnoreConnectionResets(UdpClient udp)
        {
            const int SIO_UDP_CONNRESET = -1744830452;
            try { udp.Client.IOControl(SIO_UDP_CONNRESET, new byte[] { 0 }, null); }
            catch (Exception) { } // not Windows
        }
    }
}
