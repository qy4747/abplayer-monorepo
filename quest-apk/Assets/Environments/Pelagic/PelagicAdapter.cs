using UnityEngine;
using UnityEngine.Rendering;

namespace ABPlayer
{
    // One sea, two ways of seeing it. Only the room provider knows the headset SDK.
    public sealed class PelagicAdapter : VirtualEnvironmentAdapter
    {
        public MeshRenderer[] surfaces;
        public Transform whale, ray, shoal, secondShoal, gallery;
        public Material openMask, closeMask, furnitureMask, trim;
        Material[] originals, clipped;
        public bool WindowsVisible { get; private set; }
        OceanWindows windows;
#if UNITY_EDITOR
        public OceanWindows PreviewWindows => windows;
#endif
        MaterialPropertyBlock lighting;
        static readonly int Light = Shader.PropertyToID("_SeaLight");
        static readonly int Clock = Shader.PropertyToID("_SeaTime");
        static readonly int Screen = Shader.PropertyToID("_SeaScreen");
        float seconds, dim;
        bool started;
        public const string GalleryId = "pelagic", WindowId = "pelagic-mr";

        public override void OnEnvironmentEnter(in EnvironmentEnterContext context)
        {
            bool room = context.Descriptor.usesRoomWindows;
            lighting = new MaterialPropertyBlock();
            WindowsVisible = false;
            gallery.gameObject.SetActive(true);
            if (room)
            {
                windows = new OceanWindows(this);
                windows.Start();
            }
            PoseAt(0f, 1f, Color.black, Vector3.forward, 0f);
        }

        // The same sea stays anchored while room data arrives or disappears. Only
        // change the shell and stencil, keeping playback, orientation and preference.
        internal void SetWindowsVisible(bool visible)
        {
            if (visible == WindowsVisible) return;
            WindowsVisible = visible;
            gallery.gameObject.SetActive(!visible);
            originals ??= new Material[surfaces.Length];
            clipped ??= new Material[surfaces.Length];
            for (int i=0; i<surfaces.Length; i++)
            {
                var r = surfaces[i];
                if (r.transform == gallery) continue;
                if (!clipped[i])
                {
                    originals[i] = r.sharedMaterial;
                    clipped[i] = new Material(originals[i]) { hideFlags = HideFlags.DontSave };
                    clipped[i].SetInt("_Portal", (int)CompareFunction.Equal);
                    if (clipped[i].IsKeywordEnabled("PELAGIC_SKY"))
                        clipped[i].SetTexture("_Reflection",Texture2D.blackTexture);
                }
                r.sharedMaterial = visible ? clipped[i] : originals[i];
            }
        }

        public override void OnEnvironmentFrame(in EnvironmentFilmFrame frame)
        {
            windows?.Tick();
            bool movie = frame.HasVideo || CatalogHomeView.Instance?.HasPhotoDisplayed == true;
            float dt = Mathf.Min(.075f, Time.unscaledDeltaTime);
#if ABPLAYER_PICO
            // Follow the player's first-frame fade and hold it through seeks.
            if (frame.UsePlaybackLighting) dim = frame.PlaybackBlend;
            else
#endif
                dim = !started ? (movie ? 1f : 0f) :
                    Mathf.MoveTowards(dim, movie ? 1f : 0f, dt * .55f);
            started = true;
            seconds += dt * (1f - .48f * dim);
            float exposure = frame.EnvironmentBrightness / BrightnessController.DEFAULT_BRIGHTNESS;
            exposure = Mathf.Min(exposure, 1f + .32f * (exposure - 1f));
            float cinema = dim;
#if ABPLAYER_PICO
            if (frame.UsePlaybackLighting)
            {
                // The common playback fade already lowers the house lights. Keep
                // only a gentle falloff near the screen and retain deep-blue detail.
                cinema *= .30f;
                exposure += frame.PlaybackBlend * .18f * Mathf.Clamp01(1f - exposure);
            }
#endif
            Color tint = frame.HasVideo && frame.FilmLinkEnabled ?
                frame.AmbientColor * Mathf.Clamp01(frame.Luminance) : Color.black;
            var eye = transform.position + Vector3.up * 1.45f;
            var direction = frame.ScreenTransform ? (frame.ScreenCenter - eye).normalized : transform.forward;
            PoseAt(seconds, exposure, tint, direction, cinema);
        }

        public void PoseAt(float t, float exposure, Color tint, Vector3 heading, float cinema)
        {
            // A slow, closed route. No camera motion and no loop seams.
            float a = t * .101f - .25f, x = Mathf.Sin(a), z = Mathf.Cos(a);
            float back = Mathf.Max(-z,0);
            float rise = WindowsVisible ? 5.55f : 3.2f;
            float y = 8.55f - rise + .65f * Mathf.Sin(2*a) + rise*back*back;
            Vector3 p = new(8.6f*x, y, 7.7f*z + 7.45f*back*back);
            Vector3 tangent = new(8.6f*z, 1.3f*Mathf.Cos(2*a) + 2*rise*back*x, x*(14.9f*back-7.7f));
            whale.SetLocalPositionAndRotation(p, Quaternion.LookRotation(tangent) *
                Quaternion.Euler(0,0,11f + 7f * Mathf.Sin(a*3)));
            float b = .72f - t * .072f;
            ray.SetLocalPositionAndRotation(new Vector3(10.1f * Mathf.Sin(b), 2.28f + 1.35f * Mathf.Sin(2*b+1), 10.8f * Mathf.Cos(b)),
                Quaternion.LookRotation(new Vector3(-10.1f * Mathf.Cos(b), -2.7f * Mathf.Cos(2*b+1), 10.8f * Mathf.Sin(b))) *
                Quaternion.Euler(0,0,16f*Mathf.Sin(2*b)));
            shoal.localRotation = Quaternion.Euler(0, -t * 4.6f, 0);
            secondShoal.localRotation = Quaternion.Euler(0, 154f - t * 3.4f, 0);
            lighting.SetFloat(Clock,t);
            lighting.SetVector(Light, new Vector4(tint.r, tint.g, tint.b, exposure * (1f - .48f * cinema)));
            lighting.SetVector(Screen, new Vector4(heading.x, heading.y, heading.z, cinema));
            foreach (var r in surfaces) if (r.gameObject.activeSelf) r.SetPropertyBlock(lighting);
            windows?.SetLight(lighting);
        }

        public override void OnEnvironmentPausedForPano(bool paused)
        {
            if (!paused) windows?.Refresh();
        }

        public override void OnEnvironmentExit()
        {
            windows?.Dispose();
            windows = null;
            if (clipped == null) return;
            if (gallery) SetWindowsVisible(false);
            foreach (var m in clipped) if (m)
            {
                if (Application.isPlaying) Destroy(m);
                else DestroyImmediate(m);
            }
            originals = clipped = null;
        }

        protected override void OnDestroy()
        {
            OnEnvironmentExit();
            base.OnDestroy();
        }
    }
}
