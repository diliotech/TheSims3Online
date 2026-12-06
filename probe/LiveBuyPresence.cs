using System;
using System.Collections.Generic;
using Sims3.Gameplay;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.ObjectComponents;
using Sims3.SimIFace;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const uint BuyPresenceFrame = 0xffffffd8;
        private sealed class BuyPresence
        {
            internal ulong Revision;
            internal ulong Mode;
            internal Sim AppliedActor;
        }
        private static readonly Dictionary<ulong, BuyPresence> sBuyPresence = new Dictionary<ulong, BuyPresence>();
        private static ulong sBuyPresenceSequence, sBuyPresencePending;
        private const ulong Buying = 1, Building = 2;
        private static ulong sBuyPresenceLocal;
#if NATIVE_BUY_TRIAL
        private static bool sPausedInEditorLogged;
#endif

        private static void ResetBuyPresence()
        {
            foreach (BuyPresence state in sBuyPresence.Values) RestoreBuyPresenceActor(state);
            sBuyPresence.Clear();
            sBuyPresenceSequence = sBuyPresencePending = 0;
            sBuyPresenceLocal = 0;
#if NATIVE_BUY_TRIAL
            sPausedInEditorLogged = false;
#endif
        }

        private static void ChangeLocalBuyPresence(ulong mode)
        {
            if (!PlayerNetworkTransportEnabled || !sRecoveryReadySent || mode == sBuyPresenceLocal) return;
            sBuyPresenceLocal = mode;
            sBuyPresencePending = NextEpochSequence(ref sBuyPresenceSequence);
            ReceiveBuyPresence(PlayerNetworkBase + (ulong)sPlayerSlot, sBuyPresencePending, mode);
        }

        private static ulong BuyPresenceMode(Sim target)
        {
            if (target == null || target.SimDescription == null) return 0;
            BuyPresence state;
            return sBuyPresence.TryGetValue(NetworkSimId(target.SimDescription), out state) ? state.Mode : 0;
        }

        private static bool BuyPresenceBlocks(Sim target) { return BuyPresenceMode(target) != 0; }

        private static string BuyPresenceTooltip(Sim target)
        {
            ulong mode = BuyPresenceMode(target);
            return mode == Building ? ModText("Build.TooltipStatus") :
                mode == Buying ? ModText("Buy.TooltipStatus") : null;
        }

        private static void ForgetBuyPresence(ulong sim)
        {
            BuyPresence state;
            if (!sBuyPresence.TryGetValue(sim, out state)) return;
            RestoreBuyPresenceActor(state);
            sBuyPresence.Remove(sim);
        }

        private static void RestoreBuyPresenceActor(BuyPresence state)
        {
            Sim actor = state.AppliedActor;
            state.AppliedActor = null;
            if (actor == null || actor.HasBeenDestroyed) return;
            try
            {
                actor.EnableInteractions(InteractionsDisabledType.UserDirected);
                actor.SetOpacity(1f, 0.25f);
                Log("buy presence restored object=" + actor.ObjectId.Value + " opacity=1");
            }
            catch (Exception error) { Log("buy presence restore failed " + error); }
        }

        private static void ReceiveBuyPresence(ulong sim, ulong revision, ulong status)
        {
            if (sim <= PlayerNetworkBase || sim > PlayerNetworkBase + 2 || status > Building ||
                !WireSourceIncarnationCurrent(sim, revision)) return;
            BuyPresence state;
            if (!sBuyPresence.TryGetValue(sim, out state))
                sBuyPresence.Add(sim, state = new BuyPresence());
            if (revision <= state.Revision) return;
            state.Revision = revision;
            state.Mode = status;
            ApplyBuyPresenceActor(sim, state);
        }

        private static void ApplyBuyPresenceActor(ulong sim, BuyPresence state)
        {
            SimDescription description = state.Mode != 0 ? FindNetworkSim(sim) : null;
            Sim actor = description == null ? null : description.CreatedSim;
            if (actor == state.AppliedActor) return;
            RestoreBuyPresenceActor(state);
            if (actor == null || actor.HasBeenDestroyed) return;
            try
            {
                actor.DisableInteractions(InteractionsDisabledType.UserDirected);
                state.AppliedActor = actor;
                actor.SetOpacity(0.45f, 0.25f);
                Log("buy presence set sim=" + sim + " opacity=0.45");
            }
            catch (Exception error) { Log("buy presence apply failed " + error); }
        }

        private static void PollBuyPresence()
        {
#if NATIVE_BUY_TRIAL
            ulong mode = 0;
            if (sNativeBuyTrialLot != null)
            {
                if (GameStates.IsBuyState) mode = Buying;
#if NATIVE_BUILD_TRACE
                else if (GameStates.GetInWorldSubState() is BuildModeState) mode = Building;
#endif
            }
            if (mode != 0 || sBuyPresenceLocal != 0 || KeepNativeBuyRunning())
            {
                if (!sPausedInEditorLogged && (GameUtils.IsPaused() ||
                    Sims3.Gameplay.Gameflow.CurrentGameSpeed == Sims3.SimIFace.Gameflow.GameSpeed.Pause))
                {
                    sPausedInEditorLogged = true;
                    Log("construction PAUSE OBSERVED mode=" + mode);
                }
            }
            else sPausedInEditorLogged = false;
            ChangeLocalBuyPresence(mode);
#endif
            if (sBuyPresencePending != 0 && PublishShared(BuyPresenceFrame, PlayerNetworkBase + (ulong)sPlayerSlot,
                sBuyPresencePending, sBuyPresenceLocal)) sBuyPresencePending = 0;
            foreach (KeyValuePair<ulong, BuyPresence> pair in sBuyPresence)
                ApplyBuyPresenceActor(pair.Key, pair.Value);
        }
    }
}
