#if ABPLAYER_PICO
using System;
using ByteDance.PICO.XR;
using UnityEngine;

// Cold launch with an integer abplayer_xr_check nonce. Only aggregate counters leave
// the test, never stereo images or a log of individual head/eye coordinates.
public sealed class PicoXrProbe
{
    internal static PicoXrProbe Panel, Video;
    readonly int nonce;
    readonly string kind;
    readonly float[] intervals = new float[512];
    readonly double deadline;
    double start, last;
    int samples, firstFrame, invalid, rejected, currentId, currentPacking;
    Vector3 panel, head;
    Quaternion rotation, headRotation;
    float drift, turn, movement, headTurn, longest;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    static void Init()
    {
        Panel = Video = null;
#if UNITY_ANDROID && !UNITY_EDITOR
        try
        {
            using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
            using var activity = player.GetStatic<AndroidJavaObject>("currentActivity");
            using var intent = activity.Call<AndroidJavaObject>("getIntent");
            int token = intent.Call<int>("getIntExtra", "abplayer_xr_check", 0);
            if (token <= 0) return;
            intent.Call("removeExtra", "abplayer_xr_check");
            Panel = new PicoXrProbe(token, "panel");
            Video = new PicoXrProbe(token, "video");
            Debug.Log($"[ABPXr] run={token} start");
        }
        catch (Exception ex) { Debug.LogWarning($"[ABPXr] launch check unavailable: {ex.GetType().Name}"); }
#endif
    }

    PicoXrProbe(int token, string name)
    {
        nonce = token;
        kind = name;
        deadline = Time.realtimeSinceStartupAsDouble + 40;
    }

    static Vector3 Position(PxrPosef p) => new(p.position.x, p.position.y, p.position.z);
    static Quaternion Rotation(PxrPosef p) => new(p.orientation.x, p.orientation.y, p.orientation.z, p.orientation.w);
    static bool Valid(PxrPosef p) => Position(p).sqrMagnitude < 1e8f &&
        Mathf.Abs(Quaternion.Dot(Rotation(p), Rotation(p)) - 1f) < .001f;

    internal static bool ValidQuad(in PxrLayerQuad2 q, int packing, int width, int height)
    {
        const PxrLayerSubmitFlags bad = PxrLayerSubmitFlags.PxrLayerFlagHeadLocked |
            PxrLayerSubmitFlags.PxrLayerFlagLayerPoseNotInTrackingSpace |
            PxrLayerSubmitFlags.PxrLayerFlagUseExternalHeadPose;
        if ((q.header.layerFlags & (uint)bad) != 0 || !Valid(q.poseLeft) || !Valid(q.poseRight) ||
            !Valid(q.header.headPose) || !(q.sizeLeft.x > 0 && q.sizeLeft.y > 0) ||
            !float.IsFinite(q.sizeLeft.x + q.sizeLeft.y) ||
            q.sizeLeft.x != q.sizeRight.x || q.sizeLeft.y != q.sizeRight.y ||
            (Position(q.poseLeft) - Position(q.poseRight)).sqrMagnitude > 1e-10f ||
            Rotation(q.poseLeft) != Rotation(q.poseRight)) return false;
        if (packing == 1)
        {
            if (q.header.useImageRect == 0) return true;
            var ml = q.header.imageRectLeft;
            var mr = q.header.imageRectRight;
            return width > 0 && height > 0 &&
                ml.x == 0 && ml.y == 0 && mr.x == 0 && mr.y == 0 &&
                ml.width == mr.width && ml.width * 2 == width &&
                ml.height == height && mr.height == height;
        }
        var l = q.header.imageRectLeft;
        var r = q.header.imageRectRight;
        return packing == 2 && q.header.useImageRect == 1 && width > 0 && height > 0 &&
            l.x == 0 && l.y == 0 && r.x == l.width && r.y == 0 && l.width == r.width &&
            l.width + r.width == width && l.height == height && r.height == height;
    }

#if UNITY_EDITOR
    static void CheckNearScreenPose()
    {
        var origin = new GameObject("PICO test origin");
        var plane = new GameObject("PICO test screen");
        var hole = new GameObject("PICO test aperture");
        var video = new GameObject("PICO test layer");
        try
        {
            origin.transform.SetPositionAndRotation(new Vector3(2,0,-1),Quaternion.Euler(0,29,0));
            var eye = new GameObject("PICO test eye",typeof(Camera)).GetComponent<Camera>();
            eye.enabled = false;
            eye.transform.SetParent(origin.transform,false);
            plane.transform.SetPositionAndRotation(origin.transform.TransformPoint(0,1.5f,.55f),origin.transform.rotation);
            plane.transform.localScale = new Vector3(.8f,.45f,1f);
            var reference = OVRCameraRig.LayerPose(plane.transform,eye);
            for (int i=-16; i<=16; ++i)
            {
                eye.transform.localPosition = new Vector3(i*.01f,1.5f+i*.003f,i*.005f);
                eye.transform.localRotation = Quaternion.Euler(0,i,0);
                float px = i % 2 == 0 ? 1 : 1.45f, py = i % 2 == 0 ? 1 : 1.8f;
                ABPlayer.EnvironmentScreenHole.AlignScreen(plane.transform, hole.transform, video.transform, px, py);
                var p = OVRCameraRig.LayerPose(video.transform,eye);
                if ((Position(p)-new Vector3(0,1.5f,-.55f)).sqrMagnitude > 1e-9f ||
                    Rotation(p)!=Rotation(reference))
                    throw new InvalidOperationException("Near video layer moved with the head");
                foreach (float x in new[] { -.5f, .5f })
                foreach (float y in new[] { -.5f, .5f })
                {
                    var aperture = eye.WorldToViewportPoint(hole.transform.TransformPoint(x/px,y/py,0));
                    var edge = eye.WorldToViewportPoint(video.transform.TransformPoint(x,y,0));
                    if ((aperture-edge).sqrMagnitude > 1e-9f)
                        throw new InvalidOperationException("Near aperture lost video corner alignment");
                }
            }
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(video);
            UnityEngine.Object.DestroyImmediate(hole);
            UnityEngine.Object.DestroyImmediate(plane);
            UnityEngine.Object.DestroyImmediate(origin);
        }
    }

    public static void CheckQuads()
    {
        ABPlayer.PicoUiOrientation.Check();
        CheckNearScreenPose();
        var q = new PxrLayerQuad2();
        q.sizeLeft.x = q.sizeRight.x = 2;
        q.sizeLeft.y = q.sizeRight.y = 1;
        q.poseLeft.orientation.w = q.poseRight.orientation.w = q.header.headPose.orientation.w = 1;
        bool ValidAs(int mode) => ValidQuad(q, mode, 7680, 2160);
        if (!ValidAs(1) || ValidAs(2)) throw new InvalidOperationException("Bad shared quad");
        q.poseRight.position.y = .001f;
        if (ValidAs(1)) throw new InvalidOperationException("Vertical eye mismatch undetected");
        q.poseRight = q.poseLeft;
        q.header.layerFlags = (uint)PxrLayerSubmitFlags.PxrLayerFlagHeadLocked;
        if (ValidAs(1)) throw new InvalidOperationException("Head lock undetected");
        q.header.layerFlags = 0;
        q.header.useImageRect = 1;
        q.header.imageRectLeft = new PxrRecti { width = 3840, height = 2160 };
        q.header.imageRectRight = new PxrRecti { x = 3840, width = 3840, height = 2160 };
        if (!ValidAs(2) || ValidAs(1)) throw new InvalidOperationException("Bad stereo split");
        q.header.imageRectRight.x--;
        if (ValidAs(2)) throw new InvalidOperationException("Eye image overlap undetected");
        q.header.imageRectRight = q.header.imageRectLeft;
        if (!ValidAs(1) || ValidAs(2)) throw new InvalidOperationException("Bad mono-half shared quad");
        Debug.Log("[ABPlayerPICO] Mono/SBS quad checks and injected faults passed");
    }
#endif

    internal void Sample(in PxrLayerQuad2 q, Camera eye, int result, int packing, int width, int height)
    {
        double now = Time.realtimeSinceStartupAsDouble;
        if (now > deadline)
        {
            Panel = Video = null;
            return;
        }
        if (currentId != q.header.layerId || currentPacking != packing)
        {
            currentId = q.header.layerId;
            currentPacking = packing;
            samples = invalid = rejected = 0;
            start = now + 1.5;
            bool ok = ValidQuad(in q, packing, width, height);
            Debug.Log($"[ABPXr] run={nonce} first={kind} result={result} valid={ok} packing={packing}");
        }
        if (now < start) return;
        if (result < 0) rejected++;
        if (!eye.stereoEnabled || eye.stereoTargetEye != StereoTargetEyeMask.Both ||
            !ValidQuad(in q, packing, width, height)) invalid++;
        if (samples == 0)
        {
            panel = Position(q.poseLeft);
            rotation = Rotation(q.poseLeft);
            head = Position(q.header.headPose);
            headRotation = Rotation(q.header.headPose);
            start = last = now;
            firstFrame = Time.frameCount;
            drift = turn = movement = headTurn = longest = 0;
            samples = 1;
            return;
        }
        drift = Mathf.Max(drift, Vector3.Distance(panel, Position(q.poseLeft)) * 1000);
        turn = Mathf.Max(turn, Quaternion.Angle(rotation, Rotation(q.poseLeft)));
        movement = Mathf.Max(movement, Vector3.Distance(head, Position(q.header.headPose)) * 1000);
        headTurn = Mathf.Max(headTurn, Quaternion.Angle(headRotation, Rotation(q.header.headPose)));
        float ms = (float)((now - last) * 1000);
        last = now;
        intervals[samples - 1] = ms;
        longest = Mathf.Max(ms, longest);
        samples++;
        if (now - start < 2 && samples <= intervals.Length) return;
        Array.Sort(intervals, 0, samples - 1);
        float p95 = intervals[Mathf.CeilToInt((samples - 1) * .95f) - 1];
        int skipped = Time.frameCount - firstFrame + 1 - samples;
        Debug.Log(FormattableString.Invariant($"[ABPXr] run={nonce} layer={kind} packing={packing} n={samples} hz={(samples - 1) / (now - start):F1} p95ms={p95:F2} maxms={longest:F2} skipped={skipped} invalid={invalid} rejected={rejected} driftMM={drift:F3} driftDeg={turn:F3} moveMM={movement:F2} turnDeg={headTurn:F2}"));
        samples = invalid = rejected = 0;
    }
}
#endif
