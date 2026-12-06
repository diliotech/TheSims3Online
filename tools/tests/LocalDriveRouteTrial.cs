using System;
using System.Collections.Generic;
using Sims3.Gameplay;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Autonomy;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Interactions;
using Sims3.Gameplay.Objects;
using Sims3.Gameplay.Objects.Vehicles;
using Sims3.SimIFace;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private static bool sRouteTrialStarted;
        private static bool sContactTrialComplete;
        private static DateTime sContactTrialStart;
        private static bool sTrialMonitorStarted, sTrialFirstQSent, sTrialSecondQueued, sTrialSecondExitSent;
        private static DateTime sTrialSecondStarted, sTrialPushStarted;
        private static InteractionInstance sTrialFirstDrive, sTrialSecondDrive;
        private static readonly Dictionary<ulong, Vector3> sTrialStopPositions = new Dictionary<ulong, Vector3>();
        private static readonly Dictionary<ulong, Vector3> sTrialStopHeadings = new Dictionary<ulong, Vector3>();
        private static readonly Dictionary<ulong, ulong> sTrialFirstSources = new Dictionary<ulong, ulong>();
        private static readonly Dictionary<ulong, ulong> sTrialCarIds = new Dictionary<ulong, ulong>();

        // Compiled only into a local experiment. Never uses a player's actual car, seats or camera.
        static partial void RunLocalRouteTrial(Sim sim)
        {
            if (sRouteTrialStarted || !IsLocalPlayerSim(sim.SimDescription)) return;
            sRouteTrialStarted = true;
            Simulator.AddObject(new OneShotFunctionTask(new Function(delegate
            {
                DateTime deadline = DateTime.UtcNow.AddSeconds(60);
                while ((!sRecoveryReadySent || sPlayerSims.Count != 2) && DateTime.UtcNow < deadline)
                    Simulator.Sleep(0);
                if (!sRecoveryReadySent || sPlayerSims.Count != 2) { Log("local drive trial registration timed out"); return; }
                if (NetworkSimId(sim.SimDescription) == PlayerNetworkBase + 1)
                {
                    ProbeSunsetValleyGrade();
                    ProbeCarRoute(sim);
                }
                DateTime begin = DateTime.UtcNow.AddSeconds(4);
                while (DateTime.UtcNow < begin) Simulator.Sleep(0);
                InteractionInstance drive = ManualDrive.Singleton.CreateInstance(sim, sim,
                    new InteractionPriority(InteractionPriorityLevel.UserDirected), false, true);
                sTrialFirstDrive = drive;
                Log("local contact trial queued=" + sim.InteractionQueue.Add(drive));
            })));
        }

        static partial void SetLocalTrialSpawn(ulong driver, ref Vector3 position, ref Vector3 forward)
        {
            if (sContactTrialComplete) return;
            float distance = driver == PlayerNetworkBase + 1 ? -12f : 13f;
            forward = new Vector3(0.8f, 0f, -0.6f);
            float side = driver == PlayerNetworkBase + 2 ? 0.55f : 0f;
            float x = 879f + distance * forward.x + side * forward.z;
            float z = 657f + distance * forward.z - side * forward.x;
            position = new Vector3(x, World.GetTerrainHeight(x, z), z);
        }

        static partial void SetLocalTrialInput(ulong driver, ref uint keys)
        {
            if (sContactTrialComplete || sDriveCars.Count != 2) return;
            if (sContactTrialStart == DateTime.MinValue)
            {
                foreach (CarOwnable vehicle in sDriveCars.Values)
                    if (vehicle.Driver == null) return;
                sContactTrialStart = DateTime.UtcNow;
                Log("local contact trial both drivers ready");
            }
            double elapsed = (DateTime.UtcNow - sContactTrialStart).TotalSeconds;
            if (elapsed >= 19 && !sTrialMonitorStarted) StartLocalDriveRegressionMonitor();
            if (sTrialSecondQueued)
            {
                keys = 0;
                if (driver == PlayerNetworkBase + 1 && sTrialSecondStarted != DateTime.MinValue)
                {
                    double secondElapsed = (DateTime.UtcNow - sTrialSecondStarted).TotalSeconds;
                    // Reverse away from the parked contact, then check steering and braking.
                    if (secondElapsed >= 0.5 && secondElapsed < 1.5) keys = 2;
                    else if (secondElapsed >= 1.5 && secondElapsed < 2.5) keys = 2 | 4;
                    else if (secondElapsed >= 2.5 && secondElapsed < 3.5) keys = 1;
                }
                if (driver == PlayerNetworkBase + 2 && sTrialSecondStarted != DateTime.MinValue &&
                    (DateTime.UtcNow - sTrialSecondStarted).TotalSeconds >= 3 && !sTrialSecondExitSent)
                {
                    sTrialSecondExitSent = true;
                    RememberTrialStop(driver, "second-Q");
                    Log("LOCAL DRIVE REGRESSION second exit by Q driver=" + driver);
                    keys = 16;
                }
                return;
            }
            keys = 0;
            if (driver == PlayerNetworkBase + 1)
            {
                // Stay behind P2 until its Q and canonical parking pose have arrived.
                CarOwnable parked;
                if (elapsed >= 22 && sTrialPushStarted == DateTime.MinValue &&
                    sParkedCars.TryGetValue(PlayerNetworkBase + 2, out parked) &&
                    parked != null && !parked.HasBeenDestroyed && !DriveCarHasOccupant(parked) &&
                    sDriveParkWireStates.ContainsKey(PlayerNetworkBase + 2))
                {
                    sTrialPushStarted = DateTime.UtcNow;
                    Log("LOCAL DRIVE REGRESSION parked push phase started target=" + parked.ObjectId +
                        " position=" + parked.Position);
                }
                if (sTrialPushStarted != DateTime.MinValue)
                {
                    double pushTime = (DateTime.UtcNow - sTrialPushStarted).TotalSeconds;
                    if (pushTime < 8.5) keys = 1;
                    // Start with the camera free, then compare native follow while W stays down.
                    if (pushTime >= 4.5 && pushTime < 4.8) keys |= 1024;
                }
            }
            if (driver == PlayerNetworkBase + 1 &&
                    ((sTrialPushStarted != DateTime.MinValue &&
                      (DateTime.UtcNow - sTrialPushStarted).TotalSeconds >= 8.5) || elapsed >= 40))
            {
                if (!sTrialFirstQSent)
                {
                    sTrialFirstQSent = true;
                    RememberTrialStop(driver, "first-Q");
                    Log("LOCAL DRIVE REGRESSION first Q driver=" + driver + " elapsed=" + elapsed);
                }
                keys = 16;
            }
        }

        private static void RememberTrialStop(ulong driver, string cause)
        {
            CarOwnable car;
            if (sDriveCars.TryGetValue(driver, out car) && car != null && !car.HasBeenDestroyed)
            {
                sTrialStopPositions[driver] = car.Position;
                sTrialStopHeadings[driver] = car.ForwardVector;
                Log("LOCAL DRIVE REGRESSION stop baseline cause=" + cause + " driver=" + driver +
                    " car=" + car.ObjectId + " position=" + car.Position);
            }
        }

        private static void StartLocalDriveRegressionMonitor()
        {
            sTrialMonitorStarted = true;
            foreach (KeyValuePair<ulong, DrivePose> pair in sDrivePoses)
                sTrialFirstSources[pair.Key] = pair.Value.Source;
            foreach (KeyValuePair<ulong, CarOwnable> pair in sDriveCars)
                if (pair.Value != null && !pair.Value.HasBeenDestroyed)
                    sTrialCarIds[pair.Key] = pair.Value.ObjectId.Value;
            Simulator.AddObject(new OneShotFunctionTask(new Function(RunLocalDriveRegressionMonitor)));
        }

        private static void TrialSample(ulong driver, string phase, int tick)
        {
            CarOwnable car;
            SimDescription description = FindNetworkSim(driver);
            Sim rider = description == null ? null : description.CreatedSim;
            if (!sDriveCars.TryGetValue(driver, out car) || car == null)
            { Log("LOCAL DRIVE REGRESSION tick=" + tick + " phase=" + phase + " driver=" + driver + " car=missing"); return; }
            try
            {
                bool destroyed = car.HasBeenDestroyed;
                Inventory parent = destroyed ? null : Inventory.ParentInventory(car);
                Vector3 position = destroyed ? Vector3.Invalid : car.Position;
                Vector3 baseline;
                float displacement = sTrialStopPositions.TryGetValue(driver, out baseline) && !destroyed ?
                    (position - baseline).Length() : -1f;
                float riderDistance = rider != null && !destroyed ? (rider.Position - position).Length() : -1f;
                DriveParkWireState wire;
                string revision = sDriveParkWireStates.TryGetValue(driver, out wire) ? wire.Revision.ToString() : "none";
                string posture = rider == null || rider.Posture == null ? "none" : rider.Posture.GetType().Name;
                Vector3 heading = destroyed ? Vector3.Invalid : car.ForwardVector;
                bool validWorld = !destroyed && DriveParkPoseValid(position, heading);
                string terrain = validWorld ? World.GetTerrainType(position).ToString() : "invalid";
                float ground = validWorld ? World.GetTerrainHeight(position.x, position.z) : -1f;
                Log("LOCAL DRIVE REGRESSION tick=" + tick + " phase=" + phase + " driver=" + driver +
                    " car=" + car.ObjectId + " inWorld=" + car.InWorld + " destroyed=" + destroyed +
                    " inInventory=" + car.InInventory + " parentInventory=" +
                    (parent == null ? "none" : parent.Owner == null ? "owner-none" : parent.Owner.ObjectId.ToString()) +
                    " pos=" + position + " heading=" + heading + " terrain=" + terrain +
                    " ground=" + ground + " fromStop=" + displacement + " simDistance=" + riderDistance +
                    " simInWorld=" + (rider != null && rider.InWorld) + " posture=" + posture +
                    " seat=" + (rider != null && rider.Posture != null && rider.Posture.Container == car) +
                    " driverSeat=" + (rider != null && car.Driver == rider) + " parkedRevision=" + revision);
            }
            catch (Exception error)
            { Log("LOCAL DRIVE REGRESSION sample error tick=" + tick + " driver=" + driver + " " + error.GetType().Name + " " + error.Message); }
        }

        private static bool TrialBothCarsEmpty()
        {
            for (ulong driver = PlayerNetworkBase + 1; driver <= PlayerNetworkBase + 2; driver++)
            {
                CarOwnable car;
                if (!sDriveCars.TryGetValue(driver, out car) || car == null || car.HasBeenDestroyed ||
                    !car.InWorld || car.InInventory || DriveCarHasOccupant(car)) return false;
                SimDescription description = FindNetworkSim(driver);
                Sim rider = description == null ? null : description.CreatedSim;
                if (rider == null || rider.Posture == null || rider.Posture.Container == car || !rider.InWorld) return false;
            }
            return true;
        }

        private static bool TrialCarIdentityPreserved()
        {
            for (ulong driver = PlayerNetworkBase + 1; driver <= PlayerNetworkBase + 2; driver++)
            {
                CarOwnable car;
                ulong original;
                if (!sTrialCarIds.TryGetValue(driver, out original) ||
                    !sDriveCars.TryGetValue(driver, out car) || car == null || car.HasBeenDestroyed ||
                    car.ObjectId.Value != original) return false;
            }
            return true;
        }

        private static bool TrialCanonicalParity(out string gaps)
        {
            bool valid = true;
            gaps = "";
            for (ulong driver = PlayerNetworkBase + 1; driver <= PlayerNetworkBase + 2; driver++)
            {
                CarOwnable car;
                DriveParkWireState wire;
                DriveParkedPose lastPark;
                if (!sDriveCars.TryGetValue(driver, out car) || car == null || car.HasBeenDestroyed ||
                    !sDriveParkWireStates.TryGetValue(driver, out wire) ||
                    !sDriveParkedPoses.TryGetValue(driver, out lastPark))
                { valid = false; gaps += " driver=" + driver + ":missing"; continue; }
                float gap = (car.Position - wire.Position).Length();
                bool generation = lastPark.Source != 0 && wire.SourceAction == lastPark.Source;
                if (gap > 0.25f || !generation) valid = false;
                gaps += " driver=" + driver + ":" + gap + "/revision=" + wire.Revision +
                    "/wireSource=" + wire.SourceAction + "/lastDriveSource=" + lastPark.Source +
                    "/generation=" + generation;
            }
            return valid;
        }

        private static void RunLocalDriveRegressionMonitor()
        {
            ulong localDriver = 0;
            foreach (ulong driver in new ulong[] { PlayerNetworkBase + 1, PlayerNetworkBase + 2 })
            {
                SimDescription description = FindNetworkSim(driver);
                if (description != null && IsLocalPlayerSim(description)) localDriver = driver;
            }
            if (localDriver == 0) { Log("LOCAL DRIVE REGRESSION FAIL no local driver"); sContactTrialComplete = true; return; }
            DateTime deadline = DateTime.UtcNow.AddSeconds(80), firstParkedAt = DateTime.MinValue;
            DateTime secondExitAt = DateTime.MinValue;
            int tick = 0;
            bool secondEntered = false, remoteSecondEntered = false, sawParkPush = false;
            float parkedPushDistance = 0f, parkedPushYaw = 0f;
            uint firstParkRevision = 0;
            while (DateTime.UtcNow < deadline && !MultiplayerSessionFailed)
            {
                Simulator.Sleep(0);
                tick++;
                string phase = !sTrialSecondQueued ? "first-exit" : !secondEntered ? "reentry" :
                    !sTrialSecondExitSent ? "second-drive" : "second-exit";
                TrialSample(PlayerNetworkBase + 1, phase, tick);
                TrialSample(PlayerNetworkBase + 2, phase, tick);
                DrivePose remotePose;
                ulong remoteDriver = localDriver == PlayerNetworkBase + 1 ? PlayerNetworkBase + 2 : PlayerNetworkBase + 1;
                if (!sTrialStopPositions.ContainsKey(remoteDriver) && sDrivePoses.TryGetValue(remoteDriver, out remotePose) &&
                    remotePose.Stopped) RememberTrialStop(remoteDriver, "remote-terminal");
                DriveParkWireState park;
                if (sDriveParkWireStates.TryGetValue(PlayerNetworkBase + 2, out park))
                {
                    if (firstParkRevision == 0) firstParkRevision = park.Revision;
                    else if (park.Revision > firstParkRevision) sawParkPush = true;
                }
                if (localDriver == PlayerNetworkBase + 2 && !sTrialFirstQSent &&
                    sContactTrialStart != DateTime.MinValue &&
                    (DateTime.UtcNow - sContactTrialStart).TotalSeconds >= 20)
                {
                    sTrialFirstQSent = true;
                    RememberTrialStop(localDriver, "first-native-cancel");
                    SimDescription firstDescription = FindNetworkSim(localDriver);
                    Sim firstSim = firstDescription == null ? null : firstDescription.CreatedSim;
                    bool canceled = firstSim != null && sTrialFirstDrive != null &&
                        firstSim.InteractionQueue.CancelInteraction(sTrialFirstDrive.Id, ExitReason.UserCanceled);
                    Log("LOCAL DRIVE REGRESSION first native queue cancel driver=" + localDriver +
                        " action=" + (sTrialFirstDrive == null ? 0UL : sTrialFirstDrive.Id) +
                        " canceled=" + canceled);
                    if (!canceled) { Log("LOCAL DRIVE REGRESSION FAIL first native queue cancel rejected"); sContactTrialComplete = true; return; }
                }
                if (!sTrialSecondQueued)
                {
                    if (!sTrialFirstQSent || !TrialBothCarsEmpty()) { firstParkedAt = DateTime.MinValue; continue; }
                    if (firstParkedAt == DateTime.MinValue) firstParkedAt = DateTime.UtcNow;
                    if ((DateTime.UtcNow - firstParkedAt).TotalSeconds < 1.5) continue;
                    CarOwnable pushedCar;
                    Vector3 firstStop;
                    if (sDriveCars.TryGetValue(PlayerNetworkBase + 2, out pushedCar) && pushedCar != null &&
                        !pushedCar.HasBeenDestroyed && sTrialStopPositions.TryGetValue(PlayerNetworkBase + 2, out firstStop))
                    {
                        parkedPushDistance = (pushedCar.Position - firstStop).Length();
                        Vector3 firstHeading;
                        if (sTrialStopHeadings.TryGetValue(PlayerNetworkBase + 2, out firstHeading))
                        {
                            Vector3 currentHeading = pushedCar.ForwardVector;
                            parkedPushYaw = (float)(Math.Atan2(firstHeading.x * currentHeading.z -
                                firstHeading.z * currentHeading.x, firstHeading.x * currentHeading.x +
                                firstHeading.z * currentHeading.z) * 180 / Math.PI);
                        }
                    }
                    Log("LOCAL DRIVE REGRESSION before reentry parkedPushRevision=" + sawParkPush +
                        " displacement=" + parkedPushDistance + " yawDegrees=" + parkedPushYaw +
                        " firstRevision=" + firstParkRevision +
                        " currentRevision=" + (park == null ? 0 : park.Revision));
                    SimDescription ownDescription = FindNetworkSim(localDriver);
                    Sim own = ownDescription == null ? null : ownDescription.CreatedSim;
                    CarOwnable car;
                    if (own == null || !sDriveCars.TryGetValue(localDriver, out car) || car == null || car.HasBeenDestroyed)
                        { Log("LOCAL DRIVE REGRESSION FAIL reentry target unavailable driver=" + localDriver); sContactTrialComplete = true; return; }
                    sTrialSecondDrive = ManualDriveCar.Singleton.CreateInstance(car, own,
                        new InteractionPriority(InteractionPriorityLevel.UserDirected), false, true);
                    bool queued = own.InteractionQueue.Add(sTrialSecondDrive);
                    sTrialSecondQueued = true;
                    Log("LOCAL DRIVE REGRESSION car-click reentry driver=" + localDriver +
                        " car=" + car.ObjectId + " action=" + sTrialSecondDrive.Id + " queued=" + queued);
                    if (!queued) { Log("LOCAL DRIVE REGRESSION FAIL reentry queue rejected"); sContactTrialComplete = true; return; }
                    continue;
                }
                CarOwnable remoteCar;
                SimDescription remoteDescription = FindNetworkSim(remoteDriver);
                Sim remoteSim = remoteDescription == null ? null : remoteDescription.CreatedSim;
                DrivePose remoteSecondPose;
                ulong remoteFirstSource;
                if (sDriveCars.TryGetValue(remoteDriver, out remoteCar) && remoteCar != null &&
                    remoteSim != null && remoteCar.Driver == remoteSim &&
                    sDrivePoses.TryGetValue(remoteDriver, out remoteSecondPose) &&
                    sTrialFirstSources.TryGetValue(remoteDriver, out remoteFirstSource) &&
                    remoteSecondPose.Source != remoteFirstSource) remoteSecondEntered = true;
                CarOwnable localCar;
                SimDescription localDescription = FindNetworkSim(localDriver);
                Sim localSim = localDescription == null ? null : localDescription.CreatedSim;
                if (sDriveCars.TryGetValue(localDriver, out localCar) && localCar != null && localSim != null &&
                    localCar.Driver == localSim && localSim.Posture != null && localSim.Posture.Container == localCar)
                {
                    if (!secondEntered)
                    {
                        secondEntered = true; sTrialSecondStarted = DateTime.UtcNow;
                        Log("LOCAL DRIVE REGRESSION second entry driver=" + localDriver + " car=" + localCar.ObjectId);
                    }
                }
                if (secondEntered && localDriver == PlayerNetworkBase + 1 && !sTrialSecondExitSent &&
                    (DateTime.UtcNow - sTrialSecondStarted).TotalSeconds >= 5)
                {
                    sTrialSecondExitSent = true;
                    RememberTrialStop(localDriver, "second-native-cancel");
                    bool canceled = localSim.InteractionQueue.CancelInteraction(sTrialSecondDrive.Id, ExitReason.UserCanceled);
                    Log("LOCAL DRIVE REGRESSION second native queue cancel driver=" + localDriver +
                        " action=" + sTrialSecondDrive.Id + " canceled=" + canceled);
                    if (!canceled) { Log("LOCAL DRIVE REGRESSION FAIL native queue cancel rejected"); sContactTrialComplete = true; return; }
                }
                if (!secondEntered || !sTrialSecondExitSent || !TrialBothCarsEmpty())
                { secondExitAt = DateTime.MinValue; continue; }
                if (secondExitAt == DateTime.MinValue) secondExitAt = DateTime.UtcNow;
                if ((DateTime.UtcNow - secondExitAt).TotalSeconds < 1.5) continue;
                bool identity = TrialCarIdentityPreserved();
                string parityGaps;
                bool parity = TrialCanonicalParity(out parityGaps);
                if (!parity && (DateTime.UtcNow - secondExitAt).TotalSeconds < 8) continue;
                Log("LOCAL DRIVE REGRESSION " +
                    (identity && remoteSecondEntered && parity && sawParkPush && parkedPushDistance > 0.01f ? "PASS" : "PARTIAL") +
                    " cars remained in world after P2 native cancel, parked push, P1 Q, " +
                    "car-click reentry, P2 Q and P1 native queue cancel; " +
                    "carIdsPreserved=" + identity + " remoteSecondEntry=" + remoteSecondEntered +
                    " canonicalParity=" + parity + parityGaps +
                    " parkedPushRevision=" + (sawParkPush ? "advanced" : "unchanged") +
                    " parkedPushDistance=" + parkedPushDistance + " parkedPushYawDegrees=" +
                    parkedPushYaw + " driver=" + localDriver);
                sContactTrialComplete = true;
                return;
            }
            Log("LOCAL DRIVE REGRESSION FAIL timeout driver=" + localDriver + " secondQueued=" +
                sTrialSecondQueued + " secondEntered=" + secondEntered + " secondExitSent=" + sTrialSecondExitSent +
                " bothEmpty=" + TrialBothCarsEmpty() + " parkedPushRevision=" + sawParkPush);
            sContactTrialComplete = true;
        }

        private static void ProbeSunsetValleyGrade()
        {
            Vector3 forward = new Vector3(0.8f, 0f, -0.6f);
            bool flatTrialSurface = true;
            for (int slot = 0; slot < 2; slot++)
            {
                float distance = slot == 0 ? -12f : 13f, side = slot == 0 ? 0f : 0.55f;
                float x = 879f + distance * forward.x + side * forward.z;
                float z = 657f + distance * forward.z - side * forward.x;
                Vector3 center = new Vector3(x, World.GetTerrainHeight(x, z), z);
                float px = x - forward.x * 0.5f, pz = z - forward.z * 0.5f;
                Vector3 previous = new Vector3(px, World.GetTerrainHeight(px, pz), pz);
                DriveTerrainBlock roadReason;
                bool roadBlocked = DriveBlockedByTerrain(center, forward, previous, true, out roadReason);
                if (roadBlocked) flatTrialSurface = false;
                Log("LOCAL DRIVE REGRESSION road floor slot=" + (slot + 1) + " center=" + center +
                    " terrain=" + World.GetTerrainType(center) + " rise=" + (center.y - previous.y) +
                    " blocked=" + roadBlocked + " reason=" + roadReason);
            }
            bool worldRoadFound = false, worldRoadAccepted = false;
            float nearestRoadDistance = Single.MaxValue;
            Vector3 nearestRoad = Vector3.Invalid;
            DriveTerrainBlock nearestRoadReason = DriveTerrainBlock.Invalid;
            for (float dx = -48f; dx <= 48f; dx += 4f)
            {
                for (float dz = -48f; dz <= 48f; dz += 4f)
                {
                    float x = 879f + dx, z = 657f + dz;
                    try
                    {
                        Vector3 candidate = new Vector3(x, World.GetTerrainHeight(x, z), z);
                        if (World.GetTerrainType(candidate) != TerrainType.WorldRoad) continue;
                        float distance = dx * dx + dz * dz;
                        if (distance >= nearestRoadDistance) continue;
                        worldRoadFound = true;
                        nearestRoadDistance = distance;
                        nearestRoad = candidate;
                        float px = x - forward.x * 0.5f, pz = z - forward.z * 0.5f;
                        Vector3 previous = new Vector3(px, World.GetTerrainHeight(px, pz), pz);
                        worldRoadAccepted = !DriveBlockedByWater(candidate, forward) &&
                            !DriveBlockedByTerrain(candidate, forward, previous, true, out nearestRoadReason);
                    }
                    catch (Exception error)
                    { Log("LOCAL DRIVE REGRESSION world road query error " + error.GetType().Name); }
                }
                Simulator.Sleep(0);
            }
            Log("LOCAL DRIVE REGRESSION world road found=" + worldRoadFound +
                " accepted=" + worldRoadAccepted + " position=" + nearestRoad +
                " distance=" + (worldRoadFound ? Math.Sqrt(nearestRoadDistance) : -1) +
                " reason=" + nearestRoadReason + " terrain=" +
                (worldRoadFound ? World.GetTerrainType(nearestRoad).ToString() : "none"));
            int supported = 0, blocked = 0, uphill = 0, drop = 0, queryErrors = 0;
            Vector3[] headings = new Vector3[] {
                new Vector3(1f, 0f, 0f), new Vector3(-1f, 0f, 0f),
                new Vector3(0f, 0f, 1f), new Vector3(0f, 0f, -1f) };
            for (float x = 160f; x <= 1840f; x += 140f)
            {
                for (float z = 160f; z <= 1840f; z += 140f)
                {
                    try
                    {
                        Vector3 center = new Vector3(x, World.GetTerrainHeight(x, z), z);
                        if (Single.IsNaN(center.y) || Single.IsInfinity(center.y) ||
                            Math.Abs(center.y) > 1000f) continue;
                        TerrainType terrain = World.GetTerrainType(center);
                        for (int direction = 0; direction < headings.Length; direction++)
                        {
                            Vector3 heading = headings[direction];
                            if (DriveBlockedByWater(center, heading)) continue;
                            float px = x - heading.x * 0.5f, pz = z - heading.z * 0.5f;
                            Vector3 previous = new Vector3(px, World.GetTerrainHeight(px, pz), pz);
                            if (Single.IsNaN(previous.y) || Single.IsInfinity(previous.y) ||
                                Math.Abs(previous.y) > 1000f) continue;
                            supported++;
                            DriveTerrainBlock reason;
                            if (!DriveBlockedByTerrain(center, heading, previous, true, out reason)) continue;
                            blocked++;
                            float front = World.GetTerrainHeight(x + heading.x * 1.45f,
                                z + heading.z * 1.45f);
                            float rear = World.GetTerrainHeight(x - heading.x * 1.45f,
                                z - heading.z * 1.45f);
                            float signedGrade = front - rear;
                            if (signedGrade > 0.4f)
                            {
                                uphill++;
                                if (uphill <= 2) Log("LOCAL DRIVE REGRESSION grade uphill center=" + center +
                                    " heading=" + heading + " terrain=" + terrain + " front=" + front +
                                    " rear=" + rear + " grade=" + signedGrade + " reason=" + reason);
                            }
                            else if (signedGrade < -0.4f)
                            {
                                drop++;
                                if (drop <= 2) Log("LOCAL DRIVE REGRESSION grade drop center=" + center +
                                    " heading=" + heading + " terrain=" + terrain + " front=" + front +
                                    " rear=" + rear + " grade=" + signedGrade + " reason=" + reason);
                            }
                        }
                    }
                    catch (Exception error)
                    {
                        queryErrors++;
                        if (queryErrors <= 2) Log("LOCAL DRIVE REGRESSION grade query error " +
                            error.GetType().Name + " x=" + x + " z=" + z);
                    }
                }
                Simulator.Sleep(0);
            }
            Log("LOCAL DRIVE REGRESSION grade supported=" + supported + " blocked=" + blocked +
                " flatTrialSurface=" + flatTrialSurface + " worldRoadAccepted=" + worldRoadAccepted +
                " uphill=" + uphill + " drop=" + drop + " queryErrors=" + queryErrors);
        }

        private static void ProbeCarRoute(Sim sim)
        {
            CarOwnable car = null;
            Route route = null;
            bool started = false;
            try
            {
                car = GlobalFunctions.CreateObjectOutOfWorld("carSedan") as CarOwnable;
                Vector3 origin;
                if (car == null || !TryFindDriveSpawn(car, sim, out origin))
                { Log("local sedan route trial no valid spawn"); return; }
                car.DestroyOnRelease = false;
                Vector3 forward = sim.ForwardVector;
                car.PlaceAt(origin, forward, sim);
                car.IdleAudio(false);
                origin = car.Position;
                Vector3 destination = origin + forward * 3f;
                destination.y = World.GetTerrainHeight(destination.x, destination.z);
                route = car.CreateRoute();
                if (route == null) { Log("local sedan route trial no routing component"); return; }
                bool inserted = route.InsertCustomPathAtIndex(0, new Vector3[] { origin, destination },
                    false, true, PathType.VehiclePath);
                Log("local sedan route trial inserted=" + inserted + " paths=" + route.GetNumPaths() +
                    " origin=" + origin + " destination=" + destination);
                if (!inserted || route.GetNumPaths() == 0) return;
                route.Tesselate(0.75f);
                car.SetCarSpeed(3f);
                car.SetCarAcceleration(5f);
                started = route.Start(new RouteAnimationSpec("walk"), RouteStartFlags.None);
                Log("local sedan route trial started=" + started);
                if (!started) return;
                DateTime end = DateTime.UtcNow.AddSeconds(2);
                float maxTravel = 0f;
                while (DateTime.UtcNow < end)
                {
                    Simulator.Sleep(0);
                    float travel = (car.Position - origin).Length();
                    maxTravel = Math.Max(maxTravel, travel);
                    if (travel > 2.9f) break;
                }
                Log("local sedan route trial maxTravel=" + maxTravel + " actual=" + car.Position +
                    " remaining=" + route.GetDistanceRemaining());
            }
            catch (Exception ex) { Log("local sedan route trial exception " + ex.GetType().Name + " " + ex.Message); }
            finally
            {
                if (route != null)
                {
                    try { if (started) route.Stop(StopMode.kStop_Emergency); }
                    finally { route.Dispose(); }
                }
                if (car != null && !car.HasBeenDestroyed) car.Destroy();
            }
        }
    }
}
