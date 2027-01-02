using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace ABPlayer
{
    public enum DanmakuMode
    {
        Scroll = 1,
        Bottom = 4,
        Top = 5
    }

    [Serializable]
    public sealed class DanmakuItem
    {
        public long Id;
        public int ProgressMs;
        public int Mode = 1; // 1/2/3 = scroll, 4 = bottom, 5 = top
        public int FontSize = 25;
        public uint Color = 0xFFFFFFu;
        public string MidHash = "";
        public string Content = "";
        public long Ctime;
        public int Weight;
        public int Pool;
        internal DanmakuReaction? CachedMood;

        public bool IsScroll => Mode == 1 || Mode == 2 || Mode == 3;
        public bool IsBottom => Mode == 4;
        public bool IsTop => Mode == 5;

        public Color32 ToColor32(byte alpha = 255)
        {
            byte r = (byte)((Color >> 16) & 0xFFu);
            byte g = (byte)((Color >> 8) & 0xFFu);
            byte b = (byte)(Color & 0xFFu);
            return new Color32(r, g, b, alpha);
        }
    }

    [Serializable]
    public sealed class DanmakuViewMeta
    {
        public long PageSizeMs = 360000L;
        public int SegmentCount;
        public bool Closed;
    }

    /// <summary>
    /// Zero-dependency pure C# Protobuf wire decoder for Bilibili Danmaku
    /// (<c>DmSegMobileReply</c> and <c>DmWebViewReply</c>).
    /// Strictly bounds-checked against malformed or truncated payloads and never throws.
    /// </summary>
    public static class BilibiliDanmakuProtobuf
    {
        const int MaxSegItems = 25000;
        const int MaxStringBytes = 2048;

        public static List<DanmakuItem> DecodeSegReply(byte[] bytes)
        {
            var list = new List<DanmakuItem>();
            if (bytes == null || bytes.Length == 0)
                return list;

            var reader = new WireReader(bytes, 0, bytes.Length);
            while (reader.HasMore)
            {
                if (!reader.TryReadTag(out int fieldNumber, out int wireType))
                    break;

                if (fieldNumber == 1 && wireType == 2)
                {
                    if (!reader.TryReadSlice(out int start, out int end))
                        break;
                    if (list.Count < MaxSegItems)
                    {
                        var item = DecodeDanmakuElem(bytes, start, end);
                        if (item != null)
                            list.Add(item);
                    }
                }
                else
                {
                    if (!reader.TrySkipField(wireType))
                        break;
                }
            }

            if (list.Count > 1)
            {
                list.Sort((a, b) =>
                {
                    int cmp = a.ProgressMs.CompareTo(b.ProgressMs);
                    return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
                });
            }
            return list;
        }

        public static DanmakuViewMeta DecodeViewReply(byte[] bytes)
        {
            var meta = new DanmakuViewMeta();
            if (bytes == null || bytes.Length == 0)
                return meta;

            bool gotOfficialSegConfig = false;
            var reader = new WireReader(bytes, 0, bytes.Length);
            while (reader.HasMore)
            {
                if (!reader.TryReadTag(out int fieldNumber, out int wireType))
                    break;

                if (fieldNumber == 1 && wireType == 0)
                {
                    // Official DmWebViewReply.state (1 = closed)
                    if (!reader.TryReadVarint(out ulong stateVal))
                        break;
                    if (stateVal == 1UL)
                        meta.Closed = true;
                }
                else if (fieldNumber == 3 && wireType == 2)
                {
                    // Compact/legacy view layout places DmSegConfig at field 3; official reply puts text_side here.
                    if (!reader.TryReadSlice(out int start, out int end))
                        break;
                    if (!gotOfficialSegConfig && TryDecodeSegConfig(bytes, start, end, strict: true, out long pageSizeMs, out int total))
                    {
                        if (pageSizeMs > 0) meta.PageSizeMs = pageSizeMs;
                        if (total >= 0) meta.SegmentCount = total;
                    }
                }
                else if (fieldNumber == 4)
                {
                    if (wireType == 0)
                    {
                        // Flag/closed boolean or bitfield
                        if (!reader.TryReadVarint(out ulong flagVal))
                            break;
                        if (flagVal != 0UL)
                            meta.Closed = true;
                    }
                    else if (wireType == 2)
                    {
                        // Official DmWebViewReply.dm_sge (DmSegConfig)
                        if (!reader.TryReadSlice(out int start, out int end))
                            break;
                        if (TryDecodeSegConfig(bytes, start, end, strict: false, out long pageSizeMs, out int total))
                        {
                            gotOfficialSegConfig = true;
                            if (pageSizeMs > 0) meta.PageSizeMs = pageSizeMs;
                            if (total >= 0) meta.SegmentCount = total;
                        }
                    }
                    else if (!reader.TrySkipField(wireType))
                    {
                        break;
                    }
                }
                else
                {
                    if (!reader.TrySkipField(wireType))
                        break;
                }
            }

            if (meta.PageSizeMs <= 0)
                meta.PageSizeMs = 360000L;
            return meta;
        }

        static DanmakuItem DecodeDanmakuElem(byte[] bytes, int start, int end)
        {
            var item = new DanmakuItem();
            var reader = new WireReader(bytes, start, end);
            while (reader.HasMore)
            {
                if (!reader.TryReadTag(out int fieldNumber, out int wireType))
                    break;

                switch (fieldNumber)
                {
                    case 1 when wireType == 0:
                        if (!reader.TryReadVarint(out ulong idVal)) return FinalizeElem(item);
                        item.Id = unchecked((long)idVal);
                        break;
                    case 2 when wireType == 0:
                        if (!reader.TryReadVarint(out ulong progVal)) return FinalizeElem(item);
                        int prog = unchecked((int)progVal);
                        item.ProgressMs = prog < 0 ? 0 : prog;
                        break;
                    case 3 when wireType == 0:
                        if (!reader.TryReadVarint(out ulong modeVal)) return FinalizeElem(item);
                        item.Mode = unchecked((int)modeVal);
                        break;
                    case 4 when wireType == 0:
                        if (!reader.TryReadVarint(out ulong sizeVal)) return FinalizeElem(item);
                        int fs = unchecked((int)sizeVal);
                        item.FontSize = fs > 0 ? fs : 25;
                        break;
                    case 5 when wireType == 0:
                        if (!reader.TryReadVarint(out ulong colorVal)) return FinalizeElem(item);
                        item.Color = (uint)(colorVal & 0xFFFFFFUL);
                        break;
                    case 6 when wireType == 2:
                        if (!reader.TryReadString(out string midHash)) return FinalizeElem(item);
                        item.MidHash = midHash;
                        break;
                    case 7 when wireType == 2:
                        if (!reader.TryReadString(out string content)) return FinalizeElem(item);
                        item.Content = SanitizeContent(content);
                        break;
                    case 8 when wireType == 0:
                        if (!reader.TryReadVarint(out ulong ctimeVal)) return FinalizeElem(item);
                        item.Ctime = unchecked((long)ctimeVal);
                        break;
                    case 9 when wireType == 0:
                        if (!reader.TryReadVarint(out ulong weightVal)) return FinalizeElem(item);
                        item.Weight = unchecked((int)weightVal);
                        break;
                    case 11 when wireType == 0:
                        if (!reader.TryReadVarint(out ulong poolVal)) return FinalizeElem(item);
                        item.Pool = unchecked((int)poolVal);
                        break;
                    default:
                        if (!reader.TrySkipField(wireType))
                            return FinalizeElem(item);
                        break;
                }
            }
            return FinalizeElem(item);
        }

        static DanmakuItem FinalizeElem(DanmakuItem item)
        {
            if (item == null || string.IsNullOrWhiteSpace(item.Content))
                return null;
            // Keep standard scrolling (1/2/3), bottom (4), and top (5) danmaku; ignore script/code modes (7/8/9).
            if (item.Mode < 1 || item.Mode > 5)
                return null;
            if (item.FontSize <= 0)
                item.FontSize = 25;
            return item;
        }

        static bool TryDecodeSegConfig(byte[] bytes, int start, int end, bool strict, out long pageSizeMs, out int total)
        {
            pageSizeMs = 0L;
            total = -1;
            if (end <= start) return false;
            var reader = new WireReader(bytes, start, end);
            bool sawKnown = false;
            while (reader.HasMore)
            {
                if (!reader.TryReadTag(out int fieldNumber, out int wireType))
                    return false;
                if (fieldNumber == 1 && wireType == 0)
                {
                    if (!reader.TryReadVarint(out ulong v)) return false;
                    pageSizeMs = unchecked((long)v);
                    sawKnown = true;
                }
                else if (fieldNumber == 2 && wireType == 0)
                {
                    if (!reader.TryReadVarint(out ulong v)) return false;
                    total = v > int.MaxValue ? int.MaxValue : (int)v;
                    sawKnown = true;
                }
                else if (strict)
                {
                    return false;
                }
                else if (!reader.TrySkipField(wireType))
                {
                    return false;
                }
            }
            if (!sawKnown) return false;
            if (strict && pageSizeMs < 1000L && total <= 0) return false;
            return true;
        }

        const int MaxContentChars = 96;

        internal static string SanitizeContent(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            StringBuilder sb = null;
            int len = raw.Length;
            int kept = 0;
            for (int i = 0; i < len; i++)
            {
                char c = raw[i];
                bool strip = char.IsControl(c) || char.IsSurrogate(c);
                bool replaceWithSpace = c == '\r' || c == '\n' || c == '\t';
                if (strip || replaceWithSpace)
                {
                    if (sb == null)
                    {
                        sb = new StringBuilder(Math.Min(len, MaxContentChars));
                        if (i > 0) sb.Append(raw, 0, Math.Min(i, MaxContentChars));
                    }
                    if (replaceWithSpace && kept < MaxContentChars)
                    {
                        sb.Append(' ');
                        kept++;
                    }
                }
                else
                {
                    if (kept >= MaxContentChars)
                    {
                        if (sb == null)
                        {
                            sb = new StringBuilder(MaxContentChars);
                            sb.Append(raw, 0, Math.Min(i, MaxContentChars));
                        }
                        break;
                    }
                    if (sb != null) sb.Append(c);
                    kept++;
                }
            }
            string cleaned = sb != null ? sb.ToString() : raw;
            if (cleaned.Length > MaxContentChars)
                cleaned = cleaned.Substring(0, MaxContentChars);
            return cleaned.Trim();
        }

        struct WireReader
        {
            readonly byte[] data;
            int pos;
            readonly int end;

            public WireReader(byte[] buffer, int startIndex, int endIndex)
            {
                data = buffer;
                pos = startIndex;
                end = endIndex;
            }

            public bool HasMore => pos < end;

            public bool TryReadVarint(out ulong value)
            {
                value = 0UL;
                int shift = 0;
                while (pos < end && shift < 64)
                {
                    byte b = data[pos++];
                    value |= (ulong)(b & 0x7F) << shift;
                    if ((b & 0x80) == 0)
                        return true;
                    shift += 7;
                }
                return false;
            }

            public bool TryReadTag(out int fieldNumber, out int wireType)
            {
                fieldNumber = 0;
                wireType = 0;
                if (!TryReadVarint(out ulong tag))
                    return false;
                wireType = (int)(tag & 0x7UL);
                ulong field = tag >> 3;
                if (field == 0UL || field > int.MaxValue || wireType > 5)
                    return false;
                fieldNumber = (int)field;
                return true;
            }

            public bool TryReadSlice(out int start, out int sliceEnd)
            {
                start = 0;
                sliceEnd = 0;
                if (!TryReadVarint(out ulong len))
                    return false;
                if (len > (ulong)(end - pos))
                    return false;
                start = pos;
                sliceEnd = pos + (int)len;
                pos = sliceEnd;
                return true;
            }

            public bool TryReadString(out string value)
            {
                value = "";
                if (!TryReadSlice(out int start, out int sliceEnd))
                    return false;
                int byteCount = sliceEnd - start;
                if (byteCount <= 0)
                    return true;
                if (byteCount > MaxStringBytes)
                {
                    byteCount = MaxStringBytes;
                    // Back off incomplete trailing UTF-8 continuation bytes so truncation never splits a multibyte sequence.
                    while (byteCount > 0 && (data[start + byteCount - 1] & 0xC0) == 0x80)
                        byteCount--;
                    if (byteCount > 0 && (data[start + byteCount - 1] & 0x80) != 0)
                        byteCount--;
                }
                try
                {
                    value = Encoding.UTF8.GetString(data, start, byteCount);
                    return true;
                }
                catch
                {
                    value = "";
                    return false;
                }
            }

            public bool TrySkipField(int wireType)
            {
                switch (wireType)
                {
                    case 0:
                        return TryReadVarint(out _);
                    case 1:
                        if (end - pos < 8) return false;
                        pos += 8;
                        return true;
                    case 2:
                        return TryReadSlice(out _, out _);
                    case 5:
                        if (end - pos < 4) return false;
                        pos += 4;
                        return true;
                    default:
                        return false;
                }
            }
        }
    }
}
