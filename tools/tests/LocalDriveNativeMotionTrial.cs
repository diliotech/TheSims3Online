using System;
using Sims3.Gameplay;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Objects.Vehicles;
using Sims3.SimIFace;

namespace TS3MultiplayerObservation
{
    // QA-only, single-world PMA probe. It never touches a playable/replicated car.
    public partial class Bootstrap
    {
        private static readonly ResourceKey sNativeMotionTrialClip =
            new ResourceKey(0x7FA6A92A0FD45819UL, 0x6B20C4F3U, 0U);

        private static void RunLocalNativeMotionTrial()
        {
            Simulator.AddObject(new OneShotFunctionTask(new Function(delegate
            {
                CarOwnable car = null;
                try
                {
                    DateTime actorDeadline = DateTime.UtcNow.AddSeconds(25);
                    while (Sim.ActiveActor == null && DateTime.UtcNow < actorDeadline)
                        Simulator.Sleep(0);
                    Sim actor = Sim.ActiveActor;
                    if (actor == null)
                    {
                        Log("LOCAL NATIVE MOTION aborted: no active Sim after 25s");
                        return;
                    }

                    car = CreateManualDriveCarModel("CarSedan");
                    if (car == null)
                    {
                        Log("LOCAL NATIVE MOTION aborted: CarSedan resource unavailable");
                        return;
                    }

                    // This strip was used by the previous disposable Sunset Valley camera trials.
                    // No driver, seat, route, manual physics, network or world save is involved.
                    const float x = 879f, z = 657f;
                    Vector3 start = new Vector3(x, World.GetTerrainHeight(x, z), z);
                    Vector3 end = new Vector3(x, World.GetTerrainHeight(x, z + 2f), z + 2f);
                    Vector3 forward = new Vector3(0f, 0f, 1f);
                    car.DestroyOnRelease = false;
                    car.PlaceAt(start, forward, actor);
                    Log("LOCAL NATIVE MOTION spawned id=" + car.ObjectId +
                        " inWorld=" + car.InWorld + " start=" + start +
                        " placed=" + car.Position + " display=" + car.DisplayPosition +
                        " slot=" + NativeMotionTrialSlot(car));
                    if (!car.InWorld || (car.Position - start).Length() > 0.5f)
                    {
                        Log("LOCAL NATIVE MOTION aborted: placement differs from requested strip");
                        return;
                    }

                    CameraController.SetPositionAndTarget(
                        new Vector3(x + 8f, start.y + 3f, z - 3f),
                        new Vector3(x, start.y + 0.8f, z + 1f));
                    DateTime warmup = DateTime.UtcNow.AddSeconds(2);
                    while (DateTime.UtcNow < warmup) Simulator.Sleep(0);

                    Vector3 measured = Animation.MeasureControllerDistanceTravelled(
                        car.ObjectId, sNativeMotionTrialClip);
                    Log("LOCAL NATIVE MOTION measured=" + measured +
                        " currentTaskIsCar=" + (Simulator.CurrentTask == car.ObjectId) +
                        " clip=" + sNativeMotionTrialClip + " expectedEnd=" + end);

                    DateTime begun = DateTime.UtcNow;
                    Animation.PlayProcedurallyMotionAccumulatedAnimation(
                        car.ObjectId, 0x2710U, sNativeMotionTrialClip, start, end);
                    Log("LOCAL NATIVE MOTION PMA returned elapsedMs=" +
                        (DateTime.UtcNow - begun).TotalMilliseconds);

                    // The managed PMA wrapper yields only when CurrentTask == car.ObjectId.
                    // This independent task observes the native motion without waiting on
                    // that callback. Its fixed deadline also covers a stalled controller.
                    DateTime deadline = begun.AddSeconds(4);
                    DateTime nextSample = DateTime.MinValue;
                    Vector3 previous = car.Position;
                    int samples = 0, changed = 0;
                    while (DateTime.UtcNow < deadline && !car.HasBeenDestroyed)
                    {
                        DateTime now = DateTime.UtcNow;
                        if (now >= nextSample)
                        {
                            Vector3 logic = car.Position;
                            Vector3 display = car.DisplayPosition;
                            if ((logic - previous).Length() > 0.005f) changed++;
                            previous = logic;
                            Log("LOCAL NATIVE MOTION sample=" + samples++ +
                                " elapsedMs=" + (now - begun).TotalMilliseconds +
                                " logic=" + logic + " display=" + display +
                                " slot=" + NativeMotionTrialSlot(car));
                            nextSample = now.AddMilliseconds(200);
                        }
                        Simulator.Sleep(0);
                    }
                    if (!car.HasBeenDestroyed)
                        Log("LOCAL NATIVE MOTION final logic=" + car.Position +
                            " display=" + car.DisplayPosition +
                            " slot=" + NativeMotionTrialSlot(car) +
                            " distanceFromStart=" + (car.Position - start).Length() +
                            " distanceFromEnd=" + (car.Position - end).Length() +
                            " changedSamples=" + changed + " samples=" + samples +
                            " completion=unobserved-callback");
                }
                catch (Exception error)
                {
                    Log("LOCAL NATIVE MOTION failed: " + error);
                }
                finally
                {
                    if (car != null && !car.HasBeenDestroyed)
                    {
                        Log("LOCAL NATIVE MOTION destroying disposable car id=" + car.ObjectId);
                        car.Destroy();
                    }
                }
            })));
        }

        private static string NativeMotionTrialSlot(CarOwnable car)
        {
            try { return car.GetPositionOfSlot(Slot.ContainmentSlot_0).ToString(); }
            catch (Exception error) { return "unavailable:" + error.GetType().Name; }
        }
    }
}
