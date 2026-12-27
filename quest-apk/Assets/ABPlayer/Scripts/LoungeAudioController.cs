using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// Persistent background music player shared across Lounge, CloudDrive, comic reading,
    /// and home browsing. Automatically pauses when video playback (FeedStream) starts.
    /// </summary>
    public sealed class LoungeAudioController : MonoBehaviour
    {
        static LoungeAudioController instance;
        public static LoungeAudioController Instance => instance;
        internal static bool IsPlayingAudioNow => instance && instance.IsPlayingAudio;

        const string PrefLyricOffsetMs = "ABPlayer.Lounge.LyricOffsetMs";
        const string PrefVolume = "ABPlayer.Lounge.Volume";

        internal const float DefaultPreScanWaitSeconds = 2.4f;
        internal const float MaxPreScanGraceSeconds = 4.2f;
        // Compensate ~35 ms of Unity frame + Quest compositor latency so visual beat impacts lock to ears.
        internal const long VisualBeatLeadMs = 35L;

        internal LoungeSong Song => song;
        internal LoungeItem Track => track;
        internal LoungeItem PendingTrack => pendingTrack;
        internal bool IsLoadingTrack => pendingTrack != null;
        internal IReadOnlyList<LoungeItem> Queue => queue;
        internal LoungeLyrics Lyrics => lyrics;
        internal MusicScore Score => score;
        internal MusicScoreState ScoreState => scoreState;
        internal float ScoreProgress => scoreProgress;
        internal int AudioLatencyMs => audioLatencyMs;
        internal int LyricOffsetMs => lyricOffsetMs;
        internal float Volume => volume;
        internal Texture2D CoverTexture => albumArt?.Get(0);
        internal int State => state; // 0 idle, 1 buffering, 2 playing, 3 paused, 4 ended, -1 error
        internal long PositionMs => position;
        internal long SmoothPositionMs => ComputeSmoothPositionMs();
        // ExoPlayer.getCurrentPosition() already subtracts AudioTrack playback latency via AudioTimestamp,
        // so SmoothPositionMs is already the audible playback clock (never subtract AudioLatencyMs again).
        internal long AudiblePositionMs => ComputeSmoothPositionMs();
        internal long VisualScorePositionMs => ComputeSmoothPositionMs() + (state == 2 ? VisualBeatLeadMs : 0L);
        internal long LyricPositionMs => LoungeStageRules.ApplyLyricOffset(ComputeSmoothPositionMs(), lyricOffsetMs);
        internal long DurationMs => duration;
        internal string LastNotice => lastNotice;
        internal bool IsPlayingAudio => song != null && state is 1 or 2;
        internal bool HasSong => song != null;

        internal event Action StateChanged;
        internal event Action TrackChanged;
        internal event Action CoverChanged;
        internal event Action ScoreChanged;
        internal event Action<string> NoticeRaised;

        LoungeSong song;
        LoungeItem track;
        LoungeItem pendingTrack;
        string pendingQuality = "";
        List<LoungeItem> queue = new();
        LoungeLyrics lyrics;
        MusicScore rawScore;
        MusicScore score;
        MusicScoreState scoreState;
        float scoreProgress;
        int audioLatencyMs;
        int lyricOffsetMs;
        float volume = 1f;
#if UNITY_ANDROID && !UNITY_EDITOR
        int activePrepareJobId;
        int backgroundScoreJobId;
        int backgroundScoreVersion;
        float nextBackgroundScorePoll;
#endif
        string prefetchedTrackKey = "";
        bool prefetchInProgress;
        float trackPlayingSeconds;
        LoungeTextures albumArt;
        IDisposable viewSubscription;
        int audioVersion, state;
        long position, duration;
        double clockAnchorMs;
        float clockAnchorRealtime;
        float nextSample;
        bool pausedBySystem;
        string lastNotice = "";

#if UNITY_ANDROID && !UNITY_EDITOR
        AndroidJavaClass audioApi;
#endif

        internal static LoungeAudioController Ensure(NetworkManager network = null)
        {
            if (instance) return instance;
            var host = network ? network.gameObject : PlayerApp.GetNetworkManager()?.gameObject;
            if (!host)
            {
                host = new GameObject("ABPlayer LoungeAudioController");
                DontDestroyOnLoad(host);
            }
            instance = host.GetComponent<LoungeAudioController>() ?? host.AddComponent<LoungeAudioController>();
            return instance;
        }

        void Awake()
        {
            if (instance && instance != this)
            {
                Destroy(this);
                return;
            }
            instance = this;
            lyricOffsetMs = LoungeStageRules.ClampLyricOffsetMs(PlayerPrefs.GetInt(PrefLyricOffsetMs, 0));
            volume = Mathf.Clamp01(PlayerPrefs.GetFloat(PrefVolume, 1f));
            albumArt = new LoungeTextures(this, album: true);
        }

        internal void SetVolume(float value)
        {
            float next = Mathf.Clamp01(float.IsFinite(value) ? value : 1f);
            if (Mathf.Approximately(next, volume)) return;
            volume = next;
            PlayerPrefs.SetFloat(PrefVolume, volume);
#if UNITY_ANDROID && !UNITY_EDITOR
            try { audioApi?.CallStatic("setVolume", volume); } catch { }
#endif
            StateChanged?.Invoke();
        }

        internal void StepVolume(float delta) => SetVolume(volume + delta);

        internal void StepSeekSeconds(float deltaSeconds)
        {
            if (song == null || duration <= 0 || !float.IsFinite(deltaSeconds)) return;
            long target = SmoothPositionMs + (long)Math.Round(deltaSeconds * 1000.0);
            Seek(Math.Max(0L, Math.Min(Math.Max(0L, duration - 500L), target)));
        }

        internal void SetLyricOffsetMs(int offsetMs)
        {
            int next = LoungeStageRules.ClampLyricOffsetMs(offsetMs);
            if (next == lyricOffsetMs) return;
            lyricOffsetMs = next;
            PlayerPrefs.SetInt(PrefLyricOffsetMs, lyricOffsetMs);
            StateChanged?.Invoke();
        }

        internal void StepLyricOffsetMs(int deltaMs) => SetLyricOffsetMs(lyricOffsetMs + deltaMs);

        void Start()
        {
            TrySubscribeView();
        }

        void TrySubscribeView()
        {
            if (viewSubscription != null) return;
            var vm = PlayerApp.GetViewModel();
            if (vm != null)
                viewSubscription = vm.CurrentView.Subscribe(OnViewChanged);
        }

        void OnViewChanged(ViewModel.PlayerView view)
        {
            if (view == null || !view.IsFeedStream) return;
            CancelPendingSong();
            if (state is 1 or 2) Pause(true);
        }

        void CancelPendingSong()
        {
            if (pendingTrack == null) return;
            audioVersion++;
            CancelActivePrepare();
            pendingTrack = null;
            pendingQuality = "";
            lastNotice = "";
            StateChanged?.Invoke();
        }

        internal void OnBiliAccountChanged()
        {
            if (pendingTrack?.Source is BilibiliClient.FavoriteMusic) CancelPendingSong();
            if (track?.Source is BilibiliClient.FavoriteMusic) Stop();
        }

        void SetNotice(string text)
        {
            lastNotice = text ?? "";
            if (!string.IsNullOrEmpty(lastNotice))
            {
                NoticeRaised?.Invoke(lastNotice);
                CatalogHomeView.Instance?.Feedback(lastNotice);
            }
            StateChanged?.Invoke();
        }

        internal void PlayQueue(List<LoungeItem> nextQueue, LoungeItem item, string quality = "", long startMs = 0)
        {
            if (item == null || item.Source is not ILoungeMusicSource)
            {
                SetNotice("该曲目暂不支持播放");
                return;
            }
            string reqQuality = quality ?? "";
            // Ignore duplicate impatient clicks on the exact track that is already loading so we don't reset progress to 0.
            if (pendingTrack != null && ReferenceEquals(pendingTrack, item) &&
                string.Equals(pendingQuality, reqQuality, StringComparison.OrdinalIgnoreCase) && startMs == 0)
            {
                StateChanged?.Invoke();
                return;
            }
            var list = nextQueue != null && nextQueue.Count > 0 ? new List<LoungeItem>(nextQueue) : new List<LoungeItem> { item };
            pendingTrack = item;
            pendingQuality = reqQuality;
            lastNotice = $"正在切换：{item.Label}…";
            // Immediately pause the outgoing track when switching to a different song so the user gets instant confirmation.
            if (song != null && !ReferenceEquals(item, track) && state is 1 or 2)
            {
#if UNITY_ANDROID && !UNITY_EDITOR
                try { audioApi?.CallStatic("pause", true); } catch { }
#endif
                state = 3;
                ResetSmoothClock(position);
            }
            StateChanged?.Invoke();
            StartCoroutine(LoadSong(list, item, reqQuality, startMs, ++audioVersion));
        }

        static string ComputeScoreCacheKey(LoungeItem item, LoungeSong resolved, string requestedQuality)
        {
            string url = resolved?.Audio?.Url ?? "";
            if (!string.IsNullOrEmpty(url) && !LoungeIO.HttpUrl(url))
            {
                if (!url.StartsWith("content://", StringComparison.OrdinalIgnoreCase) &&
                    !url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var info = new FileInfo(url);
                        if (info.Exists)
                            return $"local|{url}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
                    }
                    catch { }
                }
                return "local|" + url;
            }
            string workKey = item != null ? item.WorkKey : url;
            string ep = item?.Source is BilibiliClient.FavoriteMusic ? resolved.Audio.Id : item?.Episode ?? "";
            string q = !string.IsNullOrEmpty(resolved?.Quality) ? resolved.Quality : (requestedQuality ?? "");
            return $"remote|{workKey}|ep:{ep}|q:{q}";
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        byte[] ReadScoreBytes(int jobId)
        {
            if (audioApi == null || jobId <= 0) return null;
            sbyte[] raw = audioApi.CallStatic<sbyte[]>("getScoreBytes", jobId);
            if (raw == null || raw.Length == 0) return null;
            var bytes = new byte[raw.Length];
            Buffer.BlockCopy(raw, 0, bytes, 0, raw.Length);
            return bytes;
        }
#endif

        void ApplyScore(MusicScore baseScore, LoungeLyrics currentLyrics, MusicScoreState nextState, float nextProgress)
        {
            rawScore = baseScore;
            bool hasLyrics = currentLyrics != null &&
                ((currentLyrics.Lines != null && currentLyrics.Lines.Count > 0) ||
                 (currentLyrics.ChorusHints != null && currentLyrics.ChorusHints.Count > 0));
            score = baseScore != null && hasLyrics
                ? baseScore.WithLyrics(currentLyrics.Lines, song?.Title ?? track?.Title, currentLyrics.ChorusHints)
                : baseScore;
            scoreState = nextState;
            scoreProgress = nextProgress;
            if (score != null && score.IsReady)
                Debug.Log($"[LoungeAudio] Director score ready: bpm={score.Bpm:0.0} choruses={score.ChorusSpans.Count} lyricFusion={score.HasLyricFusion}");
            ScoreChanged?.Invoke();
        }

        void CancelActivePrepare()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            if (activePrepareJobId > 0 && audioApi != null)
            {
                try { audioApi.CallStatic("cancelScore", activePrepareJobId); } catch { }
            }
            activePrepareJobId = 0;
            if (backgroundScoreJobId > 0 && audioApi != null)
            {
                try { audioApi.CallStatic("cancelScore", backgroundScoreJobId); } catch { }
            }
            backgroundScoreJobId = 0;
            backgroundScoreVersion = 0;
#endif
        }

        void CancelPrefetches()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            if (audioApi != null)
            {
                try { audioApi.CallStatic("cancelScorePrefetches"); } catch { }
            }
#endif
            prefetchInProgress = false;
            prefetchedTrackKey = "";
        }

        IEnumerator LoadSong(List<LoungeItem> nextQueue, LoungeItem item, string quality, long startMs, int id)
        {
            CancelActivePrepare();
            prefetchInProgress = false;
            prefetchedTrackKey = "";
            trackPlayingSeconds = 0f;
            ApplyScore(null, null, MusicScoreState.Preparing, 0f);

            LoungeSong resolved = null;
            string error = "";
            var musicSource = (ILoungeMusicSource)item.Source;
            int index = nextQueue.IndexOf(item);
            while (true)
            {
                yield return musicSource.Play(item, quality, (s, e) => { resolved = s; error = e; });
                if (id != audioVersion) yield break;
                if (resolved != null || musicSource is not BilibiliClient.FavoriteMusic bili || !bili.Current ||
                    error != BilibiliClient.FavoriteMusic.Unavailable || index < 0 || index + 1 >= nextQueue.Count) break;
                SetNotice("已跳过不可播放的视频：" + item.Label);
                pendingTrack = item = nextQueue[++index];
                musicSource = (ILoungeMusicSource)item.Source;
                startMs = 0;
            }
            if (resolved == null)
            {
                pendingTrack = null;
                pendingQuality = "";
                ApplyScore(null, null, MusicScoreState.Failed, 0f);
                SetNotice(string.IsNullOrEmpty(error) ? "无法获取可播放音频地址" : error);
                yield break;
            }

            string playbackUrl = resolved.Audio.Url;
            string playbackMime = resolved.Mime ?? "";
            string playbackHeadersJson = JsonConvert.SerializeObject(resolved.Audio.Headers);
            MusicScore preparedScore = null;
            MusicScoreState preparedState = MusicScoreState.Fallback;
            float preparedProgress = 0f;
#if UNITY_ANDROID && !UNITY_EDITOR
            int handedOffBgJobId = 0;
            int prepareJobId = 0;
            try
            {
                audioApi ??= new AndroidJavaClass("com.abplayer.xr.LoungeMedia");
                string cacheKey = ComputeScoreCacheKey(item, resolved, quality);
                // Free upstream bandwidth from obsolete prefetches while preserving an exact-match prefetch.
                try { audioApi.CallStatic("cancelScorePrefetchesExcept", cacheKey); } catch { }
                prepareJobId = audioApi.CallStatic<int>("prepareScore", cacheKey, resolved.Audio.Url, playbackMime, playbackHeadersJson,
                    false, resolved.BilibiliUrls, resolved.BilibiliRangeCompat);
                activePrepareJobId = prepareJobId;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[LoungeAudio] Score prepare start failed: " + ex.Message);
            }

            if (prepareJobId > 0)
            {
                float waitStart = Time.unscaledTime;
                float nextNoticeAt = waitStart + 0.35f;
                while (id == audioVersion)
                {
                    int jState = 0;
                    float jProg = 0f;
                    try
                    {
                        jState = audioApi.CallStatic<int>("getScoreState", prepareJobId);
                        jProg = audioApi.CallStatic<float>("getScoreProgress", prepareJobId);
                        // Retry this track with bounded ranges if all score-download routes were denied.
                        if (jState < 0 && resolved.BilibiliUrls.Length != 0 && !resolved.BilibiliRangeCompat)
                            resolved.BilibiliRangeCompat = audioApi.CallStatic<string>("getScoreError", prepareJobId) is "HTTP 403" or "HTTP 567";
                    }
                    catch { jState = -1; }

                    scoreProgress = Mathf.Clamp01(jProg);
                    if (jState == 3)
                    {
                        try
                        {
                            string cachedUrl = audioApi.CallStatic<string>("getScorePlaybackUrl", prepareJobId) ?? "";
                            byte[] scoreBytes = ReadScoreBytes(prepareJobId);
                            preparedScore = MusicScore.FromBinary(scoreBytes);
                            if (!string.IsNullOrEmpty(cachedUrl) && !LoungeIO.HttpUrl(cachedUrl))
                            {
                                playbackUrl = cachedUrl;
                                playbackMime = "";
                                playbackHeadersJson = "{}";
                            }
                            preparedState = preparedScore != null ? MusicScoreState.Ready : MusicScoreState.Fallback;
                            preparedProgress = 1f;
                        }
                        catch (Exception ex)
                        {
                            Debug.LogWarning("[LoungeAudio] Score parse failed: " + ex.Message);
                            preparedState = MusicScoreState.Fallback;
                        }
                        break;
                    }
                    if (jState == 4 || jState < 0)
                    {
                        preparedState = jState == 4 ? MusicScoreState.Fallback : MusicScoreState.Failed;
                        break;
                    }

                    float now = Time.unscaledTime;
                    float elapsed = now - waitStart;
                    if (now >= nextNoticeAt)
                    {
                        nextNoticeAt = now + 0.28f;
                        int pct = Mathf.Clamp(Mathf.RoundToInt(scoreProgress * 100f), 1, 99);
                        lastNotice = jState == 2
                            ? $"正在解析乐谱 {pct}%：{item.Label}"
                            : $"正在缓冲乐谱 {pct}%：{item.Label}";
                        StateChanged?.Invoke();
                    }

                    // Keep switching snappy (~2.4s default, ~4.2s when nearly done or already decoding local PCM).
                    float budget = (jState == 2 || scoreProgress >= 0.60f) ? MaxPreScanGraceSeconds : DefaultPreScanWaitSeconds;
                    if (elapsed >= budget)
                    {
                        if (jState == 2)
                        {
                            // Audio file is ALREADY cached on local disk; play from local file immediately
                            // and hot-attach the MusicScore ~0.5s later when CPU decode finishes.
                            try
                            {
                                string cachedUrl = audioApi.CallStatic<string>("getScorePlaybackUrl", prepareJobId) ?? "";
                                if (!string.IsNullOrEmpty(cachedUrl) && !LoungeIO.HttpUrl(cachedUrl) && File.Exists(cachedUrl))
                                {
                                    playbackUrl = cachedUrl;
                                    playbackMime = "";
                                    playbackHeadersJson = "{}";
                                }
                            }
                            catch { }
                            handedOffBgJobId = prepareJobId;
                            preparedState = MusicScoreState.Preparing;
                            preparedProgress = scoreProgress;
                        }
                        else if (jState == 1 && scoreProgress >= 0.05f)
                        {
                            // Download is actively progressing (e.g. large lossless FLAC): start playback now
                            // and keep scanning in background so MusicScore hot-attaches live instead of staying null.
                            handedOffBgJobId = prepareJobId;
                            preparedState = MusicScoreState.Preparing;
                            preparedProgress = scoreProgress;
                        }
                        else
                        {
                            try { audioApi.CallStatic("cancelScore", prepareJobId); } catch { }
                            preparedState = MusicScoreState.Fallback;
                        }
                        break;
                    }
                    yield return null;
                }
                if (activePrepareJobId == prepareJobId) activePrepareJobId = 0;
                if (id != audioVersion)
                {
                    if (handedOffBgJobId > 0)
                        try { audioApi.CallStatic("cancelScore", handedOffBgJobId); } catch { }
                    yield break;
                }
            }
#else
            preparedScore = MusicScore.CreatePreviewScore(resolved.Seconds * 1000L);
            preparedState = MusicScoreState.Ready;
            preparedProgress = 1f;
#endif

            bool ok = false;
            try
            {
                SpatialAudioBridge.SyncNative();
                audioLatencyMs = SpatialAudioBridge.GetLatencyMs();
#if UNITY_ANDROID && !UNITY_EDITOR
                audioApi ??= new AndroidJavaClass("com.abplayer.xr.LoungeMedia");
                audioApi.CallStatic("setVolume", volume);
                audioApi.CallStatic("play", playbackUrl, playbackMime, playbackHeadersJson, startMs,
                    resolved.BilibiliUrls, resolved.BilibiliRangeCompat);
#endif
                ok = true;
            }
            catch (Exception ex) { Debug.LogWarning("[LoungeAudio] " + ex.GetType().Name + ": " + ex.Message); }
            if (!ok)
            {
                pendingTrack = null;
                pendingQuality = "";
#if UNITY_ANDROID && !UNITY_EDITOR
                if (handedOffBgJobId > 0)
                    try { audioApi?.CallStatic("cancelScore", handedOffBgJobId); } catch { }
#endif
                ApplyScore(null, null, MusicScoreState.Failed, 0f);
                SetNotice("无法启动音频播放器，请重试");
                yield break;
            }

            albumArt.Dispose();
            pendingTrack = null;
            pendingQuality = "";
            track = item;
            queue = nextQueue;
            song = resolved;
            position = startMs;
            duration = Math.Max(song.Seconds * 1000L, preparedScore?.DurationMs ?? 0L);
            ResetSmoothClock(startMs);
            state = 1;
            nextSample = Time.unscaledTime + 0.25f;
            lyrics = song.Inline;
            lastNotice = "";
#if UNITY_ANDROID && !UNITY_EDITOR
            backgroundScoreJobId = handedOffBgJobId;
            backgroundScoreVersion = handedOffBgJobId > 0 ? id : 0;
            nextBackgroundScorePoll = Time.unscaledTime + 0.25f;
#endif
            ApplyScore(preparedScore, lyrics, preparedState, preparedProgress);
            TrackChanged?.Invoke();
            StateChanged?.Invoke();

            albumArt.Load(0, song.Cover, 512, tex =>
            {
                if (id == audioVersion && tex)
                {
                    CoverChanged?.Invoke();
                    StateChanged?.Invoke();
                }
            });
            if (lyrics == null)
            {
                yield return musicSource.Lyrics(track, song, l =>
                {
                    if (id == audioVersion)
                    {
                        lyrics = l;
                        if (rawScore != null) ApplyScore(rawScore, lyrics, scoreState, scoreProgress);
                        StateChanged?.Invoke();
                    }
                });
            }
        }

        IEnumerator PrefetchNextTrack(int id, LoungeItem nextItem, string quality)
        {
            prefetchInProgress = true;
            LoungeSong resolved = null;
            var musicSource = nextItem.Source as ILoungeMusicSource;
            if (musicSource != null)
                yield return musicSource.Play(nextItem, quality, (s, _) => resolved = s);
            if (id != audioVersion || resolved == null || resolved.Audio == null)
            {
                prefetchInProgress = false;
                yield break;
            }
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                audioApi ??= new AndroidJavaClass("com.abplayer.xr.LoungeMedia");
                string cacheKey = ComputeScoreCacheKey(nextItem, resolved, quality);
                string headersJson = JsonConvert.SerializeObject(resolved.Audio.Headers);
                audioApi.CallStatic<int>("prepareScore", cacheKey, resolved.Audio.Url, resolved.Mime ?? "", headersJson,
                    true, resolved.BilibiliUrls, resolved.BilibiliRangeCompat);
            }
            catch { }
#endif
            prefetchInProgress = false;
        }

        internal void NextTrack(int delta, bool automatic = false)
        {
            if (track == null || queue == null || queue.Count == 0) return;
            int idx = queue.IndexOf(track);
            if (idx < 0) idx = 0;
            int target = idx + delta;
            if (automatic && target >= queue.Count)
            {
                SetNotice("播放列表已播完");
                return;
            }
            PlayQueue(queue, queue[(target + queue.Count) % queue.Count]);
        }

        internal void PlayFromQueue(int index)
        {
            if (queue == null || index < 0 || index >= queue.Count) return;
            PlayQueue(queue, queue[index]);
        }

        internal void SwitchQuality(string quality)
        {
            if (song == null || track == null || string.IsNullOrEmpty(quality)) return;
            PlayQueue(queue, track, quality, position);
        }

        internal void Pause(bool paused)
        {
            if (song == null) return;
#if UNITY_ANDROID && !UNITY_EDITOR
            audioApi?.CallStatic("pause", paused);
#endif
            state = paused ? 3 : 2;
            ResetSmoothClock(position);
            StateChanged?.Invoke();
        }

        internal void TogglePlayPause()
        {
            if (song == null) return;
            if (state == -1 || state == 4)
            {
                PlayQueue(queue, track, song.Quality);
                return;
            }
            Pause(state != 3);
        }

        internal void Seek(long ms)
        {
            if (song == null || duration <= 0) return;
            position = Math.Max(0, Math.Min(duration - 1, ms));
            ResetSmoothClock(position);
#if UNITY_ANDROID && !UNITY_EDITOR
            audioApi?.CallStatic("seek", position);
#endif
            StateChanged?.Invoke();
        }

        internal void ResetSmoothClock(long posMs)
        {
            clockAnchorMs = Math.Max(0L, posMs);
            clockAnchorRealtime = Time.unscaledTime;
        }

        long ComputeSmoothPositionMs()
        {
            if (song == null) return 0L;
            double est = clockAnchorMs;
            if (state == 2)
                est += Math.Max(0f, Time.unscaledTime - clockAnchorRealtime) * 1000.0;
            if (duration > 0 && est > duration) est = duration;
            return Math.Max(0L, (long)est);
        }

        /// <summary>
        /// Reads 36 floats ([0..31] log FFT bands, [32] bass, [33] mid, [34] high, [35] beat pulse)
        /// from the Android Media3 audio processor chain (or synthetic wave in Editor preview).
        /// </summary>
        internal bool PollSpectrum(float[] dst36)
        {
            if (dst36 == null || dst36.Length < 36) return false;
            if (song == null || state != 2)
            {
                Array.Clear(dst36, 0, 36);
                return false;
            }
#if UNITY_ANDROID && !UNITY_EDITOR
            if (audioApi != null)
            {
                try
                {
                    float[] raw = audioApi.CallStatic<float[]>("spectrum");
                    if (raw != null && raw.Length >= 36)
                    {
                        Array.Copy(raw, 0, dst36, 0, 36);
                        return true;
                    }
                }
                catch { }
            }
            Array.Clear(dst36, 0, 36);
            return false;
#else
            LoungeStageRules.SynthesizePreviewSpectrum(SmoothPositionMs * .001f, dst36);
            return true;
#endif
        }

        internal void Stop()
        {
            audioVersion++;
            CancelActivePrepare();
            CancelPrefetches();
#if UNITY_ANDROID && !UNITY_EDITOR
            audioApi?.CallStatic("stop");
            audioApi?.Dispose();
            audioApi = null;
#endif
            song = null;
            lyrics = null;
            if (track?.Source is BilibiliClient.FavoriteMusic) queue.Clear();
            track = null;
            pendingTrack = null;
            pendingQuality = "";
            rawScore = null;
            score = null;
            scoreState = MusicScoreState.None;
            scoreProgress = 0f;
            trackPlayingSeconds = 0f;
            state = 0;
            position = 0;
            duration = 0;
            ResetSmoothClock(0);
            lastNotice = "";
            albumArt?.Dispose();
            ScoreChanged?.Invoke();
            TrackChanged?.Invoke();
            StateChanged?.Invoke();
        }

        internal int AudioGeneration => audioVersion;

        void OnApplicationPause(bool paused)
        {
            if (paused) CancelPendingSong();
            if (song == null) return;
            if (paused)
            {
                pausedBySystem = state is 1 or 2;
                if (pausedBySystem) Pause(true);
            }
            else if (pausedBySystem)
            {
                pausedBySystem = false;
                Pause(false);
            }
        }

        void Update()
        {
            TrySubscribeView();
#if UNITY_ANDROID && !UNITY_EDITOR
            if (backgroundScoreJobId > 0 && backgroundScoreVersion == audioVersion && audioApi != null && Time.unscaledTime >= nextBackgroundScorePoll)
            {
                nextBackgroundScorePoll = Time.unscaledTime + 0.25f;
                int jState = 0;
                float jProg = 0f;
                try
                {
                    jState = audioApi.CallStatic<int>("getScoreState", backgroundScoreJobId);
                    jProg = audioApi.CallStatic<float>("getScoreProgress", backgroundScoreJobId);
                }
                catch { jState = -1; }
                scoreProgress = Mathf.Clamp01(jProg);
                if (jState == 3)
                {
                    try
                    {
                        byte[] scoreBytes = ReadScoreBytes(backgroundScoreJobId);
                        var hotScore = MusicScore.FromBinary(scoreBytes);
                        if (hotScore != null && hotScore.IsReady)
                        {
                            if (hotScore.DurationMs > duration) duration = hotScore.DurationMs;
                            ApplyScore(hotScore, lyrics, MusicScoreState.Ready, 1f);
                            Debug.Log($"[LoungeAudio] Hot-attached MusicScore (bpm={hotScore.Bpm:0.0}, beats={hotScore.Beats.Count})");
                        }
                        else
                        {
                            scoreState = MusicScoreState.Fallback;
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning("[LoungeAudio] Background score parse failed: " + ex.Message);
                        scoreState = MusicScoreState.Fallback;
                    }
                    backgroundScoreJobId = 0;
                }
                else if (jState == 4 || jState < 0)
                {
                    scoreState = jState == 4 ? MusicScoreState.Fallback : MusicScoreState.Failed;
                    backgroundScoreJobId = 0;
                }
            }
            bool bgBusy = backgroundScoreJobId > 0;
#else
            bool bgBusy = false;
#endif
            if (song != null && state == 2)
            {
                trackPlayingSeconds += Math.Min(Time.unscaledDeltaTime, 0.1f);
                if (!bgBusy && trackPlayingSeconds >= 4.0f && !prefetchInProgress && queue != null && queue.Count > 1 && track != null)
                {
                    int idx = queue.IndexOf(track);
                    if (idx >= 0 && idx + 1 < queue.Count)
                    {
                        var nextItem = queue[idx + 1];
                        string nextKey = nextItem?.WorkKey ?? "";
                        if (!string.IsNullOrEmpty(nextKey) && nextKey != prefetchedTrackKey && nextItem.Source is ILoungeMusicSource)
                        {
                            prefetchedTrackKey = nextKey;
                            StartCoroutine(PrefetchNextTrack(audioVersion, nextItem, song.Quality ?? ""));
                        }
                    }
                }
            }
            if (song == null || nextSample > Time.unscaledTime) return;
            nextSample = Time.unscaledTime + 0.05f;
            int old = state;
            string nativeErr = "";
#if UNITY_ANDROID && !UNITY_EDITOR
            if (audioApi != null)
            {
                audioLatencyMs = SpatialAudioBridge.GetLatencyMs();
                long[] status = audioApi.CallStatic<long[]>("status");
                state = (int)status[0];
                position = status[1];
                if (status[2] > 0) duration = status[2];
                if (state == 2)
                {
                    double projected = clockAnchorMs + Math.Max(0f, Time.unscaledTime - clockAnchorRealtime) * 1000.0;
                    double drift = position - projected;
                    if (Math.Abs(drift) > 65.0 || old != 2)
                        ResetSmoothClock(position);
                    else
                    {
                        clockAnchorMs = projected + drift * 0.65;
                        clockAnchorRealtime = Time.unscaledTime;
                    }
                }
                else
                {
                    ResetSmoothClock(position);
                }
                if (state == -1 && old != -1) nativeErr = audioApi.CallStatic<string>("lastError") ?? "";
            }
#endif
            if (old != state && state == 4) NextTrack(1, true);
            if (old != state && state == -1)
            {
                SetNotice(string.IsNullOrWhiteSpace(nativeErr)
                    ? "音频播放失败，请重试或换源"
                    : $"音频播放失败（{nativeErr}），请重试或换源");
            }
            else
            {
                StateChanged?.Invoke();
            }
        }

        void OnDestroy()
        {
            viewSubscription?.Dispose();
            viewSubscription = null;
            Stop();
            if (instance == this) instance = null;
        }
    }
}
