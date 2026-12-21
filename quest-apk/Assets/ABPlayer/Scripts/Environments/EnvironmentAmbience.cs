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
                if (current.loadState == AudioDataLoadState.Unloaded) current.LoadAudioData();
            }
            if (envelope == 0f)
            {
                // Poll only the current clip. A late load can't start a previous scene.
                if (current.loadState != AudioDataLoadState.Loaded) return;
                if (!source)
                {
                    source = host.AddComponent<AudioSource>();
                    source.playOnAwake = false;
                    source.loop = true;
                    source.spatialBlend = 0f;
                    source.bypassReverbZones = true;
                }
                source.volume = 0f;
                if (source.clip == current) source.UnPause();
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
