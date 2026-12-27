using System;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace ABPlayer.Editor
{
    public static partial class FixedVenueBuilder
    {
        const string InkPath = "Assets/Environments/InkFrame/";

        [MenuItem("ABPlayer/Environments/Rebuild 漫画格世界")]
        public static void BuildInkFrame()
        {
            BakeInk();
            var catalog = AssetDatabase.LoadAssetAtPath<VirtualEnvironmentCatalog>(Library+"VirtualEnvironmentCatalog.asset");
            AppendVenues(catalog);
            EditorUtility.SetDirty(catalog);
            AssetDatabase.SaveAssets();
            if (Application.isBatchMode) EditorApplication.Exit(0);
        }

        static Material InkMaterial(bool marks)
        {
            string path = InkPath+(marks ? "Letters" : "Page")+".mat";
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(InkPath+"InkFrame.shader");
            if (!shader || ShaderUtil.ShaderHasError(shader)) throw new InvalidDataException("InkFrame.shader");
            var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (!mat)
            {
                mat = new Material(shader);
                AssetDatabase.CreateAsset(mat,path);
            }
            mat.shader = shader;
            mat.renderQueue = marks ? 2420 : 2000;
            mat.SetFloat("_Effects",marks ? 1 : 0);
            mat.SetFloat("_Src",(float)(marks ? BlendMode.SrcAlpha : BlendMode.One));
            mat.SetFloat("_Dst",(float)(marks ? BlendMode.OneMinusSrcAlpha : BlendMode.Zero));
            EditorUtility.SetDirty(mat);
            return mat;
        }

        static void BakeInk()
        {
            const string path = InkPath+"InkFrame.abink";
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport|ImportAssetOptions.ForceUpdate);
            var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(path);
            if (!mesh || mesh.subMeshCount!=2) throw new InvalidDataException(path);
            var scene = EditorSceneManager.NewPreviewScene();
            try
            {
                var root = new GameObject("InkFrame");
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(root,scene);
                var seat = root.AddComponent<FixedVenueAdapter>();
                seat.room = AddMesh(root,mesh);
                seat.room.sharedMaterials = new[] { InkMaterial(false), InkMaterial(true) };
                var screen = new GameObject("FixedScreen");
                screen.transform.SetParent(root.transform,false);
                screen.transform.localPosition = InkFrame.Centre;
                screen.transform.localScale = new Vector3(FixedVenueAdapter.Width*InkFrame.Scale,FixedVenueAdapter.Height*InkFrame.Scale,1);
                seat.panel = AddMesh(screen,Resources.GetBuiltinResource<Mesh>("Quad.fbx"));
                seat.panel.enabled = false;
                seat.panel.sharedMaterials = Array.Empty<Material>();
                PrefabUtility.SaveAsPrefabAsset(root,InkPath+"InkFrame.prefab",out bool saved);
                if (!saved) throw new IOException("Could not save InkFrame");

                var camera = new GameObject("Reader").AddComponent<Camera>();
                camera.transform.SetParent(root.transform,false);
                camera.scene = scene;
                camera.transform.localPosition = Vector3.up*FixedVenueAdapter.EyeHeight;
                camera.enabled = false;
                camera.nearClipPlane = .05f;
                camera.farClipPlane = 50;
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = Color.black;
                const string thumb = Library+"Thumbnails/"+InkFrame.Id+".png";
                var block = new MaterialPropertyBlock();
                block.SetVector("_VenueLighting",new Vector4(0,0,0,1.36f));
                block.SetVector(InkFrame.Cues,new Vector4(1,0,.65f,0));
                seat.room.SetPropertyBlock(block);
                Capture(camera,thumb,528,174,42,-14,26);
                const string file = Library+"Descriptors/"+InkFrame.Id+".asset";
                var d = AssetDatabase.LoadAssetAtPath<VirtualEnvironmentDescriptor>(file);
                if (!d)
                {
                    d = ScriptableObject.CreateInstance<VirtualEnvironmentDescriptor>();
                    AssetDatabase.CreateAsset(d,file);
                }
                d.id = InkFrame.Id;
                d.displayName = "漫画格世界";
                d.subtitle = "墨线分镜 · 固定银幕";
                d.sortOrder = 160;
                d.thumbnail = Thumbnail(thumb);
                d.accentColor = new Color(.91f,.91f,.91f);
                d.transitionVeilColor = new Color(.035f,.035f,.035f);
                d.SetContent("InkFrame",EnvironmentContentSource.AssetBundle);
                d.usesAmbientFilmTint = true;
                d.supportsFilmLink = true;
                d.requiresFilmMirrorTexture = false;
                d.foveation = SceneKit.SceneFoveation.Off;
                EditorUtility.SetDirty(d);
                Debug.Log($"[InkFrame] {mesh.vertexCount} vertices, {mesh.subMeshCount} batches");
                var folder = Environment.GetEnvironmentVariable("ABPLAYER_VERIFY_SCRATCH");
                if (!string.IsNullOrWhiteSpace(folder) && File.Exists(Path.Combine(folder,"Feature.png")))
                    PreviewInk(camera,seat,folder,block);
            }
            finally { EditorSceneManager.ClosePreviewScene(scene); }
        }

        static void PreviewInk(Camera camera,FixedVenueAdapter seat,string dir,MaterialPropertyBlock block)
        {
            var still = new Texture2D(2,2);
            var material = new Material(Shader.Find("Unlit/Texture"));
            using var speech = new DanmakuMeshRenderer(seat.transform);
            try
            {
                if (!still.LoadImage(File.ReadAllBytes(Path.Combine(dir,"Feature.png")))) throw new IOException("Feature");
                material.mainTexture = still;
                material.renderQueue=2900;
                seat.panel.sharedMaterial=material;
                seat.panel.enabled=true;
                var tuning = VenueTuning.LoadEditorTuningForFolder(InkPath);
                var comic = tuning.comic;
                camera.transform.localPosition = Vector3.up * FixedVenueAdapter.EyeHeight - tuning.roomOffset.ToVector3();
                InkFrame.PlaceSpeechMesh(speech.Transform, seat.panel.transform, comic);
                InkFrame.ComputeSpeechMetrics(comic, InkFrame.Scale, out float speechBand, out float speechRow, out float speechInset, out float speechBottom);
                var chat=InkFrame.PreviewLayout();
                chat.AddItems(new[] {
                    new DanmakuItem { Id=1,ProgressMs=550,Content="好美啊",FontSize=25,Mode=1 },
                    new DanmakuItem { Id=2,ProgressMs=1550,Content="这段起飞了！",FontSize=25,Mode=1 }
                });
                speech.PrewarmStringImmediate("好美啊这段起飞了！");
                block.SetVector("_VenueLighting",new Vector4(0,0,0,.62f));
                InkFrame.ApplyLetterTuning(block, comic);
                void Draw(Vector4 cues)
                {
                    block.SetVector(InkFrame.Cues,cues);
                    InkFrame.ApplyLetterTuning(block, comic);
                    seat.room.SetPropertyBlock(block);
                }
                void Shot(string name,float fov=63,float yaw=0) =>
                    Capture(camera,Path.Combine(dir,name+".png"),1920,1080,fov,-6.4f,yaw);
                Draw(Vector4.zero);
                Shot("Quiet");
                Shot("Wide",87,35);
                Draw(InkFrame.Envelope(9,9,.075f,1));
                Shot("Cut");
                Draw(InkFrame.Envelope(.15f,9,9,1));
                Shot("Impact");
                Draw(InkFrame.Envelope(9,.82f,9,1));
                Shot("Tension",79);
                Draw(Vector4.zero);
                var active = chat.Step(1920,.04f,true,1);
                speech.RebuildMesh(active,1,speechBand,speechRow,speechInset,speechBottom,.74f*comic.fontScale,false,speechPanels:true,comicTuning:comic);
                if (speech.ActiveBubbleCount!=2 || speech.ActiveQuadCount<8) throw new InvalidDataException("Missing ink bubbles");
                Shot("Speech");
                if (Environment.GetEnvironmentVariable("ABPLAYER_INK_MOTION")!="1") return;
                string frames = Directory.CreateDirectory(Path.Combine(dir,"frames")).FullName;
                chat.ClearActive();
                var preview = new InkFrame();
                for(int i=0; i<300; i++)
                {
                    var entries=chat.Step(i*1000/30,1f/30,true,1);
                    speech.RebuildMesh(entries,1,speechBand,speechRow,speechInset,speechBottom,.74f*comic.fontScale,false,speechPanels:true,comicTuning:comic);
                    Draw(preview.Advance(1f/30, i==177 ? 1 : i>=218 ? 2 : 0,i==149));
                    Capture(camera,Path.Combine(frames,i.ToString("D4")+".png"),1600,900,
                        78, -6.4f);
                }
            }
            finally { Object.DestroyImmediate(material); Object.DestroyImmediate(still); }
        }
    }
}
