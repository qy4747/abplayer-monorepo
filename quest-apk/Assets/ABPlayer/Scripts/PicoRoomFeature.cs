#if ABPLAYER_PICO
using System;
using System.Runtime.InteropServices;
using ByteDance.PICO.OpenXR;
using ByteDance.PICO.XR;
using UnityEngine;
using UnityEngine.XR.OpenXR.Features;
#if UNITY_EDITOR
using UnityEditor.XR.OpenXR.Features;
#endif

namespace ABPlayer
{
#if UNITY_EDITOR
    [OpenXRFeature(UiName = "AB Player room lighting", Company = "AB Player",
        BuildTargetGroups = new[] { UnityEditor.BuildTargetGroup.Android }, Priority = -99999,
        OpenxrExtensionStrings = PICOSceneCapture.extensionString + " XR_PICO_spatial_anchor XR_FB_color_space",
        Version = "1.0.0", FeatureId = "com.abplayer.xr.room")]
#endif
    public sealed class PicoRoomFeature : OpenXRFeature
    {
        // PICO's standard features create providers inside xrCreateSession.
        // That invokes the Android permission UI before Unity's first frame.
        // Only request the extensions at startup. Create the scene provider on opt-in.
        static bool created;
        static bool active;
        // VISIBLE (4) still has a display, even when a modal system tool
        // owns all XR input. Do not infer visibility from Android window focus.
        internal static int SessionState { get; private set; }
        internal static int SessionGeneration { get; private set; }
        protected override void OnSessionStateChange(int oldState, int newState) => SessionState = newState;
        static ulong instance, appSpace;
        internal static int TintState { get; private set; }
        internal static bool HasTint => active && TintState > 0;
        internal static int SpaceRevision { get; private set; }
        internal static bool Ready => active && appSpace != 0 && instance != 0 && PICOSceneCapture.isEnable;

        [StructLayout(LayoutKind.Sequential)]
        internal struct Receiver
        {
            internal PxrSemanticLabel label;
            internal Quaternion rotation;
            internal Vector3 position;
            internal Quaternion boxRotation;
            internal Vector3 boxCenter, extent;
        }

        [DllImport("vulkansurface")] static extern IntPtr PicoRoomProc(IntPtr next);
        [DllImport("vulkansurface")] static extern void PicoRoomSession(ulong session, int canTint);
        [DllImport("vulkansurface")] static extern void PicoRoomSkipPaused(int enabled);
        [DllImport("vulkansurface")] static extern int PicoRoomVideoAlpha(int enabled);
        [DllImport("vulkansurface")] static extern int PicoRoomHdrCaps();
        [DllImport("vulkansurface")] static extern int PicoRoomColorSpaceMask();
        [DllImport("vulkansurface")] static extern int PicoRoomNativeColorSpace();
        [DllImport("vulkansurface")] static extern int PicoRoomSetColorSpace(int cs);
        internal static int HdrCaps => active ? PicoRoomHdrCaps() : 0;
        internal static int ColorSpaceMask => active ? PicoRoomColorSpaceMask() : 0;
        internal static int NativeColorSpace => active ? PicoRoomNativeColorSpace() : -1;
        internal static int SetColorSpace(int cs) => active ? PicoRoomSetColorSpace(cs) : -1;
        internal static bool DisplayP3Locked { get; private set; }
        internal static bool IsFeatureActive => active;
        static bool videoAlphaRequested, videoAlphaTimedOut;
        static int pendingAlphaFrames;
        internal static bool IsVideoAlphaRejected => videoAlphaTimedOut;

        // Keep the quad during the first submissions. A missing xrEndFrame hook
        // or a runtime rejection falls back to scene RGB until the next visit.
        internal static bool RequestVideoAlpha(bool wanted)
        {
            if (!active || !wanted)
            {
                if (active && videoAlphaRequested) PicoRoomVideoAlpha(0);
                videoAlphaRequested = videoAlphaTimedOut = false;
                pendingAlphaFrames = 0;
                return false;
            }
            if (videoAlphaTimedOut) return false;
            videoAlphaRequested = true;
            int result = PicoRoomVideoAlpha(1);
            if (result > 0 || (result == 0 && !OVRManager.CanSubmitVideo))
            {
                pendingAlphaFrames = 0;
                return true;
            }
            if (result == 0 && ++pendingAlphaFrames <= 45) return true;
            PicoRoomVideoAlpha(0);
            videoAlphaRequested = false;
            videoAlphaTimedOut = true;
            Debug.LogWarning($"[PicoVideo] scene projection alpha unavailable ({result}), using mesh");
            return false;
        }
        static bool skipPausedRoom;
        internal static void SetSkipPausedRoom(bool enabled)
        {
            if (!active || enabled == skipPausedRoom) return;
            PicoRoomSkipPaused(enabled ? 1 : 0);
            skipPausedRoom = enabled;
#if ABPLAYER_FIELD_DEBUG
            Debug.Log($"[PicoVideo] skipPausedRoom={enabled}");
#endif
        }
        [DllImport("vulkansurface")] static extern int PicoRoomTint(float r, float g, float b);
        [DllImport("vulkansurface")] static extern void PicoRoomPreferMatrix(int enabled);
        [DllImport("vulkansurface")] static extern int PicoRoomStep(ulong id, out int phase, out int count);
        [DllImport("vulkansurface")] static extern int PicoRoomReceiver(int index, ulong space, out Receiver data,
            [Out] Vector2[] polygon, int capacity);
        [DllImport("vulkansurface")] static extern void PicoRoomClose();

#if UNITY_ANDROID && !UNITY_EDITOR
        protected override IntPtr HookGetInstanceProcAddr(IntPtr next) => PicoRoomProc(next);
#endif
        protected override bool OnInstanceCreate(ulong id) { instance = id; return true; }
        protected override void OnInstanceDestroy(ulong id) { instance = 0; }
        protected override void OnAppSpaceChange(ulong space)
        {
            if (space != appSpace) SpaceRevision++;
            appSpace = space;
        }

        protected override void OnSessionCreate(ulong session)
        {
            SessionState = 0;
            SessionGeneration++;
#if UNITY_ANDROID && !UNITY_EDITOR
            // Room windows use the session and frame time. Leave the optional
            // colour bridge disconnected even if the SDK enables an extension.
            PicoRoomSession(session, 0);
            skipPausedRoom = false;
            videoAlphaRequested = videoAlphaTimedOut = false;
            pendingAlphaFrames = 0;
            active = true;
            created = false;
            const int XrColorSpaceP3Fb = 6;
            int csMask = PicoRoomColorSpaceMask();
            int nativeCs = PicoRoomNativeColorSpace();
            int p3LockResult = -1;
            if (!PicoDevice.IsFourSeries && (csMask & (1 << XrColorSpaceP3Fb)) != 0)
            {
                p3LockResult = PicoRoomSetColorSpace(XrColorSpaceP3Fb);
            }
            DisplayP3Locked = !PicoDevice.IsFourSeries && (p3LockResult == 0 || nativeCs == XrColorSpaceP3Fb);
            Debug.Log($"[PicoHdr] openxrCaps=0x{PicoRoomHdrCaps():X} csMask=0x{csMask:X} nativeCs={nativeCs} p3Lock={p3LockResult}");
#if ABPLAYER_FIELD_DEBUG
            FieldDebug.PicoColourProbe.CheckExtensions();
#endif
#endif
        }

#if DEVELOPMENT_BUILD && UNITY_ANDROID
        internal static void ProbeMatrix(bool enabled) => PicoRoomPreferMatrix(enabled ? 1 : 0);
#endif
        internal static void Tint(Color scale)
        {
            TintState = active ? PicoRoomTint(scale.r,scale.g,scale.b) : 0;
        }

        internal static int Step(out int phase,out int count) => PicoRoomStep(instance,out phase,out count);
        internal static int Read(int index,out Receiver data,Vector2[] polygon)
            => PicoRoomReceiver(index,appSpace,out data,polygon,polygon.Length);
        internal static void CloseScan() { if (active) PicoRoomClose(); }

        public static bool EnsureSceneProvider()
        {
            if (!active || !PICOSceneCapture.isEnable) return false;
            if (!created)
                created = PXR_Plugin.MixedReality.UPxr_CreateSceneCaptureSenseDataProvider() == PxrResult.SUCCESS;
            return created;
        }

        protected override void OnSessionExiting(ulong session) => Stop();
        protected override void OnSessionDestroy(ulong session) => Stop();

        static void Stop()
        {
            SessionState = 0;
            if (active) PicoRoomSession(0,0);
            active = false;
            DisplayP3Locked = false;
            appSpace = 0;
            SpaceRevision++;
            TintState = 0;
            if (!created) return;
            created = false;
            const PxrSenseDataProviderType type = PxrSenseDataProviderType.SceneCapture;
            PXR_MixedReality.GetSenseDataProviderState(type, out var state);
            if (state == PxrSenseDataProviderState.Running) PXR_MixedReality.StopSenseDataProvider(type);
            PXR_Plugin.MixedReality.UPxr_DestroySenseDataProvider(PXR_Plugin.MixedReality.UPxr_GetSenseDataProviderHandle(type));
        }
    }
}
#endif
