using System;
using System.Collections.Generic;
using System.Globalization;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.Interactions;
using Sims3.SimIFace;
using Sims3.SimIFace.CAS;
using Sims3.SimIFace.CustomContent;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const uint PlayerCheckpointAnnouncement = 0xffffffc7;
        private const uint PlayerRecoveryReady = 0xffffffc8;
        private sealed class PlayerRecoverySnapshot
        {
            public ulong Revision, InventoryGeneration;
            public Lot SpawnLot;
            public string FamilyKey, InventoryManifestKey, InventoryPackageKey;
            public int Funds;
            public Vector3 Position, Forward;
            public OutfitCategories Outfit;
            public int OutfitIndex;
        }
        private static readonly Dictionary<int, ulong> sPlayerIncarnations = new Dictionary<int, ulong>();
        private static readonly Dictionary<int, bool> sRecoveryExpectedPeers = new Dictionary<int, bool>();
        private static readonly Dictionary<int, string> sRecoveryPeerFamilies = new Dictionary<int, string>();
        private static readonly Dictionary<int, ulong> sImportedPlayerContentIds = new Dictionary<int, ulong>();
        private static string sRecoverySession;
        private static bool sRecoveryBootstrapLoaded, sPlayerRestoring, sPlayerRecoveryApplied, sRecoveryReadySent, sRecoveryReadyAcknowledged;
        private static PlayerRecoverySnapshot sOwnRecovery;
        private static ulong sPlayerCheckpointCounter, sPlayerCheckpointPending, sPlayerCheckpointCommitted;
        private static ulong sPlayerCheckpointPendingChecksum;
        private static DateTime sPlayerCheckpointAt;
        private static ulong sPlayerCheckpointFingerprint;
        private static bool sPlayerCheckpointPublishing;
        private static int sRecoveryProgress;

        private static void ReportRecoveryProgress(int stage)
        {
            if (stage <= sRecoveryProgress) return;
            sRecoveryProgress = stage;
            Log("launcher stage=" + stage);
        }

        private static ulong PlayerIncarnation(int slot)
        { ulong value; return sPlayerIncarnations.TryGetValue(slot, out value) ? value : 1; }
        private static ulong OwnPlayerIncarnation { get { return PlayerIncarnation(sPlayerSlot); } }
        private static ulong EpochRevision(ulong localCount)
        {
            if (!PlayerNetworkTransportEnabled) return localCount;
            if (localCount > UInt32.MaxValue || OwnPlayerIncarnation == 0 || OwnPlayerIncarnation > UInt32.MaxValue)
                throw new InvalidOperationException("player incarnation/revision exceeds wire identity");
            return (OwnPlayerIncarnation << 32) | localCount;
        }
        private static bool PlayerExpectedConnected(int slot)
        { bool expected; return !sRecoveryExpectedPeers.TryGetValue(slot, out expected) || expected; }
        private static bool PlayerRecoveryApplied { get { return !PlayerNetworkTransportEnabled || !sPlayerRestoring || sPlayerRecoveryApplied; } }
        private static void StopPlayerRecovery()
        {
            sRecoveryProgress = 0;
            sPlayerIncarnations.Clear(); sRecoveryExpectedPeers.Clear(); sRecoveryPeerFamilies.Clear(); sImportedPlayerContentIds.Clear();
            sRecoverySession = null; sRecoveryBootstrapLoaded = sPlayerRestoring = sPlayerRecoveryApplied = sRecoveryReadySent = sRecoveryReadyAcknowledged = sPlayerCheckpointPublishing = false;
            sOwnRecovery = null; sPlayerCheckpointCounter = sPlayerCheckpointPending = sPlayerCheckpointCommitted = sPlayerCheckpointPendingChecksum = 0;
            sPlayerCheckpointAt = DateTime.MinValue; sPlayerCheckpointFingerprint = 0;
        }
        private static string PlayerFamilyKey(int slot)
        { return "player-" + slot + (PlayerNetworkTransportEnabled ? "-" + PlayerIncarnation(slot) : String.Empty) + ".package"; }
        private static string PeerPlayerFamilyKey(int slot)
        { string key; return sRecoveryPeerFamilies.TryGetValue(slot, out key) && !String.IsNullOrEmpty(key) ? key : PlayerFamilyKey(slot); }
        private static string RecoveryArtifactPath(string relative)
        {
            if (String.IsNullOrEmpty(relative) || relative.StartsWith("/") || relative.StartsWith("\\") || relative.IndexOf(':') >= 0)
                throw new InvalidOperationException("invalid recovery artifact key");
            string value = relative.Replace('/', '\\');
            foreach (string piece in value.Split('\\'))
                if (piece.Length == 0 || piece == "." || piece == "..") throw new InvalidOperationException("invalid recovery artifact component");
            return sPlayerSessionDirectory + "\\" + value;
        }
        private static ulong RecoveryNumber(WireReader reader)
        { return UInt64.Parse(reader.Token(), CultureInfo.InvariantCulture); }
        private static bool RecoveryBoolean(WireReader reader)
        { string value = reader.Token(); if (value != "0" && value != "1") throw new InvalidOperationException("invalid recovery boolean"); return value == "1"; }

        private static unsafe void LoadPlayerRecoveryBootstrap()
        {
            if (!PlayerNetworkTransportEnabled) return;
            string source = sPlayerSessionDirectory + "\\client-bootstrap.wire";
            uint attributes = NativeFileRequest(1, source, String.Empty);
            if (attributes == 0xffffffff || (attributes & 0x10) != 0) throw new InvalidOperationException("server recovery bootstrap is missing");
            WireReader reader = new WireReader(ReadInteractionPayloadFile(source));
            if (reader.Token() != "TS3BOOT2") throw new InvalidOperationException("unsupported recovery bootstrap");
            ulong ownIncarnation = RecoveryNumber(reader);
            if (ownIncarnation == 0 || ownIncarnation > UInt32.MaxValue) throw new InvalidOperationException("invalid player incarnation");
            if (sRecoverySession != null && sRecoverySession != sPlayerSessionName)
            { sPlayerIncarnations.Clear(); sRecoveryExpectedPeers.Clear(); sRecoveryPeerFamilies.Clear(); }
            sRecoverySession = sPlayerSessionName;
            sPlayerIncarnations[sPlayerSlot] = ownIncarnation;
            sPlayerRestoring = RecoveryBoolean(reader);
            PlayerRecoverySnapshot snapshot = new PlayerRecoverySnapshot();
            snapshot.Revision = RecoveryNumber(reader); snapshot.FamilyKey = reader.Token();
            snapshot.InventoryManifestKey = reader.Token(); snapshot.InventoryPackageKey = reader.Token(); snapshot.InventoryGeneration = RecoveryNumber(reader);
            snapshot.Funds = Int32.Parse(reader.Token(), CultureInfo.InvariantCulture);
            ulong positionFirst = RecoveryNumber(reader), positionSecond = RecoveryNumber(reader);
            ulong forwardFirst = RecoveryNumber(reader), forwardSecond = RecoveryNumber(reader);
            ulong outfitFirst = RecoveryNumber(reader), outfitSecond = RecoveryNumber(reader);
            for (int slot = 1; slot <= 2; ++slot)
            {
                ulong incarnation = RecoveryNumber(reader); bool expected = RecoveryBoolean(reader);
                if (incarnation > UInt32.MaxValue) throw new InvalidOperationException("invalid peer incarnation");
                if (!sPlayerIncarnations.ContainsKey(slot)) { sPlayerIncarnations[slot] = incarnation; sRecoveryExpectedPeers[slot] = expected; }
            }
            for (int slot = 1; slot <= 2; ++slot)
            {
                string family = reader.Token();
                if (!String.IsNullOrEmpty(family)) { RecoveryArtifactPath(family); sRecoveryPeerFamilies[slot] = family; }
            }
            reader.End();
            sRecoveryExpectedPeers[sPlayerSlot] = true;
            sPlayerRecoveryApplied = !sPlayerRestoring; sRecoveryReadySent = sRecoveryReadyAcknowledged = false;
            sPlayerCheckpointCounter = sPlayerCheckpointPending = sPlayerCheckpointCommitted = 0;
            sPlayerCheckpointAt = DateTime.MinValue; sPlayerCheckpointFingerprint = 0;
            if (sPlayerRestoring)
            {
                if (snapshot.Revision == 0 || snapshot.InventoryGeneration == 0 || snapshot.Funds < 0 || snapshot.Funds > 99999999)
                    throw new InvalidOperationException("incomplete server recovery checkpoint");
                RecoveryArtifactPath(snapshot.FamilyKey); RecoveryArtifactPath(snapshot.InventoryManifestKey); RecoveryArtifactPath(snapshot.InventoryPackageKey);
                uint x = (uint)positionFirst, y = (uint)(positionFirst >> 32), z = (uint)positionSecond;
                uint fx = (uint)forwardFirst, fz = (uint)(forwardFirst >> 32), fy = (uint)forwardSecond;
                snapshot.Position = new Vector3(*(float*)&x, *(float*)&y, *(float*)&z);
                snapshot.Forward = new Vector3(*(float*)&fx, *(float*)&fy, *(float*)&fz);
                uint outfit = (uint)outfitSecond, category = outfit >> 16;
                if (category > 19 || !PlayerStateVectorsValid(snapshot.Position, snapshot.Forward))
                    throw new InvalidOperationException("invalid recovered transform/outfit");
                snapshot.SpawnLot = LotManager.GetLotAtPoint(snapshot.Position);
                if (snapshot.SpawnLot == null || (outfitFirst != 0 && snapshot.SpawnLot.LotId != outfitFirst))
                    throw new InvalidOperationException("recovered position does not match the saved lot");
                snapshot.Outfit = (OutfitCategories)(1U << (int)category); snapshot.OutfitIndex = (int)(outfit & 0xffff);
                sOwnRecovery = snapshot;
                // The restored checkpoint was already committed by the server.
                // Fresh clients, in contrast, must publish their first one.
                sPlayerCheckpointCommitted = snapshot.Revision;
            }
            else sOwnRecovery = null;
            sRecoveryBootstrapLoaded = true;
            Log("player recovery bootstrap incarnation=" + ownIncarnation + " restoring=" + sPlayerRestoring + " checkpoint=" + snapshot.Revision);
        }

        private static SimDescription ImportStoredPlayerHousehold(int slot, string source)
        {
            ulong incarnation = PlayerIncarnation(slot);
            SimDescription existing;
            if (sPlayerSims.TryGetValue(slot, out existing)) return existing;
            if (!PlayerFileExists(source)) return null;
            if (IsPlayerDisconnected(slot) || PlayerIncarnation(slot) != incarnation) return null;
            Lot home = sPlayerLots[slot];
            if (home.Household != null) throw new InvalidOperationException("recovered home is occupied");
            string package = "TS3MP_" + sPlayerSessionName + "_" + slot + "_" + PlayerIncarnation(slot) + ".package";
            if (!NativeCopyFile(source, sPlayerLibrary + "\\" + package)) throw new InvalidOperationException("native copy recovery family failed");
            if (IsPlayerDisconnected(slot) || PlayerIncarnation(slot) != incarnation) return null;
            ulong contentId = DownloadContent.ImportHouseholdContentsFromExportBin(package);
            if (contentId == 0) throw new InvalidOperationException("recovered family package could not be opened");
            HouseholdContents contents = new HouseholdContents();
            bool adopted = false;
            try
            {
                if (!DownloadContent.ImportHouseholdContents(contents, contentId)) throw new InvalidOperationException("recovered family import failed");
                Household house = contents.Household;
                if (IsPlayerDisconnected(slot) || PlayerIncarnation(slot) != incarnation)
                { if (house != null) house.Destroy(); return null; }
                if (house == null || house.SimDescriptions.Count != 1 || house.BioText != PlayerMarker(slot))
                    throw new InvalidOperationException("recovered family identity/member count mismatch");
                // Register before any yielding instantiate. A later poll reuses
                // this description instead of importing a duplicate household.
                sPlayerHouseholds[slot] = house; sPlayerSims[slot] = house.SimDescriptions[0];
                sImportedPlayerContentIds[slot] = contentId;
                adopted = true;
                home.MoveIn(house);
                return house.SimDescriptions[0];
            }
            catch
            {
                if (contents.Household != null && !sPlayerHouseholds.ContainsKey(slot)) contents.Household.Destroy();
                throw;
            }
            finally { if (!adopted) DownloadContent.DeleteHouseholdContents(contentId); }
        }

        private static void ReleaseImportedPlayerContent(int slot)
        {
            ulong content;
            if (!sImportedPlayerContentIds.TryGetValue(slot, out content)) return;
            sImportedPlayerContentIds.Remove(slot);
            DownloadContent.DeleteHouseholdContents(content);
        }

        private static void RequestPlayerRecoveryCheckpoint() { sPlayerCheckpointAt = DateTime.MinValue; }

        private static bool ApplyOwnPlayerRecovery(Sim actor)
        {
            if (!sPlayerRestoring || sPlayerRecoveryApplied) return true;
            if (actor == null || !PlayerStateCanReconcile(actor)) return false;
            if (!RestoreOwnNetworkInventory(actor, sOwnRecovery.InventoryGeneration, sOwnRecovery.InventoryManifestKey, sOwnRecovery.InventoryPackageKey)) return false;
            if (!PlayerStateOutfitExists(actor, sOwnRecovery.Outfit, sOwnRecovery.OutfitIndex))
                throw new InvalidOperationException("recovered outfit is not present in the family package");
            actor.Household.SetFamilyFunds(sOwnRecovery.Funds, false);
            if (!actor.SwitchToOutfitWithoutSpin(sOwnRecovery.Outfit, sOwnRecovery.OutfitIndex)) throw new InvalidOperationException("recovered outfit switch failed");
            actor.SetPosition(sOwnRecovery.Position); actor.SetForward(sOwnRecovery.Forward);
            if (PlayerStateDistanceSquared(actor.Position, sOwnRecovery.Position) > 0.0625f)
                throw new InvalidOperationException("recovered position was rejected by the engine");
            if (actor.LotCurrent != sOwnRecovery.SpawnLot) return false;
            sPlayerRecoveryApplied = true;
            Log("player recovery applied sim=" + NetworkSimId(actor.SimDescription) + " incarnation=" + OwnPlayerIncarnation + " checkpoint=" + sOwnRecovery.Revision +
                " lot=" + actor.LotCurrent.LotId + " position=" + actor.Position + " forward=" + actor.ForwardVector);
            return true;
        }

        private static void ReceivePlayerRejoined(ulong sim, ulong incarnation, ulong checkpointRevision)
        {
            if (!PlayerNetworkTransportEnabled || sim <= PlayerNetworkBase || sim > PlayerNetworkBase + 2 || incarnation == 0 || incarnation > UInt32.MaxValue) return;
            int slot = (int)(sim - PlayerNetworkBase); ulong previous;
            if (sPlayerIncarnations.TryGetValue(slot, out previous) && incarnation <= previous) return;
            if (sRecoveryBootstrapLoaded && slot == sPlayerSlot && incarnation != OwnPlayerIncarnation)
            { FailMultiplayerSession("RECOVERY_REPLACED_CLIENT", "Esta conexao foi substituida por uma recuperacao mais recente."); return; }
            if (PlayerModeEnabled && slot != sPlayerSlot && sPlayerSims.ContainsKey(slot)) ReceivePlayerDisconnect(sim);
            sPlayerIncarnations[slot] = incarnation; sRecoveryExpectedPeers[slot] = true;
            sRecoveryPeerFamilies.Remove(slot);
            sDisconnectedPlayerSlots.Remove(slot);
            if (!PlayerModeEnabled || slot == sPlayerSlot) return;
            OnPlayerIncarnationChanged(slot, previous, incarnation);
            if (!sPlayerLots.ContainsKey(slot))
            {
                List<Lot> available = new List<Lot>();
                foreach (Lot lot in LotManager.AllLots)
                    if (lot != null && lot.IsResidentialLot && !lot.IsWorldLot && lot.Household == null && !sPlayerLots.ContainsValue(lot)) available.Add(lot);
                available.Sort(delegate(Lot left, Lot right) { return left.LotId.CompareTo(right.LotId); });
                if (available.Count == 0) throw new InvalidOperationException("no home is available for the returning player");
                sPlayerLots[slot] = available[0];
            }
            ResetNetworkInventoryOwner(sim);
            sPlayerPlaced.Remove(slot); sPlayerArrivalEffects.Remove(slot);
            sPlayerSpawnPositions.Remove(slot); sPlayerSpawnForwards.Remove(slot);
            sPendingPlayerImports[slot] = true;
            QueuePlayerBootstrapTask();
            Log("player rejoined slot=" + slot + " incarnation=" + incarnation + " checkpoint=" + checkpointRevision);
        }

        private static void ReceivePlayerCheckpoint(ulong sim, ulong revision, ulong checksum)
        {
            if (sim == PlayerNetworkBase + (ulong)sPlayerSlot && revision == sPlayerCheckpointPending)
            {
                if (checksum == 0)
                {
                    sPlayerCheckpointPending = sPlayerCheckpointPendingChecksum = 0;
                    sPlayerCheckpointAt = DateTime.UtcNow.AddSeconds(-9);
                    Log("player checkpoint deferred by server revision=" + revision);
                    return;
                }
                if (checksum != sPlayerCheckpointPendingChecksum) { FailMultiplayerSession("RECOVERY_CHECKPOINT_COMMIT", "O servidor confirmou um checkpoint diferente do publicado."); return; }
                sPlayerCheckpointCommitted = revision; sPlayerCheckpointPending = 0; Log("player checkpoint server-committed revision=" + revision);
            }
        }

        private static void ReceivePlayerRecovery(uint type, ulong sim, ulong actor, ulong target)
        {
            if (type == 0xffffffc3) ReceivePlayerRejoined(sim, actor, target);
            else if (type == PlayerCheckpointAnnouncement) ReceivePlayerCheckpoint(sim, actor, target);
            else if (type == PlayerRecoveryReady && sim == PlayerNetworkBase + (ulong)sPlayerSlot &&
                actor == OwnPlayerIncarnation && sRecoveryReadySent)
            { sRecoveryReadyAcknowledged = true; ReportRecoveryProgress(5); }
        }

        private static bool EnsurePlayerRecoveryReady()
        {
            if (!PlayerNetworkTransportEnabled) return true;
            if (sRecoveryReadySent) return true;
            if (!PlayerBootstrapComplete || !NetworkClockReadyForCommand || sPlayerCheckpointCommitted == 0) return false;
            if (!PublishShared(PlayerRecoveryReady, PlayerNetworkBase + (ulong)sPlayerSlot, OwnPlayerIncarnation, sOwnRecovery == null ? 0 : sOwnRecovery.Revision)) return false;
            sRecoveryReadySent = true;
            return true;
        }

        private static void PollPlayerRecovery()
        {
            if (!PlayerNetworkTransportEnabled || !sRecoveryBootstrapLoaded || !PlayerModeEnabled || MultiplayerSessionFailed) return;
            ReportRecoveryProgress(1);
            // The command barrier still requires both Sims. An established
            // survivor can checkpoint its own settled household while the new
            // peer is loading. All local and server claim checks still apply.
            if (!PlayerBootstrapComplete && !(sRecoveryReadyAcknowledged && sPlayerSelected && sPlayerExported && PlayerRecoveryApplied)) return;
            ReportRecoveryProgress(2);
            if (!NetworkClockReadyForCommand) return;
            ReportRecoveryProgress(3);
            if (sPlayerCheckpointCommitted != 0) ReportRecoveryProgress(4);
            EnsurePlayerRecoveryReady();
            // Keep readiness immediate, but inspect queues/inventory only when
            // a checkpoint can actually be attempted on this pump.
            if (sPlayerCheckpointPending != 0 || DateTime.UtcNow - sPlayerCheckpointAt < TimeSpan.FromSeconds(10) || sNetworkInventoryPublishedGeneration == 0) return;
            SimDescription own;
            if (!sPlayerSims.TryGetValue(sPlayerSlot, out own) || own.CreatedSim == null ||
                (!PlayerStateCanReconcile(own.CreatedSim) && !PlayerRecoveryPreparationSafe(own.CreatedSim)) || !CanCommitNetworkInventory(own.CreatedSim)) return;
            if (own.CreatedSim.LotCurrent == null || own.CreatedSim.LotCurrent != LotManager.GetLotAtPoint(own.CreatedSim.Position)) return;
            ulong digest = LogicalNetworkInventoryDigest(own.CreatedSim);
            if (!sNetworkInventoryHasFingerprint || FingerprintNetworkInventory(own.CreatedSim.Inventory) != sNetworkInventoryFingerprint) return;
            ulong stamp = digest ^ (ulong)own.Household.FamilyFunds ^ sNetworkInventoryPublishedGeneration;
            sPlayerCheckpointAt = DateTime.UtcNow;
            ulong revision = EpochRevision(++sPlayerCheckpointCounter), sim = NetworkSimId(own);
            string familyKey = "checkpoints/" + sim + "-" + revision + ".package";
            sPlayerCheckpointPublishing = true;
            try
            {
            if (!NativeCreateDirectory(RecoveryArtifactPath("checkpoints")))
                throw new InvalidOperationException("native checkpoint directory creation failed");
            string fishing = FishingProgress(own);
            ExportPlayerHouseholdPackage(own.Household, RecoveryArtifactPath(familyKey));
            if ((!PlayerStateCanReconcile(own.CreatedSim) && !PlayerRecoveryPreparationSafe(own.CreatedSim)) ||
                !CanCommitNetworkInventory(own.CreatedSim) || !NetworkClockReadyForCommand || LogicalNetworkInventoryDigest(own.CreatedSim) != digest ||
                FingerprintNetworkInventory(own.CreatedSim.Inventory) != sNetworkInventoryFingerprint || FishingProgress(own) != fishing) return;
            Sim actor = own.CreatedSim;
            WireWriter writer = new WireWriter(); writer.Token("TS3CHECK1");
            writer.Token(sim.ToString(CultureInfo.InvariantCulture)); writer.Token(OwnPlayerIncarnation.ToString(CultureInfo.InvariantCulture)); writer.Token(revision.ToString(CultureInfo.InvariantCulture));
            writer.Token(familyKey); writer.Token(sNetworkInventoryPublishedGeneration.ToString(CultureInfo.InvariantCulture));
            writer.Token("inventory/" + sim + "-" + sNetworkInventoryPublishedGeneration + ".wire"); writer.Token("inventory/" + sim + "-" + sNetworkInventoryPublishedGeneration + ".package");
            writer.Token(own.Household.FamilyFunds.ToString(CultureInfo.InvariantCulture));
            foreach (float value in new float[] { actor.Position.x, actor.Position.y, actor.Position.z, actor.ForwardVector.x, actor.ForwardVector.y, actor.ForwardVector.z }) writer.Token(value.ToString("R", CultureInfo.InvariantCulture));
            writer.Token(((uint)actor.CurrentOutfitCategory).ToString(CultureInfo.InvariantCulture)); writer.Token(actor.CurrentOutfitIndex.ToString(CultureInfo.InvariantCulture)); writer.Token(digest.ToString(CultureInfo.InvariantCulture));
            writer.Token(actor.LotCurrent == null ? "0" : actor.LotCurrent.LotId.ToString(CultureInfo.InvariantCulture));
            if (fishing != null) writer.Token(fishing);
            string payload = writer.Text.ToString();
            WriteInteractionPayloadFile(RecoveryArtifactPath("checkpoints/" + sim + "-" + revision + ".wire"), payload);
            // FIFO puts the normal canonical transform before this checkpoint.
            // During an initial unstarted prelude, the manifest's explicit lot
            // still provides the same safe bootstrap information.
            PublishPlayerStateSnapshot(actor);
            ulong checksum = WireHash(payload);
            if (PublishShared(PlayerCheckpointAnnouncement, sim, revision, checksum))
            { sPlayerCheckpointPending = revision; sPlayerCheckpointPendingChecksum = checksum; sPlayerCheckpointFingerprint = stamp; }
            }
            finally { sPlayerCheckpointPublishing = false; }
        }

        private static bool PlayerRecoveryPreparationSafe(Sim actor)
        {
            if (!PlayerNetworkTransportEnabled || sRecoveryReadySent || actor == null || actor.SimDescription == null ||
                !IsLocalPlayerSim(actor.SimDescription) || actor.HasBeenDestroyed || actor.InteractionQueue == null || actor.IsRouting ||
                actor.Posture == null || actor.Standing == null || actor.Posture != actor.Standing ||
                (actor.RoutingComponent != null && actor.RoutingComponent.RoutingParent != null) || InventoryHasInUseItems(actor.Inventory)) return false;
            ulong sim = NetworkSimId(actor.SimDescription);
            foreach (WireAction action in sWireActions.Values)
                if (!action.Released && action.Participants.Contains(sim) && action.Started) return false;
            foreach (InteractionInstance interaction in SnapshotWireQueue(actor))
            {
                WireAction action = MatchWireMember(actor, interaction);
                if (action == null || action.Started) return false;
            }
            return true;
        }
    }
}
