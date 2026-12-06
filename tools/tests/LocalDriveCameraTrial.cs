using System;
using Sims3.Gameplay;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Autonomy;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Interactions;
using Sims3.Gameplay.Objects.Vehicles;
using Sims3.SimIFace;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private static bool sCameraTrialScheduled, sCameraTrialQueued, sCameraTrialDone;
        private static bool sCameraTrialVSent, sCameraTrialOpenRoadLogged, sCameraTrialBlockedLogged;
        private static DateTime sCameraTrialWarmup, sCameraTrialDriveStart, sCameraTrialNextLog;
        private static Vector3 sCameraTrialStartPosition;
#if DRIVE_RENDER_TURN
        private static readonly int[] sCameraTrialPasses = { 9 };
        private static int sFinalCameraKey;
        private static Vector3 sFinalTurnStart;
#elif DRIVE_SEAT_VALIDATION
        private static readonly int[] sCameraTrialPasses = { 8, 9 };
#elif DRIVE_WHEEL_VALIDATION
        private static readonly int[] sCameraTrialPasses = { 5, 1, 7 };
#else
        private static readonly int[] sCameraTrialPasses = { 1, 6, 2, 3, 4, 5 };
#endif
        private static int sCameraTrialPass, sCameraTrialEntries;
        private static int sCameraTrialCycleOverride = -1;
#if DRIVE_WHEEL_VALIDATION || DRIVE_SEAT_VALIDATION
        private static Vector3 sWheelTrialSlopeOrigin;
        private static Vector3 sWheelTrialSlopeDirection;
#endif
#if DRIVE_WHEEL_VALIDATION
        private static Vector3 sWheelTrialTurnStartHeading;
        private static bool sWheelTrialTurnStarted, sWheelTrialTurnEnded;
        private static DateTime sWheelTrialTurnNextLog;

        private static void LogWheelTrialTurnPose(CarOwnable car, string stage)
        {
            Vector3 position = car.Position, heading = car.ForwardVector;
            Matrix44 applied = Objects.GetTransform(car.ObjectId);
            float atLength = (float)Math.Sqrt(applied.at.x * applied.at.x + applied.at.z * applied.at.z);
            float headingLength = (float)Math.Sqrt(heading.x * heading.x + heading.z * heading.z);
            float startLength = (float)Math.Sqrt(sWheelTrialTurnStartHeading.x * sWheelTrialTurnStartHeading.x +
                sWheelTrialTurnStartHeading.z * sWheelTrialTurnStartHeading.z);
            float atDot = atLength > 0.001f && headingLength > 0.001f ?
                (applied.at.x * heading.x + applied.at.z * heading.z) / (atLength * headingLength) : 0f;
            float startDot = headingLength > 0.001f && startLength > 0.001f ?
                (sWheelTrialTurnStartHeading.x * heading.x +
                    sWheelTrialTurnStartHeading.z * heading.z) / (startLength * headingLength) : 0f;
            float angle = (float)(Math.Acos(Math.Max(-1f, Math.Min(1f, startDot))) * 180.0 / Math.PI);
            float hx = headingLength > 0.001f ? heading.x / headingLength : 0f;
            float hz = headingLength > 0.001f ? heading.z / headingLength : 0f;
            float front = World.GetTerrainHeight(position.x + hx * 1.45f,
                position.z + hz * 1.45f);
            float rear = World.GetTerrainHeight(position.x - hx * 1.45f,
                position.z - hz * 1.45f);
            float grade = (front - rear) / 2.9f;
            float rightScale = (float)Math.Sqrt(applied.right.x * applied.right.x +
                applied.right.y * applied.right.y + applied.right.z * applied.right.z);
            float atScale = (float)Math.Sqrt(applied.at.x * applied.at.x +
                applied.at.y * applied.at.y + applied.at.z * applied.at.z);
            Log("LOCAL DRIVE WHEEL turn stage=" + stage + " position=" + position +
                " heading=" + heading + " yawFromStart=" + angle + " grade=" + grade +
                " appliedAtDot=" + atDot + " rightScale=" + rightScale +
                " atScale=" + atScale + " appliedAt=" + applied.at +
                " terrain=" + World.GetTerrainType(position));
        }

#endif
#if DRIVE_WHEEL_VALIDATION || DRIVE_SEAT_VALIDATION
        private static void FindWheelTrialSlope()
        {
            int checkedPoints = 0;
            foreach (float radius in new float[] { 24f, 48f, 80f })
            for (float x = 879f - radius; x <= 879f + radius; x += 8f)
            for (float z = 657f - radius; z <= 657f + radius; z += 8f)
            {
                if (++checkedPoints % 24 == 0) Simulator.Sleep(0);
                Vector3 origin = new Vector3(x, World.GetTerrainHeight(x, z), z);
                TerrainType type = World.GetTerrainType(origin);
                if (type != TerrainType.WorldRoad && type != TerrainType.WorldTerrain) continue;
                float gx = (World.GetTerrainHeight(x + 1f, z) - World.GetTerrainHeight(x - 1f, z)) * 0.5f;
                float gz = (World.GetTerrainHeight(x, z + 1f) - World.GetTerrainHeight(x, z - 1f)) * 0.5f;
                float grade = (float)Math.Sqrt(gx * gx + gz * gz);
                if (grade < 0.055f || grade > 0.17f) continue;
                Vector3 direction = new Vector3(gx / grade, 0f, gz / grade);
                DriveTerrainBlock reason; float distance;
                if (DriveBlockedByWater(origin, direction) ||
                    DriveBlockedByTerrain(origin, direction, Vector3.Zero, false, out reason) ||
                    DriveTerrainHazardAhead(origin, direction, direction.x, direction.z, 17f,
                        out distance, out reason)) continue;
                sWheelTrialSlopeOrigin = origin;
                sWheelTrialSlopeDirection = direction;
                Log("LOCAL DRIVE WHEEL slope start=" + origin + " grade=" + grade + " ground=" + type);
                return;
            }
            Log("LOCAL DRIVE WHEEL no suitable slope; using the flat comparison strip");
        }
#endif

        // Only the local P1 drives. This file replaces LocalDriveRouteTrial in a QA build.
        static partial void RunLocalRouteTrial(Sim sim)
        {
            if (sCameraTrialScheduled || sim == null || sim.SimDescription == null ||
                !IsLocalPlayerSim(sim.SimDescription) ||
                NetworkSimId(sim.SimDescription) != PlayerNetworkBase + 1) return;
            sCameraTrialScheduled = true;
            Simulator.AddObject(new OneShotFunctionTask(new Function(delegate
            {
                DateTime deadline = DateTime.UtcNow.AddSeconds(60);
                while ((!sRecoveryReadySent || sPlayerSims.Count != 2) && DateTime.UtcNow < deadline)
                    Simulator.Sleep(0);
                if (!sRecoveryReadySent || sPlayerSims.Count != 2)
                { Log("LOCAL DRIVE CAMERA FAIL registration timed out"); return; }
#if DRIVE_WHEEL_VALIDATION || DRIVE_SEAT_VALIDATION
                FindWheelTrialSlope();
#endif
                SimDescription other = FindNetworkSim(PlayerNetworkBase + 2);
                Log("LOCAL DRIVE CAMERA P2 stationary position=" +
                    (other == null || other.CreatedSim == null ? "unavailable" : other.CreatedSim.Position.ToString()));
                DateTime start = DateTime.UtcNow.AddSeconds(4);
                while (DateTime.UtcNow < start) Simulator.Sleep(0);
                InteractionInstance drive = ManualDrive.Singleton.CreateInstance(sim, sim,
                    new InteractionPriority(InteractionPriorityLevel.UserDirected), false, true);
                sCameraTrialQueued = sim.InteractionQueue.Add(drive);
                Log("LOCAL DRIVE CAMERA queued=" + sCameraTrialQueued + " action=" + drive.Id);
            })));
        }

        static partial void SetLocalTrialSpawn(ulong driver, ref Vector3 position, ref Vector3 forward)
        {
            if (!sCameraTrialQueued || sCameraTrialDone || driver != PlayerNetworkBase + 1) return;
            float x = 879f, z = 657f;
            position = new Vector3(x, World.GetTerrainHeight(x, z), z);
            forward = new Vector3(0.8f, 0f, -0.6f);
#if DRIVE_WHEEL_VALIDATION || DRIVE_SEAT_VALIDATION
            if (sWheelTrialSlopeDirection.Length() > 0.5f)
            {
                position = sWheelTrialSlopeOrigin;
                forward = sWheelTrialSlopeDirection;
            }
#endif
            Log("LOCAL DRIVE CAMERA spawn=" + position + " heading=" + forward +
                " terrain=" + World.GetTerrainType(position));
        }

        static partial void PlaceLocalCameraTrialCar(ulong driver, CarOwnable car)
        {
            if (driver != PlayerNetworkBase + 1 || ++sCameraTrialEntries <= 1 ||
                sCameraTrialEntries > sCameraTrialPasses.Length) return;
            // Both fixtures start each measured entry on the same strip. The
            // car is empty here; ordinary seat and pose publication follow.
#if DRIVE_WHEEL_VALIDATION || DRIVE_SEAT_VALIDATION
            if (sWheelTrialSlopeDirection.Length() > 0.5f)
            {
                car.SetPosition(sWheelTrialSlopeOrigin);
                car.SetForward(sWheelTrialSlopeDirection);
            }
            else
#endif
            {
                car.SetPosition(new Vector3(879f, World.GetTerrainHeight(879f, 657f), 657f));
                car.SetForward(new Vector3(0.8f, 0f, -0.6f));
            }
            RememberDriveParkPose(driver, car);
        }

        private static void FinishLocalCameraTrial(CarOwnable car, Sim sim, ulong driver)
        {
            if (car == null || car.HasBeenDestroyed) return;
            Simulator.AddObject(new OneShotFunctionTask(new Function(delegate
            {
                DateTime deadline = DateTime.UtcNow.AddSeconds(15);
                while (DateTime.UtcNow < deadline && !MultiplayerSessionFailed &&
                    (car.Driver == sim || !sParkedCars.ContainsKey(driver))) Simulator.Sleep(0);
                if (car.HasBeenDestroyed)
                { Log("LOCAL DRIVE CAMERA final destroyed=True"); return; }
                float displacement = (car.Position - sCameraTrialStartPosition).Length();
                Log("LOCAL DRIVE CAMERA final displacement=" + displacement +
                    " position=" + car.Position + " inWorld=" + car.InWorld +
                    " parked=" + sParkedCars.ContainsKey(driver) +
                    " worldFollow=" + (sCameraTrackedCar == car) +
                    " nativeFollowId=" + DriveCameraFollowId() +
                    " timedOut=" + (DateTime.UtcNow >= deadline));
                if (displacement < 8f)
                    Log("LOCAL DRIVE CAMERA blocked or slow; choose a different open-road area");
                if (sCameraTrialPass + 1 >= sCameraTrialPasses.Length)
                {
                    Log("LOCAL DRIVE CAMERA manual controls ready");
#if !DRIVE_SEAT_VALIDATION
                    RunLocalTerrainSafetyTrial();
#endif
                    return;
                }
                if (MultiplayerSessionFailed || DateTime.UtcNow >= deadline) return;
                sCameraTrialPass++;
                sCameraTrialDone = false;
                sCameraTrialWarmup = DateTime.MinValue;
                sCameraTrialVSent = sCameraTrialOpenRoadLogged = sCameraTrialBlockedLogged = false;
#if DRIVE_WHEEL_VALIDATION
                sWheelTrialTurnStarted = sWheelTrialTurnEnded = false;
#endif
                DateTime next = DateTime.UtcNow.AddSeconds(1);
                while (DateTime.UtcNow < next) Simulator.Sleep(0);
                InteractionInstance drive = ManualDrive.Singleton.CreateInstance(sim, sim,
                    new InteractionPriority(InteractionPriorityLevel.UserDirected), false, true);
                sCameraTrialQueued = sim.InteractionQueue.Add(drive);
                Log("LOCAL DRIVE CAMERA repeat mode=" + sCameraTrialPasses[sCameraTrialPass] +
                    " queued=" + sCameraTrialQueued);
            })));
        }

        // Read-only terrain QA runs after Q and never moves a Sim or car. Yield
        // between small batches so the camera drive capture has already ended.
        private static void RunLocalTerrainSafetyTrial()
        {
            Vector3 dropPoint = Vector3.Zero, risePoint = Vector3.Zero;
            Vector3 dropDirection = Vector3.Zero, riseDirection = Vector3.Zero;
            Vector3 flatControl = Vector3.Zero, slopeControl = Vector3.Zero;
            float dropDistance = 0f, riseDistance = 0f;
            string dropForward = null, dropReverse = null, riseForward = null, riseReverse = null;
            bool hasDrop = false, hasRise = false, hasFlat = false, hasSlope = false;
            int inspected = 0, rejected = 0, routeGaps = 0;
            Vector3[] directions = { new Vector3(1f, 0f, 0f), new Vector3(-1f, 0f, 0f),
                new Vector3(0f, 0f, 1f), new Vector3(0f, 0f, -1f) };
            try
            {
                for (float x = 192f; x <= 1856f && (!hasDrop || !hasRise || !hasFlat || !hasSlope); x += 104f)
                for (float z = 192f; z <= 1856f && (!hasDrop || !hasRise || !hasFlat || !hasSlope); z += 104f)
                {
                    float y = World.GetTerrainHeight(x, z);
                    Vector3 point = new Vector3(x, y, z);
                    if (!DriveParkPoseValid(point, directions[0]) || DriveBlockedByWater(point, directions[0]))
                        continue;
                    if (!LocalTrialFlatPlateau(point)) continue;
                    foreach (Vector3 direction in directions)
                    {
                        DriveTerrainBlock footprint;
                        if (DriveBlockedByTerrain(point, direction, Vector3.Zero, false, out footprint)) continue;
                        float distance;
                        DriveTerrainBlock hazard;
                        bool blocked = DriveTerrainHazardAhead(point, direction,
                            direction.x, direction.z,
                            22f, out distance, out hazard);
                        inspected++;
                        if (blocked && hazard == DriveTerrainBlock.ApproachUnroutable)
                            routeGaps++;
                        if (blocked && distance >= 5f)
                        {
                            if (hazard == DriveTerrainBlock.ApproachDrop && !hasDrop)
                            {
                                string forward, reverse;
                                if (SimulateLocalTerrainStop(point, direction, hazard, false, out forward) &&
                                    SimulateLocalTerrainStop(point, direction, hazard, true, out reverse))
                                { hasDrop = true; dropPoint = point; dropDirection = direction; dropDistance = distance;
                                    dropForward = forward; dropReverse = reverse; }
                                else rejected++;
                            }
                            if (hazard == DriveTerrainBlock.ApproachRise && !hasRise)
                            {
                                string forward, reverse;
                                if (SimulateLocalTerrainStop(point, direction, hazard, false, out forward) &&
                                    SimulateLocalTerrainStop(point, direction, hazard, true, out reverse))
                                { hasRise = true; risePoint = point; riseDirection = direction; riseDistance = distance;
                                    riseForward = forward; riseReverse = reverse; }
                                else rejected++;
                            }
                        }
                        else if (!blocked)
                        {
                            float ahead = World.GetTerrainHeight(x + direction.x * 8f,
                                z + direction.z * 8f);
                            float grade = Math.Abs(ahead - y) / 8f;
                            if (grade < 0.02f && !hasFlat) { hasFlat = true; flatControl = point; }
                            if (grade >= 0.05f && grade <= 0.25f && !hasSlope)
                            { hasSlope = true; slopeControl = point; }
                        }
                        if (hasDrop && hasRise && hasFlat && hasSlope) break;
                    }
                    if (inspected % 12 == 0) Simulator.Sleep(0);
                }
                Log("LOCAL DRIVE TERRAIN scan candidates=" + inspected + " rejected=" + rejected +
                    " broadRouteGaps=" + routeGaps +
                    " drop=" + hasDrop + " rise=" + hasRise +
                    " flat=" + hasFlat + " gradual=" + hasSlope +
                    " flatPoint=" + flatControl + " gradualPoint=" + slopeControl);
                if (hasDrop)
                {
                    Log("LOCAL DRIVE TERRAIN drop plateau=" + dropPoint + " direction=" +
                        dropDirection + " unsafeStrip=" + dropDistance);
                    Log("LOCAL DRIVE TERRAIN " + dropForward);
                    Log("LOCAL DRIVE TERRAIN " + dropReverse);
                }
                if (hasRise)
                {
                    Log("LOCAL DRIVE TERRAIN rise plateau=" + risePoint + " direction=" +
                        riseDirection + " unsafeStrip=" + riseDistance);
                    Log("LOCAL DRIVE TERRAIN " + riseForward);
                    Log("LOCAL DRIVE TERRAIN " + riseReverse);
                }
            }
            catch (Exception error)
            { Log("LOCAL DRIVE TERRAIN FAIL query=" + error.GetType().Name + " " + error.Message); }
        }

        private static bool LocalTrialFlatPlateau(Vector3 point)
        {
            const float radius = 2f;
            float minimum = point.y, maximum = point.y;
            float[] offsets = { -radius, radius };
            foreach (float offset in offsets)
            {
                float xHeight = World.GetTerrainHeight(point.x + offset, point.z);
                float zHeight = World.GetTerrainHeight(point.x, point.z + offset);
                minimum = Math.Min(minimum, Math.Min(xHeight, zHeight));
                maximum = Math.Max(maximum, Math.Max(xHeight, zHeight));
            }
            return maximum - minimum <= 0.35f;
        }

        private static bool SimulateLocalTerrainStop(Vector3 start, Vector3 travel,
            DriveTerrainBlock expected, bool reverseGear, out string result)
        {
            result = null;
            Vector3 point = start;
            float speed = reverseGear ? -15f : 15f;
            // The car faces opposite the travel direction in reverse gear.
            Vector3 heading = reverseGear ? new Vector3(-travel.x, 0f, -travel.z) : travel;
            for (int step = 0; step < 120; step++)
            {
                float travelX = heading.x * speed, travelZ = heading.z * speed;
                float distance;
                DriveTerrainBlock reason;
                if (DriveTerrainHazardAhead(point, heading, travelX, travelZ, 22f,
                    out distance, out reason))
                {
                    if (reason != expected) return false;
                    float capped = Math.Min(Math.Abs(speed),
                        DriveTerrainGeometry.SafeApproachSpeed(distance,
                            DriveTerrainGeometry.BodyExtent(heading.x, heading.z,
                                travelX, travelZ)));
                    speed = reverseGear ? -capped : capped;
                    if (capped <= 0.2f)
                    {
                        float bumperMargin = distance - DriveTerrainGeometry.BodyExtent(
                            heading.x, heading.z, travelX, travelZ);
                        result = "stop=" + expected + " gear=" +
                            (reverseGear ? "reverse" : "forward") + " reason=" + reason +
                            " point=" + point + " unsafeStrip=" + distance +
                            " bumperMarginLowerBound=" + bumperMargin +
                            " pass=" + (bumperMargin >= 1.5f);
                        return bumperMargin >= 1.5f;
                    }
                }
                float move = Math.Abs(speed) * 0.1f;
                float nx = point.x + travel.x * move, nz = point.z + travel.z * move;
                Vector3 next = new Vector3(nx, World.GetTerrainHeight(nx, nz), nz);
                DriveTerrainBlock guardReason;
                if (DriveTerrainApproachTooClose(point, next, heading, out guardReason))
                {
                    if (guardReason != expected) return false;
                    float currentDistance;
                    DriveTerrainBlock currentReason;
                    if (!DriveTerrainHazardAhead(point, heading, travelX, travelZ, 22f,
                        out currentDistance, out currentReason) || currentReason != expected)
                        return false;
                    float bumperMargin = currentDistance - DriveTerrainGeometry.BodyExtent(
                        heading.x, heading.z, travelX, travelZ);
                    result = "stop=" + expected + " gear=" +
                        (reverseGear ? "reverse" : "forward") + " guard=" + guardReason +
                        " point=" + point + " bumperMarginLowerBound=" + bumperMargin +
                        " pass=" + (bumperMargin >= 1.5f);
                    return bumperMargin >= 1.5f;
                }
                point = next;
                if (step % 8 == 7) Simulator.Sleep(0);
            }
            return false;
        }

        static partial void SetLocalTrialInput(ulong driver, ref uint keys)
        {
            if (!sCameraTrialQueued || sCameraTrialDone || driver != PlayerNetworkBase + 1) return;
            CarOwnable car;
            if (!sDriveCars.TryGetValue(driver, out car) || car == null || car.HasBeenDestroyed) return;
            DateTime now = DateTime.UtcNow;
            if (sCameraTrialWarmup == DateTime.MinValue)
            {
                sCameraTrialWarmup = now;
                Log("LOCAL DRIVE CAMERA warmup started car=" + car.ObjectId +
                    " position=" + car.Position + " nativeFollowId=" + DriveCameraFollowId());
            }
            keys = 0;
            if ((now - sCameraTrialWarmup).TotalSeconds < 2) return;
            if (!sCameraTrialVSent)
            {
                sCameraTrialVSent = true;
                sCameraTrialCycleOverride = sCameraTrialPasses[sCameraTrialPass];
                keys = 1024U;
                Log("LOCAL DRIVE CAMERA V pressed once car=" + car.ObjectId);
                return;
            }
            if (!sCameraTrialOpenRoadLogged)
            {
                if (sTrialViewMode != sCameraTrialPasses[sCameraTrialPass] || sTrialViewCar != car)
                {
                    if ((now - sCameraTrialWarmup).TotalSeconds < 5) return;
                    sCameraTrialDone = true;
                    keys = 16U;
                    Log("LOCAL DRIVE CAMERA FAIL follow did not attach; choose area or inspect V mode");
                    return;
                }
                sCameraTrialOpenRoadLogged = true;
                sCameraTrialStartPosition = car.Position;
                sCameraTrialDriveStart = now.AddMilliseconds(350);
                sCameraTrialNextLog = now;
                SimDescription other = FindNetworkSim(PlayerNetworkBase + 2);
                Sim otherSim = other == null ? null : other.CreatedSim;
                float otherDistance = otherSim == null ? -1f : (otherSim.Position - car.Position).Length();
                Log("LOCAL DRIVE CAMERA open-road started after V before W car=" + car.ObjectId +
                    " position=" + car.Position + " heading=" + car.ForwardVector +
                    " terrain=" + World.GetTerrainType(car.Position) +
                    " P2distance=" + otherDistance + " worldFollow=" + (sCameraTrackedCar == car) +
                    " nativeFollowId=" + DriveCameraFollowId());
                Log("LOCAL DRIVE CAMERA measured mode=" + sTrialViewMode + " before W");
                return;
            }
            double elapsed = (now - sCameraTrialDriveStart).TotalSeconds;
            if (now >= sCameraTrialNextLog)
            {
                float displacement = (car.Position - sCameraTrialStartPosition).Length();
                Log("LOCAL DRIVE CAMERA progress elapsed=" + elapsed + " displacement=" + displacement +
                    " position=" + car.Position + " heading=" + car.ForwardVector +
                    " terrain=" + World.GetTerrainType(car.Position) +
                    " worldFollow=" + (sCameraTrackedCar == car) +
                    " nativeFollowId=" + DriveCameraFollowId());
                sCameraTrialNextLog = now.AddSeconds(1);
                if (elapsed >= 2 && elapsed < 7 && displacement < 1f && !sCameraTrialBlockedLogged)
                {
                    sCameraTrialBlockedLogged = true;
                    Log("LOCAL DRIVE CAMERA blocked during W; choose a different open-road area");
                }
            }
            if (elapsed < 0) return;
#if DRIVE_SEAT_VALIDATION
#if DRIVE_RENDER_TURN
            if (elapsed < 6.5) { keys = 1U; return; }
            if (elapsed < 11.0)
            {
                if (sFinalCameraKey == 0)
                {
                    sFinalCameraKey = 1;
                    sFinalTurnStart = car.ForwardVector;
                    Log("LOCAL DRIVE CAMERA graphical turn start heading=" + sFinalTurnStart);
                }
                keys = 1U | 4U;
                return;
            }
            if (sFinalCameraKey == 1)
            {
                Log("LOCAL DRIVE CAMERA graphical turn end heading=" + car.ForwardVector +
                    " from=" + sFinalTurnStart + " position=" + car.Position);
                sFinalCameraKey++; keys = 1024U; return;
            }
            if (elapsed < 11.7) return;
            if (sFinalCameraKey == 2) { sFinalCameraKey++; keys = 1024U; return; }
            if (elapsed < 12.4) return;
            if (sFinalCameraKey == 3) { sFinalCameraKey++; keys = 1024U; return; }
            if (elapsed < 14.0) return;
#else
            if (elapsed < 5.0) { keys = 1U; return; }
            if (elapsed < 6.0) return;
#endif
#else
            if (elapsed < (sTrialViewMode == 5 ? 1.8 : 3.8)) { keys = 1U; return; }
            if (elapsed < (sTrialViewMode == 5 ? 4.7 : 4.8)) { keys = 2U; return; }
#if DRIVE_WHEEL_VALIDATION
            if (sTrialViewMode == 7 && elapsed >= 5.7)
            {
                if (elapsed < 7.2) { keys = 1U; return; }
                if (!sWheelTrialTurnStarted)
                {
                    sWheelTrialTurnStarted = true;
                    sWheelTrialTurnStartHeading = car.ForwardVector;
                    sWheelTrialTurnNextLog = now;
                    LogWheelTrialTurnPose(car, "start");
                }
                if (elapsed < 12.3)
                {
                    keys = 1U | 4U;
                    if (now >= sWheelTrialTurnNextLog)
                    {
                        LogWheelTrialTurnPose(car, "turning");
                        sWheelTrialTurnNextLog = now.AddSeconds(1);
                    }
                    return;
                }
                if (!sWheelTrialTurnEnded)
                {
                    sWheelTrialTurnEnded = true;
                    LogWheelTrialTurnPose(car, "half-turn-end");
                }
                if (elapsed < 13.1) return;
            }
#endif
            if (elapsed < 5.7) return;
#endif
            sCameraTrialDone = true;
            FinishLocalCameraTrial(car, FindNetworkSim(driver).CreatedSim, driver);
            Log("LOCAL DRIVE CAMERA Q after W and coast displacement=" +
                (car.Position - sCameraTrialStartPosition).Length());
            keys = 16U;
        }
    }
}
