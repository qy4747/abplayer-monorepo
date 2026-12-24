using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// Shared single-eye, color-space-correct mipmapped film sampler for virtual environments.
    /// Prevents sRGB double-gamma washout on Android external textures and prevents SBS/OU
    /// stereo frames from reflecting side-by-side double images onto water/clouds.
    /// </summary>
    internal sealed class EnvironmentFilmSampler
    {
        const string CopyShaderResourcePath = "Shaders/ABPlayerEnvironmentFilmCopy";
        const float SampleIntervalSeconds = 0.045f; // ~22 Hz cap matches Quest 20 Hz lighting export

        static readonly int StereoLayoutId = Shader.PropertyToID("_StereoLayout");
        static readonly int SourceIsGammaId = Shader.PropertyToID("_SourceIsGamma");
        static readonly int VideoToneGainId = Shader.PropertyToID("_VideoToneGain");
        static readonly int VideoToneOffsetId = Shader.PropertyToID("_VideoToneOffset");
        static readonly int VideoSaturationId = Shader.PropertyToID("_VideoSaturation");

        Material copyMaterial;
        RenderTexture mirror;
        Texture lastSource;
        uint lastPhotoUpdate;
        (string track, int buffer, uint updates) lastFrame;
        Vector4 lastGain, lastOffset;
        float lastSaturation = 1f;
        string lastSessionId;
        int lastStereoLayout = -1;
        float nextSampleAt;
        bool hasValidFrame;

        public RenderTexture Texture => hasValidFrame ? mirror : null;
        public int Width => mirror ? mirror.width : 0;
        public float AverageLod => mirror ? Mathf.Floor(Mathf.Log(Mathf.Max(mirror.width, mirror.height), 2f)) : 0f;

        internal static Texture FilmSource(MyVulkanSurfacePlugin player, out int layout)
        {
            // Mesh depth is paired with one mono frame from the RGB ring.
            // Do not light the room with a newer decoder image or unpack twice.
            if (player.OnDevice3DMeshActive && !player.FlatOverlayVisible && player.OnDeviceDepth)
            {
                var rgb = player.OnDeviceDepth.ActiveSyncedRgbTexture;
                if (rgb && rgb.IsCreated())
                {
                    layout = 0;
                    return rgb;
                }
            }
            layout = player.StereoLayout;
            return player.VideoTexture;
        }

        public bool Sample(MyVulkanSurfacePlugin player, Vector2Int requestedSize, Texture2D photo = null)
        {
            if (!photo && (!player || !player.HasFrame || !player.VideoTexture ||
                Relighted.GetNotInFeedOrJustSwitchedToAFeedButNoVideoPlaying()))
            {
                hasValidFrame = false;
                return false;
            }

            if (!photo && !EnsureCopyMaterial())
            {
                hasValidFrame = false;
                return false;
            }

            int width = Mathf.Clamp(requestedSize.x > 0 ? requestedSize.x : 256, 32, 512);
            int height = Mathf.Clamp(requestedSize.y > 0 ? requestedSize.y : 144, 32, 512);
            bool recreated = EnsureMirror(width, height);
            if (!mirror || !mirror.IsCreated())
            {
                ReleaseMirror();
                return false;
            }

            if (photo)
            {
                // The original photo is already single-eye and colour managed.
                // A negative layout also forces a refresh when returning to video.
                if (!recreated && hasValidFrame && lastStereoLayout == -1 &&
                    lastSource == photo && lastPhotoUpdate == photo.updateCount) return true;
                var active = RenderTexture.active;
                try { Graphics.Blit(photo, mirror); }
                finally { RenderTexture.active = active; }
                lastSource = photo;
                lastPhotoUpdate = photo.updateCount;
                lastStereoLayout = -1;
                hasValidFrame = true;
                return true;
            }

            Texture src = FilmSource(player, out int layout);
            string session = player.currentTrackedPlaySessionId;
            bool playing = player.IsPlaying != null && player.IsPlaying.Value;
            float now = Time.unscaledTime;

            var stamp = (player.CurrentTrackId, player.NativeBuffersThisSelection, src.updateCount);
            bool reset = recreated || !hasValidFrame || !string.Equals(session, lastSessionId) ||
                player.CurrentTrackId != lastFrame.track || layout != lastStereoLayout ||
                player.ToneGain != lastGain || player.ToneOffset != lastOffset ||
                Mathf.Abs(player.ToneSaturation - lastSaturation) > 1e-4f;
            if (!reset)
            {
                // A rotating depth ring should still respect the Quest copy budget.
                // Paused seeks, in-place frame updates and tone edits must repaint.
                if (playing && now < nextSampleAt) return true;
                if (src == lastSource && stamp == lastFrame && (!playing || player.NativeBuffersThisSelection > 0)) return true;
            }

            copyMaterial.SetFloat(StereoLayoutId, layout);
            copyMaterial.SetFloat(SourceIsGammaId, Application.platform == RuntimePlatform.Android ? 1f : 0f);
            copyMaterial.SetVector(VideoToneGainId, player.ToneGain);
            copyMaterial.SetVector(VideoToneOffsetId, player.ToneOffset);
            copyMaterial.SetFloat(VideoSaturationId, player.ToneSaturation);

            var prevActive = RenderTexture.active;
            try
            {
                Graphics.Blit(src, mirror, copyMaterial, 0);
            }
            finally
            {
                RenderTexture.active = prevActive;
            }

            lastFrame = stamp;
            lastGain = player.ToneGain;
            lastOffset = player.ToneOffset;
            lastSaturation = player.ToneSaturation;
            lastSource = src;
            lastSessionId = session;
            lastStereoLayout = layout;
            nextSampleAt = now + SampleIntervalSeconds;
            hasValidFrame = true;
            return true;
        }

        bool EnsureCopyMaterial()
        {
            if (copyMaterial) return true;
            var shader = Resources.Load<Shader>(CopyShaderResourcePath);
            if (!shader) return false;
            copyMaterial = new Material(shader) { hideFlags = HideFlags.DontSave };
            return true;
        }

        bool EnsureMirror(int width, int height)
        {
            if (mirror && mirror.IsCreated() && mirror.width == width && mirror.height == height)
                return false;
            ReleaseMirror();
            mirror = new RenderTexture(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
            {
                name = "ABPlayer Environment Film Mirror",
                useMipMap = true,
                autoGenerateMips = true,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Trilinear,
                hideFlags = HideFlags.DontSave
            };
            mirror.Create();
            return true;
        }

        public void ReleaseMirror()
        {
            hasValidFrame = false;
            lastSource = null;
            lastSessionId = null;
            lastStereoLayout = -1;
            if (!mirror) return;
            if (RenderTexture.active == mirror) RenderTexture.active = null;
            mirror.Release();
            if (Application.isPlaying) Object.Destroy(mirror);
            else Object.DestroyImmediate(mirror);
            mirror = null;
        }

        public void Dispose()
        {
            ReleaseMirror();
            if (!copyMaterial) return;
            if (Application.isPlaying) Object.Destroy(copyMaterial);
            else Object.DestroyImmediate(copyMaterial);
            copyMaterial = null;
        }
    }
}
