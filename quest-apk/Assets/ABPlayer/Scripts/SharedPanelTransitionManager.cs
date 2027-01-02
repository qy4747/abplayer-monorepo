using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Events;
using TMPro;
namespace ABPlayer
{
    [DefaultExecutionOrder(-40)]
    public class SharedPanelTransitionManager : UnityEngine.MonoBehaviour
    {
        [System.Serializable]
        public class PanelEntry
        {
            public ABPlayer.ViewModel.PlayerViewType viewType;
            public UnityEngine.GameObject panel;
            public UnityEngine.RectTransform content;
        }

        public ABPlayer.SharedPanelTransitionManager.PanelEntry[] panels;
        public float transitionDuration;
        public float revealDelayFraction;
        public float parentHiddenScale;
        public float returningChildScale;
        public float enterFromVideoDuration;

        private ViewModel _viewModel;
        private IDisposable _viewSubscription, _settingsSubscription;
        private Transform _uiParent;
        private bool hasView;
        private ViewModel.PlayerViewType visibleType;
        readonly Tween transition = new();
        PanelVisual previous, next;

        sealed class PanelVisual
        {
            public readonly PanelEntry entry;
            public readonly CanvasGroup group;
            readonly Vector3 scale;
            readonly bool blocks, interactive;
            readonly Oculus.Interaction.RayInteractable surface;
            readonly bool wasEnabled;

            public PanelVisual(PanelEntry panel)
            {
                entry = panel;
                group = panel.content.TryGetComponent<CanvasGroup>(out var existing) ? existing : panel.content.gameObject.AddComponent<CanvasGroup>();
                scale = panel.content.localScale;
                blocks = group.blocksRaycasts; interactive = group.interactable;
                surface = panel.panel.GetComponent<Oculus.Interaction.RayInteractable>();
                wasEnabled = surface && surface.enabled;
                group.blocksRaycasts = group.interactable = false;
                if (wasEnabled) surface.enabled = false;
            }

            public void Sample(float opacity, float factor)
            {
                if (group) group.alpha = opacity;
                if (entry.content) entry.content.localScale = scale * factor;
            }

            public void Restore()
            {
                Sample(1f, 1f);
                if (group) { group.blocksRaycasts = blocks; group.interactable = interactive; }
                if (wasEnabled && surface) surface.enabled = true;
            }
        }

        private void Awake()
        {
            ResolveUIParent();
        }

        private void Start()
        {
            _viewModel = PlayerApp.GetViewModel();
            if (_viewModel != null)
            {
                _viewSubscription = _viewModel.CurrentView.Subscribe(OnViewChanged);
                _settingsSubscription = _viewModel.SettingsOverlayOpen.Subscribe(ShowSettingsOverlay);
            }
        }

        private void OnDestroy()
        {
            _viewSubscription?.Dispose();
            _settingsSubscription?.Dispose();
            _viewSubscription = null;
        }

        private void ResolveUIParent()
        {
            if (_uiParent != null) return;
            Transform t = transform;
            while (t != null)
            {
                if (t.name == "UIParent")
                {
                    _uiParent = t;
                    return;
                }
                t = t.parent;
            }
            GameObject root = GameObject.Find("UIParent");
            if (root != null) _uiParent = root.transform;
        }

        public void OnViewChanged(ViewModel.PlayerView view)
        {
            if (view == null) return;
            ApplyViewTransition(view.ViewType);
        }

        void ShowSettingsOverlay(bool open)
        {
            if (_viewModel.CurrentView.Value?.IsFeedStream != true) return;
            ResolveUIParent();
            UIController.GetInstance()?.SetSettingsOverlay(open);
            CatalogHomeView.Instance?.Presentation?.SetSettingsOverlay(open);
            var entry = Entry(ViewModel.PlayerViewType.Settings);
            if (entry != null) entry.panel.SetActive(open);
            else SetNamedPanelActive("SettingsPanel", open);
        }

        public void ApplyViewTransition(ViewModel.PlayerViewType targetType)
        {
            ResolveUIParent();
            if(hasView && visibleType==targetType) return;
            var from = hasView ? Entry(visibleType) : null;
            var to = Entry(targetType);
            bool changed = hasView && visibleType != targetType;
            bool fromFeed = hasView && visibleType == ViewModel.PlayerViewType.FeedStream;
            var kind = _viewModel?.LastNavigationKind.Value ?? ViewModel.NavigationKind.Tab;
            CancelTransition();
            var presentation=CatalogHomeView.Instance?.Presentation;
            bool sharedTransition=presentation && presentation.Navigate(targetType,hasView ? visibleType : null);
            ShowView(targetType,presentation);
            if (changed && to != null && isActiveAndEnabled && !sharedTransition)
            {
                if (from != null)
                {
                    from.panel.SetActive(true);
                    previous = new PanelVisual(from);
                }
                next = new PanelVisual(to);
                float delay = Mathf.Clamp(revealDelayFraction, 0f, .5f);
                float dur = fromFeed ? enterFromVideoDuration : Mathf.Max(0.18f, transitionDuration);
                transition.PlaySmooth(this, dur, t =>
                {
                    if (previous != null)
                    {
                        float end = kind == ViewModel.NavigationKind.Forward ? parentHiddenScale :
                            kind == ViewModel.NavigationKind.Back ? returningChildScale : 1f;
                        previous.Sample(1f - t, Mathf.Lerp(1f, end, t));
                    }
                    float into = fromFeed ? Mathf.SmoothStep(0f, 1f, t) : Mathf.Clamp01((t - delay) / (1f - delay));
                    float start = !fromFeed && kind == ViewModel.NavigationKind.Back ? parentHiddenScale : 1f;
                    next?.Sample(into, Mathf.Lerp(start, 1f, into));
                    if (t >= 1f) RestorePanels();
                });
            }

        }

        PanelEntry Entry(ViewModel.PlayerViewType type) => panels == null ? null :
            Array.Find(panels, e => e != null && e.panel && e.content && e.viewType == type);

        void RestorePanels()
        {
            if (previous != null)
            {
                if (previous.entry.panel) previous.entry.panel.SetActive(false);
                previous.Restore();
            }
            next?.Restore();
            previous = next = null;
        }

        void CancelTransition()
        {
            transition.Stop(this);
            RestorePanels();
        }

        void OnDisable() => CancelTransition();

        internal void SetSceneryOnly(bool hidden)
        {
            CancelTransition();
            if (!hidden)
            {
                ShowView(visibleType, CatalogHomeView.Instance?.Presentation);
                return;
            }
            SetNamedPanelActive("SearchPanel", false);
            SetNamedPanelActive("SettingsPanel", false);
            SetNamedPanelActive("SharedBackgroundPanel", false);
        }

        private void ShowView(ViewModel.PlayerViewType targetType,CatalogPlaybackTransition presentation)
        {
            visibleType = targetType;
            hasView = true;
            bool isFeedStream = (targetType == ViewModel.PlayerViewType.FeedStream);
            bool keepLibrary=presentation && presentation.HoldsLibrary;
            bool showLibrary=targetType==ViewModel.PlayerViewType.Search || keepLibrary;
            bool hideForPhoto = targetType == ViewModel.PlayerViewType.Search && presentation && presentation.PhotoMode;
            bool showSearchPanel = showLibrary && !hideForPhoto;

            if (panels != null && panels.Length > 0)
            {
                for (int i = 0; i < panels.Length; i++)
                {
                    var entry = panels[i];
                    if (entry == null || entry.panel == null) continue;
                    bool shouldActive = (!isFeedStream && entry.viewType == targetType) ||
                        (keepLibrary && entry.viewType==ViewModel.PlayerViewType.Search);
                    if (entry.viewType == ViewModel.PlayerViewType.Search && !showSearchPanel)
                        shouldActive = false;
                    entry.panel.SetActive(shouldActive);
                }
            }

            if (_uiParent != null)
            {
                Transform mainContent = _uiParent.Find("MainContentRoot");
                if (mainContent != null) mainContent.gameObject.SetActive(isFeedStream);

                if (presentation) presentation.SyncBackingVisibility();
                else SetNamedPanelActive("SharedBackgroundPanel", !isFeedStream);

                Transform topBar = _uiParent.Find("TopBar");
                if (topBar != null) topBar.gameObject.SetActive(isFeedStream || (presentation && showLibrary));

                // Fallback panel activation by standard hierarchy names if not covered in panels array
                SetNamedPanelActive("SearchPanel", showSearchPanel);
                SetNamedPanelActive("SettingsPanel", !isFeedStream && targetType == ViewModel.PlayerViewType.Settings);
            }

        }

        private void SetNamedPanelActive(string panelName, bool active)
        {
            if (_uiParent == null) return;
            Transform child = _uiParent.Find(panelName);
            if (child != null && child.gameObject.activeSelf != active)
            {
                child.gameObject.SetActive(active);
            }
        }
    }
}
