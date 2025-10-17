using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using GameHelper.RemoteObjects.States.InGameStateObjects;

namespace FollowBuddy.Pathing
{
    /// <summary>
    /// Grid-based path-finder that downsamples the walkable nibble-map into a coarser grid.
    /// Builds distance and direction fields from the target and reconstructs start->target paths quickly.
    /// (Integrated version renamed to use FBVector2i.)
    /// </summary>
    public class PathFinder
    {
        public bool[][] Grid { get; private set; }
        public int Width  { get; private set; }
        public int Height { get; private set; }
        public int GridSize { get; private set; }

        public PathFinder(AreaInstance areaInstance, int gridSize = 8)
        {
            if (gridSize <= 0) throw new ArgumentException("Grid size must be greater than 0", nameof(gridSize));
            GridSize = gridSize;

            var walkableData = areaInstance.GridWalkableData;
            int bytesPerRow = areaInstance.TerrainMetadata.BytesPerRow;
            int totalRows   = walkableData.Length / bytesPerRow;

            // Pixel-space (nibble) dimensions
            int pixelWidth  = bytesPerRow * 2;
            int pixelHeight = totalRows;

            // Coarse grid dimensions
            Width  = (int)Math.Ceiling(pixelWidth  / (float)GridSize);
            Height = (int)Math.Ceiling(pixelHeight / (float)GridSize);
            Grid   = new bool[Height][];

            for (int ty = 0; ty < Height; ty++)
            {
                Grid[ty] = new bool[Width];

                for (int tx = 0; tx < Width; tx++)
                {
                    int walkableCount = 0;
                    int totalCount    = 0;

                    for (int py = ty * GridSize; py < (ty + 1) * GridSize && py < pixelHeight; py++)
                    {
                        for (int px = tx * GridSize; px < (tx + 1) * GridSize && px < pixelWidth; px++)
                        {
                            int byteIndex = py * bytesPerRow + (px / 2);
                            if (byteIndex >= walkableData.Length) continue;

                            byte b = walkableData[byteIndex];
                            // NOTE: original sample used shift=4 for even x and 0 for odd x.
                            // PoE nibble layout can vary; if your map looks inverted, swap 4<->0.
                            int shift = (px % 2 == 0) ? 4 : 0;
                            int tileValue = (b >> shift) & 0xF;

                            if (tileValue != 0) walkableCount++;
                            totalCount++;
                        }
                    }

                    float ratio = (float)walkableCount / Math.Max(1, totalCount);
                    Grid[ty][tx] = ratio >= 0.50f; // >= 50% walkable within this coarse tile
                }
            }
        }

        public FBVector2i PoeGridPosToPathGridPos(Vector2 pixelPos)
        {
            return new FBVector2i((int)(pixelPos.X / GridSize), (int)(pixelPos.Y / GridSize));
        }

        public List<Vector2> PathGridToPoeGrid(List<Vector2> path)
        {
            if (path == null) return new List<Vector2>();
            var poeGridPath = new List<Vector2>(path.Count);
            foreach (var step in path)
                poeGridPath.Add(step * GridSize);
            return poeGridPath;
        }

        public FBVector2i? FindNearestWalkable(FBVector2i target, int maxRadius = 2)
        {
            if (IsTileWalkable(target))
                return target;

            for (int r = 1; r <= maxRadius; r++)
            {
                for (int dy = -r; dy <= r; dy++)
                {
                    for (int dx = -r; dx <= r; dx++)
                    {
                        // Only border of the square
                        if (Math.Abs(dx) != r && Math.Abs(dy) != r) continue;

                        int nx = target.X + dx;
                        int ny = target.Y + dy;
                        var neighbor = new FBVector2i(nx, ny);
                        if (IsTileWalkable(neighbor))
                            return neighbor;
                    }
                }
            }
            return null;
        }

        public bool IsTileWalkable(FBVector2i tile)
        {
            if (tile.X < 0 || tile.X >= Width)  return false;
            if (tile.Y < 0 || tile.Y >= Height) return false;
            return Grid[tile.Y][tile.X];
        }

        /// <summary>
        /// Precomputes distance/direction fields from target. Enumerate to completion to finish building.
        /// Yields partial reverse paths occasionally (optional).
        /// </summary>
        public IEnumerable<List<FBVector2i>> RunFirstScan(FBVector2i start, FBVector2i target)
        {
            if (DirectionField.ContainsKey(target)) yield break;
            if (!ExactDistanceField.TryAdd(target, new Dictionary<FBVector2i, float>())) yield break;

            var exact = ExactDistanceField[target];
            exact[target] = 0;

            var backtrack = new Dictionary<FBVector2i, FBVector2i>();
            var queue = new PriorityQueue<FBVector2i, float>();
            queue.Enqueue(target, 0);

            backtrack[target] = target;
            var reversePath = new List<FBVector2i>();
            var sw = Stopwatch.StartNew();

            void TryEnqueue(FBVector2i coord, FBVector2i previous, float prevDistance)
            {
                if (!IsTileWalkable(coord)) return;
                if (backtrack.ContainsKey(coord)) return;

                backtrack[coord] = previous;
                var dist = prevDistance + coord.DistanceF(previous);
                exact[coord] = dist;
                queue.Enqueue(coord, dist);
            }

            while (queue.TryDequeue(out var current, out var currentDistance))
            {
                if (reversePath.Count == 0 && current.Equals(start))
                {
                    reversePath.Add(current);
                    var it = current;
                    while (it != target && backtrack.TryGetValue(it, out var prev))
                    {
                        reversePath.Add(prev);
                        it = prev;
                    }
                    yield return reversePath;
                }

                foreach (var neighbor in GetNeighbors(current))
                    TryEnqueue(neighbor, current, currentDistance);

                if (sw.ElapsedMilliseconds > 100)
                {
                    yield return reversePath;
                    sw.Restart();
                }
            }

            // Build direction field: for each cell, step to neighbor with smallest distance
            var directionGrid = Grid
                .Select((row, y) => row.Select((_, x) =>
                {
                    var coord = new FBVector2i(x, y);
                    if (float.IsPositiveInfinity(GetExactDistance(coord, exact))) return (byte)0;

                    var neighbors = GetNeighbors(coord);
                    var (bestNeighbor, bestDist) = neighbors
                        .Select(n => (n, distance: GetExactDistance(n, exact)))
                        .MinBy(p => p.distance);

                    if (float.IsPositiveInfinity(bestDist)) return (byte)0;

                    var dirIndex = NeighborOffsets.IndexOf(bestNeighbor - coord);
                    return (byte)(dirIndex + 1);
                }).ToArray())
                .ToArray();

            DirectionField[target] = directionGrid;
            ExactDistanceField.TryRemove(target, out _);
        }

        /// <summary>
        /// Follow the direction field (if built) or fallback using the exact distance field (if mid-build).
        /// </summary>
        public List<FBVector2i> FindPath(FBVector2i start, FBVector2i target, bool startWalkable = false)
        {
            if (startWalkable && !IsTileWalkable(start))
            {
                var nearest = FindNearestWalkable(start, 1);
                if (nearest.HasValue) start = nearest.Value;
            }

            if (DirectionField.GetValueOrDefault(target) is { } dirField)
            {
                if (!InBounds(start) || dirField[start.Y][start.X] == 0) return null;

                var path = new List<FBVector2i>();
                var current = start;

                // Safety cap
                int guard = Width * Height + 4;

                while (current != target && guard-- > 0)
                {
                    var dirIndex = dirField[current.Y][current.X];
                    if (dirIndex == 0) return null;
                    current += NeighborOffsets[dirIndex - 1];
                    path.Add(current);
                }

                return (guard <= 0) ? null : path;
            }

            if (!ExactDistanceField.TryGetValue(target, out var exactDistanceField)) return null;
            if (float.IsPositiveInfinity(GetExactDistance(start, exactDistanceField))) return null;

            var fallbackPath = new List<FBVector2i>();
            var pos = start;

            // Safety cap
            int guard2 = Width * Height + 4;

            while (pos != target && guard2-- > 0)
            {
                pos = GetNeighbors(pos).MinBy(n => GetExactDistance(n, exactDistanceField));
                fallbackPath.Add(pos);
            }

            return (guard2 <= 0) ? null : fallbackPath;
        }

        // --- Internal ---

        private bool InBounds(FBVector2i t) => t.X >= 0 && t.X < Width && t.Y >= 0 && t.Y < Height;

        private readonly ConcurrentDictionary<FBVector2i, Dictionary<FBVector2i, float>> ExactDistanceField = new();
        private readonly ConcurrentDictionary<FBVector2i, byte[][]> DirectionField = new();

        private static readonly List<FBVector2i> NeighborOffsets = new()
        {
            new FBVector2i(0, 1),
            new FBVector2i(1, 1),
            new FBVector2i(1, 0),
            new FBVector2i(1, -1),
            new FBVector2i(0, -1),
            new FBVector2i(-1, -1),
            new FBVector2i(-1, 0),
            new FBVector2i(-1, 1)
        };

        private static IEnumerable<FBVector2i> GetNeighbors(FBVector2i tile)
        {
            foreach (var offset in NeighborOffsets)
                yield return tile + offset;
        }

        private static float GetExactDistance(FBVector2i tile, Dictionary<FBVector2i, float> dict)
            => dict.GetValueOrDefault(tile, float.PositiveInfinity);
    }
}
