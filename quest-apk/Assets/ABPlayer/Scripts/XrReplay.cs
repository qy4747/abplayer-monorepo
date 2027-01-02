#if UNITY_EDITOR || DEVELOPMENT_BUILD
using System;
using System.Collections;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using ABPlayer.Interaction;
using Oculus.Interaction;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace ABPlayer
{
    // The request is private to this installation. ADB run-as writes it atomically.
    public sealed partial class XrReplay : MonoBehaviour
    {
        static string root;
        public static string FixtureOrigin { get; private set; }
        public static bool Running { get; private set; }
        public static bool Completed { get; private set; }
        public static bool Passed { get; private set; }
        public static string Failure { get; private set; }

        // Generic extension point so removable debug modules (e.g. Assets/Modules/*) can register
        // replay presets without creating any compile-time reference from Assets/ABPlayer/Scripts.
        internal delegate IEnumerator ExternalPresetHandler(XrReplay host, CatalogHomeView home, MyVulkanSurfacePlugin player);
        static readonly Dictionary<string, ExternalPresetHandler> externalPresets = new();
        internal static void RegisterExternalPreset(string name, ExternalPresetHandler handler)
        {
            if (!string.IsNullOrEmpty(name) && handler != null) externalPresets[name] = handler;
        }
        internal Transform Eye => eye;
        internal PlaceOnStart Placement => placement;
        internal ReplayInput ActiveInput => input;
        internal void AcquireReplayInput(bool useLeft = false, bool useHand = false)
        {
            if (input == null) input = new ReplayInput(Find<ABPlayer.Interaction.CommonData>(), eye, useLeft);
            input.SetMode(useHand);
        }
        internal void ReleaseReplayInput()
        {
            if (input == null) return;
            input.Dispose();
            input = null;
        }
        internal Button FindCatalogButton(string name) => CatalogButton(name);
        internal IEnumerator RunClick(Button button, string action) => Click(button, action);
        internal IEnumerator RunDragHandle(RayInteractable handle, Func<bool> selected, bool resize) => DragHandle(handle, selected, resize);
        internal IEnumerator RunSeek(VideoProgressController transport, MyVulkanSurfacePlugin player) => Seek(transport, player);
        internal IEnumerator RunUntil(string name, Func<bool> ready, float timeout = 8f) => Until(name, ready, timeout);
        internal IEnumerator RunCapture(string name) => CaptureStep(name);
        internal IEnumerator RunFrames(int n) => Frames(n);
        internal void Assert(bool ok, string message) => Require(ok, message);
        internal void LogStep(string name, object details) => Record(name, details);

        string run, preset, stage, output;
        readonly List<object> trace = new List<object>();
        ReplayInput input;
        OVRCameraRig rig;
        Transform eye;
        PlaceOnStart placement;
        Pose rigStart;
        Vector3 panelStartScale;
        Pose panelStart;
        RayInteractor disabledRay;
        bool wasRayEnabled;
        float nextPoll;
        bool captureHeadset;
        readonly Stack<IEnumerator> stack = new Stack<IEnumerator>();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Detect()
        {
            Running = Completed = Passed = false;
            FixtureOrigin = Failure = null;
#if UNITY_EDITOR
            root = Environment.GetEnvironmentVariable("ABPLAYER_XR_DIRECTORY");
            if (string.IsNullOrEmpty(root)) return;
            FixtureOrigin = Environment.GetEnvironmentVariable("ABPLAYER_PREVIEW_ORIGIN");
#elif UNITY_ANDROID
            using (var unity = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
            using (var activity = unity.GetStatic<AndroidJavaObject>("currentActivity"))
            using (var files = activity.Call<AndroidJavaObject>("getFilesDir"))
                root = Path.Combine(files.Call<string>("getAbsolutePath"), "abplayer-replay");
            string request = Path.Combine(root, "request");
            if (File.Exists(request))
            {
                FixtureOrigin = "http://127.0.0.1:18791";
                SharedOVROverlayCanvas.ProbeMsaa = File.ReadAllText(request).Trim().EndsWith(" wave3-2x", StringComparison.Ordinal) ? 2 : 4;
            }
#else
            root = null;
#endif
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Install()
        {
            if (string.IsNullOrEmpty(root)) return;
            Directory.CreateDirectory(root);
            var host = new GameObject("ABPlayer XR Replay") { hideFlags = HideFlags.DontSave };
            DontDestroyOnLoad(host);
            host.AddComponent<XrReplay>();
        }

        void Update()
        {
            try
            {
                if (!Running)
                {
                    if (Time.unscaledTime < nextPoll) return;
                    nextPoll = Time.unscaledTime + .25f;
                    Poll();
                    if (!Running) return;
                }
                input?.Tick();
                while (stack.Count != 0)
                {
                    var top = stack.Peek();
                    if (!top.MoveNext()) { stack.Pop(); continue; }
                    if (top.Current is IEnumerator nested) { stack.Push(nested); continue; }
                    return;
                }
                Finish(null);
            }
            catch (Exception ex) { if (Running) Finish(ex.Message); else Debug.LogException(ex); }
        }

        void Poll()
        {
            string file = Path.Combine(root, "request");
            if (!File.Exists(file)) return;
            string[] tokens = File.ReadAllText(file).Trim().Split(' ');
            if ((tokens.Length != 2 && (tokens.Length != 3 || tokens[2] != "headset")) || !Guid.TryParseExact(tokens[0], "N", out _) ||
                (Array.IndexOf(new[] {"stage3", "tour", "left", "hand", "ear-rest", "motion", "presentation", "relight", "relight-mesh", "relight-no-room", "formats", "keyboard", "avm", "avm-only", "faults", "blocked-ray", "panel-sweep", "player-contract"}, tokens[1]) < 0 &&
                 !externalPresets.ContainsKey(tokens[1])))
            {
                File.Delete(file);
                return;
            }
#if UNITY_ANDROID && !UNITY_EDITOR
            if (FixtureOrigin == null || Completed)
            {
                FixtureOrigin = "http://127.0.0.1:18791";
                Completed = false;
                UnityEngine.SceneManagement.SceneManager.LoadScene(UnityEngine.SceneManagement.SceneManager.GetActiveScene().buildIndex);
                return;
            }
#endif
            run = tokens[0]; preset = tokens[1];
            captureHeadset = tokens.Length == 3;
            File.Delete(file);
            output = Path.Combine(root, "runs", run);
            if (Directory.Exists(output)) return;
            Directory.CreateDirectory(output);
            trace.Clear();
            Completed = Passed = false;
            Failure = null;
            Running = true;
            stage = "scene";
            stack.Push(Tour());
        }

        static T Find<T>() where T : Component => Object.FindFirstObjectByType<T>(FindObjectsInactive.Include);

        IEnumerator Tour()
        {
            rig = Find<OVRCameraRig>();
            placement = Find<PlaceOnStart>();
            eye = rig.centerEyeAnchor;
            rigStart = new Pose(rig.transform.position, rig.transform.rotation);
            panelStart = new Pose(placement.panel.position, placement.panel.rotation);
            panelStartScale = placement.panel.localScale;
            var vm = Find<ViewModel>();
            var home = CatalogHomeView.Instance;
            var player = Find<MyVulkanSurfacePlugin>();
            var network = Find<NetworkManager>();
            Require(!string.IsNullOrEmpty(FixtureOrigin) && network.spatialOrigin == FixtureOrigin &&
                Uri.TryCreate(network.avmOrigin, UriKind.Absolute, out var avm) && avm.IsLoopback && network.avmOrigin != FixtureOrigin,
                "The isolated test catalog is not active");
            yield return Until("public-catalog", () => home && home.Grid.isActiveAndEnabled && home.State.Items.Count > 0);
            if (externalPresets.TryGetValue(preset, out var extHandler))
            {
                yield return extHandler(this, home, player);
                yield break;
            }
            if (preset == "player-contract")
            {
                yield return VerifyPlayerContract(player, network.spatialOrigin, (name,data) => Record(name,data));
                yield break;
            }
            if (preset == "panel-sweep" || preset == "avm-only")
            {
                input = new ReplayInput(Find<ABPlayer.Interaction.CommonData>(),eye,false);
                input.SetMode(false);
                yield return Click(CatalogButton("AVM 片匣"),"open-local");
                yield return Until("local-grid",()=>home.Source=="local" && home.VisibleCards.Any(c=>c.Media?.MovieId>0));
                Require(!player.HasFrame && string.IsNullOrEmpty(player.currentTrackedContentId),"cold start opened an AVM ticket");
                if (preset=="panel-sweep") yield return PanelSweep(home);
                yield break;
            }
            Require(vm.CurrentView.Value.IsPanelView && !player.HasFrame,"unexpected cold-start route");
            yield return CaptureStep("cold-start");
            yield return Until("headset-ready-to-recenter", () => placement.AcceptsRecenter);
            stage = "tracking-rig-motion";
            var original = new Pose(placement.panel.position, placement.panel.rotation);
            rig.transform.RotateAround(eye.position, Vector3.up, 22f);
            rig.transform.position += rig.transform.right * .19f;
            yield return Frames(3);
            Require(placement.panel.parent == null &&
                Vector3.Distance(original.position, placement.panel.position) < .001f &&
                Quaternion.Angle(original.rotation, placement.panel.rotation) < .05f, "panel drifted in world space");
            stage = "recenter";
            var expected = ABPlayer.Interaction.ScreenSpatialLimits.ComputePlacementPosition(eye);
            placement.RecenterPoseEventHandler();
            yield return Frames(3);
            Require(Vector3.Distance(expected, placement.panel.position) < .025f, "recenter position");
            yield return CaptureStep("recentered");
            input = new ReplayInput(Find<ABPlayer.Interaction.CommonData>(), eye, preset == "left");
            input.SetMode(preset is "hand" or "ear-rest");
            if (preset == "motion" || preset == "tour")
            {
                yield return Handles();
                if (preset == "motion") yield break;
            }
            if (preset == "blocked-ray")
            {
                disabledRay = input.Ray;
                wasRayEnabled = disabledRay.enabled;
                disabledRay.enabled = false;
            }
            if (preset=="blocked-ray") { yield return Click(CatalogButton("AVM 片匣"),"open-discovery"); yield break; }
            if (preset=="keyboard") { yield return QuestSearchEntry(home); yield break; }
            if (preset=="stage3") { yield return Stage3(home,player); yield break; }
            if (preset=="avm")
            {
                yield return LocalCatalog(home);
                string id=home.VisibleCards.First(c=>c.Media.MovieId>0).Media.Key;
                yield return Click(home.Drawer.Front.GetComponentsInChildren<Button>().First(b=>b.name=="立即播放 2D"),"play-avm-mono");
                bool prematureFrame = false;
                yield return Until("avm-mono-playing", () =>
                {
                    if (player.currentTrackedContentId != id) return false;
                    prematureFrame |= player.FlatOverlayVisible && player.LastResumeOutcome != "rendered";
                    return player.FlatOverlayVisible && player.HasFrame && player.IsPlaying.Value && player.PositionMs > 1600 &&
                        Mathf.Abs(player.AspectRatio.Value - 16f/9f) < .025f;
                }, 32);
                Require(!prematureFrame && player.LastResumeOutcome == "rendered", "AVM exposed a frame before the ticket bookmark");
                Record("avm-first-visible-after-resume", new { prematureFrame, positionMs=player.PositionMs, outcome=player.LastResumeOutcome });
                yield return PlaybackHandles(false);
                var glow = Relighted.GetGlowingMesh();
                var pose = new Pose(rig.transform.position, rig.transform.rotation);
                var before = new Pose(glow.position, glow.rotation);
                var inEye = eye.InverseTransformPoint(glow.position);
                rig.transform.RotateAround(eye.position, Vector3.up, 15);
                yield return Frames(4);
                var after = new Pose(glow.position, glow.rotation);
                float worldDrift = Vector3.Distance(before.position, after.position);
                float rotationDrift = Quaternion.Angle(before.rotation, after.rotation);
                float eyeShift = Vector3.Distance(inEye, eye.InverseTransformPoint(glow.position));
                rig.transform.SetPositionAndRotation(pose.position, pose.rotation);
                var passthrough = Relighted.GetOVRPassthroughLayer();
                Record("avm-world-glow", new { worldDrift, rotationDrift, eyeShift, room=passthrough.colorScale.ToString("F3"),
                    flatVideo=player.FlatOverlay.colorScale.ToString("F3"), flatOffset=player.FlatOverlay.colorOffset.ToString("F3") });
                Require(worldDrift < .003f && rotationDrift < .2f && eyeShift > .1f,
                    "video surround did not stay world-locked during the rig turn");
                yield return CaptureStep("avm-flat-mono");
                yield break;
            }
            if (preset=="presentation") yield return CatalogPresentation(home);
            var fixtureCard=home.VisibleCards.First(c=>c.Media.Uri.EndsWith("/ready"));
            Button card=fixtureCard.OpenButton;
            string selectedId=fixtureCard.Media.Key;
            input.Target = input.Origin - eye.forward;
            var idle = card.gameObject.AddComponent<ReplayProbe>();
            yield return Until("off-target", () => !input.Ray.CollisionInfo.HasValue);
            input.Trigger(true); yield return Frames(4);
            input.Trigger(false); yield return Frames(4);
            Require(idle.clicks == 0, "off-target press clicked a card");
            yield return CaptureStep("discovery-miss");
            if (preset == "ear-rest")
            {
#if UNITY_EDITOR
                HandEarRest.Check();
#endif
                using var other = new ReplayInput(CommonData.Instance, eye, true);
                other.Target = other.Origin - eye.forward;
                other.SetMode(true);
                var rect = (RectTransform)card.transform;
                input.Target = rect.TransformPoint(rect.rect.center);
                yield return Until("ear-hover", () => idle.entered > 0 && input.Ray.CollisionInfo.HasValue && AimSettled());
                input.Trigger(true);
                yield return Until("ear-press", () => idle.downs == 1 && input.Ray.State == InteractorState.Select);
                input.HandOffset = new Vector3(-.08f, .15f, -.30f);
                yield return Frames(4);
                var beam = input.Ray.GetComponentInChildren<RayInteractorRayVisual>(true);
                var cursor = input.Ray.GetComponentInChildren<MyHandRayInteractorCursorVisual>(true);
                Require(beam && !beam.isActiveAndEnabled && cursor && !cursor._renderer.enabled && other.Ray.isActiveAndEnabled &&
                    input.Ray.State == InteractorState.Disabled && idle.clicks == 0, "ear pose did not cancel only the resting hand");
                other.HandOffset = new Vector3(.08f, .15f, -.30f);
                other.Tick();
                yield return Frames(4);
                Require(!input.Ray.isActiveAndEnabled && !other.Ray.isActiveAndEnabled, "both ear rays must be hidden");
                input.Tracked = false;
                yield return Frames(4);
                input.HandOffset = Vector3.zero;
                input.Tracked = true;
                other.HandOffset = Vector3.zero;
                other.Tick();
                yield return Until("ear-left-recover", () => other.Ray.isActiveAndEnabled);
                Require(!input.Ray.isActiveAndEnabled && idle.clicks == 0, "held pinch rearmed after tracking loss");
                input.Trigger(false);
                yield return Until("ear-recover", () => input.Ray.isActiveAndEnabled && beam.isActiveAndEnabled && cursor._renderer.enabled);
                Require(idle.clicks == 0 && idle.downs == 1, "ear recovery selected the card");
                Record("ear-rest", new { idle.downs, idle.ups, idle.clicks });
                Destroy(idle);
                yield return Click(card, "play-card");
                yield break;
            }
            Destroy(idle);
            int sessions = 0;
            void OnPlay(string id, string session) { sessions++; }
            player.PlaybackRequested += OnPlay;
            try
            {
                yield return Click(card, "play-card");
                yield return Until("video-first-frame", () => sessions == 1 && player.HasFrame && player.VideoTexture &&
                    player.currentTrackedContentId == selectedId && !string.IsNullOrEmpty(player.currentTrackedPlaySessionId), 32);
                if (Application.platform == RuntimePlatform.Android)
                    yield return Until("native-surface-with-frame", () => player.FlatOverlayVisible && player.PositionMs > 0 &&
                        player.HighestResolutionP.Value == 1080, 12);
                else Require(player.VideoTexture.width == 3840 && player.VideoTexture.height == 1080, "decoded source dimensions");
                Require(vm.CurrentView.Value.IsFeedStream, "selected card did not open player");
                if (preset == "faults")
                {
                    yield return AimAway();
                    string dragSession = player.currentTrackedPlaySessionId;
                    input.Trigger(true);
                    yield return Frames(4);
                    input.HandOffset -= Vector3.right * .105f;
                    yield return Frames(4);
                    input.Tracked = false;
                    yield return Frames(4);
                    input.Tracked = true;
                    yield return Frames(4);
                    input.Trigger(false);
                    input.HandOffset = Vector3.zero;
                    Require(player.currentTrackedPlaySessionId == dragSession, "drag or tracking loss changed content");
                    Require(sessions == 1, "tracking loss committed a swipe");
                    string oldSession = player.currentTrackedPlaySessionId;
                    yield return ChangeFault(network.spatialOrigin, "break-stream");
                    yield return Until("native-terminal-error", () => player.PlaybackError != null && !player.HasFrame, 45);
                    yield return ChangeFault(network.spatialOrigin, "restore-stream");
                    yield return Click(Find<VideoProgressController>().playButton, "retry-failed-stream");
                    yield return Until("retry-new-decoder", () => player.PlaybackError == null && player.HasFrame &&
                        player.IsPlaying.Value && player.currentTrackedPlaySessionId != oldSession, 30);
                    Record("after-first-frame-recovery", new { sessions, newSession = player.currentTrackedPlaySessionId != oldSession });
                    yield break;
                }
                yield return Until("video-fully-visible", () => Find<VideoUIManager>().VideoAlpha >= .99f);
                yield return CaptureStep("video-first-frame");
                if (preset == "presentation") yield return Presentation(player);
                if (preset is "relight" or "relight-mesh" or "relight-no-room")
                {
                    var brightness = Find<BrightnessController>();
                    yield return Click(brightness.brightnessButton, "brightness-open");
                    yield return CheckRoomRelight(brightness);
                    yield return Click(brightness.backButton, "brightness-back");
                    yield return Until("brightness-panel-closed", () => !brightness.brightnessMode &&
                        Mathf.Abs(brightness.topBarBackGround.sizeDelta.x - brightness.GetExpandedTopBarWidth()) < 1f);
                }
                if (preset == "formats") yield return Formats(player);
                if (preset == "tour")
                {
                    var transport = Find<VideoProgressController>();
                    yield return Click(transport.playButton, "pause");
                    yield return Until("paused", () => !player.IsPlaying.Value);
                    yield return Seek(transport, player);
                    yield return Click(transport.playButton, "resume");
                    yield return Until("playing-after-seek", () => player.IsPlaying.Value);
                }
                yield return Click(Find<TopBarPanelView>().TopBarBackButton, "back");
                yield return Until("returned-to-grid", () => vm.CurrentView.Value.ViewType == ViewModel.PlayerViewType.Search);
                Require(sessions == (preset == "presentation" ? 2 : preset == "formats" ? 5 : 1), "unexpected playback request count: " + sessions);
                yield return CaptureStep("returned-to-grid");
            }
            finally { player.PlaybackRequested -= OnPlay; }
        }

        IEnumerator ChangeFault(string origin, string action)
        {
            using var request = UnityEngine.Networking.UnityWebRequest.PostWwwForm(origin + "/__verification/" + action, "");
            var pending = request.SendWebRequest();
            yield return Until(action, () => pending.isDone);
            Require(request.result == UnityEngine.Networking.UnityWebRequest.Result.Success, action);
        }

        public static IEnumerator VerifyPlayerContract(MyVulkanSurfacePlugin player, string origin, Action<string,object> record)
        {
            bool android = Application.platform == RuntimePlatform.Android;
            string movie = origin + "/contract/a.mp4", live = origin + "/contract/live/index.m3u8";
            var headers = new Dictionary<string,string> { ["X-Access-Token"] = "abplayer-loopback-fixture" };
            const string content = "player-contract";
            IEnumerator WaitFor(string stageName, Func<bool> condition, int seconds = 16)
            {
                double until = Time.realtimeSinceStartupAsDouble + seconds;
                while (!condition()) {
                    if (Time.realtimeSinceStartupAsDouble > until || player.PlaybackError != null || player.SecondaryError != null)
                        throw new InvalidOperationException(stageName + " | " + player.PlaybackError + " " + player.SecondaryError +
                            " position=" + player.PositionMs + " layout=" + player.StereoLayout + " " + player.SecondaryClockSample);
                    yield return null;
                }
            }
            string Tag(string track,string session,string value) => string.Join(((char)31).ToString(),track,content,session,value);
            bool Visible() => player.HasFrame && player.VideoTexture && (!android || player.FlatOverlayVisible && player.NativeBuffersThisSelection > 0);
            AndroidJavaObject probe = android ? new AndroidJavaObject("com.abplayer.xr.OutputProbe", player.PlayerAPI) : null;
            IntPtr surface = IntPtr.Zero;
            try {
                player.StopSession();
                player.SetVr180FlatPreviewEnabled(false);
                player.SetStereoLayout(0);
                if (android) {
                    yield return WaitFor("initial flat window", () => player.FlatOverlay && player.FlatOverlay.externalSurfaceObject != IntPtr.Zero);
                    surface = player.FlatOverlay.externalSurfaceObject;
                }
                string session = "", oldTrack = "";
                for (int n=0; n<=5; n++) {
                    string previous = session;
                    session = Guid.NewGuid().ToString("N");
                    player.PlaySingleItem(movie, content, session, headers);
                    player.SetSeekAvailable(true);
                    if (n > 0) {
                        player.OnTrackedPlaybackError(Tag(oldTrack,previous,"late"));
                        player.OnTrackedPlaybackError("untagged");
                    }
                    yield return WaitFor("restart " + n, () => Visible() && player.PositionMs >= 150 && player.IsPlaying.Value);
                    Require(!android || surface == player.FlatOverlay.externalSurfaceObject, "flat window was recreated");
                    oldTrack = player.CurrentTrackId;
                    if (n == 5) break;
                    player.StopSession();
                    Require(!player.HasFrame && !player.VideoTexture && !player.IsPlaying.Value && player.PositionMs == 0 &&
                        string.IsNullOrEmpty(player.currentTrackedPlaySessionId) && string.IsNullOrEmpty(player.currentTrackedContentId) &&
                        (!android || probe.Call<int>("decoderCount") == 0), "stopped session retained a decoder or playback state");
                }
                record("five-stops-and-restarts",new { cycles=5, surfaceReused=android, firstFrames=6 });
                long start = player.PositionMs;
                Require(player.PrepareSecondaryTrack(live,content,session,start,1,headers), "prepare HLS secondary");
                yield return WaitFor("decoded secondary while primary advances", () => player.SecondaryReady && player.PositionMs >= start+150 && Visible());
                Require(player.CurrentTrackId==oldTrack && player.StereoLayout==0 && player.IsPlaying.Value, "preparation replaced primary");
                using (var publish = UnityEngine.Networking.UnityWebRequest.PostWwwForm(origin+"/__verification/advance-switch","")) {
                    var op=publish.SendWebRequest();
                    yield return WaitFor("publish HLS EVENT", () => op.isDone);
                    Require(publish.result==UnityEngine.Networking.UnityWebRequest.Result.Success,"HLS publish failed");
                }
                probe?.Call("start");
                for (int i=0;i<2;i++) {
                    if (i==1) {
                        Require(player.PrepareSecondaryTrack(movie,content,session,player.PositionMs,0,headers),"prepare reverse switch");
                        yield return WaitFor("2D secondary first frame", () => player.SecondaryReady);
                    }
                    string expected = player.SecondaryTrackId;
                    oldTrack = player.CurrentTrackId;
                    long before = player.PositionMs;
                    Require(player.CommitTrackSwitch(.25f),"commit rejected");
                    bool lostFrame = false;
                    yield return WaitFor("atomic track swap", () => {
                        lostFrame |= !Visible();
                        return player.CurrentTrackId==expected && player.StereoLayout==(i==0?1:0);
                    });
                    player.OnTrackedPlaybackError(Tag(oldTrack,session,"late"));
                    player.UpdateVideoTime(Tag(oldTrack,session,"0/1"));
                    Require(!lostFrame && player.PositionMs >= before-250 && player.currentTrackedPlaySessionId==session &&
                        player.PlaybackError==null && player.currentTrackedDurationMs>1, "stale track or lost frame at commit");
                    yield return WaitFor("new track clock and later HLS segment", () => Visible() && player.IsPlaying.Value &&
                        player.PositionMs >= Math.Max(before+350,i==0?2400:0));
                }
                if (android) {
                    probe.Call("stop");
                    int[] samples = probe.Call<int[]>("samples");
                    Require(samples[0]>=8 && samples[1]==0 && samples[2]==2 && samples[3]==0, "GL/color or audio continuity: "+string.Join(",",samples));
                    record("surface-samples",new { frames=samples[0], incorrect=samples[1], commitFrames=samples[2], silentOutputs=samples[3] });
                }
                record("dual-track-switch",new { switches=2, session, rejectedRetiredTrack=true });
                player.SeekToPosition(.72f);
                yield return WaitFor("range seek on promoted MP4", () => Visible() && player.PositionMs >= player.currentTrackedDurationMs*.67);
                var pano = Find<PanoModeController>();
                for (int i=0;i<3;i++) {
                    pano.EnterPanoMode();
                    if (i==1) yield return WaitFor("pano displayed", () => player.PanoSurfaceVisible);
                    else yield return null;
                    pano.ExitPanoMode();
                    if (i!=0) yield return WaitFor("pano returned to flat", () => !player.IsPanoMode.Value && Visible());
                }
                record("rapid-pano-roundtrips",new { count=3 });
                player.PlaySingleItem(origin+"/contract/range.mp4",content,Guid.NewGuid().ToString("N"),headers);
                yield return WaitFor("authenticated tail-indexed MP4", () => Visible() && player.currentTrackedDurationMs>0);
                player.SeekToPosition(.75f);
                yield return WaitFor("tail-indexed MP4 seek", () => Visible() && player.PositionMs>player.currentTrackedDurationMs*.7);
            }
            finally { probe?.Call("stop"); probe?.Dispose(); player.StopSession(); }
        }

        IEnumerator Handles()
        {
            var mover = Find<PositionController>();
            var corners = Object.FindObjectsByType<SizeController>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            var corner = Array.Find(corners, c => c.horizontalSide == SizeController.HorizontalSide.Right);
            Require(corner, "right resize handle is missing");
            yield return DragHandle(mover.positionControllerInteractable.GetComponent<RayInteractable>(),
                () => mover.isAdjustingPosition, false);
            placement.RecenterPoseEventHandler();
            yield return Frames(3);
            yield return DragHandle(corner.sizeControllerInteractable.GetComponent<RayInteractable>(),
                () => corner.isAdjustingSize, true);
            placement.RecenterPoseEventHandler();
            yield return Frames(3);
        }

        IEnumerator DragHandle(RayInteractable handle, Func<bool> selected, bool resize)
        {
            string name = resize ? "resize" : "move-panel";
            var box = handle.GetComponentInChildren<BoxCollider>(true);
            input.Target = box.transform.TransformPoint(box.center);
            yield return Until(name + "-hover", () => input.Ray.Interactable == handle && AimSettled());
            var start = resize ? placement.panel.localScale : placement.panel.position;
            input.Trigger(true);
            yield return Until(name + "-select", selected);
            Vector3 displacement = resize ? (placement.panel.right - placement.panel.up).normalized * .24f
                                         : eye.right * .25f - eye.up * .12f;
            input.HandOffset += eye.InverseTransformVector(displacement);
            input.Target += displacement;
            yield return Until(name + "-delta", () =>
                Vector3.Distance(start, resize ? placement.panel.localScale : placement.panel.position) > .015f);
            yield return CaptureStep(name + "-drag");
            input.Trigger(false);
            yield return Until(name + "-release", () => !selected());
            input.HandOffset = Vector3.zero;
        }

        IEnumerator Seek(VideoProgressController transport, MyVulkanSurfacePlugin player)
        {
            var rect = (RectTransform)transport.videoProgressSlider.transform;
            Vector3 At(float x) => rect.TransformPoint(new Vector3(Mathf.Lerp(rect.rect.xMin, rect.rect.xMax, x), rect.rect.center.y));
            input.Target = At(.35f);
            yield return Until("seek-hover", () => transport.hoveringOnVideoProgressSlider && AimSettled());
            input.Trigger(true);
            yield return Until("seek-down", () => transport.isDraggingSlider);
            input.Target = At(.58f);
            yield return Until("seek-drag", () => transport.videoProgressSlider.value > .49f && AimSettled());
            input.Trigger(false);
            yield return Until("seek-position", () => !transport.isDraggingSlider && player.currentTrackedDurationMs > 0 &&
                Mathf.Abs((float)player.PositionMs / player.currentTrackedDurationMs - .58f) < .11f);
            yield return CaptureStep("seek");
        }

        bool AimSettled() => Vector3.Angle(input.Ray.Forward, input.Target - input.AimOrigin) < .15f;

        IEnumerator Click(Button button, string action, Func<IEnumerator> whilePressed = null)
        {
            yield return Until(action + "-available", () => button && button.isActiveAndEnabled && button.IsInteractable());
            // A layout change can place the next control underneath a stationary pointer.
            // Start each measured click outside so the probe can also verify hover entry.
            yield return AimAway(false);
            var probe = button.gameObject.AddComponent<ReplayProbe>();
            int calls = 0;
            void OnClick() => calls++;
            button.onClick.AddListener(OnClick);
            try
            {
                var rect = (RectTransform)button.transform;
                void AimAtButton() { if (rect) input.Target = rect.TransformPoint(rect.rect.center); }
                AimAtButton();
                yield return Until(action + "-hover", () =>
                {
                    AimAtButton();
                    return input.Connected && input.Ray.CollisionInfo.HasValue && probe.entered > 0 && AimSettled();
                });
                var cursor = input.Ray.GetComponentInChildren<MyRayInteractorCursorVisual>(true);
                var handCursor = input.Ray.GetComponentInChildren<MyHandRayInteractorCursorVisual>(true);
                Require((cursor && cursor._renderer.enabled) || (handCursor && handCursor._renderer.enabled), "cursor not visible on hover");
                yield return CaptureStep(action + "-hover");
                AimAtButton();
                input.Trigger(true);
                yield return Until(action + "-down", () =>
                {
                    AimAtButton();
                    return probe.downs == 1 && input.Ray.State == InteractorState.Select;
                });
                if (whilePressed != null) yield return whilePressed();
                input.Trigger(false);
                yield return Until(action + "-up", () => calls == 1 && probe.ups == 1);
                yield return Frames(2);
                Require(calls == 1 && probe.downs == 1, "duplicate UI selection");
                Record(action + "-click", new { probe.entered, probe.downs, probe.ups, calls });
            }
            finally
            {
                if (probe) Record(action + "-events", new { probe.entered, probe.downs, probe.ups, probe.clicks, calls, probe.releaseTarget, probe.eligible });
                if (button) button.onClick.RemoveListener(OnClick);
                if (probe) Destroy(probe);
            }
        }

        IEnumerator Until(string name, Func<bool> ready, float timeout = 8f)
        {
            stage = name;
            File.WriteAllText(Path.Combine(output, "stage"), name);
            float end = Time.realtimeSinceStartup + timeout;
            while (!ready())
            {
                if (Time.realtimeSinceStartup >= end) throw new InvalidOperationException("Timeout at " + name);
                yield return null;
            }
        }

        static IEnumerator Frames(int n) { while (n-- > 0) yield return null; }
        static void Require(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); }

        void Record(string name, object details)
        {
            var ray = input?.Ray;
            trace.Add(new { name, frame = Time.frameCount, seconds = Time.realtimeSinceStartup,
                connected = input?.Connected, trigger = input?.Pressed, rayActive = ray && ray.isActiveAndEnabled,
                state = ray ? ray.State.ToString() : null, hit = ray && ray.Interactable ? ray.Interactable.name : null,
                origin = ray ? ray.Origin.ToString("F3") : null, direction = ray ? ray.Forward.ToString("F3") : null,
                target = input?.Target.ToString("F3"), details });
        }

        IEnumerator CaptureStep(string name)
        {
            yield return null;
            Snapshot(name);
            bool videoMeasurement = name == "avm-flat-mono" || preset == "formats" &&
                (name == "video-first-frame" || name == "flat-mono" || name == "flat-tb");
            bool externalDisplayStep = externalPresets.ContainsKey(preset) &&
                !name.EndsWith("-hover", StringComparison.Ordinal);
            bool displayStep = name == "recentered" || name == "play-card-hover" || name == "video-first-frame" ||
                name == "returned-to-grid" || name == "pano-controls" || name == "flat-mono" || name == "flat-tb" ||
                name == "tags-default" || name == "tags-selected" || name.StartsWith("resize-visible-", StringComparison.Ordinal) ||
                name.StartsWith("relight-", StringComparison.Ordinal) || externalDisplayStep;
            if (!videoMeasurement && !(captureHeadset && displayStep)) yield break;
#if UNITY_EDITOR
            if (!captureHeadset) yield break;
#endif
            string checkpoint = Path.Combine(output, "checkpoint");
            File.WriteAllText(checkpoint + ".tmp", name);
            if (File.Exists(checkpoint)) File.Delete(checkpoint);
            File.Move(checkpoint + ".tmp", checkpoint);
            float end = Time.realtimeSinceStartup + (videoMeasurement ? 20f : 6f);
            var ack = Path.Combine(output, name + ".ack");
            while (Time.realtimeSinceStartup < end && !File.Exists(ack)) yield return null;
            File.Delete(checkpoint);
            if (videoMeasurement) Require(File.Exists(ack), "Headset did not confirm the selected frame at " + name);
        }

        void Snapshot(string name)
        {
            var player = MyVulkanSurfacePlugin.Instance;
            var overlay = player ? player.FlatOverlay : null;
            var layer = Relighted.GetOVRPassthroughLayer();
            var camEye = eye ? eye.GetComponent<Camera>() : null;
            Record(name, new { route = Find<ViewModel>()?.CurrentView.Value?.ViewType.ToString(),
                eyeClear = camEye ? camEye.clearFlags.ToString() : null, eyeAlpha = camEye ? camEye.backgroundColor.a : -1,
                passthroughEnabled = layer && layer.isActiveAndEnabled, session = player?.currentTrackedPlaySessionId,
                passthroughInitialized = Application.platform == RuntimePlatform.Android && OVRManager.IsInsightPassthroughInitialized(),
                flatLayerId = overlay ? overlay.layerId : 0, content = player?.currentTrackedContentId,
                hasFrame = player && player.HasFrame, positionMs = player?.PositionMs, durationMs = player?.currentTrackedDurationMs,
                playing = player && player.IsPlaying.Value, decoderError = player?.PlaybackError,
                unityTextureWidth = player && player.VideoTexture ? player.VideoTexture.width : 0,
                unityTextureHeight = player && player.VideoTexture ? player.VideoTexture.height : 0,
                nativeEyeResolution = player?.HighestResolutionP.Value, flatVisible = player && player.FlatOverlayVisible,
                nativeBuffers = player?.NativeBuffersThisSelection,
                nativeCreates = player?.NativeCreates, nativeChanges = player?.NativeChanges,
                flatSurface = overlay && overlay.externalSurfaceObject != IntPtr.Zero,
                surfaceWidth = overlay ? overlay.externalSurfaceWidth : 0, surfaceHeight = overlay ? overlay.externalSurfaceHeight : 0,
                panel = placement && placement.panel ? placement.panel.position.ToString("F3") : null });
            if (!eye) return;
            var cam = new GameObject("Replay eye capture").AddComponent<Camera>();
            int scale = 1;
#if UNITY_EDITOR
            if (name == "tags-default" || name == "filter-vr180-hover") scale = 4;
#endif
            var texture = RenderTexture.GetTemporary(1024 * scale, 768 * scale, 24, RenderTextureFormat.ARGB32);
            var active = RenderTexture.active;
            Texture2D image = null;
            try
            {
                cam.CopyFrom(eye.GetComponent<Camera>());
                cam.enabled = false;
                cam.stereoTargetEye = StereoTargetEyeMask.None;
                cam.transform.SetPositionAndRotation(eye.position, eye.rotation);
                cam.targetTexture = texture;
                cam.Render();
                RenderTexture.active = texture;
                image = new Texture2D(texture.width, texture.height, TextureFormat.RGB24, false);
                image.ReadPixels(new Rect(0, 0, texture.width, texture.height), 0, 0);
                image.Apply(false);
                File.WriteAllBytes(Path.Combine(output, name + ".png"), image.EncodeToPNG());
            }
            finally
            {
                cam.targetTexture = null;
                RenderTexture.active = active;
                RenderTexture.ReleaseTemporary(texture);
                if (image) Destroy(image);
                Destroy(cam.gameObject);
            }
        }

        void Finish(string error)
        {
            try
            {
                if (error != null) Snapshot("failed");
            }
            catch (Exception capture) { error += " | capture: " + capture.Message; }
            finally
            {
                while (stack.Count > 0) (stack.Pop() as IDisposable)?.Dispose();
                if (disabledRay) { disabledRay.enabled = wasRayEnabled; disabledRay = null; }
                input?.Dispose(); input = null;
                bool keepLivePanelPose = !Application.isEditor && externalPresets.ContainsKey(preset);
                if (eye && placement && placement.panel && !keepLivePanelPose)
                {
                    rig.transform.SetPositionAndRotation(rigStart.position, rigStart.rotation);
                    placement.panel.SetPositionAndRotation(panelStart.position, panelStart.rotation);
                    placement.panel.localScale = panelStartScale;
                }
                Passed = error == null;
                Failure = error;
                Completed = true;
                Running = false;
                var data = new { run, preset, passed = Passed, stage, error, platform = Application.platform.ToString(),
                    screenshot = "Unity app camera", steps = trace };
                string outputFile = Path.Combine(output, "result.json");
                File.WriteAllText(outputFile + ".tmp", JsonConvert.SerializeObject(data, Formatting.Indented));
                File.Move(outputFile + ".tmp", outputFile);
                Debug.Log("[ABPlayerReplay] " + preset + " " + (error ?? "passed"));
            }
        }
    }

    public sealed class ReplayProbe : MonoBehaviour, IPointerEnterHandler, IPointerDownHandler, IPointerUpHandler, IPointerClickHandler
    {
        public int entered, downs, ups, clicks;
        public string releaseTarget;
        public bool eligible;
        public void OnPointerEnter(PointerEventData e) => entered++;
        public void OnPointerDown(PointerEventData e) => downs++;
        public void OnPointerUp(PointerEventData e)
        {
            ups++;
            eligible = e.eligibleForClick;
            releaseTarget = e.pointerCurrentRaycast.gameObject ? e.pointerCurrentRaycast.gameObject.name : null;
        }
        public void OnPointerClick(PointerEventData e) => clicks++;
    }
}
#endif
