using System;
using System.Collections.Generic;

namespace ABPlayer.SceneKit
{
    // Engine-free staging rules. The host plays the animation it is told to play
    // and reports where held props really are. Nothing is ever reset: an act only
    // starts from the present positions, and an interrupted act leaves the room
    // in the state it had reached.
    public sealed class StageDirector
    {
        public struct Senses
        {
            public float ViewerX, ViewerZ;
            // Index of the watched or touched actor, or -1.
            public int Watched, Touched;
            public bool Quiet, Invite;
        }

        public interface IStage
        {
            void Play(int actor, DirectorClip clip, float fade);
            void Hold(int prop, int actor, string slot);
            void Release(int prop, out float x, out float z, out float yaw);
        }

        public sealed class Actor
        {
            public DirectorActor Data;
            public int Index;
            public float X, Z, Yaw;
            public DirectorPosture Posture;
            public DirectorClip Clip;
            public float Time, Rate = 1f;
            public string Act => Run?.Act.id;
            public bool Frozen { get; internal set; }

            internal ActRun Run;
            internal DirectorRole Role;
            internal int Step;
            internal bool Entered, Ending, Walking;
            internal float Timer, Watched, FrozenFor;
            internal DirectorClip Playing;
            internal int NextCue;
            internal float BaseX, BaseZ, BaseYaw;
            internal float GoalX, GoalZ, GoalYaw;
            internal DirectorGait Gait;
            internal readonly List<(float x, float z)> Path = new();
            internal float Replan;
        }

        public sealed class Prop
        {
            public DirectorProp Data;
            public int Index;
            public float X, Z, Yaw;
            public string State, Slot;
            public Actor Holder;
            internal ActRun Reserved;
        }

        internal sealed class ActRun
        {
            public DirectorAct Act;
            public float X, Z, Yaw, Age;
            public readonly List<Actor> Cast = new();
            public readonly HashSet<string> Marks = new();
            public bool Ending;
        }

        public readonly Actor[] Actors;
        public readonly Prop[] Props;
        public event Action<string> Log;

        readonly DirectorScript script;
        readonly IStage stage;
        readonly Random random;
        readonly Dictionary<string, DirectorClip> clips = new();
        readonly Dictionary<string, DirectorPosture> postures = new();
        readonly Dictionary<string, float> ready = new();
        readonly List<ActRun> runs = new();
        readonly List<DirectorAct> options = new();
        float clock, nextPick, nextCompany, nextVisit;
        Senses senses;
        int lastWatched = -1, lastTouched = -1;
        int pending = -1;
        float respondAt, expires;
        bool invited, wasInviting;
        DirectorAct invitation;
        float invitationUntil;

        const float SyncTimeout = 14f, LongestStare = 7f, Arrive = .004f;

        public StageDirector(DirectorScript data, IStage stage, int seed)
        {
            script = data ?? throw new ArgumentNullException(nameof(data));
            this.stage = stage ?? throw new ArgumentNullException(nameof(stage));
            random = new Random(seed);
            if (data.version != DirectorScript.Supported) Fail("Unsupported director version " + data.version);
            foreach (var c in data.clips)
            {
                if (string.IsNullOrEmpty(c.id) || !clips.TryAdd(c.id, c)) Fail("Duplicate clip " + c.id);
                if (!(c.seconds > .02f)) Fail("Clip needs a duration " + c.id);
                if (c.loop && c.path.Length > 0) Fail("Loops stay in place " + c.id);
            }
            foreach (var p in data.postures)
            {
                if (string.IsNullOrEmpty(p.id) || !postures.TryAdd(p.id, p)) Fail("Duplicate posture " + p.id);
                if (!Clip(p.clip).loop) Fail("Posture clip must loop " + p.id);
            }
            Actors = new Actor[data.actors.Length];
            for (int i = 0; i < Actors.Length; i++)
            {
                var a = data.actors[i];
                if (string.IsNullOrEmpty(a.id) || !(a.turnSpeed >= 0)) Fail("Invalid actor " + a.id);
                Actors[i] = new Actor { Data = a, Index = i, X = a.x, Z = a.z, Yaw = a.yaw, Posture = Posture(a.posture) };
            }
            Props = new Prop[data.props.Length];
            for (int i = 0; i < Props.Length; i++)
            {
                var p = data.props[i];
                Props[i] = new Prop { Data = p, Index = i, X = p.x, Z = p.z, Yaw = p.yaw, State = p.state, Slot = p.slot,
                    Holder = string.IsNullOrEmpty(p.holder) ? null : FindActor(p.holder) };
            }
            Validate();
            foreach (var p in Props)
                if (p.Holder != null) stage.Hold(p.Index, p.Holder.Index, p.Slot);
            foreach (var a in Actors) Settle(a, 0f);
            nextPick = data.gap * .5f;
            nextCompany = data.companyGap * .3f;
        }

        static void Fail(string message) => throw new FormatException(message);
        DirectorClip Clip(string id) => id != null && clips.TryGetValue(id, out var c) ? c : throw new FormatException("Unknown clip " + id);
        DirectorPosture Posture(string id) => id != null && postures.TryGetValue(id, out var p) ? p : throw new FormatException("Unknown posture " + id);
        Actor FindActor(string id) => Array.Find(Actors, a => a.Data.id == id) ?? throw new FormatException("Unknown actor " + id);
        Prop FindProp(string id) => Array.Find(Props, p => p.Data.id == id) ?? throw new FormatException("Unknown prop " + id);
        DirectorSpot FindSpot(string id) => Array.Find(script.spots, s => s.id == id) ?? throw new FormatException("Unknown spot " + id);

        void Validate()
        {
            foreach (var g in script.gaits)
            {
                Posture(g.posture);
                if (!Clip(g.clip).loop || !(g.speed > 0)) Fail("Gait needs a loop and a speed " + g.clip);
            }
            foreach (var l in script.links)
            {
                Posture(l.from);
                Posture(l.to);
                if (!string.IsNullOrEmpty(l.clip)) CheckHands(Clip(l.clip), l.from, l.to);
            }
            foreach (var c in script.clips)
            {
                if (c.loop) continue;
                CheckHands(c, c.from, c.to);
                float last = 0;
                foreach (var cut in c.cuts)
                {
                    Posture(cut.to);
                    if (cut.at < last || cut.at > c.seconds) Fail("Cuts must be ordered in " + c.id);
                    last = cut.at;
                    CheckHands(c, c.from, cut.to, cut.at);
                }
            }
            foreach (var a in script.acts)
            {
                if (string.IsNullOrEmpty(a.id)) Fail("Act needs an id");
                if (a.cast.Length == 0) Fail("Act has no cast " + a.id);
                if (a.on == "beckon" && (a.seat.Length != 3 || !Array.TrueForAll(a.seat, float.IsFinite) ||
                    a.cast.Length != 1 || a.cast[0].steps.Length == 0 || a.cast[0].steps[0].go != "here" ||
                    !string.IsNullOrEmpty(a.origin))) Fail("Invalid seat or approach " + a.id);
                foreach (var p in a.props) FindProp(p);
                if (!string.IsNullOrEmpty(a.origin)) FindProp(a.origin);
                foreach (var c in a.when)
                {
                    if (!string.IsNullOrEmpty(c.prop)) FindProp(c.prop);
                    if (!string.IsNullOrEmpty(c.near)) { Place(c.near); Place(c.to); }
                }
                foreach (var r in a.cast)
                {
                    FindActor(r.actor);
                    foreach (var p in r.postures) if (Posture(p).actor != r.actor) Fail("Posture belongs to another actor " + p);
                    foreach (var s in r.steps)
                    {
                        if (!string.IsNullOrEmpty(s.play) && Clip(s.play).loop) Fail("Use pose for loops " + s.play);
                        if (!string.IsNullOrEmpty(s.pose)) Posture(s.pose);
                        if (!string.IsNullOrEmpty(s.freeze)) Posture(s.freeze);
                        if (!string.IsNullOrEmpty(s.go) && s.go != "here" && s.go != "roam") FindSpot(s.go);
                        if (!string.IsNullOrEmpty(s.wait) && !Array.Exists(a.cast, o => Array.Exists(o.steps, t => t.mark == s.wait)))
                            Fail($"Nobody marks '{s.wait}' in {a.id}");
                    }
                }
            }
        }

        // The hands a clip leaves behind must match the posture it hands over to.
        void CheckHands(DirectorClip clip, string from, string to, float until = float.MaxValue)
        {
            var hands = new HashSet<string>(Posture(from).holds);
            foreach (var cue in clip.cues)
            {
                if (cue.at > until) break;
                FindProp(cue.prop);
                if (cue.release) hands.Remove(cue.prop);
                else if (!string.IsNullOrEmpty(cue.slot)) hands.Add(cue.prop);
            }
            if (!hands.SetEquals(Posture(to).holds)) Fail($"{clip.id} does not leave the hands of {to}");
        }

        public void Tick(float dt, in Senses now)
        {
            dt = Math.Clamp(dt, 0f, .1f);
            clock += dt;
            senses = now;
            Triggers();
            foreach (var r in runs)
            {
                r.Age += dt;
                if (!r.Ending && r.Age > r.Act.timeout) Abort(r, "timeout");
            }
            foreach (var a in Actors) Advance(a, dt);
            for (int guard = 0; guard < 16; guard++)
            {
                bool moved = false;
                foreach (var a in Actors) moved |= Perform(a, guard == 0 ? dt : 0f);
                if (!moved) break;
            }
            for (int i = runs.Count - 1; i >= 0; i--)
                if (runs[i].Cast.TrueForAll(a => a.Run != runs[i])) Close(runs[i]);
            if (invitation != null && (clock > invitationUntil || Allowed(invitation, false) && Begin(invitation)))
                invitation = null;
            if (clock >= nextPick) Pick(null);
        }

        // ---------- choosing what happens ----------

        public void Beckon(DirectorAct act)
        {
            if (act?.on != "beckon" || Array.IndexOf(script.acts, act) < 0) return;
            foreach (var run in runs) if (run.Act.on == "beckon") return;
            // Remember the chosen side even after the viewer looks back at the film.
            invitation = act;
            invitationUntil = clock + 42f;
        }

        void Triggers()
        {
            int seen = senses.Watched;
            bool reaching = senses.Invite && seen >= 0;
            if (seen != lastWatched || (reaching && !wasInviting))
            {
                lastWatched = seen;
                pending = seen;
                invited = reaching;
                respondAt = clock + (reaching ? 0 : .38f);
                expires = clock + (reaching ? 4f : 2f);
            }
            wasInviting = reaching;
            if (senses.Touched != lastTouched)
            {
                lastTouched = senses.Touched;
                if (lastTouched >= 0)
                {
                    pending = -1;
                    Pick("touch:" + Actors[lastTouched].Data.id, interrupt:true);
                }
            }
            // The facial layer reacts immediately. Wait briefly for free hands before a larger answer.
            if (pending >= 0 && clock >= respondAt && clock <= expires && Actors[pending].Run == null &&
                invitation?.cast[0].actor != Actors[pending].Data.id)
            {
                string id = Actors[pending].Data.id;
                if (!invited || !Pick(null, visitor:id))
                    Pick((invited ? "touch:" : "look:") + id);
                pending = -1;
            }
        }

        bool Pick(string trigger, bool interrupt = false, string visitor = null)
        {
            bool automatic = trigger == null && visitor == null;
            bool social = automatic && script.companyGap > 0;
            bool due = social && clock >= nextCompany;
            options.Clear();
            float total = 0;
            int best = int.MinValue;
            foreach (var act in script.acts)
            {
                if ((act.on ?? "") != (trigger ?? "")) continue;
                if (visitor != null && (!act.visit || act.cast[0].actor != visitor)) continue;
                if (automatic && act.visit && clock < nextVisit) continue;
                if (social && act.cast.Length > 1 && !due) continue;
                if (!Allowed(act, interrupt)) continue;
                int priority = due && act.cast.Length > 1 ? Math.Max(1, act.priority) : act.priority;
                if (priority > best) { best = priority; options.Clear(); total = 0; }
                if (priority < best) continue;
                options.Add(act);
                total += Math.Max(.001f, act.weight);
            }
            if (automatic) nextPick = clock + (options.Count == 0 ? 1f : Gap());
            if (options.Count == 0) return false;
            double roll = random.NextDouble() * total;
            foreach (var act in options)
            {
                roll -= Math.Max(.001f, act.weight);
                if (roll > 0 && act != options[^1]) continue;
                return Begin(act);
            }
            return false;
        }

        float Gap() => (senses.Quiet ? script.quietGap : script.gap) * (.6f + .8f * (float)random.NextDouble());

        public bool Request(string id)
        {
            var act = Array.Find(script.acts, a => a.id == id);
            return act != null && Allowed(act, false, false) && Begin(act);
        }

        bool Allowed(DirectorAct act, bool interrupts, bool cooldowns = true)
        {
            if (cooldowns && ready.TryGetValue(act.id, out float at) && clock < at) return false;
            foreach (var role in act.cast)
            {
                var a = FindActor(role.actor);
                if (a.Run != null && !(interrupts && a.Run.Act.priority < act.priority)) return false;
                if (a.Run == null && a.Playing != null) return false;
                if (a.Run == null && role.postures.Length > 0 && Array.IndexOf(role.postures, a.Posture.id) < 0) return false;
                if (act.on == "beckon")
                {
                    var entry = role.steps[0];
                    if (!Free(entry.x, entry.z, a.Data.radius, null, a)) return false;
                }
            }
            foreach (var id in act.props)
            {
                var p = FindProp(id);
                if (p.Reserved != null && !(interrupts && p.Reserved.Act.priority < act.priority)) return false;
                if (p.Holder != null && !Array.Exists(act.cast, r => r.actor == p.Holder.Data.id)) return false;
            }
            foreach (var c in act.when)
            {
                if (!string.IsNullOrEmpty(c.prop))
                {
                    var p = FindProp(c.prop);
                    if (!string.IsNullOrEmpty(c.state) && p.State != c.state) return false;
                    if (c.free && p.Holder != null) return false;
                    if (!string.IsNullOrEmpty(c.holder) && p.Holder?.Data.id != c.holder) return false;
                }
                if (!string.IsNullOrEmpty(c.near))
                {
                    var (ax, az) = Place(c.near);
                    var (bx, bz) = Place(c.to);
                    if (Length(ax - bx, az - bz) > c.within) return false;
                }
            }
            return true;
        }

        (float, float) Place(string id)
        {
            if (id == "viewer") return (senses.ViewerX, senses.ViewerZ);
            foreach (var a in Actors) if (a.Data.id == id) return (a.X, a.Z);
            foreach (var p in Props) if (p.Data.id == id) return p.Holder != null ? (p.Holder.X, p.Holder.Z) : (p.X, p.Z);
            var s = FindSpot(id);
            return (s.x, s.z);
        }

        bool Begin(DirectorAct act)
        {
            var run = new ActRun { Act = act };
            foreach (var role in act.cast) run.Cast.Add(FindActor(role.actor));
            if (!Frame(run))
            {
                ready[act.id] = clock + 3f;
                return false;
            }
            foreach (var a in run.Cast)
                if (a.Run != null) Abort(a.Run, "interrupted by " + act.id);
            foreach (var id in act.props)
            {
                var p = FindProp(id);
                p.Reserved = run;
            }
            for (int i = 0; i < run.Cast.Count; i++)
            {
                var a = run.Cast[i];
                a.Run = run;
                a.Role = act.cast[i];
                a.Step = 0;
                a.Entered = false;
                a.Timer = 0;
                // A clip still running is left at its next safe moment first.
                a.Ending = a.Playing != null;
            }
            ready[act.id] = clock + act.cooldown;
            if (act.cast.Length > 1 && script.companyGap > 0)
                nextCompany = clock + script.companyGap * (.8f + .4f * (float)random.NextDouble()) * (senses.Quiet ? 1.45f : 1f);
            if (act.visit) nextVisit = clock + (senses.Quiet ? 120 : 72);
            runs.Add(run);
            Log?.Invoke($"{clock:0.00} begin {act.id}");
            return true;
        }

        // Stage the act around a prop where it stands today. Every mark has to be
        // on the rug and clear of everything that is not part of the act.
        bool Frame(ActRun run)
        {
            var act = run.Act;
            if (string.IsNullOrEmpty(act.origin)) return true;
            var prop = FindProp(act.origin);
            (run.X, run.Z) = Place(act.origin);
            float face = act.facesViewer ? Bearing(senses.ViewerX - run.X, senses.ViewerZ - run.Z) : prop.Yaw;
            foreach (float turn in act.turns.Length > 0 ? act.turns : new[] { 0f })
            {
                float yaw = face + turn;
                if (prop.Holder == null && prop.Data.symmetry > 0)
                {
                    float unit = 360f / prop.Data.symmetry;
                    yaw = prop.Yaw + (float)Math.Round(Delta(prop.Yaw, yaw) / unit) * unit;
                }
                run.Yaw = yaw;
                bool clear = true;
                foreach (var role in act.cast)
                    foreach (var s in role.steps)
                    {
                        if (s.go != "here") continue;
                        var (x, z) = ToStage(run, s.x, s.z);
                        clear &= Free(x, z, FindActor(role.actor).Data.radius, run, null);
                    }
                if (clear) return true;
            }
            return false;
        }

        static (float, float) ToStage(ActRun run, float x, float z)
        {
            double r = run.Yaw * Math.PI / 180;
            float s = (float)Math.Sin(r), c = (float)Math.Cos(r);
            return (run.X + x * c + z * s, run.Z - x * s + z * c);
        }

        bool Free(float x, float z, float radius, ActRun run, Actor self)
        {
            var area = script.area;
            if (x < area.minX || x > area.maxX || z < area.minZ || z > area.maxZ) return false;
            foreach (var d in area.blocked) if (Length(d.x - x, d.z - z) < d.radius + radius) return false;
            foreach (var a in Actors)
                if (a != self && (run == null || !run.Cast.Contains(a)) && Length(a.X - x, a.Z - z) < a.Data.radius + radius) return false;
            foreach (var p in Props)
                if (p.Holder == null && (run == null || p.Reserved != run && Array.IndexOf(run.Act.props, p.Data.id) < 0) &&
                    Length(p.X - x, p.Z - z) < p.Data.radius + radius) return false;
            return true;
        }

        public void Interrupt(int actor)
        {
            var run = Actors[actor].Run;
            // The authored return is the only safe way out of the seat and past the props.
            if (run != null && run.Act.on != "beckon") Abort(run, "requested");
        }

        void Abort(ActRun run, string reason)
        {
            if (run.Ending) return;
            run.Ending = true;
            Log?.Invoke($"{clock:0.00} abort {run.Act.id}: {reason}");
            foreach (var a in run.Cast)
            {
                if (a.Run != run) continue;
                a.Ending = true;
                if (a.Playing == null) Leave(a);
            }
        }

        // The actor is free and stands wherever the act left them.
        void Leave(Actor a)
        {
            // Caught in the act, they go on pretending instead of resuming the crouch.
            if (a.Frozen && new HashSet<string>(a.Posture.holds).SetEquals(Posture(a.Role.steps[a.Step].freeze).holds))
                a.Posture = Posture(a.Role.steps[a.Step].freeze);
            if (a.Walking || a.Clip != Clip(a.Posture.clip)) Settle(a, .2f);
            a.Walking = a.Frozen = a.Ending = false;
            a.Run = null;
            a.Role = null;
            a.Path.Clear();
        }

        void Close(ActRun run)
        {
            foreach (var p in Props) if (p.Reserved == run) p.Reserved = null;
            runs.Remove(run);
            Log?.Invoke($"{clock:0.00} end {run.Act.id}");
        }

        // ---------- playing one actor ----------

        void Start(Actor a, DirectorClip clip, float fade)
        {
            a.Clip = clip;
            a.Time = 0;
            a.Rate = 1;
            a.NextCue = 0;
            (a.BaseX, a.BaseZ, a.BaseYaw) = (a.X, a.Z, a.Yaw);
            stage.Play(a.Index, clip, fade);
        }

        void Settle(Actor a, float fade)
        {
            a.Playing = null;
            a.Walking = false;
            Start(a, Clip(a.Posture.clip), fade);
        }

        void PlayOnce(Actor a, DirectorClip clip)
        {
            a.Walking = false;
            a.Playing = clip;
            Start(a, clip, clip.fade);
        }

        void Advance(Actor a, float dt)
        {
            a.Time += dt * a.Rate;
            if (a.Clip.loop) { while (a.Time >= a.Clip.seconds) a.Time -= a.Clip.seconds; }
            if (a.Playing == null) return;
            Travel(a);
            while (a.NextCue < a.Clip.cues.Length && a.Clip.cues[a.NextCue].at <= a.Time)
                Cue(a, a.Clip.cues[a.NextCue++]);
            // Leave only at an authored safe moment, so nobody lets go of a chair in mid air.
            if (a.Ending)
                foreach (var cut in a.Clip.cuts)
                    if (cut.at <= a.Time && a.Time < cut.at + .12f)
                    {
                        a.Posture = Posture(cut.to);
                        Break(a, .3f);
                        return;
                    }
            if (a.Time < a.Clip.seconds) return;
            a.Posture = Posture(a.Clip.to ?? a.Posture.id);
            a.Playing = null;
            if (a.Ending) Break(a, .2f);
        }

        static void Travel(Actor a)
        {
            var path = a.Clip.path;
            if (path.Length == 0) return;
            int i = 0;
            while (i < path.Length - 1 && path[i + 1].at <= a.Time) i++;
            var k = path[i];
            var n = path[Math.Min(i + 1, path.Length - 1)];
            float u = n.at > k.at ? Math.Clamp((a.Time - k.at) / (n.at - k.at), 0f, 1f) : 0f;
            float x = k.x + (n.x - k.x) * u, z = k.z + (n.z - k.z) * u;
            double r = a.BaseYaw * Math.PI / 180;
            float s = (float)Math.Sin(r), c = (float)Math.Cos(r);
            a.X = a.BaseX + x * c + z * s;
            a.Z = a.BaseZ - x * s + z * c;
            a.Yaw = a.BaseYaw + k.yaw + (n.yaw - k.yaw) * u;
        }

        void Break(Actor a, float fade)
        {
            Settle(a, fade);
            a.Ending = false;
            if (a.Run.Ending) Leave(a);
        }

        void Cue(Actor a, DirectorCue cue)
        {
            var p = FindProp(cue.prop);
            if (!string.IsNullOrEmpty(cue.state)) p.State = cue.state;
            if (cue.release)
            {
                if (p.Holder != a) return;
                stage.Release(p.Index, out p.X, out p.Z, out p.Yaw);
                p.Holder = null;
                p.Slot = null;
            }
            else if (!string.IsNullOrEmpty(cue.slot))
            {
                p.Holder = a;
                p.Slot = cue.slot;
                stage.Hold(p.Index, a.Index, cue.slot);
            }
        }

        // Returns true when the actor went on to another step and others may react now.
        bool Perform(Actor a, float dt)
        {
            if (a.Run == null || a.Ending || a.Playing != null) return false;
            if (a.Step >= a.Role.steps.Length)
            {
                Leave(a);
                return true;
            }
            var s = a.Role.steps[a.Step];
            var run = a.Run;
            bool done = false;
            if (!string.IsNullOrEmpty(s.mark)) { run.Marks.Add(s.mark); done = true; }
            else if (!string.IsNullOrEmpty(s.wait))
            {
                Rest(a);
                done = run.Marks.Contains(s.wait);
                if (!done && Waited(a, dt) > SyncTimeout) Abort(run, "nobody came for " + s.wait);
            }
            else if (!string.IsNullOrEmpty(s.sync)) done = Sync(a, run, s.sync, dt);
            else if (!string.IsNullOrEmpty(s.go)) done = Go(a, run, s, dt);
            else if (!string.IsNullOrEmpty(s.play))
            {
                var clip = Clip(s.play);
                if (!a.Entered)
                {
                    if (!Reach(a, clip.from)) return a.Playing != null;
                    a.Entered = true;
                    PlayOnce(a, clip);
                    return true;
                }
                done = true;
            }
            else if (!string.IsNullOrEmpty(s.pose)) done = Reach(a, s.pose);
            else
            {
                Rest(a);
                done = Waited(a, dt) >= s.hold;
            }
            if (!done || a.Run == null || a.Ending) return false;
            Next(a);
            return true;
        }

        void Next(Actor a)
        {
            a.Step++;
            a.Entered = false;
            a.Timer = 0;
            a.Path.Clear();
            a.Gait = null;
        }

        void Rest(Actor a)
        {
            if (a.Walking || a.Clip != Clip(a.Posture.clip)) Settle(a, .22f);
        }

        float Waited(Actor a, float dt) => a.Timer += dt;

        // All roles that share this name leave on the same tick.
        bool Sync(Actor a, ActRun run, string name, float dt)
        {
            Rest(a);
            if (run.Marks.Contains(name)) return true;
            // Others may be standing still because the viewer is watching them.
            if (!run.Cast.Exists(o => o.Frozen) && Waited(a, dt) > SyncTimeout) { Abort(run, "nobody came for " + name); return false; }
            foreach (var other in run.Cast)
            {
                if (!Array.Exists(other.Role?.steps ?? Array.Empty<DirectorStep>(), t => t.sync == name)) continue;
                if (other.Run != run || other.Playing != null || other.Step >= other.Role.steps.Length || other.Role.steps[other.Step].sync != name) return false;
            }
            run.Marks.Add(name);
            return true;
        }

        // Walk the posture graph one authored transition at a time.
        bool Reach(Actor a, string goal)
        {
            if (string.IsNullOrEmpty(goal) || a.Posture.id == goal)
            {
                Rest(a);
                return true;
            }
            var link = Route(a.Posture.id, p => p == goal);
            if (link == null)
            {
                Abort(a.Run, $"no way from {a.Posture.id} to {goal}");
                return false;
            }
            Follow(a, link);
            return false;
        }

        void Follow(Actor a, DirectorLink link)
        {
            if (string.IsNullOrEmpty(link.clip))
            {
                a.Posture = Posture(link.to);
                Settle(a, .16f);
                return;
            }
            PlayOnce(a, Clip(link.clip));
        }

        DirectorLink Route(string from, Func<string, bool> goal)
        {
            var first = new Dictionary<string, DirectorLink> { [from] = null };
            var queue = new Queue<string>();
            queue.Enqueue(from);
            while (queue.Count > 0)
            {
                string at = queue.Dequeue();
                if (at != from && goal(at)) return first[at];
                foreach (var l in script.links)
                    if (l.from == at && !first.ContainsKey(l.to))
                    {
                        first[l.to] = first[at] ?? l;
                        queue.Enqueue(l.to);
                    }
            }
            return null;
        }

        // ---------- walking ----------

        DirectorGait GaitFor(string posture, string style)
        {
            DirectorGait any = null;
            foreach (var g in script.gaits)
            {
                if (g.posture != posture) continue;
                if (g.style == style) return g;
                any ??= g;
            }
            return any;
        }

        bool Go(Actor a, ActRun run, DirectorStep s, float dt)
        {
            if (!a.Entered)
            {
                if (GaitFor(a.Posture.id, s.style) == null)
                {
                    var link = Route(a.Posture.id, p => GaitFor(p, s.style) != null);
                    if (link == null) Abort(run, "cannot walk from " + a.Posture.id);
                    else Follow(a, link);
                    return false;
                }
                if (!Aim(a, run, s)) { Abort(run, "no room to go " + s.go); return false; }
                a.Entered = true;
                a.Replan = 0;
                a.FrozenFor = a.Watched = 0;
            }
            if (!string.IsNullOrEmpty(s.freeze) && Stare(a, run, s, dt)) return false;
            a.Gait = GaitFor(a.Posture.id, s.style);
            var gait = Clip(a.Gait.clip);
            a.Replan -= dt;
            if (a.Replan <= 0)
            {
                a.Replan = .35f;
                Plan(a, run);
                if (s.back) a.Path.Clear();
            }
            float goalX = a.GoalX, goalZ = a.GoalZ;
            if (a.Path.Count > 0) (goalX, goalZ) = a.Path[0];
            float dx = goalX - a.X, dz = goalZ - a.Z, left = Length(dx, dz);
            bool final = a.Path.Count == 0;
            if (final && left < Arrive)
            {
                a.X = a.GoalX;
                a.Z = a.GoalZ;
                float spin = Delta(a.Yaw, a.GoalYaw), most = a.Data.turnSpeed * dt;
                if (Math.Abs(spin) <= Math.Max(.05f, most))
                {
                    a.Yaw = a.GoalYaw;
                    Rest(a);
                    return true;
                }
                if (Math.Abs(spin) > 12f) Walk(a, gait, .8f);
                a.Yaw += Math.Clamp(spin, -most, most);
                return false;
            }
            float want = s.back ? a.GoalYaw : Bearing(dx, dz), turn = Delta(a.Yaw, want), step = a.Data.turnSpeed * dt;
            // Very short corrections are shuffled without turning around.
            bool shuffle = final && left < .045f && !s.back;
            if (!shuffle) a.Yaw += Math.Clamp(turn, -step, step);
            float facing = shuffle ? .5f : s.back ? Math.Clamp((12f - Math.Abs(turn)) / 8f, 0f, 1f) : Math.Clamp(1f - (Math.Abs(turn) - 15f) / 60f, 0f, 1f);
            float speed = a.Gait.speed * facing;
            if (final) speed *= Math.Clamp(left / .06f, .45f, 1f);
            Walk(a, gait, Math.Max(.55f, speed / a.Gait.speed));
            float move = Math.Min(left, speed * dt);
            if (left > 0)
            {
                a.X += dx / left * move;
                a.Z += dz / left * move;
            }
            if (!final && left - move < .03f) a.Path.RemoveAt(0);
            if (Waited(a, dt) > 25f) Abort(run, a.Data.id + " could not get there");
            return false;
        }

        void Walk(Actor a, DirectorClip gait, float rate)
        {
            if (!a.Walking || a.Clip != gait)
            {
                a.Walking = true;
                Start(a, gait, .16f);
            }
            a.Rate = rate;
        }

        // Statues: stand still while the viewer looks, carry on after they look away.
        bool Stare(Actor a, ActRun run, DirectorStep s, float dt)
        {
            bool watched = senses.Watched == a.Index;
            a.Watched = watched ? .7f : a.Watched - dt;
            if (a.Watched <= 0)
            {
                a.Frozen = false;
                return false;
            }
            a.FrozenFor += dt;
            if (!a.Frozen)
            {
                a.Frozen = true;
                a.Walking = false;
                Start(a, Clip(Posture(s.freeze).clip), .07f);
            }
            if (a.FrozenFor > LongestStare) Abort(run, "caught by the viewer");
            return true;
        }

        bool Aim(Actor a, ActRun run, DirectorStep s)
        {
            if (s.go == "here")
            {
                (a.GoalX, a.GoalZ) = ToStage(run, s.x, s.z);
                a.GoalYaw = run.Yaw + s.yaw;
                return true;
            }
            float r = a.Data.radius;
            if (s.go == "roam")
            {
                var area = script.area;
                for (int i = 0; i < 24; i++)
                {
                    float x = area.minX + (float)random.NextDouble() * (area.maxX - area.minX);
                    float z = area.minZ + (float)random.NextDouble() * (area.maxZ - area.minZ);
                    if (!Free(x, z, r + .05f, null, a) || Length(x - a.X, z - a.Z) < .3f) continue;
                    a.GoalX = x;
                    a.GoalZ = z;
                    a.GoalYaw = Bearing(senses.ViewerX - x, senses.ViewerZ - z) + 50f * ((float)random.NextDouble() - .5f);
                    return true;
                }
                return false;
            }
            var spot = FindSpot(s.go);
            // If the front row is occupied, a visitor can stop one step farther back.
            for (int row = 0; row <= (run.Act.visit ? 1 : 0); row++)
            for (int i = 0; i < 9; i++)
            {
                float x = spot.x + (i + 1) / 2 * .14f * (i % 2 == 0 ? 1 : -1);
                float z = spot.z + row * .24f;
                if (!Free(x, z, r, null, a)) continue;
                a.GoalX = x;
                a.GoalZ = z;
                a.GoalYaw = spot.yaw;
                return true;
            }
            return false;
        }

        // One waypoint past each obstacle. The rug is small and nearly empty.
        void Plan(Actor a, ActRun run)
        {
            a.Path.Clear();
            float x = a.X, z = a.Z;
            for (int hop = 0; hop < 4; hop++)
            {
                if (!Blocker(a, x, z, a.GoalX, a.GoalZ, out float ox, out float oz, out float reach)) return;
                float dx = a.GoalX - x, dz = a.GoalZ - z, len = Math.Max(.001f, Length(dx, dz));
                dx /= len;
                dz /= len;
                float side = (ox - x) * dz - (oz - z) * dx > 0 ? -1f : 1f;
                bool found = false;
                for (int k = 0; k < 2 && !found; k++, side = -side)
                {
                    float wx = ox + side * dz * reach, wz = oz - side * dx * reach;
                    var area = script.area;
                    if (wx < area.minX || wx > area.maxX || wz < area.minZ || wz > area.maxZ) continue;
                    if (Length(wx - x, wz - z) < .02f) continue;
                    a.Path.Add((wx, wz));
                    x = wx;
                    z = wz;
                    found = true;
                }
                if (!found) return;
            }
        }

        bool Blocker(Actor self, float x, float z, float gx, float gz, out float ox, out float oz, out float reach)
        {
            float dx = gx - x, dz = gz - z, len = Length(dx, dz), best = float.MaxValue;
            ox = oz = reach = 0;
            if (len < .02f) return false;
            dx /= len;
            dz /= len;
            float bx = 0, bz = 0, br = 0;
            void Test(float px, float pz, float radius)
            {
                float r = radius + self.Data.radius;
                float t = (px - x) * dx + (pz - z) * dz;
                // Goals beside a prop and starts beside a prop are intended contact.
                if (t <= 0 || t >= len || Length(px - gx, pz - gz) < r || t >= best) return;
                if (Math.Abs((px - x) * dz - (pz - z) * dx) >= r * .98f) return;
                best = t;
                bx = px;
                bz = pz;
                br = r * 1.12f;
            }
            foreach (var d in script.area.blocked) Test(d.x, d.z, d.radius);
            foreach (var p in Props) if (p.Holder == null) Test(p.X, p.Z, p.Data.radius);
            foreach (var a in Actors) if (a != self) Test(a.X, a.Z, a.Data.radius);
            ox = bx;
            oz = bz;
            reach = br;
            return best < float.MaxValue;
        }

        static float Length(float x, float z) => (float)Math.Sqrt(x * x + z * z);
        static float Bearing(float x, float z) => (float)(Math.Atan2(x, z) * 180 / Math.PI);
        public static float Delta(float from, float to)
        {
            float d = (to - from) % 360f;
            return d > 180f ? d - 360f : d < -180f ? d + 360f : d;
        }
    }
}
