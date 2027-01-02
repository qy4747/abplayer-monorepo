using UnityEngine;

namespace ABPlayer
{
    // One stereo bed follows the visible environment, independent of Media3 and its reverb.
    // The manager outlives the prefabs so switching scenes can fade the outgoing clip.
    internal sealed class EnvironmentAmbience
    {
        internal const float DefaultListeningGain = .32f; // -10 dB on -22 LUFS masters (~-32 LUFS)
        const float RiseSeconds = 1.8f;
        const float DuckSeconds = .36f;

        AudioSource source;
        AudioClip current;
        AudioClip warnedSyncClip;
        float envelope;
        float lastVolume;
        float lastGain = -1f;

        internal bool HasClip => current;

        internal void Tick(GameObject host, AudioClip requested, bool duck, float volume, float delta,
            float listeningGain = DefaultListeningGain)
        {
            if (current && (current != requested || duck || listeningGain <= 0f))
            {
                if (envelope > 0f)
                {
                    SetGain(Mathf.MoveTowards(envelope, 0f, delta / DuckSeconds), volume, lastGain > 0f ? lastGain : listeningGain);
                    if (envelope > 0f) return;
                    source.Pause();
                }
                if (current != requested || listeningGain <= 0f) Stop();
            }

            // Never start a load for a scene visited while watching a film.
            if (!requested || duck || delta <= 0f || listeningGain <= 0f) return;
            if (!current)
            {
                current = requested;
                if (current.loadState == AudioDataLoadState.Unloaded)
                {
                    if (!current.loadInBackground && current.loadType == AudioClipLoadType.DecompressOnLoad &&
                        current != warnedSyncClip)
                    {
                        warnedSyncClip = current;
                        Debug.LogWarning($"[ABPlayerEnv] Ambience '{current.name}' ({current.length:F1}s) uses synchronous DecompressOnLoad; re-export with CompressedInMemory + loadInBackground to avoid main-thread stalls.");
                    }
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
                    using var load = new FieldDebug.PicoFieldTrace.Stage("ambience.load", always: true);
#endif
                    current.LoadAudioData();
                }
            }
            if (envelope == 0f)
            {
                // Poll only the current clip. A late load can't start a previous scene.
                if (current.loadState != AudioDataLoadState.Loaded) return;
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
                using var play = new FieldDebug.PicoFieldTrace.Stage(
                    source && source.clip == current ? "ambience.resume" : "ambience.play", always: true);
#endif
                if (!source)
                {
                    source = host.AddComponent<AudioSource>();
                    source.playOnAwake = false;
                    source.loop = true;
                    source.spatialBlend = 0f;
                    source.bypassReverbZones = true;
                }
                source.volume = 0f;
                if (source.clip == current)
                {
                    source.UnPause();
                    if (!source.isPlaying) source.Play();
                }
                else
                {
                    source.clip = current;
                    source.Play();
                }
            }
            if (envelope < 1f || lastVolume != volume || !Mathf.Approximately(lastGain, listeningGain))
                SetGain(Mathf.MoveTowards(envelope, 1f, Mathf.Min(delta, .05f) / RiseSeconds), volume, listeningGain);
        }

        void SetGain(float level, float volume, float listeningGain)
        {
            envelope = level;
            lastVolume = volume;
            lastGain = listeningGain;
            // A squared ramp drops 12 dB in the first half of the duck.
            source.volume = Mathf.Clamp01(listeningGain * volume * level * level);
        }

        // Pause silently without unloading decoded PCM when the headset sleeps or volume is muted,
        // so wake/resume does not force a repeat main-thread decode on legacy DecompressOnLoad clips.
        internal void Suspend(AudioClip keep = null)
        {
            if (!current) return;
            if (current != keep) { Stop(); return; }
            if (source)
            {
                source.Pause();
                source.volume = 0f;
            }
            envelope = 0f;
        }

        internal void Stop()
        {
            if (!current) return;
            if (source)
            {
                source.Stop();
                source.clip = null;
            }
            if (current.loadState == AudioDataLoadState.Loaded) current.UnloadAudioData();
            current = null;
            envelope = 0f;
        }
    }
}
