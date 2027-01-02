using System.Collections;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    public sealed partial class CatalogHomeView
    {
        PhotoCells photoCells;
        PhotoView photo;
        PhotoToolbar photoToolbar;
        readonly Dictionary<string, CatalogFavorites> photoFavorites = new();
        List<CatalogMedia> favoriteAlbum;
        internal const string PhotoDeviceKey = "abp.photo.on_device";

        static readonly CatalogMedia NextPagePhotoPlaceholder = new() { Title = "下一页图片" };
        static readonly CatalogMedia PrevPagePhotoPlaceholder = new() { Title = "上一页图片" };

        static readonly int PropPhotoFeather = Shader.PropertyToID("_PhotoFeather");
        static readonly int PropStereoLayout = Shader.PropertyToID("_StereoLayout");
        static readonly int PropStereoConvergenceShift = Shader.PropertyToID("_StereoConvergenceShift");
        static readonly int PropOnDevice3D = Shader.PropertyToID("_OnDevice3D");
        static readonly int PropDepthTex = Shader.PropertyToID("_DepthTex");
        static readonly int PropDepthStrength = Shader.PropertyToID("_DepthStrength");
        static readonly int PropDepthConvergence = Shader.PropertyToID("_DepthConvergence");
        static readonly int PropDepthMix = Shader.PropertyToID("_DepthMix");
        static readonly int PropOutwardFeatherMode = Shader.PropertyToID("_OutwardFeatherMode");
        static readonly int PropImmersive = Shader.PropertyToID("_Immersive");
        static readonly int PropSliderValue = Shader.PropertyToID("_SliderValue");
        static readonly int PropRelightBlend = Shader.PropertyToID("_RelightBlend");
        static readonly int PropResolutionPaywallAlpha = Shader.PropertyToID("_ResolutionPaywallAlpha");
        static readonly int PropScreenAspect = Shader.PropertyToID("_ScreenAspect");
        static readonly int PropCornerRNorm = Shader.PropertyToID("_CornerRNorm");
        static readonly int PropFeatherWidth = Shader.PropertyToID("_FeatherWidth");
        static readonly int PropHalfWidth = Shader.PropertyToID("_HalfWidth");
        static readonly int PropHalfHeight = Shader.PropertyToID("_HalfHeight");
        static readonly int PropUIParentSize = Shader.PropertyToID("_UIParentSize");
        static readonly int PropHorizontalDisparity = Shader.PropertyToID("_HorizontalDisparityAdjustment");
        static readonly int PropFilteredSmooth32Tex = Shader.PropertyToID("_FilteredSmooth32Tex");
        static readonly int PropSampleTex = Shader.PropertyToID("_Tex");
        static readonly int PropSourceIsGamma = Shader.PropertyToID("_SourceIsGamma");
        static readonly int PropQuadScale = Shader.PropertyToID("_QuadScale");
        static readonly int PropOutwardPad = Shader.PropertyToID("_OutwardPad");
        static readonly int PropHoleAlpha = Shader.PropertyToID("_HoleAlpha");
        static readonly int PropGlowStrength = Shader.PropertyToID("_GlowStrength");
        static readonly int PropGlowReach = Shader.PropertyToID("_GlowReach");
        static readonly int PropVirtualEnvFeather = Shader.PropertyToID("_VirtualEnvFeather");

        readonly Dictionary<int, Texture2D> photoPreloadCache = new();
        readonly Dictionary<int, PhotoPreloadJob> photoPreloadJobs = new();
        readonly List<Texture2D> photoEvictedScratch = new();
        readonly List<int> cachedPhotoIds = new();
        List<CatalogMedia> cachedPhotoItems;
        AvmFolderBrowser cachedPhotoFolders;
        int cachedPhotoIndex = -1;
        int photoPreloadSession;
        int lastPhotoStepDir = 1;
        bool photoFloatingSuppressed;

        public bool IsPhotoOpen => photo != null;
        public bool HasPhotoDisplayed => photo != null && photo.Screen && photo.Mono && !photo.LoadFailed;
        public Transform PhotoScreenTransform => photo != null && photo.Screen ? photo.Screen.transform : null;
        internal bool IsPhotoFeedbackPeeking => photoToolbar != null && photoToolbar.IsFeedbackPeeking;
        internal Material PhotoMaterial => photo?.Material;
        // Use the original in all viewing modes, never a packed stereo image or a depth-warped eye.
        internal Texture2D PhotoLightSource => HasPhotoDisplayed && photo.Screen.activeSelf ? photo.Mono : null;
        public GameObject PhotoBackdropObject => photo?.Backdrop;
        public GameObject PhotoEnvSkirtObject => photo?.EnvSkirt;
        public Material PhotoEnvSkirtMaterial => photo?.EnvSkirtMaterial;
        internal float PhotoAspect => photo != null && photo.Aspect > 0f ? photo.Aspect : 16f / 9f;
        internal PhotoDepthVisualState CurrentPhotoDepthVisual => photo == null
            ? new PhotoDepthVisualState(PhotoDepthVisualKind.Off, "", "转 3D")
            : PhotoViewerRules.ResolveDepthVisual(photo.WantStereo, photo.HasStereo, photo.UseDevice, photo.LoadFailed, photo.Queued);

        sealed class PhotoPreloadJob
        {
            public int PhotoId;
            public UnityWebRequest Request;
            public PhotoPreloadOwnership Ownership;
            public bool Done;
            public bool Aborted;
            public long ResponseCode;
            public Texture2D Texture;
        }

        sealed class PhotoCells : BaseLoopScrollDataSource
        {
            sealed class Tile
            {
                public CatalogMedia Item;
                public TMP_Text Title;
                public RawImage Cover;
                public RectTransform Folder;
            }

            readonly Dictionary<Transform, Tile> tiles = new();
            readonly CatalogHomeView home;
            public PhotoCells(CatalogHomeView owner) : base(owner, null, owner.pool) => home = owner;

            public override GameObject GetObject(int index)
            {
                if (pool.Count != 0) return base.GetObject(index);
                var tile = new Tile();
                var root = Rect(parentPool, "Photo tile");
                var size = home.layout.cellSize;
                var surface = RoundedSurface(root, new Color(1, 1, 1, .07f), 20);
                var hover = root.gameObject.AddComponent<ButtonHoverColorEffect>();
                hover.normalColor = surface.color;
                hover.hoverColor = new Color(1, 1, 1, .2f);
                AttachButton(root, surface).onClick.AddListener(() => {
                    if (home.InPhotos && tile.Item != null) home.Open(tile.Item);
                });
                var frame = Rect(root, "Preview");
                Box(frame, 14, 14, size.x - 28, size.y - 76);
                tile.Cover = Rect(frame, "Thumbnail").gameObject.AddComponent<RawImage>();
                tile.Cover.raycastTarget = false;
                tile.Cover.gameObject.AddComponent<AspectRatioFitter>().aspectMode = AspectRatioFitter.AspectMode.FitInParent;
                tile.Folder = Rect(frame, "Album");
                Box(tile.Folder, (size.x - 28 - 100) / 2, (size.y - 76 - 100) / 2, 100, 100);
                FolderGlyph(tile.Folder, 100, new Color(1, .78f, .34f));
                tile.Title = PanelText(root, "Name", "", home.Style.titleSize, home.Style.ink, true);
                tile.Title.font = home.Style.cardTemplate.Title.font;
                Box(tile.Title.rectTransform, 16, size.y - 56, size.x - 32, 46);
                tiles.Add(root, tile);
                return root.gameObject;
            }

            public override void ProvideData(Transform cell, int index)
            {
                var tile = tiles[cell];
                var item = tile.Item = home.State.Items[index];
                bool folder = item.Group == AvmFolderBrowser.Tab;
                cell.name = (folder ? "Photo folder " : "Photo file ") + index;
                tile.Title.text = item.Title + (item.FolderOffline ? " · 离线" : "");
                tile.Folder.gameObject.SetActive(folder);
                tile.Cover.gameObject.SetActive(!folder);
                if (folder) home.Network.Covers.Unbind(tile.Cover);
                else home.Network.Covers.Bind(tile.Cover,
                    home.Repository.Avm.Asset(AvmFolderBrowser.PhotoPath(item, false, thumbnail: true)), null);
            }

            public override void ReturnObject(Transform cell)
            {
                var tile = tiles[cell];
                tile.Item = null;
                if (home.Network) home.Network.Covers.Unbind(tile.Cover);
                tile.Cover.texture = null;
                base.ReturnObject(cell);
            }
        }

        // The shared catalog canvas is monoscopic. Keep controls on TopBar's shared
        // overlay capsule, and draw the photo on its own eye-rendered mesh under the
        // always-active UIParent aligned with the video screen pose.
        sealed class PhotoView
        {
            public CatalogMedia Item;
            public GameObject Screen;
            public MeshRenderer Renderer;
            public GameObject Backdrop;
            public Material BackdropMaterial;
            public GameObject EnvSkirt;
            public Material EnvSkirtMaterial;
            public CustomRenderTexture BorderSampleTex;
            public Material BorderSampleMaterial;
            public Texture2D BorderSampleSource;
            public Mesh Mesh;
            public Material Material;
            public Texture2D Mono, Stereo, DeviceStereo;
            public UnityWebRequest Request;
            public int Generation;
            public OnDeviceDepthController Device;
            public bool WantStereo, UseDevice, Paging, LoadFailed, Queued, UsesVideoSpace;
            public bool NoEarlierPhotos, NoLaterPhotos;
            public float Aspect = 16f / 9f;
            public float LastLossyHeight = -1f;
            public float LastFeatherEnabled = -1f;
            public float LastVirtualEnv = -1f;
            public float LastCornerNorm = -1f, LastFeatherNorm = -1f;
            public float LastOutward = -1f, LastImmersive = -1f, LastSlider = -1f, LastRelight = -1f, LastAlpha = -1f;
            public float LastConvergenceShift = float.NaN;
            public float LastBackdropHalfW = -1f, LastBackdropHalfH = -1f, LastBackdropUiScale = -1f;
            public Vector3 LastBackdropPos = new(float.NaN, float.NaN, float.NaN);
            public Quaternion LastBackdropRot = new(0f, 0f, 0f, 0f);
            public bool HasStereo => UseDevice ? (DeviceStereo != null || (Device && Device.HasValidDepth && Device.ActiveDepthTexture)) : Stereo != null;
            public string Status, StereoModel;

            public void ResetCachedShaderState()
            {
                LastLossyHeight = -1f;
                LastFeatherEnabled = -1f;
                LastVirtualEnv = -1f;
                LastCornerNorm = LastFeatherNorm = -1f;
                LastOutward = LastImmersive = LastSlider = LastRelight = LastAlpha = -1f;
                LastConvergenceShift = float.NaN;
                LastBackdropHalfW = LastBackdropHalfH = LastBackdropUiScale = -1f;
                LastBackdropPos = new Vector3(float.NaN, float.NaN, float.NaN);
                LastBackdropRot = new Quaternion(0f, 0f, 0f, 0f);
            }

            public void Cancel(bool changingImage = false)
            {
                Generation++;
                Queued = false;
                Request?.Abort();
                Request = null;
                if (changingImage && DeviceStereo)
                {
                    Destroy(DeviceStereo);
                    DeviceStereo = null;
                }
                if (Device && (changingImage || (Device.enabled && !Device.HasValidDepth))) Device.ClearPhoto();
                Paging = false;
            }
        }

        void EnsurePhotoToolbar()
        {
            if (photoToolbar != null || !Presentation || !Presentation.PhotoControls) return;
            var barView = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
            photoToolbar = new PhotoToolbar(this, Presentation.PhotoControls, barView);
        }

        // PC photo IDs are library-local. Device IDs are transient, so bookmark the original URI.
        CatalogFavorites PhotoFavorites(string libraryId)
        {
            string key = "ABPlayer.PhotoFavorites." + (string.IsNullOrEmpty(libraryId) ? "device" : "pc." + libraryId);
            if (!photoFavorites.TryGetValue(key, out var store))
                photoFavorites[key] = store = new CatalogFavorites(!Network || Network.Connections?.IsPreview == true, key);
            return store;
        }

        internal bool CurrentPhotoSaved => photo?.Item != null && PhotoFavorites(photo.Item.LibraryId).Contains(photo.Item);

        internal void TogglePhotoFavorite()
        {
            var item = photo?.Item;
            if (item == null) return;
            var store = PhotoFavorites(item.LibraryId);
            bool save = !store.Contains(item);
            store.Set(new CatalogMedia { Source = item.Source, Uri = item.Uri, Title = item.Title,
                LibraryId = item.LibraryId, Value = item.DeviceContentUri }, save);
            bool saved = store.Contains(item);
            photoToolbar?.SetFavorite(saved);
            ShowPhotoFeedback(saved != save ? "无法更新图片收藏" : saved ? "已收藏图片" : "已取消收藏", 1.3f);
        }

        static List<CatalogMedia> FavoritePhotos(CatalogFavorites store, string libraryId)
        {
            var items = new List<CatalogMedia>();
            foreach (var entry in store.Entries)
            {
                var item = entry.Media.Clone();
                if (string.IsNullOrEmpty(libraryId))
                {
                    if (item.Source != DeviceFolderRules.SourceId || !DeviceFolderRules.IsLocalDeviceUri(item.Uri)) continue;
                    item.DeviceKind = DeviceMediaKind.Photo;
                    item.DeviceFilePath = DeviceFolderRules.ExtractLocalFilePath(item.Uri);
                    item.DeviceContentUri = DeviceFolderRules.IsContentUri(item.Uri) ? item.Uri :
                        DeviceFolderRules.IsContentUri(item.Value) ? item.Value : "";
                    item.PhotoId = items.Count + 1;
                }
                else if (item.Source != AvmFolderBrowser.Photos || item.LibraryId != libraryId ||
                    !item.Uri.StartsWith("photo:", System.StringComparison.Ordinal) ||
                    !int.TryParse(item.Uri.Substring(6), out item.PhotoId) || item.PhotoId <= 0) continue;
                items.Add(item);
            }
            return items;
        }

        void OpenPhotoFavorites(string libraryId)
        {
            var items = FavoritePhotos(PhotoFavorites(libraryId), libraryId);
            if (items.Count == 0) { Feedback("还没有收藏图片"); return; }
            favoriteAlbum = items;
            OpenPhoto(items[0]);
            if (photo == null) favoriteAlbum = null;
        }

#if ABPLAYER_PICO && UNITY_EDITOR
        static void CheckPhotoFavorites()
        {
            var pc = new CatalogMedia { Source = AvmFolderBrowser.Photos, Uri = "photo:17", LibraryId = "a" };
            var device = new CatalogMedia { Source = DeviceFolderRules.SourceId, Uri = "content://media/images/17" };
            var store = new CatalogFavorites(temporary: true);
            store.Set(pc, true);
            store.Set(device, true);
            var album = FavoritePhotos(store, null);
            var desktop = FavoritePhotos(store, "a");
            if (FavoritePhotos(store, "b").Count != 0 || desktop.Count != 1 || desktop[0].PhotoId != 17 ||
                album.Count != 1 || album[0].DeviceContentUri != device.Uri || album[0].PhotoId <= 0)
                throw new System.InvalidOperationException("Photo bookmark scope or playback identity mismatch");
            store.Set(album[0], false);
            if (store.Contains(device) || !store.Contains(pc))
                throw new System.InvalidOperationException("Photo bookmark removal leaked between sources");
        }
#endif

        void RefreshPhotoPageIndex(CatalogMedia activeItem)
        {
            if (favoriteAlbum != null)
            {
                cachedPhotoItems = favoriteAlbum;
                cachedPhotoFolders = null;
            }
            else if (activeItem != null && activeItem.Source == DeviceFolderRules.SourceId)
            {
                cachedPhotoItems = deviceBrowser.GetAllCurrentFolderMediaByKind(DeviceMediaKind.Photo);
                if (cachedPhotoItems.Count == 0) cachedPhotoItems = new List<CatalogMedia> { activeItem };
                cachedPhotoFolders = null;
            }
            else
            {
                var state = State;
                cachedPhotoItems = state?.Items;
                cachedPhotoFolders = state?.Folders;
            }
            cachedPhotoIds.Clear();
            cachedPhotoIndex = -1;
            if (cachedPhotoItems == null) return;
            for (int i = 0; i < cachedPhotoItems.Count; i++)
            {
                var entry = cachedPhotoItems[i];
                int id = entry != null && entry.PhotoId > 0 ? entry.PhotoId : 0;
                cachedPhotoIds.Add(id);
                if (ReferenceEquals(entry, activeItem) ||
                    (cachedPhotoIndex < 0 && activeItem != null &&
                     ((id == activeItem.PhotoId && id > 0) ||
                      (activeItem.Source == DeviceFolderRules.SourceId && entry != null && entry.Key == activeItem.Key))))
                    cachedPhotoIndex = i;
            }
        }

        void OpenPhoto(CatalogMedia item)
        {
            bool firstOpen = photo == null;
            if (firstOpen)
            {
                var shader = Shader.Find("Unlit/SpatialVideo");
                if (!shader) { Feedback("图片着色器不可用"); return; }
                State.Offset = Offset;
                body.gameObject.SetActive(false);
                rail?.ClearHover();
                ClosePopup();
                Drawer?.Close();
                EnvironmentDockButton.Instance?.ClosePopup();
                LoungeMusicDockButton.Instance?.ClosePopup();
                Presentation?.SetPhotoMode(true);
                EnsurePhotoToolbar();

                var uiParent = Relighted.GetUIParentTransform();
                var relightedScreen = Relighted.Instance ? Relighted.Instance.screenTransform : null;
                bool usesVideoSpace = uiParent != null;
                var screen = new GameObject("Photo screen");
                Vector3 localPos = Vector3.zero;
                Quaternion localRot = Quaternion.identity;
                if (usesVideoSpace)
                {
                    screen.transform.SetParent(uiParent, false);
                    if (relightedScreen)
                    {
                        localPos = uiParent.InverseTransformPoint(relightedScreen.position);
                        localRot = Quaternion.Inverse(uiParent.rotation) * relightedScreen.rotation;
                        screen.layer = relightedScreen.gameObject.layer;
                    }
                    screen.transform.localPosition = localPos;
                    screen.transform.localRotation = localRot;
                }
                else
                {
                    screen.transform.SetParent(main, false);
                    screen.transform.localPosition = new Vector3(0, 0, -4f);
                }
                var mesh = new Mesh {
                    name = "Photo quad",
                    vertices = new[] { new Vector3(-.5f,-.5f), new Vector3(-.5f,.5f), new Vector3(.5f,.5f), new Vector3(.5f,-.5f) },
                    uv = new[] { Vector2.zero, Vector2.up, Vector2.one, Vector2.right },
                    triangles = new[] { 0, 1, 2, 0, 2, 3 }
                };
                screen.AddComponent<MeshFilter>().sharedMesh = mesh;
                var renderer = screen.AddComponent<MeshRenderer>();
                renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                renderer.receiveShadows = false;
                // Keep SpatialVideo's Transparent-100 (2900) queue so photo draws after virtual
                // environments (<=2860) and strictly behind UI popups (3000) and laser cursor (3010).
                var material = new Material(shader);
                material.SetFloat(PropPhotoFeather, 1f);
                renderer.sharedMaterial = material;

                GameObject backdrop = null;
                Material backdropMat = null;
                GameObject envSkirt = null;
                Material envSkirtMat = null;
                CustomRenderTexture borderTex = null;
                Material borderMat = null;
                var glowShader = usesVideoSpace ? Shader.Find("Unlit/SpatialVideoGlowing") : null;
                if (glowShader)
                {
                    backdrop = new GameObject("Photo backdrop");
                    backdrop.transform.SetParent(uiParent, false);
                    backdrop.transform.localPosition = localPos + localRot * new Vector3(0f, 0f, 0.002f);
                    backdrop.transform.localRotation = localRot;
                    backdrop.transform.localScale = new Vector3(60f, 60f, 1f);
                    backdrop.layer = screen.layer;
                    backdrop.AddComponent<MeshFilter>().sharedMesh = mesh;
                    var backdropRenderer = backdrop.AddComponent<MeshRenderer>();
                    backdropRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    backdropRenderer.receiveShadows = false;
                    backdropMat = new Material(glowShader);
                    backdropMat.SetTexture(PropFilteredSmooth32Tex, Texture2D.blackTexture);
                    backdropMat.SetFloat(PropHorizontalDisparity, 0f);
                    backdropRenderer.sharedMaterial = backdropMat;
                    backdrop.SetActive(false);
                }

                var envSkirtShader = usesVideoSpace ? Resources.Load<Shader>("Shaders/ABPlayerPhotoEnvironmentSkirt") : null;
                if (envSkirtShader)
                {
                    envSkirt = new GameObject("Photo env skirt");
                    envSkirt.transform.SetParent(uiParent, false);
                    envSkirt.transform.localPosition = localPos + localRot * new Vector3(0f, 0f, 0.002f);
                    envSkirt.transform.localRotation = localRot;
                    envSkirt.layer = screen.layer;
                    envSkirt.AddComponent<MeshFilter>().sharedMesh = mesh;
                    var skirtRenderer = envSkirt.AddComponent<MeshRenderer>();
                    skirtRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    skirtRenderer.receiveShadows = false;
                    skirtRenderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
                    skirtRenderer.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
                    envSkirtMat = new Material(envSkirtShader) { hideFlags = HideFlags.DontSave };
                    envSkirtMat.SetTexture(PropFilteredSmooth32Tex, Texture2D.blackTexture);
                    skirtRenderer.sharedMaterial = envSkirtMat;
                    envSkirt.SetActive(false);
                }

                if (usesVideoSpace && (backdropMat != null || envSkirtMat != null))
                {
                    var sampleShader = Shader.Find("ABPlayer/NearSampledBar");
                    if (sampleShader)
                    {
                        borderMat = new Material(sampleShader) { hideFlags = HideFlags.DontSave };
                        borderTex = new CustomRenderTexture(32, 1, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
                        {
                            name = "PhotoBorderMean32",
                            material = borderMat,
                            initializationMode = CustomRenderTextureUpdateMode.OnDemand,
                            updateMode = CustomRenderTextureUpdateMode.OnDemand,
                            wrapMode = TextureWrapMode.Repeat,
                            filterMode = FilterMode.Bilinear,
                            hideFlags = HideFlags.DontSave
                        };
                    }
                }

                photoFloatingSuppressed = false;
                photo = new PhotoView {
                    Screen = screen, Renderer = renderer, Backdrop = backdrop, BackdropMaterial = backdropMat,
                    EnvSkirt = envSkirt, EnvSkirtMaterial = envSkirtMat,
                    BorderSampleTex = borderTex, BorderSampleMaterial = borderMat,
                    Mesh = mesh, Material = material,
                    UsesVideoSpace = usesVideoSpace,
                    UseDevice = item.Source == DeviceFolderRules.SourceId ||
                        PlayerPrefs.GetInt(PhotoDeviceKey, Repository.Capabilities.CanUseRtx3D ? 0 : 1) == 1
                };
                UIController.GetInstance()?.SetPhotoViewing(true, photo.Aspect);
            }
            else
            {
                UIController.GetInstance()?.OnPhotoSwitched();
            }

            var prevItem = photo.Item;
            var prevMono = photo.Mono;
            photo.Mono = null;
            photo.Cancel(changingImage: true);
            photo.Item = item;
            if (item.Source == DeviceFolderRules.SourceId) photo.UseDevice = true;
            photo.NoEarlierPhotos = false;
            photo.NoLaterPhotos = false;
            photo.BorderSampleSource = null;
            photo.Material.mainTexture = null;
            photo.Material.SetTexture(PropDepthTex, null);
            photo.Material.SetFloat(PropOnDevice3D, 0f);
            photo.Material.SetFloat(PropStereoConvergenceShift, 0f);
            if (photo.Stereo) Destroy(photo.Stereo);
            photo.Stereo = null;
            photo.WantStereo = VideoPlayerManager.Flat3DEnabled;
            photo.LoadFailed = false;
            photo.Queued = false;
            photo.StereoModel = null;
            photo.ResetCachedShaderState();

            RefreshPhotoPageIndex(item);
            var desiredNeighbors = PhotoViewerRules.ResolvePreloadOrder(cachedPhotoIds, cachedPhotoIndex, lastPhotoStepDir);

            // Atomically stash outgoing photo, extract incoming hit BEFORE pruning, then evict out-of-window textures.
            photoEvictedScratch.Clear();
            bool cacheHit = PhotoViewerRules.TransitionPreloadCache(
                photoPreloadCache,
                prevItem != null ? prevItem.PhotoId : 0,
                prevMono,
                prevMono != null,
                item.PhotoId,
                desiredNeighbors,
                out var cachedMono,
                photoEvictedScratch);
            for (int i = 0; i < photoEvictedScratch.Count; i++)
                if (photoEvictedScratch[i]) Destroy(photoEvictedScratch[i]);
            photoEvictedScratch.Clear();

            AbortOutOfWindowPreloadJobs(item.PhotoId, desiredNeighbors);

            photoToolbar?.BindPhoto(item.Title, titleChanged: true);
            photoToolbar?.ClearFeedback();

            if (cacheHit && cachedMono)
            {
                photo.Mono = cachedMono;
                PresentPhotoSelection();
                ScheduleAdjacentPhotoPreloads(desiredNeighbors);
                return;
            }

            photo.Screen.SetActive(false);
            if (photo.Backdrop) photo.Backdrop.SetActive(false);
            if (photo.EnvSkirt) photo.EnvSkirt.SetActive(false);
            FixedVenueAdapter.SyncPhotoPresentation(photo.Material, photo.Aspect, false);
            PhotoStatus("正在打开图片…");

            if (photoPreloadJobs.TryGetValue(item.PhotoId, out var inflight) && !inflight.Aborted)
            {
                inflight.Ownership.Claim(photo.Generation);
                StartCoroutine(AwaitPreloadJob(photo, inflight, photo.Generation));
                return;
            }

            StartCoroutine(FetchPhoto(photo, false));
        }

        internal void ClosePhotoFromUi() => ClosePhoto(true);
        internal void StepPhotoFromUi(int direction) => StepPhoto(direction);
        internal void TogglePhotoStereoFromUi() => TogglePhotoStereo();
        internal void SelectPhotoSourceFromUi(bool useDevice) => SelectPhotoSource(useDevice);

        internal void ShowPhotoFeedback(string message, float seconds = 2.0f)
        {
            if (photo == null) return;
            EnsurePhotoToolbar();
            photoToolbar?.ShowFeedback(message, seconds);
        }

        internal void RefreshPhotoToolbar()
        {
            if (photo == null) return;
            photoToolbar?.Refresh();
        }

        internal void SetPhotoFloatingSuppressed(bool suppressed)
        {
            photoFloatingSuppressed = suppressed;
            if (photo != null && photo.Renderer)
                photo.Renderer.enabled = !suppressed && !FixedVenueAdapter.IsSeated;
            SyncPhotoMaterialParameters();
        }

        internal void ApplyPhotoScreenScale(float width, float height)
        {
            if (photo == null || !photo.Screen || !photo.UsesVideoSpace) return;
            photo.Screen.transform.localScale = new Vector3(width, height, 1f);
            photo.LastLossyHeight = -1f;
            photo.LastBackdropHalfW = -1f;
            photo.LastBackdropHalfH = -1f;
        }

        internal void SyncPhotoVisualAlphaNow()
        {
            if (photo == null || !photo.Material) return;
            float alpha = Relighted.GetCurrentPhotoVisualAlpha();
            if (Mathf.Abs(alpha - photo.LastAlpha) > 0.0005f)
            {
                photo.LastAlpha = alpha;
                photo.Material.SetFloat(PropResolutionPaywallAlpha, alpha);
                if (photo.BackdropMaterial)
                    photo.BackdropMaterial.SetFloat(PropResolutionPaywallAlpha, alpha);
                if (photo.EnvSkirtMaterial)
                    photo.EnvSkirtMaterial.SetFloat(PropHoleAlpha, alpha);
            }
            SyncPhotoBackdropPose();
        }

        void TickPhoto()
        {
            if (photo == null) return;
            SyncPhotoMaterialParameters();
            photoToolbar?.Refresh();
        }

        void UpdatePhotoBorderSampleTexture()
        {
            if (photo == null || (!photo.BackdropMaterial && !photo.EnvSkirtMaterial) ||
                !photo.BorderSampleTex || !photo.BorderSampleMaterial || !photo.Mono)
                return;
            if (photo.BorderSampleSource == photo.Mono && photo.BorderSampleTex.IsCreated()) return;
            photo.BorderSampleMaterial.SetTexture(PropSampleTex, photo.Mono);
            photo.BorderSampleMaterial.SetFloat(PropStereoLayout, 0f);
            photo.BorderSampleMaterial.SetFloat(PropSourceIsGamma, 0f);
            if (!photo.BorderSampleTex.IsCreated()) photo.BorderSampleTex.Create();
            if (!photo.BorderSampleTex.IsCreated()) return;
            photo.BorderSampleTex.Update(1);
            photo.BorderSampleSource = photo.Mono;
            if (photo.BackdropMaterial)
                photo.BackdropMaterial.SetTexture(PropFilteredSmooth32Tex, photo.BorderSampleTex);
            if (photo.EnvSkirtMaterial)
                photo.EnvSkirtMaterial.SetTexture(PropFilteredSmooth32Tex, photo.BorderSampleTex);
        }

        void SyncPhotoBackdropPose()
        {
            if (photo == null || !photo.Screen) return;
            bool backdropActive = photo.Backdrop && photo.Backdrop.activeSelf;
            bool skirtActive = photo.EnvSkirt && photo.EnvSkirt.activeSelf;
            if (!backdropActive && !skirtActive) return;
            var st = photo.Screen.transform;
            Vector3 pos = st.localPosition + st.localRotation * new Vector3(0f, 0f, 0.002f);
            Quaternion rot = st.localRotation;
            if (backdropActive && ((photo.Backdrop.transform.localPosition - pos).sqrMagnitude > 1e-8f ||
                Quaternion.Angle(photo.Backdrop.transform.localRotation, rot) > 0.01f))
            {
                photo.Backdrop.transform.localPosition = pos;
                photo.Backdrop.transform.localRotation = rot;
            }
            if (skirtActive && ((photo.EnvSkirt.transform.localPosition - pos).sqrMagnitude > 1e-8f ||
                Quaternion.Angle(photo.EnvSkirt.transform.localRotation, rot) > 0.01f))
            {
                photo.EnvSkirt.transform.localPosition = pos;
                photo.EnvSkirt.transform.localRotation = rot;
            }
        }

        void SyncPhotoMaterialParameters()
        {
            if (photo == null || !photo.Material || !photo.Screen) return;
            var mat = photo.Material;
            bool seated = FixedVenueAdapter.IsSeated;
            bool virtualEnv = VirtualEnvironmentManager.IsVirtualEnvironmentEffectivelyVisible;
            bool photoStereo = photo.WantStereo && photo.HasStereo;
            bool featherEnabled = Relighted.ShouldFeatherFor3DState(photoStereo);
            bool outwardMode = featherEnabled && Relighted.GetOutwardFeatherMode();
            float featherFlag = featherEnabled ? 1f : 0f;
            float outward = outwardMode ? 1f : 0f;
            var sync = Relighted.GetSyncShaderVariable();
            var glow = Relighted.GetSptialVideoGlowingMaterial();
            float rawImm = sync ? Mathf.Clamp01(sync.CurrentImmersive) : (glow ? glow.GetFloat(PropImmersive) : 0f);
            // Match flat video in virtual environments: immersive dim attenuates the environment itself
            // rather than expanding foreground edge feathering to 20cm.
            float imm = virtualEnv ? 0f : rawImm;
            float slider = glow ? glow.GetFloat(PropSliderValue) : 0.61146724f;
            float relight = sync ? Mathf.Clamp01(sync.CurrentRelightBlend) : (glow ? glow.GetFloat(PropRelightBlend) : 0f);
            float alpha = Relighted.GetCurrentPhotoVisualAlpha();
            const float eps = 0.0005f;

            bool featherChanged = Mathf.Abs(featherFlag - photo.LastFeatherEnabled) > eps;
            if (featherChanged) photo.LastFeatherEnabled = featherFlag;
            float virtualEnvFlag = virtualEnv ? 1f : 0f;
            bool virtualEnvChanged = Mathf.Abs(virtualEnvFlag - photo.LastVirtualEnv) > eps;
            if (virtualEnvChanged) { photo.LastVirtualEnv = virtualEnvFlag; mat.SetFloat(PropVirtualEnvFeather, virtualEnvFlag); }
            bool outwardChanged = Mathf.Abs(outward - photo.LastOutward) > eps;
            if (outwardChanged) { photo.LastOutward = outward; mat.SetFloat(PropOutwardFeatherMode, outward); }
            bool immChanged = Mathf.Abs(imm - photo.LastImmersive) > eps;
            if (immChanged) { photo.LastImmersive = imm; mat.SetFloat(PropImmersive, imm); }
            bool sliderChanged = Mathf.Abs(slider - photo.LastSlider) > eps;
            if (sliderChanged) { photo.LastSlider = slider; mat.SetFloat(PropSliderValue, slider); }
            bool relightChanged = Mathf.Abs(relight - photo.LastRelight) > eps;
            if (relightChanged) { photo.LastRelight = relight; mat.SetFloat(PropRelightBlend, relight); }
            bool alphaChanged = Mathf.Abs(alpha - photo.LastAlpha) > eps;
            if (alphaChanged) { photo.LastAlpha = alpha; mat.SetFloat(PropResolutionPaywallAlpha, alpha); }

            bool deviceSbs = photoStereo && photo.UseDevice && photo.DeviceStereo != null;
            float targetConvShift = 0f;
            if (deviceSbs)
            {
                ResolvePhotoDepthSettings(out _, out float conv);
                targetConvShift = (Mathf.Clamp(conv, OnDeviceDepthController.MinConvergence, OnDeviceDepthController.MaxConvergence)
                    - OnDeviceDepthController.DefaultConvergence) * 0.04f;
            }
            if (float.IsNaN(photo.LastConvergenceShift) || Mathf.Abs(targetConvShift - photo.LastConvergenceShift) > eps)
            {
                photo.LastConvergenceShift = targetConvShift;
                mat.SetFloat(PropStereoConvergenceShift, targetConvShift);
            }

            // Use local height consistently with SpatialVideoGlowing / EnvironmentScreenHole
            // so foreground corner/feather geometry aligns with outward border extension across all scales.
            Vector3 localScale = photo.Screen.transform.localScale;
            float heightRef = photo.UsesVideoSpace
                ? Mathf.Max(0.002f, Mathf.Abs(localScale.y))
                : Mathf.Max(0.1f, photo.Screen.transform.lossyScale.y);
            float aspect = Mathf.Max(0.005f, photo.Aspect);
            float extIntensity = Relighted.GetExternalIntensity();
            EnvironmentScreenHole.ComputeFlatFeatherMetrics(heightRef, aspect, featherEnabled, virtualEnv,
                Relighted.GetOutwardFeatherMode(), relight, extIntensity, out float targetCornerNorm, out float targetFeatherNorm);
            if (featherChanged || virtualEnvChanged || Mathf.Abs(heightRef - photo.LastLossyHeight) > 0.001f ||
                Mathf.Abs(targetCornerNorm - photo.LastCornerNorm) > eps || Mathf.Abs(targetFeatherNorm - photo.LastFeatherNorm) > eps)
            {
                photo.LastLossyHeight = heightRef;
                photo.LastCornerNorm = targetCornerNorm;
                photo.LastFeatherNorm = targetFeatherNorm;
                mat.SetFloat(PropScreenAspect, aspect);
                mat.SetFloat(PropCornerRNorm, targetCornerNorm);
                mat.SetFloat(PropFeatherWidth, targetFeatherNorm);
            }

            bool showBackdrop = !seated && !virtualEnv && featherEnabled &&
                !photoFloatingSuppressed &&
                photo.Screen.activeSelf && photo.Mono != null &&
                photo.Backdrop && photo.BackdropMaterial;
            if (photo.Backdrop)
            {
                bool becameVisible = !photo.Backdrop.activeSelf && showBackdrop;
                if (photo.Backdrop.activeSelf != showBackdrop) photo.Backdrop.SetActive(showBackdrop);
                if (showBackdrop)
                {
                    UpdatePhotoBorderSampleTexture();
                    SyncPhotoBackdropPose();

                    var bmat = photo.BackdropMaterial;
                    float halfW = Mathf.Max(0.001f, Mathf.Abs(localScale.x) * .5f);
                    float halfH = Mathf.Max(0.001f, Mathf.Abs(localScale.y) * .5f);
                    if (becameVisible || Mathf.Abs(halfW - photo.LastBackdropHalfW) > eps)
                    {
                        photo.LastBackdropHalfW = halfW;
                        bmat.SetFloat(PropHalfWidth, halfW);
                    }
                    if (becameVisible || Mathf.Abs(halfH - photo.LastBackdropHalfH) > eps)
                    {
                        photo.LastBackdropHalfH = halfH;
                        bmat.SetFloat(PropHalfHeight, halfH);
                    }
                    if (becameVisible || outwardChanged) bmat.SetFloat(PropOutwardFeatherMode, outward);
                    if (becameVisible || immChanged) bmat.SetFloat(PropImmersive, rawImm);
                    if (becameVisible || sliderChanged) bmat.SetFloat(PropSliderValue, slider);
                    if (becameVisible || relightChanged) bmat.SetFloat(PropRelightBlend, relight);
                    if (becameVisible || alphaChanged) bmat.SetFloat(PropResolutionPaywallAlpha, alpha);

                    var uiParent = Relighted.GetUIParentTransform();
                    float uiScale = uiParent ? uiParent.localScale.x : 1f;
                    if (becameVisible || Mathf.Abs(uiScale - photo.LastBackdropUiScale) > eps)
                    {
                        photo.LastBackdropUiScale = uiScale;
                        bmat.SetFloat(PropUIParentSize, uiScale);
                    }
                }
            }

            if (photo.EnvSkirt && photo.EnvSkirtMaterial)
            {
                var envMgr = VirtualEnvironmentManager.Instance;
                bool allowHalo = featherEnabled && envMgr != null && envMgr.FilmLinkEnabled && virtualEnv;
                bool showEnvSkirt = !seated && virtualEnv && featherEnabled &&
                    !photoFloatingSuppressed &&
                    photo.Screen.activeSelf && photo.Mono != null &&
                    (outwardMode || allowHalo);
                if (photo.EnvSkirt.activeSelf != showEnvSkirt) photo.EnvSkirt.SetActive(showEnvSkirt);
                if (showEnvSkirt)
                {
                    UpdatePhotoBorderSampleTexture();
                    SyncPhotoBackdropPose();

                    float localW = Mathf.Max(0.002f, Mathf.Abs(localScale.x));
                    float localH = Mathf.Max(0.002f, Mathf.Abs(localScale.y));
                    float skirtAspect = Mathf.Max(0.005f, localW / localH);
                    float pad = localH * EnvironmentScreenHole.HaloPadRatio;
                    float padScaleX = (localW + 2f * pad) / localW;
                    float padScaleY = (localH + 2f * pad) / localH;
                    photo.EnvSkirt.transform.localScale = new Vector3(localScale.x * padScaleX, localScale.y * padScaleY, 1f);

                    float dim = 1f - Mathf.Clamp01(extIntensity);
                    float glowStrength = allowHalo && photo.BorderSampleTex
                        ? Mathf.Lerp(0.06f, 0.16f, relight) * Mathf.Lerp(0.75f, 1.10f, dim)
                        : 0f;

                    var smat = photo.EnvSkirtMaterial;
                    smat.SetFloat(PropScreenAspect, skirtAspect);
                    smat.SetVector(PropQuadScale, new Vector4(padScaleX, padScaleY, 0f, 0f));
                    smat.SetFloat(PropCornerRNorm, targetCornerNorm);
                    smat.SetFloat(PropFeatherWidth, targetFeatherNorm);
                    smat.SetFloat(PropOutwardPad, outward);
                    smat.SetFloat(PropHoleAlpha, alpha);
                    smat.SetFloat(PropGlowStrength, glowStrength);
                    smat.SetFloat(PropGlowReach, Mathf.Lerp(0.34f, 0.54f, relight));
                }
            }
        }

        void PhotoStatus(string message)
        {
            if (photo == null) return;
            photo.Status = message ?? "";
            var summary = PhotoViewerRules.SummarizePosition(cachedPhotoIds, cachedPhotoIndex);
            var folders = cachedPhotoFolders;
            bool canPrev = summary.HasPreviousInPage || (!photo.NoEarlierPhotos && folders != null && folders.HasPrevious);
            bool canNext = summary.HasNextInPage || (!photo.NoLaterPhotos && folders != null && folders.HasNext);
            string counter = PhotoViewerRules.FormatCounter(
                summary,
                folders != null ? folders.PageNumber : 1,
                folders != null ? folders.PageCount : 1);
            string meta = string.IsNullOrEmpty(counter) ? photo.Status
                : string.IsNullOrEmpty(photo.Status) ? counter
                : counter + "  ·  " + photo.Status;
            var depthState = CurrentPhotoDepthVisual;
            photoToolbar?.UpdateState(meta, depthState, photo.UseDevice, canPrev, canNext);
        }

        internal bool TryPeekAdjacentPhoto(int direction, out CatalogMedia target, out string boundaryHint)
        {
            target = null;
            boundaryHint = direction < 0 ? "已是第一张" : "已是最后一张";
            if (photo == null || direction == 0) return false;
            int step = direction > 0 ? 1 : -1;
            int nextIdx = PhotoViewerRules.FindAdjacentPhotoIndex(cachedPhotoIds, cachedPhotoIndex, step);
            if (nextIdx >= 0 && cachedPhotoItems != null && nextIdx < cachedPhotoItems.Count)
            {
                target = cachedPhotoItems[nextIdx];
                boundaryHint = null;
                return true;
            }
            bool canCrossPage = step > 0
                ? (!photo.NoLaterPhotos && cachedPhotoFolders != null && cachedPhotoFolders.HasNext)
                : (!photo.NoEarlierPhotos && cachedPhotoFolders != null && cachedPhotoFolders.HasPrevious);
            if (canCrossPage)
            {
                target = step > 0 ? NextPagePhotoPlaceholder : PrevPagePhotoPlaceholder;
                boundaryHint = null;
                return true;
            }
            return false;
        }

        internal void PreloadAdjacentPhoto(int direction)
        {
            if (photo == null || photo.Paging || direction == 0 || cachedPhotoItems == null) return;
            int nextIdx = PhotoViewerRules.FindAdjacentPhotoIndex(cachedPhotoIds, cachedPhotoIndex, direction);
            if (nextIdx >= 0 && nextIdx < cachedPhotoItems.Count)
                StartPhotoPreload(cachedPhotoItems[nextIdx]);
        }

        internal bool SwitchAdjacentPhoto(int direction)
        {
            if (photo == null || photo.Paging || direction == 0) return false;
            StepPhoto(direction > 0 ? 1 : -1);
            return true;
        }

        void ScheduleAdjacentPhotoPreloads(int[] order)
        {
            if (photo == null || photo.Paging || order == null || cachedPhotoItems == null) return;
            for (int i = 0; i < order.Length; i++)
            {
                int targetId = order[i];
                for (int j = 0; j < cachedPhotoItems.Count; j++)
                {
                    if (cachedPhotoItems[j].PhotoId == targetId)
                    {
                        StartPhotoPreload(cachedPhotoItems[j]);
                        break;
                    }
                }
            }
        }

        void StartPhotoPreload(CatalogMedia item)
        {
            if (photo == null || item == null || item.PhotoId <= 0) return;
            if (photo.Item != null && item.PhotoId == photo.Item.PhotoId) return;
            if (photoPreloadCache.ContainsKey(item.PhotoId) || photoPreloadJobs.ContainsKey(item.PhotoId)) return;
            var job = new PhotoPreloadJob { PhotoId = item.PhotoId };
            photoPreloadJobs[item.PhotoId] = job;
            StartCoroutine(PreloadPhotoMono(item, job, photoPreloadSession));
        }

        IEnumerator PreloadPhotoMono(CatalogMedia item, PhotoPreloadJob job, int session)
        {
            int photoId = item.PhotoId;
            Texture2D tex = null;
            if (item.Source == DeviceFolderRules.SourceId)
            {
                yield return DeviceFolderScanner.LoadLocalTexture(
                    item.DeviceContentUri, item.DeviceFilePath, DeviceMediaKind.Photo, 4096, thumbnail: false,
                    t => tex = t);
                if (job.Aborted && tex)
                {
                    Destroy(tex);
                    tex = null;
                }
            }
            else
            {
                string url = CatalogTransport.Url(Network.avmOrigin, AvmFolderBrowser.PhotoPath(item, false));
                var options = DownloadedTextureParams.Default;
                options.readable = false;
                options.mipmapChain = false;
                using var request = UnityWebRequestTexture.GetTexture(url, options);
                job.Request = request;
                request.timeout = 20;
                request.redirectLimit = 0;
                string token = Network.Connections.TokenForRequest(Network.avmOrigin, url);
                if (token.Length > 0) request.SetRequestHeader("X-Access-Token", token);
                yield return request.SendWebRequest();
                job.Request = null;
                job.ResponseCode = request.responseCode;

                tex = !job.Aborted && request.result == UnityWebRequest.Result.Success
                    ? DownloadHandlerTexture.GetContent(request) : null;
            }

            if (photoPreloadJobs.TryGetValue(photoId, out var current) && ReferenceEquals(current, job))
                photoPreloadJobs.Remove(photoId);

            if (!job.Aborted && photo != null && session == photoPreloadSession && job.Ownership.IsOwnedBy(photo.Generation))
            {
                if (tex) tex.wrapMode = TextureWrapMode.Clamp;
                job.Texture = tex;
                job.Done = true;
                yield break;
            }
            job.Ownership.Clear();

            job.Done = true;
            if (!tex) yield break;
            if (photo == null || session != photoPreloadSession || job.Aborted)
            {
                Destroy(tex);
                yield break;
            }
            var desired = PhotoViewerRules.ResolvePreloadOrder(cachedPhotoIds, cachedPhotoIndex, lastPhotoStepDir);
            int curId = photo.Item != null ? photo.Item.PhotoId : 0;
            if (!PhotoViewerRules.ShouldKeepPreloadedPhoto(photoId, curId, desired) || photoPreloadCache.ContainsKey(photoId))
            {
                Destroy(tex);
                yield break;
            }
            tex.wrapMode = TextureWrapMode.Clamp;
            photoPreloadCache[photoId] = tex;
        }

        IEnumerator AwaitPreloadJob(PhotoView view, PhotoPreloadJob job, int claimGeneration)
        {
            while (!job.Done)
            {
                if (photo != view || view.Generation != claimGeneration || !job.Ownership.IsOwnedBy(claimGeneration))
                {
                    job.Ownership.ReleaseIfOwner(claimGeneration);
                    yield break;
                }
                yield return null;
            }
            // Validate ownership BEFORE touching job.Texture so a stale waiter can never steal a newer owner's texture.
            if (photo != view || view.Generation != claimGeneration || !job.Ownership.IsOwnedBy(claimGeneration))
            {
                if (job.Ownership.ReleaseIfOwner(claimGeneration) && job.Texture)
                {
                    Destroy(job.Texture);
                    job.Texture = null;
                }
                yield break;
            }
            job.Ownership.ReleaseIfOwner(claimGeneration);
            Texture2D image = job.Texture;
            job.Texture = null;
            if (!image)
            {
                view.WantStereo = false;
                view.LoadFailed = true;
                string reason = PhotoFailureReason(job.ResponseCode, stereo: false);
                UIController.GetInstance()?.ExitImmersiveUIMode();
                PhotoStatus(reason);
                ShowPhotoFeedback(reason, 2.6f);
                yield break;
            }
            view.Mono = image;
            PresentPhotoSelection();
            var desired = PhotoViewerRules.ResolvePreloadOrder(cachedPhotoIds, cachedPhotoIndex, lastPhotoStepDir);
            ScheduleAdjacentPhotoPreloads(desired);
        }

        void AbortOutOfWindowPreloadJobs(int activePhotoId, int[] desiredNeighbors)
        {
            if (photoPreloadJobs.Count == 0) return;
            List<int> cancelKeys = null;
            foreach (var kv in photoPreloadJobs)
            {
                int id = kv.Key;
                if (id == activePhotoId) continue;
                if (!PhotoViewerRules.ShouldKeepPreloadedPhoto(id, activePhotoId, desiredNeighbors))
                    (cancelKeys ??= new List<int>()).Add(id);
            }
            if (cancelKeys == null) return;
            for (int i = 0; i < cancelKeys.Count; i++)
            {
                int key = cancelKeys[i];
                if (!photoPreloadJobs.TryGetValue(key, out var job)) continue;
                photoPreloadJobs.Remove(key);
                job.Aborted = true;
                job.Ownership.Clear();
                job.Request?.Abort();
                if (job.Texture) { Destroy(job.Texture); job.Texture = null; }
            }
        }

        void ClearPhotoPreloadCache()
        {
            photoPreloadSession++;
            foreach (var kv in photoPreloadJobs)
            {
                var job = kv.Value;
                job.Aborted = true;
                job.Ownership.Clear();
                job.Request?.Abort();
                if (job.Texture) { Destroy(job.Texture); job.Texture = null; }
            }
            photoPreloadJobs.Clear();
            foreach (var kv in photoPreloadCache)
                if (kv.Value) Destroy(kv.Value);
            photoPreloadCache.Clear();
        }

        void StepPhoto(int direction)
        {
            if (photo == null || photo.Paging || direction == 0) return;
            int step = direction > 0 ? 1 : -1;
            lastPhotoStepDir = step;
            int nextIdx = PhotoViewerRules.FindAdjacentPhotoIndex(cachedPhotoIds, cachedPhotoIndex, step);
            if (nextIdx >= 0 && cachedPhotoItems != null && nextIdx < cachedPhotoItems.Count)
            {
                OpenPhoto(cachedPhotoItems[nextIdx]);
                return;
            }
            bool blockedByBoundary = step < 0 ? photo.NoEarlierPhotos : photo.NoLaterPhotos;
            var next = !blockedByBoundary ? cachedPhotoFolders?.Adjacent(step) : null;
            if (next != null)
            {
                StartCoroutine(ChangePhotoPage(photo, next, step));
                return;
            }
            string hint = step < 0 ? "已是第一张" : "已是最后一张";
            ShowPhotoFeedback(hint, 1.35f);
        }

        string CurrentPhotoSteadyStatus(PhotoView view)
        {
            if (view == null) return "";
            if (view.LoadFailed) return "图片加载失败";
            if (!view.Mono) return "正在打开图片…";
            bool stereo = view.WantStereo && view.HasStereo;
            if (view.WantStereo && !view.HasStereo)
                return view.UseDevice ? "2D · 头显正在生成 3D 图片…"
                    : view.Queued ? "2D · PC 3D 正在排队生成…" : "2D · 电脑正在生成 3D 图片…";
            bool deviceSbs = stereo && view.UseDevice && view.DeviceStereo != null;
            bool deviceDepth = stereo && view.UseDevice && !deviceSbs;
            bool pc = stereo && !view.UseDevice;
            var image = pc ? view.Stereo : (deviceSbs ? view.DeviceStereo : view.Mono);
            string label = pc ? "PC 3D · " + view.StereoModel + "单眼 "
                : deviceSbs ? "端侧 3D（原生 NPU）· 单眼 "
                : deviceDepth ? "端侧 3D · "
                : "2D · ";
            return label + ((pc || deviceSbs) ? image.width / 2 : image.width) + " × " + image.height;
        }

        IEnumerator ChangePhotoPage(PhotoView view, AvmFolderBrowser next, int direction)
        {
            int version = view.Generation;
            view.Paging = true;
            ShowPhotoFeedback(direction > 0 ? "正在加载下一页…" : "正在加载上一页…", 1.8f);
            var state = new CatalogBrowseState { Tab = AvmFolderBrowser.Photos, Folders = next };
            CatalogPage page = null;
            yield return Repository.Avm.Browse(state, "", result => page = result);
            if (photo != view || view.Generation != version) yield break;
            view.Paging = false;
            if (page == null || !string.IsNullOrEmpty(page.Message))
            {
                string msg = page?.Message ?? "翻页失败";
                PhotoStatus(CurrentPhotoSteadyStatus(view));
                ShowPhotoFeedback(msg, 2.2f);
                yield break;
            }
            var item = direction < 0 ? page.Items.FindLast(m => m.PhotoId > 0) : page.Items.Find(m => m.PhotoId > 0);
            if (item == null)
            {
                if (direction < 0) view.NoEarlierPhotos = true;
                else view.NoLaterPhotos = true;
                PhotoStatus(CurrentPhotoSteadyStatus(view));
                ShowPhotoFeedback(direction < 0 ? "已是第一张" : "已是最后一张", 1.35f);
                yield break;
            }
            ClearPhotoPreloadCache();
            var activeState = State;
            activeState.Folders = next;
            activeState.Items.Clear();
            activeState.Items.AddRange(page.Items);
            activeState.Offset = 0;
            OpenPhoto(item);
        }

        void SelectPhotoSource(bool useDevice)
        {
            if (photo == null || photo.Paging || photo.UseDevice == useDevice) return;
            if (!useDevice && photo.Item?.Source == DeviceFolderRules.SourceId)
            {
                ShowPhotoFeedback("头显本地图片仅支持端侧 3D", 2.2f);
                return;
            }
            photo.UseDevice = useDevice;
            PlayerPrefs.SetInt(PhotoDeviceKey, useDevice ? 1 : 0);
            PlayerPrefs.Save();
            if (photo.LoadFailed) { PhotoStatus(photo.Status); return; }
            // Retry with the newly chosen source after a failure. An explicit
            // return to 2D has already cleared the shared preference.
            photo.WantStereo = VideoPlayerManager.Flat3DEnabled;
            if (!photo.Mono) { PhotoStatus(photo.Status); return; }
            photo.Cancel();
            PresentPhotoSelection();
        }

        string PcPhotoUnavailableReason()
        {
            var caps = Repository.Capabilities;
            if (!caps.IsSpatialConfigured) return "请选择端侧，或在电脑端开启并同步 PC 3D 转换";
            if (!caps.IsSpatialOnline) return "电脑 PC 3D 服务未启动，请选择端侧或在电脑端启动服务";
            return !string.IsNullOrEmpty(caps.ConversionError)
                ? caps.ConversionError + "，请选择端侧"
                : "PC 3D 暂不可用，请选择端侧";
        }

        static string PhotoFailureReason(long responseCode, bool stereo) => responseCode switch {
            401 or 403 => "请重新配对电脑",
            404 => "请刷新文件夹或更新电脑端",
            413 => "图片尺寸不支持",
            422 => "图片损坏或格式不支持",
            424 => "请在电脑的「3D 转换」页下载所选图片模型",
            429 => "PC 3D 正忙，稍后再试",
            _ => stereo ? "请检查电脑上的 PC 3D 服务和模型" : "图片加载失败"
        };

        void TogglePhotoStereo()
        {
            if (photo == null || photo.Paging) return;
            if (photo.LoadFailed) { OpenPhoto(photo.Item); return; }
            if (!photo.WantStereo && !photo.UseDevice && !photo.Stereo && !Repository.Capabilities.CanUseRtx3D)
            {
                string reason = PcPhotoUnavailableReason();
                PhotoStatus(reason);
                ShowPhotoFeedback(reason, 2.6f);
                return;
            }
            // The same explicit control as flat playback. Cancelling a pending
            // switch writes 2D even while the original image is still loading.
            var decision = VideoPlayerManager.FlatButtonDecision(new PlaybackInput {
                Kind = MovieKind.Flat, PcReady = !photo.UseDevice, DeviceAvailable = photo.UseDevice,
                Current = photo.WantStereo && photo.HasStereo ? (photo.UseDevice ? DepthMode.Device : DepthMode.Pc) : DepthMode.Mono,
                Warming = photo.WantStereo && !photo.HasStereo
            });
            photo.WantStereo = decision.ButtonOn;
            if (!photo.Mono) { PhotoStatus("正在打开图片…"); return; }
            photo.Cancel();
            PresentPhotoSelection();
        }

        void PresentPhotoSelection()
        {
            DisplayPhoto(photo.WantStereo && photo.HasStereo);
            if (photo.WantStereo && !photo.HasStereo)
                StartCoroutine(photo.UseDevice ? InferPhoto(photo) : FetchPhoto(photo, true));
        }

        void ResolvePhotoDepthSettings(out float strength, out float convergence)
        {
            var ctrl = MyVulkanSurfacePlugin.Instance?.OnDeviceDepth ?? photo?.Device;
            if (ctrl)
            {
                strength = ctrl.StereoStrength;
                convergence = ctrl.Convergence;
                return;
            }
            strength = PlayerPrefs.HasKey(OnDeviceDepthController.StrengthPrefsKey)
                ? Mathf.Clamp(PlayerPrefs.GetFloat(OnDeviceDepthController.StrengthPrefsKey, OnDeviceDepthController.DefaultStereoStrength),
                    OnDeviceDepthController.MinStereoStrength, OnDeviceDepthController.MaxStereoStrength)
                : OnDeviceDepthController.DefaultStereoStrength;
            convergence = PlayerPrefs.HasKey(OnDeviceDepthController.ConvergencePrefsKey)
                ? Mathf.Clamp(PlayerPrefs.GetFloat(OnDeviceDepthController.ConvergencePrefsKey, OnDeviceDepthController.DefaultConvergence),
                    OnDeviceDepthController.MinConvergence, OnDeviceDepthController.MaxConvergence)
                : OnDeviceDepthController.DefaultConvergence;
        }

#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
        static bool TryExtractPhotoRgbaForMono2Stereo(Texture2D source, out sbyte[] rgba, out int width, out int height)
        {
            rgba = null;
            width = 0;
            height = 0;
            if (!source || source.width <= 0 || source.height <= 0) return false;
            float scale = 1f;
            int maxSide = Mathf.Max(source.width, source.height);
            if (maxSide > 1920) scale = 1920f / maxSide;
            int w = Mathf.RoundToInt(source.width * scale);
            int h = Mathf.RoundToInt(source.height * scale);
            int minSide = Mathf.Min(w, h);
            if (minSide < 100 && minSide > 0)
            {
                float up = 100f / minSide;
                w = Mathf.RoundToInt(w * up);
                h = Mathf.RoundToInt(h * up);
            }
            w = Mathf.Max(100, (w + 1) & ~1);
            h = Mathf.Max(100, (h + 1) & ~1);
            if (w > 2048 || h > 2048) return false;

            RenderTexture prevActive = RenderTexture.active;
            RenderTexture rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            Texture2D readable = null;
            try
            {
                Graphics.Blit(source, rt);
                RenderTexture.active = rt;
                readable = new Texture2D(w, h, TextureFormat.RGBA32, mipChain: false, linear: false);
                readable.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                readable.Apply(false, false);
                rgba = readable.GetRawTextureData<sbyte>().ToArray();
                if (rgba == null || rgba.Length < w * h * 4) return false;
                width = w;
                height = h;
                return true;
            }
            catch (System.Exception e)
            {
                Debug.LogWarning("[PicoMono2Stereo] Photo RGBA extract failed: " + e.Message);
                return false;
            }
            finally
            {
                RenderTexture.active = prevActive;
                if (readable) Destroy(readable);
                if (rt) RenderTexture.ReleaseTemporary(rt);
            }
        }

        static bool TryDecodeMono2StereoPhotoPacket(sbyte[] packet, out Texture2D texture)
        {
            texture = null;
            if (packet == null || packet.Length <= 8) return false;
            int sbsW = (byte)packet[0] | ((byte)packet[1] << 8) | ((byte)packet[2] << 16) | ((byte)packet[3] << 24);
            int sbsH = (byte)packet[4] | ((byte)packet[5] << 8) | ((byte)packet[6] << 16) | ((byte)packet[7] << 24);
            if (sbsW < 200 || sbsH < 100 || sbsW > 4096 || sbsH > 2048 || (sbsW & 1) != 0) return false;
            long expected = 8L + (long)sbsW * (long)sbsH * 4L;
            if (packet.Length < expected) return false;
            Texture2D tex = null;
            try
            {
                tex = new Texture2D(sbsW, sbsH, TextureFormat.RGBA32, mipChain: false, linear: false);
                tex.wrapMode = TextureWrapMode.Clamp;
                tex.SetPixelData(packet, 0, 8);
                tex.Apply(false, true);
                texture = tex;
                return true;
            }
            catch (System.Exception e)
            {
                if (tex) Destroy(tex);
                Debug.LogWarning("[PicoMono2Stereo] Photo SBS upload failed: " + e.Message);
                return false;
            }
        }
#endif

        IEnumerator InferPhoto(PhotoView view)
        {
            int version = view.Generation;
            view.Queued = false;
            PhotoStatus("2D · 头显正在生成 3D 图片…");
            yield return new WaitForSecondsRealtime(.18f);
            if (photo != view || view.Generation != version) yield break;
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
            var player = MyVulkanSurfacePlugin.Instance;
            if (player && player.IsPicoMono2StereoPreferredAndAvailable)
            {
                ResolvePhotoDepthSettings(out float strength, out _);
                if (TryExtractPhotoRgbaForMono2Stereo(view.Mono, out sbyte[] rgba, out int inW, out int inH))
                {
                    var task = System.Threading.Tasks.Task.Run(() =>
                        player.InferPicoMono2StereoPhoto(rgba, inW, inH, strength));
                    while (!task.IsCompleted)
                    {
                        yield return null;
                        if (photo != view || view.Generation != version) yield break;
                    }
                    sbyte[] packet = !task.IsFaulted && !task.IsCanceled ? task.Result : null;
                    if (TryDecodeMono2StereoPhotoPacket(packet, out Texture2D sbsTex))
                    {
                        if (photo != view || view.Generation != version)
                        {
                            Destroy(sbsTex);
                            yield break;
                        }
                        if (view.DeviceStereo) Destroy(view.DeviceStereo);
                        view.DeviceStereo = sbsTex;
                        DisplayPhoto(true);
                        yield break;
                    }
                    Debug.LogWarning("[PicoMono2Stereo] Photo inference unavailable or failed, falling back to ZipDepth");
                }
            }
#endif
            bool started = false;
            try
            {
                if (!view.Device) view.Device = view.Screen.AddComponent<OnDeviceDepthController>();
                started = view.Device.SubmitPhoto(view.Mono);
            }
            catch (System.Exception e) { Debug.LogWarning("Photo depth failed: " + e.Message); }
            double deadline = Time.realtimeSinceStartupAsDouble + 15;
            while (started && view.Device && view.Device.IsActive && Time.realtimeSinceStartupAsDouble < deadline)
            {
                if (view.HasStereo) { DisplayPhoto(true); yield break; }
                yield return null;
                if (photo != view || view.Generation != version) yield break;
            }
            if (view.Device) view.Device.Deactivate();
            view.WantStereo = false;
            const string failMsg = "已保留 2D · 端侧生成失败，可重试或选择电脑";
            PhotoStatus(failMsg);
            ShowPhotoFeedback(failMsg, 2.6f);
        }

        IEnumerator FetchPhoto(PhotoView view, bool stereo)
        {
            int version = view.Generation;
            if (view.Item?.Source == DeviceFolderRules.SourceId)
            {
                if (stereo)
                {
                    view.UseDevice = true;
                    StartCoroutine(InferPhoto(view));
                    yield break;
                }
                Texture2D localTex = null;
                yield return DeviceFolderScanner.LoadLocalTexture(
                    view.Item.DeviceContentUri, view.Item.DeviceFilePath, DeviceMediaKind.Photo, 4096, thumbnail: false,
                    t => localTex = t);
                if (photo != view || version != view.Generation)
                {
                    if (localTex) Destroy(localTex);
                    yield break;
                }
                if (!localTex)
                {
                    view.WantStereo = false;
                    view.LoadFailed = true;
                    UIController.GetInstance()?.ExitImmersiveUIMode();
                    PhotoStatus("本地图片读取失败");
                    ShowPhotoFeedback("本地图片读取失败", 2.6f);
                    yield break;
                }
                localTex.wrapMode = TextureWrapMode.Clamp;
                view.Mono = localTex;
                PresentPhotoSelection();
                var desiredLocal = PhotoViewerRules.ResolvePreloadOrder(cachedPhotoIds, cachedPhotoIndex, lastPhotoStepDir);
                ScheduleAdjacentPhotoPreloads(desiredLocal);
                yield break;
            }
            if (stereo)
            {
                if (!Repository.Capabilities.CanUseRtx3D)
                {
                    view.WantStereo = false;
                    string reason = "已显示 2D · " + PcPhotoUnavailableReason();
                    PhotoStatus(reason);
                    ShowPhotoFeedback(reason, 2.6f);
                    yield break;
                }
                view.Queued = false;
                PhotoStatus("2D · 电脑正在生成 3D 图片…");
                yield return new WaitForSecondsRealtime(.18f);
                if (photo != view || version != view.Generation) yield break;
            }
            string url = CatalogTransport.Url(stereo ? Network.spatialOrigin : Network.avmOrigin,
                AvmFolderBrowser.PhotoPath(view.Item, stereo));
            var options = DownloadedTextureParams.Default;
            options.readable = false;
            options.mipmapChain = false;
            const int MaxBusyRetries = 30;
            for (int attempt = 0; ; attempt++)
            {
                using var request = UnityWebRequestTexture.GetTexture(url, options);
                view.Request = request;
#if ABPLAYER_PICO
                // A first 4K-per-eye request can include model loading and engine setup.
                request.timeout = stereo ? 150 : 20;
#else
                request.timeout = stereo ? 120 : 20;
#endif
                request.redirectLimit = 0;
                string token = Network.Connections.TokenForRequest(Network.avmOrigin, url);
                if (token.Length > 0) request.SetRequestHeader("X-Access-Token", token);
                yield return request.SendWebRequest();
                if (photo != view || version != view.Generation) yield break;
                view.Request = null;
                Texture2D image = request.result == UnityWebRequest.Result.Success ? DownloadHandlerTexture.GetContent(request) : null;
                if (stereo && !image && request.responseCode == 429 && attempt < MaxBusyRetries)
                {
                    view.Queued = true;
                    PhotoStatus("2D · PC 3D 正在排队生成…");
                    yield return new WaitForSecondsRealtime(.45f);
                    if (photo != view || version != view.Generation || !view.WantStereo || view.UseDevice) yield break;
                    if (!Repository.Capabilities.CanUseRtx3D)
                    {
                        view.WantStereo = false;
                        view.Queued = false;
                        string reason = "已显示 2D · " + PcPhotoUnavailableReason();
                        PhotoStatus(reason);
                        ShowPhotoFeedback(reason, 2.6f);
                        yield break;
                    }
                    continue;
                }
                view.Queued = false;
                if (!image || (stereo && (image.width % 2 != 0 ||
                    Mathf.Abs((float)image.width / (2 * image.height) - (float)view.Mono.width / view.Mono.height) > .03f)))
                {
                    if (image) Destroy(image);
                    view.WantStereo = false;
                    view.LoadFailed = !stereo;
                    if (!stereo) UIController.GetInstance()?.ExitImmersiveUIMode();
                    string reason = PhotoFailureReason(request.responseCode, stereo);
                    string msg = (stereo ? "已保留 2D · " : "") + reason;
                    PhotoStatus(msg);
                    ShowPhotoFeedback(msg, 2.6f);
                    yield break;
                }
                image.wrapMode = TextureWrapMode.Clamp;
                if (stereo)
                {
                    view.Stereo = image;
                    view.StereoModel = request.GetResponseHeader("X-Photo-Model") switch {
                        "v3" => "精细 V3 · ", "v2" => "标准 V2 · ", _ => ""
                    };
                }
                else view.Mono = image;
                PresentPhotoSelection();
                if (!stereo)
                {
                    var desired = PhotoViewerRules.ResolvePreloadOrder(cachedPhotoIds, cachedPhotoIndex, lastPhotoStepDir);
                    ScheduleAdjacentPhotoPreloads(desired);
                }
                yield break;
            }
        }

        void DisplayPhoto(bool stereo)
        {
            var mat = photo.Material;
            bool deviceSbs = stereo && photo.UseDevice && photo.DeviceStereo != null;
            bool deviceDepth = stereo && photo.UseDevice && !deviceSbs;
            bool pc = stereo && !photo.UseDevice;
            var image = pc ? photo.Stereo : (deviceSbs ? photo.DeviceStereo : photo.Mono);
            float aspect = (float)photo.Mono.width / photo.Mono.height;
            photo.Aspect = aspect;
            photo.Queued = false;

            if (photo.UsesVideoSpace)
            {
                var ui = UIController.GetInstance();
                if (ui) ui.ApplyPhotoAspect(aspect);
                else
                {
                    PhotoViewerRules.ComputePhotoDisplaySize(aspect, out float w, out float h);
                    photo.Screen.transform.localScale = new Vector3(w, h, 1f);
                }
            }
            else
            {
                float height = Mathf.Min(Style.panel.y - 52, (Style.panel.x - 80) / aspect);
                photo.Screen.transform.localScale = new Vector3(height * aspect, height, 1);
            }

            mat.mainTexture = image;
            mat.SetFloat(PropStereoLayout, (pc || deviceSbs) ? 1f : 0f);
            mat.SetFloat(PropOnDevice3D, deviceDepth ? 1f : 0f);
            mat.SetTexture(PropDepthTex, deviceDepth && photo.Device ? photo.Device.ActiveDepthTexture : null);
            if (deviceDepth && photo.Device)
            {
                mat.SetFloat(PropDepthStrength, photo.Device.StereoStrength);
                mat.SetFloat(PropDepthConvergence, photo.Device.Convergence);
                mat.SetFloat(PropDepthMix, 1f);
            }
            photo.LastConvergenceShift = float.NaN;
            photo.LastLossyHeight = -1f;
            if (photo.Renderer) photo.Renderer.enabled = !photoFloatingSuppressed && !FixedVenueAdapter.IsSeated;
            photo.Screen.SetActive(true);
            SyncPhotoMaterialParameters();
            FixedVenueAdapter.SyncPhotoPresentation(mat, aspect, true);

            string label = pc ? "PC 3D · " + photo.StereoModel + "单眼 "
                : deviceSbs ? "端侧 3D（原生 NPU）· 单眼 "
                : deviceDepth ? "端侧 3D · "
                : "2D · ";
            PhotoStatus(label + ((pc || deviceSbs) ? image.width / 2 : image.width) + " × " + image.height);
        }

        void ClosePhoto(bool restore)
        {
            if (photo == null) return;
            var old = photo;
            photo = null;
            photoFloatingSuppressed = false;
            favoriteAlbum = null;
            cachedPhotoItems = null;
            cachedPhotoFolders = null;
            cachedPhotoIds.Clear();
            cachedPhotoIndex = -1;
            ClearPhotoPreloadCache();
            old.Cancel(changingImage: true);
            // Scene shutdown can destroy the screen before the catalog.
            if (old.Screen)
            {
                old.Screen.SetActive(false);
                Destroy(old.Screen);
            }
            if (old.Backdrop)
            {
                old.Backdrop.SetActive(false);
                Destroy(old.Backdrop);
            }
            if (old.BackdropMaterial) Destroy(old.BackdropMaterial);
            if (old.EnvSkirt)
            {
                old.EnvSkirt.SetActive(false);
                Destroy(old.EnvSkirt);
            }
            if (old.EnvSkirtMaterial) Destroy(old.EnvSkirtMaterial);
            if (old.BorderSampleTex)
            {
                old.BorderSampleTex.Release();
                Destroy(old.BorderSampleTex);
            }
            if (old.BorderSampleMaterial) Destroy(old.BorderSampleMaterial);
            Destroy(old.Mesh);
            Destroy(old.Material);
            if (old.Mono) Destroy(old.Mono);
            if (old.Stereo) Destroy(old.Stereo);
            if (old.DeviceStereo) Destroy(old.DeviceStereo);
            photoToolbar?.ClearFeedback();
            if (body) body.gameObject.SetActive(true);
            Presentation?.SetPhotoMode(false);
            UIController.GetInstance()?.SetPhotoViewing(false);
            if (restore) Show();
            else rebuildOnReturn = true;
        }

        void DisposePhotoResources()
        {
            ClearPhotoPreloadCache();
            photoToolbar?.Dispose();
            photoToolbar = null;
        }
    }
}
