#if UNITY_EDITOR
using System;
using UnityEditor;
using UnityEngine;

namespace ABPlayer
{
    public static class StarryLakeChecks
    {
        static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException("Starry Lake: " + message);
        }

        public static void CheckVisibility()
        {
            for (int state = 0; state < 16; state++)
                Check(StarryLakeShow.CanPlay((state & 1) != 0, (state & 2) != 0,
                    (state & 4) != 0, (state & 8) != 0) == (state == 1), "visibility " + state);
        }

        // Batchmode without -quit. Exercise the shipped bundle with the actual async host loader.
        public static void Run()
        {
            CheckVisibility();
            string path = Environment.GetEnvironmentVariable("LAKE_TEST_PATH");
            var descriptor = ScriptableObject.CreateInstance<VirtualEnvironmentDescriptor>();
            descriptor.id = StarryLakeShow.Id;
            descriptor.Creator = SceneKit.ScenePackage.ReadHeader(path, descriptor.id);
            descriptor.Creator.bundleFile = path;
            descriptor.SetContent(SceneKit.SceneManifest.Address, EnvironmentContentSource.AssetBundle);
            var content = new EnvironmentContent(descriptor);
            content.Begin(".", false);
            double deadline = EditorApplication.timeSinceStartup + 60;
            int step = 0;
            void Poll()
            {
                try
                {
                    Check(EditorApplication.timeSinceStartup < deadline, "load timeout");
                    if (content.Loading) return;
                    var show = content.Lake;
                    Check(content.Prefab && show != null && content.CreatorLoop, "incomplete bundle");
                    var root = content.Prefab.transform;
                    void CheckMaps(bool present)
                    {
                        for (int i = 0; i < 5; i++)
                            Check((bool)root.Find("焰" + i).GetComponent<Renderer>().sharedMaterial.GetTexture("_Burst") == present, "map " + i);
                    }
                    CheckMaps(true);
                    show.Tick(root,true,true,0,.05f,content);
                    Check(Shader.GetGlobalFloat("_ABPLakeFireworks")==2, "live show");
                    var cues=Shader.GetGlobalVectorArray("_ABPLakeShots");
                    Check(Array.Exists(cues, v=>v.w>0 && v.x<0 && v.z>=175), "launch");
                    var room = new GameObject("Lake audio check");
                    try
                    {
                        for (int i = 0; i < 45; i++) show.Tick(room.transform,true,true,.32f,.05f,content);
                        Check(room.transform.childCount == 0, "sound before propagation");
                        for (int i = 0; i < 6; i++) show.Tick(room.transform,true,true,.32f,.05f,content);
                        var voice = room.GetComponentInChildren<AudioSource>();
                        Check(voice && Mathf.Approximately(voice.volume, .32f) && voice.spatialBlend > 0, "missing spatial report");
                        show.Tick(room.transform,true,false,.32f,.05f,content);
                        Check(!voice.isPlaying, "sound after entering viewer");
                    }
                    finally { UnityEngine.Object.DestroyImmediate(room); }
                    Check(Shader.GetGlobalFloat("_ABPLakeFireworks")==0,"viewer without a decoded frame");
                    show.Tick(root,false,false,0,.05f,content);
                    CheckMaps(false);
                    show.Tick(root,true,true,0,.05f,content);
                    content.Release();
                    if (step++ == 0)
                    {
                        content.Begin(".", false);
                        return;
                    }
                    EditorApplication.update -= Poll;
                    EditorApplication.update += Finish;
                }
                catch (Exception e) { Debug.LogException(e); EditorApplication.Exit(1); }
            }
            void Finish()
            {
                if (content.Loading && EditorApplication.timeSinceStartup < deadline) return;
                bool ok = !content.Loading && !content.Prefab && content.Lake==null && Shader.GetGlobalFloat("_ABPLakeFireworks")==0;
                Debug.Log("Starry Lake visibility, reload, exit during reload: " + ok);
                EditorApplication.Exit(ok ? 0 : 1);
            }
            EditorApplication.update += Poll;
        }
    }
}
#endif
