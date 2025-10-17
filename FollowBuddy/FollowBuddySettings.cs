using GameHelper.Plugin;

public sealed class FollowBuddySettings : IPSettings
{
    public bool FollowActive = false;

    // Follow behavior
    public float FollowDistance = 10f; // in PoE pixel-grid cells
    public int AvoidanceRadius = 8;  // hazard radius (in pixel-grid)
    public bool RequireLargeMapVisible = true;

    // PathFinder
    public int PathGridSize = 8;

    // Keyboard cadence
    public int KeyRepeatMs = 70;
    public int KeyJitterMs = 10;

    // Toggle hotkey
    public int ToggleKeyVK = 0x75;     // F6 default

    // Debug
    public bool ShowDebugPath = true;

    // Window (floating UI) control + persisted position
    public bool ShowWindow = true;
    public float WindowPosX = 30f;
    public float WindowPosY = 180f;

    // UX/debug message
    public string StatusMessage = "";
}
