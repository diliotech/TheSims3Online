using System;
using Sims3.Gameplay;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private static bool sNetworkWorldReady;
        private static bool sNetworkTaskQueued;
        private static int sNetworkPumps;
        private static bool sWireCodecChecked;
        private static AlarmHandle sNetworkFallbackAlarm = AlarmHandle.kInvalidHandle;

        private static void StartNetworkPump()
        {
            SetMultiplayerWorldState(1);
            if (MultiplayerSessionFailed) { PublishPendingMultiplayerFailure(); return; }
            sNetworkWorldReady = true;
            sNetworkPumps = 0;
            sWireCodecChecked = false;
            ResetDeadWorldSweep();
            ResetWireInteractions();
            ResetWireLifecycle();
            ResetServerDivergence();
            ResetRoomLighting();
            ResetBuyPlacements();
#if NATIVE_BUILD_TRACE
            ResetBuildWalls();
#endif
            StopManualDriving();
            StopManualWalk();
            ResetDriveCollisionWire();
            StartPlayerPresence();
            if (MultiplayerSessionFailed) return;
            StartSessionUiPolicy();
            if (MultiplayerSessionFailed) return;
            StartSessionEventPolicy();
            if (MultiplayerSessionFailed) return;
            StartPlayerSessionState();
            if (MultiplayerSessionFailed) return;
            StartPlayerMapTags();
            if (MultiplayerSessionFailed) return;
            StartInteractionDecisionSync();
            if (MultiplayerSessionFailed) return;
            StartInteractionTrace();
            if (MultiplayerSessionFailed) return;
            StartNetworkInventory();
            if (MultiplayerSessionFailed) return;
            StartNetworkTravel();
            if (MultiplayerSessionFailed) return;
            StartSessionClock();
            if (MultiplayerSessionFailed) return;
            StartSessionRestrictions();
            if (MultiplayerSessionFailed) return;
            StartPlayerRoutingPolicy();
            if (MultiplayerSessionFailed) return;
            StartPlayerAutonomy();
            if (MultiplayerSessionFailed) return;
            StartPlayerPresentationPolicy();
            if (MultiplayerSessionFailed) return;
            StartPlayerStateMonitor();
            if (MultiplayerSessionFailed) return;
            sNetworkFallbackAlarm = AlarmManager.Global.AddAlarmRepeating(0.1f, TimeUnit.Minutes,
                ScheduleNetworkPump, 0.1f, TimeUnit.Minutes, "TS3MPNetworkFallback", AlarmType.NeverPersisted, null);
            // Run once inside the world-load simulator task. A save persisted
            // in Pause can prevent both the fallback alarm and queued pump
            // from ever running, so neither can be the first unpause attempt.
            LockSessionSpeed();
            ScheduleNetworkPump();
        }

        private static void StopNetworkPump()
        {
            sNetworkWorldReady = false;
            StopSessionUiPolicy();
            StopSessionEventPolicy();
            StopPlayerSessionState();
            StopPlayerMapTags();
            StopPlayerPresence();
            UpdatePlayerNameProjection();
            StopInteractionTrace();
            StopInteractionDecisionSync();
            StopNetworkInventory();
            StopNetworkTravel();
            if (sNetworkFallbackAlarm != AlarmHandle.kInvalidHandle) AlarmManager.Global.RemoveAlarm(sNetworkFallbackAlarm);
            sNetworkFallbackAlarm = AlarmHandle.kInvalidHandle;
            StopSessionClock(); StopSessionRestrictions(); ResetDeadWorldSweep();
            StopPlayerRecovery(); ResetServerDivergence();
            StopPlayerRoutingPolicy();
            StopPlayerAutonomy();
            StopPlayerPresentationPolicy();
            StopPlayerStateMonitor();
            StopManualDriving();
            StopManualWalk();
            ResetDriveCollisionWire();
            ResetWireInteractions();
            ResetWireLifecycle();
        }

        private static void ScheduleNetworkPump()
        {
            if (MultiplayerSessionFailed) { PublishPendingMultiplayerFailure(); return; }
            lock (sPublishLock)
            {
                if (!sNetworkWorldReady || sNetworkTaskQueued) return;
                sNetworkTaskQueued = true;
            }
            try { Simulator.AddObject(new OneShotFunctionTask(new Function(RunNetworkPump))); }
            catch (Exception ex)
            {
                sNetworkTaskQueued = false;
                FailMultiplayerSession("PUMP_SCHEDULE", ex.GetType().Name + ": " + ex.Message);
                if (!MultiplayerSessionRequested) throw;
            }
        }

        private static void RunNetworkPump()
        {
            try
            {
                if (MultiplayerSessionFailed) { PublishPendingMultiplayerFailure(); return; }
                if (!sNetworkWorldReady) return;
                if (sTickWindow == null && sNetworkPumps % 20 == 0) SubscribeUiTick();
                if (PlayerModeEnabled && !sWireCodecChecked)
                {
                    if (!ValidateWireCodec()) { FailMultiplayerSession("CODEC_SELFTEST", "O autoteste do codec de interacoes falhou. Consulte o log para detalhes."); return; }
                    sWireCodecChecked = true;
                }
                PollSessionClock();
                if (MultiplayerSessionFailed) return;
                EnforceSessionUiPolicy();
                if (MultiplayerSessionFailed) return;
                if (sNetworkPumps % 15 == 0) EnforceSessionEventPolicy();
                if (MultiplayerSessionFailed) return;
                if (sNetworkPumps % 15 == 0) EnforcePlayerAutonomy();
                if (MultiplayerSessionFailed) return;
                if (sNetworkPumps % 15 == 0) EnforceSessionRestrictions();
                if (MultiplayerSessionFailed) return;
                ProcessInbound();
                if (MultiplayerSessionFailed) return;
                PollManualDriveMenus();
                PublishManualWalkStairs();
                PollLocalManualWalkTrial();
                PollDriveParkedPoses();
                PollPlayerSessionState();
                if (MultiplayerSessionFailed) return;
                PollPlayerMapTags();
                if (MultiplayerSessionFailed) return;
                PollNetworkInventory();
                if (MultiplayerSessionFailed) return;
                PollNetworkTravel();
                if (MultiplayerSessionFailed) return;
                FlushWireInteractions();
                if (MultiplayerSessionFailed) return;
                PollInteractionDecisionSync();
                if (MultiplayerSessionFailed) return;
                PollInteractionTrace();
                if (MultiplayerSessionFailed) return;
                FlushWireLifecycle();
                if (MultiplayerSessionFailed) return;
                EnforcePlayerPresentationPolicy();
                if (MultiplayerSessionFailed) return;
                PollPlayerStateMonitor();
                if (MultiplayerSessionFailed) return;
                PollServerDivergence();
                if (MultiplayerSessionFailed) return;
                PollPlayerRecovery();
                if (MultiplayerSessionFailed) return;
                PollRoomLighting();
                PollBuyPlacements();
#if NATIVE_BUILD_TRACE
                PollBuildWalls();
#endif
                FlushReplicatedLotVisibility();
                PollBuyPresence();
                if ((PlayerModeEnabled || sBaselinePreparationMode) &&
                    (DeadWorldSweepPending || sNetworkPumps % 15 == 0)) ApplyDeadWorldSweep();
                if (++sNetworkPumps % 300 == 0 && PlayerModeEnabled) { ApplySessionPolicy(); LogSessionPolicy(); }
            }
            catch (Exception ex)
            {
                Log("network pump error=" + ex.GetType().Name + " " + ex.Message);
                FailMultiplayerSession("PUMP_EXCEPTION", ex.GetType().Name + ": " + ex.Message);
            }
            finally { sNetworkTaskQueued = false; }
        }
    }
}
