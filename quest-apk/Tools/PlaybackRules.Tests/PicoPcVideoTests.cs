using Xunit;

namespace ABPlayer.Tests
{
    public sealed class PicoPcVideoTests
    {
        const string Origin = "http://127.0.0.1:18770";
        const string Path = "/api/quest/media/eyJmaWxlIjoxfQ-_.0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        const string Hls = "/compat/index.m3u8";
        const string Url = Origin + Path + Hls;

        [Theory]
        [InlineData("片子.MKV", "HDR10 色调映射转 SDR")]
        [InlineData("video.mp4", "HLG 色调映射转 SDR")]
        [InlineData("A.mov", "HLG 色调映射转 SDR")]
        [InlineData("A.m4v", "HDR10 色调映射转 SDR")]
        public void OriginalReusesOnlyTheMediaTicket(string file, string reason)
        {
            Assert.Equal(Origin + Path, PicoPcVideo.OriginalUrl(Origin, Url, file, true, "transcode_hdr", reason));
        }

        [Theory]
        [InlineData("video.mp4", false, "transcode_hdr", "HDR10 色调映射转 SDR")]
        [InlineData("video.mp4", true, "direct", "HDR10 色调映射转 SDR")]
        [InlineData("video.mp4", true, "remux_audio", "HDR10 色调映射转 SDR")]
        [InlineData("video.mkv", true, "transcode_hdr", "杜比视界 色调映射转 SDR")]
        [InlineData("video.mkv", true, "transcode_hdr", null)]
        [InlineData("video.m2ts", true, "transcode_hdr", "HDR10 色调映射转 SDR")]
        public void OtherFormatsKeepDesktopPlan(string file, bool hdr, string mode, string reason)
        {
            Assert.Null(PicoPcVideo.OriginalUrl(Origin, Url, file, hdr, mode, reason));
        }

        [Theory]
        [InlineData("http://127.0.0.1:18771" + Path + Hls)]
        [InlineData("https://127.0.0.1:18770" + Path + Hls)]
        [InlineData("http://user@127.0.0.1:18770" + Path + Hls)]
        [InlineData("http://example.org:18770" + Path + Hls)]
        [InlineData(Origin + Path)]
        [InlineData(Origin + Path + "/more" + Hls)]
        [InlineData(Origin + "/api/quest/media/wrong" + Hls)]
        [InlineData(Url + "?key=abc")]
        [InlineData(Url + "#x")]
        public void NonCanonicalOrUnrelatedUrlsAreNeverRewritten(string url)
        {
            Assert.Null(PicoPcVideo.OriginalUrl(Origin, url, "a.mp4", true, "transcode_hdr", "HDR10 色调映射转 SDR"));
        }
    }
}
