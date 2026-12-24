#if UNITY_EDITOR
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using ABPlayer;
using TMPro;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

/// <summary>
/// Renders a music world offline from a recorded spectrum, without the player or a headset.
/// Unity -batchmode -executeMethod MusicWorldLab.Render -labWorld EventHorizon -labSong dir -labOut dir
///   -labTimes 4,12.5 | -labRange 20,45   [-labFps 30] [-labSize 1600x900] [-labFov 75]
///   [-labYaw 0] [-labPitch 0] [-labMr] [-labHand x,y,z] [-labEye x]
/// </summary>
public static class MusicWorldLab
{
    static string Arg(string name, string fallback = "")
    {
        var args = Environment.GetCommandLineArgs();
        int i = Array.IndexOf(args, "-lab" + name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
    }

    static float Number(string text) => float.Parse(text, CultureInfo.InvariantCulture);
    static float[] Numbers(string text) => text.Split(',').Select(Number).ToArray();

    public static void Render()
    {
        int failure = 0;
        try
        {
            foreach (string name in Arg("World").Split(',')) RenderWorld((MusicStageTheme)Enum.Parse(typeof(MusicStageTheme), name));
        }
        catch (Exception error)
        {
            Debug.LogException(error);
            failure = 1;
        }
        EditorApplication.Exit(failure);
    }

    static void RenderWorld(MusicStageTheme theme)
    {
        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        string song = Arg("Song"), output = Arg("Out");
        Directory.CreateDirectory(output);
        var spectrum = File.ReadAllBytes(Path.Combine(song, "spectrum.f32"));
        int packets = spectrum.Length / 144;
        var packedFloats = new float[packets * 36];
        Buffer.BlockCopy(spectrum, 0, packedFloats, 0, packedFloats.Length * 4);
        var lyrics = LoungeLyrics.Parse(File.ReadAllText(Path.Combine(song, "song.lrc")), File.ReadAllText(Path.Combine(song, "song.en.lrc")));
        var labScore = MusicScore.FromSpectrumTimeline(packedFloats, 72f, lyrics?.Lines);

        var size = Arg("Size", "1600x900").Split('x').Select(int.Parse).ToArray();
        var target = new RenderTexture(size[0], size[1], 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB) { antiAliasing = 4 };
        var camera = new GameObject("Eye").AddComponent<Camera>();
        camera.clearFlags = CameraClearFlags.SolidColor;
        bool mr = Environment.GetCommandLineArgs().Contains("-labMr");
        camera.backgroundColor = mr ? new Color(.42f, .4f, .38f) : Color.black;
        camera.fieldOfView = Number(Arg("Fov", "75"));
        camera.nearClipPlane = .05f;
        camera.farClipPlane = 300;
        camera.targetTexture = target;
        camera.transform.SetPositionAndRotation(new Vector3(Number(Arg("Eye", "0")), 0, 0),
            Quaternion.Euler(Number(Arg("Pitch", "0")), Number(Arg("Yaw", "0")), 0));

        var stage = new GameObject("Stage").transform;
        var font = AssetDatabase.LoadAssetAtPath<TMP_FontAsset>("Assets/ABPlayer/Fonts/TMP/NotoSansSC-Regular.asset");
        var rig = new MusicWorldRig(stage, font);
        rig.Select(theme);

        string range = Arg("Range");
        float fps = Number(Arg("Fps", "30"));
        float[] wanted = range == "" ? Numbers(Arg("Times", "10")) : null;
        float[] span = range == "" ? new[] { 0f, wanted.Max() + .001f } : Numbers(range);
        var palette = Arg("Palette", "1,.48,.2;.72,.16,.42;.25,.62,1").Split(';').Select(Numbers).Select(c => new Color(c[0], c[1], c[2])).ToArray();
        string hand = Arg("Hand");
        var palm = hand == "" ? Vector4.zero : new Vector4(Numbers(hand)[0], Numbers(hand)[1], Numbers(hand)[2], 1);

        var raw = new float[36];
        var smooth = new float[36];
        var readback = new Texture2D(size[0], size[1], TextureFormat.RGB24, false);
        float step = 1 / (range == "" ? 60 : fps);
        int frameCount = 0, shot = 0;
        for (int i = 0; i * step <= span[1]; i++)
        {
            float t = i * step;
            Buffer.BlockCopy(spectrum, Mathf.Min(packets - 1, (int)(t * 72)) * 144, raw, 0, 144);
            LoungeStageRules.SmoothSpectrumFrame(raw, smooth, step);
            rig.Tick(new MusicFrame
            {
                dt = step, fade = 1, playing = true, words = true, passthrough = mr,
                positionMs = (long)(t * 1000), durationMs = packets * 1000L / 72,
                a = palette[0], b = palette[1], c = palette[2], leftHand = palm,
                leftEye = camera.transform.position, rightEye = camera.transform.position
            }, smooth, lyrics, "回声之海", "ABPlayer", labScore);

            bool keep = wanted == null ? t >= span[0] : shot < wanted.Length && t + step * .5f >= wanted[shot];
            if (!keep) continue;
            camera.Render();
            RenderTexture.active = target;
            readback.ReadPixels(new Rect(0, 0, size[0], size[1]), 0, 0);
            readback.Apply(false);
            string name = wanted == null ? $"{theme}-{frameCount++:0000}.jpg" : $"{theme}-{wanted[shot++]:000.0}.png";
            File.WriteAllBytes(Path.Combine(output, name), wanted == null ? readback.EncodeToJPG(94) : readback.EncodeToPNG());
        }
        rig.Release();
        foreach (var shader in Resources.LoadAll<Shader>("Shaders/MusicWorlds"))
            foreach (var message in ShaderUtil.GetShaderMessages(shader))
                Debug.LogError("LAB " + shader.name + ": " + message.message + " line " + message.line);
        Debug.Log("LAB finished " + theme);
    }
}
#endif
