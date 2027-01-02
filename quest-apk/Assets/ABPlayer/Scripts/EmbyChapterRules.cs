using System;
using System.Collections.Generic;
using System.Globalization;

namespace ABPlayer
{
    public sealed class EmbyChapterInfo
    {
        public int ImageIndex;
        public long StartPositionMs;
        public long EndPositionMs;
        public string Name = "";
        public string ImageTag = "";
    }

    public sealed class EmbyTrickplayInfo
    {
        public string MediaSourceId = "";
        public int Width;
        public int Height;
        public int TileWidth;
        public int TileHeight;
        public int ThumbnailCount;
        public long IntervalMs;
        public long Bandwidth;

        public bool IsValid
        {
            get
            {
                if (Width <= 0 || Height <= 0 || TileWidth <= 0 || TileHeight <= 0 ||
                    ThumbnailCount <= 0 || IntervalMs <= 0L)
                    return false;
                long perTile = (long)TileWidth * TileHeight;
                if (perTile <= 0L || perTile > int.MaxValue) return false;
                long sheetW = (long)Width * TileWidth;
                long sheetH = (long)Height * TileHeight;
                if (sheetW <= 0L || sheetH <= 0L ||
                    sheetW > EmbyChapterRules.MaxTrickplayDimension ||
                    sheetH > EmbyChapterRules.MaxTrickplayDimension)
                    return false;
                return sheetW * sheetH <= EmbyChapterRules.MaxTrickplayGridPixels;
            }
        }
    }

    public readonly struct EmbyTrickplayLookup
    {
        public readonly int ThumbnailIndex;
        public readonly int TileIndex;
        public readonly int Col;
        public readonly int Row;
        public readonly float UvX;
        public readonly float UvY;
        public readonly float UvWidth;
        public readonly float UvHeight;

        public EmbyTrickplayLookup(
            int thumbnailIndex,
            int tileIndex,
            int col,
            int row,
            float uvX,
            float uvY,
            float uvWidth,
            float uvHeight)
        {
            ThumbnailIndex = thumbnailIndex;
            TileIndex = tileIndex;
            Col = col;
            Row = row;
            UvX = uvX;
            UvY = uvY;
            UvWidth = uvWidth;
            UvHeight = uvHeight;
        }
    }

    public readonly struct BifFrameEntry
    {
        public readonly int Index;
        public readonly long TimestampMs;
        public readonly int Offset;
        public readonly int Length;

        public BifFrameEntry(int index, long timestampMs, int offset, int length)
        {
            Index = index;
            TimestampMs = timestampMs;
            Offset = offset;
            Length = length;
        }
    }

    public sealed class BifIndex
    {
        public readonly int Version;
        public readonly int ImageCount;
        public readonly long TimestampMultiplierMs;
        public readonly long IndexEndOffset;
        public readonly long TotalDataLength;
        readonly BifFrameEntry[] frames;

        public IReadOnlyList<BifFrameEntry> Frames => frames;

        internal BifIndex(
            int version,
            int imageCount,
            long timestampMultiplierMs,
            long indexEndOffset,
            long totalDataLength,
            BifFrameEntry[] frames)
        {
            Version = version;
            ImageCount = imageCount;
            TimestampMultiplierMs = timestampMultiplierMs;
            IndexEndOffset = indexEndOffset;
            TotalDataLength = totalDataLength;
            this.frames = frames ?? Array.Empty<BifFrameEntry>();
        }

        /// <summary>
        /// Looks up the BIF frame for positionMs (floor timestamp match, clamped to [0, ImageCount - 1]).
        /// </summary>
        public bool TryGetFrameAt(long positionMs, out BifFrameEntry frame)
        {
            frame = default;
            if (frames == null || frames.Length == 0) return false;
            long clamped = positionMs < 0L ? 0L : positionMs;
            if (clamped <= frames[0].TimestampMs)
            {
                frame = frames[0];
                return true;
            }
            int lo = 0;
            int hi = frames.Length - 1;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo + 1) >> 1);
                if (frames[mid].TimestampMs <= clamped) lo = mid;
                else hi = mid - 1;
            }
            frame = frames[lo];
            return true;
        }
    }

    /// <summary>
    /// Bounded LRU cache with optional byte-weight limit and deterministic eviction callback.
    /// </summary>
    public sealed class BoundedLruCache<TKey, TValue>
    {
        sealed class Entry
        {
            public readonly TKey Key;
            public TValue Value;
            public long WeightBytes;

            public Entry(TKey key, TValue value, long weightBytes)
            {
                Key = key;
                Value = value;
                WeightBytes = weightBytes;
            }
        }

        readonly int maxEntries;
        readonly long maxTotalBytes;
        readonly Action<TKey, TValue> onEvict;
        readonly Dictionary<TKey, LinkedListNode<Entry>> map;
        readonly LinkedList<Entry> order = new LinkedList<Entry>();

        public int Count => map.Count;
        public long TotalBytes { get; private set; }
        public int Capacity => maxEntries;

        public BoundedLruCache(
            int maxEntries,
            long maxTotalBytes = long.MaxValue,
            IEqualityComparer<TKey> comparer = null,
            Action<TKey, TValue> onEvict = null)
        {
            this.maxEntries = Math.Max(1, maxEntries);
            this.maxTotalBytes = maxTotalBytes <= 0L ? long.MaxValue : maxTotalBytes;
            this.onEvict = onEvict;
            map = new Dictionary<TKey, LinkedListNode<Entry>>(comparer ?? EqualityComparer<TKey>.Default);
        }

        public bool TryGet(TKey key, out TValue value)
        {
            if (map.TryGetValue(key, out var node))
            {
                order.Remove(node);
                order.AddFirst(node);
                value = node.Value.Value;
                return true;
            }
            value = default;
            return false;
        }

        public bool TryPeek(TKey key, out TValue value)
        {
            if (map.TryGetValue(key, out var node))
            {
                value = node.Value.Value;
                return true;
            }
            value = default;
            return false;
        }

        public bool ContainsKey(TKey key) => map.ContainsKey(key);

        /// <summary>
        /// Inserts or updates a cache entry. Returns false without modifying the cache if a single
        /// entry's weightBytes exceeds maxTotalBytes, leaving caller responsible for disposing value.
        /// </summary>
        public bool Set(TKey key, TValue value, long weightBytes = 0L)
        {
            long safeWeight = weightBytes < 0L ? 0L : weightBytes;
            if (safeWeight > maxTotalBytes)
                return false;

            if (map.TryGetValue(key, out var existing))
            {
                TValue oldValue = existing.Value.Value;
                bool changed = !EqualityComparer<TValue>.Default.Equals(oldValue, value);
                TotalBytes -= existing.Value.WeightBytes;
                existing.Value.Value = value;
                existing.Value.WeightBytes = safeWeight;
                TotalBytes += safeWeight;
                order.Remove(existing);
                order.AddFirst(existing);
                if (changed) onEvict?.Invoke(key, oldValue);
            }
            else
            {
                var node = new LinkedListNode<Entry>(new Entry(key, value, safeWeight));
                order.AddFirst(node);
                map[key] = node;
                TotalBytes += safeWeight;
            }
            Trim();
            return true;
        }

        public bool Remove(TKey key)
        {
            if (!map.TryGetValue(key, out var node)) return false;
            RemoveNode(node);
            return true;
        }

        public void Clear()
        {
            while (order.Last != null)
            {
                RemoveNode(order.Last);
            }
        }

        void Trim()
        {
            while (map.Count > maxEntries || TotalBytes > maxTotalBytes)
            {
                var tail = order.Last;
                if (tail == null) break;
                RemoveNode(tail);
            }
        }

        void RemoveNode(LinkedListNode<Entry> node)
        {
            order.Remove(node);
            map.Remove(node.Value.Key);
            TotalBytes = Math.Max(0L, TotalBytes - node.Value.WeightBytes);
            onEvict?.Invoke(node.Value.Key, node.Value.Value);
        }
    }

    /// <summary>
    /// Pure, Unity-free (.NET Standard 2.1) parsers and lookup rules for Emby/Jellyfin Chapters,
    /// Roku binary .bif index tables, and Jellyfin Trickplay tile sheets.
    /// </summary>
    public static class EmbyChapterRules
    {
        public const int BifHeaderSize = 64;
        public const int BifEntrySize = 8;
        public const int MaxBifImageCount = 200_000;
        public const int MaxBifFrameBytes = 2 * 1024 * 1024;
        public const int MaxTrickplayDimension = 8192;
        public const long MaxTrickplayGridPixels = 16_777_216L;
        public const int MaxDecodedTextureDimension = 4096;
        public const long MaxDecodedTexturePixels = 16_777_216L;
        public const uint BifSentinelTimestamp = 0xFFFFFFFFu;

        static readonly byte[] BifMagic = { 0x89, 0x42, 0x49, 0x46, 0x0D, 0x0A, 0x1A, 0x0A };

        /// <summary>
        /// Parses either a CanonicalKey ("emby|emby:serverId:itemId") or a raw Emby URI ("emby:serverId:itemId").
        /// </summary>
        public static bool TryParseEmbyMediaKey(string mediaKey, out string serverId, out string itemId)
        {
            serverId = "";
            itemId = "";
            if (string.IsNullOrWhiteSpace(mediaKey)) return false;
            string trimmed = mediaKey.Trim();
            if (trimmed.StartsWith(RemoteMediaRules.EmbySourceId + "|", StringComparison.Ordinal))
                trimmed = trimmed.Substring(RemoteMediaRules.EmbySourceId.Length + 1);
            return RemoteMediaRules.TryParseEmbyItemUri(trimmed, out serverId, out itemId);
        }

        /// <summary>
        /// Parses Emby/Jellyfin Chapters from either an item JSON object (with "Chapters" array)
        /// or a standalone JSON array of chapter objects, preserving original ImageIndex and sorting by time.
        /// </summary>
        public static List<EmbyChapterInfo> ParseChaptersJson(string json, long fallbackDurationMs = 0L)
        {
            var result = new List<EmbyChapterInfo>();
            if (string.IsNullOrWhiteSpace(json)) return result;
            if (!SimpleJsonReader.TryParse(json, out object parsed) || parsed == null) return result;

            List<object> rawList = null;
            long durationMs = fallbackDurationMs > 0L ? fallbackDurationMs : 0L;
            if (parsed is Dictionary<string, object> rootObj)
            {
                rawList = SimpleJsonReader.GetArray(rootObj, "Chapters");
                long runTicks = SimpleJsonReader.GetLong(rootObj, "RunTimeTicks", 0L);
                if (runTicks > 0L) durationMs = EmbyRules.TicksToMs(runTicks);
            }
            else if (parsed is List<object> arr)
            {
                rawList = arr;
            }
            if (rawList == null || rawList.Count == 0) return result;

            for (int i = 0; i < rawList.Count; i++)
            {
                if (!(rawList[i] is Dictionary<string, object> row)) continue;
                long startTicks = SimpleJsonReader.GetLong(row, "StartPositionTicks", -1L);
                if (startTicks < 0L) continue;
                long startMs = EmbyRules.TicksToMs(startTicks);
                string name = (SimpleJsonReader.GetString(row, "Name") ?? "").Trim();
                string imageTag = (SimpleJsonReader.GetString(row, "ImageTag") ?? "").Trim();
                result.Add(new EmbyChapterInfo
                {
                    ImageIndex = i,
                    StartPositionMs = startMs,
                    Name = name,
                    ImageTag = imageTag
                });
            }

            result.Sort((a, b) =>
            {
                int cmp = a.StartPositionMs.CompareTo(b.StartPositionMs);
                return cmp != 0 ? cmp : a.ImageIndex.CompareTo(b.ImageIndex);
            });

            for (int i = 0; i < result.Count; i++)
            {
                if (string.IsNullOrEmpty(result[i].Name))
                    result[i].Name = "章节 " + (i + 1).ToString(CultureInfo.InvariantCulture);
                if (i + 1 < result.Count)
                    result[i].EndPositionMs = result[i + 1].StartPositionMs;
                else if (durationMs > result[i].StartPositionMs)
                    result[i].EndPositionMs = durationMs;
                else
                    result[i].EndPositionMs = result[i].StartPositionMs;
            }
            return result;
        }

        public static bool TryFindChapterAt(IReadOnlyList<EmbyChapterInfo> chapters, long positionMs, out EmbyChapterInfo chapter)
        {
            chapter = null;
            if (chapters == null || chapters.Count == 0) return false;
            long clamped = positionMs < 0L ? 0L : positionMs;
            if (clamped < chapters[0].StartPositionMs) return false;

            int lo = 0;
            int hi = chapters.Count - 1;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo + 1) >> 1);
                if (chapters[mid].StartPositionMs <= clamped) lo = mid;
                else hi = mid - 1;
            }
            chapter = chapters[lo];
            return chapter != null;
        }

        /// <summary>
        /// Parses Jellyfin Trickplay JSON metadata from an item response ("Trickplay": { mediaSourceId: { width: { ... } } }),
        /// a width-keyed map ({ "320": { ... } }), or a single TrickplayInfo object.
        /// Selects preferredMediaSourceId when present and the best resolution width closest to targetWidth.
        /// </summary>
        public static bool TryParseTrickplayJson(
            string json,
            string preferredMediaSourceId,
            int targetWidth,
            out EmbyTrickplayInfo info)
        {
            info = null;
            if (string.IsNullOrWhiteSpace(json)) return false;
            if (!SimpleJsonReader.TryParse(json, out object parsed) || !(parsed is Dictionary<string, object> root))
                return false;

            int desiredWidth = targetWidth > 0 ? targetWidth : 320;
            Dictionary<string, object> trickplayRoot = SimpleJsonReader.GetObject(root, "Trickplay") ?? root;

            if (TryParseSingleTrickplayObject(trickplayRoot, preferredMediaSourceId ?? "", out var direct))
            {
                info = direct;
                return true;
            }

            // Check if trickplayRoot is already a width map ({ "320": { Width, Height, ... } }).
            if (TryPickBestFromWidthMap(trickplayRoot, preferredMediaSourceId ?? "", desiredWidth, out var fromWidths))
            {
                info = fromWidths;
                return true;
            }

            // Standard Jellyfin item payload: { "<mediaSourceId>": { "<width>": { ... } } }.
            if (!string.IsNullOrWhiteSpace(preferredMediaSourceId))
            {
                var preferredMap = SimpleJsonReader.GetObject(trickplayRoot, preferredMediaSourceId.Trim());
                if (preferredMap != null &&
                    TryPickBestFromWidthMap(preferredMap, preferredMediaSourceId.Trim(), desiredWidth, out var exact))
                {
                    info = exact;
                    return true;
                }
                // Strict match when a specific mediaSourceId was requested: never silently return another edition's sheet.
                return false;
            }

            foreach (var kv in trickplayRoot)
            {
                if (kv.Value is Dictionary<string, object> widthMap &&
                    TryPickBestFromWidthMap(widthMap, kv.Key ?? "", desiredWidth, out var picked))
                {
                    info = picked;
                    return true;
                }
            }
            return false;
        }

        static bool TryPickBestFromWidthMap(
            Dictionary<string, object> widthMap,
            string mediaSourceId,
            int desiredWidth,
            out EmbyTrickplayInfo best)
        {
            best = null;
            if (widthMap == null || widthMap.Count == 0) return false;
            EmbyTrickplayInfo bestAtOrAbove = null;
            EmbyTrickplayInfo bestBelow = null;

            foreach (var kv in widthMap)
            {
                if (!(kv.Value is Dictionary<string, object> obj)) continue;
                if (!TryParseSingleTrickplayObject(obj, mediaSourceId, out var cand)) continue;
                if (cand.Width >= desiredWidth)
                {
                    if (bestAtOrAbove == null || cand.Width < bestAtOrAbove.Width)
                        bestAtOrAbove = cand;
                }
                else
                {
                    if (bestBelow == null || cand.Width > bestBelow.Width)
                        bestBelow = cand;
                }
            }

            best = bestAtOrAbove ?? bestBelow;
            return best != null;
        }

        static bool TryParseSingleTrickplayObject(Dictionary<string, object> obj, string mediaSourceId, out EmbyTrickplayInfo info)
        {
            info = null;
            if (obj == null) return false;
            int width = SimpleJsonReader.GetInt(obj, "Width", 0);
            int height = SimpleJsonReader.GetInt(obj, "Height", 0);
            int tileW = SimpleJsonReader.GetInt(obj, "TileWidth", 0);
            int tileH = SimpleJsonReader.GetInt(obj, "TileHeight", 0);
            int thumbCount = SimpleJsonReader.GetInt(obj, "ThumbnailCount", 0);
            long intervalMs = SimpleJsonReader.GetLong(obj, "Interval", 0L);
            long bandwidth = SimpleJsonReader.GetLong(obj, "Bandwidth", 0L);

            if (width <= 0 || height <= 0 || tileW <= 0 || tileH <= 0 || thumbCount <= 0 || intervalMs <= 0L)
                return false;

            var candidate = new EmbyTrickplayInfo
            {
                MediaSourceId = mediaSourceId ?? "",
                Width = width,
                Height = height,
                TileWidth = tileW,
                TileHeight = tileH,
                ThumbnailCount = thumbCount,
                IntervalMs = intervalMs,
                Bandwidth = bandwidth
            };
            if (!candidate.IsValid) return false;
            info = candidate;
            return true;
        }

        /// <summary>
        /// Computes the Trickplay tile sheet index and Unity bottom-left-origin UV rect for positionMs.
        /// Row 0 in the JPEG tile sheet is the top row, so uvY = 1 - (row + 1) / TileHeight.
        /// </summary>
        public static bool TryResolveTrickplayTile(EmbyTrickplayInfo info, long positionMs, out EmbyTrickplayLookup lookup)
        {
            lookup = default;
            if (info == null || !info.IsValid) return false;

            long clampedMs = positionMs < 0L ? 0L : positionMs;
            long rawIdx = clampedMs / info.IntervalMs;
            int thumbIndex = rawIdx >= info.ThumbnailCount ? info.ThumbnailCount - 1 : (int)rawIdx;
            long perTile = (long)info.TileWidth * info.TileHeight;
            if (perTile <= 0L) return false;

            long tileIndexLong = thumbIndex / perTile;
            if (tileIndexLong > int.MaxValue) return false;
            int tileIndex = (int)tileIndexLong;
            int inTile = (int)(thumbIndex % perTile);
            int col = inTile % info.TileWidth;
            int row = inTile / info.TileWidth;

            float uvW = 1f / info.TileWidth;
            float uvH = 1f / info.TileHeight;
            float uvX = col * uvW;
            float uvY = 1f - ((row + 1) * uvH);

            lookup = new EmbyTrickplayLookup(thumbIndex, tileIndex, col, row, uvX, uvY, uvW, uvH);
            return true;
        }

        /// <summary>
        /// Parses a Roku .bif binary index header and frame offset table with strict bounds checking.
        /// </summary>
        public static bool TryParseBif(byte[] data, out BifIndex index, bool requireFullFileBounds = true)
        {
            index = null;
            if (data == null || data.Length < BifHeaderSize + (2 * BifEntrySize))
                return false;

            for (int i = 0; i < BifMagic.Length; i++)
            {
                if (data[i] != BifMagic[i]) return false;
            }

            uint version = ReadUInt32LE(data, 8);
            if (version != 0u) return false;

            uint rawImageCount = ReadUInt32LE(data, 12);
            if (rawImageCount == 0u || rawImageCount > (uint)MaxBifImageCount)
                return false;

            int imageCount = (int)rawImageCount;
            uint rawMultiplier = ReadUInt32LE(data, 16);
            long multiplierMs = rawMultiplier == 0u ? 1000L : (long)rawMultiplier;

            long tableBytes = ((long)imageCount + 1L) * BifEntrySize;
            long indexEndOffset = BifHeaderSize + tableBytes;
            if (indexEndOffset > data.Length)
                return false;

            // Validate end-of-table sentinel entry.
            int sentinelPos = BifHeaderSize + (imageCount * BifEntrySize);
            uint sentinelTs = ReadUInt32LE(data, sentinelPos);
            uint sentinelEndOffset = ReadUInt32LE(data, sentinelPos + 4);
            if (sentinelTs != BifSentinelTimestamp)
                return false;
            if ((long)sentinelEndOffset < indexEndOffset)
                return false;
            if (requireFullFileBounds && (long)sentinelEndOffset > data.Length)
                return false;

            var frames = new BifFrameEntry[imageCount];
            long prevTimestampMs = -1L;
            long prevOffset = indexEndOffset;

            for (int i = 0; i < imageCount; i++)
            {
                int pos = BifHeaderSize + (i * BifEntrySize);
                uint rawTs = ReadUInt32LE(data, pos);
                uint rawOff = ReadUInt32LE(data, pos + 4);
                uint nextOff = ReadUInt32LE(data, pos + BifEntrySize + 4);

                if (rawTs == BifSentinelTimestamp) return false;

                long tsMs = (long)rawTs * multiplierMs;
                if (tsMs < prevTimestampMs) return false;

                long startOff = rawOff;
                long endOff = nextOff;
                if (startOff < prevOffset || endOff <= startOff) return false;
                if (requireFullFileBounds && endOff > data.Length) return false;

                long length = endOff - startOff;
                if (startOff > int.MaxValue || length <= 0L || length > MaxBifFrameBytes) return false;

                frames[i] = new BifFrameEntry(i, tsMs, (int)startOff, (int)length);
                prevTimestampMs = tsMs;
                prevOffset = endOff;
            }

            index = new BifIndex(
                version: (int)version,
                imageCount: imageCount,
                timestampMultiplierMs: multiplierMs,
                indexEndOffset: indexEndOffset,
                totalDataLength: sentinelEndOffset,
                frames: frames);
            return true;
        }

        /// <summary>
        /// Zero-dependency pre-decode image header dimension probe supporting JPEG (SOF0..SOF15),
        /// PNG (IHDR), and WebP (VP8 / VP8L / VP8X). Allows rejecting decompression bombs BEFORE
        /// allocating a Unity Texture2D or invoking ImageConversion.LoadImage.
        /// </summary>
        public static bool TryReadImageDimensions(byte[] data, int offset, int length, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (data == null || offset < 0 || length < 12 || offset > data.Length - length)
                return false;

            if (TryReadPngDimensions(data, offset, length, out width, out height))
                return true;
            if (TryReadJpegDimensions(data, offset, length, out width, out height))
                return true;
            if (TryReadWebpDimensions(data, offset, length, out width, out height))
                return true;

            width = 0;
            height = 0;
            return false;
        }

        /// <summary>
        /// Validates an encoded image buffer against pre-decode dimension, pixel-count, and RGBA32
        /// memory caps before allocating GPU textures.
        /// </summary>
        public static bool ValidateImageBytesForDecode(
            byte[] data,
            int offset,
            int length,
            int maxDimension,
            long maxPixels,
            long maxEstimatedBytes,
            out int width,
            out int height)
        {
            width = 0;
            height = 0;
            if (!TryReadImageDimensions(data, offset, length, out width, out height))
                return false;
            if (width <= 0 || height <= 0) return false;
            if (maxDimension > 0 && (width > maxDimension || height > maxDimension)) return false;
            long pixels = (long)width * height;
            if (pixels <= 0L) return false;
            if (maxPixels > 0L && pixels > maxPixels) return false;
            if (maxEstimatedBytes > 0L && pixels * 4L > maxEstimatedBytes) return false;
            return true;
        }

        static bool TryReadPngDimensions(byte[] data, int offset, int length, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (length < 24) return false;
            if (data[offset] != 0x89 || data[offset + 1] != 0x50 || data[offset + 2] != 0x4E || data[offset + 3] != 0x47 ||
                data[offset + 4] != 0x0D || data[offset + 5] != 0x0A || data[offset + 6] != 0x1A || data[offset + 7] != 0x0A)
                return false;
            if (data[offset + 12] != 0x49 || data[offset + 13] != 0x48 || data[offset + 14] != 0x44 || data[offset + 15] != 0x52)
                return false;
            uint w = ReadUInt32BE(data, offset + 16);
            uint h = ReadUInt32BE(data, offset + 20);
            if (w == 0u || h == 0u || w > int.MaxValue || h > int.MaxValue) return false;
            width = (int)w;
            height = (int)h;
            return true;
        }

        static bool TryReadJpegDimensions(byte[] data, int offset, int length, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (length < 4 || data[offset] != 0xFF || data[offset + 1] != 0xD8)
                return false;

            int pos = offset + 2;
            int end = offset + length;
            int segments = 0;

            while (pos < end && segments < 512)
            {
                segments++;
                if (data[pos] != 0xFF) return false;
                while (pos < end && data[pos] == 0xFF) pos++;
                if (pos >= end) return false;

                byte marker = data[pos++];
                if (marker == 0x00) return false;
                if (marker == 0xD9 || marker == 0xDA) return false; // EOI or SOS before SOF
                if (marker == 0xD8 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
                    continue;

                if (pos + 2 > end) return false;
                int segLen = (data[pos] << 8) | data[pos + 1];
                if (segLen < 2 || pos + segLen > end) return false;

                if (IsJpegSofMarker(marker))
                {
                    if (segLen < 7 || pos + 7 > end) return false;
                    int h = (data[pos + 3] << 8) | data[pos + 4];
                    int w = (data[pos + 5] << 8) | data[pos + 6];
                    if (w <= 0 || h <= 0) return false;
                    width = w;
                    height = h;
                    return true;
                }

                pos += segLen;
            }
            return false;
        }

        static bool IsJpegSofMarker(byte marker)
        {
            return (marker >= 0xC0 && marker <= 0xC3)
                || (marker >= 0xC5 && marker <= 0xC7)
                || (marker >= 0xC9 && marker <= 0xCB)
                || (marker >= 0xCD && marker <= 0xCF);
        }

        static bool TryReadWebpDimensions(byte[] data, int offset, int length, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (length < 25) return false;
            if (data[offset] != 0x52 || data[offset + 1] != 0x49 || data[offset + 2] != 0x46 || data[offset + 3] != 0x46)
                return false; // "RIFF"
            if (data[offset + 8] != 0x57 || data[offset + 9] != 0x45 || data[offset + 10] != 0x42 || data[offset + 11] != 0x50)
                return false; // "WEBP"

            byte c0 = data[offset + 12];
            byte c1 = data[offset + 13];
            byte c2 = data[offset + 14];
            byte c3 = data[offset + 15];

            // "VP8X" (extended WebP): canvas width-1 at 24..26, height-1 at 27..29 (24-bit LE).
            if (c0 == 0x56 && c1 == 0x50 && c2 == 0x38 && c3 == 0x58)
            {
                if (length < 30) return false;
                int w = 1 + (data[offset + 24] | (data[offset + 25] << 8) | (data[offset + 26] << 16));
                int h = 1 + (data[offset + 27] | (data[offset + 28] << 8) | (data[offset + 29] << 16));
                if (w <= 0 || h <= 0) return false;
                width = w;
                height = h;
                return true;
            }

            // "VP8 " (lossy WebP): keyframe tag at 20, start code 9D 01 2A at 23..25, 14-bit w/h LE at 26..29.
            if (c0 == 0x56 && c1 == 0x50 && c2 == 0x38 && c3 == 0x20)
            {
                if (length < 30) return false;
                if ((data[offset + 20] & 0x01) != 0) return false;
                if (data[offset + 23] != 0x9D || data[offset + 24] != 0x01 || data[offset + 25] != 0x2A)
                    return false;
                int w = (data[offset + 26] | (data[offset + 27] << 8)) & 0x3FFF;
                int h = (data[offset + 28] | (data[offset + 29] << 8)) & 0x3FFF;
                if (w <= 0 || h <= 0) return false;
                width = w;
                height = h;
                return true;
            }

            // "VP8L" (lossless WebP): signature 0x2F at 20, 14-bit w-1 / h-1 packed in uint32 LE at 21..24.
            if (c0 == 0x56 && c1 == 0x50 && c2 == 0x38 && c3 == 0x4C)
            {
                if (data[offset + 20] != 0x2F) return false;
                uint bits = ReadUInt32LE(data, offset + 21);
                int w = (int)(bits & 0x3FFFu) + 1;
                int h = (int)((bits >> 14) & 0x3FFFu) + 1;
                if (w <= 0 || h <= 0) return false;
                width = w;
                height = h;
                return true;
            }

            return false;
        }

        static uint ReadUInt32LE(byte[] data, int offset)
        {
            return (uint)data[offset]
                | ((uint)data[offset + 1] << 8)
                | ((uint)data[offset + 2] << 16)
                | ((uint)data[offset + 3] << 24);
        }

        static uint ReadUInt32BE(byte[] data, int offset)
        {
            return ((uint)data[offset] << 24)
                | ((uint)data[offset + 1] << 16)
                | ((uint)data[offset + 2] << 8)
                | (uint)data[offset + 3];
        }
    }
}
