#if NATIVE_BUILD_TRACE
using System;
using System.Collections.Generic;
using Sims3.Gameplay;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Core;
using Sims3.SimIFace;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const int SurfaceBasement = 10;
        private const uint BasementStart = 57, BasementPoll = 58, BasementRead = 59,
            BasementWrite = 60, BasementBegin = 61, BasementFinish = 62, BasementView = 71;
        private static readonly uint[] sBasementPoll = new uint[512];
        private static readonly Dictionary<uint, uint> sBasementBefore = new Dictionary<uint, uint>();
        private static readonly Dictionary<ulong, ulong> sBasementFailures = new Dictionary<ulong, ulong>();
        private sealed class ReplicatedLotView
        {
            internal readonly Dictionary<uint, bool> Tiles = new Dictionary<uint, bool>();
            internal readonly int[] TilesByLevel = new int[13];
            internal int BasementTiles;
        }
        private static readonly Dictionary<ulong, ReplicatedLotView> sReplicatedLotViews =
            new Dictionary<ulong, ReplicatedLotView>();
        private static ulong sBasementViewLot;
        private static int sBasementViewLevel;
        private static DateTime sNextBasementViewAttempt;
        private static DateTime sNextBasementVisitCheck;
        private static bool sBasementReady, sBasementCaptureLost, sBasementViewUnavailable;

        private static void RecordReplicatedLotView(ulong lot, List<SurfaceCell> cells)
        {
            ReplicatedLotView view;
            sReplicatedLotViews.TryGetValue(lot, out view);
            foreach (SurfaceCell cell in cells)
            {
                int level = unchecked((sbyte)cell.Coords[2]);
                bool present;
                if (cell.Kind == SurfaceBasement && level >= -7 && level < 0)
                    present = cell.Words[0] != 0;
                else if (cell.Kind == SurfaceStructure && level >= 0 && level < 5)
                {
                    // Ordinary foundations support their slab on the story above the base tile.
                    ++level;
                    present = cell.Words[4] == 1 || cell.Words[4] == 2;
                }
                else continue;
                uint key = (uint)cell.Coords[0] | ((uint)cell.Coords[1] << 8) |
                    ((uint)(level + 7) << 16) | ((uint)cell.Coords[3] << 24);
                if (!present)
                {
                    if (view != null && view.Tiles.Remove(key))
                    {
                        --view.TilesByLevel[level + 7];
                        if (level < 0) --view.BasementTiles;
                    }
                    continue;
                }
                if (view == null)
                {
                    view = new ReplicatedLotView();
                    sReplicatedLotViews.Add(lot, view);
                }
                if (!view.Tiles.ContainsKey(key))
                {
                    view.Tiles.Add(key, true);
                    ++view.TilesByLevel[level + 7];
                    if (level < 0) ++view.BasementTiles;
                }
            }
            if (view != null && view.Tiles.Count == 0) sReplicatedLotViews.Remove(lot);
        }

        private static void PollReplicatedBasementVisits()
        {
            if (!PlayerModeEnabled || sReplicatedLotViews.Count == 0 || sPlayerSims.Count < 2) return;
            DateTime now = DateTime.UtcNow;
            if (now < sNextBasementVisitCheck) return;
            sNextBasementVisitCheck = now.AddMilliseconds(500);
            foreach (KeyValuePair<int, SimDescription> player in sPlayerSims)
            {
                Sim visitor = player.Value.CreatedSim;
                if (visitor == null || !visitor.InWorld || visitor.Household == null) continue;
                Lot lot = visitor.LotCurrent;
                ReplicatedLotView view;
                if (lot == null || lot == visitor.LotHome || !lot.IsResidentialLot ||
                    !sReplicatedLotViews.TryGetValue(lot.LotId, out view) || view.BasementTiles == 0) continue;
                foreach (KeyValuePair<int, Household> host in sPlayerHouseholds)
                {
                    if (host.Key == player.Key || host.Value == visitor.Household || host.Value.LotHome != lot) continue;
                    Lot assignedHome;
                    if (!sPlayerSims.ContainsKey(host.Key) || !sPlayerLots.TryGetValue(host.Key, out assignedHome) ||
                        assignedHome != lot || LotManager.GetLotAtPoint(visitor.Position) != lot ||
                        visitor.IsGreetedOnLot(lot)) break;
                    // Multiplayer placement can put a guest on the residential lot
                    // before a stock introduction has granted access to its rooms.
                    visitor.GreetSimOnLot(lot);
                    Log("construction basement visitor greeted slot=" + player.Key + " host=" + host.Key +
                        " lot=" + lot.LotId + " verified=" + visitor.IsGreetedOnLot(lot));
                    break;
                }
            }
        }

        private static void PollReplicatedBasementView()
        {
            if (sBasementViewUnavailable || (sBasementViewLot == 0 && sReplicatedLotViews.Count == 0)) return;
            Lot focus = GameStates.IsLiveState && !NativeBuyTrialActive() ? LotManager.FocusLot : null;
            ulong target = 0;
            int level = 0;
            ReplicatedLotView view;
            if (focus != null && focus != LotManager.ActiveLot &&
                sReplicatedLotViews.TryGetValue(focus.LotId, out view) &&
                LotManager.GetLotAtPoint(CameraController.GetTarget()) == focus)
            {
                level = World.LotGetDisplayLevelInfo(focus.LotId).mCurrent;
                if (level >= -7 && level <= 5 && view.TilesByLevel[level + 7] > 0) target = focus.LotId;
            }
            if (target == sBasementViewLot && (target == 0 || level == sBasementViewLevel)) return;

            ulong previous = sBasementViewLot;
            if (previous != 0 && previous != target)
            {
                ulong clear = 0;
                if (SurfaceRequest(BasementView, ref clear, 0, null, null) != 1) return;
                sBasementViewLot = 0;
                QueueReplicatedLotVisibility(previous);
                Lot active = LotManager.ActiveLot;
                if (active != null) QueueReplicatedLotVisibility(active.LotId);
            }
            if (target == 0)
            {
                sNextBasementViewAttempt = DateTime.MinValue;
                return;
            }
            DateTime now = DateTime.UtcNow;
            if (now < sNextBasementViewAttempt) return;
            int status = SurfaceRequest(BasementView, ref target, level, null, null);
            if (status != 1)
            {
                sNextBasementViewAttempt = now.AddMilliseconds(500);
                if (status < 0)
                {
                    sBasementViewUnavailable = true;
                    Log("construction scoped lot view unavailable status=" + status);
                }
                return;
            }
            sNextBasementViewAttempt = DateTime.MinValue;
            sBasementViewLot = target;
            sBasementViewLevel = level;
            QueueReplicatedLotVisibility(target);
            Log("construction scoped lot view lot=" + target + " level=" + level);
        }

        private static void ResetReplicatedBasementView()
        {
            sReplicatedLotViews.Clear();
            if (sBasementViewLot != 0)
            {
                ulong clear = 0;
                SurfaceRequest(BasementView, ref clear, 0, null, null);
                sBasementViewLot = 0;
            }
            sBasementViewLevel = 0;
            sNextBasementViewAttempt = DateTime.MinValue;
            sNextBasementVisitCheck = DateTime.MinValue;
            sBasementViewUnavailable = false;
        }

        private static bool EnsureBasementCapture(ulong lot)
        {
            if (!sBasementReady) sBasementReady = SurfaceRequest(BasementStart, ref lot, SurfaceBasement, null, null) == 1;
            return sBasementReady;
        }

        private static void ReadBasementEdits()
        {
            if (!sBasementReady) return;
            for (int batch = 0; batch < 256; ++batch)
            {
                ulong lot = sSurfaceLot;
                int count = SurfaceRequest(BasementPoll, ref lot, SurfaceBasement, null, sBasementPoll);
                if (count < 0)
                {
                    sBasementCaptureLost = true;
                    sBasementBefore.Clear();
                    Log("construction basement capture overflow");
                }
                if (count <= 0) return;
                for (int i = 0; i < count * 4; i += 4)
                {
                    ulong capturedLot = sBasementPoll[i] | ((ulong)sBasementPoll[i + 1] << 32);
                    uint point = sBasementPoll[i + 2];
                    if (capturedLot != 0 && capturedLot == sSurfaceLot && !sBasementBefore.ContainsKey(point))
                        sBasementBefore.Add(point, sBasementPoll[i + 3]);
                }
                if (count < sBasementPoll.Length / 4) return;
            }
        }

        private static List<SurfaceCell> CollectBasementChanges(ulong lot)
        {
            var changes = new List<SurfaceCell>();
            foreach (KeyValuePair<uint, uint> before in sBasementBefore)
            {
                var cell = new SurfaceCell { Kind = SurfaceBasement };
                for (int i = 0; i < 3; ++i) cell.Coords[i] = (byte)(before.Key >> (i * 8));
                if (SurfaceRequest(BasementRead, ref lot, SurfaceBasement, cell.Coords, cell.Words) != 1)
                    sBasementCaptureLost = true;
                else if (cell.Words[0] != before.Value) changes.Add(cell);
            }
            sBasementBefore.Clear();
            return changes;
        }

        private static void ApplyBasementMasks(ulong lot, List<SurfaceCell> cells, ulong revision)
        {
            var changes = new List<SurfaceCell>();
            foreach (SurfaceCell cell in cells)
                if (cell.Kind == SurfaceBasement) changes.Add(cell);
            if (changes.Count == 0) return;
            ulong failed;
            bool retrying = sBasementFailures.TryGetValue(lot, out failed);
            if (retrying && failed != revision)
                throw new InvalidOperationException("construction basement dependency failed revision=" + failed);
            sBasementFailures[lot] = revision;
            if (!EnsureBasementCapture(lot)) throw new InvalidOperationException("construction basement bridge");

            var prepared = new List<byte>();
            foreach (SurfaceCell cell in changes)
            {
                if (cell.Words[0] == 0 || prepared.Contains(cell.Coords[2])) continue;
                if (SurfaceRequest(38, ref lot, SurfaceFloor, cell.Coords, null) != 1)
                    throw new InvalidOperationException("construction basement level=" + unchecked((sbyte)cell.Coords[2]));
                prepared.Add(cell.Coords[2]);
            }
            var current = new uint[1];
            bool opened = false;
            int finished = 1;
            try
            {
                if (retrying)
                {
                    opened = SurfaceRequest(BasementBegin, ref lot, SurfaceBasement, null, null) == 1;
                    if (!opened) throw new InvalidOperationException("construction basement mask retry batch");
                }
                foreach (SurfaceCell cell in changes)
                {
                    if (SurfaceRequest(BasementRead, ref lot, SurfaceBasement, cell.Coords, current) != 1)
                        throw new InvalidOperationException("construction basement mask read");
                    if (current[0] == cell.Words[0]) continue;
                    if (!opened)
                    {
                        opened = SurfaceRequest(BasementBegin, ref lot, SurfaceBasement, null, null) == 1;
                        if (!opened) throw new InvalidOperationException("construction basement mask batch");
                    }
                    if (SurfaceRequest(BasementWrite, ref lot, SurfaceBasement, cell.Coords, cell.Words) != 1)
                        throw new InvalidOperationException("construction basement mask apply");
                }
            }
            finally
            {
                if (opened) finished = SurfaceRequest(BasementFinish, ref lot, SurfaceBasement, null, null);
            }
            if (finished != 1) throw new InvalidOperationException("construction basement mask refresh status=" + finished);
        }

        private static void ConfirmBasementMasks(ulong lot, ulong revision)
        {
            ulong failed;
            if (sBasementFailures.TryGetValue(lot, out failed) && failed == revision) sBasementFailures.Remove(lot);
        }

        private static void RefreshBasementRoutesAfterFloor(ulong lot, List<SurfaceCell> cells)
        {
            if (!sBasementReady) return;
            var levels = new List<int>();
            var mask = new uint[1];
            var tile = new byte[4];
            foreach (SurfaceCell cell in cells)
            {
                int level = unchecked((sbyte)cell.Coords[2]);
                if (cell.Kind != SurfaceFloor || level >= 0 || cell.Coords[3] >= 4 ||
                    (cell.Words[0] | cell.Words[1] | cell.Words[2] | cell.Words[3]) == 0 ||
                    levels.Contains(level)) continue;
                Array.Copy(cell.Coords, tile, 3);
                if (SurfaceRequest(BasementRead, ref lot, SurfaceBasement, tile, mask) != 1 ||
                    (mask[0] & (1u << cell.Coords[3])) == 0) continue;
                if (SurfaceRequest(34, ref lot, level, tile, null) != 1)
                    throw new InvalidOperationException("construction basement route graph unavailable level=" + level);
                levels.Add(level);
                Log("construction basement routing verified lot=" + lot + " level=" + level);
            }
        }

        private static void DiscardUnverifiedBasementWalls()
        {
            var discarded = new List<ulong>();
            foreach (KeyValuePair<ulong, WallSegment> entry in sWallObserved)
                if (entry.Value.Points[2] < 0) discarded.Add(entry.Key);
            foreach (ulong key in discarded) sWallObserved.Remove(key);
        }
    }
}
#endif
