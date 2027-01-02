using System;
using System.Text.RegularExpressions;

namespace ABPlayer
{
    internal enum StereoPacking { Auto, Half, Full }

    // Layout selects the eye rectangles. Packing only changes the shape of the flat screen.
    internal static class StereoAspect
    {
        // VR180 writes two square eyes side by side, even when the decoder delivers OU or mono.
        internal static int PanoSurfaceWidth(HeadsetPlatformId platform, bool vr180, int layout, int width, int height)
        {
            if (!vr180 || (platform != HeadsetPlatformId.Quest3 && platform != HeadsetPlatformId.Quest3S
                && platform != HeadsetPlatformId.PicoSpacePro && platform != HeadsetPlatformId.Pico4
                && platform != HeadsetPlatformId.Pico4Ultra)
                || width <= 0 || height <= 0 || layout < 0 || layout > 2) return 7680;
            int eyeWidth = layout == 1 ? (width + 1) / 2 : width;
            int eyeHeight = layout == 2 ? (height + 1) / 2 : height;
            int edge = Math.Max(eyeWidth, eyeHeight);
            return edge <= 1920 ? 3840 : edge <= 2160 ? 4320 : 7680;
        }

        static readonly Regex Sbs = PackingTag("sbs", "宽");
        static readonly Regex Ou = PackingTag("ou|tb|tab", "高(?!清)");
        static readonly Regex SbsLayout = LayoutTag("左右", "宽");
        static readonly Regex OuLayout = LayoutTag("上下", "高(?!清)");

        static Regex PackingTag(string layout, string axis) => new Regex(
            $@"(?<![a-z0-9])(?<code>(?<half>half|h)|full|f)[\s_.-]?(?:{layout})(?![a-z0-9])|(?:(?<half>半)|全){axis}",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static Regex LayoutTag(string direction, string axis) => new Regex(
            $@"{direction}[\s_.-]*(?:3d|[半全]{axis})|(?:3d|[半全]{axis})[\s_.-]*{direction}",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Ordinary titles can mention 左右, 上下, 3D or 全高清 without being stereoscopic.
        internal static bool HasLayoutTag(int layout, string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            return (layout == 1 ? SbsLayout : OuLayout).IsMatch(name) ||
                (layout == 1 ? Sbs : Ou).Match(name).Groups["code"].Success;
        }

        internal static StereoPacking Hint(int layout, string name)
        {
            if (string.IsNullOrEmpty(name) || (layout != 1 && layout != 2)) return StereoPacking.Auto;
            var match = (layout == 1 ? Sbs : Ou).Match(name);
            return !match.Success ? StereoPacking.Auto :
                match.Groups["half"].Success ? StereoPacking.Half : StereoPacking.Full;
        }

        // Media3 already includes pixel aspect ratio and the split in eyeAspect.
        // A 2:1 SBS or 1:2 OU pixel aspect can already have undone the squeeze.
        internal static float Display(float eyeAspect, int layout, StereoPacking packing, int width, int height)
        {
            // Unmarked SBS/OU retains the original split. Frame dimensions alone
            // cannot distinguish a squeezed picture from native portrait footage.
            if (packing != StereoPacking.Half || (layout != 1 && layout != 2)) return eyeAspect;
            if (width > 0 && height > 0 && Math.Abs(eyeAspect * height / width - 1f) < .01f)
                return eyeAspect;
            return eyeAspect * (layout == 1 ? 2f : .5f);
        }
    }
}
