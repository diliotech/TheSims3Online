using System;
using System.Reflection;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Autonomy;
using Sims3.Gameplay.Interactions;
#if NATIVE_BUILD_TRACE
using Sims3.SimIFace;
#endif

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        // The EA success event excludes Sims outside the selected household.
        // Queue cleanup invokes these IOP callbacks for every Sim instead.
        private static void AttachWireCallbacks(InteractionInstance interaction, ulong simId, ulong sourceId)
        {
            RegisterWireMember(interaction, simId, sourceId);
            if (interaction == null || interaction.InteractionObjectPair == null) return;
            try
            {
                InteractionObjectPair original = interaction.InteractionObjectPair;
                WireCallbackPair previous = original as WireCallbackPair;
                if (previous != null)
                {
                    if (previous.Recorder.Matches(interaction, simId, sourceId)) return;
                    original = previous.Original;
                }
                ConfigureNetworkTravelPosture(interaction);
                WireCallbackRecorder recorder = new WireCallbackRecorder(interaction, simId, sourceId);
                interaction.InteractionObjectPair = new WireCallbackPair(original, recorder);
            }
            catch (Exception ex)
            {
                Log("rich callbacks attach error sim=" + simId + " id=" + sourceId + " " + ex.GetType().Name + " " + ex.Message);
                FailMultiplayerSession("LIFECYCLE_CALLBACK_ATTACH", ex.GetType().Name + ": " + ex.Message);
            }
        }

        private sealed class WireCallbackRecorder
        {
            private readonly InteractionInstance mInteraction;
            private readonly ulong mSimId, mSourceId;
            private bool mPrepared, mStarted, mEnded;

            public WireCallbackRecorder(InteractionInstance interaction, ulong simId, ulong sourceId)
            { mInteraction = interaction; mSimId = simId; mSourceId = sourceId; }

            public bool Matches(InteractionInstance interaction, ulong simId, ulong sourceId)
            { return Object.ReferenceEquals(mInteraction, interaction) && mSimId == simId && mSourceId == sourceId; }

            public bool Prepare(Sim actor)
            {
                if (mPrepared && !mEnded && !mInteraction.Cancelled && !MultiplayerSessionFailed &&
                    PrepareServerWireMember(mInteraction, mSimId, mSourceId)) return true;
                bool ready = false;
                try
                {
                    using (SuppressInteractionRandomForCurrentTask())
                    {
                        ready = !mEnded && !mInteraction.Cancelled && !MultiplayerSessionFailed &&
                            PrepareServerWireMember(mInteraction, mSimId, mSourceId) &&
                            !RejectSessionPhoneInteraction(mInteraction, actor) &&
                            PrepareNetworkBootstrapForCommand(mInteraction, mSimId, mSourceId) &&
                            PrepareNetworkInventoryCommandAtStart(mInteraction, mSimId, mSourceId, actor) &&
                            PrepareNetworkTravelAtStart(mInteraction, mSimId, mSourceId, actor);
                    }
                }
                catch (Exception ex) { FailMultiplayerSession("INTERACTION_START_PREPARE", ex.GetType().Name + ": " + ex.Message); }
                if (ready && !MultiplayerSessionFailed && !mInteraction.Cancelled &&
                    PrepareServerWireMember(mInteraction, mSimId, mSourceId))
                { mPrepared = true; return true; }
                // The EA callback is void. StandardExit sets the public entry
                // guard used at the very start of RunInteractionWithoutCleanup,
                // preventing Run after a cancelled/failed yielding preparation.
                if (!mInteraction.StandardEntryCalled) mInteraction.StandardExit(false, false);
                return false;
            }

            public void Started(Sim actor)
            {
                if (mStarted || mEnded) return;
                mStarted = true;
                Report("started", 1U, actor);
            }

            public void Completed(Sim actor)
            {
                if (mEnded) return;
                mEnded = true;
                // This ends one member. Its group may still have a continuation.
                Report("completed", 2U, actor);
            }

            public void Failed(Sim actor)
            {
                if (mEnded) return;
                mEnded = true;
                bool cancelled = false;
                try
                {
                    cancelled = IsWireUserCancellation(mInteraction);
                }
                catch { }
                Report("failed", cancelled ? 4U : 3U, actor);
            }

            private void Report(string state, uint status, Sim actor)
            {
                // Diagnostics and transport must not change EA callback behavior.
                try
                {
                    Log("rich interaction " + state + " sim=" + mSimId + " id=" + mSourceId +
                        " local=" + mInteraction.Id + " status=" + status +
                        " cancelled=" + mInteraction.Cancelled + " cancelReason=" + mInteraction.CancelledReason +
                        " exitReason=" + (actor == null ? "none" : actor.ExitReason.ToString()) +
                        " position=" + (actor == null ? "none" : actor.Position.ToString()));
#if NATIVE_BUILD_TRACE
                    NetworkTravelPlan travel;
                    if (actor != null && actor.LotCurrent != null && !actor.LotCurrent.IsWorldLot &&
                        sNetworkTravelPlans.TryGetValue(NetworkTravelKey(mSimId, mSourceId), out travel) &&
                        travel.Kind == "go-here" && travel.Lot == actor.LotCurrent.LotId)
                    {
                        short actualRoom = World.GetRoomId(travel.Lot, actor.Position, eRoomDefinition.PlacementBlocking);
                        short targetRoom = World.GetRoomId(travel.Lot, travel.Requested, eRoomDefinition.PlacementBlocking);
                        Log("construction route " + state + " id=" + mSourceId + " room=" + actualRoom +
                            " targetRoom=" + targetRoom + " teleport=" + travel.Enabled);
                    }
#endif
                }
                catch { }
                try { RecordWireMember(mInteraction, mSimId, mSourceId, status, actor); }
                catch (Exception ex)
                {
                    try { Log("rich lifecycle notify error sim=" + mSimId + " id=" + mSourceId + " " + ex.GetType().Name + " " + ex.Message); }
                    catch { }
                    FailMultiplayerSession("LIFECYCLE_RECORD", ex.GetType().Name + ": " + ex.Message);
                }
            }
        }

        private sealed class WireCallbackPair : InteractionObjectPair
        {
            private static readonly FieldInfo[] sMetadataFields = typeof(InteractionObjectPair).GetFields(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            public readonly InteractionObjectPair Original;
            public readonly WireCallbackRecorder Recorder;

            public WireCallbackPair(InteractionObjectPair original, WireCallbackRecorder recorder)
                : base()
            {
                Original = original;
                Recorder = recorder;
                CopyMetadata();
            }

            private void CopyMetadata()
            {
                // Copy every EA base field, including private mTargetType. Calling
                // Initialize/AddTuning here could replace custom tuning or resolve
                // a cleared target differently. Definition/Target/Tuning retain
                // their original references; the definition factory is untouched.
                foreach (FieldInfo field in sMetadataFields) field.SetValue(this, field.GetValue(Original));
            }

            public override void CallbackOnStart(Sim actor)
            {
                if (!Recorder.Prepare(actor)) return;
                try { Original.CallbackOnStart(actor); }
                finally { Recorder.Started(actor); }
            }

            public override void CallbackOnCompletion(Sim actor)
            {
                try { Original.CallbackOnCompletion(actor); }
                finally { Recorder.Completed(actor); }
            }

            public override void CallbackOnFailure(Sim actor)
            {
                try { Original.CallbackOnFailure(actor); }
                finally { Recorder.Failed(actor); }
            }

            public override void ClearCallbacks()
            {
                // EA can remove its situation callbacks without disabling the
                // independent lifecycle receipt for this network command.
                Original.ClearCallbacks();
            }

            public override void PersistPostLoad()
            {
                Original.PersistPostLoad();
                CopyMetadata();
            }

            // The cloned IOP belongs to another InteractionInstance. Queue
            // observation attaches its own recorder using GroupId/link lineage.
            public override object Clone() { return Original.Clone(); }
            public override string ToString() { return Original.ToString(); }
            public override int GetHashCode() { return Original.GetHashCode(); }
            public override bool Equals(object other)
            {
                WireCallbackPair pair = other as WireCallbackPair;
                return Original.Equals(pair == null ? other : pair.Original);
            }
        }
    }
}
