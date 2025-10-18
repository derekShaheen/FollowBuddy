// FollowBuddy/FollowBuddy.cs
// Pathing via coarse A* grid; WASD driving with hard-inverted Y mapping.
// ALWAYS draws path when ShowDebugPath is true (even if FollowActive is false).
// Fixes:
//  - DrawSettings no longer creates its own window (renders in host settings panel).
//  - Toggle hotkey (VK) added with proper edge detection, releases keys on OFF.

using System;
using System.Collections.Generic;
using System.Diagnostics;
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
using GameHelper.RemoteObjects; // Entity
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

        // Floating UI (in-game) state
        private Vector2 floatingPos = new(30, 180);
        private bool posSet;
        private string selectedName = string.Empty;
        private string lockedEntityName = string.Empty;

        // Input cadence
        private DateTime nextInputUtc = DateTime.MinValue;
        private IInputDriver input;

        // Held keys (atomic updates)
        private readonly HashSet<ushort> heldScancodes = new();

        // Debug
        private readonly List<Vector2> _debugPathPix = new();
        private Vector2 _debugDrivePix = Vector2.Zero;

        // Hazard (pixel-grid)
        private readonly HashSet<(int x, int y)> hazardPix = new();

        // Area-change fingerprint
        private string _lastAreaId = "";
        private int _lastBytesPerRow = -1;
        private int _lastWalkableLen = -1;
        private int _lastGridSizeUsed = -1;

        // Perf
        private readonly Stopwatch perfSw = new();
        private float perfLastBuildMs = 0f;

        // Hotkey edge
        private bool _prevToggleDown = false;

        // Win32 hotkey read
        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        // Config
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

            input = Settings.PreviewOnly ? new PreviewInputDriver() : new Win32InputDriver();
            followLoop = CoroutineHandler.Start(FollowLoop());
        }

        public override void OnDisable()
        {
            followLoop?.Cancel();
            followLoop = null;

            ReleaseAllHeldKeys();

            pathfinder = null;
            hazardPix.Clear();
            _debugPathPix.Clear();
            _debugDrivePix = Vector2.Zero;

            _lastAreaId = "";
            _lastBytesPerRow = -1;
            _lastWalkableLen = -1;
            _lastGridSizeUsed = -1;
            _prevToggleDown = false;
        }

        // ===== Settings pane (no window here) =====
        public override void DrawSettings()
        {
            // These controls render inside GameHelper's global settings window
            ImGui.TextDisabled("FollowBuddy");

            // Global options
            ImGui.Checkbox("Enable Floating Window", ref Settings.EnableWindow);
            ImGui.SameLine();
            if (ImGui.Button("Reset Floating Pos")) { floatingPos = new(30, 180); posSet = false; }

            // Toggle hotkey + current state
            ImGui.Checkbox("Follow Active", ref Settings.FollowActive);
            ImGui.SameLine();
            ImGui.TextDisabled("(Use hotkey to toggle quickly)");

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

            // Follow behaviour
            ImGui.SliderFloat("Follow Distance (grid)", ref Settings.FollowDistance, 3f, 40f);
            ImGui.SliderFloat("Stop Radius Mult", ref Settings.StopRadiusMult, 0.4f, 1.5f);
            ImGui.SliderInt("Avoid Monsters Radius", ref Settings.AvoidanceRadius, 0, 18);
            ImGui.Checkbox("Require Large Map Visible (movement only)", ref Settings.RequireLargeMapVisible);

            // Pathfinder
            ImGui.SliderInt("Path Grid Size (cells)", ref Settings.PathGridSize, 4, 24);

            // Keyboard cadence
            ImGui.SliderInt("Key Refresh (ms)", ref Settings.KeyRepeatMs, 30, 200);
            ImGui.SliderInt("Key Jitter (±ms)", ref Settings.KeyJitterMs, 0, 25);

            // Debug & perf
            ImGui.Separator();
            ImGui.Checkbox("Show Debug Path (always)", ref Settings.ShowDebugPath);
            ImGui.Checkbox("Smooth Debug Path", ref Settings.SmoothDebugPath);
            ImGui.Checkbox("Perf Overlay", ref Settings.ShowPerfOverlay);
            ImGui.Checkbox("Preview Input (no keys)", ref Settings.PreviewOnly);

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

        // ===== Floating in-game UI =====
        public override void DrawUI()
        {
            // Floating window can be toggled independently
            if (Settings.EnableWindow)
            {
                if (!posSet) ImGui.SetNextWindowPos(floatingPos, ImGuiCond.Appearing);
                else ImGui.SetNextWindowPos(floatingPos, ImGuiCond.Once);

                ImGui.SetNextWindowBgAlpha(0.92f);
                ImGui.Begin("Follow Buddy", ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse);
                {
                    var cur = ImGui.GetWindowPos();
                    if (cur != floatingPos) { floatingPos = cur; posSet = true; }

                    // Party selector
                    var partyNames = GetPartyNames(excludeSelf: true);
                    string shown = partyNames.FirstOrDefault(n => n == selectedName) ?? (partyNames.Count > 0 ? partyNames[0] : "(none)");
                    if (ImGui.BeginCombo("Party Member", shown))
                    {
                        for (int i = 0; i < partyNames.Count; i++)
                        {
                            bool isSel = partyNames[i] == selectedName;
                            if (ImGui.Selectable(partyNames[i], isSel))
                            {
                                selectedName = partyNames[i];
                                lockedEntityName = selectedName;
                            }
                            if (isSel) ImGui.SetItemDefaultFocus();
                        }
                        ImGui.EndCombo();
                    }

                    ImGui.Checkbox("Follow Active", ref Settings.FollowActive);
                    ImGui.SameLine();
                    ImGui.TextDisabled("(Hotkey toggles too)");

                    ImGui.Checkbox("Show Debug Path", ref Settings.ShowDebugPath);
                    ImGui.SameLine();
                    ImGui.TextDisabled(Settings.StatusMessage ?? "");
                }
                ImGui.End();
            }

            // Always draw debug path if enabled (independent of window)
            if (Settings.ShowDebugPath && _debugPathPix.Count > 1)
            {
                try
                {
                    var ig = Core.States.InGameStateObject;
                    if (ig?.CurrentAreaInstance == null || ig?.CurrentWorldInstance == null) return;

                    var area = ig.CurrentAreaInstance;
                    var player = area.Player;

                    if (!player.TryGetComponent<Render>(out var pRender))
                        return;

                    float z = pRender.WorldPosition.Z;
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

                    IEnumerable<Vector2> segments = _debugPathPix;
                    if (Settings.SmoothDebugPath && _debugPathPix.Count >= 4)
                        segments = CatmullRom(_debugPathPix, 8);

                    Vector2? prev = null;
                    foreach (var p in segments)
                    {
                        var cur = ToScreen(p);
                        if (prev is Vector2 q) dl.AddLine(q, cur, lineColor, 2.0f);
                        prev = cur;
                    }

                    for (int i = 0; i < _debugPathPix.Count; i += Math.Max(1, _debugPathPix.Count / 30))
                        dl.AddCircleFilled(ToScreen(_debugPathPix[i]), 3.0f, nodeColor);

                    if (_debugDrivePix != Vector2.Zero)
                    {
                        var dp = ToScreen(_debugDrivePix);
                        dl.AddCircleFilled(dp, 6.0f, driveColor);
                        float t = (float)(DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;
                        float pulse = 8.0f + 3.0f * (0.5f + 0.5f * MathF.Sin(t * 4.2f));
                        dl.AddCircle(dp, pulse, driveColor, 32, 2.0f);
                    }
                }
                catch { /* ignore */ }
            }

            if (Settings.ShowPerfOverlay)
            {
                ImGui.SetNextWindowBgAlpha(0.9f);
                ImGui.Begin("FollowBuddy Perf", ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoInputs);
                ImGui.Text($"Build: {perfLastBuildMs:F1} ms | nodes: {_debugPathPix.Count}");
                ImGui.End();
            }
        }

        private IEnumerator<Wait> FollowLoop()
        {
            long lastBuildMs = 0;

            while (true)
            {
                yield return new Wait(0.05f); // ~20 Hz

                try
                {
                    // Hotkey edge-detected toggle (works anywhere in-game)
                    HandleToggleHotkey();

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

                    string areaId = world?.AreaDetails?.Id;
                    int bytesPerRow = area?.TerrainMetadata.BytesPerRow ?? -1;
                    int walkLen = area?.GridWalkableData?.Length ?? -1;
                    if (string.IsNullOrEmpty(areaId) || bytesPerRow <= 0 || walkLen <= 0)
                    {
                        ReleaseAllHeldKeys();
                        Settings.StatusMessage = "Waiting for area metadata…";
                        _debugPathPix.Clear();
                        _debugDrivePix = Vector2.Zero;
                        continue;
                    }

                    bool gridSizeChanged = _lastGridSizeUsed != Settings.PathGridSize;
                    if (pathfinder == null || gridSizeChanged ||
                        areaId != _lastAreaId || bytesPerRow != _lastBytesPerRow || walkLen != _lastWalkableLen)
                    {
                        pathfinder = new PathFinder(area, Math.Max(4, Settings.PathGridSize));
                        _lastAreaId = areaId;
                        _lastBytesPerRow = bytesPerRow;
                        _lastWalkableLen = walkLen;
                        _lastGridSizeUsed = Settings.PathGridSize;
                    }

                    if (!area.Player.TryGetComponent<Render>(out var selfRender))
                    {
                        ReleaseAllHeldKeys();
                        Settings.StatusMessage = "No player render";
                        _debugPathPix.Clear();
                        _debugDrivePix = Vector2.Zero;
                        continue;
                    }

                    // target: prefer locked entity name, fallback to selected
                    var targetEntity = FindPartyMemberByName(lockedEntityName) ?? FindPartyMemberByName(selectedName);
                    if (targetEntity != null) lockedEntityName = GetNameOfEntity(targetEntity);

                    if (targetEntity is null || !targetEntity.TryGetComponent<Render>(out var tgtRender))
                    {
                        ReleaseAllHeldKeys();
                        Settings.StatusMessage = "Select a party member";
                        _debugDrivePix = Vector2.Zero;
                        continue;
                    }

                    // Build hazard (future soft-cost use)
                    BuildHazard(area, Settings.AvoidanceRadius);

                    // Positions (pixel-grid)
                    var selfPix = new Vector2((int)selfRender.GridPosition.X, (int)selfRender.GridPosition.Y);
                    var tgtPix = new Vector2((int)tgtRender.GridPosition.X, (int)tgtRender.GridPosition.Y);

                    // trailing desired point
                    var v = selfPix - tgtPix;
                    if (v.LengthSquared() < 1e-6f) v = new Vector2(1, 0);
                    else v = Vector2.Normalize(v);
                    var desiredPix = tgtPix + v * Settings.FollowDistance;

                    // Tiles
                    var startTile = pathfinder.PoeToGrid(selfPix);
                    var targetTile = pathfinder.PoeToGrid(desiredPix);
                    var snappedTarget = pathfinder.FindNearestWalkable(targetTile, 3) ?? targetTile;

                    // Recompute path at a short cadence
                    if (Environment.TickCount64 - lastBuildMs > 80)
                    {
                        perfSw.Restart();
                        var tiles = pathfinder.FindPathAStar(startTile, snappedTarget, SoftCostAtPixGrid, out _, out _);
                        perfLastBuildMs = (float)perfSw.Elapsed.TotalMilliseconds;
                        lastBuildMs = Environment.TickCount64;

                        _debugPathPix.Clear();
                        foreach (var t in tiles)
                            _debugPathPix.Add(new Vector2(t.X * pathfinder.GridSize, t.Y * pathfinder.GridSize));
                    }

                    if (_debugPathPix.Count == 0)
                    {
                        ReleaseAllHeldKeys();
                        Settings.StatusMessage = "No path";
                        _debugDrivePix = Vector2.Zero;
                        continue;
                    }

                    // --- DRIVING (tile deltas; hard-inverted Y) ---
                    bool shouldDrive = Settings.FollowActive && Core.Process.Foreground;
                    if (Settings.RequireLargeMapVisible && !ig.GameUi.LargeMap.IsVisible)
                        shouldDrive = false;

                    // choose next tile relative to current coarse tile
                    var currTile = pathfinder.PoeToGrid(selfPix);
                    int nextIdx = 0;
                    while (nextIdx < _debugPathPix.Count)
                    {
                        var t = new Vector2(_debugPathPix[nextIdx].X, _debugPathPix[nextIdx].Y);
                        var tTile = pathfinder.PoeToGrid(t);
                        if (tTile.X == currTile.X && tTile.Y == currTile.Y) { nextIdx++; continue; }
                        break;
                    }
                    if (nextIdx >= _debugPathPix.Count) nextIdx = _debugPathPix.Count - 1;
                    var nextPix = _debugPathPix[nextIdx];
                    _debugDrivePix = new Vector2(nextPix.X + pathfinder.GridSize * 0.5f, nextPix.Y + pathfinder.GridSize * 0.5f);

                    // Stop near destination center
                    float stopRadiusPix = MathF.Max(1f, pathfinder.GridSize * Settings.StopRadiusMult);
                    var finalCenter = new Vector2(
                        _debugPathPix[^1].X + pathfinder.GridSize * 0.5f,
                        _debugPathPix[^1].Y + pathfinder.GridSize * 0.5f);
                    if (Vector2.Distance(selfPix, finalCenter) <= stopRadiusPix)
                    {
                        ReleaseAllHeldKeys();
                        Settings.StatusMessage = "Arrived";
                        continue;
                    }

                    if (!shouldDrive)
                    {
                        ReleaseAllHeldKeys();
                        Settings.StatusMessage = Settings.FollowActive ? "Open Large Map (TAB)" : "Follow: OFF (showing path)";
                        continue;
                    }

                    // Use TILE deltas with hard-inverted Y mapping
                    var nextTile = pathfinder.PoeToGrid(nextPix);
                    int dx = Math.Sign(nextTile.X - currTile.X);
                    int dy = Math.Sign(nextTile.Y - currTile.Y);

                    var desired = new HashSet<ushort>(4);
                    if (dy > 0) desired.Add(SC_W); // inverted: visual down -> W
                    if (dy < 0) desired.Add(SC_S); // inverted: visual up   -> S
                    if (dx < 0) desired.Add(SC_A);
                    if (dx > 0) desired.Add(SC_D);

                    if (DateTime.UtcNow >= nextInputUtc)
                    {
                        AtomicUpdateKeys(desired);

                        int jitter = Settings.KeyJitterMs > 0
                            ? Random.Shared.Next(-Settings.KeyJitterMs, Settings.KeyJitterMs + 1)
                            : 0;
                        int delay = Math.Max(1, Settings.KeyRepeatMs + jitter);
                        nextInputUtc = DateTime.UtcNow.AddMilliseconds(delay);
                    }

                    Settings.StatusMessage = $"Following {lockedEntityName}";
                }
                catch (Exception ex)
                {
                    ReleaseAllHeldKeys();
                    Settings.StatusMessage = $"Error: {ex.Message}";
                    _debugDrivePix = Vector2.Zero;
                }
            }
        }

        // Hotkey handler (edge-detected)
        private void HandleToggleHotkey()
        {
            short state = GetAsyncKeyState(Settings.ToggleKeyVK);
            bool isDown = (state & 0x8000) != 0;
            if (isDown && !_prevToggleDown)
            {
                Settings.FollowActive = !Settings.FollowActive;
                Settings.StatusMessage = Settings.FollowActive ? "Follow: ON" : "Follow: OFF";
                if (!Settings.FollowActive)
                {
                    ReleaseAllHeldKeys();
                    _debugDrivePix = Vector2.Zero;
                }
                nextInputUtc = DateTime.UtcNow.AddMilliseconds(Math.Max(1, Settings.KeyRepeatMs));
            }
            _prevToggleDown = isDown;
        }

        // === Helpers ===

        private string GetNameOfEntity(Entity e)
        {
            if (e.TryGetComponent<Player>(out var pc)) return pc.Name ?? "";
            return "";
        }

        private IEnumerable<Vector2> CatmullRom(List<Vector2> pts, int samplesPerSeg)
        {
            if (pts.Count < 4) { foreach (var p in pts) yield return p; yield break; }
            for (int i = 0; i < pts.Count - 3; i++)
            {
                var p0 = pts[i];
                var p1 = pts[i + 1];
                var p2 = pts[i + 2];
                var p3 = pts[i + 3];

                for (int s = 0; s < samplesPerSeg; s++)
                {
                    float t = s / (float)samplesPerSeg;
                    float t2 = t * t;
                    float t3 = t2 * t;

                    var res =
                        0.5f * ((2 * p1) +
                        (-p0 + p2) * t +
                        (2 * p0 - 5 * p1 + 4 * p2 - p3) * t2 +
                        (-p0 + 3 * p1 - 3 * p2 + p3) * t3);

                    yield return res;
                }
            }
            yield return pts[^2];
            yield return pts[^1];
        }

        private void BuildHazard(AreaInstance area, int radius)
        {
            hazardPix.Clear();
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
                            hazardPix.Add((x, y));
                    }
                }
            }
        }

        private float SoftCostAtPixGrid(FBVector2i tile, int cellSize)
        {
            // placeholder for future hazard soft-cost (very light)
            int px = tile.X * cellSize + cellSize / 2;
            int py = tile.Y * cellSize + cellSize / 2;

            foreach (var (hx, hy) in hazardPix)
            {
                int dx = hx - px, dy = hy - py;
                if (dx * dx + dy * dy <= (cellSize * cellSize)) return 5f;
            }
            return 0f;
        }

        private List<string> GetPartyNames(bool excludeSelf)
        {
            var names = new List<string>();
            var area = Core.States.InGameStateObject.CurrentAreaInstance;

            string selfName = null;
            if (area?.Player != null && area.Player.TryGetComponent<Player>(out var selfP)) selfName = selfP.Name;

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

        // --- Input (atomic) ---

        private readonly ushort SC_W = 0x11;
        private readonly ushort SC_A = 0x1E;
        private readonly ushort SC_S = 0x1F;
        private readonly ushort SC_D = 0x20;

        private void AtomicUpdateKeys(HashSet<ushort> desired)
        {
            foreach (var sc in heldScancodes.ToArray())
                if (!desired.Contains(sc)) { input.KeyUp(sc); heldScancodes.Remove(sc); }

            foreach (var sc in desired)
                if (!heldScancodes.Contains(sc)) { input.KeyDown(sc); heldScancodes.Add(sc); }
        }

        private void ReleaseAllHeldKeys()
        {
            if (heldScancodes.Count == 0) return;
            foreach (var sc in heldScancodes.ToArray())
                input.KeyUp(sc);
            heldScancodes.Clear();
        }

        private interface IInputDriver { void KeyDown(ushort sc); void KeyUp(ushort sc); }

        private sealed class PreviewInputDriver : IInputDriver
        {
            public void KeyDown(ushort sc) { /* no-op */ }
            public void KeyUp(ushort sc) { /* no-op */ }
        }

        private sealed class Win32InputDriver : IInputDriver
        {
            [DllImport("user32.dll", SetLastError = true)]
            private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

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

            public void KeyDown(ushort sc)
            {
                var inp = new INPUT
                {
                    type = INPUT_KEYBOARD,
                    U = new InputUnion { ki = new KEYBDINPUT { wVk = 0, wScan = sc, dwFlags = KEYEVENTF_SCANCODE } }
                };
                SendInput(1, new[] { inp }, Marshal.SizeOf<INPUT>());
            }

            public void KeyUp(ushort sc)
            {
                var inp = new INPUT
                {
                    type = INPUT_KEYBOARD,
                    U = new InputUnion { ki = new KEYBDINPUT { wVk = 0, wScan = sc, dwFlags = KEYEVENTF_SCANCODE | KEYEVENTF_KEYUP } }
                };
                SendInput(1, new[] { inp }, Marshal.SizeOf<INPUT>());
            }
        }
    }
}
