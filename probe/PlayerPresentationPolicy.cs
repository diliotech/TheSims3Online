using System;
using System.Collections.Generic;
using System.Reflection;
using Sims3.Gameplay.Abstracts;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.ActorSystems;
using Sims3.Gameplay.Autonomy;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Interactions;
using Sims3.Gameplay.Interfaces;
using Sims3.Gameplay.ThoughtBalloons;
using Sims3.SimIFace;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private static bool sPlayerPresentationStarted, sPlayerPresentationEnforcing;
        private const ulong PresentationBalloonBlocker = 0x5453335050520000UL;
        private static readonly Dictionary<Sim, PresentationState> sPlayerPresentation = new Dictionary<Sim, PresentationState>();
        private static readonly Dictionary<string, FieldInfo> sPresentationFields = new Dictionary<string, FieldInfo>();
        private static readonly Dictionary<FieldInfo, object> sIdleTuning = new Dictionary<FieldInfo, object>();
        private static readonly Dictionary<FieldInfo, object> sMutedIdleTuning = new Dictionary<FieldInfo, object>();
        private sealed class PresentationState
        {
            public Sim Sim;
            public int Slot;
            public ThoughtBalloonManager Balloons;
            public bool BalloonOwned;
            public IdleManager Idle;
            public bool UniqueOwned, OriginalUnique;
            public LookAtManager Look;
            public bool LookOwned;
            public OverlayComponent Overlay;
            public object OriginalOverlay;
            public bool OverlayOwned;
            public StateMachineClient StandingMachine;
            public bool StandingCallbackOwned, CustomIdleCallbackOwned, DynamicIdleCallbackOwned;
            public StateMachineClient SeatedMachine;
            public SittingPosture SeatedPosture;
            public string SeatedFacialState;
            public bool SeatedCallbackOwned;
            public InteractionQueue Queue;
            public InteractionQueue.QueueChangedCallback QueueCallback;
            public readonly Dictionary<TimedIdleAnimationTrack, float[]> Timers = new Dictionary<TimedIdleAnimationTrack, float[]>();
            public bool Quiet;
        }

        // These private storage fields are verified against the extracted EA
        // assembly. The mutations use the game's public presentation operations;
        // reflection preserves each component's exact previous flags and timers.
        private static FieldInfo PresentationField(Type type, string name)
        {
            string key = type.FullName + ":" + name;
            FieldInfo field;
            if (sPresentationFields.TryGetValue(key, out field)) return field;
            field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            if (field == null) throw new MissingFieldException(type.FullName, name);
            sPresentationFields.Add(key, field);
            return field;
        }

        private static void StartPlayerPresentationPolicy()
        {
            if (!PlayerModeEnabled) return;
            bool first = !sPlayerPresentationStarted;
            sPlayerPresentationStarted = true;
            if (first)
            {
                try { MuteIdleTuning(); }
                catch (Exception ex) { RestoreIdleTuning(); SessionPolicyError("player-presentation-tuning", ex); }
                Log("player presentation enabled balloons=blocked idle-reactions=off manual-animations=preserved breathing=preserved");
            }
            EnforcePlayerPresentationPolicy();
        }

        private static void StopPlayerPresentationPolicy()
        {
            sPlayerPresentationStarted = false;
            foreach (PresentationState state in new List<PresentationState>(sPlayerPresentation.Values)) ReleasePlayerPresentation(state);
            sPlayerPresentation.Clear();
            RestoreIdleTuning();
        }

        private static void MuteIdleTuning()
        {
            // Zero the random posture/facial choices. Distress scheduling also
            // reads its own idle tables directly, without checking these odds.
            foreach (string name in new[] { "kStandingIdleChance", "kSeatedIdleChance", "kMoodIdleChance",
                "kBuffIdleChance", "kTraitIdleChance", "kFacialMoodIdleChance", "kFacialBuffIdleChance",
                "kFacialTraitIdleChance", "sMoodIdleAnimations", "sTraitIdleAnimations", "sBuffIdleAnimations" })
            {
                FieldInfo field = typeof(IdleManager).GetField(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (field == null) throw new MissingFieldException(typeof(IdleManager).FullName, name);
                object muted = Activator.CreateInstance(field.FieldType);
                sIdleTuning.Add(field, field.GetValue(null));
                sMutedIdleTuning.Add(field, muted);
                field.SetValue(null, muted);
            }
        }

        private static void RestoreIdleTuning()
        {
            foreach (KeyValuePair<FieldInfo, object> entry in sIdleTuning)
                if (Object.Equals(entry.Key.GetValue(null), sMutedIdleTuning[entry.Key]))
                    entry.Key.SetValue(null, entry.Value);
            sIdleTuning.Clear();
            sMutedIdleTuning.Clear();
        }

        private static bool PresentationMustPreserveCommand(Sim sim)
        {
            // Even a non-user interaction can be a continuation/receiver of a
            // player command. Preserve every live/queued interaction and wire
            // route, rather than inferring safety from a displayed queue icon.
            if (WirePositionLocked(NetworkSimId(sim.SimDescription)) || sim.IsRouting || sim.CurrentInteraction != null) return true;
            InteractionQueue queue = sim.InteractionQueue;
            if (queue == null) return true;
            if (queue.RunningInteraction != null || queue.TransitionInteraction != null) return true;
            foreach (InteractionInstance interaction in queue.InteractionList)
                if (interaction != null && !interaction.Cancelled) return true;
            return false;
        }

        // Also available to command producers that perform a synchronous route
        // before adding an interaction. QueueChanged handles normal queue paths.
        private static void PreparePlayerPresentationForCommand(Sim sim)
        {
            PresentationState state;
            if (sim == null || !sPlayerPresentation.TryGetValue(sim, out state)) return;
            try { ReleaseQuietPlayerPresentation(state); }
            catch (Exception ex) { SessionPolicyError("player-presentation-command", ex); }
        }

        private static void EnforcePlayerPresentationPolicy()
        {
            if (!sPlayerPresentationStarted || !PlayerModeEnabled || sPlayerPresentationEnforcing) return;
            sPlayerPresentationEnforcing = true;
            try
            {
                List<Sim> live = new List<Sim>();
                foreach (KeyValuePair<int, SimDescription> player in new List<KeyValuePair<int, SimDescription>>(sPlayerSims))
                {
                    Sim sim = player.Value == null ? null : player.Value.CreatedSim;
                    if (sim == null || sim.HasBeenDestroyed || !sim.InWorld || sim.SimDescription == null) continue;
                    live.Add(sim);
                    try
                    {
                        PresentationState state;
                        if (!sPlayerPresentation.TryGetValue(sim, out state))
                        {
                            state = new PresentationState(); state.Sim = sim; state.Slot = player.Key;
                            sPlayerPresentation.Add(sim, state);
                            Log("player presentation registered sim=" + NetworkSimId(player.Value) + " slot=" + player.Key);
                        }
                        ObservePresentationQueue(state);
                        SuppressPlayerBalloons(state);
                        bool command = PresentationMustPreserveCommand(sim);
                        bool enteringQuiet = !state.Quiet && !command;
                        if (command) ReleaseQuietPlayerPresentation(state);
                        else SuppressQuietPlayerPresentation(state);
                        SuppressIdleCallbacks(state, !command, enteringQuiet);
                    }
                    catch (Exception ex) { SessionPolicyError("player-presentation:" + player.Key, ex); }
                }
                foreach (Sim old in new List<Sim>(sPlayerPresentation.Keys))
                    if (!live.Contains(old)) { ReleasePlayerPresentation(sPlayerPresentation[old]); sPlayerPresentation.Remove(old); }
            }
            finally { sPlayerPresentationEnforcing = false; }
        }

        private static void ObservePresentationQueue(PresentationState state)
        {
            if (state.Queue == state.Sim.InteractionQueue) return;
            if (state.Queue != null && state.QueueCallback != null) state.Queue.QueueChanged -= state.QueueCallback;
            state.Queue = state.Sim.InteractionQueue;
            if (state.Queue == null) return;
            PresentationState captured = state;
            state.QueueCallback = delegate
            {
                try
                {
                    // Release immediately on queue insertion, before its Run can
                    // request any manual/social/continuation animation or look-at.
                    if (PresentationMustPreserveCommand(captured.Sim)) ReleaseQuietPlayerPresentation(captured);
                }
                catch (Exception ex) { SessionPolicyError("player-presentation-queue", ex); }
            };
            state.Queue.QueueChanged += state.QueueCallback;
        }

        private static void SuppressPlayerBalloons(PresentationState state)
        {
            ThoughtBalloonManager manager = state.Sim.ThoughtBalloonManager;
            if (state.Balloons != manager)
            {
                ReleasePlayerBalloons(state);
                state.Balloons = manager;
            }
            if (manager == null) return; // A newly instantiated Sim can be incomplete.
            List<ulong> blockers = (List<ulong>)PresentationField(typeof(ThoughtBalloonManager), "mBalloonBlockers").GetValue(manager);
            if (blockers == null) return;
            ulong token = PresentationBalloonBlocker + (ulong)state.Slot;
            if (!blockers.Contains(token)) { blockers.Add(token); state.BalloonOwned = true; }
            // EA AddBlocker uses this same membership list. A unique policy token
            // avoids removing another game's blocker keyed by the Sim's ObjectId.
            if (manager.CurrentBalloon != null) manager.KillBalloon(manager.CurrentBalloon);
        }

        private static void ReleasePlayerBalloons(PresentationState state)
        {
            if (state.Balloons != null && state.BalloonOwned)
            {
                List<ulong> blockers = (List<ulong>)PresentationField(typeof(ThoughtBalloonManager), "mBalloonBlockers").GetValue(state.Balloons);
                if (blockers != null) blockers.Remove(PresentationBalloonBlocker + (ulong)state.Slot);
            }
            state.BalloonOwned = false; state.Balloons = null;
        }

        private static void SuppressQuietPlayerPresentation(PresentationState state)
        {
            Sim sim = state.Sim;
            if (state.Idle != sim.IdleManager || state.Look != sim.LookAtManager || state.Overlay != sim.OverlayComponent)
                ReleaseQuietPlayerPresentation(state);
            bool entering = !state.Quiet;
            state.Quiet = true;
            state.Idle = sim.IdleManager;
            if (state.Idle != null)
            {
                if (!state.UniqueOwned) { state.OriginalUnique = state.Idle.DisallowUniqueIdleAnimations; state.UniqueOwned = true; }
                state.Idle.DisallowUniqueIdleAnimations = true;
                // EA uses separate controllers for random facial clips and facial Jazz.
                state.Idle.StopFacialIdle(false);
                state.Idle.StopFacialIdle(true);
                state.Idle.StopIdleSound();
                if (state.Idle.IsCrying) state.Idle.StopCrying(state.Idle.cryingCauses);
                ClearPresentationIdleTracks(state);
            }
            state.Look = sim.LookAtManager;
            if (state.Look != null && state.Look.IsEnabled) { state.Look.DisableLookAts(); state.LookOwned = true; }
            state.Overlay = sim.OverlayComponent;
            if (state.Overlay != null)
            {
                FieldInfo parts = PresentationField(typeof(OverlayComponent), "mInteractionPartsUsedFlags");
                if (!state.OverlayOwned) { state.OriginalOverlay = parts.GetValue(state.Overlay); state.OverlayOwned = true; }
                if (entering) state.Overlay.StopAllOverlays();
                state.Overlay.UpdateInteractionFreeParts(AwarenessLevel.OverlayNone);
            }
            if (entering) Log("player presentation quiet sim=" + NetworkSimId(sim.SimDescription) + " balloons=blocked lookats=off unique-idles=off overlays=blocked base-pose=EA-neutral");
        }

        private static void SuppressIdleCallbacks(PresentationState state, bool quiet, bool enteringQuiet)
        {
            Sim sim = state.Sim;
            Sim.StandingPosture standing = sim.Standing as Sim.StandingPosture;
            StateMachineClient machine = standing == null || sim.Posture != standing ? null : standing.CurrentStateMachine;
            bool standingChanged = state.StandingMachine != machine;
            if (standingChanged) RestorePresentationStandingCallbacks(state);
            if (machine != null)
            {
                state.StandingMachine = machine;
                bool removed = machine.RemoveEventHandler(new SacsEventHandler(sim.ChooseStandingIdle));
                if (removed) state.StandingCallbackOwned = true;
                // custom_idle can enqueue a hidden autonomous interaction by itself.
                if (machine.RemoveEventHandler(new SacsEventHandler(sim.PlayCustomIdle))) state.CustomIdleCallbackOwned = true;
                // Dynamic idle can restart facial animation and change the overlay mask.
                if (machine.RemoveEventHandler(new SacsEventHandler(sim.PlayDynamicIdle))) state.DynamicIdleCallbackOwned = true;
                if (quiet && (enteringQuiet || standingChanged || removed)) standing.SetDefaultIdleAnim();
            }
            SuppressSeatedPlayerIdle(state);
        }

        private static void SuppressSeatedPlayerIdle(PresentationState state)
        {
            SittingPosture sitting = state.Sim.Posture as SittingPosture;
            StateMachineClient machine = sitting == null ? null : sitting.CurrentStateMachine;
            if (state.SeatedPosture != sitting || state.SeatedMachine != machine) RestorePresentationSeatedCallbacks(state);
            if (machine == null) return;

            state.SeatedPosture = sitting;
            state.SeatedMachine = machine;
            if (machine.RemoveEventHandler(new SacsEventHandler(state.Sim.ChooseSeatedIdle))) state.SeatedCallbackOwned = true;
            // EA registers this handler on the particular seat's base idle state.
            // Leave the state itself installed so the Sim remains seated.
            GameObject seatObject = sitting.Container as GameObject;
            ISittable seat = seatObject == null ? null : SittingHelpers.CastToSittable(seatObject);
            if (seat == null) return;
            string idleState = seat.GetIdleStateName(state.Sim);
            if (!string.IsNullOrEmpty(idleState) && machine.RemoveEventHandler(new SacsEventHandler(sitting.TriggerFacialIdle)))
                state.SeatedFacialState = idleState;
        }

        private static void ClearPresentationIdleTracks(PresentationState state)
        {
            IdleManager idle = state.Idle;
            IdleAnimationTrack immediate = (IdleAnimationTrack)PresentationField(typeof(IdleManager), "mNonDistress").GetValue(idle);
            if (immediate != null) immediate.Clear();
            IdleAnimationTrack[] distress = (IdleAnimationTrack[])PresentationField(typeof(IdleManager), "mDistressImmediate").GetValue(idle);
            if (distress != null) foreach (IdleAnimationTrack track in distress) if (track != null) track.Clear();
            TimedIdleAnimationTrack[] timed = (TimedIdleAnimationTrack[])PresentationField(typeof(IdleManager), "mDistressTimed").GetValue(idle);
            if (timed == null) return;
            FieldInfo next = PresentationField(typeof(TimedIdleAnimationTrack), "mNextAnimTime");
            foreach (TimedIdleAnimationTrack track in timed)
            {
                if (track == null) continue;
                float[] times;
                if (!state.Timers.TryGetValue(track, out times))
                { times = new float[] { (float)next.GetValue(track), 0f }; state.Timers.Add(track, times); }
                track.Clear(); track.ResetTimer(1440f);
                times[1] = (float)next.GetValue(track);
            }
        }

        private static void RestorePresentationStandingCallbacks(PresentationState state)
        {
            if (state.StandingMachine != null && !state.Sim.HasBeenDestroyed && state.Sim.InWorld)
            {
                if (state.StandingCallbackOwned)
                    state.StandingMachine.AddPersistentStateEnteredEventHandler("standing_idle", new SacsEventHandler(state.Sim.ChooseStandingIdle));
                if (state.CustomIdleCallbackOwned)
                    state.StandingMachine.AddPersistentStateEnteredEventHandler("custom_idle", new SacsEventHandler(state.Sim.PlayCustomIdle));
                if (state.DynamicIdleCallbackOwned)
                    state.StandingMachine.AddPersistentStateEnteredEventHandler("dynamic_idle", new SacsEventHandler(state.Sim.PlayDynamicIdle));
            }
            state.StandingMachine = null;
            state.StandingCallbackOwned = state.CustomIdleCallbackOwned = state.DynamicIdleCallbackOwned = false;
        }

        private static void RestorePresentationSeatedCallbacks(PresentationState state)
        {
            if (state.SeatedMachine != null && !state.Sim.HasBeenDestroyed && state.Sim.InWorld &&
                state.SeatedPosture.CurrentStateMachine == state.SeatedMachine)
            {
                if (state.SeatedCallbackOwned)
                    state.SeatedMachine.AddPersistentStateEnteredEventHandler("DynamicIdle", new SacsEventHandler(state.Sim.ChooseSeatedIdle));
                if (state.SeatedFacialState != null)
                    state.SeatedMachine.AddPersistentStateEnteredEventHandler(state.SeatedFacialState, new SacsEventHandler(state.SeatedPosture.TriggerFacialIdle));
            }
            state.SeatedMachine = null;
            state.SeatedPosture = null;
            state.SeatedCallbackOwned = false;
            state.SeatedFacialState = null;
        }

        private static void ReleaseQuietPlayerPresentation(PresentationState state)
        {
            if (state.UniqueOwned && state.Idle != null && state.Idle.DisallowUniqueIdleAnimations) state.Idle.DisallowUniqueIdleAnimations = state.OriginalUnique;
            if (state.LookOwned && state.Look != null && !state.Look.IsEnabled) state.Look.EnableLookAts();
            if (state.OverlayOwned && state.Overlay != null)
            {
                FieldInfo parts = PresentationField(typeof(OverlayComponent), "mInteractionPartsUsedFlags");
                // Restore only our all-parts block. A manual animation may already
                // have installed a newer mask before QueueChanged was delivered.
                if (Convert.ToInt32(parts.GetValue(state.Overlay)) == 0x1fe)
                {
                    parts.SetValue(state.Overlay, state.OriginalOverlay);
                    if (!state.Sim.HasBeenDestroyed && state.Sim.InWorld && state.Sim.OverlayComponent == state.Overlay)
                        Animation.SetLookAtsHidden(state.Sim.ObjectId, (Convert.ToInt32(state.OriginalOverlay) & 0x80) != 0);
                }
            }
            if (state.Timers.Count != 0)
            {
                FieldInfo next = PresentationField(typeof(TimedIdleAnimationTrack), "mNextAnimTime");
                foreach (KeyValuePair<TimedIdleAnimationTrack, float[]> timer in state.Timers)
                    if ((float)next.GetValue(timer.Key) == timer.Value[1]) next.SetValue(timer.Key, timer.Value[0]);
                state.Timers.Clear();
            }
            if (state.Quiet) Log("player presentation command-ready sim=" + NetworkSimId(state.Sim.SimDescription));
            state.Quiet = state.UniqueOwned = state.LookOwned = state.OverlayOwned = false;
            state.Idle = null; state.Look = null; state.Overlay = null; state.OriginalOverlay = null;
        }

        private static void ReleasePlayerPresentation(PresentationState state)
        {
            try
            {
                RestorePresentationStandingCallbacks(state);
                RestorePresentationSeatedCallbacks(state);
                ReleaseQuietPlayerPresentation(state);
            }
            catch (Exception ex) { SessionPolicyError("player-presentation-release", ex); }
            try { ReleasePlayerBalloons(state); }
            catch (Exception ex) { SessionPolicyError("player-presentation-balloons-release", ex); }
            try { if (state.Queue != null && state.QueueCallback != null) state.Queue.QueueChanged -= state.QueueCallback; }
            catch (Exception ex) { SessionPolicyError("player-presentation-queue-release", ex); }
            state.Queue = null; state.QueueCallback = null;
        }
    }
}
