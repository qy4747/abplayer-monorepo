using System;
using TMPro;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace ABPlayer
{
    /// <summary>Everything a world may react to in one frame, in the recentred stage's space.</summary>
    internal struct MusicFrame
    {
        public float dt, fade;
        public bool playing, passthrough;
        /// <summary>False when the lyric is shown elsewhere and the world should keep its own space empty.</summary>
        public bool words;
        public long positionMs, durationMs;
        public long lyricPositionMs;
        public bool hasLyricPosition;
        public int audioLatencyMs;
        public long AudiblePositionMs => Math.Max(0L, positionMs - Math.Max(0, audioLatencyMs));
        public long LyricClockMs => hasLyricPosition ? Math.Max(0L, lyricPositionMs) : positionMs;
        public int lineIndex;
        public float bass, beat;
        public bool hasLine, hasDepartingLine;
        public Color a, b, c;
        /// <summary>Palm positions in stage space. W fades in while the hand is tracked.</summary>
        public Vector4 leftHand, rightHand;
        public Vector3 leftEye, rightEye;
        /// <summary>Pre-scanned whole-song score when available (null on live-spectrum fallback).</summary>
        public MusicScore score;
        /// <summary>Per-frame beat/bar/section/drop snapshot computed from <see cref="score"/>.</summary>
        public ScoreMoment moment;
    }

    internal abstract class MusicWorld
    {
        protected Transform root;

        public void Create(Transform parent)
        {
            root = new GameObject(GetType().Name).transform;
            root.SetParent(parent, false);
            Build();
        }

        protected abstract void Build();
        public abstract void Tick(in MusicFrame frame, MusicDirector director, float time);
        public virtual void Restart() { }
        public virtual void Release() => Discard(root ? root.gameObject : null);

        protected static Material Load(string shader)
        {
            var found = Resources.Load<Shader>("Shaders/MusicWorlds/" + shader);
            return new Material(found ? found : Shader.Find("Unlit/Color")) { hideFlags = HideFlags.HideAndDontSave };
        }

        protected Transform Attach(string name, Mesh mesh, Material material)
        {
            var go = new GameObject(name, typeof(MeshFilter), typeof(MeshRenderer));
            go.transform.SetParent(root, false);
            go.GetComponent<MeshFilter>().sharedMesh = mesh;
            var renderer = go.GetComponent<MeshRenderer>();
            renderer.sharedMaterial = material;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            renderer.lightProbeUsage = LightProbeUsage.Off;
            renderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
            return go.transform;
        }

        /// <summary>An inward-facing sphere. Worlds shade it by view direction, so its radius is arbitrary.</summary>
        protected static Mesh Shell(float radius, int columns = 48, int rows = 24)
        {
            var vertices = new Vector3[(columns + 1) * (rows + 1)];
            var triangles = new int[columns * rows * 6];
            for (int y = 0, i = 0; y <= rows; y++)
            for (int x = 0; x <= columns; x++, i++)
            {
                float a = x * Mathf.PI * 2 / columns, e = y * Mathf.PI / rows;
                vertices[i] = new Vector3(Mathf.Sin(e) * Mathf.Sin(a), Mathf.Cos(e), Mathf.Sin(e) * Mathf.Cos(a)) * radius;
            }
            for (int y = 0, i = 0; y < rows; y++)
            for (int x = 0; x < columns; x++)
            {
                int v = y * (columns + 1) + x;
                triangles[i++] = v; triangles[i++] = v + 1; triangles[i++] = v + columns + 1;
                triangles[i++] = v + 1; triangles[i++] = v + columns + 2; triangles[i++] = v + columns + 1;
            }
            return Finish(new Mesh { name = "Shell", vertices = vertices, triangles = triangles });
        }

        /// <summary>Camera-facing quads. Position and motion are resolved in the vertex shader from the seed.</summary>
        protected static Mesh Points(int count, Func<int, (Vector3 seed, Vector4 data)> seed)
        {
            var vertices = new Vector3[count * 4];
            var corners = new Vector2[count * 4];
            var data = new Vector4[count * 4];
            var triangles = new int[count * 6];
            for (int i = 0; i < count; i++)
            {
                var (position, extra) = seed(i);
                int v = i * 4, t = i * 6;
                for (int q = 0; q < 4; q++) { vertices[v + q] = position; data[v + q] = extra; }
                corners[v] = new Vector2(-1, -1); corners[v + 1] = new Vector2(1, -1);
                corners[v + 2] = new Vector2(1, 1); corners[v + 3] = new Vector2(-1, 1);
                triangles[t] = triangles[t + 3] = v;
                triangles[t + 1] = v + 1;
                triangles[t + 2] = triangles[t + 4] = v + 2;
                triangles[t + 5] = v + 3;
            }
            var mesh = new Mesh { name = "Points", indexFormat = IndexFormat.UInt32, vertices = vertices };
            mesh.SetUVs(0, corners);
            mesh.SetUVs(1, data);
            mesh.triangles = triangles;
            return Finish(mesh);
        }

        // Vertex shaders move everything, so the authored bounds are meaningless for culling.
        protected static Mesh Finish(Mesh mesh)
        {
            mesh.hideFlags = HideFlags.HideAndDontSave;
            mesh.bounds = new Bounds(Vector3.zero, Vector3.one * 400);
            mesh.UploadMeshData(true);
            return mesh;
        }

        internal static void Discard(Object target)
        {
            if (!target) return;
            if (Application.isPlaying) Object.Destroy(target);
            else Object.DestroyImmediate(target);
        }
    }

    /// <summary>
    /// Runs one world at a time and feeds it the song: a scrolling spectrogram, the current
    /// and outgoing lyric plates, the director's arc and the listener's hands.
    /// </summary>
    internal sealed class MusicWorldRig
    {
        const int Bands = LoungeStageRules.SpectrumBands, History = 128;
        const float HistoryRate = 30;
        /// <summary>How long a title or a last line stays once nothing follows it.</summary>
        const float TitleSeconds = 14, LineSeconds = 11;

        static readonly int Audio = Shader.PropertyToID("_MW_Audio");
        static readonly int Story = Shader.PropertyToID("_MW_Story");
        static readonly int Clock = Shader.PropertyToID("_MW_Clock");
        static readonly int Line = Shader.PropertyToID("_MW_Line");
        static readonly int ShellAge = Shader.PropertyToID("_MW_ShellAge");
        static readonly int ShellPower = Shader.PropertyToID("_MW_ShellPower");
        static readonly int ColorA = Shader.PropertyToID("_MW_ColorA");
        static readonly int ColorB = Shader.PropertyToID("_MW_ColorB");
        static readonly int ColorC = Shader.PropertyToID("_MW_ColorC");
        static readonly int Hist = Shader.PropertyToID("_MW_Hist");
        static readonly int Plate = Shader.PropertyToID("_MW_Plate");
        static readonly int PlateOld = Shader.PropertyToID("_MW_PlateOld");
        static readonly int Extent = Shader.PropertyToID("_MW_Extent");
        static readonly int ExtentOld = Shader.PropertyToID("_MW_ExtentOld");
        static readonly int HandL = Shader.PropertyToID("_MW_HandL");
        static readonly int HandR = Shader.PropertyToID("_MW_HandR");
        static readonly int ScoreVec = Shader.PropertyToID("_MW_Score");
        static readonly int ScoreBands = Shader.PropertyToID("_MW_ScoreBands");
        static readonly int DrumsVec = Shader.PropertyToID("_MW_Drums");
        static readonly int HarmonyVec = Shader.PropertyToID("_MW_Harmony");

        public readonly MusicDirector Director = new();
        readonly SpectrumContrast contrast = new();
        readonly Transform parent;
        readonly Texture2D history;
        // Absolute (tilt-compensated) band levels on the same clock. The contrast history above goes
        // dark on any steady passage, which is right for accents but leaves a drawn spectrum empty.
        readonly Texture2D levels;
        readonly Color32[] levelRow = new Color32[Bands];
        static readonly int LevelHist = Shader.PropertyToID("_MW_Level");
        readonly Color32[] row = new Color32[Bands];
        readonly TMP_FontAsset font;
        TMP_FontAsset serif, system;
        LyricPlate current, outgoing;
        MusicWorld world;
        MusicStageTheme theme;
        float time, historyClock, lineAge = 99, titleAge;
        int historyRow = -1, lineIndex = -2;
        long lastPosition = -1;
        bool spoken;
        object boundLyrics;
        MusicScore boundScore;

        public MusicWorldRig(Transform parent, TMP_FontAsset font)
        {
            this.parent = parent;
            this.font = font;
            history = new Texture2D(Bands, History, TextureFormat.RGBA32, false, true)
            {
                name = "Sound history", filterMode = FilterMode.Bilinear, hideFlags = HideFlags.HideAndDontSave,
                wrapModeU = TextureWrapMode.Clamp, wrapModeV = TextureWrapMode.Repeat
            };
            history.SetPixels32(new Color32[Bands * History]);
            history.Apply(false);
            levels = new Texture2D(Bands, History, TextureFormat.RGBA32, false, true)
            {
                name = "Level history", filterMode = FilterMode.Bilinear, hideFlags = HideFlags.HideAndDontSave,
                wrapModeU = TextureWrapMode.Clamp, wrapModeV = TextureWrapMode.Repeat
            };
            levels.SetPixels32(new Color32[Bands * History]);
            levels.Apply(false);
        }

        public bool Active => world != null;

        public void Select(MusicStageTheme choice)
        {
            if (world != null && theme == choice) return;
            Close();
            theme = choice;
            world = choice switch
            {
                MusicStageTheme.EventHorizon => new EventHorizonWorld(),
                MusicStageTheme.CutLight => new CutLightWorld(),
                MusicStageTheme.LightForest => new LightForestWorld(),
                MusicStageTheme.WhaleSong => new WhaleSongWorld(),
                MusicStageTheme.Bloom => new BloomWorld(),
                _ => throw new ArgumentOutOfRangeException(nameof(choice))
            };
            world.Create(parent);
            var shader = Resources.Load<Shader>("Shaders/MusicWorlds/LyricPlate");
            serif ??= Typeface();
            current ??= new LyricPlate(parent, serif ? serif : font, shader);
            outgoing ??= new LyricPlate(parent, serif ? serif : font, shader);
            lineIndex = -2;
        }

        // Lyrics become architecture here, metres tall, so they get a display face with a finer SDF
        // than the interface uses. Anything it lacks comes from the interface font and its fallbacks.
        TMP_FontAsset Typeface()
        {
            var face = Resources.Load<Font>("MusicWorldSerif");
            if (!face) return null;
            var made = TMP_FontAsset.CreateFontAsset(face, 64, 8, UnityEngine.TextCore.LowLevel.GlyphRenderMode.SDFAA,
                2048, 2048, AtlasPopulationMode.Dynamic, true);
            if (!made) return null;
            made.name = "Music world serif";
            made.hideFlags = HideFlags.HideAndDontSave;
            system = SystemSerif();
            made.fallbackFontAssetTable = new System.Collections.Generic.List<TMP_FontAsset>();
            if (system) made.fallbackFontAssetTable.Add(system);
            if (font) made.fallbackFontAssetTable.Add(font);
            return made;
        }

        // The bundled faces have no Hangul and few rare ideographs. Both Quest and PICO ship this
        // collection, whose third face uses the simplified Chinese forms.
        static TMP_FontAsset SystemSerif()
        {
            bool device = Application.platform == RuntimePlatform.Android;
            string path = device ? "/system/fonts/NotoSerifCJK-Regular.ttc" : "C:/Windows/Fonts/malgun.ttf";
            if (!System.IO.File.Exists(path)) return null;
            var made = TMP_FontAsset.CreateFontAsset(path, device ? 2 : 0, 64, 8, UnityEngine.TextCore.LowLevel.GlyphRenderMode.SDFAA, 2048, 2048);
            if (made) made.hideFlags = HideFlags.HideAndDontSave;
            return made;
        }

        public void Close()
        {
            world?.Release();
            world = null;
        }

        /// <summary>Forget the previous song. The world itself keeps running.</summary>
        public void Restart()
        {
            world?.Restart();
            Director.Reset();
            Director.SetScore(null);
            Director.SetLyrics(null);
            contrast.Reset();
            lastPosition = -1;
            boundLyrics = null;
            boundScore = null;
            lineIndex = -2;
        }

        public void Tick(in MusicFrame frame, float[] spectrum, LoungeLyrics lyrics, string title, string artist, MusicScore score = null)
        {
            if (world == null) return;
            float dt = frame.playing ? frame.dt : 0;
            time += dt;
            if (!ReferenceEquals(score, boundScore))
            {
                Director.SetScore(score);
                boundScore = score;
            }
            if (!ReferenceEquals(lyrics, boundLyrics) || lineIndex == -2)
            {
                if (!ReferenceEquals(lyrics, boundLyrics)) Director.SetLyrics(lyrics?.Lines, title, lyrics?.ChorusHints);
                boundLyrics = lyrics;
                lineIndex = -2;
            }
            long clockMs = frame.AudiblePositionMs;
            // The arc follows absolute loudness (or pre-scanned score when available). Everything visible follows the stretched bands.
            Director.Step(clockMs, spectrum[LoungeStageRules.BassIndex], spectrum[LoungeStageRules.MidIndex],
                spectrum[LoungeStageRules.HighIndex], spectrum[LoungeStageRules.BeatIndex], dt);
            if (theme == MusicStageTheme.Bloom &&
                (lastPosition < 0 || frame.positionMs < lastPosition-350 || frame.positionMs > lastPosition+1500))
            {
                if (lastPosition >= 0) contrast.Reset();
                historyClock = 0;
                historyRow = -1;
            }
            lastPosition = theme == MusicStageTheme.Bloom ? clockMs : -1;
            contrast.Step(spectrum, dt, Director.Moment);
            var heard = contrast.Values;
            float bass = heard[LoungeStageRules.BassIndex], mid = heard[LoungeStageRules.MidIndex];
            float high = heard[LoungeStageRules.HighIndex], beat = heard[LoungeStageRules.BeatIndex];
            Record(heard, spectrum, dt);

            long lyricPos = frame.LyricClockMs;
            int index = lyrics?.IndexAt(lyricPos) ?? -1;
            var lines = lyrics?.Lines;
            bool timed = index >= 0 && lines != null && index < lines.Count;
            titleAge = lineIndex == -1 && index == -1 ? titleAge + dt : 0;
            float held = timed ? (lyricPos - lines[index].ms) * .001f : titleAge;
            float stay = timed ? LineSeconds : TitleSeconds;
            // Long instrumental passages leave the space empty. The words depart as if a line followed.
            bool words = frame.words && held < stay;
            if (index != lineIndex || spoken != words)
            {
                bool departs = frame.words && lineIndex >= -1 && (index == lineIndex + 1 || index == lineIndex && !words);
                (current, outgoing) = (outgoing, current);
                if (!departs) outgoing.Write("", "");
                if (!words) current.Write("", "");
                else current.Write(timed ? lines[index].text : title, timed ? lines[index].translation : artist);
                spoken = words;
                lineAge = 0;
                lineIndex = index;
            }
            lineAge += dt;
            float progress = timed ? LoungeStageRules.ComputeLyricLineProgress(lines, index, lyricPos, frame.durationMs) : 0;
            float left = 99;
            if (lines != null && index + 1 < lines.Count && index + 1 >= 0) left = (lines[index + 1].ms - lyricPos) * .001f;
            if (words) left = Mathf.Min(left, stay - held);

            Shader.SetGlobalVector(Audio, new Vector4(bass, mid, high, beat));
            Shader.SetGlobalVector(Story, new Vector4(Director.Chorus, Director.Build, Director.DropAge, frame.fade));
            Shader.SetGlobalVector(Clock, new Vector4(time, historyClock * HistoryRate - 1, HistoryRate, 1f / History));
            Shader.SetGlobalVector(Line, new Vector4(lineAge, progress, left, frame.passthrough ? 1 : 0));
            Shader.SetGlobalVector(ShellAge, Pack(Director.ShellAge));
            Shader.SetGlobalVector(ShellPower, Pack(Director.ShellPower));
            Shader.SetGlobalVector(ColorA, frame.a.linear);
            Shader.SetGlobalVector(ColorB, frame.b.linear);
            Shader.SetGlobalVector(ColorC, frame.c.linear);
            Shader.SetGlobalVector(HandL, frame.leftHand);
            Shader.SetGlobalVector(HandR, frame.rightHand);
            var moment = Director.Moment;
            if (moment.Valid)
            {
                float dropHint = moment.SecondsToNextDrop < MusicDirector.BuildSeconds
                    ? Mathf.Clamp01(1f - moment.SecondsToNextDrop / MusicDirector.BuildSeconds)
                    : 0f;
                Shader.SetGlobalVector(ScoreVec, new Vector4(moment.BeatPhase, moment.BarPhase, moment.Sample.Energy, dropHint));
                Shader.SetGlobalVector(ScoreBands, new Vector4(moment.Sample.Bass, moment.Sample.Mid, moment.Sample.High, Director.Melody));
                Shader.SetGlobalVector(DrumsVec, new Vector4(Director.Kick, Director.Snare, Director.HiHat, Director.DownbeatPulse));
                Shader.SetGlobalVector(HarmonyVec, new Vector4(Director.ChordChange, Director.ChordHue, Director.Melody, moment.BeatPulse));
            }
            else
            {
                Shader.SetGlobalVector(ScoreVec, new Vector4(0f, 0f, Mathf.Clamp01(0.4f * bass + 0.42f * mid + 0.18f * high), Director.Build));
                Shader.SetGlobalVector(ScoreBands, new Vector4(bass, mid, high, contrast.Contour));
                Shader.SetGlobalVector(DrumsVec, new Vector4(Director.Kick, Director.Snare, Director.HiHat, beat * bass));
                Shader.SetGlobalVector(HarmonyVec, new Vector4(Director.ChordChange, Director.ChordHue, contrast.Contour, beat));
            }
            Shader.SetGlobalTexture(Hist, history);
            Shader.SetGlobalTexture(LevelHist, levels);
            Shader.SetGlobalTexture(Plate, current.Texture);
            Shader.SetGlobalTexture(PlateOld, outgoing.Texture);
            Shader.SetGlobalVector(Extent, current.Extent);
            Shader.SetGlobalVector(ExtentOld, outgoing.Extent);
            var cue = frame;
            cue.score = Director.Score;
            cue.moment = moment;
            cue.lineIndex = index;
            cue.bass = spectrum[LoungeStageRules.BassIndex];
            cue.beat = beat;
            cue.hasLine = current.Extent.z > 0;
            cue.hasDepartingLine = outgoing.Extent.z > 0 && lineAge < 2.1f;
            world.Tick(cue, Director, time);
        }

        static Vector4 Pack(float[] v) => new(v[0], v[1], v[2], v[3]);

        void Record(float[] spectrum, float[] raw, float dt)
        {
            historyClock += dt;
            int target = Mathf.FloorToInt(historyClock * HistoryRate);
            if (target <= historyRow) return;
            // Keep the red channel for band queries and carry the phrase in the same history sample.
            Color32 sample = new Color(0, contrast.Contour, contrast.Phrase, contrast.Accent);
            for (int i = 0; i < Bands; i++)
            {
                sample.r = (byte)Mathf.RoundToInt(Mathf.Clamp01(spectrum[i]) * 255);
                row[i] = sample;
            }
            for (int i = 0; i < Bands; i++)
            {
                // Treble carries far less energy than bass; lift it so a flat-sounding mix draws flat.
                byte lv = (byte)Mathf.RoundToInt(Mathf.Clamp01(raw[i] * (.85f + .75f * i / (Bands - 1f))) * 255);
                levelRow[i] = new Color32(lv, lv, lv, 255);
            }
            for (int r = Mathf.Max(historyRow + 1, target - History + 1); r <= target; r++)
            {
                history.SetPixels32(0, r % History, Bands, 1, row);
                levels.SetPixels32(0, r % History, Bands, 1, levelRow);
            }
            history.Apply(false);
            levels.Apply(false);
            historyRow = target;
        }

        public void Release()
        {
            Close();
            current?.Release();
            outgoing?.Release();
            current = outgoing = null;
            foreach (var face in new[] { serif, system })
            {
                if (!face) continue;
                foreach (var atlas in face.atlasTextures) MusicWorld.Discard(atlas);
                MusicWorld.Discard(face.material);
                MusicWorld.Discard(face);
            }
            MusicWorld.Discard(history);
            MusicWorld.Discard(levels);
        }
    }
}
