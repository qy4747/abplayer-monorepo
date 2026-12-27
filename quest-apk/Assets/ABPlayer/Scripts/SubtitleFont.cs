using System.Collections.Generic;
using TMPro;
using UnityEngine;

namespace ABPlayer
{
    public sealed class SubtitleFont : ScriptableObject
    {
        public Font source;
        public Font traditionalChinese;
        public Font korean;

        static readonly List<TMP_FontAsset> runtimeFaces = new();
        static readonly List<Material> runtimeMaterials = new();
        static readonly Dictionary<TMP_FontAsset, TMP_FontAsset> loungeFaces = new();
        static TMP_FontAsset loungeFallback;
        static List<TMP_FontAsset> authoredFallbacks;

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
                AddFace(TMP_FontAsset.CreateFontAsset(face, 64, 8,
                    UnityEngine.TextCore.LowLevel.GlyphRenderMode.SDFAA, 1024, 1024, AtlasPopulationMode.Dynamic, true), face.name);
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
                string path = "/system/fonts/" + file;
                if (System.IO.File.Exists(path))
                    AddFace(TMP_FontAsset.CreateFontAsset(path, index, 64, 8,
                        UnityEngine.TextCore.LowLevel.GlyphRenderMode.SDFAA, 1024, 1024), file);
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

#if UNITY_EDITOR
        public static void CheckCatalogFallback()
        {
            var root = new GameObject("Catalog glyph check", typeof(Canvas), typeof(UnityEngine.UI.RectMask2D));
            try
            {
                Install();
                root.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
                var label = Instantiate(CatalogAppearance.Active.cardTemplate.Title, root.transform, false);
                CatalogCard.ConfigureLabel(label);
                label.overflowMode = TextOverflowModes.Overflow;
                label.gameObject.SetActive(true);
                const string sample = "A暴雪粉丝融宗爽帅鸣潮宵";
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
