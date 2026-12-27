using System;
using UnityEngine;

namespace ABPlayer.SceneKit
{
    // Puts StageDirector on a room instance. Scene packages carry no scripts, so
    // the player adds this at runtime when the package's tuning has a director.
    // Everything is kept in the space of the room root, which may be recentred.
    [DisallowMultipleComponent]
    public sealed class SceneDirector : MonoBehaviour, StageDirector.IStage
    {
        static readonly int FaceCell = Shader.PropertyToID("_FaceCell");
        static readonly int RoomPose = Shader.PropertyToID("_QuietRoomPose");
        const float GrabBlend = .22f, LandBlend = .12f, TouchRadius = .15f, TouchHold = .65f;
        const float WatchEnter = .991f, WatchLeave = .982f, WatchDwell = .18f;

        sealed class Body
        {
            public Transform Root, Head, Neck;
            public Animator Animator;
            public Renderer Face;
            public Vector3 HeadForward;
            public float Look, Yaw, Pitch, Glance;
            public int Cell = -1;
        }

        sealed class Item
        {
            public Transform Root, Slot;
            public Vector3 Position, FromPosition;
            public Quaternion Rotation, FromRotation;
            public float Blend = 1f, Time;
            public bool Landing;
        }

        Body[] bodies;
        Item[] items;
        DirectorScript script;
        MaterialPropertyBlock block;
        Renderer[] lit;
        Vector3 lastPosition;
        float lastYaw = float.NaN;
        Vector3 eye = new(0, 1.25f, 0), gaze = Vector3.forward, leftHand, rightHand;
        bool hasLeft, hasRight, quiet;
        int watched = -1, candidate = -1, touched = -1;
        float dwell, touchLeft;
        float reachTime;
        bool inviting;
        Vector3? firstEye;
        DirectorAct[] seats;
        DirectorAct cushion;
        float seatDwell, seatGrace;
        Curl leftCurl, rightCurl;

        public StageDirector Stage { get; private set; }
        public Transform FocusHead => watched >= 0 ? bodies[watched].Head : null;
        public Transform PetHead => touched >= 0 ? bodies[touched].Head : inviting ? FocusHead : null;
        public bool WatchingSeat => cushion != null && seatDwell >= .18f;

        public void Beckon()
        {
            if (WatchingSeat) Stage.Beckon(cushion);
        }

        public static SceneDirector Attach(GameObject root, string json, int seed = 0, string fallback = null)
        {
            if (!root) return null;
            SceneDirector made = null;
            // Destroy is deferred. Reuse the component if a bad override needs the bundled cast.
            if (TryBind(json) || TryBind(fallback)) return made;
            if (made)
            {
                if (Application.isPlaying) Destroy(made);
                else DestroyImmediate(made);
            }
            return null;

            bool TryBind(string source)
            {
                if (string.IsNullOrEmpty(source) || source.IndexOf("\"director\"", StringComparison.Ordinal) < 0) return false;
                try
                {
                    var data = JsonUtility.FromJson<DirectorFile>(source)?.director;
                    if (data == null || data.version == 0) return false;
                    if (data.version != DirectorScript.Supported || data.actors.Length == 0)
                        throw new FormatException("Unsupported director version or empty cast");
                    made ??= root.AddComponent<SceneDirector>();
                    made.Bind(data, seed == 0 ? Environment.TickCount : seed);
                    return true;
                }
                catch (Exception e)
                {
                    Debug.LogWarning("[Scene Kit] Director ignored: " + e.Message);
                    return false;
                }
            }
        }

        void Bind(DirectorScript data, int seed)
        {
            script = data;
            block = new MaterialPropertyBlock();
            bodies = new Body[data.actors.Length];
            for (int i = 0; i < bodies.Length; i++)
            {
                var a = data.actors[i];
                var root = Need(transform, a.path);
                var b = bodies[i] = new Body { Root = root, Animator = root.GetComponentInChildren<Animator>(true) };
                if (!b.Animator || !b.Animator.runtimeAnimatorController) throw new FormatException("No Animator on " + a.path);
                foreach (var p in data.clips)
                {
                    if (p.actor != a.id) continue;
                    if (!b.Animator.HasState(0, Animator.StringToHash(p.animation)))
                        throw new FormatException($"{a.id} has no state {p.animation}");
                    foreach (var cue in p.cues)
                        if (!cue.release && !string.IsNullOrEmpty(cue.slot)) Need(root, "Slot." + cue.slot);
                }
                if (!string.IsNullOrEmpty(a.face)) b.Face = Need(root, a.face).GetComponent<Renderer>();
                if (string.IsNullOrEmpty(a.head)) continue;
                b.Head = Need(root, a.head);
                if (!string.IsNullOrEmpty(a.neck)) b.Neck = Need(root, a.neck);
                b.HeadForward = Quaternion.Inverse(b.Head.rotation) * root.forward;
            }
            items = new Item[data.props.Length];
            for (int i = 0; i < items.Length; i++)
            {
                var p = data.props[i];
                items[i] = new Item { Root = Need(transform, p.path), Position = new Vector3(p.x, data.area.y, p.z), Rotation = Quaternion.Euler(0, p.yaw, 0) };
            }
            Stage = new StageDirector(data, this, seed);
            seats = Array.FindAll(data.acts, a => a.on == "beckon");
            Stage.Log += m => Debug.Log("[Scene Kit] " + m);
            foreach (var b in bodies)
            {
                b.Animator.applyRootMotion = false;
                // The gaze is added on top of freshly written bones every frame.
                b.Animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                b.Animator.keepAnimatorStateOnDisable = true;
            }
            Place();
            lit = GetComponentsInChildren<Renderer>(true);
            Pose();
        }

        // The cast's probe light and lantern are baked in room space. Keep that
        // space aligned when the host recentres or turns the room.
        void Pose()
        {
            var p = transform.position;
            float yaw = transform.eulerAngles.y * Mathf.Deg2Rad;
            if (p == lastPosition && yaw == lastYaw) return;
            lastPosition = p;
            lastYaw = yaw;
            var pose = new Vector4(p.x, p.y, p.z, yaw);
            foreach (var r in lit)
            {
                r.GetPropertyBlock(block);
                block.SetVector(RoomPose, pose);
                r.SetPropertyBlock(block);
            }
        }

        static Transform Need(Transform from, string path)
        {
            var t = from.Find(path);
            return t ? t : throw new FormatException("Missing object " + path);
        }

        // World space. The player calls this once per frame before the update.
        public void Sense(Vector3 eyePosition, Vector3 eyeForward, Vector3? left, Vector3? right, bool watchingFilm)
        {
            eye = transform.InverseTransformPoint(eyePosition);
            if (eyeForward.sqrMagnitude > .5f) firstEye ??= eye;
            gaze = transform.InverseTransformDirection(eyeForward);
            hasLeft = left.HasValue;
            hasRight = right.HasValue;
            if (hasLeft) leftHand = transform.InverseTransformPoint(left.Value);
            if (hasRight) rightHand = transform.InverseTransformPoint(right.Value);
            quiet = watchingFilm;
        }

        void Update() => Step(Time.deltaTime);

        public void Step(float dt)
        {
            if (Stage == null) return;
            Pose();
            Notice(dt);
            Stage.Tick(dt, new StageDirector.Senses { ViewerX = eye.x, ViewerZ = eye.z, Watched = watched, Touched = touched, Quiet = quiet, Invite = inviting });
            Place();
        }

        void Notice(float dt)
        {
            int best = -1, near = -1;
            float align = WatchEnter, closest = TouchRadius;
            for (int i = 0; i < bodies.Length; i++)
            {
                var b = bodies[i];
                if (!b.Head) continue;
                var head = transform.InverseTransformPoint(b.Head.position) + Vector3.up * .06f;
                float dot = Vector3.Dot(gaze, (head - eye).normalized);
                if (i == watched) dot += WatchEnter - WatchLeave;
                if (dot > align) { align = dot; best = i; }
                float hand = Mathf.Min(hasLeft ? Vector3.Distance(leftHand, head) : 9f, hasRight ? Vector3.Distance(rightHand, head) : 9f);
                if (hand < closest) { closest = hand; near = i; }
            }
            int previous = watched;
            dwell = best == candidate ? dwell + dt : 0;
            candidate = best;
            if (dwell >= WatchDwell) watched = best;
            if (watched != previous && watched >= 0) bodies[watched].Glance = 1.2f;
            if (near >= 0) { touched = near; touchLeft = TouchHold; }
            else if ((touchLeft -= dt) <= 0) touched = -1;

            // A seated viewer can invite a distant actor without touching the floor.
            bool reaching = false;
            if (watched >= 0 && watched == best && touched < 0)
            {
                var to = transform.InverseTransformPoint(bodies[watched].Head.position) + Vector3.up * .06f - eye;
                var dir = to.normalized;
                reaching = to.sqrMagnitude < .65f * .65f ||
                    Vector3.Dot(eye - firstEye.GetValueOrDefault(eye), dir) > .22f ||
                    hasLeft && Offered(leftHand - eye, dir) || hasRight && Offered(rightHand - eye, dir);
            }
            reachTime = reaching ? reachTime + dt : 0;
            if (!inviting && reachTime >= .2f) bodies[watched].Glance = 1.6f;
            inviting = reachTime >= .2f;
            if (seats.Length != 0) NoticeSeat(dt);
        }

        void NoticeSeat(float dt)
        {
            DirectorAct target = null;
            if (gaze.y < -.35f)
                foreach (var act in seats)
                {
                    var p = act.seat;
                    float distance = (p[1] - eye.y) / gaze.y;
                    var hit = eye + gaze * distance;
                    if (distance > 0 && distance < 1.65f && Mathf.Abs(hit.x - p[0]) <= .32f &&
                        Mathf.Abs(hit.z - p[2]) <= .31f) { target = act; break; }
                }
            // A blink should not turn the end of a wave into a Back gesture.
            if (target == null && WatchingSeat && gaze != Vector3.zero && (seatGrace -= dt) > 0) return;
            if (target != cushion)
            {
                cushion = target;
                seatDwell = 0;
                leftCurl = rightCurl = default;
            }
            if (target == null) return;
            seatGrace = .18f;
            seatDwell += dt;
            bool left = leftCurl.Sample(hasLeft, leftHand, eye, dt);
            bool right = rightCurl.Sample(hasRight, rightHand, eye, dt);
            if (left || right) Beckon();
        }

        // A low "come here" curls the fingertips toward the chest and opens again.
        // The player's existing open-hand wave handles lateral wrist movement.
        struct Curl
        {
            Vector3 last, axis, start;
            float time, inward;

            public bool Sample(bool valid, Vector3 tip, Vector3 eye, float dt)
            {
                var toHand = tip - eye;
                toHand.y = 0;
                if (!valid || dt > .09f || toHand.sqrMagnitude < .027f || toHand.sqrMagnitude > .81f ||
                    tip.y < eye.y - .65f || tip.y > eye.y + .12f)
                { this = default; return false; }
                float pull = Vector3.Dot(start - tip, axis);
                if (time == 0 || time > .95f || (last - tip).sqrMagnitude > .0121f ||
                    pull < 0 || (start - tip - axis * pull).sqrMagnitude > .0196f)
                {
                    start = last = tip;
                    axis = toHand.normalized;
                    time = dt;
                    inward = 0;
                    return false;
                }
                last = tip;
                time = pull < .012f && inward < .06f ? dt : time + dt;
                inward = Mathf.Max(inward, pull);
                if (time < .14f || inward < .065f || inward - pull < .05f) return false;
                this = default;
                return true;
            }
        }

        static bool Offered(Vector3 hand, Vector3 direction) =>
            hand.sqrMagnitude > .36f * .36f && Vector3.Dot(hand.normalized, direction) > .94f &&
            Vector3.Dot(hand, new Vector3(direction.x, 0, direction.z).normalized) > .27f;

        void Place()
        {
            for (int i = 0; i < bodies.Length; i++)
            {
                var a = Stage.Actors[i];
                bodies[i].Root.SetPositionAndRotation(transform.TransformPoint(a.X, script.area.y, a.Z), transform.rotation * Quaternion.Euler(0, a.Yaw, 0));
                bodies[i].Animator.speed = a.Rate;
            }
        }

        void LateUpdate() => Finish(Time.deltaTime);

        // After the Animator wrote this frame's bones.
        public void Finish(float dt)
        {
            if (Stage == null) return;
            for (int i = 0; i < bodies.Length; i++)
            {
                Look(bodies[i], Stage.Actors[i], dt);
                Express(bodies[i], Stage.Actors[i]);
            }
            foreach (var p in items) Carry(p, dt);
        }

        void Look(Body b, StageDirector.Actor a, float dt)
        {
            if (!b.Head) return;
            var forward = Quaternion.Inverse(b.Root.rotation) * (b.Head.rotation * b.HeadForward);
            var to = Quaternion.Inverse(b.Root.rotation) * (transform.TransformPoint(eye) - b.Head.position);
            Angles(to, out float yaw, out float pitch);
            Angles(forward, out float yaw0, out float pitch0);
            bool withFriends = a.Run?.Cast.Count > 1;
            float want = withFriends ? 0f : a.Clip.look * Mathf.InverseLerp(125f, 85f, Mathf.Abs(yaw));
            b.Glance = Mathf.Max(0, b.Glance - dt);
            if (!withFriends && b.Glance > 0 && a.Clip.loop && a.Clip.id == a.Posture.clip && Mathf.Abs(pitch0) < 36f)
                want = Mathf.Max(want, (inviting && watched == a.Index ? .48f : .29f) *
                    Mathf.SmoothStep(0, 1, b.Glance * 2) * Mathf.InverseLerp(105f, 60f, Mathf.Abs(yaw)));
            b.Look = Mathf.MoveTowards(b.Look, want, dt * 2.6f);
            float follow = 1f - Mathf.Exp(-dt * 9f);
            b.Yaw = Mathf.Lerp(b.Yaw, Mathf.Clamp(yaw, -68f, 68f), follow);
            b.Pitch = Mathf.Lerp(b.Pitch, Mathf.Clamp(pitch, -25f, 42f), follow);
            float w = Mathf.SmoothStep(0, 1, b.Look);
            if (w <= 0) return;
            var now = Quaternion.Euler(-pitch0, yaw0, 0);
            var then = Quaternion.Slerp(now, Quaternion.Euler(-b.Pitch, b.Yaw, 0), w);
            var turn = b.Root.rotation * (then * Quaternion.Inverse(now)) * Quaternion.Inverse(b.Root.rotation);
            if (b.Neck)
            {
                var part = Quaternion.Slerp(Quaternion.identity, turn, .3f);
                var head = turn * b.Head.rotation;
                b.Neck.rotation = part * b.Neck.rotation;
                b.Head.rotation = head;
            }
            else b.Head.rotation = turn * b.Head.rotation;
        }

        static void Angles(Vector3 v, out float yaw, out float pitch)
        {
            yaw = Mathf.Atan2(v.x, v.z) * Mathf.Rad2Deg;
            pitch = Mathf.Atan2(v.y, Mathf.Sqrt(v.x * v.x + v.z * v.z)) * Mathf.Rad2Deg;
        }

        void Express(Body b, StageDirector.Actor a)
        {
            if (!b.Face || a.Clip.faces.Length == 0) return;
            int cell = a.Clip.faces[0].cell;
            foreach (var f in a.Clip.faces) if (f.at <= a.Time) cell = f.cell;
            if (cell == b.Cell) return;
            b.Cell = cell;
            b.Face.GetPropertyBlock(block);
            block.SetFloat(FaceCell, cell);
            b.Face.SetPropertyBlock(block);
        }

        void Carry(Item p, float dt)
        {
            if (p.Slot)
            {
                p.Position = transform.InverseTransformPoint(p.Slot.position);
                p.Rotation = Quaternion.Inverse(transform.rotation) * p.Slot.rotation;
            }
            var (position, rotation) = (p.Position, p.Rotation);
            if (p.Blend < 1f)
            {
                p.Time += dt;
                p.Blend = Mathf.Clamp01(p.Time / (p.Landing ? LandBlend : GrabBlend));
                float k = p.Blend * p.Blend * (3 - 2 * p.Blend);
                // A held prop is moving, so the error fades instead of the prop chasing it.
                position = p.Landing ? Vector3.Lerp(p.FromPosition, position, k) : position + p.FromPosition * (1 - k);
                rotation = p.Landing ? Quaternion.Slerp(p.FromRotation, rotation, k) : Quaternion.Slerp(p.FromRotation, Quaternion.identity, k) * rotation;
            }
            p.Root.SetPositionAndRotation(transform.TransformPoint(position), transform.rotation * rotation);
        }

        void StageDirector.IStage.Play(int actor, DirectorClip clip, float fade)
        {
            var animator = bodies[actor].Animator;
            int state = Animator.StringToHash(clip.animation);
            if (fade <= 0) animator.Play(state, 0, 0);
            else animator.CrossFadeInFixedTime(state, fade, 0, 0);
        }

        void StageDirector.IStage.Hold(int prop, int actor, string slot)
        {
            var p = items[prop];
            var at = transform.InverseTransformPoint(p.Root.position);
            var turn = Quaternion.Inverse(transform.rotation) * p.Root.rotation;
            p.Slot = Need(bodies[actor].Root, "Slot." + slot);
            bool first = Stage == null;
            p.Landing = false;
            p.Time = 0;
            p.Blend = first ? 1 : 0;
            // Symmetric props are taken whichever way round they stand.
            int symmetry = script.props[prop].symmetry;
            var goal = Quaternion.Inverse(transform.rotation) * p.Slot.rotation;
            if (symmetry > 1) turn *= Quaternion.Euler(0, Mathf.Round(YawBetween(turn, goal) / (360f / symmetry)) * (360f / symmetry), 0);
            else if (symmetry == 0) turn *= Quaternion.Euler(0, YawBetween(turn, goal), 0);
            p.FromPosition = at - transform.InverseTransformPoint(p.Slot.position);
            p.FromRotation = turn * Quaternion.Inverse(goal);
        }

        static float YawBetween(Quaternion from, Quaternion to)
        {
            var d = Quaternion.Inverse(from) * to * Vector3.forward;
            return Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg;
        }

        void StageDirector.IStage.Release(int prop, out float x, out float z, out float yaw)
        {
            var p = items[prop];
            p.Slot = null;
            p.FromPosition = transform.InverseTransformPoint(p.Root.position);
            p.FromRotation = Quaternion.Inverse(transform.rotation) * p.Root.rotation;
            var f = p.FromRotation * Vector3.forward;
            yaw = Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg;
            p.Position = p.FromPosition;
            p.Rotation = p.FromRotation;
            // An upright prop is set flat on the rug. Anything else stays as it fell.
            p.Landing = Stage.Props[prop].State == "up";
            p.Blend = p.Landing ? 0 : 1;
            p.Time = 0;
            if (p.Landing)
            {
                p.Position.y = script.area.y;
                p.Rotation = Quaternion.Euler(0, yaw, 0);
            }
            x = p.Position.x;
            z = p.Position.z;
        }
    }
}
