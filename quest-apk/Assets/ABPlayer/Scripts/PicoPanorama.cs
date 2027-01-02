#if ABPLAYER_PICO
using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace ABPlayer
{
    public partial class MyVulkanSurfacePlugin
    {
        bool? picoIsEmulator;
        bool picoPreferPanoramaMesh;
        MeshRenderer picoPanorama;
        Material picoPanoramaMaterial;
        float picoPanoramaAlpha;
        int picoFramePanoramaVersion;
        internal bool HasPicoPanoramaMesh => panoRequested && picoPanorama;
        // A virtual room can be selected before the first panorama is opened.
        // Don't ask Java for emulator information before PlayerAPI is ready.
        static bool? swan;
        internal static bool IsSwan => swan ??= IsSwanModel(SystemInfo.deviceModel);
        internal static bool IsSwanModel(string model) => model == "B3110" ||
            (model != null && model.EndsWith(" B3110", StringComparison.OrdinalIgnoreCase));
#if ABPLAYER_FIELD_DEBUG
        bool picoPanoramaReported;
        internal bool PicoPanoramaVisible => HasPicoPanoramaMesh && picoPanorama.enabled && picoPanorama.isVisible;
        internal float PicoPanoramaFade => HasPicoPanoramaMesh ? picoPanoramaAlpha : 0f;
#endif

        internal bool IsPicoEmulator()
        {
            if (picoIsEmulator.HasValue) return picoIsEmulator.Value;
            try
            {
                picoIsEmulator = PlayerAPI == null || PlayerAPI.Call<bool>("IsPicoEmulator");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[PICO video] Emulator detection failed: " + ex.Message);
                picoIsEmulator = true;
            }
            Debug.Log($"[PICO video] emulator={picoIsEmulator} model={SystemInfo.deviceModel} gpu={SystemInfo.graphicsDeviceName}");
            return picoIsEmulator.Value;
        }

        bool PreferPicoPanoramaMesh()
        {
            if (PreferNativeEquirectForHdr())
            {
                Debug.Log("[PICO video] Panorama output native Equirect (10-bit HDR)");
                return false;
            }
            // B3110 can hide the Equirect underlay. OS 5 can ignore its image-layout flip.
            // Keep the user's explicit route and use the eye pass by default on both.
            bool useMesh = IsPicoEmulator() || picoPreferPanoramaMesh ||
                PlayerPrefs.GetInt("ABPlayer.Pico.PanoramaMesh", IsSwan || PicoDevice.IsFourSeries ? 1 : 0) != 0;
            Debug.Log("[PICO video] Panorama output " + (useMesh ? "Vulkan AHB" : "native Equirect"));
            return useMesh;
        }

        void StartPicoPanorama()
        {
            var shader = Resources.Load<Shader>("Shaders/PicoPanorama");
            if (shader && shader.isSupported && surfaceCommands != null)
            {
                // A cube supplies view rays, with the sphere intersection evaluated per pixel.
                var box = GameObject.CreatePrimitive(PrimitiveType.Cube);
                box.name = "PICO Vulkan Panorama";
                var collider = box.GetComponent<Collider>();
                if (collider) { collider.enabled = false; Destroy(collider); }
                box.transform.localScale = Vector3.one * 4f;
                picoPanorama = box.GetComponent<MeshRenderer>();
                picoPanorama.enabled = false;
                picoPanorama.shadowCastingMode = ShadowCastingMode.Off;
                picoPanorama.receiveShadows = false;
                picoPanorama.allowOcclusionWhenDynamic = false;
                picoPanoramaMaterial = new Material(shader);
                picoPanorama.sharedMaterial = picoPanoramaMaterial;
                picoPanoramaAlpha = 0f;
#if ABPLAYER_FIELD_DEBUG
                picoPanoramaReported = false;
#endif
                panoDeadline = Time.realtimeSinceStartupAsDouble + 20;
                if (CallPlayerApi("RoutePicoPanorama", panoVersion))
                {
                    panoSurfaceRouted = true;
                    SyncConfirmedPicoHdrDecision();
                    return;
                }
            }
            Debug.LogError("[PICO video] Vulkan panorama could not start");
            _panoModeController?.TryExitPanoMode();
            if (panoRequested) DisablePanoMode();
        }

        void BindPicoPanoramaFrame()
        {
            if (picoPanoramaMaterial.mainTexture != nativeTexture)
                picoPanoramaMaterial.mainTexture = nativeTexture;
            if (panoFrameReady) return;
            // A Java publish notification is insufficient. Wait for Vulkan to import the right frame.
            panoDeadline = double.PositiveInfinity;
            panoDeadlineArmed = false;
            panoFrameReady = nativeSessionConfirmed = HasFrame = true;
            RefreshNativePlaybackState();
            SyncPicoPanorama();
            SyncConfirmedPicoHdrDecision();
            picoPanorama.enabled = true;
            Debug.Log($"[PICO video] Vulkan panorama v={panoVersion} {nativeTexture.width}x{nativeTexture.height} {Projection} layout={StereoLayout}");
            panoFade.Play(this, panoOverlayFadeInDuration, t => picoPanoramaAlpha = t);
        }

        void SyncPicoPanorama()
        {
            picoPanorama.transform.SetPositionAndRotation(PanoramaEyePosition, panoOrientation);
            picoPanoramaMaterial.SetVector("_ProjectionParamsPano",
                new Vector4(Projection == VideoProjection.Equirect360 ? 1f : 0f, StereoLayout, 1f / PanoZoom - 1f, PanoDisparity));
            picoPanoramaMaterial.SetVector("_PanoExtra",
                new Vector4(PanoVerticalOffset, StereoEyesSwapped ? 1f : 0f, 0f, 0f));
            bool chromaActive = IsChromaKeyActive;
            bool rvmActive = !chromaActive && picoFrameDv5Mode < 0 && IsRvmMattingActive && Projection == VideoProjection.Equirect180;
            if (chromaActive)
            {
                picoPanoramaMaterial.EnableKeyword("ABPLAYER_PANO_CHROMA");
                picoPanoramaMaterial.DisableKeyword("ABPLAYER_PANO_RVM");
                picoPanoramaMaterial.SetFloat("_ChromaKeyMode", (float)ChromaKey.Mode);
                picoPanoramaMaterial.SetVector("_ChromaKeyParams",
                    new Vector4(ChromaKey.Tolerance, ChromaKey.Smoothness, ChromaKey.SpillSuppression, 0f));
            }
            else if (rvmActive)
            {
                picoPanoramaMaterial.DisableKeyword("ABPLAYER_PANO_CHROMA");
                picoPanoramaMaterial.EnableKeyword("ABPLAYER_PANO_RVM");
                float mix = StepRvmPanoramaVisualMix();
                picoPanoramaMaterial.SetVector("_RvmParams",
                    new Vector4(RvmMatting.Threshold, RvmMatting.EdgeSoftness, RvmMatting.ForegroundBoost, mix));
            }
            else
            {
                picoPanoramaMaterial.DisableKeyword("ABPLAYER_PANO_CHROMA");
                picoPanoramaMaterial.DisableKeyword("ABPLAYER_PANO_RVM");
            }
            if (picoFrameDv5Mode >= 0)
            {
                picoPanoramaMaterial.EnableKeyword("ABPLAYER_ENABLE_DV5");
                picoPanoramaMaterial.SetFloat("_Dv5OutputHdr", 0f);
                picoPanoramaMaterial.SetFloat("_Dv5InputMode", (float)picoFrameDv5Mode);
            }
            else
            {
                picoPanoramaMaterial.DisableKeyword("ABPLAYER_ENABLE_DV5");
            }
            picoPanoramaMaterial.SetVector("_VideoToneGain", toneGain);
            picoPanoramaMaterial.SetVector("_VideoToneOffset", toneOffset);
            picoPanoramaMaterial.SetFloat("_VideoSaturation", toneSaturation);
            picoPanoramaMaterial.SetFloat("_Fade", picoPanoramaAlpha);
#if ABPLAYER_FIELD_DEBUG
            if (!picoPanoramaReported && picoPanoramaAlpha >= .99f && PicoPanoramaVisible)
            {
                picoPanoramaReported = true;
                Debug.Log($"[PicoVideo] panorama mesh visible v={panoVersion} alpha={picoPanoramaAlpha:F2} pts={BoundVideoPtsMs}");
            }
#endif
        }

        void StopPicoPanorama()
        {
            if (!picoPanorama && !picoPanoramaMaterial) return;
            panoFade.Stop(this);
            if (picoPanorama)
            {
                picoPanorama.enabled = false;
                Destroy(picoPanorama.gameObject);
            }
            if (picoPanoramaMaterial) Destroy(picoPanoramaMaterial);
            picoPanorama = null;
            picoPanoramaMaterial = null;
        }
    }
}
#endif
