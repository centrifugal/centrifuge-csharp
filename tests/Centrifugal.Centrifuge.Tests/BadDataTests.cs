using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Centrifugal.Centrifuge;
using Centrifugal.Centrifuge.Protocol;
using Google.Protobuf;
using Xunit;

namespace Centrifugal.Centrifuge.Tests
{
    /// <summary>
    /// Data that can't be decoded, usually the login page of a public network: the client tells the
    /// application and reconnects, and the delay grows while connections keep ending this way.
    /// </summary>
    [Collection("Integration")]
    public class BadDataTests : IAsyncLifetime
    {
        /// <summary>Breaks the framing: the transport reports it.</summary>
        private static readonly byte[] Page = Encoding.UTF8.GetBytes("<html>Please log in</html>");

        /// <summary>A whole message that isn't a reply: the client reports it.</summary>
        private static readonly byte[] NotAReply = { 0x02, 0xFF, 0xFF };

        private readonly FakeCentrifugoServer _server = new();
        private readonly List<string> _events = new();
        private CentrifugeClient? _client;

        public Task InitializeAsync() => _server.StartAsync();

        public async Task DisposeAsync()
        {
            if (_client != null) await _client.DisposeAsync();
            await _server.DisposeAsync();
        }

        private CentrifugeClient NewClient(int minDelayMs, int maxDelayMs, string? url = null)
        {
            void Record(string entry)
            {
                lock (_events) _events.Add(entry);
            }
            _client = new CentrifugeClient(url ?? _server.Url, new CentrifugeClientOptions
            {
                MinReconnectDelay = TimeSpan.FromMilliseconds(minDelayMs),
                MaxReconnectDelay = TimeSpan.FromMilliseconds(maxDelayMs),
            });
            _client.Connecting += (_, e) => Record($"connecting {e.Code} {e.Reason}");
            _client.Connected += (_, _) => Record("connected");
            _client.Error += (_, _) => Record("error");
            _client.Message += (_, e) => Record("message " + Encoding.UTF8.GetString(e.Data.Span));
            return _client;
        }

        private string[] Events()
        {
            lock (_events) return _events.ToArray();
        }

        private static byte[] Message(string text) =>
            new Reply { Push = new Push { Message = new Message { Data = ByteString.CopyFromUtf8(text) } } }.ToByteArray();

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ReportedAndReconnects(bool page)
        {
            var client = NewClient(1, 10);
            client.Connect();
            await client.ReadyAsync(TimeSpan.FromSeconds(5));

            // What came before it is handled, what follows it isn't.
            var before = Message("before");
            var bad = _server.SendRawAsync(new[] { (byte)before.Length }.Concat(before).Concat(page ? Page : NotAReply).ToArray());
            var after = Message("after");
            // Started at once, so that it goes to the same connection, which the client may close first.
            var late = _server.SendRawAsync(new[] { (byte)after.Length }.Concat(after).ToArray());
            await bad;
            try { await late; } catch (WebSocketException) { }

            for (var i = 0; i < 500 && Events().Count(e => e == "connected") < 2; i++) await Task.Delay(10);
            Assert.Equal(
                new[] { "connecting 0 connect called", "connected", "message before", "error", "connecting 1 bad data", "connected" },
                Events());
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        [InlineData(false, true)]
        public async Task InsteadOfTheConnectReplyIsReportedOnce(bool page, bool handlerReconnects)
        {
            var connects = 0;
            _server.OnCommand = cmd =>
            {
                if (cmd.Connect == null || Interlocked.Increment(ref connects) != 1) return null;
                _ = _server.SendRawAsync(page ? Page : NotAReply);
                return FakeCentrifugoServer.NoReply;
            };
            var client = NewClient(1, 10);
            if (handlerReconnects)
            {
                client.Error += (_, _) =>
                {
                    client.Disconnect();
                    client.Connect();
                };
            }
            client.Connect();
            for (var i = 0; i < 500 && !Events().Contains("connected"); i++) await Task.Delay(10);
            Assert.Equal(
                handlerReconnects
                    ? new[] { "connecting 0 connect called", "error", "connecting 0 connect called", "connected" }
                    : new[] { "connecting 0 connect called", "error", "connected" },
                Events());
        }

        /// <summary>In one write with the handshake: it is there before the client knows that it is connected.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task WithTheHandshakeIsReportedOnce(bool page)
        {
            var payload = page ? Page : NotAReply;
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            _ = Task.Run(async () =>
            {
                using var conn = await listener.AcceptTcpClientAsync();
                var stream = conn.GetStream();
                var buffer = new byte[8192];
                var request = "";
                while (!request.Contains("\r\n\r\n"))
                {
                    var n = await stream.ReadAsync(buffer, 0, buffer.Length);
                    if (n == 0) return;
                    request += Encoding.ASCII.GetString(buffer, 0, n);
                }
                var key = request.Split(new[] { "\r\n" }, StringSplitOptions.None)
                    .First(l => l.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase)).Split(':')[1].Trim();
                using var sha1 = SHA1.Create();
                var accept = Convert.ToBase64String(sha1.ComputeHash(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                var reply = Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                    "Sec-WebSocket-Protocol: centrifuge-protobuf\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n")
                    .Concat(new byte[] { 0x82, (byte)payload.Length }).Concat(payload).ToArray();
                await stream.WriteAsync(reply, 0, reply.Length);
                while (await stream.ReadAsync(buffer, 0, buffer.Length) > 0) { }
            });
            try
            {
                var client = NewClient(30000, 60000, $"ws://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}");
                client.Connect();
                for (var i = 0; i < 500 && !Events().Contains("error"); i++) await Task.Delay(10);
                await Task.Delay(200); // a second one would come right after
                Assert.Equal(new[] { "connecting 0 connect called", "error" }, Events());
            }
            finally
            {
                listener.Stop();
            }
        }

        /// <summary>A faulty server may send it after every connect, which alone starts the delay from the minimum.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task DelayGrowsWhileConnectionsEndThisWay(bool page)
        {
            var client = NewClient(20, 30000);
            var connects = 0;
            client.Connected += (_, _) =>
            {
                Interlocked.Increment(ref connects);
                _ = _server.SendRawAsync(page ? Page : NotAReply);
            };
            client.Connect();
            await Task.Delay(2000);
            // About 50 or more with a delay that doesn't grow.
            Assert.InRange(Volatile.Read(ref connects), 2, 20);
        }
    }
}
