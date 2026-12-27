#if ABPLAYER_PICO && UNITY_ANDROID && DEVELOPMENT_BUILD
using System.Collections;
using System.Linq;
using UnityEngine;
using UnityEngine.UI;

namespace ABPlayer
{
    public sealed partial class XrReplay
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void RegisterPicoPhotos() =>
            RegisterExternalPreset("pico-photos", (host, home, player) => host.PicoPhotos(home, player));

        IEnumerator PicoTour()
        {
            // Each ordinary run starts in 2D. The two-part lifecycle check
            // deliberately leaves the replay-only preference for the next process.
            const string flat = VideoPlayerManager.FlatPreferenceKey;
            const string photo = CatalogHomeView.PhotoDeviceKey;
            bool hadFlat = PlayerPrefs.HasKey(flat), hadPhoto = PlayerPrefs.HasKey(photo);
            int oldFlat = PlayerPrefs.GetInt(flat), oldPhoto = PlayerPrefs.GetInt(photo);
            try
            {
                if (preset != "wave2-repeat") PlayerPrefs.SetInt(flat, 0);
                PlayerPrefs.SetInt(photo, 0);
                yield return Tour();
            }
            finally
            {
                if (preset == "wave2-repeat") PlayerPrefs.DeleteKey(flat);
                else if (preset != "wave2-live")
                {
                    if (hadFlat) PlayerPrefs.SetInt(flat, oldFlat);
                    else PlayerPrefs.DeleteKey(flat);
                }
                if (hadPhoto) PlayerPrefs.SetInt(photo, oldPhoto);
                else PlayerPrefs.DeleteKey(photo);
                PlayerPrefs.Save();
            }
        }

        IEnumerator PicoPhotos(CatalogHomeView home, MyVulkanSurfacePlugin player)
        {
            yield return Until("photo-anchor", () => placement.AcceptsRecenter);
            AcquireReplayInput();
            Button Named(string name) => home.MainRoot.GetComponentsInChildren<Button>(false)
                .FirstOrDefault(b => b.name == name);
            yield return Click(CatalogButton("PC 文件夹"), "open-folders");
            yield return Until("folder-list", () => home.InPcFolders && home.State.Loaded);
            yield return Click(CatalogButton("图片查看"), "open-photos");
            yield return Until("photo-roots", () => Named("Photo folder 0"));
            yield return Click(Named("Photo folder 0"), "open-album");
            yield return Until("photo-thumbnails", () => home.State.Loaded && home.State.Items.Count == 60 &&
                home.Grid.m_Content.childCount < 60 && Named("Photo file 0") &&
                Named("Photo file 0").GetComponentInChildren<RawImage>().texture?.width == 320);
            yield return Click(Named("Photo file 0"), "open-photo");
            bool Flat() => home.HasPhotoDisplayed && home.PhotoMaterial &&
                home.PhotoMaterial.GetFloat("_OnDevice3D") < .5f && home.PhotoMaterial.GetFloat("_StereoLayout") == 0;
            try
            {
                yield return Until("photo-original", () => Flat() && home.PhotoMaterial.mainTexture?.width == 320);
                var original = home.PhotoMaterial.mainTexture;
                var screen = home.PhotoScreenTransform;
                Require(screen && screen.parent == Relighted.GetUIParentTransform() && screen.gameObject.activeInHierarchy &&
                    screen.GetComponent<MeshRenderer>().enabled && !player.HasFrame &&
                    home.PhotoMaterial.GetFloat("_ResolutionPaywallAlpha") > .99f, "photo hidden or video active");
                yield return Frames(8);
                yield return SweepCheckpoint("photo-original");
                home.TogglePhotoStereoFromUi();
                yield return Until("photo-pc", () => home.PhotoMaterial.mainTexture?.width == 640 &&
                    home.PhotoMaterial.GetFloat("_StereoLayout") == 1 && VideoPlayerManager.Flat3DEnabled);
                var pair = home.PhotoMaterial.mainTexture;
                yield return Frames(5);
                yield return SweepCheckpoint("photo-pc");
                home.TogglePhotoStereoFromUi();
                yield return Until("photo-compare", () => Flat() && home.PhotoMaterial.mainTexture == original);
                home.TogglePhotoStereoFromUi();
                Require(home.PhotoMaterial.mainTexture == pair && VideoPlayerManager.Flat3DEnabled,
                    "re-entering 3D did not reuse the stereo photo");
                Record("photo-pc-reuse", new { original.width, combined = pair.width, home.PhotoAspect });
                home.SelectPhotoSourceFromUi(true);
                bool DeviceBound() => home.PhotoMaterial.GetFloat("_OnDevice3D") > .5f ||
                    (home.PhotoMaterial.GetFloat("_StereoLayout") == 1 && home.PhotoMaterial.mainTexture != pair &&
                     home.PhotoMaterial.mainTexture != original);
                yield return Until("photo-device", DeviceBound, 45);
                var device = screen.GetComponent<OnDeviceDepthController>();
                bool nativeSbs = home.PhotoMaterial.GetFloat("_StereoLayout") == 1 &&
                    home.PhotoMaterial.GetFloat("_OnDevice3D") < .5f;
                if (!nativeSbs)
                {
                    Require(device && device.HasValidDepth && device.ActiveDepthTexture &&
                        home.PhotoMaterial.GetFloat("_StereoLayout") == 0, "on-device depth was not bound");
                }
                yield return Frames(12);
                yield return SweepCheckpoint("photo-device");
                Record("photo-device", nativeSbs
                    ? new { ActiveBackendName = "PicoMono2Stereo", CompletedInferences = 1, LastInferenceMs = 0f }
                    : new { device.ActiveBackendName, device.CompletedInferences, device.LastInferenceMs });
                home.SelectPhotoSourceFromUi(false);
                yield return Until("photo-restore-pc", () => home.PhotoMaterial.mainTexture == pair);
                home.StepPhotoFromUi(1);
                yield return Until("photo-busy", () => Flat() && home.PhotoAspect < .65f &&
                    home.PhotoMaterial.mainTexture?.height == 320 &&
                    home.CurrentPhotoDepthVisual.Kind == PhotoDepthVisualKind.Queued, 12);
                yield return Frames(5);
                yield return SweepCheckpoint("photo-portrait");
                home.SelectPhotoSourceFromUi(true);
                yield return Until("portrait-device-retry", () =>
                    home.PhotoMaterial.GetFloat("_OnDevice3D") > .5f ||
                    (home.PhotoMaterial.GetFloat("_StereoLayout") == 1 && home.PhotoMaterial.mainTexture != null), 45);
                home.TogglePhotoStereoFromUi();
                yield return Until("portrait-original", Flat);
                home.StepPhotoFromUi(1);
                yield return Until("photo-next", () => Flat() && home.PhotoAspect > 1.7f);
                home.StepPhotoFromUi(-1);
                yield return Until("photo-previous", () => Flat() && home.PhotoAspect < .65f);
                Record("photo-step", new { home.PhotoAspect, home.HasPhotoDisplayed });
            }
            finally
            {
                if (home.IsPhotoOpen) home.ClosePhotoFromUi();
            }
            yield return Until("back-to-photo-grid", () => !home.IsPhotoOpen && home.Grid.isActiveAndEnabled &&
                Named("Photo file 0") && !player.HasFrame);
        }
    }
}
#endif
