using System;
using System.Collections.Generic;
using System.Reflection;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.ActorSystems;
using Sims3.Gameplay;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Interactions;
using Sims3.Gameplay.Interfaces;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const uint WireLifecycle = 0xffffffb1;
        private const int WireEmptyPasses = 3;
        private sealed class WireStatus { public ulong Sim, Id; public uint Status; }
        private sealed class WireBinding { public Sim Actor; public ulong Group; }
        private sealed class WireMember { public InteractionInstance Interaction; public Sim Actor; public bool Ended; }
        private sealed class WireAction
        {
            public ulong Sim, Id;
            public bool TransportReady, Started, StartPublished, Failed, Released, OwnerCompleted;
            public bool ServerAdmitted, DrainQueued, DrainPublished, ServerFinalized, DriveExitPending;
            public int EmptyPasses;
            public uint Terminal;
            public readonly List<ulong> Participants = new List<ulong>();
            public readonly List<WireBinding> Bindings = new List<WireBinding>();
            public readonly List<WireMember> Members = new List<WireMember>();
        }
        private static readonly List<WireStatus> sWireStatuses = new List<WireStatus>();
        private static readonly Dictionary<string, WireAction> sWireActions = new Dictionary<string, WireAction>();
        private static readonly Dictionary<InteractionInstance, WireAction> sWireMemberActions = new Dictionary<InteractionInstance, WireAction>();
        private static readonly Dictionary<string, WireAction> sWireGroupActions = new Dictionary<string, WireAction>();
        private static readonly Dictionary<ulong, int> sWirePositionLocks = new Dictionary<ulong, int>();
        private static readonly FieldInfo sWireRunningStack = typeof(InteractionQueue).GetField(
            "mRunningInteractions", BindingFlags.Instance | BindingFlags.NonPublic);
        private static int sApplyingWireStops;

        private static void ResetWireLifecycle()
        { sWireStatuses.Clear(); sWireActions.Clear(); sWireMemberActions.Clear(); sWireGroupActions.Clear(); sWirePositionLocks.Clear(); sApplyingWireStops = 0; }

        private static WireAction FindWireAction(ulong sim, ulong id)
        {
            WireAction action;
            return sWireActions.TryGetValue(sim + ":" + id, out action) ? action : null;
        }

        private static WireAction GetWireAction(ulong sim, ulong id)
        {
            WireAction action = FindWireAction(sim, id);
            if (action != null) return action;
            SimDescription description = FindNetworkSim(sim);
            // An out-of-order lifecycle receipt must not lock a Sim before its
            // inventory baseline and original command have been admitted.
            action = new WireAction { Sim = sim, Id = id, Released = true, TransportReady = description != null && !IsLocalPlayerSim(description) };
            sWireActions.Add(sim + ":" + id, action);
            AddWireParticipant(action, sim);
            return action;
        }

        private static void AddWireParticipant(WireAction action, ulong sim)
        {
            if (sim <= PlayerNetworkBase || sim > PlayerNetworkBase + 8 || action.Participants.Contains(sim)) return;
            action.Participants.Add(sim);
            if (!action.Released) AddWirePositionLock(sim);
        }

        private static void AddWireInventoryParticipant(WireAction action, IGameObject item)
        {
            // Retain the current owner's lock even if Run takes the item out of
            // its inventory. Origin tokens alone do not identify its owner after
            // a gift/transfer, so follow the actual parent containers here.
            for (int depth = 0; item != null && depth < 16; ++depth)
            {
                Inventory inventory = Inventory.ParentInventory(item);
                if (inventory == null) return;
                Sim owner = inventory.Owner as Sim;
                if (owner != null && owner.SimDescription != null)
                { AddWireParticipant(action, NetworkSimId(owner.SimDescription)); return; }
                item = inventory.Owner;
            }
        }

        private static void AddWirePositionLock(ulong sim)
        {
            int count; sWirePositionLocks.TryGetValue(sim, out count);
            sWirePositionLocks[sim] = count + 1;
        }

        private static void AcquireWireLocks(WireAction action)
        {
            if (!action.Released) return;
            action.Released = false;
            foreach (ulong sim in action.Participants) AddWirePositionLock(sim);
        }

        private static void ReleaseWireLocks(WireAction action)
        {
            if (action.Released) return;
            action.Released = true;
            foreach (ulong sim in action.Participants)
            {
                int count;
                if (!sWirePositionLocks.TryGetValue(sim, out count)) continue;
                if (count <= 1) sWirePositionLocks.Remove(sim); else sWirePositionLocks[sim] = count - 1;
            }
        }

        private static void BeginWireSimulation(ulong sim, ulong id, IGameObject target)
        {
            WireAction action = GetWireAction(sim, id);
            Sim targetSim = target as Sim;
            if (targetSim != null && targetSim.SimDescription != null) AddWireParticipant(action, NetworkSimId(targetSim.SimDescription));
            AcquireWireLocks(action);
        }

        private static bool WirePositionLocked(ulong sim) { return sWirePositionLocks.ContainsKey(sim); }

        private static void EnableWireTransport(ulong sim, ulong id)
        {
            WireAction action = GetWireAction(sim, id);
            action.TransportReady = true;
            if (action.Started) QueueWireStart(action);
        }

        private static void AbandonWireTransport(ulong sim, ulong id)
        {
            WireAction action = GetWireAction(sim, id);
            action.TransportReady = false;
            for (int index = sWireStatuses.Count - 1; index >= 0; --index)
                if (sWireStatuses[index].Sim == sim && sWireStatuses[index].Id == id) sWireStatuses.RemoveAt(index);
            Log("rich lifecycle local-only sim=" + sim + " id=" + id + " reason=command-delivery-abandoned");
        }

        private static void RegisterWireMember(InteractionInstance interaction, ulong sim, ulong id)
        {
            if (interaction == null) return;
            WireAction action = GetWireAction(sim, id), previous;
            Sim actor = interaction.InstanceActor;
            if (actor == null || actor.SimDescription == null) return;
            if (sWireMemberActions.TryGetValue(interaction, out previous))
            { if (previous != action) return; }
            else
            {
                if (!action.ServerFinalized && action.Terminal == 2 && action.OwnerCompleted) action.Terminal = 0;
                sWireMemberActions.Add(interaction, action);
                action.Members.Add(new WireMember { Interaction = interaction, Actor = actor });
                if (!action.ServerFinalized) AcquireWireLocks(action);
                action.EmptyPasses = 0;
            }
            bool bound = false;
            foreach (WireBinding binding in action.Bindings)
                if (binding.Actor == actor && binding.Group == interaction.GroupId) { bound = true; break; }
            if (!bound)
            {
                action.Bindings.Add(new WireBinding { Actor = actor, Group = interaction.GroupId });
                string groupKey = NetworkSimId(actor.SimDescription) + ":" + interaction.GroupId;
                if (!sWireGroupActions.ContainsKey(groupKey)) sWireGroupActions.Add(groupKey, action);
            }
            AddWireParticipant(action, NetworkSimId(actor.SimDescription));
            AddWireInventoryParticipant(action, interaction.Target);
            if (interaction.SelectedObjects != null)
                foreach (object selected in interaction.SelectedObjects)
                {
                    AddWireInventoryParticipant(action, selected as IGameObject);
                    Sim selectedSim = selected as Sim;
                    SimDescription selectedDescription = selected as SimDescription;
                    if (selectedSim != null) selectedDescription = selectedSim.SimDescription;
                    // Selection proves participation, not child lineage. Situation
                    // actions queued on these Sims still require GroupId/link proof.
                    if (selectedDescription != null) AddWireParticipant(action, NetworkSimId(selectedDescription));
                }
            if (!action.ServerFinalized) AcquireWireLocks(action);
            RegisterInteractionDecisionMember(interaction, sim, id);
            if (action.ServerFinalized && previous == null && sApplyingWireStops == 0)
                StopWireMember(interaction, action.Terminal == 4 ? ExitReason.UserCanceled : ExitReason.CanceledByScript, true);
        }

        private static WireAction MatchWireMember(Sim actor, InteractionInstance interaction)
        {
            WireAction action;
            if (sWireMemberActions.TryGetValue(interaction, out action)) return action;
            InteractionInstance linked = interaction.LinkedInteractionInstance;
            if (linked != null && sWireMemberActions.TryGetValue(linked, out action)) return action;
            if (actor == null || actor.SimDescription == null) return null;
            return sWireGroupActions.TryGetValue(NetworkSimId(actor.SimDescription) + ":" + interaction.GroupId, out action) ? action : null;
        }

        private static Stack<InteractionInstance> GetWireRunningStack(Sim actor)
        {
            return (Stack<InteractionInstance>)sWireRunningStack.GetValue(actor.InteractionQueue);
        }

        private static void BindWireRunningStack(Sim actor)
        {
            Stack<InteractionInstance> running = GetWireRunningStack(actor);
            if (running == null || running.Count < 2) return;
            // EA pushes synchronous child interactions above their caller.
            // Walk bottom-up so a child with its own group inherits the nearest
            // tracked caller, unless it already belongs to another command.
            InteractionInstance[] stack = running.ToArray();
            WireAction caller = null;
            for (int index = stack.Length - 1; index >= 0; --index)
            {
                InteractionInstance item = stack[index];
                WireAction tracked = MatchWireMember(actor, item);
                if (tracked != null) caller = tracked;
                else if (caller != null) AttachWireCallbacks(item, caller.Sim, caller.Id);
            }
        }

        private static List<InteractionInstance> SnapshotWireQueue(Sim actor, bool includeCurrent = false)
        {
            List<InteractionInstance> snapshot = new List<InteractionInstance>();
            if (actor == null || actor.InteractionQueue == null) return snapshot;
            foreach (InteractionInstance item in actor.InteractionQueue.InteractionList)
                if (item != null && !snapshot.Contains(item)) snapshot.Add(item);
            InteractionInstance running = actor.InteractionQueue.RunningInteraction;
            InteractionInstance transition = actor.InteractionQueue.TransitionInteraction;
            if (running != null && !snapshot.Contains(running)) snapshot.Add(running);
            if (transition != null && !snapshot.Contains(transition)) snapshot.Add(transition);
            InteractionInstance current = actor.CurrentInteraction;
            if (includeCurrent && current != null && !snapshot.Contains(current)) snapshot.Add(current);
            if (includeCurrent)
            {
                Stack<InteractionInstance> stack = GetWireRunningStack(actor);
                if (stack != null)
                    foreach (InteractionInstance item in stack)
                        if (item != null && !snapshot.Contains(item)) snapshot.Add(item);
            }
            return snapshot;
        }

        // CancelNthInteraction sets these fields before synchronous QueueChanged;
        // Cleanup callbacks can arrive much later. HigherPriorityNext is not a click.
        private static bool IsWireUserCancellation(InteractionInstance interaction)
        { return interaction.Cancelled && (interaction.CancelledReason & ExitReason.UserCanceled) != ExitReason.None; }

        private static void ObserveWireQueue(Sim actor)
        {
            if (!PlayerModeEnabled || actor == null || actor.SimDescription == null || actor.InteractionQueue == null) return;
            BindWireRunningStack(actor);
            List<InteractionInstance> snapshot = SnapshotWireQueue(actor, true);
            foreach (InteractionInstance interaction in snapshot)
            {
                WireAction action = MatchWireMember(actor, interaction);
                if (action == null) continue;
                AttachWireCallbacks(interaction, action.Sim, action.Id);
                InteractionInstance linked = interaction.LinkedInteractionInstance;
                if (linked != null) AttachWireCallbacks(linked, action.Sim, action.Id);
                if (sApplyingWireStops == 0 && IsWireUserCancellation(interaction))
                {
                    if (IsLocalPlayerSim(actor.SimDescription)) RequestWireCancellation(action, actor);
                    else if (action.Terminal != 3 && action.Terminal != 4)
                    { NotifyWireLifecycle(action.Sim, action.Id, 3, actor); StopWireGroup(action, 3); }
                }
                if (action.Terminal == 3 || action.Terminal == 4) StopWireGroup(action, action.Terminal);
            }
        }

        private static void QueueWireStart(WireAction action)
        {
            SimDescription owner = FindNetworkSim(action.Sim);
            if (!action.TransportReady || action.StartPublished || action.Terminal >= 2 || owner == null || !IsLocalPlayerSim(owner)) return;
            action.StartPublished = true;
            sWireStatuses.Add(new WireStatus { Sim = action.Sim, Id = action.Id, Status = 1 });
        }

        private static void MarkWireStarted(WireAction action)
        {
            if (!action.Started)
                Log("rich command local-start sim=" + action.Sim + " id=" + action.Id + " tick=" + unchecked((uint)System.Environment.TickCount));
            action.Started = true;
            QueueWireStart(action);
        }

        private static void RequestWireCancellation(WireAction action, Sim reporter)
        {
            if (action.Terminal == 3 || action.Terminal == 4) return;
            Log("rich group cancel-request sim=" + action.Sim + " id=" + action.Id + " reporter=" + NetworkSimId(reporter.SimDescription));
            NotifyWireLifecycle(action.Sim, action.Id, 4, reporter);
            StopWireGroup(action, 4);
        }

        private static void RecordWireMember(InteractionInstance interaction, ulong sim, ulong id, uint status, Sim actor)
        {
            RegisterWireMember(interaction, sim, id);
            WireAction action = FindWireAction(sim, id);
            if (action == null) return;
            if (status != 1)
                foreach (WireMember member in action.Members)
                    if (member.Interaction == interaction) { member.Ended = true; break; }
            if (action.ServerFinalized) return;
            if (status == 1) { MarkWireStarted(action); return; }
            if (sApplyingWireStops != 0 || action.Terminal == 3 || action.Terminal == 4 || (action.Terminal == 2 && status == 2)) return;
            if (IsWireUserCancellation(interaction) && actor != null)
            {
                if (IsLocalPlayerSim(actor.SimDescription)) RequestWireCancellation(action, actor);
                else { NotifyWireLifecycle(sim, id, 3, actor); StopWireGroup(action, 3); }
            }
            else if (status == 3 && (interaction.CancelledReason & (ExitReason.HigherPriorityNext | ExitReason.Finished)) == ExitReason.None &&
                (actor == null || (actor.ExitReason & ExitReason.Finished) == ExitReason.None))
            {
                action.Failed = true;
                // Any replica that cannot execute a member stops the shared
                // action immediately. A normal engine continuation is excluded.
                NotifyWireLifecycle(sim, id, 3, actor);
                StopWireGroup(action, 3);
            }
            // Only complete-group observation emits terminal 2/3, never a member.
        }

        private static bool IsWireActionStopped(ulong sim, ulong id)
        { WireAction action = FindWireAction(sim, id); return action != null && (action.Terminal == 3 || action.Terminal == 4 || action.ServerFinalized); }

        private static void NotifyWireLifecycle(ulong sim, ulong id, uint status, Sim actor)
        {
            if (!sNetworkWorldReady || !PlayerModeEnabled || actor == null || actor.SimDescription == null) return;
            WireAction action = GetWireAction(sim, id);
            if (action.ServerFinalized) return;
            if (status == 1) { MarkWireStarted(action); return; }
            if (status < 2 || status > 4 || action.Terminal == 3 || action.Terminal == 4 || (action.Terminal == 2 && status == 2)) return;
            bool localOwner = IsLocalPlayerSim(actor.SimDescription) && NetworkSimId(actor.SimDescription) == sim;
            bool localParticipant = IsLocalPlayerSim(actor.SimDescription) && action.Participants.Contains(NetworkSimId(actor.SimDescription));
            if (status == 2 && !localOwner) return;
            if (status == 4 && !localParticipant) return;
            action.Terminal = status;
            if (action.TransportReady) sWireStatuses.Add(new WireStatus { Sim = sim, Id = id, Status = status });
            else Log("rich lifecycle local-only sim=" + sim + " id=" + id + " status=" + status + " reason=command-not-transmitted");
        }

        private static bool IsWireMemberPresent(WireMember member)
        {
            if (member.Actor == null || member.Actor.HasBeenDestroyed || member.Actor.InteractionQueue == null || member.Interaction == null) return false;
            // Presence checks run once per member during every group pass and
            // again after cancellation callbacks. Query the live queue directly:
            // building a deduplicated snapshot here costs a list allocation and
            // quadratic Contains work without changing the membership answer.
            Sims3.Gameplay.ActorSystems.InteractionQueue queue = member.Actor.InteractionQueue;
            EqualityComparer<InteractionInstance> comparer = EqualityComparer<InteractionInstance>.Default;
            if ((!member.Ended && comparer.Equals(member.Actor.CurrentInteraction, member.Interaction)) ||
                queue.IsRunning(member.Interaction, false) || comparer.Equals(queue.TransitionInteraction, member.Interaction)) return true;
            foreach (InteractionInstance queued in queue.InteractionList)
                if (comparer.Equals(queued, member.Interaction)) return true;
            return false;
        }

        private static void UpdateWireGroups()
        {
            // Scan nonselectable replicas too; this also covers running/transition
            // swaps for which the game does not raise QueueChanged.
            foreach (SimDescription description in sPlayerSims.Values)
                if (description != null && description.CreatedSim != null) ObserveWireQueue(description.CreatedSim);
            List<WireAction> actions = new List<WireAction>(sWireActions.Values);
            foreach (WireAction action in actions)
            {
                if (action.Released) continue;
                // A click can remove a member before a later queue snapshot.
                // Its instance retains UserCanceled even after leaving the list.
                if (sApplyingWireStops == 0 && action.Terminal != 3 && action.Terminal != 4)
                    foreach (WireMember member in action.Members)
                        if (member.Actor != null && member.Actor.SimDescription != null &&
                            IsLocalPlayerSim(member.Actor.SimDescription) && IsWireUserCancellation(member.Interaction))
                        { RequestWireCancellation(action, member.Actor); break; }
                if (HasPendingNetworkTravel(action.Sim, action.Id)) { action.EmptyPasses = 0; continue; }
                // GetOut may yield after a cancellation has removed the interaction
                // from the queue. Keep its claim until the seat cleanup completes.
                if (action.DriveExitPending) { action.EmptyPasses = 0; continue; }
                bool live = false;
                foreach (WireMember member in action.Members)
                    if (IsWireMemberPresent(member)) { live = true; break; }
                if (live) { action.EmptyPasses = 0; continue; }
                if (++action.EmptyPasses < WireEmptyPasses) continue;
                if (action.Terminal == 0)
                {
                    SimDescription owner = FindNetworkSim(action.Sim);
                    if (owner != null && owner.CreatedSim != null)
                    {
                        if (IsLocalPlayerSim(owner)) NotifyWireLifecycle(action.Sim, action.Id, action.Failed ? 3U : 2U, owner.CreatedSim);
                        else if (action.Failed) NotifyWireLifecycle(action.Sim, action.Id, 3, owner.CreatedSim);
                        else if (action.OwnerCompleted) action.Terminal = 2;
                    }
                }
                ReleaseWireLocks(action);
                if (PlayerNetworkTransportEnabled && action.ServerAdmitted) action.DrainQueued = true;
            }
        }

        private static void FlushWireLifecycle()
        {
            UpdateWireGroups();
            for (int index = 0; index < sWireStatuses.Count; )
            {
                WireStatus state = sWireStatuses[index];
                if (state.Status <= 2 && IsWireActionStopped(state.Sim, state.Id))
                { sWireStatuses.RemoveAt(index); continue; }
                if (state.Status == 2 && HasPendingInteractionDecisions(state.Sim, state.Id)) { ++index; continue; }
                SimDescription actor = FindNetworkSim(state.Sim);
                if (actor != null && IsLocalPlayerSim(actor) && !sWireTransmitted.ContainsKey(state.Id)) { ++index; continue; }
                ulong packed = ((ulong)(uint)sPlayerSlot << 32) | state.Status;
                if (!PublishShared(WireLifecycle, state.Sim, state.Id, packed)) break;
                Log("rich lifecycle sent sim=" + state.Sim + " id=" + state.Id + " status=" + state.Status + " reporter=" + sPlayerSlot);
                sWireStatuses.RemoveAt(index);
            }
            FlushWireDrainedReceipts();
        }

        private static void StopWireGroup(WireAction action, uint status)
        {
            if (sApplyingWireStops != 0) return;
            ++sApplyingWireStops;
            try
            {
                ExitReason reason = status == 2 ? ExitReason.Finished : (status == 4 ? ExitReason.UserCanceled : ExitReason.CanceledByScript);
                // Find subinteractions created since the last queue scan before
                // taking the list we will cancel. Linked actors may expose more members.
                List<Sim> scanned = new List<Sim>();
                for (int index = 0; index < action.Members.Count; ++index)
                {
                    WireMember member = action.Members[index];
                    InteractionInstance linked = member.Interaction.LinkedInteractionInstance;
                    if (linked != null && !sWireMemberActions.ContainsKey(linked))
                        AttachWireCallbacks(linked, action.Sim, action.Id);
                    Sim actor = member.Actor;
                    if (actor.HasBeenDestroyed || actor.InteractionQueue == null || scanned.Contains(actor)) continue;
                    scanned.Add(actor);
                    BindWireRunningStack(actor);
                    foreach (InteractionInstance item in SnapshotWireQueue(actor, true))
                        if (!sWireMemberActions.ContainsKey(item) && MatchWireMember(actor, item) == action)
                            AttachWireCallbacks(item, action.Sim, action.Id);
                }
                List<WireMember> members = new List<WireMember>(action.Members);
                // Descendants with the proven GroupId that appear later are
                // stopped by ObserveWireQueue using the retained tombstone.
                for (int index = members.Count - 1; index >= 0; --index)
                {
                    WireMember member = members[index];
                    if (IsWireMemberPresent(member)) StopWireMember(member.Interaction, reason, !member.Ended);
                }
            }
            finally { --sApplyingWireStops; }
        }

        private static void StopWireMember(InteractionInstance interaction, ExitReason reason, bool includeCurrent)
        {
            Sim actor = interaction.InstanceActor;
            if (!interaction.Cancelled)
            {
                // The ID overload searches only the list. EA can keep a
                // linked social in its running stack, transition or current
                // Sim pointer after it has left that list.
                if (actor != null && !actor.HasBeenDestroyed && actor.InteractionQueue != null)
                    actor.InteractionQueue.CancelInteraction(interaction.Id, reason);
                if (!interaction.Cancelled)
                {
                    interaction.Cancelled = true;
                    interaction.CancelledReason = reason;
                }
            }
            // QueueChanged can run after EA marks the interaction cancelled
            // but before EA signals the actor. In that callback, requesting
            // another queue removal by ID can invalidate EA's current index.
            if (actor != null && !actor.HasBeenDestroyed && actor.InteractionQueue != null &&
                ((includeCurrent && actor.CurrentInteraction == interaction) ||
                 actor.InteractionQueue.IsRunning(interaction, false) || actor.InteractionQueue.TransitionInteraction == interaction) &&
                (actor.ExitReason & reason) == ExitReason.None)
                actor.AddExitReason(reason);
        }

        private static void ReceiveWireLifecycle(ulong sim, ulong id, ulong packed)
        {
            uint status = (uint)packed, reporter = (uint)(packed >> 32);
            if (status < 1 || status > 4) return;
            if ((status == 1 || status == 2) && sim == PlayerNetworkBase + reporter)
                ObserveNetworkTravelLifecycle(sim, id, status);
            if (status == 1) return;
            WireAction action = GetWireAction(sim, id);
            if (action.Terminal == 3 || action.Terminal == 4 || (action.Terminal == 2 && status == 2)) return;
            if (status == 2)
            {
                action.OwnerCompleted = true;
                // Transport, inventory preparation and routing can delay a
                // replica. Owner success is a receipt, never a cancellation of
                // the replica's running interaction. Finish after its own queue
                // has actually drained; explicit failure/cancel still stop all.
                Log("rich lifecycle owner-completed awaiting-local-group sim=" + sim + " id=" + id + " started=" + action.Started);
                return;
            }
            action.Terminal = status;
            StopWireGroup(action, status);
            if (PlayerNetworkTransportEnabled && reporter == 0 && status == 3)
                Log("server action rejected sim=" + sim + " id=" + id + " reason=acao-ocupada-ou-nao-admitida; tente novamente");
            Log("rich lifecycle stop-group sim=" + sim + " id=" + id + " status=" + status + " reporter=" + reporter + " members=" + action.Members.Count);
        }

        private static bool HasManualWireActivity(Sim actor)
        {
            foreach (InteractionInstance interaction in SnapshotWireQueue(actor))
            {
                WireAction action = MatchWireMember(actor, interaction);
                if (action != null && !action.Released) return true;
                if (interaction.Cancelled) continue;
                if (!interaction.Autonomous && (((uint)interaction.GetInteractionParameters().Flags & 0x40) != 0)) return true;
            }
            return false;
        }
    }
}
