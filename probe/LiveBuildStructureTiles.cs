#if NATIVE_BUILD_TRACE
using System;
using System.Collections.Generic;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const int SurfaceStructure = 7;
        private const int SurfaceWaterElevation = 9;
        private const uint WaterElevationRead = 53, WaterElevationWrite = 54,
            WaterElevationBegin = 55, WaterElevationFinish = 56;
        private const uint StructurePoll = 39, StructureRead = 40,
            StructureStage = 41, StructureCommit = 42, StructureClear = 43;
        private static readonly Dictionary<uint, SurfaceCell> sStructureEdits = new Dictionary<uint, SurfaceCell>();
        private static readonly Dictionary<ulong, Dictionary<uint, byte[]>> sPendingPoolRouting =
            new Dictionary<ulong, Dictionary<uint, byte[]>>();
        private static readonly Dictionary<ulong, Dictionary<uint, byte[]>> sAuthorPoolRouting =
            new Dictionary<ulong, Dictionary<uint, byte[]>>();
        private static DateTime sAuthorPoolRoutingNext, sAuthorPoolRoutingUntil;
        private static bool sStructureCaptureReady, sStructureCaptureLost;

        private static void ResetStructureTiles()
        {
            sStructureCaptureReady = false;
            sStructureCaptureLost = false;
            sStructureEdits.Clear();
            sPendingPoolRouting.Clear();
            sAuthorPoolRouting.Clear();
            sAuthorPoolRoutingNext = sAuthorPoolRoutingUntil = DateTime.MinValue;
        }

        private static bool EnsureStructureCapture(ulong lot)
        {
            if (!sStructureCaptureReady)
                sStructureCaptureReady = SurfaceRequest(17, ref lot, SurfaceStructure, null, null) == 1;
            return sStructureCaptureReady;
        }

        private static void ReadStructureEdits()
        {
            if (!sStructureCaptureReady) return;
            for (int i = 0; i < 16384; i++)
            {
                ulong lot = 0;
                var cell = new SurfaceCell { Kind = SurfaceStructure };
                int result = SurfaceRequest(StructurePoll, ref lot, SurfaceStructure, cell.Coords, cell.Words);
                if (result < 0)
                {
                    sStructureEdits.Clear();
                    sStructureCaptureLost = true;
                    Log("construction structure tile capture overflow");
                }
                if (result <= 0) return;
                if (lot != sSurfaceLot || sSurfaceLot == 0) continue;
                uint key = (uint)cell.Coords[0] | ((uint)cell.Coords[1] << 8) |
                    ((uint)cell.Coords[2] << 16) | ((uint)cell.Coords[3] << 24);
                if (!sStructureEdits.ContainsKey(key)) sStructureEdits.Add(key, cell);
            }
        }

        private static bool CollectStructureTiles(ulong lot, List<SurfaceCell> changed, bool waterOnly)
        {
            ReadStructureEdits();
            var consumed = waterOnly ? new List<uint>() : null;
            bool foundation = false;
            foreach (KeyValuePair<uint, SurfaceCell> entry in sStructureEdits)
            {
                SurfaceCell before = entry.Value;
                var after = new SurfaceCell { Kind = SurfaceStructure };
                Array.Copy(before.Coords, after.Coords, before.Coords.Length);
                if (SurfaceRequest(StructureRead, ref lot, SurfaceStructure, after.Coords, after.Words) != 1)
                {
                    sStructureCaptureLost = true;
                    continue;
                }
                if (waterOnly && !IsWaterStructure(before.Words[4]) && !IsWaterStructure(after.Words[4]))
                    continue;
                if (consumed != null) consumed.Add(entry.Key);
                if (EqualSurfaceWords(before.Words, after.Words)) continue;
                changed.Add(after);
                foundation |= IsFoundationStructure(before.Words[4]) || IsFoundationStructure(after.Words[4]);
            }
            if (consumed == null)
            {
                sStructureEdits.Clear();
                sStructureCaptureLost = false;
            }
            else foreach (uint key in consumed) sStructureEdits.Remove(key);
            return foundation;
        }

        private static bool IsWaterStructure(uint type)
        { return type == 3 || type == 6; }

        private static bool IsFoundationStructure(uint type)
        { return type == 1 || type == 2 || type == 5; }

        private static void QueueStructureBeforeWalls(ulong lot, List<SurfaceCell> tiles, List<WallSegment> followingWalls)
        {
            sSurfaceBatches.Enqueue(new SurfaceBatch { Lot = lot, Cells = tiles, FollowingWalls = followingWalls });
            ++sQueuedStructureBatches;
        }

        private static bool QueueWaterTiles(ulong lot, List<WallSegment> perimeter)
        {
            var changed = new List<SurfaceCell>();
            CollectStructureTiles(lot, changed, true);
            if (changed.Count == 0) return false;
            int parts = changed.Count;
            CollectWaterElevations(lot, changed);
            int vertices = changed.Count - parts;
            CollectWaterFlooring(lot, changed, parts);
            QueueStructureBeforeWalls(lot, changed, perimeter);
            QueuePoolRouting(lot, changed, sAuthorPoolRouting);
            sAuthorPoolRoutingNext = DateTime.MinValue;
            sAuthorPoolRoutingUntil = DateTime.UtcNow.AddSeconds(5);
            Log("construction confirmed water tiles lot=" + lot + " parts=" + parts +
                " vertices=" + vertices + " flooring=" + (changed.Count - parts - vertices));
            return true;
        }

        private static void CollectWaterFlooring(ulong lot, List<SurfaceCell> changed, int parts)
        {
            if (!EnsureFloorHooks(lot)) return;
            var recipes = new Dictionary<string, FloorRecipe>();
            for (int i = 0; i < parts; i++)
            {
                // The stock CAE470 path coats the basin on the same level as
                // the water tile, one level below the opening in the ground.
                var floor = new SurfaceCell { Kind = SurfaceFloor };
                Array.Copy(changed[i].Coords, floor.Coords, floor.Coords.Length);
                if (SurfaceRequest(SurfaceRead, ref lot, floor.Kind, floor.Coords, floor.Words) != 1)
                    continue;
                if (HasFloorRecipe(floor.Words))
                {
                    string key = FloorRecipeKey(floor.Words, FloorPresetOffset);
                    FloorRecipe recipe;
                    if (!recipes.TryGetValue(key, out recipe))
                    {
                        recipe = ReadFloorRecipe(lot, floor.Words);
                        recipes.Add(key, recipe);
                    }
                    if (recipe == null)
                    {
                        Log("construction water floor recipe unavailable lot=" + lot + " key=" + key);
                        continue;
                    }
                    floor.CapturedRecipe = recipe;
                }
                changed.Add(floor);
            }
        }

        private static void QueuePoolRouting(ulong lot, List<SurfaceCell> cells)
        { QueuePoolRouting(lot, cells, sPendingPoolRouting); }

        private static void QueuePoolRouting(ulong lot, List<SurfaceCell> cells,
            Dictionary<ulong, Dictionary<uint, byte[]>> pending)
        {
            Dictionary<uint, byte[]> candidates;
            pending.TryGetValue(lot, out candidates);
            foreach (SurfaceCell cell in cells)
            {
                if (cell.Kind != SurfaceStructure || unchecked((sbyte)cell.Coords[2]) >= 0) continue;
                uint point = (uint)(cell.Coords[0] | (cell.Coords[1] << 8) | (cell.Coords[2] << 16));
                if (cell.Words[4] != 3)
                {
                    if (candidates != null) candidates.Remove(point);
                    continue;
                }
                if (candidates == null)
                {
                    candidates = new Dictionary<uint, byte[]>();
                    pending.Add(lot, candidates);
                }
                if (!candidates.ContainsKey(point)) candidates.Add(point, cell.Coords);
            }
            if (candidates != null && candidates.Count == 0) pending.Remove(lot);
        }

        private static void RefreshPoolRoutingAfterWalls(ulong lot)
        { RefreshPoolRouting(lot, sPendingPoolRouting, "receiver"); }

        private static void RefreshAuthorPoolRouting()
        {
            if (sAuthorPoolRouting.Count == 0) return;
            DateTime now = DateTime.UtcNow;
            if (now < sAuthorPoolRoutingNext) return;
            sAuthorPoolRoutingNext = now.AddMilliseconds(350);
            foreach (ulong lot in new List<ulong>(sAuthorPoolRouting.Keys))
            {
                RefreshPoolRouting(lot, sAuthorPoolRouting, "author");
                if (now >= sAuthorPoolRoutingUntil && sAuthorPoolRouting.Remove(lot))
                    Log("construction pool routing pending author lot=" + lot + " waiting for native pool helper");
            }
        }

        private static void RefreshPoolRouting(ulong lot, Dictionary<ulong, Dictionary<uint, byte[]>> pending, string side)
        {
            Dictionary<uint, byte[]> candidates;
            if (!pending.TryGetValue(lot, out candidates)) return;
            var finished = new List<int>();
            var scope = new uint[] { SurfaceStructure };
            foreach (byte[] tile in candidates.Values)
            {
                int level = unchecked((sbyte)tile[2]);
                if (finished.Contains(level)) continue;
                scope[0] = SurfaceStructure;
                int status = SurfaceRequest(34, ref lot, level, tile, scope);
                if (status == 0) continue;
                if (status == 1)
                    Log("construction pool routing verified " + side + " lot=" + lot + " level=" + level);
                else
                    Log("construction pool routing refresh failed " + side + " lot=" + lot + " level=" + level + " status=" + status);
                finished.Add(level);
            }
            if (finished.Count == 0) return;
            foreach (uint point in new List<uint>(candidates.Keys))
                if (finished.Contains(unchecked((sbyte)(point >> 16)))) candidates.Remove(point);
            if (candidates.Count == 0) pending.Remove(lot);
        }

        private static void CollectWaterElevations(ulong lot, List<SurfaceCell> changed)
        {
            ReadElevatedEdits();
            var bounds = new Dictionary<uint, bool>();
            foreach (SurfaceCell tile in changed)
            {
                int below = unchecked((sbyte)tile.Coords[2]);
                // The stock rectangular editor also inspects vertices one tile outside its bounds.
                for (int level = below; level <= Math.Min(below + 1, 0); level++)
                    for (int x = Math.Max(0, tile.Coords[0] - 1); x <= Math.Min(127, tile.Coords[0] + 2); x++)
                        for (int z = Math.Max(0, tile.Coords[1] - 1); z <= Math.Min(127, tile.Coords[1] + 2); z++)
                            bounds[(uint)(x | (z << 8) | (unchecked((byte)level) << 16))] = true;
            }
            foreach (KeyValuePair<uint, uint> before in sElevationBefore)
            {
                if (!bounds.ContainsKey(before.Key)) continue;
                var cell = new SurfaceCell { Kind = SurfaceWaterElevation };
                for (int i = 0; i < 3; i++) cell.Coords[i] = (byte)(before.Key >> (i * 8));
                if (SurfaceRequest(WaterElevationRead, ref lot, cell.Kind, cell.Coords, cell.Words) == 1 &&
                    cell.Words[0] != before.Value) changed.Add(cell);
            }
        }

        private static int ApplyWaterElevations(ulong lot, List<SurfaceCell> cells)
        {
            var prepared = new bool[8];
            var changed = new List<SurfaceCell>();
            var current = new uint[1];
            foreach (SurfaceCell cell in cells)
            {
                if (cell.Kind != SurfaceWaterElevation) continue;
                int layer = -unchecked((sbyte)cell.Coords[2]);
                if (layer < 0 || layer >= prepared.Length)
                    throw new InvalidOperationException("construction water elevation level");
                if (!EnsureElevationCapture(lot) ||
                    (!prepared[layer] && SurfaceRequest(38, ref lot, SurfaceFloor, cell.Coords, null) != 1) ||
                    SurfaceRequest(WaterElevationRead, ref lot, cell.Kind, cell.Coords, current) != 1)
                    throw new InvalidOperationException("construction water elevation preparation");
                prepared[layer] = true;
                if (current[0] != cell.Words[0]) changed.Add(cell);
            }
            if (changed.Count == 0) return 0;
            if (SurfaceRequest(WaterElevationBegin, ref lot, SurfaceWaterElevation, null, null) != 1)
                throw new InvalidOperationException("construction water elevation batch");
            int finished;
            try
            {
                // Stock water construction adjusts the vertex below before its surface vertex.
                changed.Sort(delegate(SurfaceCell a, SurfaceCell b) {
                    return unchecked((sbyte)a.Coords[2]).CompareTo(unchecked((sbyte)b.Coords[2]));
                });
                foreach (SurfaceCell cell in changed)
                    if (SurfaceRequest(WaterElevationWrite, ref lot, cell.Kind, cell.Coords, cell.Words) != 1)
                        throw new InvalidOperationException("construction water elevation apply");
            }
            finally
            {
                finished = SurfaceRequest(WaterElevationFinish, ref lot, SurfaceWaterElevation, null, null);
            }
            if (finished != 1) throw new InvalidOperationException("construction water elevation refresh");
            if (lot == sSurfaceLot)
                foreach (SurfaceCell cell in changed)
                    sElevationBefore.Remove((uint)cell.Coords[0] | ((uint)cell.Coords[1] << 8) | ((uint)cell.Coords[2] << 16));
            return changed.Count;
        }

        private static void ApplyStructureTiles(ulong lot, List<SurfaceCell> cells)
        {
            bool clearing = false;
            try
            {
                foreach (SurfaceCell cell in cells)
                {
                    if (cell.Kind != SurfaceStructure) continue;
                    if (!clearing)
                    {
                        if (!EnsureStructureCapture(lot) ||
                            SurfaceRequest(StructureClear, ref lot, SurfaceStructure, null, null) != 1)
                            throw new InvalidOperationException("construction structure tile setup");
                        clearing = true;
                    }
                    if (SurfaceRequest(StructureStage, ref lot, SurfaceStructure, cell.Coords, cell.Words) != 1)
                        throw new InvalidOperationException("construction structure tile validation x=" +
                            cell.Coords[0] + " z=" + cell.Coords[1] + " level=" + unchecked((sbyte)cell.Coords[2]) +
                            " part=" + cell.Coords[3] + " type=" + cell.Words[4]);
                }
                if (clearing && SurfaceRequest(StructureCommit, ref lot, SurfaceStructure, null, null) != 1)
                    throw new InvalidOperationException("construction structure tile commit");
            }
            finally
            {
                if (clearing) SurfaceRequest(StructureClear, ref lot, SurfaceStructure, null, null);
            }
        }
    }
}
#endif
