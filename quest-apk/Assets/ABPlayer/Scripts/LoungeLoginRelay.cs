using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace ABPlayer
{
    // A one-use display on a trusted LAN. The provider session, cookies and plugin API
    // never leave the headset. The only payload a paired browser gets is a QR image.
    internal sealed class LoungeLoginRelay : IDisposable
    {
        readonly TcpListener listener;
        readonly Timer deadline;
        readonly string host;
        readonly object gate = new();
        TcpClient current;
        string image;
        int attempts = 5;
        volatile bool closed, delivered;
        internal bool Delivered => delivered;
        internal bool Closed => closed;
        internal string Address => "http://" + host;
        internal string Pin { get; }

        internal static bool PrivateV4(IPAddress ip)
        {
            if (ip == null || ip.AddressFamily != AddressFamily.InterNetwork) return false;
            var b = ip.GetAddressBytes();
            return b[0] == 10 || b[0] == 172 && b[1] >= 16 && b[1] <= 31 || b[0] == 192 && b[1] == 168;
        }

        internal LoungeLoginRelay(IPAddress bind, byte[] png, int seconds)
        {
            if (!PrivateV4(bind) && !IPAddress.Loopback.Equals(bind))
                throw new ArgumentException("A local interface is required");
            if (png == null || png.Length == 0) throw new ArgumentException("Missing login image");
            image = Convert.ToBase64String(png);
            var random = new byte[4];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(random);
            Pin = (BitConverter.ToUInt32(random, 0) % 1000000).ToString("D6", CultureInfo.InvariantCulture);
            listener = new TcpListener(bind, 0);
            try
            {
                listener.Start(4);
                host = listener.LocalEndpoint.ToString();
                deadline = new Timer(_ => Dispose(), null, Math.Clamp(seconds, 1, 180) * 1000, Timeout.Infinite);
                new Thread(Serve) { IsBackground = true, Name = "Music QR display" }.Start();
            }
            catch { Dispose(); throw; }
        }

        void Serve()
        {
            try
            {
                while (!closed && attempts > 0 && !delivered)
                {
                    using var client = listener.AcceptTcpClient();
                    lock (gate)
                    {
                        if (closed) return;
                        current = client;
                    }
                    try
                    {
                        client.ReceiveTimeout = client.SendTimeout = 2200;
                        using var stream = client.GetStream();
                        Respond(stream);
                    }
                    catch (IOException) { }
                    catch (SocketException) { }
                    finally { lock (gate) current = null; }
                }
            }
            catch (Exception) { /* Shutdown, timeout or a lost Wi-Fi interface. */ }
            finally { Dispose(); }
        }

        const string Form = "<form method='post' action='/show'><p>输入头显上的六位配对码</p>" +
            "<input aria-label='配对码' name='pin' inputmode='numeric' maxlength='6' pattern='[0-9]{6}' required autocomplete='off' autofocus>" +
            "<button>显示二维码</button></form>";

        void Respond(NetworkStream stream)
        {
            // Accept only a small, same-origin browser form. No URL parameters, files,
            // proxying, redirects, persistent connections or client-provided HTML.
            var buf = new byte[8192];
            int used = 0, end = -1;
            while (end < 0 && used < buf.Length && !closed)
            {
                int read = stream.Read(buf, used, buf.Length - used);
                if (read <= 0) return;
                int first = Math.Max(0, used - 3);
                used += read;
                for (int i = first; i <= used - 4; i++)
                    if (buf[i] == 13 && buf[i+1] == 10 && buf[i+2] == 13 && buf[i+3] == 10)
                    { end = i + 4; break; }
            }
            if (closed || end < 0) return;
            var lines = Encoding.ASCII.GetString(buf, 0, end - 4).Split(new[] { "\r\n" }, StringSplitOptions.None);
            bool validHost = false, form = false;
            int length = -1;
            for (int i = 1; i < lines.Length; i++)
            {
                int split = lines[i].IndexOf(':');
                if (split < 1) return;
                string value = lines[i].Substring(split + 1).Trim();
                switch (lines[i].Substring(0, split).Trim().ToLowerInvariant())
                {
                    case "host":
                        if (validHost || value != host) return;
                        validHost = true;
                        break;
                    case "origin":
                        if (value != Address) return;
                        break;
                    case "content-length":
                        if (length >= 0 || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out length)) return;
                        break;
                    case "transfer-encoding": return;
                    case "content-type": form = value == "application/x-www-form-urlencoded"; break;
                }
            }
            if (!validHost) return;
            if (lines[0] == "GET / HTTP/1.1") { Reply(stream, "200 OK", Form); return; }
            if (lines[0] != "POST /show HTTP/1.1" || !form || length != 10)
            {
                Reply(stream, "400 Bad Request", "请从头显显示的地址重新打开。");
                return;
            }
            while (used - end < length && !closed)
            {
                if (used == buf.Length) return;
                int read = stream.Read(buf, used, buf.Length - used);
                if (read <= 0) return;
                used += read;
            }
            if (closed) return;
            if (Encoding.ASCII.GetString(buf, end, length) != "pin=" + Pin)
            {
                attempts--;
                Reply(stream, "403 Forbidden", attempts > 0 ? "配对码不正确" + Form : "请在头显中重新开启跨屏登录");
                return;
            }
            Reply(stream, "200 OK", "<p>用音乐 App 扫码，核对账号后确认登录</p>" +
                "<img alt='登录二维码' src='data:image/png;base64," + image + "'><p>完成后请关闭此页</p>");
            delivered = true;
        }

        static void Reply(NetworkStream stream, string status, string content)
        {
            var body = Encoding.UTF8.GetBytes("<!doctype html><html lang='zh'><meta charset='utf-8'>" +
                "<meta name='viewport' content='width=device-width, initial-scale=1'><title>ABPlayer · 音乐登录</title>" +
                "<style>body{margin:12vh auto;background:#101520;color:#f6f9ff;text-align:center;font:19px system-ui}" +
                "input,button{font:inherit;padding:12px;border-radius:12px;border:0;margin:6px}input{width:9em;text-align:center;letter-spacing:.2em}" +
                "button{background:#addef6;color:#101520}img{width:min(82vw,366px);image-rendering:pixelated}</style>" +
                "<h2>ABPlayer · 音乐登录</h2>" + content + "</html>");
            var header = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\nConnection: close\r\nContent-Type: text/html; charset=utf-8\r\n" +
                "Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nX-Content-Type-Options: nosniff\r\n" +
                "Content-Security-Policy: default-src 'none'; img-src data:; style-src 'unsafe-inline'; frame-ancestors 'none'; form-action 'self'; base-uri 'none'\r\n" +
                "Content-Length: " + body.Length.ToString(CultureInfo.InvariantCulture) + "\r\n\r\n");
            stream.Write(header, 0, header.Length);
            stream.Write(body, 0, body.Length);
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (closed) return;
                closed = true;
                deadline?.Dispose();
                listener.Stop();
                current?.Close();
                image = null;
            }
        }
    }
}
