using System;
using System.Collections;
using System.Collections.Generic;

namespace ABPlayer
{
    internal interface ILoungeSource
    {
        string Key { get; }
        string Title { get; }
        IEnumerator Browse(LoungeQuery query, Action<LoungeListing, string> done);
        IEnumerator Detail(LoungeItem item, Action<LoungeDetail, string> done);
    }

    internal interface ILoungeComicSource : ILoungeSource
    {
        IEnumerator Open(LoungeItem chapter, Action<LoungeChapter, string> done);
        IEnumerator Save(LoungeItem chapter, int page, float ratio, bool finished);
    }

    internal interface ILoungeMusicSource : ILoungeSource
    {
        IEnumerator Play(LoungeItem track, string quality, Action<LoungeSong, string> done);
        IEnumerator Lyrics(LoungeItem track, LoungeSong song, Action<LoungeLyrics> done);
    }

    internal enum LoungeKind { Folder, Comic, Chapter, Album, Track }

    internal sealed class LoungeQuery
    {
        internal bool Music;
        internal string Folder = "", Name = "", Channel = "", Cursor = "", Search = "";
        internal Dictionary<string, string> Filters = new();
        internal LoungeQuery Copy()
        {
            var query = (LoungeQuery)MemberwiseClone();
            query.Filters = new Dictionary<string, string>(Filters);
            return query;
        }
    }

    internal sealed class LoungeListing
    {
        internal List<LoungeItem> Items = new();
        internal List<ExternalChannelTab> Channels;
        internal List<ExternalFilterGroup> Filters;
        internal string Next = "";
    }

    internal sealed class LoungeItem
    {
        internal ILoungeSource Source;
        internal LoungeKind Kind;
        internal string Id, Title, Artist, Album, Entitlement, Extra, Route, Episode, CardExtra, SourceLabel;
        internal int Index, Seconds;
        internal LoungeFile File, Cover, Lrc;
        internal List<LoungeFile> Children;
        internal string ReadingMode, Direction;
        internal ComicFavoriteEntry FavoriteTemplate;
        internal string WorkKey => Source.Key + "\n" + Id;
        internal string Label => string.IsNullOrEmpty(Title) ? Id : Title;
    }

    internal sealed class LoungeDetail
    {
        internal List<(string id, string title, List<LoungeItem> items)> Routes = new();
        internal string ResumeRoute, Title, Description, ItemId, Author, CoverUrl, ExtraJson;
        internal int ResumeChapter, ResumePage;
    }

    internal sealed class LoungeChapter
    {
        internal readonly List<LoungeFile> Pages = new();
        internal string Mode, Direction;
    }

    internal sealed class LoungeFile
    {
        internal string Name, Id, Url, Entry;
        internal bool Folder;
        internal long Size;
        internal int Width, Height;
        internal CatalogMedia Cloud;
        internal CloudDriveClient Client;
        internal Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase);

        // Signed URLs and headers are short lived. Resolve a cloud file only when it is used.
        internal IEnumerator Resolve(Action<LoungeFile, string> done)
        {
            if (Cloud == null) { done(this, ""); yield break; }
            PlaybackSourceDescriptor desc = null;
            yield return Client.ResolvePlayback(Cloud, false, d => desc = d);
            var track = desc?.VideoTrack;
            if (track?.Urls.Count > 0 && LoungeIO.HttpUrl(track.Urls[0]))
            {
                var resolved = (LoungeFile)MemberwiseClone();
                resolved.Cloud = null;
                resolved.Url = track.Urls[0];
                if (string.IsNullOrEmpty(track.HeaderScopeOrigin) ||
                    ExternalSourceRules.IsSameOrigin(track.HeaderScopeOrigin, resolved.Url))
                    resolved.Headers = track.Headers;
                done(resolved, "");
            }
            else done(null, string.IsNullOrEmpty(desc?.Error) ? "无法读取网盘文件" : desc.Error);
        }

        internal LoungeFile WithEntry(string entry)
        {
            var page = (LoungeFile)MemberwiseClone();
            page.Entry = entry;
            return page;
        }
    }

    internal sealed class LoungeSong
    {
        internal LoungeFile Audio, Cover;
        internal string[] BilibiliUrls = Array.Empty<string>();
        internal bool BilibiliRangeCompat;
        internal string Title, Artist, Album, Entitlement, Mime, LyricsUrl, Quality;
        internal int Seconds;
        internal LoungeLyrics Inline;
        internal readonly List<(string id, string title)> Qualities = new();
    }
}
