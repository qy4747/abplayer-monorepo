using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace ABPlayer.SceneKit
{
    public sealed class QuestSceneExporter : EditorWindow
    {
        GameObject room;
        AudioClip ambience;
        TextAsset tuning;
        string sceneId = "user-my-cinema", sceneTitle = "我的影院", subtitle = "";
        CommentPlacement comments;
        SceneFoveation foveation;
        bool link = true, mirror;
        float decay = .45f;
        float screenCurveRadius;
        Color accent = new(.42f,.76f,1);

        [MenuItem("ABPlayer/Scene Kit/Export Quest scene")]
        static void Open()
        {
            var tool = GetWindow<QuestSceneExporter>("ABPlayer Scene Kit");
            if (Selection.activeGameObject) tool.room = Selection.activeGameObject;
            tool.Show();
        }

        void OnGUI()
        {
            room = (GameObject)EditorGUILayout.ObjectField("Scene prefab",room,typeof(GameObject),false);
            sceneId = EditorGUILayout.TextField("ID",sceneId);
            sceneTitle = EditorGUILayout.TextField("场景名",sceneTitle);
            subtitle = EditorGUILayout.TextField("Subtitle",subtitle);
            bool fixedScreen = room && room.transform.Find(SceneManifest.Screen);
            EditorGUILayout.LabelField("Presentation", fixedScreen ? "FixedScreen" : "Floating screen");
            if (fixedScreen)
            {
                comments = (CommentPlacement)EditorGUILayout.EnumPopup("Danmaku",comments);
                screenCurveRadius = Mathf.Max(0f, EditorGUILayout.FloatField("Curve radius (m, 0=flat)", screenCurveRadius));
            }
            ambience = (AudioClip)EditorGUILayout.ObjectField("Ambience",ambience,typeof(AudioClip),false);
            tuning = (TextAsset)EditorGUILayout.ObjectField("Tuning JSON (optional)",tuning,typeof(TextAsset),false);
            link = EditorGUILayout.Toggle("Film light",link);
            if (link) mirror=EditorGUILayout.Toggle("Film reflection",mirror);
            foveation = (SceneFoveation)EditorGUILayout.EnumPopup("Foveated rendering", foveation);
            decay = EditorGUILayout.Slider("Reverb (s)",decay,0,3);
            accent = EditorGUILayout.ColorField("Accent",accent);
            EditorGUILayout.HelpBox("导出为「场景名.abscene」（支持中英文）。ID 用于更新同一场景。用新版桌面端导入，或直接复制到头显 ABPlayerScenes 目录下的任意位置。",MessageType.Info);
            using (new EditorGUI.DisabledScope(!room))
            if (GUILayout.Button("Export for Android"))
            {
                var dest = EditorUtility.OpenFolderPanel("Scene destination","","");
                if (string.IsNullOrEmpty(dest)) return;
                try
                {
                    Export(dest,room,new SceneManifest {
                        id=sceneId, title=sceneTitle, subtitle=subtitle, accent=accent,
                        comments=fixedScreen ? comments : CommentPlacement.Standard,
                        reverbSeconds=decay, filmLink=link, mirror=link && mirror,
                        screenCurveRadius=fixedScreen ? Mathf.Max(0f, screenCurveRadius) : 0f,
                        foveation=foveation
                    },ambience,tuning);
                    ShowNotification(new GUIContent("Scene exported"));
                }
                catch(Exception e) { Debug.LogException(e); ShowNotification(new GUIContent(e.Message)); }
            }
        }

        public static string ExportFileName(string title)
        {
            if (string.IsNullOrWhiteSpace(title) || title.Length > 32 || title != title.Trim() ||
                title.StartsWith(".",StringComparison.Ordinal) || title.EndsWith(".",StringComparison.Ordinal) ||
                title.EndsWith(".abscene",StringComparison.OrdinalIgnoreCase) ||
                title.IndexOfAny("<>:\"/\\|?*".ToCharArray()) >= 0 || title.Any(char.IsControl))
                throw new ArgumentException("请填写场景名（支持中英文），最多 32 字。不要包含路径、扩展名、文件名禁用字符或首尾空格。");
            return title + ".abscene";
        }

        public static void Export(string folder, GameObject prefab, SceneManifest spec, AudioClip loop=null, TextAsset tuning=null)
        {
            if (EditorUserBuildSettings.activeBuildTarget!=BuildTarget.Android)
                throw new InvalidOperationException("Switch the active build target to Android");
            string path = AssetDatabase.GetAssetPath(prefab);
            if (string.IsNullOrEmpty(path) || !path.EndsWith(".prefab",StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Select a prefab asset");
            spec.schema = SceneManifest.Version;
            spec.unity = Application.unityVersion;
            spec.platform = "quest-android";
            spec.fixedScreen = prefab.transform.Find(SceneManifest.Screen);
            spec.ambience = loop;
            spec.bytes = 1;
            spec.sha256 = new string('0',64);
            spec.Validate(spec.id);
            spec.CheckPrefab(prefab);
            var sourceList = new System.Collections.Generic.List<string> { path };
            var addrList = new System.Collections.Generic.List<string> { SceneManifest.Address };
            if (loop)
            {
                VerifyAmbienceClip(loop);
                sourceList.Add(AssetDatabase.GetAssetPath(loop));
                addrList.Add("ambience");
            }
            string tuningPath = tuning ? AssetDatabase.GetAssetPath(tuning) : null;
            if (string.IsNullOrEmpty(tuningPath))
            {
                string sibling = Path.Combine(Path.GetDirectoryName(path) ?? "", SceneManifest.TuningAsset + ".json").Replace('\\', '/');
                if (File.Exists(sibling)) tuningPath = sibling;
            }
            if (!string.IsNullOrEmpty(tuningPath))
            {
                sourceList.Add(tuningPath);
                addrList.Add(SceneManifest.TuningAsset);
                SceneAudio.Read(prefab, AssetDatabase.LoadAssetAtPath<TextAsset>(tuningPath).text, key =>
                {
                    string clip = Path.GetDirectoryName(path).Replace('\\','/') + "/Sounds/" + key + ".wav";
                    sourceList.Add(clip);
                    addrList.Add("sfx/" + key);
                    return AssetDatabase.LoadAssetAtPath<AudioClip>(clip);
                });
            }
            var source = sourceList.ToArray();
            foreach (string dep in AssetDatabase.GetDependencies(source,true))
                if (dep.EndsWith(".cs",StringComparison.OrdinalIgnoreCase) ||
                    dep.EndsWith(".dll",StringComparison.OrdinalIgnoreCase) || !string.IsNullOrEmpty(AssetImporter.GetAtPath(dep)?.assetBundleName))
                    throw new InvalidDataException("Remove scripts and shared bundle labels from " + dep);
            string name = spec.id+".abscene";
            string file = Path.Combine(folder,ExportFileName(spec.title));
            if (File.Exists(file)) throw new IOException("已有同名场景，请改用空目录或更换场景名。");
            var scratch = Path.Combine("Library","ABPlayerSceneKit",spec.id);
            Directory.CreateDirectory(scratch);
            var result = BuildPipeline.BuildAssetBundles(scratch,new[] {
                new AssetBundleBuild { assetBundleName=name, assetNames=source,
                    addressableNames=addrList.ToArray() }
            },BuildAssetBundleOptions.ChunkBasedCompression | BuildAssetBundleOptions.StrictMode | BuildAssetBundleOptions.ForceRebuildAssetBundle,BuildTarget.Android);
            if (!result || result.GetAllDependencies(name).Length!=0 || !result.GetAllAssetBundles().Contains(name))
                throw new InvalidDataException("Scene build failed or depends on another bundle");
            var built = Path.Combine(scratch,name);
            VerifyStereoMultiview(built, loop != null);
            Directory.CreateDirectory(folder);
            ScenePackage.Write(file,built,spec);
        }

        static void VerifyAmbienceClip(AudioClip clip)
        {
            if (!clip) throw new InvalidDataException("Exported scene bundle is missing ambience AudioClip");
            if (clip.loadType != AudioClipLoadType.CompressedInMemory)
                throw new InvalidDataException(
                    $"Ambience '{clip.name}' must use Load Type = CompressedInMemory (found {clip.loadType}) to prevent main-thread decode stalls.");
            if (clip.preloadAudioData)
                throw new InvalidDataException(
                    $"Ambience '{clip.name}' must disable Preload Audio Data (preloadAudioData=false).");
            if (!clip.loadInBackground)
                throw new InvalidDataException(
                    $"Ambience '{clip.name}' must enable Load In Background (loadInBackground=true).");
        }

        static void VerifyStereoMultiview(string bundlePath, bool expectAmbience)
        {
            var checkBundle = AssetBundle.LoadFromFile(bundlePath);
            if (!checkBundle) throw new InvalidDataException("Exported scene bundle could not be opened for verification");
            try
            {
                var builtPrefab = checkBundle.LoadAsset<GameObject>(SceneManifest.Address);
                if (!builtPrefab) throw new InvalidDataException("Exported scene bundle is missing root environment prefab");
                if (expectAmbience)
                    VerifyAmbienceClip(checkBundle.LoadAsset<AudioClip>("ambience"));
                var tuning = checkBundle.LoadAsset<TextAsset>(SceneManifest.TuningAsset);
                if (tuning) SceneAudio.Read(builtPrefab, tuning.text, key => checkBundle.LoadAsset<AudioClip>("sfx/" + key));
                var shaders = builtPrefab.GetComponentsInChildren<Renderer>(true)
                    .Where(r => r && r.enabled && r.gameObject.name != SceneManifest.Screen && r.sharedMaterials != null)
                    .SelectMany(r => r.sharedMaterials)
                    .Where(m => m && m.shader)
                    .Select(m => m.shader)
                    .Distinct();
                foreach (var shader in shaders)
                {
                    using var serialized = new SerializedObject(shader);
                    var names = serialized.FindProperty("m_ParsedForm.m_KeywordNames");
                    string[] keys = names == null
                        ? shader.keywordSpace.keywordNames
                        : Enumerable.Range(0, names.arraySize).Select(i => names.GetArrayElementAtIndex(i).stringValue).ToArray();
                    int multiview = Array.IndexOf(keys, "STEREO_MULTIVIEW_ON");
                    var groups = serialized.FindProperty("m_ParsedForm.m_SubShaders.Array.data[0].m_Passes.Array.data[0].progVertex.m_PlayerSubPrograms");
                    int activeGroups = 0, mvGroups = 0;
                    if (multiview >= 0 && groups != null)
                    {
                        for (int i = 0; i < groups.arraySize; i++)
                        {
                            var group = groups.GetArrayElementAtIndex(i);
                            if (group.arraySize == 0) continue;
                            activeGroups++;
                            bool groupHasMv = false;
                            for (int j = 0; j < group.arraySize && !groupHasMv; j++)
                            {
                                var indices = group.GetArrayElementAtIndex(j).FindPropertyRelative("m_KeywordIndices");
                                for (int k = 0; k < indices.arraySize; k++)
                                    if (indices.GetArrayElementAtIndex(k).intValue == multiview) { groupHasMv = true; break; }
                            }
                            if (groupHasMv) mvGroups++;
                        }
                    }
                    if (activeGroups == 0 || mvGroups < activeGroups)
                        throw new InvalidDataException(
                            $"Shader '{shader.name}' is missing compiled STEREO_MULTIVIEW_ON variants ({mvGroups}/{activeGroups} groups). " +
                            "Install com.unity.xr.management + com.unity.xr.openxr (+ com.unity.modules.androidjni), enable OpenXR Loader for Android, and set Render Mode to Multi-view before exporting.");
                }
            }
            finally { checkBundle.Unload(true); }
        }
    }
}
