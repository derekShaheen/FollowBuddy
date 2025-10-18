using System;
using System.Collections.Generic;
using GameHelper.RemoteObjects.States.InGameStateObjects;

namespace FollowBuddy.Pathing
{
    /// <summary>
    /// Coarse walkable grid + A* (8-neighborhood). Accepts a soft-cost callback.
    /// </summary>
    public sealed class PathFinder
    {
        public bool[][] Grid { get; private set; }      // [ty][tx]
        public int Width { get; private set; }
        public int Height { get; private set; }
        public int GridSize { get; private set; }

        private static readonly (sbyte dx, sbyte dy, byte baseCost)[] Neigh = new (sbyte, sbyte, byte)[]
        {
            ( 1,  0, 10), (-1,  0, 10), ( 0,  1, 10), ( 0, -1, 10),
            ( 1,  1, 14), ( 1, -1, 14), (-1,  1, 14), (-1, -1, 14)
        };

        public PathFinder(AreaInstance areaInstance, int gridSize = 8)
        {
            if (gridSize <= 0) throw new ArgumentException("Grid size must be > 0", nameof(gridSize));
            if (areaInstance == null) throw new ArgumentNullException(nameof(areaInstance));

            GridSize = gridSize;

            var walkableData = areaInstance.GridWalkableData;
            int bytesPerRow = areaInstance.TerrainMetadata.BytesPerRow;
            int totalRows = (bytesPerRow > 0) ? walkableData.Length / bytesPerRow : 0;
            if (bytesPerRow <= 0 || totalRows <= 0)
                throw new InvalidOperationException("Area walkable metadata not ready");

            int pixelWidth = bytesPerRow * 2;
            int pixelHeight = totalRows;

            Width = (int)Math.Ceiling(pixelWidth / (float)GridSize);
            Height = (int)Math.Ceiling(pixelHeight / (float)GridSize);
            Grid = new bool[Height][];

            for (int ty = 0; ty < Height; ty++)
            {
                Grid[ty] = new bool[Width];

                for (int tx = 0; tx < Width; tx++)
                {
                    int walkableCount = 0, totalCount = 0;

                    for (int py = ty * GridSize; py < (ty + 1) * GridSize && py < pixelHeight; py++)
                    {
                        for (int px = tx * GridSize; px < (tx + 1) * GridSize && px < pixelWidth; px++)
                        {
                            int byteIndex = py * bytesPerRow + (px / 2);
                            if (byteIndex >= walkableData.Length) continue;

                            byte b = walkableData[byteIndex];
                            int shift = (px % 2 == 0) ? 4 : 0;
                            int tileValue = (b >> shift) & 0xF;
                            if (tileValue != 0) walkableCount++;
                            totalCount++;
                        }
                    }

                    float ratio = totalCount > 0 ? (float)walkableCount / totalCount : 0f;
                    Grid[ty][tx] = ratio >= 0.50f;
                }
            }
        }

        public FBVector2i PoeToGrid(System.Numerics.Vector2 pixelPos)
            => new FBVector2i((int)(pixelPos.X / GridSize), (int)(pixelPos.Y / GridSize));

        public bool IsTileWalkable(FBVector2i tile)
        {
            if (tile.X < 0 || tile.X >= Width) return false;
            if (tile.Y < 0 || tile.Y >= Height) return false;
            return Grid[tile.Y][tile.X];
        }

        public FBVector2i? FindNearestWalkable(FBVector2i target, int maxRadius = 2)
        {
            if (IsTileWalkable(target)) return target;
            for (int r = 1; r <= maxRadius; r++)
            {
                for (int dy = -r; dy <= r; dy++)
                {
                    for (int dx = -r; dx <= r; dx++)
                    {
                        if (Math.Abs(dx) != r && Math.Abs(dy) != r) continue;
                        var n = new FBVector2i(target.X + dx, target.Y + dy);
                        if (IsTileWalkable(n)) return n;
                    }
                }
            }
            return null;
        }

        public List<FBVector2i> FindPathAStar(
            FBVector2i start,
            FBVector2i target,
            Func<FBVector2i, int, float> softCostFn,
            out int turnCount, out float avgStepLen)
        {
            turnCount = 0; avgStepLen = 0f;

            if (!IsTileWalkable(start))
            {
                var s = FindNearestWalkable(start, 3);
                if (s.HasValue) start = s.Value;
            }
            var tNear = FindNearestWalkable(target, 3) ?? target;
            target = tNear;

            var open = new PriorityQueue<FBVector2i, float>();
            var came = new Dictionary<FBVector2i, FBVector2i>(128);
            var g = new Dictionary<FBVector2i, float>(128);
            var inOpen = new HashSet<FBVector2i>();

            float Heu(FBVector2i a, FBVector2i b)
            {
                int dx = Math.Abs(a.X - b.X);
                int dy = Math.Abs(a.Y - b.Y);
                int min = Math.Min(dx, dy), max = Math.Max(dx, dy);
                return 10 * (max - min) + 14 * min;
            }

            g[start] = 0;
            open.Enqueue(start, Heu(start, target));
            inOpen.Add(start);

            FBVector2i current = start;
            bool found = false;

            while (open.TryDequeue(out current, out _))
            {
                inOpen.Remove(current);
                if (current.Equals(target)) { found = true; break; }

                foreach (var (dx, dy, baseCost) in Neigh)
                {
                    var nb = new FBVector2i(current.X + dx, current.Y + dy);
                    if (!IsTileWalkable(nb)) continue;

                    // forbid corner cut on diag
                    if (dx != 0 && dy != 0)
                    {
                        var n1 = new FBVector2i(current.X + dx, current.Y);
                        var n2 = new FBVector2i(current.X, current.Y + dy);
                        if (!IsTileWalkable(n1) || !IsTileWalkable(n2)) continue;
                    }

                    float tg = g[current] + baseCost + (softCostFn?.Invoke(nb, GridSize) ?? 0f);
                    if (!g.TryGetValue(nb, out var best) || tg < best)
                    {
                        g[nb] = tg;
                        came[nb] = current;
                        float f = tg + Heu(nb, target);
                        if (!inOpen.Contains(nb))
                        {
                            open.Enqueue(nb, f);
                            inOpen.Add(nb);
                        }
                    }
                }
            }

            var path = new List<FBVector2i>();
            if (!found)
                return path;

            var cur = current; // target
            path.Add(cur);
            while (came.TryGetValue(cur, out var prev))
            {
                cur = prev;
                path.Add(cur);
                if (cur.Equals(start)) break;
            }
            path.Reverse();
            if (path.Count > 1 && path[0].Equals(start)) path.RemoveAt(0);
            return path;
        }
    }
}
