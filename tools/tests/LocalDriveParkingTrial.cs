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
        private static bool sParkingTrialScheduled, sParkingTrialDone;
        private static bool sParkingTrialDrivingToObstacle;
        private static DateTime sParkingTrialStart;

        static partial void RunLocalRouteTrial(Sim sim)
        {
            if (sParkingTrialScheduled || !IsLocalPlayerSim(sim.SimDescription)) return;
            sParkingTrialScheduled = true;
            Simulator.AddObject(new OneShotFunctionTask(new Function(delegate
            {
                DateTime deadline = DateTime.UtcNow.AddSeconds(45);
                while (!sRecoveryReadySent && DateTime.UtcNow < deadline) Simulator.Sleep(0);
                if (!sRecoveryReadySent) return;
                DateTime start = DateTime.UtcNow.AddSeconds(8);
                while (DateTime.UtcNow < start) Simulator.Sleep(0);
                InteractionInstance drive = ManualDrive.Singleton.CreateInstance(sim, sim,
                    new InteractionPriority(InteractionPriorityLevel.UserDirected), false, true);
                Log("LOCAL PARKING TRIAL queued=" + sim.InteractionQueue.Add(drive));
            })));
        }

        static partial void SetLocalTrialSpawn(ulong driver, ref Vector3 position, ref Vector3 forward)
        {
            if (sParkingTrialDone) return;
            const float x = 1034.5f, z = 968.2f;
            position = new Vector3(x, World.GetTerrainHeight(x, z), z);
            forward = new Vector3(0.8732f, 0f, 0.4873f);
        }

        static partial void SetLocalTrialInput(ulong driver, ref uint keys)
        {
            if (sParkingTrialDone) return;
            keys = 0;
            DateTime now = DateTime.UtcNow;
            if (sParkingTrialStart == DateTime.MinValue) sParkingTrialStart = now;
            if (sParkingTrialDrivingToObstacle)
            {
                if ((now - sParkingTrialStart).TotalSeconds < 3) { keys = 1U; return; }
                sParkingTrialDone = true;
                keys = 16U;
                Log("LOCAL PARKING TRIAL obstacle drive Q");
                return;
            }
            if ((now - sParkingTrialStart).TotalSeconds < 2) return;
            CarOwnable car;
            if (sDriveCars.TryGetValue(driver, out car))
            {
                Vector3 ahead = new Vector3(0f, 0f, 1f);
                Vector3 contact = new Vector3(1040f, 42.9077f, 972.7f);
                Vector3 road = new Vector3(1031.53f, 42.9077f, 966.68f);
                Log("LOCAL PARKING TRIAL begin world sweep");
                bool clear = !DriveBlockedByWorldGeometry(car, road, road + ahead * 0.4f, ahead, ahead);
                bool blocked = DriveBlockedByWorldGeometry(car, contact, contact + ahead * 0.4f, ahead, ahead);
                Vector3 reverse = new Vector3(0f, 0f, -1f);
                Vector3 pole = new Vector3(1035.57f, 42.9077f, 965f);
                bool poleHit = DriveBlockedByWorldGeometry(car, pole, pole + reverse * 0.4f, reverse, reverse);
                Log("LOCAL PARKING TRIAL world sweep clear=" + clear + " blocked=" + blocked + " pole=" + poleHit);
                SimDescription description = FindNetworkSim(driver);
                if (description != null && description.CreatedSim != null)
                    QueueLocalObstacleDrive(description.CreatedSim, car);
            }
            keys = 16U;
            sParkingTrialDone = true;
            Log("LOCAL PARKING TRIAL Q");
        }

        private static void QueueLocalObstacleDrive(Sim sim, CarOwnable car)
        {
            Simulator.AddObject(new OneShotFunctionTask(new Function(delegate
            {
                DateTime deadline = DateTime.UtcNow.AddSeconds(8);
                while (!(car.Parent is ParkingSpace) && DateTime.UtcNow < deadline) Simulator.Sleep(0);
                if (!(car.Parent is ParkingSpace)) { Log("LOCAL PARKING TRIAL failed to anchor"); return; }
                Log("LOCAL PARKING TRIAL anchored space=" + car.Parent.ObjectId);
                DateTime start = DateTime.UtcNow.AddSeconds(2);
                while (DateTime.UtcNow < start) Simulator.Sleep(0);
                sParkingTrialDrivingToObstacle = true;
                sParkingTrialDone = false;
                sParkingTrialStart = DateTime.MinValue;
                InteractionInstance drive = ManualDrive.Singleton.CreateInstance(sim, sim,
                    new InteractionPriority(InteractionPriorityLevel.UserDirected), false, true);
                Log("LOCAL PARKING TRIAL obstacle drive queued=" + sim.InteractionQueue.Add(drive));
            })));
        }

        static partial void PlaceLocalCameraTrialCar(ulong driver, CarOwnable car)
        {
            if (!sParkingTrialDrivingToObstacle) return;
            car.SetPosition(new Vector3(1040f, World.GetTerrainHeight(1040f, 970f), 970f));
            car.SetForward(new Vector3(0f, 0f, 1f));
            RememberDriveParkPose(driver, car);
        }
    }
}
