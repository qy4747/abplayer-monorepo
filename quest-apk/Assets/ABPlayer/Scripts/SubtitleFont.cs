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
                var extension = TMP_FontAsset.CreateFontAsset(face, 64, 8,
                    UnityEngine.TextCore.LowLevel.GlyphRenderMode.SDFAA, 1024, 1024, AtlasPopulationMode.Dynamic, true);
                if (!extension) continue;
                extension.name = face.name + " (runtime)";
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
            TMP_Settings.fallbackFontAssets = runtime;
            Application.quitting -= Restore;
            Application.quitting += Restore;
        }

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
                // Only destroy dynamically created atlas textures (never DanmakuFont's shared baked asset atlas).
                if (face.atlasPopulationMode == AtlasPopulationMode.Dynamic && face.atlasTextures != null)
                {
                    foreach (var tex in face.atlasTextures) DestroyTemp(tex);
                }
                if (face.atlasPopulationMode == AtlasPopulationMode.Dynamic)
                    DestroyTemp(face.material);
                DestroyTemp(face);
            }
            runtimeFaces.Clear();
        }
    }
}
