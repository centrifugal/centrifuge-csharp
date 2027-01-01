using System;
using System.Collections.Generic;
using System.Linq;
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

        private CentrifugeClient NewClient(int minDelayMs, int maxDelayMs)
        {
            void Record(string entry)
            {
                lock (_events) _events.Add(entry);
            }
            _client = new CentrifugeClient(_server.Url, new CentrifugeClientOptions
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
            await _server.SendRawAsync(new[] { (byte)before.Length }.Concat(before).Concat(page ? Page : NotAReply).ToArray());
            var after = Message("after");
            await _server.SendRawAsync(new[] { (byte)after.Length }.Concat(after).ToArray());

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
