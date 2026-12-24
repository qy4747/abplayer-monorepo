using System;
using System.Collections;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    public sealed partial class CatalogHomeView
    {
        const float SuggestDebounceSeconds = 0.25f;
        const float SuggestEndEditDelaySeconds = 0.05f;
        const float SuggestBarHeight = 66f;
        const float SuggestPillHeight = 44f;

        RectTransform suggestBar;
        CanvasGroup suggestGroup;
        readonly Tween suggestFade = new();
        Coroutine suggestRequest;
        int suggestVersion;
        string activeSuggestQuery = "";
        string suppressedSuggestQuery = "";
        string pendingPostSubmitSuggestQuery = "";

        void OnSearchSubmitted(string value)
        {
            string normalized = (value ?? "").Trim();
            bool isBili = Source == "bilibili" && !InTasks && State.Tab != "live";
            if (isBili && string.Equals(normalized, State.Search ?? "", StringComparison.Ordinal))
            {
                if (BilibiliSearchSuggestRules.ShouldFetchAfterSubmit(
                    normalized, BilibiliClient.IsDirectVideoInput(normalized), suppressedSuggestQuery))
                    RequestSearchSuggestions(normalized, delaySeconds: 0f);
                return;
            }
            if (isBili && BilibiliSearchSuggestRules.ShouldFetchAfterSubmit(
                normalized, BilibiliClient.IsDirectVideoInput(normalized), suppressedSuggestQuery))
                pendingPostSubmitSuggestQuery = normalized;
            else
                pendingPostSubmitSuggestQuery = "";

            if (normalized == (State.Search ?? "")) return;
            if (InExternalSource && extAuthorChannel.Length > 0)
                ClearExternalAuthorState(clearReturnSnapshot: true);
            State.Search = normalized;
            Reload();
        }

        void OnBiliSearchValueChanged(string raw)
        {
            if (Source != "bilibili" || InTasks) return;
            string q = (raw ?? "").Trim();
            if (!string.Equals(q, suppressedSuggestQuery, StringComparison.OrdinalIgnoreCase))
                suppressedSuggestQuery = "";
            if (!BilibiliSearchSuggestRules.ShouldFetchLive(q, BilibiliClient.IsDirectVideoInput(q)))
            {
                CloseSearchSuggestions();
                return;
            }
            RequestSearchSuggestions(q, delaySeconds: SuggestDebounceSeconds);
        }

        void OnBiliSearchEndEdit(string raw)
        {
            if (Source != "bilibili" || InTasks) return;
            string q = (raw ?? "").Trim();
            if (!BilibiliSearchSuggestRules.ShouldFetchLive(q, BilibiliClient.IsDirectVideoInput(q)))
            {
                CloseSearchSuggestions();
                return;
            }
            if (!string.IsNullOrEmpty(suppressedSuggestQuery) &&
                string.Equals(q, suppressedSuggestQuery, StringComparison.OrdinalIgnoreCase))
                return;
            // Small delay prevents a duplicate request when Enter fires onEndEdit right before onSubmit -> Reload.
            RequestSearchSuggestions(q, delaySeconds: SuggestEndEditDelaySeconds);
        }

        void ClearSearchSuggestions(bool clearSuppressed)
        {
            pendingPostSubmitSuggestQuery = "";
            if (clearSuppressed) suppressedSuggestQuery = "";
            CloseSearchSuggestions();
        }

        void DismissSearchSuggestions()
        {
            if (!string.IsNullOrEmpty(activeSuggestQuery))
                suppressedSuggestQuery = activeSuggestQuery;
            pendingPostSubmitSuggestQuery = "";
            CloseSearchSuggestions();
        }

        void CloseSearchSuggestions()
        {
            suggestVersion++;
            activeSuggestQuery = "";
            if (suggestRequest != null)
            {
                StopCoroutine(suggestRequest);
                suggestRequest = null;
            }
            suggestFade.Stop(this);
            if (!suggestBar) return;
            suggestBar.gameObject.SetActive(false);
            Destroy(suggestBar.gameObject);
            suggestBar = null;
            suggestGroup = null;
        }

        void RequestSearchSuggestions(string query, float delaySeconds)
        {
            if (!ready || !visible || InTasks || Source != "bilibili" || popover || (Drawer != null && Drawer.IsOpen))
                return;
            string q = (query ?? "").Trim();
            if (!BilibiliSearchSuggestRules.ShouldFetchLive(q, BilibiliClient.IsDirectVideoInput(q)))
            {
                CloseSearchSuggestions();
                return;
            }
            if (suggestBar && string.Equals(activeSuggestQuery, q, StringComparison.OrdinalIgnoreCase))
                return;

            int version = ++suggestVersion;
            string expectedTab = State.Tab;
            if (suggestRequest != null) StopCoroutine(suggestRequest);
            suggestRequest = StartCoroutine(FetchAndRenderSuggestions(q, version, expectedTab, delaySeconds));
        }

        IEnumerator FetchAndRenderSuggestions(string query, int version, string expectedTab, float delaySeconds)
        {
            if (delaySeconds > 0f)
                yield return new WaitForSecondsRealtime(delaySeconds);
            if (!CanShowSuggestions(version, expectedTab))
            {
                suggestRequest = null;
                yield break;
            }

            List<string> items = null;
            yield return Repository.Bilibili.FetchSearchSuggestions(query, list => items = list);
            suggestRequest = null;
            if (!CanShowSuggestions(version, expectedTab)) yield break;
            if (items == null || items.Count == 0)
            {
                DestroySuggestBarOnly();
                yield break;
            }
            RenderSearchSuggestions(query, items);
        }

        bool CanShowSuggestions(int version, string expectedTab) =>
            this && ready && visible && !InTasks && Source == "bilibili" &&
            version == suggestVersion && State.Tab == expectedTab &&
            !popover && (Drawer == null || !Drawer.IsOpen) && !IsPhotoOpen;

        void DestroySuggestBarOnly()
        {
            suggestFade.Stop(this);
            activeSuggestQuery = "";
            if (!suggestBar) return;
            suggestBar.gameObject.SetActive(false);
            Destroy(suggestBar.gameObject);
            suggestBar = null;
            suggestGroup = null;
        }

        void RenderSearchSuggestions(string query, List<string> items)
        {
            DestroySuggestBarOnly();
            activeSuggestQuery = query;

            float barW = Style.panel.x - 2f * Style.inset;
            suggestBar = Rect(main, "搜索联想");
            Box(suggestBar, Style.inset, 12f, barW, SuggestBarHeight);
            MenuSurface(suggestBar, Style);
            suggestGroup = suggestBar.gameObject.AddComponent<CanvasGroup>();
            suggestGroup.alpha = 0f;

            var label = PanelText(suggestBar, "SuggestLabel", "联想", Style.smallSize, Style.muted, true);
            Box(label.rectTransform, 16f, 12f, 52f, 42f);

            var closeBtn = PillButton(suggestBar, "×", DismissSearchSuggestions, Style, false, true, 20f);
            closeBtn.name = "关闭联想";
            Box((RectTransform)closeBtn.transform, barW - 56f, 12f, 42f, 42f);

            float px = 76f;
            float maxRight = barW - 68f;
            const float gap = 12f;
            int added = 0;
            for (int i = 0; i < items.Count; i++)
            {
                string term = items[i];
                float pw = EstimateSuggestPillWidth(term, Style.smallSize);
                if (added > 0 && px + pw > maxRight) break;
                if (px + pw > maxRight) pw = Mathf.Max(96f, maxRight - px);
                if (pw < 72f) break;

                var btn = PillButton(suggestBar, term, () => ApplySearchSuggestion(term), Style, false, false, Style.smallSize);
                btn.name = "联想_" + term;
                Box((RectTransform)btn.transform, px, (SuggestBarHeight - SuggestPillHeight) * 0.5f, pw, SuggestPillHeight);
                var pillLabel = btn.GetComponentInChildren<TMP_Text>(true);
                if (pillLabel)
                {
                    pillLabel.rectTransform.offsetMin = new Vector2(14f, 0f);
                    pillLabel.rectTransform.offsetMax = new Vector2(-14f, 0f);
                }
                px += pw + gap;
                added++;
            }

            if (added == 0)
            {
                DestroySuggestBarOnly();
                return;
            }

            suggestBar.SetAsLastSibling();
            if (toastBox && toastBox.gameObject.activeSelf) toastBox.SetAsLastSibling();
            suggestFade.PlaySmooth(this, 0.12f, t => { if (suggestGroup) suggestGroup.alpha = t; });
        }

        static float EstimateSuggestPillWidth(string text, float fontSize)
        {
            if (string.IsNullOrEmpty(text)) return 96f;
            float width = 0f;
            for (int i = 0; i < text.Length; i++)
                width += text[i] > 127 ? fontSize : fontSize * 0.58f;
            return Mathf.Clamp(width + 34f, 96f, 340f);
        }

        void ApplySearchSuggestion(string term)
        {
            string chosen = (term ?? "").Trim();
            if (string.IsNullOrEmpty(chosen)) return;
            suppressedSuggestQuery = chosen;
            pendingPostSubmitSuggestQuery = "";
            CloseSearchSuggestions();
            if (search) search.SetTextWithoutNotify(chosen);
            if (string.Equals(State.Search ?? "", chosen, StringComparison.Ordinal)) return;
            State.Search = chosen;
            Reload();
        }
    }
}
