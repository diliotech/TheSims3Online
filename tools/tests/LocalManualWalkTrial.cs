using System;
using Sims3.Gameplay;
using Sims3.Gameplay.Abstracts;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Autonomy;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.Interactions;
using Sims3.SimIFace;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private static bool sManualWalkTrialScheduled;
        private static int sManualWalkTrialStage;
        private static ManualWalk sManualWalkTrialAction;
        private static DateTime sManualWalkTrialStart;
        private static Vector3 sManualWalkTrialDirection;
        private static Vector3 sManualWalkTrialTop;
        private static Vector3 sManualWalkTrialBottom;
        private static Vector3 sManualWalkTrialInitial;
        private static Vector3 sManualWalkTrialDoorCenter;
        private static float sManualWalkTrialWallDistance;
        private static float sManualWalkTrialFarthest;
        private static float sManualWalkTrialFarthestDisplay;
        private static bool sManualWalkTrialCrossedWall;
        private static int sManualWalkTrialLevel;

        static partial void PollLocalManualWalkTrial()
        {
            if (sManualWalkTrialScheduled || sPlayerSlot != 1 || !sRecoveryReadySent || sPlayerSims.Count != 2) return;
            SimDescription description;
            if (!sPlayerSims.TryGetValue(sPlayerSlot, out description) || description.CreatedSim == null) return;
            Sim actor = description.CreatedSim;
            sManualWalkTrialScheduled = true;
            Simulator.AddObject(new OneShotFunctionTask(new Function(delegate { RunManualWalkTrial(actor); })));
        }

        private static void RunManualWalkTrial(Sim actor)
        {
            try
            {
                DateTime ready = DateTime.UtcNow.AddSeconds(3);
                while (sNetworkWorldReady && DateTime.UtcNow < ready) Simulator.Sleep(0);
                QueueManualWalkTrialStage(actor, 1, actor.Position, actor.ForwardVector, false);
                if (!FindManualWalkTrialStairs(actor))
                    Log("LOCAL MANUAL WALK stairs fixture unavailable");
                else
                {
                    Vector3 heading = sManualWalkTrialTop - sManualWalkTrialBottom;
                    QueueManualWalkTrialStage(actor, 2, sManualWalkTrialBottom, heading, true);
                    QueueManualWalkTrialStage(actor, 3, sManualWalkTrialTop, heading * -1f, true);
                }
                Vector3 wallStart, wallDirection;
                if (FindManualWalkTrialWall(actor, out wallStart, out wallDirection, out sManualWalkTrialWallDistance))
                    QueueManualWalkTrialStage(actor, 4, wallStart, wallDirection, true);
                else Log("LOCAL MANUAL WALK wall fixture unavailable");
                Vector3 doorStart, doorDirection;
                if (FindManualWalkTrialDoor(actor, out doorStart, out doorDirection))
                    QueueManualWalkTrialStage(actor, 5, doorStart, doorDirection, true);
                else Log("LOCAL MANUAL WALK door fixture unavailable");
                Log("LOCAL MANUAL WALK completed");
            }
            catch (Exception error) { Log("LOCAL MANUAL WALK failed " + error); }
        }

        private static void QueueManualWalkTrialStage(Sim actor, int stage, Vector3 start, Vector3 heading, bool place)
        {
            if (!sNetworkWorldReady || MultiplayerSessionFailed || actor.HasBeenDestroyed) return;
            heading.y = 0f;
            heading = heading * (1f / Math.Max(0.01f, heading.Length()));
            if (place)
            {
                actor.SetPosition(start);
                actor.SetForward(heading);
            }
            Vector3 initial = actor.Position;
            sManualWalkTrialInitial = initial;
            sManualWalkTrialLevel = actor.Level;
            sManualWalkTrialFarthest = 0f;
            sManualWalkTrialFarthestDisplay = 0f;
            sManualWalkTrialCrossedWall = false;
            sManualWalkTrialStage = stage;
            sManualWalkTrialDirection = heading;
            sManualWalkTrialStart = DateTime.MinValue;
            sManualWalkTrialAction = (ManualWalk)ManualWalk.Singleton.CreateInstance(actor, actor,
                new InteractionPriority(InteractionPriorityLevel.UserDirected), false, true);
            bool queued = actor.InteractionQueue.Add(sManualWalkTrialAction);
            Log("LOCAL MANUAL WALK stage=" + stage + " queued=" + queued + " start=" + initial +
                " direction=" + heading + " level=" + actor.Level);
            DateTime deadline = DateTime.UtcNow.AddSeconds(22);
            while (queued && !sManualWalkTrialAction.Cancelled && sNetworkWorldReady && !MultiplayerSessionFailed && DateTime.UtcNow < deadline &&
                (sManualWalkTrialStart == DateTime.MinValue || sLocalManualWalk == sManualWalkTrialAction))
            {
                if (stage == 4 && sManualWalkTrialStart != DateTime.MinValue) CheckManualWalkTrialWall(actor);
                Simulator.Sleep(0);
            }
            bool completed = sManualWalkTrialStart != DateTime.MinValue && sLocalManualWalk != sManualWalkTrialAction;
            if (queued && !completed) actor.InteractionQueue.CancelInteraction(sManualWalkTrialAction.Id, ExitReason.UserCanceled);
            Log("LOCAL MANUAL WALK stage=" + stage + " completed=" + completed + " end=" + actor.Position +
                " delta=" + (actor.Position - initial) + " level=" + actor.Level);
            if (stage == 4)
            {
                CheckManualWalkTrialWall(actor);
                // The placement footprint stops the Sim's center before it reaches the wall plane.
                bool reachedWall = sManualWalkTrialFarthest >= Math.Max(0.05f, sManualWalkTrialWallDistance - 0.55f);
                Log("LOCAL MANUAL WALK wall assertion passed=" + (completed && reachedWall && !sManualWalkTrialCrossedWall) +
                    " reached=" + reachedWall + " crossed=" + sManualWalkTrialCrossedWall +
                    " barrier=" + sManualWalkTrialWallDistance + " farthest=" + sManualWalkTrialFarthest +
                    " farthestDisplay=" + sManualWalkTrialFarthestDisplay);
            }
            if (stage == 5)
            {
                float startSide = HorizontalProjection(initial - sManualWalkTrialDoorCenter, heading);
                float endSide = HorizontalProjection(actor.Position - sManualWalkTrialDoorCenter, heading);
                bool crossed = startSide < -0.1f && endSide > 0.15f && actor.Level == sManualWalkTrialLevel;
                Log("LOCAL MANUAL WALK door assertion passed=" + (completed && crossed) +
                    " startSide=" + startSide + " endSide=" + endSide + " level=" + sManualWalkTrialLevel + "->" + actor.Level);
            }
            sManualWalkTrialAction = null;
            DateTime settle = DateTime.UtcNow.AddSeconds(2);
            while (sNetworkWorldReady && !MultiplayerSessionFailed && DateTime.UtcNow < settle) Simulator.Sleep(0);
        }

        private static bool FindManualWalkTrialStairs(Sim actor)
        {
            float closest = float.MaxValue;
            uint species = (uint)actor.SimDescription.AgeGenderSpecies;
            foreach (Stairs stairs in Sims3.Gameplay.Queries.GetObjects<Stairs>())
            {
                Slot[] bottom = stairs.GetSlotsForSide(true), top = stairs.GetSlotsForSide(false);
                if (!stairs.InWorld || stairs.IsHidden || bottom.Length == 0 || top.Length == 0) continue;
                Vector3 lower = stairs.GetSlotPosition(bottom[0], species, true);
                Vector3 upper = stairs.GetSlotPosition(top[0], species, true);
                float distance = (lower - actor.Position).LengthSqr();
                if (upper.y - lower.y < 1f || distance >= closest) continue;
                closest = distance;
                sManualWalkTrialBottom = lower;
                sManualWalkTrialTop = upper;
            }
            if (closest == float.MaxValue) return false;
            Log("LOCAL MANUAL WALK stairs fixture bottom=" + sManualWalkTrialBottom + " top=" + sManualWalkTrialTop);
            return true;
        }

        private static float HorizontalProjection(Vector3 value, Vector3 direction)
        {
            return value.x * direction.x + value.z * direction.z;
        }

        private static void CheckManualWalkTrialWall(Sim actor)
        {
            float progress = HorizontalProjection(actor.Position - sManualWalkTrialInitial, sManualWalkTrialDirection);
            float display = HorizontalProjection(actor.DisplayPosition - sManualWalkTrialInitial, sManualWalkTrialDirection);
            sManualWalkTrialFarthest = Math.Max(progress, sManualWalkTrialFarthest);
            sManualWalkTrialFarthestDisplay = Math.Max(display, sManualWalkTrialFarthestDisplay);
            if (Math.Max(progress, display) > sManualWalkTrialWallDistance + 0.025f || actor.Level != sManualWalkTrialLevel)
                sManualWalkTrialCrossedWall = true;
        }

        private static bool FindManualWalkTrialWall(Sim actor, out Vector3 start, out Vector3 direction, out float distance)
        {
            start = direction = Vector3.Zero;
            distance = 0f;
            Lot lot = actor.LotCurrent;
            if (lot == null) return false;
            Vector3 center = actor.Position;
            CommonDoor[] doors = lot.GetObjects<CommonDoor>();
            for (int radius = 0; radius <= 9; radius++)
            for (int x = -radius; x <= radius; x++)
            for (int z = -radius; z <= radius; z++)
            {
                if (Math.Max(Math.Abs(x), Math.Abs(z)) != radius) continue;
                Vector3 point = center + new Vector3(x, 0f, z);
                point.y = World.GetLevelHeight(point.x, point.z, actor.Level);
                for (int side = 0; side < 4; side++)
                {
                    Vector3 heading = side < 2 ? new Vector3(side == 0 ? 1 : -1, 0, 0) :
                        new Vector3(0, 0, side == 2 ? 1 : -1);
                    if (!World.WallExistsBetweenPoints(lot.LotId, point, point + heading, eRoomDefinition.PlacementBlocking)) continue;
                    Vector3 next;
                    string reason;
                    if (!ManualWalkMotion.TryStep(actor, point, heading * 0.1f, heading, out next, out reason)) continue;
                    float near = 0f, far = 1f;
                    for (int iteration = 0; iteration < 12; iteration++)
                    {
                        float middle = (near + far) * 0.5f;
                        if (World.WallExistsBetweenPoints(lot.LotId, point, point + heading * middle,
                            eRoomDefinition.PlacementBlocking)) far = middle;
                        else near = middle;
                    }
                    if (far < 0.2f) continue;
                    Vector3 wall = point + heading * far;
                    bool nearDoor = false;
                    foreach (CommonDoor door in doors)
                    {
                        if (door != null && door.Level == actor.Level && (door.Position - wall).LengthSqr() < 2.25f)
                        { nearDoor = true; break; }
                    }
                    if (nearDoor) continue;
                    start = point;
                    direction = heading;
                    distance = far;
                    Log("LOCAL MANUAL WALK wall fixture start=" + start + " direction=" + direction + " barrier=" + distance);
                    return true;
                }
            }
            return false;
        }

        private static bool FindManualWalkTrialDoor(Sim actor, out Vector3 start, out Vector3 direction)
        {
            start = direction = Vector3.Zero;
            Lot lot = actor.LotCurrent;
            if (lot == null) return false;
            float closest = float.MaxValue;
            CommonDoor chosen = null;
            foreach (CommonDoor door in lot.GetObjects<CommonDoor>())
            {
                if (door == null || door.HasBeenDestroyed || door.Level != actor.Level || !door.IsAllowedThrough(actor)) continue;
                foreach (CommonDoor.tSide side in new[] { CommonDoor.tSide.Front, CommonDoor.tSide.Back })
                foreach (Slot slot in door.GetRoutingSlotsOnSide(side))
                {
                    Vector3 entry = door.GetSlotPosition(slot);
                    Vector3 heading = door.Position - entry;
                    heading.y = 0f;
                    float length = heading.Length();
                    if (length < 0.15f || Math.Abs(entry.y - actor.Position.y) > 0.35f) continue;
                    heading = heading * (1f / length);
                    Vector3 point = entry - heading * 0.2f;
                    float distance = (point - actor.Position).LengthSqr();
                    if (distance >= closest) continue;
                    Vector3 next;
                    string reason;
                    if (!ManualWalkMotion.TryStep(actor, point, heading * 0.05f, heading, out next, out reason)) continue;
                    chosen = door;
                    closest = distance;
                    start = point;
                    direction = heading;
                }
            }
            if (chosen == null) return false;
            sManualWalkTrialDoorCenter = chosen.Position;
            Log("LOCAL MANUAL WALK door fixture id=" + chosen.ObjectId + " start=" + start +
                " direction=" + direction + " center=" + sManualWalkTrialDoorCenter);
            return true;
        }

        static partial void ReadLocalManualWalkTrialInput(ManualWalk interaction, ref uint keys, ref Vector3 direction)
        {
            if (interaction != sManualWalkTrialAction) return;
            if (sManualWalkTrialStart == DateTime.MinValue) sManualWalkTrialStart = DateTime.UtcNow;
            double seconds = (DateTime.UtcNow - sManualWalkTrialStart).TotalSeconds;
            direction = sManualWalkTrialDirection;
            keys = 1;
            if (sManualWalkTrialStage == 1)
            {
                if (seconds >= 1.1 && seconds < 2.4) { keys = 1 | 8 | 2048; direction = new Vector3(direction.x + direction.z, 0, direction.z - direction.x) * 0.7071068f; }
                else if (seconds >= 2.4 && seconds < 3.4) { keys = 2; direction = direction * -1f; }
                else if (seconds >= 3.4) { keys = seconds >= 4.5 ? 16U : 0U; direction = Vector3.Zero; }
                return;
            }
            if (sManualWalkTrialStage == 4) CheckManualWalkTrialWall(interaction.Actor);
            bool doorCrossed = sManualWalkTrialStage == 5 && HorizontalProjection(
                interaction.Actor.Position - sManualWalkTrialDoorCenter, direction) > 0.15f;
            int stopAfter = sManualWalkTrialStage == 5 ? 5 : sManualWalkTrialStage == 4 ? 3 : 2;
            if (doorCrossed || seconds >= stopAfter) { keys = 16; direction = Vector3.Zero; }
        }
    }
}
