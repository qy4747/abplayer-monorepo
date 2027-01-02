#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
using System;
using System.Collections;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.XR;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace ABPlayer.FieldDebug
{
    // Main thread only. Keep high-rate samples numeric, buffered and separate from event JSON.
    internal sealed class PicoFieldTrace
    {
        internal static PicoFieldTrace Current { get; private set; }
        const string Columns =
            "frame,t_ms,dt_us,refresh_mhz,vr_focus,input_focus,can_submit,system_mode,gc0," +
            "timing_start_ticks,cpu_us,main_us,render_us,present_wait_us,gpu_us," +
            "xr_app_gpu_us,xr_compositor_us,motion_to_photon_us,xr_dropped,xr_presented," +
            "eye_scale_1000,viewport_1000,scene_ffr_requested,ffr_unavailable," +
            "l_active,l_gaze,l_system_aim,l_source,l_activate_1000,l_pinch_1000,l_gap_um,l_armed,l_pressed,l_drag,l_filter_mdeg,l_pointer,l_ray," +
            "r_active,r_gaze,r_system_aim,r_source,r_activate_1000,r_pinch_1000,r_gap_um,r_armed,r_pressed,r_drag,r_filter_mdeg,r_pointer,r_ray," +
            "grid_active,grid_drag,offset_100,velocity_y,viewport_h,first,last,loading," +
            "pointer,drag_begin,drag_count,drag_dy_100,drag_end,binds,windows,window_us,cover_queue,cover_loads,cover_cached," +
            "cover_starts,cover_ready,cover_failed,cover_get_us,cover_pixels," +
            "redraws,cursors,pose_redraws,redraw_cpu_us,rt_w,rt_h,quads,quad_errors,quad_cpu_us,panel_submits,panel_result,panel_valid," +
            "head_move_um,head_turn_mdeg,panel_move_um,panel_turn_mdeg," +
            "video_submits,video_result,video_cpu_us,panorama,warmup,packing,surface_w,surface_h,previous_probe_us," +
            "panel_overlay,panel_depth,video_depth,ui_before_video,chrome_visible,toolbar_alpha_1000,settings_open,immersive_ui," +
            "env_open,env_hovered,env_alpha_1000,panel_index,popup_index,popup_depth,popup_valid,popup_result,cursor_index,cursor_depth," +
            "room_level_1000,relight_1000,room_mesh,feather,room_sampled,room_cutout,light_mean_r_10000,light_mean_g_10000,light_mean_b_10000,room_alpha_1000," +
            "room_surface_1000,light_peak_r,light_peak_g,light_peak_b," +
            "light_buffer,light_seq,light_pts_ms,light_triangles,light_probe_buffer,light_probe_frame," +
            "light_left_r,light_left_g,light_left_b,light_right_r,light_right_g,light_right_b," +
            "light_top_r,light_top_g,light_top_b,light_bottom_r,light_bottom_g,light_bottom_b,light_synced_rgb," +
            "light_swap_seq_at_import,light_swap_to_import_us,light_tops," +
            "room_mean_ready,room_tint_state,room_gain_r,room_gain_g,room_gain_b,room_fill_r,room_fill_g,room_fill_b," +
            "edge_focus_1000,edge_slider_1000,edge_outward," +
            "xr_state,can_submit_video,scene_panel,scene_layout,flat_visible,video_buffer,scene_video_seq,scene_video_pts_ms," +
            "room_requested,room_sdk_enabled,popup_create_id,popup_create_us,popup_layer_id,popup_copy_us,popup_copy_miss," +
            "cover_memory_hits,cover_disk_hits,cover_bili_web,cover_prefetches,cover_wait_us";

#if UNITY_ANDROID && !UNITY_EDITOR
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct FrameCounts
        {
            public int empty, noRoom, oneRoom, multiRoom, unknown, failed, lastFailure, pausedRoomSkipped;
        }
        [System.Runtime.InteropServices.DllImport("vulkansurface")]
        static extern void PicoRoomFrameCounts(int enabled, out FrameCounts counts);
#endif
        internal void SampleComposition(bool stopping = false)
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            PicoRoomFrameCounts(stopping ? 0 : 1, out var counts);
            var player = MyVulkanSurfacePlugin.Instance;
            FieldDebugRecorder.RecordCustomEvent("pico_composition", new {
                counts.empty, counts.noRoom, counts.oneRoom, counts.multiRoom, counts.unknown,
                counts.pausedRoomSkipped,
                panoMesh = player && player.HasPicoPanoramaMesh,
                panoVisible = player && player.PicoPanoramaVisible,
                panoFade = player ? player.PicoPanoramaFade : 0f,
                counts.failed, lastFailure = counts.failed > 0 ? counts.lastFailure : 0,
                thermal = FieldDebugAndroidBridge.ThermalStatus()
            });
#endif
        }

        struct Counters
        {
            internal int pointer, dragBegin, moves, dragEnd, binds, windows, windowUs;
            internal float dragY;
            internal int coverStarts, coverReady, coverFailed, coverUs, pixels;
            internal int memoryHits, diskHits, biliWeb, prefetches, coverWaitUs;
            internal int redraws, cursors, poses, redrawUs, quads, errors, quadUs, panels, panelResult, panelValid;
            internal int headMove, headTurn, panelMove, panelTurn;
            internal int videos, videoResult, videoUs, panorama, warmup, packing, width, height;
            internal int panelOverlay, panelDepth, videoDepth, uiBeforeVideo;
            internal int panelIndex, popupIndex, popupDepth, popupValid, popupResult, cursorIndex, cursorDepth;
            internal int popupCreateId, popupCreateUs, popupLayerId, popupCopyUs, popupCopyMiss;
            internal int ffr, unavailable, refresh;
        }

        readonly StreamWriter output;
        readonly double started;
        readonly FrameTiming[] timings = new FrameTiming[1];
        readonly char[] row = new char[2048];
        OVRCameraRig rig;
        XRDisplaySubsystem display;
        Counters counts;
        Pose lastEye, lastPanel;
        int poseFrame = -1, rowLength, frames, previousUs, rtW, rtH;

        PicoFieldTrace(string dir, double start)
        {
            started = start;
            output = new StreamWriter(Path.Combine(dir, "pico_frames.csv"), false, new UTF8Encoding(false), 65536);
        }

        internal static void Begin(MonoBehaviour owner, string dir, double start)
        {
            try
            {
                Current = new PicoFieldTrace(dir, start);
                Current.output.WriteLine(Columns);
#if UNITY_ANDROID && !UNITY_EDITOR
                PicoRoomFrameCounts(1, out _);
#endif
                owner.StartCoroutine(Current.SampleFrames());
            }
            catch (Exception ex) { Current?.End(); ReportError(ex); }
        }

        IEnumerator SampleFrames()
        {
            var end = new WaitForEndOfFrame();
            while (Current == this)
            {
                yield return end;
                if (Current != this) yield break;
                try { Sample(); }
                catch (Exception ex) { End(); ReportError(ex); }
            }
        }

        internal void End()
        {
            Current = null;
            SampleComposition(true);
            try { output.Dispose(); }
            catch (Exception ex) { ReportError(ex); }
            FieldDebugRecorder.RecordCustomEvent("pico_trace", new { frames });
        }

        static void ReportError(Exception ex)
        {
            FieldDebugRecorder.RecordCustomEvent("pico_trace_error", new { error = ex.GetType().Name });
            Debug.LogWarning("[FieldDebug] PICO frame trace stopped: " + ex.Message);
        }

        internal void Flush()
        {
            try { output.Flush(); }
            catch (Exception ex) { End(); ReportError(ex); }
        }

        internal void Display(XRDisplaySubsystem xr, float hz, bool ffr, bool unavailable)
        {
            display = xr;
            counts.refresh = Mathf.RoundToInt(hz * 1000);
            counts.ffr = ffr ? 1 : 0;
            counts.unavailable = unavailable ? 1 : 0;
        }

        internal void Pinch(PicoGazePinch hand, string kind)
        {
            FieldDebugRecorder.RecordCustomEvent(kind, new {
                hand.left, pointer = hand.ray ? hand.ray.Identifier : -1, source = hand.DebugSource,
                activation = Strength(hand.DebugActivate), pinch = Strength(hand.DebugPinch), gapUm = Gap(hand.DebugGap)
            });
        }

        internal void DragEdge(LoopScrollRect grid, int pointer, bool begin, PicoGazePinch hand, float before)
        {
            counts.pointer = pointer;
            if (begin) counts.dragBegin++; else counts.dragEnd++;
            FieldDebugRecorder.RecordCustomEvent(begin ? "drag_begin" : "drag_end", new {
                pointer, hand = hand ? (hand.left ? "left" : "right") : "other",
                cancelled = PicoControllerRay.IsCancelling(pointer) || (hand && !hand.Active),
                before, velocity = grid.velocity.y, height = grid.viewRect.rect.height
            });
        }

        internal void Drag(int pointer, float dy)
        {
            counts.pointer = pointer;
            counts.moves++;
            counts.dragY += dy;
        }

        internal void Bind() => counts.binds++;
        internal void CoverStart(bool speculative)
        {
            counts.coverStarts++;
            if (speculative) counts.prefetches++;
        }
        internal void CoverMemoryHit() => counts.memoryHits++;
        internal void CoverDiskHit() => counts.diskHits++;
        internal void CoverWeb() => counts.biliWeb++;
        internal void CoverShown(double start) => counts.coverWaitUs = Math.Max(counts.coverWaitUs, Elapsed(start));
        internal void CoverFailed() => counts.coverFailed++;
        internal void CoverReady(double start, int width, int height)
        {
            counts.coverReady++;
            counts.coverUs += Elapsed(start);
            counts.pixels += width * height;
        }
        static int Elapsed(double start) => (int)((Time.realtimeSinceStartupAsDouble - start) * 1e6);

        // Store only slow calls and the two audio boundaries needed to separate a cold start from resume.
        internal readonly struct Stage : IDisposable
        {
            readonly string stage;
            readonly double start;
            readonly bool always;

            internal Stage(string stage, bool always = false)
            {
                this.stage = stage;
                this.always = always;
                start = Current != null ? Time.realtimeSinceStartupAsDouble : 0;
            }

            public void Dispose()
            {
                if (start == 0 || Current == null) return;
                int us = Elapsed(start);
                if (always || us >= 4000)
                    FieldDebugRecorder.RecordCustomEvent("pico_stage", new { stage, us });
            }
        }

        internal void PopupCreated(int id, double start)
        {
            counts.popupCreateId = id;
            counts.popupCreateUs += Elapsed(start);
        }

        internal void PopupCopy(int id, bool copied, double start)
        {
            counts.popupLayerId = id;
            counts.popupCopyUs += Elapsed(start);
            if (!copied) counts.popupCopyMiss++;
        }

        internal void Window(double start)
        {
            counts.windows++;
            counts.windowUs += Elapsed(start);
        }

        internal void Redraw(double start, bool cursor, bool pose, int w, int h, Component canvas)
        {
            int us = Elapsed(start);
            counts.redrawUs += us;
            if (us >= 8000)
                FieldDebugRecorder.RecordCustomEvent("pico_redraw", new { layer = canvas.name, w, h, us });
            if (cursor) counts.cursors++;
            else { counts.redraws++; rtW = w; rtH = h; }
            if (pose) counts.poses++;
        }

        internal void Submit(double start, int playerOrder, int result, bool valid, Transform head, Transform layer,
            bool overlay, int depth)
        {
            counts.quads++;
            counts.quadUs += Elapsed(start);
            if (result < 0) counts.errors++;
            // 1-based order of native UI submissions. Zero means absent this frame.
            if (playerOrder == -5)
            {
                counts.popupIndex = counts.quads;
                counts.popupDepth = depth;
                counts.popupValid = valid ? 1 : 0;
                counts.popupResult = result;
            }
            if (playerOrder <= -10 && counts.cursorIndex == 0)
            {
                counts.cursorIndex = counts.quads;
                counts.cursorDepth = depth;
            }
            if (playerOrder != -2) return;
            counts.panelIndex = counts.quads;
            counts.panels++;
            counts.panelOverlay = overlay ? 1 : 0;
            counts.panelDepth = depth;
            counts.panelResult = result;
            counts.panelValid = valid ? 1 : 0;
            var eye = new Pose(head.position, head.rotation);
            var quad = new Pose(layer.position, layer.rotation);
            // Only frame-to-frame magnitudes, never absolute tracking coordinates.
            if (poseFrame == Time.frameCount - 1)
            {
                counts.headMove = Mathf.RoundToInt(Vector3.Distance(eye.position, lastEye.position) * 1e6f);
                counts.headTurn = Mathf.RoundToInt(Quaternion.Angle(eye.rotation, lastEye.rotation) * 1000);
                counts.panelMove = Mathf.RoundToInt(Vector3.Distance(quad.position, lastPanel.position) * 1e6f);
                counts.panelTurn = Mathf.RoundToInt(Quaternion.Angle(quad.rotation, lastPanel.rotation) * 1000);
            }
            lastPanel = quad;
            lastEye = eye;
            poseFrame = Time.frameCount;
        }

        internal void Video(long start, int result, bool panorama, bool warmup, int packing, int width, int height, int depth)
        {
            counts.videoUs += (int)((Stopwatch.GetTimestamp() - start) * 1e6 / Stopwatch.Frequency);
            counts.videos++;
            counts.videoDepth = depth;
            if (counts.quads > 0) counts.uiBeforeVideo = 1;
            counts.videoResult = result;
            counts.panorama = panorama ? 1 : 0;
            counts.warmup = warmup ? 1 : 0;
            counts.packing = packing;
            counts.width = width;
            counts.height = height;
        }

        void Add(long value)
        {
            if (!value.TryFormat(row.AsSpan(rowLength), out int n, default, System.Globalization.CultureInfo.InvariantCulture))
                throw new InvalidOperationException("PICO trace row overflow");
            rowLength += n;
            row[rowLength++] = ',';
        }
        void Add(bool value) => Add(value ? 1 : 0);
        static int Strength(float value) => value is >= 0 and <= 1 ? Mathf.RoundToInt(value * 1000) : -1;
        static int Gap(float value) => float.IsFinite(value) && value >= 0 ? Mathf.RoundToInt(value * 1e6f) : -1;
        static long Ms(double ms) => ms > 0 && double.IsFinite(ms) ? (long)(ms * 1000) : -1;

        void Hand(PicoGazePinch h)
        {
            bool active = h && h.Active;
            Add(active); Add(active && h.GazeTracked); Add(active && h.DebugSystemAim);
            Add(active ? h.DebugSource : -1);
            Add(active ? Strength(h.DebugActivate) : -1); Add(active ? Strength(h.DebugPinch) : -1);
            Add(active ? Gap(h.DebugGap) : -1);
            Add(active && h.DebugArmed); Add(active && h.Pressed); Add(active && h.DebugDragging);
            Add(active && !h.GazeTracked ? Mathf.RoundToInt(h.DebugFilterAngle * 1000) : -1);
            var ray = h ? h.ray : null;
            Add(ray ? ray.Identifier : -1); Add(ray && ray.isActiveAndEnabled ? (int)ray.State : -1);
        }

        double lastEnd, update, late;
        internal void MarkUpdate() => update = Time.realtimeSinceStartupAsDouble;
        internal void MarkLateUpdate() => late = Time.realtimeSinceStartupAsDouble;

        void Sample()
        {
            double now = Time.realtimeSinceStartupAsDouble;
            // dt_us reports this stall on the following frame. Keep these spans on the work frame.
            if (lastEnd > 0 && now - lastEnd >= .030 && update >= lastEnd && late >= update)
                FieldDebugRecorder.RecordCustomEvent("pico_slow_frame", new {
                    toUpdateUs = (int)((update - lastEnd) * 1e6),
                    toLateUs = (int)((late - update) * 1e6),
                    toEndUs = (int)((now - late) * 1e6)
                });
            lastEnd = now;
            if (!rig && (frames % 60) == 0) rig = Interaction.CommonData.GetOVRCameraRig();
            rowLength = 0;
            Add(Time.frameCount); Add((long)((now - started) * 1000)); Add((long)(Time.unscaledDeltaTime * 1e6));
            Add(counts.refresh); Add(OVRManager.hasVrFocus); Add(OVRManager.hasInputFocus);
            Add(OVRManager.CanSubmitLayers); Add(PicoGazePinch.SystemMode); Add(GC.CollectionCount(0));

            // ResolutionManager drives FrameTimingManager. A timing may arrive late or be repeated.
            var timing = FrameTimingManager.GetLatestTimings(1, timings) > 0 ? timings[0] : default;
            Add((long)timing.frameStartTimestamp); Add(Ms(timing.cpuFrameTime)); Add(Ms(timing.cpuMainThreadFrameTime));
            Add(Ms(timing.cpuRenderThreadFrameTime)); Add(Ms(timing.cpuMainThreadPresentWaitTime)); Add(Ms(timing.gpuFrameTime));
            bool xr = display != null && display.running && OVRManager.hasVrFocus;
            Add(xr && display.TryGetAppGPUTimeLastFrame(out float app) ? Ms(app * 1000) : -1);
            Add(xr && display.TryGetCompositorGPUTimeLastFrame(out float comp) ? Ms(comp * 1000) : -1);
            Add(xr && display.TryGetMotionToPhoton(out float mtp) ? Ms(mtp * 1000) : -1);
            Add(xr && display.TryGetDroppedFrameCount(out int dropped) ? dropped : -1);
            Add(xr && display.TryGetFramePresentCount(out int presented) ? presented : -1);
            Add(Mathf.RoundToInt(XRSettings.eyeTextureResolutionScale * 1000));
            Add(Mathf.RoundToInt(XRSettings.renderViewportScale * 1000)); Add(counts.ffr); Add(counts.unavailable);

            Hand(rig ? rig.leftPinch : null); Hand(rig ? rig.rightPinch : null);
            var home = CatalogHomeView.Instance;
            var grid = home ? home.Grid : null;
            Add(grid && grid.isActiveAndEnabled); Add(grid && grid.DebugDragging);
            Add(grid ? Mathf.RoundToInt(home.Offset * 100) : 0); Add(grid ? Mathf.RoundToInt(grid.velocity.y) : 0);
            Add(grid && grid.viewRect ? Mathf.RoundToInt(grid.viewRect.rect.height) : 0);
            Add(grid ? grid.GetFirstItem(out _) : -1); Add(grid ? grid.GetLastItem(out _) : -1);
            Add(home && home.State?.Loading == true);
            Add(counts.pointer); Add(counts.dragBegin); Add(counts.moves); Add(Mathf.RoundToInt(counts.dragY * 100));
            Add(counts.dragEnd); Add(counts.binds); Add(counts.windows); Add(counts.windowUs);
            var net = PlayerApp.GetNetworkManager();
            var covers = net ? net.Covers : null;
            Add(covers?.DebugQueue ?? -1); Add(covers?.DebugLoads ?? -1); Add(covers?.DebugTextures ?? -1);
            Add(counts.coverStarts); Add(counts.coverReady); Add(counts.coverFailed); Add(counts.coverUs); Add(counts.pixels);

            Add(counts.redraws); Add(counts.cursors); Add(counts.poses); Add(counts.redrawUs); Add(rtW); Add(rtH);
            Add(counts.quads); Add(counts.errors); Add(counts.quadUs);
            Add(counts.panels); Add(counts.panelResult); Add(counts.panelValid);
            Add(counts.headMove); Add(counts.headTurn); Add(counts.panelMove); Add(counts.panelTurn);
            Add(counts.videos); Add(counts.videoResult); Add(counts.videoUs); Add(counts.panorama);
            Add(counts.warmup); Add(counts.packing); Add(counts.width); Add(counts.height); Add(previousUs);
            Add(counts.panelOverlay); Add(counts.panelDepth); Add(counts.videoDepth); Add(counts.uiBeforeVideo);
            var ui = PlayerApp.GetUIController();
            Add(ui && ui.ChromeVisible); Add(ui ? Mathf.RoundToInt(ui.DebugToolbarAlpha * 1000) : -1);
            Add(ui && ui.DebugSettingsOpen); Add(ui && ui.isImmersiveUIMode);
            var dock = EnvironmentDockButton.Instance;
            var picker = dock ? dock.Popup : null;
            Add(picker && picker.IsOpen); Add(picker && picker.IsHovered);
            Add(picker ? Mathf.RoundToInt(picker.DebugAlpha * 1000) : -1);
            Add(counts.panelIndex); Add(counts.popupIndex); Add(counts.popupDepth); Add(counts.popupValid);
            Add(counts.popupResult); Add(counts.cursorIndex); Add(counts.cursorDepth);
            var room = Relighted.GetOVRPassthroughLayer();
            var sync = Relighted.GetSyncShaderVariable();
            var player = MyVulkanSurfacePlugin.Instance;
            var field = room ? room.Light : null;
            Color lightMean = room ? room.FrameMean : Color.black;
            Add(Strength(Relighted.GetExternalIntensity())); Add(sync ? Strength(sync.CurrentRelightBlend) : -1);
            Add(Relighted.HasActiveRoomRelightMesh); Add(Relighted.IsVideoFeatherEnabled());
            Add(room && room.HasLightSample); Add(room && room.UsesScreenMask);
            Add(Mathf.RoundToInt(lightMean.r * 10000)); Add(Mathf.RoundToInt(lightMean.g * 10000));
            Add(Mathf.RoundToInt(lightMean.b * 10000)); Add(room ? Strength(room.RoomMask.a) : 0);
            Add(0); // Legacy room_surface_1000. The room never consumes a second camera image.
            Add(0); Add(0); Add(0); // No regional peaks in global mode.
            Add(field?.Frame ?? -1); Add(field?.Sequence ?? -1); Add(field?.Pts ?? -1);
            Add(field?.Triangles ?? 0); Add(-1); Add(-1);
            for (int i=0; i<12; i++) Add(0); // Reserved regional samples.
            Add(field?.SyncedRgb ?? false);
            bool nativeLight = player && player.FlatOverlayVisible && field != null && field.Active;
            Add(nativeLight ? player.PicoSwapSeqAtImport : -1);
            Add(nativeLight ? player.PicoSwapToImportUs : -1);
            Add(field?.Tops ?? 0);
            Add(room && room.MeanReady); Add(PicoRoomFeature.TintState);
            Color gain = room ? room.RoomGain : Color.white;
            Add(Strength(gain.r)); Add(Strength(gain.g)); Add(Strength(gain.b));
            Add(0); Add(0); Add(0); // No room RGB fill.
            var focus = Shader.GetGlobalVector("_ABPFocus");
            Add(Strength(focus.x)); Add(Strength(focus.y)); Add(Relighted.GetOutwardFeatherMode());
            Add(PicoRoomFeature.SessionState); Add(OVRManager.CanSubmitVideo);
            Add(player && player.PicoScenePanel); Add(player ? player.PicoSceneLayout : -1);
            Add(player && player.FlatVideoVisible); Add(player ? player.NativeBuffersThisSelection : -1);
            bool sceneFrame = player && player.PicoScenePanel && player.PicoSceneLayout >= 0 && player.NativeBuffersThisSelection > 0;
            Add(sceneFrame ? player.BoundVideoSeq : -1);
            Add(sceneFrame ? player.BoundVideoPtsMs : -1);
            Add(room && room.isActiveAndEnabled && !room.hidden);
            Add(ByteDance.PICO.OpenXR.PassthroughFeature.EnableVideoSeeThrough);
            Add(counts.popupCreateId); Add(counts.popupCreateUs); Add(counts.popupLayerId);
            Add(counts.popupCopyUs); Add(counts.popupCopyMiss);
            Add(counts.memoryHits); Add(counts.diskHits); Add(counts.biliWeb); Add(counts.prefetches); Add(counts.coverWaitUs);
            row[rowLength - 1] = '\n';
            output.Write(row, 0, rowLength);
            counts = default;
            frames++;
            previousUs = Elapsed(now);
        }
    }
}
#endif
