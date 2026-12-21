#if ABPLAYER_PICO
using System;
using UnityEngine;

namespace ABPlayer
{
    // The UI quads and the flat Android window need the same compositor correction.
    // Keep the original key so existing headset calibrations still apply.
    internal static class PicoUiOrientation
    {
        const string Preference = "abplayer.pico.ui.flipY.build.v1";
        static readonly string Build = ReadBuild();
        internal static bool FlipY { get; private set; } = Matches(Build, PlayerPrefs.GetString(Preference, ""));

        static string ReadBuild()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var build = new AndroidJavaClass("android.os.Build");
                return build.GetStatic<string>("FINGERPRINT");
            }
            catch (AndroidJavaException)
            {
                Debug.LogWarning("[ABPlayerPICO] System build unavailable, UI correction is session-only.");
            }
#endif
            return "";
        }

        static bool Known(string build) => !string.IsNullOrWhiteSpace(build) && build != "unknown";
        static bool Matches(string build, string saved) => Known(build) && build == saved;

        internal static void Toggle()
        {
            FlipY = !FlipY;
            var player = MyVulkanSurfacePlugin.Instance;
            if (player) player.SyncPicoFlatOrientation();
            if (FlipY && Known(Build)) PlayerPrefs.SetString(Preference, Build);
            else PlayerPrefs.DeleteKey(Preference);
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
            if (!Matches("beta1", "beta1") || Matches("beta2", "beta1") || Matches("stable", "") ||
                Matches("", "") || Matches("unknown", "unknown"))
                throw new InvalidOperationException("PICO UI correction must match a known system build.");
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
