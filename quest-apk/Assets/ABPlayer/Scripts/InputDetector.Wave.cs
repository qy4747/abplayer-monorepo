using System;
using UnityEngine;
using Oculus.Interaction.Input;

namespace ABPlayer
{
    public static class GlobalHandGestures
    {
        const string PreferenceKey = "ABPlayer.HandGestures.Global";
        static bool? previewValue;

        public static bool Available => true;

        public static bool Enabled
        {
            get
            {
                if (!Available) return false;
                if (PlayerApp.GetNetworkManager()?.Connections.IsPreview == true)
                    return previewValue ?? true;
                return PlayerPrefs.GetInt(PreferenceKey, 1) == 1;
            }
            set
            {
                if (!Available) return;
                if (PlayerApp.GetNetworkManager()?.Connections.IsPreview == true)
                {
                    previewValue = value;
                    return;
                }
                PlayerPrefs.SetInt(PreferenceKey, value ? 1 : 0);
                PlayerPrefs.Save();
            }
        }
    }
}

namespace ABPlayer.Interaction
{
    public partial class InputDetector
    {
        // Preserve a tap and the existing repeat cadence. The repeated step ranges from
        // 2 s just above the dead zone to 40 s at full throw (10 s near half travel).
        internal static float SeekStep(bool first, float magnitude)
        {
            if (first) return seekStepSeconds;
            float t = Mathf.InverseLerp(scrollThreshold, 1f, magnitude);
            return Mathf.Round(2f + 38f * t * t);
        }

        Wave leftWave, rightWave;
        float waveCooldown;
        bool suppressLeftHandPinch, suppressRightHandPinch;

        internal void ResetGlobalGestures()
        {
            leftWave = rightWave = default;
            ResetFistControl();
        }

        void SampleBackWave(CommonData common, ViewModel vm, bool isFeed, bool allowBackWave = false)
        {
            bool legacyAllowed = isFeed || allowBackWave;
            bool globalAllowed = GlobalHandGestures.Enabled;
            if (!DetectBackWave(common, legacyAllowed || globalAllowed, OVRManager.hasInputFocus, Time.unscaledTime,
                    !legacyAllowed && globalAllowed ? .40f : .25f))
                return;
            // A wave leaves playback in one step. The controller back button still dismisses panels first.
            if (vm && vm.ExitPlayback()) return;
            var room = VirtualEnvironmentManager.Instance;
            if (!legacyAllowed && vm?.SettingsOverlayOpen.Value != true && room && !room.IsHiddenForPano &&
                !room.IsTransitioning && room.ActiveEnvironmentInstance &&
                room.ActiveEnvironmentInstance.TryGetComponent<SceneKit.SceneDirector>(out var director) &&
                director.isActiveAndEnabled && director.WatchingSeat)
            {
                director.Beckon();
                return;
            }
            if (legacyAllowed) HandleBackPress(vm, isFeed);
            else TryHandleBackPress(vm, isFeed, alwaysNotifyEvent: false);
        }

        bool DetectBackWave(CommonData common, bool allowBackWave, bool focused, float now) =>
            DetectBackWave(common, allowBackWave, focused, now, .25f);

        bool DetectBackWave(CommonData common, bool allowBackWave, bool focused, float now, float blockCooldown)
        {
            // A resting controller can stay tracked when only the other hand is visible.
            // Block active interactions, not controller presence.
            bool sliderBusy = (playbackBar && playbackBar.videoProgressController &&
                               playbackBar.videoProgressController.isDraggingSlider) ||
                              CommonData.GetPanoModeController()?.isDraggingSlider == true;
            if (!allowBackWave || IsFistControlActive || owner != Source.None || CommonData.IsPanelGrabActive ||
                AnyRaySelectingUI(common) || !focused || sliderBusy)
            {
                leftWave = rightWave = default;
                waveCooldown = Mathf.Max(waveCooldown, now + (IsFistControlActive ? .35f : blockCooldown));
                return false;
            }
            if (now < waveCooldown) return false;
            var rig = CommonData.GetOVRCameraRig();
            if (!rig || !rig.centerEyeAnchor) { leftWave = rightWave = default; return false; }
            bool left = TrackWave(ref leftWave, common, rig, true, now);
            bool right = TrackWave(ref rightWave, common, rig, false, now);
            if (!left && !right) return false;
            leftWave = rightWave = default;
            waveCooldown = now + 1.1f;
            return true;
        }

        bool TrackWave(ref Wave wave, CommonData common, OVRCameraRig rig, bool left, float now)
        {
            if (common.HandAtEar(left) || IsSystemGestureInProgress(left, now)) { wave = default; return false; }
            var hand = left ? common.leftHand : common.rightHand;
            if (!hand || !hand.isActiveAndEnabled || !hand.IsConnected || !hand.IsHighConfidence ||
                hand.GetFingerIsPinching(HandFinger.Index) || !hand.GetRootPose(out var root) ||
                !hand.GetJointPose(HandJointId.HandIndexTip, out var i) ||
                !hand.GetJointPose(HandJointId.HandMiddleTip, out var m) ||
                !hand.GetJointPose(HandJointId.HandRingTip, out var r))
            { wave = default; return false; }
            var wrist = root.position;
            var index = i.position;
            var middle = m.position;
            var ring = r.position;
            return TrackOpenHand(ref wave, rig.centerEyeAnchor, wrist, index, middle, ring, now);
        }

        internal static bool TrackOpenHand(ref Wave wave, Transform eye, Vector3 wrist, Vector3 index,
            Vector3 middle, Vector3 ring, float now)
        {
            var up = eye.up;
            var tips = (index + middle + ring) / 3f;
            var point = (wrist + tips) * .5f;
            var local = eye.InverseTransformPoint(point);
            // Raised, extended fingers distinguish a wave from reaching for UI.
            if (!(Vector3.Dot(index - wrist, up) > .09f && Vector3.Dot(middle - wrist, up) > .10f &&
                  Vector3.Dot(ring - wrist, up) > .09f && local.z > .16f && local.z < .82f &&
                  local.y > -.34f && local.y < .35f && Mathf.Abs(local.x) < .58f))
            { wave = default; return false; }
            return wave.Sample(tips, wrist, eye.rotation, now);
        }

        // Measure in the axes at the start of the gesture, never in a moving eye frame.
        internal struct Wave
        {
            Vector3 origin, last, wristOrigin;
            Quaternion axes;
            float start, previous, low, high, lowTilt, highTilt, direction, turned;
            bool tracking, wristWave;

            internal bool Sample(Vector3 tips, Vector3 wrist, Quaternion view, float now)
            {
                var delta = axes * (tips - origin);
                if (!tracking || now - previous > .09f || now - start > .85f ||
                    (tips - last).sqrMagnitude > .0121f || Mathf.Abs(delta.y) > .10f ||
                    Mathf.Abs(delta.z) > .09f)
                {
                    this = new Wave { tracking = true, origin = tips, last = tips, wristOrigin = wrist,
                        start = now, previous = now, axes = Quaternion.Inverse(view) };
                    return false;
                }
                last = tips;
                previous = now;
                // A relaxed "no" pivots at the wrist. Keep the larger travel requirement
                // for a flat translation so ordinary pointing jitter cannot trigger Back.
                float tilt = delta.x - (axes * (wrist - wristOrigin)).x;
                // The hand often starts upright, halfway between the two extremes.
                // Measure the span of this hand alone, even when it crosses the origin.
                if (delta.x < low) { low = delta.x; lowTilt = tilt; }
                if (delta.x > high) { high = delta.x; highTilt = tilt; }
                if (direction == 0)
                {
                    float span = high - low;
                    if (span < .012f) start = now;
                    wristWave = span >= .058f && highTilt - lowTilt >= .045f;
                    if (!wristWave && span < .11f) return false;
                    if (now - start < .04f) return false;
                    if (now - start > .5f) { this = default; return false; }
                    direction = delta.x - low > high - delta.x ? 1f : -1f;
                    turned = now;
                    return false;
                }
                float back = direction > 0 ? high - delta.x : delta.x - low;
                float tiltBack = direction > 0 ? highTilt - tilt : tilt - lowTilt;
                if (back <= 0) turned = now;
                if (now - turned < .06f || (back < .09f &&
                    !(wristWave && back >= .05f && tiltBack >= .035f))) return false;
                this = default;
                return true;
            }
        }

        bool ShouldSuppressHandPinch(bool left) => left ? suppressLeftHandPinch : suppressRightHandPinch;

        enum FistHand { None, Left, Right }
        internal enum FistPhase { Idle, Arming, Armed, Seek, Volume }
        internal enum FistEvent
        {
            None, Armed, SeekPreview, SeekCommit, SeekCancelled, SeekUnavailable,
            VolumeChanged, VolumeCeilingHint, Released, Cancelled
        }

        internal partial struct FistSample
        {
            public bool tracked;
            public bool inArmZone;
            public bool fistEnter;
            public bool fistHold;
            public bool handOpen;
            public Vector3 palmCenter;
        }

        internal struct FistAction
        {
            public FistEvent kind;
            public long baseMs;
            public long targetMs;
            public long deltaMs;
            public long durationMs;
            public bool capped;
            public bool wasSeeking;
            public float targetVolume;
        }

        OVRHand leftOvrHand, rightOvrHand;
        float nextOvrHandScan;
        FistHand fistHand;
        FistTracker fistTracker;
        string lastFistFeedback;
        float lastFistMeter = -1f, lastFistOriginMeter = -1f;
        float nextFistFeedbackRefresh;

        const float FistPinchSupersedeWindow = .25f;

        bool IsFistControlActive => fistTracker.Phase != FistPhase.Idle;

        bool IsSystemGestureInProgress(bool left, float now)
        {
            if (!leftOvrHand && !rightOvrHand && now >= nextOvrHandScan)
            {
                nextOvrHandScan = now + 2f;
                var ovrHands = FindObjectsByType<OVRHand>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                for (int i = 0; i < ovrHands.Length; i++)
                {
                    var h = ovrHands[i];
                    if (!h) continue;
                    var kind = h.GetHand();
                    if (kind == OVRPlugin.Hand.HandLeft) leftOvrHand = h;
                    else if (kind == OVRPlugin.Hand.HandRight) rightOvrHand = h;
                }
            }
            var hand = left ? leftOvrHand : rightOvrHand;
            return hand && hand.isActiveAndEnabled && hand.IsSystemGestureInProgress;
        }

        void ResetFistControl()
        {
            EndGestureSeekPreview(false);
            fistHand = FistHand.None;
            fistTracker = default;
            suppressLeftHandPinch = suppressRightHandPinch = false;
            lastFistFeedback = null;
            lastFistMeter = lastFistOriginMeter = -1f;
            nextFistFeedbackRefresh = 0f;
        }

        internal static FistSample EvaluateFistPose(Transform eye, Vector3 wrist, Vector3 index1, Vector3 middle1,
            Vector3 ring1, Vector3 indexTip, Vector3 middleTip, Vector3 ringTip)
        {
            float palmLen = Vector3.Distance(wrist, middle1);
            if (!(palmLen >= .045f && palmLen <= .16f)) return default;
            var palmCenter = Vector3.Lerp(wrist, middle1, .55f);
            var local = eye.InverseTransformPoint(palmCenter);
            if (!(local.z > .14f && local.z < .85f && local.y > -.42f && local.y < .36f && Mathf.Abs(local.x) < .60f))
                return default;
            // Require central FOV comfort cone to initiate fist arming (prevents edge-of-FOV & resting-hand false positives),
            // while keeping the wider envelope above once armed so long horizontal/vertical drags never clip out.
            float maxArmX = Mathf.Min(.36f, local.z * .70f);
            float minArmY = Mathf.Max(-.28f, -local.z * .72f);
            float maxArmY = Mathf.Min(.24f, local.z * .55f);
            bool inArmZone = local.z >= .20f && local.z <= .72f &&
                             Mathf.Abs(local.x) <= maxArmX &&
                             local.y >= minArmY && local.y <= maxArmY;
            var palmVec = middle1 - wrist;
            float palmSq = palmLen * palmLen;

            static void FingerMetrics(Vector3 tip, Vector3 mcp, Vector3 palmCenterPt, Vector3 palmDir,
                float len, float lenSq, out float proj, out float distNorm)
            {
                proj = Vector3.Dot(tip - mcp, palmDir) / lenSq;
                distNorm = Vector3.Distance(tip, palmCenterPt) / len;
            }

            FingerMetrics(indexTip, index1, palmCenter, palmVec, palmLen, palmSq, out float iProj, out float iDist);
            FingerMetrics(middleTip, middle1, palmCenter, palmVec, palmLen, palmSq, out float mProj, out float mDist);
            FingerMetrics(ringTip, ring1, palmCenter, palmVec, palmLen, palmSq, out float rProj, out float rDist);

            bool iEnter = iProj <= .14f && iDist <= .90f;
            bool mEnter = mProj <= .14f && mDist <= .90f;
            bool rEnter = rProj <= .14f && rDist <= .90f;

            int holdCount = (iProj <= .34f && iDist <= 1.08f ? 1 : 0) +
                            (mProj <= .34f && mDist <= 1.08f ? 1 : 0) +
                            (rProj <= .34f && rDist <= 1.08f ? 1 : 0);
            bool anyExtended = iProj > .56f || mProj > .56f || rProj > .56f;
            int openCount = (iProj >= .48f ? 1 : 0) + (mProj >= .48f ? 1 : 0) + (rProj >= .48f ? 1 : 0);
            float avgProj = (iProj + mProj + rProj) / 3f;

            return new FistSample
            {
                tracked = true,
                inArmZone = inArmZone,
                fistEnter = iEnter && mEnter && rEnter,
                fistHold = holdCount >= 2 && !anyExtended,
                handOpen = openCount >= 2 || avgProj >= .45f,
                palmCenter = palmCenter
            };
        }

        FistSample ReadFistSample(CommonData common, OVRCameraRig rig, bool left, float now)
        {
            if (common.HandAtEar(left) || IsSystemGestureInProgress(left, now)) return default;
            var hand = left ? common.leftHand : common.rightHand;
            if (!hand || !hand.isActiveAndEnabled || !hand.IsConnected || !hand.IsHighConfidence ||
                !hand.GetRootPose(out var root) ||
                !hand.GetJointPose(HandJointId.HandIndex1, out var i1) ||
                !hand.GetJointPose(HandJointId.HandMiddle1, out var m1) ||
                !hand.GetJointPose(HandJointId.HandRing1, out var r1) ||
                !hand.GetJointPose(HandJointId.HandIndexTip, out var iTip) ||
                !hand.GetJointPose(HandJointId.HandMiddleTip, out var mTip) ||
                !hand.GetJointPose(HandJointId.HandRingTip, out var rTip))
                return default;
            var sample = EvaluateFistPose(rig.centerEyeAnchor, root.position,
                i1.position, m1.position, r1.position, iTip.position, mTip.position, rTip.position);
            if (hand.GetJointPose(HandJointId.HandThumb2, out var thumb) &&
                hand.GetJointPose(HandJointId.HandThumbTip, out var tip))
                sample.ReadSign(rig.centerEyeAnchor.up, root.position, i1.position, m1.position, r1.position,
                    iTip.position, mTip.position, rTip.position, thumb.position, tip.position);
            return sample;
        }

        internal struct FistTracker
        {
            FistPhase phase;
            Vector3 anchor, lastPos;
            Quaternion axes;
            float armStart, lastTime, lastGoodFist, cooldown;
            long basePosMs, durationMs, previewMs, lastPreviewSec;
            float baseVolume, lastVolume, lastPreviewNorm;
            int openFrames;
            bool seekCancelled, lastCapped, ceilingHinted, unavailableHinted;

            public FistPhase Phase => phase;
            public long PreviewMs => previewMs;

            internal FistAction Cancel(float now)
            {
                bool wasSeeking = phase == FistPhase.Seek;
                bool wasActive = phase >= FistPhase.Armed;
                phase = FistPhase.Idle;
                cooldown = now + .35f;
                openFrames = 0;
                seekCancelled = false;
                return wasActive ? new FistAction { kind = FistEvent.Cancelled, wasSeeking = wasSeeking } : default;
            }

            internal FistAction Step(in FistSample sample, Quaternion eyeRot, float now,
                bool canSeek, long currentPosMs, long totalDurationMs, float currentVolume,
                bool hasPartialCap, float maxSeekProgress)
            {
                if (phase == FistPhase.Idle)
                {
                    if (now < cooldown || !sample.tracked || !sample.inArmZone || !sample.fistEnter) return default;
                    phase = FistPhase.Arming;
                    armStart = lastTime = lastGoodFist = now;
                    anchor = lastPos = sample.palmCenter;
                    axes = Quaternion.Inverse(eyeRot);
                    openFrames = 0;
                    return default;
                }

                if (phase == FistPhase.Arming)
                {
                    if (!sample.tracked || !sample.inArmZone || now - lastTime > .12f ||
                        Vector3.Distance(sample.palmCenter, lastPos) > .16f || sample.handOpen)
                    {
                        phase = FistPhase.Idle;
                        return default;
                    }
                    if (!sample.fistHold)
                    {
                        if (now - lastGoodFist > .06f) phase = FistPhase.Idle;
                        return default;
                    }
                    lastGoodFist = now;
                    if (Vector3.Distance(sample.palmCenter, anchor) > .08f)
                    {
                        anchor = sample.palmCenter;
                        armStart = now;
                        axes = Quaternion.Inverse(eyeRot);
                    }
                    lastPos = sample.palmCenter;
                    lastTime = now;
                    if (now - armStart < .15f) return default;

                    phase = FistPhase.Armed;
                    anchor = sample.palmCenter;
                    axes = Quaternion.Inverse(eyeRot);
                    basePosMs = Math.Clamp(currentPosMs, 0L, Math.Max(0L, totalDurationMs));
                    durationMs = Math.Max(0L, totalDurationMs);
                    previewMs = basePosMs;
                    lastPreviewSec = long.MinValue;
                    lastPreviewNorm = -1f;
                    baseVolume = lastVolume = Mathf.Clamp01(currentVolume);
                    openFrames = 0;
                    seekCancelled = lastCapped = ceilingHinted = unavailableHinted = false;
                    return new FistAction
                    {
                        kind = FistEvent.Armed,
                        baseMs = basePosMs,
                        targetMs = basePosMs,
                        durationMs = durationMs,
                        targetVolume = baseVolume
                    };
                }

                // Armed / Seek / Volume
                if (!sample.tracked)
                {
                    if (now - lastGoodFist > .12f) return Cancel(now);
                    return default;
                }
                if (now - lastTime > .12f || Vector3.Distance(sample.palmCenter, lastPos) > .16f)
                    return Cancel(now);

                if (sample.handOpen)
                {
                    openFrames++;
                    lastTime = now;
                    if (openFrames < 2) return default;
                    var finishPhase = phase;
                    bool cancelled = seekCancelled;
                    long commitTarget = previewMs;
                    long commitDelta = previewMs - basePosMs;
                    phase = FistPhase.Idle;
                    cooldown = now + .35f;
                    openFrames = 0;
                    seekCancelled = false;
                    if (finishPhase == FistPhase.Seek)
                    {
                        if (!cancelled && Math.Abs(commitDelta) >= 1000L)
                            return new FistAction
                            {
                                kind = FistEvent.SeekCommit,
                                baseMs = basePosMs,
                                targetMs = commitTarget,
                                deltaMs = commitDelta,
                                durationMs = durationMs
                            };
                        return new FistAction
                        {
                            kind = cancelled ? FistEvent.SeekCancelled : FistEvent.Released,
                            baseMs = basePosMs,
                            targetMs = basePosMs,
                            durationMs = durationMs
                        };
                    }
                    return new FistAction { kind = FistEvent.Released };
                }
                openFrames = 0;

                if (!sample.fistHold)
                {
                    if (now - lastGoodFist > .12f) return Cancel(now);
                    lastTime = now;
                    return default;
                }

                lastGoodFist = now;
                lastPos = sample.palmCenter;
                lastTime = now;

                var delta = axes * (sample.palmCenter - anchor);
                if (phase == FistPhase.Armed)
                {
                    float absX = Mathf.Abs(delta.x), absY = Mathf.Abs(delta.y);
                    if (Mathf.Max(absX, absY) < .028f) return default;
                    if (absX >= absY * 1.25f)
                    {
                        if (canSeek && durationMs > 0) phase = FistPhase.Seek;
                        else if (!unavailableHinted)
                        {
                            unavailableHinted = true;
                            return new FistAction { kind = FistEvent.SeekUnavailable };
                        }
                        else return default;
                    }
                    else if (absY >= absX * 1.25f)
                    {
                        phase = FistPhase.Volume;
                    }
                    else return default;
                }

                if (phase == FistPhase.Seek)
                {
                    float absX = Mathf.Abs(delta.x);
                    if (absX < .020f)
                    {
                        if (!seekCancelled)
                        {
                            seekCancelled = true;
                            previewMs = basePosMs;
                            lastPreviewSec = long.MinValue;
                            lastPreviewNorm = -1f;
                            return new FistAction
                            {
                                kind = FistEvent.SeekCancelled,
                                baseMs = basePosMs,
                                targetMs = basePosMs,
                                durationMs = durationMs
                            };
                        }
                        return default;
                    }
                    seekCancelled = false;
                    float travel = Mathf.Max(0f, absX - .022f);
                    float seconds = travel * 140f + travel * travel * 1250f;
                    // Keep fine seeks and clips up to ten minutes unchanged. A wide drag spans a movie.
                    float reach = Mathf.Max(0f, absX - .08f) / .23f;
                    seconds += Mathf.Max(0f, durationMs * .001f - 600f) * reach * reach * reach;
                    float secs = travel > .003f ? Mathf.Max(1f, Mathf.Round(seconds)) : 0f;
                    float signed = delta.x >= 0f ? secs : -secs;
                    long target = Math.Clamp(basePosMs + (long)Math.Round(signed * 1000d), 0L, durationMs);
                    bool capped = false;
                    if (hasPartialCap && signed > 0f)
                    {
                        long maxMs = (long)Math.Round(Mathf.Clamp01(maxSeekProgress) * durationMs);
                        if (target >= maxMs)
                        {
                            target = maxMs;
                            capped = true;
                        }
                    }
                    previewMs = target;
                    long targetSec = target / 1000L;
                    float norm = durationMs > 0 ? Mathf.Clamp01((float)((double)target / durationMs)) : 0f;
                    if (targetSec != lastPreviewSec || Math.Abs(norm - lastPreviewNorm) >= .0015f || capped != lastCapped)
                    {
                        lastPreviewSec = targetSec;
                        lastPreviewNorm = norm;
                        lastCapped = capped;
                        return new FistAction
                        {
                            kind = FistEvent.SeekPreview,
                            baseMs = basePosMs,
                            targetMs = target,
                            deltaMs = target - basePosMs,
                            durationMs = durationMs,
                            capped = capped
                        };
                    }
                    return default;
                }

                if (phase == FistPhase.Volume)
                {
                    float unclamped = baseVolume + delta.y / .24f;
                    float snapped = Mathf.Round(Mathf.Clamp01(unclamped) * 20f) / 20f;
                    if (Mathf.Abs(snapped - lastVolume) >= .001f)
                    {
                        lastVolume = snapped;
                        if (snapped < .999f) ceilingHinted = false;
                        return new FistAction { kind = FistEvent.VolumeChanged, targetVolume = snapped };
                    }
                    if (lastVolume >= .999f && unclamped >= 1.15f && !ceilingHinted)
                    {
                        ceilingHinted = true;
                        return new FistAction { kind = FistEvent.VolumeCeilingHint, targetVolume = 1f };
                    }
                }
                return default;
            }
        }

        void SampleFistControl(CommonData common, bool isFeed, bool focused)
        {
            suppressLeftHandPinch = suppressRightHandPinch = false;
            float now = Time.unscaledTime;
            if (!GlobalHandGestures.Enabled)
            {
                if (IsFistControlActive) ResetFistControl();
                return;
            }
            var player = MyVulkanSurfacePlugin.Instance;
            var home = ABPlayer.CatalogHomeView.Instance;
            bool sliderActive = CommonData.GetVideoProgressController()?.isDraggingSlider == true ||
                                CommonData.GetPanoModeController()?.isDraggingSlider == true;
            bool blocked = !isFeed || !focused || !player || !player.HasFrame || player.PlaybackError != null ||
                           CommonData.IsPanelGrabActive || AnyRaySelectingUI(common) || sliderActive ||
                           (playbackBar && playbackBar.Adjusting) ||
                           (home?.Drawer is { } fistDrawer && (fistDrawer.IsModalOpen || fistDrawer.IsCommentDragging || fistDrawer.IsCommentEditing || fistDrawer.IsCommentsPointed)) ||
                           ABPlayer.EnvironmentDockButton.Instance?.IsPopupOpen == true ||
                           ABPlayer.LoungeMusicDockButton.Instance?.IsPopupOpen == true ||
                           heldDirection != Vector2Int.zero ||
                           owner == Source.LeftController || owner == Source.RightController ||
                           (leftGesture.pressed && leftGesture.dragged) ||
                           (rightGesture.pressed && rightGesture.dragged);
            if (blocked)
            {
                if (IsFistControlActive)
                {
                    EndGestureSeekPreview(false);
                    var cancelled = fistTracker.Cancel(now);
                    if (cancelled.wasSeeking) ShowGestureFeedback("已取消快进", 1.0f);
                    waveCooldown = Mathf.Max(waveCooldown, now + .45f);
                    fistHand = FistHand.None;
                    lastFistFeedback = null;
                    lastFistMeter = lastFistOriginMeter = -1f;
                }
                return;
            }
            var rig = CommonData.GetOVRCameraRig();
            if (!rig || !rig.centerEyeAnchor)
            {
                if (IsFistControlActive) ResetFistControl();
                return;
            }

            bool CanSupersede(bool leftHand)
            {
                var src = leftHand ? Source.LeftHand : Source.RightHand;
                ref var g = ref (leftHand ? ref leftGesture : ref rightGesture);
                return owner == Source.None ||
                       (owner == src && !g.dragged && (now - g.started) <= FistPinchSupersedeWindow);
            }

            FistSample activeSample = default;
            var rightSample = ReadFistSample(common, rig, false, now);
            var leftSample = ReadFistSample(common, rig, true, now);
            if (fistTracker.Phase < FistPhase.Seek && owner == Source.None &&
                SampleSign(leftSample, rightSample, now, null))
            {
                if (IsFistControlActive) ResetFistControl();
                return;
            }
            if (fistHand == FistHand.None)
            {
                if (rightSample.tracked && rightSample.inArmZone && rightSample.fistEnter && CanSupersede(false))
                {
                    fistHand = FistHand.Right;
                    activeSample = rightSample;
                }
                else
                {
                    if (leftSample.tracked && leftSample.inArmZone && leftSample.fistEnter && CanSupersede(true))
                    {
                        fistHand = FistHand.Left;
                        activeSample = leftSample;
                    }
                    else return;
                }
            }
            else
            {
                activeSample = fistHand == FistHand.Left ? leftSample : rightSample;
            }

            if (fistHand == FistHand.Left)
            {
                suppressLeftHandPinch = true;
                if (leftGesture.pressed && !leftGesture.dragged) CancelOwner(ref leftGesture);
            }
            else if (fistHand == FistHand.Right)
            {
                suppressRightHandPinch = true;
                if (rightGesture.pressed && !rightGesture.dragged) CancelOwner(ref rightGesture);
            }

            var action = fistTracker.Step(activeSample, rig.centerEyeAnchor.rotation, now,
                player.CanSeek, player.EffectivePositionMs, player.currentTrackedDurationMs,
                player.PlaybackVolume, player.HasPartialSeekCap, player.MaxSeekProgress);

            ApplyFistAction(action, player, now);

            if (fistTracker.Phase == FistPhase.Idle)
            {
                fistHand = FistHand.None;
                lastFistFeedback = null;
                lastFistMeter = lastFistOriginMeter = -1f;
            }
            else if (fistTracker.Phase >= FistPhase.Armed && !string.IsNullOrEmpty(lastFistFeedback) && now >= nextFistFeedbackRefresh)
            {
                ShowGestureFeedback(lastFistFeedback, 1.6f, lastFistMeter, lastFistOriginMeter);
            }
        }

        void UpdateGestureSeekPreview(long baseMs, long targetMs, long durationMs)
        {
            var player = MyVulkanSurfacePlugin.Instance;
            if (player && player.IsPanoMode.Value)
            {
                CommonData.GetPanoModeController()?.UpdateGestureSeekPreview(baseMs, targetMs, durationMs);
                return;
            }
            var progress = CommonData.GetVideoProgressController();
            if (!progress) return;
            if (!progress.IsGestureSeekPreviewActive) progress.BeginGestureSeekPreview(baseMs, durationMs);
            progress.UpdateGestureSeekPreview(targetMs, durationMs);
        }

        void EndGestureSeekPreview(bool committed)
        {
            CommonData.GetVideoProgressController()?.EndGestureSeekPreview(committed);
            CommonData.GetPanoModeController()?.EndGestureSeekPreview(committed);
        }

        void ApplyFistAction(in FistAction action, MyVulkanSurfacePlugin player, float now)
        {
            bool inPano = player && player.IsPanoMode.Value;
            switch (action.kind)
            {
                case FistEvent.Armed:
                {
                    float armedMeter = inPano && action.durationMs > 0
                        ? Mathf.Clamp01((float)((double)action.baseMs / action.durationMs)) : -1f;
                    ShowGestureFeedback(player.CanSeek ? "握拳已锁定 · 左右快进 / 上下调音量" : "握拳已锁定 · 上下调音量",
                        1.8f, armedMeter, armedMeter);
                    break;
                }
                case FistEvent.SeekPreview:
                {
                    UpdateGestureSeekPreview(action.baseMs, action.targetMs, action.durationMs);
                    string dir = action.deltaMs >= 0 ? "快进" : "快退";
                    string deltaText = FormatSignedSeekDelta(action.deltaMs);
                    string targetText = VideoProgressController.FormatTimeMs(action.targetMs);
                    string cap = action.capped ? " · 已达已转上限" : "";
                    float targetNorm = inPano && action.durationMs > 0
                        ? Mathf.Clamp01((float)((double)action.targetMs / action.durationMs)) : -1f;
                    float originNorm = inPano && action.durationMs > 0
                        ? Mathf.Clamp01((float)((double)action.baseMs / action.durationMs)) : -1f;
                    ShowGestureFeedback($"{dir} {deltaText} → {targetText}{cap}（松拳跳转）", 1.8f, targetNorm, originNorm);
                    break;
                }
                case FistEvent.SeekCommit:
                    EndGestureSeekPreview(true);
                    if (player.CanSeek && player.currentTrackedDurationMs > 0)
                    {
                        float norm = Mathf.Clamp01((float)((double)action.targetMs / player.currentTrackedDurationMs));
                        player.SeekToPosition(norm);
                        ShowGestureFeedback($"已跳转至 {VideoProgressController.FormatTimeMs(action.targetMs)}", 1.4f,
                            inPano ? norm : -1f);
                    }
                    waveCooldown = Mathf.Max(waveCooldown, now + .45f);
                    break;
                case FistEvent.SeekCancelled:
                    if (fistTracker.Phase == FistPhase.Idle)
                    {
                        EndGestureSeekPreview(false);
                        ShowGestureFeedback("已取消快进", 1.0f);
                        waveCooldown = Mathf.Max(waveCooldown, now + .45f);
                    }
                    else
                    {
                        UpdateGestureSeekPreview(action.baseMs, action.baseMs, action.durationMs);
                        float originNorm = inPano && action.durationMs > 0
                            ? Mathf.Clamp01((float)((double)action.baseMs / action.durationMs)) : -1f;
                        ShowGestureFeedback("已回到原点 · 松拳取消跳转", 1.5f, originNorm, originNorm);
                    }
                    break;
                case FistEvent.SeekUnavailable:
                    ShowGestureFeedback("当前内容不支持快进", 1.6f);
                    break;
                case FistEvent.VolumeChanged:
                    EndGestureSeekPreview(false);
                    player.SetPlaybackVolume(action.targetVolume);
                    ShowGestureFeedback($"音量 {Mathf.RoundToInt(action.targetVolume * 100f)}%", 1.6f, action.targetVolume);
                    break;
                case FistEvent.VolumeCeilingHint:
                    ShowGestureFeedback("音量 100%（已达上限，可用头显音量键调大）", 2.2f, 1f);
                    break;
                case FistEvent.Released:
                    EndGestureSeekPreview(false);
                    waveCooldown = Mathf.Max(waveCooldown, now + .45f);
                    break;
                case FistEvent.Cancelled:
                    EndGestureSeekPreview(false);
                    if (action.wasSeeking) ShowGestureFeedback("已取消快进", 1.0f);
                    waveCooldown = Mathf.Max(waveCooldown, now + .45f);
                    break;
            }
        }

        void ShowGestureFeedback(string message, float seconds, float meter01 = -1f, float meterOrigin01 = -1f)
        {
            if (string.IsNullOrEmpty(message)) return;
            lastFistFeedback = message;
            lastFistMeter = meter01;
            lastFistOriginMeter = meterOrigin01;
            nextFistFeedbackRefresh = Time.unscaledTime + .9f;
            if (!playbackBar) playbackBar = FindFirstObjectByType<ABPlayer.TopBarPanelView>(FindObjectsInactive.Include);
            playbackBar?.ShowFeedback(message, seconds, peekInImmersive: true, meter01: meter01, meterOrigin01: meterOrigin01);
        }

        internal static string FormatSignedSeekDelta(long deltaMs)
        {
            long absSec = Math.Abs(deltaMs) / 1000L;
            long mins = absSec / 60L;
            long secs = absSec % 60L;
            string sign = deltaMs >= 0 ? "+" : "-";
            return mins > 0 ? $"{sign}{mins}:{secs:00}" : $"{sign}{secs}秒";
        }

#if UNITY_EDITOR
        // Feed the actual Quest hand and controller data sources. A second visible
        // hand must never be needed, even if the other Touch controller is tracked.
        public void CheckQuestSingleHand()
        {
            var scene = CommonData.Instance;
            var eye = CommonData.GetOVRCameraRig().centerEyeAnchor;
            var oldLeft = leftCtrlState;
            var oldRight = rightCtrlState;
            var oldCooldown = waveCooldown;
            static void PoseFingers(HandDataAsset data, float degrees)
            {
                var tilt = Quaternion.AngleAxis(degrees, Vector3.forward);
                data.JointPoses[(int)HandJointId.HandIndexTip] = new Pose(tilt * new Vector3(-.02f, .16f, 0), tilt);
                data.JointPoses[(int)HandJointId.HandMiddleTip] = new Pose(tilt * Vector3.up * .17f, tilt);
                data.JointPoses[(int)HandJointId.HandRingTip] = new Pose(tilt * new Vector3(.02f, .16f, 0), tilt);
            }
            try
            {
                foreach (bool left in new[] { true, false })
                foreach (bool withController in new[] { false, true })
                {
                    using var free = new ReplayInput(scene, eye, left);
                    using var other = new ReplayInput(scene, eye, !left);
                    free.SetMode(true);
                    other.Tracked = withController;
                    other.SetMode(false);
                    leftCtrlState.isTrackedNow = IsControllerTrackedNow(true, scene.leftController);
                    rightCtrlState.isTrackedNow = IsControllerTrackedNow(false, scene.rightController);
                    if (leftCtrlState.isTrackedNow != (!left && withController) ||
                        rightCtrlState.isTrackedNow != (left && withController))
                        throw new System.InvalidOperationException("Unexpected Quest controller tracking during hand test");
                    var hand = left ? scene.leftHand : scene.rightHand;
                    var data = hand.ModifyDataFromSource.GetData();
                    for (int i = 0; i < data.JointPoses.Length; i++) data.JointPoses[i] = Pose.identity;
                    foreach (bool centered in new[] { false, true })
                    {
                        leftWave = rightWave = default;
                        waveCooldown = 0;
                        int backs = 0;
                        for (int frame = 0; frame <= 72; frame++)
                        {
                            float angle = centered ? 15 * (Mathf.PingPong(1 + frame / 9f, 2f) - 1) :
                                27 * Mathf.PingPong(frame / 18f, 1f);
                            PoseFingers(data, left ? -angle : angle);
                            free.Tick();
                            if (DetectBackWave(scene, true, true, frame / 72f)) backs++;
                        }
                        if (backs != 1) throw new System.InvalidOperationException(
                            $"Quest single hand left={left} oppositeController={withController} centered={centered} returned {backs} times");
                    }
                }
                foreach (bool closing in new[] { true, false })
                {
                    using var a = new ReplayInput(scene, eye, true);
                    using var b = new ReplayInput(scene, eye, false);
                    a.SetMode(true);
                    b.SetMode(true);
                    leftCtrlState.isTrackedNow = rightCtrlState.isTrackedNow = false;
                    leftWave = rightWave = default;
                    waveCooldown = 0;
                    foreach (var hand in new[] { scene.leftHand, scene.rightHand })
                    {
                        var data = hand.ModifyDataFromSource.GetData();
                        for (int i = 0; i < data.JointPoses.Length; i++) data.JointPoses[i] = Pose.identity;
                        PoseFingers(data, 0);
                    }
                    for (int frame = 0; frame <= 24; frame++)
                    {
                        a.HandOffset = Vector3.right * (.20f * (closing ? frame : 24 - frame) / 24);
                        b.HandOffset = -a.HandOffset;
                        a.Tick();
                        b.Tick();
                        if (DetectBackWave(scene, true, true, frame / 72f))
                            throw new System.InvalidOperationException("One-way two-hand movement triggered Back");
                    }
                }
            }
            finally
            {
                leftWave = rightWave = default;
                leftCtrlState = oldLeft;
                rightCtrlState = oldRight;
                waveCooldown = oldCooldown;
            }
        }

        public static void CheckPlaybackGestures()
        {
            if (SeekStep(true, 1f) != 10f || SeekStep(false, .51f) != 2f ||
                SeekStep(false, .75f) >= 20 || SeekStep(false, 1f) != 40f)
                throw new System.InvalidOperationException("Thumbstick acceleration");
            foreach (var hz in new[] { 45, 72, 90, 120 })
            {
                int Pass(float length, float seconds, float depth = 0, bool gap = false,
                    bool pivot = false, bool oneWay = false, bool centered = false)
                {
                    Wave left = default, right = default;
                    int count = 0;
                    int frames = Mathf.RoundToInt(hz * seconds);
                    for (int n = 0; n <= frames; n++)
                    {
                        if (gap && n == frames / 2) left = right = default;
                        float progress = centered ? Mathf.PingPong(1f + 5f * n / frames, 2f) - 1f :
                            oneWay ? (float)n / frames : Mathf.PingPong(2f * n / frames, 1f);
                        var pos = new Vector3(length, 0, depth) * progress;
                        var wrist = pivot ? Vector3.zero : pos;
                        var tips = pos + Vector3.up * (pivot ? Mathf.Sqrt(.16f * .16f - pos.x * pos.x) : .16f);
                        ref var hand = ref (length < 0 ? ref left : ref right);
                        if (hand.Sample(tips, wrist, Quaternion.identity, (float)n / hz)) count++;
                    }
                    return count;
                }
                // Start in the middle of a small wrist wave. Each side alone is below threshold.
                if (Pass(.04f, .65f, pivot: true, centered: true) != 1 ||
                    Pass(-.04f, .65f, pivot: true, centered: true) != 1 ||
                    Pass(.02f, .65f, pivot: true, centered: true) != 0)
                    throw new System.InvalidOperationException("Centered wrist wave at " + hz + " Hz");
                // Closing and spreading the hands each move a long way in one direction only.
                if (Pass(.2f, .35f, oneWay: true) != 0 || Pass(-.2f, .35f, oneWay: true) != 0 ||
                    Pass(.16f, .5f) != 1 || Pass(-.16f, .5f) != 1 || Pass(.08f, .5f) != 0 ||
                    Pass(.07f, .45f, pivot: true) != 1 || Pass(-.07f, .45f, pivot: true) != 1 ||
                    Pass(.035f, .45f, pivot: true) != 0 || Pass(.08f, .4f, pivot: true, oneWay: true) != 0 ||
                    Pass(.08f, .5f, pivot: true, gap: true) != 0 ||
                    Pass(.16f, 2f) != 0 || Pass(.16f, .5f, .2f) != 0 || Pass(.16f, .5f, gap: true) != 0)
                    throw new System.InvalidOperationException("Open hand wave recognition at " + hz + " Hz");
            }
        }

        public static void CheckGlobalHandGestures()
        {
            var eyeGo = new GameObject("FistGestureTestEye");
            try
            {
                var eye = eyeGo.transform;
                eye.position = Vector3.zero;
                eye.rotation = Quaternion.identity;
                CheckSigns(eye);

                Vector3 w = new(0f, -.05f, .40f);
                Vector3 i1 = w + new Vector3(-.022f, .088f, 0f);
                Vector3 m1 = w + new Vector3(0f, .092f, 0f);
                Vector3 r1 = w + new Vector3(.022f, .088f, 0f);

                // Degenerate zero-length skeleton (unposed ReplayInput) must never match fist.
                var zero = EvaluateFistPose(eye, w, w, w, w, w, w, w);
                if (zero.tracked || zero.fistEnter || zero.fistHold)
                    throw new InvalidOperationException("Degenerate skeleton matched fist");

                // Open hand, relaxed hand, and index pinch must not enter fist.
                var open = EvaluateFistPose(eye, w, i1, m1, r1,
                    i1 + new Vector3(0f, .075f, 0f), m1 + new Vector3(0f, .082f, 0f), r1 + new Vector3(0f, .072f, 0f));
                if (!open.tracked || open.fistEnter || open.fistHold || !open.handOpen)
                    throw new InvalidOperationException("Open hand misclassified by fist evaluator");

                var pinch = EvaluateFistPose(eye, w, i1, m1, r1,
                    i1 + new Vector3(.005f, .022f, -.055f), m1 + new Vector3(0f, .060f, -.025f), r1 + new Vector3(0f, .055f, -.025f));
                if (pinch.fistEnter || pinch.fistHold)
                    throw new InvalidOperationException("Index pinch misclassified as fist");

                var fist = EvaluateFistPose(eye, w, i1, m1, r1,
                    w + new Vector3(-.020f, .055f, -.032f), w + new Vector3(0f, .052f, -.034f), w + new Vector3(.020f, .056f, -.032f));
                if (!fist.tracked || !fist.inArmZone || !fist.fistEnter || !fist.fistHold || fist.handOpen)
                    throw new InvalidOperationException("Valid central fist not recognized");

                // Edge-of-FOV and resting-hand fists must be tracked for wide dragging, yet blocked from arming.
                FistSample EvalFistAt(Vector3 wristPos) => EvaluateFistPose(eye, wristPos,
                    wristPos + new Vector3(-.022f, .088f, 0f), wristPos + new Vector3(0f, .092f, 0f), wristPos + new Vector3(.022f, .088f, 0f),
                    wristPos + new Vector3(-.020f, .055f, -.032f), wristPos + new Vector3(0f, .052f, -.034f), wristPos + new Vector3(.020f, .056f, -.032f));
                foreach (var edgeWrist in new[]
                {
                    new Vector3(.38f, -.05f, .36f),   // far right edge
                    new Vector3(-.38f, -.05f, .36f),  // far left edge
                    new Vector3(0f, -.38f, .40f),     // resting low near lap
                    new Vector3(0f, .28f, .40f),      // near forehead
                    new Vector3(0f, -.05f, .16f),     // too close to headset
                })
                {
                    var edgeSample = EvalFistAt(edgeWrist);
                    if (edgeSample.inArmZone)
                        throw new InvalidOperationException($"Edge fist at {edgeWrist} must not enter arm zone");
                    FistTracker edgeTr = default;
                    for (int f = 0; f < 30; f++)
                    {
                        var ea = edgeTr.Step(edgeSample, Quaternion.identity, f / 72f, true, 60_000, 600_000, 1f, false, 1f);
                        if (ea.kind != FistEvent.None || edgeTr.Phase != FistPhase.Idle)
                            throw new InvalidOperationException($"Edge fist at {edgeWrist} armed unexpectedly");
                    }
                }

                // Verify seek preview -> clean open commit, return-to-origin cancel, tracking-loss cancel,
                // wide drag beyond arm zone, and vertical volume fine-tuning across refresh rates.
                foreach (var hz in new[] { 45, 72, 90, 120 })
                {
                    float dt = 1f / hz;
                    float t = 0f;
                    FistTracker tr = default;
                    FistSample MakeFist(Vector3 offset, bool armZone = true) => new FistSample
                    {
                        tracked = true, inArmZone = armZone, fistEnter = true, fistHold = true, handOpen = false,
                        palmCenter = fist.palmCenter + offset
                    };
                    FistSample MakeOpen(Vector3 offset, bool armZone = true) => new FistSample
                    {
                        tracked = true, inArmZone = armZone, fistEnter = false, fistHold = false, handOpen = true,
                        palmCenter = fist.palmCenter + offset
                    };

                    // 1) Arm in center + wide horizontal drag past armZone boundary + open -> SeekCommit
                    bool armed = false, previewed = false, committed = false;
                    long committedMs = -1;
                    for (int f = 0; f < Mathf.CeilToInt(.22f * hz); f++, t += dt)
                    {
                        var a = tr.Step(MakeFist(Vector3.zero), Quaternion.identity, t, true, 60_000, 600_000, .8f, false, 1f);
                        if (a.kind == FistEvent.Armed) armed = true;
                    }
                    if (!armed || tr.Phase != FistPhase.Armed)
                        throw new InvalidOperationException("Fist failed to arm at " + hz + " Hz");

                    int dragFrames = Mathf.CeilToInt(.25f * hz);
                    for (int f = 1; f <= dragFrames; f++, t += dt)
                    {
                        float x = .22f * f / dragFrames;
                        var a = tr.Step(MakeFist(new Vector3(x, 0f, 0f), armZone: x <= .14f), Quaternion.identity, t, true, 60_000, 600_000, .8f, false, 1f);
                        if (a.kind == FistEvent.SeekPreview && a.deltaMs > 0) previewed = true;
                    }
                    for (int f = 0; f < 3; f++, t += dt)
                    {
                        var a = tr.Step(MakeOpen(new Vector3(.22f, 0f, 0f), armZone: false), Quaternion.identity, t, true, 60_000, 600_000, .8f, false, 1f);
                        if (a.kind == FistEvent.SeekCommit) { committed = true; committedMs = a.targetMs; }
                    }
                    if (!previewed || !committed || committedMs <= 65_000)
                        throw new InvalidOperationException($"Fist seek commit failed at {hz} Hz (ms={committedMs})");

                    long MovieSeek(float x, float cap = 1f)
                    {
                        FistTracker tracker = default;
                        FistAction result = default;
                        for (int i = 0; i < hz; i++)
                            tracker.Step(MakeFist(Vector3.zero), Quaternion.identity, i * dt, true, 3_600_000, 7_200_000, .8f, false, 1f);
                        for (int i = 1; i <= 5; i++)
                            result = tracker.Step(MakeFist(Vector3.right * (x * i / 5f)),
                                Quaternion.identity, 1f + i * dt, true, 3_600_000, 7_200_000, .8f, cap < 1f, cap);
                        return result.deltaMs;
                    }
                    long wide = MovieSeek(.20f);
                    if (committedMs != 137_000 || MovieSeek(.06f) != 7_000 || wide < 900_000 ||
                        MovieSeek(-.20f) != -wide || MovieSeek(.26f) < 3 * wide ||
                        MovieSeek(.32f) != 3_600_000 || MovieSeek(.20f, .5625f) != 450_000)
                        throw new InvalidOperationException($"Fist long-film acceleration failed at {hz} Hz");
                    // 2) Tracking loss during Seek must CANCEL, never commit.
                    t += .5f;
                    for (int f = 0; f < Mathf.CeilToInt(.20f * hz); f++, t += dt)
                        tr.Step(MakeFist(Vector3.zero), Quaternion.identity, t, true, 60_000, 600_000, .8f, false, 1f);
                    for (int f = 1; f <= 10; f++, t += dt)
                        tr.Step(MakeFist(new Vector3(.10f * f / 10f, 0f, 0f)), Quaternion.identity, t, true, 60_000, 600_000, .8f, false, 1f);
                    bool sawCancel = false;
                    for (int f = 0; f < Mathf.CeilToInt(.20f * hz); f++, t += dt)
                    {
                        var a = tr.Step(default, Quaternion.identity, t, true, 60_000, 600_000, .8f, false, 1f);
                        if (a.kind == FistEvent.SeekCommit)
                            throw new InvalidOperationException("Tracking loss committed a fist seek at " + hz + " Hz");
                        if (a.kind == FistEvent.Cancelled && a.wasSeeking) sawCancel = true;
                    }
                    if (!sawCancel)
                        throw new InvalidOperationException("Tracking loss did not cancel fist seek at " + hz + " Hz");

                    // 3) Return to origin cancels seek cleanly.
                    t += .5f;
                    for (int f = 0; f < Mathf.CeilToInt(.20f * hz); f++, t += dt)
                        tr.Step(MakeFist(Vector3.zero), Quaternion.identity, t, true, 60_000, 600_000, .8f, false, 1f);
                    for (int f = 1; f <= 10; f++, t += dt)
                        tr.Step(MakeFist(new Vector3(.10f * f / 10f, 0f, 0f)), Quaternion.identity, t, true, 60_000, 600_000, .8f, false, 1f);
                    for (int f = 1; f <= 10; f++, t += dt)
                        tr.Step(MakeFist(new Vector3(.10f * (10 - f) / 10f, 0f, 0f)), Quaternion.identity, t, true, 60_000, 600_000, .8f, false, 1f);
                    bool cancelOnRelease = false;
                    for (int f = 0; f < 3; f++, t += dt)
                    {
                        var a = tr.Step(MakeOpen(Vector3.zero), Quaternion.identity, t, true, 60_000, 600_000, .8f, false, 1f);
                        if (a.kind == FistEvent.SeekCommit)
                            throw new InvalidOperationException("Return-to-origin committed a fist seek");
                        if (a.kind == FistEvent.SeekCancelled) cancelOnRelease = true;
                    }
                    if (!cancelOnRelease)
                        throw new InvalidOperationException("Return-to-origin did not cancel at " + hz + " Hz");

                    // 4) Vertical drag adjusts in-app volume down and hints ceiling at 100%.
                    t += .5f;
                    float vol = 1f;
                    bool sawVolDown = false, sawCeiling = false;
                    for (int f = 0; f < Mathf.CeilToInt(.20f * hz); f++, t += dt)
                        tr.Step(MakeFist(Vector3.zero), Quaternion.identity, t, true, 60_000, 600_000, vol, false, 1f);
                    for (int f = 1; f <= 12; f++, t += dt)
                    {
                        var a = tr.Step(MakeFist(new Vector3(0f, -.12f * f / 12f, 0f)), Quaternion.identity, t, true, 60_000, 600_000, vol, false, 1f);
                        if (a.kind == FistEvent.VolumeChanged) { vol = a.targetVolume; sawVolDown = true; }
                    }
                    if (!sawVolDown || vol > .55f || vol < .45f)
                        throw new InvalidOperationException($"Fist volume down unexpected: {vol} at {hz} Hz");
                    for (int f = 1; f <= 18; f++, t += dt)
                    {
                        float y = Mathf.Lerp(-.12f, .06f, f / 18f);
                        var a = tr.Step(MakeFist(new Vector3(0f, y, 0f)), Quaternion.identity, t, true, 60_000, 600_000, vol, false, 1f);
                        if (a.kind == FistEvent.VolumeChanged) vol = a.targetVolume;
                        if (a.kind == FistEvent.VolumeCeilingHint) sawCeiling = true;
                    }
                    if (vol < .999f || !sawCeiling)
                        throw new InvalidOperationException($"Fist volume ceiling check failed (vol={vol}, hint={sawCeiling}) at {hz} Hz");
                    for (int f = 0; f < 3; f++, t += dt)
                        tr.Step(MakeOpen(new Vector3(0f, .06f, 0f)), Quaternion.identity, t, true, 60_000, 600_000, vol, false, 1f);
                }
            }
            finally
            {
                DestroyImmediate(eyeGo);
            }
        }

        public void CheckQuestGlobalGestures()
        {
            var scene = CommonData.Instance;
            var eye = CommonData.GetOVRCameraRig().centerEyeAnchor;
            bool oldEnabled = GlobalHandGestures.Enabled;
            var oldLeft = leftCtrlState;
            var oldRight = rightCtrlState;
            var oldCooldown = waveCooldown;
            var oldRightGesture = rightGesture;
            var oldOwner = owner;
            var oldRightTriggerChord = rightTriggerUsedChord;
            int clicks = 0;
            UnityEngine.Events.UnityAction onClick = () => clicks++;
            OnPinchClick.AddListener(onClick);
            try
            {
                // Clenching into a fist after a transient index pinch must NOT emit OnPinchClick.
                GlobalHandGestures.Enabled = true;
                ResetGlobalGestures();
                owner = Source.None;
                rightGesture = default;
                rightTriggerUsedChord = false;
                using var handSim = new ReplayInput(scene, eye, false);
                handSim.SetMode(true);
                handSim.HandOffset = new Vector3(0f, .10f, .18f);
                leftCtrlState.isTrackedNow = rightCtrlState.isTrackedNow = false;
                var hand = scene.rightHand;
                var data = hand.ModifyDataFromSource.GetData();
                for (int i = 0; i < data.JointPoses.Length; i++) data.JointPoses[i] = Pose.identity;
                data.JointPoses[(int)HandJointId.HandIndex1] = new Pose(new Vector3(-.022f, .088f, 0f), Quaternion.identity);
                data.JointPoses[(int)HandJointId.HandMiddle1] = new Pose(new Vector3(0f, .092f, 0f), Quaternion.identity);
                data.JointPoses[(int)HandJointId.HandRing1] = new Pose(new Vector3(.022f, .088f, 0f), Quaternion.identity);
                // Frame 1: transient pinch while fingers still half open.
                // Pass null for handRay because synchronous headless replay does not tick Meta XR's InteractorGroup out of Disabled.
                data.JointPoses[(int)HandJointId.HandIndexTip] = new Pose(new Vector3(-.018f, .105f, -.045f), Quaternion.identity);
                data.JointPoses[(int)HandJointId.HandMiddleTip] = new Pose(new Vector3(0f, .148f, -.020f), Quaternion.identity);
                data.JointPoses[(int)HandJointId.HandRingTip] = new Pose(new Vector3(.022f, .142f, -.020f), Quaternion.identity);
                handSim.Trigger(true);
                SampleFistControl(scene, true, true);
                SampleGesture(ref rightGesture, false, scene.rightHand, scene.rightController, null, scene.rightControllerRayInteractor);
                if (!rightGesture.pressed)
                    throw new InvalidOperationException($"Transient pinch setup did not engage before fist clench (blocked={rightGesture.blocked}, suppress={suppressRightHandPinch}, owner={owner}, connected={hand.IsConnected}, enabled={hand.isActiveAndEnabled})");
                // Frame 2: fingers close into fist -> cancels transient pinch
                data.JointPoses[(int)HandJointId.HandIndexTip] = new Pose(new Vector3(-.020f, .055f, -.032f), Quaternion.identity);
                data.JointPoses[(int)HandJointId.HandMiddleTip] = new Pose(new Vector3(0f, .052f, -.034f), Quaternion.identity);
                data.JointPoses[(int)HandJointId.HandRingTip] = new Pose(new Vector3(.020f, .056f, -.032f), Quaternion.identity);
                handSim.Tick();
                SampleFistControl(scene, true, true);
                SampleGesture(ref rightGesture, false, scene.rightHand, scene.rightController, null, scene.rightControllerRayInteractor);
                if (rightGesture.pressed || !IsFistControlActive)
                    throw new InvalidOperationException("Fist clench failed to cancel transient pinch");
                // Frame 3: release hand -> no click should have fired
                handSim.Trigger(false);
                SampleGesture(ref rightGesture, false, scene.rightHand, scene.rightController, null, scene.rightControllerRayInteractor);
                if (clicks != 0)
                    throw new InvalidOperationException("Clenching into fist triggered an unintended OnPinchClick");

                // Toggling off GlobalHandGestures must preserve legacy non-feed wave blocking.
                GlobalHandGestures.Enabled = false;
                ResetGlobalGestures();
                if (DetectBackWave(scene, false, true, Time.unscaledTime))
                    throw new InvalidOperationException("Back wave fired when global gestures were off outside playback");

                var right = handSim.HandRay.GetComponent<QuestHandRay>();
                rightGesture = default;
                handSim.Trigger(true);
                void SampleRight() => SampleGesture(ref rightGesture, false, hand, scene.rightController, null, scene.rightControllerRayInteractor);
                SampleRight();
                if (!rightGesture.pressed)
                    throw new InvalidOperationException("Quest ear test could not start a normal pinch");
                handSim.HandOffset = new Vector3(-.08f, .15f, -.30f);
                handSim.Tick();
                right.Sample(0f);
                SampleRight();
                if (rightGesture.pressed || !CommonData.IsRestingPointer(handSim.HandRay.Identifier))
                    throw new InvalidOperationException("Quest ear pose did not cancel the screen gesture");
                handSim.HandOffset = Vector3.zero;
                handSim.Trigger(false);
                right.Sample(.21f);
                right.Sample(.37f);
                SampleRight();
                if (!right.Active || clicks != 0) throw new InvalidOperationException("Quest ear recovery produced a click");
            }
            finally
            {
                OnPinchClick.RemoveListener(onClick);
                GlobalHandGestures.Enabled = oldEnabled;
                ResetGlobalGestures();
                leftCtrlState = oldLeft;
                rightCtrlState = oldRight;
                waveCooldown = oldCooldown;
                rightGesture = oldRightGesture;
                owner = oldOwner;
                rightTriggerUsedChord = oldRightTriggerChord;
            }
        }
#endif
    }
}
