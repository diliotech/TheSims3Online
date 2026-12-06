using System;
using System.Collections.Generic;
using System.Reflection;
using Sims3.Gameplay;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Core;
using Sims3.UI;
using Sims3.UI.Hud;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private static bool sSessionRestrictionsStarted;
        private static bool sSessionRestrictionsReported;
        private static IOptionsModel sSessionOptionsModel;
        private static bool sSessionOptionsDirty;
        private static bool sSessionOptionsApplying;
        private static bool sSessionConsoleReflectionChecked;
        private static FieldInfo sSessionConsoleDialogField;
        private static readonly Dictionary<Lot, bool> sSessionBuildLotFlags = new Dictionary<Lot, bool>();
#if NATIVE_BUILD_TRACE
        private static readonly Dictionary<ulong, bool> sReplicatedDisplayFloors = new Dictionary<ulong, bool>();

        private static void MarkReplicatedDisplayFloors(ulong lot)
        {
            sReplicatedDisplayFloors[lot] = true;
            Predicate<ulong> refresh = AppDomain.CurrentDomain.GetData("TS3MP.NativeFloorHudRefresh") as Predicate<ulong>;
            if (refresh != null) refresh(lot);
        }
#endif

        private static void StartSessionRestrictions()
        {
            StopSessionRestrictions();
            sSessionRestrictionsStarted = true;
#if NATIVE_BUILD_TRACE
            AppDomain.CurrentDomain.SetData("TS3MP.ReplicatedDisplayFloors",
                new Predicate<ulong>(sReplicatedDisplayFloors.ContainsKey));
#endif
#if NATIVE_BUY_TRIAL
            AppDomain.CurrentDomain.SetData("TS3MP.NativeBuyHudEntry", new Predicate<int>(OpenBuyFromHud));
            AppDomain.CurrentDomain.SetData("TS3MP.NativeBuyPieBlocked", new Predicate<Sim>(BuyPresenceBlocks));
            AppDomain.CurrentDomain.SetData("TS3MP.NativeBuyTooltipStatus", new Converter<Sim, string>(BuyPresenceTooltip));
#endif
            LotManager.EnteringBuildBuyMode += OnSessionBuildBuyEntering;
            TrySubscribeSessionOptions();
            sSessionOptionsDirty = true;
        }

        private static void StopSessionRestrictions()
        {
            if (sSessionRestrictionsStarted) LotManager.EnteringBuildBuyMode -= OnSessionBuildBuyEntering;
            ResetBuyPresence();
#if NATIVE_BUILD_TRACE
            AppDomain.CurrentDomain.SetData("TS3MP.ReplicatedDisplayFloors", null);
            sReplicatedDisplayFloors.Clear();
#endif
#if NATIVE_BUY_TRIAL
            sNativeBuyTrialLot = null;
            sNativeBuyTrialQueued = false;
            sNativeBuyHudQueued = false;
            AppDomain.CurrentDomain.SetData("TS3MP.NativeBuyPauseGate", null);
            AppDomain.CurrentDomain.SetData("TS3MP.NativeBuyHudEntry", null);
            AppDomain.CurrentDomain.SetData("TS3MP.NativeBuyPieBlocked", null);
            AppDomain.CurrentDomain.SetData("TS3MP.NativeBuyTooltipStatus", null);
#endif
            sSessionRestrictionsStarted = false;
            sSessionRestrictionsReported = false;
            if (sSessionOptionsModel != null)
            {
                try { sSessionOptionsModel.OptionsChanged -= OnSessionOptionsChanged; } catch { }
                sSessionOptionsModel = null;
            }
            sSessionOptionsDirty = sSessionOptionsApplying = false;
            foreach (KeyValuePair<Lot, bool> item in sSessionBuildLotFlags)
            {
                try { if (item.Key != null) item.Key.BuildBuyEnabledOnLot = item.Value; } catch { }
            }
            sSessionBuildLotFlags.Clear();
            try { HudController.EnableBuildMode = true; HudController.EnableBuyMode = true; } catch { }
        }

        private static void OnSessionBuildBuyEntering()
        {
            if (!sSessionRestrictionsStarted || !PlayerModeEnabled) return;
            ScheduleNetworkPump();
        }

        private static void TrySubscribeSessionOptions()
        {
            try
            {
                Sims3.Gameplay.UI.Responder responder = Sims3.Gameplay.UI.Responder.Instance;
                if (responder == null || responder.OptionsModel == null) return;
                IOptionsModel model = responder.OptionsModel;
                if (model == sSessionOptionsModel) return;
                if (sSessionOptionsModel != null) sSessionOptionsModel.OptionsChanged -= OnSessionOptionsChanged;
                sSessionOptionsModel = model;
                sSessionOptionsModel.OptionsChanged += OnSessionOptionsChanged;
            }
            catch (Exception ex) { SessionPolicyError("options-subscription", ex); }
        }

        private static void OnSessionOptionsChanged()
        {
            if (!sSessionRestrictionsStarted || !PlayerModeEnabled || sSessionOptionsApplying) return;
            // UI callback: mark the policy dirty and queue its simulator task.
            // SetSessionOption may invoke options callbacks; the apply guard
            // prevents those writes from recursively scheduling another apply.
            sSessionOptionsDirty = true;
            ScheduleNetworkPump();
        }

        private static void ApplyQueuedSessionOptions()
        {
            if (!sSessionOptionsDirty || sSessionOptionsApplying) return;
            sSessionOptionsDirty = false;
            sSessionOptionsApplying = true;
            try
            {
                ApplySessionPolicy();
                LockSessionSpeed();
                LogSessionPolicy();
                Log("session options locked after options-change callback");
            }
            catch (Exception ex) { SessionPolicyError("options-lock", ex); }
            finally { sSessionOptionsApplying = false; }
        }

        private static void CancelSessionCheatConsole()
        {
            try
            {
                if (!sSessionConsoleReflectionChecked)
                {
                    sSessionConsoleReflectionChecked = true;
                    sSessionConsoleDialogField = typeof(CommandConsoleDialog).GetField("sDialog", BindingFlags.NonPublic | BindingFlags.Static);
                }
                if (sSessionConsoleDialogField == null)
                    throw new MissingFieldException("CommandConsoleDialog.sDialog");
                CommandConsoleDialog dialog = sSessionConsoleDialogField.GetValue(null) as CommandConsoleDialog;
                if (dialog == null) return;
                // Console CancelID is 4. Its OnEnd executes a command only for
                // OkayID 3; cancellation closes the UI without executing text.
                // Show() retains responsibility for clearing sDialog/disposal.
                dialog.OnTriggerCancel();
                Log("session console canceled");
            }
            catch (Exception ex) { SessionPolicyError("console-cancel", ex); }
        }

        // Run in the simulator pump. The native overlay also consumes the public
        // keyboard shortcuts before the engine; internal mod commands stay intact.
        private static void EnforceSessionRestrictions()
        {
            if (!sSessionRestrictionsStarted || !PlayerModeEnabled) return;
            TrySubscribeSessionOptions();
            CancelSessionCheatConsole();
            ApplyQueuedSessionOptions();
            try
            {
#if NATIVE_BUY_TRIAL && NATIVE_BUY_AUTO
                QueueNativeBuyTrial();
#endif
                Cheats.sTestingCheatsEnabled = false;
                Cheats.sMovieMakerModeEnabled = false;
                GameStates.sAlwaysAllowBuildBuy = false;
                bool buildHud = false, buyHud = false;
#if NATIVE_BUY_TRIAL
                bool hudReady = BuyReadyFromHud();
                buyHud = GameStates.IsBuyState || hudReady;
#if NATIVE_BUILD_TRACE
                buildHud = GameStates.GetInWorldSubState() is BuildModeState ||
                    (hudReady && Object.Equals(AppDomain.CurrentDomain.GetData("TS3MP.NativeBuildHudHookReady"), true));
#endif
#endif
                HudController.EnableBuildMode = buildHud;
                HudController.EnableBuyMode = buyHud;
                foreach (Lot lot in LotManager.AllLots)
                {
                    if (lot == null || lot.IsWorldLot) continue;
                    if (!sSessionBuildLotFlags.ContainsKey(lot)) sSessionBuildLotFlags.Add(lot, lot.BuildBuyEnabledOnLot);
                    bool allow = false;
#if NATIVE_BUY_TRIAL
                    allow = NativeBuyTrialActive() && lot == sNativeBuyTrialLot;
#endif
                    if (lot.BuildBuyEnabledOnLot != allow) lot.BuildBuyEnabledOnLot = allow;
                    if (lot.BuildBuyOnThisLotCheatEnabled) lot.BuildBuyOnThisLotCheatEnabled = false;
                }
                bool allowBuyMode = false;
#if NATIVE_BUY_TRIAL
                allowBuyMode = NativeBuyTrialActive() && (NativeBuildBuyStateMatches() || KeepNativeBuyRunning()) &&
                    LotManager.ActiveLot == sNativeBuyTrialLot;
                if (allowBuyMode) ObserveNativeBuyTrial();
#endif
                if (sPlayerSelected && GameStates.IsBuildBuyLikeState && !allowBuyMode)
                {
                    GameStates.TransitionToLiveMode();
                    Log("session restrictions rejected build/buy transition");
                }
                if (!sSessionRestrictionsReported)
                {
                    sSessionRestrictionsReported = true;
                    Log("session restrictions build=" + buildHud + " buy=" + buyHud + " testingCheats=" + Cheats.sTestingCheatsEnabled +
                        " nativeShortcutGate=required lots=" + sSessionBuildLotFlags.Count);
                }
            }
            catch (Exception ex) { SessionPolicyError("player-restrictions", ex); }
        }
    }
}
