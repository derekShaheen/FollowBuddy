// FollowBuddy/FollowBuddy.cs
// Gamehelper2 plugin: follow a selected party member using PathFinder (coarse grid),
// drive movement via W/A/S/D with randomized cadence, avoid monsters, movable UI.
// ALWAYS computes/draws debug path if ShowDebugPath is ON (even when FollowActive is OFF).
// Up/Down is hardcoded inverted (Y-down).
// Robust area-change detection that only rebuilds when valid metadata actually changes.
// Adds: stop-near-destination, stuck detection + unstick wiggle, show/hide movable window.
// NEW: persist selected follow target across area changes with a grace period to re-detect them.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using Coroutine;
using GameHelper;
using GameHelper.CoroutineEvents;
using GameHelper.Plugin;
using GameHelper.RemoteEnums;
using GameHelper.RemoteEnums.Entity;
using GameHelper.RemoteObjects;                    // Entity
using GameHelper.RemoteObjects.Components;
using GameHelper.RemoteObjects.States.InGameStateObjects;
using GameHelper.Utils;
using ImGuiNET;
using Newtonsoft.Json;
using FollowBuddy.Pathing;
using GameOffsets.Natives; // StdTuple3D<float>

namespace FollowBuddy
{
    public sealed class FollowBuddy : PCore<FollowBuddySettings>
    {
        private ActiveCoroutine followLoop;
        private PathFinder pathfinder;

        // UI state (persisted in settings)
        private Vector2 floatingPos;
        private bool posSet;
        private string selectedName = string.Empty;
        // Window positioning control
        private bool _applyNextPos = true;     // set initial position once
        private bool _prevShowWindow = false;  // track toggle edge

        // Keyboard cadence
        private DateTime nextInputUtc = DateTime.MinValue;
        private readonly Random rng = new Random();

        // Held keys
        private readonly HashSet<ushort> heldScancodes = new();

        // Monster hazard (pixel-grid)
        private readonly HashSet<(int x, int y)> hazard = new();

        // Debug path (pixel-grid)
        private readonly List<Vector2> _debugPathPix = new();
        private Vector2 _debugDrivePix = Vector2.Zero;

        // Hotkey edge
        private bool prevToggleDown = false;

        // Area-change fingerprint (only rebuild when these VALID values change)
        private string _lastAreaId = "";
        private int _lastBytesPerRow = -1;
        private int _lastWalkableLen = -1;
        private int _lastGridSizeUsed = -1;

        // --- Stuck detection / unstick ---
        private Vector2 _sampleLastPix = Vector2.Zero;
        private DateTime _sampleNextCheckUtc = DateTime.MinValue;
        private int _stuckTicks = 0;             // consecutive "no move" samples while trying to move
        private bool _unstickActive = false;
        private DateTime _unstickUntilUtc = DateTime.MinValue;
        private DateTime _unstickPhaseSwapUtc = DateTime.MinValue;
        private (bool W, bool A, bool S, bool D) _unstickPhase1, _unstickPhase2;

        // Persist follow target across area changes
        private DateTime _graceUntilUtc = DateTime.MinValue; // while waiting for same-named player to appear

        // Config paths
        private string ConfigDir => Path.Combine(this.DllDirectory, "config");
        private string ConfigPath => Path.Combine(ConfigDir, "followbuddy.json");

        public override void OnEnable(bool isGameOpened)
        {
            try
            {
                Directory.CreateDirectory(ConfigDir);
                if (File.Exists(ConfigPath))
                {
                    var json = File.ReadAllText(ConfigPath);
                    var loaded = JsonConvert.DeserializeObject<FollowBuddySettings>(json);
                    if (loaded != null) this.Settings = loaded;
                }
            }
            catch { /* ignore */ }

            // Initialize window position from settings
            floatingPos = new Vector2(Settings.WindowPosX, Settings.WindowPosY);
            if (floatingPos == Vector2.Zero)
                floatingPos = new Vector2(30, 180);

            followLoop = CoroutineHandler.Start(FollowLoop());
        }

        public override void OnDisable()
        {
            followLoop?.Cancel();
            followLoop = null;

            ReleaseAllHeldKeys();

            pathfinder = null;
            hazard.Clear();
            _debugPathPix.Clear();
            _debugDrivePix = Vector2.Zero;

            _lastAreaId = "";
            _lastBytesPerRow = -1;
            _lastWalkableLen = -1;
            _lastGridSizeUsed = -1;

            _unstickActive = false;
            _stuckTicks = 0;
            _graceUntilUtc = DateTime.MinValue;
        }

        public override void DrawSettings()
        {
            ImGui.TextDisabled("FollowBuddy Settings");

            ImGui.Checkbox("Follow Active (default on load)", ref Settings.FollowActive);

            int vk = Settings.ToggleKeyVK;
            if (ImGui.BeginCombo("Toggle Hotkey", $"VK 0x{vk:X2}"))
            {
                int[] fkeys = { 0x70, 0x71, 0x72, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7A, 0x7B }; // F1..F12
                foreach (var k in fkeys)
                {
                    bool sel = (k == vk);
                    if (ImGui.Selectable($"F{k - 0x6F}", sel)) Settings.ToggleKeyVK = k;
                    if (sel) ImGui.SetItemDefaultFocus();
                }
                ImGui.EndCombo();
            }
            ImGuiHelper.ToolTip("Edge-triggered with GetAsyncKeyState; default F6 (VK_F6=0x75).");

            ImGui.SliderFloat("Follow Distance (grid)", ref Settings.FollowDistance, 3f, 40f);
            ImGui.SliderInt("Avoid Monsters Radius", ref Settings.AvoidanceRadius, 0, 18);
            ImGui.Checkbox("Require Large Map Visible (for movement only)", ref Settings.RequireLargeMapVisible);
            ImGui.SliderInt("Path Grid Size (cells)", ref Settings.PathGridSize, 4, 24);
            ImGuiHelper.ToolTip("Coarser grid builds faster but less precise. 8–12 is a good default.");

            ImGui.SliderInt("Key Refresh (ms)", ref Settings.KeyRepeatMs, 30, 200);
            ImGui.SliderInt("Key Jitter (±ms)", ref Settings.KeyJitterMs, 0, 25);

            ImGui.Separator();
            ImGui.Checkbox("Show Debug Path (always compute/draw)", ref Settings.ShowDebugPath);

            ImGui.Separator();
            ImGui.Checkbox("Show FollowBuddy Window", ref Settings.ShowWindow);

            ImGui.Separator();
            if (ImGui.Button("Save Settings Now"))
                SaveSettings();

            if (!string.IsNullOrEmpty(Settings.StatusMessage))
            {
                ImGui.SameLine();
                ImGui.TextColored(new Vector4(1f, 0.9f, 0.3f, 1f), Settings.StatusMessage);
            }
        }

        public override void SaveSettings()
        {
            try
            {
                Directory.CreateDirectory(ConfigDir);
                var json = JsonConvert.SerializeObject(this.Settings, Formatting.Indented);
                File.WriteAllText(ConfigPath, json);
            }
            catch (Exception ex)
            {
                Settings.StatusMessage = $"Save failed: {ex.Message}";
            }
        }

        public override void DrawUI()
        {
            if (Core.States.GameCurrentState is not (GameStateTypes.InGameState or GameStateTypes.EscapeState))
                return;

            HandleToggleHotkey();

            // Track ShowWindow toggle edge so we re-apply saved pos when it turns on
            if (Settings.ShowWindow != _prevShowWindow)
            {
                if (Settings.ShowWindow) _applyNextPos = true;
                _prevShowWindow = Settings.ShowWindow;
            }

            if (Settings.ShowWindow)
            {
                // Only apply the saved position once (don’t fight the user’s drag)
                if (_applyNextPos)
                {
                    ImGui.SetNextWindowPos(floatingPos, ImGuiCond.Once);
                    _applyNextPos = false;
                }

                ImGui.SetNextWindowBgAlpha(0.85f);
                if (ImGui.Begin("Follow Buddy", ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse))
                {
                    // If the user drags the window, record the new position immediately
                    var cur = ImGui.GetWindowPos();
                    if (cur != floatingPos)
                    {
                        floatingPos = cur;
                        Settings.WindowPosX = floatingPos.X;
                        Settings.WindowPosY = floatingPos.Y;
                        posSet = true; // optional legacy flag, safe to keep
                    }

                    // ... (rest of your window contents stay the same)
                    var partyNames = GetPartyNames(excludeSelf: true);
                    if (partyNames.Count == 0)
                    {
                        ImGui.TextDisabled("No party members detected.");
                    }
                    else
                    {
                        if (string.IsNullOrWhiteSpace(selectedName))
                            selectedName = partyNames[0];

                        string shown = partyNames.Contains(selectedName, StringComparer.OrdinalIgnoreCase)
                            ? selectedName
                            : partyNames[0];

                        if (ImGui.BeginCombo("Party Member", shown))
                        {
                            foreach (var nm in partyNames)
                            {
                                bool isSel = nm.Equals(selectedName, StringComparison.OrdinalIgnoreCase);
                                if (ImGui.Selectable(nm, isSel)) selectedName = nm;
                                if (isSel) ImGui.SetItemDefaultFocus();
                            }
                            ImGui.EndCombo();
                        }
                    }

                    ImGui.SliderFloat("Follow Distance (grid)", ref Settings.FollowDistance, 3f, 40f);
                    ImGui.SliderInt("Avoid Monsters Radius", ref Settings.AvoidanceRadius, 0, 18);
                    ImGui.Checkbox("Require Large Map Visible (for movement only)", ref Settings.RequireLargeMapVisible);
                    ImGui.SliderInt("Path Grid Size (cells)", ref Settings.PathGridSize, 4, 24);
                    ImGui.SliderInt("Key Refresh (ms)", ref Settings.KeyRepeatMs, 30, 200);
                    ImGui.SliderInt("Key Jitter (±ms)", ref Settings.KeyJitterMs, 0, 25);
                    ImGui.Checkbox("Show Debug Path (always compute/draw)", ref Settings.ShowDebugPath);

                    ImGui.Separator();
                    ImGui.Checkbox("Follow Active", ref Settings.FollowActive);
                }
                ImGui.End();
            }

            // --- Draw Debug Path Overlay (independent of FollowActive) ---
            if (Settings.ShowDebugPath && _debugPathPix.Count > 1)
            {
                try
                {
                    var ig = Core.States.InGameStateObject;
                    var area = ig.CurrentAreaInstance;
                    var player = area.Player;

                    if (player.TryGetComponent<Render>(out var pRender))
                    {
                        float z = pRender.WorldPosition.Z; // use player's current Z for projection
                        float w2g = area.WorldToGridConvertor;
                        var dl = ImGui.GetBackgroundDrawList();

                        uint lineColor = ImGui.ColorConvertFloat4ToU32(new Vector4(0.0f, 0.9f, 1.0f, 0.9f));
                        uint nodeColor = ImGui.ColorConvertFloat4ToU32(new Vector4(1.0f, 1.0f, 0.0f, 0.90f));
                        uint driveColor = ImGui.ColorConvertFloat4ToU32(new Vector4(1.0f, 0.4f, 0.2f, 0.95f));

                        Vector2 ToScreen(Vector2 pix)
                        {
                            var wp = new StdTuple3D<float> { X = pix.X * w2g, Y = pix.Y * w2g, Z = z };
                            var sp = ig.CurrentWorldInstance.WorldToScreen(wp, z);
                            return new Vector2(sp.X, sp.Y);
                        }

                        var prev = ToScreen(_debugPathPix[0]);
                        for (int i = 1; i < _debugPathPix.Count; i++)
                        {
                            var cur = ToScreen(_debugPathPix[i]);
                            dl.AddLine(prev, cur, lineColor, 2.0f);
                            prev = cur;
                        }

                        for (int i = 0; i < _debugPathPix.Count; i += Math.Max(1, _debugPathPix.Count / 30))
                        {
                            var p = ToScreen(_debugPathPix[i]);
                            dl.AddCircleFilled(p, 3.0f, nodeColor);
                        }

                        if (_debugDrivePix != Vector2.Zero)
                        {
                            var dp = ToScreen(_debugDrivePix);
                            dl.AddCircleFilled(dp, 6.0f, driveColor);
                            dl.AddCircle(dp, 8.0f, driveColor, 16, 2.0f);
                        }
                    }
                }
                catch { /* ignore drawing errors */ }
            }
        }

        private IEnumerator<Wait> FollowLoop()
        {
            while (true)
            {
                yield return new Wait(0.05f); // ~20 Hz

                try
                {
                    // Must be in-game to read entities/positions
                    if (Core.States.GameCurrentState is not (GameStateTypes.InGameState or GameStateTypes.EscapeState))
                    {
                        ReleaseAllHeldKeys();
                        _debugDrivePix = Vector2.Zero;
                        continue;
                    }

                    var ig = Core.States.InGameStateObject;
                    var area = ig.CurrentAreaInstance;
                    var world = ig.CurrentWorldInstance;

                    // --- robust & SAFE area-change detection ---
                    string areaId = world?.AreaDetails?.Id;
                    int bytesPerRow = area?.TerrainMetadata.BytesPerRow ?? -1;
                    int walkLen = area?.GridWalkableData?.Length ?? -1;

                    bool haveValidFingerprint = !string.IsNullOrEmpty(areaId) && bytesPerRow > 0 && walkLen > 0;
                    bool gridSizeChanged = _lastGridSizeUsed != Settings.PathGridSize;

                    if ((haveValidFingerprint && (areaId != _lastAreaId || bytesPerRow != _lastBytesPerRow || walkLen != _lastWalkableLen))
                        || pathfinder == null || gridSizeChanged)
                    {
                        pathfinder = new PathFinder(area, Math.Max(4, Settings.PathGridSize));
                        if (haveValidFingerprint)
                        {
                            _lastAreaId = areaId;
                            _lastBytesPerRow = bytesPerRow;
                            _lastWalkableLen = walkLen;
                        }
                        _lastGridSizeUsed = Settings.PathGridSize;

                        // Reset motion diagnostics
                        _stuckTicks = 0;
                        _unstickActive = false;
                        _debugDrivePix = Vector2.Zero;
                        _sampleLastPix = Vector2.Zero; // force re-sample

                        // Start grace period to rediscover the SAME player by name in the new area.
                        if (!string.IsNullOrWhiteSpace(selectedName))
                            _graceUntilUtc = DateTime.UtcNow.AddSeconds(6); // grace window
                        else
                            _graceUntilUtc = DateTime.MinValue;
                    }

                    // Compute path / draw even if movement is off or large map is hidden.
                    var targetEntity = FindPartyMemberByName(selectedName);

                    // If we don't see the target yet but we just changed areas, keep waiting silently.
                    if (!area.Player.TryGetComponent<Render>(out var selfRender) ||
                        targetEntity is null ||
                        !targetEntity.TryGetComponent<Render>(out var tgtRender))
                    {
                        ReleaseAllHeldKeys();

                        if (!string.IsNullOrWhiteSpace(selectedName) && DateTime.UtcNow <= _graceUntilUtc)
                        {
                            Settings.StatusMessage = $"Waiting for {selectedName} to appear...";
                            // Keep previous debug path on screen; skip recalculation until the target appears.
                            continue;
                        }

                        Settings.StatusMessage = "Select a party member";
                        _debugPathPix.Clear();
                        _debugDrivePix = Vector2.Zero;
                        continue;
                    }

                    // Once target is present, end grace period.
                    _graceUntilUtc = DateTime.MinValue;

                    // Build hazard (reserved for future avoidance logic)
                    BuildHazard(area, Settings.AvoidanceRadius);

                    // Pixel-grid positions (explicit ints)
                    var selfPix = new Vector2((int)selfRender.GridPosition.X, (int)selfRender.GridPosition.Y);
                    var tgtPix = new Vector2((int)tgtRender.GridPosition.X, (int)tgtRender.GridPosition.Y);

                    // trailing point behind target
                    var v = selfPix - tgtPix;
                    if (v.LengthSquared() < 1e-6f) v = new Vector2(1, 0);
                    else v = Vector2.Normalize(v);

                    var desiredPix = tgtPix + v * Settings.FollowDistance;

                    var startTile = pathfinder.PoeGridPosToPathGridPos(selfPix);
                    var targetTile = pathfinder.PoeGridPosToPathGridPos(desiredPix);

                    var snappedTile = pathfinder.FindNearestWalkable(targetTile, maxRadius: 2) ?? targetTile;

                    // Build/ensure distance field for target
                    foreach (var _ in pathfinder.RunFirstScan(startTile, snappedTile)) { /* build to completion */ }

                    var tilePath = pathfinder.FindPath(startTile, snappedTile, startWalkable: true);
                    if (tilePath == null || tilePath.Count == 0)
                    {
                        ReleaseAllHeldKeys();
                        Settings.StatusMessage = "No path";
                        _debugPathPix.Clear();
                        _debugDrivePix = Vector2.Zero;
                        continue;
                    }

                    // Convert to pixel-grid for overlay
                    _debugPathPix.Clear();
                    foreach (var t in tilePath)
                        _debugPathPix.Add(new Vector2(t.X * pathfinder.GridSize, t.Y * pathfinder.GridSize));

                    // --- Stop near destination (hold position) ---
                    float cell = pathfinder.GridSize;
                    float stopRadiusPix = MathF.Max(2f, cell * 0.8f);
                    float distToDesired = Vector2.Distance(selfPix, desiredPix);
                    if (distToDesired <= stopRadiusPix)
                    {
                        ReleaseAllHeldKeys();
                        Settings.StatusMessage = $"Holding near target";
                        _debugDrivePix = desiredPix;
                        continue;
                    }

                    // Compute next drive node center
                    Vector2 TileCenter(FBVector2i t) => new Vector2((t.X + 0.5f) * cell, (t.Y + 0.5f) * cell);

                    int nextIdx = 0;
                    while (nextIdx < tilePath.Count)
                    {
                        var center = TileCenter(tilePath[nextIdx]);
                        if (Vector2.Distance(selfPix, center) <= cell * 0.45f) nextIdx++;
                        else break;
                    }

                    if (nextIdx >= tilePath.Count)
                    {
                        ReleaseAllHeldKeys();
                        Settings.StatusMessage = "Reached path end";
                        _debugDrivePix = Vector2.Zero;
                        continue;
                    }

                    var nextCenterPix = TileCenter(tilePath[nextIdx]);
                    _debugDrivePix = nextCenterPix;

                    // --- Movement (WASD) — gated only by FollowActive, Foreground, and LargeMap if required ---
                    bool shouldDrive = Settings.FollowActive && Core.Process.Foreground;
                    if (Settings.RequireLargeMapVisible && !ig.GameUi.LargeMap.IsVisible)
                        shouldDrive = false;

                    if (!shouldDrive)
                    {
                        ReleaseAllHeldKeys();
                        Settings.StatusMessage = Settings.FollowActive ? "Open Large Map (TAB)" : "Follow: OFF (showing path)";
                        continue;
                    }

                    // Hardcoded inverted Y (screen Y grows downward)
                    float eps = MathF.Max(1f, cell * 0.15f);

                    bool wantW = nextCenterPix.Y > selfPix.Y + eps; // inverted
                    bool wantS = nextCenterPix.Y < selfPix.Y - eps; // inverted
                    bool wantA = nextCenterPix.X < selfPix.X - eps;
                    bool wantD = nextCenterPix.X > selfPix.X + eps;

                    // --- Stuck detection (sample every ~350ms) ---
                    DateTime now = DateTime.UtcNow;
                    if (_sampleNextCheckUtc == DateTime.MinValue)
                    {
                        _sampleLastPix = selfPix;
                        _sampleNextCheckUtc = now.AddMilliseconds(350);
                    }
                    else if (now >= _sampleNextCheckUtc)
                    {
                        float moved = Vector2.Distance(selfPix, _sampleLastPix);
                        bool tryingToMove = wantW || wantA || wantS || wantD || _unstickActive;
                        float minProgress = MathF.Max(1f, cell * 0.15f);

                        if (tryingToMove && moved < minProgress)
                            _stuckTicks++;
                        else
                            _stuckTicks = 0;

                        _sampleLastPix = selfPix;
                        _sampleNextCheckUtc = now.AddMilliseconds(350);
                    }

                    // Trigger unstick if stuck
                    if (!_unstickActive && _stuckTicks >= 3) // ~1s of no movement while trying
                        BeginUnstick(now);

                    // If unstick active, override desired keys with a wiggle pattern
                    if (_unstickActive)
                    {
                        var phase = now < _unstickPhaseSwapUtc ? _unstickPhase1 : _unstickPhase2;
                        wantW = phase.W; wantA = phase.A; wantS = phase.S; wantD = phase.D;

                        if (now >= _unstickUntilUtc)
                        {
                            _unstickActive = false;
                            _stuckTicks = 0;
                            ReleaseAllHeldKeys();
                        }
                    }

                    if (now >= nextInputUtc)
                    {
                        // Release undesired keys first
                        MaybeKeyUp(!wantW, SC_W);
                        MaybeKeyUp(!wantA, SC_A);
                        MaybeKeyUp(!wantS, SC_S);
                        MaybeKeyUp(!wantD, SC_D);

                        // Press desired keys (allow diagonals)
                        MaybeKeyDown(wantW, SC_W);
                        MaybeKeyDown(wantA, SC_A);
                        MaybeKeyDown(wantS, SC_S);
                        MaybeKeyDown(wantD, SC_D);

                        int jitter = Settings.KeyJitterMs > 0
                            ? rng.Next(-Settings.KeyJitterMs, Settings.KeyJitterMs + 1)
                            : 0;
                        int delay = Math.Max(1, Settings.KeyRepeatMs + jitter);
                        nextInputUtc = now.AddMilliseconds(delay);
                    }

                    Settings.StatusMessage = _unstickActive
                        ? $"Unsticking..."
                        : $"Following {selectedName} (WASD)";
                }
                catch (Exception ex)
                {
                    ReleaseAllHeldKeys();
                    Settings.StatusMessage = $"Error: {ex.Message}";
                    _debugPathPix.Clear(); _debugDrivePix = Vector2.Zero;
                    _unstickActive = false; _stuckTicks = 0;
                    _graceUntilUtc = DateTime.MinValue;
                }
            }
        }

        private void BeginUnstick(DateTime now)
        {
            _unstickActive = true;

            // Create two phases: e.g., W+A then W+D (remember inverted-Y logic already handled by wantW/S usage)
            // Randomize to avoid predictable patterns.
            bool up = rng.NextDouble() < 0.6; // prefer moving "forward"
            bool leftFirst = rng.NextDouble() < 0.5;

            if (up)
            {
                _unstickPhase1 = leftFirst ? (W: true, A: true, S: false, D: false) : (W: true, A: false, S: false, D: true);
                _unstickPhase2 = leftFirst ? (W: true, A: false, S: false, D: true) : (W: true, A: true, S: false, D: false);
            }
            else
            {
                _unstickPhase1 = leftFirst ? (W: false, A: true, S: true, D: false) : (W: false, A: false, S: true, D: true);
                _unstickPhase2 = leftFirst ? (W: false, A: false, S: true, D: true) : (W: false, A: true, S: true, D: false);
            }

            int durMs = rng.Next(800, 1400);      // duration
            _unstickUntilUtc = now.AddMilliseconds(durMs);
            _unstickPhaseSwapUtc = now.AddMilliseconds(durMs / 2);

            // Reset sample window so we don't instantly declare stuck again
            _sampleLastPix = Vector2.Zero;
            _sampleNextCheckUtc = now.AddMilliseconds(350);
            _stuckTicks = 0;
        }

        // --- Party helpers ---

        private List<string> GetPartyNames(bool excludeSelf)
        {
            var names = new List<string>();
            var area = Core.States.InGameStateObject.CurrentAreaInstance;

            string selfName = null;
            if (area.Player.TryGetComponent<Player>(out var selfP)) selfName = selfP.Name;

            foreach (var kv in area.AwakeEntities)
            {
                var e = kv.Value;
                if (e.EntityType != EntityTypes.Player) continue;
                if (!e.TryGetComponent<Player>(out var pc)) continue;
                if (excludeSelf && pc.Name == selfName) continue;
                if (e.EntitySubtype == EntitySubtypes.PlayerOther && !string.IsNullOrWhiteSpace(pc.Name))
                    names.Add(pc.Name);
            }

            names.Sort(StringComparer.OrdinalIgnoreCase);
            // IMPORTANT: Do NOT override selectedName if it isn't present yet (area change grace).
            // Only auto-select when nothing is selected.
            if (string.IsNullOrWhiteSpace(selectedName) && names.Count > 0)
                selectedName = names[0];

            return names;
        }

        private Entity FindPartyMemberByName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var area = Core.States.InGameStateObject.CurrentAreaInstance;

            foreach (var kv in area.AwakeEntities)
            {
                var e = kv.Value;
                if (e.EntityType != EntityTypes.Player || e.EntitySubtype != EntitySubtypes.PlayerOther) continue;
                if (e.TryGetComponent<Player>(out var pc) && pc.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    return e;
            }
            return null;
        }

        // --- Hazard (monster avoidance) ---

        private void BuildHazard(AreaInstance area, int radius)
        {
            hazard.Clear();
            if (radius <= 0) return;

            foreach (var kv in area.AwakeEntities)
            {
                var e = kv.Value;
                if (e.EntityType != EntityTypes.Monster) continue;
                if (!e.TryGetComponent<Render>(out var r)) continue;

                int cx = (int)r.GridPosition.X;
                int cy = (int)r.GridPosition.Y;
                int r2 = radius * radius;

                for (int y = cy - radius; y <= cy + radius; y++)
                {
                    for (int x = cx - radius; x <= cx + radius; x++)
                    {
                        int dx = x - cx, dy = y - cy;
                        if (dx * dx + dy * dy <= r2)
                            hazard.Add((x, y));
                    }
                }
            }
        }

        // --- Hotkey toggle ---

        private void HandleToggleHotkey()
        {
            short state = GetAsyncKeyState(Settings.ToggleKeyVK);
            bool isDown = (state & 0x8000) != 0;
            if (isDown && !prevToggleDown)
            {
                Settings.FollowActive = !Settings.FollowActive;
                Settings.StatusMessage = Settings.FollowActive ? "Follow: ON" : "Follow: OFF";
                if (!Settings.FollowActive) { ReleaseAllHeldKeys(); _debugDrivePix = Vector2.Zero; }
                nextInputUtc = DateTime.UtcNow.AddMilliseconds(Math.Max(1, Settings.KeyRepeatMs));
            }
            prevToggleDown = isDown;
        }

        private void ReleaseAllHeldKeys()
        {
            if (heldScancodes.Count == 0) return;
            foreach (var sc in heldScancodes.ToArray())
                KeyUpSc(sc);
            heldScancodes.Clear();
        }

        private void MaybeKeyDown(bool want, ushort sc)
        {
            if (!want) return;
            if (heldScancodes.Contains(sc)) return;
            KeyDownSc(sc);
            heldScancodes.Add(sc);
        }

        private void MaybeKeyUp(bool release, ushort sc)
        {
            if (!release) return;
            if (!heldScancodes.Contains(sc)) return;
            KeyUpSc(sc);
            heldScancodes.Remove(sc);
        }

        // --- Win32 input (keyboard via scan codes) ---

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type; // 1 = INPUT_KEYBOARD
            public InputUnion U;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        private const uint INPUT_KEYBOARD = 1;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const uint KEYEVENTF_SCANCODE = 0x0008;

        // Scan codes for WASD
        private const ushort SC_W = 0x11;
        private const ushort SC_A = 0x1E;
        private const ushort SC_S = 0x1F;
        private const ushort SC_D = 0x20;

        private void KeyDownSc(ushort sc)
        {
            var inp = new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = 0,
                        wScan = sc,
                        dwFlags = KEYEVENTF_SCANCODE
                    }
                }
            };
            SendInput(1, new[] { inp }, Marshal.SizeOf<INPUT>());
        }

        private void KeyUpSc(ushort sc)
        {
            var inp = new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = 0,
                        wScan = sc,
                        dwFlags = KEYEVENTF_SCANCODE | KEYEVENTF_KEYUP
                    }
                }
            };
            SendInput(1, new[] { inp }, Marshal.SizeOf<INPUT>());
        }
    }
}
