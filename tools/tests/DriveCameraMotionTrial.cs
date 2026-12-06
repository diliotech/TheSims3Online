using System;
using Sims3.Gameplay.Objects.Vehicles;
using Sims3.SimIFace;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private static CarOwnable sMotionTrialCar;
        private static Vector3 sMotionTrialLastPosition;
        private static DateTime sMotionTrialLastUpdate, sMotionTrialNextLog;
        private static float sMotionTrialFrameSeconds, sMotionTrialMaxStep;

        // QA only: the car's world pose, heading, collider and network snapshot
        // remain untouched. The active DeltaBuild0 rigs for carSedan and
        // carNormal2 bind transformBone at zero under offsetBone.
        private static bool ActivateDriveCameraMotionTrial(CarOwnable car)
        {
            if (car == null || car.HasBeenDestroyed || !car.InWorld) return false;
            ResetDriveCameraMotionTrial();
            try
            {
                Animation.CreateTransformController(car.ObjectId);
                sMotionTrialCar = car;
                Animation.SetBonePosition(car.ObjectId, "transformBone", Vector3.Zero, 0f);
                sMotionTrialLastPosition = car.Position;
                sMotionTrialLastUpdate = DateTime.UtcNow;
                sMotionTrialNextLog = sMotionTrialLastUpdate.AddSeconds(3);
                sMotionTrialFrameSeconds = 0.033f;
                sMotionTrialMaxStep = 0f;
                Log("LOCAL DRIVE MOTION active car=" + car.ObjectId + " position=" + car.Position);
                return true;
            }
            catch (Exception error)
            {
                Log("LOCAL DRIVE MOTION activation failed " + error.GetType().Name + " " + error.Message);
                ResetDriveCameraMotionTrial();
                return false;
            }
        }

        private static void UpdateDriveCameraMotionTrial(CarOwnable car)
        {
            if (car == null || car != sMotionTrialCar || car.HasBeenDestroyed) return;
            try
            {
                DateTime now = DateTime.UtcNow;
                float dt = (float)(now - sMotionTrialLastUpdate).TotalSeconds;
                sMotionTrialLastUpdate = now;
                Vector3 actual = car.Position;
                float dx = actual.x - sMotionTrialLastPosition.x;
                float dz = actual.z - sMotionTrialLastPosition.z;
                sMotionTrialLastPosition = actual;
                if (dt <= 0f || dt > 0.25f || dx * dx + dz * dz > 4f)
                {
                    Animation.SetBonePosition(car.ObjectId, "transformBone", Vector3.Zero, 0f);
                    return;
                }
                float step = (float)Math.Sqrt(dx * dx + dz * dz);
                if (step < 0.002f) return;
                sMotionTrialFrameSeconds += (Math.Max(0.016f, Math.Min(0.066f, dt)) -
                    sMotionTrialFrameSeconds) * 0.25f;
                float duration = Math.Max(0.016f, Math.Min(0.066f, sMotionTrialFrameSeconds));
                if (step > 0.6f)
                { dx *= 0.6f / step; dz *= 0.6f / step; }
                Vector3 heading = car.ForwardVector;
                float headingLength = (float)Math.Sqrt(heading.x * heading.x + heading.z * heading.z);
                if (headingLength < 0.5f) return;
                float forwardX = heading.x / headingLength, forwardZ = heading.z / headingLength;
                // Offset the mesh against the just-applied world step, then let
                // the native per-bone controller interpolate back to bind pose.
                Vector3 localOffset = new Vector3(
                    -dx * forwardZ + dz * forwardX, 0f,
                    -dx * forwardX - dz * forwardZ);
                Animation.SetBonePosition(car.ObjectId, "transformBone", localOffset, 0f);
                Animation.SetBonePosition(car.ObjectId, "transformBone", Vector3.Zero, duration);
                sMotionTrialMaxStep = Math.Max(sMotionTrialMaxStep, step);
                if (now >= sMotionTrialNextLog)
                {
                    Log("LOCAL DRIVE MOTION car=" + car.ObjectId + " maxStep=" +
                        sMotionTrialMaxStep + " inverseOffset=" + localOffset +
                        " interpolationSeconds=" + duration + " carPosition=" + actual);
                    sMotionTrialNextLog = now.AddSeconds(3);
                    sMotionTrialMaxStep = 0f;
                }
            }
            catch (Exception error)
            {
                Log("LOCAL DRIVE MOTION update failed " + error.GetType().Name + " " + error.Message);
                ResetDriveCameraMotionTrial();
            }
        }

        private static void ResetDriveCameraMotionTrial()
        {
            CarOwnable car = sMotionTrialCar;
            sMotionTrialCar = null;
            if (car == null || car.HasBeenDestroyed) return;
            try
            {
                Animation.SetBonePosition(car.ObjectId, "transformBone", Vector3.Zero, 0f);
                Log("LOCAL DRIVE MOTION reset car=" + car.ObjectId);
            }
            catch (Exception error)
            { Log("LOCAL DRIVE MOTION reset failed " + error.GetType().Name + " " + error.Message); }
        }
    }
}
