using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ABPlayer
{
    // Only immutable, public CDN thumbnails. The directory is disposable Android app cache.
    internal sealed class BilibiliCoverStore
    {
        const int MaxBytes = 96 * 1024 * 1024, MaxFiles = 2048;
        internal const int MaxImageBytes = 1024 * 1024;
        static readonly Regex Thumbnail = new(
            @"\Ahttps://i[0-9]{1,2}\.hdslb\.com/bfs/(?:archive|face)/[a-f0-9]{32,64}\.(?:jpe?g|png)@(?:960|160)w\.(?:jpg|png)\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        internal static bool Eligible(string url) => url != null && Thumbnail.IsMatch(url);
        static readonly Regex Restricted = new(@"no-store|no-cache|private|max-age\s*=\s*0\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        internal static bool Cacheable(string cacheControl) => cacheControl == null || !Restricted.IsMatch(cacheControl);

        readonly string directory;
        readonly ConcurrentDictionary<string, long> sizes = new();
        readonly Queue<string> oldest = new();
        long bytes;
        int pending;
        internal readonly Task Indexed;

        internal BilibiliCoverStore(string cacheRoot)
        {
            directory = Path.Combine(cacheRoot, "bili-thumbs-v1");
            Indexed = Task.Run(() =>
            {
                try
                {
                    var dir = Directory.CreateDirectory(directory);
                    foreach (var file in dir.EnumerateFiles("*.thumb").OrderBy(f => f.LastWriteTimeUtc))
                        Track(file.FullName, file.Length);
                    Trim();
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            });
        }

        string PathFor(string url)
        {
            using var sha = SHA256.Create();
            string key = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(url))).Replace("-", "");
            return Path.Combine(directory, key + ".thumb");
        }

        internal string Lookup(string url)
        {
            if (!Eligible(url)) return null;
            string path = PathFor(url);
            return sizes.TryGetValue(path, out long length) && length > 0 && length <= MaxImageBytes
                ? new Uri(path).AbsoluteUri : null;
        }

        internal Task Save(string url, byte[] data)
        {
            if (!Eligible(url) || data == null || data.Length == 0 || data.Length > MaxImageBytes ||
                Volatile.Read(ref pending) >= 8)
                return Task.CompletedTask;
            Interlocked.Increment(ref pending);
            return Indexed.ContinueWith(_ =>
            {
                lock (oldest)
                {
                    try
                    {
                        Directory.CreateDirectory(directory);
                        string path = PathFor(url), tmp = Path.Combine(directory, "incoming.tmp");
                        File.WriteAllBytes(tmp, data);
                        File.Delete(path);
                        File.Move(tmp, path);
                        Track(path, data.Length);
                        Trim();
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    finally { Interlocked.Decrement(ref pending); }
                }
            }, TaskScheduler.Default);
        }

        void Track(string path, long length)
        {
            if (sizes.TryGetValue(path, out long old)) bytes -= old;
            else oldest.Enqueue(path);
            sizes[path] = length;
            bytes += length;
        }

        void Trim()
        {
            while (oldest.Count > MaxFiles || bytes > MaxBytes)
            {
                string path = oldest.Peek();
                File.Delete(path);
                oldest.Dequeue();
                if (sizes.TryRemove(path, out long length)) bytes -= length;
            }
        }
    }
}
