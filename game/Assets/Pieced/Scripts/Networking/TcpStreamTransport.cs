using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace Pieced.Networking
{
    /// <summary>
    /// Newline-delimited messages, one connection per sender. Each connection is read on its own background thread.
    /// A browser that opens the address gets a plain "reachable" page.
    /// </summary>
    public sealed class TcpStreamTransport : IStreamTransport
    {
        public string Name => "tcp";
        public int BoundPort { get; private set; }

        private readonly ConcurrentQueue<TransportEvent> inbox = new ConcurrentQueue<TransportEvent>();
        private readonly Dictionary<string, TcpClient> sockets = new Dictionary<string, TcpClient>(); // guarded by itself
        private const int PollMicroseconds = 100_000;
        private TcpListener listener;
        private Thread acceptThread;
        private volatile bool running;
        private int nextConnectionId;

        public void Start(int port)
        {
            if (listener != null) throw new InvalidOperationException("Already started.");
            var accepting = new TcpListener(IPAddress.Any, port);
            accepting.Start();
            listener = accepting;
            BoundPort = ((IPEndPoint)accepting.LocalEndpoint).Port;
            running = true;
            acceptThread = new Thread(() => AcceptLoop(accepting)) { IsBackground = true, Name = "Pieced Stream TCP Accept" };
            acceptThread.Start();
        }

        public void Stop()
        {
            running = false;
            acceptThread?.Join(1000); // the loop polls, so it notices within PollMicroseconds
            acceptThread = null;
            listener?.Stop();
            listener = null;
            lock (sockets)
            {
                foreach (var socket in sockets.Values) Close(socket);
                sockets.Clear();
            }
            while (inbox.TryDequeue(out _)) { }
        }

        public void Dispose() => Stop();

        public bool TryDequeue(out TransportEvent e) => inbox.TryDequeue(out e);

        public void Send(string clientKey, string message)
        {
            TcpClient socket;
            lock (sockets) sockets.TryGetValue(clientKey, out socket);
            if (socket == null) return;
            var bytes = Encoding.UTF8.GetBytes(message + "\n");
            try { socket.GetStream().Write(bytes, 0, bytes.Length); }
            catch (Exception) { } // the read loop notices the broken connection and reports it
        }

        public void Disconnect(string clientKey)
        {
            TcpClient socket;
            lock (sockets)
            {
                if (!sockets.TryGetValue(clientKey, out socket)) return;
                sockets.Remove(clientKey);
            }
            Close(socket); // the read loop ends; it reports nothing more because the key is gone
        }

        /// <summary>Shutdown first: it reliably wakes a thread blocked reading the socket, which Close alone may not.</summary>
        private static void Close(TcpClient socket)
        {
            try { socket.Client.Shutdown(SocketShutdown.Both); }
            catch (Exception) { } // already closed
            socket.Close();
        }

        private void AcceptLoop(TcpListener accepting)
        {
            while (running)
            {
                TcpClient socket;
                try
                {
                    if (!accepting.Server.Poll(PollMicroseconds, SelectMode.SelectRead)) continue;
                    socket = accepting.AcceptTcpClient();
                }
                catch (Exception) { return; } // listener stopped
                socket.NoDelay = true;
                int id = Interlocked.Increment(ref nextConnectionId);
                string endpoint = socket.Client.RemoteEndPoint?.ToString();
                string key = $"tcp#{id} {endpoint}";
                lock (sockets) sockets[key] = socket;
                inbox.Enqueue(new TransportEvent(TransportEventKind.Connected, key, endpoint, null));
                new Thread(() => ReadLoop(key, endpoint, socket)) { IsBackground = true, Name = $"Pieced Stream TCP {id}" }.Start();
            }
        }

        private void ReadLoop(string key, string endpoint, TcpClient socket)
        {
            try
            {
                var stream = socket.GetStream();
                using var reader = new StreamReader(stream, Encoding.UTF8);
                string line = reader.ReadLine();
                if (line != null && IsHttpRequest(line))
                {
                    // Someone opened the address in a browser: answer so it doubles as a reachability check.
                    var body = $"Pieced motion stream is reachable on port {BoundPort}.\nConnect with the Pieced phone app, not a browser.\n";
                    var response = "HTTP/1.1 200 OK\r\nContent-Type: text/plain; charset=utf-8\r\nConnection: close\r\n" +
                                   $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}";
                    var bytes = Encoding.UTF8.GetBytes(response);
                    stream.Write(bytes, 0, bytes.Length);
                    inbox.Enqueue(new TransportEvent(TransportEventKind.Browser, key, endpoint, null));
                    return;
                }
                for (; running && line != null; line = reader.ReadLine())
                    if (line.Length > 0) inbox.Enqueue(new TransportEvent(TransportEventKind.Message, key, endpoint, line));
            }
            catch (Exception) { } // socket closed or reset
            finally
            {
                bool known;
                lock (sockets) known = sockets.Remove(key);
                socket.Close();
                if (running && known) inbox.Enqueue(new TransportEvent(TransportEventKind.Disconnected, key, endpoint, null));
            }
        }

        private static bool IsHttpRequest(string line) =>
            line.Contains(" HTTP/") && (line.StartsWith("GET ") || line.StartsWith("HEAD ") || line.StartsWith("POST "));
    }
}
