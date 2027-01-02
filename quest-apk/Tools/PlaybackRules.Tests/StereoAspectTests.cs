using ABPlayer;
using Xunit;

public class StereoAspectTests
{
    [Theory]
    [InlineData(1, 3840, 1920, 3840)]
    [InlineData(2, 1920, 3840, 3840)]
    [InlineData(0, 1920, 1920, 3840)]
    [InlineData(1, 3840, 2160, 4320)]
    [InlineData(1, 4096, 2048, 4320)]
    [InlineData(1, 3841, 1920, 4320)]
    [InlineData(1, 7680, 3840, 7680)]
    [InlineData(0, 3840, 1920, 7680)]
    [InlineData(1, 0, 0, 7680)]
    public void Vr180SizesTheSurfaceByTheLargerEyeDimension(int layout, int w, int h, int expected)
    {
        foreach (var platform in new[]
        {
            HeadsetPlatformId.Quest3, HeadsetPlatformId.Quest3S,
            HeadsetPlatformId.PicoSpacePro, HeadsetPlatformId.Pico4, HeadsetPlatformId.Pico4Ultra
        })
        {
            Assert.Equal(expected, StereoAspect.PanoSurfaceWidth(platform, true, layout, w, h));
            Assert.Equal(7680, StereoAspect.PanoSurfaceWidth(platform, false, layout, w, h));
        }
        Assert.Equal(7680, StereoAspect.PanoSurfaceWidth(HeadsetPlatformId.Quest2, true, layout, w, h));
    }

    [Theory]
    [InlineData(3840, 2160, 1)] // Unmarked Half-SBS, e.g. RESCENE With
    [InlineData(852, 480, 1)]
    [InlineData(3840, 1080, 1)]
    [InlineData(1920, 1080, 2)]
    [InlineData(1920, 2160, 2)]
    [InlineData(1920, 800, 1)]
    [InlineData(1920, 1600, 2)]
    [InlineData(1440, 1080, 2)]
    [InlineData(2880, 1080, 1)]
    public void UnmarkedKeepsTheSplitUntilHalfIsChosen(int w, int h, int layout)
    {
        float eye = (float)w / h * (layout == 1 ? .5f : 2f);
        Assert.Equal(eye, StereoAspect.Display(eye, layout, StereoPacking.Auto, w, h));
        Assert.Equal((float)w / h, StereoAspect.Display(eye, layout, StereoPacking.Half, w, h), 5);
        Assert.Equal(eye, StereoAspect.Display(eye, layout, StereoPacking.Full, w, h));
    }

    [Theory]
    [InlineData(1, "movie.HSBS.mkv", true)]
    [InlineData(1, "左右全宽 3D", false)]
    [InlineData(1, "Half-SBS", true)]
    [InlineData(1, "movie.FSBS.mkv", false)]
    [InlineData(2, "上下半高", true)]
    [InlineData(2, "movie.Full_OU", false)]
    [InlineData(2, "movie.HTB.mp4", true)]
    public void NamedPackingBeatsAmbiguousShape(int layout, string name, bool half)
    {
        Assert.True(StereoAspect.HasLayoutTag(layout, name));
        var hint = StereoAspect.Hint(layout, name);
        Assert.Equal(half ? StereoPacking.Half : StereoPacking.Full, hint);
        float eye = half ? 1.6f : layout == 1 ? .9f : 3.6f;
        Assert.Equal(half ? eye * (layout == 1 ? 2f : .5f) : eye,
            StereoAspect.Display(eye, layout, hint, 0, 0));
    }

    [Theory]
    [InlineData("五分钟左右的舞台")]
    [InlineData("上下班通勤")]
    [InlineData("【3D】建模入门")]
    [InlineData("3D立体声")]
    [InlineData("全高清 4K")]
    [InlineData("SBS 人气歌谣")]
    public void OrdinaryTitlesDoNotSupplyStereoTags(string title)
    {
        Assert.False(StereoAspect.HasLayoutTag(1, title));
        Assert.False(StereoAspect.HasLayoutTag(2, title));
    }

    [Fact]
    public void UnmarkedAndOtherLayoutsDoNotForcePacking()
    {
        const string title = "[4K60帧左右3D] RESCENE《With》";
        Assert.True(StereoAspect.HasLayoutTag(1, title));
        Assert.Equal(StereoPacking.Auto, StereoAspect.Hint(1, title));
        Assert.Equal(StereoPacking.Auto, StereoAspect.Hint(1, "Movie.Full-OU"));
        Assert.Equal(StereoPacking.Auto, StereoAspect.Hint(2, "全高清 上下3D"));
        Assert.Equal(1.8f, StereoAspect.Display(1.8f, 0, StereoPacking.Half, 0, 0));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void PixelAspectAlreadyRestoredByDecoderIsNotAppliedTwice(int layout)
    {
        float eye = 16f / 9f;
        Assert.Equal(eye, StereoAspect.Display(eye, layout, StereoPacking.Half, 3840, 2160));
    }
}
