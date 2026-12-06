using System;
using System.Collections.Generic;
using System.Globalization;
using Sims3.Gameplay;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.Interactions;
using Sims3.Gameplay.Interfaces;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const uint WireGroupDrained = 0xffffffc0;
        private const uint WireServerFinalized = 0xffffffc4;

        private static ulong WireInteractionSourceId(InteractionInstance interaction)
        {
            if (interaction == null) return 0;
            return PlayerNetworkTransportEnabled ? EpochRevision(interaction.Id) : interaction.Id;
        }

        private static bool WireSourceIncarnationCurrent(ulong sim, ulong source)
        {
            if (!PlayerNetworkTransportEnabled) return true;
            if (sim <= PlayerNetworkBase || sim > PlayerNetworkBase + 2) return false;
            return (uint)(source >> 32) == PlayerIncarnation((int)(sim - PlayerNetworkBase));
        }

        private static void AddWireResourceClaim(Dictionary<string, bool> claims, string kind, ulong id)
        {
            if (id != 0 && id != UInt64.MaxValue) claims[kind + ":" + id.ToString(CultureInfo.InvariantCulture)] = true;
        }

        private static void AddWireObjectClaims(Dictionary<string, bool> claims, IGameObject item)
        {
            if (item == null || item is Lot || item is Terrain) return;
            Sim sim = item as Sim;
            if (sim != null && sim.SimDescription != null)
            { AddWireResourceClaim(claims, "sim", NetworkSimId(sim.SimDescription)); return; }
            ulong origin, token;
            if (TryGetNetworkInventoryIdentity(item, out origin, out token))
                claims["item:" + origin.ToString(CultureInfo.InvariantCulture) + ":" + token.ToString(CultureInfo.InvariantCulture)] = true;
            else AddWireResourceClaim(claims, "object", NetworkObjectId(item));
            // Logical token origin need not be the present inventory owner.
            for (int depth = 0; item != null && depth < 16; ++depth)
            {
                Inventory inventory = Inventory.ParentInventory(item);
                if (inventory == null) break;
                Sim owner = inventory.Owner as Sim;
                if (owner != null && owner.SimDescription != null)
                { AddWireResourceClaim(claims, "sim", NetworkSimId(owner.SimDescription)); break; }
                item = inventory.Owner;
            }
        }

        private static void PrepareWireResourceClaims(PendingWireAction proposal, InteractionInstance interaction)
        {
            if (!PlayerNetworkTransportEnabled || proposal.Claims != null) return;
            ulong sim = proposal.SimId, source = proposal.SourceId;
            Dictionary<string, bool> claims = new Dictionary<string, bool>();
            AddWireResourceClaim(claims, "sim", sim);
            WireAction action = GetWireAction(sim, source);
            foreach (ulong participant in action.Participants) AddWireResourceClaim(claims, "sim", participant);
            if (interaction != null)
            {
                AddWireObjectClaims(claims, interaction.Target);
                LiveBuy purchase = interaction as LiveBuy;
                if (purchase != null)
                    AddWireResourceClaim(claims, "object", 0x54534c0000000000UL |
                        (purchase.PurchaseLot & LiveBuyObjectMask));
                if (interaction.SelectedObjects != null)
                    foreach (object selected in interaction.SelectedObjects)
                    {
                        SimDescription description = selected as SimDescription;
                        if (description != null) AddWireResourceClaim(claims, "sim", NetworkSimId(description));
                        else AddWireObjectClaims(claims, selected as IGameObject);
                    }
            }
            if (claims.Count > 1024) throw new InvalidOperationException("interaction resource claims exceed limit");
            List<string> ordered = new List<string>(claims.Keys); ordered.Sort(StringComparer.Ordinal);
            WireWriter writer = new WireWriter(); writer.Token("TS3CLAIM1");
            writer.Token(sim.ToString(CultureInfo.InvariantCulture)); writer.Token(source.ToString(CultureInfo.InvariantCulture));
            writer.Token(WireHash(proposal.Payload).ToString(CultureInfo.InvariantCulture)); writer.Count(ordered.Count);
            foreach (string claim in ordered) writer.Token(claim);
            // Ring backpressure may retry this proposal. Metadata must stay
            // byte-identical to the immutable artifact from its first attempt.
            proposal.Claims = writer.Text.ToString();
        }

        private static bool PrepareServerWireMember(InteractionInstance interaction, ulong sim, ulong source)
        {
            if (!PlayerNetworkTransportEnabled) return true;
            WireAction action = FindWireAction(sim, source);
            if (!WireSourceIncarnationCurrent(sim, source) || (action != null && action.ServerFinalized))
            {
                if (action != null) StopWireMember(interaction, ExitReason.CanceledByScript, true);
                Log("rich continuation blocked after server finalization sim=" + sim + " id=" + source + " local=" + interaction.Id);
                return false;
            }
            return !IsWireActionStopped(sim, source);
        }

        private static void FlushWireDrainedReceipts()
        {
            if (!PlayerNetworkTransportEnabled || MultiplayerSessionFailed) return;
            foreach (WireAction action in new List<WireAction>(sWireActions.Values))
            {
                if (!action.DrainQueued || action.DrainPublished || !action.Released || !action.ServerAdmitted) continue;
                SimDescription owner = FindNetworkSim(action.Sim);
                Sim actor = owner == null ? null : owner.CreatedSim;
                string posture = actor == null || actor.HasBeenDestroyed || actor.Posture == null ? null : actor.Posture.GetType().FullName;
                uint sample = 1;
                if (posture != null)
                    sample |= 2U | ((uint)WireHash(posture) & 0x3fffffffU) << 2;
                if (!PublishShared(WireGroupDrained, action.Sim, action.Id, ((ulong)(uint)sPlayerSlot << 32) | sample)) break;
                action.DrainPublished = true;
                Log("rich group local-drained sim=" + action.Sim + " id=" + action.Id + " reporter=" + sPlayerSlot +
                    " posture=" + (posture ?? "unknown") + " sample=" + sample);
                // A replica can fail while importing the resulting inventory
                // before it receives C4. Keep its settled local sample at C0.
                ObservePlayerProfiles("drain", action.Sim, action.Id, 0);
            }
        }

        private static void ReceiveServerActionFinalized(ulong sim, ulong source, ulong order)
        {
            if (!PlayerNetworkTransportEnabled || !WireSourceIncarnationCurrent(sim, source)) return;
            WireAction action = GetWireAction(sim, source);
            if (action.ServerFinalized) return;
            action.ServerFinalized = true;
            for (int index = sWireStatuses.Count - 1; index >= 0; --index)
                if (sWireStatuses[index].Sim == sim && sWireStatuses[index].Id == source) sWireStatuses.RemoveAt(index);
            // Server finality is independent of owner-completed hints. Old root
            // children cannot reopen the resource lease after another admission.
            StopWireGroup(action, action.Terminal == 4 ? 4U : 3U);
            Log("rich group server-finalized sim=" + sim + " id=" + source + " order=" + order);
            if (action.ServerAdmitted && action.DrainPublished)
                ObservePlayerProfiles("action", sim, source, order);
            RequestPlayerRecoveryCheckpoint();
        }

        private static void ResetWireOwnerForIncarnation(ulong sim)
        {
            foreach (WireAction action in new List<WireAction>(sWireActions.Values))
            {
                if (action.Sim != sim && !action.Participants.Contains(sim)) continue;
                action.Terminal = 3; action.ServerFinalized = true;
                StopWireGroup(action, 3);
                for (int index = sWireStatuses.Count - 1; index >= 0; --index)
                    if (sWireStatuses[index].Sim == action.Sim && sWireStatuses[index].Id == action.Id) sWireStatuses.RemoveAt(index);
            }
            DiscardStoppedWireReplays(sim);
        }

        private static bool NetworkClockCanRebasePlayers()
        {
            if (!PlayerModeEnabled || sPlayerSims.Count == 0) return false;
            foreach (SimDescription description in sPlayerSims.Values)
            {
                Sim actor = description == null ? null : description.CreatedSim;
                if (actor == null || actor.HasBeenDestroyed || actor.InteractionQueue == null || actor.IsRouting ||
                    actor.Standing == null || actor.Posture != actor.Standing ||
                    (actor.RoutingComponent != null && actor.RoutingComponent.RoutingParent != null)) return false;
                if (PlayerStateCanReconcile(actor)) continue;
                ulong sim = NetworkSimId(description);
                foreach (WireAction action in sWireActions.Values)
                    if (!action.Released && action.Started && action.Participants.Contains(sim)) return false;
                foreach (InteractionInstance item in SnapshotWireQueue(actor))
                {
                    WireAction action = MatchWireMember(actor, item);
                    if (action == null || action.Started || action.ServerFinalized) return false;
                }
                InteractionInstance current = actor.CurrentInteraction;
                if (current != null)
                {
                    WireAction action = MatchWireMember(actor, current);
                    if (action == null || action.Started || action.ServerFinalized) return false;
                }
            }
            return true;
        }
    }
}
