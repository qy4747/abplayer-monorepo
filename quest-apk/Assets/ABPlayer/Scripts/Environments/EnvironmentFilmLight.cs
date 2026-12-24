using UnityEngine;

namespace ABPlayer
{
    // One low-frequency emitter map per active environment. Both eyes and the
    // glass capture use the same world-space light, independent of head pose.
    internal sealed partial class EnvironmentFilmLight
    {
        static readonly int Radiance = Shader.PropertyToID("_ABPFilmRadiance");
        static readonly int Origin = Shader.PropertyToID("_ABPFilmOrigin");
        static readonly int Right = Shader.PropertyToID("_ABPFilmRight");
        static readonly int Up = Shader.PropertyToID("_ABPFilmUp");
        static readonly int Front = Shader.PropertyToID("_ABPFilmFront");
        static readonly int Immersion = Shader.PropertyToID("_ABPFilmImmersion");
        static readonly int HouseDim = Shader.PropertyToID("_ABPHouseDimming");
        static readonly int History = Shader.PropertyToID("_History");
        static readonly int Adaptation = Shader.PropertyToID("_Adaptation");
        static readonly int Layout = Shader.PropertyToID("_StereoLayout");
        static readonly int Gamma = Shader.PropertyToID("_SourceIsGamma");
        static readonly int Gain = Shader.PropertyToID("_VideoToneGain");
        static readonly int Offset = Shader.PropertyToID("_VideoToneOffset");
        static readonly int Saturation = Shader.PropertyToID("_VideoSaturation");

        Material filter;
        RenderTexture sourceGrid, current, previous;
        internal RenderTexture UnfilteredVideo => valid && !sampledPhoto ? sourceGrid : null;
        Texture source;
        string session, track;
        int layout, buffers;
        uint updates;
        Vector4 gain, offset;
        float saturation = 1f;
        float lastChange, lastStep;
        bool valid, unavailable, sampledPhoto;
        float appliedDim;
        internal float AppliedPower { get; private set; }

        static RenderTexture Target(int width, int height, RenderTextureFormat format)
        {
            var rt = new RenderTexture(width, height, 0, format, RenderTextureReadWrite.Linear)
            {
                name = "ABPlayer film light " + width,
                wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Trilinear,
                useMipMap = true, autoGenerateMips = true, hideFlags = HideFlags.HideAndDontSave
            };
            rt.Create();
            return rt;
        }

        bool Prepare()
        {
            if (unavailable) return false;
            if (!filter)
            {
                var shader = Resources.Load<Shader>("Shaders/EnvironmentFilmLight");
                if (!shader || !shader.isSupported)
                {
                    unavailable = true;
                    Debug.LogWarning("[FilmLight] Using the scene's original lighting (filter unavailable).");
                    return false;
                }
                filter = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            }
            if (sourceGrid && sourceGrid.IsCreated() && current && current.IsCreated() &&
                previous && previous.IsCreated()) return true;
            ReleaseTargets();
            var format = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf)
                ? RenderTextureFormat.ARGBHalf : RenderTextureFormat.ARGB32;
            sourceGrid = Target(128, 64, format);
            previous = Target(8, 4, format);
            current = Target(8, 4, format);
            if (sourceGrid.IsCreated() && current.IsCreated() && previous.IsCreated()) return true;
            ReleaseTargets();
            unavailable = true;
            Debug.LogWarning("[FilmLight] Using the scene's original lighting (allocation failed).");
            return false;
        }

        public void Tick(MyVulkanSurfacePlugin player, in EnvironmentFilmFrame frame, bool camp)
        {
            float dim = frame.UsePlaybackLighting ? frame.HouseDimming : 0f;
            if (!frame.HasLinkedImage || !frame.ScreenTransform || (!frame.PhotoSource && !player))
            {
                Stop(dim);
                return;
            }
            if (!Prepare()) { Stop(dim); return; }
            float alpha;
            if (frame.PhotoSource)
            {
                var photo = frame.PhotoSource;
                // Unity already samples this sRGB texture in linear space. Never
                // apply decoder tone controls or blend the previous slide into it.
                if (!valid || !sampledPhoto || source != photo || updates != photo.updateCount)
                {
                    Filter(photo, true, 0, false, Vector4.one, Vector4.zero, Vector2.one, camp, true);
                    source = photo;
                    updates = photo.updateCount;
                    valid = sampledPhoto = true;
                }
                alpha = Relighted.GetCurrentPhotoVisualAlpha();
            }
            else
            {
                var rgb = EnvironmentFilmSampler.FilmSource(player, out int packing);
                if (!rgb) { Stop(dim); return; }
                UpdateVideo(player, rgb, packing, camp);
                sampledPhoto = false;
                alpha = Relighted.GetCurrentFlatVideoVisualAlpha();
            }
            // Always rebind geometry and exposure, even for a static image.
            float blend = Mathf.Clamp01(frame.ImmersiveRelightBlend);
            float power = ScreenPower(in frame) * alpha * frame.ArrivalProgress;
            Bind(frame.ScreenCenter, frame.ScreenRightHalf, frame.ScreenUpHalf, power, blend, frame.HouseDimming);
        }

        void UpdateVideo(MyVulkanSurfacePlugin player, Texture rgb, int packing, bool camp)
        {
            bool reset = !valid || sampledPhoto || session != player.currentTrackedPlaySessionId ||
                track != player.CurrentTrackId || layout != packing;
            bool dirty = reset || source != rgb || buffers != player.NativeBuffersThisSelection ||
                updates != rgb.updateCount || gain != player.ToneGain || offset != player.ToneOffset ||
                Mathf.Abs(saturation - player.ToneSaturation) > 1e-4f;
            float now = Time.unscaledTime;
            // Some Unity texture providers replace their contents in-place.
            dirty |= player.NativeBuffersThisSelection == 0 && player.IsPlaying != null &&
                player.IsPlaying.Value && now - lastChange >= 1f/60;
            if (dirty)
            {
                session = player.currentTrackedPlaySessionId;
                track = player.CurrentTrackId;
                layout = packing;
                source = rgb;
                buffers = player.NativeBuffersThisSelection;
                updates = rgb.updateCount;
                gain = player.ToneGain;
                offset = player.ToneOffset;
                saturation = player.ToneSaturation;
                lastChange = now;
            }
            // Let the tiny history settle between movie frames and on pause.
            float settle = camp ? 5f : .4f;
            if (dirty || lastStep - lastChange < settle)
            {
                float dt = Mathf.Clamp(now - lastStep, 0f, .05f);
                // Match FixedVenueAdapter.FilterCampLight for the dark campsite.
                float rise = 1f - Mathf.Exp(-dt * (camp ? 1.45f : 24f));
                float fall = camp ? rise : 1f - Mathf.Exp(-dt * 15f);
                bool snap = (reset && !camp) || now - lastChange >= settle;
                Filter(rgb, dirty, packing, Application.platform == RuntimePlatform.Android,
                    gain, offset, snap ? Vector2.one : new Vector2(rise, fall), camp, reset, saturation);
                lastStep = now;
                valid = true;
            }
        }

        void Filter(Texture rgb, bool dirty, int packing, bool gamma, Vector4 tone, Vector4 bias,
            Vector2 rates, bool camp = false, bool clear = false, float sat = 1f)
        {
            var active = RenderTexture.active;
            try
            {
                if (dirty)
                {
                    filter.SetFloat(Layout, packing);
                    filter.SetFloat(Gamma, gamma ? 1f : 0f);
                    filter.SetVector(Gain, tone);
                    filter.SetVector(Offset, bias);
                    filter.SetFloat(Saturation, sat);
                    Graphics.Blit(rgb, sourceGrid, filter, 0);
                }
                // Never sample the render target being written. A new session
                // must not sample any uninitialized or previous track texels.
                filter.SetTexture(History, clear || rates.x >= 1f ? Texture2D.blackTexture : current);
                filter.SetVector(Adaptation, new Vector4(rates.x, rates.y, camp ? 1f : 0f, 0));
                Graphics.Blit(sourceGrid, previous, filter, 1);
                (current, previous) = (previous, current);
            }
            finally { RenderTexture.active = active; }
        }

        static float Power(float exposure, float blend) => Mathf.Lerp(.85f * Mathf.Sqrt(exposure), 1.25f, blend);

        static float ScreenPower(in EnvironmentFilmFrame frame)
        {
            float exposure = Mathf.Clamp01(frame.EnvironmentBrightness / BrightnessController.DEFAULT_BRIGHTNESS);
            float blend = frame.ImmersiveRelightBlend;
            if (!frame.UsePlaybackLighting) return Power(exposure, blend);
            // The immersive emitter also works with the house lights at zero.
            // Fade it in with the dimmer so the first frame cannot flash at full power.
            return frame.PlaybackBlend * Mathf.Lerp(.28f * Mathf.Sqrt(exposure), 1.05f, blend);
        }

#if UNITY_EDITOR
        // The standalone screening room and passthrough previews have no room slider.
        void Bind(Vector3 center, Vector3 right, Vector3 up, float power, float blend) =>
            Bind(center, right, up, power, blend, blend);
#endif

        void Bind(Vector3 center, Vector3 right, Vector3 up, float power, float blend, float houseDim)
        {
            float w = right.magnitude, h = up.magnitude;
            if (w < .001f || h < .001f) { Stop(houseDim); return; }
            right /= w;
            up /= h;
            var front = -Vector3.Cross(right, up).normalized;
            Shader.SetGlobalVector(Origin, new Vector4(center.x, center.y, center.z, 1f/h));
            Shader.SetGlobalVector(Right, new Vector4(right.x, right.y, right.z, w/h));
            Shader.SetGlobalVector(Up, new Vector4(up.x, up.y, up.z, h/w));
            Shader.SetGlobalVector(Front, new Vector4(front.x, front.y, front.z, power));
            Shader.SetGlobalFloat(Immersion, blend);
            Shader.SetGlobalFloat(HouseDim, houseDim);
            appliedDim = houseDim;
            AppliedPower = power;
            Shader.SetGlobalTexture(Radiance, current);
        }

        // The room can remain dim while the decoder has temporarily lost its
        // texture. Always clear the emitter on unlink and both on scene exit.
        public void Stop(float houseDim = 0f)
        {
            if (appliedDim != houseDim)
            {
                Shader.SetGlobalFloat(HouseDim, houseDim);
                appliedDim = houseDim;
            }
            if (!valid) return;
            AppliedPower = 0f;
            valid = false;
            source = null;
            session = track = null;
            Shader.SetGlobalFloat(Immersion, 0);
            Shader.SetGlobalVector(Origin, Vector4.zero);
            Shader.SetGlobalVector(Front, Vector4.zero);
            Shader.SetGlobalTexture(Radiance, Texture2D.blackTexture);
        }

        static void Free(Object item)
        {
            if (!item) return;
            if (Application.isPlaying) Object.Destroy(item);
            else Object.DestroyImmediate(item);
        }

        void ReleaseTargets()
        {
            Stop();
            Free(sourceGrid);
            Free(current);
            Free(previous);
            sourceGrid = current = previous = null;
        }

        public void Dispose()
        {
            ReleaseTargets();
            Free(filter);
            filter = null;
            unavailable = false;
        }
    }
}
