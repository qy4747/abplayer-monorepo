using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// Thin facade over the unified main-panel Lounge (CatalogHomeView), LoungeComicReader,
    /// and LoungeAudioController so InputDetector, VirtualEnvironmentManager, and verification
    /// stay cleanly decoupled.
    /// </summary>
    internal static class LoungeHost
    {
        internal static bool Busy => false; // Lounge browse now lives directly inside the main panel.
        internal static bool IsReadingComic => CatalogHomeView.Instance && CatalogHomeView.Instance.IsComicReaderOpen;
        internal static bool IsPlayingAudio => LoungeAudioController.IsPlayingAudioNow;

        internal static void Enter(CatalogHomeView home)
        {
            if (home) home.Navigate(CatalogHomeView.LoungeSourceId);
        }

        internal static void Back()
        {
            var home = CatalogHomeView.Instance;
            if (home && home.IsComicReaderOpen) home.CloseComicReader(true);
        }

        internal static void Exit()
        {
            var home = CatalogHomeView.Instance;
            if (home && home.IsComicReaderOpen) home.CloseComicReader(true);
        }

        internal static void HandleThumbstick(Vector2 left, Vector2 right, bool modifierHeld, float dt)
        {
            var home = CatalogHomeView.Instance;
            if (home && home.IsComicReaderOpen)
                home.ComicReader?.HandleThumbstick(left, right, modifierHeld, dt);
        }
    }
}
