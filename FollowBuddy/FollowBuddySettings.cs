using GameHelper.Plugin;

public sealed class FollowBuddySettings : IPSettings
{
    // Floating window visibility
    public bool EnableWindow = true;

    // Follow toggle & hotkey
    public bool FollowActive = false;
    public int ToggleKeyVK = 0x75;     // F6 default

    // Follow behavior
    public float FollowDistance = 10f;     // pixel-grid cells
    public float StopRadiusMult = 0.6f;    // × GridSize

    public int AvoidanceRadius = 8;
    public bool RequireLargeMapVisible = true;

    // Pathfinder
    public int PathGridSize = 8;

    // Input cadence
    public int KeyRepeatMs = 70;
    public int KeyJitterMs = 10;

    // Debug/perf
    public bool ShowDebugPath = true;
    public bool SmoothDebugPath = true;
    public bool ShowPerfOverlay = false;
    public bool PreviewOnly = false;

    // UX/debug message
    public string StatusMessage = "";
}
