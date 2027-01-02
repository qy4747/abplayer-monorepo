using UnityEditor;
using UnityEditor.Animations;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace ABPlayer.SceneKit
{
    // A small, editable example. No custom components or ABPlayer assemblies
    // are serialized into the prefab.
    public static class StarterGallery
    {
        [MenuItem("ABPlayer/Scene Kit/Create starter gallery")]
        static void Create()
        {
            string folder=AssetDatabase.GenerateUniqueAssetPath("Assets/Gallery");
            AssetDatabase.CreateFolder("Assets",System.IO.Path.GetFileName(folder));
            Selection.activeObject=Build(folder);
        }

        public static GameObject Build(string folder)
        {
            var shader=Shader.Find("ABPlayer/Scene Kit/Screen Wash");
            Material Paint(string name,Color color,float link,float pulse)
            {
                var mat=new Material(shader) { color=color, name=name };
                mat.SetFloat("_Link",link);
                mat.SetFloat("_Reply",pulse);
                AssetDatabase.CreateAsset(mat,folder+"/"+name+".mat");
                return mat;
            }
            var slate=Paint("Slate",new Color(.065f,.1f,.145f),.045f,0);
            var jade=Paint("Jade",new Color(.12f,.25f,.265f),.09f,0);
            var brass=Paint("Brass",new Color(.91f,.68f,.4f),.14f,.29f);
            var preview=EditorSceneManager.NewPreviewScene();
            string path=folder+"/Gallery.prefab";
            try
            {
                var root=new GameObject("Gallery");
                SceneManager.MoveGameObjectToScene(root,preview);
                var cube=Resources.GetBuiltinResource<Mesh>("Cube.fbx");
                GameObject Box(string name,Material mat,Vector3 pos,Vector3 size)
                {
                    var go=new GameObject(name,typeof(MeshFilter),typeof(MeshRenderer));
                    go.transform.SetParent(root.transform,false);
                    go.transform.localPosition=pos;
                    go.transform.localScale=size;
                    go.GetComponent<MeshFilter>().sharedMesh=cube;
                    go.GetComponent<MeshRenderer>().sharedMaterial=mat;
                    return go;
                }
                Box("Floor",slate,new(0,-.1f,1),new(14,.2f,15));
                Box("Ceiling",slate,new(0,6,1),new(14,.2f,15));
                Box("Back",jade,new(0,3,-6),new(14,6,.2f));
                Box("Front",slate,new(0,3,8),new(14,6,.2f));
                var housing=new GameObject(SceneManifest.ScreenHousing);
                housing.transform.SetParent(root.transform,false);
                for (int side=-1;side<=1;side+=2)
                {
                    Box("Wall",slate,new(6.9f*side,3,1),new(.2f,6,14));
                    for (int j=0;j<6;j++)
                    {
                        Box("Fin",jade,new(6.72f*side,3,6.6f-j*2.15f),new(.28f,5.8f,1.84f));
                        Box("Wall light",brass,new(6.56f*side,3,6.6f-j*2.15f),new(.05f,3.6f,.035f));
                    }
                    Box("Border",brass,new(4.08f*side,2.86f,7.32f),new(.024f,4.69f,.025f)).transform.SetParent(housing.transform,false);
                    Box("Border",brass,new(0,2.86f+2.335f*side,7.32f),new(8.16f,.024f,.025f)).transform.SetParent(housing.transform,false);
                }
                var screen=Box(SceneManifest.Screen,slate,new(0,2.86f,7.3f),new(8,4.5f,1));
                screen.GetComponent<MeshFilter>().sharedMesh=Resources.GetBuiltinResource<Mesh>("Quad.fbx");
                screen.GetComponent<MeshRenderer>().enabled=false;
                var bar=Box("Playing",brass,new(0,.33f,7.32f),new(.3f,.035f,.045f));
                var controller=AnimatorController.CreateAnimatorControllerAtPath(folder+"/Indicator.controller");
                controller.AddParameter("ABPPlaying",AnimatorControllerParameterType.Bool);
                var machine=controller.layers[0].stateMachine;
                AnimatorState State(string name,float width)
                {
                    var clip=new AnimationClip { name=name };
                    clip.SetCurve("",typeof(Transform),"localScale.x",AnimationCurve.Constant(0,1,width));
                    AssetDatabase.CreateAsset(clip,folder+"/"+name+".anim");
                    var state=machine.AddState(name);
                    state.motion=clip;
                    return state;
                }
                var idle=State("Idle",.3f);
                var playing=State("Playing",3.6f);
                var open=idle.AddTransition(playing);
                open.hasExitTime=false;
                open.AddCondition(AnimatorConditionMode.If,0,"ABPPlaying");
                var close=playing.AddTransition(idle);
                close.hasExitTime=false;
                close.AddCondition(AnimatorConditionMode.IfNot,0,"ABPPlaying");
                bar.AddComponent<Animator>().runtimeAnimatorController=controller;
                AssetDatabase.SaveAssets();
                PrefabUtility.SaveAsPrefabAsset(root,path);
            }
            finally { EditorSceneManager.ClosePreviewScene(preview); }
            return AssetDatabase.LoadAssetAtPath<GameObject>(path);
        }
    }
}
