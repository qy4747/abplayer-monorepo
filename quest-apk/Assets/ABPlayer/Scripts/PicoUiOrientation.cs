#if ABPLAYER_PICO
using System;
using UnityEngine;

namespace ABPlayer
{
    // Texture layers and Android Surface swapchains have separate origins. Never reflect the eye buffer.
    internal static class PicoUiOrientation
    {
        const string Preference = "abplayer.pico.ui.flipY.build.v1";
        const string SurfacePreference = "abplayer.pico.surface.flipY.build.v1";
        const string OffPrefix = "off:";
        static readonly string Build = "";
        internal static bool FlipY { get; private set; }
        internal static bool SurfaceFlipY { get; private set; }

        static PicoUiOrientation()
        {
            string model = "", display = "", incremental = "";
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var build = new AndroidJavaClass("android.os.Build");
                Build = build.GetStatic<string>("FINGERPRINT");
                model = build.GetStatic<string>("MODEL");
                display = build.GetStatic<string>("DISPLAY");
                if (model == "B3110")
                {
                    using var version = new AndroidJavaClass("android.os.Build$VERSION");
                    incremental = version.GetStatic<string>("INCREMENTAL");
                }
            }
            catch (AndroidJavaException)
            {
                Debug.LogWarning("[ABPlayerPICO] Could not read all system build details.");
            }
#endif
            string saved = PlayerPrefs.GetString(Preference, "");
            FlipY = Resolve(Build, display, saved, model, incremental);
            // Before the split an explicit choice applied to both kinds of layer.
            SurfaceFlipY = PicoDevice.IsFourSeries
                ? Resolve(Build, display, PlayerPrefs.GetString(SurfacePreference, saved), model, incremental, fourSurface: true)
                : FlipY;
            Debug.Log($"[ABPlayerPICO] OS={display} textureFlipY={FlipY} surfaceFlipY={SurfaceFlipY}");
        }

        static bool Known(string build) => !string.IsNullOrWhiteSpace(build) && build != "unknown";

        static bool Resolve(string build, string display, string saved, string model, string incremental, bool fourSurface = false)
        {
            // Older versions stored the bare fingerprint for an explicit ON.
            if (Known(build))
            {
                if (saved == build) return true;
                if (saved == OffPrefix + build) return false;
            }
            if (model == "B3110")
            {
                // Known upright Space Pro releases, with build IDs for nonstandard display strings.
                return display?.Trim() is not ("6.3.0" or "6.3.1" or "6.3.3") &&
                       incremental is not ("20261128140327" or "20261204022939" or "20261217181554");
            }
            // PICO 4 series uses Vulkan with an Android Surface on OS 5. Keep the OS 6
            // convention separate (6.3 emulator is upright even with a native Quad).
            if (fourSurface)
            {
                string os = display?.Trim() ?? "";
                if (os.StartsWith("5.", StringComparison.Ordinal) ||
                    os.StartsWith("PICO OS 5.", StringComparison.OrdinalIgnoreCase)) return true;
            }
            return display == "6.4" || display?.StartsWith("6.4.", StringComparison.Ordinal) == true;
        }

        internal static void Toggle(bool surface = false)
        {
            if (!surface) FlipY = !FlipY;
            if (surface || !PicoDevice.IsFourSeries)
            {
                SurfaceFlipY = surface ? !SurfaceFlipY : FlipY;
                var player = MyVulkanSurfacePlugin.Instance;
                if (player) player.SyncPicoFlatOrientation();
            }
            if (!Known(Build)) return;
            if (!surface) PlayerPrefs.SetString(Preference, FlipY ? Build : OffPrefix + Build);
            if (PicoDevice.IsFourSeries)
                PlayerPrefs.SetString(SurfacePreference, SurfaceFlipY ? Build : OffPrefix + Build);
            PlayerPrefs.Save();
        }

        internal static Vector4 ReflectDestinationY(Vector4 rect) =>
            new Vector4(rect.x, 1f - rect.y, rect.z, -rect.w);

        static Matrix4x4 ReflectY(Matrix4x4 projection)
        {
            projection.SetRow(1, -projection.GetRow(1));
            return projection;
        }

        // This disabled mono camera normally uses the automatic orthographic projection.
        // Reflect during its existing draw, before MSAA resolve, without an extra 4K blit.
        internal static void RenderFlipped(Camera capture)
        {
            bool previous = GL.invertCulling;
            try
            {
                capture.projectionMatrix = ReflectY(capture.projectionMatrix);
                GL.invertCulling = !previous;
                capture.Render();
            }
            finally
            {
                GL.invertCulling = previous;
                capture.ResetProjectionMatrix();
            }
        }

#if UNITY_EDITOR
        internal static void Check()
        {
            static bool SpacePro(string display, string saved = "", string incremental = "") =>
                Resolve("a", display, saved, "B3110", incremental);
            if (SpacePro("6.3.0") || SpacePro("6.3.1") || SpacePro("6.3.3") ||
                SpacePro("unknown", incremental: "20261128140327") || SpacePro("", incremental: "20261204022939") ||
                SpacePro("PICO OS 6.3.3", incremental: "20261217181554") || !SpacePro("6.3.3", "a") ||
                !SpacePro("PICO OS 6.4 Beta") || !SpacePro("6.3.30") || !SpacePro(null) ||
                SpacePro("6.4.0", "off:a") || !SpacePro("6.4.1", "off:b") || !SpacePro("6.5.0") ||
                !Resolve("b", "6.4.0", "", "other", "") || Resolve("b", "6.40.0", "", "other", "") ||
                Resolve("", "", "", "", "") || Resolve("unknown", null, "unknown", "", ""))
                throw new InvalidOperationException("PICO flip must honor per-build choices and upright Space Pro releases.");
            foreach (string model in new[] { "A8110", "A9210" })
            {
                if (Resolve("a", "5.13.7", "", model, "") ||
                    !Resolve("a", "5.13.7", "", model, "", true) ||
                    !Resolve("a", "PICO OS 5.14.0", "", model, "", true) ||
                    Resolve("a", null, "", model, "", true) ||
                    Resolve("a", "7.0.0", "", model, "", true) ||
                    Resolve("a", "5.13.7", "off:a", model, "", true) ||
                    !Resolve("b", "5.13.8", "off:a", model, "", true) ||
                    Resolve("a", "6.3.0", "", model, "", true) ||
                    !Resolve("a", "6.3.0", "a", model, "", true))
                    throw new InvalidOperationException("PICO 4 texture and Surface correction must be independent.");
            }
            var projection = Matrix4x4.Ortho(-2, 4, -3, 1, .01f, 10);
            var point = new Vector4(-1, .5f, -2, 1);
            var expected = projection * point;
            expected.y *= -1;
            if (ReflectY(projection) * point != expected || ReflectY(ReflectY(projection)) != projection)
                throw new InvalidOperationException("PICO UI correction must reflect only clip-space Y.");
            var page = new Vector4(.625f, .125f, .25f, .5f);
            if (ReflectDestinationY(page) != new Vector4(.625f, .875f, .25f, -.5f) ||
                ReflectDestinationY(ReflectDestinationY(page)) != page)
                throw new InvalidOperationException("PICO stereo page reflection must preserve its eye and horizontal position.");
        }
#endif
    }
}
#endif
