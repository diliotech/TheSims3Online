#if NATIVE_BUILD_TRACE
using System;
using System.Collections.Generic;
using System.Globalization;
using Sims3.SimIFace;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const int SurfaceRoof = 6, RoofPresent = 11, RoofLocalId = 12;
        private const uint RoofBounds = 29, RoofRead = 30, RoofApply = 31, RoofVerify = 32, RoofFinalize = 33;
        private static Dictionary<string, SurfaceCell> sRoofBaseline;

        private static string RoofKey(SurfaceCell cell)
        {
            var fields = new string[RoofPresent];
            for (int i = 0; i < fields.Length; ++i) fields[i] = cell.Words[i].ToString(CultureInfo.InvariantCulture);
            return String.Join(",", fields);
        }

        private static Dictionary<string, SurfaceCell> ReadRoofs(ulong lot)
        {
            var bounds = new uint[1];
            if (SurfaceRequest(RoofBounds, ref lot, SurfaceRoof, null, bounds) != 1 || bounds[0] > 4096) return null;
            var roofs = new Dictionary<string, SurfaceCell>();
            for (uint cursor = 1; cursor <= bounds[0];)
            {
                var cell = new SurfaceCell { Kind = SurfaceRoof };
                int status = SurfaceRequest(RoofRead, ref lot, SurfaceRoof, BitConverter.GetBytes(cursor), cell.Words);
                if (status == 0) break;
                uint localId = cell.Words[RoofLocalId];
                if (status != 1 || localId < cursor || localId > bounds[0]) return null;
                cursor = localId + 1;
                cell.Words[RoofLocalId] = 0;
                roofs[RoofKey(cell)] = cell;
            }
            return roofs;
        }

        private static void BeginRoofEditor(ulong lot)
        {
            sRoofBaseline = ReadRoofs(lot);
            if (sRoofBaseline == null) Log("construction roof baseline unavailable lot=" + lot);
        }

        private static void CollectRoofChanges(ulong lot, List<SurfaceCell> changed)
        {
            Dictionary<string, SurfaceCell> after = ReadRoofs(lot);
            if (after == null)
            {
                Log("construction roof snapshot unavailable lot=" + lot);
                return;
            }
            if (sRoofBaseline != null)
            {
                foreach (KeyValuePair<string, SurfaceCell> entry in sRoofBaseline)
                {
                    if (after.ContainsKey(entry.Key)) continue;
                    var removed = new SurfaceCell { Kind = SurfaceRoof };
                    Array.Copy(entry.Value.Words, removed.Words, SurfaceWords);
                    removed.Words[RoofPresent] = 0;
                    changed.Add(removed);
                }
                foreach (KeyValuePair<string, SurfaceCell> entry in after)
                    if (!sRoofBaseline.ContainsKey(entry.Key)) changed.Add(entry.Value);
            }
            sRoofBaseline = after;
        }

        private static int ReadRoofState(ulong lot, SurfaceCell cell, uint[] words)
        {
            Array.Copy(cell.Words, words, SurfaceWords);
            int status = SurfaceRequest(RoofVerify, ref lot, SurfaceRoof, null, words);
            if (status < 0) return status;
            if (status == 0) words[RoofPresent] ^= 1;
            return 1;
        }

        private static void AcceptRoofCell(SurfaceCell cell)
        {
            if (sRoofBaseline == null) return;
            string key = RoofKey(cell);
            if (cell.Words[RoofPresent] == 1) sRoofBaseline[key] = cell;
            else sRoofBaseline.Remove(key);
        }

        private static void LogRoofRoom(string phase, ulong lot, ulong revision, SurfaceCell cell)
        {
            try
            {
                float ax = BitConverter.ToSingle(BitConverter.GetBytes(cell.Words[0]), 0);
                float az = BitConverter.ToSingle(BitConverter.GetBytes(cell.Words[1]), 0);
                float bx = BitConverter.ToSingle(BitConverter.GetBytes(cell.Words[3]), 0);
                float bz = BitConverter.ToSingle(BitConverter.GetBytes(cell.Words[4]), 0);
                int x = Math.Max(0, (int)Math.Floor((ax + bx) * 0.5));
                int z = Math.Max(0, (int)Math.Floor((az + bz) * 0.5));
                sbyte level = checked((sbyte)((int)cell.Words[2] - 1));
                var tile = new LotLocation(x, z, level, 0);
                short light = World.GetRoomId(lot, tile, eRoomDefinition.LightBlocking);
                RoomInfo room = World.GetInformationAboutRoom(lot, light, eRoomDefinition.LightBlocking).roomData;
                bool sunny = (room.flags & (uint)eRoomInfoFlags.kRoomInfoFlagSunnyRoom) != 0;
                Log("construction roof room " + phase + " revision=" + revision + " lot=" + lot +
                    " present=" + cell.Words[RoofPresent] + " x=" + x + " z=" + z + " level=" + level +
                    " light=" + light + " sunny=" + sunny + " flags=" + room.flags +
                    " quadrants=" + room.sizeInTileQuadrants);
            }
            catch (Exception error) { Log("construction roof room sample failed " + error.Message); }
        }
    }
}
#endif
