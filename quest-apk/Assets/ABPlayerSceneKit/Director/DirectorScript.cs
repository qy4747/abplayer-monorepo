using System;

namespace ABPlayer.SceneKit
{
    // Plain data read from the "director" section of a scene's tuning.json.
    // Positions are metres in the scene root, yaw is degrees clockwise from +Z.
    [Serializable]
    public sealed class DirectorFile
    {
        public DirectorScript director;
    }

    [Serializable]
    public sealed class DirectorScript
    {
        public const int Supported = 1;
        public int version;
        public float gap = 4f;
        public float quietGap = 9f;
        public float companyGap;
        public DirectorArea area = new();
        public DirectorSpot[] spots = Array.Empty<DirectorSpot>();
        public DirectorActor[] actors = Array.Empty<DirectorActor>();
        public DirectorProp[] props = Array.Empty<DirectorProp>();
        public DirectorPosture[] postures = Array.Empty<DirectorPosture>();
        public DirectorClip[] clips = Array.Empty<DirectorClip>();
        public DirectorGait[] gaits = Array.Empty<DirectorGait>();
        public DirectorLink[] links = Array.Empty<DirectorLink>();
        public DirectorAct[] acts = Array.Empty<DirectorAct>();
    }

    [Serializable]
    public sealed class DirectorArea
    {
        // Height of the surface the cast stands on, such as a rug.
        public float y;
        public float minX = -1.2f, maxX = 1.2f, minZ = .6f, maxZ = 2.9f;
        public DirectorDisc[] blocked = Array.Empty<DirectorDisc>();
    }

    [Serializable]
    public sealed class DirectorDisc
    {
        public float x, z, radius;
    }

    [Serializable]
    public sealed class DirectorSpot
    {
        public string id;
        public float x, z, yaw;
    }

    [Serializable]
    public sealed class DirectorActor
    {
        public string id, path, posture;
        public float x, z, yaw;
        public float radius = .12f;
        public float turnSpeed = 260f;
        // Optional bones and face atlas used by the host for gaze and expressions.
        public string head, neck, face;
    }

    [Serializable]
    public sealed class DirectorProp
    {
        public string id, path;
        public float x, z, yaw;
        public float radius = .1f;
        // Identical orientations per turn. 0 means any yaw looks the same.
        public int symmetry = 1;
        public string holder, slot, state = "up";
    }

    [Serializable]
    public sealed class DirectorPosture
    {
        public string id, actor, clip;
        public string[] holds = Array.Empty<string>();
    }

    [Serializable]
    public sealed class DirectorClip
    {
        public string id, actor, animation;
        public float seconds;
        public bool loop;
        public float fade = .18f;
        // Performances start in one posture and finish in another.
        public string from, to;
        // Weight of the look toward the viewer while this clip plays.
        public float look;
        public DirectorCue[] cues = Array.Empty<DirectorCue>();
        public DirectorCut[] cuts = Array.Empty<DirectorCut>();
        public DirectorExpression[] faces = Array.Empty<DirectorExpression>();
        // Where the performance carries the actor, straight lines between keys,
        // measured from where it started. The animation itself stays on its root.
        public DirectorKey[] path = Array.Empty<DirectorKey>();
    }

    [Serializable]
    public sealed class DirectorKey
    {
        public float at, x, z, yaw;
    }

    [Serializable]
    public sealed class DirectorCue
    {
        public float at;
        public string prop, slot, state;
        public bool release;
    }

    [Serializable]
    public sealed class DirectorCut
    {
        public float at;
        public string to;
    }

    [Serializable]
    public sealed class DirectorExpression
    {
        public float at;
        public int cell;
    }

    [Serializable]
    public sealed class DirectorGait
    {
        public string posture, style, clip;
        public float speed;
    }

    [Serializable]
    public sealed class DirectorLink
    {
        public string from, to, clip;
    }

    [Serializable]
    public sealed class DirectorAct
    {
        public string id, on, origin;
        public float weight = 1f, cooldown = 30f, timeout = 60f;
        public int priority;
        public bool facesViewer, visit;
        // A beckon targets a cushion centre in room space (x, y, z).
        public float[] seat = Array.Empty<float>();
        public float[] turns = Array.Empty<float>();
        public string[] props = Array.Empty<string>();
        public DirectorCondition[] when = Array.Empty<DirectorCondition>();
        public DirectorRole[] cast = Array.Empty<DirectorRole>();
    }

    [Serializable]
    public sealed class DirectorCondition
    {
        public string prop, state, holder;
        public bool free;
        public string near, to;
        public float within;
    }

    [Serializable]
    public sealed class DirectorRole
    {
        public string actor;
        public string[] postures = Array.Empty<string>();
        public DirectorStep[] steps = Array.Empty<DirectorStep>();
    }

    [Serializable]
    public sealed class DirectorStep
    {
        // go: "here" uses x/z/yaw in the act frame, "roam" picks a free place,
        // anything else names a spot.
        public string go, style, freeze;
        public float x, z, yaw;
        // Turn to the final heading first and step there without turning around.
        public bool back;
        public string play, pose, sync, mark, wait;
        public float hold;
    }
}
