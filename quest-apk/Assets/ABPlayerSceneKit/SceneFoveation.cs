namespace ABPlayer.SceneKit
{
    /// <summary>
    /// Optional per-scene Fixed Foveated Rendering (FFR) policy declared in a scene
    /// descriptor, creator manifest, or tuning.json override.
    /// Zero (Default) preserves backward compatibility with existing scenes and delegates
    /// to the host default (static Medium on Quest).
    /// </summary>
    public enum SceneFoveation
    {
        Default = 0,
        Off = 1,
        Low = 2,
        Medium = 3,
        High = 4,
        LowDynamic = 5,
        MediumDynamic = 6,
        HighDynamic = 7,
    }
}
