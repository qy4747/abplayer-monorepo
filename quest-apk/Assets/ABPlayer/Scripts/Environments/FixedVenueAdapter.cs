using ABPlayer.Interaction;
using UnityEngine;

namespace ABPlayer
{
    // The floating player still owns the decoder, material and user preferences.
    // Only the destination quad and the control layout belong to the seat.
    public sealed class FixedVenueAdapter : VirtualEnvironmentAdapter
    {
        public const float EyeHeight = 1.25f;
        public const float Width = 4.32f, Height = 2.43f, Distance = 4.05f, CenterY = 1.81f;
        // The window is at the viewer's table. Only the exterior and its display
        // are enlarged around the seated eye, preserving the centred field of view.
        public const float StreetScale = 2.65f;
        public static bool IsFixedVenueId(string id) =>
            id == AudienceHall.Id || id == ScreeningRoom.Id || id == "exhibit-07" || id == "table-08" || id == "ktv" || id == "rain-crossing" ||
            id == "lecture-301" || id == "starsea" || id == "emberlake" || id == "skyline" || id == LastBell.Id || id == InkFrame.Id;
        public static float ScreenScaleFor(string id) => id switch
        {
            ScreeningRoom.Id => ScreeningRoom.Scale,
            "ktv" => 3.2f / Width,
            AudienceHall.Id => AudienceHall.Scale,
            "starsea" => 5f,
            "rain-crossing" => StreetScale,
            "emberlake" => 1.5f,
            "skyline" => 1.25f,
            LastBell.Id => LastBell.Scale,
            InkFrame.Id => InkFrame.Scale,
            _ => 1f
        };
        public static Vector3 ScreenCenterFor(string id)
        {
            if (id == ScreeningRoom.Id) return ScreeningRoom.Centre;
            if (id == "ktv") return new Vector3(0f, 1.53f, 3f);
            if (id == AudienceHall.Id) return AudienceHall.Centre;
            if (id == LastBell.Id) return LastBell.Centre;
            if (id == InkFrame.Id) return InkFrame.Centre;
            if (id == "lecture-301") return new Vector3(0f, 2.17f, 4.56f);
            if (id == "starsea") return new Vector3(0f, 7.125f, 18.8f);
            float scale = ScreenScaleFor(id);
            return new Vector3(0f, EyeHeight + (CenterY - EyeHeight) * scale, Distance * scale);
        }
        public const float ControlsDistance = 1.02f;
        public const float ControlsScale = .68f * ControlsDistance / 1.32f;
        public MeshRenderer room;
        public MeshRenderer panel;
        public MeshRenderer skylinePatrol, skylineCarrier, skylineClouds;
        public static FixedVenueAdapter Current { get; private set; }
        internal static event System.Action SeatChanged;
        internal bool SwitchingSeats { get; set; }
        internal float SteadyExposure { get; private set; }
        public static bool IsSeated => Current && Current.seated;
        public static bool IsInFixedVenue => Current != null;
        public static bool IsFreeScreenUnlocked => Current != null && Current.freeScreenUnlocked;
        public static float ActiveCurveRadius => IsSeated ? Current.activeCurveRadius : 0f;
        public static float CurrentVenueCurveRadius => Current ? Current.activeCurveRadius : 0f;
        public static float EffectiveFreeScreenMaxDistance => ScreenCurvatureRules.ResolveMaxFreeScreenDistance(
            IsInFixedVenue,
            IsFreeScreenUnlocked,
            Current ? Current.activeFreeScreenMaxDistance : 0f,
            ScreenSpatialLimits.MaxDistance);
        public static string ActiveVenueId => IsSeated ? Current.descriptorId : "";
        internal static bool IsConcertSeat => IsSeated && Current.concert;
        public static AudienceHall Audience => IsSeated && !Current.seatedPhoto ? Current.audience : null;
        AudienceHall audience;
        public static bool IsInkSeat => IsSeated && !Current.seatedPhoto && Current.ink != null;
        InkFrame ink;
        internal static float ActiveScreenScale => IsSeated ? Current.screenScale : 1f;
        internal static bool ProtectUI => Current && !Current.paused && Current.isActiveAndEnabled;
        internal static Transform ActiveBottomBarTransform => IsSeated && Current.controls ? Current.controls.transform : null;
        public static VenueTuning ActiveTuning => IsSeated && Current.tuning != null ? Current.tuning : VenueTuning.Identity;
        public static Transform Screen => IsSeated ? Current.panel.transform : null;
        public Vector3 RoomOffset => roomOffset;
        public Vector3 SeatPosition => transform.position - transform.rotation * roomOffset;

        static readonly int Lighting = Shader.PropertyToID("_VenueLighting");
        static readonly int BroadcastLive = Shader.PropertyToID("_BroadcastLive");
        static readonly int HouseLights = Shader.PropertyToID("_HouseLights");
        static readonly int SkyMotion = Shader.PropertyToID("_SkyMotion");
        static readonly int DepthTest = Shader.PropertyToID("_ScreenZTest");
        static readonly int HideScreenHousing = Shader.PropertyToID("_HideScreenHousing");
        static readonly int ScreenHousingMin = Shader.PropertyToID("_ScreenHousingMin");
        static readonly int ScreenHousingMax = Shader.PropertyToID("_ScreenHousingMax");
        Material video;
        Material photoMaterial;
        float originalTest;
        float originalPhotoTest;
        bool hasPhotoTestBackup;
        MaterialPropertyBlock lighting;
        UIController ui;
        MyVulkanSurfacePlugin player;
        Transform parent;
        Renderer floating;
        FixedVenueControls controls;
        bool seated, seatedPhoto, paused, feed, photo, wasHidden, studio, concert, camp, skyline;
        bool freeScreenUnlocked;
        float baseCurveRadius, activeCurveRadius;
        float baseFreeScreenMaxDistance, activeFreeScreenMaxDistance;
        MeshFilter panelMeshFilter;
        Mesh authoredPanelMesh, curvedPanelMesh;
        float lastPanelCurveW = -1f, lastPanelCurveH = -1f, lastPanelCurveR = -1f;
        float cinemaProgress, skyTime;
        bool skylineStarted;
        internal LastBell Rooftop { get; private set; }
        static readonly int House = Shader.PropertyToID("_House");
        internal bool Screening { get; private set; }
        bool houseDimmer;
        internal float HouseLight { get; private set; } = 1;
        float lastPlaying = -10f;
        bool MediaActive => feed || photo;
        Vector3 position, scale;
        Quaternion rotation;
        Transform[] handles;
        bool[] active;
        float level = 1f;
        float screenScale = 1f;
        Color tint = Color.black;
        string descriptorId = "";
        bool isCreatorScene;
        VenueTuning tuning = VenueTuning.Identity;
        Vector3 roomOffset, roam;

        internal void SetRoam(Vector3 offset)
        {
            var seat = SeatPosition;
            roomOffset += roam - offset;
            roam = offset;
            transform.position = seat + transform.rotation * roomOffset;
            AlignControls();
        }
        Vector3 basePanelLocalPos;
        Vector3 basePanelLocalScale;
        Vector3 baseSpeakersLocalPos;
        bool hasSpeakers;

        public override void OnEnvironmentEnter(in EnvironmentEnterContext context)
        {
            Current = this;
            descriptorId = context.Descriptor.id;
            isCreatorScene = context.Descriptor.Creator != null;
            freeScreenUnlocked = false;
            baseCurveRadius = Mathf.Max(0f, context.Descriptor.EffectiveFixedScreenCurveRadius);
            baseFreeScreenMaxDistance = Mathf.Max(0f, context.Descriptor.EffectiveFreeScreenMaxDistance);
            basePanelLocalPos = panel ? panel.transform.localPosition : Vector3.zero;
            basePanelLocalScale = panel ? panel.transform.localScale : new Vector3(Width, Height, 1f);
            if (panel && !panelMeshFilter)
            {
                panel.TryGetComponent(out panelMeshFilter);
                if (panelMeshFilter) authoredPanelMesh = panelMeshFilter.sharedMesh;
            }
            hasSpeakers = transform.Find(SceneKit.SceneManifest.Speakers) is Transform speakerRow;
            baseSpeakersLocalPos = hasSpeakers ? transform.Find(SceneKit.SceneManifest.Speakers).localPosition : Vector3.forward * AudienceHall.RowZ;
            roomOffset = Vector3.zero;
            studio = context.Descriptor.id == "on-air";
            var mode = context.Descriptor.Comments;
            concert = mode == SceneKit.CommentPlacement.ProjectedWings;
            audience = mode == SceneKit.CommentPlacement.Audience ? new AudienceHall() : null;
            camp = context.Descriptor.id == "emberlake";
            Screening = context.Descriptor.id == ScreeningRoom.Id;
            houseDimmer = Screening || context.Descriptor.id == AudienceHall.Id;
            lastPlaying = -10f;
            HouseLight = 1f;
            skyline = context.Descriptor.id == "skyline";
            if (skyline)
            {
                AllowSkyDrift(skylineCarrier);
                AllowSkyDrift(skylineClouds);
            }
            if (camp || skyline) tint = Color.black;
            cinemaProgress = 0f;
            skylineStarted = false;
            skyTime = 0f;
            lighting = new MaterialPropertyBlock();
            panel.gameObject.layer = 0;
            panel.enabled = false;
            var properties = new MaterialPropertyBlock();
            properties.SetFloat("_FixedVenue", 1f);
            panel.SetPropertyBlock(properties);
            player = MyVulkanSurfacePlugin.Instance;
            if (mode == SceneKit.CommentPlacement.Comic) ink = new InkFrame();
            if (context.Descriptor.id == LastBell.Id)
            {
                Rooftop = new LastBell();
                if (player) player.OnPlaybackEndedEvent?.AddListener(Rooftop.Finish);
            }
            ApplyTuning(context.Tuning ?? VenueTuning.Identity);
            feed = PlayerApp.GetViewModel()?.CurrentView.Value?.IsFeedStream == true;
            photo = CatalogHomeView.Instance?.IsPhotoOpen == true;
            paused = player && player.IsPanoMode.Value;
            Bind();
        }

        public void ApplyTuning(VenueTuning next)
        {
            tuning = next ?? VenueTuning.Identity;
            Vector3 seatPos = SeatPosition;
            roomOffset = (tuning.roomOffset != null ? tuning.roomOffset.ToVector3() : Vector3.zero) - roam;
            transform.position = seatPos + transform.rotation * roomOffset;

            float prefabScale = basePanelLocalScale.x > 0.1f
                ? basePanelLocalScale.x / Width
                : (isCreatorScene ? 1f : ScreenScaleFor(descriptorId));
            screenScale = tuning.screenScale ?? prefabScale;
            activeCurveRadius = tuning.screenCurveRadius ?? baseCurveRadius;
            activeFreeScreenMaxDistance = tuning.freeScreenMaxDistance ?? baseFreeScreenMaxDistance;

            if (panel)
            {
                panel.transform.localPosition = tuning.screenPosition != null
                    ? tuning.screenPosition.ToVector3()
                    : basePanelLocalPos;
                if (!seated)
                    panel.transform.localScale = new Vector3(Width * screenScale, Height * screenScale, 1f);
                SyncPanelCurveMesh();
            }

            if (audience != null)
            {
                Vector3 extra = tuning.audience?.originOffset != null ? tuning.audience.originOffset.ToVector3() : Vector3.zero;
                audience.BubbleOrigin = baseSpeakersLocalPos - Vector3.forward * .14f + extra;
            }

            if (ink != null && room && lighting != null)
            {
                InkFrame.ApplyLetterTuning(lighting, tuning.comic);
                room.SetPropertyBlock(lighting);
            }

            if (seated)
            {
                float aspect = seatedPhoto
                    ? (CatalogHomeView.Instance ? CatalogHomeView.Instance.PhotoAspect : 16f / 9f)
                    : (player ? player.AspectRatio.Value : 16f / 9f);
                Fit(aspect);
                AlignControls();
            }
        }

        public static void OnFeed(bool playingView)
        {
            if (!Current) return;
            Current.feed = playingView;
            if (!playingView) Current.skylineStarted = false;
            Current.Bind();
        }

        public static void OnPhoto(bool photoOpen)
        {
            if (!Current) return;
            Current.photo = photoOpen;
            Current.Bind();
        }

        public static void SyncPhotoPresentation(Material mat, float aspect, bool visible)
        {
            if (!Current || !Current.seated || !Current.seatedPhoto) return;
            Current.BindPhotoMaterial(mat);
            Fit(aspect);
            if (Current.panel)
                Current.panel.enabled = visible && !VirtualEnvironmentManager.ScreenHiddenForTransition;
        }

        void BindPhotoMaterial(Material mat)
        {
            if (photoMaterial == mat)
            {
                if (panel && mat && panel.sharedMaterial != mat) panel.sharedMaterial = mat;
                return;
            }
            RestorePhotoMaterialTest();
            photoMaterial = mat;
            if (panel) panel.sharedMaterial = photoMaterial;
            if (photoMaterial && photoMaterial.HasProperty(DepthTest))
            {
                originalPhotoTest = photoMaterial.GetFloat(DepthTest);
                hasPhotoTestBackup = true;
                photoMaterial.SetFloat(DepthTest, (float)UnityEngine.Rendering.CompareFunction.Always);
            }
        }

        void RestorePhotoMaterialTest()
        {
            if (photoMaterial && hasPhotoTestBackup && photoMaterial.HasProperty(DepthTest))
                photoMaterial.SetFloat(DepthTest, originalPhotoTest);
            hasPhotoTestBackup = false;
            photoMaterial = null;
        }

        public static bool SetFreeScreenUnlocked(bool unlocked)
        {
            if (!Current) return false;
            if (Current.freeScreenUnlocked == unlocked) return true;
            Current.freeScreenUnlocked = unlocked;
            Current.Bind();
            Current.ApplyScreenBackingPolicy();
            if (unlocked) Current.ClampUnlockedFreeScreenPlacement();
            if (Current.player) Current.player.HandleScreenTransformUpdated();
            SeatChanged?.Invoke();
            EnvironmentDockButton.Instance?.SyncPosition();
            return true;
        }

        public static bool ToggleFreeScreenUnlocked() => Current && SetFreeScreenUnlocked(!Current.freeScreenUnlocked);

        void Bind()
        {
            bool wantSeated = MediaActive && !paused && !freeScreenUnlocked;
            bool wantPhoto = photo && !feed;
            if (seated == wantSeated && (!seated || seatedPhoto == wantPhoto)) return;
            if (!wantSeated) { Release(); return; }
            if (seated && seatedPhoto != wantPhoto) Release();
            var scene = Relighted.Instance;
            ui = UIController.GetInstance();
            if (!player) player = MyVulkanSurfacePlugin.Instance;
            if (!scene || !scene.uIParentTransform || !scene.screenTransform || !ui || !player ||
                !ui.PositionControllerTransform) return;

            if (CommonData.IsPanelGrabActive) CommonData.CancelPanelInteraction();
            SizeController.CancelPendingReturn();
            CommonData.GetPositionController()?.CancelDistanceReturn();
            parent = scene.uIParentTransform;
            RememberPlacement();
            seatedPhoto = wantPhoto;
            if (seatedPhoto)
            {
                floating = null;
                var home = CatalogHomeView.Instance;
                home?.SetPhotoFloatingSuppressed(true);
                BindPhotoMaterial(home ? home.PhotoMaterial : null);
            }
            else
            {
                floating = scene.screenTransform.GetComponent<Renderer>();
                wasHidden = floating.forceRenderingOff;
                floating.forceRenderingOff = true;
                video = Relighted.GetSpaitalVideoMaterial();
                panel.sharedMaterial = video;
                if (video && video.HasProperty(DepthTest))
                {
                    // Match the hard underlay aperture even if a chair crosses a corner when leaning.
                    originalTest = video.GetFloat(DepthTest);
                    video.SetFloat(DepthTest,(float)UnityEngine.Rendering.CompareFunction.Always);
                }
            }
            handles = new[] { ui.PositionControllerTransform, ui.SizeControllerTransform, ui.LeftSizeControllerTransform };
            active = new bool[handles.Length];
            seated = true;
            for (int i = 0; i < handles.Length; ++i)
            {
                if (!handles[i]) continue;
                active[i] = handles[i].gameObject.activeSelf;
                handles[i].gameObject.SetActive(false);
            }
            Fit(seatedPhoto ? (CatalogHomeView.Instance ? CatalogHomeView.Instance.PhotoAspect : 16f / 9f) : player.AspectRatio.Value);
            AlignControls();
            ui.ResetForVenue();
            controls = seatedPhoto ? FixedVenueControls.CreateForPhoto(ui) : FixedVenueControls.Create(ui, player);
            SeatChanged?.Invoke();
            EnvironmentDockButton.Instance?.SyncPosition();
        }

        void RememberPlacement()
        {
            position = parent.localPosition;
            rotation = parent.localRotation;
            scale = parent.localScale;
        }

        public static void OnRecenter()
        {
            if (!Current) return;
            if (IsSeated) Current.RememberPlacement();
            VirtualEnvironmentManager.Instance?.RefreshAnchorToCurrentViewer();
        }

        internal void AlignControls()
        {
            if (!seated || !parent) return;
            parent.SetPositionAndRotation(
                transform.TransformPoint(-roomOffset + new Vector3(0f, EyeHeight, ControlsDistance)),
                transform.rotation);
            parent.localScale = Vector3.one * ControlsScale;
            player.SyncFlatTransform();
        }

        internal static void Fit(float aspect)
        {
            if (!IsSeated || !(aspect > 0) || !float.IsFinite(aspect)) return;
            ScreenCurvatureRules.FitFixedVenueDimensions(aspect, Width, Height, Current.screenScale, out float w, out float h);
            Screen.localScale = new Vector3(w, h, 1f);
            Current.SyncPanelCurveMesh();
            Current.player?.SyncFlatTransform();
        }

        void SyncPanelCurveMesh()
        {
            if (!panel) return;
            if (!panelMeshFilter)
            {
                panel.TryGetComponent(out panelMeshFilter);
                if (panelMeshFilter) authoredPanelMesh = panelMeshFilter.sharedMesh;
            }
            if (!panelMeshFilter) return;

            Vector3 lossy = panel.transform.lossyScale;
            float w = Mathf.Abs(lossy.x);
            float h = Mathf.Abs(lossy.y);
            float resolvedR = ScreenCurvatureRules.ResolveFixedVenueRadius(activeCurveRadius, w);
            if (resolvedR <= 0f)
            {
                if (authoredPanelMesh && panelMeshFilter.sharedMesh != authoredPanelMesh)
                    panelMeshFilter.sharedMesh = authoredPanelMesh;
                lastPanelCurveR = 0f;
                return;
            }
            if (!curvedPanelMesh)
            {
                curvedPanelMesh = new Mesh { name = "ABPlayer Curved Fixed Venue Panel", hideFlags = HideFlags.DontSave };
                curvedPanelMesh.MarkDynamic();
            }
            const float eps = 0.001f;
            if (Mathf.Abs(w - lastPanelCurveW) > eps ||
                Mathf.Abs(h - lastPanelCurveH) > eps ||
                Mathf.Abs(resolvedR - lastPanelCurveR) > eps ||
                panelMeshFilter.sharedMesh != curvedPanelMesh)
            {
                lastPanelCurveW = w;
                lastPanelCurveH = h;
                lastPanelCurveR = resolvedR;
                ScreenCurvatureMesh.BuildCurvedQuad(curvedPanelMesh, w, h, resolvedR, lossy);
                panelMeshFilter.sharedMesh = curvedPanelMesh;
            }
        }

        void ClampUnlockedFreeScreenPlacement()
        {
            var scene = Relighted.Instance;
            var uiParent = parent ? parent : (scene ? scene.uIParentTransform : null);
            if (!uiParent) return;
            var eye = ScreenCurvature.ResolveEyeTransform();
            if (!eye) return;

            float maxDist = EffectiveFreeScreenMaxDistance;
            Vector3 eyeToPanel = uiParent.position - eye.position;
            float dist = eyeToPanel.magnitude;
            bool invalidOrBehind = dist < 0.05f || Vector3.Dot(eye.forward, eyeToPanel / dist) < 0.25f;
            if (invalidOrBehind)
            {
                float targetDist = Mathf.Min(ScreenSpatialLimits.DefaultDistance, maxDist);
                Vector3 pos = ScreenSpatialLimits.ComputePlacementPosition(eye, targetDist);
                uiParent.SetPositionAndRotation(pos, PlaceOnStart.FacingRotation(eye, pos));
                uiParent.localScale = Vector3.one * ScreenSpatialLimits.ScaleAtDistance(targetDist, ScreenSpatialLimits.DefaultScaleFraction);
                return;
            }

            float clampedDist = ScreenSpatialLimits.ClampDistance(dist, maxDist);
            if (Mathf.Abs(clampedDist - dist) > 0.005f)
            {
                float fraction = ScreenSpatialLimits.ScaleFraction(dist, uiParent.localScale.x);
                uiParent.position = eye.position + (eyeToPanel / dist) * clampedDist;
                uiParent.localScale = Vector3.one * ScreenSpatialLimits.ScaleAtDistance(clampedDist, fraction);
            }
        }

        void Release()
        {
            if (!seated) return;
            bool wasPhoto = seatedPhoto;
            seated = false;
            seatedPhoto = false;
            if (controls) controls.Dispose();
            if (panel) panel.enabled = false;
            if (wasPhoto)
            {
                RestorePhotoMaterialTest();
                CatalogHomeView.Instance?.SetPhotoFloatingSuppressed(false);
            }
            else
            {
                if (video && video.HasProperty(DepthTest)) video.SetFloat(DepthTest,originalTest);
                if (floating) floating.forceRenderingOff = wasHidden;
            }
            if (parent)
            {
                parent.SetLocalPositionAndRotation(position, rotation);
                parent.localScale = scale;
            }
            for (int i = 0; i < handles.Length; ++i)
                if (handles[i]) handles[i].gameObject.SetActive(active[i]);
            if (SwitchingSeats) return;
            if (CommonData.IsPanelGrabActive) CommonData.CancelPanelInteraction();
            SizeController.CancelPendingReturn();
            CommonData.GetPositionController()?.CancelDistanceReturn();
            if (ui) ui.ResetForVenue();
            if (player) player.HandleScreenTransformUpdated();
            SeatChanged?.Invoke();
            EnvironmentDockButton.Instance?.SyncPosition();
        }

        public override void OnEnvironmentFrame(in EnvironmentFilmFrame frame)
        {
            if (MediaActive && !seated && !paused && !freeScreenUnlocked) Bind();
            bool hasPhoto = (seatedPhoto || (freeScreenUnlocked && photo && !feed)) && CatalogHomeView.Instance?.HasPhotoDisplayed == true;
            bool venueActive = seated || (freeScreenUnlocked && MediaActive && !paused);
            if (seated)
            {
                if (seatedPhoto)
                {
                    var home = CatalogHomeView.Instance;
                    if (home && home.PhotoMaterial) BindPhotoMaterial(home.PhotoMaterial);
                    bool visible = hasPhoto && !VirtualEnvironmentManager.ScreenHiddenForTransition;
                    if (panel.enabled != visible) panel.enabled = visible;
                }
                else
                {
                    bool visible = frame.HasVideo && player.UsingMeshVideoOutput && !player.FlatOverlayVisible &&
                        !VirtualEnvironmentManager.ScreenHiddenForTransition;
                    if (panel.enabled != visible) panel.enabled = visible;
                }
                controls.Tick();
            }
            bool hasMedia = frame.HasVideo || hasPhoto;
            float k = 1f - Mathf.Exp(-Time.unscaledDeltaTime * 3.5f);
            float windowLevel = 1f;
            if (skyline)
            {
                // Keep the first frame, transport and underlay in sync. Only the
                // house lighting ramps. Pausing with a frame stays in cinema mode.
                skylineStarted = feed && (skylineStarted || frame.HasVideo);
                cinemaProgress = AdvanceHouseLights(cinemaProgress, venueActive && (skylineStarted || hasPhoto), Time.unscaledDeltaTime);
                var lights = SkylineLights(cinemaProgress);
                lighting.SetVector(HouseLights, lights);
                // Freeze all sky motion once the glass is fully dimmed.
                if (cinemaProgress < 1f) skyTime += Mathf.Min(.1f, Time.unscaledDeltaTime);
                windowLevel = lights.y;
                level = 1f;
            }
            else if (frame.UsePlaybackLighting) level = PlaybackLevel(frame.PlaybackBlend);
            else level = Mathf.Lerp(level, hasMedia && venueActive ? .61f : 1f, k);
            Color target = frame.HasVideo && frame.FilmLinkEnabled
                ? frame.AmbientColor * Mathf.Clamp01(frame.Luminance) : Color.black;
            tint = camp || skyline ? FilterCampLight(tint, target, Time.unscaledDeltaTime) : Color.Lerp(tint, target, k);
            // Never bring back the old full-screen tint when the spatial light stops.
            if (!frame.HasVideo || !frame.FilmLinkEnabled) tint = Color.black;
            float exposure = RoomExposure(frame.EnvironmentBrightness);
            var sync = Relighted.GetSyncShaderVariable();
            float photoImmersiveDim = (seatedPhoto || (freeScreenUnlocked && photo && !feed)) && sync ? Mathf.Lerp(1f, .52f, Mathf.Clamp01(sync.CurrentImmersive)) : 1f;
            SteadyExposure = level * exposure * (1f - .16f * frame.HouseDimming) * photoImmersiveDim;
            if (houseDimmer)
            {
                if (venueActive && feed && player && player.IsPlaying.Value) lastPlaying = Time.unscaledTime;
                bool rolling = feed && Time.unscaledTime - lastPlaying < .7f;
                HouseLight = ScreeningRoom.Fade(HouseLight, venueActive && (hasMedia || rolling), rolling, Time.unscaledDeltaTime);
                lighting.SetFloat(House, HouseLight);
                // The room has separate circuits for the screen and the house.
                // Do not apply the generic venue's automatic dimmer a second time.
                SteadyExposure = exposure * photoImmersiveDim * (1f-.4f*frame.ImmersiveRelightBlend);
            }
            float intensity = SteadyExposure * Mathf.Lerp(.18f, 1f, frame.ArrivalProgress);
            // Match frosted UI captures to the window dimmer, without applying it
            // to the room twice or continuously refreshing the cubemap when idle.
            SteadyExposure *= windowLevel;
            lighting.SetVector(Lighting, new Vector4(tint.r, tint.g, tint.b, intensity));
            if (skyline) ApplySkylineLayers(lighting, skyTime, cinemaProgress);
            if (studio || concert || camp || audience != null)
            {
                bool live = ScreenCurvatureRules.ResolveVenueBroadcastLive(
                    studio, camp, concert, audience != null,
                    seated, venueActive, hasMedia,
                    frame.HasVideo && player && player.IsPlaying.Value, hasPhoto);
                lighting.SetFloat(BroadcastLive, live ? 1f : 0f);
            }
            ApplyScreenBackingProperties();
            audience?.Apply(lighting);
            Rooftop?.Tick(lighting, player, feed && !paused, seatedPhoto || (freeScreenUnlocked && photo && !feed));
            ink?.Tick(lighting, player, seated && feed && !paused && !seatedPhoto, in frame, tuning?.comic);
            if (room) room.SetPropertyBlock(lighting);
        }

        void ApplyScreenBackingProperties()
        {
            if (lighting == null) return;
            bool hide = ScreenCurvatureRules.ShouldHideVenueScreenBacking(freeScreenUnlocked, paused);
            lighting.SetFloat(HideScreenHousing, hide ? 1f : 0f);
            if (hide && ScreenCurvatureRules.TryGetCollapsibleScreenHousingBounds(
                descriptorId, out float minX, out float minY, out float minZ, out float maxX, out float maxY, out float maxZ))
            {
                lighting.SetVector(ScreenHousingMin, new Vector4(minX, minY, minZ, 0f));
                lighting.SetVector(ScreenHousingMax, new Vector4(maxX, maxY, maxZ, 0f));
            }
        }

        void ApplyScreenBackingPolicy()
        {
            if (lighting == null || !room) return;
            ApplyScreenBackingProperties();
            if (camp) lighting.SetFloat(BroadcastLive, seated ? 1f : 0f);
            else if (concert && !seated) lighting.SetFloat(BroadcastLive, 0f);
            room.SetPropertyBlock(lighting);
        }

        internal static float PlaybackLevel(float progress) => Mathf.Lerp(1f, .72f, progress);

        // Preserve the authored key light at the player's default slider level.
        internal static float RoomExposure(float brightness)
        {
            float exposure = brightness / BrightnessController.DEFAULT_BRIGHTNESS;
            return exposure > 1f ? 1f + (exposure - 1f) * .36f : exposure;
        }

        public static float AdvanceHouseLights(float progress, bool watching, float elapsed) =>
            Mathf.MoveTowards(progress, watching ? 1f : 0f, Mathf.Clamp(elapsed, 0, .1f) * .5f);

        // The GPU shifts these unit quads. Include the entire drift in CPU culling.
        static void AllowSkyDrift(MeshRenderer layer)
        {
            var drift = layer.sharedMaterial.GetVector("_Drift");
            layer.localBounds = new Bounds(Vector3.zero,
                new Vector3(1+2*Mathf.Abs(drift.x), 1+2*Mathf.Abs(drift.y), .01f));
        }

        // Keep the patrol's actual culling bounds on its path as the viewer turns.
        // It passes between the distant weather and the near carrier.
        public static Vector3 PatrolPosition(float t) => new Vector3(-74 + 121*t, EyeHeight + 17 + 13*t, 105);

        // The same per-seat clock drives all photographic plates. A fully
        // dimmed seat submits none of their transparent draws.
        public void ApplySkylineLayers(MaterialPropertyBlock block, float seconds, float progress)
        {
            bool showing = progress < 1f;
            float pass = Mathf.Repeat(seconds,37f)/10f;
            bool passing = showing && pass > 0 && pass < 1;
            if (skylinePatrol.enabled != passing) skylinePatrol.enabled = passing;
            if (skylineCarrier.enabled != showing) skylineCarrier.enabled = showing;
            if (skylineClouds.enabled != showing) skylineClouds.enabled = showing;
            if (!showing) return;
            var motion = new Vector4(Mathf.Sin(seconds*.113f), Mathf.Sin(seconds*.297f),
                1f + .041f*Mathf.Sin(seconds*.68f), 1);
            if (passing)
            {
                skylinePatrol.transform.localPosition = PatrolPosition(pass);
                motion.w = Mathf.SmoothStep(0,1,Mathf.Min(pass,1-pass)*7);
                block.SetVector(SkyMotion,motion);
                skylinePatrol.SetPropertyBlock(block);
                motion.w = 1;
            }
            block.SetVector(SkyMotion,motion);
            skylineCarrier.SetPropertyBlock(block);
            skylineClouds.SetPropertyBlock(block);
        }

        // Independently baked lamp, skyline and cool indirect light. A single
        // reversible clock also handles rapidly closing and opening another film.
        public static Vector4 SkylineLights(float progress)
        {
            float lamps = Mathf.SmoothStep(1f, .105f, progress / .63f);
            float glass = Mathf.SmoothStep(1f, .205f, (progress - .18f) / .82f);
            float fill = Mathf.SmoothStep(1f, .42f, progress);
            return new Vector4(lamps, glass, fill, Mathf.SmoothStep(0f, 1f, progress));
        }

        // Shared by the live player and the editor's deterministic lighting checks.
        public static Color FilterCampLight(Color current, Color target, float elapsed)
        {
            // Keep saturated flashes out of the periphery. A long frame after
            // resume cannot bypass the low pass.
            float luma = target.r*.2126f + target.g*.7152f + target.b*.0722f;
            target = Color.Lerp(target, new Color(luma,luma,luma), .29f);
            target *= .68f / Mathf.Max(1f, target.maxColorComponent);
            float dt = Mathf.Clamp(elapsed,0,.05f);
            return Color.Lerp(current, target, 1f - Mathf.Exp(-dt*1.45f));
        }

        public override void OnEnvironmentPausedForPano(bool value)
        {
            paused = value;
            if (paused) ink?.Reset();
            Bind();
        }

        public override void OnEnvironmentExit()
        {
            if (Rooftop != null && player) player.OnPlaybackEndedEvent?.RemoveListener(Rooftop.Finish);
            Rooftop = null;
            ink?.Reset();
            ink = null;
            if (curvedPanelMesh)
            {
                if (panelMeshFilter && authoredPanelMesh && panelMeshFilter.sharedMesh == curvedPanelMesh)
                    panelMeshFilter.sharedMesh = authoredPanelMesh;
                if (Application.isPlaying) Destroy(curvedPanelMesh);
                else DestroyImmediate(curvedPanelMesh);
                curvedPanelMesh = null;
            }
            freeScreenUnlocked = false;
            if (Current != this) return;
            Release();
            Current = null;
        }

        protected override void OnDestroy()
        {
            OnEnvironmentExit();
            base.OnDestroy();
        }
    }
}
