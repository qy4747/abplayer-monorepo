using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using TMPro;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace ABPlayer.Editor
{
internal static class AssetVerifier
{
    const string Root = "Assets/ABPlayer/";
    const string Old = "Assets/Extracted/";
    const string ResourcesRoot = "Assets/Resources/";
    const string TmpResources = "Assets/TextMesh Pro/Resources/";
    const string RenderTargets = Root + "Rendering/RenderTextures/";
    const string Core = "Packages/com.meta.xr.sdk.core/";
    const string Interaction = "Packages/com.meta.xr.sdk.interaction/";
    static T Get<T>(string path) where T : Object =>
        AssetDatabase.LoadAssetAtPath<T>(path) ?? throw new InvalidDataException($"Missing {typeof(T).Name}: {path}");
    static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException(message);
    }
    static (string, long) Key(Object obj)
    {
        Require(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(obj, out string guid, out long id),
            "No persistent identity for " + obj);
        return (guid, id);
    }
    sealed class Artwork
    {
        public int id, ppu;
        public string name;
        public int[] size, border;
        public float[] pivot;
        public bool alpha;
        public string Path => Root + "UI/" + (ppu == 0 ? "Textures/" : "Sprites/") + name + ".png";
        public Vector4 Border => new(border[0], border[1], border[2], border[3]);
        public Vector2 Pivot => new(pivot[0], pivot[1]);
    }
    static Artwork[] Art => JsonConvert.DeserializeObject<Artwork[]>(File.ReadAllText("Tools/Wave1/artwork.json"));
    const string FontAssets = Root + "Fonts/TMP/";
    const string EmojiAsset = Root + "UI/Resources/Sprite Assets/Default Sprite Asset.asset";
    static readonly string[] Regions = { "SC" };
    static readonly string[] Settings = { TmpResources + "TMP Settings.asset" };
    static TMP_FontAsset Face(string name) => Get<TMP_FontAsset>(FontAssets + name + ".asset");
    static TMP_FontAsset[] Cjk() => Regions.Select(region => Face("NotoSans" + region + "-Regular")).ToArray();
    // Retired resource copies would shadow the SDK assets.
    static bool RetiredResource(string p) => p.StartsWith(ResourcesRoot + "Fonts & Materials/") ||
        p.StartsWith(ResourcesRoot + "sprite assets/") || p.StartsWith(ResourcesRoot + "style sheets/") ||
        p.StartsWith(ResourcesRoot + "LineBreaking ");

    static string[] ProjectAssets() => AssetDatabase.GetAllAssetPaths().Where(p => p.StartsWith("Assets/") &&
        !p.StartsWith(Old) && !RetiredResource(p) && !AssetDatabase.IsValidFolder(p)).OrderBy(p => p, StringComparer.Ordinal).ToArray();
    static void Visit(Object owner)
    {
        if (!owner) throw new InvalidDataException("Missing component in hierarchy");
        using var serialized = new SerializedObject(owner);
        var field = serialized.GetIterator();
        bool descend = true;
        while (field.Next(descend))
        {
            descend = field.propertyType == SerializedPropertyType.Generic || field.propertyType == SerializedPropertyType.ManagedReference;
            if (field.propertyType != SerializedPropertyType.ObjectReference) continue;
            var value = field.objectReferenceValue;
            if (!value)
            {
                Require(field.objectReferenceInstanceIDValue == 0, $"Broken reference on {owner.name}.{field.propertyPath}");
                continue;
            }
            if (!EditorUtility.IsPersistent(value)) continue;
            string path = AssetDatabase.GetAssetPath(value);
            Require(!path.StartsWith(Old) && !RetiredResource(path), $"Unmapped {owner.name}.{field.propertyPath} -> {path}");
        }
    }
    static void Hierarchy(GameObject root)
    {
        foreach (var component in root.GetComponentsInChildren<Component>(true))
        {
            Visit(component);
            if (component is SkinnedMeshRenderer skin) CheckSkin(skin);
            if (component is MeshCollider collider && collider.TryGetComponent<MeshFilter>(out var filter))
                Require(filter.sharedMesh && filter.sharedMesh == collider.sharedMesh, "MeshFilter/Collider mismatch: " + collider.name);
            if (component is Image image && image.type == Image.Type.Sliced && image.sprite)
                Require(image.sprite.rect.width >= image.sprite.border.x + image.sprite.border.z &&
                        image.sprite.rect.height >= image.sprite.border.y + image.sprite.border.w, "Invalid slice: " + image.name);
        }
    }

    static void CheckShader(Material material)
    {
        Require(material && material.shader && material.shader.name != "Hidden/InternalErrorShader" &&
            !ShaderUtil.ShaderHasError(material.shader) &&
            (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null ||
             (material.shader.isSupported && material.passCount > 0)), "Missing or broken shader on " + material);
    }

    static void CheckSavedProperties(Material material)
    {
        using var serialized = new SerializedObject(material);
        foreach (string table in new[] { "m_TexEnvs", "m_Ints", "m_Floats", "m_Colors" })
        {
            var properties = serialized.FindProperty("m_SavedProperties." + table);
            for (int i = 0; i < properties.arraySize; i++)
            {
                string name = properties.GetArrayElementAtIndex(i).FindPropertyRelative("first").stringValue;
                Require(material.shader.FindPropertyIndex(name) >= 0, $"{AssetDatabase.GetAssetPath(material)}: undeclared {name}");
            }
        }
    }

    internal static void Verify()
    {
        AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
        var paths = ProjectAssets();
        Require(!AssetDatabase.GetDependencies(paths, true).Any(p => p.StartsWith(Old) || RetiredResource(p)),
            "Project dependencies still contain a retired asset");
        var widths = new Dictionary<string,int> {{"ScreenAverage",1},{"SampleBar",512},{"NearSampleBar",512},
            {"PrevFilteredSmooth16",16},{"FilteredSmooth16",16},{"Smooth16",16},{"Smooth64",64},
            {"DoubleSmooth32",32},{"FilteredSmooth32",32},{"PrevFilteredSmooth32",32}};
        foreach (var pair in widths)
        {
            var crt = Get<CustomRenderTexture>(RenderTargets + pair.Key + ".asset");
            bool clamp = pair.Value == 512 || pair.Value == 1;
            var wrap = clamp ? TextureWrapMode.Clamp : TextureWrapMode.Repeat;
            Require(Key(crt).Item2 == 8600000 && crt.width == pair.Value && crt.height == 1 && !crt.sRGB &&
                crt.graphicsFormat == GraphicsFormat.R8G8B8A8_UNorm && crt.depthStencilFormat == GraphicsFormat.D24_UNorm_S8_UInt &&
                !crt.useMipMap && crt.antiAliasing == 1 && crt.wrapModeU == wrap && crt.wrapModeV == wrap && crt.wrapModeW == wrap &&
                crt.initializationMode == CustomRenderTextureUpdateMode.OnDemand && crt.updateMode == CustomRenderTextureUpdateMode.OnDemand &&
                !crt.doubleBuffered && (pair.Key.StartsWith("Prev") ? !crt.material : crt.material && crt.material.name == pair.Key),
                "Incorrect CRT descriptor or update material: " + pair.Key);
        }
        CheckArt();
        CheckFonts();
        ABPlayer.Editor.UiCheck.Run();
        CheckResourceKeys();
        foreach (string p in paths.Where(p => p.EndsWith(".asset") || p.EndsWith(".mat")))
            foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(p))
            {
                if (asset is Material material)
                {
                    CheckShader(material);
                    if (p.StartsWith(Root) && p.EndsWith(".mat")) CheckSavedProperties(material);
                }
                if (asset is ScriptableObject || asset is Material || asset is CustomRenderTexture) Visit(asset);
            }
        foreach (string p in paths.Where(p => p.EndsWith(".prefab"))) Hierarchy(Get<GameObject>(p));
        foreach (string p in paths.Where(p => p.EndsWith(".unity")))
        {
            var preview = EditorSceneManager.OpenPreviewScene(p);
            try { foreach (var root in preview.GetRootGameObjects()) Hierarchy(root); }
            finally { EditorSceneManager.ClosePreviewScene(preview); }
        }
        Debug.Log($"[AssetVerifier] {paths.Length} asset paths, dependencies clean, no missing bindings or shader errors.");
    }
    static void CheckArt()
    {
        foreach (var a in Art)
        {
            var t = Get<Texture2D>(a.Path);
            var importer = (TextureImporter)AssetImporter.GetAtPath(a.Path);
            Require(t.width == a.size[0] && t.height == a.size[1] && !importer.mipmapEnabled &&
                importer.wrapMode == TextureWrapMode.Clamp && importer.alphaIsTransparency == a.alpha, "Invalid artwork: " + a.Path);
            if (a.ppu == 0) continue;
            var s = Get<Sprite>(a.Path);
            Require(s.texture == t && s.border == a.Border && s.pixelsPerUnit == a.ppu &&
                s.rect.size == new Vector2(t.width, t.height) && (s.pivot - Vector2.Scale(a.Pivot, s.rect.size)).sqrMagnitude < .001f,
                "Invalid Sprite geometry: " + a.Path);
        }
        var top = Get<Texture2D>(Root + "UI/Sprites/TopBar.png");
        foreach (string name in new[]{"PassthroughCameraGaussianBlur","PassthroughWindowHistory"})
            Require(Get<Material>(Root + "Rendering/Materials/" + name + ".mat").GetTexture("_MainTex") == top,
                "TopBar must be a Texture2D on " + name);
    }

    static void CheckResourceKeys()
    {
        foreach (string key in new[]{"CatalogAppearance","CatalogChinese","SubtitleFont","CatalogNavigation","PlaybackIcons",
            "RelightIcon","Shaders/ABPlayerRoomRelight","Shaders/ABPlayerOnDeviceDepthPreprocess","Shaders/ABPlayerOnDeviceDepthPost",
            "uithemes/frostedui","OVROverlayCanvasSettings",
            "OculusRuntimeSettings","ImmersiveDebuggerSettings","InputActions"})
            Require(Resources.Load(key), "Missing Resources key: " + key);
        foreach (string shKey in new[]{"Shaders/ABPlayerOnDeviceDepthPreprocess","Shaders/ABPlayerOnDeviceDepthPost","Shaders/ABPlayerComicStereo","Shaders/ABPlayerComicStereoQuad"})
        {
            var sh = Resources.Load<Shader>(shKey);
            Require(sh && !ShaderUtil.ShaderHasError(sh), "On-device depth/comic stereo shader failed to compile: " + shKey);
        }
        Require(!Resources.Load("Depth/midas_v21_small_256") && !File.Exists("Assets/Resources/Depth/midas_v21_small_256.sentis"),
            "Retired Sentis MiDaS model must not remain in Assets/Resources/Depth");
        foreach (string modelFile in new[] { OnDeviceDepthController.LandscapeModelFile, OnDeviceDepthController.PortraitModelFile })
        {
            string modelPath = Path.Combine("Assets/StreamingAssets/Depth", modelFile);
            Require(File.Exists(modelPath) && new FileInfo(modelPath).Length > 4_000_000L,
                "Missing or truncated ZipDepth TFLite model: " + modelPath);
        }
        {
            string staticPath = Path.Combine("Assets/StreamingAssets/Depth", OnDeviceDepthController.StaticPhotoModelFile);
            Require(File.Exists(staticPath) && new FileInfo(staticPath).Length > 20_000_000L,
                "Missing or truncated static Depth Anything V2 TFLite model: " + staticPath);
        }
        string demoPath = Path.Combine("Assets/StreamingAssets/Depth", OnDeviceDepthController.CalibrationDemoFile);
        Require(File.Exists(demoPath) && new FileInfo(demoPath).Length > 100_000L,
            "Missing or truncated 3D calibration demo clip: " + demoPath);
        foreach (string androidLib in new[] {
            "Assets/Plugins/Android/libLiteRt.so",
            "Assets/Plugins/Android/libLiteRtClGlAccelerator.so",
            "Assets/Plugins/Android/libabplayer_depth.so" })
        {
            Require(File.Exists(androidLib), "Missing Android ARM64 LiteRT depth library: " + androidLib);
            var importer = AssetImporter.GetAtPath(androidLib) as PluginImporter;
            Require(importer != null && importer.GetCompatibleWithPlatform(BuildTarget.Android),
                "Android LiteRT plugin must be enabled for Android: " + androidLib);
        }
        foreach (string winLib in new[] {
            "Assets/Plugins/x86_64/libLiteRt.dll",
            "Assets/Plugins/x86_64/abplayer_depth.dll" })
        {
            Require(File.Exists(winLib), "Missing Windows Editor LiteRT depth library: " + winLib);
            var importer = AssetImporter.GetAtPath(winLib) as PluginImporter;
            Require(importer != null && !importer.GetCompatibleWithPlatform(BuildTarget.Android),
                "Windows LiteRT plugin must NOT be enabled for Android: " + winLib);
        }
        Require(File.Exists("Assets/link.xml"), "Missing Assets/link.xml preservation rules for IL2CPP Release");
        Require(!Resources.Load("uithemes/classicui"), "Retired classic theme asset must not exist");
        int sdkKeys = 0;
        string flexStyle = null;
        const string prefix = "/Resources/";
        foreach (string path in AssetDatabase.GetAllAssetPaths().Where(p => p.StartsWith(Core) && p.Contains(prefix)))
        {
            string key = path.Substring(path.LastIndexOf(prefix, StringComparison.Ordinal) + prefix.Length);
            if (!key.StartsWith("Styles/") && !key.StartsWith("SystemHapticsPatternClips/") && key != "Values/PanelPositionConstants.asset") continue;
            if (AssetDatabase.IsValidFolder(path)) continue;
            key = key.Substring(0, key.LastIndexOf('.'));
            string loaded = AssetDatabase.GetAssetPath(Resources.Load(key));
            if (key == "Styles/LayoutStyles/MemberFlex")
            {
                flexStyle = loaded;
                Require(loaded == path || loaded.Equals(ResourcesRoot + "styles/layoutstyles/memberflex.asset", StringComparison.OrdinalIgnoreCase), key);
            }
            else Require(loaded == path, $"SDK resource {key} resolves to {loaded} instead of {path}");
            ++sdkKeys;
        }
        Debug.Log($"[AssetVerifier] Resolved {sdkKeys} SDK style, haptic and positioning resource keys. MemberFlex: {flexStyle}");
    }
    static void CheckSkin(SkinnedMeshRenderer skin)
    {
        Require(skin.sharedMesh, "Missing skinned mesh: " + skin.name);
        string model = AssetDatabase.GetAssetPath(skin.sharedMesh);
        Require(model.StartsWith(Core) || model.StartsWith(Interaction), "Unexpected skinned mesh: " + model);
        var sdk = Get<GameObject>(model).GetComponentsInChildren<SkinnedMeshRenderer>(true).Single(r => r.sharedMesh == skin.sharedMesh);
        var bones = skin.bones;
        Require(bones.Length == skin.sharedMesh.bindposeCount &&
            bones.All(b => b) && bones.Select(b => b.name).SequenceEqual(sdk.bones.Select(b => b.name)) &&
            skin.rootBone?.name == sdk.rootBone?.name &&
            skin.sharedMaterials.Length == sdk.sharedMaterials.Length && skin.sharedMaterials.Length == skin.sharedMesh.subMeshCount &&
            skin.sharedMaterials.All(m => m), "SDK bone order, bind poses, root or material slots differ: " + skin.name);
        // The hierarchy is expanded in the scene. An equal bone name from the other controller is still the wrong bone.
        if (skin.rootBone)
            Require(bones.All(b => b == skin.rootBone || b.IsChildOf(skin.rootBone)), "Bone outside its model: " + skin.name);
    }
    static void CheckFonts()
    {
        Require(!File.Exists(ResourcesRoot + "tmp settings.asset"), "Duplicate TMP Settings under Assets/Resources/");
        var cjk = Cjk();
        foreach (string p in Settings)
        {
            using var so = new SerializedObject(Get<TMP_Settings>(p));
            var fallback = so.FindProperty("m_fallbackFontAssets");
            Require(fallback.arraySize == cjk.Length && Enumerable.Range(0, cjk.Length).All(i =>
                fallback.GetArrayElementAtIndex(i).objectReferenceValue == cjk[i]) &&
                so.FindProperty("m_defaultFontAsset").objectReferenceValue == Face("Inter-Regular") &&
                so.FindProperty("m_defaultSpriteAsset").objectReferenceValue == Get<TMP_SpriteAsset>(EmojiAsset), "Inconsistent TMP settings: " + p);
        }
        var sc = Face("NotoSansSC-Regular");
        Require(sc.faceInfo.pointSize == 64 && sc.atlasPadding == 8 && sc.characterTable.Count >= 400,
            $"NotoSansSC-Regular must be baked at 64pt padding 8 with project UI glyphs (actual: {sc.faceInfo.pointSize}pt pad {sc.atlasPadding}, chars {sc.characterTable.Count})");
        var subtitleFont = Get<SubtitleFont>(ResourcesRoot + "SubtitleFont.asset");
        Require(subtitleFont.source && subtitleFont.source.name == "CatalogChinese" &&
            !subtitleFont.traditionalChinese && !subtitleFont.korean,
            "SubtitleFont must use CatalogChinese as unified SC/TC/JP dynamic fallback");
        Require(!File.Exists(Root + "Fonts/NotoSansCJKjp-Regular.otf"), "Redundant 16MB NotoSansCJKjp-Regular.otf must not remain in project");
        SubtitleFont.CheckCatalogFallback();
        foreach (string p in Directory.GetFiles(FontAssets, "*.asset"))
        {
            var f = Get<TMP_FontAsset>(p.Replace('\\', '/'));
            Require(f.atlasPopulationMode == AtlasPopulationMode.Static && f.atlasTextureCount == 1 &&
                f.atlasTexture && f.material && f.material.mainTexture == f.atlasTexture &&
                f.atlasTexture.width == f.atlasWidth && f.atlasTexture.height == f.atlasHeight &&
                f.material.GetFloat("_GradientScale") == f.atlasPadding + 1 &&
                AssetDatabase.GetAssetPath(f.material) == AssetDatabase.GetAssetPath(f) &&
                f.atlasTextures.Where(t => t).All(t => AssetDatabase.GetAssetPath(t) == AssetDatabase.GetAssetPath(f)), "Invalid TMP face: " + f.name);
        }
        var emoji = Get<TMP_SpriteAsset>(EmojiAsset);
        Require(emoji.spriteGlyphTable.Count == 3846 && emoji.spriteCharacterLookupTable.ContainsKey(0x1f600) &&
            emoji.material.mainTexture == emoji.spriteSheet, "Invalid emoji atlas");
        var android = ((TextureImporter)AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(emoji.spriteSheet)))
            .GetPlatformTextureSettings("Android");
        Require(android.overridden && android.maxTextureSize == 2048 && android.format == TextureImporterFormat.ASTC_6x6,
            "Unexpected Android emoji atlas format");
    }
}
}
