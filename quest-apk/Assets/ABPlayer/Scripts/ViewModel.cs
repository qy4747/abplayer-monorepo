using System;
using System.Collections.Generic;
using UnityEngine;
namespace ABPlayer
{
    public class ViewModel : UnityEngine.MonoBehaviour
    {
        public class PlayerView : IEquatable<PlayerView>
        {
            public virtual PlayerViewType ViewType => PlayerViewType.Search;

            public static readonly FeedStreamView FeedStreamView = new FeedStreamView();
            public static readonly SearchView SearchView = new SearchView();
            public static readonly SettingsView SettingsView = new SettingsView();

            public bool IsFeedStream => ViewType == PlayerViewType.FeedStream;
            public bool IsPanelView => ViewType != PlayerViewType.FeedStream;

            public bool Equals(PlayerView other) => other != null && ViewType == other.ViewType;
            public override bool Equals(object obj) => Equals(obj as PlayerView);
            public override int GetHashCode() => (int)ViewType;
            public override string ToString() => ViewType.ToString();
        }

        public enum PlayerViewType : int
        {
            FeedStream = 0,
            Search = 4,
            Settings = 5,
        }

        public enum NavigationKind : int
        {
            Tab = 0,
            Forward = 1,
            Back = 2,
        }

        public class FeedStreamView : PlayerView
        {
            public override PlayerViewType ViewType => PlayerViewType.FeedStream;
        }

        public class SearchView : PlayerView
        {
            public override PlayerViewType ViewType => PlayerViewType.Search;
        }

        public class SettingsView : PlayerView
        {
            public override PlayerViewType ViewType => PlayerViewType.Settings;
        }

        public readonly Stack<PlayerView> navigationStack = new Stack<PlayerView>();
        public ReactiveProperty<PlayerView> CurrentView { get; } = new ReactiveProperty<PlayerView>(PlayerView.SearchView);
        public ReactiveProperty<NavigationKind> LastNavigationKind { get; } = new ReactiveProperty<NavigationKind>(NavigationKind.Tab);
        public ReactiveProperty<bool> CanNavigateBack { get; } = new ReactiveProperty<bool>(false);
        public ReactiveProperty<bool> SettingsOverlayOpen { get; } = new ReactiveProperty<bool>(false);

        public int NavigationDepth => navigationStack.Count;

        private void Awake()
        {
            ExternalPlaybackBridge.EnsureInstance();
            bool hasExternalLaunch = ExternalPlaybackBridge.HasPendingExternalLaunch();
            if (navigationStack.Count == 0)
            {
                navigationStack.Push(PlayerView.SearchView);
                if (hasExternalLaunch)
                {
                    navigationStack.Push(PlayerView.FeedStreamView);
                }
            }
            SyncStateFromStack(NavigationKind.Tab);
        }

        public void NavigateTo(PlayerView targetView)
        {
            if (targetView == null) return;
            // Preserve the feed as the active view. Playback, projection and decoder lifetime
            // all follow CurrentView; the settings surface has its own dismissal state.
            if (targetView.Equals(PlayerView.SettingsView) && CurrentView.Value?.IsFeedStream == true)
            {
                SettingsOverlayOpen.Value = true;
                return;
            }
            SettingsOverlayOpen.Value = false;
            if (navigationStack.Count > 0 && navigationStack.Peek().Equals(targetView))
            {
                SyncStateFromStack(NavigationKind.Forward);
                return;
            }
            // Leaving FeedStream tears down playback, so FeedStream is never resumable below a panel view.
            // Also deduplicate targetView so back-stack never grows unbounded across Search/Settings/Feed loops.
            if (navigationStack.Count > 0)
            {
                var kept = new List<PlayerView>(navigationStack.Count);
                while (navigationStack.Count > 0)
                {
                    var entry = navigationStack.Pop();
                    if (entry.IsFeedStream && !targetView.IsFeedStream) continue;
                    if (entry.Equals(targetView)) continue;
                    kept.Add(entry);
                }
                for (int i = kept.Count - 1; i >= 0; i--)
                    navigationStack.Push(kept[i]);
            }
            navigationStack.Push(targetView);
            SyncStateFromStack(NavigationKind.Forward);
        }

        public void SwitchRootView(PlayerView rootView)
        {
            if (rootView == null) return;
            SettingsOverlayOpen.Value = false;
            navigationStack.Clear();
            navigationStack.Push(rootView);
            SyncStateFromStack(NavigationKind.Tab);
        }

        internal bool ExitPlayback()
        {
            if (CurrentView.Value?.IsFeedStream != true || WindowPassthroughController.IsInputCaptured) return false;
            SettingsOverlayOpen.Value = false;
            return NavigateBack();
        }

        public bool NavigateBack()
        {
            if (WindowPassthroughController.IsInputCaptured)
                return false;
            if (SettingsOverlayOpen.Value)
            {
                SettingsOverlayOpen.Value = false;
                return true;
            }
            if (navigationStack.Count > 1)
            {
                navigationStack.Pop();
                SyncStateFromStack(NavigationKind.Back);
                return true;
            }
            if (CurrentView.Value != null && !CurrentView.Value.Equals(PlayerView.SearchView))
            {
                SwitchRootView(PlayerView.SearchView);
                return true;
            }
            return false;
        }

        public void SwitchToFeedStreamView()
        {
            NavigateTo(PlayerView.FeedStreamView);
        }

        public void SwitchToSearchView()
        {
            SwitchRootView(PlayerView.SearchView);
        }

        public void SwitchToSettingsView()
        {
            NavigateTo(PlayerView.SettingsView);
        }

        private void SyncStateFromStack(NavigationKind kind)
        {
            PlayerView top = navigationStack.Count > 0 ? navigationStack.Peek() : PlayerView.SearchView;
            LastNavigationKind.Value = kind;
            CurrentView.Value = top;
            CanNavigateBack.Value = navigationStack.Count > 1 || top.IsFeedStream;
            if (!top.IsFeedStream) PlayerApp.GetPanoModeController()?.TryExitPanoMode();
        }
    }
}
