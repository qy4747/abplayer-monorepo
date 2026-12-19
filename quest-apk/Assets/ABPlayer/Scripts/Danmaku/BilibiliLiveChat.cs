using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ABPlayer
{
    // One independent, receive-only connection per room. Unity only drains the bounded queue.
    internal sealed class BilibiliLiveChat : IDisposable
    {
        const int MaxPacket = 1024 * 1024;
        readonly ConcurrentQueue<DanmakuItem> messages = new();
        readonly CancellationTokenSource lifetime = new();
        readonly Task reader;
        volatile bool joined;
        public bool Joined => joined;
        public bool Finished => reader.IsCompleted;

        internal BilibiliLiveChat(Uri endpoint, string auth)
        {
            reader = Task.Run(async () =>
            {
                try { await Read(endpoint, auth, lifetime.Token).ConfigureAwait(false); }
                catch (Exception) { /* Network and framing failures only end this chat session. Never log tokens. */ }
            });
        }

        public void Dispose()
        {
            lifetime.Cancel();
            reader.ContinueWith(_ => lifetime.Dispose(), TaskScheduler.Default);
        }

        internal bool TryTake(out DanmakuItem item) => messages.TryDequeue(out item);

        static byte[] Packet(int op, string text)
        {
            byte[] payload = Encoding.UTF8.GetBytes(text);
            var packet = new byte[16 + payload.Length];
            for (int i = 0; i < 4; i++) packet[i] = (byte)(packet.Length >> (24 - i * 8));
            packet[5] = 16;
            packet[7] = 1;
            packet[11] = (byte)op;
            packet[15] = 1;
            Buffer.BlockCopy(payload, 0, packet, 16, payload.Length);
            return packet;
        }

        async Task Read(Uri endpoint, string auth, CancellationToken stop)
        {
            using var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("Origin", "https://live.bilibili.com");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            using var abort = timeout.Token.Register(socket.Abort);
            timeout.CancelAfter(12000);
            await socket.ConnectAsync(endpoint, timeout.Token).ConfigureAwait(false);
            Task Send(int op, string body) => socket.SendAsync(new ArraySegment<byte>(Packet(op, body)),
                WebSocketMessageType.Binary, true, timeout.Token);
            await Send(7, auth).ConfigureAwait(false);
            Task pulse = Task.Delay(25000, timeout.Token);
            var buffer = new byte[16384];
            using var message = new MemoryStream();
            while (!timeout.IsCancellationRequested)
            {
                var receive = socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token);
                while (await Task.WhenAny(receive, pulse).ConfigureAwait(false) != receive)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    await Send(2, "[object Object]").ConfigureAwait(false);
                    pulse = Task.Delay(25000, timeout.Token);
                }
                var frame = await receive.ConfigureAwait(false);
                if (frame.MessageType != WebSocketMessageType.Binary || message.Length + frame.Count > MaxPacket) return;
                message.Write(buffer, 0, frame.Count);
                if (!frame.EndOfMessage) continue;
                Parse(message.GetBuffer(), (int)message.Length, false);
                message.SetLength(0);
                if (joined) timeout.CancelAfter(65000);
            }
        }

        static int Int32At(byte[] data, int i) =>
            data[i] << 24 | data[i + 1] << 16 | data[i + 2] << 8 | data[i + 3];

        void Parse(byte[] data, int length, bool nested)
        {
            for (int p = 0; p + 16 <= length;)
            {
                int size = Int32At(data, p), header = data[p+4] << 8 | data[p+5];
                if (header < 16 || size < header || size > length - p) throw new InvalidDataException();
                int version = data[p+6] << 8 | data[p+7], op = Int32At(data, p+8);
                int offset = p + header, count = size - header;
                p += size;
                if (op == 8)
                {
                    if ((int?)JObject.Parse(Encoding.UTF8.GetString(data, offset, count))["code"] != 0)
                        throw new InvalidDataException();
                    joined = true;
                }
                if (op != 5 || !joined) continue;
                if (version == 2 && !nested && count > 6)
                {
                    // Protocol 2 carries a zlib wrapper around one or more message packets.
                    using var input = new MemoryStream(data, offset + 2, count - 6, false);
                    using var inflate = new DeflateStream(input, CompressionMode.Decompress);
                    using var plain = new MemoryStream();
                    var block = new byte[8192];
                    int n;
                    while ((n = inflate.Read(block, 0, block.Length)) != 0)
                    {
                        if (plain.Length + n > MaxPacket) throw new InvalidDataException();
                        plain.Write(block, 0, n);
                    }
                    Parse(plain.GetBuffer(), (int)plain.Length, true);
                    continue;
                }
                if (version > 1 || count > 65536) continue;
                try
                {
                    var row = JObject.Parse(Encoding.UTF8.GetString(data, offset, count));
                    if (row["cmd"]?.ToString().Split(':')[0] != "DANMU_MSG" ||
                        row["info"] is not JArray info || info.Count < 2 || info[1].Type != JTokenType.String) continue;
                    string content = BilibiliDanmakuProtobuf.SanitizeContent((string)info[1]);
                    if (string.IsNullOrWhiteSpace(content)) continue;
                    var meta = info[0] as JArray;
                    uint color = meta?.Count > 3 && uint.TryParse(meta[3].ToString(), out var rgb) ? rgb & 0xffffffu : 0xffffffu;
                    int mode = meta?.Count > 1 && int.TryParse(meta[1].ToString(), out var m) && (m == 4 || m == 5) ? m : 1;
                    messages.Enqueue(new DanmakuItem { Content = content, Color = color, Mode = mode, Weight = 10 });
                    while (messages.Count > 24 && messages.TryDequeue(out _)) { }
                }
                catch (JsonException) { /* Skip a malformed individual event. */ }
            }
        }
    }
}
