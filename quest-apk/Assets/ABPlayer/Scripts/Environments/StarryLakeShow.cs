using System;
using UnityEngine;

namespace ABPlayer
{
    // A shot has one clock for both eyes, its reflection and the sound crossing the lake.
    internal sealed class StarryLakeShow
    {
        internal const string Id = "user-still-starry-lake";
        const int Slots = 7;
        static readonly int Switch = Shader.PropertyToID("_ABPLakeFireworks");
        static readonly int Events = Shader.PropertyToID("_ABPLakeShots");
        readonly Vector4[] shots = new Vector4[2 * Slots]; // age, bearing, distance, group seed
        readonly AudioSource[] voices = new AudioSource[Slots];
        readonly System.Random random = new();
        readonly AudioClip[] sounds = new AudioClip[3];
        readonly Material[] maps = new Material[5];
        bool running, released;
        int bank;
        float next;

        internal static StarryLakeShow Open(GameObject root, AssetBundle bundle)
        {
            var show = new StarryLakeShow();
            foreach (var r in root.GetComponentsInChildren<MeshRenderer>())
            {
                var m = r.sharedMaterial;
                if (!m || !m.shader) continue;
                if (m.shader.name == "Studio/LakeFire") return show; // Earlier, silent edition.
                if (m.shader.name != "StarryLake/Fire") continue;
                for (int i = 0; i < show.maps.Length; i++)
                    if (r.name == "焰" + i) show.maps[i] = m;
            }
            if (Array.Exists(show.maps, m => !m)) return null;
            if (!bundle.Contains("shell0")) return show;
            for (int i = 0; i < show.maps.Length; i++)
                if (!bundle.Contains("burst" + i)) return show;
            for (int i = 0; i < show.sounds.Length; i++)
                show.sounds[i] = bundle.LoadAsset<AudioClip>("shell" + i);
            return show;
        }

        internal static bool CanPlay(bool enabled, bool inViewer, bool hasImage, bool busy) =>
            enabled && !inViewer && !hasImage && !busy;

        float Range(float a, float b) => Mathf.Lerp(a, b, (float)random.NextDouble());

        void Launch()
        {
            // Two alternating banks. The last ember dies before its slot can be reused.
            int count = random.Next(1, Slots + 1);
            int seed = random.Next(1, 1 << 22);
            float center = Range(-17,17);
            float spread = Range(24,54);
            float direction = random.Next(2) == 0 ? -1 : 1;
            float delay = 0;
            int stride = random.Next(1,Slots);
            for (int i = 0; i < Slots; i++)
            {
                int index = bank + (i * stride % Slots);
                if (i >= count) { shots[index] = default; continue; }
                float lane = i == 0 ? 0 : (i % 2 == 0 ? -1 : 1) * ((i + 1) / 2) / (float)(count / 2);
                float yaw = Mathf.Clamp(center + direction * lane * spread * .5f + Range(-5,5), -42,42);
                shots[index] = new Vector4(-1.82f - delay, yaw, Range(175,260), seed);
                if (i+1 < count) delay += Range(.14f,.66f);
            }
            next = Range(5.8f,10.6f) + .28f * delay + (random.Next(6)==0 ? Range(2,5) : 0);
            bank = Slots - bank;
        }

        internal void Tick(Transform root, bool enabled, bool idle, float gain, float dt, EnvironmentContent content)
        {
            if (!enabled && sounds[0] && !released && !content.Loading)
            {
                foreach (var m in maps)
                {
                    var texture = m.GetTexture("_Burst");
                    m.SetTexture("_Burst", null);
                    if (texture) Resources.UnloadAsset(texture);
                }
                released = true;
            }
            if (!idle) { Stop(); return; }
            if (released)
            {
                released = false;
                content.ReloadLakeMaps(maps);
            }
            if (content.Loading) return;
            if (!running)
            {
                running = true;
                Shader.SetGlobalFloat(Switch, sounds[0] ? 2f : 1f);
            }
            if (!sounds[0]) return;
            foreach (var voice in voices)
                if (voice && voice.isPlaying)
                {
                    if (gain <= 0) voice.Stop();
                    else voice.volume = gain;
                }

            dt = Mathf.Clamp(dt,0,.1f);
            next -= dt;
            if (next <= 0) Launch();
            for (int i = 0; i < shots.Length; i++)
            {
                ref var shot = ref shots[i];
                if (shot.w == 0) continue;
                float arrival = shot.z / 343f;
                float before = shot.x;
                shot.x += dt;
                if (before < arrival && shot.x >= arrival && gain > 0)
                    Sound(root, i % Slots, shot, gain);
            }
            Shader.SetGlobalVectorArray(Events, shots);
        }

        void Sound(Transform root, int slot, Vector4 shot, float gain)
        {
            var voice = voices[slot];
            if (!voice)
            {
                var emitter = new GameObject("Lake shell");
                emitter.transform.SetParent(root, false);
                voice = voices[slot] = emitter.AddComponent<AudioSource>();
                voice.playOnAwake = false;
                voice.bypassReverbZones = true;
                voice.spatialBlend = .85f;
                voice.minDistance = 16;
            }
            voice.transform.localPosition = Quaternion.Euler(-17f,shot.y,0) * Vector3.forward * 10;
            voice.volume = gain;
            voice.pitch = Range(.88f,1.1f) * (slot == 0 ? .9f : 1);
            var clip = sounds[random.Next(sounds.Length)];
            voice.PlayOneShot(clip ? clip : sounds[0], (slot == 0 ? .86f : .62f) * 180 / shot.z);
        }

        internal void Stop()
        {
            if (!running) return;
            running = false;
            Shader.SetGlobalFloat(Switch, 0);
            foreach (var voice in voices) if (voice) voice.Stop();
            Array.Clear(shots,0,shots.Length);
            next = 0;
        }
    }
}
