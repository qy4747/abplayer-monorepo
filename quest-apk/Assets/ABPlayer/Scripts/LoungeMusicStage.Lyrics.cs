using System;
using TMPro;
using UnityEngine;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    public sealed partial class LoungeMusicStage
    {
        // Only type goes through the compositor. Ribbons, droplets and the venue stay in stereo.
        RectTransform lyricsAnchor;
        TMP_Text stageSongMeta, activeTransText;
        CanvasGroup mainOpacity, metaOpacity;
        readonly TMP_Text[] lyricSlots = new TMP_Text[3];
        LoungeLyrics lastBoundLyrics;
        int currentLyricIndex = -2;
        float lineAge, lastInkProgress = -1f, nextInkUpdate;
        float lineProgress;
        Material lyricVeil;
        Transform veilTr, glyphRoot;
        SharedOVROverlayCanvas lyricLayer;
        string headerText = "";

        static void ConfigureMusicLayer(RectTransform canvas, int layer, int edge, int depth)
        {
            var overlay = canvas.gameObject.AddComponent<PlayerOverlayCanvas>();
            overlay._overlayEnabled = true;
            overlay.maxTextureSize = edge;
            overlay.renderInterval = 1;
            overlay.releaseOnDisable = true;
            overlay.layer = 5;
            overlay.captureLayerOverride = layer;
            overlay.SetComposition(layer == OverlayCaptureLayers.MusicControls
                ? OVROverlay.OverlayType.Underlay : OVROverlay.OverlayType.Overlay, depth);
        }

        void BuildLyricsWall()
        {
            lyricsAnchor = Rect(stageRoot, "SpatialLyrics");
            lyricsAnchor.sizeDelta = new Vector2(1620, 580);
            lyricsAnchor.localScale = Vector3.one * .001f;
            var canvas = lyricsAnchor.gameObject.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 12;
            ConfigureMusicLayer(lyricsAnchor, OverlayCaptureLayers.MusicLyrics, 2304, -3);

            TMP_Text Label(string name, float size, float height, Color tint)
            {
                var t = PanelText(lyricsAnchor, name, "", size, tint, true);
                t.rectTransform.sizeDelta = new Vector2(1550, height);
                t.enableAutoSizing = true;
                t.fontSizeMin = size * .72f;
                t.fontSizeMax = size;
                t.richText = false;
                return t;
            }
            stageSongMeta = Label("Artist", 36, 54, new Color(.83f, .89f, .97f, .86f));
            metaOpacity = stageSongMeta.gameObject.AddComponent<CanvasGroup>();
            activeTransText = Label("Translation", 39, 58, new Color(.9f, .94f, 1f, .92f));
            for (int i = 0; i < 3; i++)
            {
                var t = lyricSlots[i] = Label("Lyric" + i, 74, i == 1 ? 164 : 108, Color.white);
                if (i != 1) continue;
                mainOpacity = t.gameObject.AddComponent<CanvasGroup>();
                t.fontStyle = FontStyles.Bold;
                t.textWrappingMode = TextWrappingModes.Normal;
                t.OnPreRenderText += ColorLine;
            }

            var veil = GameObject.CreatePrimitive(PrimitiveType.Quad);
            veil.name = "LyricPenumbra";
            Destroy(veil.GetComponent<Collider>());
            veilTr = veil.transform;
            veilTr.SetParent(stageRoot, false);
            veilTr.localScale = new Vector3(2.55f, 1.06f, 1);
            lyricVeil = new Material(LoadStageShader("ABPlayerLyricVeil", "Hidden/ABPlayer/LyricVeil"));
            veil.GetComponent<MeshRenderer>().sharedMaterial = lyricVeil;
            BuildLyricSparks();
            glyphRoot = new GameObject("Glyphs").transform;
            glyphRoot.SetParent(stageRoot, false);
            var flight = LoadStageShader("ABPlayerGlyphFlight", "Hidden/ABPlayer/GlyphFlight");
            arriving = new GlyphCloud(glyphRoot, flight, "Gather into type");
            departing = new GlyphCloud(glyphRoot, flight, "Dissolve into smoke");
            var projection = LoadStageShader("ABPlayerProjection", "Hidden/ABPlayer/Projection");
            projectedLine = new GlyphCloud(glyphRoot, projection, "Lyric projection");
            projectedTranslation = new GlyphCloud(glyphRoot, projection, "Projected translation");
        }

        void ReleaseLyrics()
        {
            if (lyricSlots[1]) lyricSlots[1].OnPreRenderText -= ColorLine;
            DestroySafe(lyricVeil);
            DestroySafe(sparkMesh);
            DestroySafe(sparkMaterial);
            arriving?.Release();
            departing?.Release();
            projectedLine?.Release();
            projectedTranslation?.Release();
        }

        void ResetLyricsView()
        {
            currentLyricIndex = -2;
            lastBoundLyrics = null;
            lyricImpulse = lineProgress = 0;
            nextInkUpdate = 0;
            RefreshStageSongHeader();
            UpdateLyricsWall(0, 0);
        }

        void RefreshStageSongHeader()
        {
            var song = audioCtrl ? audioCtrl.Song : null;
            if (song == null) { headerText = ""; return; }
            headerText = (song.Title ?? "") + (string.IsNullOrWhiteSpace(song.Artist) ? "" : "   /   " + song.Artist)
                + (song.Entitlement == "preview" ? "   ·   试听" : "");
        }

        void BindLines(LoungeLyrics lyrics, int index)
        {
            bool timed = lyrics != null && lyrics.Lines.Count > 0;
            bool advanced = timed && index >= 0 && ReferenceEquals(lyrics, lastBoundLyrics)
                && index == currentLyricIndex + 1;
            if (advanced) lyricImpulse = 1;
            lineAge = advanced ? 0 : 2;
            departing.Capture(advanced && currentLyricIndex >= 0 && !WorldLyrics ? lyricSlots[1] : null,
                Layout(currentLyricIndex, lyricSlots[1].text));
            lastBoundLyrics = lyrics;
            var main = lyricSlots[1];
            main.gameObject.SetActive(true);
            main.text = timed && index+1 < lyrics.Lines.Count ? lyrics.Lines[index+1].text : "";
            arriving.Capture(WorldLyrics ? null : main, Layout(index+1, main.text));
            litGlyph = Vector2.zero;
            currentLyricIndex = index;
            lastInkProgress = -1;
            nextInkUpdate = 0;
            for (int i = 0; i < 3; i++)
            {
                int n = index + i - 1;
                var t = lyricSlots[i];
                t.text = timed && n >= 0 && n < lyrics.Lines.Count ? lyrics.Lines[n].text : "";
                LoungeStageRules.ComputeLyricSlotLayout(i - 1, lyricMode, 0, out _, out _, out float scale, out float opacity);
                t.rectTransform.localScale = Vector3.one * scale;
                t.rectTransform.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, 1550 / scale);
                t.alpha = opacity;
                t.gameObject.SetActive(opacity > 0 && !string.IsNullOrEmpty(t.text));
            }
            if (index < 0)
            {
                // During the intro or an instrumental the title replaces the lyric.
                lyricSlots[1].text = audioCtrl?.Song?.Title ?? "";
                lyricSlots[1].gameObject.SetActive(true);
            }
            activeTransText.text = index >= 0 ? lyrics.Lines[index].translation ?? "" : "";
            activeTransText.gameObject.SetActive(!string.IsNullOrEmpty(activeTransText.text));
            stageSongMeta.text = index < 0 ? audioCtrl?.Song?.Artist ?? "" : headerText;
            stageSongMeta.gameObject.SetActive(index < 0 || lyricMode == MusicStageLyricMode.Stage);
            var canvas = lyricsAnchor.GetComponent<Canvas>();
            canvas.enabled = !Projected;
            lyricsAnchor.GetComponent<PlayerOverlayCanvas>()._overlayEnabled = !Projected;
            veilTr.gameObject.SetActive(!Projected);
            sparkField.gameObject.SetActive(!Projected);
            projectedLine.Capture(Projected && !WorldLyrics ? main : null, Layout(index,main.text), true);
            projectedTranslation.Capture(Projected && !WorldLyrics ? activeTransText : null, Layout(index,activeTransText.text,true), true);
        }

        // LRC gives us line times. Use them to move a light across the actual visible glyphs,
        // including wrapped lines and fallback font submeshes, without scaling the text on beats.
        void ColorLine(TMP_TextInfo info)
        {
            if (currentLyricIndex < 0 || info == null || info.characterCount == 0) return;
            var ink = Color.Lerp(new Color(.69f, .8f, .94f), curColorA, .17f);
            var edge = Color.Lerp(Color.white, curColorC, .46f);
            float sweep = lineProgress * (info.characterCount + 2f) - 1f;
            float nearest = float.MaxValue;
            for (int i = 0; i < info.characterCount; i++)
            {
                var ch = info.characterInfo[i];
                if (!ch.isVisible) continue;
                var colors = info.meshInfo[ch.materialReferenceIndex].colors32;
                float delta = sweep - i;
                if (Mathf.Abs(delta) < nearest)
                {
                    nearest = Mathf.Abs(delta);
                    litGlyph = Vector2.Lerp(ch.bottomLeft, ch.topRight, Mathf.Clamp01(delta)) * .001f;
                }
                Color32 left = Color.Lerp(Color.Lerp(ink, Color.white, delta + .8f), edge, 1f - Mathf.Abs(delta));
                Color32 right = Color.Lerp(Color.Lerp(ink, Color.white, delta), edge, 1f - Mathf.Abs(delta - .8f));
                int k = ch.vertexIndex;
                colors[k] = colors[k + 1] = left;
                colors[k + 2] = colors[k + 3] = right;
            }
        }

        void FitLyricsToVenue()
        {
            // Audio-only playback leaves the screen renderer disabled, but the room still has a wall.
            var venue = inScene ? FixedVenueAdapter.Current : null;
            var panel = venue && venue.isActiveAndEnabled && venue.panel ? venue.panel.transform : null;
            Vector3 offset = Vector3.zero, glyphOffset = Vector3.zero, glyphScale = Vector3.one;
            Quaternion rotation = Quaternion.identity;
            float scale = 1;
            if (panel)
            {
                rotation = Quaternion.Inverse(transform.rotation) * panel.rotation;
                var center = Quaternion.Inverse(panel.rotation) * (panel.position - transform.position);
                float distance = Mathf.Max(.35f, center.z);
                var fit = LoungeStageRules.FitVenueLyrics(distance, Mathf.Abs(panel.lossyScale.x),
                    FixedVenueAdapter.CurrentVenueCurveRadius);
                scale = fit.uiScale;
                // Lift the controls and their restore button together, including the ray colliders.
                float lift = Mathf.Clamp(center.y * .5f, .12f * scale, .24f * scale);
                float x = center.x * (ControlBarBaseLocalPos.z * scale / distance);
                offset = rotation * new Vector3(x, lift, 0);
                if (Projected)
                {
                    glyphScale = new Vector3(fit.size, fit.size, fit.travel) / scale;
                    glyphOffset = new Vector3(center.x * fit.depth / distance - x, 0, fit.depth - 3.5f * fit.travel) / scale;
                }
            }
            if (stageRoot.localPosition != offset || stageRoot.localRotation != rotation)
                stageRoot.SetLocalPositionAndRotation(offset, rotation);
            if (stageRoot.localScale != Vector3.one * scale) stageRoot.localScale = Vector3.one * scale;
            if (glyphRoot.localPosition != glyphOffset) glyphRoot.localPosition = glyphOffset;
            if (glyphRoot.localScale != glyphScale) glyphRoot.localScale = glyphScale;
        }

        void UpdateLyricsWall(float dt, float beat)
        {
            FitLyricsToVenue();
            long pos = audioCtrl ? audioCtrl.LyricPositionMs : 0;
            var lyrics = audioCtrl ? audioCtrl.Lyrics : null;
            int idx = lyrics?.IndexAt(pos) ?? -1;
            lineProgress = idx >= 0 ? LoungeStageRules.ComputeLyricLineProgress(lyrics.Lines, idx, pos, audioCtrl.DurationMs) : 0;
            if (!ReferenceEquals(lyrics, lastBoundLyrics) || idx != currentLyricIndex) BindLines(lyrics, idx);

            lineAge += dt;
            if (WorldLyrics) return;
            float advance = 1f - LoungeRules.CubicEaseOut(Mathf.Clamp01(lineAge / .36f));
            float y = inScene ? 0 : -.147f;
            if (idx < 0 && !inScene) y -= .025f;
            lyricsAnchor.localPosition = new Vector3(0, y, 1.84f);
            bool compact = inScene || (!Liquid && theme != MusicStageTheme.Rain);
            float flight = -1;
            if (lyrics != null && idx+1 < lyrics.Lines.Count)
            {
                long start = idx >= 0 ? lyrics.Lines[idx].ms : 0;
                long end = lyrics.Lines[idx+1].ms;
                flight = 1 - (end - pos) / Mathf.Clamp((end - start) * .32f, 160, 810);
            }
            Vector3 origin = Projected ? FlightOrigin : lyricsAnchor.localPosition;
            arriving.Show(origin, flight, false, compact, beat, curColorA);
            departing.Show(origin, lineAge / 1.23f, true, compact, beat, curColorC);
            if (Projected)
            {
                ShowProjection(flight,beat);
                return;
            }
            // Leave the reading plane free for the incoming strokes just before the cue.
            mainOpacity.alpha = 1 - Mathf.SmoothStep(0, 1, (flight - .78f) / .16f);
            metaOpacity.alpha = 1 - Mathf.SmoothStep(0, 1, (flight - .34f) / .23f);
            veilTr.localPosition = new Vector3(0, y - .018f, 1.94f);
            float transY = -112;
            bool translated = activeTransText.gameObject.activeSelf;
            for (int i = 0; i < 3; i++)
            {
                var t = lyricSlots[i];
                if (!t.gameObject.activeSelf) continue;
                LoungeStageRules.ComputeLyricSlotLayout(i - 1, lyricMode, beat, out float row, out _, out _, out _);
                if (i == 2 && !translated) row += .043f;
                t.rectTransform.anchoredPosition = new Vector2(0, row * 1000f - advance * (i == 1 ? 0 : 36));
            }
            stageSongMeta.rectTransform.anchoredPosition = new Vector2(0, 125);
            activeTransText.rectTransform.anchoredPosition = new Vector2(0, transY - advance * 46);
            var main = lyricSlots[1];
            if (idx >= 0 && stageTime >= nextInkUpdate && Mathf.Abs(lastInkProgress - lineProgress) > .0001f)
            {
                if (!main.havePropertiesChanged && main.textInfo.characterCount > 0)
                {
                    ColorLine(main.textInfo);
                    main.UpdateVertexData(TMP_VertexDataUpdateFlags.Colors32);
                    if (!lyricLayer) lyricLayer = lyricsAnchor.GetComponent<SharedOVROverlayCanvas>();
                    if (lyricLayer) lyricLayer.RequestImmediateRedraw();
                }
                lastInkProgress = lineProgress;
                nextInkUpdate = stageTime + 1f / 36f;
            }
            lyricVeil.SetColor(PropColorA, curColorA);
            lyricVeil.SetColor(PropColorB, curColorC);
            lyricVeil.SetVector(PropParams, new Vector4(stageTime, beat, lyricImpulse,
                inScene || mrPassthrough ? .76f : Liquid ? .35f : .76f));
            sparkMaterial.SetVector(PropGlyph, new Vector4(litGlyph.x, litGlyph.y, idx >= 0 ? 1 : 0, 0));
            UpdateLyricSparks(y, beat);
        }
    }
}
