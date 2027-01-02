using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace ABPlayer
{
    // All portals write the same stencil bit, then scanned furniture subtracts
    // its silhouette. Reuse the opening mesh to release the bit before the UI.
    public sealed class OceanWindows
    {
        readonly PelagicAdapter owner;
        readonly Transform host;
        readonly Transform dome, world, visitor, actor, fallback;
        readonly List<Vector2> paneUV = new();
        readonly List<(Pose pose, float weight)> stops = new();
        Vector3 eye, seat, facing;
        int stop;
        bool recenter;
        readonly List<Vector4> planes = new();
        bool wasVisible;
        internal bool IsDome => dome;
        internal bool InRoom => Openings>0 || !fallback.gameObject.activeSelf;
        readonly QuestWindowRoom source = new();
        readonly GameObject root;
        readonly Mesh[] meshes = new Mesh[3];
        readonly MeshRenderer trim;
        readonly List<Vector3> vertices = new();
        readonly List<Color32> colors = new();
        readonly List<int>[] triangles = { new(), new(), new() };
        float nextCheck, warnAt;
        bool notified;
        Transform tracking;
        public int Openings { get; private set; }
        public int Blockers { get; private set; }

        public OceanWindows(PelagicAdapter adapter) : this(adapter.transform,adapter,null) { }

        internal static OceanWindows BindDome(Transform host, Vector3 eye)
        {
            var dome=host.Find("ABPWindowDome");
            if (!dome || !host.Find("World") || !dome.Find("Fallback")) return null;
            foreach (var key in new[]{"Open","Solid","Rim","Glass"})
            {
                var r=dome.Find(key)?.GetComponent<MeshRenderer>();
                if (!r || r.enabled || !r.sharedMaterial) return null;
            }
            var windows=new OceanWindows(host,null,dome) { eye=eye };
            windows.Start();
            return windows;
        }

        OceanWindows(Transform scene, PelagicAdapter adapter, Transform setup)
        {
            owner=adapter;
            host=scene;
            dome=setup;
            if (dome)
            {
                world=host.Find("World");
                visitor=host.Find("Visit");
                actor=visitor ? visitor.Find("Encounter/Visitor") : null;
                fallback=dome.Find("Fallback");
            }
            root = new GameObject("Ocean windows") { layer = host.gameObject.layer };
            root.transform.SetParent(host, false);
            for (int i = 0; i < meshes.Length; ++i)
                meshes[i] = new Mesh { name = "Portal " + i, hideFlags = HideFlags.DontSave };
            Material Get(string key) => dome.Find(key).GetComponent<MeshRenderer>().sharedMaterial;
            Part("Apertures", meshes[0], dome ? Get("Open") : owner.openMask);
            Part("Scanned solids", meshes[1], dome ? Get("Solid") : owner.furnitureMask);
            trim = Part("Window rims", meshes[2], dome ? Get("Rim") : owner.trim);
            if (dome) Part("Glass", meshes[0], Get("Glass"));
            // External room scenes keep bit 64 for the player screen cutout.
            else Part("Release stencil", meshes[0], owner.closeMask);
        }

        MeshRenderer Part(string name, Mesh mesh, Material material)
        {
            var go = new GameObject(name) { layer = host.gameObject.layer };
            go.transform.SetParent(root.transform, false);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var r = go.AddComponent<MeshRenderer>();
            r.sharedMaterial = material;
            r.shadowCastingMode = ShadowCastingMode.Off;
            r.receiveShadows = false;
            r.lightProbeUsage = LightProbeUsage.Off;
            r.reflectionProbeUsage = ReflectionProbeUsage.Off;
            return r;
        }

        public void Start()
        {
            warnAt = Time.unscaledTime + 5;
            source.Request();
            Tick();
        }

        public void Refresh() => nextCheck = 0f;
        internal void Recenter(Vector3 position)
        {
            eye=position;
            recenter=true;
            Refresh();
        }
        public void Tick()
        {
            if (Time.unscaledTime >= nextCheck)
            {
                nextCheck = Time.unscaledTime + .6f;
                if (source.Changed() || recenter)
                {
                    recenter=false;
                    Begin();
                    if (dome && source.Tracking)
                    {
                        seat=source.Tracking.InverseTransformPoint(eye);
                        var screen=Relighted.GetScreenTransform();
                        var dir=screen ? screen.position-eye : host.forward;
                        facing=source.Tracking.InverseTransformDirection(Vector3.ProjectOnPlane(dir,Vector3.up).normalized);
                    }
                    tracking = source.Fill(this);
                    if (tracking && dome) AddFurniture(source.Boxes);
                    if (Openings == 0) tracking = null;
                    Finish();
                }
                if (Openings == 0 && !notified && Time.unscaledTime >= warnAt && !source.Pending)
                {
                    notified = true;
                    if (dome) fallback.gameObject.SetActive(true);
                    Object.FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include)
                        ?.ShowFeedback(dome ? "未找到可用墙面，已显示完整环景。扫描房间并允许空间数据后可开窗。" :
                            "未找到可用墙面，已进入鲸游穹顶。扫描房间并允许空间数据后可开启海景天窗。", 4f);
                }
            }
            if (tracking)
            {
                root.transform.SetPositionAndRotation(tracking.position, tracking.rotation);
                if (dome) PoseDome();
            }
            else root.transform.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
        }

        public void SetLight(MaterialPropertyBlock block) => trim.SetPropertyBlock(block);

        public void Begin()
        {
            vertices.Clear(); colors.Clear(); paneUV.Clear(); planes.Clear(); stops.Clear(); stop=0;
            foreach (var list in triangles) list.Clear();
            Openings = Blockers = 0;
        }

        public void Finish()
        {
            root.SetActive(Openings > 0);
            if (dome)
            {
                if (Openings>0)
                {
                    fallback.gameObject.SetActive(false);
                    notified=false;
                    warnAt=Time.unscaledTime+5f;
                    stops.Sort((a,b)=>b.weight.CompareTo(a.weight));
                }
                Debug.Log($"[ABPlayerEnv] OceanWindows dome openings={Openings} blockers={Blockers} visits={stops.Count}");
            }
            else owner.SetWindowsVisible(Openings > 0);
            if (Openings == 0) return;
            for (int i = 0; i < meshes.Length; ++i)
            {
                var m = meshes[i];
                m.Clear();
                m.SetVertices(vertices);
                m.SetColors(colors);
                if (dome) m.SetUVs(0,paneUV);
                m.SetTriangles(triangles[i], 0);
            }
        }

        void Quad(int kind, int a, int b, int c, int d)
        {
            var t = triangles[kind];
            t.Add(a); t.Add(b); t.Add(c); t.Add(c); t.Add(d); t.Add(a);
        }

        public void Solid(Matrix4x4 pose, Bounds box)
        {
            if (Blockers >= 96) return;
            Blockers++;
            int s = vertices.Count;
            for (int j = 0; j < 8; ++j)
            {
                var v = new Vector3((j&1)==0?-1:1,(j&2)==0?-1:1,(j&4)==0?-1:1);
                vertices.Add(pose.MultiplyPoint3x4(box.center + Vector3.Scale(box.extents, v)));
                colors.Add(Color.black);
                if (dome) paneUV.Add(Vector2.zero);
            }
            Quad(1,s,s+1,s+3,s+2); Quad(1,s+4,s+5,s+7,s+6);
            Quad(1,s,s+1,s+5,s+4); Quad(1,s+2,s+3,s+7,s+6);
            Quad(1,s,s+2,s+6,s+4); Quad(1,s+1,s+3,s+7,s+5);
        }

        void AddFurniture(IReadOnlyList<WindowBox> boxes)
        {
#if ABPLAYER_PICO
            // Match Pelagic MR. PICO furniture volumes can include bare walls and cut through several windows.
            return;
#else
            if (boxes==null) return;

            foreach (var b in boxes)
            {
                if (Blockers>=96) break;
                Vector4 interior=new(0,0,0,-1);
                if (b.kind==WindowBoxKind.Panel)
                    foreach (var plane in planes)
                        if (Mathf.Abs(Vector3.Dot(plane,b.center)+plane.w)<.16f) { interior=Vector4.zero; break; }
                if (!OceanWindowFit.ShouldOccludeWindow(b,seat,interior,interior)) continue;
                int start=vertices.Count;
                OceanWindowFit.AppendWindowBox(vertices,b.kind,b.center,b.axes,b.size);
                if (start==vertices.Count) continue;
                for (int i=start;i<vertices.Count;i++)
                {
                    colors.Add(Color.black); paneUV.Add(Vector2.zero);
                    triangles[1].Add(i);
                }
                Blockers++;
            }
#endif
        }

        void PoseDome()
        {
            world.SetPositionAndRotation(tracking.TransformPoint(seat-Vector3.up*1.55f),tracking.rotation);
            if (!actor) return;
            if (visitor.gameObject.activeSelf != (stops.Count>0)) visitor.gameObject.SetActive(stops.Count>0);
            if (stops.Count==0) return;
            // Change azimuth only between visits. All open walls keep seeing the same animal.
            bool visible=actor.gameObject.activeSelf;
            if (!visible && wasVisible) stop=(stop+1)%stops.Count;
            wasVisible=visible;
            var p=stops[stop].pose;
            visitor.SetPositionAndRotation(tracking.TransformPoint(p.position),tracking.rotation*p.rotation);
        }

        void Visit(Matrix4x4 pose,Rect rect)
        {
            var n=pose.MultiplyVector(Vector3.forward).normalized;
            if (Mathf.Abs(n.y)>.18f) return;
            Vector3 local=pose.inverse.MultiplyPoint3x4(seat);
            Vector2 margin=rect.size*.22f;
            var p=pose.MultiplyPoint3x4(Vector2.Max(rect.min+margin,Vector2.Min(rect.max-margin,local)));
            if (Vector3.Dot(n,p-seat)<0) n=-n;
            planes.Add(new Vector4(n.x,n.y,n.z,-Vector3.Dot(n,p)));
            float range=(p-seat).magnitude;
            if (range<.45f || Vector3.Dot(n,facing)>.74f) return;
            float side=1-.68f*Mathf.Abs(Vector3.Dot(n,facing));
            float score=side*Mathf.Min(1,rect.width/range)*Mathf.Min(1,rect.height/1.25f)/range;
            stops.Add((new Pose(p,Quaternion.LookRotation(n,Vector3.up)),score));
        }

        public void Opening(Matrix4x4 pose, Rect rect)
        {
            if (rect.width < .68f || rect.height < .55f || Openings >= 16) return;
            Openings++;
            if (dome) Visit(pose,rect);
            const int n = 32;
            float r = Mathf.Min(.17f, .18f * Mathf.Min(rect.width, rect.height));
            int Ring(float pad, float z, Color32 color)
            {
                if (dome) z *= .35f;
                int start = vertices.Count;
                for (int j=0;j<n;j++)
                {
                    float a = (j/8 + (j%8)/7f) * Mathf.PI * .5f;
                    float x = (j<8 || j>=24 ? rect.xMax-r : rect.xMin+r) + (r+pad)*Mathf.Cos(a);
                    float y = (j<16 ? rect.yMax-r : rect.yMin+r) + (r+pad)*Mathf.Sin(a);
                    vertices.Add(pose.MultiplyPoint3x4(new Vector3(x,y,z)));
                    colors.Add(color);
                    if (dome) paneUV.Add(new Vector2(x,y)-rect.center);
                }
                return start;
            }
            int prev = Ring(.001f, .011f, new Color32(4,12,16,255));
            for (int j=1;j<n-1;j++)
            {
                triangles[0].Add(prev); triangles[0].Add(prev+j); triangles[0].Add(prev+j+1);
            }
            void Band(float p, float z, byte red, byte green, byte blue)
            {
                int next = Ring(p,z,new Color32(red,green,blue,255));
                for (int j=0;j<n;j++)
                {
                    int k = (j+1)%n;
                    Quad(2,prev+j,prev+k,next+k,next+j);
                }
                prev = next;
            }
            Band(.004f,.04f,35,64,71);
            Band(.011f,.045f,184,137,78);
            Band(.018f,.047f,84,61,43);
            Band(.045f,.041f,26,30,36);
            Band(.061f,.004f,7,10,13);
        }

#if UNITY_EDITOR
        public static void CheckDome()
        {
            var host = new GameObject("Dome check").transform;
            Transform Node(Transform t, string name)
            {
                var child = new GameObject(name).transform;
                child.SetParent(t,false);
                return child;
            }
            var setup=Node(host,"ABPWindowDome");
            Node(setup,"Fallback").gameObject.SetActive(false);
            foreach (var key in new[]{"Open","Solid","Rim","Glass"})
                Node(setup,key).gameObject.AddComponent<MeshRenderer>().enabled=false;
            Node(host,"World");
            var visit=Node(host,"Visit");
            var target=Node(Node(visit,"Encounter"),"Visitor");
            var room=Node(host,"Room");
            var w=new OceanWindows(host,null,setup) { tracking=room, facing=Vector3.forward };
            try
            {
                w.Begin();
                for (int i=0;i<4;i++)
                {
                    var rot=Quaternion.Euler(0,90*i,0);
                    w.Opening(Matrix4x4.TRS(rot*Vector3.forward*(i==1 ? 1 : 3),rot,Vector3.one), new Rect(-1,-1,2,2));
                }
                w.Opening(Matrix4x4.TRS(Vector3.up*2,Quaternion.Euler(-90,0,0),Vector3.one),new Rect(-2,-2,4,4));
                w.AddFurniture(new[]{new WindowBox(Vector3.zero,Quaternion.identity,Vector3.one,WindowBoxKind.Seating),
                    new WindowBox(Vector3.left*1.7f,Quaternion.Euler(0,35,0),Vector3.one,WindowBoxKind.Table)});
                w.Finish();
                w.PoseDome();
#if ABPLAYER_PICO
                const int expectedBlockers=0;
#else
                const int expectedBlockers=1;
#endif
                if (w.Openings!=5 || w.Blockers!=expectedBlockers || w.stops.Count!=3 || (visit.position-Vector3.right).sqrMagnitude>.0001f ||
                    (w.meshes[1].GetIndexCount(0)>0)!=(expectedBlockers>0) || w.meshes[0].uv.Length!=w.vertices.Count)
                    throw new System.Exception("Dome fit, blockers or side visit failed");
                room.rotation=Quaternion.Euler(0,60,0);
                w.PoseDome();
                if (Vector3.Distance(visit.position,room.right)>.001f) throw new System.Exception("Dome lost room pose");
                target.gameObject.SetActive(false);
                w.PoseDome();
                if (w.stop!=1) throw new System.Exception("Dome visit did not advance");
                Debug.Log("[ABPlayerEnv] Dome check passed");
            }
            finally { w.Dispose(); Object.DestroyImmediate(host.gameObject); }
        }
#endif

        public void Dispose()
        {
            source.Dispose();
            root.SetActive(false);
            foreach (var m in meshes)
                if (Application.isPlaying) Object.Destroy(m); else Object.DestroyImmediate(m);
            if (Application.isPlaying) Object.Destroy(root); else Object.DestroyImmediate(root);
        }
    }
}
