using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Events;
using TMPro;
namespace ABPlayer
{
    public interface IReadOnlyReactiveProperty<T>
    {
        T CurrentValue { get; }
        T Value { get; }
        IDisposable Subscribe(Action<T> onNext);
    }

    [System.Serializable]
    public class ReactiveProperty<T> : IReadOnlyReactiveProperty<T>, IDisposable
    {
        private T _value;
        private readonly List<Action<T>> _subscribers = new List<Action<T>>();

        public ReactiveProperty()
        {
            _value = default;
        }

        public ReactiveProperty(T initialValue)
        {
            _value = initialValue;
        }

        public T CurrentValue => _value;

        public T Value
        {
            get => _value;
            set
            {
                bool changed = !EqualityComparer<T>.Default.Equals(_value, value);
                _value = value;
                if (changed)
                {
                    NotifySubscribers(_value);
                }
            }
        }

        public void ForceNotify()
        {
            NotifySubscribers(_value);
        }

        private void NotifySubscribers(T val)
        {
            var snapshot = _subscribers.ToArray();
            for (int i = 0; i < snapshot.Length; i++)
            {
                try
                {
                    snapshot[i]?.Invoke(val);
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[ReactiveProperty] Subscriber exception: {e.Message}");
                }
            }
        }

        public IDisposable Subscribe(Action<T> onNext)
        {
            if (onNext == null) return new Subscription(null, null);
            _subscribers.Add(onNext);
            try
            {
                onNext(_value);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[ReactiveProperty] Initial Subscribe exception: {e.Message}");
            }
            return new Subscription(_subscribers, onNext);
        }

        public ReactiveProperty<T> ObserveOnCurrentSynchronizationContext()
        {
            return this;
        }

        public ReactiveProperty<T> ToReadOnlyReactiveProperty()
        {
            return this;
        }

        public void Dispose()
        {
            _subscribers.Clear();
        }

        private sealed class Subscription : IDisposable
        {
            private List<Action<T>> _list;
            private Action<T> _action;

            public Subscription(List<Action<T>> list, Action<T> action)
            {
                _list = list;
                _action = action;
            }

            public void Dispose()
            {
                if (_list != null && _action != null)
                {
                    _list.Remove(_action);
                }
                _list = null;
                _action = null;
            }
        }
    }
}

namespace ABPlayer.Models
{
    [System.Serializable]
    public class FeedList
    {
        public int count;
        public string next;
        public string previous;
        public System.Collections.Generic.List<ABPlayer.Models.Feed> results = new System.Collections.Generic.List<ABPlayer.Models.Feed>();
    }

    [System.Serializable]
    public class Feed
    {
        public string uuid;
        public string author;
        public string title;
        public string created_at;
        public string video_url;
        public System.Collections.Generic.List<string> video_urls = new System.Collections.Generic.List<string>();
        public string thumbnail_url;
        public int view_count;
        public string view_type;
        public string stereo_mode;
        public int avmMovieId;
        [NonSerialized] public CatalogMedia catalogMedia;
        [NonSerialized] public SpatialCacheItem spatialCache;
        [NonSerialized] public PlaybackSourceDescriptor sourceDescriptor;
        [NonSerialized] public long bilibiliAid;
        [NonSerialized] public long bilibiliCid;
        [NonSerialized] public int avmFileId;
        [NonSerialized] public int externalDeliveryId;
        [NonSerialized] public bool isExternalLaunch;
        [NonSerialized] public bool isCalibrationDemo;
        [NonSerialized] public bool startStereo;
        [NonSerialized] public int requestedPart = -1;
        public bool seekable = true;
        public float cacheProgress;
        public float duration;
        public float video_length;
        public float aspect_ratio;
        public string user_id;
        public string user_name;
        public string avatar_url;

        public string GetBestVideoUrl()
        {
            if (sourceDescriptor != null)
            {
                string primary = sourceDescriptor.PrimaryVideoUrl;
                if (!string.IsNullOrEmpty(primary))
                    return primary;
            }
            if (video_urls != null && video_urls.Count > 0)
            {
                for (int i = 0; i < video_urls.Count; i++)
                {
                    if (!string.IsNullOrEmpty(video_urls[i]))
                        return video_urls[i];
                }
            }
            return video_url ?? string.Empty;
        }

        public bool IsVR180() => IsVR180Projection(view_type);

        public static bool IsVR180Projection(string projection)
        {
            if (string.IsNullOrEmpty(projection)) return false;
            return projection.Equals("halfEquirect", StringComparison.OrdinalIgnoreCase)
                || projection.IndexOf("180", StringComparison.OrdinalIgnoreCase) >= 0
                || projection.IndexOf("pano", StringComparison.OrdinalIgnoreCase) >= 0
                || projection.IndexOf("vr", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public bool IsPanoramic()
        {
            if (IsVR180()) return true;
            if (string.IsNullOrEmpty(view_type)) return false;
            return view_type.IndexOf("360", StringComparison.OrdinalIgnoreCase) >= 0
                || view_type.IndexOf("equirect", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public bool SupportsFloorProjection()
        {
            return !IsPanoramic();
        }

        public float GetEffectiveDurationSeconds()
        {
            if (duration > 0f) return duration;
            if (video_length > 0f) return video_length;
            return 0f;
        }

    }
}
