using System.Collections.Generic;
using UnityEngine;

namespace ABPlayer
{
    // The mesh importer, seat scheduler, renderer and preview all use the same
    // row in venue-local metres. Each pair shares one unobstructed speaking area.
    public sealed class AudienceHall
    {
        public const string Id = "danmaku-audience";
        public const float Scale = 2.5f;
        public static readonly Vector3 Centre = new(0, 3.6f, 10);
        public const int Pairs = 5;
        public const float Pitch = .72f, RowZ = 4.5f, BubbleZ = RowZ - .14f;
        public Vector3 BubbleOrigin = Vector3.forward * BubbleZ;
        public static float SeatX(int seat) => (seat - Pairs + .5f) * Pitch;
        public static int Capacity(int lanes) => lanes <= 3 ? 2 : lanes >= 8 ? 5 : 3;

        // Start close to the centre, alternate across the aisle and change
        // speakers within each pair. Never displace an unfinished sentence.
        static readonly int[] Order = { 2, 1, 3, 0, 4 };
        public static int Pick(IReadOnlyList<ActiveDanmaku> items, int turn, int lanes)
        {
            if (items.Count >= Capacity(lanes)) return -1;
            int busy = 0;
            for (int i = 0; i < items.Count; i++) busy |= 1 << (items[i].Seat / 2);
            for (int i = 0; i < Pairs; i++)
            {
                int pair = Order[(turn + i) % Pairs];
                if ((busy & (1 << pair)) == 0)
                    return pair * 2 + ((pair + turn / Pairs) & 1);
            }
            return -1;
        }

        public static Color32 Accent(DanmakuReaction reaction) => reaction switch
        {
            DanmakuReaction.Laugh => new Color32(233, 192, 128, 255),
            DanmakuReaction.Cheer => new Color32(235, 159, 132, 255),
            DanmakuReaction.Surprise => new Color32(157, 196, 211, 255),
            DanmakuReaction.Moved => new Color32(224, 167, 164, 255),
            DanmakuReaction.Tension => new Color32(181, 170, 204, 255),
            _ => new Color32(196, 199, 186, 255)
        };

        static readonly int Gestures = Shader.PropertyToID("_Gestures");
        static readonly int Colours = Shader.PropertyToID("_Colours");
        readonly Vector4[] gestures = new Vector4[Pairs * 2];
        readonly Vector4[] colours = new Vector4[Pairs * 2];

        // A single mesh for the crowd. The shader only needs the small table of
        // displacements and rim colours, sampled on the existing playback clock.
        public void React(IReadOnlyList<ActiveDanmaku> items, bool colour)
        {
            for (int i = 0; i < items.Count; i++)
            {
                var cue = items[i];
                float t = cue.AgeSec;
                float pulse = Mathf.SmoothStep(0, 1, t / .18f) * Mathf.SmoothStep(1, 0, (t - .26f) / .82f);
                float sign = (cue.Seat & 1) == 0 ? 1 : -1;
                var delta = cue.Reaction switch
                {
                    DanmakuReaction.Laugh => new Vector3(.015f * Mathf.Sin(14*t), .027f * Mathf.Sin(24*t), .034f),
                    DanmakuReaction.Cheer => new Vector3(.028f * sign, .065f, .036f),
                    DanmakuReaction.Surprise => new Vector3(0, .045f, -.062f),
                    DanmakuReaction.Moved => new Vector3(.044f * sign, -.018f, .024f),
                    DanmakuReaction.Tension => new Vector3(-.014f * sign, -.042f, .074f),
                    _ => new Vector3(.019f * sign, .016f, 0)
                };
                delta *= pulse * Mathf.Clamp01(cue.RemainingSec * 3);
                gestures[cue.Seat] = new Vector4(delta.x, delta.y, delta.z, cue.Alpha * (.45f + .55f * pulse));
                colours[cue.Seat] = ((Color)(colour ? Accent(cue.Reaction) : new Color32(212,220,230,255))).linear;
            }
        }

        public void Apply(MaterialPropertyBlock block)
        {
            block.SetVectorArray(Gestures, gestures);
            block.SetVectorArray(Colours, colours);
            // The controller submits visible speakers after the venue update.
            // Empty frames, disabled chat and hidden video clear their highlights.
            System.Array.Clear(gestures, 0, gestures.Length);
        }
    }
}
