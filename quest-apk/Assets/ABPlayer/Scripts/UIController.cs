using System;
using Oculus.Interaction;
using UnityEngine;

namespace ABPlayer
{
    [DefaultExecutionOrder(60)]
    public class UIController : MonoBehaviour
    {
        public MyVulkanSurfacePlugin myVulkanSurfacePlugin;
        public Transform LeftTabPanelTransform, SizeControllerTransform, LeftSizeControllerTransform;
        public Transform TopbarTransform, PositionControllerTransform;
        public bool isFirstVideoLoaded;
        public RayInteractor leftRayInteractor, rightRayInteractor;

        [NonSerialized] public bool isImmersiveUIMode;
        public event Action OnControllerPositionsUpdated;
        static UIController instance;
        IDisposable viewSubscription, aspectSubscription;
        ABPlayer.Interaction.InputDetector detector;
        Transform[] chrome;
        PositionController positionController;
        SizeController[] sizeControllers;
        CanvasGroup[] groups;
        RayInteractable[][] surfaces;
        Vector3[] standard;
        Quaternion[] standardRot;
        float swipeCylinderRadius;
        float lastHandleW = -1f, lastHandleH = -1f, lastHandleLocalR = -1f;
        readonly Tween fade = new();
        bool inFeed, photoViewing, comicViewing, comicTopBarVisible, pressedOnUI, pressedOnScreen, suppressNextPinchClick;
#if ABPLAYER_PICO
        const float GazeDoubleTapWindowSeconds = 0.40f;
        const float GazeVideoSwipeThreshold = 0.06f;
        bool IsGazeVideoSwipe => pressedWithGaze && !photoViewing;
        bool pressedWithGaze, gazePreTapImmersive;
        float lastGazeScreenClickAt = float.NegativeInfinity;
        DouyinPlayback douyin;
        internal DouyinPlayback DouyinActions => douyin ??= new DouyinPlayback(this);
        bool narrowLibrary;

        public enum GazeVideoClickAction
        {
            ShowMenu,
            HideMenu,
            TogglePlayPauseRestoreImmersive,
            TogglePlayPauseKeepChrome
        }

        // Single tap on screen/blank toggles chrome with zero latency; a rapid second tap
        // on the screen toggles play/pause and restores the pre-tap chrome visibility.
        public static GazeVideoClickAction ResolveGazeVideoClick(
            bool isImmersive, bool pressedOnScreen, bool stillOnScreen, float now,
            ref float lastScreenTapAt, ref bool preTapImmersive)
        {
            bool onScreen = pressedOnScreen && stillOnScreen;
            if (onScreen && now - lastScreenTapAt <= GazeDoubleTapWindowSeconds)
            {
                lastScreenTapAt = float.NegativeInfinity;
                return preTapImmersive
                    ? GazeVideoClickAction.TogglePlayPauseRestoreImmersive
                    : GazeVideoClickAction.TogglePlayPauseKeepChrome;
            }
            if (onScreen)
            {
                lastScreenTapAt = now;
                preTapImmersive = isImmersive;
            }
            else
            {
                lastScreenTapAt = float.NegativeInfinity;
            }
            return isImmersive ? GazeVideoClickAction.ShowMenu : GazeVideoClickAction.HideMenu;
        }

        void OnAnyUiSelected(PointableCanvasEventArgs _) => lastGazeScreenClickAt = float.NegativeInfinity;
#else
        bool IsGazeVideoSwipe => false;
#endif
        bool settingsOverlay, restoreChrome, hideOnFirstFrame, swipeHidden;
        enum ResumeControls { KeepVisible, Immersive, SwipeHidden }
        ResumeControls resumeControls;
        bool screenSwipeTracking, screenSwipeHasStartLocal, swipeHasStartWorldHand, swipeWasArmed;
        Vector2 screenSwipeStartLocal, screenSwipeHandDelta;
        Vector3 swipeStartWorldHand;
        Vector3 swipePlaneOrigin, swipePlaneRight, swipePlaneUp, swipePlaneNormal;
        Vector2 swipePlaneScale = Vector2.one;
        float swipePlaneHitDistance;
        int screenSwipePreviewDir, screenSwipePreloadDir;
        bool hasRestScreenPose, swipeTiltActive;
        Vector3 restScreenLocalPos;
        Quaternion restScreenLocalRot = Quaternion.identity;
        Transform cachedFlatPreset, cachedGlowMesh;
        Vector3 restFlatLocalPos, restGlowLocalPos, flatWorldRelPos, glowWorldRelPos;
        Quaternion restFlatLocalRot = Quaternion.identity, restGlowLocalRot = Quaternion.identity;
        Quaternion flatWorldRelRot = Quaternion.identity, glowWorldRelRot = Quaternion.identity;
        Vector3 swipeTargetPos, currentTiltPos;
        Quaternion swipeTargetRot = Quaternion.identity, currentTiltRot = Quaternion.identity;
        float swipeTargetAlpha = 1f, currentTiltAlpha = 1f;
        const float ScreenSwipeLocalThreshold = 0.14f;
        const float ScreenSwipeVertLocalThreshold = 0.125f;
        const float ScreenSwipeHandThreshold = 0.10f;
        const float ScreenSwipePreloadRatio = 0.35f;
        const float ScreenRayMaxDistance = 1000f;
        TopBarPanelView topBar;
        internal TopBarPanelView TopBar => topBar;
        readonly Tween topbarFade = new();
        readonly System.Collections.Generic.Dictionary<CanvasGroup, Tween> handleFades = new();
        public bool ChromeVisible { get; private set; } = true;
        SharedPanelTransitionManager hiddenPanels;
        int sceneryFrame;
        internal bool SceneryOnly => hiddenPanels;
        internal bool CanHidePanels => !InMediaView && !comicViewing && !settingsOverlay &&
            CatalogHomeView.Instance is { BrowserOpen: false, Presentation: { HoldsLibrary: false } } &&
            !WindowPassthroughController.IsInputCaptured;

        internal void HidePanels()
        {
            if (!CanHidePanels || SceneryOnly) return;
            hiddenPanels = FindFirstObjectByType<SharedPanelTransitionManager>();
            if (!hiddenPanels) return;
            sceneryFrame = Time.frameCount;
            topBar?.CloseAllAdjustments();
            CatalogHomeView.Instance.Remember();
            hiddenPanels.SetSceneryOnly(true);
            ShowChrome(false, 0);
        }

        internal bool RestorePanels()
        {
            if (!SceneryOnly) return false;
            var panels = hiddenPanels;
            hiddenPanels = null;
            panels.SetSceneryOnly(false);
            ShowChrome(true, .15f);
            return true;
        }
        // Douyin keeps the parameter bar and environment button, with the usual hover-only handles.
        internal bool ScreenToolsVisible => ChromeVisible ||
            (inFeed && isImmersiveUIMode && !settingsOverlay && !photoViewing && !comicViewing &&
             CatalogHomeView.Instance?.DouyinLayout == true && myVulkanSurfacePlugin && !myVulkanSurfacePlugin.IsPanoMode.Value &&
             PlayerApp.GetAppModel()?.CurrentFeed.Value?.catalogMedia?.Source == ExternalSourceRules.SourceId &&
             PlaybackControlsController.Instance?.IsHandLocked != true &&
             !WindowPassthroughController.IsInputCaptured);
        public float ChromeAlpha { get; private set; } = 1f;
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
        internal bool DebugSettingsOpen => settingsOverlay;
        internal float DebugToolbarAlpha => groups != null && groups.Length > 3 && groups[3] ? groups[3].alpha : 0;
#endif
        public bool IsPhotoViewing => photoViewing;
        public bool IsComicViewing => comicViewing;
        internal bool InMediaView => inFeed || photoViewing;
        public Vector3 CurrentSwipeTiltOffset => currentTiltPos;
        public Quaternion CurrentSwipeTiltRotation => currentTiltRot;
        internal bool IsTrackingScreenSwipe => screenSwipeTracking;

        public static UIController GetInstance() => instance ? instance : FindFirstObjectByType<UIController>(FindObjectsInactive.Include);
        public void NotifyControllerPositionsUpdated() => OnControllerPositionsUpdated?.Invoke();

        void Awake()
        {
            instance = this;
            positionController = FindFirstObjectByType<PositionController>(FindObjectsInactive.Include);
            sizeControllers = FindObjectsByType<SizeController>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            topBar = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
            if (!myVulkanSurfacePlugin) myVulkanSurfacePlugin = FindFirstObjectByType<MyVulkanSurfacePlugin>(FindObjectsInactive.Include);
            chrome = new[] { LeftTabPanelTransform, SizeControllerTransform, LeftSizeControllerTransform, TopbarTransform, PositionControllerTransform };
            standard = new Vector3[chrome.Length];
            standardRot = new Quaternion[chrome.Length];
            groups = new CanvasGroup[chrome.Length];
            surfaces = new RayInteractable[chrome.Length][];
            for (int i = 0; i < chrome.Length; i++)
            {
                if (!chrome[i]) continue;
                standard[i] = chrome[i].localPosition;
                standardRot[i] = chrome[i].localRotation;
                groups[i] = chrome[i].GetComponent<CanvasGroup>();
                if (groups[i] && (chrome[i] == SizeControllerTransform || chrome[i] == LeftSizeControllerTransform || chrome[i] == PositionControllerTransform))
                    handleFades[groups[i]] = new Tween();
                surfaces[i] = Array.FindAll(chrome[i].GetComponentsInChildren<RayInteractable>(true), ray => ray.enabled);
            }
        }

        void Start()
        {
            detector = ABPlayer.Interaction.CommonData.GetInputDetector();
            if (detector)
            {
                detector.OnPinchStart.AddListener(RememberTarget);
                detector.OnDragged.AddListener(OnPinchDragged);
                detector.OnPinchEnd.AddListener(OnPinchEnd);
                detector.OnPinchClick.AddListener(OnPinchClick);
                detector.OnControllerAButtonPressed.AddListener(OnControllerClick);
                detector.GestureCancelled += CancelScreenSwipe;
            }
#if ABPLAYER_PICO
            PointableCanvasModule.WhenSelected += OnAnyUiSelected;
#endif
            viewSubscription = PlayerApp.GetViewModel()?.CurrentView.Subscribe(OnViewChanged);
            if (myVulkanSurfacePlugin) aspectSubscription = myVulkanSurfacePlugin.AspectRatio.Subscribe(ApplyAspect);
            ScreenCurvature.Changed += OnScreenCurvatureChanged;
            EnvironmentDockButton.EnsureCreated(this);
            LoungeMusicDockButton.EnsureCreated(this);
            PlaybackControlsDockButton.EnsureCreated(this);
        }

        void OnDestroy()
        {
            ResetTiltImmediate();
            viewSubscription?.Dispose();
            aspectSubscription?.Dispose();
            ScreenCurvature.Changed -= OnScreenCurvatureChanged;
            if (detector)
            {
                detector.OnPinchStart.RemoveListener(RememberTarget);
                detector.OnDragged.RemoveListener(OnPinchDragged);
                detector.OnPinchEnd.RemoveListener(OnPinchEnd);
                detector.OnPinchClick.RemoveListener(OnPinchClick);
                detector.OnControllerAButtonPressed.RemoveListener(OnControllerClick);
                detector.GestureCancelled -= CancelScreenSwipe;
            }
#if ABPLAYER_PICO
            PointableCanvasModule.WhenSelected -= OnAnyUiSelected;
            douyin?.Dispose();
#endif
            if (instance == this) instance = null;
        }

        public void OnViewChanged(ViewModel.PlayerView view)
        {
            if (view == null) return;
            RestorePanels();
            bool wasInFeed = inFeed;
            inFeed = view.IsFeedStream;
#if ABPLAYER_PICO
            if (!inFeed) douyin?.Close();
            else if (narrowLibrary) SetXY(LeftTabPanelTransform, standard[0].x, standard[0].y);
            narrowLibrary = false;
#endif
            if (inFeed)
            {
                photoViewing = false;
                comicViewing = false;
                comicTopBarVisible = false;
                if (!wasInFeed)
                {
                    if (!topBar) topBar = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
                    topBar?.CloseAllAdjustments();
                    EnvironmentDockButton.Instance?.ClosePopup();
                    LoungeMusicDockButton.Instance?.ClosePopup();
                }
            }
            FixedVenueAdapter.OnFeed(inFeed);
            if (inFeed)
            {
                if (myVulkanSurfacePlugin) ApplyAspect(myVulkanSurfacePlugin.AspectRatio.Value);
            }
            else if (!photoViewing)
            {
                CancelScreenSwipe();
                ResetTiltImmediate();
                hideOnFirstFrame = swipeHidden = false;
                resumeControls = ResumeControls.KeepVisible;
                isImmersiveUIMode = false;
                for (int i = 0; i < chrome.Length; ++i)
                {
                    if (!chrome[i] || (chrome[i]==TopbarTransform && CatalogHomeView.Instance)) continue;
                    chrome[i].localPosition = standard[i];
                    if (standardRot != null && i < standardRot.Length) chrome[i].localRotation = standardRot[i];
                }
                lastHandleLocalR = -1f;
                NotifyControllerPositionsUpdated();
            }
            ShowChrome(!InMediaView || !isImmersiveUIMode, 0f);
        }

        internal void SetComicViewing(bool active, bool showTopBar = false, float readerScale = 1f)
        {
            bool nextTop = active && showTopBar;
            if (comicViewing == active && comicTopBarVisible == nextTop)
            {
                if (active && !inFeed && !photoViewing) ApplyComicScale(readerScale);
                return;
            }
            bool enteringComic = !comicViewing && active;
            comicViewing = active;
            comicTopBarVisible = nextTop;
            if (enteringComic)
            {
                EnvironmentDockButton.Instance?.ClosePopup();
                LoungeMusicDockButton.Instance?.ClosePopup();
            }
            if (!inFeed && !photoViewing)
            {
                if (active)
                {
                    ApplyComicScale(readerScale);
                }
                else
                {
                    if (chrome != null && standard != null)
                    {
                        for (int i = 0; i < chrome.Length; ++i)
                            if (chrome[i] && (chrome[i] != TopbarTransform || !CatalogHomeView.Instance)) chrome[i].localPosition = standard[i];
                    }
                    CatalogHomeView.Instance?.Presentation?.SetComicMode(false);
                    NotifyControllerPositionsUpdated();
                }
                ShowChrome(ChromeVisible || !active, 0.16f);
            }
        }

        internal void ApplyComicScale(float readerScale)
        {
            if (!comicViewing || inFeed || photoViewing) return;
            LoungeRules.ComputeComicChromeLayout(
                readerScale,
                out _,
                out float chromeHeight,
                out float sizeHandleX,
                out float sizeHandleY,
                out float positionBarY);
            ResetFlatCornerHandles();
            SetXY(SizeControllerTransform, sizeHandleX, sizeHandleY);
            SetXY(LeftSizeControllerTransform, -sizeHandleX, sizeHandleY);
            var presentation = CatalogHomeView.Instance?.Presentation;
            if (presentation) presentation.SetComicHeight(chromeHeight);
            else SetXY(TopbarTransform, standard[3].x, .5f * chromeHeight + .265f);
            SetXY(PositionControllerTransform, 0f, positionBarY);
            NotifyControllerPositionsUpdated();
        }

        internal void SetPhotoViewing(bool active, float aspect = 0f)
        {
            if (photoViewing == active)
            {
                if (active && aspect > 0f) ApplyPhotoAspect(aspect);
                return;
            }
            CancelScreenSwipe();
            ResetTiltImmediate();
            hasRestScreenPose = false;
            bool enteringPhoto = !photoViewing && active;
            photoViewing = active;
            if (enteringPhoto)
            {
                EnvironmentDockButton.Instance?.ClosePopup();
                LoungeMusicDockButton.Instance?.ClosePopup();
            }
            FixedVenueAdapter.OnPhoto(active);
            if (active)
            {
                isImmersiveUIMode = false;
                if (aspect > 0f) ApplyPhotoAspect(aspect);
                ShowChrome(true, 0f);
            }
            else if (!inFeed)
            {
                isImmersiveUIMode = false;
                for (int i = 0; i < chrome.Length; ++i)
                    if (chrome[i] && (chrome[i] != TopbarTransform || !CatalogHomeView.Instance)) chrome[i].localPosition = standard[i];
                NotifyControllerPositionsUpdated();
                ShowChrome(true, 0f);
            }
        }

        internal void OnPhotoSwitched()
        {
            if (!photoViewing) return;
            CancelScreenSwipe();
            ResetTiltImmediate();
            hasRestScreenPose = false;
        }

        internal void ApplyPhotoAspect(float aspect)
        {
            if (!photoViewing || !float.IsFinite(aspect) || aspect <= 0f) return;
            FixedVenueAdapter.Fit(aspect);
            PhotoViewerRules.ComputePhotoDisplaySize(aspect, out float w, out float h);
            CatalogHomeView.Instance?.ApplyPhotoScreenScale(w, h);
            PhotoViewerRules.ComputePhotoHandleHalfExtents(w, h, out float handleHalfW, out float handleHalfH);
            ResetFlatCornerHandles();
            SetXY(SizeControllerTransform, handleHalfW - PhotoViewerRules.HandleCornerInsetX, -handleHalfH - .031f);
            SetXY(LeftSizeControllerTransform, -handleHalfW + PhotoViewerRules.HandleCornerInsetX, -handleHalfH - .031f);
            var presentation = CatalogHomeView.Instance?.Presentation;
            float barH = FixedVenueAdapter.IsSeated ? 1.08f : h;
            if (presentation) presentation.SetPhotoHeight(barH);
            else SetXY(TopbarTransform, standard[3].x, .5f * barH + .265f);
            SetXY(PositionControllerTransform, 0, -handleHalfH - .06f);
            NotifyControllerPositionsUpdated();
        }

        internal void BeginVideo(bool hideControls, bool fromLibrary)
        {
            resumeControls = ResumeControls.KeepVisible;
            // The library shares the playback canvas. Keep its cancel button until the first frame.
            hideOnFirstFrame = hideControls && fromLibrary;
            if (hideControls && !fromLibrary) HideForSwipe();
            else if (isImmersiveUIMode) ExitImmersiveUIMode();
        }

        void HideForSwipe()
        {
            hideOnFirstFrame = false;
            swipeHidden = true;
            EnterImmersiveUIMode();
        }

        // A dropped frame, buffering and lifecycle suspension can all stop the decoder.
        // Only an explicit pause should temporarily reveal the playback controls.
        internal void OnUserPauseChanged(bool paused)
        {
            if (!inFeed || settingsOverlay || !myVulkanSurfacePlugin || myVulkanSurfacePlugin.IsPanoMode.Value) return;
#if ABPLAYER_PICO
            if (douyin?.Visible == true) return;
#endif
            if (paused)
            {
                if (!isImmersiveUIMode && !hideOnFirstFrame) return;
                var previous = swipeHidden || hideOnFirstFrame ? ResumeControls.SwipeHidden : ResumeControls.Immersive;
                ExitImmersiveUIMode();
                resumeControls = previous;
            }
            else if (resumeControls == ResumeControls.SwipeHidden) HideForSwipe();
            else if (resumeControls == ResumeControls.Immersive) EnterImmersiveUIMode();
        }

        internal void RefreshTopbarSurfaces()
        {
            if (chrome == null || surfaces == null || chrome.Length <= 3 || !chrome[3]) return;
            surfaces[3] = Array.FindAll(chrome[3].GetComponentsInChildren<RayInteractable>(true), ray => ray.enabled);
        }

        void ApplyAspect(float aspect)
        {
            if (!inFeed || !float.IsFinite(aspect) || aspect <= 0f) return;
            // Keep the floating screen ready when returning to a free environment.
            var screen = Relighted.Instance ? Relighted.Instance.screenTransform : null;
            FixedVenueAdapter.Fit(aspect);
            if (!screen) return;
            float ratio = Mathf.Clamp(aspect, .2f, 5f);
            float h = 2.232f / (1f + .6f * ratio), w = ratio * h;
            screen.localScale = new Vector3(w, h, screen.localScale.z);
            ApplyCornerHandleCurveLayout(screen, w, h, force: true);
            var presentation=CatalogHomeView.Instance?.Presentation;
            if (FixedVenueAdapter.IsSeated) h = 1.08f;
            if(presentation) presentation.SetVideoHeight(h);
            else SetXY(TopbarTransform, standard[3].x, .5f*h+.265f);
            SetXY(PositionControllerTransform, 0, -.5f * h - .06f);
            myVulkanSurfacePlugin.HandleScreenTransformUpdated();
            NotifyControllerPositionsUpdated();
        }

        void OnScreenCurvatureChanged()
        {
            if (inFeed && !photoViewing && !comicViewing)
            {
                var screen = Relighted.Instance ? Relighted.Instance.screenTransform : null;
                if (screen) ApplyCornerHandleCurveLayout(screen, screen.localScale.x, screen.localScale.y, force: true);
            }
            myVulkanSurfacePlugin?.HandleScreenTransformUpdated();
        }

        bool ApplyCornerHandleCurveLayout(Transform screen, float w, float h, bool force)
        {
            if (!screen || FixedVenueAdapter.IsSeated || photoViewing || comicViewing) return false;
            float localR = ScreenCurvature.ResolveEffectiveLocalRadius(screen);
            const float eps = 0.001f;
            if (!force &&
                Mathf.Abs(w - lastHandleW) <= eps &&
                Mathf.Abs(h - lastHandleH) <= eps &&
                Mathf.Abs(localR - lastHandleLocalR) <= eps)
                return false;

            lastHandleW = w;
            lastHandleH = h;
            lastHandleLocalR = localR;

            float y = -.5f * h - .031f;
            float halfW = .5f * w;
            // Keep corner handles strictly in UIParent's flat plane (z = restZ, rot = restRot)
            // while tracking the projected horizontal wing span of the curved screen so
            // UIParent's flat SharedOVROverlayCanvas never shifts bounds.center.z forward off z=0
            // and dock collider clearance calculations remain coplanar.
            if (SizeControllerTransform)
            {
                float restZ = standard != null && standard.Length > 1 ? standard[1].z : SizeControllerTransform.localPosition.z;
                Quaternion restRot = standardRot != null && standardRot.Length > 1 ? standardRot[1] : Quaternion.identity;
                ScreenCurvatureRules.EvaluateCylinderCornerHandle(halfW, y, localR, 1f, .05f, restZ,
                    out float rx, out float ry, out _, out _);
                SizeControllerTransform.localPosition = new Vector3(rx, ry, restZ);
                SizeControllerTransform.localRotation = restRot;
            }
            if (LeftSizeControllerTransform)
            {
                float restZ = standard != null && standard.Length > 2 ? standard[2].z : LeftSizeControllerTransform.localPosition.z;
                Quaternion restRot = standardRot != null && standardRot.Length > 2 ? standardRot[2] : Quaternion.identity;
                ScreenCurvatureRules.EvaluateCylinderCornerHandle(halfW, y, localR, -1f, .05f, restZ,
                    out float lx, out float ly, out _, out _);
                LeftSizeControllerTransform.localPosition = new Vector3(lx, ly, restZ);
                LeftSizeControllerTransform.localRotation = restRot;
            }
            return true;
        }

        void ResetFlatCornerHandles()
        {
            lastHandleLocalR = -1f;
            if (SizeControllerTransform && standard != null && standard.Length > 1)
            {
                var p = SizeControllerTransform.localPosition;
                SizeControllerTransform.localPosition = new Vector3(p.x, p.y, standard[1].z);
                if (standardRot != null && standardRot.Length > 1) SizeControllerTransform.localRotation = standardRot[1];
            }
            if (LeftSizeControllerTransform && standard != null && standard.Length > 2)
            {
                var p = LeftSizeControllerTransform.localPosition;
                LeftSizeControllerTransform.localPosition = new Vector3(p.x, p.y, standard[2].z);
                if (standardRot != null && standardRot.Length > 2) LeftSizeControllerTransform.localRotation = standardRot[2];
            }
        }

        static void SetXY(Transform target, float x, float y)
        {
            if (target) target.localPosition = new Vector3(x, y, target.localPosition.z);
        }

        static bool CanPoint(RayInteractor ray)
        {
#if ABPLAYER_PICO
            // An idle gaze selector remains subscribed and may retain its previous candidate.
            if (ray && ray.State == InteractorState.Disabled) return false;
#endif
            return ray && ray.isActiveAndEnabled;
        }

        public bool PointingAtUI()
        {
            static bool OnUI(RayInteractor ray) => CanPoint(ray) && ray.HasCandidate;
            var common = ABPlayer.Interaction.CommonData.Instance;
            return OnUI(leftRayInteractor) || OnUI(rightRayInteractor) ||
                   (common && (OnUI(common.leftHandRayInteractor) || OnUI(common.rightHandRayInteractor)));
        }

        Transform ResolveActiveMediaScreen()
        {
            if (photoViewing)
                return FixedVenueAdapter.IsSeated ? FixedVenueAdapter.Screen : CatalogHomeView.Instance?.PhotoScreenTransform;
            return Relighted.GetScreenTransform();
        }

        public bool PointingAtScreen(RayInteractor preferredRay = null)
        {
            var screen = ResolveActiveMediaScreen();
            if (!screen || !screen.gameObject.activeInHierarchy) return false;
            if (CanPoint(preferredRay)) return RayHitsScreen(preferredRay.Ray, screen);
            var common = ABPlayer.Interaction.CommonData.Instance;
            if (CanPoint(rightRayInteractor) && RayHitsScreen(rightRayInteractor.Ray, screen)) return true;
            if (CanPoint(leftRayInteractor) && RayHitsScreen(leftRayInteractor.Ray, screen)) return true;
            if (common && CanPoint(common.rightHandRayInteractor) && RayHitsScreen(common.rightHandRayInteractor.Ray, screen)) return true;
            if (common && CanPoint(common.leftHandRayInteractor) && RayHitsScreen(common.leftHandRayInteractor.Ray, screen)) return true;
            return false;
        }

        public static bool RayHitsScreen(Ray ray, Transform screen)
        {
            return TryProjectRayOnScreenPlane(ray, screen, out Vector2 local) &&
                   Mathf.Abs(local.x) <= 0.5f && Mathf.Abs(local.y) <= 0.5f;
        }

        static bool TryProjectRayOnScreenPlane(Ray ray, Transform screen, out Vector2 localXY)
        {
            localXY = Vector2.zero;
            if (!screen) return false;
            Vector3 dir = ray.direction;
            if (dir.sqrMagnitude < 1e-6f) return false;
            float w = Mathf.Abs(screen.lossyScale.x);
            float h = Mathf.Abs(screen.lossyScale.y);
            float radius = screen == Relighted.GetScreenTransform()
                ? ScreenCurvature.ResolveEffectiveRadius(screen)
                : 0f;
            if (radius > 0f && w > 1e-4f && h > 1e-4f)
            {
                Quaternion invRot = Quaternion.Inverse(screen.rotation);
                Vector3 ro = invRot * (ray.origin - screen.position);
                Vector3 rd = invRot * dir;
                if (ScreenCurvatureRules.TryIntersectRayCylinderScreen(
                    ro.x, ro.y, ro.z, rd.x, rd.y, rd.z,
                    w, h, radius, 0.05f, ScreenRayMaxDistance, requireBounds: false,
                    out float nx, out float ny, out _))
                {
                    localXY = new Vector2(nx, ny);
                    return true;
                }
                return false;
            }
            Vector3 normal = screen.forward;
            float denom = Vector3.Dot(dir, normal);
            if (Mathf.Abs(denom) < 1e-4f) return false;
            float t = Vector3.Dot(screen.position - ray.origin, normal) / denom;
            if (t <= 0.05f || t > ScreenRayMaxDistance) return false;
            Vector3 local = screen.InverseTransformPoint(ray.origin + dir * t);
            localXY = new Vector2(local.x, local.y);
            return true;
        }

        internal void ResetForVenue()
        {
            CancelScreenSwipe();
            ResetTiltImmediate();
            hasRestScreenPose = false;
            if (photoViewing)
                ApplyPhotoAspect(CatalogHomeView.Instance ? CatalogHomeView.Instance.PhotoAspect : 16f / 9f);
            else if (comicViewing)
                ApplyComicScale(CatalogHomeView.Instance?.ComicReader ? CatalogHomeView.Instance.ComicReader.ReaderScale : 1f);
            else if (myVulkanSurfacePlugin)
                ApplyAspect(myVulkanSurfacePlugin.AspectRatio.Value);
            if (!FixedVenueAdapter.IsSeated) RestoreFreeScreenHandles();
        }

        void RestoreFreeScreenHandles()
        {
            if (positionController) positionController.ResetAfterVenueExit();
            if (sizeControllers != null)
            {
                for (int i = 0; i < sizeControllers.Length; i++)
                    if (sizeControllers[i]) sizeControllers[i].ResetAfterVenueExit();
            }
            if (groups == null || surfaces == null || chrome == null) return;
            bool handLocked = PlaybackControlsController.Instance?.IsHandLocked == true;
            for (int i = 0; i < groups.Length; i++)
            {
                if (!groups[i] || !handleFades.ContainsKey(groups[i])) continue;
                bool visible = !settingsOverlay && !handLocked && ChromeVisible;
                groups[i].blocksRaycasts = groups[i].interactable = visible;
                FadeHandle(groups[i], visible, 0f);
                if (surfaces[i] != null)
                {
                    foreach (var ray in surfaces[i])
                        if (ray) ray.enabled = !SceneryOnly && !settingsOverlay && !handLocked && (visible || ray.transform == chrome[i]);
                }
            }
        }

        internal bool UsingPlaybackTools => settingsOverlay || (topBar && (topBar.Adjusting ||
            (topBar.videoProgressController && topBar.videoProgressController.isDraggingSlider))) ||
            (CatalogHomeView.Instance?.Drawer is { } d && (d.IsModalOpen || d.IsCommentDragging || d.IsCommentEditing)) ||
            EnvironmentDockButton.Instance?.IsPopupOpen == true ||
            LoungeMusicDockButton.Instance?.IsPopupOpen == true ||
            PlaybackControlsDockButton.Instance?.IsPopupOpen == true;

        bool CanRunScreenSwipe()
        {
            if (settingsOverlay) return false;
            if (WindowPassthroughController.IsInputCaptured) return false;
            if (PlaybackControlsController.Instance?.IsHandLocked == true) return false;
            if (PlaybackControlsController.Instance?.IsPreSelectSeekActive == true) return false;
            if (ABPlayer.Interaction.CommonData.IsPanelGrabActive) return false;
            if (!topBar) topBar = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
            if (topBar && topBar.Adjusting) return false;
            if (CatalogHomeView.Instance?.Drawer is { } swipeDrawer &&
                (swipeDrawer.IsModalOpen || swipeDrawer.IsCommentDragging || swipeDrawer.IsCommentEditing)) return false;
            if (EnvironmentDockButton.Instance?.IsPopupOpen == true) return false;
            if (LoungeMusicDockButton.Instance?.IsPopupOpen == true) return false;
            if (PlaybackControlsDockButton.Instance?.IsPopupOpen == true) return false;
            if (photoViewing)
                return CatalogHomeView.Instance?.IsPhotoOpen == true;
            if (!inFeed || !myVulkanSurfacePlugin || !myVulkanSurfacePlugin.HasFrame || myVulkanSurfacePlugin.IsPanoMode.Value)
                return false;
            if (topBar && topBar.videoProgressController && topBar.videoProgressController.isDraggingSlider) return false;
            return true;
        }

        void CaptureRestPoseIfNeeded(Transform screen)
        {
            if (!screen) return;
            if (!hasRestScreenPose)
            {
                restScreenLocalPos = screen.localPosition;
                restScreenLocalRot = screen.localRotation;
                hasRestScreenPose = true;
            }
            if (photoViewing) return;
            var flatTr = myVulkanSurfacePlugin && myVulkanSurfacePlugin.flatOverlayPreset
                ? myVulkanSurfacePlugin.flatOverlayPreset.transform
                : null;
            if (flatTr && flatTr != screen && !flatTr.IsChildOf(screen) && cachedFlatPreset != flatTr)
            {
                cachedFlatPreset = flatTr;
                restFlatLocalPos = flatTr.localPosition;
                restFlatLocalRot = flatTr.localRotation;
                Transform sp = screen.parent;
                Vector3 restWorldPos = sp ? sp.TransformPoint(restScreenLocalPos) : restScreenLocalPos;
                Quaternion restWorldRot = sp ? sp.rotation * restScreenLocalRot : restScreenLocalRot;
                flatWorldRelPos = Quaternion.Inverse(restWorldRot) * (flatTr.position - restWorldPos);
                flatWorldRelRot = Quaternion.Inverse(restWorldRot) * flatTr.rotation;
            }
            var glowTr = Relighted.Instance ? Relighted.Instance.glowingMesh : null;
            if (glowTr && glowTr != screen && !glowTr.IsChildOf(screen) && cachedGlowMesh != glowTr)
            {
                cachedGlowMesh = glowTr;
                restGlowLocalPos = glowTr.localPosition;
                restGlowLocalRot = glowTr.localRotation;
                Transform sp = screen.parent;
                Vector3 restWorldPos = sp ? sp.TransformPoint(restScreenLocalPos) : restScreenLocalPos;
                Quaternion restWorldRot = sp ? sp.rotation * restScreenLocalRot : restScreenLocalRot;
                glowWorldRelPos = Quaternion.Inverse(restWorldRot) * (glowTr.position - restWorldPos);
                glowWorldRelRot = Quaternion.Inverse(restWorldRot) * glowTr.rotation;
            }
        }

        void ApplyTiltPose()
        {
            var screen = photoViewing
                ? CatalogHomeView.Instance?.PhotoScreenTransform
                : (Relighted.Instance ? Relighted.Instance.screenTransform : null);
            if (!screen || !hasRestScreenPose) return;
            Quaternion deltaParentRot = restScreenLocalRot * currentTiltRot * Quaternion.Inverse(restScreenLocalRot);
            Vector3 deltaParentPos = restScreenLocalRot * currentTiltPos;
            screen.localPosition = restScreenLocalPos + deltaParentPos;
            screen.localRotation = restScreenLocalRot * currentTiltRot;

            if (!photoViewing)
            {
                if (cachedFlatPreset)
                {
                    if (cachedFlatPreset.parent == screen.parent)
                    {
                        cachedFlatPreset.localPosition = restScreenLocalPos + deltaParentPos + deltaParentRot * (restFlatLocalPos - restScreenLocalPos);
                        cachedFlatPreset.localRotation = deltaParentRot * restFlatLocalRot;
                    }
                    else
                    {
                        cachedFlatPreset.SetPositionAndRotation(screen.position + screen.rotation * flatWorldRelPos, screen.rotation * flatWorldRelRot);
                    }
                }
                if (cachedGlowMesh)
                {
                    if (cachedGlowMesh.parent == screen.parent)
                    {
                        cachedGlowMesh.localPosition = restScreenLocalPos + deltaParentPos + deltaParentRot * (restGlowLocalPos - restScreenLocalPos);
                        cachedGlowMesh.localRotation = deltaParentRot * restGlowLocalRot;
                    }
                    else
                    {
                        cachedGlowMesh.SetPositionAndRotation(screen.position + screen.rotation * glowWorldRelPos, screen.rotation * glowWorldRelRot);
                    }
                }
            }
            Relighted.SetSwipeTiltVisualAlpha(currentTiltAlpha);
            if (photoViewing) CatalogHomeView.Instance?.SyncPhotoVisualAlphaNow();
        }

        void ResetTiltImmediate()
        {
            swipeTargetPos = currentTiltPos = Vector3.zero;
            swipeTargetRot = currentTiltRot = Quaternion.identity;
            swipeTargetAlpha = currentTiltAlpha = 1f;
            // Always restore shared swipe visual alpha even if the photo screen was already cleared/destroyed.
            Relighted.SetSwipeTiltVisualAlpha(1f);
            if (photoViewing) CatalogHomeView.Instance?.SyncPhotoVisualAlphaNow();
            if (hasRestScreenPose) ApplyTiltPose();
            swipeTiltActive = false;
        }

#if ABPLAYER_PICO
        void SyncDouyinTools(CatalogHomeView home)
        {
            bool phone = home && home.DouyinLayout && !photoViewing && !comicViewing;
            bool narrow = phone && !inFeed && !home.HasPopupOpen &&
                PlayerApp.GetViewModel()?.CurrentView.Value?.ViewType == ViewModel.PlayerViewType.Search;
            if (narrow != narrowLibrary)
            {
                narrowLibrary = narrow;
                float half = narrow ? home.PanelWidth * .0005f : 0f;
                SetXY(LeftTabPanelTransform, narrow ? -half - .092f : standard[0].x, standard[0].y);
                if (!InMediaView && !comicViewing)
                {
                    SetXY(SizeControllerTransform, narrow ? half - .04f : standard[1].x, standard[1].y);
                    SetXY(LeftSizeControllerTransform, narrow ? .04f - half : standard[2].x, standard[2].y);
                    NotifyControllerPositionsUpdated();
                }
            }
        }
#endif

        void Update()
        {
            if (inFeed && !photoViewing && !comicViewing && !FixedVenueAdapter.IsSeated &&
                myVulkanSurfacePlugin && !myVulkanSurfacePlugin.IsPanoMode.Value)
            {
                var liveScreen = Relighted.Instance ? Relighted.Instance.screenTransform : null;
                if (liveScreen && ApplyCornerHandleCurveLayout(liveScreen, liveScreen.localScale.x, liveScreen.localScale.y, force: false))
                    NotifyControllerPositionsUpdated();
            }
            if (inFeed && !settingsOverlay && myVulkanSurfacePlugin && (hideOnFirstFrame || swipeHidden))
            {
                if (myVulkanSurfacePlugin.PlaybackError != null &&
                    PlayerApp.GetVideoPlayerManager()?.HasTerminalPlaybackError == true)
                    ExitImmersiveUIMode();
                else if (hideOnFirstFrame && myVulkanSurfacePlugin.HasFrame &&
                         !myVulkanSurfacePlugin.resumeTransitionActive)
                    HideForSwipe();
            }
#if ABPLAYER_PICO
            var home = CatalogHomeView.Instance;
            SyncDouyinTools(home);
            if (inFeed && home && home.DouyinLayout && myVulkanSurfacePlugin &&
                !myVulkanSurfacePlugin.IsPanoMode.Value && !photoViewing && !comicViewing)
            {
                DouyinActions.Update(home, myVulkanSurfacePlugin, isImmersiveUIMode && !settingsOverlay &&
                    PlaybackControlsController.Instance?.IsHandLocked != true && !WindowPassthroughController.IsInputCaptured);
            }
            else douyin?.Close();
#endif
            if (!screenSwipeTracking && !swipeTiltActive) return;
            if (!screenSwipeTracking)
            {
                swipeTargetPos = Vector3.zero;
                swipeTargetRot = Quaternion.identity;
                swipeTargetAlpha = 1f;
            }
            float dt = Mathf.Min(Time.unscaledDeltaTime, 1f / 20f);
            float rate = screenSwipeTracking ? 26f : 18f;
            float t = 1f - Mathf.Exp(-rate * dt);
            currentTiltPos = Vector3.Lerp(currentTiltPos, swipeTargetPos, t);
            currentTiltRot = Quaternion.Slerp(currentTiltRot, swipeTargetRot, t);
            currentTiltAlpha = Mathf.Lerp(currentTiltAlpha, swipeTargetAlpha, t);

            if (!screenSwipeTracking &&
                currentTiltPos.sqrMagnitude < 1e-6f &&
                Quaternion.Angle(currentTiltRot, Quaternion.identity) < 0.05f &&
                Mathf.Abs(currentTiltAlpha - 1f) < 0.001f)
            {
                ResetTiltImmediate();
                return;
            }
            ApplyTiltPose();
        }

        bool TryProjectRayOnLockedSwipePlane(Ray ray, out Vector2 normLocalXY) =>
            TryProjectRayOnLockedSwipePlane(ray, out normLocalXY, out _);

        bool TryProjectRayOnLockedSwipePlane(Ray ray, out Vector2 normLocalXY, out float hitDistance)
        {
            normLocalXY = Vector2.zero;
            hitDistance = 0f;
            Vector3 dir = ray.direction;
            if (dir.sqrMagnitude < 1e-6f) return false;
            if (swipeCylinderRadius > 0f)
            {
                Vector3 relOrigin = ray.origin - swipePlaneOrigin;
                float roX = Vector3.Dot(relOrigin, swipePlaneRight);
                float roY = Vector3.Dot(relOrigin, swipePlaneUp);
                float roZ = Vector3.Dot(relOrigin, swipePlaneNormal);
                float rdX = Vector3.Dot(dir, swipePlaneRight);
                float rdY = Vector3.Dot(dir, swipePlaneUp);
                float rdZ = Vector3.Dot(dir, swipePlaneNormal);
                if (ScreenCurvatureRules.TryIntersectRayCylinderScreen(
                    roX, roY, roZ, rdX, rdY, rdZ,
                    Mathf.Max(0.2f, swipePlaneScale.x), Mathf.Max(0.2f, swipePlaneScale.y),
                    swipeCylinderRadius, 0.05f, ScreenRayMaxDistance, requireBounds: false,
                    out float nx, out float ny, out float cylHitT))
                {
                    normLocalXY = new Vector2(nx, ny);
                    hitDistance = cylHitT;
                    return true;
                }
                return false;
            }
            float denom = Vector3.Dot(dir, swipePlaneNormal);
            if (Mathf.Abs(denom) < 1e-4f) return false;
            float t = Vector3.Dot(swipePlaneOrigin - ray.origin, swipePlaneNormal) / denom;
            if (t <= 0.05f || t > ScreenRayMaxDistance) return false;
            Vector3 offset = (ray.origin + dir * t) - swipePlaneOrigin;
            normLocalXY = new Vector2(
                Vector3.Dot(offset, swipePlaneRight) / Mathf.Max(0.2f, swipePlaneScale.x),
                Vector3.Dot(offset, swipePlaneUp) / Mathf.Max(0.2f, swipePlaneScale.y));
            hitDistance = t;
            return true;
        }

        void CancelScreenSwipe()
        {
            screenSwipeTracking = false;
            screenSwipeHasStartLocal = false;
            swipeHasStartWorldHand = false;
            swipeWasArmed = false;
            swipePlaneHitDistance = 0f;
            screenSwipePreviewDir = 0;
            screenSwipePreloadDir = 0;
            screenSwipeHandDelta = Vector2.zero;
            swipeTargetPos = Vector3.zero;
            swipeTargetRot = Quaternion.identity;
            swipeTargetAlpha = 1f;
        }

        void RememberTarget()
        {
            suppressNextPinchClick = false;
            CancelScreenSwipe();
            pressedOnUI = PointingAtUI();
            var activeRay = detector ? detector.ActiveGestureRay : null;
            pressedOnScreen = !pressedOnUI && PointingAtScreen(activeRay);
#if ABPLAYER_PICO
            pressedWithGaze = PicoGazePinch.IsGazeRay(activeRay);
            if (pressedOnUI || ABPlayer.Interaction.CommonData.IsPanelGrabActive || (topBar && topBar.Adjusting))
                lastGazeScreenClickAt = float.NegativeInfinity;
#endif
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
            if (FieldDebug.PicoFieldTrace.Current != null)
                FieldDebug.FieldDebugRecorder.RecordCustomEvent("pinch_target", new {
                    pointer = activeRay ? activeRay.Identifier : -1, pressedOnUI, pressedOnScreen, settingsOverlay,
                    barHovered = topBar && topBar.IsBarHovered, isImmersiveUIMode, ChromeVisible
                });
#endif
            if (!pressedOnScreen || !CanRunScreenSwipe()) return;
            var screen = ResolveActiveMediaScreen();
            if (!screen) return;

            Quaternion planeRotation;
            if (FixedVenueAdapter.IsSeated)
            {
                // The venue owns the screen pose. Never cache it as the floating screen's rest pose.
                swipePlaneOrigin = screen.position;
                planeRotation = screen.rotation;
            }
            else
            {
                CaptureRestPoseIfNeeded(screen);
                Transform parent = screen.parent;
                swipePlaneOrigin = parent ? parent.TransformPoint(restScreenLocalPos) : restScreenLocalPos;
                planeRotation = parent ? parent.rotation * restScreenLocalRot : restScreenLocalRot;
            }
            swipePlaneRight = planeRotation * Vector3.right;
            swipePlaneUp = planeRotation * Vector3.up;
            swipePlaneNormal = planeRotation * Vector3.forward;
            swipePlaneScale = new Vector2(
                Mathf.Max(0.2f, Mathf.Abs(screen.lossyScale.x)),
                Mathf.Max(0.2f, Mathf.Abs(screen.lossyScale.y)));
            swipeCylinderRadius = photoViewing ? 0f : ScreenCurvature.ResolveEffectiveRadius(screen);

            if (detector && detector.HasActiveGestureWorldPosition)
            {
                swipeHasStartWorldHand = true;
                swipeStartWorldHand = detector.ActiveGestureWorldPosition;
            }

            screenSwipeTracking = true;
            swipePlaneHitDistance = activeRay ? Vector3.Distance(activeRay.Ray.origin, swipePlaneOrigin) : 0f;
            if (activeRay && activeRay.isActiveAndEnabled && TryProjectRayOnLockedSwipePlane(activeRay.Ray, out Vector2 startLocal, out float startHitDistance))
            {
                screenSwipeStartLocal = startLocal;
                swipePlaneHitDistance = startHitDistance;
                screenSwipeHasStartLocal = true;
            }
        }

        Vector2 ResolveSwipeHandPlaneDelta(Vector2 fallbackDelta)
        {
            if (swipeHasStartWorldHand && detector && detector.HasActiveGestureWorldPosition)
            {
                Vector3 worldDelta = detector.ActiveGestureWorldPosition - swipeStartWorldHand;
                return new Vector2(
                    Vector3.Dot(worldDelta, swipePlaneRight),
                    Vector3.Dot(worldDelta, swipePlaneUp));
            }
            return fallbackDelta;
        }

        void EvaluateScreenSwipeState(
            Vector2 handPlaneDelta,
            out Vector2 normXY,
            out int candidateDir,
            out float dominantMag,
            out bool preloadReady,
            out bool commitReady,
            out bool returnedToCenter)
        {
            float handThreshold = ScreenSwipeHandThreshold;
            float preloadRatio = ScreenSwipePreloadRatio;
            bool useRay = screenSwipeHasStartLocal;
#if ABPLAYER_PICO
            // The gaze ray amplifies fingertip motion for scrolling. Measure video swipes at the wrist.
            if (IsGazeVideoSwipe)
            {
                handThreshold = GazeVideoSwipeThreshold;
                preloadRatio = 0.70f;
                useRay = false;
            }
#endif
            bool hasScreenDelta = false;
            Vector2 screenDelta = Vector2.zero;
            var activeRay = detector ? detector.ActiveGestureRay : null;
            if (useRay && activeRay && activeRay.isActiveAndEnabled &&
                TryProjectRayOnLockedSwipePlane(activeRay.Ray, out Vector2 curLocal))
            {
                screenDelta = curLocal - screenSwipeStartLocal;
                hasScreenDelta = true;
            }

            PhotoViewerRules.ComputeEffectiveSwipeLocalThresholds(
                ScreenSwipeLocalThreshold, ScreenSwipeVertLocalThreshold,
                swipePlaneScale.x, swipePlaneScale.y, swipePlaneHitDistance,
                out float effLocalX, out float effLocalY);

            float handNormX = handPlaneDelta.x / handThreshold;
            float handNormY = handPlaneDelta.y / handThreshold;
            float scrNormX = hasScreenDelta ? screenDelta.x / effLocalX : 0f;
            float scrNormY = hasScreenDelta ? screenDelta.y / effLocalY : 0f;

            float nx = hasScreenDelta && Mathf.Abs(scrNormX) >= Mathf.Abs(handNormX) ? scrNormX : handNormX;
            float ny = hasScreenDelta && Mathf.Abs(scrNormY) >= Mathf.Abs(handNormY) ? scrNormY : handNormY;
            normXY = new Vector2(nx, ny);

            float absX = Mathf.Abs(nx), absY = Mathf.Abs(ny);
            bool horiz = absX >= absY;
            dominantMag = horiz ? absX : absY;
            float orthoMag = horiz ? absY : absX;

            // Page-flip intuition: drag Left (nx < 0) or Up (ny > 0) = Next (+1); drag Right (nx > 0) or Down (ny < 0) = Previous (-1).
            if (dominantMag < 0.04f)
                candidateDir = 0;
            else if (horiz)
                candidateDir = nx < 0f ? 1 : -1;
            else
                candidateDir = ny > 0f ? 1 : -1;

            bool axisClear = dominantMag >= orthoMag * 1.18f;
            preloadReady = candidateDir != 0 && dominantMag >= preloadRatio && dominantMag >= orthoMag * 1.12f;
            commitReady = candidateDir != 0 && dominantMag >= 1.0f && axisClear;
            returnedToCenter = IsGazeVideoSwipe
                ? dominantMag < 0.50f || (!commitReady && screenSwipePreviewDir != 0 && candidateDir != screenSwipePreviewDir)
                : dominantMag < 0.30f;
#if ABPLAYER_PICO && UNITY_ASSERTIONS
            if (commitReady && IsGazeVideoSwipe)
                Debug.Assert(Mathf.Max(Mathf.Abs(handPlaneDelta.x), Mathf.Abs(handPlaneDelta.y)) >= GazeVideoSwipeThreshold,
                    "Gaze pointer travel alone must not switch videos");
#endif
        }

        void UpdateSwipeTiltTarget(Vector2 normXY, float dominantMag, bool hasAdjacentTarget)
        {
            // Keep seated fixed-venue screens stationary while preserving swipe recognition & haptics.
            if (FixedVenueAdapter.IsSeated) return;
            float stiffness = hasAdjacentTarget ? 1f : 0.28f;
            float effX = (normXY.x / (1f + 0.45f * Mathf.Abs(normXY.x))) * stiffness;
            float effY = (normXY.y / (1f + 0.45f * Mathf.Abs(normXY.y))) * stiffness;
            float effMag = Mathf.Clamp01(Mathf.Max(Mathf.Abs(effX), Mathf.Abs(effY)));

            swipeTargetPos = new Vector3(effX * 0.13f, effY * 0.105f, effMag * 0.085f);
            // Leading edge recedes into +Z depth across all 4 swipe directions.
            swipeTargetRot = Quaternion.Euler(effY * 12.5f, -effX * 14.5f, -effX * 2.0f);
            swipeTargetAlpha = Mathf.Lerp(1f, hasAdjacentTarget ? 0.72f : 0.88f, Mathf.Clamp01(dominantMag * 0.85f));
            swipeTiltActive = true;
        }

        void OnPinchDragged(Vector2 handStep)
        {
            if (!screenSwipeTracking) return;
            if (!CanRunScreenSwipe())
            {
                if (!photoViewing) PlayerApp.GetVideoPlayerManager()?.CancelAdjacentSwipePreview();
                CancelScreenSwipe();
                return;
            }
            screenSwipeHandDelta += handStep;
            Vector2 handPlaneDelta = ResolveSwipeHandPlaneDelta(screenSwipeHandDelta);
            EvaluateScreenSwipeState(
                handPlaneDelta,
                out Vector2 normXY,
                out int candidateDir,
                out float dominantMag,
                out bool preloadReady,
                out bool commitReady,
                out bool returnedToCenter);

            var vpm = photoViewing ? null : PlayerApp.GetVideoPlayerManager();
            var home = photoViewing ? CatalogHomeView.Instance : null;
            CatalogMedia previewTarget = null;
            string previewPartLabel = null;
            bool isPartStep = false;
            string boundaryHint = null;
            bool hasTarget = candidateDir != 0 && (photoViewing
                ? (home != null && home.TryPeekAdjacentPhoto(candidateDir, out previewTarget, out boundaryHint))
                : (vpm != null && vpm.TryPeekAdjacentNavigation(candidateDir, out isPartStep, out previewPartLabel, out previewTarget, out boundaryHint)));

            UpdateSwipeTiltTarget(normXY, dominantMag, hasTarget);

            if (preloadReady && candidateDir != screenSwipePreloadDir)
            {
                screenSwipePreloadDir = candidateDir;
                swipeWasArmed = true;
                if (hasTarget)
                {
                    if (photoViewing) home.PreloadAdjacentPhoto(candidateDir);
                    else vpm.PreloadAdjacentMedia(candidateDir);
                    if (!IsGazeVideoSwipe)
                        ShowScreenSwipePreview(candidateDir, committed: false, previewTarget, boundaryHint, isPartStep, previewPartLabel);
                }
            }

            if (commitReady && candidateDir != screenSwipePreviewDir)
            {
                screenSwipePreviewDir = candidateDir;
                swipeWasArmed = true;
                Haptics.Tick();
                ShowScreenSwipePreview(candidateDir, committed: true, previewTarget, boundaryHint, isPartStep, previewPartLabel);
            }
            else if (!IsGazeVideoSwipe && !commitReady && screenSwipePreviewDir != 0 && dominantMag < 0.72f)
            {
                screenSwipePreviewDir = 0;
                if (!returnedToCenter && hasTarget)
                    ShowScreenSwipePreview(candidateDir, committed: false, previewTarget, boundaryHint, isPartStep, previewPartLabel);
            }

            if (returnedToCenter && (screenSwipePreloadDir != 0 || screenSwipePreviewDir != 0))
            {
                bool showCancel = !IsGazeVideoSwipe || screenSwipePreviewDir != 0;
                screenSwipePreviewDir = 0;
                screenSwipePreloadDir = 0;
                if (!photoViewing) vpm?.CancelAdjacentSwipePreview();
                if (showCancel)
                    topBar?.ShowFeedback(photoViewing ? "已取消切张" : "已取消切集", 0.9f);
            }
        }

        static string FormatSwipeLabel(string raw)
        {
            string t = (raw ?? "").Trim();
            if (string.IsNullOrEmpty(t)) return "";
            return t.Length > 18 ? t.Substring(0, 18) + "…" : t;
        }

        void ShowScreenSwipePreview(int dir, bool committed, CatalogMedia previewTarget, string boundaryHint,
            bool isPartStep = false, string partLabel = null)
        {
            if (!topBar) topBar = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
            if (!topBar) return;
            if (!isPartStep && previewTarget == null)
            {
                if (!string.IsNullOrEmpty(boundaryHint))
                    topBar.ShowFeedback(boundaryHint, 1.2f);
                return;
            }
            string shortTitle = isPartStep ? FormatSwipeLabel(partLabel) : FormatSwipeLabel(previewTarget?.Title);
            if (committed)
            {
                string action = photoViewing
                    ? (dir > 0 ? "松手切换下一张" : "松手切换上一张")
                    : isPartStep
                        ? (dir > 0 ? "松手切换下一集" : "松手切换上一集")
                        : (dir > 0 ? "松手切换下一部" : "松手切换上一部");
                topBar.ShowFeedback(string.IsNullOrEmpty(shortTitle) ? action : $"{action}：{shortTitle}", 1.35f);
            }
            else
            {
                string action = photoViewing
                    ? (dir > 0 ? "继续拖切换下一张" : "继续拖回看上一张")
                    : isPartStep
                        ? (dir > 0 ? "继续拖切换下一集" : "继续拖回看上一集")
                        : (dir > 0 ? "继续拖切换下一部" : "继续拖回看上一部");
                topBar.ShowFeedback(string.IsNullOrEmpty(shortTitle) ? action : $"{action}：{shortTitle}", 1.15f);
            }
        }

        void OnPinchEnd(Vector2 totalHandDelta)
        {
            if (!screenSwipeTracking) return;
            int dir = screenSwipePreviewDir;
            bool valid = CanRunScreenSwipe();
            if (!valid) dir = 0;
            // A held gaze swipe can still be withdrawn. Opening the fingers must not
            // undo a preview that was confirmed on the last held frame.
            else if (!IsGazeVideoSwipe || dir == 0)
            {
                Vector2 handPlaneDelta = ResolveSwipeHandPlaneDelta(totalHandDelta);
                EvaluateScreenSwipeState(
                    handPlaneDelta,
                    out _,
                    out int cand,
                    out float dominantMag,
                    out _,
                    out bool commitReady,
                    out bool returnedToCenter);
                dir = PhotoViewerRules.ResolveSwipeReleaseDirection(
                    screenSwipePreviewDir, cand, dominantMag, commitReady, returnedToCenter);
            }
            bool inPhoto = photoViewing;
            CancelScreenSwipe();
            if (valid && dir != 0)
            {
                // Suppress any follow-up OnPinchClick from the same short wrist-flick release.
                suppressNextPinchClick = true;
#if ABPLAYER_PICO
                lastGazeScreenClickAt = float.NegativeInfinity;
#endif
                if (inPhoto) CatalogHomeView.Instance?.SwitchAdjacentPhoto(dir);
                else PlayerApp.GetVideoPlayerManager()?.SwitchAdjacentMedia(dir);
                return;
            }
            if (!inPhoto)
                PlayerApp.GetVideoPlayerManager()?.CancelAdjacentSwipePreview();
        }

        void OnPinchClick()
        {
            if (SceneryOnly)
            {
                // Ignore the release which selected the scenery button.
                if (Time.frameCount > sceneryFrame + 1) RestorePanels();
                return;
            }
            if (WindowPassthroughController.IsInputCaptured) return;
            if (PlaybackControlsController.Instance?.IsHandLocked == true)
            {
                PlaybackControlsController.Instance.NotifyLockedInputBlocked();
                return;
            }
            if (CatalogHomeView.Instance?.Drawer?.IsCommentEditing == true) return;
            if (suppressNextPinchClick)
            {
                suppressNextPinchClick = false;
                return;
            }
            if (settingsOverlay || pressedOnUI) return;
            if (ABPlayer.Interaction.CommonData.IsPanelGrabActive || PointingAtUI())
                return;
            if (photoViewing)
            {
                if (!topBar) topBar = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
                if (topBar && topBar.CloseAdjustment()) return;
                ToggleImmersiveUIMode();
                return;
            }
            if (!inFeed || !myVulkanSurfacePlugin || myVulkanSurfacePlugin.IsPanoMode.Value)
                return;
            if (!topBar) topBar = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
            if (topBar && topBar.CloseAdjustment())
            {
#if ABPLAYER_PICO
                lastGazeScreenClickAt = float.NegativeInfinity;
#endif
                return;
            }
            if (!myVulkanSurfacePlugin.HasFrame)
            {
                if (swipeHidden && !pressedOnScreen) ExitImmersiveUIMode();
                return;
            }
#if ABPLAYER_PICO
            var activeRay = detector ? detector.ActiveGestureRay : null;
            if (douyin?.Visible != true && (pressedWithGaze || PicoGazePinch.IsGazeRay(activeRay)))
            {
                if (detector && !detector.ConfirmedScreenClick) return;
                bool stillOnScreen = PointingAtScreen(activeRay);
                var action = ResolveGazeVideoClick(isImmersiveUIMode, pressedOnScreen, stillOnScreen,
                    Time.unscaledTime, ref lastGazeScreenClickAt, ref gazePreTapImmersive);
                switch (action)
                {
                    case GazeVideoClickAction.ShowMenu:
                        ExitImmersiveUIMode();
                        break;
                    case GazeVideoClickAction.HideMenu:
                        EnterImmersiveUIMode();
                        break;
                    case GazeVideoClickAction.TogglePlayPauseRestoreImmersive:
                    case GazeVideoClickAction.TogglePlayPauseKeepChrome:
                        var vpm = PlayerApp.GetVideoPlayerManager();
                        if (vpm != null) vpm.TogglePlayPause();
                        else myVulkanSurfacePlugin.TogglePlayPause();
                        Haptics.Click();
                        if (action == GazeVideoClickAction.TogglePlayPauseRestoreImmersive) EnterImmersiveUIMode();
                        else ExitImmersiveUIMode();
                        break;
                }
                return;
            }
#endif
            if (pressedOnScreen && PointingAtScreen(detector ? detector.ActiveGestureRay : null))
            {
                if (detector && !detector.ConfirmedScreenClick) return;
                var vpm = PlayerApp.GetVideoPlayerManager();
                if (vpm != null) vpm.TogglePlayPause();
                else myVulkanSurfacePlugin.TogglePlayPause();
                Haptics.Click();
                return;
            }
            ToggleImmersiveUIMode();
        }

        void OnControllerClick()
        {
            if (RestorePanels()) return;
            if (WindowPassthroughController.IsInputCaptured) return;
            if (PlaybackControlsController.Instance?.IsHandLocked == true)
            {
                PlaybackControlsController.Instance.NotifyLockedInputBlocked();
                return;
            }
            if (CatalogHomeView.Instance?.Drawer?.IsCommentEditing == true) return;
            if (settingsOverlay) return;
            if (ABPlayer.Interaction.CommonData.IsPanelGrabActive || PointingAtUI())
                return;
            if (photoViewing)
            {
                if (!topBar) topBar = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
                if (topBar && topBar.CloseAdjustment()) return;
                ToggleImmersiveUIMode();
                return;
            }
            if (!inFeed || !myVulkanSurfacePlugin || myVulkanSurfacePlugin.IsPanoMode.Value)
                return;
            if (!topBar) topBar = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
            if (topBar && topBar.CloseAdjustment()) return;
            if (myVulkanSurfacePlugin.HasFrame || swipeHidden) ToggleImmersiveUIMode();
        }

        public void EnterImmersiveUIMode()
        {
            resumeControls = ResumeControls.KeepVisible;
            if (!topBar) topBar = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
            topBar?.CloseAllAdjustments();
            EnvironmentDockButton.Instance?.ClosePopup();
            LoungeMusicDockButton.Instance?.ClosePopup();
            PlaybackControlsDockButton.Instance?.ClosePopup();
            isImmersiveUIMode = true;
            ShowChrome(false, .3f);
        }
        public void ExitImmersiveUIMode()
        {
            resumeControls = ResumeControls.KeepVisible;
            hideOnFirstFrame = swipeHidden = isImmersiveUIMode = false;
            ShowChrome(true, .3f);
        }
        public void ToggleImmersiveUIMode() { if (isImmersiveUIMode) ExitImmersiveUIMode(); else EnterImmersiveUIMode(); }

        public void PeekTopbar(bool show, bool allowWhenSwipeHidden = false)
        {
            if (show && PlaybackControlsController.Instance?.IsHandLocked == true) return;
            if (settingsOverlay || !InMediaView || !isImmersiveUIMode || !groups[3] || ScreenToolsVisible) return;
            if (inFeed && ((swipeHidden && !allowWhenSwipeHidden) || (show && screenSwipeTracking))) return;
            if (!show) topBar?.videoProgressController?.CancelSliderInteraction();
            var bar = groups[3];
            bar.blocksRaycasts = bar.interactable = show;
            foreach (var ray in surfaces[3]) ray.enabled = show;
            float start = bar.alpha;
            topbarFade.Play(this, .15f, t => bar.alpha = Mathf.Lerp(start, show ? 1f : 0f, t));
        }

        internal void SetSettingsOverlay(bool open)
        {
            if (settingsOverlay == open) return;
            settingsOverlay = open;
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
            if (FieldDebug.PicoFieldTrace.Current != null)
                FieldDebug.FieldDebugRecorder.RecordCustomEvent("settings_overlay", new { open, ChromeVisible });
#endif
            EnvironmentDockButton.Instance?.ClosePopup();
            LoungeMusicDockButton.Instance?.ClosePopup();
            PlaybackControlsDockButton.Instance?.ClosePopup();
            if (open)
            {
#if ABPLAYER_PICO
                lastGazeScreenClickAt = float.NegativeInfinity;
#endif
                restoreChrome = ChromeVisible;
                CancelScreenSwipe();
                topBar?.CloseAllAdjustments();
                if (CatalogHomeView.Instance?.Drawer?.CommentsOpen == true) CatalogHomeView.Instance.Drawer.Close();
            }
            ShowChrome(!open && restoreChrome, 0f);
        }

        public void ShowChrome(bool visible, float duration)
        {
            bool handLocked = PlaybackControlsController.Instance?.IsHandLocked == true;
            visible &= !settingsOverlay && !handLocked && !SceneryOnly;
            ChromeVisible = visible;
            bool showBar = ScreenToolsVisible && (!comicViewing || comicTopBarVisible) &&
                (InMediaView || CatalogHomeView.Instance?.BrowserOpen != true);
            if (!showBar) topBar?.videoProgressController?.CancelSliderInteraction();
            topbarFade.Stop(this);
            var groupStarts = new float[groups.Length];
            var groupTargets = new float[groups.Length];
            for (int i = 0; i < groups.Length; i++)
            {
                if (!groups[i]) continue;
                bool hideLeftRail = (photoViewing || comicViewing) && chrome[i] == LeftTabPanelTransform;
                bool handle = handleFades.ContainsKey(groups[i]);
                bool itemVisible = chrome[i] == TopbarTransform ? showBar : visible && !hideLeftRail;
                groupStarts[i] = groups[i].alpha;
                groupTargets[i] = itemVisible ? 1f : 0f;
                groups[i].blocksRaycasts = groups[i].interactable = itemVisible;
                if (handle) FadeHandle(groups[i], !SceneryOnly && !handLocked && (itemVisible || (positionController && positionController.IsHoveredHandle(groups[i]))), duration);
                foreach (var ray in surfaces[i])
                    ray.enabled = !SceneryOnly && !settingsOverlay && !handLocked && (itemVisible || (handle && ray.transform == chrome[i]));
            }
            float from = ChromeAlpha;
            float target = visible ? 1f : 0f;
            // Drive TopBar alpha exclusively through topbarFade so PeekTopbar never races with ShowChrome fade.
            if (groups.Length > 3 && groups[3])
                topbarFade.Play(this, duration, t => groups[3].alpha = Mathf.Lerp(groupStarts[3], groupTargets[3], t));
            fade.Play(this, duration, t =>
            {
                ChromeAlpha = Mathf.Lerp(from, target, t);
                for (int i = 0; i < groups.Length; i++)
                {
                    if (i != 3 && groups[i] && !handleFades.ContainsKey(groups[i]))
                        groups[i].alpha = Mathf.Lerp(groupStarts[i], groupTargets[i], t);
                }
            });
        }

        internal void FadeHandle(CanvasGroup group, bool show, float duration = .15f)
        {
            if (!group || !handleFades.TryGetValue(group, out var tween)) return;
            float start = group.alpha;
            float target = show ? 1f : 0f;
            if (Mathf.Abs(start - target) <= 1e-4f)
            {
                tween.Stop(this);
                return;
            }
            float dur = PassthroughFrostedPanel.IsHeadMovingNow() ? 0f : duration;
            tween.Play(this, dur, t => group.alpha = Mathf.Lerp(start, target, t));
        }

        internal void RefreshHiddenHandles()
        {
            if (SceneryOnly || ChromeVisible || !positionController || WindowPassthroughController.IsInputCaptured || PlaybackControlsController.Instance?.IsHandLocked == true) return;
            foreach (var pair in handleFades)
                FadeHandle(pair.Key, positionController.IsHoveredHandle(pair.Key));
        }

        internal void OnHandLockChanged(bool locked)
        {
            if (locked)
            {
#if ABPLAYER_PICO
                lastGazeScreenClickAt = float.NegativeInfinity;
#endif
                CancelScreenSwipe();
                ResetTiltImmediate();
                EnterImmersiveUIMode();
            }
            else
            {
                ShowChrome(ChromeVisible, 0.15f);
            }
        }
    }
}
