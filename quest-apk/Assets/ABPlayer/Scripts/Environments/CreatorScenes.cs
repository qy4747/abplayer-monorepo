using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using ABPlayer.SceneKit;
using UnityEngine;

namespace ABPlayer
{
    // Opt-in installation by .abscene. A private in-memory catalog keeps
    // creator ids out of both the APK and the USB manager's official index.
    public static class CreatorScenes
    {
        // Tolerate trailing commas before '}' or ']' in hand-edited or exported creator manifests.
        internal static string StripTrailingCommas(string json)
        {
            if (string.IsNullOrEmpty(json)) return json;
            var sb = new StringBuilder(json.Length);
            bool inString = false;
            bool escaped = false;
            for (int i = 0; i < json.Length; i++)
            {
                char c = json[i];
                if (inString)
                {
                    sb.Append(c);
                    if (escaped) escaped = false;
                    else if (c == '\\') escaped = true;
                    else if (c == '"') inString = false;
                    continue;
                }
                if (c == '"')
                {
                    inString = true;
                    sb.Append(c);
                    continue;
                }
                if (c == ',')
                {
                    int j = i + 1;
                    while (j < json.Length && char.IsWhiteSpace(json[j])) j++;
                    if (j < json.Length && (json[j] == '}' || json[j] == ']')) continue;
                }
                sb.Append(c);
            }
            return sb.ToString();
        }

        static void ApplySpec(VirtualEnvironmentDescriptor scene, SceneManifest spec, int freeOrder, int fixedOrder)
        {
            scene.id = spec.id;
            scene.displayName = spec.title;
            scene.subtitle = string.IsNullOrWhiteSpace(spec.subtitle) ? "创作者场景" : spec.subtitle;
            scene.Creator = spec;
            scene.usesRoomWindows = spec.roomRelight;
            scene.accentColor = new Color(spec.accent.r, spec.accent.g, spec.accent.b);
            scene.sortOrder = spec.fixedScreen ? fixedOrder + 1 : freeOrder;
            scene.SetContent(SceneManifest.Address, EnvironmentContentSource.AssetBundle);
            scene.supportsFilmLink = scene.usesAmbientFilmTint = spec.filmLink;
            scene.requiresFilmMirrorTexture = spec.mirror;
            scene.foveation = spec.foveation;
            scene.hasReverb = spec.reverbSeconds > 0;
            scene.reverbName = spec.title;
            scene.reverbRoomDb = -24;
            scene.reverbDecay = Mathf.Max(.1f, spec.reverbSeconds);
        }

        static (int freeOrder, int fixedOrder) ComputeOrderBounds(VirtualEnvironmentCatalog catalog)
        {
            int freeOrder = 0, fixedOrder = 0;
            foreach (var entry in catalog.environments)
            {
                if (!entry || entry.Creator != null) continue;
                fixedOrder = Mathf.Max(fixedOrder, entry.sortOrder);
                if (!VirtualEnvironmentManager.IsFixedVenueDescriptor(entry))
                    freeOrder = Mathf.Max(freeOrder, entry.sortOrder);
            }
            return (freeOrder, fixedOrder);
        }

        // Existing installs in Creators/ win over copies in subfolders or root.
        // Any non-empty .abscene under ABPlayerScenes/ (Chinese, English, or mixed,
        // in any subfolder) is inspected in deterministic priority order.
        internal static IEnumerable<string> PackageFiles(string root, ScenePackCatalog index)
        {
            foreach (var file in ScenePackageDiscovery.OrderForCreatorDiscovery(
                ScenePackageDiscovery.EnumeratePackages(root)))
                yield return file.RelativePath;
        }

        static SceneManifest ReadSpec(string root, string file)
        {
            string path = Path.Combine(root, file);
            // Single-file ABPSC001 packages carry their own verified manifest ID,
            // so renaming them to Chinese, English, or anything else still works.
            var spec = ScenePackage.ReadHeader(path, null);
            if (spec == null)
            {
                // Only a raw UnityFS file can fall back to a sibling JSON.
                string stem = Path.GetFileNameWithoutExtension(path);
                if (!SceneManifest.IsValidDynamicId(stem) ||
                    string.Equals(stem, "catalog", StringComparison.OrdinalIgnoreCase))
                    return null;
                var json = new FileInfo(Path.ChangeExtension(path, ".json"));
                if (!json.Exists || json.Length > ScenePackage.MaxManifestBytes) return null;
                spec = JsonUtility.FromJson<SceneManifest>(StripTrailingCommas(File.ReadAllText(json.FullName)));
                spec.Validate(stem);
                spec.manifestDigest = ScenePackage.Digest(json.FullName);
            }
            spec.bundleFile = file;
            return spec;
        }

        static ScenePackCatalog.Scene Entry(SceneManifest spec) => new()
        {
            id = spec.id, title = spec.title, external = true, creator = true,
            bytes = spec.bytes, sha256 = spec.sha256, bundleOffset = spec.bundleOffset, bundleFile = spec.bundleFile
        };

        public static VirtualEnvironmentCatalog Discover(string root, VirtualEnvironmentCatalog catalog,
            ScenePackCatalog index)
        {
            var result = catalog;
            var entries = new List<ScenePackCatalog.Scene>(index.scenes);
            // The picker groups the trailing fixed venues under a separate heading.
            var (freeOrder, fixedOrder) = ComputeOrderBounds(catalog);
            try
            {
                int creatorCount = 0;
                foreach (var file in PackageFiles(root, index))
                {
                    if (creatorCount >= ScenePackageDiscovery.MaxCreatorScenes) break;
                    try
                    {
                        var spec = ReadSpec(root, file);
                        if (spec == null || result.FindById(spec.id) || entries.Exists(e => e.id == spec.id)) continue;
                        if (result == catalog)
                        {
                            result = UnityEngine.Object.Instantiate(catalog);
                            result.hideFlags = HideFlags.DontSave;
                        }
                        var scene = ScriptableObject.CreateInstance<VirtualEnvironmentDescriptor>();
                        scene.hideFlags = HideFlags.DontSave;
                        ApplySpec(scene, spec, freeOrder, fixedOrder);
                        result.environments.Add(scene);
                        entries.Add(Entry(spec));
                        creatorCount++;
                    }
                    catch (Exception e) { Debug.LogWarning("[Scene Kit] Ignored manifest: " + e.Message); }
                }
            }
            catch (Exception e) { Debug.LogWarning("[Scene Kit] Unable to enumerate scenes: " + e.Message); }
            index.scenes = entries.ToArray();
            return result;
        }

        // Main-thread catalog update. Only headers are read here.
        internal static bool Sync(string root, ref VirtualEnvironmentCatalog catalog, ScenePackCatalog index,
            HashSet<string> replacedOut)
        {
            var officialIds = new HashSet<string>(StringComparer.Ordinal);
            var existingScenes = new Dictionary<string, ScenePackCatalog.Scene>(StringComparer.Ordinal);
            var nextEntries = new List<ScenePackCatalog.Scene>();
            foreach (var e in index.scenes)
            {
                if (!e.creator)
                {
                    officialIds.Add(e.id);
                    nextEntries.Add(e);
                }
                else existingScenes[e.id] = e;
            }

            var liveSpecs = new Dictionary<string, SceneManifest>(StringComparer.Ordinal);
            try
            {
                foreach (var file in PackageFiles(root, index))
                {
                    if (liveSpecs.Count >= ScenePackageDiscovery.MaxCreatorScenes) break;
                    try
                    {
                        var spec = ReadSpec(root, file);
                        if (spec == null || officialIds.Contains(spec.id) || liveSpecs.ContainsKey(spec.id)) continue;
                        liveSpecs[spec.id] = spec;
                    }
                    catch (Exception e) { Debug.LogWarning("[Scene Kit] Ignored manifest: " + e.Message); }
                }
            }
            catch (Exception e) { Debug.LogWarning("[Scene Kit] Unable to enumerate scenes: " + e.Message); return false; }

            bool changed = false;
            var (freeOrder, fixedOrder) = ComputeOrderBounds(catalog);
            var existingDescriptors = new Dictionary<string, VirtualEnvironmentDescriptor>(StringComparer.Ordinal);
            for (int i = catalog.environments.Count - 1; i >= 0; i--)
            {
                var d = catalog.environments[i];
                if (!d || d.Creator == null) continue;
                if (!liveSpecs.ContainsKey(d.id))
                {
                    if ((catalog.hideFlags & HideFlags.DontSave) == 0)
                    {
                        catalog = UnityEngine.Object.Instantiate(catalog);
                        catalog.hideFlags = HideFlags.DontSave;
                    }
                    catalog.environments.RemoveAt(i);
                    replacedOut?.Add(d.id);
                    UnityEngine.Object.Destroy(d);
                    changed = true;
                }
                else existingDescriptors[d.id] = d;
            }

            foreach (var kv in liveSpecs)
            {
                string id = kv.Key;
                var spec = kv.Value;
                if (existingDescriptors.TryGetValue(id, out var desc))
                {
                    bool specChanged = !existingScenes.TryGetValue(id, out var prev) ||
                        prev.bundleFile != spec.bundleFile || prev.bundleOffset != spec.bundleOffset ||
                        desc.Creator.manifestDigest != spec.manifestDigest ||
                        prev.bytes != spec.bytes || !string.Equals(prev.sha256, spec.sha256, StringComparison.Ordinal) ||
                        !string.Equals(prev.title, spec.title, StringComparison.Ordinal);
                    if (specChanged)
                    {
                        ApplySpec(desc, spec, freeOrder, fixedOrder);
                        replacedOut?.Add(id);
                        changed = true;
                    }
                }
                else
                {
                    if ((catalog.hideFlags & HideFlags.DontSave) == 0)
                    {
                        catalog = UnityEngine.Object.Instantiate(catalog);
                        catalog.hideFlags = HideFlags.DontSave;
                    }
                    var scene = ScriptableObject.CreateInstance<VirtualEnvironmentDescriptor>();
                    scene.hideFlags = HideFlags.DontSave;
                    ApplySpec(scene, spec, freeOrder, fixedOrder);
                    catalog.environments.Add(scene);
                    changed = true;
                }
                nextEntries.Add(Entry(spec));
            }

            if (changed || nextEntries.Count != index.scenes.Length)
            {
                index.scenes = nextEntries.ToArray();
                return true;
            }
            return false;
        }

        public static FixedVenueAdapter BindFixed(GameObject instance)
        {
            var adapter = instance.AddComponent<FixedVenueAdapter>();
            adapter.panel = instance.transform.Find(SceneManifest.Screen).GetComponent<MeshRenderer>();
            adapter.panel.enabled = false;
            adapter.room = SceneManifest.FindRoom(instance,adapter.panel);
            adapter.DiscoverScreenHousingNodes();
            return adapter;
        }

        // Bind only parameters that the author actually used. Each Animator can
        // use ordinary state machines or blend trees, without a player script.
        public sealed class Motion
        {
            static readonly int Playing = Animator.StringToHash("ABPPlaying");
            static readonly int Video = Animator.StringToHash("ABPVideo");
            static readonly int Photo = Animator.StringToHash("ABPPhoto");
            static readonly int Seconds = Animator.StringToHash("ABPSeconds");
            static readonly int Reaction = Animator.StringToHash("ABPReaction");
            static readonly int Comments = Animator.StringToHash("ABPComments");
            static readonly int Chat = Shader.PropertyToID("_ABPSceneChat");
            static readonly int Mood = Shader.PropertyToID("_ABPSceneMood");
            static readonly int UseMood = Shader.PropertyToID("_ABPUseSceneMood");
            readonly SceneMood mood;
            internal bool UsesMood => mood != null;
            readonly List<(Animator target, int name)> links = new();


            static readonly int Focus = Animator.StringToHash("ABPFocus");
            static readonly int Pet = Animator.StringToHash("ABPPet");
            static readonly int Choice = Animator.StringToHash("ABPChoice");
            static readonly int Dark = Animator.StringToHash("ABPDark");
            static readonly int Flash = Animator.StringToHash("ABPFlash");
            readonly List<(Transform point, int number)> targets = new();
            readonly bool look, touch;
            readonly SceneDirector director;
            readonly System.Random random;
            int focus, pet, choice;
            float nextRoll, nextSample, heldUntil, lastLuma, darkTime, nextFlash, flashUntil;
            bool hasLuma;

            static bool HandPoint(bool left, out Vector3 point)
            {
                point = default;
#if ABPLAYER_PICO
                var rig = Interaction.CommonData.GetOVRCameraRig();
                if (!rig) return false;
                var hand = left ? rig.leftPinch : rig.rightPinch;
                if (!hand || !hand.TryWavePose(out _, out _, out point, out _)) return false;
#else
                var hand = left ? Interaction.CommonData.getLeftHand() : Interaction.CommonData.getRightHand();
                if (!hand || !hand.isActiveAndEnabled || !hand.IsConnected || !hand.IsHighConfidence ||
                    hand.GetFingerIsPinching(Oculus.Interaction.Input.HandFinger.Index) ||
                    !hand.GetJointPose(Oculus.Interaction.Input.HandJointId.HandMiddleTip, out var tip)) return false;
                point = tip.position;
#endif
                return true;
            }

            void SampleTargets(float now)
            {
                if (targets.Count==0 || now<nextSample) return;
                nextSample=now+.045f;
                focus=0;
                if (director)
                {
                    // The facial layer and body must agree even when the eyes turn without the head.
                    pet=0;
                    var watched = director.FocusHead;
                    var touched = director.PetHead;
                    foreach (var (point,number) in targets)
                    {
                        if (!point || !point.gameObject.activeInHierarchy) continue;
                        if (watched && point.IsChildOf(watched)) focus=number;
                        if (touched && point.IsChildOf(touched)) pet=number;
                    }
                    return;
                }
                if (now>=heldUntil) pet=0;
                var rig=Interaction.CommonData.GetOVRCameraRig();
                if (!rig || !rig.centerEyeAnchor) { pet=0; return; }
                var eye=rig.centerEyeAnchor;
                Vector3 left=default, right=default;
                bool hands=touch && !Interaction.CommonData.IsPanelGrabActive;
                bool l=hands && HandPoint(true,out left), r=hands && HandPoint(false,out right);
                float best=.991f, nearest=.16f;
                foreach (var (point,number) in targets)
                {
                    if (!point || !point.gameObject.activeInHierarchy) continue;
                    var d=point.position-eye.position;
                    float align=Vector3.Dot(eye.forward,d.normalized);
                    if (align>best) { best=align; focus=number; }
                    if (!l && !r) continue;
                    var head=point.position+Vector3.up*.05f;
                    float distance=Mathf.Min(l ? Vector3.Distance(left,head) : 10, r ? Vector3.Distance(right,head) : 10);
                    if (distance<nearest)
                    {
                        nearest=distance;
                        pet=number;
                        heldUntil=now+.65f;
                    }
                }
            }

            readonly MeshRenderer roomLight;

            public Motion(GameObject root, string bundled = null, string sidecar = null)
            {
                roomLight = root.transform.Find(SceneManifest.RoomRelight)?.GetComponent<MeshRenderer>();
#if ABPLAYER_PICO
                if (roomLight) roomLight.enabled = false;
#endif
                foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
                {
                    var material = renderer.sharedMaterial;
                    if (!material || !material.HasProperty(UseMood) || material.GetFloat(UseMood) <= .5f) continue;
                    mood = new SceneMood();
                    break;
                }
                director = SceneDirector.Attach(root, StripTrailingCommas(sidecar), fallback: StripTrailingCommas(bundled));
                foreach (var a in root.GetComponentsInChildren<Animator>(true))
                {
                    if (!a.runtimeAnimatorController) continue;
                    foreach (var p in a.parameters)
                    {
                        int id=p.nameHash;
                        if ((p.type==AnimatorControllerParameterType.Bool && (id==Playing || id==Video || id==Photo || id==Dark || id==Flash)) ||
                            (p.type==AnimatorControllerParameterType.Float && id==Seconds) ||
                            (p.type==AnimatorControllerParameterType.Int && (id==Reaction || id==Comments || id==Focus || id==Pet || id==Choice)))
                        {
                            links.Add((a,id));
                            if (id==Focus) look=true;
                            if (id==Pet) touch=true;
                            if (id==Choice) random ??= new System.Random();
                        }
                    }
                }
                if (look || touch)
                    foreach (var t in root.GetComponentsInChildren<Transform>(true))
                    {
                        var name=t.name;
                        if (name.StartsWith("ABPFocus",StringComparison.Ordinal) &&
                            int.TryParse(name.AsSpan(8),out int n) && n>0 && n<=32)
                            targets.Add((t,n));
                    }
            }

            void Direct(bool playing)
            {
                var rig = Interaction.CommonData.GetOVRCameraRig();
                if (!rig || !rig.centerEyeAnchor) return;
                var eye = rig.centerEyeAnchor;
                var forward = eye.forward;
#if ABPLAYER_PICO
                if ((!Application.isEditor && !OVRManager.hasInputFocus) ||
                    Interaction.CommonData.GetInputDetector()?.IsSuspended == true)
                {
                    director.Sense(eye.position, Vector3.zero, null, null, playing);
                    return;
                }
                // Read the eye pose before cursor snapping or drag locking, even with both hands down.
                var gaze = rig.leftPinch ? rig.leftPinch : rig.rightPinch;
                if (gaze && gaze.TryEyeRotation(out var rotation)) forward = rotation * Vector3.forward;
#endif
                bool hands = !Interaction.CommonData.IsPanelGrabActive;
                Vector3? left = hands && HandPoint(true, out var l) ? l : null;
                Vector3? right = hands && HandPoint(false, out var r) ? r : null;
                director.Sense(eye.position, forward, left, right, playing);
            }

            internal void StopMood()
            {
                if (mood == null) return;
                mood.Reset();
                Shader.SetGlobalVector(Mood, new Vector4(-1, 0, 0, 0));
            }

            public void Tick(in EnvironmentFilmFrame frame, bool playing, float seconds)
            {
                if (mood != null)
                {
                    var player = MyVulkanSurfacePlugin.Instance;
                    if (frame.PhotoSource || !SceneMood.Playing(player, in frame)) StopMood();
                    else
                    {
                        float delta = Mathf.Min(.1f, Time.unscaledDeltaTime);
                        mood.Poll(player, delta);
                        Shader.SetGlobalVector(Mood, mood.Wash(delta, DanmakuController.ActiveCrowdPulse));
                    }
                }
#if !ABPLAYER_PICO
                if (roomLight && roomLight.enabled && roomLight.gameObject.activeInHierarchy && VirtualEnvironmentManager.CreatorRoomLightActive && Relighted.Instance)
                    Relighted.Instance.RoomProvider?.DrawCreatorLight(roomLight);
#endif
                if (director) Direct(playing);
                if (links.Count==0) return;
                float now=Time.unscaledTime;
                if (random!=null && now>=nextRoll)
                {
                    choice=(choice+random.Next(1,7))%7;
                    nextRoll=now+3.7f;
                }
                SampleTargets(now);
                bool linked=playing && frame.HasVideo && frame.HasLinkedImage;
                float dt=Mathf.Min(Time.unscaledDeltaTime,.12f);
                darkTime=linked && frame.Luminance<.13f ? Mathf.Min(6,darkTime+dt) : Mathf.Max(0,darkTime-4*dt);
                if (linked && hasLuma && now>=nextFlash && frame.Luminance-lastLuma>.29f)
                {
                    flashUntil=now+.34f;
                    nextFlash=now+16f;
                }
                lastLuma=linked && hasLuma ? Mathf.Lerp(lastLuma,frame.Luminance,dt*3f) : frame.Luminance;
                hasLuma=linked;
                var chat=Shader.GetGlobalVector(Chat);
                foreach (var (target,id) in links)
                {
                    if (!target || !target.isActiveAndEnabled || !target.isInitialized) continue;
                    if (id==Focus) target.SetInteger(id,focus);
                    else if (id==Pet) target.SetInteger(id,pet);
                    else if (id==Choice) target.SetInteger(id,choice);
                    else if (id==Dark) target.SetBool(id,linked && darkTime>=4.5f);
                    else if (id==Flash) target.SetBool(id,linked && now<flashUntil);
                    else if (id==Seconds) target.SetFloat(id,seconds);
                    else if (id==Comments || id==Reaction) target.SetInteger(id,(int)(id==Comments ? chat.x : chat.y));
                    else target.SetBool(id,id==Playing ? playing : id==Video ? frame.HasVideo : frame.PhotoSource);
                }
            }
        }

        // Public shader inputs are shared by all renderers in a creator scene.
        static readonly int Media = Shader.PropertyToID("_ABPSceneMedia");
        static readonly int Screen = Shader.PropertyToID("_ABPSceneScreen");
        static readonly int Tint = Shader.PropertyToID("_ABPSceneTint");
        static readonly int Playback = Shader.PropertyToID("_ABPScenePlayback");
        static readonly int Mirror = Shader.PropertyToID("_ABPSceneMirror");
        static readonly int MirrorInfo = Shader.PropertyToID("_ABPSceneMirrorInfo");
        static readonly int Right = Shader.PropertyToID("_ABPSceneRight");
        static readonly int Up = Shader.PropertyToID("_ABPSceneUp");

        public static void ClearMirror()
        {
            Shader.SetGlobalTexture(Mirror,Texture2D.blackTexture);
            Shader.SetGlobalVector(MirrorInfo,Vector4.zero);
        }

        public static void Publish(in EnvironmentFilmFrame frame, bool playing, float seconds, float duration)
        {
            Shader.SetGlobalVector(Media,new Vector4(frame.HasVideo?1:0,frame.PhotoSource?1:0,
                frame.EnvironmentBrightness,frame.ArrivalProgress));
            var p = frame.ScreenCenter;
            Shader.SetGlobalVector(Screen,new Vector4(p.x,p.y,p.z,frame.ScreenRightHalf.magnitude));
            Shader.SetGlobalVector(Right,frame.ScreenRightHalf);
            Shader.SetGlobalVector(Up,frame.ScreenUpHalf);
            if (frame.FilmMirrorTexture && frame.HasLinkedImage)
            {
                Shader.SetGlobalTexture(Mirror,frame.FilmMirrorTexture);
                Shader.SetGlobalVector(MirrorInfo,new Vector4(frame.FilmMirrorWidth,frame.FilmMirrorAverageLod,0,1));
            }
            else ClearMirror();
            var c = frame.HasLinkedImage ? frame.AmbientColor : Color.black;
            Shader.SetGlobalVector(Tint,new Vector4(c.r,c.g,c.b,frame.HasLinkedImage?frame.Luminance:0));
            Shader.SetGlobalVector(Playback,new Vector4(playing?1:0,seconds,duration,frame.ImmersiveRelightBlend));
        }
    }
}
