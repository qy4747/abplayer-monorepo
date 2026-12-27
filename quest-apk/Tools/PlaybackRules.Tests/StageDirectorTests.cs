using System;
using System.Collections.Generic;
using System.Linq;
using ABPlayer.SceneKit;
using Xunit;

namespace PlaybackRules.Tests
{
    public class StageDirectorTests
    {
        const float Dt = 1f / 72;

        sealed class Stage : StageDirector.IStage
        {
            public StageDirector Director;
            public readonly List<(int actor, string clip, float at)> Played = new();
            public float Now;
            public void Play(int actor, DirectorClip clip, float fade) => Played.Add((actor, clip.id, Now));
            public void Hold(int prop, int actor, string slot) { }
            // Held in front of the body, like the authored slot track.
            public void Release(int prop, out float x, out float z, out float yaw)
            {
                var a = Director.Props[prop].Holder;
                double r = a.Yaw * Math.PI / 180;
                x = a.X + .15f * (float)Math.Sin(r);
                z = a.Z + .15f * (float)Math.Cos(r);
                yaw = a.Yaw;
            }
        }

        static DirectorClip Loop(string id, string actor) => new() { id = id, actor = actor, seconds = 1, loop = true };

        static DirectorScript Script() => new()
        {
            version = 1, gap = 1e6f, quietGap = 1e6f,
            spots = new[] { new DirectorSpot { id = "viewer-side", x = 0, z = 1, yaw = 180 } },
            actors = new[]
            {
                new DirectorActor { id = "whale", posture = "w.bowl", x = -.8f, z = 1.6f },
                new DirectorActor { id = "cam", posture = "c.stand", x = .8f, z = 2.4f }
            },
            props = new[]
            {
                new DirectorProp { id = "stool", x = 0, z = 1.9f, yaw = 20, symmetry = 2 },
                new DirectorProp { id = "bowl", holder = "whale", slot = "A", symmetry = 0 }
            },
            clips = new[]
            {
                Loop("w.idle", "whale"), Loop("w.walk", "whale"), Loop("w.floor", "whale"),
                Loop("c.idle", "cam"), Loop("c.walk", "cam"), Loop("c.giggle", "cam"), Loop("c.statue", "cam"),
                new DirectorClip { id = "w.fall", actor = "whale", seconds = 2, from = "w.bowl", to = "w.floor",
                    cuts = new[] { new DirectorCut { at = .3f, to = "w.bowl" }, new DirectorCut { at = 1.5f, to = "w.floor" } } },
                new DirectorClip { id = "w.rise", actor = "whale", seconds = 1, from = "w.floor", to = "w.bowl" },
                new DirectorClip { id = "w.sit", actor = "whale", seconds = 1, from = "w.bowl", to = "w.floor" },
                new DirectorClip { id = "w.tell", actor = "whale", seconds = 2, from = "w.bowl", to = "w.bowl" },
                new DirectorClip { id = "w.spill", actor = "whale", seconds = 1, from = "w.bowl", to = "w.stand",
                    cues = new[] { new DirectorCue { at = .5f, prop = "bowl", release = true, state = "tipped" } } },
                new DirectorClip { id = "w.right", actor = "whale", seconds = 1, from = "w.stand", to = "w.bowl",
                    cues = new[] { new DirectorCue { at = .4f, prop = "bowl", slot = "A", state = "up" } } },
                Loop("w.empty", "whale"),
                new DirectorClip { id = "c.pull", actor = "cam", seconds = 2, from = "c.stand", to = "c.stool",
                    cues = new[] { new DirectorCue { at = .6f, prop = "stool", slot = "A" } },
                    cuts = new[] { new DirectorCut { at = .3f, to = "c.stand" }, new DirectorCut { at = 1.5f, to = "c.stool" } } },
                new DirectorClip { id = "c.put", actor = "cam", seconds = 1, from = "c.stool", to = "c.stand",
                    cues = new[] { new DirectorCue { at = .7f, prop = "stool", release = true } } }
            },
            postures = new[]
            {
                new DirectorPosture { id = "w.bowl", actor = "whale", clip = "w.idle", holds = new[] { "bowl" } },
                new DirectorPosture { id = "w.floor", actor = "whale", clip = "w.floor", holds = new[] { "bowl" } },
                new DirectorPosture { id = "w.stand", actor = "whale", clip = "w.empty" },
                new DirectorPosture { id = "c.stand", actor = "cam", clip = "c.idle" },
                new DirectorPosture { id = "c.stool", actor = "cam", clip = "c.giggle", holds = new[] { "stool" } },
                new DirectorPosture { id = "c.statue", actor = "cam", clip = "c.statue" }
            },
            gaits = new[]
            {
                new DirectorGait { posture = "w.bowl", style = "walk", clip = "w.walk", speed = .3f },
                new DirectorGait { posture = "w.stand", style = "walk", clip = "w.walk", speed = .3f },
                new DirectorGait { posture = "c.stand", style = "walk", clip = "c.walk", speed = .3f }
            },
            links = new[]
            {
                new DirectorLink { from = "w.floor", to = "w.bowl", clip = "w.rise" },
                new DirectorLink { from = "w.bowl", to = "w.floor", clip = "w.sit" },
                new DirectorLink { from = "c.stool", to = "c.stand", clip = "c.put" },
                new DirectorLink { from = "c.stand", to = "c.statue" },
                new DirectorLink { from = "c.statue", to = "c.stand" }
            },
            acts = new[]
            {
                new DirectorAct
                {
                    id = "prank", origin = "stool", facesViewer = true, turns = new[] { 60f, -60, 120, -120 }, priority = 5, cooldown = 100,
                    props = new[] { "stool", "bowl" },
                    when = new[] { new DirectorCondition { prop = "stool", free = true, state = "up" } },
                    cast = new[]
                    {
                        new DirectorRole { actor = "whale", postures = new[] { "w.bowl" }, steps = new DirectorStep[]
                        {
                            new() { go = "here", z = .14f }, new() { sync = "pull" }, new() { play = "w.fall" }, new() { hold = .4f }, new() { play = "w.rise" },
                            new() { go = "viewer-side" }, new() { mark = "tells" }, new() { play = "w.tell" }, new() { pose = "w.floor" }, new() { hold = 1 }
                        } },
                        new DirectorRole { actor = "cam", postures = new[] { "c.stand" }, steps = new DirectorStep[]
                        {
                            new() { go = "here", z = -.3f, freeze = "c.statue" }, new() { sync = "pull" }, new() { play = "c.pull" },
                            new() { wait = "tells" }, new() { pose = "c.stand" }, new() { pose = "c.statue" }, new() { hold = 1 }
                        } }
                    }
                },
                new DirectorAct { id = "tidy", weight = 5, cooldown = 0, props = new[] { "stool" }, cast = new[]
                    { new DirectorRole { actor = "cam", postures = new[] { "c.stool" }, steps = new[] { new DirectorStep { pose = "c.stand" } } } } },
                new DirectorAct { id = "spill", cooldown = 0, props = new[] { "bowl" }, cast = new[]
                    { new DirectorRole { actor = "whale", postures = new[] { "w.bowl" }, steps = new[] { new DirectorStep { play = "w.spill" }, new DirectorStep { go = "viewer-side" } } } } },
                new DirectorAct { id = "right-bowl", cooldown = 0, origin = "bowl", facesViewer = true, props = new[] { "bowl" },
                    when = new[] { new DirectorCondition { prop = "bowl", state = "tipped", free = true } }, cast = new[]
                    { new DirectorRole { actor = "whale", postures = new[] { "w.stand" }, steps = new[] { new DirectorStep { go = "here", z = -.15f }, new DirectorStep { play = "w.right" } } } } },
                new DirectorAct { id = "petted", on = "touch:whale", priority = 9, cooldown = 0, cast = new[]
                    { new DirectorRole { actor = "whale", steps = new[] { new DirectorStep { pose = "w.floor" } } } } }
            }
        };

        static (StageDirector, Stage) Open(DirectorScript s = null, int seed = 4)
        {
            var stage = new Stage();
            // The constructor already asks the stage to play idles.
            var d = new StageDirector(s ?? Script(), stage, seed);
            stage.Director = d;
            return (d, stage);
        }

        static StageDirector.Senses Eyes(int watched = -1, int touched = -1) => new() { Watched = watched, Touched = touched };

        static float Run(StageDirector d, Stage s, float seconds, Func<StageDirector.Senses> senses = null, Func<bool> until = null)
        {
            float t = 0;
            while (t < seconds)
            {
                d.Tick(Dt, senses?.Invoke() ?? Eyes());
                t += Dt;
                s.Now += Dt;
                Invariants(d);
                if (until != null && until()) return t;
            }
            Assert.True(until == null, "Timed out waiting for the expected moment");
            return t;
        }

        static void Invariants(StageDirector d)
        {
            foreach (var a in d.Actors)
            {
                Assert.InRange(a.X, -1.35f, 1.35f);
                Assert.InRange(a.Z, .45f, 3.05f);
                // An actor's hands always agree with the posture it rests in.
                if (a.Clip.loop && !a.Frozen)
                    Assert.Equal(a.Posture.holds.OrderBy(h => h), d.Props.Where(p => p.Holder == a).Select(p => p.Data.id).OrderBy(h => h));
            }
        }

        static bool Quiet(StageDirector d) => d.Actors.All(a => a.Act == null);

        [Fact]
        public void PrankLeavesTheRoomAsItEnded()
        {
            var (d, s) = Open();
            Assert.True(d.Request("prank"));
            Run(d, s, 60, until: () => Quiet(d));
            var stool = d.Props[0];
            Assert.Null(stool.Holder);
            Assert.True(Math.Abs(stool.X) + Math.Abs(stool.Z - 1.9f) > .1f);
            Assert.Equal("w.floor", d.Actors[0].Posture.id);
            Assert.Equal("c.statue", d.Actors[1].Posture.id);
            Assert.InRange(d.Actors[0].Z, .99f, 1.01f);
            var (x, z) = (stool.X, stool.Z);
            Run(d, s, 5);
            Assert.Equal((x, z), (stool.X, stool.Z));
        }

        [Fact]
        public void PartnersStartOnTheSameTick()
        {
            var (d, s) = Open();
            d.Request("prank");
            Run(d, s, 60, until: () => Quiet(d));
            Assert.Equal(s.Played.Single(p => p.clip == "w.fall").at, s.Played.Single(p => p.clip == "c.pull").at);
            Assert.True(s.Played.Single(p => p.clip == "c.put").at > s.Played.Single(p => p.clip == "w.tell").at - .01f);
        }

        [Fact]
        public void ASecondPrankIsStagedAroundTheMovedStool()
        {
            var script = Script();
            script.acts[0].cooldown = 0;
            var (d, s) = Open(script);
            for (int i = 0; i < 4; i++)
            {
                var (x, z) = (d.Props[0].X, d.Props[0].Z);
                // Roles name the postures they start from, so both have to get ready first.
                d.Actors[0].Posture = d.Actors[0].Posture;
                script.acts[0].cast[0].postures = Array.Empty<string>();
                script.acts[0].cast[1].postures = Array.Empty<string>();
                Assert.True(d.Request("prank"));
                Run(d, s, 80, until: () => Quiet(d));
                Assert.NotEqual((x, z), (d.Props[0].X, d.Props[0].Z));
            }
        }

        [Fact]
        public void WatchedSneakFreezesThenCarriesOn()
        {
            var (d, s) = Open();
            d.Request("prank");
            Run(d, s, .6f);
            var cam = d.Actors[1];
            Run(d, s, .1f, () => Eyes(1));
            Assert.True(cam.Frozen);
            Assert.Equal("c.statue", cam.Clip.id);
            var (x, z) = (cam.X, cam.Z);
            Run(d, s, 3, () => Eyes(1));
            Assert.Equal((x, z), (cam.X, cam.Z));
            Run(d, s, 60, until: () => Quiet(d));
            Assert.Contains(s.Played, p => p.clip == "c.pull");
        }

        [Fact]
        public void StaringForeverEndsThePlotWithoutMovingTheStool()
        {
            var (d, s) = Open();
            d.Request("prank");
            Run(d, s, .6f);
            Run(d, s, 20, () => Eyes(1), () => Quiet(d));
            Assert.Equal((0f, 1.9f), (d.Props[0].X, d.Props[0].Z));
            Assert.Null(d.Props[0].Holder);
            Assert.DoesNotContain(s.Played, p => p.clip == "w.fall");
            Assert.Equal("c.statue", d.Actors[1].Posture.id);
            Assert.False(d.Actors[1].Frozen);
            Assert.Equal("c.statue", s.Played.Last(p => p.actor == 1).clip);
        }

        [Fact]
        public void InterruptionAtAnyMomentKeepsHandsAndPropsConsistent()
        {
            for (float when = .1f; when < 16; when += .23f)
            {
                var (d, s) = Open();
                d.Request("prank");
                Run(d, s, when);
                d.Interrupt(0);
                Run(d, s, 5, until: () => Quiet(d));
                // Whoever still holds the stool puts it down later, where they stand.
                if (d.Props[0].Holder != null)
                {
                    Assert.True(d.Request("tidy"));
                    Run(d, s, 5, until: () => Quiet(d));
                }
                Assert.Null(d.Props[0].Holder);
                Assert.Equal("whale", d.Props[1].Holder.Data.id);
                Assert.Contains(d.Actors[0].Posture.id, new[] { "w.bowl", "w.floor" });
            }
        }

        [Fact]
        public void TouchWinsOverAnActAndWaitsForASafeMoment()
        {
            var (d, s) = Open();
            d.Request("prank");
            Run(d, s, 60, until: () => d.Actors[0].Clip.id == "w.fall" && d.Actors[0].Time > .5f);
            Run(d, s, .05f, () => Eyes(0, 0));
            Assert.Equal("petted", d.Actors[0].Act);
            Assert.Equal("w.fall", d.Actors[0].Clip.id);
            Run(d, s, 1.1f, () => Eyes(0, 0));
            Assert.Equal("w.floor", d.Actors[0].Clip.id);
            Run(d, s, 5, until: () => Quiet(d));
        }

        [Fact]
        public void ASpilledBowlStaysUntilSomebodyRightsIt()
        {
            var (d, s) = Open();
            Assert.False(d.Request("right-bowl"));
            Assert.True(d.Request("spill"));
            Run(d, s, 30, until: () => Quiet(d));
            var bowl = d.Props[1];
            Assert.Equal("tipped", bowl.State);
            var (x, z) = (bowl.X, bowl.Z);
            Run(d, s, 20);
            Assert.Equal((x, z, "tipped"), (bowl.X, bowl.Z, bowl.State));
            Assert.False(d.Request("prank"));
            Assert.True(d.Request("right-bowl"));
            Run(d, s, 30, until: () => Quiet(d));
            Assert.Equal("up", bowl.State);
            Assert.Equal("whale", bowl.Holder.Data.id);
        }

        [Fact]
        public void PropsInUseCannotBeTakenByAnotherAct()
        {
            var (d, s) = Open();
            d.Request("prank");
            Run(d, s, 1);
            Assert.False(d.Request("tidy"));
            Assert.False(d.Request("spill"));
        }

        [Fact]
        public void WalkersGoAroundTheStool()
        {
            var script = Script();
            script.actors[0].x = 0;
            script.actors[0].z = 2.6f;
            script.acts = new[] { new DirectorAct { id = "come", cast = new[] { new DirectorRole { actor = "whale", steps = new[] { new DirectorStep { go = "viewer-side" } } } } } };
            var (d, s) = Open(script);
            Assert.True(d.Request("come"));
            float nearest = 9;
            Run(d, s, 30, until: () =>
            {
                var a = d.Actors[0];
                nearest = Math.Min(nearest, MathF.Sqrt(a.X * a.X + (a.Z - 1.9f) * (a.Z - 1.9f)));
                return Quiet(d);
            });
            Assert.InRange(nearest, .19f, .5f);
            Assert.InRange(d.Actors[0].Z, .99f, 1.01f);
        }

        [Fact]
        public void ALongEveningNeverJams()
        {
            for (int seed = 0; seed < 12; seed++)
            {
                var script = Script();
                script.gap = .5f;
                script.quietGap = 2;
                foreach (var a in script.acts) a.cooldown = Math.Min(a.cooldown, 6);
                script.acts = script.acts.Append(new DirectorAct { id = "stroll", cooldown = 0, cast = new[]
                    { new DirectorRole { actor = "whale", steps = new[] { new DirectorStep { go = "roam" } } } } })
                    .Append(new DirectorAct { id = "prowl", cooldown = 0, cast = new[]
                    { new DirectorRole { actor = "cam", postures = new[] { "c.stand", "c.statue" }, steps = new[] { new DirectorStep { go = "roam" } } } } }).ToArray();
                var (d, s) = Open(script, seed);
                int begun = 0, late = 0;
                d.Log += m => { if (m.Contains("begin")) { begun++; if (s.Now > 1000) late++; } };
                var r = new Random(seed);
                int watched = -1, touched = -1;
                Run(d, s, 1200, () =>
                {
                    if (r.Next(400) == 0) { watched = r.Next(3) - 1; touched = r.Next(4) == 0 ? watched : -1; }
                    return Eyes(watched, touched);
                });
                Assert.True(begun > 100, $"seed {seed} only began {begun}");
                Assert.True(late > 8, $"seed {seed} went quiet at the end: {late}");
            }
        }

        [Fact]
        public void APerformanceCarriesItsActorAlong()
        {
            var script = Script();
            script.actors[0].yaw = 90;
            script.clips.First(c => c.id == "w.tell").path = new[] { new DirectorKey { at = .5f }, new DirectorKey { at = 1.5f, x = .1f, z = -.2f, yaw = 30 } };
            script.acts = new[] { new DirectorAct { id = "tell", cast = new[] { new DirectorRole { actor = "whale", steps = new[] { new DirectorStep { play = "w.tell" } } } } } };
            var (d, s) = Open(script);
            var a = d.Actors[0];
            d.Request("tell");
            Run(d, s, 1f);
            Assert.InRange(a.X, -.91f, -.89f);
            Run(d, s, 5, until: () => Quiet(d));
            Assert.Equal(-1f, a.X, 3);
            Assert.Equal(1.5f, a.Z, 3);
            Assert.Equal(120f, a.Yaw, 2);
        }

        [Fact]
        public void BeckonWaitsForCompanyAndDoesNotRestartOnTouch()
        {
            var script = Script();
            var visit = new DirectorAct
            {
                id = "sofa", on = "beckon", seat = new[] { .5f, .45f, .3f }, priority = 10, cooldown = 0,
                cast = new[] { new DirectorRole { actor = "whale", steps = new DirectorStep[]
                    { new() { go = "here", x = .45f, z = .9f, yaw = 180 }, new() { hold = 2 } } } }
            };
            script.acts = script.acts.Append(visit).ToArray();
            var (d, s) = Open(script);
            Assert.True(d.Request("prank"));
            d.Beckon(visit);
            Run(d, s, 1);
            Assert.Equal("prank", d.Actors[0].Act);
            Run(d, s, 40, until: () => d.Actors[0].Act == visit.id);
            d.Beckon(visit);
            d.Interrupt(0);
            Run(d, s, .1f, () => Eyes(0, 0));
            Assert.Equal(visit.id, d.Actors[0].Act);
            Run(d, s, 10);
            Assert.True(Quiet(d));
            Assert.Equal(.45f, d.Actors[0].X, 3);
        }

        [Fact]
        public void BeckonRequiresAnExactFreeLanding()
        {
            var script = Script();
            var act = new DirectorAct { id = "sofa", on = "beckon",
                cast = new[] { new DirectorRole { actor = "cam", steps = new DirectorStep[]
                    { new() { go = "here", x = -.8f, z = 1.6f } } } } };
            script.acts = new[] { act };
            Assert.Throws<FormatException>(() => Open(script));
            act.seat = new[] { -.5f, .45f, .3f };
            var (d, s) = Open(script);
            d.Beckon(act);
            Run(d, s, 43);
            d.Actors[0].X = 0;
            Run(d, s, 1);
            Assert.True(Quiet(d));
            d.Beckon(act);
            Run(d, s, .1f);
            Assert.Equal("sofa", d.Actors[1].Act);
        }

        [Fact]
        public void AClipThatForgetsAPropIsRejected()
        {
            var script = Script();
            script.clips.First(c => c.id == "c.put").cues = Array.Empty<DirectorCue>();
            Assert.Throws<FormatException>(() => Open(script));
        }
    }
}
