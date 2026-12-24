#if ABPLAYER_PICO && (UNITY_EDITOR || DEVELOPMENT_BUILD)
using System.Collections;
using System.Linq;
using ABPlayer.Interaction;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace ABPlayer
{
    public sealed partial class XrReplay
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void RegisterPicoInput()
        {
            RegisterExternalPreset("pico-input", (host, home, player) => host.PicoInput(home, false));
            RegisterExternalPreset("pico-hand-drag", (host, home, player) => host.PicoInput(home, false, true));
            RegisterExternalPreset("pico-controller", (host, home, player) => host.PicoInput(home, true));
            RegisterExternalPreset("pico-input-switch", (host, home, player) => host.PicoInputSwitch(home, player));
        }

        static void CheckPicoShortDrag(PicoGazePinch hand)
        {
            var viewport = new GameObject("PICO short drag", typeof(RectTransform), typeof(LoopVerticalScrollRect));
            try
            {
                var grid = viewport.GetComponent<LoopVerticalScrollRect>();
                grid.content = new GameObject("Content", typeof(RectTransform)).GetComponent<RectTransform>();
                grid.content.SetParent(grid.viewRect, false);
                grid.content.sizeDelta = new Vector2(100, 1000);
                var e = new PointerEventData(EventSystem.current) {
                    pointerId = hand.ray.Identifier, pressPosition = new Vector2(100, 100), position = new Vector2(100, 162)
                };
                grid.OnBeginDrag(e);
                grid.OnDrag(e);
                grid.OnEndDrag(e);
                if (Mathf.Abs(grid.content.anchoredPosition.y - 62) > .01f || grid.velocity != Vector2.zero)
                    throw new System.InvalidOperationException("PICO short drag lost its first movement or seeded a fling.");
            }
            finally { Destroy(viewport); }
        }

        // Feed directions into the production gaze filter and exercise the real
        // canvas, ray selectors and pinch lock, without eye hardware.
        IEnumerator CheckGazeTargets(RectTransform panel)
        {
            var hand = rig.rightPinch;
            var beams = Object.FindObjectsByType<Oculus.Interaction.RayInteractorRayVisual>(
                FindObjectsInactive.Include, FindObjectsSortMode.None);
            Require(beams.Length == 4 && hand.handBeam && hand.handBeamRenderer &&
                beams.Count(b => b.enabled && b != hand.handBeam && b != rig.leftPinch.handBeam) == 2,
                "unexpected hand/controller beam configuration");
            input.SetMode(true);
            yield return AimAway(false);
            float unit = Vector3.Distance(eye.position, panel.TransformPoint(panel.rect.center)) *
                Mathf.Tan(.72f * Mathf.Deg2Rad) / Mathf.Abs(panel.lossyScale.x);
            ReplayProbe MakeButton(string label, float side)
            {
                var obj = new GameObject(label, typeof(RectTransform), typeof(Image), typeof(Button));
                var rect = (RectTransform)obj.transform;
                rect.SetParent(panel, false);
                rect.sizeDelta = Vector2.one * (2 * unit);
                rect.anchoredPosition = Vector2.right * (side * unit);
                obj.GetComponent<Button>().targetGraphic = obj.GetComponent<Image>();
                return obj.AddComponent<ReplayProbe>();
            }
            var a = MakeButton("Gaze A", -1);
            var b = MakeButton("Gaze B", 1);
            Vector3 At(float x) => a.transform.position + panel.TransformVector(Vector3.right * (unit * x));
            float Error(Transform target) => Vector3.Angle(hand.transform.forward, target.position - eye.position);
            try
            {
                yield return Frames(4);
                hand.ReplayGazeTarget = At(.65f);
                yield return Until("gaze-snap", () => a.entered > 0 && Error(a.transform) < .08f);
                Require(!hand.handBeam.enabled && !hand.handBeamRenderer.enabled, "beam visible from eye");
                float maxError = 0;
                for (int i = 0; i < 24; ++i)
                {
                    hand.ReplayGazeTarget = At(i % 2 == 0 ? 1.18f : .56f);
                    yield return null;
                    maxError = Mathf.Max(maxError, Error(a.transform));
                }
                Record("gaze-edge", new { maxError, enteredA = a.entered, enteredB = b.entered, a.downs });
                Require(maxError < .1f && b.entered == 0 && a.downs == 0, "gaze jitter escaped the button");
                input.Trigger(true);
                yield return Until("gaze-pinch", () => a.downs == 1);
                hand.ReplayGazeTarget = b.transform.position;
                yield return Frames(6);
                Require(Error(a.transform) < .1f && b.entered == 0, "gaze moved a held pinch");
                input.Trigger(false);
                yield return Until("gaze-switch", () => a.clicks == 1 && b.entered > 0 && Error(b.transform) < .08f);
                Require(b.downs == 0 && b.clicks == 0, "gaze switch clicked the neighbour");
                Record("gaze-intent", new { maxError, a.clicks, neighbourClicks = b.clicks, samples = 24 });
                // The system switches to hand rays while a valid gaze still
                // points at B. The hand must independently reach A and then B.
                input.Target = a.transform.position;
                hand.ReplayMode = 5;
                yield return Until("hand-aim", () => hand.Active && !hand.GazeTracked && a.entered >= 2 &&
                    Vector3.Distance(hand.transform.position, input.Origin) < .01f && AimSettled());
                Require(hand.handBeam.enabled && hand.handBeamRenderer.enabled, "hand ray hidden");
                hand.ReplayGazeTarget = a.transform.position;
                input.Target = b.transform.position;
                yield return Until("hand-aim-neighbour", () => b.entered >= 2 && AimSettled());
                input.Trigger(true);
                yield return Until("hand-aim-down", () => b.downs == 1);
                hand.ReplayMode = 3;
                yield return Frames(4);
                Require(!hand.GazeTracked && hand.Pressed, "eye recovery stole a hand pinch");
                input.Trigger(false);
                yield return Until("hand-aim-release", () => b.clicks == 1 && hand.GazeTracked);
                Require(a.clicks == 1 && b.downs == 1, "hand-only click leaked to the gaze target");
                Require(!hand.handBeam.enabled && !hand.handBeamRenderer.enabled, "stale beam after gaze recovery");
                Record("hand-aim", new { handClicks = b.clicks, gazeClicks = a.clicks, systemSwitch = true });
                CheckPicoShortDrag(hand);
                using var second = new ReplayInput(CommonData.Instance, eye, true);
                var left = rig.leftPinch;
                left.ReplayGazeTarget = hand.ReplayGazeTarget = a.transform.position;
                second.SetMode(true);
                yield return Until("gaze-both", () => left.GazeTracked && !left.Active && hand.Active && Error(a.transform) < .08f);
                second.Trigger(true);
                yield return Until("gaze-left-down", () => a.downs == 2 && left.Pressed && !hand.Active);
                hand.ReplayGazeTarget = left.ReplayGazeTarget = b.transform.position;
                input.Trigger(true);
                yield return Frames(5);
                Require(!hand.Active && !hand.Pressed && left.Pressed && b.downs == 1, "other hand stole gaze");
                second.Trigger(false);
                yield return Until("gaze-left-up", () => a.clicks == 2);
                input.Trigger(false);
                yield return Frames(4);
                Require(b.clicks == 1 && b.downs == 1, "second pinch leaked after release");
            }
            finally
            {
                rig.leftPinch.ReplayGazeTarget = null;
                hand.ReplayGazeTarget = null;
                hand.ReplayMode = 3;
                input.SetMode(false);
                Destroy(a.gameObject);
                Destroy(b.gameObject);
            }
            yield return Frames(4);
        }

        // Inject ISDK source samples in the isolated scene. This tests the app's
        // interruption/rearm paths without requiring a visible emulator viewport.
        IEnumerator PicoInputSwitch(CatalogHomeView home, MyVulkanSurfacePlugin player)
        {
            var detector = CommonData.GetInputDetector();
            yield return Until("input-switch-focus", () => placement.AcceptsRecenter &&
                OVRManager.hasInputFocus && detector && !detector.IsSuspended);
            AcquireReplayInput();
            yield return CheckGazeTargets(home.MainRoot);
            var button = CatalogButton("AVM 片匣");
            var probe = button.gameObject.AddComponent<ReplayProbe>();
            // Drive the actual login pointer adapter with ISDK events, without
            // opening an external login page or touching the account store.
            var web = button.gameObject.AddComponent<SettingsPanelView.WebLoginPointerSurface>();
            int downs = 0, cancels = 0, ups = 0;
            web.Touch = (action, _) =>
            {
                if (action == SettingsPanelView.WebTouch.Down) downs++;
                if (action == SettingsPanelView.WebTouch.Cancel) cancels++;
                if (action == SettingsPanelView.WebTouch.Up) ups++;
            };
            var rect = (RectTransform)button.transform;
            bool Ready() => input.Connected && (input.UsingHand ? rig.rightPinch.Active && !rig.rightPinch.Pressed :
                detector.rightSelector.Active && !detector.rightSelector.Pressed);
            bool suspendedByTest = false;
            try
            {
                // Interrupt a live press three ways, once from each source.
                foreach (var reason in new[] { "loss", "switch", "suspend", "loss", "switch", "suspend" })
                {
                    string name = (input.UsingHand ? "hand-" : "controller-") + reason;
                    yield return Until(name + "-ready", Ready);
                    yield return AimAway(false);
                    int entered = probe.entered, presses = probe.downs + 1;
                    input.Target = rect.TransformPoint(rect.rect.center);
                    yield return Until(name + "-hover", () => probe.entered > entered && AimSettled());
                    input.Trigger(true);
                    yield return Until(name + "-selected", () => probe.downs == presses &&
                        input.Ray.State == Oculus.Interaction.InteractorState.Select);
                    if (reason == "loss") input.Tracked = false;
                    else if (reason == "suspend") detector.SetSuspended(suspendedByTest = true);
                    else
                    {
                        input.SetMode(!input.UsingHand);
                        input.Trigger(true); // incoming source is already held
                    }
                    yield return Until(name + "-cancel", () => probe.ups == presses &&
                        !rig.rightPinch.Pressed && !detector.rightSelector.Pressed);
                    if (suspendedByTest) detector.SetSuspended(suspendedByTest = false);
                    input.Tracked = true;
                    yield return Frames(6);
                    Require(input.Connected && !rig.rightPinch.Pressed && !detector.rightSelector.Pressed,
                        name + " accepted a held input after recovery");
                    input.Trigger(false);
                    yield return Until(name + "-rearmed", Ready);
                    yield return Frames(3);
                    Record(name, new { probe.downs, probe.ups, probe.clicks, input.UsingHand });
                    Require(probe.downs == presses && probe.ups == presses && probe.clicks == 0 && home.Source != "local",
                        name + " leaked a click or an extra press");
                    Require(downs == presses && cancels == presses && ups == 0, name + " emitted a WebView release");
                }
                input.SetMode(true);
                yield return Until("hand-switch-rearmed", Ready);
                yield return Click(button, "hand-after-cancel");
                Record("web-touch", new { downs, cancels, ups });
                Require(downs == 7 && cancels == 6 && ups == 1, "WebView did not rearm after cancellation");
            }
            finally
            {
                if (suspendedByTest && OVRManager.hasInputFocus) detector.SetSuspended(false);
                if (probe) Destroy(probe);
                if (web) Destroy(web);
            }
            yield return Until("input-switch-library", () => home.Source == "local" &&
                home.VisibleCards.Any(c => c.Media?.MovieId > 0));
            input.SetMode(false);
            yield return Until("controller-switch-rearmed", Ready);
            var media = home.VisibleCards.First(c => c.Media?.MovieId > 0).Media;
            var manager = PlayerApp.GetVideoPlayerManager();
            home.Play(media, true);
            yield return Until("input-switch-film", () => manager.CurrentFileId == 17 &&
                player.currentTrackedContentId == media.Key && FlatVisible(player) && player.IsPlaying.Value &&
                !player.resumeTransitionActive && player.CanSeek && player.currentTrackedDurationMs > 0, 30);
            manager.Pause();
            yield return Until("input-switch-paused", () => !player.IsPlaying.Value && FlatVisible(player));
            var transport = Find<VideoProgressController>();
            // The first decoded frame starts a toolbar morph. Its slider isn't
            // positioned or raycastable until that transition has finished.
            yield return Until("cancel-seek-toolbar", () => home.Presentation.State == CatalogPlaybackTransition.Phase.Playing &&
                transport.videoProgressSlider.isActiveAndEnabled && transport.videoProgressSlider.IsInteractable());
            yield return AimAway(false);
            var slider = (RectTransform)transport.videoProgressSlider.transform;
            Vector3 At(float x) => slider.TransformPoint(new Vector3(Mathf.Lerp(slider.rect.xMin, slider.rect.xMax, x), slider.rect.center.y));
            long before = player.EffectivePositionMs;
            yield return Until("cancel-seek-hover", () =>
            {
                input.Target = At(.35f);
                return transport.hoveringOnVideoProgressSlider && AimSettled();
            });
            input.Trigger(true);
            yield return Until("cancel-seek-down", () => transport.isDraggingSlider);
            float target = before < player.currentTrackedDurationMs / 2 ? .78f : .12f;
            input.Target = At(target);
            yield return Until("cancel-seek-drag", () => AimSettled() && Mathf.Abs(transport.videoProgressSlider.value - target) < .1f);
            input.Tracked = false;
            yield return Until("cancel-seek-loss", () => !transport.isDraggingSlider);
            long after = player.EffectivePositionMs;
            input.Tracked = true;
            yield return Frames(6);
            input.Trigger(false);
            yield return Until("cancel-seek-rearmed", Ready);
            Record("cancel-seek", new { before, after, target, current = player.EffectivePositionMs });
            Require(System.Math.Abs(after - before) < 350 && System.Math.Abs(player.EffectivePositionMs - before) < 350,
                "tracking loss committed an interrupted seek");
            yield return Seek(transport, player);
        }

        // XrReplay has checked the isolated catalog. Leave the real OpenXR sources connected.
        IEnumerator PicoInput(CatalogHomeView home, bool controller, bool handDrag = false)
        {
            int token = 0;
#if UNITY_ANDROID && !UNITY_EDITOR
            using (var unity = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
            using (var activity = unity.GetStatic<AndroidJavaObject>("currentActivity"))
            using (var intent = activity.Call<AndroidJavaObject>("getIntent"))
            {
                token = intent.Call<int>("getIntExtra", "abplayer_input_check", 0);
                intent.Call("removeExtra", "abplayer_input_check");
            }
#endif
            Require(token > 0 && input == null, "PICO input replay requires a cold launch nonce and native input");
            var common = CommonData.Instance;
            var detector = common.inputDetector;
            yield return Until("pico-input-focus", () => OVRManager.hasInputFocus && !detector.IsSuspended, 25);
            var target = new GameObject("PICO test button", typeof(RectTransform), typeof(Image), typeof(Button));
            void Mark(string message) => Debug.Log($"[ABPlayerInput] run={token} {message}");
            try
            {
                var rect = (RectTransform)target.transform;
                rect.SetParent(home.MainRoot, false);
                rect.anchorMin = rect.offsetMin = rect.offsetMax = Vector2.zero;
                rect.anchorMax = Vector2.one;
                target.GetComponent<Image>().color = new Color(0, .4f, .6f, .6f);
                var button = target.GetComponent<Button>();
                button.targetGraphic = target.GetComponent<Image>();
                var events = target.AddComponent<EventTrigger>();
                void Watch(EventTriggerType type, UnityEngine.Events.UnityAction<BaseEventData> action)
                {
                    var entry = new EventTrigger.Entry { eventID = type };
                    entry.callback.AddListener(action);
                    events.triggers.Add(entry);
                }
                int pointer = -1, handClicks = 0, controllerClicks = 0;
                bool up = false, dragged = false, controllerDrag = false, handDragged = false, gazeSweep = false;
                Vector2 travel = Vector2.zero;
                string source = null;
                Watch(EventTriggerType.PointerDown, data =>
                {
                    pointer = ((PointerEventData)data).pointerId;
                    source = pointer == common.leftHandRayInteractor.Identifier ? "hand-left" :
                        pointer == common.rightHandRayInteractor.Identifier ? "hand-right" :
                        pointer == common.leftControllerRayInteractor.Identifier ? "controller-left" :
                        pointer == common.rightControllerRayInteractor.Identifier ? "controller-right" : null;
                    up = dragged = false;
                    travel = Vector2.zero;
                    var pinch = pointer == common.leftHandRayInteractor.Identifier ? rig.leftPinch : rig.rightPinch;
                    Mark($"down source={source} pointing={pinch.AimSource} activation={pinch.Activation}");
                });
                Watch(EventTriggerType.PointerUp, data =>
                {
                    if (((PointerEventData)data).pointerId != pointer) return;
                    up = true;
                    Mark($"up source={source}");
                });
                Watch(EventTriggerType.Drag, data =>
                {
                    var e = (PointerEventData)data;
                    if (e.pointerId != pointer) return;
                    var delta = e.position - e.pressPosition;
                    if (delta.sqrMagnitude >= 16) dragged = true;
                    if (Mathf.Abs(delta.x) > Mathf.Abs(travel.x)) travel = delta;
                });
                Watch(EventTriggerType.EndDrag, data =>
                {
                    if (!dragged || ((PointerEventData)data).pointerId != pointer || source == null) return;
                    if (source.StartsWith("controller-")) controllerDrag = true;
                    else if (up && travel.x > 8 && travel.x > 2 * Mathf.Abs(travel.y)) handDragged = true;
                    Mark($"drag source={source} delta={travel.ToString("F1")}");
                });
                button.onClick.AddListener(() =>
                {
                    if (!up || source == null) return;
                    if (source.StartsWith("hand-")) handClicks++;
                    else controllerClicks++;
                    Mark($"click source={source}");
                });
                yield return Frames(5);
                Mark($"handPermission={rig.leftPinch.HandAllowed} eyePermission={rig.leftPinch.EyeAllowed} handSource={rig.leftPinch.HandSourceRunning} systemMode={PicoGazePinch.SystemMode}");
                Mark("ready");
                int previous = -1;
                Vector3? firstGaze = null;
                yield return Until("pico-native-input", () =>
                {
                    var hand = rig.leftPinch.Active ? rig.leftPinch : rig.rightPinch;
                    if (!gazeSweep && hand.Active && !hand.Pressed && hand.GazeTracked)
                    {
                        var direction = eye.InverseTransformDirection(hand.transform.forward);
                        firstGaze ??= direction;
                        if (Vector3.Angle(firstGaze.Value, direction) > .5f)
                        {
                            gazeSweep = true;
                            Mark("gaze-moved");
                        }
                    }
                    int state = (hand.Active ? 1 : 0) | (hand.GazeTracked ? 2 : 0) | (hand.Pressed ? 4 : 0) |
                        (detector.leftSelector.Active ? 8 : 0) | (detector.rightSelector.Active ? 16 : 0) |
                        (detector.leftSelector.Pressed || detector.rightSelector.Pressed ? 32 : 0);
                    if (state != previous)
                    {
                        previous = state;
                        Mark($"hand={hand.Active} aim={(hand.GazeTracked ? "gaze" : hand.Active ? "hand" : "none")} pinch={hand.Pressed} left={detector.leftSelector.Active} right={detector.rightSelector.Active} trigger={(state & 32) != 0}");
                    }
                    return controller ? controllerClicks > 0 && controllerDrag : handDrag ? handDragged : handClicks > 0;
                }, 90);
                Record("pico-native-input", new { controller, handClicks, handDragged, controllerClicks, controllerDrag,
                    horizontal = travel.x, vertical = travel.y, gazeSweep });
                Mark($"finished controller={controller} gazeSweep={gazeSweep}");
            }
            finally { Destroy(target); }
        }
    }
}
#endif
