#if ABPLAYER_PICO
using UnityEngine;
using ByteDance.PICO.OpenXR;
using ABPlayer;

// Preserve the existing scene reference and shared photo controller interface.
[DefaultExecutionOrder(90)]
public sealed class OVRPassthroughLayer : MonoBehaviour
{
    public bool hidden;
    public bool overridePerLayerColorScaleAndOffset;
    public Vector4 colorScale = Vector4.one;
    bool suspended;
    Camera head;
    PassThroughRelight mean;
    internal readonly PicoScreenLight Light = new PicoScreenLight();
    internal Color RoomMask { get; private set; }
    internal Color RoomGain { get; private set; }
    internal bool MeanReady => mean && mean.MeanReady;
    internal Color FrameMean => mean ? mean.FrameMean : Color.black;
    internal bool HasLightSample => Light.Active && Light.Frame >= 0;
    internal bool UsesScreenMask => Light.Active;

    // Factor the original Quest colorScale into a uniform transmission and
    // a passthrough-only RGB multiplier. Nothing is added to the camera image.
    // Unsupported runtimes retain luminance, without a coloured fallback quad.
    public static float Split(Color gain, bool native, out Color scale)
    {
        gain = new Color(Mathf.Clamp01(gain.r),Mathf.Clamp01(gain.g),Mathf.Clamp01(gain.b));
        float t = native ? gain.maxColorComponent : .2126f*gain.r + .7152f*gain.g + .0722f*gain.b;
        scale = native && t > 0f ? gain/t : Color.white;
        scale.a = 1;
        return Mathf.Clamp01(t);
    }

    void OnApplicationPause(bool pause) { suspended = pause; if (pause) StopLayer(); }
    void OnDisable() => StopLayer();
    void OnDestroy() => Light.Dispose();

    void StopLayer()
    {
        PicoRoomFeature.SetSkipPausedRoom(false);
        ResetMask();
        if (!Application.isEditor && PassthroughFeature.isExtensionEnable)
            PassthroughFeature.EnableVideoSeeThrough = false;
    }

    void ResetMask()
    {
        MyVulkanSurfacePlugin.Instance?.SyncRoomTransmission(1f);
        Light.Stop();
        RoomMask = Color.clear;
        RoomGain = Color.white;
        if (head) head.backgroundColor = Color.clear;
    }

    void LateUpdate()
    {
        if (Application.isEditor || suspended) return;
        bool supported = PassthroughFeature.isExtensionEnable;
        if (supported && PassthroughFeature.EnableVideoSeeThrough == hidden)
            PassthroughFeature.EnableVideoSeeThrough = !hidden;
        var player = MyVulkanSurfacePlugin.Instance;
        // On Swan a paused XR_FB_passthrough layer survives both kinds of
        // opaque projection. Keep the room through MR windows and sweeps.
        PicoRoomFeature.SetSkipPausedRoom(hidden && supported && !PassthroughFeature.EnableVideoSeeThrough &&
            MyVulkanSurfacePlugin.IsSwan && ((player && player.HasPicoPanoramaMesh) ||
                LoungeMusicStage.SuppressesPassthrough ||
                (VirtualEnvironmentManager.IsVirtualEnvironmentEffectivelyVisible &&
                 !VirtualEnvironmentManager.KeepPassthroughVisible)));
        if (hidden || VirtualEnvironmentManager.RequiresUnderlayHolePunch || FixedVenueAdapter.IsSeated ||
            (player && player.IsPortraitPassthroughActive))
        {
            if (Light.Active || RoomMask != Color.clear) ResetMask();
            return;
        }
        if (!head) head = Camera.main;
        var scene = Relighted.Instance;
        // A retired quad can still own a frame after navigation back to the catalog.
        bool video = player && !Relighted.GetNotInFeedOrJustSwitchedToAFeedButNoVideoPlaying() &&
            player.FlatVideoVisible && !player.IsPanoMode.Value;
        if (video && scene && player.VideoTexture && head)
        {
            float blend = scene.syncShaderVariable ? scene.syncShaderVariable.CurrentRelightBlend : 0f;
            if (!mean) mean = scene.GetComponentInChildren<PassThroughRelight>(true);
            float level = Mathf.Clamp01(Relighted.GetExternalIntensity());
            // Apply playback dimming immediately, including on devices waiting
            // for the first 1x1 GPU sample. Never modulate the movie or chrome.
            Color mapped = mean && SystemInfo.supportsAsyncGPUReadback
                ? (Color)colorScale : Color.white*Mathf.Lerp(.08f,.85f,level);
            RoomGain = mapped;
            // Preserve the Quest gain for the scene. Space Pro only uses
            // its luminance until the runtime can tint system passthrough.
            float ambient = Split(RoomGain, false, out _);
            bool ready = Light.Render(head,scene,player,ambient,blend);
            player.SyncRoomTransmission(ready && player.FlatOverlayVisible ? ambient : 1f);
            RoomMask = ready ? new Color(0,0,0,1f-ambient) : Color.clear;
        }
        else
        {
            if (Light.Active) ResetMask();
            var home = CatalogHomeView.Instance;
            RoomMask = !video && home && home.HasPhotoDisplayed && overridePerLayerColorScaleAndOffset
                ? new Color(0,0,0,1f-Mathf.Clamp01(colorScale.x)) : Color.clear;
        }
        if (!head) return;
        head.clearFlags = CameraClearFlags.SolidColor;
        head.backgroundColor = RoomMask;
    }
}
#endif
