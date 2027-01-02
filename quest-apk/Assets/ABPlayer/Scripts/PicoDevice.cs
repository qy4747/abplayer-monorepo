#if ABPLAYER_PICO
using UnityEngine;
using UnityEngine.XR.OpenXR;
using UnityEngine.XR.OpenXR.Features.Interactions;

namespace ABPlayer
{
    internal static class PicoDevice
    {
        internal static readonly HeadsetPlatformId Platform;
        internal static bool IsFourSeries => Platform is HeadsetPlatformId.Pico4 or HeadsetPlatformId.Pico4Ultra;

        static PicoDevice()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var build = new AndroidJavaClass("android.os.Build");
                string model = build.GetStatic<string>("MODEL");
                string device = build.GetStatic<string>("DEVICE");
                Platform = VideoEnhancePlatformProfile.DetectPico(model, device);
                Debug.Log($"[ABPlayerPICO] model={model} device={device} platform={Platform}");
                return;
            }
            catch (AndroidJavaException e)
            {
                Debug.LogWarning("[ABPlayerPICO] Device lookup failed: " + e.Message);
            }
#endif
            Platform = VideoEnhancePlatformProfile.DetectPico(SystemInfo.deviceModel);
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        // XR Management initializes at AfterAssembliesLoaded. OS 5 can lose controller poses
        // with the hand interaction profile. Keep XR_EXT_hand_tracking for joint-based pinch.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ConfigureInput()
        {
            if (!IsFourSeries) return;
            var settings = OpenXRSettings.Instance;
            if (!settings) return;
            var hand = settings.GetFeature<HandInteractionProfile>();
            var gaze = settings.GetFeature<EyeGazeInteraction>();
            if (hand) hand.enabled = false;
            if (gaze) gaze.enabled = false;
        }
#endif
    }
}
#endif
