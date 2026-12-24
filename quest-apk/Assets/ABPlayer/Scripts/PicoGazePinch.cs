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
    internal bool TryWavePose(out Vector3 wrist, out Vector3 index, out Vector3 middle, out Vector3 ring)
    {
        wrist = index = middle = ring = default;
        if (!isActiveAndEnabled || !handAllowed || Pressed || hands == null || !hands.running || !rig || !rig.trackingSpace)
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

    internal bool TryFistPose(out Vector3 wrist, out Vector3 index1, out Vector3 middle1, out Vector3 ring1,
        out Vector3 indexTip, out Vector3 middleTip, out Vector3 ringTip)
    {
        wrist = index1 = middle1 = ring1 = indexTip = middleTip = ringTip = default;
        if (!isActiveAndEnabled || !handAllowed || hands == null || !hands.running || !rig || !rig.trackingSpace)
            return false;
        var side = left ? OVRInput.Controller.LTouch : OVRInput.Controller.RTouch;
        if (OVRInput.GetControllerPositionTracked(side) && OVRInput.GetControllerOrientationTracked(side))
            return false;
        var hand = left ? hands.leftHand : hands.rightHand;
        return hand.isTracked && ReadFistPose(hand, rig.trackingSpace,
            out wrist, out index1, out middle1, out ring1, out indexTip, out middleTip, out ringTip);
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
        if (!Pressed) return;
        Pressed = false;
#if ABPLAYER_FIELD_DEBUG
        ABPlayer.FieldDebug.PicoFieldTrace.Current?.Pinch(this, "fist_cancel");
#endif
        PicoControllerRay.CancelPointer(ray);
        WhenUnselected?.Invoke();
    }
    public event Action WhenSelected;
    public event Action WhenUnselected;

    private InputAction rotation, tracking, eyeTracked;
    private XRHandSubsystem hands;
    private bool armed, eyeAllowed, eyeGranted, handAllowed, handDragging;
    enum PressSource { Joints, AimActivate, Pinch }
    enum Contact { Open, Between, Closed }
    PressSource pressSource;
    PressSource? lastReportedSource;
    bool systemAim, assistReady;
    int releasedFrame = -1;
    float missingSince = -1;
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
    static volatile bool permissionRefresh;
    static bool requested;
    public static event Action PermissionsUpdated;
#if UNITY_ANDROID && !UNITY_EDITOR
    internal static bool HandGranted => UnityEngine.Android.Permission.HasUserAuthorizedPermission(HandPermission);
    internal static bool EyeGranted => UnityEngine.Android.Permission.HasUserAuthorizedPermission(EyePermission);
#else
    internal static bool HandGranted => true;
    internal static bool EyeGranted => true;
#endif
    private Vector3 startPinch, lockedOrigin;
    private Quaternion lockedAim;
    private Pose filteredHand;
    private readonly PicoGazeAim gazeAim = new();
    private float lastEyeTime = float.NegativeInfinity;
    private float fistSuppressUntil = float.NegativeInfinity;
    // PICO OS 6.3 spatial runtime publishes its current input mode separately
    // from Android permissions and OpenXR eye pose validity. Read only.
    // Observed: 3 = gaze+pinch, 4 = controller, 5 = hand ray. Unknown modes
    // must not turn eye pointing on. Controllers retain their own selectors.
    private const int GazePinchMode = 3;
    private static int systemMode = -1;
    private static float nextModeRead;
    private static bool modeReadFailed;
    internal static int SystemMode => systemMode;
    static bool AllowGaze(int mode, bool hand, bool eye) => hand && eye && mode == GazePinchMode;

    private static void RefreshSystemMode()
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        if (Time.unscaledTime < nextModeRead) return;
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
        gazeAim.Hover(e.Hovered ? e.Hovered.GetComponent<UnityEngine.UI.Selectable>() : null);
    }

    // Leave the first projection and the system's space confirmation alone.
    // A denied request can be retried explicitly from the settings panel.
    private System.Collections.IEnumerator Start()
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        if (!left || requested || HandGranted || PlayerPrefs.GetInt(HandPromptKey, 0) == 1) yield break;
        while (!OVRManager.CanSubmitLayers || !OVRManager.hasInputFocus) yield return null;
        yield return null;
        if (isActiveAndEnabled && !requested) RequestHandPermission();
#else
        yield break;
#endif
    }

    internal static void RequestHandPermission()
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        if (HandGranted || !OVRManager.hasInputFocus || !OVRManager.CanSubmitLayers) return;
        requested = true;
        PlayerPrefs.SetInt(HandPromptKey, 1);
        var callbacks = new UnityEngine.Android.PermissionCallbacks();
        callbacks.PermissionGranted += PermissionChanged;
        callbacks.PermissionDenied += PermissionChanged;
        UnityEngine.Android.Permission.RequestUserPermission(HandPermission, callbacks);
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
        bool allow = AllowGaze(systemMode, handAllowed, eyeGranted);
        if (eyeAllowed == allow) return;
        eyeAllowed = allow;
        if (allow) { tracking.Enable(); rotation.Enable(); eyeTracked.Enable(); }
        else
        {
            tracking.Disable(); rotation.Disable(); eyeTracked.Disable();
            if (GazeTracked) ResetHand();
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
        Active = armed = GazeTracked = assistReady = false;
        TipGap = float.NaN;
        missingSince = -1;
        releasedFrame = -1;
        ShowHandBeam(false);
        lastEyeTime = float.NegativeInfinity;
        gazeAim.Reset();
        if (!Pressed) return;
        Pressed = false;
#if ABPLAYER_FIELD_DEBUG
        ABPlayer.FieldDebug.PicoFieldTrace.Current?.Pinch(this, "pinch_cancel");
#endif
        PicoControllerRay.CancelPointer(ray);
        WhenUnselected?.Invoke();
    }

    // Reject an already closed hand on acquisition. Hysteresis prevents multiple
    // clicks as the thumb and index fingertips move around the selection boundary.
    public static bool PinchState(float gap, bool pressed) => gap >= 0 && gap < (pressed ? .036f : .022f);

    // Space Pro hand-ray touch-up occurs at or below 0.70. Keep a separate
    // closing threshold so a partial release can't immediately re-grab.
    // Gaze still uses the XRI select thresholds.
    static Contact Strength(float value, bool handRay = false) =>
        value >= (handRay ? .9f : .8f) ? Contact.Closed :
        value <= (handRay ? .7f : .25f) ? Contact.Open : Contact.Between;
    static Contact Fingertips(float gap) => PinchState(gap, false) ? Contact.Closed :
        PinchState(gap, true) ? Contact.Between : Contact.Open;

    bool TryContact(float activate, float pinch, float gap, bool useGaze, out Contact contact)
    {
        TipGap = gap;
        bool hasAim = !useGaze && activate is >= 0 and <= 1;
        bool hasPinch = pinch is >= 0 and <= 1;
        // Only the measurement that started a press can release it.
        if (!Pressed)
        {
            if (hasPinch && pinch <= .7f) assistReady = true;
            pressSource = hasAim ? PressSource.AimActivate : hasPinch ? PressSource.Pinch : PressSource.Joints;
        }
        switch (pressSource)
        {
            case PressSource.AimActivate:
                contact = Strength(activate, handRay: true);
                if (!hasAim) return false;
                // A weak aim signal needs both a fresh pinch and closed fingertips.
                if (assistReady && activate >= .8f && pinch is >= .9f and <= 1 && PinchState(gap, false))
                    contact = Contact.Closed;
                return true;
            case PressSource.Pinch:
                contact = Strength(pinch, handRay: !useGaze);
                return hasPinch;
            default:
                contact = Fingertips(gap);
                return float.IsFinite(gap);
        }
    }

    bool AcceptSample(bool complete, float now)
    {
        // A tracked hand can briefly lose an OpenXR action. Freeze the ray, never synthesize an up.
        if (!complete && missingSince < 0) missingSince = now;
        if (missingSince >= 0 && (!Pressed || now - missingSince >= .06f))
        {
            ResetHand();
            return false;
        }
        if (complete) missingSince = -1;
        return complete;
    }

    private static bool AimValid(bool allowed, InputTrackingState state, Quaternion aim) =>
        allowed && (state & InputTrackingState.Rotation) != 0 && Quaternion.Dot(aim, aim) is > .5f and < 1.5f;

    private void SetPressed(bool down)
    {
        if (Pressed == down) return;
        Pressed = down;
        if (down) assistReady = false;
        else releasedFrame = Time.frameCount;
#if ABPLAYER_FIELD_DEBUG
        ABPlayer.FieldDebug.PicoFieldTrace.Current?.Pinch(this, down ? "pinch_down" : "pinch_up");
#endif
        if (down && !GazeTracked && lastReportedSource != pressSource)
        {
            lastReportedSource = pressSource;
            Debug.Log($"[PICO input] Hand ray {(left ? "left" : "right")} activation={pressSource}");
        }
        (down ? WhenSelected : WhenUnselected)?.Invoke();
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
                bool closed = handSource.GetFingerIsPinching(Oculus.Interaction.Input.HandFinger.Index);
                var head = rig.centerEyeAnchor;
                Quaternion simulated = ReplayGazeTarget is Vector3 target
                    ? Quaternion.LookRotation(target - head.position, head.up) : default;
                bool allowGaze = AllowGaze(ReplayMode, true, true);
                if (!allowGaze && GazeTracked) ResetHand();
                AimAndPinch(Strength(closed ? 1 : 0), pointer.position, head, allowGaze && ReplayGazeTarget.HasValue,
                    simulated, pointer);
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
        if (hands == null || !hands.running ||
            (OVRInput.GetControllerPositionTracked(side) && OVRInput.GetControllerOrientationTracked(side)))
        {
            ResetHand();
            return;
        }
        var hand = left ? hands.leftHand : hands.rightHand;
        if (!hand.isTracked || hand.handedness != (left ? Handedness.Left : Handedness.Right) ||
            !float.IsFinite(hand.rootPose.position.sqrMagnitude))
        {
            ResetHand();
            return;
        }
        var space = rig.trackingSpace;
        var eye = rig.centerEyeAnchor;
        Wrist = new Pose(space.TransformPoint(hand.rootPose.position), space.rotation * hand.rootPose.rotation);
        var gaze = eyeAllowed ? rotation.ReadValue<Quaternion>() : default;
        var state = eyeAllowed ? (InputTrackingState)tracking.ReadValue<int>() : InputTrackingState.None;
        bool valid = AimValid(eyeAllowed && eyeTracked.IsPressed(), state, gaze);
        var gestures = left ? hands.leftHandCommonGestures : hands.rightHandCommonGestures;
        if (!Pressed && !valid && GazeTracked && Time.unscaledTime - lastEyeTime < .09f) return;
        bool useGaze = Pressed ? GazeTracked : valid;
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
        Pose? pointerPose = useGaze ? null : HandPointer(hand, gestures, space);
        bool measured = TryContact(activate, pinchValue, gap, useGaze, out var contact);
        if (!AcceptSample(measured && (useGaze || pointerPose.HasValue), Time.unscaledTime)) return;
        bool fistSuppress = Time.unscaledTime < fistSuppressUntil;
        var vm = ABPlayer.PlayerApp.GetViewModel();
        if (!fistSuppress && !Pressed && vm?.CurrentView.Value?.IsFeedStream == true &&
            !vm.SettingsOverlayOpen.Value && ABPlayer.GlobalHandGestures.Enabled &&
            ReadFistPose(hand, space, out var fw, out var fi1, out var fm1, out var fr1,
                out var fiTip, out var fmTip, out var frTip))
        {
            var fs = ABPlayer.Interaction.InputDetector.EvaluateFistPose(eye, fw, fi1, fm1, fr1, fiTip, fmTip, frTip);
            if (fs.tracked && fs.inArmZone && fs.fistEnter) fistSuppress = true;
        }
        if (fistSuppress)
        {
            contact = Contact.Between;
            armed = false;
        }
        if (useGaze && gestures != null && gestures.TryGetPinchPose(out var pinch) &&
            (pinch.position - hand.rootPose.position).sqrMagnitude < .09f)
            midpoint = space.TransformPoint(pinch.position);
        AimAndPinch(contact, midpoint, eye, valid, space.rotation * gaze.normalized, pointerPose);
    }

    Pose? HandPointer(XRHand hand, XRCommonHandGestures gestures, Transform space)
    {
        if ((!Pressed || systemAim) && gestures != null && gestures.TryGetAimPose(out var aim) &&
            (aim.position - hand.rootPose.position).sqrMagnitude < .09f &&
            Quaternion.Dot(aim.rotation, aim.rotation) is > .5f and < 1.5f)
        {
            systemAim = true;
            return new Pose(space.TransformPoint(aim.position), space.rotation * aim.rotation.normalized);
        }
        if (Pressed && systemAim) return null;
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

    private void AimAndPinch(Contact contact, Vector3 midpoint, Transform eye, bool valid, Quaternion gaze, Pose? pointer)
    {
        if (valid) lastEyeTime = Time.unscaledTime;
        // The source that began a drag owns it through release.
        if (!Pressed && GazeTracked != valid)
        {
            gazeAim.Reset();
            GazeTracked = valid;
            ShowHandBeam(false);
            armed = false;
            Active = false;
        }
        if (GazeTracked)
        {
            var aim = Pressed ? lockedAim : gazeAim.Sample(eye.position, gaze, Time.unscaledDeltaTime);
            ApplyPinch(contact, midpoint, eye.position, aim);
            return;
        }
        if (pointer is not Pose handAim) { ResetHand(); return; }
        ApplyHand(contact, handAim, Time.unscaledDeltaTime);
    }

    private void ApplyHand(Contact contact, Pose handAim, float dt)
    {
        // Keep tracking while the visible pointer is locked for a click. Reusing
        // the locked transform here would enlarge the drag dead zone at high Hz.
        if (!Active) filteredHand = handAim;
        else
        {
            // Stabilize hover and clicks, but don't add a second smoothing
            // window on top of the runtime's moving hand ray during a drag.
            float response = Pressed && handDragging ? .008f : .022f;
            float blend = 1 - Mathf.Exp(-dt / response);
            filteredHand.position = Vector3.Lerp(filteredHand.position, handAim.position, blend);
            filteredHand.rotation = Quaternion.Slerp(filteredHand.rotation, handAim.rotation, blend);
        }
        ApplyPinch(contact, filteredHand.position, filteredHand.position, filteredHand.rotation);
#if ABPLAYER_FIELD_DEBUG
        if (ABPlayer.FieldDebug.PicoFieldTrace.Current != null)
            DebugFilterAngle = Quaternion.Angle(handAim.rotation, filteredHand.rotation);
#endif
    }

    private void ApplyPinch(Contact contact, Vector3 midpoint, Vector3 origin, Quaternion aim)
    {
        if (contact == Contact.Open) armed = true;
        bool down = armed && (contact == Contact.Closed || (Pressed && contact == Contact.Between));
        var other = rig ? (left ? rig.rightPinch : rig.leftPinch) : null;
        if (!Pressed && other && other.Active && (GazeTracked || other.GazeTracked))
        {
            // Keep a single gaze hover. Either hand can take its snapped target on pinch.
            if (other.Pressed || other.releasedFrame == Time.frameCount || !GazeTracked ||
                (other.GazeTracked && !down))
            {
                if (contact == Contact.Closed) armed = false;
                Active = false;
                ShowHandBeam(false);
                return;
            }
            if (other.GazeTracked) aim = other.transform.rotation;
            other.Active = false;
            other.ShowHandBeam(false);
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
            }
        }
        else if (GazeTracked && down)
        {
            // Maintain the ray across saccades. Move it with the pinch until release.
            transform.SetPositionAndRotation(lockedOrigin + (midpoint - startPinch), lockedAim);
        }
        else if (down)
        {
            handDragging |= (origin - lockedOrigin).sqrMagnitude > .000064f ||
                Vector3.Angle(lockedAim * Vector3.forward, aim * Vector3.forward) > .55f;
            if (handDragging) transform.SetPositionAndRotation(origin, aim);
        }
        SetPressed(down);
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
        Step(-1, 1, .01f, .16f);
        if (Active || Pressed) throw new InvalidOperationException("Missing aim did not cancel.");
        Step(-1, 0, .05f, .17f);
        Step(-1, 1, .01f, .18f);
        Step(0, 1, .01f, .19f);
        if (!Pressed || pressSource != PressSource.Pinch)
            throw new InvalidOperationException("Returning aim stole a held pinch.");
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
            Step(this, Contact.Closed);
            if (Active || Pressed) throw new InvalidOperationException("Suppressed pinch leaked on release.");
            Step(this, Contact.Open);
            Step(this, Contact.Closed);
            if (!Pressed || other.Active) throw new InvalidOperationException("Opposite hand did not rearm.");
            Step(this, Contact.Open);
            GazeTracked = other.GazeTracked = false;
            Step(other, Contact.Open);
            if (!Active || !other.Active) throw new InvalidOperationException("Hand-only pointing was restricted.");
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
        foreach (var side in new[] { Handedness.Left, Handedness.Right })
        {
            left = side == Handedness.Left;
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
                    if (InputDetector.TrackOpenHand(ref wave, transform, w, i, m, r, n / 72f)) backs++;
                }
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
                go.transform.position != Vector3.up + .1f * Vector3.right)
                throw new InvalidOperationException("PICO pinch drag failed");
            Step(.045f); Step(.01f);
            pinch.ResetHand();
            pinch.ResetHand();
            Step(.01f);
            if (downs != 2 || ups != 2 || pinch.Pressed) throw new InvalidOperationException("PICO pinch rearm failed");
            void Pressure(float p) => pinch.ApplyPinch(Strength(p), Vector3.zero, Vector3.up, Quaternion.identity);
            Pressure(.98f); Pressure(.2f); Pressure(.79f);
            if (pinch.Pressed || downs != 2) throw new InvalidOperationException("Early PICO press.");
            Pressure(.8f); Pressure(.26f);
            if (!pinch.Pressed || downs != 3) throw new InvalidOperationException("PICO pressure hold failed.");
            Pressure(.25f);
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
