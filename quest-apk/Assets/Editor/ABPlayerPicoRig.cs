#if ABPLAYER_PICO
using System;
using System.Linq;
using ABPlayer;
using ABPlayer.Interaction;
using Oculus.Interaction;
using Oculus.Interaction.Input.UnityXR;
using Oculus.Interaction.UnityXR;
using Unity.XR.CoreUtils;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

// The build step has already remapped source MonoScript GUIDs, preserving all
// downstream Interaction SDK references including pointable canvases and cursors.
public static class ABPlayerPicoRig
{
    public static void Configure(Scene scene)
    {
        var roots = scene.GetRootGameObjects();
        T[] All<T>() where T : Component => roots.SelectMany(go => go.GetComponentsInChildren<T>(true)).ToArray();
        var rig = All<OVRCameraRig>().Single();
        var nodes = rig.GetComponentsInChildren<Transform>(true);
        Transform Anchor(string name) => nodes.Single(t => t.name == name);
        rig.trackingSpace = Anchor("TrackingSpace");
        rig.centerEyeAnchor = Anchor("CenterEyeAnchor");
        rig.leftEyeAnchor = Anchor("LeftEyeAnchor");
        rig.rightEyeAnchor = Anchor("RightEyeAnchor");
        rig.leftHandAnchor = Anchor("LeftHandAnchor");
        rig.rightHandAnchor = Anchor("RightHandAnchor");
        var camera = rig.centerEyeAnchor.GetComponent<Camera>();
        camera.enabled = true;
        camera.tag = "MainCamera";
        camera.stereoTargetEye = StereoTargetEyeMask.Both;
        camera.clearFlags = CameraClearFlags.SolidColor;
        camera.backgroundColor = Color.clear;
        camera.allowHDR = false; // Underlays and passthrough require projection alpha.
        ConfigurePanoramaControls(camera, All<PanoModeController>().Single());
        EditorUtility.SetDirty(camera);
        foreach (var node in new[] { rig.leftEyeAnchor, rig.rightEyeAnchor })
        {
            if (node.TryGetComponent<Camera>(out var stereo)) stereo.enabled = false;
            node.tag = "Untagged";
        }
        foreach (var node in nodes)
            if (node.name is "OVRControllerVisual" or "LeftOVRHand" or "RightOVRHand")
                node.gameObject.SetActive(false);

        var origin = GetOrAdd<XROrigin>(rig.gameObject);
        // PXR_CompositionLayer.Start looks up this manager for its eye camera.
        // An implicit manager on a detached GameObject has no camera children.
        GetOrAdd<ByteDance.PICO.XR.PXR_Manager>(rig.gameObject);
        origin.Origin = rig.gameObject;
        origin.CameraFloorOffsetObject = rig.trackingSpace.gameObject;
        origin.Camera = camera;
        origin.RequestedTrackingOriginMode = XROrigin.TrackingOriginMode.Floor;
        var transformer = All<TransformTrackingToWorldTransformer>().Single();
        Assign(transformer, "TrackingSpace", rig.trackingSpace);
        var head = All<FromUnityXRHmdDataSource>().Single();
        Assign(head, "_origin", origin);
        Assign(head, "_trackingToWorldTransformer", transformer);
        var serializedHead = new SerializedObject(head);
        serializedHead.FindProperty("_updateMode").intValue = 1; // UnityUpdate
        serializedHead.ApplyModifiedPropertiesWithoutUndo();
        var hands = All<FromUnityXRHandDataSource>();
        var controllers = All<FromUnityXRControllerDataSource>();
        if (hands.Length != 2 || controllers.Length != 2)
            throw new InvalidOperationException($"PICO requires two hand and controller data sources. Got {hands.Length} and {controllers.Length}.");
        foreach (var source in hands) Assign(source, "_trackingToWorldTransformer", transformer);
        foreach (var source in controllers) Assign(source, "_trackingToWorldTransformer", transformer);
        var common = All<CommonData>().Single();
        rig.leftPinch = SetHandRay(rig, common.leftHandRayInteractor, true);
        rig.rightPinch = SetHandRay(rig, common.rightHandRayInteractor, false);
        ConfigureBeams(All<RayInteractorRayVisual>(), common, rig);
        if (!common.inputDetector || !common.leftController || !common.rightController ||
            !common.leftControllerRayInteractor || !common.rightControllerRayInteractor)
            throw new InvalidOperationException("The OpenXR controller rays are missing.");
        common.inputDetector.leftSelector = SetControllerRay(common.leftControllerRayInteractor);
        common.inputDetector.rightSelector = SetControllerRay(common.rightControllerRayInteractor);
        EditorUtility.SetDirty(common.inputDetector);
        EditorUtility.SetDirty(rig);
        EditorUtility.SetDirty(origin);
        foreach (var panel in All<SharedOVROverlayCanvas>())
            panel.textureResolution = new Vector2Int(4096, 3072);
        foreach (var cursor in All<CursorUnderlayRenderer>()) cursor.textureSize = 256;
        ValidateSources(hands);
        ValidateSources(controllers);
        ValidateRay(common.leftHandRayInteractor, rig.leftPinch);
        ValidateRay(common.rightHandRayInteractor, rig.rightPinch);
        ValidatePolicies();
        Debug.Log("[ABPlayerPicoRig] OpenXR camera, hand, gaze and controller sources configured.");
    }

    // Both eyes must see the original controls while the PICO quad is starting
    // or unavailable. Remap only the panorama subtrees in the staged project.
    // SharedOVROverlayCanvas restores these layers when submission fails.
    private static void ConfigurePanoramaControls(Camera camera, PanoModeController pano)
    {
        int overlay = LayerMask.NameToLayer("Overlay UI");
        int ui = LayerMask.NameToLayer("UI");
        if (overlay < 0 || ui < 0 || (camera.cullingMask & (1 << ui)) == 0)
            throw new InvalidOperationException("Missing visible UI layer for PICO panorama.");
        if (!pano.panoModeParentUI || !pano.loadingParentUI || !pano.playButton || !pano.backButton ||
            !pano.videoProgressSlider || !pano.playButtonImage)
            throw new InvalidOperationException("PICO panorama transport bindings missing.");
        var bar = pano.playButton.GetComponentInParent<PlayerOverlayCanvas>(true);
        var rect = bar ? bar.transform as RectTransform : null;
        if (!rect || !bar._overlayEnabled || bar.captureLayerOverride != 7 ||
            bar.maxTextureSize != rect.rect.width * 2 || rect.rect.height > 350f)
            throw new InvalidOperationException("PICO panorama bar requires a tightly cropped 2x capture on layer 7.");

        int moved = 0;
        foreach (var root in new[] { pano.panoModeParentUI, pano.loadingParentUI })
        {
            foreach (var node in root.GetComponentsInChildren<Transform>(true))
            {
                if (node.gameObject.layer != overlay) continue;
                node.gameObject.layer = ui;
                EditorUtility.SetDirty(node.gameObject);
                moved++;
            }
            foreach (var graphic in root.GetComponentsInChildren<UnityEngine.UI.Graphic>(true))
                if ((camera.cullingMask & (1 << graphic.gameObject.layer)) == 0)
                    throw new InvalidOperationException("PICO panorama graphic culled: " + graphic.name);
        }
        foreach (var control in new Transform[] { pano.backButton.transform, pano.playButton.transform,
                     pano.playButtonImage.transform, pano.videoProgressSlider.transform })
            if (!control.IsChildOf(pano.panoModeParentUI.transform) || (camera.cullingMask & (1 << control.gameObject.layer)) == 0)
                throw new InvalidOperationException("PICO panorama control missing from eye pass: " + control.name);
        Debug.Log($"[ABPlayerPicoRig] Panorama controls verified: remapped={moved} layer={ui} mask={camera.cullingMask}");
    }

    // The hand selector enables its beam only for hand pointing. Start hidden
    // so there is no beam from the eye before the first mode sample.
    private static void ConfigureBeams(RayInteractorRayVisual[] beams, CommonData common, OVRCameraRig rig)
    {
        var hidden = new System.Collections.Generic.HashSet<RayInteractor>();
        foreach (var beam in beams)
        {
            var fields = new SerializedObject(beam);
            var source = (RayInteractor)fields.FindProperty("_rayInteractor").objectReferenceValue;
            if (source != common.leftHandRayInteractor && source != common.rightHandRayInteractor) continue;
            hidden.Add(source);
            var renderer = (Renderer)fields.FindProperty("_renderer").objectReferenceValue;
            var selector = source == common.leftHandRayInteractor ? rig.leftPinch : rig.rightPinch;
            selector.handBeam = beam;
            selector.handBeamRenderer = renderer;
            EditorUtility.SetDirty(selector);
            beam.enabled = false;
            renderer.enabled = false;
            EditorUtility.SetDirty(beam);
            EditorUtility.SetDirty(renderer);
        }
        if (hidden.Count != 2) throw new InvalidOperationException("Expected both PICO gaze beams.");
    }

    private static void ValidateSources(Component[] sources)
    {
        var sides = sources.Select(source => new SerializedObject(source).FindProperty("_handedness").intValue);
        if (!sides.OrderBy(side => side).SequenceEqual(new[] { 0, 1 }))
            throw new InvalidOperationException($"Duplicate or missing handedness in {sources[0].GetType().Name}.");
    }

    private static void ValidateRay(RayInteractor ray, MonoBehaviour selector)
    {
        var fields = new SerializedObject(ray);
        var tracker = new SerializedObject(ray.GetComponent<ActiveStateTracker>());
        var origin = fields.FindProperty("_rayOrigin").objectReferenceValue as Transform;
        if (!ray.enabled || !ray.gameObject.activeInHierarchy || !origin ||
            fields.FindProperty("_activeState").objectReferenceValue != selector ||
            fields.FindProperty("_selector").objectReferenceValue != selector ||
            tracker.FindProperty("_activeState").objectReferenceValue != selector ||
            (selector is PicoGazePinch && (origin != selector.transform || fields.FindProperty("_maxIterationsPerFrame").intValue < 3)))
            throw new InvalidOperationException($"Invalid PICO input binding on {ray.name}.");
    }

    private static void ValidatePolicies()
    {
        OVRInput.CheckBindings(typeof(ByteDance.PICO.OpenXR.Interactions.PICO4ControllerProfile.PICO4TouchController));
        OVRInput.CheckBindings(typeof(ByteDance.PICO.OpenXR.Interactions.PICO4UltraControllerProfile.PICO4UltraController));
        InputDetector.CheckControllerRecovery();
        PicoGazePinch.CheckSelection();
        PicoScrollMotion.Check();
        // Verify gaze video single-tap menu toggle vs rapid double-tap play/pause.
        float lastTap = float.NegativeInfinity;
        bool preTapImmersive = false;
        if (UIController.ResolveGazeVideoClick(true, true, true, 1.0f, ref lastTap, ref preTapImmersive) != UIController.GazeVideoClickAction.ShowMenu)
            throw new InvalidOperationException("First gaze screen tap while immersive must show menu.");
        if (UIController.ResolveGazeVideoClick(false, true, true, 1.25f, ref lastTap, ref preTapImmersive) != UIController.GazeVideoClickAction.TogglePlayPauseRestoreImmersive)
            throw new InvalidOperationException("Rapid double gaze tap on screen must toggle play/pause and restore immersive.");
        if (UIController.ResolveGazeVideoClick(true, true, true, 1.45f, ref lastTap, ref preTapImmersive) != UIController.GazeVideoClickAction.ShowMenu)
            throw new InvalidOperationException("Third tap after double-tap must not chain into another double-tap.");
        if (UIController.ResolveGazeVideoClick(false, true, true, 2.2f, ref lastTap, ref preTapImmersive) != UIController.GazeVideoClickAction.HideMenu)
            throw new InvalidOperationException("Slow second gaze screen tap must hide menu without pausing.");
        if (UIController.ResolveGazeVideoClick(true, true, true, 2.4f, ref lastTap, ref preTapImmersive) != UIController.GazeVideoClickAction.TogglePlayPauseKeepChrome)
            throw new InvalidOperationException("Rapid double gaze tap from visible chrome must pause and keep chrome.");
        CheckRoomMask();
        Debug.Log("[ABPlayerPicoRig] Input checks passed: controller bindings/relock, gaze jitter/saccades/fallback, pinch/drag/rearm, scroll release and flick travel.");
        if (PicoGazePinch.PinchState(.028f, false) || !PicoGazePinch.PinchState(.028f, true) ||
            !PicoGazePinch.PinchState(.018f, false) || PicoGazePinch.PinchState(.040f, true))
            throw new InvalidOperationException("Pinch hysteresis failed.");
        if (ResolutionManager.HighestRate(new[] { 72f, 120f, float.NaN, 90f }) != 120f ||
            ResolutionManager.HighestRate(Array.Empty<float>()) != 0f ||
            ResolutionManager.EyeScaleLimit(new Vector2Int(2000, 2000), new Vector2Int(4000, 3000), 4096) != 1.5f ||
            ResolutionManager.EyeScaleLimit(new Vector2Int(2000, 2000), Vector2Int.zero, 4096) != 1f)
            throw new InvalidOperationException("Runtime display policy failed.");
        if (OVROverlay.UiPlacement(OVROverlay.OverlayType.Underlay) != OVROverlay.OverlayType.Overlay ||
            OVROverlay.UiPlacement(OVROverlay.OverlayType.Overlay) != OVROverlay.OverlayType.Overlay ||
            OVROverlay.UiPlacement(OVROverlay.OverlayType.None) != OVROverlay.OverlayType.None)
            throw new InvalidOperationException("PICO UI must be in front of the projection and video.");
        // Panel, subtitles, controls, picker/drawer, pairing, then cursors.
        int prior = int.MaxValue;
        foreach (int order in new[] { -2, -3, -4, -5, -6, -10, -11, -12, -13 })
        {
            int depth = OVROverlay.LayerDepth(order);
            if (depth <= 0 || depth >= prior)
                throw new InvalidOperationException($"PICO overlay {order} must be in front of depth {prior} and above projection.");
            prior = depth;
        }
    }

    private static void CheckRoomMask()
    {
        foreach (var path in new[] {"Shaders/PicoScreenLight","Shaders/PicoRoomComposite"})
        {
            var shader = Resources.Load<Shader>(path);
            if (!shader || ShaderUtil.ShaderHasError(shader))
                throw new InvalidOperationException("Missing or invalid PICO light shader " + path);
        }
        foreach (bool hasColour in new[] { false, true })
        {
            float last = -1f;
            for (int i = 0; i <= 100; ++i)
            {
                float level = i / 100f;
                float t = OVRPassthroughLayer.Split(Color.white*level,hasColour,out var grey);
                if (!(t>last && Mathf.Abs(t-level)<.00001f && grey==Color.white))
                    throw new InvalidOperationException("Non-monotonic PICO room illumination");
                last = t;
                for (int j=0; j<=100; j++)
                {
                    float v = j/100f, g = .6f*(1f-v);
                    float pass = v+(1f-v)*t;
                    float native = v/Mathf.Max(.00001f,pass);
                    float hole = (1f-g)*pass;
                    float room = (1f-g)*(1f-v)*t;
                    float mesh = (1f-g)*v/Mathf.Max(.0001f,1f-room);
                    if (Mathf.Abs(native*hole-(1f-g)*v)>.00002f || Mathf.Abs((1f-native)*hole-room)>.00002f ||
                        Mathf.Abs((1f-room)*mesh-native*hole)>.00002f)
                        throw new InvalidOperationException("PICO video/room alpha mismatch");
                }
            }
            foreach (Color hue in new[] { new Color(.64f,.25f,.12f), new Color(.51f,.68f,.15f),
                Color.blue, Color.red, Color.green, Color.white, Color.black })
            {
                float t = OVRPassthroughLayer.Split(hue,hasColour,out Color scale);
                float luminance = .2126f*hue.r+.7152f*hue.g+.0722f*hue.b;
                for (int c=0;c<3;c++)
                {
                    float expected = hasColour ? hue[c] : luminance;
                    if (Mathf.Abs(scale[c]*t-expected)>.0001f || scale[c] > 1.0001f || scale[c] < 0)
                        throw new InvalidOperationException("PICO mean colour lost or overexposed");
                }
            }
        }
    }

    private static PicoGazePinch SetHandRay(OVRCameraRig rig, RayInteractor ray, bool left)
    {
        string name = left ? "PICO Left Gaze Pinch" : "PICO Right Gaze Pinch";
        var node = rig.trackingSpace.Find(name);
        if (!node)
        {
            node = new GameObject(name).transform;
            node.SetParent(rig.trackingSpace, false);
        }
        var pinch = GetOrAdd<PicoGazePinch>(node.gameObject);
        pinch.rig = rig;
        pinch.ray = ray;
        pinch.left = left;
        BindRay(ray, pinch);
        // Disable only the visuals. Disabling the component unsubscribes it before a gaze handoff.
        var tracker = new SerializedObject(ray.GetComponent<ActiveStateTracker>());
        var dependents = tracker.FindProperty("_monoBehaviours");
        if (dependents.arraySize == 1 && dependents.GetArrayElementAtIndex(0).objectReferenceValue == ray)
        {
            dependents.ClearArray();
            tracker.ApplyModifiedPropertiesWithoutUndo();
        }
        else if (dependents.arraySize != 0)
            throw new InvalidOperationException("Unexpected PICO hand ray dependents: " + ray.name);
        Assign(ray, "_rayOrigin", node);
        var serializedRay = new SerializedObject(ray);
        // Allow Disabled -> Normal -> Hover -> Select in one frame so gaze handoff
        // and quick hand pinches never stall across multiple frames.
        serializedRay.FindProperty("_maxIterationsPerFrame").intValue = 3;
        serializedRay.ApplyModifiedPropertiesWithoutUndo();
        EditorUtility.SetDirty(pinch);
        return pinch;
    }

    private static PicoControllerRay SetControllerRay(RayInteractor ray)
    {
        var selector = GetOrAdd<PicoControllerRay>(ray.gameObject);
        BindRay(ray, selector);
        var pointer = ray.GetComponentInChildren<ControllerPointerPose>(true);
        var pose = new SerializedObject(pointer);
        // The OpenXR aim pose already includes the profile's controller-specific offset.
        pose.FindProperty("_offset").vector3Value = Vector3.zero;
        pose.ApplyModifiedPropertiesWithoutUndo();
        Assign(ray, "_rayOrigin", pointer.transform);
        ValidateRay(ray, selector);
        return selector;
    }

    private static void BindRay(RayInteractor ray, MonoBehaviour selector)
    {
        Assign(ray, "_activeState", selector);
        Assign(ray, "_selector", selector);
        Assign(ray.GetComponent<ActiveStateTracker>(), "_activeState", selector);
    }

    static T GetOrAdd<T>(GameObject go) where T : Component =>
        go.TryGetComponent<T>(out var result) ? result : go.AddComponent<T>();

    private static void Assign(Component target, string field, UnityEngine.Object value)
    {
        var serialized = new SerializedObject(target);
        serialized.FindProperty(field).objectReferenceValue = value;
        serialized.ApplyModifiedPropertiesWithoutUndo();
    }
}
#endif
