#if ABPLAYER_PICO
using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    /// <summary>
    /// Dedicated Model &amp; Translation Management sub-page mounted inside <see cref="PlaybackSubtitlePopup"/>
    /// (PICO Space Pro only; shares the same PICO-crisp Underlay -5 <see cref="FloatingOverlayHost"/>).
    /// Exposes SenseVoice / Moonshine on-demand download, resume/cancel, SHA-256 verification status,
    /// real-time translation mode &amp; custom endpoint settings, disk usage breakdown, and one-click cleanup.
    /// </summary>
    internal sealed class OfflineAsrModelSubPage
    {
        const float PanelWidth = 660f;
        const float PadX = 28f;
        const float InnerWidth = PanelWidth - PadX * 2f; // 604f

        static readonly string[] ModeLabels = { "关闭", "在线免费翻译", "自定义接口" };
        static readonly string[] LangCodes = { "zh-Hans", "en", "ja" };
        static readonly string[] LangLabels = { "简体中文", "English", "日本語" };

        sealed class ModelRowView
        {
            public string ModelId;
            public TMP_Text TitleText;
            public TMP_Text MetaText;
            public RectTransform ProgressFill;
            public Button PrimaryActionBtn;
            public TMP_Text PrimaryActionLabel;
            public Button SecondaryActionBtn;
            public TMP_Text SecondaryActionLabel;
        }

        readonly RectTransform root;
        readonly OfflineAsrController asr;
        readonly CatalogAppearance style;
        readonly Action onBack;
        readonly Action onClose;

        readonly List<ModelRowView> modelRows = new List<ModelRowView>();
        readonly Button[] modeButtons = new Button[3];
        readonly Button[] langButtons = new Button[3];
        RectTransform customApiRow;
        TMP_InputField endpointInput;
        TMP_InputField apiKeyInput;
        TMP_Text customKeyHint;
        TMP_Text diskUsageLabel;
        TMP_Text footerStatusLabel;
        Button clearCacheBtn;
        Button clearAllBtn;

        public RectTransform Root => root;
        public float PreferredHeight { get; private set; } = 696f;

        public OfflineAsrModelSubPage(
            RectTransform parent,
            CatalogAppearance appearance,
            OfflineAsrController controller,
            Action backAction,
            Action closeAction)
        {
            style = appearance ? appearance : CatalogAppearance.Active;
            asr = controller;
            onBack = backAction;
            onClose = closeAction;

            root = Rect(parent, "OfflineAsrModelSubPage");
            Stretch(root);
            BuildBody();
            root.gameObject.SetActive(false);
        }

        void BuildBody()
        {
            float w = PanelWidth;

            var backBtn = PillButton(root, "◂ 返回", () => { Haptics.Click(); onBack?.Invoke(); }, style, false, false, 16f);
            backBtn.name = "离线模型返回";
            Box((RectTransform)backBtn.transform, PadX, 20f, 96f, 36f);

            var heading = PanelText(root, "SubPageHeading", "离线语音模型与翻译", 21f, style.ink);
            if (style.cardTemplate && style.cardTemplate.Title)
                heading.font = style.cardTemplate.Title.font;
            heading.fontStyle = FontStyles.Bold;
            Box(heading.rectTransform, PadX + 108f, 22f, 360f, 34f);

            var closeBtn = PillButton(root, "× 关闭", () => { Haptics.Click(); onClose?.Invoke(); }, style, false, false, 16.5f);
            closeBtn.name = "离线模型关闭";
            Box((RectTransform)closeBtn.transform, w - PadX - 96f, 20f, 96f, 36f);

            var topDiv = Rect(root, "TopDivider");
            Box(topDiv, PadX, 66f, InnerWidth, 1.5f);
            Surface(topDiv, new Color(1f, 1f, 1f, 0.22f), false, null);

            float y = 78f;
            var models = asr != null ? asr.ModelStore.Catalog : OfflineAsrRules.GetBuiltInModels();
            for (int i = 0; i < models.Count; i++)
            {
                var m = models[i];
                var card = BuildModelCard(m, y);
                modelRows.Add(card);
                y += 96f;
            }

            var trDiv = Rect(root, "TranslateDivider");
            Box(trDiv, PadX, y + 2f, InnerWidth, 1.5f);
            Surface(trDiv, new Color(1f, 1f, 1f, 0.16f), false, null);
            y += 14f;

            var modeLbl = PanelText(root, "TranslateModeLabel", "在线翻译", 16.5f, new Color(1f, 1f, 1f, 0.92f));
            modeLbl.fontStyle = FontStyles.Bold;
            Box(modeLbl.rectTransform, PadX, y + 4f, 86f, 30f);

            for (int i = 0; i < ModeLabels.Length; i++)
            {
                var mode = (OfflineAsrTranslationMode)i;
                var btn = PillButton(root, ModeLabels[i], () =>
                {
                    Haptics.Click();
                    asr?.Translator.SetMode(mode);
                    Refresh();
                    if (mode == OfflineAsrTranslationMode.FreeWeb && footerStatusLabel)
                        footerStatusLabel.text = "在线免费翻译：仅发送识别文本至 MyMemory（失败回退 Google），不上传音频";
                }, style, false, false, 15.5f);
                btn.name = "翻译模式_" + ModeLabels[i];
                Box((RectTransform)btn.transform, PadX + 94f + i * 172f, y, 162f, 36f);
                modeButtons[i] = btn;
            }
            y += 46f;

            var langLbl = PanelText(root, "TranslateLangLabel", "目标语种", 16.5f, new Color(1f, 1f, 1f, 0.92f));
            langLbl.fontStyle = FontStyles.Bold;
            Box(langLbl.rectTransform, PadX, y + 4f, 86f, 30f);

            for (int i = 0; i < LangLabels.Length; i++)
            {
                string code = LangCodes[i];
                var btn = PillButton(root, LangLabels[i], () =>
                {
                    Haptics.Click();
                    asr?.Translator.SetTargetLanguage(code);
                    Refresh();
                }, style, false, false, 15.5f);
                btn.name = "翻译目标_" + code;
                Box((RectTransform)btn.transform, PadX + 94f + i * 172f, y, 162f, 36f);
                langButtons[i] = btn;
            }
            y += 46f;

            customApiRow = Rect(root, "CustomApiRow");
            Box(customApiRow, 0f, y, w, 92f);

            var epLbl = PanelText(customApiRow, "EndpointLbl", "接口地址", 15f, new Color(1f, 1f, 1f, 0.85f));
            Box(epLbl.rectTransform, PadX, 6f, 86f, 28f);
            if (style.searchTemplate)
            {
                endpointInput = Input(customApiRow, "", "https://.../v1/chat/completions 或局域网 LibreTranslate", style, val =>
                {
                    if (asr == null) return;
                    if (!asr.Translator.SetCustomEndpoint(val, out string err) && footerStatusLabel)
                        footerStatusLabel.text = err;
                    else
                        Refresh();
                });
                endpointInput.name = "自定义翻译地址";
                Box((RectTransform)endpointInput.transform, PadX + 94f, 2f, InnerWidth - 94f, 36f);

                var keyLbl = PanelText(customApiRow, "ApiKeyLbl", "API Key", 15f, new Color(1f, 1f, 1f, 0.85f));
                Box(keyLbl.rectTransform, PadX, 50f, 86f, 28f);
                apiKeyInput = Input(customApiRow, "", "可选（绑定当前接口域名，公网需 HTTPS）", style, val =>
                {
                    if (asr == null) return;
                    if (!asr.Translator.SetCustomApiKey(val, out string err) && footerStatusLabel)
                        footerStatusLabel.text = err;
                    else
                        Refresh();
                    if (apiKeyInput) apiKeyInput.SetTextWithoutNotify("");
                });
                apiKeyInput.name = "自定义翻译密钥";
                apiKeyInput.contentType = TMP_InputField.ContentType.Password;
                Box((RectTransform)apiKeyInput.transform, PadX + 94f, 46f, InnerWidth - 220f, 36f);

                customKeyHint = PanelText(customApiRow, "ApiKeyStatus", "未设置 Key", 14f, new Color(1f, 1f, 1f, 0.65f));
                customKeyHint.alignment = TextAlignmentOptions.MidlineRight;
                Box(customKeyHint.rectTransform, w - PadX - 118f, 50f, 118f, 28f);
            }
            customApiRow.gameObject.SetActive(false);

            diskUsageLabel = PanelText(root, "DiskUsageLabel", "模型占用 0 B · 缓存 0 B", 15f, new Color(1f, 1f, 1f, 0.86f));
            Box(diskUsageLabel.rectTransform, PadX, y + 10f, 340f, 30f);

            clearCacheBtn = PillButton(root, "清空缓存", () =>
            {
                Haptics.Click();
                asr?.ClearSubtitleCacheOnly();
                Refresh();
            }, style, false, false, 14.5f);
            clearCacheBtn.name = "清空离线字幕缓存";
            Box((RectTransform)clearCacheBtn.transform, w - PadX - 246f, y + 6f, 112f, 34f);

            clearAllBtn = PillButton(root, "一键清理", () =>
            {
                Haptics.Click();
                asr?.ClearAllModelsAndCache();
                Refresh();
            }, style, false, false, 14.5f);
            clearAllBtn.name = "一键清理离线模型与缓存";
            Box((RectTransform)clearAllBtn.transform, w - PadX - 124f, y + 6f, 124f, 34f);

            footerStatusLabel = PanelText(root, "FooterStatus", "模型按需下载至本机，不打入 APK", 14.5f, new Color(1f, 1f, 1f, 0.72f));
            Box(footerStatusLabel.rectTransform, PadX, y + 48f, InnerWidth, 26f);
        }

        ModelRowView BuildModelCard(OfflineAsrModelManifest manifest, float y)
        {
            var card = Rect(root, "ModelCard_" + manifest.ModelId);
            Box(card, PadX, y, InnerWidth, 86f);
            RoundedSurface(card, new Color(1f, 1f, 1f, 0.08f), 14f, false);

            var title = PanelText(card, "Title", manifest.DisplayName + "  [" + manifest.SupportedLanguages + "]", 16.5f, Color.white);
            title.fontStyle = FontStyles.Bold;
            Box(title.rectTransform, 14f, 8f, 360f, 26f);

            var meta = PanelText(card, "Meta", manifest.Summary + " · " + OfflineAsrRules.FormatByteSize(manifest.TotalExpectedBytes), 13.8f, new Color(1f, 1f, 1f, 0.74f));
            Box(meta.rectTransform, 14f, 36f, 360f, 22f);

            var track = Rect(card, "ProgressTrack");
            Box(track, 14f, 66f, 356f, 8f);
            RoundedSurface(track, new Color(0f, 0f, 0f, 0.30f), 4f, false);

            var fill = Rect(track, "ProgressFill");
            fill.anchorMin = Vector2.zero;
            fill.anchorMax = new Vector2(0f, 1f);
            fill.offsetMin = Vector2.zero;
            fill.offsetMax = Vector2.zero;
            RoundedSurface(fill, new Color(0.32f, 0.86f, 1f, 0.92f), 4f, false);

            string modelId = manifest.ModelId;
            var primaryBtn = PillButton(card, "下载", () => OnPrimaryModelAction(modelId), style, false, false, 14.5f);
            primaryBtn.name = "模型主操作_" + modelId;
            Box((RectTransform)primaryBtn.transform, InnerWidth - 214f, 24f, 100f, 36f);

            var secondaryBtn = PillButton(card, "删除", () => OnSecondaryModelAction(modelId), style, false, false, 14.5f);
            secondaryBtn.name = "模型副操作_" + modelId;
            Box((RectTransform)secondaryBtn.transform, InnerWidth - 106f, 24f, 92f, 36f);

            return new ModelRowView
            {
                ModelId = modelId,
                TitleText = title,
                MetaText = meta,
                ProgressFill = fill,
                PrimaryActionBtn = primaryBtn,
                PrimaryActionLabel = primaryBtn.GetComponentInChildren<TMP_Text>(true),
                SecondaryActionBtn = secondaryBtn,
                SecondaryActionLabel = secondaryBtn.GetComponentInChildren<TMP_Text>(true)
            };
        }

        void OnPrimaryModelAction(string modelId)
        {
            if (asr == null) return;
            Haptics.Click();
            var snap = asr.ModelStore.GetStatus(modelId);
            if (snap == null) return;
            if (snap.State == OfflineAsrModelInstallState.Downloading || snap.State == OfflineAsrModelInstallState.Verifying)
            {
                asr.ModelStore.CancelDownload(modelId);
            }
            else if (snap.State == OfflineAsrModelInstallState.Installed)
            {
                asr.SetSelectedModelId(modelId);
            }
            else
            {
                asr.ModelStore.StartDownload(modelId);
            }
            Refresh();
        }

        void OnSecondaryModelAction(string modelId)
        {
            if (asr == null) return;
            Haptics.Click();
            var snap = asr.ModelStore.GetStatus(modelId);
            if (snap == null) return;
            if (snap.State == OfflineAsrModelInstallState.Downloading)
            {
                asr.ModelStore.CancelDownload(modelId);
            }
            else
            {
                if (string.Equals(asr.SelectedModelId, modelId, StringComparison.OrdinalIgnoreCase) && asr.IsEnabled)
                    asr.DisableOfflineAsr(restoreFallback: true);
                asr.ModelStore.DeleteModel(modelId);
            }
            Refresh();
        }

        public void SetVisible(bool visible)
        {
            if (root) root.gameObject.SetActive(visible);
            if (visible) Refresh();
        }

        public void Refresh()
        {
            if (asr == null || !root) return;

            string activeId = asr.SelectedModelId;
            for (int i = 0; i < modelRows.Count; i++)
            {
                var row = modelRows[i];
                var snap = asr.ModelStore.GetStatus(row.ModelId);
                if (snap == null) continue;

                bool isSelected = string.Equals(activeId, snap.ModelId, StringComparison.OrdinalIgnoreCase);
                string badge = isSelected ? " ★当前" : "";
                if (row.TitleText)
                    row.TitleText.text = snap.DisplayName + " [" + snap.SupportedLanguages + "]" + badge;

                string pct = Mathf.RoundToInt(snap.Progress01 * 100f) + "%";
                string detail;
                if (snap.State == OfflineAsrModelInstallState.Installed)
                    detail = "已校验 SHA256 · " + OfflineAsrRules.FormatByteSize(snap.DiskBytes);
                else if (snap.State == OfflineAsrModelInstallState.Downloading || snap.State == OfflineAsrModelInstallState.Verifying)
                    detail = snap.StatusText + " (" + pct + ")";
                else if (snap.State == OfflineAsrModelInstallState.Error)
                    detail = "失败：" + snap.ErrorMessage;
                else if (snap.PartialBytes > 0L)
                    detail = "已缓存断点 " + OfflineAsrRules.FormatByteSize(snap.PartialBytes) + " / " + OfflineAsrRules.FormatByteSize(snap.TotalBytes);
                else
                    detail = snap.Summary + " · " + OfflineAsrRules.FormatByteSize(snap.TotalBytes);
                if (row.MetaText) row.MetaText.text = detail;

                if (row.ProgressFill)
                {
                    float fill = snap.State == OfflineAsrModelInstallState.Installed ? 1f : Mathf.Clamp01(snap.Progress01);
                    row.ProgressFill.anchorMax = new Vector2(fill, 1f);
                }

                if (row.PrimaryActionBtn && row.PrimaryActionLabel)
                {
                    if (snap.State == OfflineAsrModelInstallState.Downloading || snap.State == OfflineAsrModelInstallState.Verifying)
                    {
                        row.PrimaryActionLabel.text = "取消";
                        SetPillSelected(row.PrimaryActionBtn, true);
                        row.PrimaryActionBtn.interactable = true;
                    }
                    else if (snap.State == OfflineAsrModelInstallState.Installed)
                    {
                        row.PrimaryActionLabel.text = isSelected ? "已选用" : "选用";
                        SetPillSelected(row.PrimaryActionBtn, isSelected);
                        row.PrimaryActionBtn.interactable = !isSelected;
                    }
                    else
                    {
                        row.PrimaryActionLabel.text = snap.PartialBytes > 0L ? "续传" : "下载";
                        SetPillSelected(row.PrimaryActionBtn, false);
                        row.PrimaryActionBtn.interactable = snap.State != OfflineAsrModelInstallState.Cancelling;
                    }
                }

                if (row.SecondaryActionBtn && row.SecondaryActionLabel)
                {
                    bool canDelete = snap.DiskBytes > 0L || snap.PartialBytes > 0L;
                    row.SecondaryActionLabel.text = "清理";
                    row.SecondaryActionBtn.interactable = canDelete && snap.State != OfflineAsrModelInstallState.Downloading;
                }
            }

            var trCfg = asr.Translator.Config;
            for (int i = 0; i < modeButtons.Length; i++)
                SetPillSelected(modeButtons[i], (int)trCfg.Mode == i);

            for (int i = 0; i < langButtons.Length; i++)
            {
                bool activeLang = string.Equals(trCfg.TargetLanguage, LangCodes[i], StringComparison.OrdinalIgnoreCase);
                SetPillSelected(langButtons[i], activeLang);
                if (langButtons[i]) langButtons[i].interactable = trCfg.Mode != OfflineAsrTranslationMode.Off;
            }

            bool showCustom = trCfg.Mode == OfflineAsrTranslationMode.CustomApi;
            float baseFooterY = 78f + modelRows.Count * 96f + 14f + 46f + 46f;
            if (customApiRow)
            {
                customApiRow.gameObject.SetActive(showCustom);
                if (showCustom)
                {
                    Box(customApiRow, 0f, baseFooterY, PanelWidth, 92f);
                    if (endpointInput && !endpointInput.isFocused)
                        endpointInput.SetTextWithoutNotify(trCfg.CustomEndpointUrl ?? "");
                    if (customKeyHint)
                        customKeyHint.text = string.IsNullOrEmpty(trCfg.CustomApiKey) ? "未设置 Key" : "已保存 Key";
                }
            }

            float footerY = showCustom ? baseFooterY + 96f : baseFooterY + 6f;
            var disk = asr.ModelStore.GetDiskUsage();
            long cacheBytes = asr.CacheStore.GetTotalDiskBytes(out int cacheCount);
            if (diskUsageLabel)
            {
                Box(diskUsageLabel.rectTransform, PadX, footerY + 6f, 344f, 30f);
                diskUsageLabel.text = $"模型 {OfflineAsrRules.FormatByteSize(disk.TotalModelStoreBytes)} · 字幕缓存 {OfflineAsrRules.FormatByteSize(cacheBytes)} ({cacheCount}片)";
            }
            if (clearCacheBtn)
            {
                Box((RectTransform)clearCacheBtn.transform, PanelWidth - PadX - 246f, footerY + 2f, 112f, 34f);
                clearCacheBtn.interactable = cacheBytes > 0L;
            }
            if (clearAllBtn)
            {
                Box((RectTransform)clearAllBtn.transform, PanelWidth - PadX - 124f, footerY + 2f, 124f, 34f);
                clearAllBtn.interactable = disk.TotalModelStoreBytes > 0L || cacheBytes > 0L;
            }
            if (footerStatusLabel)
            {
                Box(footerStatusLabel.rectTransform, PadX, footerY + 44f, InnerWidth, 26f);
                string defaultHint = trCfg.Mode == OfflineAsrTranslationMode.FreeWeb
                    ? "在线免费翻译：仅发送识别文本至 MyMemory（失败回退 Google），不上传音频"
                    : "语音识别全程本机离线；开启在线翻译时仅发送字幕文本，不上传音频";
                string note = !string.IsNullOrEmpty(asr.Translator.LastDegradeNotice)
                    ? asr.Translator.LastDegradeNotice
                    : (!string.IsNullOrEmpty(asr.StatusMessage) ? asr.StatusMessage : defaultHint);
                footerStatusLabel.text = note;
            }

            PreferredHeight = Mathf.Clamp(footerY + 84f, 540f, 760f);
        }
    }
}
#endif
