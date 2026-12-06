using System;
using Sims3.Gameplay.Abstracts;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.Interfaces;
using Sims3.SimIFace;
using Sims3.SimIFace.RouteDestinations;

namespace TS3MultiplayerObservation
{
    internal static class ManualWalkMotion
    {
        private const TestObjectPlacementBooleans PlacementOptions =
            TestObjectPlacementBooleans.Routable | TestObjectPlacementBooleans.TemporaryPlacement |
            TestObjectPlacementBooleans.AllowOffLot | TestObjectPlacementBooleans.AllowOnSlopes |
            TestObjectPlacementBooleans.AllowInFrontOfDoors | TestObjectPlacementBooleans.AllowOnStairTopAndBottomTiles;
        private static readonly ObjectGuid[] NoIgnoredObjects = new ObjectGuid[0];
        private static Lot sStairLot;
        private static IStairs[] sStairs;
        private static DateTime sRefreshStairsAt;

        internal static void Reset()
        {
            sStairLot = null;
            sStairs = null;
            sRefreshStairsAt = DateTime.MinValue;
        }

        internal static bool TryStep(Sim sim, Vector3 start, Vector3 displacement, Vector3 forward,
            out Vector3 next, out string reason)
        {
            LotLocation location = LotLocation.Invalid;
            ulong lot = World.GetLotLocation(start, ref location);
            int level = lot == 0 ? 0 : location.mLevel;
            if (TryDestination(sim, start, displacement, forward, lot, level, out next, out reason)) return true;

            // A blocked diagonal can still follow the clear side of a wall or footprint.
            if (Math.Abs(displacement.x) < 0.001f || Math.Abs(displacement.z) < 0.001f) return false;
            string blocked = reason;
            Vector3 x = new Vector3(displacement.x, 0f, 0f);
            Vector3 z = new Vector3(0f, 0f, displacement.z);
            if (Math.Abs(displacement.z) > Math.Abs(displacement.x))
            {
                Vector3 swap = x;
                x = z;
                z = swap;
            }
            if (TryDestination(sim, start, x, forward, lot, level, out next, out reason) ||
                TryDestination(sim, start, z, forward, lot, level, out next, out reason))
            {
                reason = "slide-" + blocked;
                return true;
            }
            reason = blocked;
            return false;
        }

        private static bool TryDestination(Sim sim, Vector3 start, Vector3 displacement, Vector3 forward,
            ulong startLot, int level, out Vector3 next, out string reason)
        {
            next = start;
            Vector3 candidate = start + displacement;
            if (startLot == 0) candidate.y = World.GetTerrainHeight(candidate.x, candidate.z);
            LotLocation location = LotLocation.Invalid;
            ulong lot = World.GetLotLocation(candidate, ref location);
            candidate.y = lot == 0 ? World.GetTerrainHeight(candidate.x, candidate.z) :
                World.GetLevelHeight(candidate.x, candidate.z, level);
            float maximumRise = 0.12f + 0.9f * (float)Math.Sqrt(displacement.LengthSqr());
            if (float.IsNaN(candidate.y) || Math.Abs(candidate.y - start.y) > maximumRise)
            {
                reason = "height";
                return false;
            }

            lot = World.GetLotLocation(candidate, ref location);
            if (level != 0 && (lot != startLot || location.mLevel != level || !World.HasSolidFloor(lot, location)))
            {
                reason = "floor";
                return false;
            }
            const TerrainType water = TerrainType.WorldSea | TerrainType.WorldPond | TerrainType.LotPool | TerrainType.LotPond;
            if ((World.GetTerrainType(candidate) & water) != 0)
            {
                reason = "water";
                return false;
            }
            ulong wallLot = startLot != 0 ? startLot : lot;
            if (wallLot != 0 && World.WallExistsBetweenPoints(wallLot, start, candidate, eRoomDefinition.PlacementBlocking))
            {
                reason = "wall";
                return false;
            }
            if (!World.TestObjectPlacement(sim.ObjectId, PlacementOptions, NoIgnoredObjects, candidate, forward))
            {
                reason = "placement";
                return false;
            }

            next = candidate;
            reason = "clear";
            return true;
        }

        internal static bool TryFindStairs(Sim sim, Vector3 direction, out IStairs stairs, out bool up)
        {
            stairs = null;
            up = false;
            Lot lot = sim.LotCurrent;
            float speedSqr = direction.x * direction.x + direction.z * direction.z;
            if (lot == null || speedSqr < 0.0001f) return false;
            Vector3 position = sim.Position;
            float closest = 0.64f;
            uint species = (uint)sim.SimDescription.AgeGenderSpecies;
            DateTime now = DateTime.UtcNow;
            if (sStairLot != lot || now >= sRefreshStairsAt)
            {
                sStairs = lot.GetObjects<IStairs>();
                sStairLot = lot;
                sRefreshStairsAt = now.AddMilliseconds(300);
            }
            foreach (IStairs candidate in sStairs)
            {
                if (!IsAvailable(candidate, lot)) continue;
                Slot[] bottom = candidate.GetSlotsForSide(true);
                Slot[] top = candidate.GetSlotsForSide(false);
                for (int lane = 0; lane < Math.Min(bottom.Length, top.Length); lane++)
                {
                    Vector3 lower = candidate.GetSlotPosition(bottom[lane], species, true);
                    Vector3 upper = candidate.GetSlotPosition(top[lane], species, true);
                    if (upper.y - lower.y < 0.2f) continue;
                    bool ascending = Math.Abs(position.y - lower.y) <= Math.Abs(position.y - upper.y);
                    Vector3 entry = ascending ? lower : upper;
                    Vector3 gap = entry - position;
                    if (Math.Abs(gap.y) > 0.35f || gap.LengthSqr() >= closest) continue;
                    Vector3 heading = candidate.GetForwardOfSlot(ascending ? bottom[lane] : top[lane]);
                    float aligned = heading.x * direction.x + heading.z * direction.z;
                    float headingSqr = heading.x * heading.x + heading.z * heading.z;
                    if (aligned <= 0f || aligned * aligned < 0.36f * speedSqr * headingSqr) continue;
                    if (gap.x * direction.x + gap.z * direction.z < -0.2f * (float)Math.Sqrt(speedSqr)) continue;
                    stairs = candidate;
                    up = ascending;
                    closest = gap.LengthSqr();
                }
            }
            return stairs != null;
        }

        internal static bool TraverseStairs(Sim sim, IStairs stairs, bool up)
        {
            if (!IsAvailable(stairs, sim.LotCurrent)) return false;
            float before = sim.Position.y;
            uint species = (uint)sim.SimDescription.AgeGenderSpecies;
            foreach (Slot slot in stairs.GetSlotsForSide(!up))
            {
                Vector3 destination = stairs.GetSlotPosition(slot, species, true);
                if ((destination.y - before) * (up ? 1f : -1f) <= 0.2f) continue;
                using (Route route = sim.CreateRoute())
                {
                    // The direct controller is its own simulator task. The normal GameObject.DoRoute path
                    // needs an explicit opt-in from this context. Inspect the planned paths before yielding.
                    route.ExecutionFromNonSimTaskIsSafe = true;
                    route.DoRouteFail = false;
                    route.SetPreferredPortal(stairs.ObjectId);
                    PointDestination beyondPortal = new PointDestination();
                    beyondPortal.mPoint = destination - stairs.GetForwardOfSlot(slot) * 0.2f;
                    route.AddDestination(beyondPortal);
                    PointDestination atPortal = new PointDestination();
                    atPortal.mPoint = destination;
                    route.AddDestination(atPortal);
                    if (!route.Plan().Succeeded() || !UsesOnlyPortal(route, stairs.ObjectId)) continue;
                    return sim.DoRoute(route) && (sim.Position.y - before) * (up ? 1f : -1f) > 0.2f;
                }
            }
            return false;
        }

        private static bool IsAvailable(IStairs stairs, Lot lot)
        {
            if (stairs == null || stairs.HasBeenDestroyed || stairs.LotCurrent != lot || stairs.PortalComponent == null)
                return false;
            Stairs straight = stairs as Stairs;
            return straight == null || !straight.IsHidden;
        }

        internal static bool TryTraverseDoor(Sim sim, Vector3 direction, out ObjectGuid doorId)
        {
            doorId = ObjectGuid.InvalidObjectGuid;
            Lot lot = sim.LotCurrent;
            float length = (float)Math.Sqrt(direction.x * direction.x + direction.z * direction.z);
            if (lot == null || length < 0.001f) return false;
            direction = new Vector3(direction.x / length, 0f, direction.z / length);
            Vector3 start = sim.Position;
            int level = sim.Level;
            CommonDoor chosen = null;
            float nearest = 1.21f;
            foreach (CommonDoor door in lot.GetObjects<CommonDoor>())
            {
                if (door == null || door.HasBeenDestroyed || door.LotCurrent != lot || door.PortalComponent == null || door.Level != level)
                    continue;
                Vector3 toDoor = door.Position - start;
                float progress = toDoor.x * direction.x + toDoor.z * direction.z;
                float sideways = toDoor.x * direction.z - toDoor.z * direction.x;
                if (progress <= 0f || progress > 1.25f || Math.Abs(sideways) > 0.55f) continue;
                CommonDoor.tSide side;
                if (!door.GetSideOfDoorInRoom(sim.RoomId, out side) || !door.IsAllowedThrough(sim)) continue;
                foreach (Slot slot in door.GetRoutingSlotsOnSide(side))
                {
                    Vector3 entry = door.GetSlotPosition(slot);
                    Vector3 toward = door.Position - entry;
                    float cross = toward.x * direction.x + toward.z * direction.z;
                    float crossLength = (float)Math.Sqrt(toward.x * toward.x + toward.z * toward.z);
                    if (crossLength < 0.01f || cross < 0.6f * crossLength) continue;
                    Vector3 gap = entry - start;
                    float distance = gap.LengthSqr();
                    if (Math.Abs(gap.y) > 0.35f || distance >= nearest) continue;
                    chosen = door;
                    nearest = distance;
                }
            }
            if (chosen == null) return false;

            doorId = chosen.ObjectId;
            using (Route route = chosen.GetRouteThroughDoor(sim))
            {
                if (route == null || route.GetDistanceRemaining() > 3.5f || !UsesOnlyPortal(route, doorId)) return false;
                route.ExecutionFromNonSimTaskIsSafe = true;
                route.DoRouteFail = false;
                if (!sim.DoRoute(route)) return false;
            }
            Vector3 moved = sim.Position - start;
            return sim.Level == level && moved.x * direction.x + moved.z * direction.z > 0.2f;
        }

        private static bool UsesOnlyPortal(Route route, ObjectGuid portal)
        {
            bool used = false;
            uint count = route.GetNumPaths();
            for (uint index = 0; index < count; index++)
            {
                PathData path = route.GetPathData(index);
                if (path.PathType != PathType.PortalPath && path.PathType != PathType.PortalTraversalPath) continue;
                if (path.ObjectId != portal) return false;
                used = true;
            }
            return used;
        }
    }
}
