#if ABPLAYER_PICO
using System;
using Oculus.Interaction;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.XR;
using UnityEngine.XR.Hands;
using UnityEngine.XR.Management;
using Handedness = UnityEngine.XR.Hands.Handedness;
#if UNITY_EDITOR
using UnityEngine.XR.Hands.Processing;
using UnityEngine.XR.Hands.ProviderImplementation;
using ABPlayer.Interaction;
#endif

// One selector per hand, using the same OpenXR samples for ISDK selection and
// ABPlayer's screen gestures. XR_FB_hand_tracking_aim is not required.
[DefaultExecutionOrder(-290)]
public sealed class PicoGazePinch : MonoBehaviour, ISelector, IActiveState
{
    public OVRCameraRig rig;
    public RayInteractor ray;
    public RayInteractorRayVisual handBeam;
    public Renderer handBeamRenderer;
    public bool left;
    public bool Active { get; private set; }
    public bool Pressed { get; private set; }
    internal float TipGap { get; private set; } = float.NaN;
    internal bool HasContactSample => missingSince < 0;
    public bool GazeTracked { get; private set; }
    public Pose Wrist { get; private set; }
    ABPlayer.Interaction.HandEarRest earRest;
    internal bool TryWavePose(out Vector3 wrist, out Vector3 index, out Vector3 middle, out Vector3 ring)
    {
        wrist = index = middle = ring = default;
        if (earRest.Blocked || !isActiveAndEnabled || !handAllowed || Pressed || hands == null || !hands.running || !rig || !rig.trackingSpace)
            return false;
        var hand = left ? hands.leftHand : hands.rightHand;
        return hand.isTracked && ReadWavePose(hand, rig.trackingSpace, out wrist, out index, out middle, out ring);
    }

    bool ReadWavePose(XRHand hand, Transform space, out Vector3 wrist, out Vector3 index, out Vector3 middle, out Vector3 ring)
    {
        wrist = index = middle = ring = default;
        if (hand.handedness != (left ? Handedness.Left : Handedness.Right) ||
            !float.IsFinite(hand.rootPose.position.sqrMagnitude) ||
            !hand.GetJoint(XRHandJointID.IndexTip).TryGetPose(out var i) ||
            !hand.GetJoint(XRHandJointID.MiddleTip).TryGetPose(out var m) ||
            !hand.GetJoint(XRHandJointID.RingTip).TryGetPose(out var r)) return false;
        // OpenXR can track an open palm before a usable pointing ray exists.
        // Verify that it is open directly if the selector hasn't armed yet.
        if ((!Active || !armed) && (!hand.GetJoint(XRHandJointID.ThumbTip).TryGetPose(out var thumb) ||
            !(Vector3.Distance(i.position, thumb.position) >= .036f))) return false;
        wrist = space.TransformPoint(hand.rootPose.position);
        index = space.TransformPoint(i.position);
        middle = space.TransformPoint(m.position);
        ring = space.TransformPoint(r.position);
        return true;
    }

    internal ABPlayer.Interaction.InputDetector.FistSample ReadControlPose()
    {
        if (earRest.Blocked || !isActiveAndEnabled || !handAllowed || hands == null || !hands.running || !rig || !rig.trackingSpace || !rig.centerEyeAnchor)
            return default;
        var side = left ? OVRInput.Controller.LTouch : OVRInput.Controller.RTouch;
        if (OVRInput.GetControllerPositionTracked(side) && OVRInput.GetControllerOrientationTracked(side))
            return default;
        var hand = left ? hands.leftHand : hands.rightHand;
        var space = rig.trackingSpace;
        if (!hand.isTracked || !ReadFistPose(hand, space, out var w, out var i, out var m, out var r,
                out var it, out var mt, out var rt)) return default;
        var sample = ABPlayer.Interaction.InputDetector.EvaluateFistPose(rig.centerEyeAnchor, w, i, m, r, it, mt, rt);
        if (sample.inArmZone && !Pressed && hand.GetJoint(XRHandJointID.ThumbProximal).TryGetPose(out var joint) &&
            hand.GetJoint(XRHandJointID.ThumbTip).TryGetPose(out var tip))
            sample.ReadSign(rig.centerEyeAnchor.up, w, i, m, r, it, mt, rt, space.TransformPoint(joint.position), space.TransformPoint(tip.position));
        return sample;
    }

    bool ReadFistPose(XRHand hand, Transform space, out Vector3 wrist, out Vector3 index1, out Vector3 middle1,
        out Vector3 ring1, out Vector3 indexTip, out Vector3 middleTip, out Vector3 ringTip)
    {
        wrist = index1 = middle1 = ring1 = indexTip = middleTip = ringTip = default;
        if (hand.handedness != (left ? Handedness.Left : Handedness.Right) ||
            !float.IsFinite(hand.rootPose.position.sqrMagnitude) ||
            !hand.GetJoint(XRHandJointID.IndexProximal).TryGetPose(out var i1) ||
            !hand.GetJoint(XRHandJointID.MiddleProximal).TryGetPose(out var m1) ||
            !hand.GetJoint(XRHandJointID.RingProximal).TryGetPose(out var r1) ||
            !hand.GetJoint(XRHandJointID.IndexTip).TryGetPose(out var iTip) ||
            !hand.GetJoint(XRHandJointID.MiddleTip).TryGetPose(out var mTip) ||
            !hand.GetJoint(XRHandJointID.RingTip).TryGetPose(out var rTip)) return false;
        wrist = space.TransformPoint(hand.rootPose.position);
        index1 = space.TransformPoint(i1.position);
        middle1 = space.TransformPoint(m1.position);
        ring1 = space.TransformPoint(r1.position);
        indexTip = space.TransformPoint(iTip.position);
        middleTip = space.TransformPoint(mTip.position);
        ringTip = space.TransformPoint(rTip.position);
        return true;
    }

    internal void SuppressPinchForFist()
    {
        fistSuppressUntil = Time.unscaledTime + .10f;
        armed = false;
        hasGazeDragGain = false;
        gazeDragGain = GazeDragGain;
        if (!Pressed) return;
        Pressed = false;
#if ABPLAYER_FIELD_DEBUG
        ABPlayer.FieldDebug.PicoFieldTrace.Current?.Pinch(this, "fist_cancel");
#endif
        if (selectorSelected)
        {
            selectorSelected = false;
            PicoControllerRay.CancelPointer(ray);
            WhenUnselected?.Invoke();
        }
    }
    public event Action WhenSelected;
    public event Action WhenUnselected;

    private InputAction rotation, tracking, eyeTracked;
    private XRHandSubsystem hands;
    private bool armed, eyeAllowed, eyeGranted, handAllowed, handDragging, gazeDragging, selectorSelected;
    enum PressSource { Joints, AimActivate, Pinch }
    enum Contact { Open, Between, Closed }
    PressSource pressSource;
    PressSource? lastReportedSource;
    bool systemAim, assistReady, hasLastWorldGaze;
    int releasedFrame = -1;
    float lastReleasedTime = float.NegativeInfinity;
    float missingSince = -1f;
    float lastSystemAimTime = float.NegativeInfinity;
    float eyeRecoverySince = -1f;
    Quaternion lastWorldGaze = Quaternion.identity;
#if ABPLAYER_FIELD_DEBUG
    internal int DebugSource => (int)pressSource;
    internal bool DebugSystemAim => systemAim;
    internal bool DebugDragging => Pressed && handDragging && !GazeTracked;
    internal bool DebugArmed => armed;
    internal float DebugActivate, DebugPinch, DebugGap, DebugFilterAngle;
#endif
#if UNITY_EDITOR || DEVELOPMENT_BUILD
    internal string AimSource => !Active ? "none" : GazeTracked ? "gaze" : systemAim ? "openxr" : "joints";
    internal string Activation => pressSource.ToString();
    internal bool HandAllowed => handAllowed;
    internal bool EyeAllowed => eyeGranted;
    internal bool HandSourceRunning => hands != null && hands.running;
#endif
    private const string EyePermission = "com.picovr.permission.EYE_TRACKING";
    private const string HandPermission = "com.picovr.permission.HAND_TRACKING";
    // A previous combined eye/hand prompt does not mean hand pointing was enabled.
    private const string HandPromptKey = "abplayer.pico.input.handPrompt.v1";
    // Separate key so existing installs upgraded to eye-hand mode can still request eye permission once.
    private const string EyePromptKey = "abplayer.pico.input.eyePrompt.v1";
    private const string HideGazeCursorKey = "abplayer.pico.input.hideGazeCursor.v1";
    static volatile bool permissionRefresh;
    static bool requested, eyeRequested;
    public static event Action PermissionsUpdated;
#if UNITY_ANDROID && !UNITY_EDITOR
    internal static bool HandGranted => UnityEngine.Android.Permission.HasUserAuthorizedPermission(HandPermission);
    internal static bool EyeGranted => UnityEngine.Android.Permission.HasUserAuthorizedPermission(EyePermission);
#else
    internal static bool HandGranted => true;
    internal static bool EyeGranted => true;
#endif
    internal static bool NeedsEyePermission => systemMode == GazePinchMode && !EyeGranted;
    internal static bool NeedsInputPermission => !HandGranted || NeedsEyePermission;
    internal static bool HideGazeCursor
    {
        get => PlayerPrefs.GetInt(HideGazeCursorKey, 1) != 0;
        set
        {
            PlayerPrefs.SetInt(HideGazeCursorKey, value ? 1 : 0);
            PlayerPrefs.Save();
        }
    }
    internal static bool IsGazeRay(RayInteractor ray)
    {
        if (!ray) return false;
        var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
        if (!rig) return false;
        return (rig.leftPinch && rig.leftPinch.ray == ray && rig.leftPinch.GazeTracked) ||
               (rig.rightPinch && rig.rightPinch.ray == ray && rig.rightPinch.GazeTracked);
    }
    internal static bool ShouldHideCursor(RayInteractor ray) => HideGazeCursor && IsGazeRay(ray);
    private Vector3 startPinch, lockedOrigin;
    private Quaternion lockedAim;
    private float gazeDragGain = GazeDragGain;
    private bool hasGazeDragGain;
    private readonly PicoGazeAim gazeAim = new();
    private readonly PicoHandAim handAim = new();
    private float lastEyeTime = float.NegativeInfinity;
    private float fistSuppressUntil = float.NegativeInfinity;
    // PICO OS 6.3 spatial runtime publishes its current input mode separately
    // from Android permissions and OpenXR eye pose validity. Read only.
    // Observed: 3 = gaze+pinch, 4 = controller, 5 = hand ray. Unknown modes
    // must not turn eye pointing on. Controllers retain their own selectors.
    private const int GazePinchMode = 3;
    private const int ControllerMode = 4;
    private const float EyeBlinkHoldSeconds = .40f;
    private const float EyeRecoveryConfirmSeconds = .08f;
    private const float HoverDropoutGraceSeconds = .06f;
    private const float PressedDropoutGraceSeconds = .10f;
    private const float GazeDragDeadzone = .006f;
    private const float GazeDragGain = 2.5f;
    private const float WindowRedrawGazeDragGain = 2.6f;
    private const float GazeDragMinGain = 1.0f;
    private const float GazeDragMaxGain = 36.0f;
    private const float OtherHandLockoutSeconds = .30f;
    private const float TwoHandWristProximityMeters = .15f;
    private const float TwoHandMidpointProximityMeters = .12f;
    private static int systemMode = -1;
    private static float nextModeRead;
    private static bool modeReadFailed;
    internal static int SystemMode => systemMode;
    static bool AllowGaze(int mode, bool hand, bool eye) => hand && eye && mode == GazePinchMode;

    private static void RefreshSystemMode()
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        if (ABPlayer.PicoDevice.IsFourSeries || Time.unscaledTime < nextModeRead) return;
        nextModeRead = Time.unscaledTime + .4f;
        int mode = -1;
        try
        {
            using var unity = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
            using var activity = unity.GetStatic<AndroidJavaObject>("currentActivity");
            using var resolver = activity.Call<AndroidJavaObject>("getContentResolver");
            using var settings = new AndroidJavaClass("android.provider.Settings$Global");
            mode = settings.CallStatic<int>("getInt", resolver, "spatial_interaction_model", -1);
            modeReadFailed = false;
        }
        catch (AndroidJavaException)
        {
            if (!modeReadFailed) Debug.LogWarning("[PICO input] System mode unavailable, using hand pointing.");
            modeReadFailed = true;
            nextModeRead = Time.unscaledTime + 3;
        }
        if (mode == systemMode) return;
        systemMode = mode;
        Debug.Log($"[PICO input] system mode={systemMode}");
        PermissionsUpdated?.Invoke();
#endif
    }
#if UNITY_EDITOR || DEVELOPMENT_BUILD
    internal Vector3? ReplayGazeTarget;
    internal int ReplayMode = GazePinchMode;
#endif

    private void OnEnable()
    {
        tracking = new InputAction("Gaze state", InputActionType.Value, "<EyeGaze>/pose/trackingState");
        rotation = new InputAction("Gaze rotation", InputActionType.Value, "<EyeGaze>/pose/rotation");
        eyeTracked = new InputAction("Gaze tracked", InputActionType.Button, "<EyeGaze>/pose/isTracked");
        OVRManager.InputFocusLost += ResetHand;
        OVRManager.InputFocusAcquired += RefreshPermissions;
        PointableCanvasModule.WhenSelectableHovered += HoverChanged;
        PointableCanvasModule.WhenSelectableUnhovered += HoverChanged;
        RefreshPermissions();
    }

    // Respect ISDK's actual frontmost UI hit, including masks and modal panels.
    private void HoverChanged(PointableCanvasEventArgs e)
    {
        if (!ray || e.PointerId != ray.Identifier) return;
        var control = e.Hovered ? e.Hovered.GetComponent<UnityEngine.UI.Selectable>() : null;
        gazeAim.Hover(control);
    }

    // Leave the first projection and the system's space confirmation alone.
    // A denied request can be retried explicitly from the settings panel.
    private System.Collections.IEnumerator Start()
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        if (!left) yield break;
        while (!OVRManager.CanSubmitLayers || !OVRManager.hasInputFocus) yield return null;
        yield return null;
        if (!isActiveAndEnabled) yield break;
        nextModeRead = 0f;
        RefreshSystemMode();
        bool needHand = !HandGranted && !requested && PlayerPrefs.GetInt(HandPromptKey, 0) == 0;
        bool needEye = systemMode == GazePinchMode && !EyeGranted && !eyeRequested &&
            PlayerPrefs.GetInt(EyePromptKey, 0) == 0;
        if (needHand || needEye) RequestPermissions(needHand, needEye);
#else
        yield break;
#endif
    }

    internal static void RequestHandPermission() => RequestInputPermissions();

    internal static void RequestInputPermissions()
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        nextModeRead = 0f;
        RefreshSystemMode();
        RequestPermissions(!HandGranted, systemMode == GazePinchMode && !EyeGranted);
#endif
    }

    private static void RequestPermissions(bool requestHand, bool requestEye)
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        if (!OVRManager.hasInputFocus || !OVRManager.CanSubmitLayers) return;
        var missing = new System.Collections.Generic.List<string>(2);
        if (requestHand && !HandGranted)
        {
            requested = true;
            PlayerPrefs.SetInt(HandPromptKey, 1);
            missing.Add(HandPermission);
        }
        if (requestEye && !EyeGranted)
        {
            eyeRequested = true;
            PlayerPrefs.SetInt(EyePromptKey, 1);
            missing.Add(EyePermission);
        }
        if (missing.Count == 0) return;
        var callbacks = new UnityEngine.Android.PermissionCallbacks();
        callbacks.PermissionGranted += PermissionChanged;
        callbacks.PermissionDenied += PermissionChanged;
        if (missing.Count == 1) UnityEngine.Android.Permission.RequestUserPermission(missing[0], callbacks);
        else UnityEngine.Android.Permission.RequestUserPermissions(missing.ToArray(), callbacks);
#endif
    }

    private static void PermissionChanged(string _) => permissionRefresh = true;

    private void RefreshPermissions()
    {
        handAllowed = HandGranted;
        eyeGranted = EyeGranted;
        nextModeRead = 0;
        RefreshAimSource();
        if (!handAllowed) ResetHand();
    }

    private void RefreshAimSource()
    {
        RefreshSystemMode();
#if UNITY_ANDROID && !UNITY_EDITOR
        // If the user switches to system eye-hand mode after startup (or upgrades
        // from a version that only prompted hand tracking), prompt eye permission once.
        if (left && systemMode == GazePinchMode && handAllowed && !eyeGranted && !eyeRequested &&
            OVRManager.hasInputFocus && OVRManager.CanSubmitLayers && PlayerPrefs.GetInt(EyePromptKey, 0) == 0)
            RequestPermissions(false, true);
#endif
        bool allow = AllowGaze(systemMode, handAllowed, eyeGranted);
        if (eyeAllowed == allow) return;
        eyeAllowed = allow;
        eyeRecoverySince = -1f;
        if (allow) { tracking.Enable(); rotation.Enable(); eyeTracked.Enable(); }
        else
        {
            tracking.Disable(); rotation.Disable(); eyeTracked.Disable();
            hasLastWorldGaze = false;
            if (GazeTracked && !Pressed) ResetHand();
        }
    }

    private void OnDisable()
    {
        OVRManager.InputFocusLost -= ResetHand;
        OVRManager.InputFocusAcquired -= RefreshPermissions;
        PointableCanvasModule.WhenSelectableHovered -= HoverChanged;
        PointableCanvasModule.WhenSelectableUnhovered -= HoverChanged;
        ResetHand();
        eyeAllowed = false;
        rotation?.Dispose();
        tracking?.Dispose();
        eyeTracked?.Dispose();
    }

    private void ResetHand()
    {
        earRest.TrackingLost();
        var other = rig ? (left ? rig.rightPinch : rig.leftPinch) : null;
        if (GazeTracked && gazeAim.HasDirection && other && other.GazeTracked && !other.Active)
            other.gazeAim.CopyFrom(gazeAim);
        Active = armed = GazeTracked = assistReady = handDragging = gazeDragging = false;
        hasGazeDragGain = false;
        gazeDragGain = GazeDragGain;
        hasLastWorldGaze = false;
        TipGap = float.NaN;
        missingSince = -1f;
        releasedFrame = -1;
        lastSystemAimTime = float.NegativeInfinity;
        eyeRecoverySince = -1f;
        ShowHandBeam(false);
        lastEyeTime = float.NegativeInfinity;
        gazeAim.Reset();
        handAim.Reset();
        if (!Pressed)
        {
            lastReleasedTime = float.NegativeInfinity;
            return;
        }
        Pressed = false;
        lastReleasedTime = Time.unscaledTime;
#if ABPLAYER_FIELD_DEBUG
        ABPlayer.FieldDebug.PicoFieldTrace.Current?.Pinch(this, "pinch_cancel");
#endif
        if (selectorSelected)
        {
            selectorSelected = false;
            PicoControllerRay.CancelPointer(ray);
            WhenUnselected?.Invoke();
        }
    }

    // Reject an already closed hand on acquisition. Hysteresis prevents multiple
    // clicks as the thumb and index fingertips move around the selection boundary.
    public static bool PinchState(float gap, bool pressed) => gap >= 0 && gap < (pressed ? .032f : .022f);

    // Follow PICO SDK 6.3.2 XR Origin official PXR_ReleaseThresholdButtonReader standard
    // (0.75 press / 0.65 release) for crisp zero-stickiness pinch release.
    // Space Pro hand-ray aimActivateValue touch-up occurs at or below 0.70, so keep
    // raw closing at 0.90 against partial-release bounces while allowing fresh verified
    // hand-ray pinches at 0.80.
    static Contact Strength(float value, bool handRay = false) =>
        value >= (handRay ? .9f : .75f) ? Contact.Closed :
        value <= (handRay ? .7f : .65f) ? Contact.Open : Contact.Between;
    static Contact Fingertips(float gap) => PinchState(gap, false) ? Contact.Closed :
        PinchState(gap, true) ? Contact.Between : Contact.Open;

    // Only ramp pre-pinch damping during deliberate closing toward 0.75, never on a
    // relaxed resting hand (avoid gluing hover to buttons).
    static float ComputePinchTension(float activate, float pinch, bool useGaze)
    {
        float tension = 0f;
        if (pinch is >= 0f and <= 1f)
            tension = Mathf.Max(tension, Mathf.InverseLerp(.55f, .75f, pinch));
        if (!useGaze && activate is >= 0f and <= 1f)
            tension = Mathf.Max(tension, Mathf.InverseLerp(.65f, .85f, activate));
        return Mathf.Clamp01(tension);
    }

    bool TryContact(float activate, float pinch, float gap, bool useGaze, out Contact contact)
    {
        TipGap = gap;
        bool hasAim = !useGaze && activate is >= 0 and <= 1;
        bool hasPinch = pinch is >= 0 and <= 1;
        bool tipsClosed = PinchState(gap, false);
        bool tipsWideOpen = float.IsFinite(gap) && gap >= .034f;
        bool fingersOpened = (hasPinch && pinch <= .65f && (!float.IsFinite(gap) || gap >= .028f)) ||
                             (!hasAim && !hasPinch && tipsWideOpen);
        // Only the measurement that started a press can release it.
        if (!Pressed)
        {
            if (fingersOpened) assistReady = true;
            if (hasAim)
            {
                // When the OS is in eye-hand mode or the wrist is tilted upward (e.g. aiming at
                // top-right controls), aimActivateValue can stay below 0.75 while pinchValue and
                // fingertips show a deliberate official 0.75 pinch. Promote to PressSource.Pinch
                // so the same channel releases it cleanly without a [0.50, 0.75) deadzone.
                pressSource = activate < .75f && assistReady && hasPinch && pinch >= .75f && tipsClosed
                    ? PressSource.Pinch : PressSource.AimActivate;
            }
            else
            {
                pressSource = hasPinch ? PressSource.Pinch : PressSource.Joints;
            }
        }
        bool ok;
        switch (pressSource)
        {
            case PressSource.AimActivate:
                contact = Strength(activate, handRay: true);
                ok = hasAim;
                // A fresh hand-ray pinch (after fingers clearly opened) triggers at PICO SDK 6.3.2
                // official 0.75 activate + 0.75 pinch + closed fingertips, while a partial-release
                // bounce stays gated at 0.90.
                if (ok && assistReady && contact != Contact.Closed &&
                    activate >= .75f && hasPinch && pinch >= .75f && tipsClosed)
                    contact = Contact.Closed;
                break;
            case PressSource.Pinch:
                contact = Strength(pinch, handRay: false);
                ok = hasPinch;
                break;
            default:
                contact = Fingertips(gap);
                ok = float.IsFinite(gap);
                break;
        }
        // Re-arm assist immediately on a full-finger release so rapid double-taps never miss.
        if (ok && contact == Contact.Open && fingersOpened) assistReady = true;
        return ok;
    }

    bool AcceptSample(bool complete, float now)
    {
        // A tracked hand can briefly lose an OpenXR action or optical frame.
        // Freeze the ray across brief dropouts without clearing armed or synthesizing an up.
        if (!complete)
        {
            if (!Active && !Pressed) return false;
            if (missingSince < 0f) missingSince = now;
            float limit = Pressed ? PressedDropoutGraceSeconds : HoverDropoutGraceSeconds;
            if (now - missingSince >= limit) ResetHand();
            return false;
        }
        missingSince = -1f;
        return true;
    }

    private static bool AimValid(bool allowed, InputTrackingState state, Quaternion aim) =>
        allowed && (state & InputTrackingState.Rotation) != 0 && Quaternion.Dot(aim, aim) is > .5f and < 1.5f;

    internal bool TryEyeRotation(out Quaternion worldGaze)
    {
        worldGaze = lastWorldGaze;
        if (!eyeAllowed || !rig || !rig.trackingSpace || !OVRManager.hasInputFocus) return false;
        var gaze = rotation.ReadValue<Quaternion>();
        if (!AimValid(eyeTracked.IsPressed(), (InputTrackingState)tracking.ReadValue<int>(), gaze)) return false;
        worldGaze = rig.trackingSpace.rotation * gaze.normalized;
        return true;
    }

    private void SetPressed(bool down)
    {
        if (Pressed == down) return;
        Pressed = down;
        if (down) assistReady = false;
        else
        {
            hasGazeDragGain = false;
            gazeDragGain = GazeDragGain;
            releasedFrame = Time.frameCount;
            lastReleasedTime = Time.unscaledTime;
        }
#if ABPLAYER_FIELD_DEBUG
        ABPlayer.FieldDebug.PicoFieldTrace.Current?.Pinch(this, down ? "pinch_down" : "pinch_up");
#endif
        if (down && !GazeTracked && lastReportedSource != pressSource)
        {
            lastReportedSource = pressSource;
            Debug.Log($"[PICO input] Hand ray {(left ? "left" : "right")} activation={pressSource}");
        }
        bool passthroughCaptured = ABPlayer.WindowPassthroughController.IsInputCaptured;
        if (down && !passthroughCaptured)
        {
            if (!selectorSelected)
            {
                selectorSelected = true;
                WhenSelected?.Invoke();
            }
        }
        else if (selectorSelected)
        {
            selectorSelected = false;
            if (passthroughCaptured) PicoControllerRay.CancelPointer(ray);
            WhenUnselected?.Invoke();
        }
    }

    bool SuppressAtEar(Transform eye, float now)
    {
        if (!earRest.Sample(eye.InverseTransformPoint(Wrist.position), now)) return false;
        if (Active || Pressed || GazeTracked || armed) ResetHand();
        return true;
    }

    private void Update()
    {
        if (left && permissionRefresh && rig)
        {
            permissionRefresh = false;
            RefreshPermissions();
            if (rig.rightPinch) rig.rightPinch.RefreshPermissions();
            PermissionsUpdated?.Invoke();
        }
        if (!rig || !rig.trackingSpace || !rig.centerEyeAnchor ||
            (!Application.isEditor && !OVRManager.hasInputFocus) ||
            ABPlayer.Interaction.CommonData.GetInputDetector()?.IsSuspended == true)
        {
            ResetHand();
            return;
        }
        if (ABPlayer.WindowPassthroughController.IsInputCaptured && selectorSelected)
        {
            selectorSelected = false;
            PicoControllerRay.CancelPointer(ray);
            WhenUnselected?.Invoke();
        }
        RefreshAimSource();
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        // Preserve the existing isolated hand replay. Native input checks do not inject ReplayInput.
        if (ABPlayer.XrReplay.Running)
        {
            var handSource = left ? ABPlayer.Interaction.CommonData.getLeftHand() : ABPlayer.Interaction.CommonData.getRightHand();
            if (handSource && handSource.ModifyDataFromSource?.GetType().DeclaringType == typeof(ABPlayer.ReplayInput))
            {
                if (!handSource.IsConnected || !handSource.GetPointerPose(out var pointer)) { ResetHand(); return; }
                Wrist = pointer;
                if (SuppressAtEar(rig.centerEyeAnchor, Time.unscaledTime)) return;
                bool closed = handSource.GetFingerIsPinching(Oculus.Interaction.Input.HandFinger.Index);
                var head = rig.centerEyeAnchor;
                Quaternion simulated = ReplayGazeTarget is Vector3 target
                    ? Quaternion.LookRotation(target - head.position, head.up) : default;
                bool allowGaze = AllowGaze(ReplayMode, true, true);
                if (!allowGaze && GazeTracked && !Pressed) ResetHand();
                bool replayUseGaze = Pressed ? GazeTracked : (allowGaze && ReplayGazeTarget.HasValue);
                AimAndPinch(Strength(closed ? 1 : 0), pointer.position, head, replayUseGaze,
                    replayUseGaze && !(allowGaze && ReplayGazeTarget.HasValue), simulated, pointer);
                return;
            }
        }
#endif
        if (!handAllowed || !OVRManager.hasInputFocus)
        {
            ResetHand();
            return;
        }
        if (hands == null || !hands.running)
            hands = XRGeneralSettings.Instance?.Manager?.activeLoader?.GetLoadedSubsystem<XRHandSubsystem>();
        var side = left ? OVRInput.Controller.LTouch : OVRInput.Controller.RTouch;
        bool controllerBlocking = (OVRInput.GetControllerPositionTracked(side) && OVRInput.GetControllerOrientationTracked(side)) ||
            (systemMode == ControllerMode && OVRInput.GetConnectedControllers() != OVRInput.Controller.None);
        if (hands == null || !hands.running || controllerBlocking)
        {
            ResetHand();
            return;
        }
        float now = Time.unscaledTime;
        var hand = left ? hands.leftHand : hands.rightHand;
        if (!hand.isTracked || hand.handedness != (left ? Handedness.Left : Handedness.Right) ||
            !float.IsFinite(hand.rootPose.position.sqrMagnitude))
        {
            if (Active || Pressed) AcceptSample(false, now);
            else ResetHand();
            return;
        }
        var space = rig.trackingSpace;
        var eye = rig.centerEyeAnchor;
        Wrist = new Pose(space.TransformPoint(hand.rootPose.position), space.rotation * hand.rootPose.rotation);
        if (SuppressAtEar(eye, now)) return;
        bool valid = TryEyeRotation(out var worldGaze);
        ResolveGazeMode(valid, worldGaze, now, out bool useGaze, out bool eyeFrozen, out Quaternion effectiveGaze);
        var gestures = left ? hands.leftHandCommonGestures : hands.rightHandCommonGestures;
        var midpoint = Wrist.position;
        float gap = float.NaN;
        if (hand.GetJoint(XRHandJointID.IndexTip).TryGetPose(out var finger) &&
            hand.GetJoint(XRHandJointID.ThumbTip).TryGetPose(out var thumb))
        {
            gap = Vector3.Distance(finger.position, thumb.position);
            if (float.IsFinite(gap)) midpoint = space.TransformPoint((finger.position + thumb.position) * .5f);
        }
        float activate = gestures != null && gestures.TryGetAimActivateValue(out float a) ? a : -1;
        float pinchValue = gestures != null && gestures.TryGetPinchValue(out float p) ? p : -1;
#if ABPLAYER_FIELD_DEBUG
        if (ABPlayer.FieldDebug.PicoFieldTrace.Current != null)
        {
            DebugActivate = activate;
            DebugPinch = pinchValue;
            DebugGap = gap;
        }
#endif
        Pose? pointerPose = useGaze ? null : HandPointer(hand, gestures, space, now);
        bool measured = TryContact(activate, pinchValue, gap, useGaze, out var contact);
        if (!AcceptSample(measured && (useGaze || pointerPose.HasValue), now)) return;
        bool suppressPress = now < fistSuppressUntil;
        var vm = ABPlayer.PlayerApp.GetViewModel();
        if (!suppressPress && !Pressed && (ABPlayer.SettingsPanelView.Practicing(vm) ||
            (vm?.CurrentView.Value?.IsFeedStream == true && !vm.SettingsOverlayOpen.Value && ABPlayer.GlobalHandGestures.Enabled)) &&
            ReadFistPose(hand, space, out var fw, out var fi1, out var fm1, out var fr1,
                out var fiTip, out var fmTip, out var frTip))
        {
            var fs = ABPlayer.Interaction.InputDetector.EvaluateFistPose(eye, fw, fi1, fm1, fr1, fiTip, fmTip, frTip);
            if (fs.tracked && fs.inArmZone && fs.fistEnter) suppressPress = true;
        }
        // Two-hand shielding: prevent phantom clicks when hands are clasped or overlapping,
        // or when both armed hands pinch simultaneously. Do not guess palm-facing-eye in app
        // code: PICO OS already steals focus for its Home gesture, while a wide palm cone
        // falsely swallows right-hand pinches when looking or aiming up-right.
        if (!suppressPress && !Pressed)
        {
            var otherRawHand = left ? hands.rightHand : hands.leftHand;
            var otherGestures = left ? hands.rightHandCommonGestures : hands.leftHandCommonGestures;
            var otherComp = rig ? (left ? rig.rightPinch : rig.leftPinch) : null;
            if ((!otherComp || !otherComp.earRest.Blocked) &&
                (AreHandsOverlapping(hand, otherRawHand) ||
                 IsSimultaneousFreshPinch(otherComp, otherRawHand, otherGestures, useGaze)))
                suppressPress = true;
        }
        if (suppressPress)
        {
            contact = Contact.Between;
            armed = false;
        }
        if (useGaze && gestures != null && gestures.TryGetPinchPose(out var pinch) &&
            (pinch.position - hand.rootPose.position).sqrMagnitude < .09f)
            midpoint = space.TransformPoint(pinch.position);
        float tension = Pressed ? 0f : ComputePinchTension(activate, pinchValue, useGaze);
        AimAndPinch(contact, midpoint, eye, useGaze, eyeFrozen, effectiveGaze, pointerPose, tension);
    }

    static bool TryRawMidpoint(XRHand hand, out Vector3 mid)
    {
        mid = default;
        if (!hand.GetJoint(XRHandJointID.IndexTip).TryGetPose(out var i) ||
            !hand.GetJoint(XRHandJointID.ThumbTip).TryGetPose(out var t)) return false;
        mid = (i.position + t.position) * .5f;
        return float.IsFinite(mid.sqrMagnitude);
    }

    static bool AreHandsOverlapping(XRHand a, XRHand b)
    {
        if (!a.isTracked || !b.isTracked) return false;
        if (!float.IsFinite(a.rootPose.position.sqrMagnitude) || !float.IsFinite(b.rootPose.position.sqrMagnitude))
            return false;
        if ((a.rootPose.position - b.rootPose.position).sqrMagnitude <
            TwoHandWristProximityMeters * TwoHandWristProximityMeters)
            return true;
        return TryRawMidpoint(a, out var ma) && TryRawMidpoint(b, out var mb) &&
               (ma - mb).sqrMagnitude < TwoHandMidpointProximityMeters * TwoHandMidpointProximityMeters;
    }

    static bool IsSimultaneousFreshPinch(PicoGazePinch other, XRHand otherHand,
        XRCommonHandGestures otherGestures, bool useGaze)
    {
        if (!other || !other.armed || other.Pressed || !otherHand.isTracked || otherGestures == null)
            return false;
        if (otherGestures.TryGetPinchValue(out float op) && op >= .75f) return true;
        return !useGaze && otherGestures.TryGetAimActivateValue(out float oa) && oa >= .75f;
    }

    // Prevent hand-eye fighting across human blinks (150-350ms) and flaky eye frames:
    // keep gaze frozen (while still accepting pinches!) for up to EyeBlinkHoldSeconds,
    // and require brief continuous confirmation before leaving sustained hand-ray fallback.
    void ResolveGazeMode(bool rawEyeValid, Quaternion rawWorldGaze, float now,
        out bool useGaze, out bool eyeFrozen, out Quaternion effectiveGaze)
    {
        var other = rig ? (left ? rig.rightPinch : rig.leftPinch) : null;
        if (!eyeAllowed)
        {
            eyeRecoverySince = -1f;
            hasLastWorldGaze = false;
            useGaze = Pressed && GazeTracked;
            eyeFrozen = useGaze;
            effectiveGaze = lastWorldGaze;
            return;
        }
        if (rawEyeValid)
        {
            lastEyeTime = now;
            lastWorldGaze = rawWorldGaze;
            hasLastWorldGaze = true;
            if (!GazeTracked && !Pressed && Active)
            {
                if (eyeRecoverySince < 0f) eyeRecoverySince = now;
                bool recovered = now - eyeRecoverySince >= EyeRecoveryConfirmSeconds;
                useGaze = recovered;
                eyeFrozen = false;
                effectiveGaze = rawWorldGaze;
                return;
            }
            eyeRecoverySince = -1f;
            useGaze = Pressed ? GazeTracked : true;
            eyeFrozen = false;
            effectiveGaze = rawWorldGaze;
            return;
        }
        eyeRecoverySince = -1f;
        if (other && other.hasLastWorldGaze && other.lastEyeTime > lastEyeTime)
        {
            lastEyeTime = other.lastEyeTime;
            lastWorldGaze = other.lastWorldGaze;
            hasLastWorldGaze = true;
        }
        bool withinBlinkHold = hasLastWorldGaze && (now - lastEyeTime) < EyeBlinkHoldSeconds;
        if (Pressed)
        {
            useGaze = GazeTracked;
            eyeFrozen = GazeTracked;
        }
        else if (withinBlinkHold)
        {
            useGaze = true;
            eyeFrozen = true;
        }
        else
        {
            useGaze = false;
            eyeFrozen = false;
        }
        effectiveGaze = lastWorldGaze;
    }

    Pose? HandPointer(XRHand hand, XRCommonHandGestures gestures, Transform space, float now)
    {
        if ((!Pressed || systemAim) && gestures != null && gestures.TryGetAimPose(out var aim) &&
            (aim.position - hand.rootPose.position).sqrMagnitude < .09f &&
            Quaternion.Dot(aim.rotation, aim.rotation) is > .5f and < 1.5f)
        {
            systemAim = true;
            lastSystemAimTime = now;
            return new Pose(space.TransformPoint(aim.position), space.rotation * aim.rotation.normalized);
        }
        if (Pressed && systemAim) return null;
        // Hold across brief OpenXR aim dropouts instead of snapping ~20 deg to joint fallback.
        if (systemAim && now - lastSystemAimTime < .15f) return null;
        systemAim = false;

        // Some runtimes provide joints without XR_EXT_hand_interaction. Use
        // knuckles, not closing fingertips, so pinching does not steer the ray.
        if (!hand.GetJoint(XRHandJointID.IndexProximal).TryGetPose(out var index)) return null;
        var knuckle = index.position;
        if (hand.GetJoint(XRHandJointID.MiddleProximal).TryGetPose(out var middle))
            knuckle = (knuckle + middle.position) * .5f;
        return JointPointer(Wrist.position, space.TransformPoint(knuckle));
    }

    static Pose? JointPointer(Vector3 wrist, Vector3 knuckle)
    {
        var forward = knuckle - wrist;
        if (!(forward.sqrMagnitude is > .0004f and < .0625f)) return null;
        return new Pose(knuckle, Quaternion.LookRotation(forward));
    }

    private void AimAndPinch(Contact contact, Vector3 midpoint, Transform eye, bool useGaze, bool eyeFrozen,
        Quaternion gaze, Pose? pointer, float pinchTension = 0f)
    {
        // The source that began a drag owns it through release.
        if (!Pressed && GazeTracked != useGaze)
        {
            gazeAim.Reset();
            handAim.Reset();
            GazeTracked = useGaze;
            ShowHandBeam(false);
            armed = false;
            Active = false;
        }
        if (GazeTracked)
        {
            var aim = Pressed ? lockedAim
                : eyeFrozen ? gazeAim.Hold(eye.position, gaze, Time.unscaledDeltaTime, pinchTension)
                : gazeAim.Sample(eye.position, gaze, Time.unscaledDeltaTime, pinchTension);
            ApplyPinch(contact, midpoint, eye.position, aim);
            return;
        }
        if (pointer is not Pose handPose) { ResetHand(); return; }
        ApplyHand(contact, handPose, Time.unscaledDeltaTime, pinchTension);
    }

    private void ApplyHand(Contact contact, Pose handPose, float dt, float pinchTension = 0f)
    {
        // Keep tracking while the visible pointer is locked for a click. Reusing
        // the locked transform here would enlarge the drag dead zone at high Hz.
        if (!Active) handAim.Reset();
        var filtered = handAim.Sample(handPose, dt, Pressed, Pressed && handDragging, pinchTension);
        ApplyPinch(contact, filtered.position, filtered.position, filtered.rotation);
#if ABPLAYER_FIELD_DEBUG
        if (ABPlayer.FieldDebug.PicoFieldTrace.Current != null)
            DebugFilterAngle = handAim.LastFilterAngle;
#endif
    }

    private void ApplyPinch(Contact contact, Vector3 midpoint, Vector3 origin, Quaternion aim)
    {
        if (contact == Contact.Open) armed = true;
        bool down = armed && (contact == Contact.Closed || (Pressed && contact == Contact.Between));
        var other = rig ? (left ? rig.rightPinch : rig.leftPinch) : null;
        float now = Time.unscaledTime;
        bool otherBusy = other && (other.Pressed || other.releasedFrame == Time.frameCount ||
                                   now - other.lastReleasedTime < OtherHandLockoutSeconds);
        if (!Pressed && other && (otherBusy || (other.Active && (GazeTracked || other.GazeTracked))))
        {
            // Keep a single gaze hover, and shield against the idle hand clicking or
            // stealing focus while the operating hand is pinching/dragging or in its
            // post-release cooldown (in BOTH gaze and hand-ray modes).
            if (otherBusy || !GazeTracked || (other.GazeTracked && !down))
            {
                if (contact == Contact.Closed) armed = false;
                if (other.Pressed || GazeTracked || other.GazeTracked)
                {
                    Active = false;
                    ShowHandBeam(false);
                    return;
                }
                down = false;
            }
            else if (other.Active && (GazeTracked || other.GazeTracked))
            {
                if (other.GazeTracked)
                {
                    gazeAim.CopyFrom(other.gazeAim);
                    aim = other.transform.rotation;
                }
                other.Active = false;
                other.ShowHandBeam(false);
            }
        }
        Active = true;
        ShowHandBeam(!GazeTracked);
        if (!Pressed)
        {
            transform.SetPositionAndRotation(origin, aim);
            if (down)
            {
                startPinch = midpoint;
                lockedOrigin = origin;
                lockedAim = aim;
                handDragging = false;
                gazeDragging = false;
                hasGazeDragGain = TryResolveGazeDragGain(out gazeDragGain);
            }
        }
        else if (GazeTracked && down)
        {
            // Maintain the ray across saccades and small pinch recoil; amplify planar hand
            // travel past the 6mm click-lock deadzone proportionally to the hovered panel's
            // world scale so scrolling/sliders keep uniform leverage across small and giant
            // screens, while keeping panel grab/resize 1:1 in 3D.
            Vector3 handMove = midpoint - startPinch;
            bool panelGrab = ABPlayer.Interaction.CommonData.IsPanelGrabActive;
            if (panelGrab)
            {
                Vector3 delta = ComputePanelGrabDelta(handMove);
                gazeDragging |= delta.sqrMagnitude > 0f;
                if (gazeDragging)
                    transform.SetPositionAndRotation(lockedOrigin + delta, lockedAim);
            }
            else
            {
                if (!hasGazeDragGain)
                    hasGazeDragGain = TryResolveGazeDragGain(out gazeDragGain);
                Vector3 delta = ComputeGazeDragDelta(handMove, lockedAim, gazeDragGain);
                gazeDragging |= delta.sqrMagnitude > 0f;
                if (gazeDragging)
                    transform.SetPositionAndRotation(lockedOrigin + delta, lockedAim);
            }
        }
        else if (down)
        {
            handDragging |= (origin - lockedOrigin).sqrMagnitude > .000064f ||
                Vector3.Angle(lockedAim * Vector3.forward, aim * Vector3.forward) > .90f;
            if (handDragging) transform.SetPositionAndRotation(origin, aim);
        }
        SetPressed(down);
    }

    internal static float ComputeGazeDragGain(float surfaceScale)
    {
        float reference = ABPlayer.Interaction.ScreenSpatialLimits.DefaultScale;
        if (!(surfaceScale > 0f) || !float.IsFinite(surfaceScale) || !(reference > 0f))
            return GazeDragGain;
        return Mathf.Clamp(GazeDragGain * (surfaceScale / reference), GazeDragMinGain, GazeDragMaxGain);
    }

    internal static float ResolveGazeDragGain(Transform surfaceTransform)
    {
        if (!surfaceTransform) return GazeDragGain;
        Vector3 scale = surfaceTransform.lossyScale;
        float surfaceScale = Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.y));
        return ComputeGazeDragGain(surfaceScale);
    }

    internal static Vector3 ComputePanelGrabDelta(Vector3 handMove)
    {
        float distSq = handMove.sqrMagnitude;
        float deadSq = GazeDragDeadzone * GazeDragDeadzone;
        if (distSq <= deadSq) return Vector3.zero;
        float dist = Mathf.Sqrt(distSq);
        return handMove * (((dist - GazeDragDeadzone) / dist));
    }

    internal static Vector3 ComputeGazeDragDelta(Vector3 handMove, Quaternion aim, float gain)
    {
        // Project out motion along the locked gaze ray: shifting the ray origin along its
        // own direction never moves the hit point on a plane, whereas amplifying depth drift
        // at large screen scales can push the origin past the panel and break the drag.
        Vector3 aimForward = aim * Vector3.forward;
        Vector3 planar = aimForward.sqrMagnitude > 1e-6f
            ? Vector3.ProjectOnPlane(handMove, aimForward.normalized)
            : handMove;
        float distSq = planar.sqrMagnitude;
        float deadSq = GazeDragDeadzone * GazeDragDeadzone;
        if (distSq <= deadSq) return Vector3.zero;
        float dist = Mathf.Sqrt(distSq);
        return planar * (((dist - GazeDragDeadzone) / dist) * gain);
    }

    private bool TryResolveGazeDragGain(out float gain)
    {
        if (ABPlayer.WindowPassthroughController.IsInputCaptured)
        {
            gain = WindowRedrawGazeDragGain;
            return true;
        }
        gain = GazeDragGain;
        if (!ray) return false;
        var target = ray.SelectedInteractable ? ray.SelectedInteractable
            : ray.Interactable ? ray.Interactable
            : ray.Candidate;
        if (!target) return false;
        Vector3 scale = target.transform.lossyScale;
        float surfaceScale = Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.y));
        if (!(surfaceScale > 0f) || !float.IsFinite(surfaceScale)) return false;
        gain = ComputeGazeDragGain(surfaceScale);
        return true;
    }

    void ShowHandBeam(bool show)
    {
        if (handBeam && handBeam.enabled != show) handBeam.enabled = show;
        // Disabling RayInteractorRayVisual only unsubscribes it from updates.
        if (!show && handBeamRenderer && handBeamRenderer.enabled) handBeamRenderer.enabled = false;
    }

#if UNITY_EDITOR
    void CheckHandContact()
    {
        void Step(float aim, float pinch, float gap, float now)
        {
            if (AcceptSample(TryContact(aim, pinch, gap, false, out var contact), now))
                ApplyHand(contact, Pose.identity, 1f / 90);
        }
        Step(0, 0, .05f, 0);
        Step(.86f, .98f, .04f, .01f);
        if (Pressed) throw new InvalidOperationException("Weak aim ignored open fingertips.");
        Step(.86f, .98f, .012f, .02f);
        if (!Pressed) throw new InvalidOperationException("Confirmed pinch missed.");
        Step(-1, 0, .05f, .03f);
        if (!Pressed || !Active) throw new InvalidOperationException("Missing aim generated a release.");
        Step(.94f, .98f, .012f, .05f);
        Step(.65f, .98f, .012f, .06f);
        Step(.86f, .98f, .012f, .07f);
        if (Pressed) throw new InvalidOperationException("Partial release re-grabbed.");
        Step(.95f, 1, .01f, .08f);
        Step(-1, 1, .01f, .09f);
        Step(-1, 1, .01f, .20f);
        if (Active || Pressed) throw new InvalidOperationException("Missing aim did not cancel.");
        Step(-1, 0, .05f, .21f);
        Step(-1, 1, .01f, .22f);
        Step(0, 1, .01f, .23f);
        if (!Pressed || pressSource != PressSource.Pinch)
            throw new InvalidOperationException("Returning aim stole a held pinch.");
        ResetHand();
        // OS eye-hand mode or angled hand where aimActivateValue stays 0 while fingers pinch.
        Step(0f, .1f, .05f, .30f);
        Step(0f, .76f, .020f, .31f);
        if (!Pressed || pressSource != PressSource.Pinch)
            throw new InvalidOperationException("Dead aimActivateValue blocked confirmed fingertip pinch.");
        Step(0f, .64f, .045f, .32f);
        if (Pressed) throw new InvalidOperationException("Fallback pinch did not release crisply at 0.65.");
        // Tilted upward wrist (e.g. top-right corner) where aimActivateValue sits in [0.50, 0.75).
        Step(.62f, .76f, .020f, .324f);
        if (!Pressed || pressSource != PressSource.Pinch)
            throw new InvalidOperationException("Tilted-wrist aimActivateValue blocked official 0.75 pinch.");
        Step(.60f, .25f, .045f, .328f);
        // Fresh hand-ray pinch at official 0.75 activate + 0.75 pinch + closed fingertips.
        Step(.75f, .76f, .020f, .33f);
        if (!Pressed || pressSource != PressSource.AimActivate)
            throw new InvalidOperationException("Official 0.75 hand-ray pinch missed.");
        Step(.65f, .25f, .045f, .34f);
        // Brief hover dropout (<60ms) must preserve Active & armed without resetting.
        Step(-1, -1, float.NaN, .35f);
        if (!Active || !armed) throw new InvalidOperationException("Single-frame hover dropout reset hand.");
        Step(-1, -1, float.NaN, .42f);
        if (Active || armed) throw new InvalidOperationException("Sustained hover dropout did not reset hand.");
        ResetHand();
    }

    void CheckBlinkAndRecovery()
    {
        ResetHand();
        eyeAllowed = true;
        var q0 = Quaternion.Euler(0, 5, 0);
        ResolveGazeMode(true, q0, 1.0f, out bool useGaze, out bool frozen, out _);
        GazeTracked = useGaze;
        Active = true;
        if (!useGaze || frozen) throw new InvalidOperationException("Valid gaze did not activate.");
        // 250ms human blink must stay in gaze (frozen) without popping hand rays.
        ResolveGazeMode(false, Quaternion.identity, 1.25f, out useGaze, out frozen, out _);
        if (!useGaze || !frozen) throw new InvalidOperationException("Normal blink triggered hand-ray fighting.");
        // Sustained >400ms eye loss falls back to hand ray; single valid frame must not ping-pong.
        ResolveGazeMode(false, Quaternion.identity, 1.45f, out useGaze, out frozen, out _);
        if (useGaze) throw new InvalidOperationException("Sustained eye loss did not fall back to hand ray.");
        GazeTracked = false;
        ResolveGazeMode(true, q0, 1.50f, out useGaze, out frozen, out _);
        if (useGaze) throw new InvalidOperationException("Single valid eye frame ping-ponged out of hand ray.");
        ResolveGazeMode(true, q0, 1.59f, out useGaze, out frozen, out _);
        if (!useGaze || frozen) throw new InvalidOperationException("Sustained eye recovery did not restore gaze.");
        eyeAllowed = false;
        ResetHand();
    }

    void CheckGazeHands()
    {
        var node = new GameObject("Other hand");
        node.SetActive(false);
        try
        {
            var other = node.AddComponent<PicoGazePinch>();
            rig = other.rig = gameObject.AddComponent<OVRCameraRig>();
            rig.leftPinch = this;
            rig.rightPinch = other;
            left = true;
            var target = Quaternion.Euler(0, 6, 0);
            void Step(PicoGazePinch h, Contact c) =>
                h.ApplyPinch(c, Vector3.zero, Vector3.zero, h.left ? target : Quaternion.identity);
            GazeTracked = other.GazeTracked = true;
            Step(this, Contact.Open);
            Step(other, Contact.Open);
            if (!Active || other.Active) throw new InvalidOperationException("Duplicate gaze hover.");
            Step(other, Contact.Closed);
            if (Active || !other.Active || !other.Pressed || other.transform.rotation != target)
                throw new InvalidOperationException("Gaze pinch lost its hovered target during handoff.");
            GazeTracked = false;
            Step(this, Contact.Closed);
            if (Active || Pressed || !other.Pressed) throw new InvalidOperationException("Hand fallback stole gaze.");
            Step(other, Contact.Open);
            other.releasedFrame = -1;
            GazeTracked = true;
            // Immediately after other hand releases, cooldown must block stray opposite-hand clicks.
            Step(this, Contact.Open);
            Step(this, Contact.Closed);
            if (Active || Pressed) throw new InvalidOperationException("Opposite hand bypassed post-release lockout.");
            other.lastReleasedTime = float.NegativeInfinity;
            Step(this, Contact.Closed);
            if (Active || Pressed) throw new InvalidOperationException("Suppressed pinch leaked on release.");
            Step(this, Contact.Open);
            Step(this, Contact.Closed);
            if (!Pressed || other.Active) throw new InvalidOperationException("Opposite hand did not rearm.");
            Step(this, Contact.Open);
            lastReleasedTime = float.NegativeInfinity;
            releasedFrame = -1;
            GazeTracked = other.GazeTracked = false;
            Step(this, Contact.Open);
            Step(other, Contact.Open);
            if (!Active || !other.Active) throw new InvalidOperationException("Hand-only pointing was restricted.");
            // While one hand presses in hand-ray mode, the idle hand must be shielded.
            Step(other, Contact.Closed);
            Step(this, Contact.Closed);
            if (Active || Pressed || !other.Pressed) throw new InvalidOperationException("Idle hand interfered during hand-ray press.");
            Step(other, Contact.Open);
            other.releasedFrame = -1;
            Step(this, Contact.Open);
            Step(this, Contact.Closed);
            if (Pressed) throw new InvalidOperationException("Idle hand pressed during hand-ray post-release cooldown.");
            other.lastReleasedTime = float.NegativeInfinity;
            Step(this, Contact.Open);
            Step(this, Contact.Closed);
            if (!Pressed) throw new InvalidOperationException("Ear test pinch was not armed.");
            Wrist = new Pose(node.transform.TransformPoint(new Vector3(-.14f, -.08f, -.06f)), Quaternion.identity);
            if (!SuppressAtEar(node.transform, 0) || Active || Pressed || armed || selectorSelected || !other.Active)
                throw new InvalidOperationException("Ear pose did not cancel only the resting hand.");
            Wrist = new Pose(node.transform.TransformPoint(Vector3.forward * .3f), Quaternion.identity);
            if (!SuppressAtEar(node.transform, .01f) || SuppressAtEar(node.transform, .17f))
                throw new InvalidOperationException("Hand ray did not recover after leaving the ear.");
            Step(this, Contact.Closed);
            if (Pressed || !Active) throw new InvalidOperationException("Held pinch fired on ear recovery.");
        }
        finally
        {
            rig = null;
            DestroyImmediate(node);
            ResetHand();
        }
    }

    void CheckSingleHandWave()
    {
        var vm = gameObject.AddComponent<ABPlayer.ViewModel>();
        vm.SwitchToSearchView();
        foreach (var side in new[] { Handedness.Left, Handedness.Right })
        {
            left = side == Handedness.Left;
            if (left) vm.SwitchToSettingsView();
            var previous = vm.CurrentView.Value;
            int depth = vm.NavigationDepth;
            vm.SwitchToFeedStreamView();
            if (!left) vm.SwitchToSettingsView();
            var hand = XRHandProviderUtility.CreateHand(side, Unity.Collections.Allocator.Temp);
            try
            {
                var origin = new Vector3(left ? -.2f : .2f, -.18f, .38f);
                hand.SetRootPose(new Pose(origin, Quaternion.identity));
                var joints = hand.GetRawJointArray();
                void Put(XRHandJointID id, Vector3 offset) => joints[id.ToIndex()] =
                    XRHandProviderUtility.CreateJoint(side, XRHandJointTrackingState.Pose, id, new Pose(origin + offset, Quaternion.identity));
                InputDetector.Wave wave = default;
                int backs = 0;
                for (int n = 0; n <= 50; n++)
                {
                    var tilt = Quaternion.AngleAxis((left ? -15 : 15) * (Mathf.PingPong(1 + n / 10f, 2) - 1), Vector3.forward);
                    Put(XRHandJointID.ThumbTip, tilt * new Vector3(.06f, .08f));
                    Put(XRHandJointID.IndexTip, tilt * new Vector3(-.02f, .16f));
                    Put(XRHandJointID.MiddleTip, tilt * Vector3.up * .17f);
                    Put(XRHandJointID.RingTip, tilt * new Vector3(.02f, .16f));
                    if (!ReadWavePose(hand, transform, out var w, out var i, out var m, out var r))
                        throw new InvalidOperationException("Open hand required a pointing ray: " + side);
                    if (InputDetector.TrackOpenHand(ref wave, transform, w, i, m, r, n / 72f))
                    {
                        backs++;
                        if (!vm.ExitPlayback()) throw new InvalidOperationException("PICO wave did not exit playback");
                    }
                }
                if (vm.SettingsOverlayOpen.Value || vm.CurrentView.Value != previous || vm.NavigationDepth != depth || vm.ExitPlayback())
                    throw new InvalidOperationException("PICO wave lost the pre-playback page: " + side);
                vm.SwitchToSearchView();
                Put(XRHandJointID.ThumbTip, Vector3.up * .15f);
                Put(XRHandJointID.IndexTip, Vector3.up * .16f);
                if (backs != 1 || ReadWavePose(hand, transform, out _, out _, out _, out _))
                    throw new InvalidOperationException("PICO single-hand wave or pinch failed: " + side);

                // Verify PICO OpenXR joint extraction feeds the shared fist evaluator cleanly.
                Put(XRHandJointID.IndexProximal, new Vector3(-.022f, .088f, 0f));
                Put(XRHandJointID.MiddleProximal, new Vector3(0f, .092f, 0f));
                Put(XRHandJointID.RingProximal, new Vector3(.022f, .088f, 0f));
                Put(XRHandJointID.IndexTip, new Vector3(-.020f, .055f, -.032f));
                Put(XRHandJointID.MiddleTip, new Vector3(0f, .052f, -.034f));
                Put(XRHandJointID.RingTip, new Vector3(.020f, .056f, -.032f));
                if (!ReadFistPose(hand, transform, out var fw, out var fi1, out var fm1, out var fr1,
                        out var fiTip, out var fmTip, out var frTip))
                    throw new InvalidOperationException("PICO fist joint extraction failed: " + side);
                var fistSample = ABPlayer.Interaction.InputDetector.EvaluateFistPose(
                    transform, fw, fi1, fm1, fr1, fiTip, fmTip, frTip);
                if (!fistSample.tracked || !fistSample.inArmZone || !fistSample.fistEnter || !fistSample.fistHold)
                    throw new InvalidOperationException("PICO fist evaluation failed: " + side);

                // Verify SuppressPinchForFist cancels an active press cleanly.
                Pressed = false;
                armed = true;
                ApplyPinch(Contact.Closed, Vector3.zero, Vector3.up, Quaternion.identity);
                if (!Pressed) throw new InvalidOperationException("PICO fist suppress setup did not press: " + side);
                SuppressPinchForFist();
                if (Pressed || armed) throw new InvalidOperationException("PICO SuppressPinchForFist did not clear press: " + side);
                fistSuppressUntil = float.NegativeInfinity;
            }
            finally { XRHandProviderUtility.DisposeHand(hand); }
        }
    }

    public static void CheckSelection()
    {
        HandEarRest.Check();
        PicoGazeAim.Check();
        if (!AllowGaze(3, true, true) || AllowGaze(5, true, true) || AllowGaze(4, true, true) ||
            AllowGaze(-1, true, true) || AllowGaze(3, true, false) || AllowGaze(3, false, true))
            throw new InvalidOperationException("PICO system pointing mode failed.");
        if (AimValid(false, InputTrackingState.Rotation, Quaternion.identity) ||
            AimValid(true, InputTrackingState.Position, Quaternion.identity) ||
            AimValid(true, InputTrackingState.Rotation, default) ||
            !AimValid(true, InputTrackingState.Rotation, Quaternion.identity))
            throw new InvalidOperationException("PICO eye tracking validity failed");
        var knuckle = new Vector3(.04f, 0, .08f);
        if (JointPointer(Vector3.zero, knuckle) is not Pose pose || pose.position != knuckle ||
            Vector3.Angle(pose.rotation * Vector3.forward, knuckle) > .05f ||
            JointPointer(Vector3.one, Vector3.one) != null)
            throw new InvalidOperationException("PICO joint-based hand aim failed");
        var go = new GameObject("PICO pinch check");
        go.SetActive(false);
        try
        {
            var pinch = go.AddComponent<PicoGazePinch>();
            pinch.CheckHandContact();
            pinch.CheckBlinkAndRecovery();
            pinch.CheckGazeHands();
            pinch.CheckSingleHandWave();
            pinch.GazeTracked = true;
            int downs = 0, ups = 0;
            pinch.WhenSelected += () => downs++;
            pinch.WhenUnselected += () => ups++;
            void Step(float gap) => pinch.ApplyPinch(Fingertips(gap), Vector3.zero, Vector3.up, Quaternion.identity);
            Step(.01f); Step(.045f); Step(.01f); Step(.028f);
            pinch.ApplyPinch(Fingertips(.02f), Vector3.right * .1f, Vector3.zero, Quaternion.Euler(0, 60, 0));
            if (downs != 1 || ups != 0 || !pinch.Pressed || go.transform.rotation != Quaternion.identity ||
                Vector3.Distance(go.transform.position, Vector3.up + ((.1f - GazeDragDeadzone) * GazeDragGain) * Vector3.right) > 1e-4f)
                throw new InvalidOperationException("PICO pinch drag failed");
            // Verify scale-aware gaze drag leverage and depth-axis projection.
            float defScale = ScreenSpatialLimits.DefaultScale;
            if (Mathf.Abs(ComputeGazeDragGain(defScale) - GazeDragGain) > 1e-4f ||
                Mathf.Abs(ComputeGazeDragGain(defScale * 5f) - GazeDragGain * 5f) > 1e-4f ||
                Mathf.Abs(ComputeGazeDragGain(ScreenSpatialLimits.MinScale) - GazeDragMinGain) > 1e-4f ||
                ComputeGazeDragGain(ScreenSpatialLimits.MaxScaleForDistance(ScreenSpatialLimits.MaxDistance)) > GazeDragMaxGain + 1e-4f ||
                Mathf.Abs(ComputeGazeDragGain(0f) - GazeDragGain) > 1e-4f ||
                Mathf.Abs(ComputeGazeDragGain(float.NaN) - GazeDragGain) > 1e-4f)
                throw new InvalidOperationException("PICO gaze drag scale leverage failed");
            var scaledPanel = new GameObject("Scaled panel check");
            try
            {
                scaledPanel.transform.localScale = Vector3.one * (defScale * 5f);
                if (Mathf.Abs(ResolveGazeDragGain(scaledPanel.transform) - GazeDragGain * 5f) > 1e-4f)
                    throw new InvalidOperationException("PICO gaze drag transform scale resolution failed");
            }
            finally { DestroyImmediate(scaledPanel); }
            float bigGain = ComputeGazeDragGain(defScale * 5f);
            if (ComputeGazeDragDelta(Vector3.forward * .15f, Quaternion.identity, bigGain) != Vector3.zero)
                throw new InvalidOperationException("PICO gaze drag did not reject pure depth movement");
            var combinedDelta = ComputeGazeDragDelta(new Vector3(0f, .1f, .08f), Quaternion.identity, bigGain);
            if (Vector3.Distance(combinedDelta, ((.1f - GazeDragDeadzone) * bigGain) * Vector3.up) > 1e-4f)
                throw new InvalidOperationException("PICO gaze drag failed to scale vertical travel without depth shift");
            var tiltedAim = Quaternion.Euler(25f, -30f, 0f);
            var tiltedDelta = ComputeGazeDragDelta(new Vector3(.05f, -.1f, .07f), tiltedAim, bigGain);
            if (tiltedDelta.sqrMagnitude <= 1e-4f || Mathf.Abs(Vector3.Dot(tiltedDelta, tiltedAim * Vector3.forward)) > 1e-4f)
                throw new InvalidOperationException("PICO gaze drag leaked depth drift on a tilted ray");
            // Verify eye-hand panorama grab bar converts locked-ray origin translation into accurate dome rotation rays.
            if (ABPlayer.PanoModeController.TryComputeGazeGrabRotationRays(Vector3.forward, Vector3.zero, .85f, out _, out _) ||
                ABPlayer.PanoModeController.TryComputeGazeGrabRotationRays(Vector3.forward, Vector3.forward * .3f, .85f, out _, out _))
                throw new InvalidOperationException("PICO gaze panorama grab did not ignore zero/depth-only deltas");
            if (!ABPlayer.PanoModeController.TryComputeGazeGrabRotationRays(Vector3.forward, Vector3.right * .17f, .85f, out var panoPrev, out var panoCur) ||
                Mathf.Abs(Vector3.Angle(panoPrev, panoCur) - (.2f * Mathf.Rad2Deg)) > .05f || panoCur.x <= 0f)
                throw new InvalidOperationException("PICO gaze panorama grab failed horizontal rotation math");
            var pitchedBase = (Quaternion.Euler(24f, 0f, 0f) * Vector3.forward).normalized;
            var pitchedUp = Vector3.ProjectOnPlane(Vector3.up * .17f, pitchedBase);
            if (!ABPlayer.PanoModeController.TryComputeGazeGrabRotationRays(pitchedBase, pitchedUp, .85f, out var pitchPrev, out var pitchCur) ||
                pitchCur.y <= pitchPrev.y || Mathf.Abs(Vector3.Angle(pitchPrev, pitchCur) - (pitchedUp.magnitude / .85f * Mathf.Rad2Deg)) > .05f)
                throw new InvalidOperationException("PICO gaze panorama grab failed pitched vertical rotation math");
            if (!ABPlayer.PanoModeController.TryComputeGazeGrabRotationRays(Vector3.forward, Vector3.right * 10f, .85f, out var clampPrev, out var clampCur) ||
                Vector3.Angle(clampPrev, clampCur) > 1.2f * Mathf.Rad2Deg + .05f)
                throw new InvalidOperationException("PICO gaze panorama grab failed single-frame spike clamp");
            Step(.045f); Step(.01f);
            pinch.ResetHand();
            pinch.ResetHand();
            Step(.01f);
            if (downs != 2 || ups != 2 || pinch.Pressed) throw new InvalidOperationException("PICO pinch rearm failed");
            void Pressure(float p) => pinch.ApplyPinch(Strength(p), Vector3.zero, Vector3.up, Quaternion.identity);
            Pressure(.98f); Pressure(.60f); Pressure(.74f);
            if (pinch.Pressed || downs != 2) throw new InvalidOperationException("Early PICO press.");
            Pressure(.75f); Pressure(.66f);
            if (!pinch.Pressed || downs != 3) throw new InvalidOperationException("PICO pressure hold failed.");
            Pressure(.65f);
            if (pinch.Pressed || ups != 3) throw new InvalidOperationException("PICO pressure release failed.");
            foreach (float hz in new[] { 45f, 72f, 90f, 120f })
            {
                pinch.ResetHand();
                float dt = 1 / hz;
                void Hand(Contact contact, float x) =>
                    pinch.ApplyHand(contact, new Pose(Vector3.right * x, Quaternion.identity), dt);
                Hand(Contact.Open, 0);
                Hand(Contact.Closed, 0);
                for (int i = 0; i < 12; ++i) Hand(Contact.Closed, .003f);
                if (pinch.handDragging || go.transform.position != Vector3.zero)
                    throw new InvalidOperationException($"PICO hand click drift at {hz} Hz.");
                for (int i = 0; i < 12; ++i) Hand(Contact.Closed, .012f);
                if (!pinch.handDragging || go.transform.position.x < .011f)
                    throw new InvalidOperationException($"PICO hand drag remained locked at {hz} Hz.");
                Hand(Strength(.72f, true), .052f);
                if (!pinch.Pressed || go.transform.position.x < .037f)
                    throw new InvalidOperationException($"PICO moving ray lag at {hz} Hz.");
                float held = go.transform.position.x;
                Hand(Strength(.7f, true), -.05f);
                if (pinch.Pressed || go.transform.position.x != held)
                    throw new InvalidOperationException($"PICO release moved the drag at {hz} Hz.");
                Hand(Strength(.81f, true), 0);
                if (pinch.Pressed) throw new InvalidOperationException("PICO hand re-grabbed on release.");
                Hand(Strength(1f, true), 0);
                Hand(Strength(.58f, true), 0);
                if (pinch.Pressed || downs != ups)
                    throw new InvalidOperationException("PICO hand failed to rearm and release.");
            }
        }
        finally { DestroyImmediate(go); }
    }
#endif
}
#endif
