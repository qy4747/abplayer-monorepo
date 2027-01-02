using Oculus.Interaction;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    [DefaultExecutionOrder(75)]
    public sealed class CatalogPlaybackTransition : MonoBehaviour
    {
        public enum Phase { Library, WaitingForFrame, Opening, Playing, Returning, Other }
        public Phase State { get; private set; } = Phase.Library;
        public float Blend { get; private set; }
        public RectTransform Shell { get; private set; }
        public RectTransform PlayControls { get; private set; }
        public RectTransform PhotoControls { get; private set; }
        public bool PhotoMode => photoMode;
        public bool HoldsLibrary => State==Phase.WaitingForFrame || State==Phase.Opening || State==Phase.Returning;
        internal float BrightnessBarHeight => playHeight;
        internal bool DrivesVideo => State==Phase.WaitingForFrame || State==Phase.Opening;
        internal bool DrivesBarSize => State!=Phase.Playing && State!=Phase.Other && !photoMode;
        internal const string BottomProgressKey = "ABPlayer.Pico.BottomProgress";
        bool bottomProgress;

        CatalogHomeView home;
        RectTransform libraryCanvas, barCanvas, browse, cancelLayer, cancelBox, backingFace;
        RectTransform bilibiliRetry;
        string retryTrack;
        Transform searchPanel, backing, progress;
        CanvasGroup libraryInk, backingInk, browserInk, playerInk, photoInk, progressInk, cancelInk;
        BrightnessController brightness;
        VideoProgressController timeline;
        RayInteractable libraryRay;
        MyVulkanSurfacePlugin decoder;
        VideoUIManager video;
        float pixelRatio, playHeight, position, videoTop, photoTop, comicTop, waitingElapsed;
        float waitStartAlpha = 1f, waitBrowseAlpha = 1f, waitCancelAlpha = 0f;
        float lastMorph = -1f, lastBarTargetH = -1f;
        int openReadyFrames;
        bool drawerOpen, hasStatus, hasBrightnessStatus, hasPhotoStatus, photoMode, comicMode, lastPhotoBarInitialized, lastPhotoBarBright, lastHadProgress, returningFromWait;
        GameObject still, stillBackdrop, stillEnvSkirt;
        Material stillMaterial, stillBackdropMaterial, stillEnvSkirtMaterial;
        RenderTexture stillTexture, stillBorderTexture;
        float stillInitialAlpha = 1f, stillStartCurve = 1f;

        static CanvasGroup Group(Transform t) => t.TryGetComponent<CanvasGroup>(out var group)
            ? group : t.gameObject.AddComponent<CanvasGroup>();

        internal RectTransform Initialize(CatalogHomeView owner,RectTransform canvas)
        {
            home=owner; libraryCanvas=canvas; searchPanel=canvas.parent;
            var space=searchPanel.parent;
            backing=space.Find("SharedBackgroundPanel");
            backingFace=backing.GetComponentInChildren<Image>(true).rectTransform;
            libraryInk=Group(home.MainRoot); backingInk=Group(backing.Find("Canvas"));
            libraryRay=searchPanel.GetComponent<RayInteractable>();
            barCanvas=(RectTransform)space.Find("TopBar/Canvas");
            Shell=(RectTransform)barCanvas.Find("Background");
            if(!Shell.TryGetComponent<RectMask2D>(out _)) Shell.gameObject.AddComponent<RectMask2D>();
            progress=barCanvas.parent.Find("VideoProgressBar");
            progressInk=Group(progress);
            space.GetComponent<SharedOVROverlayCanvas>().SetCatalogCanvases(
                canvas.GetComponent<Canvas>(),barCanvas.GetComponent<Canvas>(),progress.GetComponentInChildren<Canvas>(true));
            brightness=FindFirstObjectByType<BrightnessController>(FindObjectsInactive.Include);
            timeline=FindFirstObjectByType<VideoProgressController>(FindObjectsInactive.Include);
#if ABPLAYER_PICO
            bottomProgress = PlayerPrefs.GetInt(BottomProgressKey, 0) == 1;
#endif
            decoder=FindFirstObjectByType<MyVulkanSurfacePlugin>(FindObjectsInactive.Include);
            video=PlayerApp.GetVideoUIManager();
            playHeight=Shell.sizeDelta.y;
            pixelRatio=libraryCanvas.TransformVector(Vector3.right).magnitude/Shell.TransformVector(Vector3.right).magnitude;

            // One authored nine-slice and one PointableCanvas throughout. The two sets of
            // child controls cross-dissolve in sequence so controls never collide or overflow the morphing pill.
            int authored=Shell.childCount;
            PlayControls=Rect(Shell,"Playback controls"); Stretch(PlayControls);
            for(int i=0;i<authored;i++) Shell.GetChild(0).SetParent(PlayControls,false);
            playerInk=Group(PlayControls);
            PhotoControls=Rect(Shell,"Photo controls"); Stretch(PhotoControls);
            photoInk=Group(PhotoControls);
            photoInk.alpha=0f;
            photoInk.interactable=photoInk.blocksRaycasts=false;
            PhotoControls.gameObject.SetActive(false);
            browse=Rect(Shell,"Browse controls");
            browserInk=Group(browse);
            cancelLayer=Rect(Shell,"Pending playback");
            cancelInk=Group(cancelLayer);
            cancelBox=(RectTransform)PillButton(cancelLayer,"正在打开 · 取消",()=>PlayerApp.GetViewModel()?.NavigateBack(),home.Style,false,false,home.Style.labelSize).transform;
            CenterCancelBox();
            SetHeaderHeight(home.Style.onlineHeader);
            Sample();
            return browse;
        }

        void CenterCancelBox()
        {
            if(!cancelBox) return;
            cancelBox.anchorMin=cancelBox.anchorMax=cancelBox.pivot=new Vector2(.5f,.5f);
            cancelBox.anchoredPosition=Vector2.zero;
            cancelBox.sizeDelta=new Vector2(288f,54f);
        }

        internal void SetHeaderHeight(float height, float width = 0)
        {
            var size=new Vector2(width > 0 ? width : home.Style.panel.x,height);
            browse.sizeDelta=cancelLayer.sizeDelta=size;
            SyncBackingVisibility();
            // The reader uses the same native toolbar pixels as the photo viewer.
            float scale=comicMode ? 1f : pixelRatio;
            browse.localScale=cancelLayer.localScale=new Vector3(scale,scale,1);
            CenterCancelBox();
            lastMorph=-1f;
            if(DrivesBarSize) Layout(ShellMorph(position));
        }

        internal void SetCancelPosition(RectTransform target)
        {
            CenterCancelBox();
        }

        static float ShellMorph(float t) => Mathf.SmoothStep(0f,1f,Mathf.InverseLerp(.12f,.86f,t));

        void Layout(float morph)
        {
            float nativeWidth=brightness.brightnessMode ? BrightnessController.BrightnessModeTopBarWidth : brightness.GetExpandedTopBarWidth();
            Shell.sizeDelta=Vector2.Lerp(browse.sizeDelta*browse.localScale.x,new Vector2(nativeWidth,PlayerHeight),morph);
            SyncGeometry();
        }

        float PlayerHeight => brightness.brightnessMode
            ? playHeight + (hasBrightnessStatus ? home.Style.playerStatusHeight : 0f)
            : bottomProgress ? 58f : home.Style.playerBarHeight + (hasStatus ? home.Style.playerStatusHeight : 0f);
        float PhotoHeight => (brightness && brightness.brightnessMode ? playHeight : PhotoToolbar.BarHeight)
            + (hasPhotoStatus ? home.Style.playerStatusHeight : 0f);
        internal void ShowPlayerStatus(bool value)
        {
            if (hasStatus == value) return;
            hasStatus = value;
            if (bottomProgress) PlaceTimeline();
        }

        internal void SetBottomProgress(bool enabled)
        {
            if (bottomProgress == enabled) return;
            timeline.CancelSliderInteraction();
            bottomProgress = enabled;
            lastMorph = -1f;
            if (State == Phase.Playing) Layout(1f);
        }
        internal void ShowBrightnessStatus(bool value) => hasBrightnessStatus=value;
        internal void ShowPhotoStatus(bool value) => hasPhotoStatus=value;

        float timelineEndInset;
        internal void SetTimelineEndInset(float inset)
        {
            if (timelineEndInset == inset) return;
            timelineEndInset = inset;
            lastMorph = -1f;
            // External launches can bind the buttons after the bar has reached its final size.
            if (State == Phase.Playing) PlaceTimeline();
        }

        void SyncGeometry()
        {
            barCanvas.sizeDelta=Vector2.Scale(Shell.sizeDelta,Shell.localScale);
            PlaceBar();
            var hit=brightness.topbarBoxCollider;
            hit.size=new Vector3(barCanvas.rect.width,barCanvas.rect.height,hit.size.z);
            PlaceTimeline();
        }

        void PlaceTimeline()
        {
            if (photoMode || progressInk.alpha <= 0 || brightness.brightnessMode) return;
            // Clear the corner grips (31 + 150 mm), including on narrow portrait screens.
            float extra = hasStatus ? home.Style.playerStatusHeight : 0f;
            Vector3? below = bottomProgress ? libraryCanvas.TransformPoint(new Vector3(0,
                -(videoTop > 0 ? videoTop : libraryCanvas.rect.height * .5f) - 238f - extra * .5f / pixelRatio)) : null;
            timeline.PlaceInToolbar(Shell, home.Style.playerTimelineInset, home.Style.playerBarHeight - 19,
                timelineEndInset, below, extra);
        }

        internal void SetVideoHeight(float height)
        {
            videoTop=height*.5f/libraryCanvas.localScale.y;
            if(State==Phase.Playing)
            {
                PlaceBar();
                if (bottomProgress) PlaceTimeline();
            }
        }

        internal void SetPhotoHeight(float height)
        {
            photoTop=height*.5f/libraryCanvas.localScale.y;
            if(photoMode) PlaceBar();
        }

        internal void SetComicHeight(float height)
        {
            comicTop=height*.5f/libraryCanvas.localScale.y;
            if(comicMode) PlaceBar();
        }

        void PlaceBar()
        {
            var top=libraryCanvas.rect;
            float lift=photoMode
                ? Mathf.Max(0,photoTop-top.yMax)
                : comicMode
                    ? Mathf.Max(0,comicTop-top.yMax)
                    : Mathf.Max(0,videoTop-top.yMax)*ShellMorph(position);
            var bottom=libraryCanvas.TransformPoint(new Vector3(top.center.x,top.yMax+home.Style.toolbarGap+lift));
            var center=bottom+barCanvas.TransformVector(Vector3.up*(barCanvas.rect.height*.5f));
            barCanvas.parent.position+=center-barCanvas.position;
        }

        internal void SetComicMode(bool active)
        {
            if (comicMode == active) return;
            comicMode = active;
            if (!active) comicTop = 0f;
            SyncBackingVisibility();
            Sample();
            if (!active && barCanvas && libraryCanvas) PlaceBar();
        }

        internal void SetPhotoMode(bool active)
        {
            if(photoMode==active) return;
            photoMode=active;
            if(!active)
            {
                hasPhotoStatus=false;
                photoTop=0f;
                lastPhotoBarInitialized=false;
                if(brightness && brightness.brightnessMode) brightness.ToggleBrightnessMode();
                if(PhotoControls) PhotoControls.gameObject.SetActive(false);
                if(photoInk)
                {
                    photoInk.alpha=0f;
                    photoInk.interactable=photoInk.blocksRaycasts=false;
                }
                if(searchPanel && State==Phase.Library) searchPanel.gameObject.SetActive(true);
                lastMorph=-1f;
                SyncBackingVisibility();
                Sample();
                return;
            }
            if(searchPanel && (!home || !home.transform.IsChildOf(searchPanel)))
                searchPanel.gameObject.SetActive(false);
            if(browse) browse.gameObject.SetActive(false);
            if(cancelLayer) cancelLayer.gameObject.SetActive(false);
            if(progress) progress.gameObject.SetActive(false);
            if(libraryInk)
            {
                libraryInk.alpha=0f;
                libraryInk.interactable=libraryInk.blocksRaycasts=false;
            }
            if(browserInk)
            {
                browserInk.alpha=0f;
                browserInk.interactable=browserInk.blocksRaycasts=false;
            }
            if(libraryRay) libraryRay.enabled=false;
            if(progressInk)
            {
                progressInk.alpha=0f;
                progressInk.interactable=progressInk.blocksRaycasts=false;
            }
            lastPhotoBarInitialized=false;
            SyncBackingVisibility();
            SyncPhotoBarState(forceSize: true);
        }

        void SyncPhotoBarState(bool forceSize)
        {
            bool bright=brightness && brightness.brightnessMode;
            if(forceSize || !lastPhotoBarInitialized || bright!=lastPhotoBarBright)
            {
                lastPhotoBarInitialized=true;
                lastPhotoBarBright=bright;
                if(PhotoControls)
                {
                    bool showPhoto=!bright;
                    if(PhotoControls.gameObject.activeSelf!=showPhoto) PhotoControls.gameObject.SetActive(showPhoto);
                    if(photoInk)
                    {
                        photoInk.alpha=showPhoto ? 1f : 0f;
                        photoInk.interactable=photoInk.blocksRaycasts=showPhoto;
                    }
                }
                if(PlayControls)
                {
                    if(PlayControls.gameObject.activeSelf!=bright) PlayControls.gameObject.SetActive(bright);
                    if(playerInk)
                    {
                        playerInk.alpha=bright ? 1f : 0f;
                        playerInk.interactable=playerInk.blocksRaycasts=bright;
                    }
                }
                if(progress && progress.gameObject.activeSelf) progress.gameObject.SetActive(false);
                if(progressInk)
                {
                    progressInk.alpha=0f;
                    progressInk.interactable=progressInk.blocksRaycasts=false;
                }
            }

            float targetH=PhotoHeight;
            var size=Shell.sizeDelta;
            if(forceSize)
                size.x=bright ? BrightnessController.BrightnessModeTopBarWidth : brightness.GetExpandedTopBarWidth();
            size.y=targetH;
            if(forceSize || Shell.sizeDelta!=size || barCanvas.sizeDelta!=Vector2.Scale(size,Shell.localScale))
            {
                Shell.sizeDelta=size;
                SyncGeometry();
            }
        }

        internal bool Navigate(ViewModel.PlayerViewType target,ViewModel.PlayerViewType? from)
        {
            HideBilibiliRetry();
            const ViewModel.PlayerViewType library=ViewModel.PlayerViewType.Search, feed=ViewModel.PlayerViewType.FeedStream;
            if(target!=library && comicMode) { comicMode=false; comicTop=0f; }
            if(target!=library && photoMode)
            {
                photoMode=false;
                hasPhotoStatus=false;
                photoTop=0f;
                lastPhotoBarInitialized=false;
                if(brightness && brightness.brightnessMode) brightness.ToggleBrightnessMode();
                if(PhotoControls) PhotoControls.gameObject.SetActive(false);
                if(photoInk) { photoInk.alpha=0f; photoInk.interactable=photoInk.blocksRaycasts=false; }
            }
            bool crossing=(target==feed && from==library) || (target==library && from==feed);
            if(target==feed && from==library)
            {
                var topBar = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
                topBar?.CloseAllAdjustments();
                EnvironmentDockButton.Instance?.ClosePopup();
                LoungeMusicDockButton.Instance?.ClosePopup();
                ReleaseStill();
                State=Phase.WaitingForFrame;
                position=0;
                waitingElapsed=0;
                waitStartAlpha=1f;
                waitBrowseAlpha=1f;
                waitCancelAlpha=0f;
                returningFromWait=false;
                openReadyFrames=0;
            }
            else if(target==library && from==feed)
            {
                if(brightness.brightnessMode) brightness.ToggleBrightnessMode();
                var topBar = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
                topBar?.CloseAllAdjustments();
                bool wasPano=decoder && decoder.IsPanoMode.Value;
                openReadyFrames=0;
                if(wasPano)
                {
                    // Exiting 180/360 pano playback returns directly to the catalog selection page without flashing flat preview.
                    ReleaseStill();
                    video?.SetHandoffOpacity(0f);
                    State=Phase.Library;
                    position=0;
                    returningFromWait=false;
                    home.MainRoot.localScale=Vector3.one;
                    browse.localScale=cancelLayer.localScale=new Vector3(pixelRatio,pixelRatio,1);
                    searchPanel.gameObject.SetActive(true);
                    SyncBackingVisibility();
                    SetInputs();
                }
                else if(State==Phase.WaitingForFrame && libraryInk && libraryInk.alpha<0.98f)
                {
                    // Reverse the wait fade-out cleanly without touching playback bar width or flashing playback controls.
                    waitStartAlpha=libraryInk.alpha;
                    waitBrowseAlpha=browserInk.alpha;
                    waitCancelAlpha=cancelInk ? cancelInk.alpha : 0f;
                    returningFromWait=true;
                    position=Mathf.Clamp01(1f-libraryInk.alpha);
                    waitingElapsed=0;
                    State=Phase.Returning;
                }
                else
                {
                    returningFromWait=false;
                    State=position>0 ? Phase.Returning : Phase.Library;
                }
            }
            else
            {
                State=target==feed ? Phase.Playing : target==library ? Phase.Library : Phase.Other;
                position=target==feed ? 1 : 0;
                waitingElapsed=0;
                returningFromWait=false;
                openReadyFrames=0;
                ReleaseStill();
            }
            Sample();
            return crossing;
        }

        void ShowBilibiliRetry()
        {
            if (retryTrack == decoder.CurrentTrackId) return;
            // With no frame the usual controller tap cannot reveal hidden playback controls.
            var ui = UIController.GetInstance();
            if (ui && ui.isImmersiveUIMode) ui.ExitImmersiveUIMode();
            if (!bilibiliRetry)
            {
                var style = home.Style;
                bilibiliRetry = Rect(Shell, "Bilibili playback retry");
                bilibiliRetry.sizeDelta = new Vector2(790f, 64f);
                var message = PanelText(bilibiliRetry, "Reason", "B站读取失败，试用海外兼容模式？", 21, style.ink, true);
                Box(message.rectTransform, 0, 2, 385, 32);
                var hint = PanelText(bilibiliRetry, "Remember", "播放成功后自动记住，可在设置中关闭", 17, style.muted, true);
                Box(hint.rectTransform, 0, 34, 385, 26);
                var retry = PillButton(bilibiliRetry, "切换并重试", () =>
                {
                    if (decoder && retryTrack == decoder.CurrentTrackId)
                        PlayerApp.GetVideoPlayerManager()?.RetryBilibiliCompatibility();
                }, style, true);
                Box((RectTransform)retry.transform, 401, 5, 216, 54);
                var back = PillButton(bilibiliRetry, "返回", () => PlayerApp.GetViewModel()?.NavigateBack(), style);
                Box((RectTransform)back.transform, 635, 5, 155, 54);
            }
            if (State == Phase.WaitingForFrame)
            {
                waitingElapsed = .46f;
                Sample();
            }
            retryTrack = decoder.CurrentTrackId;
            float scale = Mathf.Min(1f, Mathf.Min(Shell.rect.width / 840f, Shell.rect.height / 72f));
            bilibiliRetry.localScale = new Vector3(scale, scale, 1);
            bilibiliRetry.gameObject.SetActive(true);
            cancelLayer.gameObject.SetActive(false);
            playerInk.alpha = progressInk.alpha = 0;
            SetInputs();
        }

        void HideBilibiliRetry()
        {
            if (retryTrack == null) return;
            retryTrack = null;
            bilibiliRetry.gameObject.SetActive(false);
            Sample();
        }

        void LateUpdate()
        {
            if ((DrivesVideo || State == Phase.Playing) && decoder && decoder.PlaybackError != null &&
                PlayerApp.GetVideoPlayerManager()?.CanOfferBilibiliCompatibility == true)
            {
                if (!settingsOverlay) ShowBilibiliRetry();
                return;
            }
            HideBilibiliRetry();
            if(photoMode && State==Phase.Library)
            {
                SyncPhotoBarState(forceSize: false);
                return;
            }
            if(State==Phase.Playing)
            {
                var size=Shell.sizeDelta;
                size.y=PlayerHeight;
                if(Shell.sizeDelta!=size || barCanvas.sizeDelta!=Vector2.Scale(size,Shell.localScale))
                {
                    Shell.sizeDelta=size;
                    SyncGeometry();
                }
                return;
            }
            float dt=Mathf.Min(Time.unscaledDeltaTime,1f/30f);
            if(DrivesVideo)
            {
                var mgr=PlayerApp.GetVideoPlayerManager();
                bool terminalError=mgr ? mgr.HasTerminalPlaybackError : !string.IsNullOrEmpty(decoder.PlaybackError);
                if(terminalError)
                {
                    string reason=decoder.PlaybackError;
                    PlayerApp.GetViewModel().NavigateBack();
                    home.Feedback(reason);
                    return;
                }
                if(!decoder.HasFrame || decoder.resumeTransitionActive)
                {
                    openReadyFrames=0;
                    // Dissolve the library completely out right on click (0.32s) so any
                    // network/decoder wait feels like a clean theater fade-out, then reveal
                    // the cancel pill after 0.24s so instant local hits never flash it.
                    if(waitingElapsed<.46f) { waitingElapsed+=dt; Sample(); }
                    return;
                }
                // Let the first decoded texture & Relighted lighting shaders settle for 1 frame before morphing the shared canvas.
                if(State==Phase.WaitingForFrame && openReadyFrames++<1) return;
                if(State==Phase.WaitingForFrame)
                {
                    var pano=PlayerApp.GetPanoModeController();
                    bool autoPano=decoder && decoder.Projection!=MyVulkanSurfacePlugin.VideoProjection.Flat
                        && (mgr==null || !mgr.PreferFlatPreviewForCurrentFeed) && pano!=null;
                    if(autoPano)
                    {
                        position=1f;
                        State=Phase.Playing;
                        home.MainRoot.localScale=Vector3.one;
                        PlayControls.localScale=Vector3.one;
                        Sample();
                        if(searchPanel) searchPanel.gameObject.SetActive(false);
                        if(backing) backing.gameObject.SetActive(settingsOverlay);
                        SetInputs();
                        if(video) video.SetHandoffOpacity(1f);
                        if(!decoder.IsPanoMode.Value) pano.EnterPanoMode();
                        return;
                    }
                    waitStartAlpha=libraryInk.alpha;
                    waitBrowseAlpha=browserInk.alpha;
                    waitCancelAlpha=cancelInk ? cancelInk.alpha : 0f;
                    State=Phase.Opening;
                }
            }
            bool opening=State==Phase.Opening;
            if(!opening && State!=Phase.Returning) return;
            float seconds=opening ? home.Style.openPlaybackSeconds : home.Style.returnToCatalogSeconds;
            position=Mathf.MoveTowards(position,opening?1f:0f,dt/Mathf.Max(.01f,seconds));
            Sample();
            if(opening && position>=1)
            {
                State=Phase.Playing;
                home.MainRoot.localScale=Vector3.one;
                PlayControls.localScale=Vector3.one;
                searchPanel.gameObject.SetActive(false);
                backing.gameObject.SetActive(settingsOverlay);
                SetInputs();
            }
            else if(!opening && position<=0)
            {
                State=Phase.Library;
                returningFromWait=false;
                home.MainRoot.localScale=Vector3.one;
                browse.localScale=cancelLayer.localScale=new Vector3(pixelRatio,pixelRatio,1);
                ReleaseStill();
                SetInputs();
            }
        }

        internal void SetDrawerOpen(bool open)
        {
            drawerOpen=open;
            SetInputs();
        }

        bool settingsOverlay;

        internal void SyncBackingVisibility()
        {
            if (!backing) return;
            bool catalog = (State == Phase.Library && !photoMode && !comicMode) || HoldsLibrary;
            // A track change rebuilds the library toolbar even while the music stage hides it.
            bool visible = (settingsOverlay || State == Phase.Other || catalog) &&
                !LoungeMusicStage.IsActive && PlayerApp.GetUIController()?.SceneryOnly != true;
            // The library and settings share a single glass face, including both ends of a handoff.
            backingFace.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal,
                catalog && !settingsOverlay ? home.PanelWidth : home.Style.panel.x);
            backing.gameObject.SetActive(visible);
            if (backingInk)
                backingInk.alpha = settingsOverlay ? 1f : (State == Phase.Library && (photoMode || comicMode) ? 0f : libraryInk.alpha);
        }

        internal void SetSettingsOverlay(bool open)
        {
            settingsOverlay = open;
            if (open) HideBilibiliRetry();
            SyncBackingVisibility();
            SetInputs();
        }

        void SetInputs()
        {
            if(photoMode)
            {
                SyncPhotoBarState(forceSize: false);
                return;
            }
            bool browsing=State==Phase.Library && !drawerOpen;
            bool browsingGrid=browsing && !comicMode;
            libraryInk.interactable=libraryInk.blocksRaycasts=browsingGrid;
            browserInk.interactable=browserInk.blocksRaycasts=browsing;
            libraryRay.enabled=browsingGrid;
            bool playing=!drawerOpen && retryTrack == null && !settingsOverlay && (State==Phase.Playing || (State==Phase.Opening && position>=.88f));
            playerInk.interactable=playerInk.blocksRaycasts=playing;
            progressInk.interactable=progressInk.blocksRaycasts=playing;
        }

        internal float CurrentVideoOpacity() =>
            State==Phase.Opening ? Mathf.SmoothStep(0f,1f,Mathf.InverseLerp(0f,.85f,position))
            : State==Phase.WaitingForFrame ? 0f : Blend;

        void Sample()
        {
            if(photoMode && State==Phase.Library)
            {
                SyncBackingVisibility();
                SyncPhotoBarState(forceSize: false);
                return;
            }
            float t=Mathf.Clamp01(position);
            Blend=returningFromWait ? 0f : Mathf.SmoothStep(0f,1f,t);
            float morph=returningFromWait ? 0f : ShellMorph(t);

            // 1. Clean theatrical dissolve without scaling MainRoot (avoids 2048x1536 MSAA rebuilds):
            //    - WaitingForFrame: dissolve library & frosted backing cleanly to 0 over 0.32s immediately on click.
            //    - Opening: finish any remaining library tail smoothly (for instant local/cached hits) while the
            //      decoded video + ambient glow fade in gracefully over 0.53s (0..0.85 of 0.62s).
            //    - Returning: cross-dissolve the captured video still smoothly back into the library
            //      (or reverse the wait fade without touching playback controls if canceled before first frame).
            float waitEase=State==Phase.WaitingForFrame ? Mathf.SmoothStep(0f,1f,Mathf.Clamp01(waitingElapsed/.32f)) : 1f;
            float cancelEase=State==Phase.WaitingForFrame ? Mathf.SmoothStep(0f,1f,Mathf.Clamp01((waitingElapsed-.24f)/.18f)) : 0f;
            float panelAlpha;
            if(State==Phase.WaitingForFrame) panelAlpha=1f-waitEase;
            else if(State==Phase.Opening) panelAlpha=Mathf.Lerp(waitStartAlpha,0f,Mathf.SmoothStep(0f,1f,Mathf.InverseLerp(0f,.35f,t)));
            else if(State==Phase.Returning && returningFromWait) panelAlpha=Mathf.Lerp(1f,waitStartAlpha,Mathf.SmoothStep(0f,1f,t));
            else if(State==Phase.Returning) panelAlpha=1f-Mathf.SmoothStep(0f,1f,Mathf.InverseLerp(.12f,.86f,t));
            else panelAlpha=1f-Blend;
            libraryInk.alpha=(State==Phase.Library && comicMode) ? 0f : panelAlpha;
            backingInk.alpha=settingsOverlay ? 1f : (State==Phase.Library && (photoMode || comicMode) ? 0f : panelAlpha);

            // 2. Choreographed TopBar dissolve (pure alpha cross-dissolve, no text-mesh scale churn):
            //    Browse controls fade cleanly out during wait (0.22s) before the pill narrows;
            //    Playback controls + progress bar fade in gracefully (0.45..0.95) alongside the emerging video.
            float browseAlpha;
            if(State==Phase.WaitingForFrame) browseAlpha=1f-Mathf.SmoothStep(0f,1f,Mathf.Clamp01(waitingElapsed/.22f));
            else if(State==Phase.Opening) browseAlpha=Mathf.Lerp(waitBrowseAlpha,0f,Mathf.SmoothStep(0f,1f,Mathf.InverseLerp(0f,.24f,t)));
            else if(State==Phase.Returning && returningFromWait) browseAlpha=Mathf.Lerp(1f,waitBrowseAlpha,Mathf.SmoothStep(0f,1f,t));
            else browseAlpha=1f-Mathf.SmoothStep(0f,1f,Mathf.InverseLerp(0f,.28f,t));
            float playAlpha=returningFromWait ? 0f : Mathf.SmoothStep(0f,1f,Mathf.InverseLerp(.45f,.95f,t));

            browserInk.alpha=browseAlpha;
            if(State==Phase.WaitingForFrame) cancelInk.alpha=cancelEase;
            else if(State==Phase.Opening) cancelInk.alpha=Mathf.Lerp(waitCancelAlpha,0f,Mathf.SmoothStep(0f,1f,Mathf.InverseLerp(0f,.25f,t)));
            else if(State==Phase.Returning && returningFromWait) cancelInk.alpha=Mathf.Lerp(0f,waitCancelAlpha,Mathf.SmoothStep(0f,1f,t));
            else cancelInk.alpha=0f;
            playerInk.alpha=playAlpha;
            progressInk.alpha=playAlpha;

            bool showBrowse=browseAlpha>.001f;
            bool showPlay=playAlpha>.001f;
            bool keepPlayActive=showPlay || State==Phase.Opening || State==Phase.Playing;
            if(browse.gameObject.activeSelf!=showBrowse) browse.gameObject.SetActive(showBrowse);
            if(PlayControls.gameObject.activeSelf!=keepPlayActive) PlayControls.gameObject.SetActive(keepPlayActive);
            if(progress.gameObject.activeSelf!=showPlay) progress.gameObject.SetActive(showPlay);

            bool pending=DrivesVideo;
            bool showCancel=State==Phase.WaitingForFrame || ((pending || returningFromWait) && cancelInk.alpha>.001f);
            if(cancelLayer.gameObject.activeSelf!=showCancel) cancelLayer.gameObject.SetActive(showCancel);
            cancelInk.blocksRaycasts=cancelInk.interactable=State==Phase.WaitingForFrame || (pending && cancelInk.alpha>.15f);

            if(DrivesVideo && video) video.SetHandoffOpacity(CurrentVideoOpacity());
            if(stillMaterial || stillBackdropMaterial || stillEnvSkirtMaterial)
            {
                float stillCurve = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(.12f, .76f, t));
                float stillAlpha = ComputeReturnStillAlpha(stillInitialAlpha, stillStartCurve, stillCurve);
                if(stillMaterial) stillMaterial.SetFloat("_ResolutionPaywallAlpha", stillAlpha);
                if(stillBackdropMaterial) stillBackdropMaterial.SetFloat("_ResolutionPaywallAlpha", stillAlpha);
                if(stillEnvSkirtMaterial) stillEnvSkirtMaterial.SetFloat("_HoleAlpha", stillAlpha);
            }

            float targetH=PlayerHeight;
            bool hasProgress=progressInk.alpha>0 && !brightness.brightnessMode;
            if(!Mathf.Approximately(morph,lastMorph) || !Mathf.Approximately(targetH,lastBarTargetH) || hasProgress!=lastHadProgress)
            {
                lastMorph=morph; lastBarTargetH=targetH; lastHadProgress=hasProgress;
                Layout(morph);
            }
            SetInputs();
        }

        public static float ComputeReturnStillAlpha(float initialVisualAlpha, float startCurve, float currentCurve)
        {
            float start = Mathf.Clamp01(initialVisualAlpha);
            if (start <= 0.0001f || currentCurve <= 0f) return 0f;
            float norm = startCurve > 0.0005f ? Mathf.Clamp01(currentCurve / startCurve) : Mathf.Clamp01(currentCurve);
            return start * norm;
        }

        public static void ApplyReturnFrameCornerAndFeather(
            Material mat,
            Vector3 localScale,
            bool featherEnabled,
            bool virtualEnv,
            bool outwardFeatherPref,
            float rawImm,
            float slider,
            float relight,
            float extIntensity)
        {
            if (!mat) return;
            EnvironmentScreenHole.ComputeFlatFeatherMetrics(localScale, featherEnabled, virtualEnv,
                outwardFeatherPref, relight, extIntensity, out float aspect, out float targetCornerNorm,
                out float targetFeatherNorm);
            if (mat.HasProperty("_PhotoFeather")) mat.SetFloat("_PhotoFeather", 1f);
            if (mat.HasProperty("_ScreenAspect")) mat.SetFloat("_ScreenAspect", aspect);
            if (mat.HasProperty("_CornerRNorm")) mat.SetFloat("_CornerRNorm", targetCornerNorm);
            if (mat.HasProperty("_FeatherWidth")) mat.SetFloat("_FeatherWidth", targetFeatherNorm);
            if (mat.HasProperty("_Immersive")) mat.SetFloat("_Immersive", virtualEnv ? 0f : Mathf.Clamp01(rawImm));
            if (mat.HasProperty("_SliderValue")) mat.SetFloat("_SliderValue", Mathf.Clamp01(slider));
            if (mat.HasProperty("_RelightBlend")) mat.SetFloat("_RelightBlend", Mathf.Clamp01(relight));
            if (mat.HasProperty("_OutwardFeatherMode")) mat.SetFloat("_OutwardFeatherMode", (featherEnabled && outwardFeatherPref) ? 1f : 0f);
            if (mat.HasProperty("_VirtualEnvFeather")) mat.SetFloat("_VirtualEnvFeather", virtualEnv ? 1f : 0f);
        }

        // Copy the last decoded image on the GPU before StopSession releases the decoder.
        // The return dissolve can finish while audio, network and both tracks are stopped.
        internal void CaptureReturnFrame(MyVulkanSurfacePlugin source)
        {
            ReleaseStill();
            if(FixedVenueAdapter.Current || Blend<=0 || !source || !source.HasFrame || !source.VideoTexture || source.IsPanoMode.Value ||
                PlayerApp.GetViewModel()?.CurrentView.Value?.ViewType!=ViewModel.PlayerViewType.Search) return;
            float liveAlpha = Mathf.Clamp01(Relighted.GetCurrentFlatVideoVisualAlpha());
            float startCurve = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(.12f, .76f, Mathf.Clamp01(position)));
            if(liveAlpha <= 0.001f || startCurve <= 0.001f) return;
            var screen=Relighted.GetScreenTransform();
            var material=Relighted.GetSpaitalVideoMaterial();
            if(!screen || !material || !screen.TryGetComponent<MeshFilter>(out var mesh)) return;
            stillInitialAlpha = liveAlpha;
            stillStartCurve = startCurve;
            var tex=source.VideoTexture;
            bool androidRawGamma = Application.platform == RuntimePlatform.Android;
            stillTexture=RenderTexture.GetTemporary(tex.width,tex.height,0,RenderTextureFormat.ARGB32,
                androidRawGamma ? RenderTextureReadWrite.Linear : RenderTextureReadWrite.Default);
            stillTexture.filterMode=FilterMode.Bilinear;
            var previous=RenderTexture.active;
            try {Graphics.Blit(tex,stillTexture);}
            finally {RenderTexture.active=previous;}
            stillMaterial=new Material(material){mainTexture=stillTexture,renderQueue=2990,hideFlags=HideFlags.DontSave};
            OnDeviceDepthController.ResetScreenMaterialTo2D(stillMaterial);
            var sync = Relighted.GetSyncShaderVariable();
            var glow = Relighted.GetSptialVideoGlowingMaterial();
            bool featherEnabled = Relighted.IsVideoFeatherEnabled();
            bool virtualEnv = VirtualEnvironmentManager.IsVirtualEnvironmentEffectivelyVisible;
            bool outwardPref = Relighted.GetOutwardFeatherMode();
            float rawImm = sync ? Mathf.Clamp01(sync.CurrentImmersive) : (glow ? glow.GetFloat("_Immersive") : 0f);
            float slider = glow ? glow.GetFloat("_SliderValue") : 0.61146724f;
            float relight = sync ? Mathf.Clamp01(sync.CurrentRelightBlend) : (glow ? glow.GetFloat("_RelightBlend") : 0f);
            float extIntensity = Relighted.GetExternalIntensity();
            ApplyReturnFrameCornerAndFeather(
                stillMaterial, screen.localScale,
                featherEnabled, virtualEnv, outwardPref,
                rawImm, slider, relight, extIntensity);
            if(stillMaterial.HasProperty("_SourceIsGamma")) stillMaterial.SetFloat("_SourceIsGamma",androidRawGamma ? 1f : 0f);
            stillMaterial.SetFloat("_ResolutionPaywallAlpha",stillInitialAlpha);
            still=new GameObject("Returning video frame"){hideFlags=HideFlags.DontSave,layer=screen.gameObject.layer};
            still.transform.SetParent(searchPanel.parent,false);
            still.transform.SetPositionAndRotation(screen.position+screen.forward*.002f,screen.rotation);
            still.transform.localScale=screen.localScale;
            still.AddComponent<MeshFilter>().sharedMesh=mesh.sharedMesh;
            still.AddComponent<MeshRenderer>().sharedMaterial=stillMaterial;

            // Freeze the companion ambient glow / outward skirt so return dissolves match live playback seamlessly.
            var filteredTex = featherEnabled ? Relighted.GetFilteredSmooth32Texture() : null;
            if (featherEnabled && filteredTex != null)
            {
                var envMgr = VirtualEnvironmentManager.Instance;
                bool allowEnvHalo = virtualEnv && envMgr != null && envMgr.FilmLinkEnabled;
                bool wantPassthroughBackdrop = !virtualEnv && glow != null;
                var skirtShader = (virtualEnv && (outwardPref || allowEnvHalo))
                    ? Resources.Load<Shader>("Shaders/ABPlayerPhotoEnvironmentSkirt") : null;
                bool wantEnvSkirt = skirtShader != null;
                if (wantPassthroughBackdrop || wantEnvSkirt)
                {
                    stillBorderTexture = RenderTexture.GetTemporary(
                        filteredTex.width, filteredTex.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                    stillBorderTexture.filterMode = FilterMode.Bilinear;
                    var prevRt = RenderTexture.active;
                    try { Graphics.Blit(filteredTex, stillBorderTexture); }
                    finally { RenderTexture.active = prevRt; }

                    if (wantPassthroughBackdrop)
                    {
                        stillBackdropMaterial = new Material(glow) { hideFlags = HideFlags.DontSave };
                        stillBackdropMaterial.SetTexture("_FilteredSmooth32Tex", stillBorderTexture);
                        stillBackdropMaterial.SetFloat("_ResolutionPaywallAlpha", stillInitialAlpha);
                        stillBackdrop = new GameObject("Returning video backdrop") { hideFlags = HideFlags.DontSave, layer = screen.gameObject.layer };
                        stillBackdrop.transform.SetParent(searchPanel.parent, false);
                        stillBackdrop.transform.SetPositionAndRotation(screen.position + screen.forward * .004f, screen.rotation);
                        stillBackdrop.transform.localScale = new Vector3(60f, 60f, 1f);
                        stillBackdrop.AddComponent<MeshFilter>().sharedMesh = mesh.sharedMesh;
                        var br = stillBackdrop.AddComponent<MeshRenderer>();
                        br.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                        br.receiveShadows = false;
                        br.sharedMaterial = stillBackdropMaterial;
                    }
                    else if (wantEnvSkirt)
                    {
                        {
                            float localW = Mathf.Max(0.002f, Mathf.Abs(screen.localScale.x));
                            float localH = Mathf.Max(0.002f, Mathf.Abs(screen.localScale.y));
                            float skirtAspect = Mathf.Max(0.005f, localW / localH);
                            float pad = localH * EnvironmentScreenHole.HaloPadRatio;
                            float padScaleX = (localW + 2f * pad) / localW;
                            float padScaleY = (localH + 2f * pad) / localH;
                            EnvironmentScreenHole.ComputeHoleFeatherMetrics(
                                localH, skirtAspect, relight, extIntensity, featherEnabled, outwardPref,
                                out float sCorner, out float sFeather, out bool sOutward);
                            float dim = 1f - Mathf.Clamp01(extIntensity);
                            float glowStrength = allowEnvHalo
                                ? Mathf.Lerp(0.06f, 0.16f, relight) * Mathf.Lerp(0.75f, 1.10f, dim)
                                : 0f;
                            stillEnvSkirtMaterial = new Material(skirtShader) { hideFlags = HideFlags.DontSave };
                            stillEnvSkirtMaterial.SetTexture("_FilteredSmooth32Tex", stillBorderTexture);
                            stillEnvSkirtMaterial.SetFloat("_ScreenAspect", skirtAspect);
                            stillEnvSkirtMaterial.SetVector("_QuadScale", new Vector4(padScaleX, padScaleY, 0f, 0f));
                            stillEnvSkirtMaterial.SetFloat("_CornerRNorm", sCorner);
                            stillEnvSkirtMaterial.SetFloat("_FeatherWidth", sFeather);
                            stillEnvSkirtMaterial.SetFloat("_OutwardPad", sOutward ? 1f : 0f);
                            stillEnvSkirtMaterial.SetFloat("_HoleAlpha", stillInitialAlpha);
                            stillEnvSkirtMaterial.SetFloat("_GlowStrength", glowStrength);
                            stillEnvSkirtMaterial.SetFloat("_GlowReach", Mathf.Lerp(0.34f, 0.54f, relight));
                            stillEnvSkirt = new GameObject("Returning video env skirt") { hideFlags = HideFlags.DontSave, layer = screen.gameObject.layer };
                            stillEnvSkirt.transform.SetParent(searchPanel.parent, false);
                            stillEnvSkirt.transform.SetPositionAndRotation(screen.position + screen.forward * .004f, screen.rotation);
                            stillEnvSkirt.transform.localScale = new Vector3(screen.localScale.x * padScaleX, screen.localScale.y * padScaleY, screen.localScale.z);
                            stillEnvSkirt.AddComponent<MeshFilter>().sharedMesh = mesh.sharedMesh;
                            var sr = stillEnvSkirt.AddComponent<MeshRenderer>();
                            sr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                            sr.receiveShadows = false;
                            sr.sharedMaterial = stillEnvSkirtMaterial;
                        }
                    }
                }
            }
        }

        void ReleaseStill()
        {
            if(still) {still.SetActive(false); Destroy(still); still=null;}
            if(stillMaterial) {Destroy(stillMaterial); stillMaterial=null;}
            if(stillBackdrop) {stillBackdrop.SetActive(false); Destroy(stillBackdrop); stillBackdrop=null;}
            if(stillBackdropMaterial) {Destroy(stillBackdropMaterial); stillBackdropMaterial=null;}
            if(stillEnvSkirt) {stillEnvSkirt.SetActive(false); Destroy(stillEnvSkirt); stillEnvSkirt=null;}
            if(stillEnvSkirtMaterial) {Destroy(stillEnvSkirtMaterial); stillEnvSkirtMaterial=null;}
            if(stillTexture) {RenderTexture.ReleaseTemporary(stillTexture); stillTexture=null;}
            if(stillBorderTexture) {RenderTexture.ReleaseTemporary(stillBorderTexture); stillBorderTexture=null;}
            stillInitialAlpha = 1f;
            stillStartCurve = 1f;
        }

        void OnDestroy()=>ReleaseStill();
    }
}
