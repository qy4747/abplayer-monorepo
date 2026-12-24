using System;
using System.Reflection;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace ABPlayer
{
    internal sealed class EmptyRaycastGraphic : Image
    {
        protected override void OnPopulateMesh(VertexHelper vh) => vh.Clear();
    }

    internal static class CatalogWidgets
    {
        public static RectTransform Rect(Transform parent, string name)
        {
            var rect = new GameObject(name, typeof(RectTransform)).GetComponent<RectTransform>();
            rect.SetParent(parent,false); rect.gameObject.layer = parent.gameObject.layer;
            return rect;
        }
        public static void Box(RectTransform rect, float x,float y,float width,float height)
        {
            rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0,1);
            rect.anchoredPosition3D = new Vector3(x,-y,0); rect.sizeDelta = new Vector2(width,height);
        }
        public static void Stretch(RectTransform rect)
        {
            rect.anchorMin = Vector2.zero; rect.anchorMax = Vector2.one; rect.offsetMin = rect.offsetMax = Vector2.zero;
        }
        public static EmptyRaycastGraphic HitPlate(RectTransform rect)
        {
            var plate = rect.gameObject.AddComponent<EmptyRaycastGraphic>();
            plate.color = Color.clear;
            plate.raycastTarget = true;
            plate.canvasRenderer.cullTransparentMesh = false;
            return plate;
        }
        public static Image Surface(RectTransform rect, Color color, bool hit = true, Sprite sprite = null)
        {
            var image = rect.gameObject.AddComponent<Image>();
            image.sprite = sprite ? sprite : color.a > 0 ? CatalogAppearance.Active.panelSprite : null;
            if (image.sprite && image.sprite.border != Vector4.zero) image.type = Image.Type.Sliced;
            image.color = color; image.raycastTarget = hit;
            if (hit && color.a <= 0f) image.canvasRenderer.cullTransparentMesh = false;
            if (sprite && sprite == CatalogAppearance.Active.Pill && image.type == Image.Type.Sliced)
                rect.gameObject.AddComponent<PillShape>().Bind(image);
            return image;
        }
        public static Image RoundedSurface(RectTransform rect, Color color, float cornerRadius, bool hit = true)
        {
            var image = rect.gameObject.AddComponent<Image>();
            image.sprite = CatalogAppearance.Active.Pill;
            if (image.sprite && image.sprite.border != Vector4.zero) image.type = Image.Type.Sliced;
            image.color = color; image.raycastTarget = hit;
            if (hit && color.a <= 0f) image.canvasRenderer.cullTransparentMesh = false;
            if (image.type == Image.Type.Sliced)
                rect.gameObject.AddComponent<PillShape>().Bind(image, cornerRadius);
            return image;
        }
        public static TextOverflowModes SafeEllipsis(TMP_FontAsset font) =>
            font && font.HasCharacter('\u2026', false, false) ? TextOverflowModes.Ellipsis : TextOverflowModes.Truncate;
        public static TMP_Text Text(Transform parent, string name, string text, float size, Color color, bool center = false)
        {
            var label = Rect(parent,name).gameObject.AddComponent<TextMeshProUGUI>();
            label.font = CatalogAppearance.Active.textFont; label.fontSize = size; label.color = color; label.richText = false;
            label.raycastTarget = false; label.textWrappingMode = TextWrappingModes.NoWrap; label.overflowMode = SafeEllipsis(label.font);
            label.alignment = center ? TextAlignmentOptions.Center : TextAlignmentOptions.MidlineLeft;
            label.text = text; return label;
        }
        public static TMP_Text PanelText(Transform parent,string name,string text,float size,Color color,bool center=false) =>
            Text(parent,name,text,size,color,center);
        public static void FolderGlyph(Transform parent, float size, Color color)
        {
            var tab = Rect(parent, "Tab");
            Box(tab, 0, size * .13f, size * .48f, size * .28f);
            RoundedSurface(tab, color, size * .075f, false);
            var body = Rect(parent, "Folder");
            Box(body, 0, size * .28f, size, size * .62f);
            RoundedSurface(body, color, size * .095f, false);
        }
        public static void PluginGlyph(Transform parent, float size, Color color)
        {
            // Minimal geometric 4-node grid representing an external media-source provider.
            float tile = size * .38f;
            float gap = size * .16f;
            float r = size * .09f;
            for (int row = 0; row < 2; row++)
            for (int col = 0; col < 2; col++)
            {
                var cell = Rect(parent, $"Node{row}{col}");
                Box(cell, size * .04f + col * (tile + gap), size * .04f + row * (tile + gap), tile, tile);
                RoundedSurface(cell, row == 0 && col == 1 ? new Color(color.r, color.g, color.b, color.a * .62f) : color, r, false);
            }
        }
        public static void CloudGlyph(Transform parent, float size, Color color)
        {
            var baseBar = Rect(parent, "CloudBase");
            Box(baseBar, 0, size * .42f, size, size * .42f);
            RoundedSurface(baseBar, color, size * .21f, false);
            var dome = Rect(parent, "CloudDome");
            Box(dome, size * .22f, size * .18f, size * .50f, size * .46f);
            RoundedSurface(dome, color, size * .23f, false);
            var puff = Rect(parent, "CloudPuff");
            Box(puff, size * .56f, size * .30f, size * .34f, size * .34f);
            RoundedSurface(puff, color, size * .17f, false);
        }
        public static void LibraryGlyph(Transform parent, float size, Color color)
        {
            var frame = Rect(parent, "LibFrame");
            Box(frame, size * .06f, size * .12f, size * .88f, size * .76f);
            RoundedSurface(frame, new Color(color.r, color.g, color.b, color.a * .28f), size * .14f, false);
            for (int i = 0; i < 3; i++)
            {
                var bar = Rect(parent, $"LibBar{i}");
                float h = i == 1 ? size * .46f : size * .32f;
                Box(bar, size * (.22f + i * .22f), (size - h) * .5f, size * .14f, h);
                RoundedSurface(bar, i == 1 ? color : new Color(color.r, color.g, color.b, color.a * .82f), size * .06f, false);
            }
        }
        public static TMP_Text Heading(RectTransform parent,string text,float width,CatalogAppearance style)
        {
            var label=PanelText(parent,"Title",text,style.headingSize,style.ink,true);
            label.font=style.cardTemplate.Title.font;
            Box(label.rectTransform,width*.15f,24,width*.7f,50);
            return label;
        }
        public static void MenuSurface(RectTransform rect,CatalogAppearance style) =>
            Surface(rect,Color.white,true,style.contextSprite);
        public static Button PictureButton(Transform parent,string name,Action click)
        {
            var rect=Rect(parent,name);
            var face=Surface(rect,Color.clear);
            var button=AttachButton(rect,face);
            var hover=rect.gameObject.AddComponent<ButtonHoverColorEffect>();
            hover.normalColor=Color.clear;
            hover.hoverColor=new Color(1f,1f,1f,.12f);
            hover.selectedColor=new Color(1f,1f,1f,.18f);
            hover.RefreshVisual();
            button.onClick.AddListener(()=>click());
            return button;
        }
        public static Button Button(Transform parent,string caption,Action click, CatalogAppearance style, bool selected = false)
        {
            var control = UnityEngine.Object.Instantiate(style.tagTemplate,parent,false);
            control.name = caption;
            var button = control.GetComponent<Button>();
            var background = control.GetComponent<ButtonHoverColorEffect>();
            background.startSelected = selected;
            background.SetSelected(selected);
            background.RefreshVisual();
            var label = control.GetComponentInChildren<TMP_Text>(true);
            label.richText = false; label.raycastTarget = false;
            label.text = caption; label.fontSize = style.labelSize;
            var ink = label.gameObject.AddComponent<CatalogTagInk>();
            ink.Select(selected);
            if (click != null) button.onClick.AddListener(() => click());
            return button;
        }
        internal static Button AttachButton(RectTransform rect, Graphic target)
        {
            var button = rect.gameObject.AddComponent<Button>();
            button.transition = Selectable.Transition.None;
            button.targetGraphic = target;
            // Selectable.OnEnable runs with default ColorTint before Transition.None is assigned;
            // if built under a non-interactable CanvasGroup (e.g. panel fade-in), clear the stamped disabledColor.
            if (target) target.CrossFadeColor(Color.white, 0f, true, true);
            return button;
        }
        public static Button PillButton(Transform parent,string caption,Action click,CatalogAppearance style,
            bool selected=false,bool ghost=false,float fontSize=0)
        {
            var rect = Rect(parent,caption);
            var bg = Surface(rect,Color.clear,true,style.Pill);
            var button = AttachButton(rect, bg);
            var hover = rect.gameObject.AddComponent<ButtonHoverColorEffect>();
            hover.normalColor = ghost ? new Color(1f,1f,1f,0f) : new Color(1f,1f,1f,.18f);
            hover.hoverColor = ghost ? new Color(1f,1f,1f,.24f) : new Color(1f,1f,1f,.32f);
            hover.selectedColor = new Color(1f,1f,1f,.90f);
            hover.fadeDuration = .10f;
            hover.supportSelection = true;
            hover.startSelected = selected;
            hover.SetSelected(selected);
            hover.RefreshVisual();
            var label = Text(rect,"Label",caption,fontSize > 0 ? fontSize : style.labelSize,Color.white,true);
            Stretch(label.rectTransform);
            var pill = rect.gameObject.AddComponent<PillVisual>();
            pill.Bind(hover,label);
            pill.Select(selected);
            if (click != null) button.onClick.AddListener(() => click());
            return button;
        }
        public static void SetPillSelected(Button button,bool selected)
        {
            if (!button) return;
            if (button.TryGetComponent<PillVisual>(out var pill)) { pill.Select(selected); return; }
            if (button.TryGetComponent<ButtonHoverColorEffect>(out var hover)) hover.SetSelected(selected);
            var ink = button.GetComponentInChildren<CatalogTagInk>(true);
            if (ink) ink.Select(selected);
        }
        public static void Clear(Transform root)
        {
            for(int i=root.childCount-1;i>=0;i--) { var child=root.GetChild(i); child.gameObject.SetActive(false); UnityEngine.Object.Destroy(child.gameObject); }
        }
        public static TMP_InputField Input(Transform parent, string value, string placeholder, CatalogAppearance style, Action<string> submit)
        {
            var field=UnityEngine.Object.Instantiate(style.searchTemplate,parent,false).GetComponent<TMP_InputField>();
            field.name="Search";
            field.richText=false; field.textComponent.richText=false; field.lineType=TMP_InputField.LineType.SingleLine;
            field.restoreOriginalTextOnEscape=false;
            ((TMP_Text)field.placeholder).text=placeholder; field.SetTextWithoutNotify(value);
            string committed=(value ?? "").Trim();
            var helper=field.gameObject.GetComponent<QuestInputFieldKeyboardHelper>() ?? field.gameObject.AddComponent<QuestInputFieldKeyboardHelper>();
            helper.Bind(field);
            void Finish(string input)
            {
                field.DeactivateInputField(clearSelection: true);
                var es=EventSystem.current;
                if (es && !es.alreadySelecting && es.currentSelectedGameObject == field.gameObject) es.SetSelectedGameObject(null);
                submit?.Invoke((input ?? "").Trim());
            }
            field.onSubmit.AddListener(Finish);
            var search=field.GetComponentInChildren<Button>(true);
            search.name="搜索";
            search.onClick.AddListener(()=>
            {
                if (string.IsNullOrWhiteSpace(field.text) && committed.Length == 0)
                    helper.FocusAndOpenKeyboard();
                else
                    Finish(field.text);
            });
            return field;
        }
    }
    internal sealed class QuestInputFieldKeyboardHelper : MonoBehaviour, IPointerDownHandler, IPointerClickHandler
    {
        static bool questDeviceFlagPatched;
        static bool questDevicePatchWarned;
        TMP_InputField field;
        float lastActivateAt = -10f;
        bool suppressEndEditClear;

        internal bool IsActivationPending =>
            field && !field.isFocused && (Time.unscaledTime - lastActivateAt) < 0.25f;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void EnsureQuestTmpKeyboardSupport()
        {
            if (questDeviceFlagPatched) return;
#if UNITY_ANDROID && !UNITY_EDITOR
            if (!CatalogPaginationRules.ShouldForceTouchScreenKeyboard(SystemInfo.deviceModel, isAndroidPlayer: true))
            {
                questDeviceFlagPatched = true;
                return;
            }
            try
            {
                const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
                var tmpType = typeof(TMP_InputField);
                var isQuestField = tmpType.GetField("s_IsQuestDevice", flags);
                var evaluatedField = tmpType.GetField("s_IsQuestDeviceEvaluated", flags);
                if (isQuestField != null && evaluatedField != null)
                {
                    isQuestField.SetValue(null, true);
                    evaluatedField.SetValue(null, true);
                    questDeviceFlagPatched = true;
                }
                else if (!questDevicePatchWarned)
                {
                    questDevicePatchWarned = true;
                    Debug.LogWarning("[QuestKeyboard] TMP_InputField static Quest fields not found; falling back to default IME check.");
                }
            }
            catch (Exception ex)
            {
                if (!questDevicePatchWarned)
                {
                    questDevicePatchWarned = true;
                    Debug.LogWarning($"[QuestKeyboard] Failed to patch TMP_InputField Quest flag: {ex.GetType().Name}");
                }
            }
#else
            questDeviceFlagPatched = true;
#endif
        }

        void Awake() => EnsureQuestTmpKeyboardSupport();

        internal void Bind(TMP_InputField target)
        {
            if (field == target) return;
            if (field) field.onEndEdit.RemoveListener(OnFieldEndEdit);
            field = target;
            if (field) field.onEndEdit.AddListener(OnFieldEndEdit);
        }

        void OnDestroy()
        {
            if (field) field.onEndEdit.RemoveListener(OnFieldEndEdit);
        }

        void OnFieldEndEdit(string _)
        {
            if (!field || field.isFocused || suppressEndEditClear) return;
            var es = EventSystem.current;
            if (es && !es.alreadySelecting && es.currentSelectedGameObject == field.gameObject)
                es.SetSelectedGameObject(null);
        }

        public void OnPointerDown(PointerEventData eventData)
        {
            if (eventData == null || eventData.button != PointerEventData.InputButton.Left) return;
            EnsureKeyboardOnInteraction(forceReopenIfHidden: false);
        }

        public void OnPointerClick(PointerEventData eventData)
        {
            if (eventData == null || eventData.button != PointerEventData.InputButton.Left) return;
            EnsureKeyboardOnInteraction(forceReopenIfHidden: false);
        }

        internal void FocusAndOpenKeyboard() => EnsureKeyboardOnInteraction(forceReopenIfHidden: true);

        void EnsureKeyboardOnInteraction(bool forceReopenIfHidden)
        {
            if (!field || !field.IsActive() || !field.IsInteractable() || field.readOnly || field.shouldHideSoftKeyboard)
                return;

            float now = Time.unscaledTime;
            if (!field.isFocused)
            {
                lastActivateAt = now;
                var es = EventSystem.current;
                if (es && !es.alreadySelecting && es.currentSelectedGameObject != field.gameObject)
                    es.SetSelectedGameObject(field.gameObject);
                field.ActivateInputField();
                return;
            }

            if (!TouchScreenKeyboard.isSupported) return;
            var kb = field.touchScreenKeyboard;
            bool kbVisible = TouchScreenKeyboard.visible && kb != null && kb.active &&
                kb.status == TouchScreenKeyboard.Status.Visible;
            if (kbVisible) return;
            if (!forceReopenIfHidden && now - lastActivateAt < 0.65f) return;

            lastActivateAt = now;
            suppressEndEditClear = true;
            try
            {
                field.DeactivateInputField(clearSelection: true);
                var es = EventSystem.current;
                if (es && !es.alreadySelecting && es.currentSelectedGameObject == field.gameObject)
                    es.SetSelectedGameObject(null);
            }
            finally
            {
                suppressEndEditClear = false;
            }
            field.Select();
            field.ActivateInputField();
        }
    }
    internal sealed class CatalogTagInk : MonoBehaviour
    {
        bool selected;
        Image chevron;
        public void BindChevron(Image image) { chevron = image; Apply(); }
        public void Select(bool value) { selected = value; Apply(); }
        void OnEnable() => Apply();
        void Apply()
        {
            var profile = UIThemeManager.CurrentProfile;
            var label = GetComponent<TMP_Text>();
            if (!label) return;
            Color color = selected
                ? (profile ? profile.searchTagSelectedText : new Color32(76, 76, 76, 255))
                : (profile ? profile.searchTagDefaultText : Color.white);
            if (TryGetComponent<TextHoverEffect>(out var effect))
            {
                effect.normalColor = effect.hoverColor = effect.selectedColor = color;
                effect.enabled = false;
            }
            label.color = color;
            if (chevron) chevron.color = color;
            label.fontStyle = selected ? FontStyles.Bold : FontStyles.Normal;
        }
    }
    internal sealed class PillVisual : MonoBehaviour
    {
        ButtonHoverColorEffect hover;
        TMP_Text label;
        Graphic icon;
        bool selected;
        internal void Bind(ButtonHoverColorEffect effect, TMP_Text text) { hover = effect; label = text; }
        internal void BindIcon(Graphic glyph) { icon = glyph; Apply(); }
        public void Select(bool value) { selected = value; Apply(); }
        void OnEnable() => Apply();
        void Apply()
        {
            if (!hover || !label) return;
            // Retain the button's configured background when re-enabling or changing selection.
            Color ink = selected ? new Color32(24, 24, 30, 255) : Color.white;
            label.color = ink;
            if (icon) icon.color = ink;
            label.fontStyle = selected ? FontStyles.Bold : FontStyles.Normal;
            hover.SetSelected(selected);
            hover.RefreshVisual();
        }
    }
    internal sealed class CatalogHover : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler
    {
        public Action<bool> Change;
        bool hovered;
        public void OnPointerEnter(PointerEventData e) { hovered = true; Change?.Invoke(true); }
        public void OnPointerExit(PointerEventData e) { if (hovered) { hovered = false; Change?.Invoke(false); } }
        void OnDisable() { if (hovered) { hovered = false; Change?.Invoke(false); } }
    }
    internal sealed class PillShape : MonoBehaviour
    {
        Image image;
        Vector2 lastSize;
        float lastRefPpu, fixedRadius;

        public void Bind(Image target, float cornerRadius = 0f) { image = target; fixedRadius = cornerRadius; lastSize = Vector2.zero; Sync(); }
        void OnEnable() => Sync();
        void Start() => Sync();
        void OnRectTransformDimensionsChange() => Sync();

        void Sync()
        {
            if (!image) image = GetComponent<Image>();
            if (!image || !image.sprite || image.type != Image.Type.Sliced) return;
            var rect = image.rectTransform.rect;
            if (rect.width <= 0.5f || rect.height <= 0.5f) return;
            float refPpu = image.canvas ? image.canvas.referencePixelsPerUnit : 100f;
            if (Mathf.Approximately(rect.width, lastSize.x) && Mathf.Approximately(rect.height, lastSize.y) && Mathf.Approximately(refPpu, lastRefPpu)) return;
            lastSize = rect.size;
            lastRefPpu = refPpu;

            float maxRadius = Mathf.Max(1f, Mathf.Min(rect.width, rect.height) * 0.5f);
            float radius = fixedRadius > 0.5f ? Mathf.Min(fixedRadius, maxRadius) : maxRadius;
            float baseBorder = image.sprite.border.x * (refPpu / Mathf.Max(1f, image.sprite.pixelsPerUnit));
            if (baseBorder <= 0.01f) return;
            image.pixelsPerUnitMultiplier = Mathf.Clamp(baseBorder / radius, 0.05f, 32f);
        }
    }
    /// <summary>
    /// Aspect-crops a rounded RawImage using a SINGLE shared RoundedFeatherRect material (_UseUV1Rect = 1)
    /// by writing uncropped quad UV (TEXCOORD1) and live half-size (TEXCOORD2) into the mesh vertices.
    /// Eliminates per-card Material cloning (25-30 extra draw calls) and per-frame material sync stalls.
    /// </summary>
    internal sealed class RoundedCoverCropper : MonoBehaviour, IMeshModifier
    {
        RawImage raw;
        float verticalBias = 0.72f;
        Vector4 lastKey;

        public void Bind(RawImage target, Material sharedRoundedMat, float cornerRadius, float featherPx = 1.5f, float verticalAnchor = 0.72f)
        {
            raw = target;
            verticalBias = verticalAnchor;
            if (sharedRoundedMat && raw.material != sharedRoundedMat)
                raw.material = sharedRoundedMat;
            EnsureCanvasChannels();
            lastKey = Vector4.zero;
            Sync();
            if (raw) raw.SetVerticesDirty();
        }

        void OnEnable()
        {
            EnsureCanvasChannels();
            lastKey = Vector4.zero;
            Sync();
            if (raw) raw.SetVerticesDirty();
        }

        void OnRectTransformDimensionsChange()
        {
            Sync();
            if (raw) raw.SetVerticesDirty();
        }

        void EnsureCanvasChannels()
        {
            if (!raw) raw = GetComponent<RawImage>();
            if (!raw) return;
            const AdditionalCanvasShaderChannels needed =
                AdditionalCanvasShaderChannels.TexCoord1 | AdditionalCanvasShaderChannels.TexCoord2;
            var canvas = raw.canvas;
            if (canvas && (canvas.additionalShaderChannels & needed) != needed)
                canvas.additionalShaderChannels |= needed;
            var root = canvas ? canvas.rootCanvas : null;
            if (root && root != canvas && (root.additionalShaderChannels & needed) != needed)
                root.additionalShaderChannels |= needed;
        }

        public void ModifyMesh(Mesh mesh) { }

        public void ModifyMesh(VertexHelper vh)
        {
            if (!enabled || vh == null) return;
            if (!raw) raw = GetComponent<RawImage>();
            if (!raw) return;
            Rect r = raw.rectTransform.rect;
            if (r.width <= 1f || r.height <= 1f) return;
            float halfW = r.width * 0.5f;
            float halfH = r.height * 0.5f;
            float invW = 1f / r.width;
            float invH = 1f / r.height;
            UIVertex v = default;
            int count = vh.currentVertCount;
            for (int i = 0; i < count; i++)
            {
                vh.PopulateUIVertex(ref v, i);
                v.uv1 = new Vector2(Mathf.Clamp01((v.position.x - r.xMin) * invW), Mathf.Clamp01((v.position.y - r.yMin) * invH));
                v.uv2 = new Vector2(halfW, halfH);
                vh.SetUIVertex(v, i);
            }
        }

        public void Sync()
        {
            if (!enabled) return;
            if (!raw) raw = GetComponent<RawImage>();
            if (!raw) return;
            var r = raw.rectTransform.rect;
            if (r.width <= 0.5f || r.height <= 0.5f) return;
            var tex = raw.texture;
            float tw = tex ? tex.width : r.width;
            float th = tex ? tex.height : r.height;
            var key = new Vector4(r.width, r.height, tw, th);
            if (key == lastKey) return;
            lastKey = key;

            float targetAspect = r.width / r.height;
            float texAspect = tw / Mathf.Max(1f, th);
            Rect nextUv;
            if (!tex || Mathf.Abs(targetAspect - texAspect) < 0.01f)
            {
                nextUv = new Rect(0f, 0f, 1f, 1f);
            }
            else if (texAspect > targetAspect)
            {
                float uw = targetAspect / texAspect;
                nextUv = new Rect((1f - uw) * 0.5f, 0f, uw, 1f);
            }
            else
            {
                float uh = texAspect / targetAspect;
                nextUv = new Rect(0f, (1f - uh) * verticalBias, 1f, uh);
            }
            if (raw.uvRect != nextUv)
                raw.uvRect = nextUv;
        }
    }
}
