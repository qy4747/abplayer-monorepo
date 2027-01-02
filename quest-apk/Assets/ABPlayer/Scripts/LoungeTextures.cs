using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using UnityEngine;

namespace ABPlayer
{
    internal sealed class LoungeTextures : IDisposable
    {
        readonly MonoBehaviour owner;
        readonly Dictionary<int, Slot> slots = new();
        Action changed;
        Func<int, bool> shouldDeferUpload;
        internal int Count => slots.Count;
        static int lastUploadFrame = -10;

        sealed class Slot : IDisposable
        {
            internal readonly CancellationTokenSource Cancel = new();
            internal Texture2D Image;
            internal byte[] RawBytes;
            internal string Error;
            public void Dispose()
            {
                Cancel.Cancel();
                RawBytes = null;
                if (Image) UnityEngine.Object.Destroy(Image);
            }
        }

        readonly bool album;
        internal LoungeTextures(MonoBehaviour owner, Action changed = null, Func<int, bool> shouldDeferUpload = null, bool album = false)
        {
            this.album = album;
            this.owner = owner;
            this.changed = changed;
            this.shouldDeferUpload = shouldDeferUpload;
        }

        internal Texture2D Get(int index) => slots.TryGetValue(index, out var slot) ? slot.Image : null;
        internal byte[] GetRawBytes(int index) => slots.TryGetValue(index, out var slot) ? slot.RawBytes : null;
        internal string Error(int index) => slots.TryGetValue(index, out var slot) ? slot.Error : null;

        internal void SetCallbacks(Action onChanged, Func<int, bool> defer)
        {
            changed = onChanged;
            shouldDeferUpload = defer;
        }

        internal void PrefetchFirst(List<LoungeFile> pages, int count)
        {
            if (pages == null || count <= 0) return;
            int limit = Math.Min(count, pages.Count);
            for (int i = 0; i < limit; i++)
            {
                if (slots.ContainsKey(i)) continue;
                var file = pages[i];
                Load(i, file, LoungeRules.ComicMaxEdge, texture =>
                {
                    if (!texture) return;
                    file.Width = texture.width;
                    file.Height = texture.height;
                });
            }
        }

        internal void Window(List<LoungeFile> pages, int current, bool webtoon = false, Action<int, Texture2D> onLoaded = null)
        {
            foreach (int index in slots.Keys.Where(i => !LoungeRules.InComicWindow(i, current, webtoon)).ToArray())
            {
                slots[index].Dispose();
                slots.Remove(index);
            }
            var offsets = webtoon ? LoungeRules.WebtoonPrefetchOffsets : LoungeRules.PagePrefetchOffsets;
            foreach (int delta in offsets)
            {
                int index = current + delta;
                if (index < 0 || index >= pages.Count || slots.ContainsKey(index)) continue;
                var file = pages[index];
                int capturedIndex = index;
                Load(index, file, LoungeRules.ComicMaxEdge, texture =>
                {
                    if (!texture) return;
                    if (onLoaded != null) onLoaded(capturedIndex, texture);
                    else
                    {
                        file.Width = texture.width;
                        file.Height = texture.height;
                    }
                });
            }
        }

        internal void Load(int index, LoungeFile file, int limit, Action<Texture2D> bind)
        {
            if (file == null || slots.ContainsKey(index)) return;
            var slot = slots[index] = new Slot();
            owner.StartCoroutine(Decode(index, slot, file, limit, bind));
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        static (sbyte[] packet, byte[] raw) DecodeRgbaOnWorker(LoungeFile file, int limit, int maxHeight, IntPtr cls, IntPtr mid, CancellationToken token)
        {
            if (cls == IntPtr.Zero || mid == IntPtr.Zero) return (null, null);
            var bytes = LoungeIO.Bytes(file, true, token);
            token.ThrowIfCancellationRequested();
            return (DecodeRgbaOnWorker(bytes, limit, maxHeight, cls, mid), bytes);
        }

        internal static sbyte[] DecodeRgbaOnWorker(byte[] bytes, int limit, int maxHeight, IntPtr cls, IntPtr mid)
        {
            if (bytes == null || bytes.Length == 0) return null;

            if (AndroidJNI.AttachCurrentThread() != 0) return null;
            IntPtr jSrc = IntPtr.Zero;
            IntPtr jRes = IntPtr.Zero;
            try
            {
                var srcSBytes = new sbyte[bytes.Length];
                Buffer.BlockCopy(bytes, 0, srcSBytes, 0, bytes.Length);
                jSrc = AndroidJNI.ToSByteArray(srcSBytes);
                if (jSrc == IntPtr.Zero) return null;

                var args = new jvalue[3];
                args[0].l = jSrc;
                args[1].i = limit;
                args[2].i = maxHeight;
                jRes = AndroidJNI.CallStaticObjectMethod(cls, mid, args);
                IntPtr exc = AndroidJNI.ExceptionOccurred();
                if (exc != IntPtr.Zero)
                {
                    AndroidJNI.ExceptionClear();
                    AndroidJNI.DeleteLocalRef(exc);
                    return null;
                }
                if (jRes == IntPtr.Zero) return null;
                return AndroidJNI.FromSByteArray(jRes);
            }
            finally
            {
                if (jRes != IntPtr.Zero) AndroidJNI.DeleteLocalRef(jRes);
                if (jSrc != IntPtr.Zero) AndroidJNI.DeleteLocalRef(jSrc);
                AndroidJNI.DetachCurrentThread();
            }
        }
#endif

        IEnumerator Decode(int index, Slot slot, LoungeFile file, int limit, Action<Texture2D> bind)
        {
            var token = slot.Cancel.Token;
            LoungeFile resolved = null;
            yield return file.Resolve((f, e) => { resolved = f; slot.Error = e; });
            if (token.IsCancellationRequested) yield break;

#if UNITY_ANDROID && !UNITY_EDITOR
            sbyte[] rgbaPacket = null;
            byte[] rawBytes = null;
            int maxHeight = !album && SystemInfo.maxTextureSize >= LoungeRules.MaxEdge ? LoungeRules.MaxEdge : limit;
            if (resolved != null && CoverTextureCache.TryGetLoungeMediaDecodeRgba(out IntPtr cls, out IntPtr mid))
                yield return LoungeIO.Run(() => DecodeRgbaOnWorker(resolved, limit, maxHeight, cls, mid, token),
                    (decoded, e) => { rgbaPacket = decoded.packet; rawBytes = decoded.raw; slot.Error = e; }, token);

            // Never interrupt an active 90Hz slide animation with background prefetch uploads,
            // and space GPU texture uploads across frames so VrApi stays locked at 90/90 Stale=0.
            while (!token.IsCancellationRequested &&
                   ((shouldDeferUpload != null && shouldDeferUpload(index)) || Time.frameCount - lastUploadFrame < 2))
                yield return null;
            if (token.IsCancellationRequested) yield break;

            if (LoungeRules.TryParseRawRgbaHeader(rgbaPacket, limit, out int w, out int h, maxHeight))
            {
                lastUploadFrame = Time.frameCount;
                var texture = new Texture2D(w, h, TextureFormat.RGBA32, mipChain: album, linear: false)
                {
                    wrapMode = TextureWrapMode.Clamp,
                    filterMode = FilterMode.Bilinear,
                    name = "Lounge page"
                };
                bool valid = false;
                try
                {
                    texture.SetPixelData(rgbaPacket, 0, 8);
                    texture.Apply(updateMipmaps: album, makeNoLongerReadable: !album);
                    valid = true;
                }
                catch (Exception) { }
                if (valid)
                {
                    slot.Image = texture;
                    if (!album) slot.RawBytes = rawBytes;
                }
                else UnityEngine.Object.Destroy(texture);
            }
#else
            byte[] data = null;
            if (resolved != null)
                yield return LoungeIO.Run(() => LoungeIO.Bytes(resolved, true, token),
                    (bytes, e) => { data = bytes; slot.Error = e; }, token);

            while (!token.IsCancellationRequested &&
                   ((shouldDeferUpload != null && shouldDeferUpload(index)) || Time.frameCount - lastUploadFrame < 2))
                yield return null;
            if (token.IsCancellationRequested) yield break;

            if (data != null)
            {
                lastUploadFrame = Time.frameCount;
                var texture = new Texture2D(2, 2, TextureFormat.RGBA32, mipChain: album, linear: false)
                {
                    wrapMode = TextureWrapMode.Clamp,
                    filterMode = FilterMode.Bilinear,
                    name = "Lounge page"
                };
                bool valid = false;
                try { valid = texture.LoadImage(data, !album) && texture.width <= LoungeRules.MaxEdge && texture.height <= LoungeRules.MaxEdge; }
                catch (Exception) { }
                if (valid)
                {
                    slot.Image = texture;
                    if (!album) slot.RawBytes = data;
                }
                else UnityEngine.Object.Destroy(texture);
            }
#endif
            if (!slot.Image && string.IsNullOrEmpty(slot.Error)) slot.Error = "图片格式不支持或尺寸过大";
            bind?.Invoke(slot.Image);
            changed?.Invoke();
        }

        public void Dispose()
        {
            foreach (var slot in slots.Values) slot.Dispose();
            slots.Clear();
        }
    }
}
