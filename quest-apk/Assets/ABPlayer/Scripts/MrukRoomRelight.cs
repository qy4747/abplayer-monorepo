using System;
using System.Threading.Tasks;
using Meta.XR.MRUtilityKit;
using UnityEngine;
using UnityEngine.Rendering;
#if UNITY_ANDROID && !UNITY_EDITOR
using UnityEngine.Android;
#endif

namespace ABPlayer
{
    /// <summary>
    /// Optional MRUK 3D scanned-room relighting layer for Immersive Relight mode ("沉浸染光").
    /// Stays completely dormant (zero scene permissions, zero GPU cost) while the toggle is off,
    /// and seamlessly falls back to full-passthrough 3D LUT relighting if scene permission is denied
    /// or the room has not been scanned.
    /// </summary>
    internal sealed class MrukRoomRelight : MonoBehaviour
    {
        const string ShaderResourcePath = "Shaders/ABPlayerRoomRelight";
        const float FadeSpeed = 5.5f;

        // Prefer clean planar room shell (walls, floor, ceiling) over cluttered triangulated GLOBAL_MESH
        // so bunk beds, chairs, and scan clutter never produce faceted polygon outlines.
        static readonly MRUKAnchor.SceneLabels RoomShellLabels =
            MRUKAnchor.SceneLabels.WALL_FACE |
            MRUKAnchor.SceneLabels.FLOOR |
            MRUKAnchor.SceneLabels.CEILING;

        static readonly int FilteredSmooth32TexId = Shader.PropertyToID("_FilteredSmooth32Tex");
        static readonly int ScreenCenterId = Shader.PropertyToID("_ScreenCenter");
        static readonly int ScreenRightId = Shader.PropertyToID("_ScreenRight");
        static readonly int ScreenUpId = Shader.PropertyToID("_ScreenUp");
        static readonly int ScreenEmitDirId = Shader.PropertyToID("_ScreenEmitDir");
        static readonly int ScreenHalfSizeId = Shader.PropertyToID("_ScreenHalfSize");
        static readonly int ScreenAmbientColorId = Shader.PropertyToID("_ScreenAmbientColor");
        static readonly int DimAmountId = Shader.PropertyToID("_DimAmount");
        static readonly int VideoEnergyId = Shader.PropertyToID("_VideoEnergy");
        static readonly int MasterWeightId = Shader.PropertyToID("_MasterWeight");
        static readonly int UseUvEdgeFeatherId = Shader.PropertyToID("_UseUvEdgeFeather");

        Relighted scene;
        PassThroughRelight passthroughRelight;
        MyVulkanSurfacePlugin player;

        GameObject mrukHost;
        MRUK mruk;
        EffectMesh effectMesh;
        EffectMesh foreground;
        MRUKRoom foregroundRoom;
        bool sceneGranted;
        Material runtimeMaterial;

#if UNITY_ANDROID && !UNITY_EDITOR
        bool permissionRequested;
        bool permissionDeniedThisSession;
#endif
        const int MaxStartupRetries = 4;
        const float RetryDelaySeconds = 1.5f;

        bool loadAttempted;
        bool loadingRoom;
        bool hasRoomMesh;
        bool meshCurrentlyVisible;
        float currentWeight;
        int retryCount;
        float nextRetryTime;
        string diagnosticStatus = "dormant";

        internal bool HasActiveRoomMesh => hasRoomMesh && meshCurrentlyVisible && currentWeight > 0.01f;
        internal string DiagnosticStatus => diagnosticStatus;
        // Share the permission prompt, provider and retry policy. Windows do not
        // turn on film relighting or change its saved preference.
        internal MRUKRoom WindowRoom => mruk ? mruk.GetCurrentRoom() : null;
        internal bool HasForeground => sceneGranted && foregroundRoom && foreground && foreground.EffectMeshObjects.Count > 0;

        internal void RequestOcclusionRoom()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            permissionDeniedThisSession = false;
            RequestWindowRoom();
#endif
        }

        void UpdateForeground()
        {
            var room = WindowRoom;
            if (room == foregroundRoom) return;
            if (foreground) foreground.DestroyMesh();
            foregroundRoom = room;
            if (!room) return;
            if (!foreground)
            {
                foreground = ConfigureEffectMesh(mrukHost);
                // Walls and ceilings would cover the entire distant screen.
                foreground.Labels = MRUKAnchor.SceneLabels.FLOOR | MRUKAnchor.SceneLabels.TABLE |
                    MRUKAnchor.SceneLabels.COUCH | MRUKAnchor.SceneLabels.STORAGE;
            }
            foreground.CreateMesh(room);
        }

        internal void DrawForeground(RenderParams rp)
        {
            DrawRoomMesh(foreground, rp);
        }

        MaterialPropertyBlock creatorLight;
        internal void DrawCreatorLight(MeshRenderer source)
        {
            if (!sceneGranted || !hasRoomMesh || !effectMesh || !WindowRoom || !source || !source.sharedMaterial) return;
            // Only this draw uses the scan. Leave the film relight renderers and their material untouched.
            creatorLight ??= new MaterialPropertyBlock();
            creatorLight.Clear();
            if (source.HasPropertyBlock()) source.GetPropertyBlock(creatorLight);
            creatorLight.SetFloat("_ABPRoomSurface", 1f);
            creatorLight.SetMatrix("_ABPRoomFromWorld", source.transform.parent.worldToLocalMatrix);
            DrawRoomMesh(effectMesh, new RenderParams(source.sharedMaterial)
            {
                layer = source.gameObject.layer, matProps = creatorLight, shadowCastingMode = ShadowCastingMode.Off
            });
        }

        static void DrawRoomMesh(EffectMesh mesh, RenderParams rp)
        {
            foreach (var pair in mesh.EffectMeshObjects)
            {
                var part = pair.Value;
                if (part?.effectMeshGO && part.mesh)
                    Graphics.RenderMesh(rp, part.mesh, 0, part.effectMeshGO.transform.localToWorldMatrix);
            }
        }
        internal bool WindowRequestPending
        {
            get
            {
#if UNITY_ANDROID && !UNITY_EDITOR
                if (permissionRequested) return true;
#endif
                return loadingRoom || (retryCount > 0 && !loadAttempted);
            }
        }
        internal void RequestWindowRoom()
        {
            if (loadingRoom || hasRoomMesh) return;
            loadAttempted = false;
            retryCount = 0;
            nextRetryTime = 0f;
            TryActivateRoomMesh();
        }
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        internal bool RoomLookupPending => WindowRequestPending;
#endif

        internal void Initialize(Relighted owner)
        {
            scene = owner;
            passthroughRelight = owner.GetComponentInChildren<PassThroughRelight>(true);
            player = MyVulkanSurfacePlugin.Instance ?? FindFirstObjectByType<MyVulkanSurfacePlugin>();
#if UNITY_ANDROID && !UNITY_EDITOR
            sceneGranted = Permission.HasUserAuthorizedPermission(OVRPermissionsRequester.ScenePermission);
#endif
            Relighted.OnImmersiveRelightModeChanged += OnImmersiveModeChanged;
            if (Relighted.GetImmersiveRelightMode())
                TryActivateRoomMesh();
        }

        void OnImmersiveModeChanged(bool enabled)
        {
            if (enabled)
            {
                if (VirtualEnvironmentManager.IsVirtualEnvironmentEffectivelyVisible)
                {
                    currentWeight = 0f;
                    SetMeshVisible(false);
                    return;
                }
#if UNITY_ANDROID && !UNITY_EDITOR
                permissionDeniedThisSession = false;
#endif
                if (!hasRoomMesh)
                {
                    loadAttempted = false;
                    retryCount = 0;
                    nextRetryTime = 0f;
                }
                TryActivateRoomMesh();
            }
            else
            {
                currentWeight = 0f;
                SetMeshVisible(false);
            }
        }

        void OnApplicationFocus(bool focused)
        {
            if (!focused || !isActiveAndEnabled) return;
#if UNITY_ANDROID && !UNITY_EDITOR
            sceneGranted = Permission.HasUserAuthorizedPermission(OVRPermissionsRequester.ScenePermission);
#endif
            bool windows = VirtualEnvironmentManager.RoomWindowsRequested;
            if (VirtualEnvironmentManager.IsVirtualEnvironmentEffectivelyVisible && !windows) return;
            if ((windows || Relighted.GetImmersiveRelightMode() || EnvironmentScreenHole.OccludeRoom) && !hasRoomMesh && !loadingRoom)
            {
#if UNITY_ANDROID && !UNITY_EDITOR
                if (Permission.HasUserAuthorizedPermission(OVRPermissionsRequester.ScenePermission))
                {
                    permissionDeniedThisSession = false;
                    loadAttempted = false;
                    _ = LoadDeviceRoomAsync();
                }
#endif
            }
        }

        void TryActivateRoomMesh()
        {
            if (hasRoomMesh || loadingRoom || loadAttempted) return;
#if UNITY_ANDROID && !UNITY_EDITOR
            if (!Permission.HasUserAuthorizedPermission(OVRPermissionsRequester.ScenePermission))
            {
                if (permissionRequested || permissionDeniedThisSession) return;
                permissionRequested = true;
                var callbacks = new PermissionCallbacks();
                callbacks.PermissionGranted += permissionName =>
                {
                    permissionRequested = false;
                    permissionDeniedThisSession = false;
                    sceneGranted = true;
                    if (this && isActiveAndEnabled && (Relighted.GetImmersiveRelightMode() || VirtualEnvironmentManager.RoomWindowsRequested || EnvironmentScreenHole.OccludeRoom))
                        _ = LoadDeviceRoomAsync();
                };
                callbacks.PermissionDenied += permissionName =>
                {
                    permissionRequested = false;
                    permissionDeniedThisSession = true;
                    diagnosticStatus = "fallback:permission_denied";
                    Debug.Log("[MrukRoomRelight] Scene permission denied; using full-passthrough LUT fallback.");
                };
                Permission.RequestUserPermission(OVRPermissionsRequester.ScenePermission, callbacks);
                return;
            }
            _ = LoadDeviceRoomAsync();
#else
            // In Unity Editor / desktop preview, skip Quest device scene loading cleanly and stay on full-passthrough fallback.
            loadAttempted = true;
            diagnosticStatus = "fallback:editor";
#endif
        }

        bool EnsureMaterial()
        {
            if (runtimeMaterial) return true;
            var shader = Resources.Load<Shader>(ShaderResourcePath);
            if (!shader) shader = Shader.Find("Hidden/ABPlayer/RoomRelight3D");
            if (!shader)
            {
                Debug.LogWarning("[MrukRoomRelight] Room relight shader unavailable; using full-passthrough fallback.");
                return false;
            }
            runtimeMaterial = new Material(shader)
            {
                name = "ABPlayer Room Relight 3D (Runtime)",
                hideFlags = HideFlags.DontSave
            };
            return true;
        }

        bool EnsureMrukComponents()
        {
            if (!EnsureMaterial()) return false;
            if (mruk && effectMesh) return true;

            var existing = MRUK.Instance;
            if (existing)
            {
                mruk = existing;
                if (!mrukHost)
                {
                    mrukHost = new GameObject("ABPlayerMRUKEffectMesh");
                    mrukHost.SetActive(false);
                    mrukHost.transform.SetParent(transform, false);
                    effectMesh = ConfigureEffectMesh(mrukHost);
                    mrukHost.SetActive(true);
                }
                return true;
            }

            mrukHost = new GameObject("ABPlayerMRUKHost");
            mrukHost.SetActive(false);
            mrukHost.transform.SetParent(transform, false);

            mruk = mrukHost.AddComponent<MRUK>();
            mruk.SceneSettings = new MRUK.MRUKSettings
            {
                DataSource = MRUK.SceneDataSource.Device,
                LoadSceneOnStartup = false
            };
            effectMesh = ConfigureEffectMesh(mrukHost);
            mrukHost.SetActive(true);
            return true;
        }

        EffectMesh ConfigureEffectMesh(GameObject host)
        {
            var em = host.AddComponent<EffectMesh>();
            em.SpawnOnStart = MRUK.RoomFilter.None;
            em.MeshMaterial = runtimeMaterial;
            em.Colliders = false;
            em.CastShadow = false;
            em.CutHoles = 0;
            em.HideMesh = true;
            em.Layer = 0;
            em.textureCoordinateModes = new[]
            {
                new EffectMesh.TextureCoordinateModes
                {
                    WallU = EffectMesh.WallTextureCoordinateModeU.STRETCH_SECTION,
                    WallV = EffectMesh.WallTextureCoordinateModeV.STRETCH,
                    AnchorUV = EffectMesh.AnchorTextureCoordinateMode.STRETCH
                }
            };
            return em;
        }

        async Task LoadDeviceRoomAsync()
        {
            if (loadingRoom || hasRoomMesh) return;
            loadingRoom = true;
            loadAttempted = true;
            try
            {
                if (!EnsureMrukComponents()) return;

                MRUKRoom room = mruk.GetCurrentRoom();
                if (room == null)
                {
                    // Never force Meta Space Setup mid-playback; gracefully fall back to full-passthrough LUT if unscanned.
                    var result = await mruk.LoadSceneFromDevice(requestSceneCaptureIfNoDataFound: false, removeMissingRooms: true);
                    if (!this || !isActiveAndEnabled) return;
                    if (result != MRUK.LoadDeviceResult.Success)
                    {
                        diagnosticStatus = $"fallback:{result}";
                        bool retryable = result == MRUK.LoadDeviceResult.NotInitialized
                            || result == MRUK.LoadDeviceResult.DiscoveryOngoing
                            || (result == MRUK.LoadDeviceResult.NoRoomsFound && retryCount < 2);
                        if (retryable && retryCount < MaxStartupRetries)
                        {
                            retryCount++;
                            loadAttempted = false;
                            nextRetryTime = Time.unscaledTime + RetryDelaySeconds;
                            Debug.Log($"[MrukRoomRelight] LoadSceneFromDevice returned {result}; retry {retryCount}/{MaxStartupRetries} in {RetryDelaySeconds:0.0}s.");
                        }
                        else
                        {
                            Debug.Log($"[MrukRoomRelight] LoadSceneFromDevice returned {result}; using full-passthrough LUT fallback.");
                        }
                        return;
                    }
                    room = mruk.GetCurrentRoom();
                }

                if (!this || !isActiveAndEnabled || room == null || !effectMesh) return;

                bool hasRoomShell = false;
                bool hasGlobalMesh = false;
                if (room.Anchors != null)
                {
                    for (int i = 0; i < room.Anchors.Count; i++)
                    {
                        var anchor = room.Anchors[i];
                        if (!anchor) continue;
                        if (anchor.HasAnyLabel(MRUKAnchor.SceneLabels.WALL_FACE))
                            hasRoomShell = true;
                        if (anchor.HasAnyLabel(MRUKAnchor.SceneLabels.GLOBAL_MESH))
                            hasGlobalMesh = true;
                    }
                }

                if (!hasRoomShell && !hasGlobalMesh)
                {
                    diagnosticStatus = "fallback:no_shell_or_mesh";
                    Debug.Log("[MrukRoomRelight] Room has no wall shell or global mesh; using full-passthrough LUT fallback.");
                    return;
                }

                // Prefer clean flat room shell (WALL_FACE/FLOOR/CEILING); only fall back to GLOBAL_MESH if absent.
                bool usingRoomShell = hasRoomShell;
                if (runtimeMaterial)
                    runtimeMaterial.SetFloat(UseUvEdgeFeatherId, usingRoomShell ? 1f : 0f);
                effectMesh.Labels = usingRoomShell ? RoomShellLabels : MRUKAnchor.SceneLabels.GLOBAL_MESH;
                effectMesh.CutHoles = 0;
                effectMesh.MeshMaterial = runtimeMaterial;
                effectMesh.HideMesh = true;
                effectMesh.CreateMesh(room);

                int renderedCount = 0;
                foreach (var kv in effectMesh.EffectMeshObjects)
                {
                    var go = kv.Value?.effectMeshGO;
                    if (!go) continue;
                    go.layer = 0;
                    if (go.TryGetComponent<MeshRenderer>(out var mr))
                    {
                        mr.sharedMaterial = runtimeMaterial;
                        mr.shadowCastingMode = ShadowCastingMode.Off;
                        mr.receiveShadows = false;
                        mr.enabled = false;
                        renderedCount++;
                    }
                }

                hasRoomMesh = renderedCount > 0;
                meshCurrentlyVisible = false;
                string meshKind = usingRoomShell ? "RoomShell" : "GLOBAL_MESH";
                diagnosticStatus = hasRoomMesh
                    ? $"active:{meshKind}({renderedCount})"
                    : "fallback:zero_meshes";
                Debug.Log(hasRoomMesh
                    ? $"[MrukRoomRelight] Activated 3D room relight ({meshKind}, {renderedCount} mesh(es))."
                    : "[MrukRoomRelight] Room loaded with 0 renderable meshes; using full-passthrough LUT fallback.");
            }
            catch (Exception ex)
            {
                diagnosticStatus = $"fallback:exception:{ex.GetType().Name}";
                Debug.LogWarning($"[MrukRoomRelight] Room mesh setup failed ({ex.Message}); using full-passthrough LUT fallback.");
                hasRoomMesh = false;
            }
            finally
            {
                loadingRoom = false;
            }
        }

        void LateUpdate()
        {
            if (!scene) return;
            if (!player) player = MyVulkanSurfacePlugin.Instance;
            if (!passthroughRelight) passthroughRelight = scene.GetComponentInChildren<PassThroughRelight>(true);

            bool suppressForVirtualEnv = VirtualEnvironmentManager.IsVirtualEnvironmentEffectivelyVisible;
            bool immersiveMode = !suppressForVirtualEnv && Relighted.GetImmersiveRelightMode();
            bool needForeground = sceneGranted && EnvironmentScreenHole.OccludeRoom;
            if ((immersiveMode || VirtualEnvironmentManager.RoomWindowsRequested || needForeground) &&
                !hasRoomMesh && !loadingRoom && !loadAttempted && Time.unscaledTime >= nextRetryTime)
                TryActivateRoomMesh();
            if (needForeground && mrukHost && !loadingRoom) UpdateForeground();

            bool playing = player && player.HasFrame && player.VideoTexture &&
                !player.IsPanoMode.Value && !suppressForVirtualEnv &&
                !Relighted.GetNotInFeedOrJustSwitchedToAFeedButNoVideoPlaying();
            var screen = scene.screenTransform;

            float targetWeight = immersiveMode && hasRoomMesh && playing && screen && runtimeMaterial
                ? Relighted.GetCurrentFlatVideoVisualAlpha()
                : 0f;

            float dt = Mathf.Min(Time.unscaledDeltaTime, 1f / 20f);
            currentWeight = Mathf.MoveTowards(currentWeight, targetWeight, dt * FadeSpeed);

            if (currentWeight <= 0.001f || !runtimeMaterial || !hasRoomMesh)
            {
                SetMeshVisible(false);
                return;
            }

            SetMeshVisible(true);

            float intensity = Mathf.Clamp01(Relighted.GetExternalIntensity());
            float dim = 1f - intensity;
            Vector3 lossy = screen.lossyScale;

            if (scene.filteredsmooth32Texture)
                runtimeMaterial.SetTexture(FilteredSmooth32TexId, scene.filteredsmooth32Texture);
            runtimeMaterial.SetVector(ScreenCenterId, screen.position);
            runtimeMaterial.SetVector(ScreenRightId, screen.right);
            runtimeMaterial.SetVector(ScreenUpId, screen.up);
            // ABPlayer's screen transform points +Z away from the viewer; -forward faces into the room.
            runtimeMaterial.SetVector(ScreenEmitDirId, -screen.forward);
            runtimeMaterial.SetVector(ScreenHalfSizeId, new Vector4(
                Mathf.Max(0.1f, Mathf.Abs(lossy.x) * 0.5f),
                Mathf.Max(0.1f, Mathf.Abs(lossy.y) * 0.5f), 0f, 0f));
            runtimeMaterial.SetColor(ScreenAmbientColorId, passthroughRelight ? passthroughRelight.AmbientTint : Color.white);
            runtimeMaterial.SetFloat(DimAmountId, dim);
            runtimeMaterial.SetFloat(VideoEnergyId, passthroughRelight ? passthroughRelight.VideoEnergy : 0.6f);
            runtimeMaterial.SetFloat(MasterWeightId, currentWeight);
        }

        void SetMeshVisible(bool visible)
        {
            if (meshCurrentlyVisible == visible && (!effectMesh || effectMesh.HideMesh == !visible)) return;
            meshCurrentlyVisible = visible;
            if (!effectMesh) return;
            effectMesh.HideMesh = !visible;
            foreach (var kv in effectMesh.EffectMeshObjects)
            {
                var go = kv.Value?.effectMeshGO;
                if (go && go.TryGetComponent<MeshRenderer>(out var mr))
                    mr.enabled = visible;
            }
        }

        void OnDestroy()
        {
            Relighted.OnImmersiveRelightModeChanged -= OnImmersiveModeChanged;
            SetMeshVisible(false);
            if (effectMesh) effectMesh.DestroyMesh();
            if (foreground) foreground.DestroyMesh();
            if (mrukHost) Destroy(mrukHost);
            if (runtimeMaterial) Destroy(runtimeMaterial);
        }
    }
}
