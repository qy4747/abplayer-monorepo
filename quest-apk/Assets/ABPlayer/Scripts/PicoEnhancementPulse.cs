#if ABPLAYER_PICO
using UnityEngine;
using UnityEngine.UI;
using TMPro;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    // The same glass shader and dirty flag as the 3D ring. Only the UI is animated.
    internal sealed class PicoEnhancementPulse
    {
        readonly RawImage icon;
        readonly Image dot, ring, frame;
        readonly TMP_Text label;
        VideoEnhanceRoute lastRoute;
        bool lastHdr, wasVisible;
        float until;
        Color tint;

        internal PicoEnhancementPulse(RectTransform tone, RawImage icon, Image dot,
            PlaybackTonePopup popup, CatalogAppearance style)
        {
            this.icon = icon;
            this.dot = dot;
            label = popup.OutputLabel;
            if (!style.frameShader) return;
            ring = Glass(tone, style, 54, 54);
            var badge = (RectTransform)label.transform.parent;
            frame = Glass(badge, style, badge.sizeDelta.x + 12, badge.sizeDelta.y + 12);
        }

        internal static Image Glass(RectTransform parent, CatalogAppearance style, float width, float height)
        {
            var rect = Rect(parent, "Enhancement light");
            rect.anchorMin = rect.anchorMax = rect.pivot = Vector2.one * .5f;
            rect.sizeDelta = new Vector2(width, height);
            rect.SetAsFirstSibling();
            var mat = new Material(style.frameShader) { name = "PICO enhancement glass" };
            mat.SetVector("_PanelSize", new Vector4(width, height, 0, 0));
            mat.SetFloat("_GlowPadding", 6);
            mat.SetFloat("_PanelCornerRadiusPixels", 21);
            mat.SetFloat("_GlowWidthPixels", 7);
            mat.SetFloat("_PanelStrokeWidthPixels", 2.6f);
            mat.SetFloat("_Progress", 1);
            mat.SetFloat("_Activity", 0);
            var image = rect.gameObject.AddComponent<Image>();
            image.raycastTarget = false;
            image.material = mat;
            image.enabled = false;
            return image;
        }

        internal void Reset()
        {
            lastHdr = wasVisible = false;
            lastRoute = VideoEnhanceRoute.Off;
            label.color = Color.white;
            Stop();
        }

        internal void Update(MyVulkanSurfacePlugin player, bool adjusted, bool menuOpen)
        {
            bool hasFrame = player.HasFrame && player.PlaybackError == null;
            bool hdr = hasFrame && player.IsNativeHdrOutputActive;
            var route = hasFrame ? VideoEnhanceController.Instance?.CurrentDecision?.RenderedSrRoute
                ?? VideoEnhanceRoute.Off : VideoEnhanceRoute.Off;
            bool active = hdr || route != VideoEnhanceRoute.Off;
            bool visible = menuOpen && label.gameObject.activeInHierarchy;
            bool changed = lastHdr != hdr || lastRoute != route;
            if (changed)
            {
                lastHdr = hdr;
                lastRoute = route;
                tint = route == VideoEnhanceRoute.OnDeviceAnimeCnn ? new Color(.86f, .66f, 1f) :
                    hdr ? new Color(1f, .80f, .37f) : new Color(.36f, .94f, 1f);
                label.color = active ? tint : Color.white;
            }
            Color ink = active ? tint : adjusted ? new Color(1f, .90f, .67f) : Color.white;
            if (icon.color != ink) icon.color = ink;
            if (dot.color != ink) dot.color = ink;
            if (dot.enabled != (active || adjusted)) dot.enabled = active || adjusted;
            if (active && ring && visible && !wasVisible)
            {
                bool anime = route == VideoEnhanceRoute.OnDeviceAnimeCnn;
                until = Time.unscaledTime + (hdr ? 1.15f : .85f);
                Play(ring, anime, hdr);
                Play(frame, anime, hdr);
            }
            wasVisible = visible;
            if (until > 0 && (!active || Time.unscaledTime >= until)) Stop();
        }

        void Play(Image image, bool anime, bool hdr)
        {
            var mat = image.material;
            mat.SetColor("_ColorBusy", tint);
            mat.SetFloat("_CometCount", anime ? 2 : 1);
            mat.SetFloat("_CometLength", hdr ? .44f : .21f);
            mat.SetFloat("_FillStrength", hdr ? .26f : .14f);
            mat.SetFloat("_Speed", anime ? 1.35f : hdr ? .82f : 1.1f);
            mat.SetFloat("_Activity", 1);
            image.enabled = true;
            image.SetMaterialDirty();
        }

        void Stop()
        {
            until = 0;
            if (!ring) return;
            ring.material.SetFloat("_Activity", 0);
            frame.material.SetFloat("_Activity", 0);
            ring.enabled = frame.enabled = false;
        }

        internal void Dispose()
        {
            if (ring) Object.Destroy(ring.material);
            if (frame) Object.Destroy(frame.material);
        }
    }
}
#endif
