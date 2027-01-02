#if ABPLAYER_PICO && UNITY_EDITOR
using System;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace ABPlayer
{
    // Run via -batchmode -force-d3d11 -executeMethod ABPlayer.EnvironmentFilmLight.Check.
    // The player path has no CPU readbacks. These synchronous reads only run in the editor.
    internal sealed partial class EnvironmentFilmLight
    {
        public static void Check()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                throw new InvalidOperationException("Film light checks need a graphics device.");
            var test = new EnvironmentFilmLight();
            var mirror = new EnvironmentFilmSampler();
            var scene = EditorSceneManager.NewPreviewScene();
            var camera = EditorUtility.CreateGameObjectWithHideFlags("Receiver camera", HideFlags.DontSave, typeof(Camera)).GetComponent<Camera>();
            var input = new Texture2D(128,64,TextureFormat.RGBA32,false,true);
            var probe = new Texture2D(8,4,TextureFormat.RGBAFloat,false,true);
            var target = new RenderTexture(640,360,24,RenderTextureFormat.ARGBHalf,RenderTextureReadWrite.Linear);
            var pixels = new Texture2D(640,360,TextureFormat.RGBAFloat,false,true);
            string output=Environment.GetEnvironmentVariable("ABPLAYER_FILM_PREVIEW");
            Texture2D sheet=null;
            Material display=null;
            var old = RenderTexture.active;
            try
            {
                CheckThat(Power(0,1)==Power(1,1) && Power(0,1)>0, "Screen output survives zero room brightness");
                CheckPlaybackLighting();
                CheckPipelines();
                CheckThat(test.Prepare(), "Filter creation");
                camera.scene = scene;
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = Color.black;
                camera.stereoTargetEye = StereoTargetEyeMask.None;
                camera.enabled = false;
                camera.nearClipPlane = .02f;
                camera.farClipPlane = 950f;
                camera.fieldOfView = 79f;
                camera.transform.position = Vector3.up * FixedVenueAdapter.EyeHeight;
                camera.targetTexture = target;
                camera.aspect = 16f/9;
                camera.allowMSAA = false;
                CheckFixedScreenEdge(camera,pixels);
                if (!string.IsNullOrEmpty(output))
                {
                    Directory.CreateDirectory(output);
                    sheet=new Texture2D(1920,1080,TextureFormat.RGB24,false,true);
                    display=new Material(Shader.Find("Unlit/Texture")) { mainTexture=input };
                }
                void Fill(int packing, bool swapped, bool black = false, bool camp = false, bool white = false, bool photo = false)
                {
                    var data = new Color32[128*64];
                    for (int y=0;y<64;y++) for (int x=0;x<128;x++)
                    {
                        bool left = packing == 1 ? (x%64 < 32) : x < 64;
                        data[y*128+x] = black ? Color.black : white ? Color.white : left != swapped ? Color.red : Color.blue;
                    }
                    input.SetPixels32(data);
                    input.Apply();
                    if (photo) return; // Exercise the actual photo path through Tick, without a decoder.
                    test.Filter(input,true,packing,false,Vector4.one,Vector4.zero,Vector2.one,camp);
                    test.valid = true;
                }
                Color Zone(int x,int y)
                {
                    RenderTexture.active = test.current;
                    probe.ReadPixels(new Rect(0,0,8,4),0,0);
                    RenderTexture.active = old;
                    return probe.GetPixel(x,y);
                }
                for (int packing=0;packing<3;packing++)
                {
                    Fill(packing,false);
                    var l=Zone(0,1);
                    var r=Zone(7,1);
                    CheckThat(l.r>.98f && l.b<.01f && r.b>.98f && r.r<.01f, "Mono/SBS/OU packing "+packing+" "+l+" "+r);
                }
                // Opposite colour in the other eye must contribute exactly half.
                for (int packing=1;packing<=2;packing++)
                {
                    for (int y=0;y<64;y++) for (int x=0;x<128;x++)
                        input.SetPixel(x,y,(packing==1 ? x<64 : y<32) ? Color.red : Color.blue);
                    input.Apply();
                    test.Filter(input,true,packing,false,Vector4.one,Vector4.zero,Vector2.one);
                    var c=Zone(2,1);
                    CheckThat(Mathf.Abs(c.r-.5f)<.005f && Mathf.Abs(c.b-.5f)<.005f,"Eye balance "+packing);
                }
                for (int y=0;y<64;y++) for (int x=0;x<128;x++)
                    input.SetPixel(x,y,y<32 ? Color.red : Color.blue);
                input.Apply();
                test.Filter(input,true,0,false,Vector4.one,Vector4.zero,Vector2.one);
                CheckThat(Zone(3,0).r>.98f && Zone(3,3).b>.98f, "Vertical orientation");
                Fill(0,false);
                test.Filter(input,true,0,false,new Vector4(.5f,1,1,1),Vector4.zero,new Vector2(.25f,.5f));
                CheckThat(Mathf.Abs(Zone(0,1).r-.75f)<.01f, "History response");
                float dt=.05f;
                float rate=1f-Mathf.Exp(-1.45f*dt);
                test.Filter(input,true,0,false,Vector4.one,Vector4.zero,Vector2.one*rate,true,true);
                var expected=FixedVenueAdapter.FilterCampLight(Color.black,Color.red,dt);
                CheckThat(Mathf.Abs(Zone(0,1).r-expected.r)<.001f, "Campsite flash response");
                Fill(0,false,true);
                CheckThat(Zone(0,1).maxColorComponent<.001f, "Black frame");
                test.current.Release();
                CheckThat(test.Prepare() && !test.valid, "Lost render texture");

                var catalog=VirtualEnvironmentCatalog.LoadOrCreateFallback();
                int count=0, free=0;
                string lightingFailures="";
                var manager = camera.gameObject.AddComponent<VirtualEnvironmentManager>();
                foreach (var desc in catalog.environments)
                {
                    if (!desc || desc.isPassthrough || desc.IsExternal) continue;
                    var prefab=Resources.Load<GameObject>(desc.resourcesPrefabPath);
                    CheckThat(prefab,desc.id+" prefab");
                    var root=(GameObject)PrefabUtility.InstantiatePrefab(prefab,scene);
                    try
                    {
                        foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
                            foreach (var mat in renderer.sharedMaterials)
                                if (mat) CheckThat(mat.shader && !ShaderUtil.ShaderHasError(mat.shader),desc.id+" "+mat.name);
                        if (desc.id=="mist-meadow" || desc.id=="mist-meadow-wheat")
                        {
                            bool wheat=desc.id=="mist-meadow-wheat";
                            long indices=0;
                            int meshes=0;
                            foreach (var filter in root.GetComponentsInChildren<MeshFilter>(true))
                            {
                                var mesh=filter.sharedMesh;
                                if (!mesh || !(wheat ? mesh.name.StartsWith("WheatSector_") : AssetDatabase.GetAssetPath(mesh).EndsWith("/MeadowBlades.asset"))) continue;
                                indices+=mesh.GetIndexCount(0);
                                meshes++;
                            }
                            CheckThat(meshes==(wheat ? 8 : 1) && indices>0 && indices/3<=(wheat ? 116000 : 42000),
                                desc.id+" PICO near field meshes="+meshes+" triangles="+indices/3);
                            Debug.Log($"[FilmLight] {desc.id} vegetation: {indices/3} triangles in {meshes} meshes");
                        }
                        var adapter=root.GetComponent<VirtualEnvironmentAdapter>();
                        Vector3 center= new(0,1.65f,2.5f), right=Vector3.right*1.5f, up=Vector3.up*.85f;
                        bool fixedRoom = root.TryGetComponent<FixedVenueAdapter>(out var venue);
                        var block=new MaterialPropertyBlock();
                        if (fixedRoom)
                        {
                            block.SetVector("_VenueLighting",new Vector4(0,0,0,.61f*.84f));
                            block.SetFloat("_BroadcastLive",1);
                            block.SetFloat("_CampClock",2.5f);
                            venue.room.SetPropertyBlock(block);
                            var panel=venue.panel.transform;
                            center=panel.position;
                            right=panel.right*(panel.lossyScale.x*.5f);
                            up=panel.up*(panel.lossyScale.y*.5f);
                        }
                        else
                        {
                            CheckThat(adapter,desc.id+" missing adapter");
                            adapter.OnEnvironmentEnter(new EnvironmentEnterContext(desc,root.transform,manager));
                            adapter.OnFilmLinkChanged(true);
                        }
                        camera.transform.position=Vector3.up*(fixedRoom ? FixedVenueAdapter.EyeHeight : 1.6f);
                        Color[] Render(bool gamma)
                        {
                            camera.Render();
                            RenderTexture.active=target;
                            pixels.ReadPixels(new Rect(0,0,640,360),0,0);
                            RenderTexture.active=old;
                            var colors=pixels.GetPixels();
                            if (gamma)
                                for (int j=0;j<colors.Length;j++) colors[j]=colors[j].gamma;
                            return colors;
                        }
                        bool skyline = desc.id=="skyline";
                        bool screening = desc.id==ScreeningRoom.Id;
                        float house=1f, photoHouse=1f;
                        if (screening)
                            for (int step=0;step<100;step++)
                            {
                                house=ScreeningRoom.Fade(house,true,true,.05f);
                                photoHouse=ScreeningRoom.Fade(photoHouse,true,false,.05f);
                            }
                        Color[] Capture(bool swap, bool black, float blend=1, bool white=false, bool catalogView=false,
                            float slider=0, bool photo=false, bool fullHouse=false)
                        {
                            Fill(0,swap,black,desc.id=="emberlake",white,photo);
                            var frame=new EnvironmentFilmFrame {
                                HasVideo=!catalogView && !photo, PhotoSource=photo ? input : null, ScreenTransform=camera.transform,
                                FilmLinkEnabled=desc.supportsFilmLink, EnvironmentBrightness=screening ? BrightnessController.DEFAULT_BRIGHTNESS : slider,
                                ScreenCenter=center, ScreenRightHalf=right, ScreenUpHalf=up,
                                FilmMirrorTexture=test.sourceGrid, FilmMirrorWidth=128, FilmMirrorAverageLod=7,
                                ImmersiveRelightBlend=blend, ArrivalProgress=1
                            };
                            VirtualEnvironmentManager.ConfigureLighting(ref frame,desc,catalogView ? 0f : 1f,!catalogView);
                            if (fullHouse) frame.EnvironmentBrightness=1f;
                            if (desc.id=="ktv") CreatorScenes.Publish(in frame,false,0,0);
                            if (photo)
                            {
                                frame.FilmMirrorTexture=null;
                                if (desc.requiresFilmMirrorTexture)
                                {
                                    CheckThat(mirror.Sample(null,desc.filmMirrorSize,input),desc.id+" photo mirror");
                                    frame.FilmMirrorTexture=mirror.Texture;
                                    frame.FilmMirrorWidth=mirror.Width;
                                    frame.FilmMirrorAverageLod=mirror.AverageLod;
                                }
                                test.Tick(null,in frame,desc.id=="emberlake");
                                var cached=test.current;
                                test.Tick(null,in frame,desc.id=="emberlake");
                                CheckThat(test.valid && test.AppliedPower>0 && cached==test.current,
                                    desc.id+" photo missing or filtered every frame");
                            }
                            else if (catalogView || !frame.FilmLinkEnabled) test.Stop();
                            else test.Bind(center,right,up,ScreenPower(in frame),frame.ImmersiveRelightBlend,frame.HouseDimming);
                            if (fixedRoom)
                            {
                                float exposure=FixedVenueAdapter.PlaybackLevel(frame.PlaybackBlend)*
                                    FixedVenueAdapter.RoomExposure(frame.EnvironmentBrightness)*(1-.16f*frame.HouseDimming);
                                if (skyline)
                                {
                                    float progress=catalogView ? 0f : 1f;
                                    block.SetVector("_HouseLights",FixedVenueAdapter.SkylineLights(progress));
                                    venue.ApplySkylineLayers(block,3f,progress);
                                    exposure=FixedVenueAdapter.RoomExposure(frame.EnvironmentBrightness)*(1-.16f*frame.HouseDimming);
                                    CheckThat(venue.skylineCarrier.enabled==catalogView && venue.skylineClouds.enabled==catalogView &&
                                        venue.skylinePatrol.enabled==catalogView,"Skyline sky layers and lamp state diverged");
                                }
                                if (screening)
                                {
                                    // As in FixedVenueAdapter, playback dims the house
                                    // independently of the immersive exposure adjustment.
                                    block.SetFloat("_House",catalogView ? 1f : photo ? photoHouse : house);
                                    exposure=1f-.4f*blend;
                                }
                                block.SetVector("_VenueLighting",new Vector4(0,0,0,exposure));
                                venue.room.SetPropertyBlock(block);
                            }
                            else
                            {
                                adapter.OnEnvironmentFrame(in frame);
                                // Use the same sky setup and fixed times as the scene thumbnails.
                                root.GetComponentInChildren<CloudSea.CloudSky>(true)?.Publish(14f);
                                root.GetComponentInChildren<ObsidianLake.LakeSky>(true)?.Render(22f);
                                // Include the sustained emissive response to a full white cut.
                                var glow=root.GetComponentInChildren<CrystalGrotto.GrottoGlow>(true);
                                if (glow) glow.Pose(0,white ? Shader.GetGlobalVector("_GrottoScreenParams").x : 0,0,99f,0);
                                var wheat=root.GetComponentInChildren<MistMeadowWheat.WheatMeadowController>(true);
                                if (wheat) { wheat.SetManualTime(6f); wheat.ApplyGlobals(); }
                            }
                            return Render(false);
                        }
                        var normal=Capture(false,true,0,catalogView:true,slider:BrightnessController.DEFAULT_BRIGHTNESS);
                        if (desc.id=="obsidian-lake")
                            CheckLakeTarget(root.GetComponentInChildren<ObsidianLake.LakeSky>(true),target);
                        var rolling=screening ? Capture(false,true,0) : null;
                        // These two rooms animate their own lights instead of using
                        // the standard venue brightness curve.
                        if (!screening && !skyline)
                        {
                            double Luma(Color[] image)
                            {
                                double sum=0;
                                foreach (var pixel in image) sum+=pixel.grayscale;
                                return sum/image.Length;
                            }
                            // Use full house lights as the range reference even when playback exceeds the catalog level.
                            double full=Luma(Capture(false,true,0,catalogView:true,fullHouse:true));
                            double idle=Luma(normal), regular=-1, immersive=-1;
                            // The ocean animals keep swimming between readbacks.
                            double tolerance=idle*(adapter is PelagicAdapter ? .005 : .001);
                            foreach (float slider in new[] {0f,.2f,BrightnessController.DEFAULT_BRIGHTNESS,.7f,1f})
                            {
                                double a=Luma(Capture(false,true,0,catalogView:true,slider:slider));
                                double b=Luma(Capture(false,true,0,slider:slider));
                                double c=Luma(Capture(false,true,slider:slider));
                                if (Math.Abs(a-idle)>tolerance || b<=regular || c<=immersive || b>=full || c>=full)
                                    lightingFailures+=$" {desc.id}@{slider:F1}({a:F6}/{b:F6}/{c:F6})";
                                regular=b; immersive=c;
                            }
                            double regularWhite=Luma(Capture(false,false,0,true,slider:1));
                            double immersiveWhite=Luma(Capture(false,false,1,true,slider:1));
                            if (adapter is PelagicAdapter)
                                CheckThat(regular>.5*full && immersive>.38*full,
                                    "Pelagic lighting applied the cinema dimmer twice");
                            double whiteDefault=Luma(Capture(false,false,1,true,slider:BrightnessController.DEFAULT_BRIGHTNESS));
                            var ordinary=Capture(false,false,0,slider:1);
                            var cinema=Capture(false,false,1,slider:1);
                            double difference=0;
                            for (int j=0;j<cinema.Length;j++)
                            {
                                var d=cinema[j]-ordinary[j];
                                difference+=Mathf.Abs(d.r)+Mathf.Abs(d.g)+Mathf.Abs(d.b);
                            }
                            difference/=3*cinema.Length*full;
                            Debug.Log($"[FilmLight] slider {desc.id} idle={idle:F6} full={full:F6} off={regular/full:F3} on={immersive/full:F3} whiteOff={regularWhite/full:F3} whiteOn={immersiveWhite/full:F3} whiteDefault={whiteDefault/idle:F3} splitDelta={difference:F3}");
                            if (regular>=.95*full || immersive>=.9*regular || immersive<.35*regular ||
                                regularWhite>=.92*full || immersiveWhite>=.92*full || whiteDefault>=idle || difference<.05)
                                lightingFailures+=" "+desc.id+"@full";
                        }
                        // Isolate the receivers from the panel itself. A photo must
                        // illuminate them even with the immersive slider at zero.
                        var photoDark=Capture(false,true,photo:true);
                        var photoWhite=Capture(false,false,white:true,photo:true);
                        var photoA=Capture(false,false,photo:true);
                        var photoB=Capture(true,false,photo:true);
                        double darkSum=0, whiteSum=0, split=0;
                        for (int j=0;j<photoDark.Length;j++)
                        {
                            darkSum+=photoDark[j].grayscale;
                            whiteSum+=photoWhite[j].grayscale;
                            var d=photoA[j]-photoB[j];
                            split+=(d.r-d.b)*(j%640<320 ? 1 : -1);
                        }
                        Debug.Log($"[FilmLight] Photo {desc.id} dark={darkSum/photoDark.Length:F6} white={whiteSum/photoDark.Length:F6} split={split/photoDark.Length:F6}");
                        CheckThat(whiteSum>1.65*darkSum && split>1,"Spatial photo response in "+desc.id);
                        if (adapter is PelagicAdapter) CheckWater(normal,photoDark,photoWhite,photoA,photoB);
                        if (desc.id==PelagicAdapter.WindowId)
                            CheckOceanWindows(camera,(PelagicAdapter)adapter,
                                (swap,black,allWhite)=>Capture(swap,black,white:allWhite,photo:true));
                        var closed=new EnvironmentFilmFrame { FilmLinkEnabled=true, ScreenTransform=camera.transform };
                        test.Tick(null,in closed,false);
                        CheckThat(!test.valid && test.AppliedPower==0 && !test.source,"Photo light after close");
                        var off=Capture(false,true);
                        var white=Capture(false,false,1,true);
                        var left=Capture(false,false);
                        var rightFrame=Capture(true,false);
                        float energy=0, direction=0, peak=0;
                        double ambient=0, floor=0, lit=0;
                        for (int j=0;j<off.Length;j++)
                        {
                            ambient+=normal[j].grayscale;
                            floor+=off[j].grayscale;
                            lit+=white[j].grayscale;
                            var delta=left[j]-off[j];
                            var diff=left[j]-rightFrame[j];
                            CheckThat(float.IsFinite(delta.r+delta.g+delta.b+diff.r+diff.b),"Non-finite lighting");
                            energy+=delta.r+delta.b;
                            peak=Mathf.Max(peak,delta.r+delta.b);
                            direction+=(diff.r-diff.b)*(j%640<320 ? 1 : -1);
                        }
                        Debug.Log($"[FilmLight] {desc.id} normal={ambient/off.Length:F6} dark={floor/off.Length:F6} white={lit/off.Length:F6} split={direction/off.Length:F6}");
                        CheckThat(floor < ambient*.22 && lit>1.65*floor,"Black/white immersion in "+desc.id);
                        if (adapter is PelagicAdapter)
                            CheckWater(normal,off,white,left,rightFrame);
                        if (desc.id=="starsea")
                        {
                            test.Stop();
                            CheckConcertWings(camera,venue,()=>Render(false));
                        }
                        if (screening)
                        {
                            double movie=0;
                            foreach (var pixel in rolling) movie+=pixel.grayscale;
                            CheckThat(movie<ambient*.22 && floor<movie*.65 && floor>movie*.55,
                                "Screening room must restore its house lights on exit and retain film exposure");
                            CheckVideoSweep(camera,venue.panel,catalog.FindById("table-08"),desc,
                                catalog.GetDefaultPassthrough(),()=>Render(false));
                        }
                        if (sheet)
                        {
                            var rowImage=new Texture2D(1920,360,TextureFormat.RGB24,false,true);
                            var captures=new[] {normal,off,white};
                            for(int n=0;n<3;n++)
                            {
                                var a=captures[n];
                                for(int j=0;j<a.Length;j++) a[j]=a[j].gamma;
                                rowImage.SetPixels(n*640,0,640,360,a);
                            }
                            rowImage.Apply();
                            File.WriteAllBytes(Path.Combine(output,desc.id+".png"),rowImage.EncodeToPNG());
                            Object.DestroyImmediate(rowImage);
                        }
                        CheckThat(energy>1 && peak>.0001f && direction>1,"Spatial film response in "+desc.id);
                        if (!fixedRoom)
                        {
                            // The film is paused. Moving its source alone must change the light.
                            test.Bind(center+right,right,up,test.AppliedPower,1,1);
                            var moved=Render(false);
                            float change=0;
                            for (int j=0;j<moved.Length;j++)
                                change+=Mathf.Abs(moved[j].r-rightFrame[j].r)+Mathf.Abs(moved[j].b-rightFrame[j].b);
                            CheckThat(change>1,"Paused screen motion in "+desc.id);
                        }
                        if (desc.id==PelagicAdapter.WindowId)
                            CheckOceanWindows(camera,(PelagicAdapter)adapter,
                                (swap,black,allWhite)=>Capture(swap,black,white:allWhite));
                        // The checks above leave the display dark to isolate the room.
                        // For visual review, also render a warm/cool gradient on the display.
                        int row=desc.id switch { "lecture-301"=>2, "table-08"=>1, "emberlake"=>0, _=>-1 };
                        if (sheet && fixedRoom && row>=0)
                        {
                            venue.panel.sharedMaterial=display;
                            venue.panel.enabled=true;
                            for (int side=0;side<3;side++)
                            {
                                for (int y=0;y<64;y++) for (int x=0;x<128;x++)
                                {
                                    float u=((side==1 ? x : 127-x)+.5f)/128f;
                                    float v=(y+.5f)/64f;
                                    float t=Mathf.SmoothStep(0,1,Mathf.InverseLerp(.26f,.74f,u));
                                    Color c=Color.Lerp(new Color(1f,.105f,.012f),new Color(.01f,.19f,1f),t);
                                    input.SetPixel(x,y,side==0 ? Color.black : c*(.36f+.64f*Mathf.Sin(Mathf.PI*v)));
                                }
                                input.Apply();
                                test.Filter(input,true,0,false,Vector4.one,Vector4.zero,Vector2.one,desc.id=="emberlake");
                                test.Bind(center,right,up,test.AppliedPower,1,1);
                                sheet.SetPixels(640*side,360*row,640,360,Render(true));
                            }
                        }
                        if (fixedRoom) count++;
                        else { free++; adapter.OnEnvironmentExit(); }
                    }
                    finally
                    {
                        if (desc.id=="ktv") CreatorScenes.ClearMirror();
                        Object.DestroyImmediate(root);
                    }
                }
                CheckThat(count>=9 && free>=7 && catalog.FindById(PelagicAdapter.WindowId) &&
                    catalog.FindById("skyline") && catalog.FindById(ScreeningRoom.Id),"Venue coverage");
                CheckThat(lightingFailures.Length==0,"Playback brightness or contrast:"+lightingFailures);
                if (sheet)
                {
                    sheet.Apply();
                    File.WriteAllBytes(Path.Combine(output,"FilmLight.png"),sheet.EncodeToPNG());
                }
                test.Stop();
                CheckThat(Shader.GetGlobalVector(Origin)==Vector4.zero && Shader.GetGlobalFloat(Immersion)==0 &&
                    Shader.GetGlobalFloat(HouseDim)==0,"Residual light after unlink");
                Debug.Log($"[FilmLight] GPU checks passed, {count} fixed and {free} free-screen venues, packed eyes, temporal response, loss and unlink");
            }
            finally
            {
                test.Dispose();
                mirror.Dispose();
                RenderTexture.active=old;
                camera.targetTexture=null;
                Object.DestroyImmediate(camera.gameObject);
                Object.DestroyImmediate(target);
                Object.DestroyImmediate(pixels);
                Object.DestroyImmediate(input);
                Object.DestroyImmediate(probe);
                if (sheet) Object.DestroyImmediate(sheet);
                if (display) Object.DestroyImmediate(display);
                EditorSceneManager.ClosePreviewScene(scene);
            }
        }

        // Exclude the deck and brass framing. Light on those surfaces alone
        // used to pass the full-frame test even when everything outside was black.
        static void CheckWater(Color[] idle, Color[] dark, Color[] white, Color[] a, Color[] b)
        {
            double day=0, night=0, lit=0, direction=0;
            for (int y=182;y<340;y++)
            for (int x=132;x<508;x++)
            {
                int i=y*640+x;
                day+=idle[i].grayscale;
                night+=dark[i].grayscale;
                lit+=white[i].grayscale;
                var d=a[i]-b[i];
                direction+=(d.r-d.b)*(x<320 ? 1 : -1);
            }
            Debug.Log($"[FilmLight] Pelagic water at zero: black={night/day:F4} white={lit/day:F4} split={direction/day:F4}");
            CheckThat(day>0 && night>.005*day && night<.05*day && lit>.05*day && lit<.55*day &&
                direction>.02*day,"Pelagic water lost detail or spatial film response at zero brightness");
        }

        static void CheckOceanWindows(Camera camera, PelagicAdapter sea, Func<bool,bool,bool,Color[]> capture)
        {
            var windows=sea.PreviewWindows;
            CheckThat(windows!=null && !sea.WindowsVisible && sea.gallery.gameObject.activeSelf,
                "A floor-only scan must start in the ocean gallery");
            var background=camera.backgroundColor;
            var rotation=camera.transform.rotation;
            try
            {
                // A late scan changes the stencil in place, without a scene switch.
                camera.backgroundColor=new Color(.03f,.06f,.09f,0);
                windows.Begin();
                windows.Opening(Matrix4x4.TRS(new Vector3(0,1.6f,2.45f),Quaternion.Euler(0,180,0),Vector3.one),
                    new Rect(-2,-1,4,2));
                windows.Opening(Matrix4x4.TRS(new Vector3(0,2.8f,0),Quaternion.Euler(90,0,0),Vector3.one),
                    new Rect(-1.32f,-1,2.64f,2));
                windows.Finish();
                CheckThat(sea.WindowsVisible && !sea.gallery.gameObject.activeSelf,"Missing ocean apertures");
                foreach (float pitch in new[] { 0f,-90f })
                {
                    camera.transform.rotation=Quaternion.Euler(pitch,0,0);
                    var dark=capture(false,true,false);
                    var white=capture(false,false,true);
                    double floor=0,lit=0;
                    int samples=0,clear=0;
                    for (int i=0;i<dark.Length;i++)
                    {
                        if (dark[i].a<.01f)
                        {
                            CheckThat(white[i].a<.01f && (white[i]-dark[i]).maxColorComponent<.001f &&
                                (dark[i]-white[i]).maxColorComponent<.001f,"Film leaked outside the ocean stencil");
                            clear++;
                        }
                        if (Mathf.Abs(i%640-320)>=100 || Mathf.Abs(i/640-180)>=60) continue;
                        CheckThat(dark[i].a>.99f && white[i].a>.99f,"Hole in an ocean aperture");
                        floor+=dark[i].grayscale;
                        lit+=white[i].grayscale;
                        samples++;
                    }
                    Debug.Log($"[FilmLight] Ocean pitch={pitch} at zero: black={floor/samples:F6} white={lit/samples:F6} clear={clear}");
                    CheckThat(clear>10000 && floor>.0001*samples && lit>floor*2,
                        "Missing passthrough, underwater detail or film response in an ocean aperture");
                }
                camera.transform.rotation=rotation;
                windows.Begin();
                windows.Finish();
                var restored=capture(false,false,true);
                CheckThat(!sea.WindowsVisible && sea.gallery.gameObject.activeSelf && restored[0].a>.99f &&
                    restored[180*640+320].grayscale>.001f,"Losing the scan left a dark gallery or an open portal");
            }
            finally
            {
                camera.backgroundColor=background;
                camera.transform.rotation=rotation;
            }
        }

        static void CheckConcertWings(Camera camera, FixedVenueAdapter venue, Func<Color[]> render)
        {
            // Draw the actual stage black while retaining its depth. Compare the
            // text and translucent bubbles against the same view with no stage.
            var screen=venue.panel.transform;
            var seat=camera.transform.position;
            var rotation=camera.transform.rotation;
            float fov=camera.fieldOfView;
            var saved=new MaterialPropertyBlock();
            venue.room.GetPropertyBlock(saved);
            var block=new MaterialPropertyBlock();
            block.SetVector("_VenueLighting",Vector4.zero);
            block.SetFloat("_BroadcastLive",1);
            venue.room.SetPropertyBlock(block);
            using var wings=new DanmakuMeshRenderer(venue.transform);
            try
            {
                camera.fieldOfView=55;
                camera.transform.rotation=Quaternion.Euler(-16,0,0);
                var items=new ActiveDanmaku[10];
                for (int i=0;i<items.Length;i++)
                    items[i]=new ActiveDanmaku { Side=i%2, LaneIndex=i/2, VisualSlot=i/2,
                        Text="演唱会弹幕测试", Color=Color.white, Alpha=1 };
                var (flat,original)=DanmakuController.FlatWingPlane(screen,null);
                CheckThat(original==1 && (flat-screen.position+screen.forward*.012f).sqrMagnitude<1e-9f,
                    "Non-concert wing placement changed");
                foreach (float lean in new[] { 0f,-.24f,.24f })
                {
                    camera.transform.position=seat+Vector3.right*lean;
                    var (origin,scale)=DanmakuController.FlatWingPlane(screen,camera.transform);
                    wings.Transform.SetPositionAndRotation(origin,screen.rotation);
                    wings.RebuildMesh(items,5,4*scale,.54f*scale,(screen.lossyScale.x*.5f+.50f)*scale,
                        -1.8f*scale,1,false);
                    CheckThat(wings.ActiveBubbleCount==10 && wings.ActiveQuadCount>40,"Missing concert test messages");
                    foreach (float eye in new[] { -.032f,.032f })
                    {
                        camera.transform.position=seat+Vector3.right*(lean+eye);
                        venue.room.enabled=false;
                        var reference=render();
                        venue.room.enabled=true;
                        var visible=render();
                        int left=0,right=0,blocked=0;
                        for (int i=0;i<reference.Length;i++)
                        {
                            float value=reference[i].grayscale;
                            if (value>.08f)
                            {
                                if (i%640<320) left++; else right++;
                            }
                            if (value>.001f && visible[i].grayscale<value*.9f) blocked++;
                        }
                        Debug.Log($"[FilmLight] Starsea lean={lean} eye={eye} text={left}/{right} occluded={blocked}");
                        CheckThat(left>30 && right>30 && blocked==0,"Concert geometry covered the wing messages");
                    }
                }
            }
            finally
            {
                venue.room.enabled=true;
                venue.room.SetPropertyBlock(saved);
                camera.transform.SetPositionAndRotation(seat,rotation);
                camera.fieldOfView=fov;
            }
        }

        static void CheckPlaybackLighting()
        {
            var state=new VirtualEnvironmentManager.PlaybackLighting();
            CheckThat(state.Step(true,false,1)==0f,"Opening a feed before the first frame");
            float progress=0;
            for (int i=0;i<18;i++)
            {
                float next=state.Step(true,true,i==2 ? .5f : .05f);
                CheckThat(next>=progress && next-progress<.12f,"Smooth start after a slow frame");
                progress=next;
            }
            CheckThat(progress==1f && state.Step(true,false,1f)==1f,"Hold across pause, seek and reload");
            for (int i=0;i<18;i++)
            {
                float next=state.Step(false,false,.05f);
                CheckThat(next<=progress && progress-next<.12f,"Smooth return to the catalog");
                progress=next;
            }
            CheckThat(progress==0f,"Catalog lights did not recover");
            foreach (float slider in new[] {0f,.2f,.4f,.7f,1f})
            {
                var frame=new EnvironmentFilmFrame { EnvironmentBrightness=slider, ImmersiveRelightBlend=1, ImmersiveRelightEnabled=true };
                var idle=frame;
                var dimmed=frame;
                var halfway=frame;
                idle.ApplyPlaybackLighting(0, browsingLight:1f);
                dimmed.ApplyPlaybackLighting(0, browsingLight:.5f);
                halfway.ApplyPlaybackLighting(.5f, browsingLight:1f);
                frame.ApplyPlaybackLighting(1, browsingLight:.5f);
                CheckThat(Mathf.Approximately(idle.EnvironmentBrightness,1f) &&
                    Mathf.Approximately(dimmed.EnvironmentBrightness,.5f) &&
                    !idle.ImmersiveRelightEnabled && idle.HouseDimming==0f &&
                    Mathf.Approximately(halfway.EnvironmentBrightness, (1f+.76f*slider)*.5f) &&
                    Mathf.Approximately(frame.EnvironmentBrightness,.76f*slider) && frame.ImmersiveRelightEnabled &&
                    ScreenPower(in idle)==0f && ScreenPower(in frame)>1f,"Playback range and light at "+slider);
            }
            float cloudNative=EnvironmentFilmFrame.CatalogEnvironmentBrightness(
                ScriptableObject.CreateInstance<VirtualEnvironmentDescriptor>(), 1f);
            CheckThat(Mathf.Approximately(cloudNative,BrightnessController.DEFAULT_BRIGHTNESS),
                "Built-in venue native catalog baseline");
        }

        static void CheckPipelines()
        {
            var states=Resources.Load<UnityEngine.Experimental.Rendering.GraphicsStateCollection>(
                VirtualEnvironmentTransition.PipelinePath);
            CheckThat(states && states.runtimePlatform==RuntimePlatform.Android &&
                states.graphicsDeviceType==GraphicsDeviceType.Vulkan && states.totalGraphicsStateCount>0,
                "Missing PICO Vulkan graphics states");
            var variants=new System.Collections.Generic.List<UnityEngine.Experimental.Rendering.GraphicsStateCollection.ShaderVariant>();
            var draws=new System.Collections.Generic.List<UnityEngine.Experimental.Rendering.GraphicsStateCollection.GraphicsState>();
            states.GetVariants(variants);
            int stereo=0,mono=0;
            foreach (var variant in variants)
            {
                CheckThat(variant.shader,"Missing environment shader in prewarm collection");
                draws.Clear();
                states.GetGraphicsStatesForVariant(variant,draws);
                foreach (var draw in draws)
                    if (draw.multiviewCount==2) stereo++;
                    else mono++;
            }
            CheckThat(stereo>0 && mono>0 && stereo+mono==states.totalGraphicsStateCount,"Incomplete eye or capture states");
            Debug.Log($"[FilmLight] PICO warmup variants={variants.Count} stereo={stereo} mono={mono}");
        }

        static void CheckLakeTarget(ObsidianLake.LakeSky lake, RenderTexture caller)
        {
            var previous=RenderTexture.active;
            try
            {
                RenderTexture.active=caller;
                lake.Render(22f);
                var sky=Shader.GetGlobalTexture("_LakeSkyTex") as RenderTexture;
                CheckThat(sky && sky.IsCreated() && RenderTexture.active==caller,"Aurora changed the caller's target");
                lake.enabled=false;
                CheckThat(!sky && RenderTexture.active==caller,"Leaving the lake detached another target");
                lake.enabled=true;
                var second=Shader.GetGlobalTexture("_LakeSkyTex") as RenderTexture;
                CheckThat(second && second.IsCreated(),"Lake target not recreated");
                RenderTexture.active=second;
                lake.enabled=false;
                CheckThat(!second && RenderTexture.active==null,"Lake released a bound target");
                lake.enabled=true;
                Debug.Log("[FilmLight] Lake render target restored, released and recreated");
            }
            finally { RenderTexture.active=previous; }
        }

        // Exercise the real dome and movie shaders. Alternating the test colour
        // also catches an outgoing snapshot covering a still visible renderer.
        static void CheckVideoSweep(Camera camera, Renderer panel, VirtualEnvironmentDescriptor from,
            VirtualEnvironmentDescriptor to, VirtualEnvironmentDescriptor passthrough, Func<Color[]> render)
        {
            var budget=new VirtualEnvironmentTransition.WarmupBudget();
            for (int i=0;i<30;i++) CheckThat(!budget.Step(true,1f/90),"Premature graphics warmup");
            CheckThat(!budget.Step(false,1f/90),"Warmup continued into playback");
            for (int i=0;i<30;i++) CheckThat(!budget.Step(true,1f/90),"Idle interval was not reset");
            CheckThat(!budget.Step(true,.045f),"Warmup on a long frame");
            for (int i=0;i<46;i++) budget.Step(true,1f/90);
            CheckThat(budget.Step(true,1f/90) && !budget.Step(false,1f/90),"Warmup idle gating");
            var go=new GameObject("Film transition probe");
            go.transform.SetParent(panel.transform.root,false);
            var film=new Material(Shader.Find("Unlit/SpatialVideo")) { mainTexture=Texture2D.whiteTexture };
            var oldMaterial=panel.sharedMaterial;
            bool oldEnabled=panel.enabled;
            try
            {
                var dome=go.AddComponent<VirtualEnvironmentTransition>();
                dome.Initialize();
                var glass=go.AddComponent<VirtualEnvironmentGlassCapture>();
                glass.Initialize(VirtualEnvironmentManager.EnvironmentRenderLayer);
                Vector3 origin=camera.transform.position;
                CheckThat(!VirtualEnvironmentTransition.StaleCapture(.15f,.04f*Vector3.right) &&
                    VirtualEnvironmentTransition.StaleCapture(.30f,Vector3.zero), "Stale outgoing capture age");
                // A replaced request must never reveal a partly collected cube.
                for (int face=0;face<3;face++) CheckThat(!dome.PrepareSource(glass,origin,true),"Premature load capture");
                dome.DiscardSource();
                for (int face=0;face<6;face++) CheckThat(!dome.PrepareSource(glass,origin,true),"Incomplete source cube");
                CheckThat(dome.PrepareSource(glass,origin,true),"Repeated capture while waiting for prefab");
                var moved=origin+.15f*Vector3.right;
                for (int face=0;face<6;face++) CheckThat(!dome.PrepareSource(glass,moved),"Stale source after movement");
                CheckThat(dome.PrepareSource(glass,moved),"Fresh capture did not complete");
                dome.DiscardSource();
                for (int face=0;face<6;face++) CheckThat(!dome.PrepareSource(glass,origin,true),"Early reveal");
                CheckThat(dome.PrepareSource(glass,origin),"Ready prefab must reuse its completed capture");
                Debug.Log("[FilmLight] Overlapping load, cancellation, stale position and completed snapshot verified");
                CheckThat(dome.Begin(from,to,Vector3.forward,0,true),"Outgoing environment capture");
                go.transform.position=camera.transform.position;
                var veil=go.GetComponent<MeshRenderer>();
                CheckThat(veil.enabled && veil.gameObject.scene==panel.gameObject.scene &&
                    veil.sharedMaterial.renderQueue<film.renderQueue,"Dome must render behind the movie");
                film.SetFloat("_ScreenZTest",(float)CompareFunction.Always);
                panel.sharedMaterial=film;
                panel.enabled=true;
                var point=camera.WorldToScreenPoint(panel.transform.position);
                int center=(int)point.x + 640*(int)point.y;
                for (int step=0;step<=10;step++)
                {
                    veil.sharedMaterial.SetFloat("_Progress",step*.1f);
                    Color signal=step%2==0 ? Color.red : Color.blue;
                    film.SetVector("_VideoToneGain",signal);
                    var seen=render()[center];
                    CheckThat(Mathf.Abs(seen.r-signal.r)+Mathf.Abs(seen.b-signal.b)<.01f,
                        $"Transition covered the movie at step {step}: {seen}");
                }
                Debug.Log("[FilmLight] Live movie pixels verified at all 11 transition samples");
                // The last covered frame must show the destination at its native
                // resolution, identical to disabling the dome entirely.
                panel.enabled=false;
                var last=render();
                dome.Stop();
                var uncovered=render();
                float residual=0;
                for (int i=0;i<last.Length;i++)
                {
                    var delta=last[i]-uncovered[i];
                    residual=Mathf.Max(residual,Mathf.Abs(delta.r));
                    residual=Mathf.Max(residual,Mathf.Abs(delta.g));
                    residual=Mathf.Max(residual,Mathf.Abs(delta.b));
                }
                CheckThat(residual<1f/255,"Transition left a low-resolution image on the destination");
                Debug.Log($"[FilmLight] Destination vs uncovered, max RGB delta={residual}");
                var group=new GameObject("First draw probe");
                group.transform.SetParent(go.transform,false);
                MeshRenderer Part(Material material)
                {
                    var child=new GameObject("Part");
                    child.transform.SetParent(group.transform,false);
                    var r=child.AddComponent<MeshRenderer>();
                    r.sharedMaterial=material;
                    return r;
                }
                var a=Part(film);
                var b=Part(veil.sharedMaterial);
                var c=Part(film);
                var hidden=Part(film);
                hidden.forceRenderingOff=true;
                void Enter()
                {
                    CheckThat(dome.Begin(passthrough,from,Vector3.forward,0,false),"Begin cold draw");
                    dome.StageMaterials(group);
                }
                Enter();
                CheckThat(a.forceRenderingOff==c.forceRenderingOff && b.forceRenderingOff!=a.forceRenderingOff,
                    "Stage one shared material at a time");
                dome.Stop();
                CheckThat(!a.forceRenderingOff && !b.forceRenderingOff && hidden.forceRenderingOff,"Restore on cancellation");
                Enter();
                CheckThat(b.forceRenderingOff!=a.forceRenderingOff,"Cancellation must not mark materials ready");
                CheckThat(!dome.Advance(false) && dome.NormalizedProgress==0 && !a.forceRenderingOff &&
                    !b.forceRenderingOff && !c.forceRenderingOff,"Keep the source opaque through the final cold draw");
                dome.Advance(false);
                dome.Stop();
                Enter();
                CheckThat(!a.forceRenderingOff && !b.forceRenderingOff && !c.forceRenderingOff && hidden.forceRenderingOff,
                    "Skip repeat staging without enabling hidden renderers");
                dome.Stop();
                Debug.Log("[FilmLight] Staged materials, cancellation and warm reentry verified");
            }
            finally
            {
                panel.enabled=oldEnabled;
                panel.sharedMaterial=oldMaterial;
                Object.DestroyImmediate(film);
                Object.DestroyImmediate(go);
            }
        }

        // Reproduce a stationary, slightly off-axis view. The active picture
        // and the underlay opening must follow the same subpixel edge.
        static void CheckFixedScreenEdge(Camera camera, Texture2D pixels)
        {
            var panel=GameObject.CreatePrimitive(PrimitiveType.Quad);
            var previous=RenderTexture.active;
            var rotation=camera.transform.rotation;
            var background=camera.backgroundColor;
            var material=new Material(Shader.Find("Unlit/SpatialVideo"));
            try
            {
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(panel,camera.scene);
                panel.transform.position=FixedVenueAdapter.ScreenCenterFor("table-08");
                panel.transform.localScale=new Vector3(FixedVenueAdapter.Width,FixedVenueAdapter.Height,1);
                var renderer=panel.GetComponent<Renderer>();
                var properties=new MaterialPropertyBlock();
                camera.transform.rotation=Quaternion.Euler(0,5,0);
                Vector3 Top(float x) => camera.WorldToScreenPoint(panel.transform.TransformPoint(x,.5f,0));
                var left=Top(-.5f);
                var right=Top(.5f);
                float slope=(right.y-left.y)/(right.x-left.x);
                CheckThat(right.x-left.x>100 && Mathf.Abs(right.y-left.y)>5,"Edge probe needs an oblique screen");
                void Measure(bool hole, float opacity=1f, bool seated=true)
                {
                    camera.backgroundColor=hole ? Color.white : Color.clear;
                    properties.SetFloat("_FixedVenue",seated ? 1 : 0);
                    renderer.SetPropertyBlock(properties);
                    material.SetFloat(hole ? "_HoleAlpha" : "_ResolutionPaywallAlpha",opacity);
                    renderer.sharedMaterial=material;
                    camera.Render();
                    RenderTexture.active=camera.targetTexture;
                    pixels.ReadPixels(new Rect(0,0,pixels.width,pixels.height),0,0);
                    float worst=0;
                    for (int x=Mathf.CeilToInt(left.x)+4; x<right.x-4; x++)
                    {
                        float top=left.y+(x+.5f-left.x)*slope;
                        for (int y=(int)top-2; y<=(int)top+1; y++)
                        {
                            float distance=top-y-.5f;
                            // The plain floating 2D quad has no fixed-seat mask.
                            if (!seated && Mathf.Abs(distance)<.01f) continue;
                            float expected=opacity*(seated ? Mathf.Clamp01(distance) : distance>0 ? 1f : 0f);
                            var pixel=pixels.GetPixel(x,y);
                            worst=Mathf.Max(worst,Mathf.Abs((hole ? 1-pixel.a : pixel.a)-expected));
                            CheckThat(Mathf.Abs(pixel.r-pixel.a)<.005f,"Fixed screen RGB/alpha mismatch");
                        }
                    }
                    CheckThat(worst<.06f,material.shader.name+" aliased top edge "+worst);
                }
                foreach (string shader in new[] {"Unlit/SpatialVideo","ABPlayer/SpatialVideoDepthTransition"})
                {
                    material.shader=Shader.Find(shader);
                    material.mainTexture=Texture2D.whiteTexture;
                    material.SetFloat("_OnDevice3D",0);
                    material.SetFloat("_StereoLayout",0);
                    Measure(false,seated:false);
                    Measure(false);
                    Measure(false,.5f);
                    material.SetFloat("_StereoLayout",1);
                    if (material.HasProperty("_Flatten")) material.SetFloat("_Flatten",.5f);
                    Measure(false);
                    material.SetFloat("_StereoLayout",0);
                    material.SetFloat("_OnDevice3D",1);
                    Measure(false);
                }
                material.shader=Resources.Load<Shader>("Shaders/ABPlayerFixedScreenHole");
                Measure(true);
                Measure(true,.5f);
                var depth = new Material(Resources.Load<Shader>("Shaders/ABPlayerScreenDepth"));
                var occluder = GameObject.CreatePrimitive(PrimitiveType.Quad);
                var mask = new GameObject("Opaque interior",typeof(MeshFilter),typeof(MeshRenderer));
                var surface = new Mesh();
                var interior = new Mesh();
                var wall = new Material(Shader.Find("Unlit/Texture")) { mainTexture=Texture2D.blackTexture };
                try
                {
                    UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(occluder, camera.scene);
                    occluder.GetComponent<Renderer>().sharedMaterial = depth;
                    camera.transform.rotation = Quaternion.identity;
                    panel.transform.position = camera.transform.position + Vector3.forward * 96f;
                    panel.transform.localScale = new Vector3(96f,54f,1f);
                    renderer.SetPropertyBlock(null);
                    material.shader = Resources.Load<Shader>("Shaders/ABPlayerEnvironmentScreenHole");
                    material.SetFloat("_HoleAlpha", 1f);
                    void Probe(float distance, CompareFunction comparison, float expected)
                    {
                        occluder.transform.position = camera.transform.position + Vector3.forward * distance;
                        occluder.transform.localScale = Vector3.one * (.2f * distance);
                        material.SetFloat("_ScreenZTest", (float)comparison);
                        camera.Render();
                        RenderTexture.active = camera.targetTexture;
                        pixels.ReadPixels(new Rect(pixels.width / 2, pixels.height / 2, 1, 1), 0, 0);
                        float alpha = pixels.GetPixel(0,0).a;
                        CheckThat(Mathf.Abs(alpha - expected) < .01f, $"Free screen {comparison} at {distance} m, alpha {alpha}");
                    }
                    Probe(2f, CompareFunction.LessEqual, 1f);
                    Probe(120f, CompareFunction.LessEqual, 0f);
                    Probe(2f, CompareFunction.Always, 0f);
                    // Red clear colour exposes any depth that spills into the feather or rejects the movie.
                    camera.backgroundColor=Color.red;
                    occluder.GetComponent<Renderer>().sharedMaterial=wall;
                    UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(mask, camera.scene);
                    mask.transform.SetParent(panel.transform,false);
                    mask.GetComponent<MeshFilter>().sharedMesh=interior;
                    var prepass=mask.GetComponent<MeshRenderer>();
                    prepass.sharedMaterial=depth;
                    panel.GetComponent<MeshFilter>().sharedMesh=surface;
                    Color[] Frame(bool early)
                    {
                        prepass.enabled=early;
                        camera.Render();
                        RenderTexture.active=camera.targetTexture;
                        pixels.ReadPixels(new Rect(0,0,pixels.width,pixels.height),0,0);
                        return pixels.GetPixels();
                    }
                    foreach (var (d, ratio, aspect, curved) in new[] {
                        (.5f,1.5f,16f/9,false), (3f,.65f,.56f,true), (96f,1.5f,16f/9,false), (96f,5f,2.35f,true) })
                    {
                        float w=d*ratio, h=w/aspect;
                        float radius=curved ? ScreenCurvatureRules.ResolveFreeScreenRadius(ScreenCurvaturePreset.Wrap,w,d,0) : 0;
                        var size=new Vector3(w,h,d);
                        panel.transform.position=camera.transform.position+Vector3.forward*d;
                        panel.transform.localScale=size;
                        var scale=EnvironmentScreenHole.ComputeOpaqueInterior(aspect,.08f,.12f);
                        ScreenCurvatureMesh.BuildCurvedQuad(interior,w*scale.x,h*scale.y,radius,size,32);
                        occluder.transform.localScale=Vector3.one*d*8;
                        occluder.transform.position=camera.transform.position+Vector3.forward*d*2;
                        renderer.enabled=false;
                        CheckThat(Frame(true)[pixels.width*(pixels.height/2)+pixels.width/2].r>.99f,"Wall behind screen was not rejected");
                        renderer.enabled=true;
                        foreach (bool hole in new[]{true,false})
                        {
                            material.shader=hole ? Resources.Load<Shader>("Shaders/ABPlayerEnvironmentScreenHole") : Shader.Find("Unlit/SpatialVideo");
                            if (hole) material.SetFloat("_HoleAlpha",1);
                            else
                            {
                                material.mainTexture=Texture2D.whiteTexture;
                                material.SetFloat("_OnDevice3D",0);
                                material.SetFloat("_PhotoFeather",1);
                                material.SetFloat("_VirtualEnvFeather",1);
                                material.SetFloat("_ResolutionPaywallAlpha",1);
                            }
                            material.SetFloat("_ScreenAspect",aspect);
                            material.SetFloat("_CornerRNorm",.08f);
                            material.SetFloat("_FeatherWidth",.12f);
                            float pad=hole ? .55f*h : 0;
                            if (hole) material.SetVector("_QuadScale",new Vector4(1+2*pad/w,1+2*pad/h,0,0));
                            ScreenCurvatureMesh.BuildCurvedHoleQuad(surface,w,w+2*pad,h+2*pad,radius,size);
                            foreach (var comparison in new[]{CompareFunction.LessEqual,CompareFunction.Always})
                            {
                                material.SetFloat("_ScreenZTest",(float)comparison);
                                var reference=Frame(false);
                                var actual=Frame(true);
                                for(int j=0;j<actual.Length;j++)
                                    if(actual[j]!=reference[j]) throw new InvalidOperationException($"Screen depth changed pixel {j} at {d} m, hole={hole}, {comparison}");
                            }
                        }
                    }
                    Debug.Log("[FilmLight] Screen depth passed foreground, background, flat, curved, portrait and magnified mesh/underlay comparisons through 96 m");
                }
                finally
                {
                    Object.DestroyImmediate(mask);
                    Object.DestroyImmediate(surface);
                    Object.DestroyImmediate(interior);
                    Object.DestroyImmediate(wall);
                    Object.DestroyImmediate(occluder);
                    Object.DestroyImmediate(depth);
                }
                Debug.Log("[FilmLight] Fixed upper edge verified for mono, stereo, device depth, transition, fade, underlay and free-screen control");
            }
            finally
            {
                camera.transform.rotation=rotation;
                camera.backgroundColor=background;
                RenderTexture.active=previous;
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(panel);
            }
        }

        static void CheckThat(bool ok,string message)
        {
            if (!ok) throw new InvalidOperationException("[FilmLight] "+message);
        }
    }
}
#endif
