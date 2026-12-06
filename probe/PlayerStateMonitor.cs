using System;
using System.Collections.Generic;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.Interactions;
using Sims3.SimIFace;
using Sims3.SimIFace.CAS;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const uint PlayerStatePosition = 0xffffffa0;
        private const uint PlayerStateForward = 0xffffffa1;
        private const uint PlayerStateOutfit = 0xffffffa2;
        // Observed game throughput is approximately ten pumps per second. These
        // are pump budgets, independent of simulation speed/time-of-day; actual
        // wall-clock intervals vary with load and frame rate.
        private const int PlayerStateSnapshotPumps = 20;
        private const int PlayerStateTtlPumps = 40;
        private sealed class PlayerStateSnapshot
        {
            public uint Sequence, Mask;
            public int Started, AppliedAt;
            public bool Invalidated, Applied, VerifyPosition, VerifyOutfit;
            public Vector3 Position, Forward;
            public ulong Lot;
            public OutfitCategories Category;
            public int Index;
            public readonly ulong[] First = new ulong[3], Second = new ulong[3];
        }
        private static readonly Dictionary<ulong, PlayerStateSnapshot> sPlayerStateSnapshots = new Dictionary<ulong, PlayerStateSnapshot>();
        private static bool sPlayerStateMonitorArmed, sPlayerStateMonitorStarted, sPlayerStateOwnerWasIdle;
        private static int sPlayerStatePumps, sPlayerStateLastSent, sPlayerStateOwnerIdlePasses, sPlayerStateSendBlocked;
        private static uint sPlayerStateSequence;
        private static OutfitCategories sPlayerStateLastCategory;
        private static int sPlayerStateLastIndex;

        private static void StartPlayerStateMonitor()
        {
            StopPlayerStateMonitor();
            sPlayerStateMonitorArmed = true;
            if (!PlayerModeEnabled || MultiplayerSessionFailed) return;
            sPlayerStateMonitorStarted = true;
            Log("player-state monitor enabled snapshotPumps=" + PlayerStateSnapshotPumps + " ttlPumps=" + PlayerStateTtlPumps + " owner-authoritative=True idle-only=True");
        }

        private static void StopPlayerStateMonitor()
        {
            sPlayerStateMonitorArmed = sPlayerStateMonitorStarted = sPlayerStateOwnerWasIdle = false;
            sPlayerStateSnapshots.Clear();
            sPlayerStatePumps = sPlayerStateLastSent = sPlayerStateOwnerIdlePasses = sPlayerStateSendBlocked = 0;
            sPlayerStateSequence = 0;
            sPlayerStateLastCategory = OutfitCategories.None;
            sPlayerStateLastIndex = -1;
        }

        private static bool PlayerStateCanReconcile(Sim actor)
        {
            if (actor == null || actor.HasBeenDestroyed || actor.SimDescription == null || actor.InteractionQueue == null ||
                actor.IsRouting || actor.CurrentInteraction != null || actor.Standing == null || actor.Posture == null || actor.Posture != actor.Standing ||
                actor.InteractionQueue.RunningInteraction != null || actor.InteractionQueue.TransitionInteraction != null ||
                WirePositionLocked(NetworkSimId(actor.SimDescription))) return false;
            if (actor.RoutingComponent != null && actor.RoutingComponent.RoutingParent != null) return false;
            foreach (InteractionInstance interaction in actor.InteractionQueue.InteractionList) return false;
            return true;
        }

        private static void InvalidatePlayerState(ulong sim)
        {
            PlayerStateSnapshot snapshot;
            if (sPlayerStateSnapshots.TryGetValue(sim, out snapshot))
            {
                snapshot.Invalidated = true;
                snapshot.VerifyPosition = snapshot.VerifyOutfit = false;
            }
        }

        private static void ObservePlayerStateQueue(Sim actor)
        {
            if (!sPlayerStateMonitorStarted || actor == null || actor.SimDescription == null) return;
            if (!PlayerStateCanReconcile(actor)) InvalidatePlayerState(NetworkSimId(actor.SimDescription));
        }

        private static bool PlayerStateSequenceNewer(uint incoming, uint current)
        { return unchecked((int)(incoming - current)) > 0; }

        private static bool PlayerStateCategoryCode(OutfitCategories category, out uint code)
        {
            uint value = (uint)category;
            code = 0;
            if (value == 0 || value > 0x80000 || (value & (value - 1)) != 0) return false;
            while ((value >>= 1) != 0) ++code;
            return true;
        }

        private static bool PlayerStateFinite(float value)
        { return !Single.IsNaN(value) && !Single.IsInfinity(value) && Math.Abs(value) < 65536f; }

        private static float PlayerStateDistanceSquared(Vector3 left, Vector3 right)
        {
            float dx = left.x - right.x, dy = left.y - right.y, dz = left.z - right.z;
            return dx * dx + dy * dy + dz * dz;
        }

        private static bool PlayerStateVectorsValid(Vector3 position, Vector3 forward)
        {
            if (!PlayerStateFinite(position.x) || !PlayerStateFinite(position.y) || !PlayerStateFinite(position.z) ||
                !PlayerStateFinite(forward.x) || !PlayerStateFinite(forward.y) || !PlayerStateFinite(forward.z)) return false;
            float length = forward.x * forward.x + forward.y * forward.y + forward.z * forward.z;
            return length > 0.25f && length < 2.25f;
        }

        private static unsafe void ReceivePlayerStateFrame(uint type, ulong sim, ulong first, ulong second)
        {
            if (!sPlayerStateMonitorStarted || MultiplayerSessionFailed || sim <= PlayerNetworkBase || sim > PlayerNetworkBase + 2) return;
            SimDescription description = FindNetworkSim(sim);
            if (description != null && IsLocalPlayerSim(description) && !sApplyingServerRepair) return;
            uint sequence = (uint)(second >> 32);
            if (sequence == 0 || type < PlayerStatePosition || type > PlayerStateOutfit) return;
            PlayerStateSnapshot snapshot;
            if (!sPlayerStateSnapshots.TryGetValue(sim, out snapshot) || PlayerStateSequenceNewer(sequence, snapshot.Sequence))
            {
                snapshot = new PlayerStateSnapshot { Sequence = sequence, Started = sPlayerStatePumps };
                sPlayerStateSnapshots[sim] = snapshot;
            }
            else if (sequence != snapshot.Sequence) return;
            if (snapshot.Invalidated || snapshot.Applied || sPlayerStatePumps - snapshot.Started > PlayerStateTtlPumps) return;
            int part = (int)(type - PlayerStatePosition); uint bit = 1U << part;
            if ((snapshot.Mask & bit) != 0)
            {
                if (snapshot.First[part] != first || snapshot.Second[part] != second)
                    FailMultiplayerSession("PLAYER_STATE_CONFLICT", "Frames divergentes para a mesma sequencia de estado do jogador " + sim);
                return;
            }
            snapshot.First[part] = first; snapshot.Second[part] = second;
            uint low = (uint)first, high = (uint)(first >> 32), tail = (uint)second;
            if (part == 0) snapshot.Position = new Vector3(*(float*)&low, *(float*)&high, *(float*)&tail);
            else if (part == 1) snapshot.Forward = new Vector3(*(float*)&low, *(float*)&tail, *(float*)&high);
            else
            {
                uint category = tail >> 16;
                if (category > 19) { FailMultiplayerSession("PLAYER_STATE_CATEGORY", "Categoria de roupa invalida no estado do jogador " + sim); return; }
                snapshot.Lot = first; snapshot.Category = (OutfitCategories)(1U << (int)category); snapshot.Index = (int)(tail & 0xffff);
            }
            snapshot.Mask |= bit;
            if (description != null && description.CreatedSim != null && !PlayerStateCanReconcile(description.CreatedSim)) snapshot.Invalidated = true;
        }

        private static bool PlayerStateOutfitExists(Sim actor, OutfitCategories category, int index)
        {
            if (index < 0 || actor.SimDescription.GetOutfitCount(category) <= index) return false;
            SimOutfit outfit = actor.SimDescription.GetOutfit(category, index);
            return outfit != null && outfit.Key != ResourceKey.kInvalidResourceKey;
        }

        private static unsafe void PublishPlayerStateSnapshot(Sim owner)
        {
            // Instantiation and inventory import may yield to this pump. D0
            // opens the owner-only FIFO, and the restored pose must be applied
            // before any frame from the new incarnation can become canonical.
            if (!sPlayerRegistrationPublished || !PlayerRecoveryApplied) return;
            bool preparingRecovery = PlayerNetworkTransportEnabled && !sRecoveryReadySent && PlayerRecoveryPreparationSafe(owner);
            if ((!PlayerStateCanReconcile(owner) && !preparingRecovery) || owner.LotCurrent == null) return;
            OutfitCategories category = owner.CurrentOutfitCategory;
            int index = owner.CurrentOutfitIndex;
            uint categoryCode;
            // None/multibit categories and an unset index occur during clothing
            // transitions. Wait for actual metadata; never invent a category.
            if (!PlayerStateCategoryCode(category, out categoryCode) || index < 0) return;
            if (index > 0xffff || !PlayerStateOutfitExists(owner, category, index))
            { FailMultiplayerSession("PLAYER_STATE_OWNER_OUTFIT", "Roupa atual do jogador nao existe nos metadados exportados."); return; }
            Vector3 position = owner.Position, forward = owner.ForwardVector;
            Lot sourceLot = LotManager.GetLotAtPoint(position);
            // Lot bookkeeping may lag one frame after a legitimate movement.
            // Do not send an internally inconsistent position/lot pair.
            if (sourceLot == null || sourceLot.LotId != owner.LotCurrent.LotId) return;
            if (!PlayerStateVectorsValid(position, forward))
            { FailMultiplayerSession("PLAYER_STATE_OWNER_TRANSFORM", "Posicao/direcao invalida no estado do jogador local."); return; }
            ulong sim = NetworkSimId(owner.SimDescription), lot = owner.LotCurrent.LotId;
            if (PlayerNetworkTransportEnabled && ServerRepairPending(sim)) return;
            uint x = *(uint*)&position.x, y = *(uint*)&position.y, z = *(uint*)&position.z;
            uint fx = *(uint*)&forward.x, fy = *(uint*)&forward.y, fz = *(uint*)&forward.z;
            lock (sPublishLock)
            {
                if (!CanPublishCount(3))
                {
                    if (++sPlayerStateSendBlocked > PlayerStateTtlPumps) FailMultiplayerSession("PLAYER_STATE_BACKLOG", "Nao foi possivel publicar o estado atomico do jogador.");
                    return;
                }
                if (!PlayerStateCanReconcile(owner) && !preparingRecovery) return;
                uint sequence = unchecked(sPlayerStateSequence + 1); if (sequence == 0) sequence = 1;
                ulong header = (ulong)sequence << 32;
                if (!PublishSharedLocked(PlayerStatePosition, sim, ((ulong)y << 32) | x, header | z) ||
                    !PublishSharedLocked(PlayerStateForward, sim, ((ulong)fz << 32) | fx, header | fy) ||
                    !PublishSharedLocked(PlayerStateOutfit, sim, lot, header | ((ulong)categoryCode << 16) | (uint)index))
                    throw new InvalidOperationException("atomic player state publication failed after reservation");
                sPlayerStateSequence = sequence;
                if (PlayerNetworkTransportEnabled)
                {
                    PlayerStateSnapshot canonical = new PlayerStateSnapshot { Sequence = sequence, Mask = 7, Position = position, Forward = forward,
                        Lot = lot, Category = category, Index = index, Applied = true, Started = sPlayerStatePumps };
                    canonical.First[0] = ((ulong)y << 32) | x; canonical.Second[0] = header | z;
                    canonical.First[1] = ((ulong)fz << 32) | fx; canonical.Second[1] = header | fy;
                    canonical.First[2] = lot; canonical.Second[2] = header | ((ulong)categoryCode << 16) | (uint)index;
                    sPlayerStateSnapshots[sim] = canonical;
                }
            }
            sPlayerStateSendBlocked = 0;
            sPlayerStateLastSent = sPlayerStatePumps;
            sPlayerStateLastCategory = category; sPlayerStateLastIndex = index;
            sPlayerStateOwnerWasIdle = true;
            Log("player-state snapshot sent sim=" + sim + " seq=" + sPlayerStateSequence + " lot=" + lot + " category=" + category + " index=" + index);
        }

        private static void ReconcilePlayerState(ulong sim, PlayerStateSnapshot snapshot)
        {
            if (snapshot.Invalidated || sPlayerStatePumps - snapshot.Started > PlayerStateTtlPumps || snapshot.Mask != 7) return;
            SimDescription description = FindNetworkSim(sim);
            if (description == null || description.CreatedSim == null || (IsLocalPlayerSim(description) && !sApplyingServerRepair)) return;
            Sim actor = description.CreatedSim;
            if (!PlayerStateCanReconcile(actor)) { InvalidatePlayerState(sim); return; }
            if (snapshot.Applied)
            {
                int elapsed = sPlayerStatePumps - snapshot.AppliedAt;
                if (snapshot.VerifyPosition && elapsed >= 2)
                {
                    if (PlayerStateDistanceSquared(actor.Position, snapshot.Position) > 0.0625f || actor.LotCurrent == null || actor.LotCurrent.LotId != snapshot.Lot)
                    { FailMultiplayerSession("PLAYER_STATE_POSITION_VERIFY", "A replica nao confirmou a posicao/lote do jogador " + sim); return; }
                    snapshot.VerifyPosition = false;
                }
                if (snapshot.VerifyOutfit && elapsed >= 10)
                {
                    if (actor.CurrentOutfitCategory != snapshot.Category || actor.CurrentOutfitIndex != snapshot.Index)
                    { FailMultiplayerSession("PLAYER_STATE_OUTFIT_VERIFY", "A replica nao confirmou a roupa do jogador " + sim); return; }
                    snapshot.VerifyOutfit = false;
                }
                return;
            }
            if (!PlayerStateVectorsValid(snapshot.Position, snapshot.Forward))
            { FailMultiplayerSession("PLAYER_STATE_TRANSFORM", "Estado de posicao/direcao recebido e invalido para o jogador " + sim); return; }
            Lot lot = LotManager.GetLotAtPoint(snapshot.Position);
            if (lot == null || lot.LotId != snapshot.Lot)
            { FailMultiplayerSession("PLAYER_STATE_LOT", "O lote recebido nao corresponde a posicao no save local do jogador " + sim); return; }
            if (!PlayerStateOutfitExists(actor, snapshot.Category, snapshot.Index))
            { FailMultiplayerSession("PLAYER_STATE_OUTFIT", "A roupa recebida nao existe no pacote do jogador " + sim); return; }
            bool position = actor.LotCurrent == null || actor.LotCurrent.LotId != snapshot.Lot || PlayerStateDistanceSquared(actor.Position, snapshot.Position) > 0.0625f;
            bool direction = PlayerStateDistanceSquared(actor.ForwardVector, snapshot.Forward) > 0.0025f;
            bool outfit = actor.CurrentOutfitCategory != snapshot.Category || actor.CurrentOutfitIndex != snapshot.Index;
            snapshot.Applied = true; snapshot.AppliedAt = sPlayerStatePumps;
            if (position) { actor.SetPosition(snapshot.Position); snapshot.VerifyPosition = true; }
            if (!PlayerStateCanReconcile(actor)) { InvalidatePlayerState(sim); return; }
            if (direction) actor.SetForward(snapshot.Forward);
            if (outfit)
            {
                if (!actor.SwitchToOutfitWithoutSpin(snapshot.Category, snapshot.Index))
                { FailMultiplayerSession("PLAYER_STATE_OUTFIT_SWITCH", "O jogo recusou a troca de roupa da replica do jogador " + sim); return; }
                snapshot.VerifyOutfit = true;
            }
            if (position || direction || outfit)
                Log("player-state reconciled sim=" + sim + " seq=" + snapshot.Sequence + " position=" + position + " direction=" + direction + " outfit=" + outfit + " lot=" + snapshot.Lot + " category=" + snapshot.Category + " index=" + snapshot.Index);
        }

        private static void PollPlayerStateMonitor()
        {
            if (!sPlayerStateMonitorArmed || !PlayerModeEnabled || MultiplayerSessionFailed) return;
            if (!sPlayerStateMonitorStarted) StartPlayerStateMonitor();
            try
            {
                ++sPlayerStatePumps;
                SimDescription own;
                if (sPlayerSims.TryGetValue(sPlayerSlot, out own) && own != null && own.CreatedSim != null)
                {
                    Sim owner = own.CreatedSim;
                    if (!PlayerStateCanReconcile(owner))
                    { sPlayerStateOwnerIdlePasses = 0; sPlayerStateOwnerWasIdle = false; InvalidatePlayerState(NetworkSimId(own)); }
                    else if (++sPlayerStateOwnerIdlePasses >= 2 && (!sPlayerStateOwnerWasIdle || sPlayerStatePumps - sPlayerStateLastSent >= PlayerStateSnapshotPumps ||
                        owner.CurrentOutfitCategory != sPlayerStateLastCategory || owner.CurrentOutfitIndex != sPlayerStateLastIndex)) PublishPlayerStateSnapshot(owner);
                }
                foreach (KeyValuePair<ulong, PlayerStateSnapshot> pair in sPlayerStateSnapshots)
                {
                    if (MultiplayerSessionFailed) return;
                    ReconcilePlayerState(pair.Key, pair.Value);
                }
            }
            catch (Exception ex) { FailMultiplayerSession("PLAYER_STATE_MONITOR", ex.GetType().Name + ": " + ex.Message); }
        }
    }
}
