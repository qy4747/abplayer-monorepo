using Oculus.Interaction;
using Oculus.Interaction.Surfaces;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    // Uses the existing shared UI capture. No new compositor layer or Update loop.
    internal sealed class FixedVenueControls : MonoBehaviour
    {
        UIController ui;
        MyVulkanSurfacePlugin player;
        SharedOVROverlayCanvas shared;
        Canvas canvas;
        CanvasGroup group;
        BoxCollider hit;
        TMPro.TMP_Text caption;
        bool showPause, photoMode;
        string lastPhotoCaption;
        float hideAfter;

        public static FixedVenueControls Create(UIController ui, MyVulkanSurfacePlugin player)
        {
            var root = new GameObject("FixedVenueTransport");
            root.transform.SetParent(ui.PositionControllerTransform.parent, false);
            root.transform.localPosition = new Vector3(0, -.57f, -.012f);
            var bar = root.AddComponent<FixedVenueControls>();
            bar.ui = ui;
            bar.player = player;
            bar.photoMode = false;
            bar.Build();
            bar.Tick();
            return bar;
        }

        public static FixedVenueControls CreateForPhoto(UIController ui)
        {
            var root = new GameObject("FixedVenueTransport");
            root.transform.SetParent(ui.PositionControllerTransform.parent, false);
            root.transform.localPosition = new Vector3(0, -.57f, -.012f);
            var bar = root.AddComponent<FixedVenueControls>();
            bar.ui = ui;
            bar.photoMode = true;
            bar.Build();
            bar.Tick();
            return bar;
        }

        void Build()
        {
            var surface = new GameObject("TransportSurface");
            surface.transform.SetParent(transform, false);
            hit = surface.AddComponent<BoxCollider>();
            hit.size = new Vector3(.646f, .094f, .0001f);
            var colliderSurface = surface.AddComponent<ColliderSurface>();
            colliderSurface.InjectAllColliderSurface(hit);
            var plane = surface.AddComponent<PlaneSurface>();
            plane.Facing = PlaneSurface.NormalFacing.Backward;
            plane.DoubleSided = true;
            var rt = new GameObject("Transport", typeof(RectTransform)).GetComponent<RectTransform>();
            rt.SetParent(transform, false);
            rt.localScale = Vector3.one * .001f;
            rt.sizeDelta = new Vector2(646, 94);
            canvas = rt.gameObject.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 10;
            rt.gameObject.AddComponent<GraphicRaycaster>();
            group = rt.gameObject.AddComponent<CanvasGroup>();
            RoundedSurface(rt, new Color(.045f, .042f, .053f, .94f), 47f, true);
            var style = CatalogAppearance.Active;
            Button Key(string label, float x, float w, System.Action click, bool primary = false, bool ghost = true, float fontSize = 24f)
            {
                var button = PillButton(rt, label, click, style, primary, !primary && ghost, fontSize);
                Box((RectTransform)button.transform, x, 10, w, 74);
                return button;
            }
            if (photoMode)
            {
                Key("上一张", 10, 116, () => { Haptics.Click(); CatalogHomeView.Instance?.StepPhotoFromUi(-1); });
                caption = Key("转 3D", 132, 122, () => { Haptics.Click(); CatalogHomeView.Instance?.TogglePhotoStereoFromUi(); }, primary: true, fontSize: 25f)
                    .GetComponentInChildren<TMPro.TMP_Text>();
                Key("下一张", 260, 116, () => { Haptics.Click(); CatalogHomeView.Instance?.StepPhotoFromUi(1); });
            }
            else
            {
                Key("退 10 秒", 10, 116, () => { Haptics.Click(); player.StepSeekSeconds(-10f); });
                caption = Key("播放", 132, 122, () => { Haptics.Click(); PlayerApp.GetVideoPlayerManager()?.TogglePlayPause(); }, primary: true, fontSize: 25f)
                    .GetComponentInChildren<TMPro.TMP_Text>();
                Key("进 10 秒", 260, 116, () => { Haptics.Click(); player.StepSeekSeconds(10f); });
            }
            var divider = Rect(rt, "RecenterDivider");
            Box(divider, 384, 24, 2, 46);
            Surface(divider, new Color(1f, 1f, 1f, 0.22f), false, null);
            Key("自由屏", 394, 128, () =>
            {
                Haptics.Click();
                if (FixedVenueAdapter.SetFreeScreenUnlocked(true))
                    FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include)?.ShowFeedback("已解锁自由屏（保留氛围联动），可在空间环境切回银幕", 2.4f);
            }, primary: false, ghost: false);
            Key("回正", 528, 108, () =>
            {
                Haptics.Click();
                VirtualEnvironmentManager.Instance?.RefreshAnchorToCurrentViewer();
                FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include)?.ShowFeedback("已回正视角", 1.5f);
            }, primary: false, ghost: false);
            var pointable = gameObject.AddComponent<PointableCanvas>();
            pointable.InjectAllPointableCanvas(canvas);
            var ray = gameObject.AddComponent<RayInteractable>();
            ray.InjectAllRayInteractable(colliderSurface);
            ray.InjectOptionalSelectSurface(plane);
            ray.InjectOptionalPointableElement(pointable);
            shared = GetComponentInParent<SharedOVROverlayCanvas>();
            if (shared) shared.RegisterRuntimeCanvas(canvas);
            hideAfter = Time.unscaledTime + 4f;
        }

        public void Tick()
        {
            if (photoMode)
            {
                var home = CatalogHomeView.Instance;
                string label = home ? home.CurrentPhotoDepthVisual.ActionLabel : "转 3D";
                if (caption && lastPhotoCaption != label)
                {
                    lastPhotoCaption = label;
                    caption.text = label;
                }
            }
            else
            {
                if (showPause != player.PlayIntent.Value)
                {
                    showPause = player.PlayIntent.Value;
                    caption.text = showPause ? "暂停" : "播放";
                    if (!showPause && !ui.ChromeVisible && player.HasFrame &&
                        (player.PlaybackError != null || PlayerApp.GetVideoPlayerManager()?.PlaybackFinished == true))
                        ui.ExitImmersiveUIMode();
                    hideAfter = Time.unscaledTime + 4f;
                }
                if (!player.IsPlaying.Value || !ui.ChromeVisible || ui.UsingPlaybackTools || ui.PointingAtUI())
                    hideAfter = Time.unscaledTime + 4f;
                else if (Time.unscaledTime >= hideAfter) ui.EnterImmersiveUIMode();
            }
            if (group.alpha != ui.ChromeAlpha) group.alpha = ui.ChromeAlpha;
            bool enabled = ui.ChromeVisible && ui.ChromeAlpha > .1f;
            if (hit.enabled != enabled) hit.enabled = enabled;
        }

        public void Dispose()
        {
            if (shared && canvas) shared.UnregisterRuntimeCanvas(canvas);
            gameObject.SetActive(false);
            Destroy(gameObject);
        }
    }
}
