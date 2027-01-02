using System;
using System.IO;
using System.Text.RegularExpressions;
using UnityEngine;

namespace ABPlayer.SceneKit
{
    // Shared by a clean Unity project and the host. No player DLL or user code
    // is needed in the bundle. The root is an ordinary Unity prefab.
    public enum CommentPlacement { Standard, ProjectedWings, Comic, Audience }

    [Serializable]
    public sealed class SceneManifest
    {
        public const int Version = 1;
        public const string Address = "environment";
        public const string Screen = "FixedScreen";
        public const string ScreenHousing = "ScreenHousing";
        public const string RoomRelight = "RoomRelight";
        public const string Speakers = "AudienceRow";
        public const string TuningAsset = "tuning";
        public const string Folder = "Creators";
        public const long MaxBytes = 512L * 1024 * 1024;
        public int schema;
        public string platform, unity, id, title, subtitle;
        public string sha256;
        public long bytes;
        public bool fixedScreen, ambience;
        public bool roomRelight;
        public CommentPlacement comments;
        public Color accent;
        public float reverbSeconds;
        public bool filmLink, mirror;
        // Optional fixed curved screen radius in metres (0 = flat). Concave towards viewer.
        public float screenCurveRadius;
        // Optional max distance (metres) when user unlocks free screen inside this venue (0 = host default 3.0m).
        public float freeScreenMaxDistance;
        // Optional per-scene Fixed Foveated Rendering (FFR) preference (Default = host default).
        public SceneFoveation foveation;
        // Derived from the file, never from user-supplied JSON.
        [NonSerialized] public long bundleOffset;
        [NonSerialized] public string bundleFile;
        [NonSerialized] public string manifestDigest;

        public static bool IsSupportedPlatform(string value) =>
            value == "quest-android" || value == "android-xr";

        public static bool IsValidDynamicId(string value) =>
            !string.IsNullOrEmpty(value) && value != "passthrough" &&
            Regex.IsMatch(value, @"\A[a-z0-9][a-z0-9-]{0,62}\z");

        public void Validate(string fileId)
        {
            if (schema!=Version || !IsSupportedPlatform(platform) || unity!=Application.unityVersion ||
                id!=fileId || !IsValidDynamicId(id) ||
                !Regex.IsMatch(sha256??"", @"\A[0-9a-f]{64}\z") || bytes<1 || bytes>MaxBytes ||
                string.IsNullOrWhiteSpace(title) || title.Length>32 || (subtitle?.Length??0)>54 ||
                Regex.IsMatch(title+subtitle,@"[<>\p{Cc}\p{Cf}]") || !Enum.IsDefined(typeof(CommentPlacement),comments) ||
                (!fixedScreen && comments!=CommentPlacement.Standard) || (mirror && !filmLink) || (roomRelight && fixedScreen) ||
                !float.IsFinite(reverbSeconds) || reverbSeconds<0 || reverbSeconds>3 ||
                !float.IsFinite(screenCurveRadius) || (screenCurveRadius!=0 && (!fixedScreen || screenCurveRadius<.8f || screenCurveRadius>200f)) ||
                !float.IsFinite(freeScreenMaxDistance) || freeScreenMaxDistance<0 || freeScreenMaxDistance>5f ||
                !Enum.IsDefined(typeof(SceneFoveation), foveation) ||
                !Valid(accent.r) || !Valid(accent.g) || !Valid(accent.b))
                throw new InvalidDataException("Incompatible scene manifest " + fileId);
        }

        static bool Valid(float v) => v>=0 && v<=1;

        public static bool IsScreenHousingName(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            var s = value.Trim();
            return s.Equals(ScreenHousing, StringComparison.OrdinalIgnoreCase) ||
                s.Equals("FixedScreenHousing", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("ScreenBacking", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("FixedScreenBacking", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("ScreenFrame", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("FixedScreenFrame", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsScreenHousing(Transform node, Transform screen = null)
        {
            if (!node || node == screen) return false;
            if (screen && node.IsChildOf(screen)) return true;
            for (var t = node; t && t.parent; t = t.parent)
                if (IsScreenHousingName(t.name)) return true;
            return false;
        }

        public static MeshRenderer FindRoom(GameObject root, MeshRenderer screen)
        {
            var screenTx = screen ? screen.transform : null;
            MeshRenderer fallback = null;
            foreach (var r in root.GetComponentsInChildren<MeshRenderer>(true))
            {
                if (r == screen || !r.GetComponent<MeshFilter>()?.sharedMesh) continue;
                if (!IsScreenHousing(r.transform, screenTx)) return r;
                fallback ??= r;
            }
            return fallback;
        }

        public void CheckPrefab(GameObject root)
        {
            if (!root || !root.activeSelf || root.transform.localScale!=Vector3.one)
                throw new InvalidDataException("Expected an active, unit-scale scene prefab");
            // Validate before instantiation. The public format deliberately has
            // no behaviours, cameras, audio listeners, inputs or physics.
            var components = root.GetComponentsInChildren<Component>(true);
            if (components.Length > 8192) throw new InvalidDataException("Too many scene components");
            foreach (var c in components)
            {
                if (!c || c is not (Transform or MeshFilter or MeshRenderer or SkinnedMeshRenderer or
                    ParticleSystem or ParticleSystemRenderer or Animator or LODGroup or LineRenderer or
                    TrailRenderer or Light or BillboardRenderer))
                    throw new InvalidDataException("Unsupported component " + (c ? c.GetType().Name : "missing script"));
                if (c is Animator animator && animator.runtimeAnimatorController)
                {
                    if (animator.GetBehaviours<StateMachineBehaviour>().Length!=0)
                        throw new InvalidDataException("Animator behaviours are not part of a creator package");
                    foreach (var clip in animator.runtimeAnimatorController.animationClips)
                        if (clip && clip.events.Length!=0) throw new InvalidDataException("Remove animation events");
                }
            }
            var panel = root.transform.Find(Screen);
            if ((bool)panel!=fixedScreen) throw new InvalidDataException("FixedScreen does not match manifest");
            if (roomRelight)
            {
                var receiver = root.transform.Find(RoomRelight)?.GetComponent<MeshRenderer>();
                // Android shaders expose their declarations but not a live pass in the Windows editor.
                if (!receiver || !receiver.enabled || !receiver.gameObject.activeSelf ||
                    !receiver.sharedMaterial || !receiver.sharedMaterial.shader ||
                    receiver.sharedMaterial.shader.FindPropertyIndex("_ABPRoomSurface") < 0 ||
                    receiver.sharedMaterial.renderQueue is < 2600 or > 2750)
                    throw new InvalidDataException("RoomRelight needs a transparent _ABPRoomSurface material");
            }
            if (!panel) return;
            var scale = panel.localScale;
            var pos = panel.localPosition;
            var renderer = panel.GetComponent<MeshRenderer>();
            if (!renderer || !panel.gameObject.activeSelf || !panel.GetComponent<MeshFilter>()?.sharedMesh ||
                !FindRoom(root,renderer) || panel.localRotation!=Quaternion.identity ||
                !(pos.z>=1 && pos.z<=100 && Mathf.Abs(pos.x)<.001f && Mathf.Abs(pos.y)<100) ||
                !(scale.x>=.54f && scale.x<=108 && Mathf.Abs(scale.x*9/16-scale.y)<.003f && scale.z==1))
                throw new InvalidDataException("Expected a centred 16:9 FixedScreen quad and a room mesh");
            if (screenCurveRadius > 0f)
            {
                float arcDeg = (scale.x / screenCurveRadius) * Mathf.Rad2Deg;
                if (arcDeg <= 0f || arcDeg > 160f)
                    throw new InvalidDataException("FixedScreen curve radius produces an invalid arc angle (" + arcDeg.ToString("0.0") + " deg)");
            }
            if (comments==CommentPlacement.Audience)
            {
                var row = root.transform.Find(Speakers);
                if (!row || row.localRotation!=Quaternion.identity || row.localScale!=Vector3.one ||
                    !(row.localPosition.z>1 && row.localPosition.z<pos.z && Mathf.Abs(row.localPosition.x)<.001f &&
                    row.localPosition.y+.82f < 1.25f+(pos.y-scale.y*.5f-1.25f)*(row.localPosition.z-.14f)/pos.z))
                    throw new InvalidDataException("AudienceRow must leave space below the screen");
            }
        }
    }
}
