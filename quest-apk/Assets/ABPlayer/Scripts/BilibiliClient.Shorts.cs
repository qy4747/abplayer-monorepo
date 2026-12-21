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
        internal enum Feed { Ranking, Latest, Popular }

        internal sealed class Bucket
        {
            internal readonly int Tag;
            internal readonly Queue<(Feed feed, int id)> Requests = new();
            internal readonly List<CatalogMedia> Stock = new();
            internal bool Available => Requests.Count != 0 || Stock.Count != 0;

            internal Bucket(int tag, params (Feed feed, int id)[] requests)
            {
                Tag = tag;
                foreach (var request in requests) Requests.Enqueue(request);
            }
        }

        // ranking/v2 uses the new channel IDs. newlist still uses the legacy IDs and
        // returns the same rows for different page numbers, so sample it only once.
        // Combined tags share one quota even when they draw from two channels.
        static Bucket ForTag(int tag)
        {
            int rank = tag switch
            {
                129 => 1004, 3 => 1003, 119 => 1007, 4 => 1008, 1 => 1005,
                217 => 1024, 36 => 1010, 160 => 1020,
                _ => throw new ArgumentOutOfRangeException(nameof(tag))
            };
            var first = (Feed.Ranking, rank);
            if (tag == 217) return new Bucket(tag, first); // No animal feed on newlist.
            var next = tag == 36 ? (Feed.Ranking, 1012) : (Feed.Latest, tag);
            if ((tag is 36 or 160) && Random.Range(0, 2) == 1) (first, next) = (next, first);
            return new Bucket(tag, first, next);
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
                popular = new Bucket(0);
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

        IEnumerator FetchShortSource((ShortVideoDeck.Feed feed, int id) request, Action<List<JObject>, long> done)
        {
            if (request.feed == ShortVideoDeck.Feed.Ranking)
            {
                yield return FetchRanking(request.id, done);
                yield break;
            }
            bool popular = request.feed == ShortVideoDeck.Feed.Popular;
            string route = popular ? $"popular?pn={request.id}&ps=20" : $"newlist?rid={request.id}&ps=32&pn=1";
            yield return SendJsonGet($"{ApiOrigin}/x/web-interface/{route}", (json, code, _, __) =>
            {
                var rows = json?["data"]?[popular ? "list" : "archives"] as JArray;
                done(rows?.OfType<JObject>().ToList(), code);
            }, timeoutSec: 6);
        }

        IEnumerator BrowseShort(CatalogBrowseState state, int pageNum, CatalogPage page)
        {
            int version = state.Version;
            state.Filters.TryGetValue("short_tag", out var selected);
            var deck = state.Shorts ??= new ShortVideoDeck(selected);
            long code = 0;
            // Empty and overlapping sources must not end the stream. Bound work for sparse feeds.
            for (int attempt = 0; attempt < 3 && deck.More && page.Items.Count == 0; attempt++)
            {
                var batch = deck.NextBatch();
                int quota = ShortVideoDeck.PageSize / batch.Count;
                bool retry = false;
                foreach (var bucket in batch)
                {
                    // A sparse first source should not give this tag's slots to another full tag.
                    // Popular consumes at most one new page per batch.
                    while (bucket.Stock.Count < quota && bucket.Requests.Count > 0)
                    {
                        List<JObject> rows = null;
                        yield return FetchShortSource(bucket.Requests.Peek(), (r, c) => { rows = r; code = c; });
                        if (state.Version != version) yield break;
                        if (rows == null && (code == 0 || code == 412 || code == 429 || code >= 500))
                        {
                            retry = true;
                            break;
                        }
                        bucket.Requests.Dequeue();
                        if (rows != null)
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
                double duration = ParseDuration(row["duration"]);
                if (duration < 10 || duration > 240) continue;
                var media = ParseArchiveMedia(row);
                if (media == null) continue;
                media.ShortBvid = ((string)row["bvid"]).Trim();
                media.ShortUploader = (long?)row["owner"]?["mid"] ?? 0L;
                deck.Add(bucket, media, ShortHistory);
            }
        }
    }
}
