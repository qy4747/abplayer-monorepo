using System;
using System.IO;
using UnityEngine;

namespace ABPlayer
{
    // One reusable request per descriptor. A late completion can only populate its
    // own slot. Retiring a pending bundle waits for Unity's last read to finish.
    public sealed class EnvironmentContent
    {
        readonly VirtualEnvironmentDescriptor descriptor;
        ResourceRequest resource;
        AssetBundle bundle;
        GameObject prefab;
        internal AudioClip CreatorLoop { get; private set; }
        internal StarryLakeShow Lake { get; private set; }
        internal string BundledTuningJson { get; private set; }
        bool retained, loading;

        internal EnvironmentContent(VirtualEnvironmentDescriptor descriptor) => this.descriptor = descriptor;
        internal bool Loading => loading || (resource != null && !resource.isDone);
        internal GameObject Prefab => resource != null ? resource.asset as GameObject : prefab;

        static string ResourceKey(string key) => key switch
        {
            "ScreeningRoom" => "Environments/ScreeningRoom",
            "Pelagic" => "Environments/Pelagic/Sea",
            _ when key.StartsWith("Environments/", StringComparison.Ordinal) => key, // legacy descriptor
            _ => "Environments/" + key + "/" + key
        };

#if UNITY_EDITOR
        public static string EditorPath(VirtualEnvironmentDescriptor scene)
        {
            string key = ResourceKey(scene.contentKey);
            string suffix = key switch
            {
                "Environments/ScreeningRoom" => ".abcinema",
                "Environments/Pelagic/Sea" => ".abreef",
                _ => ".prefab"
            };
            return (scene.IsExternal ? "Assets/" : "Assets/Resources/") + key + suffix;
        }

        public static GameObject EditorPrefab(VirtualEnvironmentDescriptor scene) =>
            UnityEditor.AssetDatabase.LoadAssetAtPath<GameObject>(EditorPath(scene));
#endif

        internal void Begin(string directory, bool immediate)
        {
            retained = true;
#if UNITY_EDITOR
            if (descriptor.Creator==null)
            {
                BundledTuningJson = VenueTuning.LoadEditorJson(descriptor);
                prefab = EditorPrefab(descriptor);
                return;
            }
#endif
            if (!descriptor.IsExternal)
            {
                string key = ResourceKey(descriptor.contentKey);
                if (immediate)
                {
                    resource = null;
                    prefab = Resources.Load<GameObject>(key);
                }
                else resource = Resources.LoadAsync<GameObject>(key);
                return;
            }
            if (loading || prefab) return;
            loading = true;
            var open = AssetBundle.LoadFromFileAsync(ScenePackCatalog.BundlePath(directory, descriptor.id, descriptor.displayName, descriptor.Creator?.bundleFile),
                0, (ulong)(descriptor.Creator?.bundleOffset ?? 0));
            open.completed += _ =>
            {
                bundle = open.assetBundle;
                if (!bundle || !retained)
                {
                    Complete(null);
                    return;
                }
                var read = bundle.LoadAssetAsync<GameObject>(SceneKit.SceneManifest.Address);
                read.completed += _ => ReadRoot(read.asset as GameObject);
            };
        }

        void ReadRoot(GameObject root)
        {
            if (!retained || !root) { Complete(root); return; }
            var tuningAsset = bundle ? bundle.LoadAsset<TextAsset>(SceneKit.SceneManifest.TuningAsset) : null;
            BundledTuningJson = tuningAsset ? tuningAsset.text : null;
            var spec = descriptor.Creator;
            if (spec==null) { Complete(root); return; }
            try
            {
                spec.CheckPrefab(root);
                if (spec.id == StarryLakeShow.Id) Lake = StarryLakeShow.Open(root, bundle);
                if (!spec.ambience) { Complete(root); return; }
                var request = bundle.LoadAssetAsync<AudioClip>("ambience");
                request.completed += _ =>
                {
                    CreatorLoop = request.asset as AudioClip;
                    Complete(CreatorLoop ? root : null);
                };
            }
            catch (Exception e)
            {
                Debug.LogWarning("[Scene Kit] Invalid room: "+e.Message);
                Complete(null);
            }
        }

        // Keep the bundle alive through the last read if the viewer leaves during re-enable.
        internal void ReloadLakeMaps(Material[] maps)
        {
            loading = true;
            int pending = maps.Length;
            for (int i = 0; i < maps.Length; i++)
            {
                var material = maps[i];
                var request = bundle.LoadAssetAsync<Texture2D>("burst" + i);
                request.completed += _ =>
                {
                    // A quick return can retain this same prefab before the last read finishes.
                    material.SetTexture("_Burst", request.asset as Texture2D);
                    if (--pending == 0) Complete(prefab);
                };
            }
        }

        void Complete(GameObject result)
        {
            loading = false;
            prefab = result;
            if (!retained || !result) Release();
        }

        internal void Release()
        {
            retained = false;
            Lake?.Stop();
            if (loading) return;
            resource = null;
            Lake = null;
            CreatorLoop = null;
            BundledTuningJson = null;
            prefab = null;
            if (bundle) bundle.Unload(true);
            bundle = null;
        }
    }
}
