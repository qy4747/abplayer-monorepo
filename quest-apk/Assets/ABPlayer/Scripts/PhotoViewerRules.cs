using System;
using System.Collections.Generic;

namespace ABPlayer
{
    public enum PhotoDepthVisualKind
    {
        Off = 0,
        Queued = 1,
        Generating = 2,
        Active = 3,
        Retry = 4,
    }

    public readonly struct PhotoDepthVisualState
    {
        public readonly PhotoDepthVisualKind Kind;
        public readonly string Tooltip;
        public readonly string ActionLabel;

        public PhotoDepthVisualState(PhotoDepthVisualKind kind, string tooltip, string actionLabel)
        {
            Kind = kind;
            Tooltip = tooltip;
            ActionLabel = actionLabel;
        }
    }

    public readonly struct PhotoPositionSummary
    {
        public readonly int Ordinal;
        public readonly int TotalInPage;
        public readonly bool HasPreviousInPage;
        public readonly bool HasNextInPage;

        public PhotoPositionSummary(int ordinal, int totalInPage, bool hasPreviousInPage, bool hasNextInPage)
        {
            Ordinal = ordinal;
            TotalInPage = totalInPage;
            HasPreviousInPage = hasPreviousInPage;
            HasNextInPage = hasNextInPage;
        }
    }

    /// <summary>
    /// Generation-stamped ownership token for in-flight photo preload jobs so rapid
    /// A -> B -> A -> B transitions cannot let a stale waiter release or steal a newer waiter's texture.
    /// </summary>
    public struct PhotoPreloadOwnership
    {
        public int OwnerGeneration { get; private set; }
        public bool IsClaimed => OwnerGeneration > 0;

        public void Claim(int generation)
        {
            if (generation > 0) OwnerGeneration = generation;
        }

        public bool IsOwnedBy(int generation) => generation > 0 && OwnerGeneration == generation;

        public bool ReleaseIfOwner(int generation)
        {
            if (generation <= 0 || OwnerGeneration != generation) return false;
            OwnerGeneration = 0;
            return true;
        }

        public void Clear() => OwnerGeneration = 0;
    }

    public static class PhotoViewerRules
    {
        public const float MinStandardAspect = 0.2f;
        public const float MaxStandardAspect = 5.0f;
        const float BaseScaleConstant = 2.232f;
        const float AspectWeight = 0.6f;

        // Scene collider half-extents (ABPlayer.unity: PositionControllerBar 0.49m, SizeController 0.30m).
        public const float PositionBarColliderHalfWidth = 0.245f;
        public const float SizeHandleColliderHalfWidth = 0.150f;
        public const float HandleCornerInsetX = 0.050f;
        public const float MinHandleClearance = 0.015f;
        public const float MinHandleHalfWidth =
            PositionBarColliderHalfWidth + SizeHandleColliderHalfWidth + MinHandleClearance + HandleCornerInsetX;
        public const float MinHandleHalfHeight = 0.28f;

        /// <summary>
        /// Computes spatial photo screen dimensions matching video player scale while preserving
        /// the exact original aspect ratio even for ultra-tall screenshots or ultra-wide panoramas.
        /// </summary>
        public static void ComputePhotoDisplaySize(float aspect, out float width, out float height)
        {
            if (float.IsNaN(aspect) || float.IsInfinity(aspect) || aspect <= 0f)
                aspect = 16f / 9f;

            if (aspect < MinStandardAspect)
            {
                height = BaseScaleConstant / (1f + AspectWeight * MinStandardAspect);
                width = height * aspect;
                return;
            }
            if (aspect > MaxStandardAspect)
            {
                float maxHeight = BaseScaleConstant / (1f + AspectWeight * MaxStandardAspect);
                width = MaxStandardAspect * maxHeight;
                height = width / aspect;
                return;
            }
            height = BaseScaleConstant / (1f + AspectWeight * aspect);
            width = aspect * height;
        }

        /// <summary>
        /// Computes half-extents for free-screen move/resize handles so narrow portrait images
        /// never overlap right/left SizeController colliders with PositionControllerBar.
        /// </summary>
        public static void ComputePhotoHandleHalfExtents(float width, float height, out float handleHalfW, out float handleHalfH)
        {
            handleHalfW = Math.Max(0.5f * width, MinHandleHalfWidth);
            handleHalfH = Math.Max(0.5f * height, MinHandleHalfHeight);
        }

        public const float SwipeMaxAngularHorizTan = 0.16f;
        public const float SwipeMaxAngularVertTan = 0.125f;
        public const float SwipeMinWorldThresholdMeters = 0.06f;

        /// <summary>
        /// Caps screen-normalized swipe thresholds by a comfortable angular ray sweep so enlarging
        /// the floating screen (or viewing a huge fixed screen) does not require exaggerated wrist flicks,
        /// while keeping default and smaller screens identical to their tuned base ratios.
        /// </summary>
        public static void ComputeEffectiveSwipeLocalThresholds(
            float baseLocalX,
            float baseLocalY,
            float screenWidthMeters,
            float screenHeightMeters,
            float rayDistanceMeters,
            out float effectiveLocalX,
            out float effectiveLocalY)
        {
            float safeBaseX = float.IsFinite(baseLocalX) && baseLocalX > 1e-4f ? baseLocalX : 0.14f;
            float safeBaseY = float.IsFinite(baseLocalY) && baseLocalY > 1e-4f ? baseLocalY : 0.125f;
            float safeW = float.IsFinite(screenWidthMeters) && screenWidthMeters > 0.05f ? screenWidthMeters : 1f;
            float safeH = float.IsFinite(screenHeightMeters) && screenHeightMeters > 0.05f ? screenHeightMeters : 1f;
            if (!float.IsFinite(rayDistanceMeters) || rayDistanceMeters <= 0.05f)
            {
                effectiveLocalX = safeBaseX;
                effectiveLocalY = safeBaseY;
                return;
            }
            float maxWorldX = Math.Max(SwipeMinWorldThresholdMeters, rayDistanceMeters * SwipeMaxAngularHorizTan);
            float maxWorldY = Math.Max(SwipeMinWorldThresholdMeters, rayDistanceMeters * SwipeMaxAngularVertTan);
            float effWorldX = Math.Min(safeBaseX * safeW, maxWorldX);
            float effWorldY = Math.Min(safeBaseY * safeH, maxWorldY);
            effectiveLocalX = effWorldX / safeW;
            effectiveLocalY = effWorldY / safeH;
        }

        /// <summary>
        /// Resolves final swipe direction on release using the release-frame evaluation,
        /// handling both last-frame threshold crossings and drag-back-to-center cancellation.
        /// </summary>
        public static int ResolveSwipeReleaseDirection(
            int armedDirection,
            int releaseCandidateDirection,
            float releaseDominantMag,
            bool releaseCommitReady,
            bool releaseReturnedToCenter)
        {
            if (releaseReturnedToCenter) return 0;
            if (releaseCommitReady && releaseCandidateDirection != 0) return releaseCandidateDirection;
            if (armedDirection != 0 && (releaseCandidateDirection != armedDirection || releaseDominantMag < 0.72f)) return 0;
            return armedDirection;
        }

        /// <summary>
        /// Monotonic passthrough brightness factor for photo viewing across the full [0..1] slider range
        /// (no dead zone above DEFAULT_BRIGHTNESS = 0.4).
        /// </summary>
        public static float ComputePhotoPassthroughBaseBrightness(float intensity, float defaultBrightness = 0.4f)
        {
            float clamped = Math.Max(0f, Math.Min(1f, intensity));
            float pivot = Math.Max(0.05f, Math.Min(0.95f, defaultBrightness));
            if (clamped <= pivot)
            {
                float t = clamped / pivot;
                return 0.28f + (0.85f - 0.28f) * t;
            }
            float hi = (clamped - pivot) / (1f - pivot);
            return 0.85f + (1.00f - 0.85f) * hi;
        }

        public static int FindAdjacentPhotoIndex(IReadOnlyList<int> photoIds, int currentIndex, int direction)
        {
            if (photoIds == null || photoIds.Count == 0 || direction == 0) return -1;
            int step = direction > 0 ? 1 : -1;
            int start = currentIndex;
            if (start < 0 || start >= photoIds.Count) return -1;
            for (int i = start + step; i >= 0 && i < photoIds.Count; i += step)
            {
                if (photoIds[i] > 0) return i;
            }
            return -1;
        }

        public static PhotoPositionSummary SummarizePosition(IReadOnlyList<int> photoIds, int currentIndex)
        {
            if (photoIds == null || photoIds.Count == 0)
                return new PhotoPositionSummary(0, 0, false, false);
            int total = 0;
            int ordinal = 0;
            for (int i = 0; i < photoIds.Count; i++)
            {
                if (photoIds[i] <= 0) continue;
                total++;
                if (i == currentIndex) ordinal = total;
            }
            bool hasPrev = FindAdjacentPhotoIndex(photoIds, currentIndex, -1) >= 0;
            bool hasNext = FindAdjacentPhotoIndex(photoIds, currentIndex, 1) >= 0;
            return new PhotoPositionSummary(ordinal, total, hasPrev, hasNext);
        }

        public static string FormatCounter(PhotoPositionSummary summary, int pageNumber, int pageCount)
        {
            if (summary.TotalInPage <= 0 || summary.Ordinal <= 0) return "";
            string inner = $"{summary.Ordinal} / {summary.TotalInPage}";
            return pageCount > 1 ? $"第 {pageNumber}/{pageCount} 页 · {inner}" : inner;
        }

        public static PhotoDepthVisualState ResolveDepthVisual(
            bool wantStereo,
            bool hasStereo,
            bool useDevice,
            bool loadFailed,
            bool queued)
        {
            if (loadFailed)
                return new PhotoDepthVisualState(PhotoDepthVisualKind.Retry, "重新加载图片", "重试");
            if (wantStereo && hasStereo)
                return new PhotoDepthVisualState(
                    PhotoDepthVisualKind.Active,
                    useDevice ? "关闭端侧 3D" : "关闭电脑 3D",
                    "切回 2D");
            if (wantStereo)
                return new PhotoDepthVisualState(
                    queued ? PhotoDepthVisualKind.Queued : PhotoDepthVisualKind.Generating,
                    "取消开启 3D",
                    "取消开启");
            if (hasStereo)
                return new PhotoDepthVisualState(
                    PhotoDepthVisualKind.Off,
                    useDevice ? "切换端侧 3D" : "切换电脑 3D",
                    "切换 3D");
            return new PhotoDepthVisualState(
                PhotoDepthVisualKind.Off,
                useDevice ? "开启端侧 3D" : "开启电脑 3D",
                "转 3D");
        }

        public static int[] ResolvePreloadOrder(IReadOnlyList<int> photoIds, int currentIndex, int preferredDirection)
        {
            if (photoIds == null || photoIds.Count == 0 || currentIndex < 0 || currentIndex >= photoIds.Count)
                return Array.Empty<int>();
            int firstDir = preferredDirection < 0 ? -1 : 1;
            int secondDir = -firstDir;
            int firstIdx = FindAdjacentPhotoIndex(photoIds, currentIndex, firstDir);
            int secondIdx = FindAdjacentPhotoIndex(photoIds, currentIndex, secondDir);

            int firstId = firstIdx >= 0 ? photoIds[firstIdx] : 0;
            int secondId = secondIdx >= 0 ? photoIds[secondIdx] : 0;
            int currentId = photoIds[currentIndex];

            if (firstId == currentId) firstId = 0;
            if (secondId == currentId || secondId == firstId) secondId = 0;

            if (firstId > 0 && secondId > 0) return new[] { firstId, secondId };
            if (firstId > 0) return new[] { firstId };
            if (secondId > 0) return new[] { secondId };
            return Array.Empty<int>();
        }

        public static bool ShouldKeepPreloadedPhoto(int cachedPhotoId, int currentPhotoId, IReadOnlyList<int> desiredNeighbors)
        {
            if (cachedPhotoId <= 0 || cachedPhotoId == currentPhotoId) return false;
            if (desiredNeighbors == null) return false;
            for (int i = 0; i < desiredNeighbors.Count; i++)
            {
                if (desiredNeighbors[i] == cachedPhotoId) return true;
            }
            return false;
        }

        /// <summary>
        /// Performs atomic preload cache transition when navigating from outgoingId to incomingId:
        /// 1) Stashes outgoingValue into cache if it differs from incomingId.
        /// 2) Extracts incomingId BEFORE pruning so a preloaded target is never evicted before hit.
        /// 3) Prunes entries outside desiredNeighbors and appends evicted values to evictedOut.
        /// </summary>
        public static bool TransitionPreloadCache<T>(
            IDictionary<int, T> cache,
            int outgoingId,
            T outgoingValue,
            bool hasOutgoingValue,
            int incomingId,
            IReadOnlyList<int> desiredNeighbors,
            out T incomingHit,
            ICollection<T> evictedOut)
        {
            incomingHit = default;
            if (cache == null) return false;

            if (hasOutgoingValue)
            {
                if (outgoingId > 0 && outgoingId != incomingId && !cache.ContainsKey(outgoingId))
                    cache[outgoingId] = outgoingValue;
                else
                    evictedOut?.Add(outgoingValue);
            }

            bool hit = false;
            if (incomingId > 0 && cache.TryGetValue(incomingId, out var found))
            {
                cache.Remove(incomingId);
                incomingHit = found;
                hit = true;
            }

            if (cache.Count > 0)
            {
                List<int> toRemove = null;
                foreach (var kv in cache)
                {
                    if (!ShouldKeepPreloadedPhoto(kv.Key, incomingId, desiredNeighbors))
                        (toRemove ??= new List<int>()).Add(kv.Key);
                }
                if (toRemove != null)
                {
                    for (int i = 0; i < toRemove.Count; i++)
                    {
                        int key = toRemove[i];
                        if (cache.TryGetValue(key, out var val))
                        {
                            evictedOut?.Add(val);
                            cache.Remove(key);
                        }
                    }
                }
            }
            return hit;
        }
    }
}
