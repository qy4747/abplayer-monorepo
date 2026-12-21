using System;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace ABPlayer
{
#if ABPLAYER_PICO && UNITY_EDITOR
    internal sealed partial class EnvironmentFilmLight
    {
        // With the video quad disabled, verify the actual rendered pixels inside
        // its projection. The video cannot conceal an erroneous stroke here.
        static void CheckInkAperture(Camera camera, FixedVenueAdapter seat, Func<Color[]> render)
        {
            var screen = seat.panel.transform;
            using var speech = new DanmakuMeshRenderer(seat.transform);
            var chat = InkFrame.PreviewLayout();
            chat.AddItems(new[] {
                new DanmakuItem { Id=1,Content="前方高能！！",ProgressMs=100 },
                new DanmakuItem { Id=2,Content="这段太精彩了！再看一遍也很喜欢。",ProgressMs=200 }
            });
            var items = chat.Step(750,.04f,true,1);
            foreach (var item in items) speech.PrewarmStringImmediate(item.Text);
            speech.Transform.SetPositionAndRotation(screen.position-screen.forward*.035f,screen.rotation);
            var block = new MaterialPropertyBlock();
            block.SetVector("_VenueLighting",new Vector4(0,0,0,.62f));
            var pose = camera.transform.position;
            var rotation = camera.transform.rotation;
            var configs = new[] { VenueTuning.Identity, VenueTuning.LoadEditorTuningForFolder("Assets/Environments/InkFrame") };
            try
            {
                camera.transform.rotation = Quaternion.identity;
                foreach (var cfg in configs)
                {
                    var comic = cfg.comic;
                    Vector3 eyeBase = pose - cfg.roomOffset.ToVector3();
                    InkFrame.PlaceSpeechMesh(speech.Transform, screen, comic);
                    InkFrame.ComputeSpeechMetrics(comic, InkFrame.Scale, out float speechBand, out float speechRow, out float speechInset, out float speechBottom);
                    InkFrame.ApplyLetterTuning(block, comic);
                    foreach (var lean in new[]{Vector3.zero,new Vector3(.3f,.14f,.18f),new Vector3(-.3f,-.12f,-.1f)})
                    foreach (float eye in new[]{-.033f,.033f})
                    {
                        camera.transform.position=eyeBase+lean+Vector3.right*eye;
                        var bl=camera.WorldToScreenPoint(screen.TransformPoint(-.5f,-.5f,0));
                        var tr=camera.WorldToScreenPoint(screen.TransformPoint(.5f,.5f,0));
                        speech.ClearMesh();
                        block.SetVector(InkFrame.Cues,Vector4.zero);
                        seat.room.SetPropertyBlock(block);
                        var reference=render();
                        for (int j=0;j<4;j++)
                        {
                            var cues=Vector4.zero;
                            if(j<3) cues[j]=1;
                            else speech.RebuildMesh(items,1,speechBand,speechRow,speechInset,speechBottom,.74f*comic.fontScale,false,speechPanels:true,comicTuning:comic);
                            block.SetVector(InkFrame.Cues,cues);
                            seat.room.SetPropertyBlock(block);
                            var actual=render();
                            int visible=0,blocked=0;
                            for (int i=0;i<actual.Length;i++)
                            {
                                if (Mathf.Abs(reference[i].r-actual[i].r)<.001f) continue;
                                float x=i%640+.5f, y=i/640+.5f;
                                if (x>=bl.x && x<=tr.x && y>=bl.y && y<=tr.y) blocked++;
                                visible++;
                            }
                            CheckThat(visible>20 && blocked==0,$"Ink effect {j}, lean {lean} eye {eye}, visible {visible}, blocked {blocked}");
                        }
                    }
                }
                Debug.Log("[InkFrame] 48 aperture comparisons (default + tuned) passed");
            }
            finally
            {
                camera.transform.position=pose;
                camera.transform.rotation=rotation;
            }
        }
    }
#endif

    public sealed class InkFrame
    {
        public const string Id = "ink-frame";
        public const float Scale = 1.25f;
        public static readonly Vector3 Centre = new(0,1.78f,4.05f);
        public const float Inset = 2.91f, Band = 1.20f, Row = .215f;
        public static readonly int Cues = Shader.PropertyToID("_InkCues");
        public static readonly int DonAdjust = Shader.PropertyToID("_InkDonAdjust");
        public static readonly int GoAdjust = Shader.PropertyToID("_InkGoAdjust");

        public static void PlaceSpeechMesh(Transform meshTx, Transform screen, VenueTuning.ComicTuning comic, float screenScale = Scale)
        {
            if (!meshTx || !screen) return;
            float comicScale = screenScale / Scale;
            float pull = comic != null && comic.belowScreen ? comic.zPull * comicScale : .035f;
            meshTx.SetPositionAndRotation(screen.position - screen.forward * pull, screen.rotation);
        }

        public static void ComputeSpeechMetrics(VenueTuning.ComicTuning comic, float screenScale,
            out float band, out float row, out float inset, out float bottomOffset)
        {
            var cfg = comic ?? VenueTuning.Identity.comic;
            float comicScale = screenScale / Scale;
            row = cfg.row * comicScale;
            if (cfg.belowScreen)
            {
                band = cfg.belowBand * comicScale;
                inset = cfg.slotOffsetX * comicScale;
                bottomOffset = cfg.topY * comicScale;
            }
            else
            {
                band = cfg.band * comicScale;
                inset = cfg.inset * comicScale;
                bottomOffset = 0f;
            }
        }

        public static void ApplyLetterTuning(MaterialPropertyBlock block, VenueTuning.ComicTuning comic)
        {
            if (block == null) return;
            var d = comic?.donOffset;
            var g = comic?.goOffset;
            block.SetVector(DonAdjust, new Vector4(d?.x ?? 0f, d?.y ?? 0f, d?.z ?? 0f, comic?.donScale ?? 1f));
            block.SetVector(GoAdjust, new Vector4(g?.x ?? 0f, g?.y ?? 0f, g?.z ?? 0f, comic?.goScale ?? 1f));
        }

        // Reuse the light sampler's 128x64 unfiltered grid. The fourth mip
        // contains 32 area averages. Detect both hard scene cuts and anime
        // impact frames (sudden luminance flashes / inversions) with strength.
        public sealed class Cuts
        {
            readonly Color32[] previous = new Color32[32];
            bool seeded;
            float noise, prevLuma;
            public void Reset() { seeded = false; noise = 0; prevLuma = 0; }

            public bool Sample(NativeArray<Color32> pixels)
            {
                SampleDetailed(pixels, out float cutStrength, out _);
                return cutStrength > 0f;
            }

            public void SampleDetailed(NativeArray<Color32> pixels, out float cutStrength, out float flashStrength)
            {
                cutStrength = 0f;
                flashStrength = 0f;
                if (pixels.Length != previous.Length) { Reset(); return; }
                int total = 0, changed = 0, lumaSum = 0;
                for (int i = 0; i < previous.Length; ++i)
                {
                    var a = previous[i];
                    var b = pixels[i];
                    int diff = Math.Abs(a.r - b.r) + Math.Abs(a.g - b.g) + Math.Abs(a.b - b.b);
                    if (diff > 155) changed++;
                    total += diff;
                    lumaSum += (b.r * 54 + b.g * 183 + b.b * 19) >> 8;
                    previous[i] = b;
                }
                float mean = total / (765f * previous.Length);
                float luma = lumaSum / (255f * previous.Length);
                if (seeded)
                {
                    bool cut = changed >= 18 && mean > Mathf.Max(.24f, noise * 2.7f + .075f);
                    if (cut)
                        cutStrength = Mathf.Clamp01((mean - .20f) / .42f);
                    float dLuma = luma - prevLuma;
                    bool flash = changed >= 14 && (dLuma > .26f || (dLuma < -.28f && prevLuma > .45f));
                    if (flash)
                        flashStrength = Mathf.Clamp01(Mathf.Abs(dLuma) / .48f);
                }
                noise = seeded ? Mathf.Lerp(noise, mean, .2f) : 0f;
                prevLuma = luma;
                seeded = true;
            }
        }

        readonly Cuts detector = new();
        readonly Action<AsyncGPUReadbackRequest> completed;
        bool rolling, pending, discardPending, noAudio;
        float clock, sampleAt, pollAt, impact = -10, burst = -10, rumble = -10;
        float impactAmp = 1f, rumbleAmp = 1f, burstAmp = 1f;
        float pendingCutStrength, pendingFlashStrength;
        float lastAudioImpactAt = -10f, lastVisualPulseAt = -10f;
        int seeks, lastFlags;
        long position;
        string session, track;

        public InkFrame() { completed = OnGrid; }

#if UNITY_EDITOR
        public static DanmakuLayoutEngine PreviewLayout()
        {
            var chat = new DanmakuLayoutEngine { LaneCount=1, FontSizeScale=.74f, Opacity=.94f };
            chat.SetPresentation(DanmakuDisplayMode.Overlay,true);
            return chat;
        }

        public static void CheckSignals()
        {
            var detector = new Cuts();
            using var grid = new NativeArray<Color32>(32,Allocator.Temp);
            var data = grid;
            if (detector.Sample(grid)) throw new InvalidOperationException("First image triggered a cut");
            for (int i=0; i<8; ++i) data[i] = Color.white;
            if (detector.Sample(grid)) throw new InvalidOperationException("Local motion triggered a cut");
            for (int i=8; i<32; ++i) data[i] = Color.white;
            if (!detector.Sample(grid) || detector.Sample(grid)) throw new InvalidOperationException("Hard cut missed or repeated");
            var timeline = new InkFrame();
            for (int i=0; i<8; i++) timeline.Advance(.1f,0,false);
            timeline.Advance(.05f,1,true);
            var simultaneous=timeline.Advance(.08f,1,false);
            if (simultaneous.x<.9f || simultaneous.z!=0) throw new InvalidOperationException("Overlapping impact and cut");
            for (int i=0; i<30; i++) timeline.Advance(.1f,0,false);
            timeline.Advance(.05f,2,false);
            for (int i=0; i<6; i++) timeline.Advance(.1f,2,false);
            if (timeline.Advance(.1f,2,false).y<.9f) throw new InvalidOperationException("Sustained cue missing");
            timeline.Reset();
            if (timeline.Advance(.05f,0,false).y!=0) throw new InvalidOperationException("Stale tension after seek");

            // Verify flash detection, packed intensity scaling, and tri-source crowd fusion.
            detector.Reset();
            for (int i=0; i<32; ++i) data[i] = new Color32(20,20,20,255);
            detector.SampleDetailed(grid, out float c0, out float f0);
            for (int i=0; i<32; ++i) data[i] = new Color32(240,240,240,255);
            detector.SampleDetailed(grid, out float c1, out float f1);
            if (c0!=0 || f0!=0 || c1<.8f || f1<.8f) throw new InvalidOperationException("Flash frame detection failed");

            var softHit = new InkFrame();
            var hardHit = new InkFrame();
            for (int i=0; i<8; i++) { softHit.Advance(.1f,0,false); hardHit.Advance(.1f,0,false); }
            softHit.Advance(.05f, 1 | (96 << 8), 0f, 0f);
            hardHit.Advance(.05f, 1 | (255 << 8), 0f, 0f);
            float softPeak = softHit.Advance(.08f, 1 | (96 << 8), 0f, 0f).x;
            float hardPeak = hardHit.Advance(.08f, 1 | (255 << 8), 0f, 0f).x;
            if (!(softPeak > .30f && hardPeak > softPeak + .30f))
                throw new InvalidOperationException($"Intensity scaling mismatch soft={softPeak:F2} hard={hardPeak:F2}");

            // Moderate bass buildup + danmaku tension surge should trigger ゴゴゴ via tri-source fusion.
            var fused = new InkFrame();
            for (int i=0; i<8; i++) fused.Advance(.1f,0,false);
            var crowdTension = new DanmakuCrowdPulse(0.6f, 0.1f, 0.85f, 4f);
            int bassOnly = 70 << 24;
            fused.Advance(.05f, bassOnly, 0f, 0f, crowdTension);
            for (int i=0; i<6; i++) fused.Advance(.1f, bassOnly, 0f, 0f, crowdTension);
            if (fused.Advance(.1f, bassOnly, 0f, 0f, crowdTension).y < .5f)
                throw new InvalidOperationException("Tri-source crowd tension fusion missing");

            var chat = PreviewLayout();
            chat.AddItems(new[] {
                new DanmakuItem { Id=1,Content="前方高能",ProgressMs=100 },
                new DanmakuItem { Id=2,Content="哈哈哈",ProgressMs=110 },
                new DanmakuItem { Id=3,Content="泪目",ProgressMs=120 },
                new DanmakuItem { Id=4,Content="前方高能护体",ProgressMs=130 },
                new DanmakuItem { Id=5,Content="卧槽起飞了！",ProgressMs=140 },
                new DanmakuItem { Id=6,Content="神作太帅了",ProgressMs=150 },
                new DanmakuItem { Id=7,Content="高能预警",ProgressMs=160 }
            });
            var pulse = chat.SampleCrowdPulse(160);
            if (pulse.Tension < .7f || pulse.Hype < .3f || pulse.RawPerSec < 3f)
                throw new InvalidOperationException($"Crowd pulse probe failed T={pulse.Tension:F2} H={pulse.Hype:F2}");
            var active=chat.Step(150,.01f,true,1);
            if (active.Count!=2 || active[0].Reaction!=DanmakuReaction.Tension ||
                active[1].Reaction!=DanmakuReaction.Laugh || active[0].Side==active[1].Side)
                throw new InvalidOperationException("Speech overflow or keyword mismatch");
            chat.SetPresentation(DanmakuDisplayMode.Overlay,false);
            if (chat.ActiveCount!=0 || chat.DisplayMode!=DanmakuDisplayMode.Overlay)
                throw new InvalidOperationException("Did not restore original chat");
        }
#endif

        public void Reset()
        {
            discardPending = true;
            rolling = false;
            pendingCutStrength = pendingFlashStrength = 0f;
            clock = pollAt = sampleAt = 0;
            lastFlags = 0;
            impact = burst = rumble = lastAudioImpactAt = lastVisualPulseAt = -10f;
            impactAmp = rumbleAmp = burstAmp = 1f;
            detector.Reset();
        }

        void OnGrid(AsyncGPUReadbackRequest request)
        {
            pending = false;
            if (discardPending || !rolling) return;
            if (request.hasError) { detector.Reset(); sampleAt = clock + 1; return; }
            detector.SampleDetailed(request.GetData<Color32>(), out float c, out float f);
            pendingCutStrength = Mathf.Max(pendingCutStrength, c);
            pendingFlashStrength = Mathf.Max(pendingFlashStrength, f);
        }

        // Shared timeline for the headset and the deterministic editor preview.
        // Each sound has to subside before the next onset. No perpetual pulse.
        public Vector4 Advance(float dt, int flags, bool hardCut) =>
            Advance(dt, flags, hardCut ? 1f : 0f, 0f, default);

        public Vector4 Advance(float dt, int flags, float cutStrength, float flashStrength, DanmakuCrowdPulse crowd = default)
        {
            clock += Mathf.Clamp(dt, 0f, .1f);
            int curBits = flags & 3;
            int onset = curBits & ~lastFlags;
            lastFlags = curBits;

            int rawImp = (flags >> 8) & 0xFF;
            int rawTen = (flags >> 16) & 0xFF;
            int rawBass = (flags >> 24) & 0x7F;
            float audioImpAmp = (curBits & 1) != 0 ? (rawImp > 0 ? Mathf.Clamp(rawImp / 255f, .35f, 1f) : 1f) : 0f;
            float audioTenAmp = (curBits & 2) != 0 ? (rawTen > 0 ? Mathf.Clamp(rawTen / 255f, .45f, 1f) : 1f) : 0f;
            float bassBuildup = rawBass / 127f;

            bool hasCut = cutStrength > .05f;
            bool hasFlash = flashStrength > .35f;
            if (hasCut || hasFlash) lastVisualPulseAt = clock;
            if ((onset & 1) != 0) lastAudioImpactAt = clock;
            bool resonant = Mathf.Abs(lastAudioImpactAt - lastVisualPulseAt) <= .16f && (clock - lastAudioImpactAt) <= .16f;

            if (clock > .38f)
            {
                float impactCooldown = crowd.Hype > .5f ? 1.55f : 2.0f;
                if ((onset & 1) != 0 && clock - impact > impactCooldown)
                {
                    impact = clock;
                    impactAmp = Mathf.Clamp(audioImpAmp + (resonant ? .22f : 0f) + crowd.Hype * .14f, .42f, 1f);
                }
                else if (flashStrength >= .62f && (crowd.Hype >= .45f || crowd.Density >= .55f) && clock - impact > 2.4f)
                {
                    impact = clock;
                    impactAmp = Mathf.Clamp(flashStrength * .85f + crowd.Hype * .12f, .55f, .94f);
                }
                else if ((onset & 2) != 0 && clock - rumble > 5.0f && clock - impact > .70f)
                {
                    rumble = clock;
                    rumbleAmp = Mathf.Clamp(audioTenAmp + crowd.Tension * .22f, .50f, 1f);
                }
                else if (crowd.Tension >= .65f && (bassBuildup >= .35f || crowd.Density >= .50f) &&
                    clock - rumble > 6.5f && clock - impact > .85f)
                {
                    rumble = clock;
                    rumbleAmp = Mathf.Clamp(.55f + .35f * crowd.Tension + .10f * bassBuildup, .55f, .92f);
                }

                // If a visual flash arrives right after an audio impact, lift the active impact amplitude.
                if (resonant && clock - impact <= .18f)
                    impactAmp = Mathf.Clamp01(Mathf.Max(impactAmp, .88f + .12f * Mathf.Max(cutStrength, flashStrength)));

                float burstCooldown = hasFlash ? 1.10f : 1.45f;
                if ((hasCut || hasFlash) && clock - burst > burstCooldown && clock - impact > .55f)
                {
                    burst = clock;
                    float vis = Mathf.Max(cutStrength, flashStrength);
                    burstAmp = Mathf.Clamp(.46f + .54f * vis + .16f * crowd.Hype, .46f, 1f);
                }
            }
            return Envelope(clock - impact, clock - rumble, clock - burst, clock, impactAmp, rumbleAmp, burstAmp);
        }

        public static Vector4 Envelope(float hit, float drone, float lines, float time,
            float hitAmp = 1f, float droneAmp = 1f, float lineAmp = 1f)
        {
            float Pulse(float t,float attack,float release,float end) =>
                Mathf.SmoothStep(0,1,t/attack)*Mathf.SmoothStep(1,0,(t-release)/(end-release));
            float boom = Pulse(hit,.075f,.23f,.59f) * Mathf.Clamp01(hitAmp);
            float tone = Pulse(drone,.48f,1.17f,1.9f) * (1-boom) * Mathf.Clamp01(droneAmp);
            float streak = Pulse(lines,.045f,.09f,.30f) * (1-boom) * (1-tone) * Mathf.Clamp01(lineAmp);
            return new Vector4(boom,tone,streak,time);
        }

        internal void Tick(MaterialPropertyBlock block, MyVulkanSurfacePlugin player, bool visible,
            in EnvironmentFilmFrame frame, VenueTuning.ComicTuning comic = null)
        {
            ApplyLetterTuning(block, comic);
            if (!visible || !player || !frame.FilmLinkEnabled || !frame.HasVideo ||
                !player.IsPlaying.Value || player.resumeTransitionActive || VirtualEnvironmentManager.ScreenHiddenForTransition)
            {
                if (rolling) Reset();
                block.SetVector(Cues,Vector4.zero);
                return;
            }
            long now = player.PositionMs;
            if (!rolling || player.ManualSeekCount != seeks || player.currentTrackedPlaySessionId != session ||
                player.CurrentTrackId != track || now < position-300 || now > position+1200)
            {
                Reset();
                session = player.currentTrackedPlaySessionId;
                track = player.CurrentTrackId;
                seeks = player.ManualSeekCount;
                rolling = true;
            }
            position = now;
            int flags = lastFlags;
            if (clock >= pollAt && !noAudio && Application.platform == RuntimePlatform.Android)
            {
                pollAt = clock + .045f;
                try { flags = player.PlayerAPI?.Call<int>("pollFilmDynamics") ?? 0; }
                catch (AndroidJavaException e)
                {
                    noAudio = true;
                    flags = 0;
                    Debug.LogWarning("[InkFrame] Film audio meter unavailable: " + e.Message);
                }
            }
            var mirror = frame.UnfilteredVideo;
            if (mirror && !pending && clock >= sampleAt && SystemInfo.supportsAsyncGPUReadback)
            {
                sampleAt = clock + .033f;
                pending = true;
                discardPending = false;
                AsyncGPUReadback.Request(mirror,4,TextureFormat.RGBA32,completed);
            }
            block.SetVector(Cues, Advance(Time.unscaledDeltaTime, flags, pendingCutStrength, pendingFlashStrength, DanmakuController.ActiveCrowdPulse));
            pendingCutStrength = pendingFlashStrength = 0f;
        }
    }
}
