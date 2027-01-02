#if ABPLAYER_PICO
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace ABPlayer
{
    internal sealed class PicoScreenLight
    {
        const HideFlags Runtime = HideFlags.HideAndDontSave;
        internal const int MaxTriangles = 64;
#if DEVELOPMENT_BUILD
        readonly Vector4[] plane = new Vector4[MaxTriangles];
        readonly Vector4[] u = new Vector4[MaxTriangles];
        readonly Vector4[] v = new Vector4[MaxTriangles];
#endif
        Material composite, meshVideo;
        Mesh cube;
        MeshRenderer backdrop;
        int buffer = -1;
        bool failed;
        public int Frame => buffer;
        public long Sequence { get; private set; }
        public long Pts { get; private set; }
        public bool SyncedRgb { get; private set; }
        public int Triangles { get; private set; }
        public int Tops { get; private set; }
        public bool Active => backdrop && backdrop.enabled;
#if DEVELOPMENT_BUILD
        // Historical area-light probes are isolated from playback.
        internal static void SamplePanel(Texture rgb, Material material, RenderTexture samples,
            RenderTexture emitters)
        {
            Graphics.Blit(rgb,samples,material,0);
            Graphics.Blit(samples,emitters,material,2);
        }

#endif

        bool Create()
        {
            if (backdrop) return true;
            if (failed) return false;
            var b = Resources.Load<Shader>("Shaders/PicoRoomComposite");
            if (!b || !b.isSupported)
            {
                Debug.LogWarning("[ABPLight] passthrough aperture shader unavailable");
                failed = true;
                return false;
            }
            composite = new Material(b) { hideFlags = Runtime };
            var go = new GameObject("PICO room composite") { hideFlags = Runtime };
            cube = new Mesh {
                name = "ABP receiver directions", hideFlags = Runtime,
                vertices = new[] {new Vector3(-1,-1,-1),new Vector3(1,-1,-1),new Vector3(1,1,-1),new Vector3(-1,1,-1),
                                  new Vector3(-1,-1,1),new Vector3(1,-1,1),new Vector3(1,1,1),new Vector3(-1,1,1)},
                triangles = new[] {0,1,2,0,2,3, 4,5,6,4,6,7, 0,1,5,0,5,4, 2,3,7,2,7,6, 1,2,6,1,6,5, 0,3,7,0,7,4}
            };
            go.AddComponent<MeshFilter>().sharedMesh = cube;
            backdrop = go.AddComponent<MeshRenderer>();
            backdrop.enabled = false;
            backdrop.sharedMaterial = composite;
            backdrop.allowOcclusionWhenDynamic = false;
            backdrop.shadowCastingMode = ShadowCastingMode.Off;
            backdrop.receiveShadows = false;
            backdrop.lightProbeUsage = LightProbeUsage.Off;
            backdrop.reflectionProbeUsage = ReflectionProbeUsage.Off;
            return true;
        }

#if DEVELOPMENT_BUILD
        // Triangle plane and two linear functions returning barycentric
        // coordinates. Rebuild only on room / tracking origin / panel changes.
        int Encode(IList<Vector3> points, Matrix4x4 transform, int count)
        {
            if (points != null)
            {
                for (int i=0; i+2<points.Count && count<MaxTriangles; i+=3)
                {
                    Vector3 a = transform.MultiplyPoint3x4(points[i]);
                    Vector3 ab = transform.MultiplyPoint3x4(points[i+1])-a;
                    Vector3 ac = transform.MultiplyPoint3x4(points[i+2])-a;
                    var n = Vector3.Cross(ab,ac);
                    float area2 = n.sqrMagnitude;
                    if (!(area2 > 1e-10f)) continue;
                    var tu = Vector3.Cross(ac,n)/area2;
                    var tv = Vector3.Cross(n,ab)/area2;
                    n.Normalize();
                    plane[count] = new Vector4(n.x,n.y,n.z,-Vector3.Dot(n,a));
                    u[count] = new Vector4(tu.x,tu.y,tu.z,-Vector3.Dot(tu,a));
                    v[count] = new Vector4(tv.x,tv.y,tv.z,-Vector3.Dot(tv,a));
                    count++;
                }
            }
            return count;
        }

        internal void BindReceivers(Material mat, IList<Vector3> walls, IList<Vector3> tops, Matrix4x4 transform)
        {
            Triangles = Encode(walls,transform,0);
            Tops = Encode(tops,transform,Triangles)-Triangles;
            mat.SetInt("_Triangles",Triangles);
            mat.SetInt("_TopCount",Tops);
            if (Triangles+Tops == 0) return;
            mat.SetVectorArray("_Plane",plane);
            mat.SetVectorArray("_BaryU",u);
            mat.SetVectorArray("_BaryV",v);
        }

#endif

        void BindMesh(Material mat, bool occlude = false)
        {
            if (meshVideo != mat)
            {
                if (meshVideo)
                {
                    meshVideo.DisableKeyword("ABP_PICO_ROOM_MESH");
                    meshVideo.SetFloat("_SrcBlendAlpha",(float)BlendMode.One);
                    meshVideo.SetFloat("_DstBlendAlpha",(float)BlendMode.OneMinusSrcAlpha);
                }
                meshVideo = mat;
                if (mat) mat.EnableKeyword("ABP_PICO_ROOM_MESH");
            }
            if (!mat) return;
            // The backdrop stores the final straight-alpha coverage, so the
            // foreground contributes only the complementary RGB fraction.
            // Occluded pixels never run the video fragment, so only the visible mesh can write its alpha.
            mat.SetFloat("_SrcBlendAlpha",(float)(occlude ? BlendMode.One : BlendMode.Zero));
            mat.SetFloat("_DstBlendAlpha",(float)(occlude ? BlendMode.OneMinusSrcAlpha : BlendMode.One));
            if (mat.HasProperty("_PremultiplyAlpha"))
            {
                mat.SetFloat("_SrcBlend",(float)BlendMode.SrcAlpha);
                mat.SetFloat("_DstBlend",(float)BlendMode.OneMinusSrcAlpha);
                mat.SetFloat("_PremultiplyAlpha",0);
            }
        }

        public bool Render(Camera head, Relighted scene, MyVulkanSurfacePlugin player,
            float ambient, float blend)
        {
            var screen = scene.screenTransform;
            bool native = player.FlatOverlayVisible;
            var mesh = !native && screen && screen.TryGetComponent<MeshRenderer>(out var renderer) ? renderer.sharedMaterial : null;
            if (!head || !screen || !player.VideoTexture || !Create()) { Stop(); return false; }
            var size = screen.lossyScale;
            var local = screen.localScale;
            if (Mathf.Abs(size.y) < .01f || Mathf.Abs(local.y) < .001f) { Stop(); return false; }
            player.PresentedLightSource(mesh,out var seq,out var pts,out var syncedRgb);
            Sequence = seq;
            Pts = pts;
            SyncedRgb = syncedRgb;
            buffer = syncedRgb ? (int)(seq & int.MaxValue) : player.NativeBuffersThisSelection;
            int format = syncedRgb ? 0 : player.VideoTextureLayout;
            bool occlude = mesh && EnvironmentScreenHole.RoomForeground;
            BindMesh(mesh, occlude);
            bool feather = Relighted.IsVideoFeatherEnabled();
            bool outward = feather && Relighted.GetOutwardFeatherMode();
            float crop = native && (feather || player.StereoLayout != 0) && !(format != 0 && player.NativeEyeFlatten>=1f)
                ? player.PicoFlatCrop : 0;
            float radius = !feather || outward ? Relighted.CleanCornerMetres : player.FlatJavaCornerR;
            float visibility = Relighted.GetCurrentFlatVideoVisualAlpha();
            Shader.SetGlobalVector("_ABPPanel",new Vector4(Mathf.Abs(local.x)*.5f,Mathf.Abs(local.y)*.5f,crop,radius));
            Shader.SetGlobalVector("_ABPStyle",new Vector4(feather ? 1:0,outward ? 1:0,blend,visibility));
            var glow = Relighted.GetSptialVideoGlowingMaterial();
            Shader.SetGlobalVector("_ABPFocus",new Vector4(glow ? glow.GetFloat("_Immersive") : 0,
                glow ? glow.GetFloat("_SliderValue") : .61146724f,0,0));
            Shader.SetGlobalVector("_ABPTransport",new Vector4(ambient,0,native ? 0:1,occlude ? 1:0));
            Shader.SetGlobalTexture("_ABPPerimeter",scene.filteredsmooth32Texture);
            composite.SetVector("_ABPOrigin",screen.position);
            composite.SetVector("_ABPRight",screen.right);
            composite.SetVector("_ABPUp",screen.up);
            composite.SetVector("_ABPAway",screen.forward);
            composite.SetFloat("_ABPScale",Mathf.Abs(local.y/size.y));
            backdrop.transform.position = head.transform.position;
            backdrop.enabled = true;
            return true;
        }

        public void Stop()
        {
            if (backdrop) backdrop.enabled = false;
            BindMesh(null);
            buffer = -1;
            Sequence = Pts = -1;
            SyncedRgb = false;
            Triangles = Tops = 0;
        }

        public void Dispose()
        {
            Stop();
            if (backdrop) Object.Destroy(backdrop.gameObject);
            if (cube) Object.Destroy(cube);
            if (composite) Object.Destroy(composite);
            Shader.SetGlobalTexture("_ABPPerimeter",Texture2D.blackTexture);
        }
    }
}
#endif
