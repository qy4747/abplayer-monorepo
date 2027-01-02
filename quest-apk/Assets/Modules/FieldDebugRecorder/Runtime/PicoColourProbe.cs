#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG && UNITY_ANDROID && !UNITY_EDITOR
using System;
using ByteDance.PICO.XR;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.XR.OpenXR;

namespace ABPlayer.FieldDebug
{
    // Explicit diagnostic only. Never change the VST effect at app launch
    // or infer headset colour from a successful API return.
    internal sealed class PicoColourProbe : MonoBehaviour
    {
        static string extensions;
        TMP_Text feedback;
        Button run, changed, unchanged;
        float finish;
        bool active;
        int enableResult, result, restore;

        internal static void CheckExtensions()
        {
            var list = OpenXRRuntime.GetAvailableExtensions();
            string Has(string name) => list.Length==0 ? "未知" : Array.IndexOf(list,name)>=0 ? "有" : "无";
            extensions = $"XR_META_environment_depth {Has("XR_META_environment_depth")}  " +
                $"XR_PICO_light_estimation {Has("XR_PICO_light_estimation")}";
            Debug.Log($"[PicoColourProbe] {SystemInfo.deviceModel} available={list.Length} {extensions}");
        }

        internal static void Attach(RectTransform root, CatalogAppearance style, TMP_Text status)
        {
            using var build = new AndroidJavaClass("android.os.Build");
            if (build.GetStatic<string>("MODEL") != "B3110") return;
            var probe = root.gameObject.AddComponent<PicoColourProbe>();
            probe.feedback = status;
            Button Control(string title,float x,float w,Action click)
            {
                var button = CatalogWidgets.PillButton(root,title,click,style,false,false,18f);
                var rect = (RectTransform)button.transform;
                rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(.5f,.5f);
                rect.anchoredPosition = new Vector2(x,140f);
                rect.sizeDelta = new Vector2(w,62f);
                return button;
            }
            probe.run = Control("单测色温",-138f,284f,probe.StartProbe);
            probe.changed = Control("有变色",-148f,264f,() => probe.Report(true));
            probe.unchanged = Control("无变色",144f,264f,() => probe.Report(false));
            probe.changed.gameObject.SetActive(false);
            probe.unchanged.gameObject.SetActive(false);
        }

        void StartProbe()
        {
            if (active) return;
            if (!OVRManager.CanSubmitLayers || !OVRManager.IsInsightPassthroughInitialized() ||
                VirtualEnvironmentManager.IsVirtualEnvironmentEffectivelyVisible || PicoRoomFeature.HasTint)
            {
                feedback.text = "请回到透视空间，等实景显示后重试。";
                return;
            }
            if (string.IsNullOrEmpty(extensions)) CheckExtensions();
            run.interactable = false;
            enableResult = PXR_MixedReality.EnableVideoSeeThroughEffect(true);
            active = true;
            finish = Time.realtimeSinceStartup+5;
            result = PXR_MixedReality.SetVideoSeeThroughEffect(PxrLayerEffect.Colortemp,50f,0f);
            feedback.text = $"观察白墙，5 秒后自动还原。色温返回 {result}   {extensions}";
            Debug.Log($"[PicoColourProbe] enable={enableResult} Colortemp(50,0)={result} {extensions}");
        }

        void Update()
        {
            if (active && (Time.realtimeSinceStartup>=finish || !OVRManager.CanSubmitLayers)) Finish();
        }

        void OnDisable() { if (active) Finish(); }

        void Finish()
        {
            active = false;
            restore = PXR_MixedReality.EnableVideoSeeThroughEffect(false);
            Debug.Log($"[PicoColourProbe] disable={restore} observed=unreported");
            run.gameObject.SetActive(false);
            changed.gameObject.SetActive(true);
            unchanged.gameObject.SetActive(true);
            feedback.text = $"实景刚才变色了吗？色温返回 {result}，关闭返回 {restore}   {extensions}";
        }

        void Report(bool visible)
        {
            string observation = visible ? "有变色" : "无变色";
            Debug.Log($"[PicoColourProbe] enable={enableResult} Colortemp={result} disable={restore} observed={observation} {extensions}");
            feedback.text = $"色温返回 {result}，关闭返回 {restore}，肉眼{observation}   {extensions}";
            changed.gameObject.SetActive(false);
            unchanged.gameObject.SetActive(false);
            run.gameObject.SetActive(true);
            run.interactable = true;
        }
    }
}
#endif
