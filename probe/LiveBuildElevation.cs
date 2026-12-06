#if NATIVE_BUILD_TRACE
using System;
using System.Collections.Generic;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const int SurfaceElevation = 8;
        private const uint ElevationStart = 47, ElevationPoll = 48, ElevationRead = 49,
            ElevationWrite = 50, ElevationFinish = 51, ElevationBegin = 52;
        private static readonly Dictionary<uint, uint> sElevationBefore = new Dictionary<uint, uint>();
        private static readonly uint[] sElevationPoll = new uint[512];
        private static bool sElevationReady;

        private static bool EnsureElevationCapture(ulong lot)
        {
            if (!sElevationReady) sElevationReady = SurfaceRequest(ElevationStart, ref lot, SurfaceElevation, null, null) == 1;
            return sElevationReady;
        }

        private static void ReadElevatedEdits()
        {
            if (!sElevationReady) return;
            for (int batch = 0; batch < 256; ++batch)
            {
                ulong lot = sSurfaceLot;
                int count = SurfaceRequest(ElevationPoll, ref lot, SurfaceElevation, null, sElevationPoll);
                if (count < 0)
                {
                    sElevationBefore.Clear();
                    Log("construction elevated vertex capture overflow");
                }
                if (count <= 0) return;
                for (int i = 0; i < count * 4; i += 4)
                {
                    ulong capturedLot = sElevationPoll[i] | ((ulong)sElevationPoll[i + 1] << 32);
                    uint point = sElevationPoll[i + 2];
                    if (sSurfaceLot != 0 && capturedLot == sSurfaceLot && !sElevationBefore.ContainsKey(point))
                        sElevationBefore.Add(point, sElevationPoll[i + 3]);
                }
                if (count < sElevationPoll.Length / 4) return;
            }
        }

        private static void CollectElevatedChanges(ulong lot, List<SurfaceCell> changed)
        {
            foreach (KeyValuePair<uint, uint> before in sElevationBefore)
            {
                if (unchecked((sbyte)(before.Key >> 16)) <= 0) continue;
                var cell = new SurfaceCell { Kind = SurfaceElevation };
                for (int index = 0; index < 3; ++index)
                    cell.Coords[index] = (byte)(before.Key >> (index * 8));
                if (SurfaceRequest(ElevationRead, ref lot, SurfaceElevation, cell.Coords, cell.Words) == 1 &&
                    cell.Words[0] != before.Value) changed.Add(cell);
            }
            sElevationBefore.Clear();
        }

        private static int ApplyElevatedVertices(ulong lot, List<SurfaceCell> cells)
        {
            var vertices = new List<SurfaceCell>();
            foreach (SurfaceCell cell in cells)
                if (cell.Kind == SurfaceElevation) vertices.Add(cell);
            if (vertices.Count == 0) return 0;
            if (!EnsureElevationCapture(lot)) throw new InvalidOperationException("construction elevated vertex bridge");
            var prepared = new List<byte>();
            foreach (SurfaceCell cell in vertices)
            {
                if (prepared.Contains(cell.Coords[2])) continue;
                if (SurfaceRequest(38, ref lot, SurfaceFloor, cell.Coords, null) != 1)
                    throw new InvalidOperationException("construction elevated vertex level=" + cell.Coords[2]);
                prepared.Add(cell.Coords[2]);
            }
            var current = new uint[1];
            int changed = 0, refreshed = 1;
            bool batch = false;
            try
            {
                foreach (SurfaceCell cell in vertices)
                {
                    if (SurfaceRequest(ElevationRead, ref lot, SurfaceElevation, cell.Coords, current) != 1)
                        throw new InvalidOperationException("construction elevated vertex read");
                    if (current[0] == cell.Words[0]) continue;
                    if (!batch)
                    {
                        batch = SurfaceRequest(ElevationBegin, ref lot, SurfaceElevation, null, null) == 1;
                        if (!batch) throw new InvalidOperationException("construction elevated vertex batch");
                    }
                    if (SurfaceRequest(ElevationWrite, ref lot, SurfaceElevation, cell.Coords, cell.Words) != 1)
                        throw new InvalidOperationException("construction elevated vertex apply");
                    ++changed;
                }
            }
            finally
            {
                if (batch) refreshed = SurfaceRequest(ElevationFinish, ref lot, SurfaceElevation, null, null);
            }
            if (refreshed != 1) throw new InvalidOperationException("construction elevated vertex refresh status=" + refreshed);
            if (lot == sSurfaceLot)
                foreach (SurfaceCell cell in vertices)
                    sElevationBefore.Remove((uint)cell.Coords[0] | ((uint)cell.Coords[1] << 8) | ((uint)cell.Coords[2] << 16));
            return changed;
        }
    }
}
#endif
