using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;
using UnityEngine.Rendering;

namespace ABPlayer.Editor
{
    // Tools/Starsea/export.py writes SEA1. Tools/Emberlake/camp.py adds a detail map in SEA2.
    // SEA3 appends authored normals after each index buffer for view-dependent highlights.
    [ScriptedImporter(2, "abshow")]
    public sealed class StarseaImporter : ScriptedImporter
    {
        public override void OnImportAsset(AssetImportContext ctx)
        {
            using var file = File.OpenRead(ctx.assetPath);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var input = new BinaryReader(gzip);
            uint magic = input.ReadUInt32();
            bool normals = magic == 0x33414553;
            bool detailMaps = normals || magic == 0x32414553;
            if (!detailMaps && magic != 0x31414553) throw new InvalidDataException(ctx.assetPath);
            int groups = input.ReadInt32();
            if (groups <= 0 || groups > 32) throw new InvalidDataException("Invalid batch count");
            var pos = new List<Vector3>();
            var colors = new List<Color32>();
            var uv = new List<Vector2>();
            var cues = new List<Vector4>();
            var directions = normals ? new List<Vector3>() : null;
            var indices = new int[groups][];
            string folder = Path.GetDirectoryName(ctx.assetPath).Replace('\\','/') + "/";
            string venue = Path.GetFileNameWithoutExtension(ctx.assetPath);
            string shaderPath = folder+venue+".shader";
            ctx.DependsOnArtifact(shaderPath);
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(shaderPath);
            if (!shader) throw new InvalidDataException("Missing shader: "+shaderPath);
            Texture2D ReadMap(string fileName)
            {
                if (fileName != Path.GetFileName(fileName)) throw new InvalidDataException(fileName);
                ctx.DependsOnArtifact(folder+fileName);
                var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(folder+fileName);
                if (!tex) throw new InvalidDataException(fileName);
                return tex;
            }
            for (int s=0; s<groups; s++)
            {
                bool blended = input.ReadBoolean();
                int style = input.ReadByte();
                string map = input.ReadString();
                var mat = new Material(shader) { name = "Batch"+s.ToString("D2"), renderQueue = blended ? 2650 : 2000 };
                mat.SetFloat("_Add",blended ? 1 : 0);
                mat.SetFloat("_Write",blended ? 0 : 1);
                mat.SetFloat("_Style",style);
                if (venue == "Starsea" && style == 3) mat.EnableKeyword("STARSEA_BOWL");
                if (map.Length > 0) mat.mainTexture = ReadMap(map);
                if (detailMaps)
                {
                    string detail = input.ReadString();
                    if (detail.Length > 0) mat.SetTexture("_Detail", ReadMap(detail));
                    // Static sky glints must sit behind the forest and needles.
                    if (style == 8) mat.renderQueue = 2580;
                    if (style == 5 || style == 9)
                    {
                        mat.renderQueue = style == 5 ? 2600 : 2610;
                        mat.SetFloat("_Add",(float)BlendMode.OneMinusSrcAlpha);
                    }
                }
                ctx.AddObjectToAsset(mat.name,mat);
                int n=input.ReadInt32(), count=input.ReadInt32(), start=pos.Count;
                if (n<=0 || n>300000-start || count<=0 || count>900000 || count%3!=0)
                    throw new InvalidDataException("Invalid geometry counts");
                for (int j=0;j<n;j++)
                {
                    pos.Add(new Vector3(input.ReadSingle(),input.ReadSingle(),input.ReadSingle()));
                    colors.Add(new Color32(input.ReadByte(),input.ReadByte(),input.ReadByte(),input.ReadByte()));
                    uv.Add(new Vector2(input.ReadSingle(),input.ReadSingle()));
                    cues.Add(new Vector4(input.ReadSingle(),input.ReadSingle(),input.ReadSingle(),input.ReadSingle()));
                }
                indices[s]=new int[count];
                for (int j=0;j<count;j++)
                {
                    int i=input.ReadInt32();
                    if ((uint)i>=(uint)n) throw new InvalidDataException("Bad vertex index");
                    indices[s][j]=start+i;
                }
                if (normals)
                    for (int j=0;j<n;j++)
                        directions.Add(new Vector3(input.ReadSingle(),input.ReadSingle(),input.ReadSingle()));
                if (venue == "Starsea" && blended && (map == "beam.png" || map == "bloom.png"))
                {
                    mat.EnableKeyword("STARSEA_RIG");
                    if (map == "beam.png")
                    {
                        const string flow = "Assets/Environments/Emberlake/flow.png";
                        ctx.DependsOnArtifact(flow);
                        mat.SetTexture("_StarFlow", AssetDatabase.LoadAssetAtPath<Texture2D>(flow));
                    }
                    AppendShow(map == "bloom.png", pos, colors, uv, cues, ref indices[s]);
                }
            }
            var mesh=new Mesh { name=venue, indexFormat=pos.Count < 65536 ? IndexFormat.UInt16 : IndexFormat.UInt32 };
            mesh.SetVertices(pos);
            mesh.SetColors(colors);
            if (normals) mesh.SetNormals(directions);
            mesh.SetUVs(0,uv);
            mesh.SetUVs(1,cues);
            mesh.subMeshCount=groups;
            for (int s=0;s<groups;s++) mesh.SetTriangles(indices[s],s,false);
            mesh.RecalculateBounds();
            var bounds=mesh.bounds;
            bounds.Expand(new Vector3(.5f,5,.5f));
            mesh.bounds=bounds;
            mesh.UploadMeshData(true);
            ctx.AddObjectToAsset("Arena",mesh);
            ctx.SetMainObject(mesh);
        }

        // Keep both additive batches. Each extra quad stores one anchor and one motion descriptor.
        static void AppendShow(bool bloom, List<Vector3> positions, List<Color32> colors,
            List<Vector2> uv, List<Vector4> cues, ref int[] triangles)
        {
            var indices = new List<int>(triangles);
            void Quad(Vector3 anchor, Color32 color, Vector3 motion, int kind)
            {
                int i = positions.Count;
                for (int corner = 0; corner < 4; corner++)
                {
                    positions.Add(anchor);
                    colors.Add(color);
                    uv.Add(new Vector2(corner == 1 || corner == 2 ? 1 : 0, corner >> 1));
                    cues.Add(new Vector4(motion.x, motion.y, motion.z, -kind));
                }
                indices.Add(i); indices.Add(i+1); indices.Add(i+2);
                indices.Add(i); indices.Add(i+2); indices.Add(i+3);
            }
            Color32 ice = new(130,189,255,255), pink = new(255,130,192,255), gold = new(255,187,106,255);
            Color32[] paper = { ice, pink, gold, new(132,255,221,255), new(191,137,255,255) };
            void Lamp(Vector3 origin, Color32 color, Vector3 target)
            {
                if (!bloom) Quad(origin, color, target, 1);
                else
                {
                    Quad(origin, color, new Vector3(1.12f,1.7f,0), 2);
                    Quad(origin, new Color32(255,231,219,255), new Vector3(.23f,4.5f,0), 2);
                }
            }
            var random = new System.Random(812);
            float Next() => (float)random.NextDouble();
            for (int side = -1; side <= 1; side += 2)
            {
                for (int i = 0; i < 5; i++)
                    Lamp(new Vector3(side*(1.06f+2.12f*i),13.72f,18.32f), i%2==0 ? ice : pink,
                        new Vector3(side*(2+2.4f*i),side*(i%2==0 ? -10 : 10),i));
                Lamp(new Vector3(side*4.675f,.58f,16.08f),gold,new Vector3(side*1.17f,.055f,8.12f));
                Lamp(new Vector3(side*6.875f,.58f,16.08f),pink,new Vector3(side*12.5f,.46f,6.8f));
                Lamp(new Vector3(side*9.075f,.58f,16.08f),ice,new Vector3(side*18,4.6f,11.4f));
                for (int i=0; i<2; i++)
                    Quad(new Vector3(side*(10.81f+1.94f*i),.57f,15.4f-i*.55f),Color.white,
                        new Vector3(.16f*i,5.3f-i*.82f,.54f+side*.27f+i*.8f),bloom ? 9 : 8);
                if (!bloom)
                    for (int i=0;i<224;i++)
                        Quad(new Vector3(side*10.94f,.76f,15.62f),paper[i%paper.Length],
                            new Vector3(Next(),Next(),Next()*6.28318f),4);
            }
            random = new System.Random(934); // Match each spark's head and trail across the two batches.
            for (int j=-2;j<=2;j++)
            {
                var center = new Vector3(j*5.25f,16.26f-.73f*Mathf.Abs(j),17.8f-.95f*Mathf.Abs(j));
                Color32 shell = j==0 ? gold : Mathf.Abs(j)==1 ? pink : ice;
                if (bloom) Quad(center,shell,Vector3.zero,5);
                else Quad(center,gold,Vector3.zero,6);
                int rays = j==0 ? 144 : 100;
                for (int i=0;i<rays;i++)
                {
                    float z = (2f*i+1)/rays-1, r = Mathf.Sqrt(1-z*z);
                    float a = i*2.39996f+Next()*.08f;
                    var ray = new Vector3(Mathf.Cos(a)*r,Mathf.Sin(a)*r,.72f*z);
                    ray *= (1.86f+Next()*1.52f)*(j==0 ? 1.31f : 1);
                    Quad(center,i%4==0 ? gold : shell,ray,bloom ? 7 : 3);
                }
            }
            random = new System.Random(1993);
            for (int i=0;i<320;i++)
            {
                // Near the screen, bias streaks towards the top of the seated field of view.
                float z = i%3==0 ? -16f+28f*Next() : 13.5f+4.4f*Next();
                var start = new Vector3(39f*Next()-16.1f,(i%3==0 ? 23f : 20f)+4f*Next(),z);
                bool dust = i<64;
                Quad(start,dust ? ice : i%5==0 ? new Color32(255,232,179,255) : gold,
                    new Vector3(Next(),Next(),dust ? -1 : 1),bloom ? 11 : 10);
            }
            triangles = indices.ToArray();
        }
    }
}
