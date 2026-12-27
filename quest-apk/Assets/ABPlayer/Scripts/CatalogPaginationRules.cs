using System;

namespace ABPlayer
{
    public enum CatalogAppendAction
    {
        Done = 0,
        AutoSkipNext = 1,
        CooldownRetry = 2
    }

    public enum ShortSourceFailureAction
    {
        ConsumeAndContinue = 0,
        RetryKeepHead = 1,
        RetryRefundRegion = 2,
        HardExhaustRegion = 3
    }

    public enum ManagedKeyboardStatus
    {
        Visible = 0,
        Done = 1,
        Canceled = 2,
        LostFocus = 3
    }

    public enum ManagedKeyboardTickAction
    {
        KeepOpen = 0,
        NudgeIme = 1,
        RetryReopen = 2,
        CommitAndClose = 3,
        CancelAndClose = 4,
        FinishWithoutSubmit = 5
    }

    public readonly struct CatalogAppendResolution
    {
        public readonly string NextCursor;
        public readonly CatalogAppendAction Action;
        public readonly bool ShouldNotifyEmpty;

        public CatalogAppendResolution(string nextCursor, CatalogAppendAction action, bool shouldNotifyEmpty = false)
        {
            NextCursor = nextCursor ?? "";
            Action = action;
            ShouldNotifyEmpty = shouldNotifyEmpty;
        }
    }

    /// <summary>
    /// Pure, Unity-free catalog pagination, Bilibili new-region feed mapping, and XR keyboard heuristics.
    /// Compiled into both the Unity project and Tools/PlaybackRules.Tests.
    /// </summary>
    public static class CatalogPaginationRules
    {
        public const int MaxSkippedEmptyPages = 2;
        public const float EmptyPageRetryCooldownSeconds = 2.5f;
        public const float KeyboardStartupGraceSeconds = 0.60f;
        public const float KeyboardImeNudgeDelaySeconds = 0.25f;
        public const float KeyboardColdRetryDelaySeconds = 0.55f;
        public const int KeyboardMaxAutoRetries = 1;

        /// <summary>
        /// Decides how an appended page updates the browse cursor without prematurely wiping pagination
        /// on transient duplicate/filtered pages or entering an unbounded synchronous fetch loop.
        /// </summary>
        public static CatalogAppendResolution ResolveAppend(
            string previousCursor,
            string reportedNextCursor,
            int rawItemCount,
            int addedCount,
            int skippedPages,
            bool keepStalledCursorForRetry,
            bool deferEmptyPageToUnderfilledChain,
            int maxSkippedEmptyPages = MaxSkippedEmptyPages)
        {
            string prev = (previousCursor ?? "").Trim();
            string next = (reportedNextCursor ?? "").Trim();

            if (next.Length == 0)
                return new CatalogAppendResolution("", CatalogAppendAction.Done);

            if (addedCount > 0)
                return new CatalogAppendResolution(next, CatalogAppendAction.Done);

            // Preserve existing underfilled sparse-filter auto-chain behavior (e.g. AVM multi-scalar filter)
            // when a non-external page returns 0 raw items while the grid has fewer than 2 rows.
            if (deferEmptyPageToUnderfilledChain && rawItemCount == 0 && !keepStalledCursorForRetry)
                return new CatalogAppendResolution(next == prev ? "" : next, CatalogAppendAction.Done);

            if (next == prev)
            {
                return keepStalledCursorForRetry
                    ? new CatalogAppendResolution(next, CatalogAppendAction.CooldownRetry, shouldNotifyEmpty: true)
                    : new CatalogAppendResolution("", CatalogAppendAction.Done);
            }

            if (skippedPages < Math.Max(0, maxSkippedEmptyPages))
                return new CatalogAppendResolution(next, CatalogAppendAction.AutoSkipNext);

            return new CatalogAppendResolution(next, CatalogAppendAction.CooldownRetry, shouldNotifyEmpty: true);
        }

        /// <summary>
        /// Classifies a null-row response from a Bilibili short-video source.
        /// RegionFeed keeps its channel alive for retry unless explicitly 404/-404;
        /// Ranking/Latest/Popular fall through to fallback sources on endpoint risk-control (-352/-412/-799/403)
        /// whenever the bucket still has another source to try.
        /// </summary>
        public static ShortSourceFailureAction ClassifyShortSourceFailure(
            bool isRegionFeed, long httpCode, int apiCode, bool hasFallbackSource)
        {
            if (isRegionFeed)
            {
                if (httpCode == 404 || apiCode == -404)
                    return ShortSourceFailureAction.HardExhaustRegion;
                return ShortSourceFailureAction.RetryRefundRegion;
            }

            if (httpCode == 0 || httpCode == 412 || httpCode == 429 || httpCode >= 500)
                return ShortSourceFailureAction.RetryKeepHead;

            if (!hasFallbackSource &&
                (httpCode == 403 || apiCode == -352 || apiCode == -412 || apiCode == -799))
                return ShortSourceFailureAction.RetryKeepHead;

            return ShortSourceFailureAction.ConsumeAndContinue;
        }

        /// <summary>
        /// Maps legacy Bilibili partition rids used by the UI picker to Bilibili's new feed channel IDs
        /// supported by /x/web-interface/region/feed/rcmd. Returns 0 if unmapped.
        /// </summary>
        public static int MapBilibiliRegionFeedId(int legacyRid) => legacyRid switch
        {
            129 => 1004, // 舞蹈
            3 => 1003,   // 音乐
            1 => 1005,   // 动画
            119 => 1007, // 鬼畜
            4 => 1008,   // 游戏
            36 => 1010,  // 知识
            188 => 1012, // 科技
            160 => 1015, // 生活
            155 => 1014, // 时尚
            211 => 1020, // 美食
            217 => 1024, // 动物圈
            181 => 1001, // 影视
            >= 1000 => legacyRid,
            _ => 0
        };

        /// <summary>
        /// UGUI's TMP_InputField only bypasses Android's broken isInPlaceEditingAllowed check when
        /// SystemInfo.deviceModel == "Oculus Quest", which excludes Quest 3 / Quest 3S / Meta / PICO headsets.
        /// </summary>
        public static bool ShouldForceTouchScreenKeyboard(string deviceModel, bool isAndroidPlayer)
        {
            if (!isAndroidPlayer) return false;
            string model = (deviceModel ?? "").Trim();
            if (model.Length == 0) return false;
            return model.IndexOf("quest", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   model.IndexOf("oculus", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   model.IndexOf("meta", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   model.IndexOf("panther", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   model.IndexOf("eureka", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   model.IndexOf("hollywood", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   model.IndexOf("seacliff", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   model.IndexOf("pico", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Pure state transition rules for an explicitly managed Android/XR TouchScreenKeyboard session.
        /// Protects against TMP_InputField's zero-grace immediate deactivation when Horizon OS or a cold
        /// IME takes extra frames to open, nudges Android's InputMethodManager once when the dialog never
        /// raises the overlay, and performs at most one clean reopen retry.
        /// </summary>
        public static ManagedKeyboardTickAction EvaluateManagedKeyboardTick(
            float elapsedSeconds,
            ManagedKeyboardStatus status,
            bool keyboardActive,
            bool globalVisible,
            bool sawOverlayVisible,
            bool sawFocusLoss,
            bool sawFocusReturn,
            bool textChanged,
            bool imeNudged,
            int retryCount,
            float startupGraceSeconds = KeyboardStartupGraceSeconds,
            float imeNudgeDelaySeconds = KeyboardImeNudgeDelaySeconds,
            float coldRetryDelaySeconds = KeyboardColdRetryDelaySeconds,
            int maxAutoRetries = KeyboardMaxAutoRetries)
        {
            if (status == ManagedKeyboardStatus.Done)
                return ManagedKeyboardTickAction.CommitAndClose;

            bool overlayConfirmed = sawOverlayVisible || globalVisible || sawFocusLoss || textChanged;

            if (!overlayConfirmed)
            {
                if (status == ManagedKeyboardStatus.Visible && keyboardActive)
                {
                    if (!imeNudged && elapsedSeconds >= imeNudgeDelaySeconds)
                        return ManagedKeyboardTickAction.NudgeIme;
                    if (elapsedSeconds >= coldRetryDelaySeconds && retryCount < maxAutoRetries)
                        return ManagedKeyboardTickAction.RetryReopen;
                    return ManagedKeyboardTickAction.KeepOpen;
                }

                // Startup reported Canceled/LostFocus/inactive before the overlay ever appeared.
                if (elapsedSeconds < startupGraceSeconds)
                {
                    if (elapsedSeconds >= imeNudgeDelaySeconds && retryCount < maxAutoRetries)
                        return ManagedKeyboardTickAction.RetryReopen;
                    return ManagedKeyboardTickAction.KeepOpen;
                }

                if (retryCount < maxAutoRetries)
                    return ManagedKeyboardTickAction.RetryReopen;

                return status == ManagedKeyboardStatus.Canceled
                    ? ManagedKeyboardTickAction.CancelAndClose
                    : ManagedKeyboardTickAction.FinishWithoutSubmit;
            }

            if (status == ManagedKeyboardStatus.Canceled)
                return ManagedKeyboardTickAction.CancelAndClose;

            if (status == ManagedKeyboardStatus.LostFocus)
            {
                if (!sawFocusReturn && elapsedSeconds < startupGraceSeconds && !globalVisible)
                    return ManagedKeyboardTickAction.KeepOpen;
                return ManagedKeyboardTickAction.FinishWithoutSubmit;
            }

            if (!keyboardActive && !globalVisible)
            {
                if (!sawFocusReturn && elapsedSeconds < startupGraceSeconds)
                    return ManagedKeyboardTickAction.KeepOpen;
                return ManagedKeyboardTickAction.FinishWithoutSubmit;
            }

            return ManagedKeyboardTickAction.KeepOpen;
        }

        /// <summary>
        /// Extracts parentAreaId (>0) and areaId (>=0, default 0) from Bilibili live module_info.link
        /// (e.g. https://live.bilibili.com/p/eden/area-tags?parentAreaId=1&amp;areaId=21).
        /// </summary>
        public static bool TryParseLiveAreaLink(string link, out int parentAreaId, out int areaId)
        {
            parentAreaId = 0;
            areaId = 0;
            if (string.IsNullOrWhiteSpace(link)) return false;
            int qIdx = link.IndexOf('?');
            if (qIdx < 0 || qIdx + 1 >= link.Length) return false;
            int hashIdx = link.IndexOf('#', qIdx + 1);
            string query = hashIdx >= 0 ? link.Substring(qIdx + 1, hashIdx - qIdx - 1) : link.Substring(qIdx + 1);
            if (query.Length == 0) return false;

            string[] pairs = query.Split('&');
            for (int i = 0; i < pairs.Length; i++)
            {
                string part = pairs[i];
                if (part.Length == 0) continue;
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                string key = Uri.UnescapeDataString(part.Substring(0, eq)).Trim();
                string val = Uri.UnescapeDataString(part.Substring(eq + 1)).Trim();
                if (string.Equals(key, "parentAreaId", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, "parent_area_id", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(val, System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out int parsed) && parsed > 0)
                        parentAreaId = parsed;
                }
                else if (string.Equals(key, "areaId", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(key, "area_id", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(val, System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out int parsed) && parsed >= 0)
                        areaId = parsed;
                }
            }
            if (parentAreaId <= 0)
            {
                parentAreaId = 0;
                areaId = 0;
                return false;
            }
            return true;
        }

        public static bool TryParseLiveAreaCursor(string cursor, out int areaPage)
        {
            areaPage = 0;
            string s = (cursor ?? "").Trim();
            if (!s.StartsWith("area:", StringComparison.OrdinalIgnoreCase))
                return false;
            return int.TryParse(s.Substring(5), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out areaPage) && areaPage > 0;
        }

        public static bool HasMoreLiveAreaPages(int pageNum, int rawCount, long totalCount, int pageSize, int maxPages)
        {
            if (pageNum <= 0 || pageNum >= maxPages || rawCount <= 0 || pageSize <= 0)
                return false;
            if (totalCount > 0)
                return (long)pageNum * pageSize < totalCount;
            return rawCount >= pageSize;
        }

        public static bool HasMoreLiveFollowingPages(
            int pageNum, int liveAddedCount, int rawRowCount, bool sawOffline, long liveCount, long totalPage, int pageSize, int maxPages)
        {
            if (pageNum <= 0 || pageNum >= maxPages || liveAddedCount <= 0 || rawRowCount <= 0 || sawOffline || pageSize <= 0)
                return false;
            if (pageNum == 1)
                return liveCount > 0 ? liveAddedCount < liveCount : rawRowCount >= 10;
            int followingPage = pageNum - 1;
            if (totalPage > 0 && followingPage >= totalPage)
                return false;
            if (liveCount > 0)
                return (long)followingPage * pageSize < liveCount;
            return totalPage > 0 ? followingPage < totalPage : rawRowCount >= pageSize;
        }

        /// <summary>
        /// Pixel-based bottom-proximity trigger replacing unbounded percentage checks (e.g. p.y &lt; 0.16f)
        /// that expand to multiple pages on long feeds. Ignores deliberate upward scrolling away from bottom.
        /// </summary>
        public static bool ShouldTriggerScrollAppend(
            float contentY, float previousContentY, float contentHeight, float viewportHeight, float thresholdPx)
        {
            if (contentY <= 1f || thresholdPx <= 0f) return false;
            float maxScroll = contentHeight - viewportHeight;
            if (maxScroll <= 1f) return false;
            if ((maxScroll - contentY) >= thresholdPx) return false;
            return contentY > previousContentY ||
                   (contentY == previousContentY && Math.Abs(maxScroll - contentY) <= 0.5f);
        }
    }
}
