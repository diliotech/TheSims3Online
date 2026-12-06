#if NATIVE_BUILD_TRACE
using System;
using System.Collections.Generic;
using System.Globalization;
using Sims3.Gameplay;
using Sims3.Gameplay.Actors;
using Sims3.SimIFace;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const int SurfaceWords = 20;
        private const int SurfaceFloor = 1, SurfaceGround = 2, SurfacePond = 3;
        private const uint SurfaceStart = 5, SurfacePoll = 6, SurfaceRead = 7, SurfaceApply = 8,
            SurfaceFinalize = 9, SurfaceReadRows = 10, SurfaceDimensions = 11;

        private sealed class SurfaceCell
        {
            internal int Kind;
            internal readonly byte[] Coords = new byte[4];
            internal readonly uint[] Words = new uint[SurfaceWords];
            internal FloorRecipe CapturedRecipe;
        }

        private sealed class SurfaceBatch
        {
            internal ulong Lot;
            internal List<SurfaceCell> Cells;
            internal int Next;
            internal List<WallSegment> FollowingWalls;
        }

        private static readonly Dictionary<uint, SurfaceCell> sFloorEdits = new Dictionary<uint, SurfaceCell>();
        private static readonly byte[] sFloorPollCoords = new byte[4];
        private static readonly uint[] sFloorPollWords = new uint[SurfaceWords];
        private static readonly Queue<SurfaceBatch> sSurfaceBatches = new Queue<SurfaceBatch>();
        private static bool sFloorReady, sSurfaceCommitPending;
        private static ulong sSurfaceLot;
        private static int sSurfaceWidth, sSurfaceDepth;
        private static uint[] sGroundBaseline, sPondBaseline;

        private static unsafe int SurfaceRequest(uint command, ref ulong lot, int kind, byte[] coords, uint[] words)
        {
            Sim actor = Sim.ActiveActor;
            if (sBufferPtr == null || actor == null) return 0;
            byte* request = sBufferPtr + 9400;
            *(uint*)(request + 4) = command;
            *(ulong*)(request + 8) = actor.ObjectId.Value;
            *(int*)(request + 20) = kind;
            *(ulong*)(request + 24) = lot;
            for (int i = 0; i < 6; i++) request[32 + i] = coords == null || i >= coords.Length ? (byte)0 : coords[i];
            if (command == SurfaceApply || command == PaintWriteRun || command == PaintReadRun ||
                command == WallpaperApply || command == RoofApply || command == RoofVerify || command == StructureStage)
                for (int i = 0; i < SurfaceWords; i++) ((uint*)(request + 40))[i] = words[i];
            if (command == PaintReadLayer) *(uint*)(request + 40) = words[0];
            if (command == BasementWrite) *(uint*)(request + 40) = words[0];
            if (command == StairApply)
                for (int i = 0; i < StairApplyWords; i++) ((uint*)(request + 40))[i] = words[i];
            if (command == StairRailingApply)
                for (int i = 0; i < RailingApplyWords; i++) ((uint*)(request + 40))[i] = words[i];
            if (command == StairAuthorRouting) *(uint*)(request + 40) = words[0];
            if (command == ElevationWrite || command == WaterElevationWrite) *(uint*)(request + 40) = words[0];
            if (command == 34) *(uint*)(request + 40) = words == null ? 0 : words[0];
            if (command == 24 || command == 44 || command == 45 || command == 46 || command == 64)
            {
                int count = command == 45 ? 2 + kind * 2 : 2;
                for (int i = 0; i < count; ++i) ((uint*)(request + 40))[i] = words[i];
            }
            if (command == 69 && kind == 1)
                for (int i = 0; i < 6; ++i) ((uint*)(request + 40))[i] = words[i];
            if (command == FloorRecipeOpen || command == FloorRecipeBegin || command == FloorRecipeWrite)
            {
                int count = command == FloorRecipeOpen ? 4 : command == FloorRecipeBegin ? 5 : 2 + ((int)words[1] + 1) / 2;
                for (int i = 0; i < count; i++) ((uint*)(request + 40))[i] = words[i];
            }
            *(uint*)request = 0x314C4157;
            try
            {
                Objects.GetPosition(actor.ObjectId);
                if (*(uint*)request != 2) return 0;
                int result = *(int*)(request + 16);
                if (result <= 0) return result;
                if (command == SurfacePoll || command == WallpaperPoll || command == StructurePoll)
                {
                    lot = *(ulong*)(request + 24);
                    for (int i = 0; i < coords.Length; i++) coords[i] = request[32 + i];
                }
                int count = command == 64 ? 2 : command == 69 && kind == 1 ? 1 : command == 44 ? result * 6 :
                    command == ElevationPoll || command == BasementPoll ? result * 4 :
                    command == ElevationRead || command == WaterElevationRead || command == BasementRead ? 1 :
                    command == SurfaceReadRows || command == PaintReadLayer || command == StairSnapshot ||
                    command == StairRailingSnapshot ? result :
                    command == FloorRecipeRead ? (result + 1) / 2 :
                    command == SurfaceDimensions ? (kind == SurfacePaint ? 3 : 2) :
                    command == PaintReadKey ? 4 : command == RoofBounds ? 1 :
                    command == SurfacePoll || command == SurfaceRead || command == PaintReadRun ||
                    command == WallpaperPoll || command == WallpaperRead || command == RoofRead ||
                    command == StructurePoll || command == StructureRead ? SurfaceWords : 0;
                if (count > 600 || (count > 0 && (words == null || count > words.Length)))
                    throw new InvalidOperationException("construction surface mailbox length");
                for (int i = 0; i < count; i++) words[i] = ((uint*)(request + 40))[i];
                return result;
            }
            finally { *(uint*)request = 0; }
        }

        private static void ResetBuildSurfaces()
        {
            sSurfaceLot = 0;
            sFloorReady = sSurfaceCommitPending = false;
            sGroundBaseline = sPondBaseline = null;
            sFloorEdits.Clear();
            sSurfaceBatches.Clear();
            ResetWallpaperEditor();
            ResetStructureTiles();
            sElevationReady = false;
            sElevationBefore.Clear();
            sBasementReady = sBasementCaptureLost = false;
            sBasementBefore.Clear();
            sBasementFailures.Clear();
            ResetReplicatedBasementView();
            ResetPaintEditor();
            sRoofBaseline = null;
            sStairBaseline = null;
            sStairRailingBaseline = null;
            sAuthorStairRouting.Clear();
            sAuthorStairRoutingLot = 0;
            sAuthorStairRoutingEditor = -1;
        }

        private static void BeginSurfaceEditor(ulong lot)
        {
            sSurfaceLot = 0;
            sFloorEdits.Clear();
            sSurfaceCommitPending = false;
            sGroundBaseline = sPondBaseline = null;
            sStairBaseline = null;
            sStairRailingBaseline = null;
            try
            {
                EnsureFloorHooks(lot);
                ReadFloorEdits();
                EnsureWallpaperHooks(lot);
                ReadWallpaperEdits();
                sWallpaperEdits.Clear();
                EnsureStructureCapture(lot);
                ReadStructureEdits();
                sElevationBefore.Clear();
                EnsureElevationCapture(lot);
                ReadElevatedEdits();
                sBasementBefore.Clear();
                EnsureBasementCapture(lot);
                ReadBasementEdits();
                sBasementCaptureLost = false;
                var dimensions = new uint[2];
                if (SurfaceRequest(SurfaceDimensions, ref lot, SurfaceGround, null, dimensions) == 1 &&
                    dimensions[0] > 0 && dimensions[0] <= 128 && dimensions[1] > 0 && dimensions[1] <= 128)
                {
                    sSurfaceWidth = (int)dimensions[0];
                    sSurfaceDepth = (int)dimensions[1];
                    sGroundBaseline = ReadLandSurface(lot, SurfaceGround);
                    sPondBaseline = ReadLandSurface(lot, SurfacePond);
                }
                sSurfaceLot = lot;
                BeginPaintEditor(lot);
                BeginRoofEditor(lot);
                sStairBaseline = ReadBuildStairs(lot);
                if (sStairBaseline != null) sStairRailingBaseline = ReadBuildStairRailings(lot);
                Log("construction surfaces baseline lot=" + lot + " floor=" + sFloorReady +
                    " ground=" + (sGroundBaseline != null) + " pond=" + (sPondBaseline != null) +
                    " stairs=" + (sStairBaseline != null) + " stairRailings=" + (sStairRailingBaseline != null));
            }
            catch (Exception error) { Log("construction surfaces baseline failed " + error); }
        }

        private static bool EnsureFloorHooks(ulong lot)
        {
            if (!sFloorReady) sFloorReady = SurfaceRequest(SurfaceStart, ref lot, SurfaceFloor, null, null) == 1;
            return sFloorReady;
        }

        private static uint[] ReadLandSurface(ulong lot, int kind)
        {
            int wordsPerRow = sSurfaceWidth * (kind == SurfacePond ? 2 : 1);
            var data = new uint[wordsPerRow * sSurfaceDepth];
            var block = new uint[600];
            var coords = new byte[4];
            for (int row = 0; row < sSurfaceDepth;)
            {
                coords[1] = (byte)row;
                coords[2] = (byte)Math.Min(sSurfaceDepth - row, block.Length / wordsPerRow);
                int count = SurfaceRequest(SurfaceReadRows, ref lot, kind, coords, block);
                if (count != coords[2] * wordsPerRow) return null;
                Array.Copy(block, 0, data, row * wordsPerRow, count);
                row += coords[2];
            }
            return data;
        }

        private static bool EqualSurfaceWords(uint[] first, uint[] second)
        {
            for (int i = 0; i < SurfaceWords; i++)
                if (first[i] != second[i]) return false;
            return true;
        }

        private static void ReadFloorEdits()
        {
            if (!sFloorReady) return;
            // Reuse the mailbox arrays. Only a previously unseen quadrant needs a retained record.
            for (int i = 0; i < 4096; i++)
            {
                ulong lot = 0;
                int result = SurfaceRequest(SurfacePoll, ref lot, SurfaceFloor, sFloorPollCoords, sFloorPollWords);
                if (result < 0)
                {
                    sFloorEdits.Clear();
                    sElevationBefore.Clear();
                    sBasementBefore.Clear();
                    sStructureEdits.Clear();
                    sFloorReady = false;
                    Log("construction floor capture overflow");
                }
                if (result <= 0) return;
                if (sSurfaceLot == 0 || lot != sSurfaceLot) continue;
                uint key = (uint)sFloorPollCoords[0] | ((uint)sFloorPollCoords[1] << 8) |
                    ((uint)sFloorPollCoords[2] << 16) | ((uint)sFloorPollCoords[3] << 24);
                if (sFloorEdits.ContainsKey(key)) continue;
                var edit = new SurfaceCell { Kind = SurfaceFloor };
                Array.Copy(sFloorPollCoords, edit.Coords, edit.Coords.Length);
                Array.Copy(sFloorPollWords, edit.Words, SurfaceWords);
                sFloorEdits.Add(key, edit);
            }
        }

        private static void PollBuildSurfaces()
        {
            if (sSurfaceLot == 0) return;
            try
            {
                // The wallpaper hook receives committed writes only. Keep its
                // queue independent of the UI history counts, including on exit.
                QueueConfirmedWallpaper(sSurfaceLot);
                if ((!NativeBuyTrialActive() || sNativeBuyDestination != InWorldState.SubState.BuildMode) &&
                    !sSurfaceCommitPending)
                {
                    sSurfaceLot = 0;
                    sFloorEdits.Clear();
                    sRoofBaseline = null;
                    sStairBaseline = null;
                    sStairRailingBaseline = null;
                    return;
                }
                ReadFloorEdits();
                ReadStructureEdits();
                ReadElevatedEdits();
                ReadBasementEdits();
                if (!sSurfaceCommitPending) return;
                sSurfaceCommitPending = false;
                ulong lot = sSurfaceLot;
                var changed = new List<SurfaceCell>();
                foreach (SurfaceCell before in sFloorEdits.Values)
                {
                    var after = new SurfaceCell { Kind = SurfaceFloor };
                    Array.Copy(before.Coords, after.Coords, 4);
                    if (SurfaceRequest(SurfaceRead, ref lot, SurfaceFloor, after.Coords, after.Words) == 1 &&
                        !EqualSurfaceWords(before.Words, after.Words)) changed.Add(after);
                }
                sFloorEdits.Clear();
                CollectLandChanges(SurfaceGround, ref sGroundBaseline, changed);
                CollectLandChanges(SurfacePond, ref sPondBaseline, changed);
                CollectPaintChanges(lot, changed);
                CollectRoofChanges(lot, changed);
                var structureTiles = new List<SurfaceCell>();
                bool foundation = CollectStructureTiles(lot, structureTiles, false);
                List<SurfaceCell> basementMasks = CollectBasementChanges(lot);
                if (sBasementCaptureLost)
                {
                    sBasementCaptureLost = false;
                    basementMasks.Clear();
                    DiscardUnverifiedBasementWalls();
                    changed.RemoveAll(cell => unchecked((sbyte)cell.Coords[2]) < 0 && cell.Kind == SurfaceFloor);
                    Log("construction basement commit skipped because the mask could not be verified");
                }
                if (basementMasks.Count != 0)
                {
                    RecordReplicatedLotView(lot, basementMasks);
                    CollectWaterElevations(lot, basementMasks);
                    structureTiles.AddRange(basementMasks);
                }
                if ((foundation || basementMasks.Count != 0) && lot == sWallLot && sWallCommitPending)
                {
                    var perimeter = new List<WallSegment>();
                    CollectConfirmedWalls(perimeter);
                    sWallCommitPending = false;
                    if (foundation) CollectPerimeterWallpapers(lot, perimeter, changed, "foundation");
                    QueueStructureBeforeWalls(lot, structureTiles, perimeter);
                }
                else changed.AddRange(structureTiles);
                CollectElevatedChanges(lot, changed);
                if (changed.Count != 0) sSurfaceBatches.Enqueue(new SurfaceBatch { Lot = lot, Cells = changed });
                QueueConfirmedStairs(lot);
                QueueConfirmedStairRailings(lot);
            }
            catch (Exception error) { Log("construction surface capture failed " + error); }
        }

        private static void SkipPoolSurfaceEdit()
        {
            ReadFloorEdits();
            sFloorEdits.Clear();
            ReadElevatedEdits();
            sElevationBefore.Clear();
            sSurfaceCommitPending = false;
            if (sSurfaceLot == 0) return;
            if (sGroundBaseline != null) sGroundBaseline = ReadLandSurface(sSurfaceLot, SurfaceGround);
            if (sPondBaseline != null) sPondBaseline = ReadLandSurface(sSurfaceLot, SurfacePond);
            ResetPaintEditor();
            BeginPaintEditor(sSurfaceLot);
            BeginRoofEditor(sSurfaceLot);
            QueueConfirmedStairs(sSurfaceLot);
            QueueConfirmedStairRailings(sSurfaceLot);
        }

        private static void CollectLandChanges(int kind, ref uint[] baseline, List<SurfaceCell> changed)
        {
            if (baseline == null) return;
            uint[] after = ReadLandSurface(sSurfaceLot, kind);
            if (after == null) throw new InvalidOperationException("construction surface snapshot kind=" + kind);
            int stride = kind == SurfacePond ? 2 : 1;
            for (int i = 0; i < after.Length; i += stride)
            {
                if (baseline[i] == after[i] && (stride == 1 || baseline[i + 1] == after[i + 1])) continue;
                // The engine recomputes dry water levels as the ground changes.
                if (stride == 2 && baseline[i + 1] == 0 && after[i + 1] == 0) continue;
                var cell = new SurfaceCell { Kind = kind };
                cell.Coords[0] = (byte)((i / stride) % sSurfaceWidth);
                cell.Coords[1] = (byte)((i / stride) / sSurfaceWidth);
                cell.Words[0] = after[i];
                if (stride == 2) cell.Words[1] = after[i + 1];
                changed.Add(cell);
            }
            baseline = after;
        }

        private static void EncodeNextSurfaceBatch()
        {
            if (sSurfaceBatches.Count == 0) return;
            SurfaceBatch batch = sSurfaceBatches.Peek();
            int count = Math.Min(MaxWallBatch, batch.Cells.Count - batch.Next);
            var recipes = new Dictionary<string, FloorRecipe>();
            for (int i = 0; i < count; i++)
            {
                SurfaceCell cell = batch.Cells[batch.Next + i];
                if (!UsesSurfaceRecipe(cell)) continue;
                string key = FloorRecipeKey(cell.Words, FloorPresetOffset);
                if (recipes.ContainsKey(key)) continue;
                if (recipes.Count == MaxFloorRecipes) { count = i; break; }
                FloorRecipe recipe = cell.CapturedRecipe ?? ReadFloorRecipe(batch.Lot, cell.Words);
                recipes.Add(key, recipe);
                if (recipe == null) Log("construction surface material recipe unavailable kind=" + cell.Kind + " key=" + key);
            }
            ulong sim = PlayerNetworkBase + (ulong)sPlayerSlot;
            sWallUploadId = NextEpochSequence(ref sWallRevision);
            var writer = new WireWriter();
            writer.Token(recipes.Count == 0 ? "TS3SURF1" : "TS3SURF2");
            foreach (ulong value in new ulong[] { sim, sWallUploadId, batch.Lot, (ulong)count })
                writer.Token(value.ToString(CultureInfo.InvariantCulture));
            for (int end = batch.Next + count; batch.Next < end; batch.Next++)
            {
                SurfaceCell cell = batch.Cells[batch.Next];
                if (cell.Kind == SurfaceRoof) LogRoofRoom("source", batch.Lot, sWallUploadId, cell);
                writer.Token(cell.Kind.ToString(CultureInfo.InvariantCulture));
                int x = cell.Kind == SurfacePaint ? ReadSurfaceShort(cell.Coords, 0) : cell.Coords[0];
                int z = cell.Kind == SurfacePaint ? ReadSurfaceShort(cell.Coords, 2) : cell.Coords[1];
                writer.Token(x.ToString(CultureInfo.InvariantCulture));
                writer.Token(z.ToString(CultureInfo.InvariantCulture));
                writer.Token(cell.Kind == SurfacePaint ? "0" : unchecked((sbyte)cell.Coords[2]).ToString(CultureInfo.InvariantCulture));
                writer.Token(cell.Kind == SurfacePaint ? "0" : cell.Coords[3].ToString(CultureInfo.InvariantCulture));
                if (UsesSurfaceRecipe(cell) &&
                    recipes[FloorRecipeKey(cell.Words, FloorPresetOffset)] != null) NormalizeFloorRecipe(cell.Words);
                foreach (uint word in cell.Words) writer.Token(word.ToString(CultureInfo.InvariantCulture));
            }
            if (recipes.Count != 0) AppendFloorRecipes(writer, recipes);
            if (batch.Next == batch.Cells.Count)
            {
                sSurfaceBatches.Dequeue();
                if (batch.FollowingWalls != null)
                {
                    --sQueuedStructureBatches;
                    if (batch.FollowingWalls.Count != 0) sReadyStructureWalls.Enqueue(batch);
                }
            }
            sWallUpload = writer.Text.ToString();
            sWallUploadHash = WireHash(sWallUpload);
            Log("construction confirmed surfaces lot=" + batch.Lot + " revision=" + sWallUploadId + " cells=" + count);
        }

        private static void ApplySurfaceBatch(WireReader reader, ulong lot, int count, ulong revision, bool hasRecipes)
        {
            var cells = new List<SurfaceCell>(count);
            for (int n = 0; n < count; n++)
            {
                var cell = new SurfaceCell { Kind = Int32.Parse(reader.Token(), CultureInfo.InvariantCulture) };
                int x = Int32.Parse(reader.Token(), CultureInfo.InvariantCulture);
                int z = Int32.Parse(reader.Token(), CultureInfo.InvariantCulture);
                sbyte level = SByte.Parse(reader.Token(), CultureInfo.InvariantCulture);
                byte part = Byte.Parse(reader.Token(), CultureInfo.InvariantCulture);
                if (cell.Kind == SurfacePaint)
                {
                    WriteSurfaceShort(cell.Coords, 0, x);
                    WriteSurfaceShort(cell.Coords, 2, z);
                }
                else
                {
                    cell.Coords[0] = checked((byte)x);
                    cell.Coords[1] = checked((byte)z);
                    cell.Coords[2] = unchecked((byte)level);
                    cell.Coords[3] = part;
                }
                for (int i = 0; i < SurfaceWords; i++) cell.Words[i] = UInt32.Parse(reader.Token(), CultureInfo.InvariantCulture);
                cells.Add(cell);
            }
            if (hasRecipes) ReadFloorRecipes(reader, lot);
            else reader.End();
            ulong failedBasement;
            if (sBasementFailures.TryGetValue(lot, out failedBasement) && failedBasement != revision)
                foreach (SurfaceCell cell in cells)
                    if (unchecked((sbyte)cell.Coords[2]) < 0 &&
                        (cell.Kind == SurfaceFloor || cell.Kind == SurfaceBasement || cell.Kind == SurfaceWaterElevation))
                        throw new InvalidOperationException("construction underground surfaces held after basement mask failure revision=" +
                            failedBasement);
            ApplyBasementMasks(lot, cells, revision);
            ApplyStructureTiles(lot, cells);
            var current = new uint[SurfaceWords];
            var modified = new bool[SurfaceStairRailings + 1];
            var countByKind = new int[SurfaceStairRailings + 1];
            var missingWalls = new List<SurfaceCell>();
            var expandedFloorLevels = new List<byte>();
            foreach (SurfaceCell cell in cells)
            {
                if (cell.Kind < SurfaceFloor || cell.Kind > SurfaceStairRailings) throw new InvalidOperationException("construction surface kind");
                if (cell.Kind == SurfaceStructure || cell.Kind == SurfaceElevation || cell.Kind == SurfaceWaterElevation ||
                    cell.Kind == SurfaceBasement || cell.Kind == SurfaceStairs || cell.Kind == SurfaceStairRailings)
                {
                    countByKind[cell.Kind]++;
                    continue;
                }
                if (cell.Kind == SurfaceFloor && !EnsureFloorHooks(lot)) throw new InvalidOperationException("construction floor bridge");
                if (cell.Kind == SurfaceFloor && !expandedFloorLevels.Contains(cell.Coords[2]))
                {
                    if (SurfaceRequest(38, ref lot, SurfaceFloor, cell.Coords, null) != 1)
                        throw new InvalidOperationException("construction floor level preparation failed level=" + unchecked((sbyte)cell.Coords[2]));
                    expandedFloorLevels.Add(cell.Coords[2]);
                }
                if (cell.Kind == SurfaceWallpaper && !EnsureWallpaperHooks(lot))
                    throw new InvalidOperationException("construction wallpaper bridge");
                Array.Clear(current, 0, current.Length);
                int status = ReadSurfaceCell(lot, cell, current);
                if (cell.Kind == SurfaceWallpaper && status == -1)
                {
                    missingWalls.Add(cell);
                    continue;
                }
                if (status != 1)
                    throw new InvalidOperationException("construction surface read kind=" + cell.Kind);
                if (!EqualSurfaceWords(current, cell.Words))
                {
                    uint command = cell.Kind == SurfaceRoof ? RoofApply : cell.Kind == SurfaceWallpaper ? WallpaperApply :
                        cell.Kind == SurfacePaint ? PaintWriteRun : SurfaceApply;
                    byte[] points = cell.Kind == SurfaceWallpaper ? WallpaperPoints(cell) : cell.Coords;
                    if (SurfaceRequest(command, ref lot, cell.Kind, points, cell.Words) != 1)
                        throw new InvalidOperationException("construction surface apply kind=" + cell.Kind);
                    modified[cell.Kind] = true;
                }
                countByKind[cell.Kind]++;
            }
            for (int kind = SurfaceGround; kind <= SurfacePaint; kind++)
                if (modified[kind] && SurfaceRequest(SurfaceFinalize, ref lot, kind, null, null) != 1)
                    throw new InvalidOperationException("construction surface refresh kind=" + kind);
            // A foundation's floor patterns and structural tiles must exist
            // before moving supported objects to the replicated vertex heights.
            int elevatedVertices = ApplyElevatedVertices(lot, cells);
            int waterVertices = ApplyWaterElevations(lot, cells);
            if (countByKind[SurfaceRoof] != 0 && SurfaceRequest(RoofFinalize, ref lot, SurfaceRoof, null, null) != 1)
                throw new InvalidOperationException("construction roof refresh failed");
            foreach (SurfaceCell cell in cells)
            {
                // A native stair or railing verifies both wire halves together.
                if (cell.Kind == SurfaceStairs || cell.Kind == SurfaceStairRailings || missingWalls.Contains(cell)) continue;
                Array.Clear(current, 0, current.Length);
                if (ReadSurfaceCell(lot, cell, current) != 1 ||
                    !EqualSurfaceWords(current, cell.Words))
                    throw new InvalidOperationException("construction surface verification kind=" + cell.Kind +
                        " x=" + cell.Coords[0] + " z=" + cell.Coords[1] +
                        " expected=" + cell.Words[0] + "/" + cell.Words[1] +
                        " actual=" + current[0] + "/" + current[1]);
                if (lot == sSurfaceLot && cell.Kind == SurfacePaint) AcceptPaintRun(cell);
                if (cell.Kind == SurfaceRoof)
                {
                    LogRoofRoom("receiver", lot, revision, cell);
                    if (lot == sSurfaceLot) AcceptRoofCell(cell);
                }
                if (lot == sSurfaceLot && (cell.Kind == SurfaceGround || cell.Kind == SurfacePond) &&
                    cell.Coords[0] < sSurfaceWidth && cell.Coords[1] < sSurfaceDepth)
                {
                    int index = cell.Coords[1] * sSurfaceWidth + cell.Coords[0];
                    if (cell.Kind == SurfaceGround && sGroundBaseline != null) sGroundBaseline[index] = current[0];
                    if (cell.Kind == SurfacePond && sPondBaseline != null)
                    {
                        sPondBaseline[index * 2] = current[0];
                        sPondBaseline[index * 2 + 1] = current[1];
                    }
                }
            }
            RefreshBasementRoutesAfterFloor(lot, cells);
            ConfirmBasementMasks(lot, revision);
            if (countByKind[SurfaceBasement] != 0 || countByKind[SurfaceStructure] != 0)
                RecordReplicatedLotView(lot, cells);
            if (countByKind[SurfaceFloor] != 0) FinalizeFoundationSlabs(lot, revision, cells, modified[SurfaceFloor]);
            if (countByKind[SurfaceBasement] != 0 || elevatedVertices != 0 ||
                cells.Exists(delegate(SurfaceCell cell) {
                    return cell.Kind == SurfaceFloor && unchecked((sbyte)cell.Coords[2]) != 0;
                }))
                MarkReplicatedDisplayFloors(lot);
            if (modified[SurfaceFloor] || modified[SurfaceGround] || modified[SurfacePond] || modified[SurfaceRoof] ||
                countByKind[SurfaceStructure] != 0 || countByKind[SurfaceBasement] != 0 ||
                elevatedVertices != 0 || waterVertices != 0)
                QueueReplicatedLotVisibility(lot);
            if (countByKind[SurfaceStairs] != 0) ApplyStairPairs(lot, cells, revision);
            if (countByKind[SurfaceStairRailings] != 0) ApplyStairRailingPairs(lot, cells, revision);
            QueuePoolRouting(lot, cells);
            Log("construction surfaces applied revision=" + revision + " lot=" + lot +
                " floor=" + countByKind[1] + " ground=" + countByKind[2] + " pond=" + countByKind[3] +
                " paint=" + countByKind[4] + " wallpaper=" + countByKind[SurfaceWallpaper] +
                " roof=" + countByKind[SurfaceRoof] + " structure=" + countByKind[SurfaceStructure] +
                " elevated=" + countByKind[SurfaceElevation] + "/" + elevatedVertices +
                " waterVertices=" + countByKind[SurfaceWaterElevation] + "/" + waterVertices +
                " basement=" + countByKind[SurfaceBasement] +
                " missingWallFaces=" + missingWalls.Count);
        }

        private static bool UsesSurfaceRecipe(SurfaceCell cell)
        {
            return (cell.Kind == SurfaceFloor || cell.Kind == SurfaceWallpaper) && HasFloorRecipe(cell.Words);
        }

        private static void FinalizeFoundationSlabs(ulong lot, ulong revision, List<SurfaceCell> cells, bool changedFloor)
        {
            var refreshedLevels = new List<byte>();
            foreach (SurfaceCell cell in cells)
            {
                byte level = cell.Coords[2];
                if (cell.Kind != SurfaceFloor || level < 1 || level > 5 || cell.Coords[3] >= 4 ||
                    refreshedLevels.Contains(level) ||
                    (cell.Words[0] | cell.Words[1] | cell.Words[2] | cell.Words[3]) == 0) continue;
                try
                {
                    int x = cell.Coords[0], z = cell.Coords[1];
                    if (!World.IsDeckFoundationAtLotLoc(lot, x + 0.5f, z + 0.5f, level - 1)) continue;
                    if (!EnsureStructureCapture(lot)) continue;
                    int status = SurfaceRequest(63, ref lot, SurfaceStructure, cell.Coords, null);
                    if (status == 0) continue;
                    refreshedLevels.Add(level);
                    if (changedFloor && status > 0) RevealReplicatedFoundationSlab(lot, level);
                    var below = new LotLocation(x, z, (sbyte)(level - 1), 0);
                    short room = World.GetRoomId(lot, below, eRoomDefinition.PlacementBlocking);
                    RoomInfo info = World.GetInformationAboutRoom(lot, room, eRoomDefinition.PlacementBlocking).roomData;
                    LotDisplayLevelInfo display = World.LotGetDisplayLevelInfo(lot);
                    var focus = Sims3.Gameplay.Core.LotManager.FocusLot;
                    Log("construction foundation slab verified revision=" + revision + " lot=" + lot +
                        " x=" + x + " z=" + z + " level=" + level + " room=" + room + " flags=" + info.flags +
                        " nativeRefresh=" + status +
                        " focusLot=" + (focus == null ? 0UL : focus.LotId) +
                        " displayed=" + display.mCurrent + " range=" + display.mMin + "/" + display.mMax);
                }
                catch (Exception error) { Log("construction foundation slab sample failed " + error.Message); }
            }
        }

        private static int ReadSurfaceCell(ulong lot, SurfaceCell cell, uint[] words)
        {
            if (cell.Kind == SurfaceBasement)
                return SurfaceRequest(BasementRead, ref lot, cell.Kind, cell.Coords, words);
            if (cell.Kind == SurfaceElevation)
                return SurfaceRequest(ElevationRead, ref lot, cell.Kind, cell.Coords, words);
            if (cell.Kind == SurfaceWaterElevation)
                return SurfaceRequest(WaterElevationRead, ref lot, cell.Kind, cell.Coords, words);
            if (cell.Kind == SurfaceStructure)
                return SurfaceRequest(StructureRead, ref lot, cell.Kind, cell.Coords, words);
            if (cell.Kind == SurfaceRoof) return ReadRoofState(lot, cell, words);
            if (cell.Kind == SurfacePaint)
            {
                Array.Copy(cell.Words, words, 5);
                return SurfaceRequest(PaintReadRun, ref lot, cell.Kind, cell.Coords, words);
            }
            int result = cell.Kind == SurfaceWallpaper ? ReadWallpaper(lot, cell, words) :
                SurfaceRequest(SurfaceRead, ref lot, cell.Kind, cell.Coords, words);
            if (result == 1 && UsesSurfaceRecipe(cell) &&
                (cell.Words[4] | cell.Words[5] | cell.Words[6] | cell.Words[7] |
                cell.Words[8] | cell.Words[9] | cell.Words[10] | cell.Words[11]) == 0)
                NormalizeFloorRecipe(words);
            return result;
        }
    }
}
#endif
