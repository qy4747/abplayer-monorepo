using UnityEngine;
using static UnityEngine.Mathf;
using static UnityEngine.Vector3;

namespace ABPlayer.Editor
{
    sealed partial class VenueGeometry
    {
        internal sealed partial class ScreeningMesh
        {
            // Twin banks of long pleats bracket the screen, with a concealed ceiling track.
            void Drape(int side)
            {
                Vector3 Fold(float u,float v)
                {
                    float a=u*PI*11;
                    float f=a+.16f*Sin(1.7f*a+v)+.34f*(1-v)*Sin(5*u+2*v);
                    float depth=.069f*Cos(f)+.017f*Cos(2*f+.2f);
                    float hem=.006f*Cos(a)+.003f*Sin(5*a);
                    return new Vector3(side*(1.7f+.91f*u-.027f*(1-v)*Cos(5*u)),
                        .023f+v*2.665f+hem*(1-v),3.141f+depth*(1.13f-.22f*v)-.055f*Pow(1-v,5));
                }
                Grid(111,23,Fold,back,1.94f,2.65f,Velvet);
                Cord(Ash,.0024f,120,t=>Fold(t,.025f)+back*.003f,up);
            }

            void Architecture()
            {
                const float width=HalfWidth*2, length=FrontWall-BackWall, middle=(FrontWall+BackWall)/2;
                var carpet=new Surface(0x787575,1.37f);
                Plane(new(0,0,middle),forward*length,right*width,carpet,.074f);
                Plane(new(0,Ceiling,middle),right*width,forward*length,Wool);
                Plane(new(0,Ceiling/2,FrontWall),right*width,down*Ceiling,Ash);
                Plane(new(0,Ceiling/2,BackWall),right*width,up*Ceiling,Ash);

                // Floating ceiling rafts and two continuous, indirectly lit coves.
                for(int i=-2;i<=2;i++)
                    Block(i*.735f,2.727f,.54f,.719f,.094f,4.57f,new Surface(i==0 ? 0xc9c7c2 : 0xbab8b5,.65f),.026f,.24f);
                for(int side=-1;side<=1;side+=2)
                {
                    Plane(new(side*HalfWidth,Ceiling/2,middle),forward*(side*length),up*Ceiling,Trim);
                    Block(2.326f*side,2.657f,middle,.507f,.20f,length,Wool,.009f,.28f);
                    Block(2.053f*side,2.603f,middle,.052f,.096f,length,OakGrey,.008f,.34f);
                    Block(1.997f*side,2.631f,middle,.071f,.012f,length,Cove);
                    Block(2.533f*side,.143f,middle,.095f,.286f,length,OakGrey,.009f,.21f);
                    Block(2.472f*side,.252f,middle,.074f,.019f,length,Marker);
                    // Alternating padded piers and recessed fluted PET felt diffusers.
                    for(int i=0;i<7;i++)
                    {
                        float z=-1.74f+i*.762f;
                        bool fluted=i%2==0;
                        var color=new Surface(fluted ? 0x838284 : 0xd1cfc9,.56f);
                        for(int tier=0;tier<2;tier++)
                        {
                            float joint=fluted ? 1.876f : 1.032f;
                            float from=tier==0 ? .311f : joint;
                            float to=tier==0 ? joint : 2.568f;
                            if(fluted)
                            {
                                if(tier==1) continue;
                                to=2.568f;
                                float Relief(float u) => .047f*(.5f+.5f*Cos(2*PI*8*u));
                                Grid(64,CeilToInt((to-from)*10f),(u,v)=>new Vector3(
                                    side*(2.499f+Relief(u)),Lerp(from+.008f,to-.008f,v),z+(u-.5f)*.746f),
                                    left*side,.98f,to-from,color);
                            }
                            else Block(2.486f*side,(from+to)*.5f,z,.163f,to-from-.014f,.75f,color,.041f,.119f,.012f);
                        }
                        Block(2.472f*side,1.432f,z+.381f,.067f,2.243f,.012f,OakGrey);
                        if(!fluted)
                        {
                            // Diffused opal wall lights in rebated brass channels.
                            Block(2.386f*side,1.73f,z,.036f,.894f,.106f,Iron,.012f);
                            Block(2.357f*side,1.73f,z,.028f,.875f,.076f,Brass,.008f);
                            Block(2.332f*side,1.73f,z,.042f,.764f,.056f,Lamp,.018f);
                        }
                    }
                    foreach(float z in new[] { -1.08f,.62f,2.26f })
                    {
                        var p=new Vector3(side*2.262f,2.556f,z);
                        Spin(p,down,Iron,28,(.071f,0),(.071f,.008f),(.042f,.008f),(.031f,.001f));
                        Spin(p,down,Lamp,24,(.031f,.002f),(0,.002f));
                    }
                    Drape(side);
                }
                // Rear sound traps, access door, handle and projector housing.
                for(int j=0;j<8;j++)
                {
                    float x=-1.246f+.492f*j;
                    Block(x,1.32f,-2.034f,.477f,2.51f,.164f,j%2==0 ? Velvet : Wool,.055f,.134f);
                }
                Block(-1.944f,1.18f,-2.058f,.881f,2.36f,.1f,OakGrey,.01f,.12f);
                Block(-1.636f,1.062f,-1.974f,.045f,.35f,.065f,Brass,.012f);
                Block(-1.728f,1.07f,-1.919f,.216f,.035f,.057f,Iron,.012f);
                for(int i=0;i<2;i++) Block(i==0 ? -.125f:.125f,2.562f,-1.659f,.04f,.291f,.06f,Iron);
                Block(0,2.342f,-1.651f,.59f,.196f,.434f,Pearl,.044f,.11f);
                Block(0,2.347f,-1.429f,.52f,.139f,.022f,Iron,.01f);
                for(int i=0;i<2;i++)
                for(int j=0;j<9;j++) Block((i==0?-1:1)*(.107f+.016f*j),2.344f,-1.416f,.007f,.094f,.008f,Ash);
                Spin(new(0,2.342f,-1.42f),forward,Iron,36,(.079f,0),(.079f,.036f),(.06f,.037f),(.05f,.015f));
                Spin(new(0,2.342f,-1.42f),forward,new Surface(0x596377,0,.98f),36,(.051f,.02f),(.032f,.024f),(0,.026f));
            }

            void Driver(float x,float y,float r)
            {
                var p=new Vector3(x,y,0);
                // Rim, toroidal rubber suspension, sloped paper cone and convex dust cap.
                Spin(p,back,Iron,36,(r,-.005f),(r,.006f),(.944f*r,.012f),(.83f*r,.014f));
                Spin(p,back,new Surface(0x9e9585,0,.74f),36,(r*.97f,.012f),(.925f*r,.012f));
                Spin(p,back,new Surface(0x262629,0,.22f),36,(r*.92f,.011f),(.86f*r,.018f),(.78f*r,.019f),(.7f*r,.012f));
                Spin(p,back,new Surface(0x535359,.15f,.17f),36,(r*.71f,.012f),(.3f*r,.004f),(.21f*r,.002f));
                Spin(p,back,new Surface(0x262628,0,.5f),32,(r*.33f,.004f),(.24f*r,.012f),(0,.017f));
            }

            void Stage()
            {
                float w=FixedVenueAdapter.Width*ScreeningRoom.Scale;
                float h=FixedVenueAdapter.Height*ScreeningRoom.Scale;
                var p=ScreeningRoom.Centre;
                int housingVertexStart=pos.Count;
                housingIndexStart=index.Count;
                // Stretch frame set back from the exact video aperture with black velvet masking.
                Block(0,p.y,p.z+.089f,w+.179f,h+.179f,.15f,Trim,.026f,.165f);
                Block(0,p.y,p.z+.016f,w+.024f,h+.024f,.022f,new Surface(0xe9e8e5,.19f),.006f,.09f);
                for(int side=-1;side<=1;side+=2)
                {
                    Block(0,p.y+side*(h*.5f+.036f),p.z+.014f,w+.144f,.072f,.036f,Trim,.008f,.15f);
                    Block(side*(w*.5f+.036f),p.y,p.z+.014f,.072f,h,.036f,Trim,.008f,.15f);
                }
                housingIndexEnd=index.Count;
                for(int v=housingVertexStart;v<pos.Count;v++)
                {
                    var c=paint[v];
                    paint[v]=new Color32(c.r,c.g,c.b,0);
                }
                Block(0,2.568f,3.282f,5.05f,.147f,.396f,Ash,.015f,.32f);
                Block(0,2.55f,3.056f,3.52f,.011f,.041f,Cove);

                // Low floating AV console and slatted acoustic doors.
                Block(0,.113f,3.038f,3.08f,.18f,.484f,Iron,.02f,.18f);
                Block(0,.09f,2.791f,3.03f,.012f,.043f,Marker);
                Block(0,.18f,3.042f,3.28f,.135f,.596f,OakGrey,.016f,.105f);
                Block(0,.242f,3.045f,3.32f,.042f,.628f,new Surface(0xb6afa5,0,.19f),.009f,.089f);
                for(int side=-1;side<=1;side+=2)
                {
                    for(int i=0;i<33;i++)
                        Block(side*(.425f+i*.036f),.176f,2.733f,.024f,.107f,.029f,OakGrey);
                    Move(side>0 ? ScreeningRoom.RightDriver : ScreeningRoom.LeftDriver,side*21);
                    Block(0,-.42f,.181f,.263f,1.073f,.358f,Pearl,.03f,.076f);
                    Block(0,-.422f,.023f,.248f,1.041f,.049f,new Surface(0x38383b,0,.21f),.022f,.089f);
                    Block(0,-.97f,.152f,.311f,.04f,.417f,Iron,.013f);
                    for(int j=-1;j<=1;j+=2)
                    for(int k=0;k<2;k++)
                        Spin(new(.115f*j,-.989f,.014f+.285f*k),down,Brass,12,(.02f,0),(.016f,.025f),(0,.025f));
                    // Keep the front of each driver at, or ahead of, its baffle.
                    placement=placement*Matrix4x4.Translate(back*.003f);
                    Driver(0,0,.057f);
                    Driver(0,-.192f,.103f);
                    Driver(0,-.49f,.103f);
                    Driver(0,-.72f,.103f);
                    Block(0,-.872f,-.003f,.045f,.011f,.005f,Brass);
                    Move();
                }
                // A small pair of slipcased monographs and a hand-thrown stoneware
                // bowl break the symmetry without rising into the sightline.
                Move(new Vector3(-1.104f,.263f,2.967f),4);
                Block(0,.026f,0,.416f,.052f,.298f,new Surface(0x646264,.26f),.005f);
                Block(-.12f,.026f,-.15f,.107f,.005f,.003f,Brass);
                Block(.152f,.026f,-.15f,.011f,.049f,.003f,Ash);
                Move(new Vector3(-1.084f,.315f,2.961f),-4);
                Block(0,.022f,0,.368f,.044f,.247f,new Surface(0xd2cabb,.28f),.004f);
                for(int i=0;i<3;i++) Block(-.137f+i*.013f,.022f,-.124f,.006f,.04f,.002f,OakGrey);
                Move(new Vector3(1.175f,.263f,2.973f));
                Spin(zero,up,new Surface(0x99958f,0,.32f),48,
                    (.073f,0),(.074f,.011f),(.111f,.021f),(.146f,.043f),(.174f,.078f),
                    (.184f,.108f),(.179f,.11f),(.16f,.077f),(.128f,.048f),(.075f,.028f),(0,.024f));
                Spin(zero,up,Brass,48,(.184f,.106f),(.184f,.109f),(.178f,.111f));
                Move(ScreeningRoom.CentreDriver);
                Block(0,0,.114f,.771f,.209f,.224f,Iron,.026f,.09f);
                Driver(0,0,.054f);
                Driver(-.232f,0,.087f);
                Driver(.232f,0,.087f);
                Move();
                Block(0,.174f,2.728f,.769f,.11f,.049f,Iron,.012f);
                Spin(new(.312f,.176f,2.70f),back,Brass,24,(.035f,0),(.035f,.018f),(.031f,.021f),(0,.021f));
                for(int j=0;j<5;j++)
                    Block(-.277f+j*.016f,.176f,2.701f,.008f,.006f,.008f,Marker);
            }
        }
    }
}
