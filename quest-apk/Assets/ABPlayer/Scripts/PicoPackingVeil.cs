#if ABPLAYER_PICO
using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace ABPlayer
{
    /// <summary>
    /// World-locked screen-aperture optical veil that hides the 1-2 frame asynchronous
    /// packing=1 <-> packing=2 mismatch on PICO's Underlay Quad without sacrificing
    /// full-width 4K/6K/8K mono clarity. Renders strictly inside the screen hole
    /// (Queue=Transparent-110, Porter-Duff DstOver) and stays disabled (0 GPU cost) when idle.
    /// </summary>
    [DefaultExecutionOrder(108)] // After EnvironmentScreenHole (105), before PicoVideoLayer (110).
    internal sealed class PicoPackingVeil : MonoBehaviour
    {
        const float RampInDuration = 0.065f;
        const float RampOutDuration = 0.095f;
        const float MaxHoldDuration = 0.35f;
        const int SettleFramesAfterPackingAck = 2;

        enum Phase { Idle, RampIn, Holding, RampOut }

        static readonly int MainTexId = Shader.PropertyToID("_MainTex");
        static readonly int HasVideoTexId = Shader.PropertyToID("_HasVideoTex");
        static readonly int StereoLayoutId = Shader.PropertyToID("_StereoLayout");
        static readonly int SourceIsGammaId = Shader.PropertyToID("_SourceIsGamma");
        static readonly int ToneGainId = Shader.PropertyToID("_VideoToneGain");
        static readonly int ToneOffsetId = Shader.PropertyToID("_VideoToneOffset");
        static readonly int SaturationId = Shader.PropertyToID("_VideoSaturation");
        static readonly int ScreenAspectId = Shader.PropertyToID("_ScreenAspect");
        static readonly int CornerId = Shader.PropertyToID("_CornerRNorm");
        static readonly int FeatherId = Shader.PropertyToID("_FeatherWidth");
        static readonly int EnvHoleActiveId = Shader.PropertyToID("_EnvHoleActive");
        static readonly int VeilMixId = Shader.PropertyToID("_VeilMix");
        static readonly int WaveProgressId = Shader.PropertyToID("_WaveProgress");
        static readonly int WaveStrengthId = Shader.PropertyToID("_WaveStrength");

        MyVulkanSurfacePlugin player;
        MeshRenderer veilRenderer;
        Material veilMaterial;
        Mesh quadMesh;
        float lastMeshW = -1f, lastMeshH = -1f, lastMeshR = -1f;
        Vector3 lastMeshScale;

        Phase phase = Phase.Idle;
        int targetPacking;
        Action pendingOnCovered;
        float veilMix;
        float waveProgress;
        double holdStartedAt;
        int coverFramesBeforeDispatch;
        int ackSettleFramesLeft;

        public bool IsActive => phase != Phase.Idle;

        public void Initialize(MyVulkanSurfacePlugin owner)
        {
            player = owner;
            EnsureVisuals();
        }

        void EnsureVisuals()
        {
            if (veilRenderer && veilMaterial) return;
            var shader = Resources.Load<Shader>("Shaders/ABPlayerPicoPackingVeil");
            if (!shader || !shader.isSupported) return;

            var mf = GetComponent<MeshFilter>();
            if (!mf) mf = gameObject.AddComponent<MeshFilter>();
            if (!quadMesh)
            {
                quadMesh = new Mesh { name = "PicoPackingVeilQuad", hideFlags = HideFlags.DontSave };
                quadMesh.MarkDynamic();
                ScreenCurvatureMesh.BuildCurvedQuad(quadMesh, 1f, 1f, 0f, Vector3.one);
            }
            mf.sharedMesh = quadMesh;

            veilRenderer = GetComponent<MeshRenderer>();
            if (!veilRenderer) veilRenderer = gameObject.AddComponent<MeshRenderer>();
            veilMaterial = new Material(shader) { hideFlags = HideFlags.DontSave };
            veilRenderer.sharedMaterial = veilMaterial;
            veilRenderer.shadowCastingMode = ShadowCastingMode.Off;
            veilRenderer.receiveShadows = false;
            veilRenderer.lightProbeUsage = LightProbeUsage.Off;
            veilRenderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
            veilRenderer.enabled = false;
        }

        /// <summary>
        /// Smoothly veils the screen aperture, invokes <paramref name="onCovered"/> once the aperture
        /// is 100% occluded, waits until PicoVideoLayer acknowledges <paramref name="expectedPacking"/>
        /// plus settle frames, then sweeps the optical wave out.
        /// </summary>
        public bool BeginTransition(int expectedPacking, Action onCovered)
        {
            EnsureVisuals();
            if (!veilRenderer || !veilMaterial || !player)
            {
                onCovered?.Invoke();
                return false;
            }

            targetPacking = expectedPacking;
            pendingOnCovered = onCovered;
            ackSettleFramesLeft = -1;

            if (phase == Phase.Idle)
            {
                veilMix = 0f;
                waveProgress = 0f;
                coverFramesBeforeDispatch = 1;
                phase = Phase.RampIn;
            }
            else if (phase == Phase.Holding && coverFramesBeforeDispatch <= 0)
            {
                // Opaque cover is already on screen: dispatch immediately and wait for the new packing.
                veilMix = 1f;
                waveProgress = Mathf.Clamp(waveProgress, 0.35f, 0.55f);
                EnterHolding(alreadyCoveredOnDisplay: true);
            }
            else
            {
                // Mid RampIn or RampOut: smoothly reverse back to full coverage from current mix.
                coverFramesBeforeDispatch = 1;
                phase = Phase.RampIn;
            }

            UpdateVisuals();
            return true;
        }

        public void ReleaseToFadeOut()
        {
            pendingOnCovered = null;
            ackSettleFramesLeft = -1;
            coverFramesBeforeDispatch = 0;
            if (phase != Phase.Idle)
                phase = Phase.RampOut;
        }

        public void CancelPendingAndHide(bool invokePending = false)
        {
            var cb = pendingOnCovered;
            pendingOnCovered = null;
            phase = Phase.Idle;
            veilMix = 0f;
            waveProgress = 0f;
            coverFramesBeforeDispatch = 0;
            ackSettleFramesLeft = -1;
            if (veilRenderer && veilRenderer.enabled) veilRenderer.enabled = false;
            if (invokePending) cb?.Invoke();
        }

        void EnterHolding(bool alreadyCoveredOnDisplay)
        {
            phase = Phase.Holding;
            veilMix = 1f;
            holdStartedAt = Time.realtimeSinceStartupAsDouble;
            ackSettleFramesLeft = -1;
            if (alreadyCoveredOnDisplay)
            {
                coverFramesBeforeDispatch = 0;
                var cb = pendingOnCovered;
                pendingOnCovered = null;
                cb?.Invoke();
            }
            else
            {
                // Submit 1 full rendered frame with _VeilMix == 1.0 before triggering the native packing swap.
                coverFramesBeforeDispatch = 1;
            }
        }

        void LateUpdate()
        {
            if (phase == Phase.Idle)
            {
                if (veilRenderer && veilRenderer.enabled) veilRenderer.enabled = false;
                return;
            }

            bool canRender = player && player.FlatOverlayVisible && !player.UsingMeshVideoOutput &&
                !player.IsPanoMode.Value && player.PicoVideoPlane && !VirtualEnvironmentManager.ScreenHiddenForTransition;
            if (!canRender)
            {
                // Never drop a pending native command if the player hides or switches routes mid-veil.
                CancelPendingAndHide(invokePending: true);
                return;
            }

            float dt = Mathf.Clamp(Time.unscaledDeltaTime, 0.001f, 0.05f);
            switch (phase)
            {
                case Phase.RampIn:
                    veilMix = Mathf.MoveTowards(veilMix, 1f, dt / RampInDuration);
                    waveProgress = Mathf.MoveTowards(waveProgress, 0.42f, dt / (RampInDuration * 1.4f));
                    if (veilMix >= 0.999f)
                        EnterHolding(alreadyCoveredOnDisplay: false);
                    break;

                case Phase.Holding:
                    veilMix = 1f;
                    waveProgress = Mathf.MoveTowards(waveProgress, 0.62f, dt * 1.4f);
                    if (coverFramesBeforeDispatch > 0)
                    {
                        coverFramesBeforeDispatch--;
                        if (coverFramesBeforeDispatch == 0 && pendingOnCovered != null)
                        {
                            holdStartedAt = Time.realtimeSinceStartupAsDouble;
                            var cb = pendingOnCovered;
                            pendingOnCovered = null;
                            cb.Invoke();
                        }
                        break;
                    }
                    int curPacking = player.PicoFlatPacking;
                    if (curPacking == targetPacking)
                    {
                        if (ackSettleFramesLeft < 0) ackSettleFramesLeft = SettleFramesAfterPackingAck;
                        else ackSettleFramesLeft--;
                    }
                    double held = Time.realtimeSinceStartupAsDouble - holdStartedAt;
                    if ((ackSettleFramesLeft == 0) || held >= MaxHoldDuration)
                        phase = Phase.RampOut;
                    break;

                case Phase.RampOut:
                    veilMix = Mathf.MoveTowards(veilMix, 0f, dt / RampOutDuration);
                    waveProgress = Mathf.MoveTowards(waveProgress, 1f, dt / RampOutDuration);
                    if (veilMix <= 0.001f)
                    {
                        CancelPendingAndHide(invokePending: false);
                        return;
                    }
                    break;
            }

            UpdateVisuals();
        }

        void UpdateVisuals()
        {
            if (!veilRenderer || !veilMaterial || !player) return;
            Transform plane = player.PicoVideoPlane;
            float curveRadius = player.ActiveFlatCurveRadius;
            Transform anchor = curveRadius > 0f
                ? (player.FlatScreenAnchorTransform ?? Relighted.GetScreenTransform() ?? plane)
                : plane;
            if (!anchor)
            {
                if (veilRenderer.enabled) veilRenderer.enabled = false;
                return;
            }

            Vector3 scale = anchor.lossyScale;
            transform.SetPositionAndRotation(anchor.position, anchor.rotation);
            transform.localScale = scale;

            float w = Mathf.Max(0.05f, Mathf.Abs(scale.x));
            float h = Mathf.Max(0.05f, Mathf.Abs(scale.y));
            if (Mathf.Abs(w - lastMeshW) > 0.001f || Mathf.Abs(h - lastMeshH) > 0.001f ||
                Mathf.Abs(curveRadius - lastMeshR) > 0.001f || (scale - lastMeshScale).sqrMagnitude > 1e-6f)
            {
                lastMeshW = w;
                lastMeshH = h;
                lastMeshR = curveRadius;
                lastMeshScale = scale;
                ScreenCurvatureMesh.BuildCurvedQuad(quadMesh, w, h, curveRadius, scale);
            }
            float aspect = Mathf.Clamp(w / h, 0.2f, 5f);

            var screen = Relighted.GetScreenTransform();
            float localScaleY = screen ? screen.localScale.y : h;
            var sync = Relighted.GetSyncShaderVariable();
            float relightBlend = sync ? Mathf.Clamp01(sync.CurrentRelightBlend) : (Relighted.GetImmersiveRelightMode() ? 1f : 0f);
            float intensity = Mathf.Clamp01(Relighted.GetExternalIntensity());
            bool featherEnabled = Relighted.IsVideoFeatherEnabled();

            float cornerNorm = 0f;
            float featherNorm = 0f;
            if (!FixedVenueAdapter.IsSeated)
            {
                EnvironmentScreenHole.ComputeHoleFeatherMetrics(
                    localScaleY, aspect, relightBlend, intensity,
                    featherEnabled, Relighted.GetOutwardFeatherMode(),
                    out cornerNorm, out featherNorm, out _);
            }

            bool envHoleActive = VirtualEnvironmentManager.Instance && VirtualEnvironmentManager.Instance.ScreenHolePunchingActive;
            Texture videoTex = player.VideoTexture;
            bool hasTex = videoTex != null;
            if (hasTex) veilMaterial.SetTexture(MainTexId, videoTex);
            veilMaterial.SetFloat(HasVideoTexId, hasTex ? 1f : 0f);
            veilMaterial.SetFloat(StereoLayoutId, player.VideoTextureLayout);
            veilMaterial.SetFloat(SourceIsGammaId, Application.platform == RuntimePlatform.Android && QualitySettings.activeColorSpace == ColorSpace.Linear ? 1f : 0f);
            veilMaterial.SetVector(ToneGainId, player.ToneGain);
            veilMaterial.SetVector(ToneOffsetId, player.ToneOffset);
            veilMaterial.SetFloat(SaturationId, player.ToneSaturation);
            veilMaterial.SetFloat(ScreenAspectId, aspect);
            veilMaterial.SetFloat(CornerId, cornerNorm);
            veilMaterial.SetFloat(FeatherId, featherNorm);
            veilMaterial.SetFloat(EnvHoleActiveId, envHoleActive ? 1f : 0f);
            veilMaterial.SetFloat(VeilMixId, Mathf.SmoothStep(0f, 1f, veilMix));
            veilMaterial.SetFloat(WaveProgressId, waveProgress);
            veilMaterial.SetFloat(WaveStrengthId, 1.0f);

            if (!veilRenderer.enabled) veilRenderer.enabled = true;
        }

        void OnDisable()
        {
            CancelPendingAndHide(invokePending: true);
        }

        void OnDestroy()
        {
            CancelPendingAndHide(invokePending: false);
            if (veilMaterial)
            {
                if (Application.isPlaying) Destroy(veilMaterial);
                else DestroyImmediate(veilMaterial);
                veilMaterial = null;
            }
            if (quadMesh)
            {
                if (Application.isPlaying) Destroy(quadMesh);
                else DestroyImmediate(quadMesh);
                quadMesh = null;
            }
        }
    }
}
#endif
