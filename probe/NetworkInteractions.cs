using System;
using System.Collections.Generic;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Interactions;
using Sims3.Gameplay.Socializing;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const uint RichInteractionCommand = 0xffffffb0;
        private sealed class PendingWireAction
        {
            public ulong SimId, SourceId;
            public string Payload, Claims, VerifiedPayload;
            public int Attempts;
            public DateTime MissingRideCarSince;
        }
        private static readonly Queue<PendingWireAction> sWireOutgoing = new Queue<PendingWireAction>();
        private static readonly Dictionary<ulong, bool> sWireCaptureErrors = new Dictionary<ulong, bool>();
        private static readonly Dictionary<ulong, InteractionInstance> sWireLocalActions = new Dictionary<ulong, InteractionInstance>();
        private static readonly Dictionary<ulong, bool> sWireTransmitted = new Dictionary<ulong, bool>();
        private static readonly Dictionary<ulong, bool> sWireCommitted = new Dictionary<ulong, bool>();
        private static readonly Dictionary<ulong, ulong> sWireProposedChecksums = new Dictionary<ulong, ulong>();
        private static readonly Dictionary<string, InteractionInstance> sWireRemoteActions = new Dictionary<string, InteractionInstance>();
        private static readonly Queue<PendingWireAction> sWireIncoming = new Queue<PendingWireAction>();
        private static readonly Dictionary<string, bool> sWireIncomingKeys = new Dictionary<string, bool>();
        private const string InteractionExecutionGateKey = "TS3MP.InteractionExecutionGate.v2";
        // Reflection Invoke enters a non-yielding native context in the TS3 VM.
        // Admission waits must remain an ordinary typed delegate call.
        private static readonly Predicate<InteractionInstance> sInteractionExecutionGate =
            new Predicate<InteractionInstance>(GateInteractionExecution);

        // S3MM reaches this before EA starts an interaction, including direct
        // Run calls which do not raise QueueChanged. Queue members and generated
        // children reuse their already admitted root; a new local root enters
        // the existing server proposal path before its start callback.
        private static bool GateInteractionExecution(InteractionInstance item)
        {
            if (!PlayerModeEnabled || !MultiplayerSessionRequested) return true;
            if (MultiplayerSessionFailed || item == null) return false;
            Sim actor = item.InstanceActor;
            if (actor == null || actor.SimDescription == null) return false;
            ulong actorId = NetworkSimId(actor.SimDescription);
            if (actorId <= PlayerNetworkBase || actorId > PlayerNetworkBase + 8)
            {
                // The multiplayer world has no authoritative NPC owner. These
                // Sims are removed by the dead-world sweep; do not let their
                // local interaction mutate only one replica before removal.
                item.Cancelled = true;
                item.CancelledReason = ExitReason.CanceledByScript;
                Log("interaction entry cancelled nonplayer local=" + item.Id + " type=" + item.GetType().FullName);
                return false;
            }
            // EA queues this on both local replicas to leave SocializingPosture.
            // It only resets the actor's local stance/bridge and is not a new
            // player command competing with the social group's Sim claims.
            if (item is Sim.LeaveConversationImmediately) return true;
#if NATIVE_BUY_TRIAL
            if (item is NativeBuyTrial
#if NATIVE_BUILD_TRACE
                || item is NativeConstructionTrial
#endif
                )
                return IsLocalPlayerSim(actor.SimDescription) && NativeBuyTrial.Allowed(actor, item.Target as Sim);
#endif
            WireAction lineage = MatchWireMember(actor, item);
            if (lineage != null)
            {
                AttachWireCallbacks(item, lineage.Sim, lineage.Id);
                return !MultiplayerSessionFailed && !lineage.ServerFinalized && lineage.Terminal != 3 && lineage.Terminal != 4 &&
                    PrepareWireEntryBeforeRun(item, actor);
            }
            if (!IsLocalPlayerSim(actor.SimDescription))
            {
                // A peer may generate the same child locally before the owner's
                // proposal arrives. Suppress that copy; only the committed
                // command may run on this instance.
                item.Cancelled = true;
                item.CancelledReason = ExitReason.CanceledByScript;
                Log("interaction entry suppressed unadmitted remote local=" + item.Id + " type=" + item.GetType().FullName);
                return false;
            }
            if (item.Cancelled) return false;
            if (BuyPresenceBlocks(item.Target as Sim)) return false;
            InteractionInstanceParameters entryParameters = item.GetInteractionParameters();
            Log("interaction entry unbound local=" + item.Id + " type=" + item.GetType().FullName +
                " flags=" + (uint)entryParameters.Flags + " autonomous=" + item.Autonomous +
                " target=" + (item.Target == null ? "none" : item.Target.GetType().FullName) +
                " linked=" + (item.LinkedInteractionInstance == null ? "none" : item.LinkedInteractionInstance.Id.ToString()) +
                " current=" + (actor.CurrentInteraction == null ? "none" : actor.CurrentInteraction.Id.ToString()));
            try { CaptureWireAction(actor, item); }
            catch (Exception error)
            {
                RejectUnserializableWireAction(actor, item, WireInteractionSourceId(item),
                    error.GetType().Name + ": " + error.Message);
                return false;
            }
            if (item.Cancelled || sWireCaptureErrors.ContainsKey(item.Id)) return false;
            bool deferred;
            try { deferred = ShouldDeferWireCommandCapture(item); }
            catch (Exception error)
            {
                RejectUnserializableWireAction(actor, item, WireInteractionSourceId(item),
                    error.GetType().Name + ": " + error.Message);
                return false;
            }
            if (deferred)
            {
                RejectUnserializableWireAction(actor, item, WireInteractionSourceId(item),
                    "A escolha tardia desta interacao ainda nao pode ser confirmada antes da execucao.");
                return false;
            }
            lineage = MatchWireMember(actor, item);
            if (lineage != null && !item.Cancelled && !MultiplayerSessionFailed && !lineage.ServerFinalized &&
                lineage.Terminal != 3 && lineage.Terminal != 4)
                return PrepareWireEntryBeforeRun(item, actor);
            Log("interaction entry denied unadmitted local=" + item.Id + " type=" + item.GetType().FullName);
            item.Cancelled = true;
            item.CancelledReason = ExitReason.CanceledByScript;
            return false;
        }

        private static bool PrepareWireEntryBeforeRun(InteractionInstance item, Sim actor)
        {
            WireCallbackPair pair = item.InteractionObjectPair as WireCallbackPair;
            if (pair == null)
            {
                FailMultiplayerSession("INTERACTION_ENTRY", "Interacao sem callback de admissao: " + item.GetType().FullName);
                return false;
            }
            if (!pair.Recorder.Prepare(actor)) return false;
            // Direct Run paths may never invoke InteractionObjectPair callbacks.
            // Report the admitted start here; the callback deduplicates if EA
            // invokes it later.
            pair.Recorder.Started(actor);
            return true;
        }

        private static void RejectUnserializableWireAction(Sim actor, InteractionInstance item, ulong sourceId, string reason)
        {
            if (item == null || actor == null || actor.SimDescription == null) return;
            sWireCaptureErrors[item.Id] = true;
            WireAction action = GetWireAction(NetworkSimId(actor.SimDescription), sourceId);
            action.Failed = true;
            action.Terminal = 3;
            StopWireGroup(action, 3);
            if (!item.Cancelled)
            {
                item.Cancelled = true;
                item.CancelledReason = ExitReason.CanceledByScript;
            }
            Log("rich capture cancelled local=" + item.Id + " type=" + item.GetType().FullName + " reason=" + reason);
        }

        private static void InstallInteractionExecutionGate()
        {
            AppDomain.CurrentDomain.SetData(InteractionExecutionGateKey, sInteractionExecutionGate);
            Log("interaction execution gate registered");
        }

        private static void RemoveInteractionExecutionGate()
        {
            if (Object.ReferenceEquals(AppDomain.CurrentDomain.GetData(InteractionExecutionGateKey), sInteractionExecutionGate))
                AppDomain.CurrentDomain.SetData(InteractionExecutionGateKey, null);
        }

        private static string InteractionPayloadPath(ulong sim, ulong source)
        { return sPlayerSessionDirectory + "\\actions\\" + sim + "-" + source + ".wire"; }

        private static void ResetWireInteractions()
        { sWireOutgoing.Clear(); sWireCaptureErrors.Clear(); sWireLocalActions.Clear(); sWireTransmitted.Clear(); sWireCommitted.Clear(); sWireProposedChecksums.Clear(); sWireRemoteActions.Clear(); sWireIncoming.Clear(); sWireIncomingKeys.Clear(); }

        private static void CaptureWireAction(Sim actor, InteractionInstance item)
        {
            if (MultiplayerSessionFailed) return;
            if (item is Sim.LeaveConversationImmediately) return;
#if NATIVE_BUY_TRIAL
            if (item is NativeBuyTrial
#if NATIVE_BUILD_TRACE
                || item is NativeConstructionTrial
#endif
                ) return;
#endif
            if (RejectSessionPhoneInteraction(item, actor)) return;
            if (BuyPresenceBlocks(item.Target as Sim)) return;
            InteractionInstanceParameters parameters = item.GetInteractionParameters();
            uint flags = (uint)parameters.Flags;
            // Proven children inherit their root above. Unbound interactions
            // must be proposed regardless of UserDirected; flags=0 is common
            // for engine-created actions such as GoHome.
            if ((flags & 0x08) != 0 || item is SocialInteractionB) return;
            if (sSentChats.ContainsKey(item.Id) || sWireCaptureErrors.ContainsKey(item.Id)) return;
            ulong simId = NetworkSimId(actor.SimDescription), sourceId = WireInteractionSourceId(item);
            WireAction lineage = MatchWireMember(actor, item);
            if (lineage != null && (lineage.Sim != simId || lineage.Id != sourceId))
            {
                // Some EA children keep UserDirected without Continuation.
                // Proven lineage wins over flags: do not send a second command.
                AttachWireCallbacks(item, lineage.Sim, lineage.Id);
                return;
            }
            // Register before serialization: even a rejected command has a real
            // local lifetime and must not masquerade as replicated movement.
            sWireLocalActions[sourceId] = item;
            BeginWireSimulation(simId, sourceId, item.Target);
            AttachWireCallbacks(item, simId, sourceId);
            if (MultiplayerSessionFailed) return;
            if (ShouldDeferWireCommandCapture(item)) return;
            if (sWireOutgoing.Count >= 64) { FailMultiplayerSession("CAPTURE_QUEUE_FULL", "A fila de interacoes locais excedeu 64 comandos."); return; }
            string payload, reason;
            if (!TryCaptureInteraction(item, out payload, out reason))
            {
                Log("rich capture rejected sim=" + NetworkSimId(actor.SimDescription) + " id=" + item.Id + " definition=" +
                    (item.InteractionDefinition == null ? "none" : item.InteractionDefinition.GetType().FullName) + " reason=" + reason);
                RejectUnserializableWireAction(actor, item, sourceId, reason);
                return;
            }
            sWireProposedChecksums[sourceId] = WireHash(payload);
            sWireOutgoing.Enqueue(new PendingWireAction { SimId = simId, SourceId = sourceId, Payload = payload });
            sSentChats[item.Id] = true;
            EnableWireTransport(simId, sourceId);
            Log("rich capture sim=" + simId + " id=" + sourceId + " tick=" + unchecked((uint)Environment.TickCount) + " local=" + item.Id + " definition=" + item.InteractionDefinition.GetType().FullName + " bytes=" + payload.Length);
        }

        private static void FlushWireInteractions()
        {
            if (MultiplayerSessionFailed) return;
            ProcessIncomingWireAction();
            if (MultiplayerSessionFailed) return;
            PublishWireCancellations();
            if (MultiplayerSessionFailed) return;
            // A queued interaction may not have reached its inventory baseline
            // yet. A later interaction can already be at its entry gate waiting
            // for its own B0 commit. Let that ready command pass the unprepared
            // one, or both the queue and the simulator task wait indefinitely.
            PendingWireAction action = null;
            int pending = sWireOutgoing.Count;
            for (int index = 0; index < pending; ++index)
            {
                PendingWireAction candidate = sWireOutgoing.Dequeue();
                InteractionInstance queued;
                if (IsWireActionStopped(candidate.SimId, candidate.SourceId) ||
                    (sWireLocalActions.TryGetValue(candidate.SourceId, out queued) && queued != null && queued.Cancelled))
                {
                    AbandonWireTransport(candidate.SimId, candidate.SourceId);
                    Log("rich command abandoned-before-send sim=" + candidate.SimId + " id=" + candidate.SourceId);
                }
                else if (action == null && CanSendNetworkInventoryCommand(candidate.SimId, candidate.SourceId)) action = candidate;
                else sWireOutgoing.Enqueue(candidate);
            }
            if (action == null) return;
            try
            {
                InteractionInstance original;
                sWireLocalActions.TryGetValue(action.SourceId, out original);
                PrepareWireResourceClaims(action, original);
                WriteInteractionPayloadFile(InteractionPayloadPath(action.SimId, action.SourceId), action.Payload);
                if (PlayerNetworkTransportEnabled)
                    WriteInteractionPayloadFile(sPlayerSessionDirectory + "\\actions\\" + action.SimId + "-" + action.SourceId + ".claims", action.Claims);
                if (!PublishShared(RichInteractionCommand, action.SimId, action.SourceId, WireHash(action.Payload)))
                { sWireOutgoing.Enqueue(action); return; }
                sWireTransmitted[action.SourceId] = true;
                Log("rich command sent sim=" + action.SimId + " id=" + action.SourceId + " tick=" + unchecked((uint)Environment.TickCount) + " bytes=" + action.Payload.Length);
            }
            catch (Exception ex)
            {
                Log("rich send error sim=" + action.SimId + " id=" + action.SourceId + " attempt=" + (++action.Attempts) + " " + ex.GetType().Name + " " + ex.Message);
                AbandonWireTransport(action.SimId, action.SourceId);
                FailMultiplayerSession("COMMAND_SEND_IO", "Falha ao enviar interacao " + action.SourceId + ": " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        private static void ReceiveWireInteraction(ulong sim, ulong source, ulong checksum)
        {
            if (MultiplayerSessionFailed) return;
            if (!WireSourceIncarnationCurrent(sim, source))
            { Log("rich command ignored old incarnation sim=" + sim + " id=" + source); return; }
            if (PlayerNetworkTransportEnabled && sim == PlayerNetworkBase + (ulong)sPlayerSlot)
            {
                ulong expected;
                if (!sWireLocalActions.ContainsKey(source) || !sWireProposedChecksums.TryGetValue(source, out expected) || expected != checksum)
                {
                    FailMultiplayerSession("SERVER_COMMAND_COMMIT", "O servidor confirmou uma interacao local desconhecida ou diferente: " + source);
                    return;
                }
                if (!sWireCommitted.ContainsKey(source))
                {
                    sWireCommitted[source] = true;
                    GetWireAction(sim, source).ServerAdmitted = true;
                    Log("rich command server-committed sim=" + sim + " id=" + source + " tick=" + unchecked((uint)Environment.TickCount));
                }
                return; // Confirmation releases the original; never create a duplicate Run.
            }
            string key = sim + ":" + source;
            if (sWireRemoteActions.ContainsKey(key) || sWireIncomingKeys.ContainsKey(key)) return;
            Log("rich command remote-committed sim=" + sim + " id=" + source + " tick=" + unchecked((uint)Environment.TickCount));
            if (sWireIncoming.Count >= 128)
            { FailMultiplayerSession("REPLAY_QUEUE_FULL", "A fila de interacoes recebidas excedeu 128 comandos."); return; }
            if (PlayerNetworkTransportEnabled) GetWireAction(sim, source).ServerAdmitted = true;
            PinNetworkInventoryForReplay(sim, source);
            sWireIncoming.Enqueue(new PendingWireAction { SimId = sim, SourceId = source, Payload = checksum.ToString() });
            sWireIncomingKeys[key] = true;
        }

        private static bool WireCommandReadyToStart(ulong command)
        { return PlayerNetworkTransportEnabled ? sWireCommitted.ContainsKey(command) : sWireTransmitted.ContainsKey(command); }

        private static void ReleaseStoppedWireReplay(PendingWireAction pending)
        {
            sWireIncomingKeys.Remove(pending.SimId + ":" + pending.SourceId);
            ReleaseNetworkInventoryReplay(pending.SimId, pending.SourceId);
            WireAction action = FindWireAction(pending.SimId, pending.SourceId);
            // The commit may have been stopped while waiting for its inventory
            // baseline, before it ever acquired the local group locks.
            if (action != null && action.ServerAdmitted && action.Released && !action.ServerFinalized)
                action.DrainQueued = true;
        }

        private static void DiscardStoppedWireReplays(ulong departedSim)
        {
            int pending = sWireIncoming.Count;
            for (int index = 0; index < pending; ++index)
            {
                PendingWireAction action = sWireIncoming.Dequeue();
                if (action.SimId == departedSim || IsWireActionStopped(action.SimId, action.SourceId))
                    ReleaseStoppedWireReplay(action);
                else sWireIncoming.Enqueue(action);
            }
        }

        private static void ProcessIncomingWireAction()
        {
            if (MultiplayerSessionFailed) return;
            if (sWireIncoming.Count == 0) return;
            PendingWireAction action = sWireIncoming.Peek();
            ulong sim = action.SimId, source = action.SourceId;
            if (!WireSourceIncarnationCurrent(sim, source) || IsWireActionStopped(sim, source))
            {
                ReleaseStoppedWireReplay(sWireIncoming.Dequeue());
                Log("rich command skipped-terminal sim=" + sim + " id=" + source);
                return;
            }
            SimDescription description = FindNetworkSim(sim);
            if (description == null || description.CreatedSim == null) return;
            if (!IsNetworkInventoryReadyForReplay(sim, source)) return;
            try
            {
                if (action.VerifiedPayload == null)
                {
                    action.VerifiedPayload = ReadInteractionPayloadFile(InteractionPayloadPath(sim, source));
                    if (WireHash(action.VerifiedPayload) != UInt64.Parse(action.Payload))
                        throw new InvalidOperationException("interaction payload checksum mismatch");
                }
                if (WireRideCarTargetUnavailable(action.VerifiedPayload))
                {
                    if (action.MissingRideCarSince == DateTime.MinValue)
                    {
                        action.MissingRideCarSince = DateTime.UtcNow;
                        Log("rich ride car waiting sim=" + sim + " id=" + source);
                    }
                    if ((DateTime.UtcNow - action.MissingRideCarSince).TotalSeconds < 15) return;
                    sWireIncoming.Dequeue(); sWireIncomingKeys.Remove(sim + ":" + source);
                    ReleaseNetworkInventoryReplay(sim, source);
                    Log("rich ride car timed out; canceling ride sim=" + sim + " id=" + source);
                    NotifyWireLifecycle(sim, source, 3, description.CreatedSim);
                    StopWireGroup(GetWireAction(sim, source), 3);
                    return;
                }
                if (action.MissingRideCarSince != DateTime.MinValue)
                    Log("rich ride car ready sim=" + sim + " id=" + source + " waitedMs=" +
                        (int)(DateTime.UtcNow - action.MissingRideCarSince).TotalMilliseconds);
            }
            catch (Exception ex)
            {
                sWireIncoming.Dequeue(); sWireIncomingKeys.Remove(sim + ":" + source);
                ReleaseNetworkInventoryReplay(sim, source);
                Log("rich receive error sim=" + sim + " id=" + source + " " + ex.GetType().Name + " " + ex.Message);
                FailMultiplayerSession("REPLAY_PAYLOAD", "Falha ao ler/validar a interacao " + source + ": " + ex.GetType().Name + ": " + ex.Message);
                return;
            }
            sWireIncoming.Dequeue(); sWireIncomingKeys.Remove(sim + ":" + source);
            try
            {
                if (IsLocalPlayerSim(description)) return;
                if (IsWireActionStopped(sim, source)) { Log("rich command skipped-terminal sim=" + sim + " id=" + source); return; }
                string rejection;
                if (!ApplyInteractionPayload(sim, source, action.VerifiedPayload, out rejection))
                    FailMultiplayerSession("REPLAY_RECONSTRUCTION", "Nao foi possivel reconstruir/adicionar a interacao recebida " + source + ": " + rejection);
            }
            catch (Exception ex)
            {
                Log("rich receive error sim=" + sim + " id=" + source + " " + ex.GetType().Name + " " + ex.Message);
                FailMultiplayerSession("REPLAY_PAYLOAD", "Falha ao ler/validar a interacao " + source + ": " + ex.GetType().Name + ": " + ex.Message);
            }
            finally { ReleaseNetworkInventoryReplay(sim, source); }
        }

        private static bool CancelWireInteraction(ulong sim, ulong source)
        {
            WireAction action = FindWireAction(sim, source);
            if (action == null) return false;
            ReceiveWireLifecycle(sim, source, 4);
            Log("rich cancel applied-group sim=" + sim + " source=" + source + " members=" + action.Members.Count);
            return true;
        }

        private static void PublishWireCancellations()
        {
            foreach (SimDescription description in sPlayerSims.Values)
                if (description != null && description.CreatedSim != null) ObserveWireQueue(description.CreatedSim);
        }
    }
}
