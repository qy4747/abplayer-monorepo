using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Events;
using TMPro;

namespace ABPlayer
{
    public class ScrollViewJoystickController : UnityEngine.MonoBehaviour
    {
        public ABPlayer.LoopScrollRectBase DiscoveryScrollView;

        public float joystickScrollSpeed = 1350f;
        internal const float Deadzone = 0.12f;
        private bool wasGrabActive;
        private bool waitForStickRelease;

        private void Awake() => SuppressSdkRawScrollProviders();
        private void OnEnable() => SuppressSdkRawScrollProviders();

        private static void SuppressSdkRawScrollProviders()
        {
            // Meta Interaction SDK's ScrollInputProvider fires 90Hz scrollDelta * 20 into LoopScrollRect.OnScroll,
            // causing instant top/bottom teleports and fighting linear thumbstick scrolling.
            var providers = FindObjectsByType<Oculus.Interaction.Input.ScrollInputProvider>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            for (int i = 0; i < providers.Length; i++)
            {
                if (providers[i] && providers[i].enabled) providers[i].enabled = false;
            }
        }

        private void Update()
        {
            bool grabActive = ABPlayer.Interaction.CommonData.IsPanelGrabActive;
            if (grabActive)
            {
                wasGrabActive = true;
                return;
            }
            if (wasGrabActive)
            {
                wasGrabActive = false;
                waitForStickRelease = true;
            }
            var detector = ABPlayer.Interaction.CommonData.GetInputDetector();
            if (detector && detector.IsSuspended) return;
            var vm = ABPlayer.PlayerApp.GetViewModel();
            if (vm != null && vm.CurrentView.Value != null && vm.CurrentView.Value.ViewType != ViewModel.PlayerViewType.Search) return;
            var home = ABPlayer.CatalogHomeView.Instance;
            if (home && ((home.HasPopupOpen && !home.BrowserOpen) || home.IsPhotoOpen)) return;

            Vector2 stick = Vector2.zero;
            if (ABPlayer.Interaction.CommonData.Instance != null)
            {
                stick = ABPlayer.Interaction.CommonData.Instance.ThumbstickAxis;
            }
            if (stick.sqrMagnitude < 0.01f)
            {
                try
                {
                    Vector2 left = OVRInput.Get(OVRInput.Axis2D.PrimaryThumbstick, OVRInput.Controller.LTouch);
                    Vector2 right = OVRInput.Get(OVRInput.Axis2D.PrimaryThumbstick, OVRInput.Controller.RTouch);
                    stick = right.sqrMagnitude > left.sqrMagnitude ? right : left;
                }
                catch
                {
                    // Ignore if OVRInput is not active in editor play mode
                }
            }

            float absY = Mathf.Abs(stick.y);
            if (absY <= Deadzone)
            {
                waitForStickRelease = false;
                return;
            }
            if (waitForStickRelease) return;

            if (home && home.BrowserOpen)
            {
                home.ScrollBrowserThumbstick(stick.y);
                return;
            }

            float deltaY = ScrollDelta(stick.y, joystickScrollSpeed);
            var drawer = home?.Drawer;
            if (drawer && drawer.IsOpen) drawer.ScrollBy(deltaY);
            else if (home && home.InTasks) home.ScrollTasksBy(deltaY);
            else if (DiscoveryScrollView && DiscoveryScrollView.isActiveAndEnabled)
            {
                DiscoveryScrollView.velocity = Vector2.zero;
                DiscoveryScrollView.ScrollByDelta(new Vector2(0, deltaY));
            }
        }

        internal static float ScrollDelta(float axis, float speed = 1350f)
        {
            // Stick down increases the content offset. Remap the deadzone for fine scrolling.
            float linear = Mathf.Sign(axis) * Mathf.InverseLerp(Deadzone, 1f, Mathf.Abs(axis));
            return -linear * (speed > 0f ? speed : 1350f) * Mathf.Min(Time.unscaledDeltaTime, 1f / 30f);
        }
    }
}
