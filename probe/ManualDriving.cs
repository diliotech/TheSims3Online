using System;
using System.Collections.Generic;
using Sims3.Gameplay;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Abstracts;
using Sims3.Gameplay.Autonomy;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.Interactions;
using Sims3.Gameplay.ObjectComponents;
using Sims3.Gameplay.Objects;
using Sims3.Gameplay.Objects.Vehicles;
using Sims3.Gameplay.Objects.Electronics;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;
using Sims3.UI;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const uint DrivePoseStart = 0xffffffa7, DrivePoseFinish = 0xffffffa8, DriveHorn = 0xffffffae, DriveImpact = 0xffffffaf;
        private const uint DriveRideRequest = 0xffffffbc, DriveRideResponse = 0xffffffbd, DriveRideExit = 0xffffffbe, DriveRadio = 0xffffffbf;
        private static readonly Dictionary<ulong, Sim> sDriveMenus = new Dictionary<ulong, Sim>();
        private static readonly Dictionary<ulong, DrivePose> sDrivePoses = new Dictionary<ulong, DrivePose>();
        private static readonly Dictionary<ulong, CarOwnable> sParkedCars = new Dictionary<ulong, CarOwnable>();
        private static readonly Dictionary<ulong, DriveParkedPose> sDriveParkedPoses = new Dictionary<ulong, DriveParkedPose>();
        private static readonly Dictionary<ulong, CarOwnable> sDriveCars = new Dictionary<ulong, CarOwnable>();
        private static readonly Dictionary<ObjectGuid, Matrix44> sDriveSlopeBasis = new Dictionary<ObjectGuid, Matrix44>();
        private static readonly Dictionary<ulong, RideRequest> sRideRequests = new Dictionary<ulong, RideRequest>();
        private struct DriveContactMotion
        {
            public Vector3 Velocity;
            public float YawRate;
        }
        private static readonly Dictionary<ulong, DriveContactMotion> sDriveContactVelocity = new Dictionary<ulong, DriveContactMotion>();
        private sealed class DriveWheelPlayback
        {
            public int Direction;
            public int Steer;
            public float Rate;
            public DateTime NextLoop;
        }
        private static readonly Dictionary<ulong, DriveWheelPlayback> sDriveWheelPlayback =
            new Dictionary<ulong, DriveWheelPlayback>();
        private const uint DriveWheelTrack = 0x7A05U;
        private static readonly ResourceKey DriveWheelForwardClip =
            new ResourceKey(0x623A11A8B33A4480UL, 0x6B20C4F3U, 0U);
        private static readonly ResourceKey DriveWheelReverseClip =
            new ResourceKey(0x5ED8FFDF6D4B52D5UL, 0x6B20C4F3U, 0U);
        private static readonly ResourceKey DriveWheelStopClip =
            new ResourceKey(0x0E0D1AC2E182CD01UL, 0x6B20C4F3U, 0U);
        private static readonly List<Sim> sDriveExits = new List<Sim>();
        private static CarOwnable sCameraTrackedCar;
        private enum DriveView { Following = 1, Segments = 2, Free = 3 }
        private static DriveView sDriveView;
        private static CarOwnable sSegmentViewCar;
        private static Vector3 sSegmentViewCenter;
        private static uint sDriveViewEntry;
        private static bool sViewerIsPassenger;
        private static Vector3 sDriveCameraSample, sDriveCameraEyeOffset, sDriveCameraAimOffset;
        private static bool sDriveCameraUseSeatSlot;
        private static int sDriveCameraUiSamples;
        private static readonly object sDriveSceneLock = new object();
        private static CarOwnable sPairedDriveCar;
        private static Vector3 sDriveSceneTarget, sDriveSceneForward;
        private static DateTime sDriveSceneTick;
        private static bool sDriveSceneHasTarget;
        private static float sDriveScenePitch, sDriveSceneRoll;
        private static CarOwnable sGraphicFollowCar;
        private static DateTime sNextGraphicFollowRequest;
        private static uint sGraphicFollowSequence;
        private struct DriveGraphicRequest
        {
            public uint Magic;
            public volatile uint Sequence;
            public uint GuidLow, GuidHigh, Mode;
            public float EyeX, EyeY, EyeZ, AimX, AimY, AimZ;
        }
        private const ulong DriveCarNetworkOffset = 0x100UL;
        private static readonly object sDriveAudioLock = new object();
        private static uint sDriveRadioBannerSequence;
        private static uint sDriveRideBannerSequence;
        private static DateTime sDriveAudioOptionsRead = DateTime.MinValue;
        private static float sDriveSoundEffectsGain = 1f;
        private static DateTime sLastDriveObjectDiagnostic = DateTime.MinValue;
        private static DateTime sLastDriveSlopeDiagnostic = DateTime.MinValue;
        private static bool sDriveSlopeVisualLoggedStart;
        private static readonly bool sDriveSlopeVisualTrial = ReadDriveSlopeVisualTrial();
        private static readonly List<EnvironmentObject> sDriveNearbyTreeGroups = new List<EnvironmentObject>();
        private static Vector3 sDriveTreeCacheCenter;
        private static DateTime sDriveTreeCacheTime = DateTime.MinValue;
        private static uint sDriveSequence;

        private static bool ReadDriveSlopeVisualTrial()
        {
            try
            {
                System.Text.StringBuilder value = new System.Text.StringBuilder(8);
                // Enabled in normal play; an explicit 0 remains a recovery switch.
                return GetEnvironmentVariableW("TS3_DRIVE_SLOPE_VISUAL", value, (uint)value.Capacity) != 1U ||
                    value.ToString() != "0";
            }
            catch { return true; }
        }

        private sealed class DrivePose
        {
            public float WheelAngle, EngineLoad;
            public ulong Source, CarSource;
            public uint Sequence, X;
            public bool Pending, Stopped, HasPosition;
            public Vehicle Car;
            public Vector3 Position, Forward, Velocity;
            public uint HornCounter, ImpactCounter;
            public float ImpactStrength;
            public uint RadioCode, PendingRadioCode;
            public ulong PendingRadioSource;
            public DateTime ReceivedAt;
        }

        private sealed class DriveParkedPose
        {
            public Vector3 Position, Forward;
            public ulong Source;
        }

        private sealed class RideRequest
        {
            public ulong Passenger, Driver, Source;
            public int Decision;
            public DateTime Created;
            public DateTime LastResponseAttempt;
        }

        private static unsafe uint ReadDriveKeys()
        { return sBufferPtr == null ? 0U : *(uint*)(sBufferPtr + 8376); }

        private static unsafe void SetDriveCameraKeys(bool active)
        {
            if (!active)
            {
                StopDriveGraphicFollow();
                sCameraTrackedCar = sSegmentViewCar = sPairedDriveCar = null;
                if (sBufferPtr != null) *(uint*)(sBufferPtr + 8384) = 0;
            }
            if (sBufferPtr != null) *(uint*)(sBufferPtr + 8380) = active ? 1U : 0U;
        }

        private static unsafe void SetDriveAudioState(ulong sim, bool active, Vehicle car, float speed, float throttle, uint horn,
            bool radio = false, uint impact = 0, float impactStrength = 0f, float slip = 0f)
        {
            if (sBufferPtr == null || sim <= PlayerNetworkBase || sim > PlayerNetworkBase + 2) return;
            DateTime audioNow = DateTime.UtcNow;
            if ((audioNow - sDriveAudioOptionsRead).TotalMilliseconds >= 250)
            {
                sDriveAudioOptionsRead = audioNow;
                uint level, muted;
                try
                {
                    float volume = DeviceConfig.GetOption("SoundFXLevel", out level) ? Math.Max(0f, Math.Min(1f, level / 255f)) : 1f;
                    sDriveSoundEffectsGain = DeviceConfig.GetOption("SoundFXMute", out muted) && muted != 0U ? 0f : volume;
                }
                catch (Exception error)
                {
                    Log("manual drive audio option failed " + error.GetType().Name + " " + error.Message);
                    sDriveSoundEffectsGain = 1f;
                }
            }
            float gain = 0f, pan = 0f;
            if (active && car != null && !car.HasBeenDestroyed)
            {
                Vector3 position = car.Position;
                Vector3 listener = CameraController.GetPosition(), target = CameraController.GetTarget();
                float dx = position.x - listener.x, dy = position.y - listener.y, dz = position.z - listener.z;
                float distance = (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
                gain = distance > 200f ? 0f : sDriveSoundEffectsGain /
                    (1f + Math.Max(0f, distance - 10f) * Math.Max(0f, distance - 10f) / 900f);
                float viewX = target.x - listener.x, viewZ = target.z - listener.z;
                float viewLength = (float)Math.Sqrt(viewX * viewX + viewZ * viewZ);
                float sourceLength = (float)Math.Sqrt(dx * dx + dz * dz);
                if (viewLength > 0.1f && sourceLength > 0.1f)
                {
                    pan = (viewZ * dx - viewX * dz) / (viewLength * sourceLength);
                    pan = Math.Max(-1f, Math.Min(1f, pan));
                }
            }
            lock (sDriveAudioLock)
            {
                byte* state = sBufferPtr + 8408 + (int)(sim - PlayerNetworkBase - 1) * 40;
                uint sequence = *(uint*)state;
                *(uint*)state = (sequence + 1U) | 1U;
                *(uint*)(state + 4) = active ? 1U : 0U;
                *(float*)(state + 8) = Math.Abs(speed);
                *(float*)(state + 12) = Math.Max(0f, Math.Min(1f, throttle));
                *(float*)(state + 16) = gain;
                *(uint*)(state + 20) = horn;
                *(float*)(state + 24) = pan;
                *(uint*)(state + 28) = (radio ? 1U : 0U) |
                    ((uint)(Math.Max(0f, Math.Min(1f, slip)) * 255f) << 8);
                *(uint*)(state + 32) = impact;
                *(float*)(state + 36) = Math.Max(0f, Math.Min(1f, impactStrength));
                *(uint*)state = (sequence + 2U) & ~1U;
                *(uint*)(sBufferPtr + 8404) = 1U;
                *(uint*)(sBufferPtr + 8400) = 0x31445541U;
            }
        }

        private static unsafe void SetDriveRadioBanner(string station)
        {
            if (sBufferPtr == null) return;
            lock (sDriveAudioLock)
            {
                byte* banner = sBufferPtr + 8600;
                *(uint*)(banner + 4) = ++sDriveRadioBannerSequence * 2U - 1U;
                int length = Math.Min(64, station == null ? 0 : station.Length);
                *(uint*)(banner + 8) = (uint)length;
                for (int i = 0; i < length; ++i)
                    banner[12 + i] = station[i] < 128 ? (byte)station[i] : (byte)'?';
                banner[12 + length] = 0;
                *(uint*)banner = 0x31444152U; // RAD1
                *(uint*)(banner + 4) = sDriveRadioBannerSequence * 2U;
            }
        }

        private static unsafe void SetDriveRideBanner(uint message, ulong player)
        {
            if (sBufferPtr == null) return;
            lock (sDriveAudioLock)
            {
                byte* banner = sBufferPtr + 8688;
                *(uint*)(banner + 4) = ++sDriveRideBannerSequence * 2U - 1U;
                *(uint*)(banner + 8) = message;
                *(ulong*)(banner + 12) = player;
                *(uint*)banner = 0x31444952U; // RID1
                *(uint*)(banner + 4) = sDriveRideBannerSequence * 2U;
            }
        }

        static partial void RunLocalRouteTrial(Sim sim);
        static partial void SetLocalTrialSpawn(ulong driver, ref Vector3 position, ref Vector3 forward);
        static partial void PlaceLocalCameraTrialCar(ulong driver, CarOwnable car);
        static partial void SetLocalTrialInput(ulong driver, ref uint keys);
        static partial void ResetLocalCameraModes(CarOwnable car);
        static partial void PresentLocalSeatCameraPose(CarOwnable car, ref bool presented);
        static partial void SetInitialTrialView(ref bool free);
        static partial void CycleLocalCameraMode(CarOwnable car, ref bool follow, ref bool handled);
        static partial void MaintainLocalCameraMode(CarOwnable car, ref bool handled);

        private static void PollManualDriveMenus()
        {
            if (!PlayerModeEnabled || MultiplayerSessionFailed) return;
            foreach (SimDescription description in sPlayerSims.Values)
            {
                Sim sim = description == null ? null : description.CreatedSim;
                if (sim == null || sim.HasBeenDestroyed) continue;
                Sim old;
                ulong id = NetworkSimId(description);
                if (sDriveMenus.TryGetValue(id, out old) && old == sim) continue;
                sim.AddInteraction(ManualDrive.Singleton);
                if (IsLocalPlayerSim(description)) sim.AddInteraction(ManualWalk.Singleton);
                sim.AddInteraction(RideAlong.Singleton);
#if NATIVE_BUY_TRIAL
                sim.AddInteraction(NativeBuyTrial.Singleton);
#if NATIVE_BUILD_TRACE
                sim.AddInteraction(NativeConstructionTrial.Singleton);
#endif
#endif
                sDriveMenus[id] = sim;
                RunLocalRouteTrial(sim);
            }
        }

        private static void InstallManualDriveCarMenu(ulong driver, CarOwnable car)
        {
            CarOwnable registered;
            if (car == null || car.HasBeenDestroyed ||
                !sDriveCars.TryGetValue(driver, out registered) || registered != car) return;
            // This changes only the menu definitions on our car instance. Existing
            // InteractionInstances in a Sim's queue retain their own definitions.
            car.RemoveAllInteractions();
            car.AddInteractionToFront(ManualDriveCar.Singleton);
            car.AddInteractionToFront(RideAlongCar.Singleton);
            int count = car.Interactions == null ? 0 : car.Interactions.Count;
            bool expected = count == 2 &&
                car.Interactions[0].InteractionDefinition == RideAlongCar.Singleton &&
                car.Interactions[1].InteractionDefinition == ManualDriveCar.Singleton;
            Log("manual drive car menu id=" + car.ObjectId + " driver=" + driver +
                " definitions=" + count + " onlyMod=" + expected +
                " occupied=" + DriveCarHasOccupant(car));
        }

        private static string[] CarRadioStations()
        {
            try
            {
                string[] stations = StereoStationData.GetStationListWithoutCustom();
                if (stations == null || stations.Length == 0)
                {
                    StereoStationData.CreateStereoStationsDataStructure();
                    stations = StereoStationData.GetStationListWithoutCustom();
                }
                List<string> playable = new List<string>();
                if (stations != null)
                    foreach (string station in stations)
                    {
                        StereoStationData data = StereoStationData.GetStationDataFromStationName(station);
                        if (data != null && !String.IsNullOrEmpty(data.PlaylistName)) playable.Add(station);
                    }
                return playable.ToArray();
            }
            catch (Exception error)
            {
                Log("manual drive radio stations failed " + error.GetType().Name + " " + error.Message);
                return new string[0];
            }
        }

        private static uint DriveStationCode(string station)
        {
            if (String.IsNullOrEmpty(station)) return 0;
            uint hash = 2166136261U;
            foreach (char ch in station) { hash ^= ch; hash = unchecked(hash * 16777619U); }
            return hash == 0 ? 1U : hash;
        }

        private static void ShowCarRadioBanner(string station)
        {
            if (String.IsNullOrEmpty(station)) return;
            string label = Localization.LocalizeString(station, new object[0]);
            if (!String.IsNullOrEmpty(label) && label != station) SetDriveRadioBanner(label.ToUpperInvariant());
        }

        private static ObjectSound StartCarRadioByCode(Vehicle car, uint code, string[] stations)
        {
            if (code == 0 || stations == null) return null;
            foreach (string station in stations)
                if (DriveStationCode(station) == code) return StartCarRadio(car, station);
            Log("manual drive radio station unavailable code=" + code);
            return null;
        }

        private static ObjectSound StartCarRadio(Vehicle car, string station)
        {
            try
            {
                StereoStationData data = StereoStationData.GetStationDataFromStationName(station);
                if (data == null || String.IsNullOrEmpty(data.PlaylistName)) return null;
                ObjectSound sound = new ObjectSound(car.ObjectId, data.PlaylistName);
                if (!sound.StartLoop()) { sound.Dispose(); Log("manual drive radio start rejected station=" + station); return null; }
                sound.SetGain(0.72f);
                Log("manual drive radio playing station=" + station + " playlist=" + data.PlaylistName);
                return sound;
            }
            catch (Exception error)
            {
                Log("manual drive radio failed station=" + station + " " + error.GetType().Name + " " + error.Message);
                return null;
            }
        }

        private static void UpdateCarRadioGain(ObjectSound radio, Vehicle car, ulong sim, ulong source, bool owner,
            ref DateTime lastUpdate, ref bool gainKnown, ref bool wasAudible)
        {
            if (radio == null || car == null || car.HasBeenDestroyed) return;
            DateTime now = DateTime.UtcNow;
            if (gainKnown && (now - lastUpdate).TotalMilliseconds < 250) return;
            lastUpdate = now;
            Vector3 listener = CameraController.GetPosition(), position = car.Position;
            float dx = listener.x - position.x, dy = listener.y - position.y, dz = listener.z - position.z;
            float distance = (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
            float t = Math.Max(0f, Math.Min(1f, (distance - 22f) / 68f));
            float gain = 0.72f * (1f - t * t * (3f - 2f * t));
            uint muted, level;
            try
            {
                if ((DeviceConfig.GetOption("MusicMute", out muted) && muted != 0U) ||
                    (DeviceConfig.GetOption("MusicLevel", out level) && level == 0U)) gain = 0f;
            }
            catch (Exception error)
            {
                if (!gainKnown) Log("manual drive radio options unavailable " + error.GetType().Name);
            }
            try { radio.SetGain(gain); }
            catch (Exception error)
            {
                if (!gainKnown) Log("manual drive radio gain failed " + error.GetType().Name);
                gainKnown = true;
                return;
            }
            bool audible = gain > 0.025f;
            if (!gainKnown || audible != wasAudible)
                Log("manual drive radio listener owner=" + owner + " sim=" + sim + " source=" + source +
                    " car=" + car.ObjectId + " listener=" + listener + " carPosition=" + position +
                    " distance=" + distance + " gain=" + gain + " gainAudible=" + audible);
            gainKnown = true;
            wasAudible = audible;
        }

        private static void PositionDriveCamera(Vector3 p, Vector3 f)
        {
            float length = (float)Math.Sqrt(f.x * f.x + f.z * f.z);
            if (length < 0.001f || !DriveWorldPointValid(p)) return;
            f.x /= length;
            f.z /= length;
            CameraController.SetPositionAndTarget(
                new Vector3(p.x - f.x * 16f, p.y + 13f, p.z - f.z * 16f),
                new Vector3(p.x + f.x * 3f, p.y + 0.8f, p.z + f.z * 3f));
        }

        private static void FrameDriveSegment(CarOwnable car)
        {
            Vector3 p = car.DisplayPosition, f = car.ForwardVector;
            if (!DriveWorldPointValid(p)) return;
            sSegmentViewCenter = p;
            CameraController.SetPositionAndTarget(
                new Vector3(p.x - f.x * 19f, p.y + 17f, p.z - f.z * 19f),
                new Vector3(p.x + f.x * 5f, p.y + 0.8f, p.z + f.z * 5f));
        }

        private static void StartPlayerDriveView(CarOwnable car, bool passenger, ref bool follow)
        {
            ResetLocalCameraModes(car);
            sViewerIsPassenger = passenger;
            sDriveViewEntry++;
            bool trialFree = false;
            SetInitialTrialView(ref trialFree);
            SetPlayerDriveView(car, trialFree ? DriveView.Free : DriveView.Following, true, ref follow);
        }

        private static unsafe void SetPlayerDriveView(CarOwnable car, DriveView mode, bool entering, ref bool follow)
        {
            sSegmentViewCar = null;
            follow = mode == DriveView.Following;
            SetDriveCameraMode(car, follow, follow || (entering && mode == DriveView.Free));
            if (follow)
            {
                sGraphicFollowCar = car;
                sNextGraphicFollowRequest = DateTime.MinValue;
                PublishDriveGraphicFollow(car);
            }
            if (mode == DriveView.Segments)
            {
                FrameDriveSegment(car);
                sSegmentViewCar = car;
            }
            sDriveView = mode;
            if (sBufferPtr != null)
                *(uint*)(sBufferPtr + 8384) = (sDriveViewEntry << 8) |
                    (sViewerIsPassenger ? 0x10U : 0U) | (uint)mode;
            Log("manual drive player camera=" + mode + " passenger=" + sViewerIsPassenger);
        }

        private static void ApplyDriveVisualPose(CarOwnable car, Vector3 current, Vector3 target,
            Vector3 targetForward, float blend, float epsilonSquared, float pitch, float roll = 0f)
        {
            if (!sDriveSlopeVisualLoggedStart)
            {
                sDriveSlopeVisualLoggedStart = true;
                Log("manual drive slope visual trial enabled=" + sDriveSlopeVisualTrial +
                    " car=" + car.ObjectId + " initialPosition=" + car.Position +
                    " initialMatrix=" + Objects.GetTransform(car.ObjectId));
            }
            float dx = target.x - current.x, dz = target.z - current.z;
            bool moved = dx * dx + dz * dz > epsilonSquared;
            Vector3 position = car.Position;
            if (moved)
            {
                float x = current.x + dx * blend, z = current.z + dz * blend;
                position = new Vector3(x, World.GetTerrainHeight(x, z), z);
            }
            Vector3 forward = car.ForwardVector;
            float forwardLength = (float)Math.Sqrt(forward.x * forward.x + forward.z * forward.z);
            Vector3 heading = forwardLength > 0.001f ?
                new Vector3(forward.x / forwardLength, 0f, forward.z / forwardLength) :
                new Vector3(targetForward.x, 0f, targetForward.z);
            float fx = targetForward.x - heading.x, fz = targetForward.z - heading.z;
            bool turned = fx * fx + fz * fz > epsilonSquared;
            if (turned)
            {
                // The nose follows the steering heading even when the velocity points backwards.
                double yaw = Math.Atan2(heading.x, heading.z);
                double delta = Math.Atan2(targetForward.x * heading.z - targetForward.z * heading.x,
                    targetForward.x * heading.x + targetForward.z * heading.z);
                double result = yaw + delta * blend;
                heading = new Vector3((float)Math.Sin(result), 0f, (float)Math.Cos(result));
            }
            if (sDriveSlopeVisualTrial)
            {
                try
                {
                    float length = (float)Math.Sqrt(heading.x * heading.x + heading.z * heading.z);
                    if (length > 0.5f)
                    {
                        float hx = heading.x / length, hz = heading.z / length;
                        float sideX = hz * 0.8f, sideZ = -hx * 0.8f;
                        float frontX = hx * 1.45f, frontZ = hz * 1.45f;
                        Matrix44 original = Objects.GetTransform(car.ObjectId), basis, sloped;
                        if (!moved && !turned && pitch == 0f && roll == 0f &&
                            Math.Abs(original.at.y) + Math.Abs(original.right.y) < 0.0005f) return;
                        if (!sDriveSlopeBasis.TryGetValue(car.ObjectId, out basis))
                        {
                            basis = original;
                            sDriveSlopeBasis[car.ObjectId] = basis;
                        }
                        float forwardGrade, sideGrade, noseAlignment;
                        if (DriveSlopeVisual.TryBuild(basis, position, heading,
                            World.GetTerrainHeight(position.x + frontX + sideX, position.z + frontZ + sideZ),
                            World.GetTerrainHeight(position.x + frontX - sideX, position.z + frontZ - sideZ),
                            World.GetTerrainHeight(position.x - frontX + sideX, position.z - frontZ + sideZ),
                            World.GetTerrainHeight(position.x - frontX - sideX, position.z - frontZ - sideZ),
                            out sloped, out forwardGrade, out sideGrade, out noseAlignment, pitch, roll))
                        {
                            if (!moved && !turned && Math.Abs(sloped.at.y - original.at.y) +
                                Math.Abs(sloped.right.y - original.right.y) < 0.0005f) return;
                            Lot previousLot = moved ? LotManager.GetLotAtPoint(current) : null;
                            Lot nextLot = moved ? LotManager.GetLotAtPoint(position) : null;
                            ulong previousLotId = previousLot == null ? 0UL : previousLot.LotId;
                            ulong nextLotId = nextLot == null ? 0UL : nextLot.LotId;
                            // The matrix setter preserves the slope pose but skips the native lot lookup.
                            Objects.SetTransform(car.ObjectId, sloped);
                            if (previousLotId != nextLotId)
                            {
                                ulong nativeBefore = Objects.GetLotId(car.ObjectId);
                                car.SetPosition(position);
                                Log("manual drive lot transition car=" + car.ObjectId +
                                    " spatial=" + previousLotId + "->" + nextLotId +
                                    " native=" + nativeBefore + "->" + Objects.GetLotId(car.ObjectId) +
                                    " manager=" + World.GetManagerIdForObject(car.ObjectId) +
                                    " driverLot=" + (car.Driver == null ? 0UL : Objects.GetLotId(car.Driver.ObjectId)) +
                                    " position=" + position);
                            }
                            if ((DateTime.UtcNow - sLastDriveSlopeDiagnostic).TotalSeconds >= 3)
                            {
                                sLastDriveSlopeDiagnostic = DateTime.UtcNow;
                                Matrix44 applied = Objects.GetTransform(car.ObjectId);
                                float appliedAtLength = (float)Math.Sqrt(applied.at.x * applied.at.x +
                                    applied.at.z * applied.at.z);
                                float appliedNoseDot = appliedAtLength > 0.001f ?
                                    (applied.at.x * heading.x + applied.at.z * heading.z) / appliedAtLength : 0f;
                                Log("manual drive slope visual car=" + car.ObjectId + " forwardGrade=" + forwardGrade +
                                    " sideGrade=" + sideGrade + " noseDot=" + noseAlignment +
                                    " appliedNoseDot=" + appliedNoseDot +
                                    " heading=" + heading + " position=" + position +
                                    " originalRight=" + original.right + " originalUp=" + original.up +
                                    " originalAt=" + original.at + " originalPos=" + original.pos +
                                    " basisRight=" + basis.right + " basisUp=" + basis.up +
                                    " basisAt=" + basis.at +
                                    " resultRight=" + sloped.right + " resultUp=" + sloped.up +
                                    " resultAt=" + sloped.at + " resultPos=" + sloped.pos +
                                    " appliedRight=" + applied.right + " appliedUp=" + applied.up +
                                    " appliedAt=" + applied.at + " appliedPos=" + applied.pos);
                            }
                            return;
                        }
                        if ((Math.Abs(forwardGrade) >= 0.008f || Math.Abs(sideGrade) >= 0.008f) &&
                            (DateTime.UtcNow - sLastDriveSlopeDiagnostic).TotalSeconds >= 3)
                        {
                            sLastDriveSlopeDiagnostic = DateTime.UtcNow;
                            string reason = Math.Abs(forwardGrade) > 0.55f || Math.Abs(sideGrade) > 0.42f ?
                                "unsafe-grade" : "matrix-or-axis";
                            Log("manual drive slope visual rejected car=" + car.ObjectId + " reason=" + reason +
                                " forwardGrade=" + forwardGrade + " sideGrade=" + sideGrade +
                                " heading=" + heading + " position=" + position +
                                " right=" + original.right + " up=" + original.up +
                                " at=" + original.at + " pos=" + original.pos);
                        }
                    }
                }
                catch (Exception error)
                {
                    if ((DateTime.UtcNow - sLastDriveSlopeDiagnostic).TotalSeconds >= 3)
                    {
                        sLastDriveSlopeDiagnostic = DateTime.UtcNow;
                        Log("manual drive slope visual fallback " + error.GetType().Name + " " + error.Message);
                    }
                }
            }
            if (moved) car.SetPosition(position);
            if (turned || (sDriveSlopeVisualTrial && DriveSlopeVisual.NeedsFlatReset(Objects.GetTransform(car.ObjectId))))
                car.SetForward(heading);
        }

        private static ulong DriveCameraFollowId()
        {
            try { return CameraController.GetObjectFollowId(); }
            catch { return 0UL; }
        }

        private static void SetDriveCameraMode(CarOwnable car, bool follow, bool frameCar)
        {
            StopDriveGraphicFollow();
            sCameraTrackedCar = sPairedDriveCar = null;
            CameraController.DisableObjectFollow();
            CameraController.Unlock();
            if (frameCar) PositionDriveCamera(car.Position, car.ForwardVector);
            if (follow)
            {
                Vector3 forward = car.ForwardVector;
                Vector3 origin = car.Position, anchor = car.GetPositionOfSlot(Slot.ContainmentSlot_0);
                sDriveCameraUseSeatSlot = DriveWorldPointValid(anchor) && (anchor - origin).Length() < 4f;
                sDriveCameraSample = sDriveCameraUseSeatSlot ? anchor : car.DisplayPosition;
                sDriveCameraEyeOffset = origin - sDriveCameraSample +
                    new Vector3(-forward.x * 16f, 13f, -forward.z * 16f);
                sDriveCameraAimOffset = origin - sDriveCameraSample +
                    new Vector3(forward.x * 3f, 0.8f, forward.z * 3f);
                sDriveCameraUiSamples = 0;
                sCameraTrackedCar = car;
            }
            Log("manual drive camera mode=" + (follow ? "scene-tick" : "free") +
                " followId=" + DriveCameraFollowId() + " car=" + car.ObjectId);
        }

        private static void PairDriveCameraWithCar(CarOwnable car)
        {
            Vector3 correction = sDriveCameraSample - car.Position;
            sDriveCameraEyeOffset += correction;
            sDriveCameraAimOffset += correction;
            lock (sDriveSceneLock)
            {
                sDriveSceneHasTarget = false;
                sDriveSceneTick = DateTime.UtcNow;
                sPairedDriveCar = car;
            }
        }

        // Only the local driving or riding interaction writes this request.
        // The renderer uses horizontal vehicle heading and world vertical.
        private static unsafe void PublishDriveGraphicFollow(CarOwnable car)
        {
            if (sBufferPtr == null) return;
            DriveGraphicRequest* request = (DriveGraphicRequest*)(sBufferPtr + 8800);
            uint end = unchecked(sGraphicFollowSequence += 2U);
            request->Sequence = end - 1U;
            ulong id = car == null ? 0UL : car.ObjectId.Value;
            request->GuidLow = (uint)id;
            request->GuidHigh = (uint)(id >> 32);
            request->Mode = car == null ? 0U : 2U;
            request->EyeX = 0f; request->EyeY = 13f; request->EyeZ = -16f;
            request->AimX = 0f; request->AimY = 0.8f; request->AimZ = 3f;
            request->Magic = 0x31584647U;
            request->Sequence = end;
        }

        private static void StopDriveGraphicFollow()
        {
            if (sGraphicFollowCar == null) return;
            sGraphicFollowCar = null;
            PublishDriveGraphicFollow(null);
        }

        private static bool QueueDriveScenePose(CarOwnable car, Vector3 target, Vector3 forward, float pitch, float roll = 0f)
        {
            if (car != sPairedDriveCar || car != sCameraTrackedCar) return false;
            lock (sDriveSceneLock)
            {
                // The simulator resumes writing when a modal window suspends scene updates.
                sDriveSceneHasTarget = (DateTime.UtcNow - sDriveSceneTick).TotalMilliseconds < 250;
                sDriveSceneTarget = target;
                sDriveSceneForward = forward;
                sDriveScenePitch = pitch;
                sDriveSceneRoll = roll;
                return sDriveSceneHasTarget;
            }
        }

        private static void PresentPairedDriveCamera(CarOwnable car)
        {
            Vector3 target, forward;
            DateTime now = DateTime.UtcNow;
            float seconds, pitch, roll;
            lock (sDriveSceneLock)
            {
                seconds = (float)(now - sDriveSceneTick).TotalSeconds;
                sDriveSceneTick = now;
                if (!sDriveSceneHasTarget || seconds <= 0f) return;
                target = sDriveSceneTarget;
                forward = sDriveSceneForward;
                pitch = sDriveScenePitch;
                roll = sDriveSceneRoll;
            }
            float blend = 1f - (float)Math.Exp(-12f * Math.Min(seconds, 0.25f));
            ApplyDriveVisualPose(car, car.Position, target, forward, blend, 0.000001f, pitch, roll);
            PositionDriveCamera(car.Position, car.ForwardVector);
            sDriveCameraUiSamples++;
        }

        private static void PresentDriveCamera()
        {
            CarOwnable car = sCameraTrackedCar;
            if (car == null) return;
            try
            {
                // Sample a seat attached to the rendered vehicle when the live scene updates.
                // This callback writes only to the camera; the simulator owns car movement.
                if (car.HasBeenDestroyed) { sCameraTrackedCar = null; return; }
                bool seatPresented = false;
                PresentLocalSeatCameraPose(car, ref seatPresented);
                if (seatPresented) return;
                if (car == sPairedDriveCar) { PresentPairedDriveCamera(car); return; }
                if (car == sGraphicFollowCar)
                {
                    PositionDriveCamera(car.Position, car.ForwardVector);
                    sDriveCameraUiSamples++;
                    return;
                }
                Vector3 sample = sDriveCameraUseSeatSlot ?
                    car.GetPositionOfSlot(Slot.ContainmentSlot_0) : car.DisplayPosition;
                if (!DriveWorldPointValid(sample)) return;
                sDriveCameraUiSamples++;
                if ((sample - sDriveCameraSample).Length() < 0.0001f) return;
                sDriveCameraSample = sample;
                CameraController.SetPositionAndTarget(sample + sDriveCameraEyeOffset, sample + sDriveCameraAimOffset);
            }
            catch (Exception error)
            {
                sCameraTrackedCar = null;
                Log("manual drive world camera update failed " + error.GetType().Name);
            }
        }

        private static void HandleDriveCameraKey(CarOwnable car, uint keys, ref bool pressed, ref bool follow)
        {
            bool down = (keys & 1024U) != 0;
            if (down && !pressed)
            {
                try
                {
                    bool handled = false;
                    CycleLocalCameraMode(car, ref follow, ref handled);
                    if (!handled)
                    {
                        DriveView next = sDriveView == DriveView.Segments ? DriveView.Free :
                            sDriveView == DriveView.Free ? DriveView.Following : DriveView.Segments;
                        SetPlayerDriveView(car, next, false, ref follow);
                    }
                }
                catch (Exception error) { Log("manual drive camera toggle failed " + error.GetType().Name); }
            }
            pressed = down;
        }

        private static void MaintainDriveCameraMode(CarOwnable car, bool follow, DateTime now, ref DateTime lastCheck,
            ref int repairs, ref int errors, ref ulong lastUnexpected)
        {
            if (car == null || car.HasBeenDestroyed) return;
            if (car == sGraphicFollowCar && now >= sNextGraphicFollowRequest)
            {
                sNextGraphicFollowRequest = now.AddMilliseconds(100);
                PublishDriveGraphicFollow(car);
            }
            bool trialHandled = false;
            MaintainLocalCameraMode(car, ref trialHandled);
            if (trialHandled) return;
            if (sSegmentViewCar == car && (car.DisplayPosition - sSegmentViewCenter).Length() >= 12f)
                FrameDriveSegment(car);
            if ((now - lastCheck).TotalMilliseconds < 300) return;
            lastCheck = now;
            try
            {
                ulong actual = CameraController.GetObjectFollowId();
                if (actual == 0) return;
                lastUnexpected = actual;
                CameraController.DisableObjectFollow();
                if (sSegmentViewCar == car) FrameDriveSegment(car);
                else if (follow) PositionDriveCamera(car.Position, car.ForwardVector);
                repairs++;
            }
            catch { errors++; }
        }

        private sealed class DriveScreenDiagnostic
        {
            public DateTime LastSample = DateTime.MinValue;
            public Vector2 LastCarScreen, LastCarWorld, LastSimCar;
            public Vector2 LastCarScreenDelta, LastCarWorldDelta, LastSimCarDelta;
            public Vector3 LastCameraPositionOffset, LastCameraTargetOffset;
            public bool HasSample;
            public bool HasCameraSample;
            public int Samples, Hidden, CarScreenReversals, CarWorldReversals, SimCarReversals;
            public int CameraSamples, CameraErrors;
            public float MaxCarScreenDelta, MaxCarWorldDelta, MaxSimCarDelta;
            public float MaxCameraPositionOffsetStep, MaxCameraTargetOffsetStep;
            public Vector3 LastCarDisplayGap, LastRiderDisplayGap;
            public float MaxCarDisplayGap, MaxRiderDisplayGap, MaxCarDisplayGapStep, MaxRiderDisplayGapStep;
            public int DisplaySamples, DisplayErrors, DetachedSamples;
            public bool HasDisplaySample;

            private void SampleDisplay(CarOwnable car, Sim rider)
            {
                try
                {
                    Vector3 carLogic = car.Position, carDisplay = car.DisplayPosition;
                    Vector3 riderLogic = rider.Position, riderDisplay = rider.DisplayPosition;
                    if (!DriveWorldPointValid(carLogic) || !DriveWorldPointValid(carDisplay) ||
                        !DriveWorldPointValid(riderLogic) || !DriveWorldPointValid(riderDisplay))
                    { DisplayErrors++; HasDisplaySample = false; return; }
                    Vector3 carGap = carDisplay - carLogic, riderGap = riderDisplay - riderLogic;
                    MaxCarDisplayGap = Math.Max(MaxCarDisplayGap, carGap.Length());
                    MaxRiderDisplayGap = Math.Max(MaxRiderDisplayGap, riderGap.Length());
                    if (HasDisplaySample)
                    {
                        MaxCarDisplayGapStep = Math.Max(MaxCarDisplayGapStep, (carGap - LastCarDisplayGap).Length());
                        MaxRiderDisplayGapStep = Math.Max(MaxRiderDisplayGapStep, (riderGap - LastRiderDisplayGap).Length());
                    }
                    if (!DriveSimInCar(rider, car) || rider.RoutingComponent == null ||
                        rider.RoutingComponent.RoutingParent != car) DetachedSamples++;
                    LastCarDisplayGap = carGap;
                    LastRiderDisplayGap = riderGap;
                    HasDisplaySample = true;
                    DisplaySamples++;
                }
                catch { DisplayErrors++; HasDisplaySample = false; }
            }

            public void Sample(CarOwnable car, Sim rider, DateTime now, bool inspectCamera)
            {
                if ((now - LastSample).TotalMilliseconds < 30) return;
                LastSample = now;
                SampleDisplay(car, rider);
                Vector2 carScreen, worldScreen, simScreen;
                try
                {
                    if (!World.GetObjectScreenSpacePos(car.ObjectId, Vector3.Empty, out carScreen) ||
                        !World.GetScreenSpacePos(car.Position, out worldScreen) ||
                        !World.GetObjectScreenSpacePos(rider.ObjectId, Vector3.Empty, out simScreen))
                    { Hidden++; HasSample = false; return; }
                }
                catch
                { Hidden++; HasSample = false; return; }
                if (Math.Abs(carScreen.x) > 8192f || Math.Abs(carScreen.y) > 8192f ||
                    Math.Abs(worldScreen.x) > 8192f || Math.Abs(worldScreen.y) > 8192f ||
                    Math.Abs(simScreen.x) > 8192f || Math.Abs(simScreen.y) > 8192f ||
                    float.IsNaN(carScreen.x) || float.IsNaN(carScreen.y) ||
                    float.IsNaN(worldScreen.x) || float.IsNaN(worldScreen.y) ||
                    float.IsNaN(simScreen.x) || float.IsNaN(simScreen.y))
                { Hidden++; HasSample = false; return; }
                Vector2 carWorld = new Vector2(carScreen.x - worldScreen.x, carScreen.y - worldScreen.y);
                Vector2 simCar = new Vector2(simScreen.x - carScreen.x, simScreen.y - carScreen.y);
                if (HasSample)
                {
                    Vector2 carScreenDelta = new Vector2(carScreen.x - LastCarScreen.x, carScreen.y - LastCarScreen.y);
                    Vector2 carWorldDelta = new Vector2(carWorld.x - LastCarWorld.x, carWorld.y - LastCarWorld.y);
                    Vector2 simCarDelta = new Vector2(simCar.x - LastSimCar.x, simCar.y - LastSimCar.y);
                    float screenMagnitude = (float)Math.Sqrt(carScreenDelta.x * carScreenDelta.x + carScreenDelta.y * carScreenDelta.y);
                    float carMagnitude = (float)Math.Sqrt(carWorldDelta.x * carWorldDelta.x + carWorldDelta.y * carWorldDelta.y);
                    float simMagnitude = (float)Math.Sqrt(simCarDelta.x * simCarDelta.x + simCarDelta.y * simCarDelta.y);
                    MaxCarScreenDelta = Math.Max(MaxCarScreenDelta, screenMagnitude);
                    MaxCarWorldDelta = Math.Max(MaxCarWorldDelta, carMagnitude);
                    MaxSimCarDelta = Math.Max(MaxSimCarDelta, simMagnitude);
                    if (screenMagnitude > 2f && carScreenDelta.x * LastCarScreenDelta.x + carScreenDelta.y * LastCarScreenDelta.y < -4f)
                        CarScreenReversals++;
                    if (carMagnitude > 2f && carWorldDelta.x * LastCarWorldDelta.x + carWorldDelta.y * LastCarWorldDelta.y < -4f)
                        CarWorldReversals++;
                    if (simMagnitude > 2f && simCarDelta.x * LastSimCarDelta.x + simCarDelta.y * LastSimCarDelta.y < -4f)
                        SimCarReversals++;
                    LastCarScreenDelta = carScreenDelta;
                    LastCarWorldDelta = carWorldDelta;
                    LastSimCarDelta = simCarDelta;
                }
                LastCarScreen = carScreen;
                LastCarWorld = carWorld;
                LastSimCar = simCar;
                HasSample = true;
                Samples++;
                if (inspectCamera) try
                {
                    Vector3 carPosition = car.Position;
                    Vector3 cameraPosition = CameraController.GetPosition(), cameraTarget = CameraController.GetTarget();
                    Vector3 positionOffset = new Vector3(cameraPosition.x - carPosition.x,
                        cameraPosition.y - carPosition.y, cameraPosition.z - carPosition.z);
                    Vector3 targetOffset = new Vector3(cameraTarget.x - carPosition.x,
                        cameraTarget.y - carPosition.y, cameraTarget.z - carPosition.z);
                    if (HasCameraSample)
                    {
                        float px = positionOffset.x - LastCameraPositionOffset.x,
                            py = positionOffset.y - LastCameraPositionOffset.y,
                            pz = positionOffset.z - LastCameraPositionOffset.z;
                        float tx = targetOffset.x - LastCameraTargetOffset.x,
                            ty = targetOffset.y - LastCameraTargetOffset.y,
                            tz = targetOffset.z - LastCameraTargetOffset.z;
                        MaxCameraPositionOffsetStep = Math.Max(MaxCameraPositionOffsetStep,
                            (float)Math.Sqrt(px * px + py * py + pz * pz));
                        MaxCameraTargetOffsetStep = Math.Max(MaxCameraTargetOffsetStep,
                            (float)Math.Sqrt(tx * tx + ty * ty + tz * tz));
                    }
                    LastCameraPositionOffset = positionOffset;
                    LastCameraTargetOffset = targetOffset;
                    HasCameraSample = true;
                    CameraSamples++;
                }
                catch { CameraErrors++; HasCameraSample = false; }
            }

            public string Summary()
            {
                string result = " screenSamples=" + Samples + " hidden=" + Hidden +
                    " carScreenMaxPx=" + MaxCarScreenDelta + " carScreenReversals=" + CarScreenReversals +
                    " carWorldMaxPx=" + MaxCarWorldDelta + " carWorldReversals=" + CarWorldReversals +
                    " simCarMaxPx=" + MaxSimCarDelta + " simCarReversals=" + SimCarReversals +
                    " displaySamples=" + DisplaySamples + " displayErrors=" + DisplayErrors +
                    " detachedSamples=" + DetachedSamples + " carDisplayGap=" + MaxCarDisplayGap +
                    " carDisplayGapStep=" + MaxCarDisplayGapStep + " riderDisplayGap=" + MaxRiderDisplayGap +
                    " riderDisplayGapStep=" + MaxRiderDisplayGapStep +
                    " cameraSamples=" + CameraSamples + " cameraErrors=" + CameraErrors +
                    " cameraPositionOffsetMax=" + MaxCameraPositionOffsetStep +
                    " cameraTargetOffsetMax=" + MaxCameraTargetOffsetStep;
                Samples = Hidden = CarScreenReversals = CarWorldReversals = SimCarReversals = 0;
                CameraSamples = CameraErrors = 0;
                DisplaySamples = DisplayErrors = DetachedSamples = 0;
                MaxCarDisplayGap = MaxRiderDisplayGap = MaxCarDisplayGapStep = MaxRiderDisplayGapStep = 0f;
                MaxCarScreenDelta = MaxCarWorldDelta = MaxSimCarDelta = 0f;
                MaxCameraPositionOffsetStep = MaxCameraTargetOffsetStep = 0f;
                HasSample = HasCameraSample = false;
                LastCarScreenDelta = LastCarWorldDelta = LastSimCarDelta = new Vector2(0f, 0f);
                return result;
            }
        }

        private static ResourceKey DriveWheelClip(int direction, int steer)
        {
            if (steer == 0) return direction > 0 ? DriveWheelForwardClip :
                direction < 0 ? DriveWheelReverseClip : DriveWheelStopClip;
            string name = "o_codexdrivewheel_" +
                (direction > 0 ? "forward" : direction < 0 ? "reverse" : "stop") + "_" + steer;
            ulong hash = 14695981039346656037UL;
            foreach (char letter in name) unchecked { hash = (hash * 1099511628211UL) ^ letter; }
            return new ResourceKey(hash & 0x7FFFFFFFFFFFFFFFUL, 0x6B20C4F3U, 0U);
        }

        private static void SetDriveWheelRotation(Vehicle car, float speed, float wheelAngle = 0f)
        {
            if (car == null || car.HasBeenDestroyed) return;
            ulong id = car.ObjectId.Value;
            DriveWheelPlayback playback;
            if (!sDriveWheelPlayback.TryGetValue(id, out playback))
            {
                playback = new DriveWheelPlayback();
                sDriveWheelPlayback.Add(id, playback);
            }
            int direction = speed > 0.35f ? 1 : speed < -0.35f ? -1 : 0;
            int steer = Math.Max(-2, Math.Min(2, (int)Math.Round(wheelAngle / 0.14f)));
            if (direction == 0)
            {
                if (playback.Direction != 0 || playback.Steer != steer)
                {
                    Animation.PlayAnimation(car.ObjectId, DriveWheelTrack, DriveWheelClip(0, steer), 1f);
                    playback.Direction = 0;
                    playback.Steer = steer;
                    playback.Rate = 0f;
                    playback.NextLoop = DateTime.MinValue;
                    Log("manual drive wheel clip stopped car=" + car.ObjectId);
                }
                return;
            }
            // One revolution lasts 16 frames at 30 FPS. The clips rotate about
            // the local axle; all four wheel joints return to their start pose.
            float rate = Math.Max(0.2f, Math.Min(3.4f, Math.Abs(speed) * 0.22f));
            DateTime now = DateTime.UtcNow;
            bool changed = playback.Direction != direction || playback.Steer != steer;
            bool speedChanged = playback.Rate > 0f &&
                (rate > playback.Rate * 1.35f || rate < playback.Rate * 0.74f);
            if (!changed && !speedChanged && now < playback.NextLoop) return;
            ResourceKey clip = DriveWheelClip(direction, steer);
            Animation.PlayAnimation(car.ObjectId, DriveWheelTrack, clip, rate);
            playback.Direction = direction;
            playback.Steer = steer;
            playback.Rate = rate;
            playback.NextLoop = now.AddSeconds((16f / 30f) / rate);
            if (changed) Log("manual drive wheel clip started car=" + car.ObjectId +
                " direction=" + direction + " rate=" + rate);
        }

        private static void StopManualDriving()
        {
            sCameraTrackedCar = null;
            sDriveWheelPlayback.Clear();
            sDriveMenus.Clear();
            sLiveBuyObjects.Clear();
            sLiveBuyObjectIds.Clear();
            sLiveBuyLabels.Clear();
            sDrivePoses.Clear();
            foreach (CarOwnable parked in sParkedCars.Values)
                if (parked != null && !parked.HasBeenDestroyed) parked.Destroy();
            sParkedCars.Clear();
            sDriveParkedPoses.Clear();
            sDriveCars.Clear();
            sRideRequests.Clear();
            sDriveContactVelocity.Clear();
            sDriveExits.Clear();
            sLastDriveObjectDiagnostic = DateTime.MinValue;
            sDriveNearbyTreeGroups.Clear();
            sDriveTreeCacheTime = DateTime.MinValue;
            sDriveSequence = 0;
        }

        private static bool DriveWaterAt(float x, float z)
        {
            TerrainType type = World.GetTerrainType(new Vector3(x, World.GetTerrainHeight(x, z), z));
            return type == TerrainType.WorldSea || type == TerrainType.WorldPond ||
                type == TerrainType.LotPool || type == TerrainType.LotPond;
        }

        private static string DriveWaterDiagnostic(Vector3 center, Vector3 forward)
        {
            float sideX = forward.z * 0.85f, sideZ = -forward.x * 0.85f;
            return "center=" + World.GetTerrainType(center) +
                " frontRight=" + World.GetTerrainType(new Vector3(center.x + forward.x * 1.5f + sideX, center.y,
                    center.z + forward.z * 1.5f + sideZ)) +
                " frontLeft=" + World.GetTerrainType(new Vector3(center.x + forward.x * 1.5f - sideX, center.y,
                    center.z + forward.z * 1.5f - sideZ)) +
                " rearRight=" + World.GetTerrainType(new Vector3(center.x - forward.x * 1.5f + sideX, center.y,
                    center.z - forward.z * 1.5f + sideZ)) +
                " rearLeft=" + World.GetTerrainType(new Vector3(center.x - forward.x * 1.5f - sideX, center.y,
                    center.z - forward.z * 1.5f - sideZ));
        }

        private static string DrivePlacementDiagnostic(Vehicle car, TestObjectPlacementBooleans options,
            ObjectGuid[] ignored, Vector3 position, Vector3 forward)
        {
            uint count = 0U;
            ObjectPlacementError[] errors = new ObjectPlacementError[8];
            try
            {
                bool valid = World.TestObjectPlacement(car.ObjectId, options, ignored, position,
                    Quaternion.MakeFromForwardVector(forward), (uint)errors.Length, ref count, ref errors);
                string detail = "recheck=" + valid + " errors=" + count;
                if (errors != null)
                    for (int i = 0; i < errors.Length && i < count && i < 8; ++i)
                        detail += " [type=0x" + errors[i].mType.ToString("X") +
                            " data=0x" + errors[i].mData.ToString("X") + "]";
                return detail;
            }
            catch (Exception error)
            { return "error-query-failed=" + error.GetType().Name + ":" + error.Message; }
        }

        private static bool DriveBlockedByWater(Vector3 center, Vector3 forward)
        {
            float sideX = forward.z * 0.85f, sideZ = -forward.x * 0.85f;
            return DriveWaterAt(center.x, center.z) ||
                DriveWaterAt(center.x + forward.x * 1.5f + sideX, center.z + forward.z * 1.5f + sideZ) ||
                DriveWaterAt(center.x + forward.x * 1.5f - sideX, center.z + forward.z * 1.5f - sideZ) ||
                DriveWaterAt(center.x - forward.x * 1.5f + sideX, center.z - forward.z * 1.5f + sideZ) ||
                DriveWaterAt(center.x - forward.x * 1.5f - sideX, center.z - forward.z * 1.5f - sideZ);
        }

        private static bool DriveBlockedByTerrain(Vector3 center, Vector3 forward, Vector3 previous,
            bool checkStep, out DriveTerrainBlock reason)
        {
            reason = DriveTerrainBlock.None;
            try
            {
                float length = (float)Math.Sqrt(forward.x * forward.x + forward.z * forward.z);
                if (length < 0.5f) { reason = DriveTerrainBlock.Invalid; return true; }
                float fx = forward.x / length, fz = forward.z / length;
                float sx = fz * 0.8f, sz = -fx * 0.8f;
                float frontX = fx * 1.45f, frontZ = fz * 1.45f;
                DriveTerrainSample sample = new DriveTerrainSample
                {
                    Center = center.y,
                    FrontLeft = World.GetTerrainHeight(center.x + frontX + sx, center.z + frontZ + sz),
                    FrontRight = World.GetTerrainHeight(center.x + frontX - sx, center.z + frontZ - sz),
                    RearLeft = World.GetTerrainHeight(center.x - frontX + sx, center.z - frontZ + sz),
                    RearRight = World.GetTerrainHeight(center.x - frontX - sx, center.z - frontZ - sz)
                };
                float dx = center.x - previous.x, dz = center.z - previous.z;
                reason = DriveTerrainGeometry.Check(sample, previous.y,
                    (float)Math.Sqrt(dx * dx + dz * dz), checkStep);
                return reason != DriveTerrainBlock.None;
            }
            catch (Exception error)
            {
                if ((DateTime.UtcNow - sLastDriveObjectDiagnostic).TotalSeconds >= 3)
                {
                    Log("manual drive terrain query failed " + error.GetType().Name + " " + error.Message);
                    sLastDriveObjectDiagnostic = DateTime.UtcNow;
                }
                return false;
            }
        }

        private static bool DriveTerrainHazardAhead(Vector3 center, Vector3 heading,
            float travelX, float travelZ, float horizon,
            out float hazardDistance, out DriveTerrainBlock hazard)
        {
            hazardDistance = 0f;
            hazard = DriveTerrainBlock.None;
            try
            {
                float fx, fz, sx, sz;
                if (!DriveTerrainGeometry.TryTravelBasis(travelX,
                    travelZ, out fx, out fz, out sx, out sz)) return false;
                float extent = DriveTerrainGeometry.BodyExtent(heading.x, heading.z, fx, fz);
                float sideExtent = DriveTerrainGeometry.BodyExtent(heading.x, heading.z, sx, sz);
                if (extent < 0.5f || sideExtent < 0.5f) return false;
                sx *= sideExtent; sz *= sideExtent;
                float near = Math.Max(1.45f, extent);
                if (horizon <= near) return false;
                float nearX = center.x + fx * near, nearZ = center.z + fz * near;
                float nearLeft = World.GetTerrainHeight(nearX + sx, nearZ + sz);
                float nearCenter = World.GetTerrainHeight(nearX, nearZ);
                float nearRight = World.GetTerrainHeight(nearX - sx, nearZ - sz);
                // Unlike the terrain click menu, this native query depends on
                // the point only, not on the driver being seated or busy.
                bool originRoutable = DriveTerrainPointRoutable(center.x, center.z);
                while (near < horizon - 0.05f)
                {
                    float far = Math.Min(horizon, near + (near < 5f ? 1.55f : 2.3f));
                    float farX = center.x + fx * far, farZ = center.z + fz * far;
                    float farLeft = World.GetTerrainHeight(farX + sx, farZ + sz);
                    float farCenter = World.GetTerrainHeight(farX, farZ);
                    float farRight = World.GetTerrainHeight(farX - sx, farZ - sz);
                    DriveTerrainBlock candidate = DriveTerrainGeometry.CheckApproach(
                        nearLeft, nearCenter, nearRight, farLeft, farCenter, farRight, far - near);
                    if (candidate != DriveTerrainBlock.None)
                    { hazardDistance = near; hazard = candidate; return true; }
                    if (originRoutable && !DriveTerrainPointRoutable(farX, farZ))
                    {
                        TerrainType farType = World.GetTerrainType(new Vector3(farX, farCenter, farZ));
                        bool worldTerrain = farType == TerrainType.WorldTerrain;
                        candidate = DriveTerrainGeometry.CheckRouteStrip(originRoutable,
                            false,
                            !worldTerrain || DriveTerrainPointRoutable(farX + sx, farZ + sz),
                            !worldTerrain || DriveTerrainPointRoutable(farX - sx, farZ - sz),
                            worldTerrain);
                        if (candidate != DriveTerrainBlock.None)
                        { hazardDistance = near; hazard = candidate; return true; }
                    }
                    near = far;
                    nearLeft = farLeft; nearCenter = farCenter; nearRight = farRight;
                }
            }
            catch (Exception error)
            {
                if ((DateTime.UtcNow - sLastDriveObjectDiagnostic).TotalSeconds >= 3)
                {
                    Log("manual drive terrain approach query failed " + error.GetType().Name + " " + error.Message);
                    sLastDriveObjectDiagnostic = DateTime.UtcNow;
                }
            }
            return false;
        }

        private static bool DriveTerrainPointRoutable(float x, float z)
        {
            try { return World.IsSimRoutable(x, z); }
            // A routing query failure must not make all off-road driving fail.
            catch (Exception error)
            {
                if ((DateTime.UtcNow - sLastDriveObjectDiagnostic).TotalSeconds >= 3)
                {
                    Log("manual drive terrain route query failed " +
                        error.GetType().Name + " " + error.Message);
                    sLastDriveObjectDiagnostic = DateTime.UtcNow;
                }
                return true;
            }
        }

        private static bool DriveTerrainApproachTooClose(Vector3 current, Vector3 candidate,
            Vector3 heading, out DriveTerrainBlock reason)
        {
            reason = DriveTerrainBlock.None;
            float dx = candidate.x - current.x, dz = candidate.z - current.z;
            float extent = DriveTerrainGeometry.BodyExtent(heading.x, heading.z, dx, dz);
            if (extent < 0.5f) return false;
            float hazardDistance;
            // Test from the current safe pose as well: after a large step the
            // candidate may already be inside an unroutable patch, where the
            // origin-routable transition intentionally cannot be observed.
            float step = (float)Math.Sqrt(dx * dx + dz * dz);
            if (DriveTerrainHazardAhead(current, heading, dx, dz, 7.5f,
                out hazardDistance, out reason) &&
                hazardDistance - extent - step < 1.7f) return true;
            return DriveTerrainHazardAhead(candidate, heading, dx, dz, 7.5f,
                out hazardDistance, out reason) && hazardDistance - extent < 1.7f;
        }

        private static bool DriveSolidSlideValid(CarOwnable car, Sim driver, Vector3 current,
            Vector3 candidate, Vector3 forward, ObjectGuid[] ignored,
            TestObjectPlacementBooleans options)
        {
            DriveTerrainBlock terrain;
            ulong otherSim; DrivePose otherPose; DriveContact2D contact;
            return DriveParkPoseValid(candidate, forward) &&
                !DriveBlockedByWater(candidate, forward) &&
                !DriveBlockedByTerrain(candidate, forward, current, true, out terrain) &&
                !DriveTerrainApproachTooClose(current, candidate, forward, out terrain) &&
                !FindDriveCarContact(car, candidate, forward, out otherSim, out otherPose, out contact) &&
                World.TestObjectPlacement(car.ObjectId, options, ignored, candidate, forward) &&
                !DriveBlockedByObject(car, driver, candidate, forward) &&
                !DriveBlockedByWorldGeometry(car, current, candidate, forward, forward) &&
                !DriveBlockedByTree(candidate, forward);
        }

        private static void AddDriveTreeGroups(Lot lot, Vector3 center)
        {
            if (lot == null) return;
            foreach (EnvironmentObject group in lot.GetObjects<EnvironmentObject>())
            {
                if (group == null || group.HasBeenDestroyed || sDriveNearbyTreeGroups.Contains(group)) continue;
                try
                {
                    if (World.TreesWithinRadialRange(group.ObjectId, center, 24f) != 0)
                        sDriveNearbyTreeGroups.Add(group);
                }
                catch (Exception error)
                { Log("manual drive tree group query failed id=" + group.ObjectId + " " + error.GetType().Name); }
            }
        }

        private static void RefreshDriveTreeGroups(Vector3 center)
        {
            DateTime now = DateTime.UtcNow;
            float dx = center.x - sDriveTreeCacheCenter.x, dz = center.z - sDriveTreeCacheCenter.z;
            if (sDriveTreeCacheTime != DateTime.MinValue && (now - sDriveTreeCacheTime).TotalSeconds < 10 &&
                dx * dx + dz * dz < 100f) return;
            sDriveTreeCacheCenter = center;
            sDriveTreeCacheTime = now;
            sDriveNearbyTreeGroups.Clear();
            try
            {
                Lot world = LotManager.GetWorldLot(), local = LotManager.GetLotAtPoint(center);
                AddDriveTreeGroups(world, center);
                if (local != world) AddDriveTreeGroups(local, center);
            }
            catch (Exception error)
            { Log("manual drive tree groups unavailable " + error.GetType().Name + " " + error.Message); }
        }

        private static bool DriveBlockedByTree(Vector3 center, Vector3 forward)
        {
            RefreshDriveTreeGroups(center);
            if (sDriveNearbyTreeGroups.Count == 0) return false;
            float sideX = forward.z * 0.85f, sideZ = -forward.x * 0.85f;
            Vector3[] points = {
                center,
                new Vector3(center.x + forward.x * 1.5f, center.y, center.z + forward.z * 1.5f),
                new Vector3(center.x - forward.x * 1.5f, center.y, center.z - forward.z * 1.5f),
                new Vector3(center.x + sideX, center.y, center.z + sideZ),
                new Vector3(center.x - sideX, center.y, center.z - sideZ),
                new Vector3(center.x + forward.x * 1.5f + sideX, center.y, center.z + forward.z * 1.5f + sideZ),
                new Vector3(center.x + forward.x * 1.5f - sideX, center.y, center.z + forward.z * 1.5f - sideZ),
                new Vector3(center.x - forward.x * 1.5f + sideX, center.y, center.z - forward.z * 1.5f + sideZ),
                new Vector3(center.x - forward.x * 1.5f - sideX, center.y, center.z - forward.z * 1.5f - sideZ)
            };
            foreach (EnvironmentObject group in sDriveNearbyTreeGroups)
            {
                if (group == null || group.HasBeenDestroyed) continue;
                foreach (Vector3 point in points)
                {
                    try
                    {
                        uint trees = World.TreesWithinRadialRange(group.ObjectId, point, 0.8f);
                        if (trees == 0) continue;
                        if ((DateTime.UtcNow - sLastDriveObjectDiagnostic).TotalSeconds >= 3)
                        {
                            Log("manual drive object blocked type=tree-group id=" + group.ObjectId +
                                " trees=" + trees + " at=" + point);
                            sLastDriveObjectDiagnostic = DateTime.UtcNow;
                        }
                        return true;
                    }
                    catch (Exception error)
                    {
                        if ((DateTime.UtcNow - sLastDriveObjectDiagnostic).TotalSeconds >= 3)
                        {
                            Log("manual drive tree proximity failed id=" + group.ObjectId + " " + error.GetType().Name);
                            sLastDriveObjectDiagnostic = DateTime.UtcNow;
                        }
                    }
                }
            }
            return false;
        }

        private static bool IsDriveSpawner(GameObject obj)
        {
            return obj is Sims3.Gameplay.Abstracts.ObjectSpawner;
        }

        private static bool TestDrivePlacement(Vehicle car, TestObjectPlacementBooleans options,
            ObjectGuid[] ignored, Vector3 position, Vector3 forward)
        {
            if (World.TestObjectPlacement(car.ObjectId, options, ignored, position, forward)) return true;
            List<ObjectGuid> withSpawners = null;
            foreach (GameObject obj in Sims3.Gameplay.Queries.GetObjects<GameObject>(position, 5f))
            {
                if (!IsDriveSpawner(obj) || obj.HasBeenDestroyed) continue;
                if (withSpawners == null) withSpawners = new List<ObjectGuid>(ignored);
                withSpawners.Add(obj.ObjectId);
            }
            return withSpawners != null &&
                World.TestObjectPlacement(car.ObjectId, options, withSpawners.ToArray(), position, forward);
        }

        private static bool DriveBlockedByObject(Vehicle car, Sim driver, Vector3 position, Vector3 forward)
        {
            Matrix44 transform = new Matrix44(
                new Vector4(forward.z, 0f, -forward.x, 0f),
                new Vector4(0f, 1f, 0f, 0f),
                new Vector4(forward.x, 0f, forward.z, 0f),
                new Vector4(position.x, position.y, position.z, 1f));
            foreach (GameObject other in Sims3.Gameplay.Queries.GetObjects<GameObject>(position, 4f))
            {
                if (other == null || other.HasBeenDestroyed || other == car || other == driver || other is PlumbBob) continue;
                // Parking markers describe empty floor. A vehicle on that floor
                // still goes through the normal car and object collision checks.
                if (other is ParkingSpace || IsDriveSpawner(other)) continue;
                CarOwnable driveCar = other as CarOwnable;
                if (driveCar != null && sDriveCars.ContainsValue(driveCar)) continue;
                Sim occupant = other as Sim;
                if (occupant != null && occupant.Posture != null)
                {
                    Vehicle seatCar = occupant.Posture.Container as Vehicle;
                    if (seatCar == car || (seatCar is CarOwnable &&
                        sDriveCars.ContainsValue((CarOwnable)seatCar))) continue;
                }
                if (!World.TestIfObjectsIntersect(car.ObjectId, other.ObjectId, transform)) continue;
                if ((DateTime.UtcNow - sLastDriveObjectDiagnostic).TotalSeconds >= 3)
                {
                    Log("manual drive object blocked type=" + other.GetType().FullName + " id=" + other.ObjectId +
                        " at=" + position);
                    sLastDriveObjectDiagnostic = DateTime.UtcNow;
                }
                return true;
            }
            return false;
        }

        private static unsafe bool DriveBlockedByWorldGeometry(Vehicle car, Vector3 from, Vector3 to,
            Vector3 before, Vector3 after)
        {
            Vector2 normal, contact;
            return DriveBlockedByWorldGeometry(car, from, to, before, after, out normal, out contact);
        }

        private static unsafe bool DriveBlockedByWorldGeometry(Vehicle car, Vector3 from, Vector3 to,
            Vector3 before, Vector3 after, out Vector2 normal, out Vector2 contact)
        {
            normal = new Vector2(0f, 0f);
            contact = new Vector2(0f, 0f);
            if (sBufferPtr == null) return false;
            byte* query = sBufferPtr + 9000;
            ulong id = car.ObjectId.Value;
            *(uint*)(query + 4) = (uint)id;
            *(uint*)(query + 8) = (uint)(id >> 32);
            *(Vector3*)(query + 12) = from;
            *(Vector3*)(query + 24) = to;
            *(float*)(query + 36) = before.x;
            *(float*)(query + 40) = before.z;
            *(float*)(query + 44) = after.x;
            *(float*)(query + 48) = after.z;
            *(uint*)(query + 76) = 0;
            ulong hit;
            GameObject hitObject;
            for (uint ignored = 0; ; ignored++)
            {
                *(uint*)(query + 52) = 0;
                *(uint*)(query + 56) = 0;
                *(uint*)query = 0x31505753U;
                // This native getter triggers the request synchronously on the simulator.
                Objects.GetPosition(car.ObjectId);
                *(uint*)query = 0;
                hit = ((ulong)*(uint*)(query + 56) << 32) | *(uint*)(query + 52);
                if (hit == 0) return false;
                hitObject = GameObject.GetObject<GameObject>(new ObjectGuid(hit));
                if (!IsDriveSpawner(hitObject)) break;
                if (ignored == 4) return false;
                *(uint*)(query + 80 + ignored * 8) = (uint)hit;
                *(uint*)(query + 84 + ignored * 8) = (uint)(hit >> 32);
                *(uint*)(query + 76) = ignored + 1;
            }
            normal = new Vector2(*(float*)(query + 60), *(float*)(query + 64));
            contact = new Vector2(*(float*)(query + 68), *(float*)(query + 72));
            if ((DateTime.UtcNow - sLastDriveObjectDiagnostic).TotalSeconds >= 3)
            {
                sLastDriveObjectDiagnostic = DateTime.UtcNow;
                Log("manual drive world geometry contact id=" + hit.ToString("x16") +
                    " type=" + (hitObject == null ? "native" : hitObject.GetType().FullName) +
                    " car=" + car.ObjectId + " from=" + from + " to=" + to);
            }
            return true;
        }

        private static bool FindDriveCarContact(CarOwnable car, Vector3 position, Vector3 forward,
            out ulong targetSim, out DrivePose targetPose, out DriveContact2D contact)
        {
            targetSim = 0; targetPose = null; contact = new DriveContact2D();
            DriveBody2D moving = new DriveBody2D(position.x, position.z, forward.x, forward.z, 0.95f, 2.05f);
            foreach (KeyValuePair<ulong, CarOwnable> entry in sDriveCars)
            {
                CarOwnable other = entry.Value;
                if (other == null || other == car || other.HasBeenDestroyed || !other.InWorld || other.InInventory ||
                    !DriveParkPoseValid(other.Position, other.ForwardVector)) continue;
                Vector3 otherPosition = other.Position;
                float dx = otherPosition.x - position.x, dz = otherPosition.z - position.z;
                if (dx * dx + dz * dz > 49f || Math.Abs(otherPosition.y - position.y) > 3f) continue;
                DriveBody2D stationary = new DriveBody2D(otherPosition.x, otherPosition.z,
                    other.ForwardVector.x, other.ForwardVector.z, 0.95f, 2.05f);
                DriveContact2D candidate;
                if (!DriveCollisionGeometry.TryContact(moving, stationary, out candidate)) continue;
                targetSim = entry.Key;
                sDrivePoses.TryGetValue(targetSim, out targetPose);
                contact = candidate;
                return true;
            }
            return false;
        }

        private static bool TryFindDriveSpawn(Vehicle car, Sim driver, out Vector3 position)
        {
            Vector3 origin = driver.Position, forward = driver.ForwardVector;
            position = origin;
            if (!DriveParkPoseValid(origin, forward)) return false;
            float sideX = forward.z, sideZ = -forward.x;
            float[] forwardOffsets = { 3f, 4.5f, 6f, 7.5f, 3f, 4.5f, 6f, 3f, 4.5f, 6f,
                0f, 0f, -3f, -3f };
            float[] sideOffsets = { 0f, 0f, 0f, 0f, 2.5f, 2.5f, 2.5f, -2.5f, -2.5f, -2.5f,
                3.5f, -3.5f, 2.5f, -2.5f };
            TestObjectPlacementBooleans options = TestObjectPlacementBooleans.TemporaryPlacement |
                TestObjectPlacementBooleans.AllowOffLot | TestObjectPlacementBooleans.AllowOnSlopes;
            ObjectGuid[] ignored = { driver.ObjectId };
            for (int index = 0; index < forwardOffsets.Length; ++index)
            {
                float x = origin.x + forward.x * forwardOffsets[index] + sideX * sideOffsets[index];
                float z = origin.z + forward.z * forwardOffsets[index] + sideZ * sideOffsets[index];
                Vector3 candidate = new Vector3(x, World.GetTerrainHeight(x, z), z);
                ulong otherCarSim; DrivePose otherCarPose; DriveContact2D carContact;
                DriveTerrainBlock terrainReason;
                if (!PlayerStateVectorsValid(candidate, forward) || DriveBlockedByWater(candidate, forward) ||
                    DriveBlockedByTerrain(candidate, forward, Vector3.Zero, false, out terrainReason) ||
                    !TestDrivePlacement(car, options, ignored, candidate, forward) ||
                    DriveBlockedByObject(car, driver, candidate, forward) ||
                    DriveBlockedByTree(candidate, forward) ||
                    FindDriveCarContact(car as CarOwnable, candidate, forward,
                        out otherCarSim, out otherCarPose, out carContact)) continue;
                position = candidate;
                Log("manual drive spawn selected index=" + index + " origin=" + origin + " position=" + candidate +
                    " forward=" + forward);
                return true;
            }
            Log("manual drive spawn unavailable origin=" + origin + " forward=" + forward);
            return false;
        }

        private static void PlaceExitedSimNearCar(Sim sim, Vector3 carPosition, Vector3 carForward, bool passenger)
        {
            if (sim == null || sim.HasBeenDestroyed) return;
            float sideX = carForward.z, sideZ = -carForward.x;
            if (passenger) { sideX = -sideX; sideZ = -sideZ; }
            Vector3 emergency = Vector3.Zero;
            bool hasEmergency = false;
            for (int spot = 0; spot < 8; ++spot)
            {
                float x, z;
                if (spot < 2)
                {
                    float sign = spot == 0 ? 1f : -1f;
                    x = carPosition.x + sideX * 3f * sign;
                    z = carPosition.z + sideZ * 3f * sign;
                }
                else if (spot < 4)
                {
                    float sign = spot == 2 ? 1f : -1f;
                    x = carPosition.x + carForward.x * 3f * sign;
                    z = carPosition.z + carForward.z * 3f * sign;
                }
                else
                {
                    float forwardSign = spot < 6 ? 1f : -1f;
                    float sideSign = (spot & 1) == 0 ? 1f : -1f;
                    x = carPosition.x + (carForward.x * forwardSign + sideX * sideSign) * 2.2f;
                    z = carPosition.z + (carForward.z * forwardSign + sideZ * sideSign) * 2.2f;
                }
                Vector3 start = new Vector3(x, World.GetTerrainHeight(x, z), z);
                if (!hasEmergency && DriveParkPoseValid(start, carForward) && !DriveWaterAt(x, z))
                { emergency = start; hasEmergency = true; }
                World.FindGoodLocationParams search = new World.FindGoodLocationParams(start,
                    FindGoodLocationBooleans.Routable | FindGoodLocationBooleans.PreferEmptyTiles |
                    FindGoodLocationBooleans.AllowOnStreets | FindGoodLocationBooleans.AllowOnSideWalks |
                    FindGoodLocationBooleans.AllowOffLot | FindGoodLocationBooleans.TemporaryPlacement);
                search.MaximumSearchRadius = 2.5f;
                Vector3 position, forward;
                if (!GlobalFunctions.FindGoodLocation(sim, search, out position, out forward)) continue;
                float dx = position.x - carPosition.x, dz = position.z - carPosition.z;
                float distanceSquared = dx * dx + dz * dz;
                if (distanceSquared < 4f || distanceSquared > 36f || DriveWaterAt(position.x, position.z)) continue;
                sim.SetPosition(position);
                if (PlayerStateVectorsValid(position, forward)) sim.SetForward(forward);
                Log("manual drive exit placed sim=" + NetworkSimId(sim.SimDescription) + " position=" + position +
                    " car=" + carPosition);
                return;
            }
            if (hasEmergency)
            {
                sim.SetPosition(emergency);
                sim.SetForward(carForward);
                Log("manual drive exit emergency position sim=" + NetworkSimId(sim.SimDescription) +
                    " position=" + emergency + " car=" + carPosition);
                return;
            }
            Log("manual drive exit nearby location unavailable sim=" + NetworkSimId(sim.SimDescription) +
                " car=" + carPosition);
        }

        private static bool DriveSimInCar(Sim sim, Vehicle car)
        { return car != null && sim != null && sim.Posture != null && sim.Posture.Container == car; }

        private static bool DriveWorldPointValid(Vector3 position)
        {
            return Math.Abs(position.x) < 10000f && Math.Abs(position.y) < 10000f &&
                Math.Abs(position.z) < 10000f;
        }

        private static bool DriveParkPoseValid(Vector3 position, Vector3 forward)
        { return DriveWorldPointValid(position) && PlayerStateVectorsValid(position, forward); }

        private static bool DriveExitedSimNearCar(Sim sim, Vector3 carPosition)
        {
            if (sim == null || !DriveParkPoseValid(sim.Position, sim.ForwardVector)) return false;
            float dx = sim.Position.x - carPosition.x, dz = sim.Position.z - carPosition.z;
            return dx * dx + dz * dz <= 36f;
        }

        private static void RememberDriveParkPose(ulong sim, CarOwnable car)
        {
            if (car == null || car.HasBeenDestroyed) return;
            Vector3 position = car.Position, forward = car.ForwardVector;
            if (DriveParkPoseValid(position, forward))
            {
                DriveParkedPose saved;
                if (!sDriveParkedPoses.TryGetValue(sim, out saved))
                { saved = new DriveParkedPose(); sDriveParkedPoses[sim] = saved; }
                saved.Position = position;
                saved.Forward = forward;
            }
        }

        private static bool TryDriveParkPose(ulong sim, CarOwnable car, out Vector3 position, out Vector3 forward)
        {
            DriveParkedPose saved;
            if (sDriveParkedPoses.TryGetValue(sim, out saved) &&
                DriveParkPoseValid(saved.Position, saved.Forward))
            { position = saved.Position; forward = saved.Forward; return true; }
            position = car == null ? Vector3.Invalid : car.Position;
            forward = car == null ? Vector3.Invalid : car.ForwardVector;
            return DriveParkPoseValid(position, forward);
        }

        private static bool RestoreDriveParkedCar(ulong sim, CarOwnable car, Sim actor,
            Vector3 position, Vector3 forward)
        {
            if (car == null || car.HasBeenDestroyed || !DriveParkPoseValid(position, forward)) return false;
            ProtectManualDriveCarFromInventory(sim, car);
            Inventory inventory = Inventory.ParentInventory(car);
            bool wasInInventory = inventory != null || car.InInventory;
            if (inventory != null && !inventory.TryToRemove(car, false))
            {
                Log("manual drive car inventory removal failed sim=" + sim + " id=" + car.ObjectId);
                return false;
            }
            if (car.InInventory)
            {
                Log("manual drive car still in inventory sim=" + sim + " id=" + car.ObjectId);
                return false;
            }
            // CarOwnable.Release keeps the car in the world after GetOut. Do not
            // remove and reinsert a live car: that invalidates its scene state.
            // Recover only an invalid pose or a car genuinely removed by EA.
            bool wasInWorld = car.InWorld;
            const float parkToleranceSquared = 0.0025f;
            if (!wasInWorld)
                car.PlaceAt(position, forward, actor);
            else
            {
                Vector3 before = car.Position;
                if (!DriveParkPoseValid(before, car.ForwardVector) ||
                    (before - position).LengthSqr() > parkToleranceSquared ||
                    (car.ForwardVector - forward).LengthSqr() > parkToleranceSquared)
                {
                    car.SetPosition(position);
                    car.SetForward(forward);
                }
            }
            Vector3 actual = car.Position;
            bool restored = car.InWorld && !car.InInventory &&
                DriveParkPoseValid(actual, car.ForwardVector) &&
                (actual - position).LengthSqr() <= parkToleranceSquared;
            if (restored) InstallManualDriveCarMenu(sim, car);
            Log("manual drive car restore sim=" + sim + " id=" + car.ObjectId + " restored=" + restored +
                " requested=" + position + " actual=" + actual + " inWorld=" + car.InWorld +
                " wasInWorld=" + wasInWorld + " wasInInventory=" + wasInInventory +
                " inInventory=" + car.InInventory);
            return restored;
        }

        // The base-game ParkingSpace uses this containment slot for passenger cars.
        private const Slot DriveParkingSlot = (Slot)0xA820F8A6U;

        private static ParkingSpace FindDriveParkingSpace(CarOwnable car, Vector3 position, Vector3 forward,
            bool exactReplica)
        {
            ParkingSpace selected = null;
            float nearest = Single.MaxValue;
            DriveBody2D vehicle = new DriveBody2D(position.x, position.z, forward.x, forward.z, 0.95f, 2.05f);
            foreach (ParkingSpace space in Sims3.Gameplay.Queries.GetObjects<ParkingSpace>(position, 6f))
            {
                if (space == null || space.HasBeenDestroyed || !space.InWorld ||
                    space.ReservedVehicle != null || space.GetContainedObject(DriveParkingSlot) != null) continue;
                Matrix44 slot = Slots.GetMatrixOfSlot(space.ObjectId, DriveParkingSlot);
                Vector3 center = slot.pos.V3, heading = slot.at.V3;
                if (!DriveParkPoseValid(center, heading) || Math.Abs(center.y - position.y) > 0.7f) continue;
                float dx = center.x - position.x, dz = center.z - position.z;
                float distance = dx * dx + dz * dz;
                if (distance >= nearest || (exactReplica &&
                    (distance > 0.0025f || Math.Abs(center.y - position.y) > 0.05f ||
                        heading.x * forward.x + heading.z * forward.z < 0.95f))) continue;
                DriveBody2D bay = new DriveBody2D(center.x, center.z, heading.x, heading.z, 1.35f, 2.55f);
                DriveContact2D contact;
                if (!DriveCollisionGeometry.TryContact(vehicle, bay, out contact)) continue;
                bool occupied = false;
                foreach (Vehicle other in Sims3.Gameplay.Queries.GetObjects<Vehicle>(center, 6f))
                {
                    if (other == null || other == car || other.HasBeenDestroyed || !other.InWorld) continue;
                    Vector3 otherPosition = other.Position, otherHeading = other.ForwardVector;
                    if (Math.Abs(otherPosition.y - center.y) > 0.7f) continue;
                    DriveBody2D otherBody = new DriveBody2D(otherPosition.x, otherPosition.z,
                        otherHeading.x, otherHeading.z, 0.95f, 2.05f);
                    if (DriveCollisionGeometry.TryContact(bay, otherBody, out contact))
                    { occupied = true; break; }
                }
                if (occupied) continue;
                selected = space;
                nearest = distance;
            }
            return selected;
        }

        private static bool TrySnapDriveParkingSpace(CarOwnable car, Vector3 position, Vector3 forward)
        {
            ParkingSpace selected = FindDriveParkingSpace(car, position, forward, true);
            if (selected == null || selected.ReservedVehicle != null ||
                selected.GetContainedObject(DriveParkingSlot) != null) return false;
            try { selected.ParkVehicle(car, false); }
            finally
            {
                if (car.Parent != selected) selected.UnReserveSpot(car);
            }
            return car.Parent == selected;
        }

        private static bool ReleaseDriveParkingSpace(CarOwnable car)
        {
            ParkingSpace space = car.Parent as ParkingSpace;
            if (space == null) return true;
            if (!car.UnParent(car.Position, car.ForwardVector)) return false;
            space.UnReserveSpot(car);
            return true;
        }

        private static bool RejectManualDriveCarInventory(Inventory inventory)
        { return false; }

        private static void ProtectManualDriveCarFromInventory(ulong sim, CarOwnable car)
        {
            CarOwnable registered;
            if (car == null || car.HasBeenDestroyed || !sDriveCars.TryGetValue(sim, out registered) ||
                registered != car) return;
            if (car.ItemComp == null)
                throw new InvalidOperationException("manual drive car has no inventory component");
            // CarOwnable.OnStartup allows adult Sims' inventories. Its Park path
            // can run after a route callback and hide this shared world car.
            car.ItemComp.CanAddToInventoryDelegate =
                new ItemComponent.CanAddToInventoryCallback(RejectManualDriveCarInventory);
        }

        private static Vector3 TurnDriveHeading(Vector3 forward, float radians)
        {
            float sine = (float)Math.Sin(radians), cosine = (float)Math.Cos(radians);
            return new Vector3(forward.x * cosine + forward.z * sine, 0f,
                forward.z * cosine - forward.x * sine);
        }

        private static bool TryApplyParkedCarPush(ulong parkedDriver, ulong expectedParkAction, ulong movingDriver,
            Vector3 delta, float targetYawRate, out Vector3 acceptedPosition)
        {
            acceptedPosition = Vector3.Invalid;
            SimDescription owner = FindNetworkSim(parkedDriver);
            CarOwnable car, parked;
            DriveParkedPose saved;
            if (owner == null || !IsLocalPlayerSim(owner) || expectedParkAction == 0 ||
                !sDriveCars.TryGetValue(parkedDriver, out car) ||
                !sParkedCars.TryGetValue(parkedDriver, out parked) || car != parked ||
                car == null || car.HasBeenDestroyed || !car.InWorld || car.InInventory ||
                DriveCarHasOccupant(car) || !sDriveParkedPoses.TryGetValue(parkedDriver, out saved) ||
                saved.Source != expectedParkAction) return false;
            Vector3 current = car.Position, forward = car.ForwardVector;
            acceptedPosition = current;
            if (!DriveParkPoseValid(current, forward) || Single.IsNaN(delta.x) ||
                Single.IsInfinity(delta.x) || Single.IsNaN(delta.z) || Single.IsInfinity(delta.z)) return false;
            float distance = (float)Math.Sqrt(delta.x * delta.x + delta.z * delta.z);
            // The wire quantizes direction; allow its submillimeter float error.
            if (distance < 0.049f || distance > 0.501f) return false;
            List<ObjectGuid> ignored = new List<ObjectGuid>();
            foreach (CarOwnable other in sDriveCars.Values)
            {
                if (other == null || other == car || other.HasBeenDestroyed || !other.InWorld) continue;
                ignored.Add(other.ObjectId);
                if (other.Driver != null) ignored.Add(other.Driver.ObjectId);
                foreach (Sim passenger in other.Passengers)
                    if (passenger != null) ignored.Add(passenger.ObjectId);
            }
            ObjectGuid[] ignoredObjects = ignored.ToArray();
            TestObjectPlacementBooleans options = TestObjectPlacementBooleans.TemporaryPlacement |
                TestObjectPlacementBooleans.AllowOffLot | TestObjectPlacementBooleans.AllowOnSlopes;
            int steps = Math.Max(1, (int)Math.Ceiling(distance / 0.25f));
            float stepX = delta.x / steps, stepZ = delta.z / steps;
            float stepYaw = Math.Max(-0.10f, Math.Min(0.10f, targetYawRate * 0.15f)) / steps;
            bool moved = false;
            for (int step = 0; step < steps; ++step)
            {
                try
                {
                    float x = current.x + stepX, z = current.z + stepZ;
                    Vector3 next = new Vector3(x, World.GetTerrainHeight(x, z), z);
                    Vector3 rotated = TurnDriveHeading(forward, stepYaw);
                    DriveTerrainBlock terrainReason;
                    if (!DriveParkPoseValid(next, rotated) || DriveBlockedByWater(next, rotated) ||
                        DriveBlockedByTerrain(next, rotated, current, true, out terrainReason) ||
                        DriveTerrainApproachTooClose(current, next, rotated, out terrainReason) ||
                        !TestDrivePlacement(car, options, ignoredObjects, next, rotated) ||
                        DriveBlockedByWorldGeometry(car, current, next, forward, rotated) ||
                        DriveBlockedByObject(car, null, next, rotated) || DriveBlockedByTree(next, rotated)) break;
                    ulong otherSim, currentOtherSim; DrivePose otherPose, currentOtherPose;
                    DriveContact2D nextContact, currentContact;
                    if (FindDriveCarContact(car, next, rotated, out otherSim, out otherPose, out nextContact) &&
                        (!FindDriveCarContact(car, current, forward,
                            out currentOtherSim, out currentOtherPose, out currentContact) ||
                            currentOtherSim != otherSim || nextContact.Depth + 0.01f >= currentContact.Depth)) break;
                    if (!ReleaseDriveParkingSpace(car)) break;
                    car.SetPosition(next);
                    if (Math.Abs(stepYaw) > 0.00001f) car.SetForward(rotated);
                    forward = rotated;
                    current = next;
                    moved = true;
                }
                catch (Exception error)
                {
                    Log("manual drive parked push rejected sim=" + parkedDriver + " step=" + step +
                        " error=" + error.GetType().Name + " " + error.Message);
                    break;
                }
            }
            // A blocked request still acknowledges the unchanged pose, so the next push can be tried.
            acceptedPosition = current;
            RememberDriveParkPose(parkedDriver, car);
            Log("manual drive parked push sim=" + parkedDriver + " action=" + expectedParkAction +
                " pusher=" + movingDriver + " requested=" + delta + " accepted=" + current +
                " moved=" + moved + " car=" + car.ObjectId);
            return true;
        }

        private static bool ApplyCanonicalParkedCarPose(ulong parkedDriver, ulong expectedParkAction,
            Vector3 position, Vector3 forward, bool inSpace)
        {
            CarOwnable car, parked;
            DriveParkedPose saved;
            if (expectedParkAction == 0 || !DriveParkPoseValid(position, forward) ||
                !sDriveCars.TryGetValue(parkedDriver, out car) ||
                !sParkedCars.TryGetValue(parkedDriver, out parked) || car != parked ||
                car == null || car.HasBeenDestroyed || !car.InWorld || car.InInventory ||
                DriveCarHasOccupant(car) || !sDriveParkedPoses.TryGetValue(parkedDriver, out saved) ||
                saved.Source != expectedParkAction) return false;
            if (car.Parent is ParkingSpace && (car.Position - position).Length() < 0.05f &&
                (car.ForwardVector - forward).Length() < 0.05f) return true;
            if (!ReleaseDriveParkingSpace(car)) return false;
            if (inSpace)
            {
                if (!TrySnapDriveParkingSpace(car, position, forward)) return false;
                SimDescription description = FindNetworkSim(parkedDriver);
                Sim driver = description == null ? null : description.CreatedSim;
                if (driver != null && !DriveExitedSimNearCar(driver, car.Position))
                    PlaceExitedSimNearCar(driver, car.Position, car.ForwardVector, false);
            }
            else
            {
                car.SetPosition(position);
                car.SetForward(forward);
            }
            RememberDriveParkPose(parkedDriver, car);
            Log("manual drive parked canonical sim=" + parkedDriver + " action=" + expectedParkAction +
                " position=" + position + " car=" + car.ObjectId);
            return true;
        }

        private static void ReleaseDriveSeat(CarOwnable car, Sim sim, Vector3 position, Vector3 forward, bool passenger)
        {
            // Passenger Q and driver cancellation can both reach the same seat
            // while TS3 yields to complete the native exit animation.
            while (sDriveExits.Contains(sim)) Simulator.Sleep(0);
            if (!DriveSimInCar(sim, car)) return;
            sDriveExits.Add(sim);
            try
            {
                car.GetOut(sim);
                if (!DriveSimInCar(sim, car) && !DriveExitedSimNearCar(sim, position))
                    PlaceExitedSimNearCar(sim, position, forward, passenger);
            }
            finally { sDriveExits.Remove(sim); }
        }

        private static bool DriveCarHasOccupant(CarOwnable car)
        {
            if (car.Driver != null || car.Passengers.Length != 0) return true;
            foreach (SimDescription description in sPlayerSims.Values)
                if (description != null && DriveSimInCar(description.CreatedSim, car)) return true;
            return false;
        }

        private static bool DrivePassengerSeatAvailable(CarOwnable car)
        {
            if (car == null || car.HasBeenDestroyed || car.GetPassengerSlots() == null) return false;
            List<Sim> passengers = new List<Sim>();
            foreach (Sim passenger in car.Passengers)
                if (passenger != null && !passengers.Contains(passenger)) passengers.Add(passenger);
            foreach (SimDescription description in sPlayerSims.Values)
            {
                Sim passenger = description == null ? null : description.CreatedSim;
                if (passenger != null && passenger != car.Driver && DriveSimInCar(passenger, car) &&
                    !passengers.Contains(passenger)) passengers.Add(passenger);
            }
            return passengers.Count < car.GetPassengerSlots().Length;
        }

        private static string DriveCarSeatState(CarOwnable car)
        {
            if (car == null || car.HasBeenDestroyed) return "car=unavailable";
            List<string> passengerSlots = new List<string>(), postures = new List<string>();
            foreach (Sim passenger in car.Passengers)
                if (passenger != null && passenger.SimDescription != null)
                    passengerSlots.Add(NetworkSimId(passenger.SimDescription).ToString());
            foreach (SimDescription description in sPlayerSims.Values)
                if (description != null && DriveSimInCar(description.CreatedSim, car))
                    postures.Add(NetworkSimId(description).ToString());
            return "car=" + car.ObjectId + " driverSlot=" +
                (car.Driver == null || car.Driver.SimDescription == null ? "0" : NetworkSimId(car.Driver.SimDescription).ToString()) +
                " passengerSlots=" + String.Join(",", passengerSlots.ToArray()) +
                " seatedPostures=" + String.Join(",", postures.ToArray());
        }

        private static void CompleteDriveExitGuard(WireAction action, CarOwnable car, Sim occupant,
            ulong sim, ulong source, bool driverExit)
        {
            bool occupied = false;
            bool invalidSimPosition = false;
            try
            {
                occupied = car != null &&
                    (DriveSimInCar(occupant, car) || (driverExit && !car.HasBeenDestroyed && DriveCarHasOccupant(car)));
                invalidSimPosition = occupant != null && !DriveSimInCar(occupant, car) &&
                    !DriveParkPoseValid(occupant.Position, occupant.ForwardVector);
            }
            catch (Exception error)
            {
                occupied = true;
                Log("manual drive exit verification failed " + error.GetType().Name + " " + error.Message);
            }
            if (action != null) action.DriveExitPending = false;
            if (!occupied && !invalidSimPosition) return;
            string seatState;
            try { seatState = DriveCarSeatState(car); }
            catch (Exception error) { seatState = "seat-state-error=" + error.GetType().Name; }
            Log("manual drive exit incomplete sim=" + sim + " source=" + source +
                " driverExit=" + driverExit + " invalidSimPosition=" + invalidSimPosition + " " + seatState);
            FailMultiplayerSession("DRIVE_EXIT", "Nao foi possivel retirar o Sim do carro. A sessao foi interrompida para evitar dessincronizacao.");
        }

        private static void FinishDriveExit(CarOwnable car, Sim driver, ulong sim, ulong source,
            bool owner, bool canceled, bool cameraControlled)
        {
            sDriveContactVelocity.Remove(sim);
            if (car != null && !car.HasBeenDestroyed)
            {
                Vector3 parkedPosition, parkedForward;
                RememberDriveParkPose(sim, car);
                if (!TryDriveParkPose(sim, car, out parkedPosition, out parkedForward))
                {
                    Log("manual drive exit rejected invalid car pose sim=" + sim + " id=" + car.ObjectId +
                        " position=" + car.Position);
                    FailMultiplayerSession("DRIVE_PARK_POSITION", "Posicao do carro invalida; desembarque interrompido para proteger o Sim.");
                    if (owner && cameraControlled) try
                    { CameraController.DisableObjectFollow(); CameraController.Unlock(); }
                    catch (Exception error) { Log("manual drive camera release failed " + error.GetType().Name); }
                    return;
                }
                DriveParkedPose parking;
                if (sDriveParkedPoses.TryGetValue(sim, out parking)) parking.Source = source;
                bool driverOutReturned = !DriveSimInCar(driver, car);
                int passengersOutReturned = 0;
                foreach (SimDescription description in new List<SimDescription>(sPlayerSims.Values))
                {
                    Sim passenger = description == null ? null : description.CreatedSim;
                    if (passenger == driver || !DriveSimInCar(passenger, car)) continue;
                    try
                    {
                        ReleaseDriveSeat(car, passenger, parkedPosition, parkedForward, true);
                        passengersOutReturned++;
                    }
                    catch (Exception error)
                    { Log("manual drive passenger exit failed " + error.GetType().Name + " " + error.Message); }
                    if (!DriveSimInCar(passenger, car) && !DriveExitedSimNearCar(passenger, parkedPosition))
                        PlaceExitedSimNearCar(passenger, parkedPosition, parkedForward, true);
                    try
                    {
                        if (!DriveSimInCar(passenger, car) && !passenger.InWorld) passenger.AddToWorld();
                        passenger.FadeIn(false);
                    }
                    catch (Exception error)
                    { Log("manual drive passenger visibility restore failed " + error.GetType().Name + " " + error.Message); }
                }
                if (DriveSimInCar(driver, car))
                {
                    try
                    {
                        ReleaseDriveSeat(car, driver, parkedPosition, parkedForward, false);
                        driverOutReturned = true;
                    }
                    catch (Exception error)
                    { Log("manual drive driver exit failed " + error.GetType().Name + " " + error.Message); }
                }
                if (driver != null && !DriveSimInCar(driver, car) && !DriveExitedSimNearCar(driver, parkedPosition))
                    PlaceExitedSimNearCar(driver, parkedPosition, parkedForward, false);
                bool carRestored = false;
                try
                {
                    if (!DriveCarHasOccupant(car))
                        carRestored = RestoreDriveParkedCar(sim, car, driver, parkedPosition, parkedForward);
                }
                catch (Exception error)
                { Log("manual drive car visibility restore failed " + error.GetType().Name + " " + error.Message); }
                if (!carRestored)
                    FailMultiplayerSession("DRIVE_PARK_RESTORE", "Nao foi possivel restaurar o carro na posicao de estacionamento.");
                if (driver != null && !driver.HasBeenDestroyed)
                {
                    try
                    {
                        if (!DriveSimInCar(driver, car) && !driver.InWorld) driver.AddToWorld();
                        driver.FadeIn(false);
                    }
                    catch (Exception error)
                    { Log("manual drive Sim visibility restore failed " + error.GetType().Name + " " + error.Message); }
                }
                Log("manual drive exit sim=" + sim + " owner=" + owner + " source=" + source +
                    " canceled=" + canceled + " driverGetOutReturned=" + driverOutReturned +
                    " passengerGetOutReturned=" + passengersOutReturned + " postureClear=" + !DriveSimInCar(driver, car) +
                    " carInWorld=" + car.InWorld + " simInWorld=" + (driver != null && driver.InWorld) +
                    " " + DriveCarSeatState(car));
                if (!DriveCarHasOccupant(car))
                {
                    sParkedCars[sim] = car;
                    DriveParkedPose saved;
                    if (sDriveParkedPoses.TryGetValue(sim, out saved)) saved.Source = source;
                    if (carRestored && owner && !PublishDriveParkedPose(sim, source, car, !canceled))
                        Log("manual drive parked pose publish failed sim=" + sim + " source=" + source);
                    Log("manual drive parked car sim=" + sim + " id=" + car.ObjectId +
                        " restored=" + carRestored + " position=" + car.Position);
                }
            }
            if (owner && cameraControlled && driver != null && !driver.HasBeenDestroyed) try
            {
                CameraController.Unlock();
                CameraController.EnableObjectFollow(driver.ObjectId.Value, new Vector3(0f, 1f, 0f));
            }
            catch (Exception error) { Log("manual drive camera restore failed " + error.GetType().Name + " " + error.Message); }
        }

        private static void FinishPassengerExit(CarOwnable car, Sim rider, ulong passenger, ulong driver,
            ulong source, bool owner, bool accepted, bool canceled, bool cameraControlled)
        {
            if (car != null && !car.HasBeenDestroyed && rider != null && !rider.HasBeenDestroyed)
            {
                RememberDriveParkPose(driver, car);
                Vector3 carPosition, carForward;
                if (!TryDriveParkPose(driver, car, out carPosition, out carForward))
                {
                    Log("manual drive passenger exit rejected invalid car pose passenger=" + passenger +
                        " id=" + car.ObjectId + " position=" + car.Position);
                    FailMultiplayerSession("DRIVE_PARK_POSITION", "Posicao do carro invalida; desembarque interrompido para proteger o Sim.");
                    if (owner && cameraControlled) try
                    { CameraController.DisableObjectFollow(); CameraController.Unlock(); }
                    catch (Exception error) { Log("manual drive passenger camera release failed " + error.GetType().Name); }
                    return;
                }
                bool outReturned = !DriveSimInCar(rider, car);
                if (!outReturned) try
                {
                    ReleaseDriveSeat(car, rider, carPosition, carForward, true);
                    outReturned = true;
                }
                catch (Exception error)
                { Log("manual drive passenger cleanup failed " + error.GetType().Name + " " + error.Message); }
                if (!DriveSimInCar(rider, car) && !DriveExitedSimNearCar(rider, carPosition))
                    PlaceExitedSimNearCar(rider, carPosition, carForward, true);
                try
                {
                    if (!DriveCarHasOccupant(car))
                    {
                        if (!RestoreDriveParkedCar(driver, car, rider, carPosition, carForward))
                            FailMultiplayerSession("DRIVE_PARK_RESTORE", "Nao foi possivel restaurar o carro apos a carona.");
                        else
                        {
                            sParkedCars[driver] = car;
                            DriveParkedPose saved;
                            SimDescription driverOwner = FindNetworkSim(driver);
                            if (sDriveParkedPoses.TryGetValue(driver, out saved) && saved.Source != 0 &&
                                driverOwner != null && IsLocalPlayerSim(driverOwner) &&
                                !PublishDriveParkedPose(driver, saved.Source, car))
                                Log("manual drive passenger parked pose publish failed driver=" + driver +
                                    " source=" + saved.Source);
                        }
                    }
                    if (!DriveSimInCar(rider, car) && !rider.InWorld) rider.AddToWorld();
                    rider.FadeIn(false);
                }
                catch (Exception error)
                { Log("manual drive passenger visibility restore failed " + error.GetType().Name + " " + error.Message); }
                if (accepted)
                    Log("manual drive passenger exit passenger=" + passenger + " driver=" + driver + " owner=" + owner +
                        " source=" + source + " canceled=" + canceled + " getOutReturned=" + outReturned +
                        " postureClear=" + !DriveSimInCar(rider, car) + " carInWorld=" + car.InWorld +
                        " simInWorld=" + rider.InWorld + " " + DriveCarSeatState(car));
            }
            if (owner && cameraControlled && rider != null && !rider.HasBeenDestroyed) try
            {
                CameraController.Unlock();
                CameraController.EnableObjectFollow(rider.ObjectId.Value, new Vector3(0f, 1f, 0f));
            }
            catch (Exception error) { Log("manual drive passenger camera restore failed " + error.GetType().Name + " " + error.Message); }
        }

        private static unsafe void PublishDrivePose(ulong sim, ulong source, Vehicle car, bool stop,
            float wheelAngle = 0f, float engineLoad = 0f)
        {
            if (stop && (car == null || car.HasBeenDestroyed || !car.InWorld ||
                !DriveParkPoseValid(car.Position, car.ForwardVector)))
            {
                PublishShared(DrivePoseStart, sim, source, 0);
                return;
            }
            Vector3 p = car.Position, f = car.ForwardVector;
            float headingLength = (float)Math.Sqrt(f.x * f.x + f.z * f.z);
            if (headingLength < 0.001f) return;
            int steerCode = 16 + (int)Math.Round(Math.Max(-0.52f, Math.Min(0.52f, wheelAngle)) * 28f);
            int loadCode = (int)Math.Round(Math.Max(0f, Math.Min(1f, engineLoad)) * 15f);
            // Direction stays in the unit heading. The magnitude distinguishes
            // quantized presentation from an older packet's unit vector.
            float scale = (1.1f + (steerCode * 16 + loadCode) / 2048f) / headingLength;
            f.x *= scale; f.z *= scale;
            uint x = *(uint*)&p.x, y = *(uint*)&p.y, z = *(uint*)&p.z;
            uint fx = *(uint*)&f.x, fz = *(uint*)&f.z;
            lock (sPublishLock)
            {
                if (!CanPublishCount(stop ? 3U : 2U))
                {
                    if (stop) PublishSharedLocked(DrivePoseStart, sim, source, 0);
                    return;
                }
                uint sequence = unchecked(++sDriveSequence);
                if (sequence == 0) sequence = ++sDriveSequence;
                if (!PublishSharedLocked(DrivePoseStart, sim, source, ((ulong)sequence << 32) | x) ||
                    !PublishSharedLocked(DrivePoseFinish, sim, ((ulong)z << 32) | y, ((ulong)fz << 32) | fx) ||
                    (stop && !PublishSharedLocked(DrivePoseStart, sim, source, 0)))
                    throw new InvalidOperationException("vehicle pose publication failed");
            }
        }

        private static unsafe void ReceiveDrivePose(uint type, ulong sim, ulong first, ulong second)
        {
            if (!PlayerModeEnabled || sim <= PlayerNetworkBase || sim > PlayerNetworkBase + 2) return;
            SimDescription description = FindNetworkSim(sim);
            if (description == null || IsLocalPlayerSim(description)) return;
            DrivePose pose;
            if (!sDrivePoses.TryGetValue(sim, out pose))
            { pose = new DrivePose(); sDrivePoses[sim] = pose; }
            if (type == DrivePoseStart)
            {
                if (second == 0)
                {
                    if (pose.Source == 0 || pose.Source == first)
                    {
                        pose.Source = first;
                        pose.Pending = false;
                        pose.Stopped = true;
                        pose.Velocity = Vector3.Zero;
                        SetDriveAudioState(sim, false, pose.Car, 0f, 0f, pose.HornCounter);
                    }
                    return;
                }
                if (pose.Stopped && pose.Source == first) return;
                uint sequence = (uint)(second >> 32);
                if (sequence == 0 || (pose.Source == first && pose.Sequence != 0 && !PlayerStateSequenceNewer(sequence, pose.Sequence))) return;
                if (pose.Source != first)
                {
                    pose.HasPosition = false; pose.Velocity = Vector3.Zero;
                    pose.RadioCode = pose.PendingRadioSource == first ? pose.PendingRadioCode : 0;
                    pose.PendingRadioSource = 0; pose.PendingRadioCode = 0;
                }
                pose.Source = first; pose.Sequence = sequence; pose.X = (uint)second; pose.Pending = true; pose.Stopped = false;
                return;
            }
            if (!pose.Pending || pose.Stopped) return;
            pose.Pending = false;
            uint y = (uint)first, z = (uint)(first >> 32), fx = (uint)second, fz = (uint)(second >> 32);
            uint x = pose.X;
            Vector3 position = new Vector3(*(float*)&x, *(float*)&y, *(float*)&z);
            Vector3 forward = new Vector3(*(float*)&fx, 0f, *(float*)&fz);
            if (!PlayerStateVectorsValid(position, forward)) return;
            float length = forward.Length();
            int presentation = (int)Math.Round((length - 1.1f) * 2048f);
            pose.WheelAngle = presentation >= 0 && presentation < 512 ?
                ((presentation >> 4) - 16) / 28f : 0f;
            pose.EngineLoad = presentation >= 0 && presentation < 512 ? (presentation & 15) / 15f : 0f;
            forward = forward * (1f / length);
            DateTime now = DateTime.UtcNow;
            float elapsed = (float)(now - pose.ReceivedAt).TotalSeconds;
            Vector3 velocity = Vector3.Zero;
            if (pose.HasPosition && elapsed > 0.03f && elapsed < 2f)
            {
                float dx = position.x - pose.Position.x, dz = position.z - pose.Position.z;
                float distanceSquared = dx * dx + dz * dz;
                if (distanceSquared < 400f)
                {
                    velocity = new Vector3(dx / elapsed, 0f, dz / elapsed);
                    float speedSquared = velocity.x * velocity.x + velocity.z * velocity.z;
                    if (speedSquared > 900f)
                    { float scale = 30f / (float)Math.Sqrt(speedSquared); velocity = new Vector3(velocity.x * scale, 0f, velocity.z * scale); }
                }
            }
            pose.Position = position; pose.Forward = forward; pose.Velocity = velocity; pose.ReceivedAt = now; pose.HasPosition = true;
        }

        private static void ReceiveDriveHorn(ulong sim, ulong source, ulong counter)
        {
            DrivePose pose;
            if (sDrivePoses.TryGetValue(sim, out pose) && pose.Source == source && !pose.Stopped &&
                pose.Car != null && !pose.Car.HasBeenDestroyed)
            {
                pose.HornCounter = (uint)counter;
                SetDriveAudioState(sim, true, pose.Car, 0f, 0f, pose.HornCounter);
            }
        }

        private static void ReceiveDriveImpact(ulong sim, ulong source, ulong impact)
        {
            DrivePose pose;
            if (sDrivePoses.TryGetValue(sim, out pose) && pose.Source == source && !pose.Stopped &&
                pose.Car != null && !pose.Car.HasBeenDestroyed)
            {
                pose.ImpactCounter = (uint)(impact >> 32);
                pose.ImpactStrength = Math.Max(0f, Math.Min(1f, (uint)impact / 15000f));
                SetDriveAudioState(sim, true, pose.Car, 0f, 0f, pose.HornCounter, false,
                    pose.ImpactCounter, pose.ImpactStrength);
            }
        }

        private static void ApplyDriveCarImpact(ulong sourceDriver, ulong targetDriver,
            Vector3 normal, float impulse, uint counter, float sourceYawRate, float targetYawRate)
        {
            if (sourceDriver == targetDriver || counter == 0 || impulse <= 0f || impulse > 30f) return;
            float length = normal.x * normal.x + normal.z * normal.z;
            if (length < 0.5f || length > 1.5f) return;
            float scale = impulse / (float)Math.Sqrt(length);
            Vector3 delta = new Vector3(normal.x * scale, 0f, normal.z * scale);
            ulong localDriver = PlayerNetworkBase + (ulong)sPlayerSlot;
            if (localDriver == sourceDriver || localDriver == targetDriver)
            {
                DrivePose localPose;
                if (sDrivePoses.TryGetValue(localDriver, out localPose) && !localPose.Stopped &&
                    localPose.Car != null && !localPose.Car.HasBeenDestroyed)
                {
                    DriveContactMotion prior;
                    sDriveContactVelocity.TryGetValue(localDriver, out prior);
                    float sign = localDriver == sourceDriver ? -1f : 1f;
                    Vector3 applied = new Vector3(delta.x * sign, 0f, delta.z * sign);
                    prior.Velocity += applied;
                    prior.YawRate += localDriver == sourceDriver ? sourceYawRate : targetYawRate;
                    sDriveContactVelocity[localDriver] = prior;
                }
            }
            DrivePose pose;
            if (sDrivePoses.TryGetValue(sourceDriver, out pose) && pose.Car != null && !pose.Car.HasBeenDestroyed)
            { pose.ImpactCounter++; pose.ImpactStrength = Math.Min(1f, impulse / 8f); }
            if (sDrivePoses.TryGetValue(targetDriver, out pose) && pose.Car != null && !pose.Car.HasBeenDestroyed)
            { pose.ImpactCounter++; pose.ImpactStrength = Math.Min(1f, impulse / 8f); }
            Log("manual drive car impact accepted source=" + sourceDriver + " target=" + targetDriver +
                " counter=" + counter + " impulse=" + impulse + " normal=" + normal +
                " sourceYawRate=" + sourceYawRate + " targetYawRate=" + targetYawRate);
        }

        private static void ReceiveDriveRadio(ulong sim, ulong source, ulong station)
        {
            DrivePose pose;
            if (station > UInt32.MaxValue) return;
            if (!sDrivePoses.TryGetValue(sim, out pose))
            { pose = new DrivePose(); sDrivePoses[sim] = pose; }
            if (pose.Source != 0 && pose.Source != source)
            {
                // The station control frame can overtake the coalesced first pose.
                pose.PendingRadioSource = source;
                pose.PendingRadioCode = (uint)station;
                return;
            }
            if (pose.Stopped && pose.Source == source) return;
            pose.Source = source;
            pose.RadioCode = (uint)station;
        }

        private static void ReceiveDriveRideRequest(ulong passenger, ulong source, ulong driver)
        {
            RideRequest request;
            if (driver == 0)
            {
                if (sRideRequests.TryGetValue(passenger, out request) && request.Source == source)
                {
                    request.Decision = 2;
                    SimDescription description = FindNetworkSim(request.Driver);
                    if (description != null && IsLocalPlayerSim(description)) SetDriveRideBanner(0, 0);
                }
                return;
            }
            if (driver <= PlayerNetworkBase || driver > PlayerNetworkBase + 2) return;
            if (!sRideRequests.TryGetValue(passenger, out request) || request.Source != source)
                sRideRequests[passenger] = new RideRequest { Passenger = passenger, Driver = driver, Source = source, Created = DateTime.UtcNow };
        }

        private static void ReceiveDriveRideResponse(ulong driver, ulong source, ulong decision)
        {
            if (decision != 1 && decision != 2) return;
            DrivePose pose;
            if (!sDrivePoses.TryGetValue(driver, out pose) || pose.Source != source) return;
            foreach (RideRequest request in sRideRequests.Values)
                if (request.Driver == driver && request.Decision == 0)
                {
                    request.Decision = (int)decision;
                    SimDescription driverDescription = FindNetworkSim(driver);
                    if (driverDescription != null && IsLocalPlayerSim(driverDescription))
                        SetDriveRideBanner(decision == 1 ? 6U : 7U, request.Passenger);
                    if (decision == 2)
                    {
                        SimDescription passengerDescription = FindNetworkSim(request.Passenger);
                        if (passengerDescription != null && IsLocalPlayerSim(passengerDescription))
                            SetDriveRideBanner(8U, driver);
                    }
                    Log("manual drive ride server decision=" + decision + " passenger=" + request.Passenger);
                }
        }

        private static void ReceiveDriveRideExit(ulong passenger, ulong source)
        {
            RideRequest request;
            if (sRideRequests.TryGetValue(passenger, out request) && request.Source == source) request.Decision = 3;
        }

        private static RideRequest PendingRideForDriver(ulong driver)
        {
            foreach (RideRequest request in sRideRequests.Values)
                if (request.Driver == driver && request.Decision == 0)
                {
                    if ((DateTime.UtcNow - request.Created).TotalSeconds >= 30 ||
                        IsWireActionStopped(request.Passenger, request.Source))
                    { request.Decision = 2; continue; }
                    return request;
                }
            return null;
        }

        private static bool CanMeetCar(Sim passenger, CarOwnable car)
        {
            if (passenger == null || car == null || !car.InWorld || car.InInventory) return false;
            Vector3 a = passenger.Position, p = car.Position;
            float dx = a.x - p.x, dz = a.z - p.z;
            return DriveParkPoseValid(p, car.ForwardVector) && dx * dx + dz * dz <= 225f;
        }

        public sealed class ManualDrive : Interaction<Sim, Sim>
        {
            public static readonly InteractionDefinition Singleton = new Definition();

            protected override bool Run()
            { return Drive(this, Actor, Target, null); }

            internal static bool Drive(InteractionInstance command, Sim Actor, Sim Target, CarOwnable requestedCar)
            {
                if (!PlayerModeEnabled || MultiplayerSessionFailed || Actor == null ||
                    (requestedCar == null && Actor != Target))
                { Log("manual drive rejected before run actor=" + (Actor == null ? "null" : Actor.ObjectId.ToString()) + " target=" + (Target == null ? "null" : Target.ObjectId.ToString())); return false; }
                ulong sim = NetworkSimId(Actor.SimDescription);
                WireAction action = MatchWireMember(Actor, command);
                ulong source = action == null ? WireInteractionSourceId(command) : action.Id;
                bool owner = IsLocalPlayerSim(Actor.SimDescription);
                CarOwnable car = requestedCar;
                ObjectSound radio = null;
                bool cameraControlled = false;
                bool cameraFollow = false, cameraKeyDown = false;
                bool wheelsUpdated = false;
                bool success = false;
                bool exitStarted = false;
                bool reusedCar = car != null;
                try
                {
                    if (car != null && (car.HasBeenDestroyed || DriveCarHasOccupant(car)))
                        throw new InvalidOperationException("selected car is no longer available");
                    if (car == null && sParkedCars.TryGetValue(sim, out car))
                    {
                        if (car == null || car.HasBeenDestroyed)
                            throw new InvalidOperationException("parked car is no longer available");
                        reusedCar = true;
                    }
                    if (car == null && sDriveCars.TryGetValue(sim, out car))
                    {
                        if (car == null || car.HasBeenDestroyed)
                            throw new InvalidOperationException("previous car is no longer available");
                        reusedCar = true;
                    }
                    if (car == null)
                    {
                        car = CreateManualDriveCar(sim, source);
                        car.DestroyOnRelease = false;
                        Vector3 p = Actor.Position, f = Actor.ForwardVector;
                        if (owner)
                        {
                            if (!TryFindDriveSpawn(car, Actor, out p))
                            {
                                car.Destroy();
                                car = null;
                                throw new InvalidOperationException("No free car spawn near Sim");
                            }
                        }
                        else
                        {
                            float x = p.x + f.x * 3f, z = p.z + f.z * 3f;
                            p = new Vector3(x, World.GetTerrainHeight(x, z), z);
                        }
                        SetLocalTrialSpawn(sim, ref p, ref f);
                        car.PlaceAt(p, f, Actor);
                        TryApplyManualDriveCatalogPreset(car, sim, source);
                        RememberDriveParkPose(sim, car);
                        if (owner)
                        {
                            Vector3 placed = car.Position;
                            float dx = placed.x - p.x, dz = placed.z - p.z;
                            if (dx * dx + dz * dz > 0.01f)
                                Log("manual drive spawn moved by PlaceAt requested=" + p + " actual=" + placed);
                        }
                        sDriveCars[sim] = car;
                        sParkedCars[sim] = car;
                        ProtectManualDriveCarFromInventory(sim, car);
                        InstallManualDriveCarMenu(sim, car);
                    }
                    else Log("manual drive reusing parked car sim=" + sim);
                    ProtectManualDriveCarFromInventory(sim, car);
                    if (DriveCarHasOccupant(car))
                        throw new InvalidOperationException("selected car still has an occupant");
                    if (!ReleaseDriveParkingSpace(car))
                        throw new InvalidOperationException("parked car could not be released from its parking space");
                    PlaceLocalCameraTrialCar(sim, car);
                    Vector3 parkedPosition, parkedForward;
                    if (!TryDriveParkPose(sim, car, out parkedPosition, out parkedForward) ||
                        (reusedCar && !RestoreDriveParkedCar(sim, car, Actor, parkedPosition, parkedForward)))
                        throw new InvalidOperationException("parked car has no valid world position");
                    RememberDriveParkPose(sim, car);
                    car.PutInDriver(Actor);
                    if (car.Driver != Actor || !(Actor.Posture is SittingInVehicle))
                        throw new InvalidOperationException("Sim did not enter driver's seat");
                    if (!DriveParkPoseValid(car.Position, car.ForwardVector) || car.InInventory || !car.InWorld)
                        throw new InvalidOperationException("car left world during driver entry");
                    sParkedCars.Remove(sim);
                    Log("manual drive driver entered sim=" + sim + " owner=" + owner + " source=" + source + " " + DriveCarSeatState(car));
                    car.IdleAudio(false);
                    string[] stations = CarRadioStations();
                    int stationIndex = 0;
                    for (int i = 0; i < stations.Length; ++i)
                        if (stations[i].EndsWith(":Pop", StringComparison.OrdinalIgnoreCase)) { stationIndex = i; break; }
                    if (owner && stations.Length > 0)
                    {
                        radio = StartCarRadio(car, stations[stationIndex]);
                        if (radio != null) ShowCarRadioBanner(stations[stationIndex]);
                    }
                    if (owner)
                    {
                        SetDriveCameraKeys(true);
                        try
                        {
                            StartPlayerDriveView(car, false, ref cameraFollow);
                            cameraControlled = true;
                        }
                        catch (Exception error) { Log("manual drive camera setup failed " + error.GetType().Name + " " + error.Message); }
                    }
                    DrivePose pose;
                    if (!sDrivePoses.TryGetValue(sim, out pose))
                    { pose = new DrivePose(); sDrivePoses[sim] = pose; }
                    if (pose.Source != source)
                    {
                        pose.Stopped = false;
                        if (!owner) pose.RadioCode = pose.PendingRadioSource == source ? pose.PendingRadioCode : 0U;
                        pose.PendingRadioSource = 0; pose.PendingRadioCode = 0;
                    }
                    pose.Source = source; pose.CarSource = source; pose.Car = car;
                    sDriveContactVelocity.Remove(sim);
                    pose.HornCounter = 0;
                    if (owner) pose.RadioCode = radio != null ? DriveStationCode(stations[stationIndex]) : 0U;
                    uint playingRadioCode = owner ? pose.RadioCode : 0U;
                    DateTime lastRadioGainUpdate = DateTime.MinValue;
                    bool radioGainKnown = false, radioAudible = false;
                    UpdateCarRadioGain(radio, car, sim, source, owner, ref lastRadioGainUpdate,
                        ref radioGainKnown, ref radioAudible);
                    DateTime last = DateTime.UtcNow, lastSend = last, lastApply = last;
                    DateTime lastVisualDiagnostic = last;
                    float ownerMotionTime = 0f;
                    Vector3 lastSentPosition = car.Position, lastSentForward = car.ForwardVector;
                    Vector3 lastVisualPosition = car.Position;
                    float maxUnexpectedCarMotion = 0f, maxLoopDt = 0f;
                    int visualUpdates = 0;
                    DriveScreenDiagnostic screenDiagnostic = new DriveScreenDiagnostic();
                    DateTime lastCameraFollowCheck = DateTime.MinValue;
                    int cameraFollowRepairs = 0, cameraFollowErrors = 0;
                    ulong lastUnexpectedFollow = 0;
                    bool sentMotion = false;
                    bool wheelAnimationAvailable = true;
                    DateTime lastWheelUpdate = DateTime.MinValue;
                    if (owner)
                    {
                        PublishDrivePose(sim, source, car, false);
                        PublishShared(DriveRadio, sim, source, pose.RadioCode);
                    }
                    float speed = 0f, steering = 0f, throttle = 0f;
                    float previousSuspensionSpeed = 0f, suspensionPitch = 0f, suspensionRoll = 0f, impactAge = 1f;
                    float visualSteer = 0f, motionYaw = 0f, engineLoad = 0f, tireSlip = 0f;
                    float sentSteer = 0f, sentLoad = 0f;
                    Vector3 previousHeading = Vector3.Zero;
                    uint suspensionImpact = pose.ImpactCounter;
                    Vector3 shoveVelocity = Vector3.Zero;
                    float impactYawRate = 0f;
                    Vector3 physicsPosition = car.Position, physicsForward = car.ForwardVector;
                    bool hornDown = false;
                    bool nextStationDown = false, radioToggleDown = false;
                    bool acceptRideDown = false, declineRideDown = false;
                    DateTime lastRidePrompt = DateTime.MinValue;
                    SetDriveAudioState(sim, true, car, 0f, 0f, pose.HornCounter, radio != null);
                    DateTime lastCollisionLog = DateTime.MinValue;
                    DateTime lastImpact = DateTime.MinValue;
                    DateTime lastSolidBounce = DateTime.MinValue;
                    DateTime lastCarContact = DateTime.MinValue;
                    DateTime lastGradeSample = DateTime.MinValue;
                    float longitudinalGrade = 0f;
                    DateTime lastLedgeSample = DateTime.MinValue;
                    float ledgeDistance = 0f, ledgeDirectionX = 0f, ledgeDirectionZ = 0f;
                    bool ledgeDetected = false;
                    DriveTerrainBlock ledgeReason = DriveTerrainBlock.None;
                    ulong lastCarTarget = 0;
                    ObjectGuid[] ignoredForPlacement = new ObjectGuid[] { Actor.ObjectId };
                    TestObjectPlacementBooleans placementOptions = TestObjectPlacementBooleans.TemporaryPlacement |
                        TestObjectPlacementBooleans.AllowOffLot | TestObjectPlacementBooleans.AllowOnSlopes;
                    WireAction runningAction = action ?? GetWireAction(sim, source);
                    while (!command.Cancelled && !MultiplayerSessionFailed && !IsWireActionStopped(sim, source) &&
                        !pose.Stopped && (owner || !runningAction.OwnerCompleted))
                    {
                        DateTime now = DateTime.UtcNow;
                        float dt = (float)(now - last).TotalSeconds;
                        last = now;
                        // Read the pose that survived the previous simulator step before writing the next one.
                        screenDiagnostic.Sample(car, Actor, now, owner && cameraControlled);
                        float visualDt = dt;
                        if (car != null && !car.HasBeenDestroyed)
                        {
                            Vector3 observed = car.Position;
                            float ox = observed.x - lastVisualPosition.x, oz = observed.z - lastVisualPosition.z;
                            maxUnexpectedCarMotion = Math.Max(maxUnexpectedCarMotion, (float)Math.Sqrt(ox * ox + oz * oz));
                            maxLoopDt = Math.Max(maxLoopDt, visualDt);
                        }
                        if (owner && dt > 0f && dt < 0.25f) ownerMotionTime += dt;
                        else if (owner && dt >= 0.25f) ownerMotionTime = 0f;
                        if (owner && ownerMotionTime > 0f)
                        {
                            dt = ownerMotionTime;
                            ownerMotionTime = 0f;
                            uint keys = ReadDriveKeys();
                            SetLocalTrialInput(sim, ref keys);
                            if (cameraControlled) HandleDriveCameraKey(car, keys, ref cameraKeyDown, ref cameraFollow);
                            bool accelerate = (keys & 1) != 0, brake = (keys & 2) != 0;
                            float turn = ((keys & 4) != 0 ? 1f : 0f) - ((keys & 8) != 0 ? 1f : 0f);
                            if ((keys & 16) != 0) break;
                            bool hornPressed = (keys & 32) != 0;
                            if (hornPressed && !hornDown)
                            {
                                pose.HornCounter++;
                                PublishShared(DriveHorn, sim, source, pose.HornCounter);
                            }
                            hornDown = hornPressed;
                            bool nextStationPressed = (keys & 64) != 0, radioTogglePressed = (keys & 128) != 0;
                            if (nextStationPressed && !nextStationDown && stations.Length > 0)
                            {
                                if (radio != null) { radio.Stop(); radio.Dispose(); radio = null; }
                                stationIndex = (stationIndex + 1) % stations.Length;
                                radio = StartCarRadio(car, stations[stationIndex]);
                                if (radio != null) ShowCarRadioBanner(stations[stationIndex]);
                                radioGainKnown = false;
                                pose.RadioCode = radio != null ? DriveStationCode(stations[stationIndex]) : 0U;
                                PublishShared(DriveRadio, sim, source, pose.RadioCode);
                            }
                            if (radioTogglePressed && !radioToggleDown && stations.Length > 0)
                            {
                                if (radio != null) { radio.Stop(); radio.Dispose(); radio = null; SetDriveRadioBanner(ModText("Drive.RadioOff")); }
                                else
                                {
                                    radio = StartCarRadio(car, stations[stationIndex]);
                                    if (radio != null) ShowCarRadioBanner(stations[stationIndex]);
                                }
                                radioGainKnown = false;
                                pose.RadioCode = radio != null ? DriveStationCode(stations[stationIndex]) : 0U;
                                PublishShared(DriveRadio, sim, source, pose.RadioCode);
                            }
                            nextStationDown = nextStationPressed;
                            radioToggleDown = radioTogglePressed;
                            RideRequest rideRequest = PendingRideForDriver(sim);
                            bool acceptRidePressed = (keys & 256) != 0, declineRidePressed = (keys & 512) != 0;
                            if (rideRequest != null)
                            {
                                if ((now - lastRidePrompt).TotalSeconds >= 3)
                                {
                                    SetDriveRideBanner((now - rideRequest.LastResponseAttempt).TotalSeconds < 2 ?
                                        3U : Math.Abs(speed) <= 0.5f ? 1U : 2U, rideRequest.Passenger);
                                    lastRidePrompt = now;
                                }
                                if ((acceptRidePressed && !acceptRideDown) || (declineRidePressed && !declineRideDown))
                                {
                                    SimDescription requester = FindNetworkSim(rideRequest.Passenger);
                                    if ((now - rideRequest.LastResponseAttempt).TotalSeconds < 2)
                                        SetDriveRideBanner(3U, rideRequest.Passenger);
                                    else if (!declineRidePressed && !CanMeetCar(requester == null ? null : requester.CreatedSim, car))
                                        SetDriveRideBanner(4U, rideRequest.Passenger);
                                    else if (declineRidePressed || Math.Abs(speed) <= 0.5f)
                                    {
                                        int decision = declineRidePressed ? 2 : 1;
                                        if (PublishShared(DriveRideResponse, sim, source, (ulong)decision))
                                        {
                                            rideRequest.LastResponseAttempt = now;
                                            SetDriveRideBanner(3U, rideRequest.Passenger);
                                            Log("manual drive ride decision sent=" + decision + " passenger=" + rideRequest.Passenger);
                                        }
                                    }
                                    else SetDriveRideBanner(5U, rideRequest.Passenger);
                                }
                            }
                            acceptRideDown = acceptRidePressed;
                            declineRideDown = declineRidePressed;
                            DriveContactMotion contactMotion;
                            if (sDriveContactVelocity.TryGetValue(sim, out contactMotion))
                            {
                                sDriveContactVelocity.Remove(sim);
                                Vector3 contactDelta = contactMotion.Velocity;
                                impactYawRate = Math.Max(-1.1f, Math.Min(1.1f, impactYawRate + contactMotion.YawRate));
                                float longitudinal = contactDelta.x * physicsForward.x +
                                    contactDelta.z * physicsForward.z;
                                speed = Math.Max(-5f, Math.Min(15f, speed + longitudinal));
                                shoveVelocity = new Vector3(shoveVelocity.x + contactDelta.x - physicsForward.x * longitudinal,
                                    0f, shoveVelocity.z + contactDelta.z - physicsForward.z * longitudinal);
                                float shoveSize = (float)Math.Sqrt(shoveVelocity.x * shoveVelocity.x +
                                    shoveVelocity.z * shoveVelocity.z);
                                if (shoveSize > 12f)
                                    shoveVelocity = new Vector3(shoveVelocity.x * 12f / shoveSize, 0f,
                                        shoveVelocity.z * 12f / shoveSize);
                            }
                            throttle = accelerate && !brake && speed >= 0f ? 1f : 0f;
                            if ((Math.Abs(speed) > 0.05f || accelerate != brake) &&
                                (now - lastGradeSample).TotalMilliseconds >= 100)
                            {
                                lastGradeSample = now;
                                try
                                {
                                    float length = (float)Math.Sqrt(physicsForward.x * physicsForward.x +
                                        physicsForward.z * physicsForward.z);
                                    if (length >= 0.5f)
                                    {
                                        float fx = physicsForward.x * 1.45f / length;
                                        float fz = physicsForward.z * 1.45f / length;
                                        float front = World.GetTerrainHeight(physicsPosition.x + fx, physicsPosition.z + fz);
                                        float rear = World.GetTerrainHeight(physicsPosition.x - fx, physicsPosition.z - fz);
                                        longitudinalGrade = DriveTerrainGeometry.LongitudinalGrade(front, rear);
                                    }
                                    else longitudinalGrade = 0f;
                                }
                                catch (Exception error)
                                {
                                    longitudinalGrade = 0f;
                                    if ((now - lastCollisionLog).TotalSeconds >= 3)
                                    {
                                        Log("manual drive grade query failed " + error.GetType().Name + " " + error.Message);
                                        lastCollisionLog = now;
                                    }
                                }
                            }
                            speed = DriveTerrainGeometry.AdvanceSpeed(speed, dt, accelerate, brake, longitudinalGrade);
                            float travelX = physicsForward.x * speed + shoveVelocity.x;
                            float travelZ = physicsForward.z * speed + shoveVelocity.z;
                            float travelSpeed = (float)Math.Sqrt(travelX * travelX + travelZ * travelZ);
                            float bodyExtent = DriveTerrainGeometry.BodyExtent(physicsForward.x,
                                physicsForward.z, travelX, travelZ);
                            if (travelSpeed > 0.01f)
                            {
                                float travelDirectionX = travelX / travelSpeed;
                                float travelDirectionZ = travelZ / travelSpeed;
                                bool directionChanged = travelDirectionX * ledgeDirectionX +
                                    travelDirectionZ * ledgeDirectionZ < 0.97f;
                                if ((now - lastLedgeSample).TotalMilliseconds >= 100 || directionChanged)
                                {
                                    float horizon = Math.Min(24f, Math.Max(7.5f,
                                        travelSpeed * travelSpeed / 16f + travelSpeed * 0.12f +
                                        bodyExtent + 4f));
                                    bool previouslyDetected = ledgeDetected;
                                    ledgeDetected = DriveTerrainHazardAhead(physicsPosition, physicsForward,
                                        travelX, travelZ, horizon, out ledgeDistance, out ledgeReason);
                                    if (ledgeDetected && !previouslyDetected)
                                        Log("manual drive terrain hazard ahead reason=" + ledgeReason +
                                            " distance=" + ledgeDistance +
                                            " speed=" + travelSpeed + " direction=" +
                                            travelDirectionX + "," + travelDirectionZ);
                                    ledgeDirectionX = travelDirectionX;
                                    ledgeDirectionZ = travelDirectionZ;
                                    lastLedgeSample = now;
                                }
                                else if (ledgeDetected)
                                    ledgeDistance = Math.Max(0f, ledgeDistance - travelSpeed * dt);
                                if (ledgeDetected)
                                {
                                    float safeSpeed = DriveTerrainGeometry.SafeApproachSpeed(
                                        ledgeDistance, bodyExtent);
                                    if (safeSpeed < travelSpeed)
                                    {
                                        float scale = safeSpeed / travelSpeed;
                                        speed *= scale;
                                        shoveVelocity = new Vector3(shoveVelocity.x * scale, 0f,
                                            shoveVelocity.z * scale);
                                        throttle = 0f;
                                    }
                                }
                            }
                            else ledgeDetected = false;
                            float steerRate = turn == 0f ? 5f : Math.Abs(speed) > 8f ? 2.8f : 4.5f;
                            steering += (turn - steering) * (1f - (float)Math.Exp(-dt * steerRate));
                            float absoluteSpeed = Math.Abs(speed);
                            if (absoluteSpeed > 0f && Math.Abs(steering) > 0.01f)
                                speed *= Math.Max(0f, 1f - Math.Abs(steering) * Math.Min(0.18f, absoluteSpeed * 0.01f) * dt);
                            Vector3 forward = physicsForward;
                            float wheelAngle = 0.52f / (1f + absoluteSpeed * absoluteSpeed * 0.009f);
                            visualSteer = steering * wheelAngle;
                            float turnRate = absoluteSpeed < 1f ? 0f :
                                Math.Min(0.72f, absoluteSpeed / 3.2f * (float)Math.Tan(wheelAngle));
                            motionYaw = steering * turnRate * (speed < 0f ? -1f : 1f);
                            float angle = dt * (motionYaw + impactYawRate);
                            impactYawRate *= (float)Math.Exp(-4f * dt);
                            if (Math.Abs(impactYawRate) < 0.01f) impactYawRate = 0f;
                            float distance = speed * dt;
                            float shoveDistance = (float)Math.Sqrt(shoveVelocity.x * shoveVelocity.x +
                                shoveVelocity.z * shoveVelocity.z) * dt;
                            if (Math.Abs(distance) + shoveDistance > 0.001f || Math.Abs(angle) > 0.0005f)
                            {
                                Sim[] passengersForPlacement = car.Passengers;
                                int otherCarCount = 0;
                                foreach (CarOwnable other in sDriveCars.Values)
                                    if (other != null && other != car && !other.HasBeenDestroyed && other.InWorld)
                                    {
                                        otherCarCount += 1 + (other.Driver == null ? 0 : 1);
                                        foreach (Sim passenger in other.Passengers)
                                            if (passenger != null) otherCarCount++;
                                    }
                                int ignoredCount = passengersForPlacement.Length + 1 + otherCarCount;
                                if (ignoredForPlacement.Length != ignoredCount)
                                    ignoredForPlacement = new ObjectGuid[ignoredCount];
                                ignoredForPlacement[0] = Actor.ObjectId;
                                for (int i = 0; i < passengersForPlacement.Length; ++i)
                                    ignoredForPlacement[i + 1] = passengersForPlacement[i].ObjectId;
                                int ignoredIndex = passengersForPlacement.Length + 1;
                                foreach (CarOwnable other in sDriveCars.Values)
                                {
                                    if (other != null && other != car && !other.HasBeenDestroyed && other.InWorld)
                                    {
                                        ignoredForPlacement[ignoredIndex++] = other.ObjectId;
                                        if (other.Driver != null) ignoredForPlacement[ignoredIndex++] = other.Driver.ObjectId;
                                        foreach (Sim passenger in other.Passengers)
                                            if (passenger != null) ignoredForPlacement[ignoredIndex++] = passenger.ObjectId;
                                    }
                                }
                                int steps = Math.Max(1, (int)Math.Ceiling((Math.Abs(distance) + shoveDistance) / 0.5f));
                                float stepAngle = angle / steps, stepDistance = distance / steps;
                                float stepShoveX = shoveVelocity.x * dt / steps, stepShoveZ = shoveVelocity.z * dt / steps;
                                float sine = (float)Math.Sin(stepAngle), cosine = (float)Math.Cos(stepAngle);
                                Vector3 current = physicsPosition;
                                bool advanced = false;
                                for (int step = 0; step < steps; ++step)
                                {
                                    Vector3 rotated = new Vector3(forward.x * cosine + forward.z * sine, 0f,
                                        forward.z * cosine - forward.x * sine);
                                    float slipAngle = -motionYaw * Math.Max(0f, (absoluteSpeed - 7f) / 8f) * 0.16f;
                                    Vector3 travelHeading = TurnDriveHeading(rotated, slipAngle);
                                    float x = current.x + travelHeading.x * stepDistance + stepShoveX,
                                        z = current.z + travelHeading.z * stepDistance + stepShoveZ;
                                    Vector3 next = new Vector3(x, World.GetTerrainHeight(x, z), z);
                                    string blockReason = null;
                                    Vector2 worldNormal = new Vector2(0f, 0f);
                                    Vector2 worldContact = new Vector2(0f, 0f);
                                    ulong otherCarSim = 0; DrivePose otherCarPose = null;
                                    DriveContact2D carContact = new DriveContact2D();
                                    DriveTerrainBlock terrainReason = DriveTerrainBlock.None;
                                    if (!PlayerStateVectorsValid(next, rotated)) blockReason = "invalid-vector";
                                    else if (DriveBlockedByWater(next, rotated)) blockReason = "water";
                                    else if (DriveBlockedByTerrain(next, rotated, current, true, out terrainReason))
                                        blockReason = "terrain";
                                    else if (ledgeDetected && ledgeDistance - bodyExtent <= 3f &&
                                        DriveTerrainApproachTooClose(current, next, rotated, out terrainReason))
                                        blockReason = "terrain-approach";
                                    else
                                    {
                                        if (FindDriveCarContact(car, next, rotated,
                                            out otherCarSim, out otherCarPose, out carContact))
                                        {
                                            ulong currentCarSim; DrivePose currentCarPose; DriveContact2D currentContact;
                                            if (!FindDriveCarContact(car, current, forward,
                                                out currentCarSim, out currentCarPose, out currentContact) ||
                                                currentCarSim != otherCarSim || carContact.Depth + 0.01f >= currentContact.Depth)
                                                blockReason = "car";
                                        }
                                        if (blockReason == null && DriveBlockedByWorldGeometry(car, current, next,
                                            forward, rotated, out worldNormal, out worldContact))
                                            blockReason = "world-object";
                                        if (blockReason == null && !TestDrivePlacement(car,
                                            placementOptions, ignoredForPlacement, next, rotated)) blockReason = "placement";
                                        if (blockReason == null && DriveBlockedByObject(car, Actor, next, rotated))
                                            blockReason = "object";
                                        if (blockReason == null && DriveBlockedByTree(next, rotated)) blockReason = "tree";
                                    }
                                    if (blockReason != null)
                                    {
                                        bool activeCarContact = blockReason == "car" && otherCarPose != null &&
                                            otherCarPose.Car == sDriveCars[otherCarSim] && !otherCarPose.Stopped &&
                                            otherCarPose.Source != 0 &&
                                            (now - otherCarPose.ReceivedAt).TotalSeconds < 1.5;
                                        float carImpulse = 0f;
                                        if (blockReason == "car")
                                        {
                                            DriveImpulse2D collision = DriveCollisionGeometry.ResolveEqualMass(carContact,
                                                rotated.x * speed + shoveVelocity.x, rotated.z * speed + shoveVelocity.z,
                                                activeCarContact ? otherCarPose.Velocity.x : 0f,
                                                activeCarContact ? otherCarPose.Velocity.z : 0f);
                                            float impulseX = collision.BVelocityX -
                                                (activeCarContact ? otherCarPose.Velocity.x : 0f);
                                            float impulseZ = collision.BVelocityZ -
                                                (activeCarContact ? otherCarPose.Velocity.z : 0f);
                                            carImpulse = (float)Math.Sqrt(impulseX * impulseX + impulseZ * impulseZ);
                                            CarOwnable struck = sDriveCars[otherCarSim];
                                            Vector3 struckAt = struck.Position, struckHeading = struck.ForwardVector;
                                            DriveBody2D body = new DriveBody2D(next.x, next.z, rotated.x, rotated.z, 0.95f, 2.05f);
                                            DriveBody2D otherBody = new DriveBody2D(struckAt.x, struckAt.z,
                                                struckHeading.x, struckHeading.z, 0.95f, 2.05f);
                                            bool canSend = carImpulse >= 0.2f && collision.Strength >= 0.15f &&
                                                (otherCarSim != lastCarTarget || (now - lastCarContact).TotalMilliseconds >=
                                                    (activeCarContact ? 600 : 230));
                                            float targetYaw = canSend ?
                                                DriveCollisionGeometry.ImpactYaw(otherBody, body, impulseX, impulseZ) : 0f;
                                            if (activeCarContact && canSend &&
                                                PublishDriveCarContact(sim, source, otherCarSim,
                                                    new Vector3(impulseX / carImpulse, 0f, impulseZ / carImpulse),
                                                    Math.Min(30f, carImpulse),
                                                    DriveCollisionGeometry.ImpactYaw(body, otherBody, -impulseX, -impulseZ), targetYaw))
                                            { lastCarTarget = otherCarSim; lastCarContact = now; }
                                            CarOwnable parkedTarget;
                                            DriveParkedPose parkedPose;
                                            if (!activeCarContact && canSend &&
                                                sParkedCars.TryGetValue(otherCarSim, out parkedTarget) &&
                                                sDriveCars[otherCarSim] == parkedTarget &&
                                                parkedTarget != null && !DriveCarHasOccupant(parkedTarget) &&
                                                sDriveParkedPoses.TryGetValue(otherCarSim, out parkedPose) &&
                                                parkedPose.Source != 0 &&
                                                PublishDriveParkedCarPush(sim, source, otherCarSim,
                                                    new Vector3(impulseX / carImpulse, 0f, impulseZ / carImpulse) *
                                                        Math.Min(0.49f, Math.Max(0.06f, carImpulse * 0.15f)), targetYaw))
                                            { lastCarTarget = otherCarSim; lastCarContact = now; }
                                            float correctionX = collision.ACorrectionX,
                                                correctionZ = collision.ACorrectionZ;
                                            float correctionLength = (float)Math.Sqrt(correctionX * correctionX +
                                                correctionZ * correctionZ);
                                            if (correctionLength > 0.001f)
                                            {
                                                float cx = current.x + correctionX, cz = current.z + correctionZ;
                                                Vector3 corrected = new Vector3(cx, World.GetTerrainHeight(cx, cz), cz);
                                                if (DriveParkPoseValid(corrected, forward) &&
                                                    !DriveBlockedByWater(corrected, forward) &&
                                                    !DriveBlockedByTerrain(corrected, forward, current, true, out terrainReason) &&
                                                    !DriveTerrainApproachTooClose(current, corrected, forward, out terrainReason) &&
                                                    TestDrivePlacement(car, placementOptions,
                                                        ignoredForPlacement, corrected, forward) &&
                                                    !DriveBlockedByObject(car, Actor, corrected, forward) &&
                                                    !DriveBlockedByWorldGeometry(car, current, corrected, forward, forward) &&
                                                    !DriveBlockedByTree(corrected, forward))
                                                { current = corrected; advanced = true; }
                                            }
                                        }
                                        bool solidObstacle = blockReason == "placement" || blockReason == "object" ||
                                            blockReason == "world-object" ||
                                            blockReason == "tree";
                                        float solidImpactSpeed = 0f;
                                        if (solidObstacle)
                                        {
                                            float dx = next.x - current.x, dz = next.z - current.z;
                                            bool slideX = false, slideZ = false;
                                            Vector3 alongX = current, alongZ = current;
                                            try
                                            {
                                                if (blockReason != "world-object" && Math.Abs(dx) > 0.001f)
                                                {
                                                    alongX = new Vector3(current.x + dx,
                                                        World.GetTerrainHeight(current.x + dx, current.z), current.z);
                                                    slideX = DriveSolidSlideValid(car, Actor, current, alongX,
                                                        rotated, ignoredForPlacement, placementOptions);
                                                }
                                                if (blockReason != "world-object" && Math.Abs(dz) > 0.001f)
                                                {
                                                    alongZ = new Vector3(current.x,
                                                        World.GetTerrainHeight(current.x, current.z + dz), current.z + dz);
                                                    slideZ = DriveSolidSlideValid(car, Actor, current, alongZ,
                                                        rotated, ignoredForPlacement, placementOptions);
                                                }
                                            }
                                            catch (Exception error)
                                            {
                                                slideX = slideZ = false;
                                                if ((now - lastCollisionLog).TotalSeconds >= 3)
                                                { Log("manual drive slide query failed " + error.GetType().Name); lastCollisionLog = now; }
                                            }
                                            float outwardX, outwardZ;
                                            if (slideX && (!slideZ || Math.Abs(dx) >= Math.Abs(dz)))
                                            {
                                                current = alongX; forward = rotated; advanced = true;
                                                outwardX = 0f; outwardZ = dz >= 0f ? -1f : 1f;
                                            }
                                            else if (slideZ)
                                            {
                                                current = alongZ; forward = rotated; advanced = true;
                                                outwardX = dx >= 0f ? -1f : 1f; outwardZ = 0f;
                                            }
                                            else if (blockReason == "world-object" &&
                                                worldNormal.x * worldNormal.x + worldNormal.y * worldNormal.y >= 0.25f)
                                            {
                                                outwardX = worldNormal.x; outwardZ = worldNormal.y;
                                            }
                                            else
                                            {
                                                outwardX = -dx; outwardZ = -dz;
                                            }
                                            DriveStaticResponse2D response = DriveCollisionGeometry.ResolveStaticObstacle(
                                                rotated.x * speed + shoveVelocity.x,
                                                rotated.z * speed + shoveVelocity.z,
                                                outwardX, outwardZ,
                                                (now - lastSolidBounce).TotalMilliseconds >= 700);
                                            solidImpactSpeed = response.ImpactSpeed;
                                            if (blockReason == "world-object" && solidImpactSpeed >= 3f &&
                                                (now - lastSolidBounce).TotalMilliseconds >= 700)
                                            {
                                                float armX = rotated.z * worldContact.x + rotated.x * worldContact.y;
                                                float armZ = -rotated.x * worldContact.x + rotated.z * worldContact.y;
                                                impactYawRate += Math.Max(-0.45f, Math.Min(0.45f,
                                                    (armZ * worldNormal.x - armX * worldNormal.y) * solidImpactSpeed * 0.045f));
                                            }
                                            if (solidImpactSpeed >= 3f &&
                                                (now - lastSolidBounce).TotalMilliseconds >= 700)
                                                lastSolidBounce = now;
                                            shoveVelocity = new Vector3(response.VelocityX, 0f, response.VelocityZ);
                                        }
                                        if ((blockReason == "car" || solidObstacle) &&
                                            (solidObstacle ? solidImpactSpeed : Math.Abs(speed)) >= 1.5f &&
                                            !activeCarContact &&
                                            (now - lastImpact).TotalMilliseconds >= 400)
                                        {
                                            pose.ImpactCounter++;
                                            float impactSpeed = solidObstacle ? solidImpactSpeed : Math.Abs(speed);
                                            pose.ImpactStrength = Math.Min(1f, impactSpeed / 15f);
                                            PublishShared(DriveImpact, sim, source,
                                                ((ulong)pose.ImpactCounter << 32) | (uint)Math.Min(15000f, impactSpeed * 1000f));
                                            lastImpact = now;
                                            Log("manual drive impact generated reason=" + blockReason +
                                                " speed=" + impactSpeed + " position=" + current +
                                                " hidden=" + World.ObjectGetHiddenFlags(car.ObjectId) +
                                                " car=" + car.ObjectId);
                                        }
                                        if ((now - lastCollisionLog).TotalSeconds >= 2)
                                        {
                                            string detail = blockReason == "water" ? DriveWaterDiagnostic(next, rotated) :
                                                blockReason == "placement" ? DrivePlacementDiagnostic(car, placementOptions,
                                                    ignoredForPlacement, next, rotated) :
                                                blockReason == "terrain" || blockReason == "terrain-approach" ?
                                                    "terrain=" + terrainReason : "";
                                            Log("manual drive blocked reason=" + blockReason + " keys=" + (keys & 15U) +
                                                " speed=" + speed + " current=" + current + " next=" + next +
                                                " forward=" + rotated + " target=" + otherCarSim +
                                                " impulse=" + carImpulse + " " + detail);
                                            lastCollisionLog = now;
                                        }
                                        if (blockReason != "car") speed = 0f;
                                        else if (!activeCarContact) speed = Math.Max(-2f, Math.Min(2f, speed));
                                        if (!solidObstacle) shoveVelocity = Vector3.Zero;
                                        break;
                                    }
                                    current = next; forward = rotated; advanced = true;
                                }
                                if (advanced) { physicsPosition = current; physicsForward = forward; }
                            }
                            float shoveDamping = Math.Max(0f, 1f - 3.5f * dt);
                            shoveVelocity = new Vector3(shoveVelocity.x * shoveDamping, 0f,
                                shoveVelocity.z * shoveDamping);
                            if (shoveVelocity.x * shoveVelocity.x + shoveVelocity.z * shoveVelocity.z < 0.01f)
                                shoveVelocity = Vector3.Zero;
                        }
                        if (visualDt > 0f && visualDt < 0.25f)
                        {
                            float longitudinal = owner ? speed :
                                pose.Velocity.x * pose.Forward.x + pose.Velocity.z * pose.Forward.z;
                            float acceleration = (longitudinal - previousSuspensionSpeed) / visualDt;
                            previousSuspensionSpeed = longitudinal;
                            if (!owner)
                            {
                                Vector3 heading = car.ForwardVector;
                                float yawStep = previousHeading.z * heading.x - previousHeading.x * heading.z;
                                motionYaw += (Math.Max(-0.72f, Math.Min(0.72f, yawStep / visualDt)) -
                                    motionYaw) * (1f - (float)Math.Exp(-6f * visualDt));
                                previousHeading = heading;
                                visualSteer = pose.WheelAngle;
                            }
                            float sideForce = longitudinal * motionYaw;
                            float rollTarget = Math.Max(-0.055f, Math.Min(0.055f, -sideForce * 0.008f));
                            suspensionRoll += (rollTarget - suspensionRoll) * (1f - (float)Math.Exp(-7f * visualDt));
                            float grade = longitudinal < 0f ? -longitudinalGrade : longitudinalGrade;
                            float loadTarget = owner ? Math.Max(0f, Math.Min(1f, throttle * (0.8f + grade * 1.8f))) :
                                pose.EngineLoad;
                            engineLoad += (loadTarget - engineLoad) * (1f - (float)Math.Exp(-4f * visualDt));
                            float slipTarget = Math.Abs(longitudinal) < 4f ? 0f :
                                Math.Max(0f, Math.Min(1f, (Math.Max(Math.Abs(sideForce), -acceleration) - 4.5f) / 5f));
                            tireSlip += (slipTarget - tireSlip) * (1f - (float)Math.Exp(-10f * visualDt));
                            float targetPitch = Math.Max(-0.067f, Math.Min(0.062f, acceleration * 0.010f));
                            suspensionPitch += (targetPitch - suspensionPitch) *
                                (1f - (float)Math.Exp(-8f * visualDt));
                            if (pose.ImpactCounter != suspensionImpact)
                            {
                                suspensionImpact = pose.ImpactCounter;
                                impactAge = 0f;
                            }
                            impactAge += visualDt;
                        }
                        float pitch = Math.Abs(suspensionPitch) >= 0.001f ? suspensionPitch : 0f;
                        float roll = Math.Abs(suspensionRoll) >= 0.001f ? suspensionRoll : 0f;
                        if (impactAge < 1f)
                        {
                            float strength = pose.ImpactStrength;
                            float travel = strength * (0.17f + 0.24f * strength * strength);
                            pitch -= travel *
                                (float)(Math.Sin(impactAge * 13f) * Math.Exp(-(5f - 1.5f * strength) * impactAge));
                        }
                        if (owner && visualDt > 0f && visualDt < 0.25f)
                        {
                            float blend = Math.Min(1f, visualDt * 12f);
                            Vector3 current = car.Position;
                            if (!QueueDriveScenePose(car, physicsPosition, physicsForward, pitch, roll))
                                ApplyDriveVisualPose(car, current, physicsPosition, physicsForward, blend, 0.000001f, pitch, roll);
                            lastVisualPosition = car.Position;
                            visualUpdates++;
                        }
                        if (!owner && pose.HasPosition && pose.Source == source && (now - lastApply).TotalMilliseconds >= 30)
                        {
                            float age = Math.Max(0f, Math.Min(0.2f, (float)(now - pose.ReceivedAt).TotalSeconds));
                            Vector3 desired = new Vector3(pose.Position.x + pose.Velocity.x * age, pose.Position.y,
                                pose.Position.z + pose.Velocity.z * age);
                            Vector3 current = car.Position;
                            float dx = desired.x - current.x, dz = desired.z - current.z;
                            float blend = dx * dx + dz * dz > 64f ? 1f : Math.Min(1f, (float)(now - lastApply).TotalSeconds * 12f);
                            if (!QueueDriveScenePose(car, desired, pose.Forward, pitch, roll))
                                ApplyDriveVisualPose(car, current, desired, pose.Forward, blend, 0.0001f, pitch, roll);
                            lastApply = now;
                            lastVisualPosition = car.Position;
                            visualUpdates++;
                        }
                        RememberDriveParkPose(sim, car);
                        if (owner && cameraControlled)
                            MaintainDriveCameraMode(car, cameraFollow, now, ref lastCameraFollowCheck,
                                ref cameraFollowRepairs, ref cameraFollowErrors, ref lastUnexpectedFollow);
                        bool afterImpact = owner && (now - lastImpact).TotalSeconds < 2;
                        if ((now - lastVisualDiagnostic).TotalMilliseconds >= (afterImpact ? 200 : 3000))
                        {
                            Log("manual drive visual diagnostic owner=" + owner + " externalMotion=" + maxUnexpectedCarMotion +
                                " inWorld=" + car.InWorld + " inInventory=" + car.InInventory +
                                " hidden=" + World.ObjectGetHiddenFlags(car.ObjectId) +
                                " bodyPosition=" + car.Position + " car=" + car.ObjectId +
                                " impact=" + pose.ImpactCounter + " afterImpact=" + afterImpact +
                                " maxLoopDt=" + maxLoopDt + " updates=" + visualUpdates +
                                " speed=" + speed + " throttle=" + throttle +
                                (owner ? " poseLag=" + (physicsPosition - car.Position).Length() +
                                    " headingDot=" + (physicsForward.x * car.ForwardVector.x + physicsForward.z * car.ForwardVector.z) : "") +
                                " passengers=" + car.Passengers.Length + screenDiagnostic.Summary() +
                                (cameraControlled ? " cameraMode=" + (cameraFollow ? "follow" : "free") +
                                    " cameraUiTicks=" + sDriveCameraUiSamples + " seatCamera=" + sDriveCameraUseSeatSlot +
                                    " cameraFollow=" + DriveCameraFollowId() +
                                    " followRepairs=" + cameraFollowRepairs + " followErrors=" + cameraFollowErrors +
                                    " previousFollow=" + lastUnexpectedFollow : ""));
                            maxUnexpectedCarMotion = 0f; maxLoopDt = 0f; visualUpdates = 0;
                            cameraFollowRepairs = cameraFollowErrors = 0;
                            lastVisualDiagnostic = now;
                        }
                        if (owner && (now - lastSend).TotalMilliseconds >= 100)
                        {
                            Vector3 currentPosition = car.Position, currentForward = car.ForwardVector;
                            float dx = currentPosition.x - lastSentPosition.x, dz = currentPosition.z - lastSentPosition.z;
                            float fx = currentForward.x - lastSentForward.x, fz = currentForward.z - lastSentForward.z;
                            bool moving = dx * dx + dz * dz > 0.0001f || fx * fx + fz * fz > 0.0001f;
                            if (moving || sentMotion || Math.Abs(visualSteer - sentSteer) >= 0.035f ||
                                Math.Abs(engineLoad - sentLoad) >= 0.06f || (now - lastSend).TotalMilliseconds >= 1000)
                            {
                                PublishDrivePose(sim, source, car, false, visualSteer, engineLoad);
                                sentSteer = visualSteer; sentLoad = engineLoad;
                                lastSentPosition = currentPosition; lastSentForward = currentForward;
                                lastSend = now; sentMotion = moving;
                            }
                        }
                        float audioSpeed = owner ? Math.Abs(speed) :
                            (float)Math.Sqrt(pose.Velocity.x * pose.Velocity.x + pose.Velocity.z * pose.Velocity.z);
                        if (wheelAnimationAvailable && (now - lastWheelUpdate).TotalMilliseconds >= 100)
                        {
                            float wheelSpeed = owner ? speed :
                                pose.Velocity.x * pose.Forward.x + pose.Velocity.z * pose.Forward.z;
                            try { SetDriveWheelRotation(car, wheelSpeed, visualSteer); wheelsUpdated = true; }
                            catch (Exception error)
                            {
                                wheelAnimationAvailable = false;
                                Log("manual drive wheel animation failed " + error.GetType().Name + " " + error.Message);
                            }
                            lastWheelUpdate = now;
                        }
                        if (!owner && pose.RadioCode != playingRadioCode)
                        {
                            if (radio != null) { radio.Stop(); radio.Dispose(); radio = null; }
                            playingRadioCode = pose.RadioCode;
                            radio = StartCarRadioByCode(car, playingRadioCode, stations);
                            radioGainKnown = false;
                        }
                        UpdateCarRadioGain(radio, car, sim, source, owner, ref lastRadioGainUpdate,
                            ref radioGainKnown, ref radioAudible);
                        SetDriveAudioState(sim, true, car, audioSpeed, engineLoad,
                            pose.HornCounter, radio != null,
                            pose.ImpactCounter, pose.ImpactStrength, tireSlip);
                        Simulator.Sleep(0);
                    }
                    if (owner) PublishDrivePose(sim, source, car, true);
                    success = !command.Cancelled && !MultiplayerSessionFailed;
                }
                catch (Exception error)
                {
                    Log("manual drive failed sim=" + sim + " " + error.GetType().Name + " " + error.Message);
                    if (owner) PublishDrivePose(sim, source, car, true);
                }
                finally
                {
                    if (wheelsUpdated && car != null && !car.HasBeenDestroyed) try
                    { SetDriveWheelRotation(car, 0f); }
                    catch (Exception error) { Log("manual drive wheel stop failed " + error.GetType().Name); }
                    if (radio != null) { radio.Stop(); radio.Dispose(); }
                    if (owner) SetDriveRadioBanner("");
                    SetDriveAudioState(sim, false, car, 0f, 0f, 0);
                    DrivePose pose;
                    if (sDrivePoses.TryGetValue(sim, out pose) && pose.Source == source) sDrivePoses.Remove(sim);
                    if (owner)
                    {
                        if (sCameraTrackedCar == car) sCameraTrackedCar = null;
                        ResetLocalCameraModes(null);
                        SetDriveCameraKeys(false);
                    }
                    if (action != null) action.DriveExitPending = true;
                    if (car != null && !car.HasBeenDestroyed) try
                    {
                        // If a forced reset unwinds Run before the code below, a fresh
                        // simulator task can still perform the yielding GetOut call.
                        Simulator.AddObject(new Sims3.Gameplay.OneShotFunctionTask(new Sims3.Gameplay.Function(delegate
                        {
                            if (exitStarted) return;
                            exitStarted = true;
                            try { FinishDriveExit(car, Actor, sim, source, owner, command.Cancelled, cameraControlled); }
                            finally
                            {
                                CompleteDriveExitGuard(action, car, Actor, sim, source, true);
                            }
                        })));
                    }
                    catch (Exception error)
                    { Log("manual drive deferred exit scheduling failed " + error.GetType().Name + " " + error.Message); }
                }
                // Vehicle.GetOut can yield. Keep it outside catch/finally blocks.
                if (!exitStarted)
                {
                    exitStarted = true;
                    try { FinishDriveExit(car, Actor, sim, source, owner, command.Cancelled, cameraControlled); }
                    finally
                    {
                        CompleteDriveExitGuard(action, car, Actor, sim, source, true);
                    }
                }
                return success;
            }

            private sealed class Definition : InteractionDefinition<Sim, Sim, ManualDrive>
            {
                protected override string GetInteractionName(Sim actor, Sim target, InteractionObjectPair iop) { return ModText("Drive.Start"); }
                protected override bool Test(Sim actor, Sim target, bool autonomous, ref GreyedOutTooltipCallback tooltip)
                { return PlayerModeEnabled && actor == target && actor.SimDescription != null &&
                    !autonomous && actor.Posture == actor.Standing; }
            }
        }

        public sealed class RideAlong : Interaction<Sim, Sim>
        {
            public static readonly InteractionDefinition Singleton = new Definition();

            protected override bool Run()
            { return Ride(this, Actor, Target, Target == null || Target.Posture == null ? null : Target.Posture.Container as CarOwnable); }

            internal static bool Ride(InteractionInstance command, Sim Actor, Sim Target, CarOwnable car)
            {
                if (Actor == null || Target == null || car == null || car.HasBeenDestroyed || car.Driver != Target ||
                    !DriveParkPoseValid(car.Position, car.ForwardVector) || car.InInventory || !car.InWorld ||
                    Actor.Posture != Actor.Standing || !DrivePassengerSeatAvailable(car))
                    return false;
                ulong passenger = NetworkSimId(Actor.SimDescription), driver = NetworkSimId(Target.SimDescription);
                WireAction action = MatchWireMember(Actor, command);
                ulong source = action == null ? WireInteractionSourceId(command) : action.Id;
                bool owner = IsLocalPlayerSim(Actor.SimDescription);
                RideRequest request;
                if (!sRideRequests.TryGetValue(passenger, out request) || request.Source != source)
                {
                    request = new RideRequest { Passenger = passenger, Driver = driver, Source = source, Created = DateTime.UtcNow };
                    sRideRequests[passenger] = request;
                }
                uint playingStation = 0;
                bool cameraControlled = false, accepted = false;
                bool cameraFollow = false, cameraKeyDown = false;
                bool success = false;
                bool exitStarted = false;
                try
                {
                    if (owner && !PublishShared(DriveRideRequest, passenger, source, driver))
                        throw new InvalidOperationException("ride request publication failed");
                    while (!command.Cancelled && !MultiplayerSessionFailed && !IsWireActionStopped(passenger, source) &&
                        request.Decision == 0 && car.Driver == Target)
                    {
                        if (owner && (DateTime.UtcNow - request.Created).TotalSeconds >= 30)
                        { request.Decision = 2; PublishShared(DriveRideRequest, passenger, source, 0); break; }
                        Simulator.Sleep(0);
                    }
                    if (request.Decision == 1 && !CanMeetCar(Actor, car))
                    {
                        Log("manual drive pickup out of range passenger=" + passenger + " driver=" + driver);
                        NotifyWireLifecycle(passenger, source, 3, Actor);
                        StopWireGroup(GetWireAction(passenger, source), 3);
                        request.Decision = 3;
                    }
                    if (request.Decision == 1 && !command.Cancelled && car.Driver == Target &&
                        DriveParkPoseValid(car.Position, car.ForwardVector) && !car.InInventory && car.InWorld &&
                        DrivePassengerSeatAvailable(car))
                    {
                        car.PutInPassenger(Actor);
                        if (!(Actor.Posture is SittingInVehicle) || Array.IndexOf(car.Passengers, Actor) < 0)
                            throw new InvalidOperationException("Sim did not enter passenger seat");
                        accepted = true;
                        Log("manual drive passenger entered driver=" + driver + " passenger=" + passenger +
                            " owner=" + owner + " source=" + source + " " + DriveCarSeatState(car));
                        if (owner)
                        {
                            SetDriveCameraKeys(true);
                            try
                            {
                                StartPlayerDriveView(car, true, ref cameraFollow);
                                cameraControlled = true;
                            }
                            catch (Exception error) { Log("manual drive passenger camera failed " + error.GetType().Name + " " + error.Message); }
                        }
                        string[] stations = owner ? CarRadioStations() : new string[0];
                        DriveScreenDiagnostic screenDiagnostic = new DriveScreenDiagnostic();
                        DateTime lastScreenDiagnostic = DateTime.UtcNow;
                        DateTime lastCameraFollowCheck = DateTime.MinValue;
                        int cameraFollowRepairs = 0, cameraFollowErrors = 0;
                        ulong lastUnexpectedFollow = 0;
                        while (!command.Cancelled && !MultiplayerSessionFailed && !IsWireActionStopped(passenger, source) &&
                            request.Decision == 1 && car.Driver == Target && Actor.Posture != null && Actor.Posture.Container == car)
                        {
                            if (owner)
                            {
                                uint keys = ReadDriveKeys();
                                if (cameraControlled) HandleDriveCameraKey(car, keys, ref cameraKeyDown, ref cameraFollow);
                                if ((keys & 16) != 0)
                                { request.Decision = 3; PublishShared(DriveRideExit, passenger, source, 0); break; }
                                DrivePose driverPose;
                                uint station = sDrivePoses.TryGetValue(driver, out driverPose) ? driverPose.RadioCode : 0U;
                                if (station != playingStation)
                                {
                                    playingStation = station;
                                    if (station != 0)
                                        foreach (string candidate in stations)
                                            if (DriveStationCode(candidate) == station)
                                            { ShowCarRadioBanner(candidate); break; }
                                    if (station == 0) SetDriveRadioBanner(ModText("Drive.RadioOff"));
                                }
                            }
                            DateTime now = DateTime.UtcNow;
                            if (owner && cameraControlled)
                                MaintainDriveCameraMode(car, cameraFollow, now, ref lastCameraFollowCheck,
                                    ref cameraFollowRepairs, ref cameraFollowErrors, ref lastUnexpectedFollow);
                            screenDiagnostic.Sample(car, Actor, now, owner && cameraControlled);
                            if ((now - lastScreenDiagnostic).TotalSeconds >= 3)
                            {
                                Log("manual drive passenger visual diagnostic owner=" + owner +
                                    screenDiagnostic.Summary() +
                                    (cameraControlled ? " cameraMode=" + (cameraFollow ? "follow" : "free") +
                                        " cameraFollow=" + DriveCameraFollowId() +
                                        " followRepairs=" + cameraFollowRepairs + " followErrors=" + cameraFollowErrors +
                                        " previousFollow=" + lastUnexpectedFollow : ""));
                                cameraFollowRepairs = cameraFollowErrors = 0;
                                lastScreenDiagnostic = now;
                            }
                            Simulator.Sleep(0);
                        }
                        success = !command.Cancelled && !MultiplayerSessionFailed;
                    }
                }
                catch (Exception error)
                {
                    Log("manual drive passenger failed " + error.GetType().Name + " " + error.Message);
                    if (owner && accepted) PublishShared(DriveRideExit, passenger, source, 0);
                }
                finally
                {
                    if (owner && request.Decision == 0)
                        PublishShared(DriveRideRequest, passenger, source, 0);
                    if (owner)
                    {
                        SetDriveRadioBanner("");
                        if (sCameraTrackedCar == car) sCameraTrackedCar = null;
                        ResetLocalCameraModes(null);
                        SetDriveCameraKeys(false);
                    }
                    RideRequest current;
                    if (sRideRequests.TryGetValue(passenger, out current) && current == request) sRideRequests.Remove(passenger);
                    if (action != null) action.DriveExitPending = true;
                    if ((accepted || DriveSimInCar(Actor, car)) && car != null && !car.HasBeenDestroyed) try
                    {
                        Simulator.AddObject(new Sims3.Gameplay.OneShotFunctionTask(new Sims3.Gameplay.Function(delegate
                        {
                            if (exitStarted) return;
                            exitStarted = true;
                            try
                            {
                                FinishPassengerExit(car, Actor, passenger, driver, source, owner, accepted,
                                    command.Cancelled, cameraControlled);
                            }
                            finally
                            {
                                CompleteDriveExitGuard(action, car, Actor, passenger, source, false);
                            }
                        })));
                    }
                    catch (Exception error)
                    { Log("manual drive passenger deferred exit scheduling failed " + error.GetType().Name + " " + error.Message); }
                }
                // The passenger's posture release may yield too.
                if (!exitStarted)
                {
                    exitStarted = true;
                    try
                    {
                        FinishPassengerExit(car, Actor, passenger, driver, source, owner, accepted,
                            command.Cancelled, cameraControlled);
                    }
                    finally
                    {
                        CompleteDriveExitGuard(action, car, Actor, passenger, source, false);
                    }
                }
                return success;
            }

            private sealed class Definition : InteractionDefinition<Sim, Sim, RideAlong>
            {
                protected override string GetInteractionName(Sim actor, Sim target, InteractionObjectPair iop) { return ModText("Drive.RequestRide"); }
                protected override bool Test(Sim actor, Sim target, bool autonomous, ref GreyedOutTooltipCallback tooltip)
                {
                    if (!PlayerModeEnabled || autonomous || actor == null || target == null || actor == target ||
                        actor.Posture != actor.Standing || target.Posture == null) return false;
                    CarOwnable car = target.Posture.Container as CarOwnable;
                    if (car == null || car.Driver != target || !DrivePassengerSeatAvailable(car) ||
                        !DriveParkPoseValid(car.Position, car.ForwardVector) || car.InInventory || !car.InWorld) return false;
                    Vector3 a = actor.Position, p = car.Position;
                    float dx = a.x - p.x, dz = a.z - p.z;
                    return dx * dx + dz * dz <= 100f;
                }
            }
        }

        public sealed class ManualDriveCar : Interaction<Sim, CarOwnable>
        {
            public static readonly InteractionDefinition Singleton = new Definition();
            protected override bool Run() { return ManualDrive.Drive(this, Actor, null, Target); }
            private sealed class Definition : InteractionDefinition<Sim, CarOwnable, ManualDriveCar>
            {
                protected override string GetInteractionName(Sim actor, CarOwnable target, InteractionObjectPair iop) { return ModText("Drive.Start"); }
                protected override bool Test(Sim actor, CarOwnable target, bool autonomous, ref GreyedOutTooltipCallback tooltip)
                {
                    if (!PlayerModeEnabled || autonomous || actor == null || actor.SimDescription == null ||
                        target == null || target.HasBeenDestroyed || DriveCarHasOccupant(target) || actor.Posture != actor.Standing) return false;
                    CarOwnable owned;
                    return sDriveCars.TryGetValue(NetworkSimId(actor.SimDescription), out owned) && owned == target;
                }
            }
        }

        public sealed class RideAlongCar : Interaction<Sim, CarOwnable>
        {
            public static readonly InteractionDefinition Singleton = new Definition();
            protected override bool Run() { return RideAlong.Ride(this, Actor, Target == null ? null : Target.Driver, Target); }
            private sealed class Definition : InteractionDefinition<Sim, CarOwnable, RideAlongCar>
            {
                private static DateTime sLastMenuTestLog = DateTime.MinValue;
                protected override string GetInteractionName(Sim actor, CarOwnable target, InteractionObjectPair iop) { return ModText("Drive.RequestRide"); }
                protected override bool Test(Sim actor, CarOwnable target, bool autonomous, ref GreyedOutTooltipCallback tooltip)
                {
                    bool available = PlayerModeEnabled && !autonomous && actor != null && actor.SimDescription != null &&
                        target != null && !target.HasBeenDestroyed && target.Driver != null && target.Driver != actor &&
                        actor.Posture == actor.Standing && DriveParkPoseValid(target.Position, target.ForwardVector) &&
                        !target.InInventory && target.InWorld && DrivePassengerSeatAvailable(target);
                    if (target != null && !target.HasBeenDestroyed &&
                        (DateTime.UtcNow - sLastMenuTestLog).TotalSeconds >= 5)
                    {
                        Log("manual drive car ride menu test available=" + available + " actor=" +
                            (actor == null ? "null" : actor.ObjectId.ToString()) + " driver=" +
                            (target.Driver == null ? "null" : target.Driver.ObjectId.ToString()) +
                            " car=" + target.ObjectId + " inWorld=" + target.InWorld +
                            " inInventory=" + target.InInventory + " inUse=" + target.InUse +
                            " standing=" + (actor != null && actor.Posture == actor.Standing) +
                            " registered=" + sDriveCars.ContainsValue(target) +
                            " seats=" + (target.GetPassengerSlots() == null ? -1 : target.GetPassengerSlots().Length) +
                            " occupants=" + target.Passengers.Length);
                        sLastMenuTestLog = DateTime.UtcNow;
                    }
                    return available;
                }
            }
        }

        public sealed class LeaveRide : Interaction<Sim, Sim>
        {
            public static readonly InteractionDefinition Singleton = new Definition();

            protected override bool Run()
            {
                Vehicle car = Actor == null || Actor.Posture == null ? null : Actor.Posture.Container as Vehicle;
                if (car == null || car.Driver == Actor) return false;
                Vector3 exitCarPosition = car.Position, exitCarForward = car.ForwardVector;
                car.GetOut(Actor);
                PlaceExitedSimNearCar(Actor, exitCarPosition, exitCarForward, true);
                Log("manual drive passenger exited sim=" + NetworkSimId(Actor.SimDescription));
                return true;
            }

            private sealed class Definition : InteractionDefinition<Sim, Sim, LeaveRide>
            {
                protected override string GetInteractionName(Sim actor, Sim target, InteractionObjectPair iop) { return ModText("Drive.Leave"); }
                protected override bool Test(Sim actor, Sim target, bool autonomous, ref GreyedOutTooltipCallback tooltip)
                {
                    if (!PlayerModeEnabled || autonomous || actor == null || actor != target || actor.Posture == null) return false;
                    Vehicle car = actor.Posture.Container as Vehicle;
                    return car != null && car.Driver != actor;
                }
            }
        }
    }
}
