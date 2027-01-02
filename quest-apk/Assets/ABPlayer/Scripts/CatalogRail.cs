using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    internal sealed class CatalogRail
    {
        readonly struct RailEntry
        {
            public readonly string Route, Name;
            public readonly int AtlasSlot;
            public RailEntry(string route, string name, int atlasSlot) { Route = route; Name = name; AtlasSlot = atlasSlot; }
        }

        // Atlas "CatalogNavigation" has 5 horizontal slots; indices 0, 2, 3, 4 map to B站, 本地, 任务, 设置.
        // Slot 1 is intentionally unused (legacy removed source) to keep UV indices stable.
        static readonly RailEntry[] DefaultEntries =
        {
            new("bilibili", "B站", 0),
            new(AvmFolderBrowser.Tab, "PC 文件夹", -1),
            new("local", "AVM 片匣", 2),
            new(RemoteMediaRules.CloudDriveSourceId, RemoteMediaRules.CloudDriveDisplayName, -1),
            new(RemoteMediaRules.EmbySourceId, RemoteMediaRules.EmbyDisplayName, -1),
            new(ExternalSourceRules.SourceId, ExternalSourceRules.DefaultDisplayName, -1),
            new("lounge", "漫听空间", -1),
            new("browser", "网页浏览器", -1),
            new("tasks", "任务", 3),
            new("settings", "设置", 4),
        };

        readonly CatalogHomeView home;
        readonly Canvas canvas;
        readonly List<RailEntry> entries = new();
        RectTransform[] itemRects;
        ButtonHoverAlphaEffect[] effects;
        Image[] stripes;
        float[] currentCenters;
        bool[] entryVisible;
        TMP_Text tip, count;
        RectTransform rail, tipRoot, badge, divider;
        Vector2 initialCanvasSize;
        bool hasInitialCanvasSize;
        int hovered = -1, tooltipShownFor = -1, tasksSlot = -1;
        float entered;

        public CatalogRail(CatalogHomeView home, Canvas canvas) { this.home = home; this.canvas = canvas; }

        public void Build()
        {
            var style = home.Style;
            entries.Clear();
            var seenRoutes = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < DefaultEntries.Length; i++)
                if (seenRoutes.Add(DefaultEntries[i].Route))
                    entries.Add(DefaultEntries[i]);
            itemRects = new RectTransform[entries.Count];
            effects = new ButtonHoverAlphaEffect[entries.Count];
            stripes = new Image[entries.Count];
            currentCenters = new float[entries.Count];
            entryVisible = new bool[entries.Count];
            tasksSlot = entries.FindIndex(e => e.Route == "tasks");

            rail = (RectTransform)UnityEngine.Object.Instantiate(style.railTemplate, canvas.transform, false).transform;
            rail.sizeDelta = new Vector2(style.railWidth, style.railHeight);
            // Keep the original canvas, collider, backing, round button and icon dimensions.
            // Custom heights beyond the authored canvas need a matching hit surface.
            var canvasRect = (RectTransform)canvas.transform;
            if (!hasInitialCanvasSize)
            {
                initialCanvasSize = canvasRect.sizeDelta;
                hasInitialCanvasSize = true;
            }
            var size = Vector2.Max(initialCanvasSize, Vector2.Scale(rail.sizeDelta, rail.localScale));
            canvasRect.sizeDelta = size;
            UpdateRailCollider(size);
            var stock = (RectTransform)rail.GetChild(0);
            var atlas = Resources.Load<Texture2D>("CatalogNavigation");
            for (int i = 0; i < entries.Count; i++)
            {
                int index = i;
                var entry = entries[i];
                var rect = i == entries.Count - 1 ? stock : UnityEngine.Object.Instantiate(stock, rail, false);
                itemRects[i] = rect;
                currentCenters[i] = CenterForSlot(i, entries.Count);
                entryVisible[i] = true;
                rect.anchoredPosition = new Vector2(0, -currentCenters[i]);
                var b = rect.GetComponentInChildren<Button>(true);
                b.name = entry.Name;
#if ABPLAYER_PICO
                // Give small left-edge rail icons horizontal invisible hit margin inside
                // the existing 0.28-wide LeftBar collider (~175 rail px), with zero vertical
                // expansion so adjacent icons never feel sticky.
                if (b.targetGraphic) b.targetGraphic.raycastPadding = new Vector4(-24f, 0f, -14f, 0f);
#endif
                effects[i] = b.GetComponent<ButtonHoverAlphaEffect>();
                b.onClick.AddListener(() =>
                {
                    ClearHover();
                    home.Navigate(entry.Route);
                });
                var stripe = Rect(rect, "Selected");
                Box(stripe, -4, 13, 2, 18);
                stripes[i] = Surface(stripe, style.accent, false);
                var icon = b.transform.Find("icon").GetComponent<Image>();
                icon.enabled = false;
                if (entry.Route == "lounge" || entry.Route == "browser")
                {
                    string badgeLabel = entry.Route == "browser" ? "网页" : "漫听";
                    var label = Text(icon.transform, badgeLabel, badgeLabel, 11, Color.white, true);
                    Stretch(label.rectTransform);
                    label.rectTransform.sizeDelta = new Vector2(12, 0);
                }
                else if (entry.Route == AvmFolderBrowser.Tab)
                    FolderGlyph(icon.transform, 22f, Color.white);
                else if (entry.Route == RemoteMediaRules.CloudDriveSourceId)
                    CloudGlyph(icon.transform, 22f, Color.white);
                else if (entry.Route == RemoteMediaRules.EmbySourceId)
                    LibraryGlyph(icon.transform, 22f, Color.white);
                else if (entry.Route == ExternalSourceRules.SourceId)
                    PluginGlyph(icon.transform, 22f, Color.white);
                else
                {
                    var graphic = Rect(icon.transform, "Source").gameObject.AddComponent<RawImage>();
                    Stretch(graphic.rectTransform);
                    graphic.texture = atlas;
                    graphic.uvRect = new UnityEngine.Rect(entry.AtlasSlot / 5f, 0, .2f, 1);
                    graphic.color = Color.white;
                    graphic.raycastTarget = false;
                }
                b.gameObject.AddComponent<CatalogHover>().Change = over =>
                {
                    if (over) { hovered = index; entered = Time.unscaledTime; }
                    else if (hovered == index) ClearHover();
                };
            }
            divider = Rect(rail, "SectionDivider");
            Box(divider, style.railWidth * 0.5f - 13f, 0f, 26f, 2f);
            Surface(divider, new Color(1f, 1f, 1f, 0.22f), false);
            divider.gameObject.SetActive(false);

            if (tasksSlot >= 0)
            {
                badge = Rect(rail, "Active task count");
                Box(badge, style.railWidth * .5f + 9, currentCenters[tasksSlot] - 24, 20, 16);
                Surface(badge, new Color(1, 1, 1, .92f), false, style.labelSprite);
                count = Text(badge, "Number", "", 10, Color.white, true);
                Stretch(count.rectTransform);
            }
            tipRoot = Rect(rail, "Tooltip");
            Surface(tipRoot, style.surface, false);
            tip = Text(tipRoot, "Name", "", 13, Color.white, true);
            Stretch(tip.rectTransform);
            tipRoot.gameObject.SetActive(false);
        }

        float CenterForSlot(int visibleIndex, int visibleCount)
        {
            float height = rail ? rail.sizeDelta.y : home.Style.railHeight;
            if (visibleCount <= 1) return height * 0.5f;
            if (visibleCount >= 5)
            {
                return 28f + visibleIndex * (height - 56f) / (visibleCount - 1);
            }
            float pad = visibleCount == 2 ? 56f : 36f;
            float span = Mathf.Max(1f, height - pad * 2f);
            return pad + visibleIndex * (span / Mathf.Max(1, visibleCount - 1));
        }

        public void ClearHover()
        {
            hovered = -1;
            tooltipShownFor = -1;
            if (tipRoot && tipRoot.gameObject.activeSelf) tipRoot.gameObject.SetActive(false);
        }

        public void Tick()
        {
            if (hovered < 0 || hovered >= entries.Count) return;
            if (!entryVisible[hovered]) { ClearHover(); return; }
            if (hovered == tooltipShownFor) return;
            if (Time.unscaledTime - entered < home.Style.tooltipSeconds) return;
            tooltipShownFor = hovered;
            Box(tipRoot, home.Style.railWidth + 3, currentCenters[hovered] - 13, 84, 26);
            string tipLabel = entries[hovered].Route == AvmFolderBrowser.Tab &&
                home.Repository?.Capabilities?.CanBrowsePcFolders != true
                ? "头显本地"
                : entries[hovered].Name;
            tip.text = tipLabel;
            tipRoot.gameObject.SetActive(true);
        }

        public void Refresh()
        {
            if (entries.Count == 0 || itemRects == null) return;
            var caps = home.Repository?.Capabilities;
            bool hasExternal = home.Network?.ExternalSources?.HasAnyEndpoint == true;

            var rawVisibleRoutes = caps != null
                ? caps.VisibleRailRoutes(hasExternal)
                : CatalogRailRules.ResolveVisibleRoutes(null, null, false, hasExternal, false);

            // Never allocate layout slots for unknown routes without a matching RailEntry button.
            var knownEntryRoutes = new HashSet<string>(entries.Count, StringComparer.Ordinal);
            for (int i = 0; i < entries.Count; i++) knownEntryRoutes.Add(entries[i].Route);
            var visibleRoutes = new List<string>(rawVisibleRoutes.Count);
            for (int i = 0; i < rawVisibleRoutes.Count; i++)
                if (knownEntryRoutes.Contains(rawVisibleRoutes[i]) && !visibleRoutes.Contains(rawVisibleRoutes[i]))
                    visibleRoutes.Add(rawVisibleRoutes[i]);

            CatalogRailRules.ComputeLayout(
                visibleRoutes,
                home.Style.railHeight,
                out float targetH,
                out float[] slotCenters,
                out float dividerY);

            var slotIndexByRoute = new Dictionary<string, int>(visibleRoutes.Count, StringComparer.Ordinal);
            for (int i = 0; i < visibleRoutes.Count; i++)
                slotIndexByRoute[visibleRoutes[i]] = i;

            for (int i = 0; i < entries.Count; i++)
                entryVisible[i] = slotIndexByRoute.ContainsKey(entries[i].Route);

            if (rail)
            {
                if (!Mathf.Approximately(rail.sizeDelta.y, targetH))
                {
                    rail.sizeDelta = new Vector2(home.Style.railWidth, targetH);
                    var canvasRect = (RectTransform)canvas.transform;
                    var baseSize = hasInitialCanvasSize ? initialCanvasSize : canvasRect.sizeDelta;
                    var size = Vector2.Max(baseSize, Vector2.Scale(rail.sizeDelta, rail.localScale));
                    canvasRect.sizeDelta = size;
                    UpdateRailCollider(size);
                }
            }

            if (divider)
            {
                bool showDivider = dividerY > 0f;
                if (divider.gameObject.activeSelf != showDivider)
                    divider.gameObject.SetActive(showDivider);
                if (showDivider)
                    Box(divider, home.Style.railWidth * 0.5f - 13f, dividerY - 1f, 26f, 2f);
            }

            var type = PlayerApp.GetViewModel()?.CurrentView.Value?.ViewType;
            string selected = type == ViewModel.PlayerViewType.Settings
                ? "settings" : home.BrowserOpen ? "browser" : home.InTasks ? "tasks" : home.Source;

            for (int i = 0; i < entries.Count; i++)
            {
                bool vis = entryVisible[i];
                if (itemRects[i])
                {
                    if (itemRects[i].gameObject.activeSelf != vis)
                        itemRects[i].gameObject.SetActive(vis);
                    if (vis && slotIndexByRoute.TryGetValue(entries[i].Route, out int vSlot) && vSlot < slotCenters.Length)
                    {
                        float center = slotCenters[vSlot];
                        currentCenters[i] = center;
                        var position = new Vector2(0, -center);
                        if (itemRects[i].anchoredPosition != position) itemRects[i].anchoredPosition = position;
                    }
                }
                bool on = vis && selected == entries[i].Route;
                if (effects[i] && effects[i].isSelected != on) effects[i].SetSelected(on);
                if (stripes[i]) stripes[i].enabled = on;
            }

            if (hovered >= 0 && (hovered >= entryVisible.Length || !entryVisible[hovered]))
                ClearHover();

            bool showTasks = slotIndexByRoute.ContainsKey("tasks");
            if (badge && count)
            {
                int jobs = showTasks && home.Repository != null ? home.Repository.ActiveCount : 0;
                badge.gameObject.SetActive(showTasks && jobs > 0);
                if (showTasks && tasksSlot >= 0)
                    Box(badge, home.Style.railWidth * .5f + 9, currentCenters[tasksSlot] - 24, 20, 16);
                count.text = jobs > 99 ? "99+" : jobs.ToString();
            }
        }

        void UpdateRailCollider(Vector2 size)
        {
            var collider = canvas.transform.parent.GetComponentInChildren<BoxCollider>(true);
            if (!collider) return;
            collider.size = new Vector3(size.x, size.y, collider.size.z);
        }
    }
}
