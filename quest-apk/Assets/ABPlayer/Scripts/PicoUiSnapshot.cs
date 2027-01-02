#if ABPLAYER_PICO && (UNITY_EDITOR || DEVELOPMENT_BUILD || ABPLAYER_FIELD_DEBUG)
using System;
using System.Collections;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace ABPlayer
{
    // Explicit local request only. No image data, input values, library titles or account summaries.
    public sealed class PicoUiSnapshot : MonoBehaviour
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Attach()
        {
            new GameObject("PICO UI inspector").AddComponent<PicoUiSnapshot>();
        }

        IEnumerator Start()
        {
            string request = Path.Combine(Application.persistentDataPath, "ui-tree.request");
            var interval = new WaitForSecondsRealtime(1);
            var end = new WaitForEndOfFrame();
            while (true)
            {
                yield return interval;
                if (!File.Exists(request)) continue;
                try
                {
                    if (new FileInfo(request).Length is 0 or > 32 || File.ReadAllText(request).Trim() != "capture") continue;
                    File.WriteAllText(request, "");
                }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                yield return end;
                Export();
            }
        }

        public static void Export()
        {
            try
            {
                var roots = new JArray();
                foreach (var canvas in FindObjectsByType<Canvas>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                {
                    Transform parent = canvas.transform.parent;
                    if (parent && parent.GetComponentInParent<Canvas>(true)) continue;
                    if (canvas.transform is not RectTransform rect) continue;
                    string owner = parent ? parent.name : "";
                    bool chrome = owner is "TopBar" or "SettingsPanel" or "VideoProgressBar" ||
                        rect.name is "Format popup" or "Tone popup" or "Subtitle popup" or "Environment picker";
                    roots.Add(new JObject {
                        ["owner"] = chrome ? owner : "Canvas", ["order"] = canvas.sortingOrder,
                        ["enabled"] = canvas.enabled, ["tree"] = Tree(rect, chrome)
                    });
                }
                var snapshot = new JObject {
                    ["version"] = Application.version, ["frame"] = Time.frameCount,
                    ["units"] = "canvas, top left, x right, y down", ["canvases"] = roots
                };
                File.WriteAllText(Path.Combine(Application.persistentDataPath, "ui-tree.json"),
                    snapshot.ToString(Formatting.None));
                Debug.Log($"[PicoUI] exported {roots.Count} canvases at frame {Time.frameCount}");
            }
            catch (Exception ex) { Debug.LogWarning("[PicoUI] export failed: " + ex.GetType().Name); }
        }

        // Capture inactive pages as well, so a missing button can be distinguished from a hidden one.
        public static JObject Tree(RectTransform root, bool chrome)
        {
            var corners = new Vector3[4];
            JObject Visit(Transform item, bool named)
            {
                string id = item.name;
                bool field = item.TryGetComponent<TMP_InputField>(out _) || item.TryGetComponent<InputField>(out _);
                bool privateBranch = field || id is "Browse controls" or "Photo controls" or "TitleMask" or
                    "Author line" or "CreatorProfileBackground" or "CardsGrid" or "扫码登录" or
                    "SidebarRows" or "Primary tracks row" or "Secondary tracks row" or "Part pills";
                var node = new JObject {
                    ["name"] = named ? id : null, ["activeSelf"] = item.gameObject.activeSelf,
                    ["activeInHierarchy"] = item.gameObject.activeInHierarchy
                };
                if (item is RectTransform rect)
                {
                    rect.GetWorldCorners(corners);
                    var min = new Vector2(float.PositiveInfinity, float.PositiveInfinity);
                    var max = -min;
                    foreach (var corner in corners)
                    {
                        var local = root.InverseTransformPoint(corner);
                        var xy = new Vector2(local.x - root.rect.xMin, root.rect.yMax - local.y);
                        min = Vector2.Min(min, xy);
                        max = Vector2.Max(max, xy);
                    }
                    node["xywh"] = new JArray(min.x, min.y, max.x - min.x, max.y - min.y);
                    node["anchors"] = new JArray(rect.anchorMin.x, rect.anchorMin.y, rect.anchorMax.x, rect.anchorMax.y);
                }
                if (item.TryGetComponent<Graphic>(out var graphic))
                {
                    node["graphic"] = graphic.GetType().Name;
                    node["rgba"] = ColorUtility.ToHtmlStringRGBA(graphic.color);
                    node["raycastTarget"] = graphic.raycastTarget;
                    node["graphicEnabled"] = graphic.enabled;
                    if (graphic is TMP_Text text)
                    {
                        node["fontSize"] = text.fontSize;
                        node["truncated"] = text.isTextTruncated;
                        // Only fixed interface copy. Dynamic status, user media and all input descendants stay blank.
                        if (named && !privateBranch && (id is "Label" or "Section hint" or "Translation hint"
                            or "HDR badge" or "Enhance badge" || id.EndsWith(" label", StringComparison.Ordinal)
                            || id.EndsWith("Label", StringComparison.Ordinal)))
                            node["text"] = text.text;
                    }
                }
                if (item.TryGetComponent<Selectable>(out var control))
                {
                    node["control"] = control.GetType().Name;
                    node["interactable"] = control.IsInteractable() && control.isActiveAndEnabled;
                    if (control is Toggle toggle) node["on"] = toggle.isOn;
                }
                if (item.TryGetComponent<ButtonHoverColorEffect>(out var hover)) node["selected"] = hover.isSelected;
                if (item.TryGetComponent<CanvasGroup>(out var group))
                {
                    node["alpha"] = group.alpha;
                    node["blocksRaycasts"] = group.blocksRaycasts;
                    node["groupInteractable"] = group.interactable;
                }
                if (item.childCount > 0)
                {
                    var children = new JArray();
                    for (int i = 0; i < item.childCount; i++)
                        children.Add(Visit(item.GetChild(i), named && !privateBranch));
                    node["children"] = children;
                }
                return node;
            }
            return Visit(root, chrome);
        }
    }
}
#endif
