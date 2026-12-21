using System.Collections.Generic;
using UnityEngine;

namespace ABPlayer
{
    public sealed partial class DanmakuMeshRenderer
    {
        int audienceBubbles;
        const float BoxWidth = AudienceHall.Pitch * 2 - .086f;
        const float Badge = .174f;

        // Every message is tied to an actual head. Long sentences grow up to
        // three lines within the same pair, never horizontally into the next one.
        public void RebuildAudience(IReadOnlyList<ActiveDanmaku> items, bool colour,
            VenueTuning.AudienceTuning tuning = null)
        {
            EnsureFontsLoaded();
            if (items == null || items.Count == 0 || (!primaryMaterial && !fallbackMaterial) || !bubbleMaterial)
            {
                ClearMesh();
                return;
            }
            var t = tuning ?? VenueTuning.Identity.audience;
            float pitch = t.pitch;
            float lateral = t.lateralScale;
            float slotBoxWidth = t.boxWidth > 0.2f
                ? t.boxWidth
                : Mathf.Max(0.45f, pitch * 2f * Mathf.Min(1f, lateral) - (t.faceViewer > 0.01f ? 0.105f : 0.086f));
            float viewDist = Mathf.Max(1.2f, AudienceHall.BubbleZ + (t.originOffset?.z ?? 0f));

            SyncAtlasReferences();
            BeginBubbles(true);
            for (int i = 0; i < items.Count; i++)
            {
                var cue = items[i];
                if (cue.Alpha <= .01f || (uint)cue.Seat >= AudienceHall.Pairs * 2) continue;
                float h = Mathf.Clamp(t.fontBase + t.fontSlope * cue.FontSize, t.fontMin, t.fontMax);
                float badge = Mathf.Min(0.205f, Mathf.Max(Badge, h * 1.28f));
                float badgeScale = badge / Badge;
                float pad = (h > 0.142f ? .48f : .62f) * h;
                float maxTextW = Mathf.Max(h * 3f, slotBoxWidth - badge - 2 * pad);
                int lines = LayoutBubbleLines(cue.Text, h, maxTextW, out float inner);
                if (lines == 0) continue;
                float w = Mathf.Max(.51f * badgeScale, inner + 2 * pad + badge);
                float height = h * (1.94f + 1.22f * (lines - 1));
                float speakerX = (cue.Seat - AudienceHall.Pairs + .5f) * pitch;
                float cx = speakerX * lateral;
                float pair = pitch * 2f * (cue.Seat / 2 - 2) * lateral;
                float x = Mathf.Clamp(cx - w * .5f, pair - slotBoxWidth * .5f, pair + slotBoxWidth * .5f - w);
                float rise = Mathf.SmoothStep(0, 1, cue.AgeSec / .28f);
                float bottom = Mathf.Min(t.maxTopY - height, t.bottomY + .028f * (cue.Seat % 3)) - .068f * (1 - rise);
                float top = bottom + height;
                var tint = colour ? AudienceHall.Accent(cue.Reaction) : new Color32(212,220,230,255);
                byte alpha = (byte)Mathf.RoundToInt(255 * Mathf.Clamp01(cue.Alpha));

                int bubbleStart = bubbleVertices.Count;
                int textStart = vertices.Count;

                float tailTipX = Mathf.Clamp(speakerX, cx - 0.35f, cx + 0.35f);
                DrawSeatBubble(x, bottom, w, height, cx, tailTipX, tint, alpha, t);
                DrawExpression(x + pad + badge * .33f, bottom + height * .5f, cue.Reaction, tint, alpha, badgeScale);
                audienceBubbles++;

                // Retain the original Bilibili tint on the dark card with tunable white lift.
                Color32 text = colour ? Color32.Lerp(cue.Color, new Color32(255,255,255,255), t.textWhiteMix) :
                    new Color32(255,255,255,255);
                for (int l = 0; l < lines; l++)
                {
                    var span = lineSpansScratch[l];
                    float cursor = badge + .5f * (w - badge - span.WidthMeters);
                    float baseline = top - (1.32f + l * 1.22f) * h;
                    int n = span.Length + (span.AppendEllipsis ? 1 : 0);
                    for (int c = 0; c < n; c++)
                    {
                        char ch = c == span.Length ? '…' : cue.Text[span.Start + c];
                        if (ch != '\r')
                            EmitGlyphQuad(ch, true, x, ref cursor, baseline, h, text, alpha,
                                1, 0, false, 0, 0, 0, 0, 0, 0, 0);
                    }
                }

                if (t.faceViewer > 0.001f || Mathf.Abs(t.tiltDeg) > 0.01f)
                {
                    float bx = x + w * .5f;
                    float by = bottom + height * .5f;
                    float yawDeg = Mathf.Atan2(bx, viewDist) * Mathf.Rad2Deg * t.faceViewer;
                    var rot = Quaternion.Euler(0f, yawDeg, 0f) * Quaternion.Euler(t.tiltDeg, 0f, 0f);
                    var pivot = new Vector3(bx, by, 0f);
                    for (int v = bubbleStart; v < bubbleVertices.Count; v++)
                        bubbleVertices[v] = pivot + rot * (bubbleVertices[v] - pivot);
                    for (int v = textStart; v < vertices.Count; v++)
                    {
                        vertices[v] = pivot + rot * (vertices[v] - pivot);
                        normals[v] = rot * normals[v];
                    }
                }
            }
            if (vertices.Count == 0) { ClearMesh(); return; }
            float spanX = Mathf.Max(7.4f, pitch * AudienceHall.Pairs * 2f + 1.2f);
            float minY = Mathf.Min(0f, t.tailMinY - 0.2f);
            float maxY = Mathf.Max(1.1f, t.maxTopY + 0.35f);
            UploadBubbles(new Bounds(
                new Vector3(0f, (minY + maxY) * .5f, 0f),
                new Vector3(spanX, maxY - minY, 1.8f)));
        }

        void DotVertex(float x, float y, Color32 colour)
        {
            bubbleVertices.Add(new Vector3(x,y,.003f));
            bubbleColors.Add(colour);
            bubbleUvs.Add(Vector2.zero);
        }

        void Face(int a, int b, int c)
        {
            bubbleIndices.Add(a);
            bubbleIndices.Add(b);
            bubbleIndices.Add(c);
        }

        // Outline follows the tail. Centre fan stops at the base of the tail
        // to avoid overlapping translucent triangles at shallow viewing angles.
        void DrawSeatBubble(float x, float y, float w, float h, float tailBaseX, float tailTipX,
            Color32 tint, byte alpha, VenueTuning.AudienceTuning t)
        {
            const int arc = 6, count = arc * 4 + 3;
            float r = Mathf.Min(.119f, h * .46f);
            float baseX = Mathf.Clamp(tailBaseX, x + r + .085f, x + w - r - .085f);
            int centre = bubbleVertices.Count;
            byte fillA = (byte)Mathf.Clamp(Mathf.RoundToInt(alpha * t.fillAlpha), 0, 255);
            Color32 fill, edgeFill;
            if (t.fillBrightness <= 0.01f)
            {
                fill = new Color32(2, 2, 2, fillA);
                edgeFill = new Color32(5, 5, 5, fillA);
            }
            else
            {
                byte fb = (byte)Mathf.Clamp(Mathf.RoundToInt(t.fillBrightness * 255f), 0, 120);
                byte eb = (byte)Mathf.Min(135, fb + 3);
                fill = new Color32(fb, (byte)Mathf.Min(125, fb + 1), (byte)Mathf.Min(132, fb + 3), fillA);
                edgeFill = new Color32(eb, (byte)Mathf.Min(140, eb + 1), (byte)Mathf.Min(148, eb + 3), fillA);
            }
            DotVertex(x + w * .5f, y + h * .5f, fill);
            Color32 rim = ((Color)tint).linear;
            rim.a = (byte)Mathf.Clamp(Mathf.RoundToInt(alpha * t.rimAlpha), 0, 255);
            var fade = rim;
            fade.a = 0;
            float rw = t.rimWidth;
            float fw = rw + .007f;
            int tip = 3 * arc + 1;
            for (int i = 0; i < count; i++)
            {
                float px, py, nx, ny;
                if (i >= tip - 1 && i <= tip + 1)
                {
                    px = i == tip ? tailTipX : baseX + (i - tip) * .082f;
                    py = i == tip ? Mathf.Max(t.tailMinY, y - t.tailDrop) : y;
                    nx = 0;
                    ny = i == tip ? -2 : -1;
                }
                else
                {
                    int a = i > tip ? i - 3 : i;
                    int corner = a / arc;
                    float angle = (corner + (float)(a % arc) / (arc - 1)) * Mathf.PI * .5f;
                    nx = Mathf.Cos(angle);
                    ny = Mathf.Sin(angle);
                    px = x + (corner is 0 or 3 ? w - r : r) + nx * r;
                    py = y + (corner < 2 ? h - r : r) + ny * r;
                }
                DotVertex(px, py, edgeFill);
                DotVertex(px + nx * rw, py + ny * rw, rim);
                DotVertex(px + nx * fw, py + ny * fw, fade);
                int j = centre + 1 + i * 3, k = centre + 1 + (i + 1) % count * 3;
                if (i == tip - 1) { Face(centre, k + 3, j); Face(j, k + 3, k); }
                else if (i != tip) Face(centre, k, j);
                for (int s = 0; s < 2; s++)
                {
                    Face(j+s, k+s, k+s+1);
                    Face(j+s, k+s+1, j+s+1);
                }
            }
        }

        // Small line icons remain distinct when the user disables colours.
        void DrawExpression(float x, float y, DanmakuReaction mood, Color32 tint, byte a, float scale = 1f)
        {
            Color32 ink = ((Color)tint).linear;
            ink.a = a;
            void Stroke(float x0, float y0, float x1, float y1, float width = .016f)
            {
                x0 *= scale; y0 *= scale; x1 *= scale; y1 *= scale; width *= scale;
                Vector2 v = new Vector2(y0-y1,x1-x0).normalized * (.5f * width);
                int j = bubbleVertices.Count;
                DotVertex(x+x0-v.x,y+y0-v.y,ink);
                DotVertex(x+x0+v.x,y+y0+v.y,ink);
                DotVertex(x+x1+v.x,y+y1+v.y,ink);
                DotVertex(x+x1-v.x,y+y1-v.y,ink);
                Face(j,j+1,j+2);
                Face(j,j+2,j+3);
            }
            switch (mood)
            {
                case DanmakuReaction.Cheer:
                    for (int i=0;i<5;i++)
                    {
                        float b = i * 1.256637f, c = b + 2.513274f;
                        Stroke(Mathf.Sin(b)*.065f,Mathf.Cos(b)*.065f,Mathf.Sin(c)*.065f,Mathf.Cos(c)*.065f);
                    }
                    break;
                case DanmakuReaction.Laugh:
                    for (int s=-1;s<=1;s+=2)
                    {
                        Stroke(s*.057f,.009f,s*.034f,.032f);
                        Stroke(s*.034f,.032f,s*.011f,.009f);
                        Stroke(s*.037f,-.014f,0,-.039f);
                    }
                    break;
                case DanmakuReaction.Moved:
                    for (int s=-1;s<=1;s+=2)
                    {
                        Stroke(0,.019f,s*.032f,.042f,.023f);
                        Stroke(s*.032f,.042f,s*.055f,.012f,.023f);
                        Stroke(s*.055f,.012f,0,-.049f,.023f);
                    }
                    break;
                case DanmakuReaction.Surprise:
                    Stroke(0,.058f,0,-.016f,.025f);
                    Stroke(0,-.036f,0,-.06f,.025f);
                    break;
                case DanmakuReaction.Tension:
                    for (int s=-1;s<=1;s+=2)
                    {
                        Stroke(s*.057f,.036f,s*.018f,.011f);
                        Stroke(s*.018f,.011f,s*.055f,-.009f);
                        Stroke(s*.028f,-.043f,0,-.029f);
                    }
                    break;
                default:
                    for (int j=-1;j<=1;j++) Stroke(j*.042f,.012f,j*.042f,-.012f,.023f);
                    break;
            }
        }
    }
}
