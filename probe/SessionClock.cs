using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Sims3.Gameplay;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private static bool sSessionClockStarted;
        private static bool sSessionSpeedOwnsLock;
        private static bool sSessionSpeedApplying;
        private static bool sSessionSpeedReported;
        private const uint WorldClockProbeFrame = 0xffffffc1;
        private sealed class WorldClockProbe
        { public DateTime Sent; public long Ticks; public int Rebase; }
        private sealed class WorldClockAlarm
        { public AlarmManager Manager; public AlarmHandle Handle; }
        private static readonly Dictionary<ulong, WorldClockProbe> sWorldClockProbes = new Dictionary<ulong, WorldClockProbe>();
        private static readonly List<double> sWorldClockRates = new List<double>();
        private static readonly FieldInfo sWorldClockAlarmTimers = typeof(AlarmManager).GetField("mTimers", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static DateTime sWorldClockNextProbe, sWorldClockReferenceAt, sWorldClockLastAheadLog;
        private static ulong sWorldClockProbeSequence, sWorldClockAcceptedProbe;
        private static long sWorldClockReferenceTicks;
        private static double sWorldClockMeasuredRate;
        private static int sWorldClockRebaseVersion;
        private static bool sWorldClockHasReference, sWorldClockAligned;
        private static WorldClockProbe sWorldClockRateSample;

        private static void StartSessionClock()
        {
            StopSessionClock();
            sSessionClockStarted = true;
            Sims3.Gameplay.Gameflow.GameSpeedChanged += OnSessionGameSpeedChanged;
        }

        private static void StopSessionClock()
        {
            if (sSessionClockStarted) Sims3.Gameplay.Gameflow.GameSpeedChanged -= OnSessionGameSpeedChanged;
            sSessionClockStarted = false;
            try
            {
                if (sSessionSpeedOwnsLock && Sims3.Gameplay.Gameflow.GameSpeedLocked &&
                    Sims3.Gameplay.Gameflow.CurrentGameSpeed == Sims3.SimIFace.Gameflow.GameSpeed.Normal)
                    Sims3.Gameplay.Gameflow.JustUnlockGameSpeed();
            }
            catch { }
            sSessionSpeedOwnsLock = sSessionSpeedApplying = sSessionSpeedReported = false;
            sWorldClockProbes.Clear(); sWorldClockRates.Clear();
            sWorldClockNextProbe = sWorldClockReferenceAt = sWorldClockLastAheadLog = DateTime.MinValue;
            sWorldClockProbeSequence = sWorldClockAcceptedProbe = 0;
            sWorldClockReferenceTicks = 0; sWorldClockMeasuredRate = 0; sWorldClockRebaseVersion = 0;
            sWorldClockHasReference = sWorldClockAligned = false; sWorldClockRateSample = null;
        }

        private static void OnSessionGameSpeedChanged(Sims3.SimIFace.Gameflow.GameSpeed speed, bool locked)
        {
            if (!sSessionClockStarted || !PlayerModeEnabled || sSessionSpeedApplying) return;
            // The game can restore the save's Pause after world load. A paused
            // simulator cannot execute the queued network pump, so release it
            // in this callback before scheduling simulator work.
            if (speed == Sims3.SimIFace.Gameflow.GameSpeed.Pause) LockSessionSpeed();
            if (speed != Sims3.SimIFace.Gameflow.GameSpeed.Normal || !locked) ScheduleNetworkPump();
        }

        private static bool NetworkClockReadyForCommand
        {
            get
            {
                if (!PlayerNetworkTransportEnabled) return true;
                if (!sSessionClockStarted || !sWorldClockHasReference || !sWorldClockAligned) return false;
                double age = (DateTime.UtcNow - sWorldClockReferenceAt).TotalSeconds;
                if (age < 0 || age > 10) return false;
                long drift = WorldClockTarget(DateTime.UtcNow) - SimClock.CurrentTicks;
                return Math.Abs((double)drift) <= WorldClockTolerance();
            }
        }

        private static long WorldClockTolerance()
        { return Math.Max(2L, SimClock.ConvertToTicks(1f, TimeUnit.Minutes)); }

        private static bool SessionClockCanRunInCurrentMode()
        {
            if (GameStates.IsLiveState) return true;
#if NATIVE_BUY_TRIAL
#if NATIVE_BUILD_TRACE
            return NativeBuyTrialActive() && NativeBuildBuyStateMatches();
#else
            return GameStates.IsBuyState && NativeBuyTrialActive();
#endif
#else
            return false;
#endif
        }

        private static long WorldClockTarget(DateTime now)
        {
            double elapsed = Math.Max(0, (now - sWorldClockReferenceAt).TotalSeconds);
            double predicted = sWorldClockReferenceTicks + elapsed * sWorldClockMeasuredRate;
            if (Double.IsNaN(predicted) || Double.IsInfinity(predicted) || predicted < 0 || predicted > Int64.MaxValue)
                throw new InvalidOperationException("invalid authoritative world clock estimate");
            return (long)Math.Floor(predicted);
        }

        private static void PollSessionClock()
        {
            LockSessionSpeed();
            if (!sSessionClockStarted || !PlayerNetworkTransportEnabled || !PlayerModeEnabled ||
                !sNetworkWorldReady || MultiplayerSessionFailed || !SessionClockCanRunInCurrentMode()) return;
            if (Sims3.Gameplay.Gameflow.CurrentGameSpeed != Sims3.SimIFace.Gameflow.GameSpeed.Normal) return;
            try
            {
                DateTime now = DateTime.UtcNow;
                // A wall-clock correction must not leave the probe scheduler
                // stranded. Only local elapsed intervals cross this boundary.
                if ((sWorldClockNextProbe - now).TotalSeconds > 2) sWorldClockNextProbe = now;
                if (now >= sWorldClockNextProbe)
                {
                    long ticks = SimClock.CurrentTicks;
                    if (ticks < 0) throw new InvalidOperationException("negative local world clock");
                    WorldClockProbe sample = new WorldClockProbe { Sent = now, Ticks = ticks, Rebase = sWorldClockRebaseVersion };
                    if (sWorldClockRateSample != null)
                    {
                        double elapsed = (now - sWorldClockRateSample.Sent).TotalSeconds;
                        double rate = elapsed > 0 ? (ticks - sWorldClockRateSample.Ticks) / elapsed : 0;
                        if (sample.Rebase == sWorldClockRateSample.Rebase && elapsed >= 0.25 && elapsed <= 10 && rate >= 0.05 && rate <= 1000)
                        {
                            sWorldClockRates.Add(rate); if (sWorldClockRates.Count > 7) sWorldClockRates.RemoveAt(0);
                            List<double> sorted = new List<double>(sWorldClockRates); sorted.Sort();
                            sWorldClockMeasuredRate = sorted[sorted.Count / 2];
                        }
                    }
                    sWorldClockRateSample = sample;
                    if (sWorldClockProbes.Count >= 8)
                    {
                        ulong oldest = UInt64.MaxValue;
                        foreach (ulong key in sWorldClockProbes.Keys) if (key < oldest) oldest = key;
                        sWorldClockProbes.Remove(oldest);
                    }
                    ulong sequence = ++sWorldClockProbeSequence;
                    sWorldClockProbes[sequence] = sample;
                    if (!PublishShared(WorldClockProbeFrame, PlayerNetworkBase + (ulong)sPlayerSlot, sequence, (ulong)ticks)) sWorldClockProbes.Remove(sequence);
                    sWorldClockNextProbe = now.AddSeconds(1);
                }
                if (!sWorldClockHasReference || sWorldClockMeasuredRate <= 0) return;
                double referenceAge = (now - sWorldClockReferenceAt).TotalSeconds;
                if (referenceAge < 0 || referenceAge > 10) {sWorldClockAligned = false; return;}
                long drift = WorldClockTarget(now) - SimClock.CurrentTicks;
                if (Math.Abs((double)drift) <= WorldClockTolerance()) {sWorldClockAligned = true; return;}
                sWorldClockAligned = false;
                if (drift < 0)
                {
                    // Never rewind arbitrary interaction/buff/relationship
                    // timestamps. The next probe asks the server to promote its
                    // common reference; other idle replicas then move forward.
                    if ((now - sWorldClockLastAheadLog).TotalSeconds >= 10)
                    { Log("world clock awaiting future reference aheadTicks=" + (-drift)); sWorldClockLastAheadLog = now; }
                    return;
                }
                if (!NetworkClockCanRebasePlayers()) return;
                long advanced = RebaseWorldClockForward(drift);
                if (advanced > 0)
                {
                    ++sWorldClockRebaseVersion;
                    sWorldClockRateSample = null;
                    Log("world clock rebased forward ticks=" + advanced + " current=" + SimClock.CurrentTicks + " alarms=preserved speed=Normal");
                }
                sWorldClockAligned = Math.Abs((double)(WorldClockTarget(DateTime.UtcNow) - SimClock.CurrentTicks)) <= WorldClockTolerance();
            }
            catch (Exception ex) { FailMultiplayerSession("WORLD_CLOCK_SYNC", ex.GetType().Name + ": " + ex.Message); }
        }

        private static void ReceiveServerWorldClock(ulong sim, ulong sequence, ulong ticks)
        {
            if (!PlayerNetworkTransportEnabled || !sSessionClockStarted || MultiplayerSessionFailed || sim != PlayerNetworkBase + (ulong)sPlayerSlot || sequence <= sWorldClockAcceptedProbe) return;
            WorldClockProbe probe;
            if (!sWorldClockProbes.TryGetValue(sequence, out probe)) return;
            DateTime now = DateTime.UtcNow;
            double elapsed = (now - probe.Sent).TotalSeconds;
            // Long local task stalls are not symmetric network latency. Using
            // half of an eight-second stall would advance the calendar falsely.
            if (elapsed < 0 || elapsed > 1.5 || ticks > Int64.MaxValue || sWorldClockMeasuredRate <= 0) {sWorldClockProbes.Remove(sequence); return;}
            double estimate = ticks + elapsed * 0.5 * sWorldClockMeasuredRate;
            if (estimate > Int64.MaxValue) {FailMultiplayerSession("WORLD_CLOCK_PACKET", "Referencia do relogio fora do intervalo valido."); return;}
            sWorldClockReferenceTicks = (long)Math.Floor(estimate);
            sWorldClockReferenceAt = now; sWorldClockHasReference = true; sWorldClockAcceptedProbe = sequence;
            List<ulong> completed = new List<ulong>();
            foreach (ulong key in sWorldClockProbes.Keys) if (key <= sequence) completed.Add(key);
            foreach (ulong key in completed) sWorldClockProbes.Remove(key);
        }

        private static List<WorldClockAlarm> SnapshotWorldClockAlarms()
        {
            if (sWorldClockAlarmTimers == null) throw new InvalidOperationException("EA alarm map unavailable for world clock rebase");
            List<AlarmManager> managers = new List<AlarmManager>();
            if (AlarmManager.Global != null) managers.Add(AlarmManager.Global);
            foreach (Lot lot in LotManager.AllLots)
            {
                // EA's getter returns its existing manager or Global; it does
                // not create a manager. Deduplicate the Global fallback.
                AlarmManager manager = lot == null ? null : lot.AlarmManager;
                if (manager != null && !managers.Contains(manager)) managers.Add(manager);
            }
            List<WorldClockAlarm> snapshot = new List<WorldClockAlarm>();
            foreach (AlarmManager manager in managers)
            {
                IDictionary timers = sWorldClockAlarmTimers.GetValue(manager) as IDictionary;
                if (timers == null) throw new InvalidOperationException("EA alarm map has an unexpected type");
                foreach (object handle in timers.Keys)
                {
                    if (!(handle is AlarmHandle)) throw new InvalidOperationException("EA alarm handle has an unexpected type");
                    snapshot.Add(new WorldClockAlarm { Manager = manager, Handle = (AlarmHandle)handle });
                }
            }
            return snapshot;
        }

        private static long RebaseWorldClockForward(long requested)
        {
            if (requested <= 0) return 0;
            // Limit one non-yielding mutation to one calendar day. Larger
            // bootstrap gaps are aligned in successive idle pump passes.
            requested = Math.Min(requested, SimClock.ConvertToTicks(1f, TimeUnit.Days));
            float minutes = SimClock.ConvertFromTicks(requested, TimeUnit.Minutes);
            long actual = SimClock.ConvertToTicks(minutes, TimeUnit.Minutes);
            if (actual <= 0 || actual > requested + 1) throw new InvalidOperationException("world clock delta cannot be represented safely");
            long before = SimClock.TicksAdvanced;
            long after = checked(before + actual);
            List<WorldClockAlarm> alarms = SnapshotWorldClockAlarms();
            int changed = 0;
            try
            {
                // No Sleep, I/O, callback execution or private heap mutation
                // between shifting the existing timers and the engine clock.
                foreach (WorldClockAlarm alarm in alarms)
                { alarm.Manager.UpdateAlarmTime(alarm.Handle, minutes, TimeUnit.Minutes); ++changed; }
                SimClock.TicksAdvanced = after;
                return actual;
            }
            catch
            {
                // Restore completed handles where possible, then fail closed:
                // a throwing EA mutation cannot be treated as a healthy world.
                for (int index = changed - 1; index >= 0; --index)
                    try {alarms[index].Manager.UpdateAlarmTime(alarms[index].Handle, -minutes, TimeUnit.Minutes);} catch { }
                try {SimClock.TicksAdvanced = before;} catch { }
                throw;
            }
        }

        private static void LockSessionSpeed()
        {
            if (!sSessionClockStarted || !PlayerModeEnabled || GameStates.GetInWorldSubState() == null || GameStates.IsCasState) return;
            if (sSessionSpeedApplying) return;
            sSessionSpeedApplying = true;
            try
            {
                RestorePlayerNormalSpeed();
                if (Sims3.Gameplay.Gameflow.CurrentGameSpeed != Sims3.SimIFace.Gameflow.GameSpeed.Normal) return;
                if (!sPlayerSelected || !SessionClockCanRunInCurrentMode()) return;
                if (!Sims3.Gameplay.Gameflow.GameSpeedLocked)
                {
                    // This API sets the engine lock and notifies the UI with
                    // locked=true, disabling all five speed buttons and hotkeys.
                    Sims3.Gameplay.Gameflow.LockGameSpeed(Sims3.SimIFace.Gameflow.GameSpeed.Normal);
                    sSessionSpeedOwnsLock = true;
                }
                if (!sSessionSpeedReported && Sims3.Gameplay.Gameflow.GameSpeedLocked)
                {
                    sSessionSpeedReported = true;
                    Log("session speed locked=Normal current=" + Sims3.Gameplay.Gameflow.CurrentGameSpeed +
                        " engineLocked=" + Sims3.Gameplay.Gameflow.GameSpeedLocked);
                }
            }
            catch (Exception ex) { SessionPolicyError("normal-speed-lock", ex); }
            finally { sSessionSpeedApplying = false; }
        }

        private static void RestorePlayerNormalSpeed()
        {
            // Release only the pause persisted by the prepared base save.
            // CAS and other game locks continue to own their transitions.
            if (Sims3.Gameplay.Gameflow.CurrentGameSpeed == Sims3.SimIFace.Gameflow.GameSpeed.Pause &&
                Sims3.Gameplay.Gameflow.GameSpeedLocked &&
                Sims3.Gameplay.Gameflow.sPersistedGameSpeed == Sims3.SimIFace.Gameflow.GameSpeed.Pause)
            {
                Sims3.Gameplay.Gameflow.JustUnlockGameSpeed();
                Log("session released persisted baseline pause");
            }
            if (Sims3.Gameplay.Gameflow.CurrentGameSpeed != Sims3.SimIFace.Gameflow.GameSpeed.Normal &&
                !Sims3.Gameplay.Gameflow.GameSpeedLocked)
                Sims3.Gameplay.Gameflow.SetGameSpeed(Sims3.SimIFace.Gameflow.GameSpeed.Normal,
                    Sims3.Gameplay.Gameflow.SetGameSpeedContext.Automation);
        }
    }
}
