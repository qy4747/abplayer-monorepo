using System;
using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace ABPlayer
{
    // Work on compressed bytes off Unity's thread. All pages, prefetches and covers share the same limit.
    internal static class LoungeIO
    {
        static readonly SemaphoreSlim Slots = new(LoungeRules.MaxRequests);
        static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(18) };

        internal static bool HttpUrl(string url) => !string.IsNullOrWhiteSpace(url) && !url.Contains("\\")
            && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            && string.IsNullOrEmpty(uri.UserInfo);

        internal static IEnumerator Run<T>(Func<T> read, Action<T, string> done, CancellationToken cancel = default)
        {
            var task = Task.Run(async () =>
            {
                await Slots.WaitAsync(cancel).ConfigureAwait(false);
                try { cancel.ThrowIfCancellationRequested(); return read(); }
                finally { Slots.Release(); }
            });
            while (!task.IsCompleted) yield return null;
            if (task.IsFaulted)
            {
                var error = task.Exception.GetBaseException();
                if (!cancel.IsCancellationRequested) done(default, error switch
                {
                    InvalidDataException => "格式不支持、文件损坏或超过大小限制",
                    UnauthorizedAccessException => "没有读取权限",
                    FileNotFoundException => "文件已移动，请刷新目录",
                    NotSupportedException => "远程压缩包需要支持分段读取的来源",
                    OperationCanceledException => "请求超时，请重试",
                    _ => "读取失败，请检查来源后重试"
                });
            }
            else if (!task.IsCanceled && !cancel.IsCancellationRequested) done(task.Result, "");
        }

        static HttpResponseMessage Get(LoungeFile file, bool image, CancellationToken cancel, long start = -1, long end = -1)
        {
            string url = file.Url;
            bool sendHeaders = true;
            for (int i = 0; i < 5 && HttpUrl(url); i++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (sendHeaders)
                    foreach (var header in file.Headers)
                        if (!PlaybackSourceDescriptor.IsForbiddenHeader(header.Key) &&
                            !ExternalSourceRules.HasControlOrFormat(header.Value))
                            req.Headers.TryAddWithoutValidation(header.Key, header.Value);
                if (image)
                {
                    req.Headers.Remove("Accept");
                    req.Headers.TryAddWithoutValidation("Accept", "image/jpeg, image/png");
                }
                if (start >= 0) req.Headers.Range = new RangeHeaderValue(start, end);
                var response = Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancel).GetAwaiter().GetResult();
                if (response.IsSuccessStatusCode) return response;
                var loc = response.Headers.Location;
                int status = (int)response.StatusCode;
                response.Dispose();
                if (loc == null || status < 300 || status >= 400) throw new IOException();
                url = new Uri(req.RequestUri, loc).AbsoluteUri;
                sendHeaders &= ExternalSourceRules.IsSameOrigin(file.Url, url);
            }
            throw new IOException();
        }

        internal static Stream OpenArchive(LoungeFile file, CancellationToken token = default)
        {
            if (HttpUrl(file.Url)) return new RangeStream(file, token);
            string localPath = DeviceFolderRules.ExtractLocalFilePath(file.Url);
            return File.OpenRead(string.IsNullOrEmpty(localPath) ? file.Url : localPath);
        }

        internal static byte[] Bytes(LoungeFile file, bool image, CancellationToken cancel = default)
        {
            if (!string.IsNullOrEmpty(file.Entry))
                return LoungeRules.ReadPage(OpenArchive(file, cancel), file.Entry);
            int limit = image ? LoungeRules.MaxImageBytes : LoungeRules.MaxLyricsBytes;
            if (!HttpUrl(file.Url))
            {
#if UNITY_ANDROID && !UNITY_EDITOR
                if (DeviceFolderRules.IsContentUri(file.Url))
                {
                    using var bridge = new UnityEngine.AndroidJavaClass("com.abplayer.xr.DeviceMediaBridge");
                    byte[] contentBytes = bridge.CallStatic<byte[]>("readContentBytes", file.Url, limit);
                    if (contentBytes == null || contentBytes.Length == 0) throw new FileNotFoundException();
                    return contentBytes;
                }
#endif
                string localPath = DeviceFolderRules.ExtractLocalFilePath(file.Url);
                using var local = File.OpenRead(string.IsNullOrEmpty(localPath) ? file.Url : localPath);
                return LoungeRules.ReadBytes(local, local.Length, limit);
            }
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timer.CancelAfter(20000);
            using var response = Get(file, image, timer.Token);
            if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException();
            using var data = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
            using var output = new MemoryStream();
            var chunk = new byte[32768];
            int count;
            while ((count = data.ReadAsync(chunk, 0, chunk.Length, timer.Token).GetAwaiter().GetResult()) > 0)
            {
                if (output.Length + count > limit) throw new InvalidDataException();
                output.Write(chunk, 0, count);
            }
            if (output.Length == 0) throw new InvalidDataException();
            return output.ToArray();
        }

        // ZipArchive first seeks to the central directory. Only fetch that and the requested entry.
        sealed class RangeStream : Stream
        {
            const int Block = 256 * 1024;
            readonly LoungeFile file;
            readonly CancellationToken token;
            long first = -1;
            byte[] block;
            public RangeStream(LoungeFile file, CancellationToken token)
            {
                this.file = file;
                this.token = token;
                if (file.Size <= 0) throw new NotSupportedException();
            }
            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => false;
            public override long Length => file.Size;
            public override long Position { get; set; }
            public override long Seek(long offset, SeekOrigin origin)
            {
                Position = checked(offset + (origin == SeekOrigin.End ? Length : origin == SeekOrigin.Current ? Position : 0));
                if (Position < 0) throw new IOException();
                return Position;
            }
            public override int Read(byte[] buffer, int offset, int count)
            {
                if (Position >= Length || count == 0) return 0;
                token.ThrowIfCancellationRequested();
                if (block == null || Position < first || Position >= first + block.Length)
                {
                    first = Math.Min(Position, Math.Max(0, Length - Block));
                    long end = first + Math.Min(Block, Length - first) - 1;
                    using var timer = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timer.CancelAfter(20000);
                    using var response = Get(file, false, timer.Token, first, end);
                    var range = response.Content.Headers.ContentRange;
                    if (response.StatusCode != HttpStatusCode.PartialContent || range?.From != first ||
                        range.To != end || range.Length != Length) throw new NotSupportedException();
                    using var stream = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
                    block = new byte[end - first + 1];
                    for (int n = 0; n < block.Length;)
                    {
                        int read = stream.ReadAsync(block, n, block.Length - n, timer.Token).GetAwaiter().GetResult();
                        if (read == 0) throw new EndOfStreamException();
                        n += read;
                    }
                }
                int take = Math.Min(count, block.Length - (int)(Position - first));
                Buffer.BlockCopy(block, (int)(Position - first), buffer, offset, take);
                Position += take;
                return take;
            }
            public override void Flush() { }
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
