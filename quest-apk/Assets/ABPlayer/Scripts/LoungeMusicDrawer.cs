using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    /// <summary>
    /// Frosted-glass music control &amp; queue drawer anchored above the bottom drag-bar vinyl
    /// dock button (FloatingOverlayHost / Underlay -5 / PlaybackPopover layer, mutually exclusive
    /// with EnvironmentPickerPopup and topbar popovers).
    /// </summary>
    public sealed class LoungeMusicDrawer : MonoBehaviour
    {
        static readonly Vector2 ActiveSize = new(476f, 640f);
        static readonly Vector2 IdleSize = new(420f, 276f);
        static readonly Color CardBg = new(1f, 1f, 1f, .075f);
        static readonly Color SurfaceSubtle = new(1f, 1f, 1f, .055f);
        static readonly Color AccentTint = new(.52f, .80f, 1f, 1f);
        static readonly Color InkPrimary = Color.white;
        static readonly Color InkMuted = new(.82f, .84f, .88f, .92f);
        static readonly Color InkSubtle = new(.66f, .70f, .76f, .88f);
        const int QueuePerPage = 4;

        CatalogAppearance style;
        MyVulkanSurfacePlugin player;
        TopBarPanelView topBar;
        Transform defaultAnchor;
        FloatingOverlayHost host;
        RectTransform contentRoot;
        LoungeAudioController audioCtrl;

        RectTransform discPivot, seekFill;
        RawImage discArt;
        TMP_Text ttTime, ttLyricCurrent, ttLyricNext, ttPauseLabel, ttNotice;
        int queuePage, lastLyricLine = -2;
        LoungeLyrics lastLyrics;
        bool lastHadSong;

        public bool IsOpen => host != null && host.IsOpen;
        public bool IsHovered => host != null && host.IsHovered;
        public BoxCollider HitCollider => host?.HitCollider;

        internal void Initialize(
            CatalogAppearance appearance,
            Transform sharedUiParent,
            MyVulkanSurfacePlugin videoPlayer,
            TopBarPanelView owner,
            Transform anchor)
        {
            style = appearance ? appearance : CatalogAppearance.Active;
            player = videoPlayer ? videoPlayer : MyVulkanSurfacePlugin.Instance;
            topBar = owner;
            defaultAnchor = anchor;

            host = new FloatingOverlayHost(
                "Lounge Music Drawer Root",
                "Lounge Music Drawer",
                IdleSize,
                ActiveSize,
                sortingOrderOffset: 24,
                captureLayer: OverlayCaptureLayers.PlaybackPopover,
                style: style,
                sharedUiParent: sharedUiParent,
                owner: topBar,
                maxTextureSize: 1440);
            contentRoot = Rect(host.Front, "Drawer Content");
            Stretch(contentRoot);

            BindAudioController();
        }

        void BindAudioController()
        {
            var next = LoungeAudioController.Ensure();
            if (audioCtrl == next) return;
            if (audioCtrl)
            {
                audioCtrl.StateChanged -= OnAudioStateChanged;
                audioCtrl.TrackChanged -= OnAudioTrackChanged;
                audioCtrl.CoverChanged -= OnAudioCoverChanged;
            }
            audioCtrl = next;
            if (audioCtrl)
            {
                audioCtrl.StateChanged += OnAudioStateChanged;
                audioCtrl.TrackChanged += OnAudioTrackChanged;
                audioCtrl.CoverChanged += OnAudioCoverChanged;
            }
        }

        public void Open(Transform customAnchor = null)
        {
            if (host == null) return;
            BindAudioController();
            SyncQueuePageToCurrent();
            Rebuild();
            var anchor = customAnchor ? customAnchor : defaultAnchor;
            host.Open(this, player, anchor, placeAbove: true);
        }

        public void Toggle(Transform customAnchor = null)
        {
            if (IsOpen) Close();
            else Open(customAnchor);
        }

        public bool Close() => host != null && host.Close(this);

        void OnDisable()
        {
            if (IsOpen) Close();
        }

        void OnAudioTrackChanged()
        {
            SyncQueuePageToCurrent();
            if (IsOpen) Rebuild();
        }

        void OnAudioCoverChanged()
        {
            if (!IsOpen || !discArt || !audioCtrl) return;
            var tex = audioCtrl.CoverTexture;
            discArt.texture = tex;
            discArt.enabled = tex != null;
        }

        void OnAudioStateChanged()
        {
            if (!IsOpen) return;
            bool hasSong = audioCtrl && audioCtrl.HasSong;
            if (hasSong != lastHadSong)
            {
                Rebuild();
                return;
            }
            RefreshDynamicFields();
        }

        void SyncQueuePageToCurrent()
        {
            if (!audioCtrl || audioCtrl.Queue == null || audioCtrl.Track == null)
            {
                queuePage = 0;
                return;
            }
            int idx = -1;
            for (int i = 0; i < audioCtrl.Queue.Count; i++)
                if (ReferenceEquals(audioCtrl.Queue[i], audioCtrl.Track)) { idx = i; break; }
            queuePage = idx >= 0 ? idx / QueuePerPage : 0;
        }

        void OpenMusicLibrary()
        {
            Close();
            var home = CatalogHomeView.Instance;
            if (!home) return;
            if (home.IsComicReaderOpen) home.CloseComicReader();
            var vm = PlayerApp.GetViewModel();
            if (vm != null && vm.CurrentView.Value?.ViewType != ViewModel.PlayerViewType.Search)
                vm.SwitchToSearchView();
            home.OpenLoungeMusic();
        }

        static RectTransform PlaceBox(Transform parent, string name, float x, float y, float w, float h)
        {
            var r = Rect(parent, name);
            Box(r, x, y, w, h);
            return r;
        }

        Button PlacePill(Transform parent, string caption, float x, float y, float w, float h, Action onClick,
            bool selected = false, bool ghost = false, float fontSize = 18f)
        {
            var btn = PillButton(parent, caption, onClick, style, selected, ghost, fontSize);
            Box((RectTransform)btn.transform, x, y, w, h);
            return btn;
        }

        static TMP_Text PlaceLabel(Transform parent, string name, string text, float x, float y, float w, float h,
            float size, Color color, bool center = false)
        {
            var label = Text(parent, name, text ?? "", size, color, center);
            label.textWrappingMode = TextWrappingModes.NoWrap;
            label.overflowMode = SafeEllipsis(label.font);
            Box(label.rectTransform, x, y, w, h);
            return label;
        }

        void Rebuild()
        {
            if (host == null || !contentRoot) return;
            Clear(contentRoot);
            discPivot = seekFill = null;
            discArt = null;
            ttTime = ttLyricCurrent = ttLyricNext = ttPauseLabel = ttNotice = null;
            lastLyricLine = -2;

            var song = audioCtrl ? audioCtrl.Song : null;
            lastHadSong = song != null;
            Vector2 size = song != null ? ActiveSize : IdleSize;
            host.SetSize(size);
            host.SetRenderInterval(audioCtrl && audioCtrl.State == 2 ? 2 : 1);

            float w = size.x;
            string heading = song != null && song.Entitlement == "preview" ? "唱片 · 试听" : "唱片";
            var hdr = PlaceLabel(contentRoot, "Heading", heading, 20f, 16f, 152f, 36f, 20f, AccentTint, false);
            hdr.fontStyle = FontStyles.Bold;
            if (song != null)
            {
                PlacePill(contentRoot, "去曲库", w - 196f, 10f, 104f, 42f, OpenMusicLibrary, fontSize: 18f);
            }
            else
            {
                PlacePill(contentRoot, "去曲库选歌", w - 216f, 12f, 124f, 38f, OpenMusicLibrary, selected: true, fontSize: 16f);
            }
            PlacePill(contentRoot, "关闭", w - 84f, 12f, 68f, 38f, () => Close(), fontSize: 16f);
            Surface(PlaceBox(contentRoot, "HeaderDivider", 18f, 58f, w - 36f, 1f), new Color(1f, 1f, 1f, .10f), false);

            if (song == null)
            {
                BuildVinylDisc(contentRoot, 24f, 80f, 112f, null);
                var idleTitle = PlaceLabel(contentRoot, "IdleTitle", "尚未点歌", 156f, 88f, w - 176f, 34f, 22f, InkPrimary, false);
                idleTitle.fontStyle = FontStyles.Bold;
                var idleHint = PlaceLabel(contentRoot, "IdleHint", "选歌后，在这里开启悬浮歌词\n或进入音乐舞台",
                    156f, 126f, w - 176f, 68f, 16f, InkMuted, false);
                idleHint.textWrappingMode = TextWrappingModes.Normal;

                PlacePill(contentRoot, "去曲库选歌", 20f, 212f, 188f, 44f, OpenMusicLibrary, selected: true, fontSize: 18f);
                PlacePill(contentRoot, "音效 · " + SpatialAudioBridge.CurrentPresetDisplayName, 220f, 212f, w - 240f, 44f, () =>
                {
                    SpatialAudioBridge.CyclePreset();
                    Rebuild();
                }, fontSize: 16f);
                host.PlaceAtAnchor(player);
                return;
            }

            // Now Playing top section: Spinning Vinyl (left) + Metadata & Lyrics (right).
            BuildVinylDisc(contentRoot, 20f, 70f, 118f, audioCtrl.CoverTexture);
            var titleTxt = PlaceLabel(contentRoot, "SongTitle", song.Title, 154f, 70f, w - 174f, 32f, 21f, InkPrimary, false);
            titleTxt.fontStyle = FontStyles.Bold;
            string artistLine = string.Join(" · ", new[] { song.Artist, song.Album }).Trim(' ', '·');
            PlaceLabel(contentRoot, "SongArtist", string.IsNullOrEmpty(artistLine) ? "本地 / 在线音频" : artistLine,
                154f, 102f, w - 174f, 24f, 15f, InkSubtle, false);

            var lyrBox = PlaceBox(contentRoot, "LyricsBox", 154f, 130f, w - 174f, 64f);
            RoundedSurface(lyrBox, SurfaceSubtle, 10f, false);
            ttLyricCurrent = PlaceLabel(lyrBox, "LyricNow", "", 10f, 3f, w - 194f, 31f, 19f, Color.white);
            ttLyricNext = PlaceLabel(lyrBox, "LyricNext", "", 10f, 33f, w - 194f, 26f, 16f, InkMuted);

            // Interactive seek bar + clock.
            var seekBar = PlaceBox(contentRoot, "SeekBar", 20f, 202f, w - 134f, 28f);
            HitPlate(seekBar);
            seekBar.gameObject.AddComponent<LoungeSeekSurface>().OnRatio = r => audioCtrl?.Seek((long)(audioCtrl.DurationMs * r));
            RoundedSurface(PlaceBox(seekBar, "Track", 0f, 10f, w - 134f, 8f), new Color(1f, 1f, 1f, .16f), 4f, false);
            seekFill = PlaceBox(seekBar, "Fill", 0f, 10f, 2f, 8f);
            RoundedSurface(seekFill, AccentTint, 4f, false);
            ttTime = PlaceLabel(contentRoot, "Time", "0:00 / 0:00", w - 108f, 204f, 90f, 24f, 14f, InkSubtle, true);

            // Transport controls row.
            float tY = 236f;
            PlacePill(contentRoot, "上曲", 20f, tY, 84f, 40f, () => audioCtrl?.NextTrack(-1), fontSize: 17f);
            var pauseBtn = PlacePill(contentRoot, "暂停", 112f, tY, 150f, 40f, () => audioCtrl?.TogglePlayPause(), selected: true, fontSize: 18f);
            ttPauseLabel = pauseBtn.GetComponentInChildren<TMP_Text>(true);
            PlacePill(contentRoot, "下曲", 270f, tY, 84f, 40f, () => audioCtrl?.NextTrack(1), fontSize: 17f);
            PlacePill(contentRoot, "停止", 362f, tY, 94f, 40f, () => { audioCtrl?.Stop(); Rebuild(); }, fontSize: 17f);

            PlacePill(contentRoot, "悬浮歌词", 20f, 288f, 212f, 48f,
                () => OpenStage(inScene: true), fontSize: 21f);
            PlacePill(contentRoot, "音乐舞台", 242f, 288f, 214f, 48f,
                () => OpenStage(inScene: false), selected: true, fontSize: 21f);

            float oY = 346f;
            if (song.Qualities.Count > 1)
            {
                int qIdx = Math.Max(0, song.Qualities.FindIndex(q => q.id == song.Quality));
                PlacePill(contentRoot, "音质 · " + song.Qualities[qIdx].title, 20f, oY, 212f, 34f, () =>
                    audioCtrl?.SwitchQuality(song.Qualities[(qIdx + 1) % song.Qualities.Count].id), fontSize: 15f);
                PlacePill(contentRoot, "音效 · " + SpatialAudioBridge.CurrentPresetDisplayName, 242f, oY, w - 262f, 34f, () =>
                {
                    SpatialAudioBridge.CyclePreset();
                    Rebuild();
                }, fontSize: 15f);
            }
            else
            {
                PlacePill(contentRoot, "空间音效 · " + SpatialAudioBridge.CurrentPresetDisplayName, 20f, oY, w - 40f, 34f, () =>
                {
                    SpatialAudioBridge.CyclePreset();
                    Rebuild();
                }, fontSize: 15f);
            }

            // Inline Queue Picker ("当前队列选歌").
            Surface(PlaceBox(contentRoot, "QueueDivider", 20f, 388f, w - 40f, 1f), new Color(1f, 1f, 1f, .10f), false);
            var queue = audioCtrl.Queue;
            int total = queue?.Count ?? 0;
            int totalPages = Math.Max(1, (total + QueuePerPage - 1) / QueuePerPage);
            queuePage = Mathf.Clamp(queuePage, 0, totalPages - 1);

            PlaceLabel(contentRoot, "QueueTitle", $"当前队列 · 共 {total} 首", 20f, 396f, 220f, 28f, 16f, InkMuted, false);
            if (totalPages > 1)
            {
                if (queuePage > 0)
                    PlacePill(contentRoot, "‹", w - 140f, 394f, 36f, 28f, () => { queuePage--; Rebuild(); }, fontSize: 16f);
                PlaceLabel(contentRoot, "QPage", $"{queuePage + 1}/{totalPages}", w - 102f, 396f, 44f, 26f, 14f, InkSubtle, true);
                if (queuePage + 1 < totalPages)
                    PlacePill(contentRoot, "›", w - 56f, 394f, 36f, 28f, () => { queuePage++; Rebuild(); }, fontSize: 16f);
            }

            int start = queuePage * QueuePerPage;
            for (int i = 0; i < QueuePerPage && start + i < total; i++)
            {
                int idx = start + i;
                var item = queue[idx];
                bool active = ReferenceEquals(item, audioCtrl.Track);
                float rowY = 430f + i * 44f;
                string prefix = active ? "♪ " : $"{idx + 1:00}  ";
                string suffix = string.IsNullOrWhiteSpace(item.Artist) ? "" : " · " + item.Artist;
                var rowBtn = PlacePill(contentRoot, prefix + item.Label + suffix, 20f, rowY, w - 40f, 38f,
                    () => audioCtrl?.PlayFromQueue(idx), selected: active, fontSize: 16f);
                var rowTxt = rowBtn.GetComponentInChildren<TMP_Text>(true);
                if (rowTxt)
                {
                    rowTxt.alignment = TextAlignmentOptions.MidlineLeft;
                    rowTxt.rectTransform.offsetMin = new Vector2(14f, 0f);
                    rowTxt.rectTransform.offsetMax = new Vector2(-14f, 0f);
                }
            }

            ttNotice = PlaceLabel(contentRoot, "Notice", audioCtrl.LastNotice, 20f, size.y - 30f, w - 40f, 24f, 14f, AccentTint, true);

            RefreshDynamicFields();
            host.PlaceAtAnchor(player);
        }

        void OpenStage(bool inScene)
        {
            if (!audioCtrl || !audioCtrl.HasSong) return;
            Close();
            LoungeMusicStage.EnterOrRecenter(inScene);
        }

        void BuildVinylDisc(Transform parent, float x, float y, float discSize, Texture2D coverTex)
        {
            var discRoot = PlaceBox(parent, "VinylDisc", x, y, discSize, discSize);
            discPivot = Rect(discRoot, "DiscSpin");
            discPivot.anchorMin = discPivot.anchorMax = discPivot.pivot = new Vector2(.5f, .5f);
            discPivot.anchoredPosition = Vector2.zero;
            discPivot.sizeDelta = new Vector2(discSize, discSize);

            var vinyl = discPivot.gameObject.AddComponent<Image>();
            vinyl.sprite = style ? style.circleSprite : null;
            vinyl.color = new Color(.08f, .09f, .11f, .96f);
            vinyl.raycastTarget = true;
            AttachButton(discPivot, vinyl).onClick.AddListener(() =>
            {
                if (audioCtrl && audioCtrl.HasSong) audioCtrl.TogglePlayPause();
                else OpenMusicLibrary();
            });

            var groove = Rect(discPivot, "Groove");
            groove.anchorMin = groove.anchorMax = groove.pivot = new Vector2(.5f, .5f);
            groove.anchoredPosition = Vector2.zero;
            groove.sizeDelta = new Vector2(discSize - 18f, discSize - 18f);
            var ringImg = groove.gameObject.AddComponent<Image>();
            ringImg.sprite = style ? style.circleSprite : null;
            ringImg.color = new Color(1f, 1f, 1f, .08f);
            ringImg.raycastTarget = false;

            float artSize = discSize * 0.62f;
            var maskRect = Rect(discPivot, "ArtMask");
            maskRect.anchorMin = maskRect.anchorMax = maskRect.pivot = new Vector2(.5f, .5f);
            maskRect.anchoredPosition = Vector2.zero;
            maskRect.sizeDelta = new Vector2(artSize, artSize);
            var maskImg = maskRect.gameObject.AddComponent<Image>();
            maskImg.sprite = style ? style.circleSprite : null;
            maskImg.color = new Color(.22f, .25f, .31f, 1f);
            maskImg.raycastTarget = false;
            var mask = maskRect.gameObject.AddComponent<Mask>();
            mask.showMaskGraphic = true;

            var artRect = Rect(maskRect, "ArtImage");
            Stretch(artRect);
            discArt = artRect.gameObject.AddComponent<RawImage>();
            discArt.raycastTarget = false;
            discArt.texture = coverTex;
            discArt.enabled = coverTex != null;

            var spindle = Rect(discPivot, "Spindle");
            spindle.anchorMin = spindle.anchorMax = spindle.pivot = new Vector2(.5f, .5f);
            spindle.anchoredPosition = Vector2.zero;
            spindle.sizeDelta = new Vector2(14f, 14f);
            var spindleImg = spindle.gameObject.AddComponent<Image>();
            spindleImg.sprite = style ? style.circleSprite : null;
            spindleImg.color = new Color(.08f, .09f, .11f, 1f);
            spindleImg.raycastTarget = false;
        }

        static string Clock(long ms) => (ms / 60000) + ":" + ((ms / 1000) % 60).ToString("00");

        void RefreshDynamicFields()
        {
            if (!audioCtrl || !audioCtrl.HasSong) return;
            int st = audioCtrl.State;
            host?.SetRenderInterval(st == 2 ? 2 : 1);
            if (ttPauseLabel)
                ttPauseLabel.text = st switch { 1 => "缓冲中", 2 => "暂停", 3 => "播放", 4 => "重播", _ => "重试" };
            if (ttNotice && ttNotice.text != (audioCtrl.LastNotice ?? ""))
                ttNotice.text = audioCtrl.LastNotice ?? "";

            long pos = audioCtrl.PositionMs;
            long dur = audioCtrl.DurationMs;
            if (seekFill)
            {
                float maxW = ActiveSize.x - 134f;
                seekFill.sizeDelta = new Vector2(dur <= 0 ? 2f : Mathf.Max(2f, maxW * Mathf.Clamp01((float)pos / dur)), 8f);
            }
            if (ttTime)
            {
                string clock = Clock(pos) + " / " + Clock(dur);
                if (ttTime.text != clock) ttTime.text = clock;
            }
            if (!ttLyricCurrent) return;
            var lyrics = audioCtrl.Lyrics;
            int index = lyrics?.IndexAt(audioCtrl.LyricPositionMs) ?? -1;
            if (index == lastLyricLine && ReferenceEquals(lastLyrics, lyrics)) return;
            lastLyrics = lyrics;
            lastLyricLine = index;
            if (index < 0)
            {
                ttLyricCurrent.text = lyrics != null && lyrics.Lines.Count > 0 ? "♪ …" : "纯音乐 · 暂无歌词";
                if (ttLyricNext) ttLyricNext.text = lyrics != null && lyrics.Lines.Count > 0 ? lyrics.Lines[0].text : "";
            }
            else
            {
                var cur = lyrics.Lines[index];
                ttLyricCurrent.text = string.IsNullOrEmpty(cur.translation) ? cur.text : cur.text + " · " + cur.translation;
                if (ttLyricNext)
                    ttLyricNext.text = index + 1 < lyrics.Lines.Count ? lyrics.Lines[index + 1].text : "";
            }
        }

        void LateUpdate()
        {
            if (!IsOpen) return;
            if (!player) player = MyVulkanSurfacePlugin.Instance;
            if (player && player.IsPanoMode != null && player.IsPanoMode.Value)
            {
                Close();
                return;
            }
            host.PlaceAtAnchor(player);
            if (audioCtrl && audioCtrl.State == 2 && discPivot)
                discPivot.Rotate(Vector3.forward, -28f * Time.unscaledDeltaTime);
        }

        void OnDestroy()
        {
            if (audioCtrl)
            {
                audioCtrl.StateChanged -= OnAudioStateChanged;
                audioCtrl.TrackChanged -= OnAudioTrackChanged;
                audioCtrl.CoverChanged -= OnAudioCoverChanged;
            }
            host?.Dispose();
            host = null;
        }
    }
}
