using System;
using System.Collections;
using System.Collections.Generic;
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

        internal LoungeSong Song => song;
        internal LoungeItem Track => track;
        internal IReadOnlyList<LoungeItem> Queue => queue;
        internal LoungeLyrics Lyrics => lyrics;
        internal Texture2D CoverTexture => albumArt?.Get(0);
        internal int State => state; // 0 idle, 1 buffering, 2 playing, 3 paused, 4 ended, -1 error
        internal long PositionMs => position;
        internal long DurationMs => duration;
        internal string LastNotice => lastNotice;
        internal bool IsPlayingAudio => song != null && state is 1 or 2;
        internal bool HasSong => song != null;

        internal event Action StateChanged;
        internal event Action TrackChanged;
        internal event Action CoverChanged;
        internal event Action<string> NoticeRaised;

        LoungeSong song;
        LoungeItem track;
        List<LoungeItem> queue = new();
        LoungeLyrics lyrics;
        LoungeTextures albumArt;
        IDisposable viewSubscription;
        int audioVersion, state;
        long position, duration;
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
            albumArt = new LoungeTextures(this);
        }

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
            if (view != null && view.IsFeedStream && state is 1 or 2)
                Pause(true);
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
            var list = nextQueue != null && nextQueue.Count > 0 ? new List<LoungeItem>(nextQueue) : new List<LoungeItem> { item };
            lastNotice = "正在加载音轨…";
            StateChanged?.Invoke();
            StartCoroutine(LoadSong(list, item, quality, startMs, ++audioVersion));
        }

        IEnumerator LoadSong(List<LoungeItem> nextQueue, LoungeItem item, string quality, long startMs, int id)
        {
            LoungeSong resolved = null;
            string error = "";
            var musicSource = (ILoungeMusicSource)item.Source;
            yield return musicSource.Play(item, quality, (s, e) => { resolved = s; error = e; });
            if (id != audioVersion) yield break;
            if (resolved == null)
            {
                SetNotice(string.IsNullOrEmpty(error) ? "无法获取可播放音频地址" : error);
                yield break;
            }
            bool ok = false;
            try
            {
                SpatialAudioBridge.SyncNative();
#if UNITY_ANDROID && !UNITY_EDITOR
                audioApi ??= new AndroidJavaClass("com.abplayer.xr.LoungeMedia");
                audioApi.CallStatic("play", resolved.Audio.Url, resolved.Mime ?? "",
                    JsonConvert.SerializeObject(resolved.Audio.Headers), startMs);
#endif
                ok = true;
            }
            catch (Exception ex) { Debug.LogWarning("[LoungeAudio] " + ex.GetType().Name + ": " + ex.Message); }
            if (!ok)
            {
                SetNotice("无法启动音频播放器，请重试");
                yield break;
            }

            albumArt.Dispose();
            track = item;
            queue = nextQueue;
            song = resolved;
            position = startMs;
            duration = song.Seconds * 1000L;
            state = 1;
            nextSample = Time.unscaledTime + 0.25f;
            lyrics = song.Inline;
            lastNotice = "";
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
                        StateChanged?.Invoke();
                    }
                });
            }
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
#if UNITY_ANDROID && !UNITY_EDITOR
            audioApi?.CallStatic("seek", position);
#endif
            StateChanged?.Invoke();
        }

        internal void Stop()
        {
            audioVersion++;
#if UNITY_ANDROID && !UNITY_EDITOR
            audioApi?.CallStatic("stop");
            audioApi?.Dispose();
            audioApi = null;
#endif
            song = null;
            lyrics = null;
            track = null;
            state = 0;
            position = 0;
            duration = 0;
            lastNotice = "";
            albumArt?.Dispose();
            TrackChanged?.Invoke();
            StateChanged?.Invoke();
        }

        internal int AudioGeneration => audioVersion;

        void OnApplicationPause(bool paused)
        {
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
            if (song == null || nextSample > Time.unscaledTime) return;
            nextSample = Time.unscaledTime + 0.15f;
            int old = state;
            string nativeErr = "";
#if UNITY_ANDROID && !UNITY_EDITOR
            if (audioApi != null)
            {
                long[] status = audioApi.CallStatic<long[]>("status");
                state = (int)status[0];
                position = status[1];
                if (status[2] > 0) duration = status[2];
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
