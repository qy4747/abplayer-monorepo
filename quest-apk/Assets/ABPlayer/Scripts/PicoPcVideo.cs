using System;
using System.Text.RegularExpressions;

namespace ABPlayer
{
    internal enum PcHdrRoute { None, Original, Compatibility }

    internal static class PicoPcVideo
    {
        // A desktop playback ticket also grants range access to the original file.
        // Keep the actual compat URL on the part so a failed attempt can use the same ticket.
        static readonly Regex CompatPath = new Regex(
            @"\A/api/quest/media/[A-Za-z0-9_-]+\.[0-9a-f]{64}/compat/index\.m3u8\z");

        internal static string OriginalUrl(string origin, string url, string filename,
            bool hdr, string mode, string reason)
        {
            if (!hdr || mode != "transcode_hdr" || string.IsNullOrEmpty(reason) ||
                !(reason.StartsWith("HDR10 ", StringComparison.Ordinal) ||
                  reason.StartsWith("HLG ", StringComparison.Ordinal)) ||
                string.IsNullOrEmpty(filename) ||
                !(filename.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase) ||
                  filename.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
                  filename.EndsWith(".m4v", StringComparison.OrdinalIgnoreCase) ||
                  filename.EndsWith(".mov", StringComparison.OrdinalIgnoreCase)))
                return null;

            if (!Uri.TryCreate(origin, UriKind.Absolute, out var server) ||
                !Uri.TryCreate(url, UriKind.Absolute, out var media) ||
                (media.Scheme != Uri.UriSchemeHttp && media.Scheme != Uri.UriSchemeHttps) ||
                media.UserInfo.Length != 0 || media.Query.Length != 0 || media.Fragment.Length != 0 ||
                server.GetLeftPart(UriPartial.Authority) != media.GetLeftPart(UriPartial.Authority) ||
                !CompatPath.IsMatch(media.AbsolutePath) ||
                !url.EndsWith(media.AbsolutePath, StringComparison.Ordinal))
                return null;

            return media.GetLeftPart(UriPartial.Authority) +
                media.AbsolutePath.Substring(0, media.AbsolutePath.Length - "/compat/index.m3u8".Length);
        }
    }
}
