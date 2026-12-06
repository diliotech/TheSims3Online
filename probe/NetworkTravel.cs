using System;
using System.Collections.Generic;
using System.Globalization;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.ActorSystems.Children;
using Sims3.Gameplay.Autonomy;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.Interactions;
using Sims3.Gameplay.Interfaces;
using Sims3.SimIFace;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const uint NetworkTravelAnnouncement = 0xffffffa6;
        private const float NetworkTravelWalkingLimit = 80f;
        private const int NetworkTravelQueueLimit = 128;
        private const int NetworkTravelPlanDeadlineSeconds = 30;
        private sealed class NetworkTravelPlan
        {
            public ulong Sim, Source, Lot, Checksum;
            public bool Enabled, Applied;
            public string Kind, Member, World;
            public Vector3 Requested, Destination, Forward;
        }
        private sealed class NetworkTravelPending
        { public ulong Sim, Source; public InteractionInstance Interaction; public DateTime Deadline; }
        private sealed class NetworkTravelNotice
        { public ulong Sim, Source, Checksum; }
        private static readonly Dictionary<string, NetworkTravelPlan> sNetworkTravelPlans = new Dictionary<string, NetworkTravelPlan>();
        private static readonly Dictionary<string, ulong> sNetworkTravelNotices = new Dictionary<string, ulong>();
        private static readonly Queue<NetworkTravelNotice> sNetworkTravelIncoming = new Queue<NetworkTravelNotice>();
        private static readonly List<NetworkTravelPending> sNetworkTravelPending = new List<NetworkTravelPending>();
        private static readonly Dictionary<string, DateTime> sNetworkTravelOwnerStarts = new Dictionary<string, DateTime>();
        private static bool sNetworkTravelStarted;

        private static string NetworkTravelKey(ulong sim, ulong source)
        { return sim.ToString(CultureInfo.InvariantCulture) + ":" + source.ToString(CultureInfo.InvariantCulture); }

        private static string NetworkTravelPath(ulong sim, ulong source)
        { return sPlayerSessionDirectory + "\\actions\\" + sim.ToString(CultureInfo.InvariantCulture) + "-" + source.ToString(CultureInfo.InvariantCulture) + ".travel"; }

        private static void StartNetworkTravel()
        {
            StopNetworkTravel();
            if (!PlayerModeEnabled || MultiplayerSessionFailed) return;
            sNetworkTravelStarted = true;
            Log("network travel enabled long-go-here=" + NetworkTravelWalkingLimit + " visits=teleport authority=owner before-original-run=True");
        }

        private static void StopNetworkTravel()
        {
            sNetworkTravelStarted = false;
            sNetworkTravelPlans.Clear(); sNetworkTravelNotices.Clear(); sNetworkTravelIncoming.Clear(); sNetworkTravelPending.Clear();
            sNetworkTravelOwnerStarts.Clear();
        }

        private static bool NetworkTravelKind(InteractionInstance interaction, out string kind, out Vector3 requested, out Lot lot)
        {
            kind = null; requested = Vector3.Invalid; lot = null;
            Terrain.GoHere go = NetworkTerrainWalking(interaction);
            if (go != null)
            { kind = "go-here"; requested = go.GetTargetPosition(); lot = LotManager.GetLotAtPoint(requested); return true; }
            if (interaction is VisitLot || interaction is VisitCommunityLot)
            {
                lot = interaction.Target as Lot;
                if (lot == null) throw new InvalidOperationException("visit interaction has no lot target");
                kind = interaction is VisitLot ? "visit-residential" : "visit-community";
                requested = lot.GetCenterPosition();
                return true;
            }
            return false;
        }

        private static bool NetworkTravelAvoidVehicles(InteractionInstance interaction)
        { return NetworkTerrainWalking(interaction) != null || interaction is VisitLot || interaction is VisitCommunityLot; }

        private static Terrain.GoHere NetworkTerrainWalking(InteractionInstance interaction)
        {
            Terrain.GoHere go = interaction as Terrain.GoHere;
            if (go == null) return null;
            // Both native swim interactions derive from GoHere, but their
            // Run methods plan portal transitions and own the swim posture.
            string type = go.GetType().FullName;
            return type == "Sims3.Gameplay.Pools.SwimHere" || type == "Sims3.Gameplay.Pools.DoggySwimHere" ? null : go;
        }

        private static void ConfigureNetworkTravelPosture(InteractionInstance interaction)
        {
            if (!PlayerModeEnabled || !NetworkTravelAvoidVehicles(interaction)) return;
            // Let EA finish the real standing transition before CallbackOnStart:
            // e.g. leave fishing/water, get out of a seat or dismount a vehicle.
            // Cancelling/popping the posture inside that callback is too late.
            ChildUtils.SetPosturePrecondition(interaction, CommodityKind.Standing, new CommodityKind[0]);
        }

        private static bool NetworkTravelRequiresTeleport(string kind, Vector3 origin, Vector3 requested, ulong currentLot, ulong targetLot)
        {
            float x = requested.x - origin.x, z = requested.z - origin.z;
            return kind != "go-here" ? currentLot != targetLot : x * x + z * z >= NetworkTravelWalkingLimit * NetworkTravelWalkingLimit;
        }

        private static bool NetworkTravelFinite(Vector3 value)
        {
            return !Single.IsNaN(value.x) && !Single.IsNaN(value.y) && !Single.IsNaN(value.z) &&
                !Single.IsInfinity(value.x) && !Single.IsInfinity(value.y) && !Single.IsInfinity(value.z) &&
                Math.Abs(value.x) < 65536f && Math.Abs(value.y) < 65536f && Math.Abs(value.z) < 65536f;
        }

        private static bool NetworkTravelSamePoint(Vector3 left, Vector3 right, float epsilon)
        {
            float x = left.x - right.x, y = left.y - right.y, z = left.z - right.z;
            return x * x + y * y + z * z <= epsilon * epsilon;
        }

        private static bool NetworkTravelActorSafe(Sim actor, InteractionInstance interaction)
        {
            if (actor == null || actor.HasBeenDestroyed || actor.SimDescription == null || actor.IsRouting ||
                actor.Posture != actor.Standing || actor.InteractionQueue == null) return false;
            if (actor.RoutingComponent != null && actor.RoutingComponent.RoutingParent != null) return false;
            InteractionInstance running = actor.InteractionQueue.RunningInteraction;
            InteractionInstance transition = actor.InteractionQueue.TransitionInteraction;
            return (running == null || running == interaction) && (transition == null || transition == interaction);
        }

        private static bool RejectBusyNetworkTravel(InteractionInstance interaction, ulong sim, ulong source, Sim actor)
        {
            InteractionInstance running = actor.InteractionQueue == null ? null : actor.InteractionQueue.RunningInteraction;
            InteractionInstance transition = actor.InteractionQueue == null ? null : actor.InteractionQueue.TransitionInteraction;
            Log("network travel blocked sim=" + sim + " id=" + source + " local=" + interaction.Id +
                " routing=" + actor.IsRouting + " posture=" + (actor.Posture == null ? "none" : actor.Posture.GetType().FullName) +
                " standing=" + (actor.Posture == actor.Standing) +
                " routingParent=" + (actor.RoutingComponent == null || actor.RoutingComponent.RoutingParent == null ? "none" : actor.RoutingComponent.RoutingParent.GetType().FullName) +
                " running=" + (running == null ? "none" : running.Id.ToString(CultureInfo.InvariantCulture)) +
                " transition=" + (transition == null ? "none" : transition.Id.ToString(CultureInfo.InvariantCulture)));
            // A legitimate engine posture/route conflict is an action failure,
            // not a corrupt session. Stop the same group on every instance.
            NotifyWireLifecycle(sim, source, 3, actor);
            StopWireGroup(GetWireAction(sim, source), 3);
            return false;
        }

        private static bool NetworkTravelPlanPointValid(Vector3 point, Lot expected)
        { return NetworkTravelFinite(point) && expected != null && LotManager.GetLotAtPoint(point) == expected; }

        private static bool FindNetworkTravelDestination(Sim actor, string kind, Vector3 requested, Lot lot, out Vector3 destination, out Vector3 forward)
        {
            destination = Vector3.Invalid; forward = actor.ForwardVector;
            World.FindGoodLocationParams parameters = new World.FindGoodLocationParams(requested,
                FindGoodLocationBooleans.Routable | FindGoodLocationBooleans.PreferEmptyTiles);
            parameters.MaximumSearchRadius = kind == "go-here" ? 8f : 32f;
            parameters.RequiredRoomID = kind == "go-here" ? World.GetRoomId(requested) : 0;
            bool found = World.FindGoodLocation(actor.ObjectId, parameters, new ObjectGuid[] { actor.ObjectId }, out destination, out forward);
            if (found && NetworkTravelPlanPointValid(destination, lot)) return true;
            // Unlike Go Here, a visit names a lot rather than an exact click.
            // EA's outdoor lot-placement fallback is valid only for those visits.
            if (kind == "go-here") return false;
            for (int attempt = 0; attempt < 16; ++attempt)
            {
                Vector3 seed = lot.GetRandomPosition(false, true);
                if (!NetworkTravelPlanPointValid(seed, lot)) continue;
                // GetRandomPosition checks terrain/room eligibility, but not the
                // Sim's footprint. Every fallback must also pass native FGL.
                parameters = new World.FindGoodLocationParams(seed,
                    FindGoodLocationBooleans.Routable | FindGoodLocationBooleans.PreferEmptyTiles);
                parameters.MaximumSearchRadius = 4f; parameters.RequiredRoomID = 0;
                found = World.FindGoodLocation(actor.ObjectId, parameters, new ObjectGuid[] { actor.ObjectId }, out destination, out forward);
                if (found && NetworkTravelPlanPointValid(destination, lot)) return true;
            }
            return false;
        }

        private static string EncodeNetworkTravel(NetworkTravelPlan plan)
        {
            WireWriter writer = new WireWriter(); writer.Token("TS3TR1");
            writer.Token(plan.Sim.ToString(CultureInfo.InvariantCulture)); writer.Token(plan.Source.ToString(CultureInfo.InvariantCulture));
            writer.Token(plan.World); writer.Token(plan.Kind); writer.Token(plan.Member); writer.Token(plan.Lot.ToString(CultureInfo.InvariantCulture));
            WireWriteValue(writer, plan.Enabled, 0); WireWriteValue(writer, plan.Requested, 0);
            WireWriteValue(writer, plan.Destination, 0); WireWriteValue(writer, plan.Forward, 0);
            return writer.Text.ToString();
        }

        private static NetworkTravelPlan DecodeNetworkTravel(ulong sim, ulong source, string payload)
        {
            WireReader reader = new WireReader(payload);
            if (reader.Token() != "TS3TR1") throw new InvalidOperationException("unsupported travel plan version");
            NetworkTravelPlan plan = new NetworkTravelPlan();
            plan.Sim = UInt64.Parse(reader.Token(), CultureInfo.InvariantCulture); plan.Source = UInt64.Parse(reader.Token(), CultureInfo.InvariantCulture);
            if (plan.Sim != sim || plan.Source != source) throw new InvalidOperationException("travel plan identity mismatch");
            plan.World = reader.Token(); plan.Kind = reader.Token(); plan.Member = reader.Token(); plan.Lot = UInt64.Parse(reader.Token(), CultureInfo.InvariantCulture);
            plan.Enabled = WireExpect<bool>(WireReadValue(reader, 0)); plan.Requested = WireExpect<Vector3>(WireReadValue(reader, 0));
            plan.Destination = WireExpect<Vector3>(WireReadValue(reader, 0)); plan.Forward = WireExpect<Vector3>(WireReadValue(reader, 0)); reader.End();
            ValidateNetworkTravelFields(plan);
            return plan;
        }

        private static void ValidateNetworkTravelFields(NetworkTravelPlan plan)
        {
            if (plan.Source == 0) throw new InvalidOperationException("travel plan has no source interaction identity");
            if (plan.World != WireCurrentWorldKey()) throw new InvalidOperationException("travel plan belongs to another world");
            if (plan.Kind != "go-here" && plan.Kind != "visit-residential" && plan.Kind != "visit-community") throw new InvalidOperationException("unknown travel kind");
            if (!NetworkTravelFinite(plan.Requested) || !NetworkTravelFinite(plan.Destination) || !NetworkTravelFinite(plan.Forward))
                throw new InvalidOperationException("travel plan contains invalid coordinates");
            float length = plan.Forward.x * plan.Forward.x + plan.Forward.y * plan.Forward.y + plan.Forward.z * plan.Forward.z;
            if (length < 0.25f || length > 2.25f) throw new InvalidOperationException("travel plan direction is not a unit vector");
        }

        private static void ValidateNetworkTravelIntent(NetworkTravelPlan plan, InteractionInstance interaction)
        {
            string kind; Vector3 requested; Lot lot;
            if (!NetworkTravelKind(interaction, out kind, out requested, out lot) || plan.Member != WireTypeId(interaction.GetType()) ||
                plan.Kind != kind || lot == null || lot.LotId != plan.Lot || !NetworkTravelSamePoint(plan.Requested, requested, 0.1f))
                throw new InvalidOperationException("travel plan does not match this interaction/destination");
            if (plan.World != WireCurrentWorldKey() || !NetworkTravelPlanPointValid(plan.Destination, lot))
                throw new InvalidOperationException("travel destination is not inside its declared local lot");
        }

        // Called by the IOP wrapper before EA's CallbackOnStart and original Run.
        // Source resolves the one destination. Replicas reach this only after the
        // pending replay has its complete, validated plan, so this path never waits.
        private static bool PrepareNetworkTravelAtStart(InteractionInstance interaction, ulong sim, ulong source, Sim actor)
        {
            if (!sNetworkTravelStarted || !PlayerModeEnabled || interaction == null || actor == null || actor.SimDescription == null) return true;
            if (MultiplayerSessionFailed || interaction.Cancelled || IsWireActionStopped(sim, source)) return false;
            if (NetworkSimId(actor.SimDescription) != sim) return true; // A participant is not the command's owner actor.
            string key = NetworkTravelKey(sim, source);
            NetworkTravelPlan plan;
            if (sNetworkTravelPlans.TryGetValue(key, out plan) && plan.Applied) return true;
            string kind; Vector3 requested; Lot lot;
            try
            {
                if (!NetworkTravelKind(interaction, out kind, out requested, out lot)) return true;
                if (IsLocalPlayerSim(actor.SimDescription))
                {
                    if (lot == null || !NetworkTravelFinite(requested)) throw new InvalidOperationException("travel destination has no valid local lot");
                    if (!NetworkTravelFinite(actor.Position)) throw new InvalidOperationException("travel actor has no valid current position");
                    plan = new NetworkTravelPlan { Sim = sim, Source = source, Kind = kind, Member = WireTypeId(interaction.GetType()),
                        World = WireCurrentWorldKey(), Lot = lot.LotId, Requested = requested, Destination = requested, Forward = actor.ForwardVector };
                    plan.Enabled = NetworkTravelRequiresTeleport(kind, actor.Position, requested, actor.LotCurrent == null ? 0 : actor.LotCurrent.LotId, lot.LotId);
                    if (plan.Enabled)
                    {
                        if (!NetworkTravelActorSafe(actor, interaction)) return RejectBusyNetworkTravel(interaction, sim, source, actor);
                        if (!FindNetworkTravelDestination(actor, kind, requested, lot, out plan.Destination, out plan.Forward))
                        {
                            Log("network travel destination unavailable sim=" + sim + " id=" + source +
                                " requested=" + requested + " lot=" + plan.Lot);
                            NotifyWireLifecycle(sim, source, 3, actor);
                            StopWireGroup(GetWireAction(sim, source), 3);
                            return false;
                        }
                    }
                    ValidateNetworkTravelFields(plan);
                    ValidateNetworkTravelIntent(plan, interaction);
                    string payload = EncodeNetworkTravel(plan); plan.Checksum = WireHash(payload);
                    WriteInteractionPayloadFile(NetworkTravelPath(sim, source), payload);
                    if (MultiplayerSessionFailed || interaction.Cancelled || IsWireActionStopped(sim, source)) return false;
                    if (!PublishShared(NetworkTravelAnnouncement, sim, source, plan.Checksum)) throw new InvalidOperationException("travel plan announcement could not be published");
                    sNetworkTravelPlans[key] = plan;
                    Log("network travel plan sent sim=" + sim + " id=" + source + " kind=" + kind + " teleport=" + plan.Enabled + " lot=" + plan.Lot + " destination=" + plan.Destination);
                }
                else if (!sNetworkTravelPlans.TryGetValue(key, out plan)) throw new InvalidOperationException("travel replay started before its authoritative plan");
                ValidateNetworkTravelIntent(plan, interaction);
                if (MultiplayerSessionFailed || interaction.Cancelled || IsWireActionStopped(sim, source)) return false;
                if (plan.Enabled)
                {
                    if (!NetworkTravelActorSafe(actor, interaction)) return RejectBusyNetworkTravel(interaction, sim, source, actor);
                    PreparePlayerPresentationForCommand(actor);
                    actor.SetReservedVehicle(null);
                    // The EA routine manages the dynamic footprint, keeps clothes,
                    // leaves the camera alone, and emits repoTeleport at both ends.
                    // No LoopIdle, fade wait, taxi or replacement action is inserted.
                    Terrain.Teleport(actor, plan.Destination, plan.Forward, null, false, false, true, false, false);
                    if (!NetworkTravelSamePoint(actor.Position, plan.Destination, 0.25f)) throw new InvalidOperationException("teleport position was not accepted by the engine");
                    int lotWait = 0;
                    while ((actor.LotCurrent == null || actor.LotCurrent.LotId != plan.Lot) && lotWait++ < 120)
                    {
                        if (MultiplayerSessionFailed || interaction.Cancelled || IsWireActionStopped(sim, source)) return false;
                        Simulator.Sleep(0);
                    }
                    if (actor.LotCurrent == null || actor.LotCurrent.LotId != plan.Lot)
                        throw new InvalidOperationException("teleport lot bookkeeping did not become ready before the original Run");
                    Log("network travel teleported sim=" + sim + " id=" + source + " lot=" + plan.Lot + " position=" + actor.Position + " effect=repoTeleport");
                }
                plan.Applied = true;
                return true;
            }
            catch (Exception ex)
            {
                FailMultiplayerSession("NETWORK_TRAVEL", "Interacao " + source + ": " + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }

        // Return true means that travel owns admission of this replay. No Run or
        // CallbackOnStart can begin until its source-authoritative plan is ready.
        private static bool TryQueueNetworkTravelReplay(InteractionInstance interaction, ulong sim, ulong source)
        {
            if (!sNetworkTravelStarted || !PlayerModeEnabled || MultiplayerSessionFailed) return false;
            NetworkTravelPlan already;
            if (sNetworkTravelPlans.TryGetValue(NetworkTravelKey(sim, source), out already) && already.Applied) return false;
            string kind; Vector3 requested; Lot lot;
            if (!NetworkTravelKind(interaction, out kind, out requested, out lot)) return false;
            if (sNetworkTravelPending.Count >= NetworkTravelQueueLimit) throw new InvalidOperationException("pending travel replay queue exceeds limit");
            foreach (NetworkTravelPending pending in sNetworkTravelPending)
                if (pending.Sim == sim && pending.Source == source) return true;
            NetworkTravelPending waiting = new NetworkTravelPending { Sim = sim, Source = source, Interaction = interaction };
            DateTime started;
            if (sNetworkTravelOwnerStarts.TryGetValue(NetworkTravelKey(sim, source), out started))
                waiting.Deadline = started.AddSeconds(NetworkTravelPlanDeadlineSeconds);
            sNetworkTravelPending.Add(waiting);
            Log("network travel replay deferred sim=" + sim + " id=" + source + " kind=" + kind);
            return true;
        }

        private static bool IsNetworkTravelPending(InteractionInstance interaction)
        {
            foreach (NetworkTravelPending pending in sNetworkTravelPending)
                if (pending.Interaction == interaction) return true;
            return false;
        }

        private static bool HasPendingNetworkTravel(ulong sim, ulong source)
        {
            foreach (NetworkTravelPending pending in sNetworkTravelPending)
                if (pending.Sim == sim && pending.Source == source) return true;
            return false;
        }

        // Call only after validating the lifecycle reporter as the command owner.
        // A queued command can wait behind an indefinite activity; its plan is
        // required only once its owner actually starts (or already completes).
        private static void ObserveNetworkTravelLifecycle(ulong sim, ulong source, uint status)
        {
            if (!sNetworkTravelStarted || MultiplayerSessionFailed || (status != 1 && status != 2)) return;
            string key = NetworkTravelKey(sim, source);
            if (sNetworkTravelPlans.ContainsKey(key) || sNetworkTravelOwnerStarts.ContainsKey(key)) return;
            DateTime started = DateTime.UtcNow;
            foreach (NetworkTravelPending pending in sNetworkTravelPending)
                if (pending.Sim == sim && pending.Source == source && pending.Deadline == DateTime.MinValue)
                    pending.Deadline = started.AddSeconds(NetworkTravelPlanDeadlineSeconds);
            if (sNetworkTravelOwnerStarts.Count >= NetworkTravelQueueLimit)
            {
                string oldest = null; DateTime oldestTime = DateTime.MaxValue;
                foreach (KeyValuePair<string, DateTime> hint in sNetworkTravelOwnerStarts)
                    if (hint.Value < oldestTime) { oldest = hint.Key; oldestTime = hint.Value; }
                if (oldest != null) sNetworkTravelOwnerStarts.Remove(oldest);
            }
            sNetworkTravelOwnerStarts.Add(key, started);
        }

        private static void ReceiveNetworkTravel(ulong sim, ulong source, ulong checksum)
        {
            if (!sNetworkTravelStarted || MultiplayerSessionFailed || sim <= PlayerNetworkBase || sim > PlayerNetworkBase + 2 || IsWireActionStopped(sim, source)) return;
            Sims3.Gameplay.CAS.SimDescription description = FindNetworkSim(sim);
            if (description != null && IsLocalPlayerSim(description)) return;
            string key = NetworkTravelKey(sim, source);
            ulong existing;
            if (sNetworkTravelNotices.TryGetValue(key, out existing))
            {
                if (existing != checksum) FailMultiplayerSession("TRAVEL_PLAN_CONFLICT", "Planos diferentes para o mesmo comando de viagem " + source);
                return;
            }
            if (sNetworkTravelIncoming.Count >= NetworkTravelQueueLimit) { FailMultiplayerSession("TRAVEL_PLAN_QUEUE", "Fila de planos de viagem excedeu o limite."); return; }
            sNetworkTravelNotices.Add(key, checksum);
            sNetworkTravelIncoming.Enqueue(new NetworkTravelNotice { Sim = sim, Source = source, Checksum = checksum });
        }

        private static void PollNetworkTravel()
        {
            if (!sNetworkTravelStarted || !PlayerModeEnabled || MultiplayerSessionFailed) return;
            try
            {
                if (sNetworkTravelIncoming.Count != 0)
                {
                    NetworkTravelNotice notice = sNetworkTravelIncoming.Dequeue();
                    if (!IsWireActionStopped(notice.Sim, notice.Source))
                    {
                        string payload = ReadInteractionPayloadFile(NetworkTravelPath(notice.Sim, notice.Source));
                        if (WireHash(payload) != notice.Checksum) throw new InvalidOperationException("travel payload checksum mismatch");
                        NetworkTravelPlan plan = DecodeNetworkTravel(notice.Sim, notice.Source, payload); plan.Checksum = notice.Checksum;
                        string key = NetworkTravelKey(notice.Sim, notice.Source);
                        sNetworkTravelPlans.Add(key, plan); sNetworkTravelOwnerStarts.Remove(key);
                    }
                }
                for (int index = 0; index < sNetworkTravelPending.Count; )
                {
                    NetworkTravelPending pending = sNetworkTravelPending[index];
                    if (pending.Interaction.Cancelled || IsWireActionStopped(pending.Sim, pending.Source)) { sNetworkTravelPending.RemoveAt(index); continue; }
                    NetworkTravelPlan plan;
                    if (!sNetworkTravelPlans.TryGetValue(NetworkTravelKey(pending.Sim, pending.Source), out plan))
                    {
                        if (pending.Deadline != DateTime.MinValue && DateTime.UtcNow >= pending.Deadline)
                        {
                            FailMultiplayerSession("TRAVEL_PLAN_TIMEOUT", "O dono iniciou a viagem " + pending.Source + ", mas seu plano de teleporte nao chegou em " + NetworkTravelPlanDeadlineSeconds + " segundos.");
                            return;
                        }
                        ++index; continue;
                    }
                    ValidateNetworkTravelIntent(plan, pending.Interaction);
                    Sim actor = pending.Interaction.InstanceActor;
                    if (actor == null || actor.HasBeenDestroyed || actor.InteractionQueue == null) throw new InvalidOperationException("travel replay actor is no longer instantiated");
                    // Remove first: QueueChanged/CallbackOnStart can reenter during Add.
                    sNetworkTravelPending.RemoveAt(index);
                    bool previous = sApplyingRemote;
                    bool added;
                    try { sApplyingRemote = true; added = actor.InteractionQueue.Add(pending.Interaction); }
                    finally { sApplyingRemote = previous; }
                    if (!added) throw new InvalidOperationException("actor queue rejected the prepared travel replay");
                    Log("network travel replay queued sim=" + pending.Sim + " id=" + pending.Source + " local=" + pending.Interaction.Id);
                }
            }
            catch (Exception ex) { FailMultiplayerSession("TRAVEL_REPLAY", ex.GetType().Name + ": " + ex.Message); }
        }
    }
}
