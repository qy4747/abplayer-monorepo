#if ABPLAYER_PICO
using UnityEngine;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    // Draw in the normal stereo scene like the hand ray, without allocating a compositor layer.
    internal sealed class PicoReactionFlight : MonoBehaviour
    {
        VideoPlayerManager manager;
        RectTransform target;
        Vector3 start;
        DouyinGlyph glyph;
        readonly DouyinGlyph[] sparks = new DouyinGlyph[6];
        float began;
        int part;
        Color tint;

        internal static void Launch(VideoPlayerManager manager, Vector3 tip, RectTransform target, bool collect)
        {
            var root = new GameObject("Gesture reaction", typeof(RectTransform), typeof(Canvas));
            var canvas = root.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 90;
            var flight = root.AddComponent<PicoReactionFlight>();
            flight.manager = manager;
            flight.part = manager.PlaybackPartGeneration;
            flight.target = target;
            flight.start = tip;
            flight.began = Time.unscaledTime;
            flight.tint = collect ? new Color(1f, .76f, .12f) : new Color(1f, .09f, .25f);
            DouyinGlyph Shape(bool star)
            {
                var shape = Rect(root.transform, star ? "Star" : "Heart").gameObject.AddComponent<DouyinGlyph>();
                shape.Star = star;
                shape.raycastTarget = false;
                return shape;
            }
            flight.glyph = Shape(collect);
            for (int i = 0; i < flight.sparks.Length; i++) flight.sparks[i] = Shape(true);
            flight.LateUpdate();
        }

        void LateUpdate()
        {
            float age = Time.unscaledTime - began;
            var eye = ScreenCurvature.ResolveEyeTransform();
            if (age >= .82f || !eye || !manager || manager.PlaybackPartGeneration != part || !manager.HasCurrentFrame ||
                manager.IsSwitching || PlayerApp.GetViewModel()?.SettingsOverlayOpen.Value == true)
            {
                gameObject.SetActive(false);
                Destroy(gameObject);
                return;
            }
            var screen = Relighted.GetScreenTransform();
            var end = target && target.gameObject.activeInHierarchy ? target.TransformPoint(target.rect.center) :
                screen && screen.gameObject.activeInHierarchy ? screen.TransformPoint(new Vector3(.39f, .36f, 0)) :
                eye.TransformPoint(new Vector3(.44f, .36f, 1.85f));
            float travel = Mathf.SmoothStep(0, 1, age / .56f);
            float land = Mathf.Clamp01((age - .56f) / .26f);
            var from = start - eye.position;
            var to = end - eye.position;
            var arc = Vector3.Slerp(from.normalized, to.normalized, travel) + eye.up * (.48f * travel * (1 - travel));
            float distance = Mathf.Lerp(from.magnitude, to.magnitude, travel) * .96f;
            var point = eye.position + arc.normalized * distance;
            transform.SetPositionAndRotation(point, PlaceOnStart.FacingRotation(eye, point));
            transform.localScale = Vector3.one * (.00052f * distance);
            float size = Mathf.Lerp(25, 92, Mathf.SmoothStep(0, 1, age / .14f)) - 46 * travel;
            glyph.rectTransform.sizeDelta = Vector2.one * (size + 19 * Mathf.Sin(land * Mathf.PI));
            glyph.rectTransform.localRotation = Quaternion.Euler(0, 0, (glyph.Star ? 72 : -14) * (1 - travel));
            glyph.color = new Color(tint.r, tint.g, tint.b, 1 - land * land);
            for (int i = 0; i < sparks.Length; i++)
            {
                float a = i * Mathf.PI / 3 + .35f;
                var spark = sparks[i];
                spark.rectTransform.anchoredPosition = new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * (28 + 57 * land);
                spark.rectTransform.sizeDelta = Vector2.one * ((i % 2 == 0 ? 19 : 12) * Mathf.Sin(land * Mathf.PI));
                spark.color = Color.Lerp(tint, Color.white, i % 2 == 0 ? .32f : .82f);
            }
        }
    }
}
#endif
