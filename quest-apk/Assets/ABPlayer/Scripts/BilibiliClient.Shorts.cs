using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Random = UnityEngine.Random;

namespace ABPlayer
{
    // One deck per filter revision. Both the grid and the player consume the same pages.
    internal sealed class ShortVideoDeck
    {
        internal const int PageSize = 18;
        internal const int MaxRegionFeedPagesPerBucket = 40;
        internal const int MaxConsecutiveEmptyRegionPages = 2;
        internal const int MaxRegionFeedRequestsPerBrowse = 4;
        internal enum Feed { Ranking, Latest, Popular, RegionFeed }

        internal sealed class Bucket
        {
            internal readonly int Tag;
            internal readonly int[] RegionFeedIds;
            readonly bool[] regionChannelExhausted;
            readonly int[] regionChannelEmptyStreak;
            int nextRegionChannelIdx;
            internal int RegionFeedPagesFetched;
            internal readonly Queue<(Feed feed, int id)> Requests = new();
            internal readonly List<CatalogMedia> Stock = new();
            internal bool CanRefillRegionFeed
            {
                get
                {
                    if (RegionFeedIds == null || RegionFeedIds.Length == 0 || RegionFeedPagesFetched >= MaxRegionFeedPagesPerBucket)
                        return false;
                    for (int i = 0; i < regionChannelExhausted.Length; i++)
                        if (!regionChannelExhausted[i]) return true;
                    return false;
                }
            }
            internal bool Available => Requests.Count != 0 || Stock.Count != 0 || CanRefillRegionFeed;

            internal Bucket(int tag, int[] regionFeedIds, params (Feed feed, int id)[] requests)
            {
                Tag = tag;
                RegionFeedIds = regionFeedIds;
                if (regionFeedIds != null && regionFeedIds.Length > 0)
                {
                    regionChannelExhausted = new bool[regionFeedIds.Length];
                    regionChannelEmptyStreak = new int[regionFeedIds.Length];
                }
                foreach (var request in requests) Requests.Enqueue(request);
            }

            internal bool TryEnqueueRegionFeed()
            {
                if (Requests.Count > 0 || !CanRefillRegionFeed) return false;
                for (int step = 0; step < RegionFeedIds.Length; step++)
                {
                    int idx = (nextRegionChannelIdx + step) % RegionFeedIds.Length;
                    if (regionChannelExhausted[idx]) continue;
                    nextRegionChannelIdx = (idx + 1) % RegionFeedIds.Length;
                    RegionFeedPagesFetched++;
                    Requests.Enqueue((Feed.RegionFeed, RegionFeedIds[idx]));
                    return true;
                }
                return false;
            }

            internal void RefundTransientRegionFeed()
            {
                if (RegionFeedPagesFetched > 0) RegionFeedPagesFetched--;
            }

            internal void ReportRegionFeedResult(int feedRid, bool hardExhausted, bool hasRows)
            {
                if (RegionFeedIds == null) return;
                for (int i = 0; i < RegionFeedIds.Length; i++)
                {
                    if (RegionFeedIds[i] != feedRid) continue;
                    if (hardExhausted)
                    {
                        regionChannelExhausted[i] = true;
                    }
                    else if (hasRows)
                    {
                        regionChannelEmptyStreak[i] = 0;
                    }
                    else if (++regionChannelEmptyStreak[i] >= MaxConsecutiveEmptyRegionPages)
                    {
                        regionChannelExhausted[i] = true;
                    }
                    return;
                }
            }
        }

        // ranking/v2 uses the new channel IDs. newlist still uses the legacy IDs and
        // returns the same rows for different page numbers, so sample it only once.
        // Once finite ranking/newlist rows run low, refill on demand via region/feed/rcmd.
        static Bucket ForTag(int tag)
        {
            int rank = tag switch
            {
                129 => 1004, 3 => 1003, 119 => 1007, 4 => 1008, 1 => 1005,
                217 => 1024, 36 => 1010, 160 => 1020,
                _ => throw new ArgumentOutOfRangeException(nameof(tag))
            };
            int[] regionFeedIds = tag switch
            {
                36 => new[] { 1010, 1012 },
                160 => new[] { 1020, 1015 },
                _ => new[] { rank }
            };
            var first = (Feed.Ranking, rank);
            if (tag == 217) return new Bucket(tag, regionFeedIds, first); // No animal feed on newlist.
            var next = tag == 36 ? (Feed.Ranking, 1012) : (Feed.Latest, tag);
            if ((tag is 36 or 160) && Random.Range(0, 2) == 1) (first, next) = (next, first);
            return new Bucket(tag, regionFeedIds, first, next);
        }

        readonly Queue<Bucket> tags = new();
        readonly Bucket popular;
        readonly HashSet<string> known = new(StringComparer.Ordinal);
        readonly List<CatalogMedia> deferred = new();
        internal bool More => tags.Any(t => t.Available) || popular?.Available == true;

        internal ShortVideoDeck(HashSet<string> selected)
        {
            var chosen = CatalogHomeView.ShortTags.Where(t => selected == null || selected.Contains(t.id)).ToList();
            if (chosen.Count == 0) chosen.AddRange(CatalogHomeView.ShortTags);
            Shuffle(chosen);
            foreach (var t in chosen) tags.Enqueue(ForTag(int.Parse(t.id, CultureInfo.InvariantCulture)));
            if (selected == null || selected.Count == 0)
            {
                popular = new Bucket(0, null);
                var pages = Enumerable.Range(1, 10).ToList();
                Shuffle(pages);
                foreach (int page in pages) popular.Requests.Enqueue((Feed.Popular, page));
            }
        }

        static void Shuffle<T>(List<T> items)
        {
            for (int i = items.Count - 1; i > 0; i--)
            {
                int j = Random.Range(0, i + 1);
                (items[i], items[j]) = (items[j], items[i]);
            }
        }

        internal List<Bucket> NextBatch()
        {
            var batch = new List<Bucket>();
            int remaining = tags.Count;
            while (remaining-- > 0 && (popular == null || batch.Count < 2))
            {
                var bucket = tags.Dequeue();
                if (!bucket.Available) continue;
                batch.Add(bucket);
                tags.Enqueue(bucket);
            }
            if (popular?.Available == true) batch.Add(popular);
            return batch;
        }

        internal void Add(Bucket bucket, CatalogMedia item, ShortWatchHistory history)
        {
            if (!known.Add(item.ShortBvid)) return;
            item.ShortTag = bucket.Tag;
            if (history.Seen(item)) deferred.Add(item);
            else bucket.Stock.Add(item);
        }

        internal void Deal(List<Bucket> batch, List<CatalogMedia> output)
        {
            // Draw once per nonempty tag per round. Never truncate the first channel before mixing.
            while (output.Count < PageSize)
            {
                int before = output.Count;
                Shuffle(batch);
                foreach (var bucket in batch)
                {
                    var stock = bucket.Stock;
                    if (stock.Count == 0) continue;
                    int index = Random.Range(0, stock.Count);
                    output.Add(stock[index]);
                    stock[index] = stock[stock.Count - 1];
                    stock.RemoveAt(stock.Count - 1);
                    if (output.Count == PageSize) break;
                }
                if (before == output.Count) break;
            }
        }

        internal void FillFromOldest(List<CatalogMedia> output, ShortWatchHistory history)
        {
            output.AddRange(deferred.OrderBy(history.AgeIndex).Take(PageSize - output.Count));
        }
    }

    internal sealed class ShortWatchHistory
    {
        const int Capacity = 500;
        readonly string prefsKey;
        readonly List<string> recent;
        readonly Dictionary<string, int> seen = new(StringComparer.Ordinal);
        int sequence;
        readonly Queue<long> uploaders = new();

        internal ShortWatchHistory(long mid, bool persist)
        {
            prefsKey = persist ? "ABPlayer.ShortVideos.Recent." + mid.ToString(CultureInfo.InvariantCulture) : null;
            recent = persist ? PlayerPrefs.GetString(prefsKey, "").Split(new[]{'\n'}, StringSplitOptions.RemoveEmptyEntries).ToList()
                             : new List<string>();
            foreach (string bv in recent) seen[bv] = sequence++;
        }

        internal bool Seen(CatalogMedia item) => AgeIndex(item) >= 0;
        internal int AgeIndex(CatalogMedia item) =>
            item.ShortBvid != null && seen.TryGetValue(item.ShortBvid, out var age) ? age : -1;

        // Called on the first displayed frame, never for an abandoned preview or failed resolution.
        internal bool Remember(CatalogMedia item)
        {
            if (string.IsNullOrEmpty(item.ShortBvid)) return false;
            if (Seen(item)) recent.Remove(item.ShortBvid);
            seen[item.ShortBvid] = sequence++;
            recent.Add(item.ShortBvid);
            if (recent.Count > Capacity) { seen.Remove(recent[0]); recent.RemoveAt(0); }
            uploaders.Enqueue(item.ShortUploader);
            if (uploaders.Count > 15) uploaders.Dequeue();
            if (prefsKey == null) return false;
            PlayerPrefs.SetString(prefsKey, string.Join("\n", recent));
            return true;
        }

        internal CatalogMedia Pick(IReadOnlyList<CatalogMedia> items, CatalogMedia current = null,
            CatalogMedia otherPreview = null, HashSet<string> session = null, Dictionary<int,int> counts = null,
            Predicate<CatalogMedia> eligible = null)
        {
            CatalogMedia pick = null;
            (int repeat, int age, int uploader, int tag) best = default;
            int ties = 0;
            foreach (var item in items)
            {
                if (item == null || item == current || (item == otherPreview && items.Count > 2)) continue;
                if (eligible != null && !eligible(item)) continue;
                int age = AgeIndex(item);
                int repeat = session?.Contains(item.Key) == true ? 2 : age >= 0 ? 1 : 0;
                int used = 0;
                counts?.TryGetValue(item.ShortTag, out used);
                var score = (repeat, age,
                    item.ShortUploader != 0 && uploaders.Contains(item.ShortUploader) ? 1 : 0, used);
                int cmp = pick == null ? -1 : score.CompareTo(best);
                if (cmp > 0) continue;
                if (cmp < 0) { best = score; ties = 0; }
                if (++ties == 1 || Random.Range(0, ties) == 0) pick = item;
            }
            return pick;
        }
    }

    public sealed partial class BilibiliClient
    {
        ShortWatchHistory shortHistory;
        long shortHistoryMid;
        internal ShortWatchHistory ShortHistory
        {
            get
            {
                if (shortHistory == null || shortHistoryMid != Mid)
                {
                    shortHistoryMid = Mid;
                    shortHistory = new ShortWatchHistory(Mid, !UseInMemoryCookiesOnly);
                }
                return shortHistory;
            }
        }

        IEnumerator FetchShortSource((ShortVideoDeck.Feed feed, int id) request, Action<List<JObject>, long, int> done)
        {
            if (request.feed == ShortVideoDeck.Feed.Ranking)
            {
                yield return FetchRanking(request.id, done);
                yield break;
            }
            if (request.feed == ShortVideoDeck.Feed.RegionFeed)
            {
                int displayId = ++regionFeedDisplayId;
                var qParams = new Dictionary<string, string>
                {
                    ["display_id"] = displayId.ToString(CultureInfo.InvariantCulture),
                    ["request_cnt"] = "16",
                    ["from_region"] = request.id.ToString(CultureInfo.InvariantCulture)
                };
                yield return GetWbiJson("/x/web-interface/region/feed/rcmd", "/x/web-interface/region/feed/rcmd", qParams,
                    (json, code) =>
                    {
                        int apiCode = TryReadInt(json?["code"], out int parsed) ? parsed : -1;
                        var rows = apiCode == 0 ? ((json?["data"] as JObject)?["archives"] as JArray)?.OfType<JObject>().ToList() : null;
                        done(rows, code, apiCode);
                    }, timeoutSec: 6);
                yield break;
            }
            bool popular = request.feed == ShortVideoDeck.Feed.Popular;
            string route = popular ? $"popular?pn={request.id}&ps=20" : $"newlist?rid={request.id}&ps=32&pn=1";
            yield return SendJsonGet($"{ApiOrigin}/x/web-interface/{route}", (json, code, _, __) =>
            {
                int apiCode = TryReadInt(json?["code"], out int parsed) ? parsed : -1;
                var rows = (json?["data"] as JObject)?[popular ? "list" : "archives"] as JArray;
                done(rows?.OfType<JObject>().ToList(), code, apiCode);
            }, timeoutSec: 6);
        }

        IEnumerator BrowseShort(CatalogBrowseState state, int pageNum, CatalogPage page)
        {
            int version = state.Version;
            state.Filters.TryGetValue("short_tag", out var selected);
            var deck = state.Shorts ??= new ShortVideoDeck(selected);
            long code = 0;
            int regionFeedBudget = ShortVideoDeck.MaxRegionFeedRequestsPerBrowse;
            // Empty and overlapping sources must not end the stream. Bound total work per browse call.
            for (int attempt = 0; attempt < 3 && deck.More && page.Items.Count == 0; attempt++)
            {
                var batch = deck.NextBatch();
                if (batch.Count == 0) break;
                int quota = ShortVideoDeck.PageSize / batch.Count;
                bool retry = false;
                bool madeRequest = false;
                foreach (var bucket in batch)
                {
                    // A sparse first source should not give this tag's slots to another full tag.
                    // Popular consumes at most one new page per batch; region refills share a per-call budget.
                    int bucketRegionFetches = 0;
                    while (bucket.Stock.Count < quota &&
                           (bucket.Requests.Count > 0 ||
                            (regionFeedBudget > 0 && bucketRegionFetches < 2 && bucket.TryEnqueueRegionFeed())))
                    {
                        var req = bucket.Requests.Peek();
                        if (req.feed == ShortVideoDeck.Feed.RegionFeed && regionFeedBudget <= 0)
                            break;
                        madeRequest = true;
                        List<JObject> rows = null;
                        int apiCode = -1;
                        yield return FetchShortSource(req, (r, c, ac) => { rows = r; code = c; apiCode = ac; });
                        if (state.Version != version) yield break;
                        if (rows == null)
                        {
                            bool hasFallback = bucket.Requests.Count > 1 || bucket.CanRefillRegionFeed;
                            var failureAction = CatalogPaginationRules.ClassifyShortSourceFailure(
                                req.feed == ShortVideoDeck.Feed.RegionFeed, code, apiCode, hasFallback);
                            if (failureAction == ShortSourceFailureAction.RetryKeepHead)
                            {
                                retry = true;
                                break;
                            }
                            if (failureAction == ShortSourceFailureAction.RetryRefundRegion)
                            {
                                // Release the failed head request and refund its counter so multi-channel buckets
                                // rotate to the sibling channel on retry instead of pinning on a blocked channel.
                                bucket.Requests.Dequeue();
                                bucket.RefundTransientRegionFeed();
                                regionFeedBudget--;
                                retry = true;
                                break;
                            }
                            bucket.Requests.Dequeue();
                            if (failureAction == ShortSourceFailureAction.HardExhaustRegion)
                            {
                                regionFeedBudget--;
                                bucketRegionFetches++;
                                bucket.ReportRegionFeedResult(req.id, true, false);
                                break;
                            }
                            if (bucket.Tag == 0) break;
                            continue;
                        }
                        bucket.Requests.Dequeue();
                        if (req.feed == ShortVideoDeck.Feed.RegionFeed)
                        {
                            regionFeedBudget--;
                            bucketRegionFetches++;
                            bool hasRows = rows.Count > 0;
                            bucket.ReportRegionFeedResult(req.id, false, hasRows);
                            if (!hasRows) break;
                        }
                        AddShortRows(deck, bucket, rows);
                        if (bucket.Tag == 0) break;
                    }
                    if (retry) break;
                }
                deck.Deal(batch, page.Items);
                if (retry && page.Items.Count == 0)
                {
                    page.Message = FormatNetworkError(code, "短视频加载失败，点此重试");
                    yield break;
                }
                if (!madeRequest && page.Items.Count == 0) break;
            }
            if (deck.More) page.Next = (pageNum + 1).ToString(CultureInfo.InvariantCulture);
            else if (page.Items.Count + state.Items.Count <= 1)
            {
                deck.FillFromOldest(page.Items, ShortHistory);
                if (page.Items.Count == 0 && state.Items.Count == 0)
                    page.Message = FormatNetworkError(code, "暂无短视频内容，点此重试");
            }
        }

        void AddShortRows(ShortVideoDeck deck, ShortVideoDeck.Bucket bucket, List<JObject> rows)
        {
            foreach (var row in rows)
            {
                string gotoKind = TryReadString(row["goto"]);
                if (gotoKind.Length > 0 && gotoKind != "av") continue;
                double duration = ParseDuration(row["duration"]);
                if (duration < 10 || duration > 240) continue;
                var media = ParseArchiveMedia(row);
                if (media == null) continue;
                media.ShortBvid = ((string)row["bvid"]).Trim();
                media.ShortUploader = media.AuthorMid;
                deck.Add(bucket, media, ShortHistory);
            }
        }
    }
}
