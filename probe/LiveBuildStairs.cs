#if NATIVE_BUILD_TRACE
using System;
using System.Collections.Generic;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const int SurfaceStairs = 11;
        private const int SurfaceStairRailings = 12;
        private const uint StairSnapshot = 65, StairApply = 66;
        private const uint StairRailingSnapshot = 67, StairRailingApply = 68;
        private const uint StairAuthorRouting = 70;
        private const int StairSnapshotWords = 24, StairApplyWords = 25, MaxStairRecords = 256;
        private const int RailingSnapshotWords = 21, RailingApplyWords = 22, MaxRailingRecords = 1024;
        private static Dictionary<uint, uint[]> sStairBaseline;
        private static Dictionary<ulong, uint[]> sStairRailingBaseline;
        private static readonly Dictionary<uint, DateTime> sAuthorStairRouting = new Dictionary<uint, DateTime>();
        private static ulong sAuthorStairRoutingLot;
        private static DateTime sAuthorStairRoutingNext;
        private static int sAuthorStairRoutingEditor = -1;

        private static Dictionary<uint, uint[]> ReadBuildStairs(ulong lot)
        {
            var snapshot = new Dictionary<uint, uint[]>();
            var coords = new byte[4];
            var block = new uint[600];
            int offset = 0;
            do
            {
                WriteSurfaceShort(coords, 0, offset);
                int length = SurfaceRequest(StairSnapshot, ref lot, SurfaceStairs, coords, block);
                if (length < 2 || block[0] > (block.Length - 2) / StairSnapshotWords ||
                    length != 2 + (int)block[0] * StairSnapshotWords) return null;
                for (int index = 0; index < block[0]; index++)
                {
                    int at = 2 + index * StairSnapshotWords;
                    uint group = block[at];
                    if (group == 0 || snapshot.ContainsKey(group)) return null;
                    var recipe = new uint[StairApplyWords];
                    recipe[0] = group;
                    recipe[1] = 1;
                    Array.Copy(block, at + 1, recipe, 2, StairSnapshotWords - 1);
                    snapshot.Add(group, recipe);
                }
                if (block[1] == 0) return snapshot;
                if (block[1] > MaxStairRecords || block[1] != offset + block[0] || block[0] == 0) return null;
                offset = (int)block[1];
            } while (offset < MaxStairRecords);
            return null;
        }

        private static void AddStairPair(List<SurfaceCell> cells, uint[] recipe)
        {
            var first = new SurfaceCell { Kind = SurfaceStairs };
            var second = new SurfaceCell { Kind = SurfaceStairs };
            second.Coords[3] = 1;
            Array.Copy(recipe, 0, first.Words, 0, SurfaceWords);
            second.Words[0] = recipe[0];
            Array.Copy(recipe, SurfaceWords, second.Words, 1, StairApplyWords - SurfaceWords);
            cells.Add(first);
            cells.Add(second);
        }

        private static void QueueConfirmedStairs(ulong lot)
        {
            if (sStairBaseline == null) return;
            Dictionary<uint, uint[]> after = ReadBuildStairs(lot);
            if (after == null)
            {
                Log("construction stairs snapshot unavailable lot=" + lot);
                sStairBaseline = null;
                return;
            }
            var changed = new List<SurfaceCell>();
            foreach (KeyValuePair<uint, uint[]> entry in sStairBaseline)
            {
                if (after.ContainsKey(entry.Key)) continue;
                if (sAuthorStairRoutingLot == lot) sAuthorStairRouting.Remove(entry.Key);
                var deletion = new uint[StairApplyWords];
                deletion[0] = entry.Key;
                AddStairPair(changed, deletion);
            }
            foreach (KeyValuePair<uint, uint[]> entry in after)
            {
                if (!sStairBaseline.ContainsKey(entry.Key))
                {
                    AddStairPair(changed, entry.Value);
                    QueueAuthorStairRouting(lot, entry.Key);
                }
            }
            sStairBaseline = after;
            for (int index = 0; index < changed.Count; index += MaxWallBatch)
                sSurfaceBatches.Enqueue(new SurfaceBatch {
                    Lot = lot, Cells = changed.GetRange(index, Math.Min(MaxWallBatch, changed.Count - index))
                });
            if (changed.Count != 0) Log("construction confirmed stairs lot=" + lot + " groups=" + changed.Count / 2);
        }

        private static void QueueAuthorStairRouting(ulong lot, uint group)
        {
            if (sAuthorStairRoutingLot != lot)
            {
                sAuthorStairRouting.Clear();
                sAuthorStairRoutingLot = lot;
            }
            sAuthorStairRouting[group] = DateTime.UtcNow.AddSeconds(5);
            sAuthorStairRoutingNext = DateTime.MinValue;
        }

        private static void RefreshAuthorStairRouting()
        {
            int editor = NativeBuildBuyStateMatches() ? (int)sNativeBuyDestination : -1;
            if (editor != sAuthorStairRoutingEditor)
            {
                sAuthorStairRoutingEditor = editor;
                if (editor >= 0 && sNativeBuyTrialLot != null && sNativeBuyTrialLot.LotId == sAuthorStairRoutingLot)
                {
                    // A stock Build/Buy switch re-enters the routing editor.
                    var stairs = ReadBuildStairs(sAuthorStairRoutingLot);
                    var levelPairs = new Dictionary<int, bool>();
                    if (stairs != null)
                        foreach (KeyValuePair<uint, uint[]> stair in stairs)
                        {
                            int pair = (unchecked((int)stair.Value[21]) + 7) * 13 +
                                unchecked((int)stair.Value[24]) + 7;
                            if (levelPairs.ContainsKey(pair)) continue;
                            levelPairs.Add(pair, true);
                            QueueAuthorStairRouting(sAuthorStairRoutingLot, stair.Key);
                        }
                }
            }
            if (sAuthorStairRouting.Count == 0) return;
            DateTime now = DateTime.UtcNow;
            if (now < sAuthorStairRoutingNext) return;
            sAuthorStairRoutingNext = now.AddMilliseconds(350);
            ulong lot = sAuthorStairRoutingLot;
            var words = new uint[1];
            foreach (uint group in new List<uint>(sAuthorStairRouting.Keys))
            {
                words[0] = group;
                int status = SurfaceRequest(StairAuthorRouting, ref lot, SurfaceStairs, null, words);
                if (status == 1)
                    Log("construction stair routing verified author lot=" + lot + " group=" + group);
                else if (status != 2 && now >= sAuthorStairRouting[group])
                    Log("construction stair routing pending author lot=" + lot + " group=" + group + " status=" + status);
                if (status > 0 || now >= sAuthorStairRouting[group]) sAuthorStairRouting.Remove(group);
            }
        }

        private static ulong RailingIdentity(uint parent, uint railing)
        {
            return ((ulong)parent << 32) | railing;
        }

        private static Dictionary<ulong, uint[]> ReadBuildStairRailings(ulong lot)
        {
            var snapshot = new Dictionary<ulong, uint[]>();
            var coords = new byte[4];
            var block = new uint[600];
            int offset = 0;
            do
            {
                WriteSurfaceShort(coords, 0, offset);
                int length = SurfaceRequest(StairRailingSnapshot, ref lot, SurfaceStairRailings, coords, block);
                if (length < 2 || block[0] > (block.Length - 2) / RailingSnapshotWords ||
                    length != 2 + (int)block[0] * RailingSnapshotWords) return null;
                for (int index = 0; index < block[0]; index++)
                {
                    int at = 2 + index * RailingSnapshotWords;
                    uint parent = block[at], railing = block[at + 1];
                    ulong identity = RailingIdentity(parent, railing);
                    if (parent == 0 || railing == 0 || snapshot.ContainsKey(identity)) return null;
                    var recipe = new uint[RailingApplyWords];
                    recipe[0] = parent;
                    recipe[1] = railing;
                    recipe[2] = 1;
                    Array.Copy(block, at + 2, recipe, 3, RailingSnapshotWords - 2);
                    snapshot.Add(identity, recipe);
                }
                if (block[1] == 0) return snapshot;
                if (block[1] > MaxRailingRecords || block[1] != offset + block[0] || block[0] == 0) return null;
                offset = (int)block[1];
            } while (offset < MaxRailingRecords);
            return null;
        }

        private static void AddRailingPair(List<SurfaceCell> cells, uint[] recipe)
        {
            var first = new SurfaceCell { Kind = SurfaceStairRailings };
            var second = new SurfaceCell { Kind = SurfaceStairRailings };
            second.Coords[3] = 1;
            Array.Copy(recipe, 0, first.Words, 0, SurfaceWords);
            Array.Copy(recipe, 0, second.Words, 0, 2);
            Array.Copy(recipe, SurfaceWords, second.Words, 2, RailingApplyWords - SurfaceWords);
            cells.Add(first);
            cells.Add(second);
        }

        private static void QueueConfirmedStairRailings(ulong lot)
        {
            if (sStairRailingBaseline == null) return;
            var after = ReadBuildStairRailings(lot);
            if (after == null)
            {
                Log("construction stair railings snapshot unavailable lot=" + lot);
                sStairRailingBaseline = null;
                return;
            }
            var changed = new List<SurfaceCell>();
            foreach (KeyValuePair<ulong, uint[]> entry in sStairRailingBaseline)
            {
                if (after.ContainsKey(entry.Key)) continue;
                var removal = new uint[RailingApplyWords];
                Array.Copy(entry.Value, removal, 2);
                AddRailingPair(changed, removal);
            }
            foreach (KeyValuePair<ulong, uint[]> entry in after)
                if (!sStairRailingBaseline.ContainsKey(entry.Key))
                    AddRailingPair(changed, entry.Value);
            sStairRailingBaseline = after;
            for (int index = 0; index < changed.Count; index += MaxWallBatch)
                sSurfaceBatches.Enqueue(new SurfaceBatch {
                    Lot = lot, Cells = changed.GetRange(index, Math.Min(MaxWallBatch, changed.Count - index))
                });
            if (changed.Count != 0) Log("construction confirmed stair railings lot=" + lot + " groups=" + changed.Count / 2);
        }

        private static void ApplyStairPairs(ulong lot, List<SurfaceCell> cells, ulong revision)
        {
            var first = new Dictionary<uint, SurfaceCell>();
            var second = new Dictionary<uint, SurfaceCell>();
            var order = new List<uint>();
            foreach (SurfaceCell cell in cells)
            {
                if (cell.Kind != SurfaceStairs) continue;
                uint group = cell.Words[0];
                if (group == 0 || cell.Coords[0] != 0 || cell.Coords[1] != 0 ||
                    cell.Coords[2] != 0 || cell.Coords[3] > 1)
                    throw new InvalidOperationException("construction stairs coordinate");
                if (cell.Coords[3] == 0)
                {
                    first.Add(group, cell);
                    order.Add(group);
                }
                else second.Add(group, cell);
            }
            if (order.Count != second.Count) throw new InvalidOperationException("construction stairs incomplete recipe");
            foreach (uint group in order)
                if (!second.ContainsKey(group)) throw new InvalidOperationException("construction stairs incomplete recipe");
            var recipe = new uint[StairApplyWords];
            foreach (uint group in order)
            {
                Array.Copy(first[group].Words, 0, recipe, 0, SurfaceWords);
                Array.Copy(second[group].Words, 1, recipe, SurfaceWords, StairApplyWords - SurfaceWords);
                ulong failedBasement;
                if (recipe[1] != 0 && unchecked((int)recipe[24]) < 0 &&
                    sBasementFailures.TryGetValue(lot, out failedBasement))
                    throw new InvalidOperationException("construction stairs waiting for basement revision=" + failedBasement);
                int status = SurfaceRequest(StairApply, ref lot, SurfaceStairs, null, recipe);
                if (status != 1) throw new InvalidOperationException("construction stairs apply revision=" + revision +
                    " group=" + group + " present=" + recipe[1] + " status=" + status);
                if (lot == sSurfaceLot && sStairBaseline != null)
                {
                    if (recipe[1] == 0) sStairBaseline.Remove(group);
                    else sStairBaseline[group] = (uint[])recipe.Clone();
                }
            }
            if (order.Count != 0)
            {
                MarkReplicatedDisplayFloors(lot);
                QueueReplicatedLotVisibility(lot);
                Log("construction stairs applied revision=" + revision + " lot=" + lot + " groups=" + order.Count);
            }
        }

        private static void ApplyStairRailingPairs(ulong lot, List<SurfaceCell> cells, ulong revision)
        {
            var first = new Dictionary<ulong, SurfaceCell>();
            var second = new Dictionary<ulong, SurfaceCell>();
            var order = new List<ulong>();
            foreach (SurfaceCell cell in cells)
            {
                if (cell.Kind != SurfaceStairRailings) continue;
                ulong key = RailingIdentity(cell.Words[0], cell.Words[1]);
                if (cell.Words[0] == 0 || cell.Words[1] == 0 || cell.Coords[0] != 0 || cell.Coords[1] != 0 ||
                    cell.Coords[2] != 0 || cell.Coords[3] > 1)
                    throw new InvalidOperationException("construction stair railings coordinate");
                if (cell.Coords[3] == 0)
                {
                    first.Add(key, cell);
                    order.Add(key);
                }
                else second.Add(key, cell);
            }
            if (order.Count != second.Count)
                throw new InvalidOperationException("construction stair railings incomplete recipe");
            foreach (ulong key in order)
                if (!second.ContainsKey(key))
                    throw new InvalidOperationException("construction stair railings incomplete recipe");
            var recipe = new uint[RailingApplyWords];
            foreach (ulong key in order)
            {
                Array.Copy(first[key].Words, 0, recipe, 0, SurfaceWords);
                Array.Copy(second[key].Words, 2, recipe, SurfaceWords, RailingApplyWords - SurfaceWords);
                int status = SurfaceRequest(StairRailingApply, ref lot, SurfaceStairRailings, null, recipe);
                if (status != 1) throw new InvalidOperationException("construction stair railing apply revision=" + revision +
                    " parent=" + recipe[0] + " railing=" + recipe[1] + " present=" + recipe[2] + " status=" + status);
                if (lot == sSurfaceLot && sStairRailingBaseline != null)
                {
                    if (recipe[2] == 0) sStairRailingBaseline.Remove(key);
                    else sStairRailingBaseline[key] = (uint[])recipe.Clone();
                }
            }
            if (order.Count != 0)
                Log("construction stair railings applied revision=" + revision + " lot=" + lot + " groups=" + order.Count);
        }
    }
}
#endif
