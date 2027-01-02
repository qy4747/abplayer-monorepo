using System;

namespace ABPlayer
{
    public enum HoldSpeedTransitionKind
    {
        None = 0,
        Activated = 1,
        BoostSpeedUpdated = 2,
        Restored = 3,
        TapReleased = 4
    }

    public readonly struct HoldSpeedTransition
    {
        public readonly HoldSpeedTransitionKind Kind;
        public readonly float TargetSpeed;
        public readonly float PriorSpeed;
        public readonly float BoostSpeed;

        public HoldSpeedTransition(
            HoldSpeedTransitionKind kind,
            float targetSpeed,
            float priorSpeed,
            float boostSpeed)
        {
            Kind = kind;
            TargetSpeed = targetSpeed;
            PriorSpeed = priorSpeed;
            BoostSpeed = boostSpeed;
        }
    }

    /// <summary>
    /// Pure deterministic state machine for temporary hold-to-boost playback speed
    /// (configurable 1.5x / 2.0x / 3.0x). Releasing or cancelling always restores
    /// the exact prior playback speed.
    /// </summary>
    public sealed class HoldSpeedStateMachine
    {
        public const float DefaultBoostSpeed = 2.0f;
        public const float DefaultFaceHoldDelaySec = 0.32f;
        public const float DefaultStickClickHoldDelaySec = 0.12f;
        public const float MinPlaybackSpeed = 0.25f;
        public const float MaxPlaybackSpeed = 3.0f;

        public static readonly float[] SupportedBoostTiers = new float[] { 1.5f, 2.0f, 3.0f };

        float boostSpeed = DefaultBoostSpeed;
        bool isHolding;
        float heldDurationSec;
        bool isActive;
        float priorSpeed = 1.0f;
        float activeBoostSpeed = DefaultBoostSpeed;
        bool waitForRelease;

        public float BoostSpeed => boostSpeed;
        public bool IsHolding => isHolding;
        public float HeldDurationSec => heldDurationSec;
        public bool IsActive => isActive;
        public float PriorSpeed => priorSpeed;
        public float ActiveBoostSpeed => activeBoostSpeed;
        public bool WaitForRelease => waitForRelease;

        public HoldSpeedStateMachine(float initialBoostSpeed = DefaultBoostSpeed)
        {
            boostSpeed = NormalizeBoostSpeed(initialBoostSpeed);
            activeBoostSpeed = boostSpeed;
        }

        public static float NormalizeBoostSpeed(float speed)
        {
            if (float.IsNaN(speed) || float.IsInfinity(speed)) return DefaultBoostSpeed;
            if (speed < 1.75f) return 1.5f;
            if (speed < 2.5f) return 2.0f;
            return 3.0f;
        }

        public static float ClampPlaybackSpeed(float speed)
        {
            if (float.IsNaN(speed) || float.IsInfinity(speed)) return 1.0f;
            float clamped = speed < MinPlaybackSpeed ? MinPlaybackSpeed : (speed > MaxPlaybackSpeed ? MaxPlaybackSpeed : speed);
            return (float)(Math.Round(clamped * 100.0) / 100.0);
        }

        public HoldSpeedTransition SetBoostSpeed(float speed)
        {
            float normalized = NormalizeBoostSpeed(speed);
            boostSpeed = normalized;
            if (isActive && Math.Abs(activeBoostSpeed - normalized) > 0.001f)
            {
                activeBoostSpeed = normalized;
                return new HoldSpeedTransition(HoldSpeedTransitionKind.BoostSpeedUpdated, activeBoostSpeed, priorSpeed, activeBoostSpeed);
            }
            return new HoldSpeedTransition(HoldSpeedTransitionKind.None, 0f, priorSpeed, boostSpeed);
        }

        public HoldSpeedTransition Update(
            bool holdPressed,
            float dtSec,
            bool canBoost,
            float currentSpeed,
            float activationDelaySec = DefaultFaceHoldDelaySec)
        {
            float safeDt = (!float.IsNaN(dtSec) && !float.IsInfinity(dtSec) && dtSec > 0f) ? dtSec : 0f;
            float delay = (!float.IsNaN(activationDelaySec) && !float.IsInfinity(activationDelaySec) && activationDelaySec >= 0f)
                ? activationDelaySec
                : DefaultFaceHoldDelaySec;

            if (waitForRelease)
            {
                if (!holdPressed)
                {
                    waitForRelease = false;
                    isHolding = false;
                    heldDurationSec = 0f;
                }
                return new HoldSpeedTransition(HoldSpeedTransitionKind.None, 0f, priorSpeed, boostSpeed);
            }

            if (!canBoost)
            {
                if (isActive)
                {
                    float restore = priorSpeed;
                    isActive = false;
                    isHolding = false;
                    heldDurationSec = 0f;
                    waitForRelease = holdPressed;
                    return new HoldSpeedTransition(HoldSpeedTransitionKind.Restored, restore, restore, boostSpeed);
                }
                if (isHolding)
                {
                    isHolding = false;
                    heldDurationSec = 0f;
                    waitForRelease = holdPressed;
                }
                return new HoldSpeedTransition(HoldSpeedTransitionKind.None, 0f, priorSpeed, boostSpeed);
            }

            if (holdPressed)
            {
                if (!isHolding)
                {
                    isHolding = true;
                    heldDurationSec = 0f;
                }
                else
                {
                    heldDurationSec += safeDt;
                }

                if (!isActive && heldDurationSec >= delay)
                {
                    priorSpeed = ClampPlaybackSpeed(currentSpeed);
                    activeBoostSpeed = boostSpeed;
                    isActive = true;
                    return new HoldSpeedTransition(HoldSpeedTransitionKind.Activated, activeBoostSpeed, priorSpeed, activeBoostSpeed);
                }

                return new HoldSpeedTransition(HoldSpeedTransitionKind.None, 0f, priorSpeed, activeBoostSpeed);
            }

            // Released
            if (isActive)
            {
                float restore = priorSpeed;
                isActive = false;
                isHolding = false;
                heldDurationSec = 0f;
                return new HoldSpeedTransition(HoldSpeedTransitionKind.Restored, restore, restore, boostSpeed);
            }

            if (isHolding)
            {
                isHolding = false;
                heldDurationSec = 0f;
                return new HoldSpeedTransition(HoldSpeedTransitionKind.TapReleased, 0f, priorSpeed, boostSpeed);
            }

            return new HoldSpeedTransition(HoldSpeedTransitionKind.None, 0f, priorSpeed, boostSpeed);
        }

        public bool Cancel(bool requireRelease, out float restoreSpeed)
        {
            restoreSpeed = 0f;
            bool wasActive = isActive;
            if (wasActive)
            {
                restoreSpeed = priorSpeed;
                isActive = false;
            }
            if (requireRelease)
                waitForRelease = waitForRelease || isHolding || wasActive;
            else
                waitForRelease = false;
            isHolding = false;
            heldDurationSec = 0f;
            return wasActive;
        }

        public void Reset()
        {
            isActive = false;
            isHolding = false;
            heldDurationSec = 0f;
            priorSpeed = 1.0f;
            activeBoostSpeed = boostSpeed;
            waitForRelease = false;
        }
    }

    /// <summary>
    /// Unity-free chapter metadata supplied to the pre-select seek preview pill.
    /// S2 (EmbyChapterService) can supply this directly or via the Unity rich provider.
    /// </summary>
    public readonly struct SeekPreviewChapterInfo
    {
        public readonly string Title;
        public readonly long ChapterStartMs;
        public readonly long ChapterEndMs;
        public readonly int ChapterIndex;
        public readonly string ThumbnailKey;

        public SeekPreviewChapterInfo(
            string title,
            long chapterStartMs,
            long chapterEndMs,
            int chapterIndex = -1,
            string thumbnailKey = "")
        {
            Title = title ?? "";
            ChapterStartMs = chapterStartMs < 0L ? 0L : chapterStartMs;
            ChapterEndMs = chapterEndMs < ChapterStartMs ? ChapterStartMs : chapterEndMs;
            ChapterIndex = chapterIndex;
            ThumbnailKey = thumbnailKey ?? "";
        }

        public bool HasTitle => !string.IsNullOrEmpty(Title);
    }

    public delegate bool SeekPreviewChapterProvider(string mediaKey, long targetMs, out SeekPreviewChapterInfo chapter);

    public enum ThumbstickPreSelectPhase
    {
        Idle = 0,
        Scrubbing = 1,
        PendingCommit = 2
    }

    public enum ThumbstickPreSelectEventKind
    {
        None = 0,
        Started = 1,
        Updated = 2,
        Committed = 3,
        Cancelled = 4
    }

    public readonly struct ThumbstickPreSelectEvent
    {
        public readonly ThumbstickPreSelectEventKind Kind;
        public readonly long BaseMs;
        public readonly long TargetMs;
        public readonly long DeltaMs;
        public readonly long DurationMs;
        public readonly int DirectionSign;
        public readonly bool HitSeekCap;
        public readonly ThumbstickPreSelectPhase Phase;

        public ThumbstickPreSelectEvent(
            ThumbstickPreSelectEventKind kind,
            long baseMs,
            long targetMs,
            long durationMs,
            int directionSign,
            bool hitSeekCap,
            ThumbstickPreSelectPhase phase)
        {
            Kind = kind;
            BaseMs = baseMs;
            TargetMs = targetMs;
            DeltaMs = targetMs - baseMs;
            DurationMs = durationMs;
            DirectionSign = directionSign;
            HitSeekCap = hitSeekCap;
            Phase = phase;
        }
    }

    /// <summary>
    /// Pure deterministic state machine for thumbstick horizontal pre-select seeking:
    /// deflecting left/right accumulates a clamped preview timestamp without issuing
    /// intermediate SeekTo calls; returning to center commits a single SeekTo after
    /// a brief settle window; opposite flick or explicit Cancel aborts without seeking.
    /// </summary>
    public sealed class ThumbstickPreSelectSeekMachine
    {
        public const float EngageThreshold = 0.50f;
        public const float ReleaseThreshold = 0.32f;
        public const float OppositeCancelThreshold = 0.50f;
        public const float InitialRepeatDelaySec = 0.38f;
        public const float HoldRepeatIntervalSec = 0.16f;
        public const float CommitSettleSec = 0.12f;
        public const long BaseStepMs = 10_000L;

        ThumbstickPreSelectPhase phase = ThumbstickPreSelectPhase.Idle;
        long baseMs;
        long targetMs;
        long durationMs;
        int directionSign;
        bool hitSeekCap;
        bool waitForCenter;
        float repeatCountdownSec;
        float heldScrubSec;
        float commitCountdownSec;

        public ThumbstickPreSelectPhase Phase => phase;
        public bool IsActive => phase != ThumbstickPreSelectPhase.Idle;
        public bool IsPendingCommit => phase == ThumbstickPreSelectPhase.PendingCommit;
        public bool WaitForCenter => waitForCenter;
        public long BaseMs => baseMs;
        public long TargetMs => targetMs;
        public long DeltaMs => targetMs - baseMs;
        public long DurationMs => durationMs;
        public int DirectionSign => directionSign;
        public bool HitSeekCap => hitSeekCap;

        public static long ComputeStepMs(bool firstStep, float absStickX, float heldSec)
        {
            if (firstStep) return BaseStepMs;
            if (absStickX >= 0.92f) return heldSec >= 2.0f ? 60_000L : 30_000L;
            if (absStickX >= 0.72f) return 20_000L;
            return BaseStepMs;
        }

        public ThumbstickPreSelectEvent Update(
            float stickX,
            float stickY,
            float dtSec,
            bool canSeek,
            long currentPositionMs,
            long mediaDurationMs,
            long maxSeekableMs = -1L)
        {
            float sx = (!float.IsNaN(stickX) && !float.IsInfinity(stickX)) ? stickX : 0f;
            float sy = (!float.IsNaN(stickY) && !float.IsInfinity(stickY)) ? stickY : 0f;
            float dt = (!float.IsNaN(dtSec) && !float.IsInfinity(dtSec) && dtSec > 0f) ? dtSec : 0f;
            float absX = Math.Abs(sx);
            float absY = Math.Abs(sy);

            if (waitForCenter)
            {
                if (absX < ReleaseThreshold && absY < ReleaseThreshold)
                    waitForCenter = false;
                return BuildEvent(ThumbstickPreSelectEventKind.None);
            }

            if (!canSeek || mediaDurationMs <= 0L)
            {
                if (phase != ThumbstickPreSelectPhase.Idle)
                {
                    var cancelled = BuildEvent(ThumbstickPreSelectEventKind.Cancelled);
                    ClearActive(requireCenter: absX >= ReleaseThreshold);
                    return cancelled;
                }
                return BuildEvent(ThumbstickPreSelectEventKind.None);
            }

            long effectiveMaxMs = ResolveEffectiveMaxMs(mediaDurationMs, maxSeekableMs);

            if (phase == ThumbstickPreSelectPhase.Idle)
            {
                if (absX < EngageThreshold || absX < absY)
                    return BuildEvent(ThumbstickPreSelectEventKind.None);

                directionSign = sx > 0f ? 1 : -1;
                durationMs = mediaDurationMs;
                baseMs = ClampMs(currentPositionMs, 0L, mediaDurationMs);
                targetMs = baseMs;
                hitSeekCap = false;
                heldScrubSec = 0f;
                repeatCountdownSec = InitialRepeatDelaySec;
                commitCountdownSec = CommitSettleSec;
                phase = ThumbstickPreSelectPhase.Scrubbing;

                ApplyStep(directionSign * ComputeStepMs(true, absX, 0f), mediaDurationMs, effectiveMaxMs);
                return BuildEvent(ThumbstickPreSelectEventKind.Started);
            }

            durationMs = mediaDurationMs;

            // Opposite-direction flick cancels without seeking (from either Scrubbing or PendingCommit).
            if (sx * directionSign <= -OppositeCancelThreshold)
            {
                var cancelled = BuildEvent(ThumbstickPreSelectEventKind.Cancelled);
                ClearActive(requireCenter: true);
                return cancelled;
            }

            bool centered = absX < ReleaseThreshold && absY < ReleaseThreshold;

            // Rolling stick into strong vertical deflection cancels instead of committing.
            if (absX < ReleaseThreshold && absY >= EngageThreshold)
            {
                var cancelled = BuildEvent(ThumbstickPreSelectEventKind.Cancelled);
                ClearActive(requireCenter: true);
                return cancelled;
            }

            if (phase == ThumbstickPreSelectPhase.Scrubbing)
            {
                if (centered)
                {
                    phase = ThumbstickPreSelectPhase.PendingCommit;
                    commitCountdownSec = CommitSettleSec;
                    return BuildEvent(ThumbstickPreSelectEventKind.None);
                }

                if (sx * directionSign >= EngageThreshold && absX >= absY)
                {
                    heldScrubSec += dt;
                    repeatCountdownSec -= dt;
                    if (repeatCountdownSec <= 0f)
                    {
                        repeatCountdownSec = HoldRepeatIntervalSec;
                        long step = ComputeStepMs(false, absX, heldScrubSec);
                        ApplyStep(directionSign * step, mediaDurationMs, effectiveMaxMs);
                        return BuildEvent(ThumbstickPreSelectEventKind.Updated);
                    }
                }
                return BuildEvent(ThumbstickPreSelectEventKind.None);
            }

            // Phase == PendingCommit
            if (sx * directionSign >= EngageThreshold && absX >= absY)
            {
                // Rapid repeat tap in same direction accumulates into the same single seek.
                phase = ThumbstickPreSelectPhase.Scrubbing;
                repeatCountdownSec = InitialRepeatDelaySec;
                commitCountdownSec = CommitSettleSec;
                ApplyStep(directionSign * BaseStepMs, mediaDurationMs, effectiveMaxMs);
                return BuildEvent(ThumbstickPreSelectEventKind.Updated);
            }

            // Require BOTH X and Y axes to remain centered throughout the commit settle window.
            if (!centered)
            {
                commitCountdownSec = CommitSettleSec;
                return BuildEvent(ThumbstickPreSelectEventKind.None);
            }

            commitCountdownSec -= dt;
            if (commitCountdownSec <= 0f)
            {
                bool changed = targetMs != baseMs;
                var result = BuildEvent(changed ? ThumbstickPreSelectEventKind.Committed : ThumbstickPreSelectEventKind.Cancelled);
                ClearActive(requireCenter: false);
                return result;
            }

            return BuildEvent(ThumbstickPreSelectEventKind.None);
        }

        public ThumbstickPreSelectEvent Cancel(bool requireCenter = true)
        {
            if (phase == ThumbstickPreSelectPhase.Idle)
            {
                waitForCenter = requireCenter;
                return BuildEvent(ThumbstickPreSelectEventKind.None);
            }
            var cancelled = BuildEvent(ThumbstickPreSelectEventKind.Cancelled);
            ClearActive(requireCenter);
            return cancelled;
        }

        public void Reset()
        {
            phase = ThumbstickPreSelectPhase.Idle;
            baseMs = 0L;
            targetMs = 0L;
            durationMs = 0L;
            directionSign = 0;
            hitSeekCap = false;
            waitForCenter = false;
            repeatCountdownSec = 0f;
            heldScrubSec = 0f;
            commitCountdownSec = 0f;
        }

        void ApplyStep(long deltaMs, long mediaDurationMs, long effectiveMaxMs)
        {
            if (deltaMs > 0L && targetMs >= effectiveMaxMs)
            {
                // Never jump backwards when current position is already at or past a progressive seek cap.
                hitSeekCap = effectiveMaxMs < mediaDurationMs;
                return;
            }

            long raw;
            if (deltaMs > 0L && targetMs > long.MaxValue - deltaMs) raw = mediaDurationMs;
            else if (deltaMs < 0L && targetMs < long.MinValue - deltaMs) raw = 0L;
            else raw = targetMs + deltaMs;

            if (raw < 0L)
            {
                targetMs = 0L;
                hitSeekCap = false;
                return;
            }

            if (deltaMs > 0L && raw > effectiveMaxMs)
            {
                targetMs = effectiveMaxMs;
                hitSeekCap = effectiveMaxMs < mediaDurationMs;
                return;
            }

            if (raw > mediaDurationMs)
            {
                targetMs = mediaDurationMs;
                hitSeekCap = false;
                return;
            }

            targetMs = raw;
            hitSeekCap = false;
        }

        void ClearActive(bool requireCenter)
        {
            phase = ThumbstickPreSelectPhase.Idle;
            baseMs = 0L;
            targetMs = 0L;
            durationMs = 0L;
            directionSign = 0;
            hitSeekCap = false;
            repeatCountdownSec = 0f;
            heldScrubSec = 0f;
            commitCountdownSec = 0f;
            waitForCenter = requireCenter;
        }

        ThumbstickPreSelectEvent BuildEvent(ThumbstickPreSelectEventKind kind)
        {
            return new ThumbstickPreSelectEvent(kind, baseMs, targetMs, durationMs, directionSign, hitSeekCap, phase);
        }

        static long ResolveEffectiveMaxMs(long mediaDurationMs, long maxSeekableMs)
        {
            if (maxSeekableMs >= 0L && maxSeekableMs < mediaDurationMs)
                return maxSeekableMs;
            return mediaDurationMs;
        }

        static long ClampMs(long value, long min, long max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }
    }

    /// <summary>
    /// Session-only viewing hand/input lock state machine.
    /// Suppresses accidental clicks, swipes, thumbstick nudges, and popup opens during
    /// playback while preserving explicit deliberate unlock (hold back/menu button or
    /// click explicit unlock affordance). Never persisted across app restarts.
    /// </summary>
    public sealed class ViewingInputLockStateMachine
    {
        public const float DefaultUnlockHoldSec = 0.90f;

        readonly float unlockHoldThresholdSec;
        bool isLocked;
        float unlockHoldSec;
        double lastBlockedHintAtSec = -1000.0;

        public bool IsLocked => isLocked;
        public float UnlockHoldSec => unlockHoldSec;
        public float UnlockHoldThresholdSec => unlockHoldThresholdSec;
        public float UnlockProgress01 => isLocked && unlockHoldThresholdSec > 0f
            ? Math.Max(0f, Math.Min(1f, unlockHoldSec / unlockHoldThresholdSec))
            : 0f;

        public ViewingInputLockStateMachine(float unlockHoldThresholdSeconds = DefaultUnlockHoldSec)
        {
            unlockHoldThresholdSec = (!float.IsNaN(unlockHoldThresholdSeconds) && !float.IsInfinity(unlockHoldThresholdSeconds) && unlockHoldThresholdSeconds > 0.1f)
                ? unlockHoldThresholdSeconds
                : DefaultUnlockHoldSec;
        }

        public bool Lock()
        {
            if (isLocked) return false;
            isLocked = true;
            unlockHoldSec = 0f;
            return true;
        }

        public bool Unlock()
        {
            if (!isLocked) return false;
            isLocked = false;
            unlockHoldSec = 0f;
            return true;
        }

        public bool Toggle()
        {
            if (isLocked)
            {
                Unlock();
                return false;
            }
            Lock();
            return true;
        }

        public bool ResetOnLeavePlayback()
        {
            lastBlockedHintAtSec = -1000.0;
            return Unlock();
        }

        public bool ShouldSuppressPlaybackInput() => isLocked;

        /// <summary>
        /// Advances deliberate button-hold unlock while locked.
        /// Returns true on the exact tick that unlocks the session.
        /// </summary>
        public bool UpdateUnlockHold(bool unlockButtonHeld, float dtSec)
        {
            if (!isLocked)
            {
                unlockHoldSec = 0f;
                return false;
            }
            if (!unlockButtonHeld)
            {
                unlockHoldSec = 0f;
                return false;
            }
            float dt = (!float.IsNaN(dtSec) && !float.IsInfinity(dtSec) && dtSec > 0f) ? dtSec : 0f;
            unlockHoldSec += dt;
            if (unlockHoldSec >= unlockHoldThresholdSec)
            {
                isLocked = false;
                unlockHoldSec = 0f;
                return true;
            }
            return false;
        }

        public bool ShouldShowBlockedHint(double nowSec, double cooldownSec = 2.0)
        {
            if (!isLocked) return false;
            double safeCooldown = cooldownSec > 0.0 ? cooldownSec : 0.0;
            if (nowSec - lastBlockedHintAtSec < safeCooldown) return false;
            lastBlockedHintAtSec = nowSec;
            return true;
        }
    }
}
