using System;
using System.Collections.Generic;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Objects.Vehicles;
using Sims3.SimIFace;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        // Two ordered reliable frames carry both full drive-action identities.
        // D1 alone has no physical effect. The server accepts D2 only while
        // those two actions and their recent poses still describe this pair.
        private const uint DriveCarContactStart = 0xffffffd1, DriveCarContactFinish = 0xffffffd2;
        private static uint sDriveContactSequence;
        private sealed class DriveContactPending
        { public ulong SourceAction, TargetDriver; public DateTime ReceivedAt; }
        private sealed class DriveContactReceipt
        { public ulong SourceAction; public uint Counter; }
        private static readonly Dictionary<ulong, DriveContactPending> sDriveContactPending = new Dictionary<ulong, DriveContactPending>();
        private static readonly Dictionary<ulong, DriveContactReceipt> sDriveContactApplied = new Dictionary<ulong, DriveContactReceipt>();
        private const uint DriveParkStart = 0xffffffd3, DriveParkFinish = 0xffffffd4;
        private const uint DriveParkPushStart = 0xffffffd5, DriveParkPushFinish = 0xffffffd6;
        private sealed class DriveParkWireState
        { public ulong SourceAction; public uint Revision; public Vector3 Position, Forward;
          public bool NeedsPlacement, InSpace, PendingSpace; public DateTime ReceivedAt; }
        private sealed class DriveParkWirePending
        { public ulong SourceAction; public uint Revision, X; public bool InSpace; public DateTime ReceivedAt; }
        private sealed class DriveParkPushPending
        { public ulong SourceAction, ParkedDriver; public DateTime ReceivedAt; }
        private static readonly Dictionary<ulong, DriveParkWireState> sDriveParkWireStates = new Dictionary<ulong, DriveParkWireState>();
        private static readonly Dictionary<ulong, DriveParkWirePending> sDriveParkWirePending = new Dictionary<ulong, DriveParkWirePending>();
        private static readonly Dictionary<ulong, DriveParkPushPending> sDriveParkPushPending = new Dictionary<ulong, DriveParkPushPending>();
        private static readonly Dictionary<ulong, DriveContactReceipt> sDriveParkPushApplied = new Dictionary<ulong, DriveContactReceipt>();
        private static uint sDriveParkPushSequence;

        private static void ResetDriveCollisionWire()
        {
            sDriveContactSequence = 0; sDriveContactPending.Clear(); sDriveContactApplied.Clear();
            sDriveParkWireStates.Clear(); sDriveParkWirePending.Clear();
            sDriveParkPushPending.Clear(); sDriveParkPushApplied.Clear(); sDriveParkPushSequence = 0;
        }

        private static uint EncodeDriveContactYaw(float yawRate)
        {
            if (Single.IsNaN(yawRate) || Single.IsInfinity(yawRate) || Math.Abs(yawRate) > 0.9f)
                throw new ArgumentOutOfRangeException("yawRate");
            int value = (int)Math.Round(yawRate * 7f / 0.9f);
            return (uint)(value & 15);
        }

        private static bool TryDecodeDriveContactYaw(uint nibble, out float yawRate)
        {
            yawRate = 0f;
            if (nibble > 15 || nibble == 8) return false;
            int signed = nibble > 8 ? (int)nibble - 16 : (int)nibble;
            yawRate = signed * (0.9f / 7f);
            return true;
        }

        private static bool PublishDriveCarContact(ulong sourceDriver, ulong sourceAction, ulong targetDriver,
            Vector3 normal, float impulse, float sourceYawRate, float targetYawRate)
        {
            if (sourceDriver <= PlayerNetworkBase || sourceDriver > PlayerNetworkBase + 2 ||
                targetDriver <= PlayerNetworkBase || targetDriver > PlayerNetworkBase + 2 ||
                targetDriver == sourceDriver || sourceAction == 0 ||
                Single.IsNaN(impulse) || Single.IsInfinity(impulse) || impulse <= 0f || impulse > 30f ||
                Single.IsNaN(sourceYawRate) || Single.IsInfinity(sourceYawRate) || Math.Abs(sourceYawRate) > 0.9f ||
                Single.IsNaN(targetYawRate) || Single.IsInfinity(targetYawRate) || Math.Abs(targetYawRate) > 0.9f)
                return false;
            float length = (float)Math.Sqrt(normal.x * normal.x + normal.z * normal.z);
            if (Single.IsNaN(length) || Single.IsInfinity(length) || length < 0.25f) return false;
            DrivePose targetPose;
            if (!sDrivePoses.TryGetValue(targetDriver, out targetPose) || targetPose.Stopped ||
                targetPose.Source == 0) return false;
            double angle = Math.Atan2(normal.z, normal.x);
            if (angle < 0) angle += 2 * Math.PI;
            uint direction = (uint)Math.Round(angle * 4096 / (2 * Math.PI)) & 0xfffU;
            uint strength = (uint)Math.Round(impulse * 100f);
            if (strength == 0 || strength > 3000) return false;
            uint counter = unchecked(++sDriveContactSequence);
            if (counter == 0) counter = ++sDriveContactSequence;
            ulong packed = ((ulong)counter << 32) |
                ((ulong)(strength | (EncodeDriveContactYaw(targetYawRate) << 12)) << 16) |
                (direction | (EncodeDriveContactYaw(sourceYawRate) << 12));
            lock (sPublishLock)
            {
                if (!CanPublishCount(2)) return false;
                if (!PublishSharedLocked(DriveCarContactStart, sourceDriver, sourceAction, targetDriver) ||
                    !PublishSharedLocked(DriveCarContactFinish, sourceDriver, targetPose.Source, packed))
                    throw new InvalidOperationException("car contact publication failed");
            }
            return true;
        }

        private static void ReceiveDriveCarContact(uint type, ulong sourceDriver, ulong actor, ulong packed)
        {
            if (!PlayerModeEnabled || sourceDriver <= PlayerNetworkBase || sourceDriver > PlayerNetworkBase + 2)
                return;
            if (type == DriveCarContactStart)
            {
                if (packed <= PlayerNetworkBase || packed > PlayerNetworkBase + 2 || packed == sourceDriver) return;
                sDriveContactPending[sourceDriver] = new DriveContactPending {
                    SourceAction = actor, TargetDriver = packed, ReceivedAt = DateTime.UtcNow };
                return;
            }
            DriveContactPending pending;
            if (type != DriveCarContactFinish || !sDriveContactPending.TryGetValue(sourceDriver, out pending)) return;
            sDriveContactPending.Remove(sourceDriver);
            if (DateTime.UtcNow - pending.ReceivedAt > TimeSpan.FromSeconds(10)) return;
            ulong sourceAction = pending.SourceAction, targetDriver = pending.TargetDriver, targetAction = actor;
            uint counter = (uint)(packed >> 32), strengthField = (uint)(packed >> 16) & 0xffffU;
            uint directionField = (uint)packed & 0xffffU;
            uint strength = strengthField & 0xfffU, direction = directionField & 0xfffU;
            float sourceYawRate, targetYawRate;
            if (counter == 0 || strength < 1 || strength > 3000 ||
                !TryDecodeDriveContactYaw(directionField >> 12, out sourceYawRate) ||
                !TryDecodeDriveContactYaw(strengthField >> 12, out targetYawRate)) return;
            SimDescription source = FindNetworkSim(sourceDriver), target = FindNetworkSim(targetDriver);
            if (source == null || target == null) return;
            bool ownSource = IsLocalPlayerSim(source), ownTarget = IsLocalPlayerSim(target);
            if (ownSource == ownTarget) return;
            DrivePose ownPose;
            ulong ownDriver = ownSource ? sourceDriver : targetDriver;
            if (!sDrivePoses.TryGetValue(ownDriver, out ownPose) || ownPose.Stopped ||
                ownPose.Car == null || ownPose.Car.HasBeenDestroyed ||
                ownPose.Source != (ownSource ? sourceAction : targetAction)) return;
            WireAction sourceWire = FindWireAction(sourceDriver, sourceAction);
            WireAction targetWire = FindWireAction(targetDriver, targetAction);
            if (sourceWire == null || sourceWire.Terminal >= 2 || sourceWire.ServerFinalized ||
                targetWire == null || targetWire.Terminal >= 2 || targetWire.ServerFinalized) return;
            DriveContactReceipt prior;
            if (sDriveContactApplied.TryGetValue(sourceDriver, out prior) &&
                prior.SourceAction == sourceAction && !PlayerStateSequenceNewer(counter, prior.Counter)) return;
            // Action id and sequence travel together so a new drive action can
            // use a fresh sequence after reconnect without reviving old hits.
            sDriveContactApplied[sourceDriver] = new DriveContactReceipt { SourceAction = sourceAction, Counter = counter };
            float angle = (float)(direction * (2 * Math.PI / 4096));
            Vector3 normal = new Vector3((float)Math.Cos(angle), 0f, (float)Math.Sin(angle));
            ApplyDriveCarImpact(sourceDriver, targetDriver, normal, strength / 100f, counter,
                sourceYawRate, targetYawRate);
        }

        private static unsafe bool PublishDriveParkedPose(ulong driver, ulong parkAction, Vehicle car, bool requestSpace = false)
        {
            if (car == null || car.HasBeenDestroyed || !car.InWorld || car.InInventory ||
                driver <= PlayerNetworkBase || driver > PlayerNetworkBase + 2 || parkAction == 0 ||
                !DriveParkPoseValid(car.Position, car.ForwardVector)) return false;
            CarOwnable parked;
            if (!sParkedCars.TryGetValue(driver, out parked) || parked != car) return false;
            DriveParkWireState previous;
            uint revision = sDriveParkWireStates.TryGetValue(driver, out previous) &&
                previous.SourceAction == parkAction ? unchecked(previous.Revision + 1) : 1U;
            if (revision == 0) return false;
            Vector3 p = car.Position, f = car.ForwardVector;
            uint flags = 0;
            if (requestSpace && revision == 1)
            {
                try
                {
                    ParkingSpace space = FindDriveParkingSpace(parked, p, f, false);
                    if (space != null)
                    {
                        Matrix44 slot = Slots.GetMatrixOfSlot(space.ObjectId, DriveParkingSlot);
                        p = slot.pos.V3;
                        f = slot.at.V3;
                        flags = 0x80000000U;
                    }
                }
                catch (Exception error) { Log("manual drive parking candidate " + error.GetType().Name); }
            }
            uint x = *(uint*)&p.x, y = *(uint*)&p.y, z = *(uint*)&p.z;
            uint fx = *(uint*)&f.x, fz = *(uint*)&f.z;
            lock (sPublishLock)
            {
                if (!CanPublishCount(2)) return false;
                if (!PublishSharedLocked(DriveParkStart, driver, parkAction, ((ulong)(revision | flags) << 32) | x) ||
                    !PublishSharedLocked(DriveParkFinish, driver, ((ulong)z << 32) | y, ((ulong)fz << 32) | fx))
                    throw new InvalidOperationException("parked car pose publication failed");
            }
            sDriveParkWireStates[driver] = new DriveParkWireState {
                SourceAction = parkAction, Revision = revision, Position = p, Forward = f,
                PendingSpace = flags != 0, ReceivedAt = DateTime.UtcNow };
            return true;
        }

        private static unsafe void ReceiveDriveParkedPose(uint type, ulong driver, ulong actor, ulong packed)
        {
            if (!PlayerModeEnabled || driver <= PlayerNetworkBase || driver > PlayerNetworkBase + 2) return;
            if (type == DriveParkStart)
            {
                uint flags = (uint)(packed >> 32);
                uint revision = flags & 0x7fffffffU;
                if (revision == 0) return;
                sDriveParkWirePending[driver] = new DriveParkWirePending {
                    SourceAction = actor, Revision = revision, X = (uint)packed,
                    InSpace = (flags & 0x80000000U) != 0,
                    ReceivedAt = DateTime.UtcNow };
                return;
            }
            DriveParkWirePending pending;
            if (type != DriveParkFinish || !sDriveParkWirePending.TryGetValue(driver, out pending)) return;
            sDriveParkWirePending.Remove(driver);
            if (DateTime.UtcNow - pending.ReceivedAt > TimeSpan.FromSeconds(10)) return;
            uint x = pending.X, y = (uint)actor, z = (uint)(actor >> 32);
            uint fx = (uint)packed, fz = (uint)(packed >> 32);
            Vector3 position = new Vector3(*(float*)&x, *(float*)&y, *(float*)&z);
            Vector3 forward = new Vector3(*(float*)&fx, 0f, *(float*)&fz);
            if (!DriveParkPoseValid(position, forward)) return;
            DriveParkWireState previous;
            if (sDriveParkWireStates.TryGetValue(driver, out previous) &&
                (pending.SourceAction < previous.SourceAction ||
                 (pending.SourceAction == previous.SourceAction && pending.Revision < previous.Revision))) return;
            SimDescription description = FindNetworkSim(driver);
            bool localOwner = description != null && IsLocalPlayerSim(description);
            bool wasRequested = previous != null && previous.SourceAction == pending.SourceAction &&
                previous.Revision == pending.Revision && previous.PendingSpace;
            DriveParkWireState state = new DriveParkWireState {
                SourceAction = pending.SourceAction, Revision = pending.Revision,
                Position = position, Forward = forward, ReceivedAt = DateTime.UtcNow,
                NeedsPlacement = !localOwner || wasRequested || pending.InSpace, InSpace = pending.InSpace };
            sDriveParkWireStates[driver] = state;
            if (state.NeedsPlacement) TryPlaceCanonicalParkedCar(driver, state);
        }

        private static void TryPlaceCanonicalParkedCar(ulong driver, DriveParkWireState state)
        {
            if (!state.NeedsPlacement) return;
            if (ApplyCanonicalParkedCarPose(driver, state.SourceAction, state.Position, state.Forward, state.InSpace))
                state.NeedsPlacement = false;
        }

        private static void PollDriveParkedPoses()
        {
            foreach (KeyValuePair<ulong, DriveParkWireState> pair in sDriveParkWireStates)
                if (pair.Value.NeedsPlacement)
                {
                    DrivePose active;
                    if (sDrivePoses.TryGetValue(pair.Key, out active) && !active.Stopped &&
                        active.Source != pair.Value.SourceAction)
                    { pair.Value.NeedsPlacement = false; continue; }
                    if (DateTime.UtcNow - pair.Value.ReceivedAt > TimeSpan.FromSeconds(12))
                    {
                        pair.Value.ReceivedAt = DateTime.UtcNow;
                        Log("manual drive canonical parked car placement still waiting sim=" + pair.Key);
                    }
                    TryPlaceCanonicalParkedCar(pair.Key, pair.Value);
                }
        }

        private static bool PublishDriveParkedCarPush(ulong movingDriver, ulong movingAction,
            ulong parkedDriver, Vector3 delta, float targetYawRate)
        {
            if (movingDriver <= PlayerNetworkBase || movingDriver > PlayerNetworkBase + 2 ||
                parkedDriver <= PlayerNetworkBase || parkedDriver > PlayerNetworkBase + 2 ||
                movingDriver == parkedDriver || movingAction == 0 ||
                Single.IsNaN(targetYawRate) || Single.IsInfinity(targetYawRate) || Math.Abs(targetYawRate) > 0.9f)
                return false;
            DriveParkWireState parked;
            if (!sDriveParkWireStates.TryGetValue(parkedDriver, out parked) || parked.SourceAction == 0) return false;
            float length = (float)Math.Sqrt(delta.x * delta.x + delta.z * delta.z);
            if (Single.IsNaN(length) || Single.IsInfinity(length) || length < 0.05f || length > 0.5f) return false;
            double angle = Math.Atan2(delta.z, delta.x);
            if (angle < 0) angle += 2 * Math.PI;
            uint direction = (uint)Math.Round(angle * 4096 / (2 * Math.PI)) & 0xfffU;
            uint distanceCm = (uint)Math.Round(length * 100f);
            if (distanceCm < 5 || distanceCm > 50) return false;
            uint counter = unchecked(++sDriveParkPushSequence);
            if (counter == 0) counter = ++sDriveParkPushSequence;
            ulong payload = ((ulong)counter << 32) | ((ulong)distanceCm << 16) |
                (direction | (EncodeDriveContactYaw(targetYawRate) << 12));
            lock (sPublishLock)
            {
                if (!CanPublishCount(2)) return false;
                if (!PublishSharedLocked(DriveParkPushStart, movingDriver, movingAction, parkedDriver) ||
                    !PublishSharedLocked(DriveParkPushFinish, movingDriver, parked.SourceAction, payload))
                    throw new InvalidOperationException("parked car push publication failed");
            }
            return true;
        }

        private static void ReceiveDriveParkedCarPush(uint type, ulong movingDriver, ulong actor, ulong packed)
        {
            if (!PlayerModeEnabled || movingDriver <= PlayerNetworkBase || movingDriver > PlayerNetworkBase + 2) return;
            if (type == DriveParkPushStart)
            {
                if (packed <= PlayerNetworkBase || packed > PlayerNetworkBase + 2 || packed == movingDriver) return;
                sDriveParkPushPending[movingDriver] = new DriveParkPushPending {
                    SourceAction = actor, ParkedDriver = packed, ReceivedAt = DateTime.UtcNow };
                return;
            }
            DriveParkPushPending pending;
            if (type != DriveParkPushFinish || !sDriveParkPushPending.TryGetValue(movingDriver, out pending)) return;
            sDriveParkPushPending.Remove(movingDriver);
            if (DateTime.UtcNow - pending.ReceivedAt > TimeSpan.FromSeconds(10)) return;
            ulong parkedDriver = pending.ParkedDriver, parkAction = actor;
            uint counter = (uint)(packed >> 32), distanceField = (uint)(packed >> 16) & 0xffffU;
            uint directionField = (uint)packed & 0xffffU;
            uint distanceCm = distanceField & 0xfffU, direction = directionField & 0xfffU;
            float targetYawRate;
            if (counter == 0 || distanceField >> 12 != 0 || distanceCm < 5 || distanceCm > 50 ||
                !TryDecodeDriveContactYaw(directionField >> 12, out targetYawRate)) return;
            SimDescription description = FindNetworkSim(parkedDriver);
            if (description == null || !IsLocalPlayerSim(description)) return;
            DriveParkWireState parked;
            if (!sDriveParkWireStates.TryGetValue(parkedDriver, out parked) ||
                parked.SourceAction != parkAction) return;
            DriveContactReceipt prior;
            if (sDriveParkPushApplied.TryGetValue(movingDriver, out prior) &&
                prior.SourceAction == pending.SourceAction && !PlayerStateSequenceNewer(counter, prior.Counter)) return;
            float angle = (float)(direction * (2 * Math.PI / 4096));
            float length = distanceCm / 100f;
            Vector3 delta = new Vector3((float)Math.Cos(angle) * length, 0f, (float)Math.Sin(angle) * length);
            Vector3 acceptedPosition;
            if (!TryApplyParkedCarPush(parkedDriver, parkAction, movingDriver, delta,
                targetYawRate, out acceptedPosition)) return;
            sDriveParkPushApplied[movingDriver] = new DriveContactReceipt { SourceAction = pending.SourceAction, Counter = counter };
            CarOwnable car;
            if (sParkedCars.TryGetValue(parkedDriver, out car) && car != null && !car.HasBeenDestroyed &&
                !PublishDriveParkedPose(parkedDriver, parkAction, car))
                Log("manual drive parked push applied without pose publication sim=" + parkedDriver + " at=" + acceptedPosition);
        }
    }
}
