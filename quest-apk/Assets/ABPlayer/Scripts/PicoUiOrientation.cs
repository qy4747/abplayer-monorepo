#if ABPLAYER_PICO
using System;
using UnityEngine;

namespace ABPlayer
{
    // The UI quads and the flat Android window need the same compositor correction.
    internal static class PicoUiOrientation
    {
        const string Preference = "abplayer.pico.ui.flipY.build.v1";
        const string OffPrefix = "off:";
        static readonly string Build = "";
        internal static bool FlipY { get; private set; }

        static PicoUiOrientation()
        {
            string display = "";
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var build = new AndroidJavaClass("android.os.Build");
                Build = build.GetStatic<string>("FINGERPRINT");
                display = build.GetStatic<string>("DISPLAY");
            }
            catch (AndroidJavaException)
            {
                Debug.LogWarning("[ABPlayerPICO] Could not read all system build details.");
            }
#endif
            FlipY = Resolve(Build, display, PlayerPrefs.GetString(Preference, ""));
        }

        static bool Known(string build) => !string.IsNullOrWhiteSpace(build) && build != "unknown";

        static bool Resolve(string build, string display, string saved)
        {
            // Older versions stored the bare fingerprint for an explicit ON.
            if (Known(build))
            {
                if (saved == build) return true;
                if (saved == OffPrefix + build) return false;
            }
            return display == "6.4" || display?.StartsWith("6.4.", StringComparison.Ordinal) == true;
        }

        internal static void Toggle()
        {
            FlipY = !FlipY;
            var player = MyVulkanSurfacePlugin.Instance;
            if (player) player.SyncPicoFlatOrientation();
            if (!Known(Build)) return;
            PlayerPrefs.SetString(Preference, FlipY ? Build : OffPrefix + Build);
            PlayerPrefs.Save();
        }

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
            if (!Resolve("a", "6.4", "") || !Resolve("a", "6.4.0", "") || !Resolve("a", "6.4.0", "a") ||
                Resolve("a", "6.4.0", "off:a") || !Resolve("b", "6.4.1", "off:a") ||
                !Resolve("a", "6.3.3", "a") || Resolve("a", "6.3.3", "") || Resolve("b", "6.5.0", "a") ||
                Resolve("b", "6.40.0", "") || Resolve("", "", "") || Resolve("unknown", null, "unknown"))
                throw new InvalidOperationException("PICO flip must honor per-build choices and default on only for OS 6.4.");
            var projection = Matrix4x4.Ortho(-2, 4, -3, 1, .01f, 10);
            var point = new Vector4(-1, .5f, -2, 1);
            var expected = projection * point;
            expected.y *= -1;
            if (ReflectY(projection) * point != expected || ReflectY(ReflectY(projection)) != projection)
                throw new InvalidOperationException("PICO UI correction must reflect only clip-space Y.");
        }
#endif
    }
}
#endif
