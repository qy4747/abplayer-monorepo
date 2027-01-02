using System;
using System.IO;
using System.Linq;
using ABPlayer.SceneKit;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ABPlayer.Editor
{
    public static class SceneKitChecks
    {
        [Serializable] class Preset
        {
            public string id, title, adapter, comments;
            public bool external, fixedScreen, filmLink, mirror, ambience;
            public Vector3 position, size;
            public float reverbSeconds;
        }
        [Serializable] class Reference { public string unity; public Preset[] scenes; }

        // Read actual authoring assets including free environments, built-in
        // venues and external venues. This reference does not copy their assets.
        static void Describe(string directory)
        {
            var catalog = VirtualEnvironmentCatalog.LoadOrCreateFallback();
            var reference = new Reference { unity=Application.unityVersion,
                scenes=catalog.GetOrderedEntries().Where(d=>!d.isPassthrough).Select(d=>
                {
                    var root=EnvironmentContent.EditorPrefab(d);
                    var adapter=root.GetComponentInChildren<VirtualEnvironmentAdapter>(true);
                    var seat=adapter as FixedVenueAdapter;
                    if (!adapter || (bool)seat!=VirtualEnvironmentManager.IsFixedVenueDescriptor(d))
                        throw new InvalidDataException("Screen mode mismatch in "+d.id);
                    return new Preset { id=d.id,title=d.displayName,adapter=adapter.GetType().Name,
                        comments=d.Comments.ToString(),external=d.IsExternal,fixedScreen=seat,
                        filmLink=d.supportsFilmLink,mirror=d.requiresFilmMirrorTexture,
                        ambience=d.ambienceLoop || adapter.bundledAmbience,
                        position=seat ? seat.panel.transform.localPosition : Vector3.zero,
                        size=seat ? seat.panel.transform.localScale : Vector3.zero,
                        reverbSeconds=d.hasReverb ? d.reverbDecay : 0 };
                }).ToArray() };
            if (!reference.scenes.Any(s=>!s.fixedScreen) ||
                !reference.scenes.Any(s=>s.id=="starsea" && s.comments=="ProjectedWings") ||
                !reference.scenes.Any(s=>s.id==AudienceHall.Id && s.comments=="Audience"))
                throw new InvalidDataException("Incomplete authoring reference");
            File.WriteAllText(Path.Combine(directory,"scene-reference.json"),JsonUtility.ToJson(reference,true));
            Debug.Log("[Scene Kit] Read "+reference.scenes.Length+" existing scenes");
        }

        static SceneManifest ReadPackage(string file)
        {
            var spec=ScenePackage.ReadHeader(file);
            if (spec==null || ScenePackage.Digest(file,spec.bundleOffset)!=spec.sha256)
                throw new InvalidDataException("Invalid single-file export "+file);
            return spec;
        }

        static void CheckLegacyAndReload(string root, string folder)
        {
            const string id="user-legacy";
            string source=Path.Combine(folder,"标准影厅.abscene");
            var spec=ReadPackage(source);
            spec.id=id;
            string legacy=Path.Combine(folder,id+".abscene");
            using (var input=File.OpenRead(source))
            using (var output=File.Create(legacy))
            {
                input.Position=spec.bundleOffset;
                input.CopyTo(output);
            }
            string sidecar=Path.ChangeExtension(legacy,".json");
            File.WriteAllText(sidecar,JsonUtility.ToJson(spec));
            var original=VirtualEnvironmentCatalog.LoadOrCreateFallback();
            var index=new ScenePackCatalog { scenes=Array.Empty<ScenePackCatalog.Scene>() };
            var catalog=CreatorScenes.Discover(root,original,index);
            var packages=new EnvironmentPackages(root,index);
            packages.Apply(packages.Scan());
            var legacyDescriptor=catalog.FindById(id);
            if (index.scenes.Length!=5 || !legacyDescriptor || legacyDescriptor.Creator.bundleOffset!=0 ||
                packages.Status(id)!=SceneAvailability.Ready) throw new InvalidDataException("Legacy discovery");
            var raw=Path.Combine(root,"payload");
            File.Move(legacy,raw);
            ScenePackage.Write(legacy,raw,spec);
            // Same id, same title and same asset bytes, with a stale legacy JSON beside it.
            void Poll(string subtitle)
            {
                for (int i=0;i<400;i++)
                {
                    if (packages.Tick(i*2,true,ref catalog) && catalog.FindById(id).Creator.bundleOffset>0 &&
                        catalog.FindById(id).Creator.subtitle==subtitle && packages.Status(id)==SceneAvailability.Ready)
                        return;
                    System.Threading.Thread.Sleep(5);
                }
                throw new InvalidDataException("Single-file hot reload failed: "+subtitle);
            }
            Poll(spec.subtitle);
            File.Move(legacy,Path.Combine(root,"first.abscene.bak"));
            spec.subtitle="改动副标题";
            spec.roomRelight=true;
            legacy=Path.Combine(folder,"标准影厅 · 旧版.abscene");
            ScenePackage.Write(legacy,raw,spec);
            Poll(spec.subtitle);
            if (!catalog.FindById(id).usesRoomWindows || catalog.FindById("user-standard").usesRoomWindows)
                throw new InvalidDataException("Room passthrough opt-in leaked across creator scenes");
            // A corrupt embedded manifest must not fall back to the matching legacy JSON.
            using (var stream=File.Open(legacy,FileMode.Open,FileAccess.ReadWrite))
            {
                stream.Position=12;
                int originalByte=stream.ReadByte();
                stream.Position=12;
                stream.WriteByte((byte)(originalByte^1));
            }
            bool rejected=false;
            try { ScenePackage.ReadHeader(legacy,id); } catch (InvalidDataException) { rejected=true; }
            if (!rejected) throw new InvalidDataException("Corrupt header accepted");
            File.Move(legacy,Path.Combine(root,"bad-header"));
            File.Move(sidecar,Path.Combine(root,"legacy.json"));
            foreach (var d in catalog.environments) if (d && d.Creator!=null) Object.DestroyImmediate(d);
            Object.DestroyImmediate(catalog);
            Debug.Log("[Scene Kit] Legacy import, migration, metadata refresh and damaged header checks passed");
        }

        // Ten simulated minutes in a room that is neither at the origin nor facing forward.
        static void Rehearse(AssetBundle bundle)
        {
            var tuning=bundle.LoadAsset<TextAsset>(SceneManifest.TuningAsset);
            if (!tuning || tuning.text.IndexOf("\"director\"",StringComparison.Ordinal)<0) return;
            var root=Object.Instantiate(bundle.LoadAsset<GameObject>(SceneManifest.Address),
                new Vector3(1.5f,-.2f,2),Quaternion.Euler(0,40,0));
            try
            {
                var director=SceneDirector.Attach(root,tuning.text,1);
                if (!director) throw new InvalidDataException("Director rejected");
                var area=JsonUtility.FromJson<DirectorFile>(tuning.text).director.area;
                var animators=root.GetComponentsInChildren<Animator>();
                var last=new string[director.Stage.Actors.Length];
                const float step=1/30f;
                int acts=0;
                for (int i=0;i<18000;i++)
                {
                    director.Sense(root.transform.TransformPoint(0,1.25f,0),root.transform.up,null,null,false);
                    director.Step(step);
                    foreach (var a in animators) a.Update(step*a.speed);
                    director.Finish(step);
                    foreach (var a in director.Stage.Actors)
                    {
                        if (!(a.X>=area.minX-.3f && a.X<=area.maxX+.3f && a.Z>=area.minZ-.3f && a.Z<=area.maxZ+.3f))
                            throw new InvalidDataException(a.Data.id+" left the stage");
                        if (a.Act!=null && a.Act!=last[a.Index]) acts++;
                        last[a.Index]=a.Act;
                    }
                    foreach (var p in director.Stage.Props)
                    {
                        var at=root.transform.InverseTransformPoint(root.transform.Find(p.Data.path).position);
                        if (!(at.y>=area.y-.05f && at.y<=area.y+1 && at.x>=area.minX-.5f && at.x<=area.maxX+.5f &&
                              at.z>=area.minZ-.5f && at.z<=area.maxZ+.5f))
                            throw new InvalidDataException(p.Data.id+" left the stage");
                    }
                }
                if (acts==0) throw new InvalidDataException("Director never started an act");
                Debug.Log("[Scene Kit] Rehearsed ten minutes, "+acts+" parts played");
            }
            finally { Object.DestroyImmediate(root); }
        }

        // Batch entry for checking externally produced/migrated exports with the real Unity loader.
        public static void VerifyPackages()
        {
            string root=Environment.GetEnvironmentVariable("ABPLAYER_TEST_SCENES");
            if (string.IsNullOrEmpty(root)) throw new InvalidOperationException("Set ABPLAYER_TEST_SCENES");
            int checkedFiles=0;
            foreach (var file in Directory.EnumerateFiles(root,"*.abscene",SearchOption.AllDirectories))
            {
                var spec=ReadPackage(file);
                var bundle=AssetBundle.LoadFromFileAsync(file,0,(ulong)spec.bundleOffset).assetBundle;
                if (!bundle) throw new InvalidDataException("Cannot load "+file);
                try
                {
                    spec.CheckPrefab(bundle.LoadAsset<GameObject>(SceneManifest.Address));
                    if (spec.ambience && !bundle.LoadAsset<AudioClip>("ambience"))
                        throw new InvalidDataException("Missing ambience in "+file);
                    Rehearse(bundle);
                    Debug.Log("[Scene Kit] Loaded "+file+" offset="+spec.bundleOffset);
                    checkedFiles++;
                }
                finally { bundle.Unload(true); }
            }
            if (checkedFiles==0) throw new InvalidDataException("No scene packages");
            Debug.Log("[Scene Kit] Verified "+checkedFiles+" single-file packages");
        }

        public static void RoundTrip()
        {
            var scratch=Environment.GetEnvironmentVariable("ABPLAYER_VERIFY_SCRATCH");
            if (string.IsNullOrEmpty(scratch)) throw new InvalidOperationException("Set ABPLAYER_VERIFY_SCRATCH");
            if (QuestSceneExporter.ExportFileName("English") != "English.abscene" ||
                QuestSceneExporter.ExportFileName("翡翠画廊") != "翡翠画廊.abscene")
                throw new InvalidDataException("Valid English or Chinese scene filename rejected");
            foreach (string invalid in new [] {"", "   ", ".hidden", "../越界", "含:冒号", "副本.abscene", " 影院"})
            {
                try { QuestSceneExporter.ExportFileName(invalid); }
                catch (ArgumentException) { continue; }
                throw new InvalidDataException("Invalid scene filename accepted");
            }
            Describe(scratch);
            AudienceChecks.Verify();
            var name="SceneKitTest"+Guid.NewGuid().ToString("N");
            var testRoot=Path.Combine(scratch,name);
            var output=Path.Combine(testRoot,SceneManifest.Folder);
            string assetFolder="Assets/"+name;
            AssetDatabase.CreateFolder("Assets",name);
            try
            {
                // Optionally exercise an export built outside this project.
                var sample = Environment.GetEnvironmentVariable("ABPLAYER_SCENE_KIT_SAMPLE_DIR");
                if (string.IsNullOrEmpty(sample))
                {
                    // Discovery now includes every subdirectory of the test library.
                    sample = Path.Combine(scratch,name+"Example");
                    QuestSceneExporter.Export(sample, StarterGallery.Build(assetFolder), new SceneManifest {
                        id="user-gallery",title="翡翠画廊",filmLink=true,comments=CommentPlacement.Standard,
                        accent=new Color(.3f,.7f,.64f),reverbSeconds=.55f });
                }
                var sampleFile=Path.Combine(sample,"翡翠画廊.abscene");
                var gallerySpec=ReadPackage(sampleFile);
                var example=AssetBundle.LoadFromFile(sampleFile,0,(ulong)gallerySpec.bundleOffset);
                if (!example) throw new InvalidDataException("Missing example bundle");
                try
                {
                    var asset=example.LoadAsset<GameObject>(SceneManifest.Address);
                    gallerySpec.CheckPrefab(asset);
                    var obj=Object.Instantiate(asset);
                    try
                    {
                        var adapter=CreatorScenes.BindFixed(obj);
                        var animator=obj.GetComponentInChildren<Animator>();
                        animator.Rebind();
                        animator.Update(0);
                        var motion = new CreatorScenes.Motion(obj);
                        var frame = new EnvironmentFilmFrame();
                        motion.Tick(in frame,true,1);
                        animator.Update(.5f);
                        if (!animator.GetBool("ABPPlaying") ||
                            adapter.room.sharedMaterial.shader.name!="ABPlayer/Scene Kit/Screen Wash")
                            throw new InvalidDataException("Example scene inputs");
                        motion.Tick(in frame,false,1);
                        if (animator.GetBool("ABPPlaying")) throw new InvalidDataException("Playback state stuck");
                        Debug.Log("[Scene Kit] Verified starter shader, Animator and fixed screen");
                    }
                    finally { Object.DestroyImmediate(obj); }
                }
                finally { example.Unload(true); }
                var material=new Material(Shader.Find("ABPlayer/Scene Kit/Screen Wash"));
                AssetDatabase.CreateAsset(material,assetFolder+"/Stage.mat");
                foreach (var placement in (CommentPlacement[])Enum.GetValues(typeof(CommentPlacement)))
                {
                    bool seated=placement!=CommentPlacement.Standard;
                    string id="user-"+placement.ToString().ToLowerInvariant();
                    string path=assetFolder+"/"+id+".prefab";
                    var preview=EditorSceneManager.NewPreviewScene();
                    try
                    {
                        var root=new GameObject("Stage",typeof(MeshFilter),typeof(MeshRenderer));
                        UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(root,preview);
                        root.GetComponent<MeshFilter>().sharedMesh=Resources.GetBuiltinResource<Mesh>("Cube.fbx");
                        root.GetComponent<MeshRenderer>().sharedMaterial=material;
                        if (seated)
                        {
                            var screen=new GameObject(SceneManifest.Screen,typeof(MeshFilter),typeof(MeshRenderer));
                            screen.transform.SetParent(root.transform,false);
                            screen.transform.localPosition=new Vector3(0,3.6f,10);
                            screen.transform.localScale=new Vector3(10.8f,6.075f,1);
                            screen.GetComponent<MeshFilter>().sharedMesh=Resources.GetBuiltinResource<Mesh>("Quad.fbx");
                            screen.GetComponent<MeshRenderer>().enabled=false;
                        }
                        if (placement==CommentPlacement.Audience)
                        {
                            var row=new GameObject(SceneManifest.Speakers);
                            row.transform.SetParent(root.transform,false);
                            row.transform.localPosition=Vector3.forward*4.5f;
                        }
                        PrefabUtility.SaveAsPrefabAsset(root,path);
                    }
                    finally { EditorSceneManager.ClosePreviewScene(preview); }
                    string title=placement switch {
                        CommentPlacement.Standard=>"标准影厅", CommentPlacement.ProjectedWings=>"双翼影厅",
                        CommentPlacement.Comic=>"漫画影厅", _=>"观众影厅" };
                    var spec=new SceneManifest {id=id,title=title,comments=placement,filmLink=true,
                        mirror=placement==CommentPlacement.Standard,accent=Color.cyan,
                        foveation=placement==CommentPlacement.Comic ? SceneFoveation.Off : SceneFoveation.Default};
                    TextAsset sampleTuning = null;
                    if (placement == CommentPlacement.Comic)
                    {
                        string tPath = assetFolder + "/comic-tuning.json";
                        File.WriteAllText(tPath, "{\"roomOffset\":{\"z\":1.1},\"screenCurveRadius\":12.5,\"freeScreenMaxDistance\":2.8,\"foveation\":\"low-dynamic\",\"comic\":{\"cantDeg\":22}}");
                        AssetDatabase.ImportAsset(tPath, ImportAssetOptions.ForceSynchronousImport);
                        sampleTuning = AssetDatabase.LoadAssetAtPath<TextAsset>(tPath);
                    }
                    QuestSceneExporter.Export(output,AssetDatabase.LoadAssetAtPath<GameObject>(path),spec,null,sampleTuning);
                    string file=Path.Combine(output,title+".abscene");
                    var exported=ReadPackage(file);
                    if (exported.id!=id || exported.title!=title || exported.sha256!=spec.sha256 ||
                        exported.foveation!=spec.foveation || File.Exists(Path.ChangeExtension(file,".json")))
                        throw new InvalidDataException("Expected one standalone file");
                    var bundle=AssetBundle.LoadFromFile(file,0,(ulong)exported.bundleOffset);
                    if (!bundle) throw new InvalidDataException("Cannot open "+file);
                    try
                    {
                        var p=bundle.LoadAsset<GameObject>(SceneManifest.Address);
                        spec.CheckPrefab(p);
                        if (!seated)
                        {
                            exported.roomRelight=true;
                            bool rejected=false;
                            try { exported.CheckPrefab(p); } catch (InvalidDataException) { rejected=true; }
                            if (!rejected) throw new InvalidDataException("Missing room light material accepted");
                        }
                        if (placement == CommentPlacement.Comic)
                        {
                            var packed = bundle.LoadAsset<TextAsset>(SceneManifest.TuningAsset);
                            if (!packed) throw new InvalidDataException("Missing packed tuning asset in " + id);
                            var resolved = VenueTuning.Resolve(packed.text, null);
                            if (Mathf.Abs(resolved.roomOffset.z - 1.1f) > .001f ||
                                !resolved.screenCurveRadius.HasValue || Mathf.Abs(resolved.screenCurveRadius.Value - 12.5f) > .001f ||
                                !resolved.freeScreenMaxDistance.HasValue || Mathf.Abs(resolved.freeScreenMaxDistance.Value - 2.8f) > .001f ||
                                resolved.FoveationOverride != SceneFoveation.LowDynamic ||
                                Mathf.Abs(resolved.comic.cantDeg - 22f) > .001f)
                                throw new InvalidDataException("Packed tuning parse mismatch in " + id);
                            var badFov = new SceneManifest { schema=SceneManifest.Version, platform="quest-android", unity=Application.unityVersion,
                                id=id, title=title, sha256=new string('0',64), bytes=1, fixedScreen=true, comments=placement,
                                filmLink=true, accent=Color.cyan, foveation=(SceneFoveation)99 };
                            bool rejectedFov = false;
                            try { badFov.Validate(id); } catch (InvalidDataException) { rejectedFov = true; }
                            if (!rejectedFov) throw new InvalidDataException("Expected invalid foveation rejection in " + id);
                            var curvedSpec = new SceneManifest { id=id, title=title, fixedScreen=true, comments=placement,
                                filmLink=true, accent=Color.cyan, screenCurveRadius=12.5f, freeScreenMaxDistance=2.8f };
                            curvedSpec.CheckPrefab(p);
                            var badCurve = new SceneManifest { id=id, title=title, fixedScreen=true, comments=placement,
                                filmLink=true, accent=Color.cyan, screenCurveRadius=1.0f };
                            bool rejected = false;
                            try { badCurve.CheckPrefab(p); } catch (InvalidDataException) { rejected = true; }
                            if (!rejected) throw new InvalidDataException("Expected invalid curve radius rejection in " + id);
                        }
                        if (seated)
                        {
                            var obj=Object.Instantiate(p);
                            var adapter=CreatorScenes.BindFixed(obj);
                            if (adapter.panel.enabled || !adapter.room) throw new InvalidDataException("Binding "+id);
                            Object.DestroyImmediate(obj);
                        }
                    }
                    finally { bundle.Unload(true); }
                }
                CheckLegacyAndReload(testRoot,output);
                var original=VirtualEnvironmentCatalog.LoadOrCreateFallback();
                var index=new ScenePackCatalog { scenes=Array.Empty<ScenePackCatalog.Scene>() };
                var catalog=CreatorScenes.Discover(testRoot,original,index);
                if (catalog==original || index.scenes.Length!=4 ||
                    catalog.environments.Count!=original.environments.Count+4 || original.FindById("user-standard"))
                    throw new InvalidDataException("Creator catalog isolation");
                var packages=new EnvironmentPackages(testRoot,index);
                packages.Apply(packages.Scan());
                foreach(var scene in index.scenes)
                {
                    var d=catalog.FindById(scene.id);
                    if (!d || !scene.creator || packages.Status(scene.id)!=SceneAvailability.Ready ||
                        VirtualEnvironmentManager.IsFixedVenueDescriptor(d)!=(scene.id!="user-standard") ||
                        d.requiresFilmMirrorTexture!=(scene.id=="user-standard") ||
                        d.EffectiveFoveation!=(scene.id=="user-comic" ? SceneFoveation.Off : SceneFoveation.Default) ||
                        "user-"+d.Comments.ToString().ToLowerInvariant()!=d.id)
                        throw new InvalidDataException("Discovery "+scene.id);
                }
                // Dynamic IDs need no prefix. Shadowing is checked against the
                // actual host catalog during discovery, not by the ID grammar.
                var collision=ReadPackage(Path.Combine(output,"标准影厅.abscene"));
                collision.id=AudienceHall.Id;
                ScenePackage.Write(Path.Combine(output,collision.id+".abscene"),Path.Combine(testRoot,"payload"),collision);
                var guarded=new ScenePackCatalog { scenes = new [] { new ScenePackCatalog.Scene { id=AudienceHall.Id } } };
                var shadow=CreatorScenes.Discover(testRoot,original,guarded);
                if (guarded.scenes.Any(e=>e.creator && e.id==AudienceHall.Id))
                    throw new InvalidDataException("Creator can shadow an APK scene");
                foreach (var d in shadow.environments) if (d && d.Creator!=null) Object.DestroyImmediate(d);
                Object.DestroyImmediate(shadow);
                File.WriteAllBytes(Path.Combine(output,"观众影厅.abscene"),new byte[]{1,2});
                packages.Apply(packages.Scan());
                if (packages.Status("user-audience")!=SceneAvailability.Invalid)
                    throw new InvalidDataException("Damaged scene accepted");

                // Verify layered VenueTuning merge, trailing commas, clamping, and sidecar hot-detection.
                var merged = VenueTuning.Resolve(
                    "{\"roomOffset\":{\"z\":1.15,},\"comic\":{\"inset\":2.84,\"cantDeg\":20,},\"audience\":{\"bottomY\":0.46,\"faceViewer\":0.78,},}",
                    "{\"roomOffset\":{\"y\":-0.1,},\"comic\":{\"cantDeg\":24,},\"audience\":{\"tiltDeg\":9,},}");
                if (Mathf.Abs(merged.roomOffset.z-1.15f)>.001f || Mathf.Abs(merged.roomOffset.y+.1f)>.001f ||
                    Mathf.Abs(merged.comic.inset-2.84f)>.001f || Mathf.Abs(merged.comic.cantDeg-24f)>.001f ||
                    Mathf.Abs(merged.audience.bottomY-.46f)>.001f || Mathf.Abs(merged.audience.faceViewer-.78f)>.001f ||
                    Mathf.Abs(merged.audience.tiltDeg-9f)>.001f)
                    throw new InvalidDataException("VenueTuning layered merge failed");
                var clamped = VenueTuning.Resolve("{\"roomOffset\":{\"z\":999},\"foveation\":\"off\",\"comic\":{\"cantDeg\":500},\"audience\":{\"faceViewer\":9}}", "{\"foveation\":\"bogus\"");
                if (clamped.roomOffset.z>20.01f || clamped.comic.cantDeg>55.01f || clamped.audience.faceViewer>1.001f ||
                    clamped.FoveationOverride!=SceneFoveation.Off)
                    throw new InvalidDataException("VenueTuning clamp or malformed fallback failed");
                var invalidSidecarFov = VenueTuning.Resolve("{\"foveation\":\"off\"}", "{\"foveation\":\"bogus\"}");
                if (invalidSidecarFov.FoveationOverride != SceneFoveation.Off)
                    throw new InvalidDataException("VenueTuning invalid sidecar foveation clobbered embedded value");
                var resetFov = VenueTuning.Resolve("{\"foveation\":\"off\"}", "{\"foveation\":\"default\"}");
                if (resetFov.FoveationOverride != SceneFoveation.Default)
                    throw new InvalidDataException("VenueTuning explicit default foveation override failed");
                string tuningFile = VenueTuning.SidecarPath(testRoot, "user-comic", creator: true);
                var changedIds = new System.Collections.Generic.HashSet<string>();
                File.WriteAllText(tuningFile, "{\"roomOffset\":{\"z\":1.2}}");
                if (!packages.ApplyTuningSnapshot(packages.ScanTuningFiles()) || !packages.TakeTuningChanged(changedIds) || !changedIds.Contains("user-comic"))
                    throw new InvalidDataException("VenueTuning hot-change detection missed creation");
                File.Delete(tuningFile);
                if (!packages.ApplyTuningSnapshot(packages.ScanTuningFiles()) || !packages.TakeTuningChanged(changedIds) || !changedIds.Contains("user-comic"))
                    throw new InvalidDataException("VenueTuning hot-change detection missed removal");

                foreach (var d in catalog.environments) if (d && d.Creator!=null) Object.DestroyImmediate(d);
                Object.DestroyImmediate(catalog);
                Debug.Log("[Scene Kit] Verified four independent Android packages, discovery, fixed binding, collisions, corruption, tuning");
            }
            finally
            {
                if (!AssetDatabase.MoveAssetToTrash(assetFolder)) throw new IOException("Could not recycle "+assetFolder);
            }
        }
    }
}
