using System;
using System.Collections.Generic;
using System.Globalization;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.CAS;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const uint ServerStateReport = 0xffffffc5, ServerStateRepair = 0xffffffc6;
        private sealed class PendingServerRepair
        {
            public ulong Sim, Revision, InventoryGeneration;
            public string ManifestKey, PackageKey, Digest;
            public int Funds;
            public ulong[] First = new ulong[3], Second = new ulong[3];
            public bool Installed, InventoryRequested;
        }
        private static readonly Dictionary<ulong, PendingServerRepair> sServerRepairs = new Dictionary<ulong, PendingServerRepair>();
        private static ulong sServerReportSequence;
        private static DateTime sServerReportAt;
        private static bool sApplyingServerRepair;
        private static bool ServerRepairPending(ulong sim) { return sServerRepairs.ContainsKey(sim); }

        private static ulong NextEpochSequence(ref ulong sequence)
        {
            if (PlayerNetworkTransportEnabled)
            {
                if ((sequence >> 32) != OwnPlayerIncarnation) sequence = EpochRevision(0);
                if ((uint)sequence == UInt32.MaxValue) throw new InvalidOperationException("connection revision counter exhausted");
            }
            if (sequence == UInt64.MaxValue) throw new InvalidOperationException("revision counter exhausted");
            return ++sequence;
        }

        private static void ResetServerDivergence()
        { sServerRepairs.Clear(); sServerReportSequence = 0; sServerReportAt = DateTime.MinValue; sApplyingServerRepair = false; }

        private static void OnPlayerIncarnationChanged(int slot, ulong previous, ulong current)
        {
            ulong sim = PlayerNetworkBase + (ulong)slot;
            ResetWireOwnerForIncarnation(sim);
            sPlayerStateSnapshots.Remove(sim); sServerRepairs.Remove(sim);
            sInteractionTraceReceived.Remove(sim); sInteractionTraceReceivedHashes.Remove(sim);
            sPlayerFundsSnapshots.Remove(sim);
            foreach (string key in new List<string>(sPlayerRelationshipSnapshots.Keys))
            {
                PlayerRelationshipSnapshot item = sPlayerRelationshipSnapshots[key];
                if (item.A == sim || item.B == sim) sPlayerRelationshipSnapshots.Remove(key);
            }
            sPlayerRelationshipReporterSequences.Clear();
            Log("server incarnation advanced slot=" + slot + " previous=" + previous + " current=" + current);
        }

        private static void ReceiveServerRepair(ulong sim, ulong revision, ulong checksum)
        {
            if (!PlayerNetworkTransportEnabled || MultiplayerSessionFailed || IsPlayerDisconnected(sim)) return;
            try
            {
                PendingServerRepair previous;
                if (sServerRepairs.TryGetValue(sim, out previous) && previous.Revision >= revision) return;
                string payload = ReadInteractionPayloadFile(sPlayerSessionDirectory + "\\control\\repair-" + sim + "-" + revision + ".wire");
                if (WireHash(payload) != checksum) throw new InvalidOperationException("server repair checksum mismatch");
                WireReader reader = new WireReader(payload);
                string kind = reader.Token();
                if ((kind != "TS3REPAIR1" && kind != "TS3FISHXP1") || UInt64.Parse(reader.Token(), CultureInfo.InvariantCulture) != sim ||
                    UInt64.Parse(reader.Token(), CultureInfo.InvariantCulture) != revision) throw new InvalidOperationException("server repair identity mismatch");
                if (kind == "TS3FISHXP1")
                {
                    ulong generation = UInt64.Parse(reader.Token(), CultureInfo.InvariantCulture);
                    uint sequence = UInt32.Parse(reader.Token(), CultureInfo.InvariantCulture);
                    string expected = reader.Token(), desired = reader.Token(); reader.End();
                    if (sim <= PlayerNetworkBase || sim > PlayerNetworkBase + 2 || sim == PlayerNetworkBase + (ulong)sPlayerSlot ||
                        IsPlayerDisconnected(sim) || (generation >> 32) != PlayerIncarnation((int)(sim - PlayerNetworkBase)) ||
                        AppliedNetworkInventoryGeneration(sim) != generation || ServerRepairPending(sim)) return;
                    PlayerStateSnapshot state;
                    SimDescription description = FindNetworkSim(sim);
                    if (description != null && description.CreatedSim != null && PlayerStateCanReconcile(description.CreatedSim) &&
                        sPlayerStateSnapshots.TryGetValue(sim, out state) && state.Mask == 7 && !state.Invalidated && state.Sequence == sequence)
                        ApplyFishingProgress(description, expected, desired);
                    return;
                }
                PendingServerRepair repair = new PendingServerRepair { Sim = sim, Revision = revision };
                repair.InventoryGeneration = UInt64.Parse(reader.Token(), CultureInfo.InvariantCulture);
                repair.ManifestKey = reader.Token(); repair.PackageKey = reader.Token();
                repair.Funds = Int32.Parse(reader.Token(), CultureInfo.InvariantCulture);
                for (int index = 0; index < 3; ++index)
                { repair.First[index] = UInt64.Parse(reader.Token(), CultureInfo.InvariantCulture); repair.Second[index] = UInt64.Parse(reader.Token(), CultureInfo.InvariantCulture); }
                repair.Digest = reader.Token(); reader.End();
                if (repair.Funds < 0 || repair.Funds > 99999999 || sim <= PlayerNetworkBase || sim > PlayerNetworkBase + 2)
                    throw new InvalidOperationException("server repair fields invalid");
                int slot = (int)(sim - PlayerNetworkBase);
                if (repair.InventoryGeneration != 0 && (repair.InventoryGeneration >> 32) != PlayerIncarnation(slot)) return;
                if (!String.IsNullOrEmpty(repair.ManifestKey)) RecoveryArtifactPath(repair.ManifestKey);
                if (!String.IsNullOrEmpty(repair.PackageKey)) RecoveryArtifactPath(repair.PackageKey);
                sServerRepairs[sim] = repair;
                Log("server repair received sim=" + sim + " revision=" + revision);
            }
            catch (Exception error) { FailMultiplayerSession("SERVER_REPAIR_RECEIVE", error.GetType().Name + ": " + error.Message); }
        }

        private static void PollServerDivergence()
        {
            if (!PlayerNetworkTransportEnabled || !PlayerModeEnabled || MultiplayerSessionFailed) return;
            try
            {
                foreach (PendingServerRepair repair in new List<PendingServerRepair>(sServerRepairs.Values))
                {
                    SimDescription description = FindNetworkSim(repair.Sim);
                    if (description == null || description.CreatedSim == null || !PlayerStateCanReconcile(description.CreatedSim)) continue;
                    Sim actor = description.CreatedSim;
                    PlayerStateSnapshot newer;
                    uint sequence = (uint)(repair.Second[0] >> 32);
                    if (sPlayerStateSnapshots.TryGetValue(repair.Sim, out newer) &&
                        (newer.Invalidated || PlayerStateSequenceNewer(newer.Sequence, sequence)))
                    { sServerRepairs.Remove(repair.Sim); continue; }
                    if (!repair.InventoryRequested && repair.InventoryGeneration != 0 && !String.IsNullOrEmpty(repair.Digest) &&
                        LogicalNetworkInventoryDigest(actor).ToString(CultureInfo.InvariantCulture) != repair.Digest)
                    {
                        string manifest = ReadInteractionPayloadFile(RecoveryArtifactPath(repair.ManifestKey));
                        repair.InventoryRequested = RequestCanonicalInventoryRepair(repair.Sim, repair.InventoryGeneration, WireHash(manifest));
                        continue;
                    }
                    if (repair.InventoryRequested && AppliedNetworkInventoryGeneration(repair.Sim) < repair.InventoryGeneration) continue;
                    if (repair.InventoryRequested && LogicalNetworkInventoryDigest(actor).ToString(CultureInfo.InvariantCulture) != repair.Digest)
                    { repair.InventoryRequested = false; continue; }
                    sApplyingServerRepair = true;
                    try
                    {
                        if (!repair.Installed)
                        {
                            sPlayerStateSnapshots.Remove(repair.Sim);
                            ReceivePlayerStateFrame(PlayerStatePosition, repair.Sim, repair.First[0], repair.Second[0]);
                            ReceivePlayerStateFrame(PlayerStateForward, repair.Sim, repair.First[1], repair.Second[1]);
                            ReceivePlayerStateFrame(PlayerStateOutfit, repair.Sim, repair.First[2], repair.Second[2]);
                            if (description.Household != null && description.Household.FamilyFunds != repair.Funds) description.Household.SetFamilyFunds(repair.Funds, false);
                            repair.Installed = true;
                        }
                        PlayerStateSnapshot state;
                        if (sPlayerStateSnapshots.TryGetValue(repair.Sim, out state))
                        {
                            ReconcilePlayerState(repair.Sim, state);
                            if (state.Applied && !state.VerifyPosition && !state.VerifyOutfit)
                            { sServerRepairs.Remove(repair.Sim); Log("server repair applied sim=" + repair.Sim + " revision=" + repair.Revision); }
                        }
                    }
                    finally { sApplyingServerRepair = false; }
                }
                if (DateTime.UtcNow < sServerReportAt || !PlayerBootstrapComplete || !PlayerRecoveryApplied) return;
                sServerReportAt = DateTime.UtcNow.AddSeconds(2);
                ulong reporter = PlayerNetworkBase + (ulong)sPlayerSlot;
                foreach (KeyValuePair<int, SimDescription> pair in sPlayerSims)
                {
                    SimDescription description = pair.Value;
                    if (description == null || description.CreatedSim == null || !PlayerStateCanReconcile(description.CreatedSim)) continue;
                    ulong observed = NetworkSimId(description);
                    PlayerStateSnapshot state;
                    if (!sPlayerStateSnapshots.TryGetValue(observed, out state) || state.Mask != 7 || state.Invalidated) continue;
                    Sim actor = description.CreatedSim;
                    ulong inventory = AppliedNetworkInventoryGeneration(observed);
                    if (inventory == 0 || description.Household == null) continue;
                    ulong revision = EpochRevision(++sServerReportSequence);
                    WireWriter writer = new WireWriter(); writer.Token("TS3STATE1");
                    writer.Token(reporter.ToString(CultureInfo.InvariantCulture)); writer.Token(revision.ToString(CultureInfo.InvariantCulture));
                    writer.Token(observed.ToString(CultureInfo.InvariantCulture)); writer.Token(inventory.ToString(CultureInfo.InvariantCulture));
                    writer.Token(state.Sequence.ToString(CultureInfo.InvariantCulture)); writer.Token(description.Household.FamilyFunds.ToString(CultureInfo.InvariantCulture));
                    writer.Token(actor.Position.x.ToString("R", CultureInfo.InvariantCulture)); writer.Token(actor.Position.y.ToString("R", CultureInfo.InvariantCulture)); writer.Token(actor.Position.z.ToString("R", CultureInfo.InvariantCulture));
                    writer.Token(((uint)actor.CurrentOutfitCategory).ToString(CultureInfo.InvariantCulture)); writer.Token(actor.CurrentOutfitIndex.ToString(CultureInfo.InvariantCulture));
                    writer.Token(LogicalNetworkInventoryDigest(actor).ToString(CultureInfo.InvariantCulture)); writer.Token("1");
                    if (observed != reporter)
                    {
                        string fishing = FishingProgress(description);
                        if (fishing != null) writer.Token(fishing);
                    }
                    string payload = writer.Text.ToString();
                    NativeCreateDirectory(sPlayerSessionDirectory + "\\state");
                    WriteInteractionPayloadFile(sPlayerSessionDirectory + "\\state\\" + reporter + "-" + revision + ".wire", payload);
                    if (PlayerStateCanReconcile(actor)) PublishShared(ServerStateReport, reporter, revision, WireHash(payload));
                }
            }
            catch (Exception error) { FailMultiplayerSession("SERVER_STATE_RECONCILE", error.GetType().Name + ": " + error.Message); }
        }
    }
}
