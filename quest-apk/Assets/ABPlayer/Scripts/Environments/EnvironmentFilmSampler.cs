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
#if !ABPLAYER_PICO
        const float SampleIntervalSeconds = 0.045f; // ~22 Hz cap matches Quest 20 Hz lighting export
#endif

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
            layout = player.VideoTextureLayout;
#if ABPLAYER_PICO
            // A depth-matched mesh can be several decoder frames behind. Its
            // bound RGB is one mono image, unlike a pre-rendered SBS surface.
            if (player.OnDevice3DMeshActive && !player.FlatOverlayVisible)
            {
                var mat = Relighted.GetSpaitalVideoMaterial();
                if (mat && mat.mainTexture && mat.HasProperty("_OnDevice3D") && mat.GetFloat("_OnDevice3D") > .5f)
                {
                    layout = 0;
                    return mat.mainTexture;
                }
            }
#endif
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

#if ABPLAYER_PICO
            int width = Mathf.Clamp(requestedSize.x > 0 ? requestedSize.x * 2 : 512, 32, 2048);
            int height = Mathf.Clamp(requestedSize.y > 0 ? requestedSize.y * 2 : 288, 32, 2048);
#else
            int width = Mathf.Clamp(requestedSize.x > 0 ? requestedSize.x : 256, 32, 512);
            int height = Mathf.Clamp(requestedSize.y > 0 ? requestedSize.y : 144, 32, 512);
#endif
            bool recreated = EnsureMirror(width, height);
#if ABPLAYER_PICO
            if (!mirror || !mirror.IsCreated())
            {
                ReleaseMirror();
                return false;
            }
#endif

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

            bool sourceChanged = recreated || !hasValidFrame || src != lastSource ||
                !string.Equals(session, lastSessionId) || layout != lastStereoLayout;
#if ABPLAYER_PICO
            var stamp = (player.CurrentTrackId, player.NativeBuffersThisSelection, src.updateCount);
            if (!sourceChanged && lastFrame == stamp && lastGain == player.ToneGain && lastOffset == player.ToneOffset &&
                Mathf.Abs(player.ToneSaturation - lastSaturation) <= 1e-4f &&
                (!playing || now < nextSampleAt)) return true;
            lastFrame = stamp;
            lastGain = player.ToneGain;
            lastOffset = player.ToneOffset;
            lastSaturation = player.ToneSaturation;
            nextSampleAt = now + (player.NativeBuffersThisSelection > 0 ? .1f : 1f / 60);
#else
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
#endif

            copyMaterial.SetFloat(StereoLayoutId, layout);
            copyMaterial.SetFloat(SourceIsGammaId, Application.platform == RuntimePlatform.Android ? 1f : 0f);
            copyMaterial.SetVector(VideoToneGainId, player.ToneGain);
            copyMaterial.SetVector(VideoToneOffsetId, player.ToneOffset);
            copyMaterial.SetFloat(VideoSaturationId, player.ToneSaturation);

            var prevActive = RenderTexture.active;
            try
            {
                Graphics.Blit(src, mirror, copyMaterial, 0);
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
                ResolutionManager.FilmCopies++;
#endif
            }
            finally
            {
                RenderTexture.active = prevActive;
            }

#if !ABPLAYER_PICO
            lastFrame = stamp;
            lastGain = player.ToneGain;
            lastOffset = player.ToneOffset;
            lastSaturation = player.ToneSaturation;
#endif
            lastSource = src;
            lastSessionId = session;
            lastStereoLayout = layout;
#if !ABPLAYER_PICO
            nextSampleAt = now + SampleIntervalSeconds;
#endif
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
#if ABPLAYER_PICO
            // A paused player won't deliver another frame after an Android surface loss.
            // Rebuild the mirror and force a fresh copy of the current frame.
            if (mirror && mirror.IsCreated() && mirror.width == width && mirror.height == height) return false;
#else
            if (mirror && mirror.width == width && mirror.height == height) return false;
#endif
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
