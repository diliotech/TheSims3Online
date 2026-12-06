#if NATIVE_BUILD_TRACE
using System;
using System.Collections.Generic;
using System.Globalization;
using Sims3.Gameplay.Actors;
using Sims3.SimIFace;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const uint BuildWallFrame = 0xffffffd9;
        private const int MaxWallBatch = 512;
        private sealed class WallSegment
        {
            internal sbyte[] Points;
            internal uint[] Descriptor;
            internal bool Present;
            internal bool FirstPresent;
        }
        private sealed class WallPacket
        {
            internal ulong Sim, Revision, Hash;
            internal int BasementRetries;
        }
        private static readonly Dictionary<ulong, WallSegment> sWallObserved = new Dictionary<ulong, WallSegment>();
        private static readonly Dictionary<ulong, bool> sWallLastConfirmed = new Dictionary<ulong, bool>();
        private static readonly Queue<WallPacket> sWallIncoming = new Queue<WallPacket>();
        private static WallPacket sBasementRetry;
        private static ulong sWallLot, sWallRevision, sWallUploadId, sWallUploadHash;
        private static string sWallUpload;
        private static bool sWallNativeReady, sWallCommitPending;
        private static bool sPoolCaptureReady, sPoolCompoundEdit;
        private static int sQueuedStructureBatches;
        private static readonly Queue<SurfaceBatch> sReadyStructureWalls = new Queue<SurfaceBatch>();
        private static uint sWallUndo, sWallRedo;
        private static readonly sbyte[] sWallPollPoints = new sbyte[6];
        private static readonly uint[] sWallPollDescriptor = new uint[4];

        private static unsafe int NativeWallRequest(uint command, ref ulong lot, ref int kind, sbyte[] points, uint[] descriptor)
        {
            Sim actor = Sim.ActiveActor;
            if (sBufferPtr == null || actor == null) return command == 4 ? -1 : 0;
            byte* request = sBufferPtr + 9400;
            *(uint*)(request + 4) = command;
            *(ulong*)(request + 8) = actor.ObjectId.Value;
            *(int*)(request + 20) = kind;
            *(ulong*)(request + 24) = lot;
            if (command == 3 || command == 4)
                for (int i = 0; i < 6; i++) ((sbyte*)(request + 32))[i] = points[i];
            if (command == 3)
                for (int i = 0; i < 4; i++) ((uint*)(request + 40))[i] = descriptor[i];
            *(uint*)request = 0x314C4157;
            try
            {
                // The overlay services the mailbox in this native getter on the simulation thread.
                Objects.GetPosition(actor.ObjectId);
                if (*(uint*)request != 2) return command == 4 ? -1 : 0;
                int result = *(int*)(request + 16);
                if (command == 18 && result > 0) lot = *(ulong*)(request + 24);
                if (command == 2 && result > 0)
                {
                    kind = *(int*)(request + 20);
                    lot = *(ulong*)(request + 24);
                    for (int i = 0; i < 6; i++) points[i] = ((sbyte*)(request + 32))[i];
                    for (int i = 0; i < 4; i++) descriptor[i] = ((uint*)(request + 40))[i];
                }
                return result;
            }
            finally { *(uint*)request = 0; }
        }

        private static bool EnsureNativeBuildWalls()
        {
            if (sWallNativeReady) return true;
            ulong lot = 0;
            int kind = 0;
            sWallNativeReady = NativeWallRequest(1, ref lot, ref kind, null, null) == 1;
            Log("construction native wall hooks ready=" + sWallNativeReady);
            return sWallNativeReady;
        }

        private static void ResetBuildWalls()
        {
            ResetBuildSurfaces();
            sWallObserved.Clear();
            sWallLastConfirmed.Clear();
            sWallIncoming.Clear();
            sBasementRetry = null;
            sWallLot = sWallRevision = sWallUploadId = 0;
            sWallUndo = sWallRedo = 0;
            sWallUpload = null;
            sWallNativeReady = sWallCommitPending = false;
            sPoolCaptureReady = sPoolCompoundEdit = false;
            sQueuedStructureBatches = 0;
            sReadyStructureWalls.Clear();
        }

        private static bool BeginWallEditor(ulong lot)
        {
            if (!EnsureNativeBuildWalls()) return false;
            sWallLot = 0;
            ReadNativeWallChanges();
            int unused = 0;
            sPoolCaptureReady = NativeWallRequest(17, ref lot, ref unused, null, null) == 1;
            ReadPoolChanges();
            sPoolCompoundEdit = false;
            sWallLot = lot;
            sWallObserved.Clear();
            sWallLastConfirmed.Clear();
            sWallUndo = sWallRedo = 0;
            sWallCommitPending = false;
            BeginSurfaceEditor(lot);
            return true;
        }

        private static void ConfirmWallEdit(uint undo, uint redo)
        {
            if (sWallLot == 0 || (undo == sWallUndo && redo == sWallRedo)) return;
            sWallUndo = undo;
            sWallRedo = redo;
            sWallCommitPending = true;
            sSurfaceCommitPending = true;
        }

        private static ulong WallKey(sbyte[] points)
        {
            uint first = PackWallPoint(points, 0), second = PackWallPoint(points, 3);
            return ((ulong)Math.Min(first, second) << 24) | Math.Max(first, second);
        }

        private static uint PackWallPoint(sbyte[] points, int offset)
        {
            return (uint)(unchecked((byte)points[offset]) |
                (unchecked((byte)points[offset + 1]) << 8) | (unchecked((byte)points[offset + 2]) << 16));
        }

        private static void ReadNativeWallChanges()
        {
            if (!sWallNativeReady) return;
            ulong lot = 0;
            int operation = 0;
            while (true)
            {
                int result = NativeWallRequest(2, ref lot, ref operation, sWallPollPoints, sWallPollDescriptor);
                if (result == 0) return;
                if (result < 0)
                {
                    sWallObserved.Clear();
                    sWallCommitPending = false;
                    sWallLot = 0;
                    Log("construction capture lost native wall events");
                    return;
                }
                if (sWallLot == 0 || lot != sWallLot) continue;
                var segment = new WallSegment { Points = new sbyte[6], Descriptor = new uint[4],
                    Present = operation == 1, FirstPresent = operation == 1 };
                Array.Copy(sWallPollPoints, segment.Points, 6);
                Array.Copy(sWallPollDescriptor, segment.Descriptor, 4);
                if (!UnitWallSegment(segment.Points)) continue;
                ulong key = WallKey(segment.Points);
                WallSegment previous;
                if (sWallObserved.TryGetValue(key, out previous))
                {
                    segment.FirstPresent = previous.FirstPresent;
                    if (!segment.Present) segment.Descriptor = previous.Descriptor;
                }
                sWallObserved[key] = segment;
            }
        }

        private static bool UnitWallSegment(sbyte[] points)
        {
            int dx = Math.Abs(points[0] - points[3]), dz = Math.Abs(points[1] - points[4]);
            return points[2] == points[5] && dx <= 1 && dz <= 1 && dx + dz != 0;
        }

        private static bool WallExists(ulong lot, sbyte[] points)
        {
            int kind = 0;
            int value = NativeWallRequest(4, ref lot, ref kind, points, null);
            if (value >= 0) return value != 0;
            if (points[0] != points[3] && points[1] != points[4])
                throw new InvalidOperationException("native diagonal wall lookup unavailable");
            int x = Math.Min(points[0], points[3]), z = Math.Min(points[1], points[4]);
            var a = new LotLocation(x - (points[0] == points[3] ? 1 : 0),
                z - (points[1] == points[4] ? 1 : 0), points[2], 0);
            var b = new LotLocation(x, z, points[2], 0);
            return World.WallExistsBetween(lot, a, b);
        }

        private static string WallWirePath(ulong sim, ulong rev)
        { return sPlayerSessionDirectory + "\\actions\\walls-" + sim + "-" + rev + ".wire"; }

        private sealed class WallRoomSample
        {
            private int mMinX = 127, mMinZ = 127, mMaxX = -128, mMaxZ = -128;
            private sbyte mLevel;
            private bool mMixedLevels;

            internal void Include(sbyte[] segment)
            {
                if (mMinX != 127 && mLevel != segment[2]) mMixedLevels = true;
                mMinX = Math.Min(mMinX, Math.Min(segment[0], segment[3]));
                mMaxX = Math.Max(mMaxX, Math.Max(segment[0], segment[3]));
                mMinZ = Math.Min(mMinZ, Math.Min(segment[1], segment[4]));
                mMaxZ = Math.Max(mMaxZ, Math.Max(segment[1], segment[4]));
                mLevel = segment[2];
            }

            internal void LogRoom(ulong lot, ulong revision)
            {
                if (mMixedLevels || mMinX == mMaxX || mMinZ == mMaxZ) return;
                int x = (mMinX + mMaxX) / 2, z = (mMinZ + mMaxZ) / 2;
                var inside = new LotLocation(x, z, mLevel, 0);
                var outside = new LotLocation(Math.Max(0, mMinX - 1), z, mLevel, 0);
                short light = World.GetRoomId(lot, inside, eRoomDefinition.LightBlocking);
                short outsideLight = World.GetRoomId(lot, outside, eRoomDefinition.LightBlocking);
                short placement = World.GetRoomId(lot, inside, eRoomDefinition.PlacementBlocking);
                short outsidePlacement = World.GetRoomId(lot, outside, eRoomDefinition.PlacementBlocking);
                RoomInfo interior = World.GetInformationAboutRoom(lot, light, eRoomDefinition.LightBlocking).roomData;
                RoomInfo exterior = World.GetInformationAboutRoom(lot, outsideLight, eRoomDefinition.LightBlocking).roomData;
                Log("construction room sample revision=" + revision + " x=" + x + " z=" + z +
                    " level=" + mLevel + " light=" + light + "/" + outsideLight +
                    " placement=" + placement + "/" + outsidePlacement +
                    " flags=" + interior.flags + "/" + exterior.flags +
                    " quadrants=" + interior.sizeInTileQuadrants + "/" + exterior.sizeInTileQuadrants);
            }
        }

        private static void PollBuildWalls()
        {
            if (!PlayerNetworkTransportEnabled || !PlayerBootstrapComplete || MultiplayerSessionFailed) return;
            if (sBasementRetry != null)
            {
                WallPacket retry = sBasementRetry;
                sBasementRetry = null;
                ApplyWallPacket(retry);
            }
            else if (sWallIncoming.Count > 0) ApplyWallPacket(sWallIncoming.Dequeue());
            ReadNativeWallChanges();
            ReadPoolChanges();
            if (sPoolCompoundEdit && sWallCommitPending)
            {
                sPoolCompoundEdit = false;
                try
                {
                    var perimeter = new List<WallSegment>();
                    bool queued = QueueWaterTiles(sWallLot, perimeter);
                    if (queued || sStructureCaptureLost)
                    {
                        sWallCommitPending = false;
                        try
                        {
                            if (queued)
                            {
                                CollectConfirmedWalls(perimeter);
                                var finishes = new List<SurfaceCell>();
                                CollectPerimeterWallpapers(sWallLot, perimeter, finishes, "water");
                                if (finishes.Count != 0)
                                    sSurfaceBatches.Enqueue(new SurfaceBatch { Lot = sWallLot, Cells = finishes });
                            }
                        }
                        finally
                        {
                            sWallObserved.Clear();
                            SkipPoolSurfaceEdit();
                            sStructureCaptureLost = false;
                        }
                        Log("construction pool/fountain compound edit observed lot=" + sWallLot);
                    }
                }
                catch (Exception error) { Log("construction pool baseline failed " + error); }
            }
            RefreshAuthorPoolRouting();
            RefreshAuthorStairRouting();
            PollBuildSurfaces();
            if (sWallUpload == null && sReadyStructureWalls.Count != 0)
            {
                SurfaceBatch structure = sReadyStructureWalls.Dequeue();
                EncodeWallSegments(structure.Lot, structure.FollowingWalls);
            }
            if (sWallUpload == null && sQueuedStructureBatches == 0 && sWallCommitPending) EncodeConfirmedWalls();
            if (sWallUpload == null) EncodeNextSurfaceBatch();
            if (sWallUpload == null) return;
            try
            {
                ulong sim = PlayerNetworkBase + (ulong)sPlayerSlot;
                WriteInteractionPayloadFile(WallWirePath(sim, sWallUploadId), sWallUpload);
                if (!PublishShared(BuildWallFrame, sim, sWallUploadId, sWallUploadHash)) return;
                Log("construction walls published revision=" + sWallUploadId);
                sWallUpload = null;
            }
            catch (Exception error) { Log("construction walls upload pending " + error.Message); }
        }

        private static void ReadPoolChanges()
        {
            if (!sPoolCaptureReady) return;
            for (int i = 0; i < MaxWallBatch; i++)
            {
                ulong lot = 0;
                int unused = 0;
                int result = NativeWallRequest(18, ref lot, ref unused, null, null);
                if (result < 0) sPoolCompoundEdit = sStructureCaptureLost = true;
                if (result <= 0) return;
                if (sWallLot != 0 && lot == sWallLot) sPoolCompoundEdit = true;
            }
        }

        private static void EncodeConfirmedWalls()
        {
            sWallCommitPending = false;
            if (sWallLot == 0 || sWallObserved.Count == 0) return;
            var changed = new List<WallSegment>();
            CollectConfirmedWalls(changed);
            EncodeWallSegments(sWallLot, changed);
        }

        private static void CollectConfirmedWalls(List<WallSegment> changed)
        {
            foreach (KeyValuePair<ulong, WallSegment> pair in sWallObserved)
            {
                WallSegment segment = pair.Value;
                bool exists = WallExists(sWallLot, segment.Points), previous;
                if (!sWallLastConfirmed.TryGetValue(pair.Key, out previous)) previous = !segment.FirstPresent;
                if (exists == previous) continue;
                if (exists && (segment.Descriptor[0] | segment.Descriptor[1] | segment.Descriptor[2] | segment.Descriptor[3]) == 0)
                {
                    Log("construction wall has no descriptor for segment=" + pair.Key);
                    continue;
                }
                if (exists != segment.Present)
                    Log("construction confirmed geometry differs from last native call segment=" + pair.Key + " exists=" + exists);
                segment.Present = exists;
                changed.Add(segment);
                sWallLastConfirmed[pair.Key] = exists;
            }
            sWallObserved.Clear();
        }

        private static void EncodeWallSegments(ulong lot, List<WallSegment> changed)
        {
            if (changed.Count == 0) return;
            if (changed.Count > MaxWallBatch) { Log("construction edit exceeds wall batch limit count=" + changed.Count); return; }
            ulong sim = PlayerNetworkBase + (ulong)sPlayerSlot;
            sWallUploadId = NextEpochSequence(ref sWallRevision);
            var writer = new WireWriter();
            var roomSample = new WallRoomSample();
            writer.Token("TS3WALL1");
            foreach (ulong value in new ulong[] { sim, sWallUploadId, lot, (ulong)changed.Count })
                writer.Token(value.ToString(CultureInfo.InvariantCulture));
            foreach (WallSegment segment in changed)
            {
                roomSample.Include(segment.Points);
                foreach (sbyte value in segment.Points) writer.Token(value.ToString(CultureInfo.InvariantCulture));
                writer.Token(segment.Present ? "1" : "0");
                foreach (uint value in segment.Descriptor)
                    writer.Token(segment.Present ? value.ToString(CultureInfo.InvariantCulture) : "0");
            }
            sWallUpload = writer.Text.ToString();
            sWallUploadHash = WireHash(sWallUpload);
            Log("construction confirmed walls lot=" + lot + " undo=" + sWallUndo + " redo=" + sWallRedo + " segments=" + changed.Count);
            roomSample.LogRoom(lot, sWallUploadId);
        }

        private static void ApplyWallPacket(WallPacket packet)
        {
            if (packet.Sim == PlayerNetworkBase + (ulong)sPlayerSlot &&
                (uint)(packet.Revision >> 32) == PlayerIncarnation(sPlayerSlot)) return;
            ulong lot = 0;
            try
            {
                if (!EnsureNativeBuildWalls()) throw new InvalidOperationException("wall native bridge unavailable");
                string text = ReadInteractionPayloadFile(WallWirePath(packet.Sim, packet.Revision));
                if (WireHash(text) != packet.Hash) throw new InvalidOperationException("wall checksum");
                var reader = new WireReader(text);
                string version = reader.Token();
                if ((version != "TS3WALL1" && version != "TS3SURF1" && version != "TS3SURF2") || UInt64.Parse(reader.Token()) != packet.Sim ||
                    UInt64.Parse(reader.Token()) != packet.Revision) throw new InvalidOperationException("wall identity");
                lot = UInt64.Parse(reader.Token());
                int count = Int32.Parse(reader.Token());
                if (count < 1 || count > MaxWallBatch) throw new InvalidOperationException("wall batch limit");
                if (version != "TS3WALL1")
                {
                    ApplySurfaceBatch(reader, lot, count, packet.Revision, version == "TS3SURF2");
                    return;
                }
                var walls = new List<WallSegment>(count);
                var roomSample = new WallRoomSample();
                for (int n = 0; n < count; n++)
                {
                    var segment = new sbyte[6];
                    var descriptor = new uint[4];
                    for (int i = 0; i < 6; i++) segment[i] = SByte.Parse(reader.Token(), CultureInfo.InvariantCulture);
                    if (!UnitWallSegment(segment)) throw new InvalidOperationException("unsupported wall geometry");
                    roomSample.Include(segment);
                    bool present = reader.Token() == "1";
                    for (int i = 0; i < 4; i++) descriptor[i] = UInt32.Parse(reader.Token(), CultureInfo.InvariantCulture);
                    walls.Add(new WallSegment { Points = segment, Descriptor = descriptor, Present = present });
                }
                reader.End();
                ulong failedBasement;
                if (sBasementFailures.TryGetValue(lot, out failedBasement))
                    foreach (WallSegment wall in walls)
                        if (wall.Points[2] < 0)
                            throw new InvalidOperationException("construction underground walls held after basement mask failure revision=" +
                                failedBasement);
                var requiredLevels = new List<int>();
                foreach (WallSegment wall in walls)
                {
                    int requiredLevel = wall.Points[2];
                    if (!wall.Present || requiredLevels.Contains(requiredLevel)) continue;
                    if (NativeWallRequest(37, ref lot, ref requiredLevel, null, null) != 1)
                        throw new InvalidOperationException("wall level unavailable level=" + requiredLevel);
                    requiredLevels.Add(requiredLevel);
                }
                var levels = new List<int>();
                int changed = 0, batchMode = 0, batchEnd = 1;
                bool opened = false;
                try
                {
                    foreach (WallSegment wall in walls)
                    {
                        if (WallExists(lot, wall.Points) == wall.Present) continue;
                        if (!opened)
                        {
                            opened = NativeWallRequest(35, ref lot, ref batchMode, null, null) == 1;
                            if (!opened) throw new InvalidOperationException("wall room batch could not start");
                        }
                        int operation = wall.Present ? 1 : 2;
                        if (NativeWallRequest(3, ref lot, ref operation, wall.Points, wall.Descriptor) != 1)
                            throw new InvalidOperationException("wall application failed segment=" + WallKey(wall.Points));
                        if (!levels.Contains(wall.Points[2])) levels.Add(wall.Points[2]);
                        changed++;
                    }
                }
                finally
                {
                    if (opened) batchEnd = NativeWallRequest(36, ref lot, ref batchMode, null, null);
                }
                if (batchEnd != 1) throw new InvalidOperationException("wall room batch could not finish");
                foreach (WallSegment wall in walls)
                    if (WallExists(lot, wall.Points) != wall.Present)
                        throw new InvalidOperationException("wall application did not match desired state segment=" + WallKey(wall.Points));
                RefreshPoolRoutingAfterWalls(lot);
                foreach (int level in levels)
                {
                    // Stock lot invalidation handles subterranean transitions.
                    // A basement wall packet can precede its floor geometry.
                    if (level < 0) continue;
                    int routingLevel = level;
                    if (NativeWallRequest(34, ref lot, ref routingLevel, null, null) != 1)
                        throw new InvalidOperationException("wall routing refresh failed level=" + level);
                }
                if (changed != 0) QueueReplicatedLotVisibility(lot);
                Log("construction walls applied revision=" + packet.Revision + " lot=" + lot + " changed=" + changed + " verified=" + count);
                roomSample.LogRoom(lot, packet.Revision);
            }
            catch (Exception error)
            {
                ulong failed;
                if (sBasementFailures.TryGetValue(lot, out failed) && failed == packet.Revision)
                {
                    if (++packet.BasementRetries <= 2)
                    {
                        sBasementRetry = packet;
                        Log("construction basement retry revision=" + failed + " attempt=" + packet.BasementRetries + " " + error.Message);
                        return;
                    }
                    Log("construction basement blocked lot=" + lot + " revision=" + failed + " " + error.Message);
                }
                Log("construction walls receive failed revision=" + packet.Revision + " " + error);
            }
        }
    }
}
#endif
