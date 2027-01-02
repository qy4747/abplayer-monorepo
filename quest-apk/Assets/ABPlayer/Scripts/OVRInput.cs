#if ABPLAYER_PICO
using System;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.InputSystem.XR;
using UnityEngine.XR;
using Usages = UnityEngine.InputSystem.CommonUsages;

// Maps ABPlayer's existing controller chords to the active OpenXR interaction profile.
// Read the two hands separately: activeControl may change in the middle of a chord.
public static class OVRInput
{
    [Flags] public enum Controller { None = 0, LTouch = 1, RTouch = 2, Touch = 3, LHand = 4, RHand = 8, Hands = 12 }
    public enum Button { One, Two, Three, Four, PrimaryIndexTrigger, SecondaryIndexTrigger, PrimaryHandTrigger, SecondaryHandTrigger, Menu, PrimaryThumbstick, SecondaryThumbstick }
    public enum Axis1D { PrimaryIndexTrigger, PrimaryHandTrigger }
    public enum Axis2D { PrimaryThumbstick, SecondaryThumbstick }

    // A tracked hand may also be reported as an XRController. Select the actual
    // PICO controller profile before filtering by handedness and tracking state.
    private static XRControllerWithRumble Device(Controller side) =>
        InputSystem.GetDevice<XRControllerWithRumble>(side == Controller.LTouch ? Usages.LeftHand : Usages.RightHand);

    static bool Tracked(Controller side, InputTrackingState flags)
    {
        if (side != Controller.LTouch && side != Controller.RTouch) return false;
        var device = Device(side);
        return device != null && device.enabled && device.isTracked.isPressed &&
            ((InputTrackingState)device.trackingState.ReadValue() & flags) == flags;
    }

    public static bool GetControllerPositionTracked(Controller side) => Tracked(side, InputTrackingState.Position);
    public static bool GetControllerOrientationTracked(Controller side) => Tracked(side, InputTrackingState.Rotation);
    public static bool GetControllerPositionValid(Controller side) => GetControllerPositionTracked(side);
    public static bool GetControllerOrientationValid(Controller side) => GetControllerOrientationTracked(side);

    public static Controller GetConnectedControllers() =>
        (GetControllerPositionTracked(Controller.LTouch) ? Controller.LTouch : Controller.None) |
        (GetControllerPositionTracked(Controller.RTouch) ? Controller.RTouch : Controller.None);

    public static Controller GetActiveController()
    {
        var connected = GetConnectedControllers();
        if (connected == Controller.None) return Controller.Hands;
        if (connected != Controller.Touch) return connected;
        return Device(Controller.LTouch).lastUpdateTime > Device(Controller.RTouch).lastUpdateTime
            ? Controller.LTouch : Controller.RTouch;
    }

    public static Vector2 Get(Axis2D axis, Controller side = Controller.Touch)
    {
        if (side == Controller.Touch)
            side = axis == Axis2D.PrimaryThumbstick ? Controller.LTouch : Controller.RTouch;
        if (!Tracked(side, InputTrackingState.Position | InputTrackingState.Rotation)) return default;
        var detector = ABPlayer.Interaction.CommonData.GetInputDetector();
        return detector ? detector.FilteredStick(side == Controller.LTouch) : Vector2.zero;
    }

    internal static Vector2 ReadRawStick(Controller side)
    {
        var device = Device(side);
        if (device == null) return default;
        var stick = device.TryGetChildControl<Vector2Control>("thumbstick") ??
                    device.TryGetChildControl<Vector2Control>("primary2DAxis");
        var value = stick?.ReadValue() ?? default;
        return float.IsFinite(value.sqrMagnitude) ? value : Vector2.zero;
    }

    public static float Get(Axis1D axis, Controller side)
    {
        if (!GetControllerPositionTracked(side)) return 0f;
        float value = Device(side).TryGetChildControl<AxisControl>(axis == Axis1D.PrimaryHandTrigger ? "grip" : "trigger")?.ReadValue() ?? 0f;
        return float.IsFinite(value) ? Mathf.Clamp01(value) : 0f;
    }

    static Controller Side(Button button, Controller side)
    {
        if (side != Controller.Touch) return side;
        return button is Button.Three or Button.Four or Button.Menu or Button.PrimaryHandTrigger or Button.PrimaryIndexTrigger or Button.PrimaryThumbstick
            ? Controller.LTouch : Controller.RTouch;
    }

    static string Binding(Button button) => button switch
    {
        Button.One or Button.Three => "primaryButton",
        Button.Two or Button.Four => "secondaryButton",
        Button.Menu => "menu",
        Button.PrimaryThumbstick or Button.SecondaryThumbstick => "thumbstickClicked",
        Button.PrimaryHandTrigger or Button.SecondaryHandTrigger => "gripPressed",
        _ => "triggerPressed"
    };

    static ButtonControl Control(Button button, Controller side)
    {
        side = Side(button, side);
        if (!GetControllerPositionTracked(side) || (button == Button.Menu && side != Controller.LTouch)) return null;
        return Device(side).TryGetChildControl<ButtonControl>(Binding(button));
    }

#if UNITY_EDITOR
    public static void CheckBindings(Type controllerProfile)
    {
        void Check(Button button, Controller expected, string path)
        {
            if (Side(button, Controller.Touch) != expected || Binding(button) != path ||
                controllerProfile.GetProperty(path)?.PropertyType != typeof(ButtonControl))
                throw new InvalidOperationException($"PICO button mismatch: {button} / {path}");
        }
        Check(Button.One, Controller.RTouch, "primaryButton");
        Check(Button.Two, Controller.RTouch, "secondaryButton");
        Check(Button.Three, Controller.LTouch, "primaryButton");
        Check(Button.Four, Controller.LTouch, "secondaryButton");
        Check(Button.Menu, Controller.LTouch, "menu");
        Check(Button.PrimaryThumbstick, Controller.LTouch, "thumbstickClicked");
        Check(Button.SecondaryThumbstick, Controller.RTouch, "thumbstickClicked");
        Check(Button.PrimaryIndexTrigger, Controller.LTouch, "triggerPressed");
        Check(Button.SecondaryIndexTrigger, Controller.RTouch, "triggerPressed");
        Check(Button.PrimaryHandTrigger, Controller.LTouch, "gripPressed");
        Check(Button.SecondaryHandTrigger, Controller.RTouch, "gripPressed");
        if (controllerProfile.GetProperty("thumbstick")?.PropertyType != typeof(Vector2Control) ||
            controllerProfile.GetProperty("trigger")?.PropertyType != typeof(AxisControl) ||
            controllerProfile.GetProperty("grip")?.PropertyType != typeof(AxisControl))
            throw new InvalidOperationException("PICO controller axes missing");
    }
#endif

    public static bool Get(Button button, Controller side) => Control(button, side)?.isPressed == true;
    public static bool GetDown(Button button, Controller side) => Control(button, side)?.wasPressedThisFrame == true;

    public static void SetControllerVibration(float frequency, float amplitude, Controller side)
    {
        if (Device(side) is XRControllerWithRumble controller)
            controller.SendImpulse(Mathf.Clamp01(amplitude), amplitude > 0f ? .04f : 0f);
    }
}
#endif
