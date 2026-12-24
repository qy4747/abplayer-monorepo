using TMPro;
using UnityEngine;

namespace ABPlayer
{
    public sealed partial class LoungeMusicStage
    {
        bool Projected => lyricMode == MusicStageLyricMode.Projection;
        GlyphCloud projectedLine, projectedTranslation;
        static readonly Vector3 FlightOrigin = new(0, -.147f, 1.84f);

        // Positions are in the recentered venue, never relative to the instantaneous gaze.
        // Air, oblique water and vertical compositions share the same glyph outlines.
        readonly struct Projection
        {
            public readonly bool enabled, reflection;
            readonly bool vertical, translation, wide;
            readonly int count, scene;
            readonly float stretch, spacing, clearance;

            public Projection(int number, MusicStageTheme theme, string text, bool venue, bool hasTranslation, bool translated = false)
            {
                enabled = true;
                translation = translated;
                count = text?.Length ?? 0;
                int offset = venue ? 4 : theme == MusicStageTheme.Ink ? 1 : theme == MusicStageTheme.Rain ? 2 : 0;
                scene = (Mathf.Max(0, number) + offset) % 6;
                wide = count > 16 || hasTranslation;
                clearance = !venue && theme == MusicStageTheme.Ferrofluid ? .19f : 0;
                bool cjk = count >= 3 && count <= 11 && !hasTranslation;
                for (int i=0; i<count && cjk; i++)
                    cjk = text[i] >= '\u3000' && text[i] < '\ud800';
                vertical = (scene == 1 || scene == 5) && cjk;
                if (!wide && !vertical && (scene == 1 || scene == 5)) scene = scene == 1 ? 4 : 0;
                if (!wide && scene == 3 && (venue || theme != MusicStageTheme.Ink && theme != MusicStageTheme.Ferrofluid))
                    scene = 2;
                reflection = !venue && (wide || scene != 3) && !translated &&
                    (theme == MusicStageTheme.Ink || theme == MusicStageTheme.Ferrofluid);
                stretch = translated ? 1.83f : count > 16 ? 1.42f : hasTranslation ? 1.87f : count > 11 ? 2.12f : 2.68f;
                spacing = count > 16 ? 0 : translated ? .009f : wide || count > 11 ? .014f : .047f;
            }

            // Animate by distance so a short translation shares the motion of the line above.
            // Character indices would squeeze short words into each other on the crest of a wave.
            public float Drift(Vector3 center)
                => .5f + (vertical ? (.29f - center.y - FlightOrigin.y)*.46f : center.x*.32f);

            public void Quad(TMP_CharacterInfo ch, int i, Vector3 lo, Vector3 hi,
                out Vector3 start, out Vector3 right, out Vector3 up)
            {
                Vector3 mid = (lo + hi) * .5f;
                float x = mid.x*stretch + (i+.5f-count*.5f)*spacing;
                float t = (i+.5f)/Mathf.Max(1,count);
                Vector3 c;
                float scale = stretch;
                Quaternion rotation;
                if (vertical)
                {
                    float side = scene == 1 ? 1 : -1;
                    scale = count > 8 ? 2.05f : 2.55f;
                    c = new Vector3(side*(1.32f+.12f*Mathf.Sin(t*4.2f)), .29f + (.5f-t)*1.69f,
                        3.32f+.51f*t);
                    rotation = Quaternion.Euler(0,side*17,side*(t-.5f)*7);
                    // Preserve the baseline of punctuation in the column.
                    c.y += (mid.y - (ch.ascender + ch.descender) * .0005f)*scale;
                }
                else if (wide)
                {
                    // Both languages follow the same sweep, irrespective of their character counts.
                    // Reserve the steeper perspectives and the water plane for short solo lines.
                    float side = scene == 0 || scene == 5 ? -1 : scene == 1 || scene == 4 ? 1 : 0;
                    float slope = scene == 0 || scene == 4 ? .13f : scene == 1 || scene == 5 ? -.1f : 0;
                    float curve = scene == 2 ? .11f : scene == 3 ? -.065f : .035f;
                    float y = (scene == 3 ? -.09f : -.22f) - clearance + slope*x + curve*x*x;
                    c = new Vector3(side*.61f+x, y+mid.y*scale-(translation ? .25f : 0),
                        3.61f-.28f*side*x-.13f*x*x);
                    rotation = Quaternion.Euler(0, 15*side+11*x, Mathf.Rad2Deg*Mathf.Atan(slope+2*curve*x));
                }
                else if (scene == 3)
                {
                    // Light laid across the stage water. Compensate for the shallow viewing angle.
                    c = new Vector3(-.48f + x, -1.145f, 4.13f+.58f*x+.24f*x*x);
                    rotation = Quaternion.Euler(73,-18,0);
                }
                else
                {
                    float depth, y, tilt, offset;
                    if (scene == 0)
                    {
                        depth = 3.38f+.43f*x;
                        y = -.24f+.14f*x+.088f*x*x;
                        tilt = 8+7*x;
                        offset = -.9f;
                    }
                    else if (scene == 4)
                    {
                        depth = 3.21f-.42f*x;
                        y = -.04f+.19f*x-.079f*x*x;
                        tilt = 10-7*x;
                        offset = .91f;
                    }
                    else
                    {
                        depth = 3.52f-.31f*x*x;
                        y = -.27f+.135f*x*x;
                        tilt = 12*x;
                        offset = 0;
                    }
                    c = new Vector3(offset + x, y + mid.y*scale - (translation ? .25f : 0), depth);
                    rotation = Quaternion.Euler(0,scene == 0 ? -21 : scene == 4 ? 21 : 19*x,tilt);
                }
                if (!translation && count < 12 && (i==0 || i==count-1)) scale *= 1.12f;
                right = rotation * Vector3.right * ((hi.x - lo.x)*scale);
                up = rotation * Vector3.up * ((hi.y - lo.y)*scale*(!wide && scene==3 ? 1.81f : 1));
                start = c - (right+up)*.5f - FlightOrigin;
            }
        }

        Projection Layout(int index, string text, bool translation = false)
        {
            if (!Projected) return default;
            var lines = lastBoundLyrics?.Lines;
            bool bilingual = translation || (index >= 0 && lines != null && index < lines.Count &&
                !string.IsNullOrEmpty(lines[index].translation));
            return new Projection(index, theme, text, inScene || mrPassthrough, bilingual, translation);
        }

        void ShowProjection(float phase, float beat)
        {
            // A short pause before the next entrance leaves negative space in the room.
            float fade = Mathf.SmoothStep(0,1,lineAge*4.1f) * (1-Mathf.SmoothStep(0,1,(phase-.57f)/.37f));
            var state = new Vector4(stageTime, lineProgress, fade*stageFade, beat);
            var pigment = theme == MusicStageTheme.Ink ? new Color(1,.8f,.53f) :
                theme == MusicStageTheme.Rain ? new Color(1,.7f,.84f) : new Color(.53f,.88f,1);
            projectedLine.Project(FlightOrigin, state, pigment);
            state.z *= .76f;
            projectedTranslation.Project(FlightOrigin, state, Color.white);
        }
    }
}
