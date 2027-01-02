using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.TextCore.LowLevel;

namespace ABPlayer
{
    public sealed class SubtitleFont : ScriptableObject
    {
        sealed class EmptyFontAssetWarningFilter : ILogHandler
        {
            readonly ILogHandler inner;

            public EmptyFontAssetWarningFilter(ILogHandler inner) => this.inner = inner;

            public void LogFormat(LogType logType, Object context, string format, params object[] args)
            {
                // TMP_FontAsset.CreateFontAsset(string, ...) invokes CreateFontAssetInstance(null, ...)
                // before assigning m_SourceFontFilePath, emitting a premature warning for "[]" on every
                // valid OS font path (e.g. NotoSansCJK-Regular.ttc and NotoSansSymbols-Regular-Subsetted*.ttf
                // on PICO Android 16) when TMP_Settings.warningsDisabled is enabled.
                if (logType == LogType.Warning)
                {
                    string msg = args is { Length: > 0 } && format == "{0}" ? args[0] as string : format;
                    if (msg == "Unable to load font face for [] font asset.")
                        return;
                }
                inner?.LogFormat(logType, context, format, args);
            }

            public void LogException(System.Exception exception, Object context) =>
                inner?.LogException(exception, context);
        }
        public Font source;
        public Font traditionalChinese;
        public Font korean;

        static readonly List<TMP_FontAsset> runtimeFaces = new();
        static readonly List<Material> runtimeMaterials = new();
        static readonly Dictionary<TMP_FontAsset, TMP_FontAsset> loungeFaces = new();
        static TMP_FontAsset loungeFallback;
        static List<TMP_FontAsset> authoredFallbacks;

#if ABPLAYER_PICO
        static TMP_FontAsset catalogExtension;

        // TMP otherwise rasterizes one missing glyph at a time inside the first canvas draw.
        internal static void PrepareCatalogGlyphs(List<CatalogMedia> items, int first, int end, int keepStart, int keepEnd)
        {
            if (!catalogExtension || authoredFallbacks == null || authoredFallbacks.Count != 1) return;
            var baked = authoredFallbacks[0];
            if (!baked) return;
            System.Text.StringBuilder missing = null;
            for (int i = first; i < end && i < items.Count; i++)
            {
                if (i >= keepStart && i < keepEnd) continue;
                Collect(items[i].Title);
                Collect(items[i].Author);
            }
            if (missing == null) return;
#if ABPLAYER_FIELD_DEBUG
            using var stage = new FieldDebug.PicoFieldTrace.Stage("catalog.glyphs", always: true);
#endif
            catalogExtension.TryAddCharacters(missing.ToString());

            void Collect(string text)
            {
                if (string.IsNullOrEmpty(text)) return;
                // Bound work on long titles. Normal TMP fallback still handles the rest of the text.
                for (int j = 0; j < text.Length && j < 128; j++)
                {
                    if (missing?.Length >= 256) break;
                    char c = text[j];
                    if (c < '\u4e00' || c > '\u9fff' || baked.HasCharacter(c) || catalogExtension.HasCharacter(c)) continue;
                    (missing ??= new System.Text.StringBuilder(128)).Append(c);
                }
            }
        }
#endif

        // Keep the card's original Latin and 64pt CJK faces ahead of the extra baked glyphs.
        internal static TMP_FontAsset ForLoungeList(TMP_FontAsset original)
        {
            if (!original || !loungeFallback || original.atlasPopulationMode != AtlasPopulationMode.Static) return original;
            if (loungeFaces.TryGetValue(original, out var face)) return face;
            face = Instantiate(original);
            face.hideFlags = HideFlags.DontSave;
            face.fallbackFontAssetTable ??= new List<TMP_FontAsset>();
            face.fallbackFontAssetTable.Add(loungeFallback);
            face.ReadFontAssetDefinition();
            loungeFaces.Add(original, face);
            runtimeFaces.Add(face);
            return face;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Install()
        {
            Restore();
            var config = Resources.Load<SubtitleFont>("SubtitleFont");
            if (!config) return;
            authoredFallbacks = TMP_Settings.fallbackFontAssets;
            var runtime = authoredFallbacks != null ? new List<TMP_FontAsset>(authoredFallbacks) : new List<TMP_FontAsset>();

            // The 30pt atlas is for scrolling titles only. Keep it out of global subtitle fallback.
            var bakedCjk = Resources.Load<TMP_FontAsset>("DanmakuFont");
            if (bakedCjk && bakedCjk.material)
            {
                var staticUi = Object.Instantiate(bakedCjk);
                staticUi.name = "DanmakuFont (UI static fallback)";
                staticUi.hideFlags = HideFlags.DontSave;
                staticUi.atlasPopulationMode = AtlasPopulationMode.Static;
                staticUi.boldStyle = 0.55f;
                var cleanMat = new Material(bakedCjk.material)
                {
                    name = "DanmakuFont UI Clean Material",
                    hideFlags = HideFlags.DontSave
                };
                cleanMat.DisableKeyword("OUTLINE_ON");
                cleanMat.DisableKeyword("UNDERLAY_ON");
                cleanMat.SetFloat("_OutlineWidth", 0f);
                cleanMat.SetFloat("_OutlineSoftness", 0f);
                cleanMat.SetFloat("_FaceDilate", 0f);
                cleanMat.SetFloat("_WeightBold", 0.55f);
                staticUi.material = cleanMat;
                staticUi.ReadFontAssetDefinition();
                loungeFallback = staticUi;
                runtimeFaces.Add(staticUi);
                runtimeMaterials.Add(cleanMat);
            }

            var primaryFace = Resources.Load<Font>("CatalogChinese");
            foreach (var face in new[] { primaryFace, config.source != primaryFace ? config.source : null })
            {
                if (!face || runtime.Exists(f => f && f.sourceFontFile == face)) continue;
                var extension = TMP_FontAsset.CreateFontAsset(face, 64, 8,
                    UnityEngine.TextCore.LowLevel.GlyphRenderMode.SDFAA, 1024, 1024, AtlasPopulationMode.Dynamic, true);
                AddFace(extension, face.name);
#if ABPLAYER_PICO
                if (face == primaryFace) catalogExtension = extension;
#endif
            }
            if (Application.platform == RuntimePlatform.Android)
            {
                // Keep the bundled glyphs first. Face 2 uses the simplified Chinese forms.
                AddSystemFont("NotoSansCJK-Regular.ttc", 2);
                AddSystemFont("NotoSansSymbols-Regular-Subsetted.ttf");
                AddSystemFont("NotoSansSymbols-Regular-Subsetted2.ttf");
                AddSystemFont("NotoSansSymbols-Regular.ttf");
                AddSystemFont("NotoSansSymbols2-Regular.ttf");
            }
            TMP_Settings.fallbackFontAssets = runtime;
            Application.quitting -= Restore;
            Application.quitting += Restore;

            void AddSystemFont(string file, int index = 0)
            {
                AddFace(TryCreateSystemFontAsset("/system/fonts/" + file, file, index), file);
            }

            void AddFace(TMP_FontAsset extension, string name)
            {
                if (!extension) return;
                extension.name = name + " (runtime)";
                extension.boldStyle = 0.55f;
                extension.hideFlags = HideFlags.DontSave;
                if (extension.material)
                {
                    extension.material.SetFloat("_WeightBold", 0.55f);
                    extension.material.hideFlags = HideFlags.DontSave;
                }
                if (extension.atlasTextures != null)
                {
                    foreach (var tex in extension.atlasTextures)
                        if (tex) tex.hideFlags = HideFlags.DontSave;
                }
                runtime.Add(extension);
                runtimeFaces.Add(extension);
            }
        }

        internal static TMP_FontAsset TryCreateSystemFontAsset(string path, string name, int index = 0)
        {
            if (string.IsNullOrEmpty(path) || index < 0) return null;
            try
            {
                var info = new System.IO.FileInfo(path);
                if (!info.Exists || info.Length <= 0) return null;
                if (FontEngine.LoadFontFace(path, 64, index) != FontEngineError.Success)
                    return null;
                if (FontEngine.GetFaceInfo().pointSize <= 0)
                    return null;
            }
            catch (System.Exception)
            {
                return null;
            }

            var logger = Debug.unityLogger;
            var previousHandler = logger.logHandler;
            TMP_FontAsset asset = null;
            try
            {
                logger.logHandler = new EmptyFontAssetWarningFilter(previousHandler);
                asset = TMP_FontAsset.CreateFontAsset(
                    path, index, 64, 8, GlyphRenderMode.SDFAA, 1024, 1024);
            }
            catch (System.Exception)
            {
                if (asset) DestroyTemp(asset);
                return null;
            }
            finally
            {
                logger.logHandler = previousHandler;
            }

            if (!asset) return null;

            asset.name = name + " (runtime)";
            bool faceFailed = false;
            void OnLog(string condition, string stackTrace, LogType type)
            {
                if (type is LogType.Warning or LogType.Error or LogType.Exception &&
                    condition != null && condition.Contains("Unable to load font face"))
                    faceFailed = true;
            }
            Application.logMessageReceived += OnLog;
            try
            {
                asset.ReadFontAssetDefinition();
            }
            catch (System.Exception)
            {
                faceFailed = true;
            }
            finally
            {
                Application.logMessageReceived -= OnLog;
            }

            if (faceFailed || asset.faceInfo.pointSize <= 0)
            {
                DestroyTemp(asset);
                return null;
            }
            return asset;
        }

#if UNITY_EDITOR
        public static void CheckCatalogFallback()
        {
            var root = new GameObject("Catalog glyph check", typeof(Canvas), typeof(UnityEngine.UI.RectMask2D));
            TMP_FontAsset osTtf = null;
            TMP_FontAsset osTtc = null;
            try
            {
                int fontFaceWarnings = 0;
                void CountFontFaceWarnings(string condition, string stackTrace, LogType type)
                {
                    if (condition != null && condition.Contains("Unable to load font face"))
                        fontFaceWarnings++;
                }
                Application.logMessageReceived += CountFontFaceWarnings;
                try
                {
                    if (TryCreateSystemFontAsset("C:/Windows/Fonts/__missing_abp_font__.ttf", "missing", 0) != null)
                        throw new System.InvalidOperationException("Missing OS font path was not filtered");
                    if (System.IO.File.Exists("C:/Windows/Fonts/arial.ttf"))
                    {
                        if (TryCreateSystemFontAsset("C:/Windows/Fonts/arial.ttf", "arial.ttf", 99) != null)
                            throw new System.InvalidOperationException("Out-of-range OS font face index was not filtered");
                        osTtf = TryCreateSystemFontAsset("C:/Windows/Fonts/arial.ttf", "arial.ttf", 0);
                        if (!osTtf || !osTtf.HasCharacter('A', false, true))
                            throw new System.InvalidOperationException("Valid OS TTF fallback failed dynamic glyph lookup");
                    }
                    if (System.IO.File.Exists("C:/Windows/Fonts/msyh.ttc"))
                    {
                        osTtc = TryCreateSystemFontAsset("C:/Windows/Fonts/msyh.ttc", "msyh.ttc", 1);
                        if (!osTtc || !osTtc.HasCharacter('中', false, true))
                            throw new System.InvalidOperationException("Valid OS TTC face fallback failed dynamic glyph lookup");
                    }
                }
                finally
                {
                    Application.logMessageReceived -= CountFontFaceWarnings;
                }
                if (fontFaceWarnings != 0)
                    throw new System.InvalidOperationException($"Unexpected font face load warnings ({fontFaceWarnings})");

                Install();
#if ABPLAYER_PICO
                var cards = new List<CatalogMedia> {
                    new() { Title = "湖" }, new() { Title = "设置暴雪", Author = "石桥" }, new() { Title = "溪" }
                };
                PrepareCatalogGlyphs(cards, 0, 2, 0, 1);
                if (!catalogExtension || !catalogExtension.HasCharacters("暴雪石桥") ||
                    catalogExtension.HasCharacter('设') || catalogExtension.HasCharacter('湖') || catalogExtension.HasCharacter('溪'))
                    throw new System.InvalidOperationException("PICO catalog must batch only missing title and author glyphs entering the grid");
#endif
                root.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
                var label = Instantiate(CatalogAppearance.Active.cardTemplate.Title, root.transform, false);
                CatalogCard.ConfigureLabel(label);
                label.overflowMode = TextOverflowModes.Overflow;
                label.gameObject.SetActive(true);
                const string sample = "A暴雪粉丝融宗爽帅鸣潮宵上章下章教育";
                label.canvasRenderer.cull = true;
                label.text = sample;
                label.ForceMeshUpdate();
                for (int i = 0; i < sample.Length; ++i)
                    if (i >= label.textInfo.characterCount || label.textInfo.characterInfo[i].textElement.unicode != sample[i])
                        throw new System.InvalidOperationException("Missing catalog glyph " + sample[i]);
                var children = label.GetComponentsInChildren<TMP_SubMeshUI>();
                if (children.Length == 0 || System.Array.Exists(children, sub => !sub.canvasRenderer.cull))
                    throw new System.InvalidOperationException("Offscreen catalog fallback is visible");
                label.canvasRenderer.cull = false;
                root.GetComponent<UnityEngine.UI.RectMask2D>().PerformClipping();
                label.text = sample + "设置";
                label.ForceMeshUpdate();
                foreach (var sub in label.GetComponentsInChildren<TMP_SubMeshUI>())
                    if (sub.canvasRenderer.cull || !sub.canvasRenderer.hasRectClipping)
                        throw new System.InvalidOperationException("Reused catalog fallback did not inherit the mask");
            }
            finally
            {
                DestroyTemp(osTtf);
                DestroyTemp(osTtc);
                DestroyImmediate(root);
                Restore();
            }
        }
#endif

        static void DestroyTemp(Object obj)
        {
            if (!obj) return;
            if (Application.isPlaying) Destroy(obj); else DestroyImmediate(obj);
        }

        static void Restore()
        {
#if ABPLAYER_PICO
            catalogExtension = null;
#endif
            Application.quitting -= Restore;
            if (authoredFallbacks != null)
            {
                TMP_Settings.fallbackFontAssets = authoredFallbacks;
                authoredFallbacks = null;
            }
            foreach (var mat in runtimeMaterials)
            {
                if (mat) DestroyTemp(mat);
            }
            runtimeMaterials.Clear();
            loungeFaces.Clear();
            loungeFallback = null;
            foreach (var face in runtimeFaces)
            {
                if (!face) continue;
                // TMP destroys the atlas and material on teardown, so detach assets borrowed by static clones.
                if (face.atlasPopulationMode == AtlasPopulationMode.Static)
                {
                    face.atlasTextures = null;
                    face.material = null;
                }
                DestroyTemp(face);
            }
            runtimeFaces.Clear();
        }
    }
}
