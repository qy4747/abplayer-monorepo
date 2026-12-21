using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ABPlayer.Editor
{
    public static class PelagicBuilder
    {
        const string Base="Assets/Resources/Environments/";
        const string Prefab="Environments/Pelagic/Sea";
        public static void Append(VirtualEnvironmentCatalog catalog)
        {
            foreach(var id in new[]{PelagicAdapter.GalleryId,PelagicAdapter.WindowId})
            {
                var d=AssetDatabase.LoadAssetAtPath<VirtualEnvironmentDescriptor>(Base+"Descriptors/"+id+".asset");
                if (!d) throw new Exception("Rebuild ocean environments before building catalog");
                if (!catalog.environments.Contains(d)) catalog.environments.Add(d);
            }
        }

        static void Require(bool condition,string reason)
        {
            if(!condition) throw new Exception("Pelagic validation: "+reason);
        }

        [MenuItem("ABPlayer/Environments/Rebuild ocean environments")]
        public static void Build()
        {
            AssetDatabase.ImportAsset(PelagicImporter.Folder+"Reef.png",ImportAssetOptions.ForceUpdate);
            AssetDatabase.ImportAsset(PelagicImporter.Folder+"OuterReef.png",ImportAssetOptions.ForceUpdate);
            AssetDatabase.ImportAsset(Base+"Pelagic/Sea.abreef",ImportAssetOptions.ForceUpdate);
            var prefab=Resources.Load<GameObject>(Prefab);
            Require(prefab && prefab.GetComponent<PelagicAdapter>(),"missing sea");
            var catalog=Resources.Load<VirtualEnvironmentCatalog>(VirtualEnvironmentCatalog.ResourcesPath);
            Require(catalog,"missing catalog");
            foreach(var room in new[]{false,true})
            {
                string id=room?PelagicAdapter.WindowId:PelagicAdapter.GalleryId;
                string path=Base+"Descriptors/"+id+".asset";
                var d=AssetDatabase.LoadAssetAtPath<VirtualEnvironmentDescriptor>(path);
                if (!d) {d=ScriptableObject.CreateInstance<VirtualEnvironmentDescriptor>();AssetDatabase.CreateAsset(d,path);}
                d.id=id;
                d.displayName=room?"海景天窗":"鲸游穹顶";
                d.subtitle=room?"房间透视 · 无墙面时进入穹顶":"海底观景舱 · 黄铜与胡桃木";
                d.sortOrder=room?2:3;
                d.usesRoomWindows=room;
                d.resourcesPrefabPath=Prefab;
                d.accentColor=room?new Color(.32f,.91f,.92f):new Color(.22f,.71f,1f);
                d.transitionVeilColor=new Color(.01f,.055f,.12f);
                d.supportsFilmLink=true; d.usesAmbientFilmTint=true;
                d.requiresFilmMirrorTexture=false;
                d.glassExposure=1f;
                d.ambienceLoop = room ? null : AssetDatabase.LoadAssetAtPath<AudioClip>("Assets/Environments/Ambience/Deep.ogg");
                d.hasReverb = !room;
                if (!room)
                {
                    d.reverbName = "海底观景舱";
                    d.reverbRoomDb = -23f;
                    d.reverbDecay = .48f;
                    d.reverbDampHz = 3300f;
                    d.reverbSize = 1.12f;
                }
                string png=Base+"Thumbnails/"+id+".png";
                Review(prefab,d,png);
                AssetDatabase.ImportAsset(png,ImportAssetOptions.ForceSynchronousImport);
                var importer=(TextureImporter)AssetImporter.GetAtPath(png);
                importer.textureType=TextureImporterType.Sprite;
                importer.spriteImportMode=SpriteImportMode.Single;
                importer.maxTextureSize=512;
                importer.mipmapEnabled=true;
                importer.SaveAndReimport();
                d.thumbnail=AssetDatabase.LoadAssetAtPath<Sprite>(png);
                Require(d.thumbnail,"missing thumbnail");
                EditorUtility.SetDirty(d);
            }
            Append(catalog);
            EditorUtility.SetDirty(catalog);
            AssetDatabase.SaveAssets();
            CheckLayout();
            Debug.Log("[Pelagic] Catalog, stereo window and smoke checks complete");
        }

        static void CheckLayout()
        {
            var l=new List<Vector2>{new(0,0),new(5,0),new(5,1.8f),new(2,1.8f),new(2,4),new(0,4)};
            Require(OceanWindowFit.Fit(OceanWindowFit.Inset(new Rect(0,0,5,4),true),l,out var r)
                && (r.xMax<2 || r.yMax<1.8f),"concave ceiling");
            var wall=OceanWindowFit.Inset(new Rect(-2,0,4,2.5f),false);
            Require(OceanWindowFit.AvoidDoor(wall,-.9f,1f).xMin>-.4f,"door clearance");
            Require(!OceanWindowFit.Fit(new Rect(0,0,.45f,1f),null,out _),"narrow wall");
        }

        static void Review(GameObject prefab,VirtualEnvironmentDescriptor d,string png)
        {
            var instance=Object.Instantiate(prefab);
            var adapter=instance.GetComponent<PelagicAdapter>();
            var eye=new GameObject("Ocean review").AddComponent<Camera>();
            var old=RenderTexture.active;
            var rt=new RenderTexture(1280,720,24,RenderTextureFormat.ARGB32) {antiAliasing=4};
            var shot=new Texture2D(rt.width,rt.height,TextureFormat.RGBA32,false);
            string output=Environment.GetEnvironmentVariable("ABPLAYER_SEA_PREVIEW");
            void Render(string view)
            {
                eye.Render();
                RenderTexture.active=rt;
                shot.ReadPixels(new Rect(0,0,rt.width,rt.height),0,0);
                shot.Apply();
                if (!string.IsNullOrWhiteSpace(output))
                {
                    Directory.CreateDirectory(output);
                    File.WriteAllBytes(Path.Combine(output,d.id+"-"+view+".png"),shot.EncodeToPNG());
                }
            }
            try
            {
                long tris=0;
                foreach (var r in adapter.surfaces)
                {
                    var mesh=r.GetComponent<MeshFilter>().sharedMesh;
                    tris+=mesh.GetIndexCount(0)/3;
                    Require(r.sharedMaterial && r.sharedMaterial.shader && !ShaderUtil.ShaderHasError(r.sharedMaterial.shader),r.name);
                }
                var sky=instance.transform.Find("Blue hour").GetComponent<MeshRenderer>().sharedMaterial;
                foreach (var layer in new[]{sky.mainTexture,sky.GetTexture("_Outer")})
                {
                    Require(layer is Texture2D tex && tex.width==8192 && tex.height==4096 && tex.mipmapCount==14 &&
                        !tex.isReadable, "expected two non-readable 8K reef textures with full mip chains");
                    var importer=(TextureImporter)AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(layer));
                    var android=importer.GetPlatformTextureSettings("Android");
                    Require(android.overridden && android.maxTextureSize==8192 &&
                        android.format==TextureImporterFormat.ASTC_6x6,layer.name+" Android compression");
                }
                Require(!ShaderUtil.ShaderHasError(adapter.openMask.shader),"stencil shader");
                Debug.Log("[Pelagic] "+tris+" static + animated triangles, "+adapter.surfaces.Length+" shared renderers");
                Require(tris<100000 && adapter.surfaces.Length <= 8,"geometry and renderer budget");
                foreach(var t in instance.GetComponentsInChildren<Transform>()) t.gameObject.layer=20;
                adapter.OnEnvironmentEnter(new EnvironmentEnterContext(d,instance.transform,null));
                eye.cullingMask=1<<20;
                eye.clearFlags=CameraClearFlags.SolidColor;
                eye.backgroundColor=new Color(.31f,.24f,.175f,0);
                eye.nearClipPlane=.03f;eye.farClipPlane=90;
                eye.fieldOfView=70;
                eye.transform.SetPositionAndRotation(new Vector3(0,1.45f,0),Quaternion.Euler(-8,0,0));
                eye.targetTexture=rt;
                Render(d.usesRoomWindows ? "fallback" : "front");
                if(d.usesRoomWindows)
                {
                    Require(!adapter.WindowsVisible && adapter.gallery.gameObject.activeSelf &&
                        adapter.PreviewWindows.Openings==0 && shot.GetPixel(2,2).a>.95f,"no-room dome");
                    var preview = adapter.PreviewWindows;
                    preview.Begin();
                    preview.Opening(Matrix4x4.TRS(new Vector3(0,1.67f,2.45f),Quaternion.Euler(0,180,0),Vector3.one),
                        new Rect(-2.11f,-1.13f,4.22f,2.26f));
                    preview.Finish();
                    eye.fieldOfView=63;
                    eye.transform.rotation=Quaternion.Euler(-7,0,0);
                    Render("front");
                    Require(adapter.WindowsVisible && !adapter.gallery.gameObject.activeSelf &&
                        shot.GetPixel(2,2).a<.05f && shot.GetPixel(640,350).a>.95f,"passthrough alpha");
                }
                File.WriteAllBytes(png,shot.EncodeToPNG());
                if (!d.usesRoomWindows)
                {
                    foreach (var view in new[]{("seated",10f,0f),("salon",11f,69f),("aft",13f,172f),("floor",56f,35f)})
                    {
                        eye.transform.SetPositionAndRotation(new Vector3(0,1.25f,0),Quaternion.Euler(view.Item2,view.Item3,0));
                        Render(view.Item1);
                    }
                    eye.transform.SetPositionAndRotation(new Vector3(0,1.45f,0),Quaternion.identity);
                }
                if (d.usesRoomWindows)
                {
                    var windows=adapter.PreviewWindows;
                    windows.Begin();
                    windows.Opening(Matrix4x4.TRS(new Vector3(0,1.52f,2.45f),Quaternion.Euler(0,180,0),Vector3.one),
                        new Rect(-1.92f,-.88f,3.84f,1.95f));
                    windows.Opening(Matrix4x4.TRS(new Vector3(0,2.72f,0),Quaternion.Euler(90,0,0),Vector3.one),
                        new Rect(-1.88f,-2.02f,3.76f,4.04f));
                    windows.Solid(Matrix4x4.identity,new Bounds(new Vector3(.36f,1.31f,1.7f),new Vector3(.34f,.96f,.4f)));
                    windows.Finish();
                    eye.transform.rotation=Quaternion.identity;
                    Render("obstruction");
                    Require(shot.GetPixel(768,360).a<.05f && shot.GetPixel(510,360).a>.95f, "table occlusion");
                    eye.transform.rotation=Quaternion.Euler(-87,0,0);
                    Render("skylight");
                    Require(shot.GetPixel(640,360).a>.95f,"ceiling window");
                    eye.transform.rotation=Quaternion.identity;
                    windows.Begin();
                    windows.Finish();
                    adapter.PoseAt(0,1,Color.black,Vector3.forward,0);
                    Render("room-lost");
                    Require(adapter.gallery.gameObject.activeSelf && !adapter.WindowsVisible &&
                        shot.GetPixel(2,2).a>.95f && shot.GetPixel(640,350).a>.95f,"room loss restores gallery");
                }
                adapter.PoseAt(6f,1f,Color.black,Vector3.forward,1);
                Render("movie");
                eye.transform.position+=Vector3.right*.064f;
                Render("right");
                if(!d.usesRoomWindows)
                {
                    eye.transform.rotation=Quaternion.Euler(-56,0,0);
                    Render("overhead");
                }
            }
            finally
            {
                RenderTexture.active=old; eye.targetTexture=null;
                Object.DestroyImmediate(eye.gameObject); Object.DestroyImmediate(shot);
                Object.DestroyImmediate(rt); Object.DestroyImmediate(instance);
            }
        }
    }
}
