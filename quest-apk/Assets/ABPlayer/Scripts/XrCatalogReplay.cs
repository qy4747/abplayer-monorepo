#if UNITY_EDITOR || DEVELOPMENT_BUILD
using System;
using System.Collections;
using System.Linq;
using UnityEngine;
using UnityEngine.UI;

namespace ABPlayer
{
    public sealed partial class XrReplay
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void RegisterDepthTiming() =>
            RegisterExternalPreset("depth-timing", (host, home, player) => host.DepthTiming(home, player));

        IEnumerator DepthTiming(CatalogHomeView home, MyVulkanSurfacePlugin player)
        {
            var manager = PlayerApp.GetVideoPlayerManager();
            var sample = new CatalogMedia { Source = "local", Uri = "fixture/" + run + "/plain",
                Title = "Depth timing", Projection = "flat", Layout = "mono" };
            double start = Time.realtimeSinceStartupAsDouble;
            home.Play(sample, force2D: true);
            yield return Until("first-frame", () => player.HasFrame && !manager.IsLoadingVisual, 30);
            double firstMs = (Time.realtimeSinceStartupAsDouble - start) * 1000;
            Require(!manager.IsOnDevice3DActive && player.StereoLayout == 0, "Expected a mono start");
            yield return Until("playing", () => player.PositionMs >= 500, 10);
            double click = Time.realtimeSinceStartupAsDouble;
            Require(manager.SetOnDevice3DEnabled(true), "Depth request refused");
            yield return Until("depth-visible", () => player.HasFrame && player.OnDevice3DActive, 15);
            double enabledMs = (Time.realtimeSinceStartupAsDouble - click) * 1000;
            yield return Frames(120);
            Require(player.OnDevice3DActive && player.HasFrame && player.PlaybackError == null, "Depth stopped");
            double off = Time.realtimeSinceStartupAsDouble;
            manager.ConversionClick();
            yield return Until("mono-restored", () => !manager.IsOnDevice3DActive && player.StereoLayout == 0, 8);
            Record("depth-timing", new { firstMs, enabledMs, disabledMs = (Time.realtimeSinceStartupAsDouble - off) * 1000,
                meanFrameMs = ((off - click) * 1000 - enabledMs) / 120, positionMs = player.PositionMs });
        }

        Button CatalogButton(string name) => placement.panel.GetComponentsInChildren<Button>(false).First(b=>b.name==name);
        IEnumerator LocalCatalog(CatalogHomeView home)
        {
            yield return Click(CatalogButton("AVM 片匣"),"open-local");
            yield return Until("local-list",()=>home.Source=="local" && home.VisibleCards.Any(c=>c.Media?.MovieId>0));
            var shared=placement.panel.GetComponent<SharedOVROverlayCanvas>();
            float height=shared.LastBounds.size.y;
            yield return Click(CatalogButton("筛选"),"open-facets");
            yield return Until("facets-ready",()=>home.MainRoot.GetComponentsInChildren<Button>(false).Any(x=>x.name=="应用筛选"));
            Require(Mathf.Abs(height-shared.LastBounds.size.y)<.0001f,"filter enlarged shared capture");
            yield return Click(CatalogButton("应用筛选"),"apply-facets");
            yield return Until("local-card",()=>home.VisibleCards.Any(c=>c.Media?.MovieId>0));
            yield return Click(home.VisibleCards.First(c=>c.Media.MovieId>0).OpenButton,"local-detail");
            yield return Until("foreground-overlay",()=>home.Drawer.IsOpen && !home.Grid.enabled && home.Drawer.Front.GetComponent<PlayerOverlayCanvas>() &&
                home.Drawer.Front.GetComponentsInChildren<Button>(false).Any(b=>b.name=="立即播放" || b.name=="播放 3D"));
        }
        IEnumerator Stage3(CatalogHomeView home,MyVulkanSurfacePlugin player)
        {
            yield return LocalCatalog(home);
            yield return Click(home.Drawer.Front.GetComponentsInChildren<Button>().First(b=>b.name=="关闭"),"close-drawer");
            yield return Click(CatalogButton("B站"),"online-home");
            yield return Until("original-video",()=>home.VisibleCards.Any(c=>c.Media?.Uri.EndsWith("/plain")==true));
            var original=home.VisibleCards.First(c=>c.Media.Uri.EndsWith("/plain")).Media;
            yield return Click(home.VisibleCards.First(c=>c.Media==original).OpenButton,"play-original");
            yield return Until("2d-first-frame",()=>player.HasFrame && player.StereoLayout==0,32);
            var topBarRoot=Find<BrightnessController>().topBarBackGround;
            var convert=topBarRoot.GetComponentsInChildren<Button>(true).First(b=>b.name=="转 3D");
            yield return Click(convert,"enable-device-3d");
#if ABPLAYER_PICO
            var format = Find<TopBarPanelView>().FormatPopup;
            yield return Click(topBarRoot.GetComponentsInChildren<Button>().Single(b => b.name == "格式"), "open-format");
            yield return Click(format.Front.GetComponentsInChildren<Button>().Single(b => b.name == "立体与 3D"), "open-stereo");
            yield return Until("upgrade-pc-visible", () => format.Front.GetComponentsInChildren<Button>()
                .Any(b => b.name == "PC 3D 转换" && b.IsInteractable()));
            var upgradePc = format.Front.GetComponentsInChildren<Button>().Single(b => b.name == "PC 3D 转换");
#else
            yield return Until("upgrade-pc-visible",()=>topBarRoot.GetComponentsInChildren<Button>(true).Any(b=>b.name=="升级 PC 3D" && b.gameObject.activeSelf && b.IsInteractable()));
            var upgradePc=topBarRoot.GetComponentsInChildren<Button>(true).First(b=>b.name=="升级 PC 3D");
#endif
            yield return Click(upgradePc,"prepare-3d");
            yield return Until("collect-job",()=>home.Repository.Find(original)?.Active==true);
            yield return ChangeFault(home.Network.spatialOrigin,"finish-queued");
            yield return Until("manual-change-ready",()=>player.SecondaryReady && player.StereoLayout==0,34);
            yield return Click(upgradePc,"commit-3d");
#if ABPLAYER_PICO
            if (format.IsOpen) format.Close();
#endif
            yield return Until("stereo-active",()=>player.StereoLayout==1,12);
            if (Application.platform == RuntimePlatform.Android)
                yield return Until("stereo-overlay-visible",()=>FlatVisible(player) && player.HasFrame && player.PositionMs>0,12);
            yield return CaptureStep("video-first-frame");
            yield return Click(convert,"return-2d");
            yield return Until("mono-restored",()=>player.StereoLayout==0,20);
            yield return NextClip(player,"ready");
            yield return Click(Find<TopBarPanelView>().TopBarBackButton,"back");
            yield return Until("destroyed",()=>PlayerApp.GetVideoPlayerManager().CurrentPlayingFeed==null && !player.HasFrame && !player.IsPlaying.Value);
            Record("stage3",new {foreground=true,bothDirections=true,stopped=true});
        }
    }
}
#endif
