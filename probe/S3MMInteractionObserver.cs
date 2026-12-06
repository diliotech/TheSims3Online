using System;
using System.Collections.Generic;
using System.Reflection;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Autonomy;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.Interactions;
using Sims3.Gameplay.Interfaces;
using Sims3.SimIFace;

internal static class S3MM_CompilerMeta
{
    internal static void ApiVersion_3() { }
}

namespace TS3MultiplayerDiagnostics
{
    // Entry gate for the network-owned Sims. The multiplayer package registers
    // its decision callback only while a network world is active.
    public static class S3MMInteractionObserver
    {
        private const string GateKey = "TS3MP.InteractionExecutionGate.v2";
        private const string ReadyKey = "TS3MP.InteractionExecutionHook.v2";
        private const string TargetMethod = "Sims3.Gameplay.Interactions.InteractionInstance:RunInteractionWithoutCleanup";
        private const string BuyPauseMethod = "Sims3.SimIFace.GameUtils:Pause";
        private const string BuySpeedMethod = "Sims3.Gameplay.Gameflow:LockGameSpeed";
        private const string BuyHudMethod = "Sims3.Gameplay.UI.HudModel:TransitionToBuyMode";
        private const string BuildHudMethod = "Sims3.Gameplay.UI.HudModel:TransitionToBuildMode";
        private const string EditorBuildMethod = "Sims3.Gameplay.UI.BuildBuyModel:TransitionToBuildMode";
        private const string EditorBuyMethod = "Sims3.Gameplay.UI.BuildBuyModel:TransitionToBuyMode";
        private const string CanLevelUpMethod = "Sims3.Gameplay.UI.HudModel:CanLevelUp";
        private const string CanLevelDownMethod = "Sims3.Gameplay.UI.HudModel:CanLevelDown";
        private const string LevelUpMethod = "Sims3.Gameplay.UI.HudModel:LotLevelUp";
        private const string LevelDownMethod = "Sims3.Gameplay.UI.HudModel:LotLevelDown";
        private const string FloorRefreshKey = "TS3MP.NativeFloorHudRefresh";
        private const string BuildHudReadyKey = "TS3MP.NativeBuildHudHookReady";
        private const string BuyPieMethod = "Sims3.Gameplay.Actors.Sim:GetAllInteractionsForActor";
        private const string BuyGateKey = "TS3MP.NativeBuyPauseGate";
        private const string BuyReadyKey = "TS3MP.NativeBuyPauseHooksReady";
        private const int SampleLimit = 128;
        private static readonly object Gate = new object();
        private static bool sLoaded;
        private static long sCalls, sCompleted, sThrew, sLogErrors;
        private static string sRun;
        private static FieldInfo sPuckInstanceField, sPuckControllerField;
        private static MethodInfo sPuckRefreshMethod;

        [S3MM.OnLoad]
        public static void Load()
        {
            lock (Gate)
            {
                if (sLoaded) return;
                sRun = DateTime.UtcNow.Ticks.ToString();
                sCalls = sCompleted = sThrew = sLogErrors = 0;
                sLoaded = true;
            }
            bool installed = S3MM.Audit.IsMethodHooked(TargetMethod) && S3MM.Audit.IsMethodBaked(TargetMethod);
            AppDomain.CurrentDomain.SetData(ReadyKey, installed);
            bool buyInstalled = S3MM.Audit.IsMethodHooked(BuyPauseMethod) && S3MM.Audit.IsMethodBaked(BuyPauseMethod) &&
                S3MM.Audit.IsMethodHooked(BuySpeedMethod) && S3MM.Audit.IsMethodBaked(BuySpeedMethod) &&
                S3MM.Audit.IsMethodHooked(BuyHudMethod) && S3MM.Audit.IsMethodBaked(BuyHudMethod) &&
                S3MM.Audit.IsMethodHooked(BuyPieMethod) && S3MM.Audit.IsMethodBaked(BuyPieMethod);
            AppDomain.CurrentDomain.SetData(BuyReadyKey, buyInstalled);
            AppDomain.CurrentDomain.SetData(BuildHudReadyKey,
                S3MM.Audit.IsMethodHooked(BuildHudMethod) && S3MM.Audit.IsMethodBaked(BuildHudMethod) &&
                S3MM.Audit.IsMethodHooked(EditorBuildMethod) && S3MM.Audit.IsMethodBaked(EditorBuildMethod) &&
                S3MM.Audit.IsMethodHooked(EditorBuyMethod) && S3MM.Audit.IsMethodBaked(EditorBuyMethod));
            Log("native buy pause hooks ready=" + buyInstalled);
            Log("native build HUD hooks ready=" + AppDomain.CurrentDomain.GetData(BuildHudReadyKey));
            bool floorInstalled = S3MM.Audit.IsMethodBaked(CanLevelUpMethod) &&
                S3MM.Audit.IsMethodBaked(CanLevelDownMethod) && S3MM.Audit.IsMethodBaked(LevelUpMethod) &&
                S3MM.Audit.IsMethodBaked(LevelDownMethod);
            if (floorInstalled)
                AppDomain.CurrentDomain.SetData(FloorRefreshKey, new Predicate<ulong>(RefreshReplicatedFloorButtons));
            Log("native floor HUD hooks ready=" + floorInstalled);
            Log("ready target=InteractionInstance.RunInteractionWithoutCleanup installed=" + installed);
        }

        [S3MM.OnUnload]
        public static void Unload()
        {
            lock (Gate)
            {
                if (!sLoaded) return;
                Log("summary calls=" + sCalls + " returned=" + sCompleted + " threw=" + sThrew + " logErrors=" + sLogErrors);
                sLoaded = false;
            }
            AppDomain.CurrentDomain.SetData(ReadyKey, false);
            AppDomain.CurrentDomain.SetData(BuyReadyKey, false);
            AppDomain.CurrentDomain.SetData(BuildHudReadyKey, false);
            AppDomain.CurrentDomain.SetData(FloorRefreshKey, null);
        }

        private static bool KeepBuyRunning()
        {
            Predicate<int> gate = AppDomain.CurrentDomain.GetData(BuyGateKey) as Predicate<int>;
            try { return gate != null && gate(0); }
            catch (Exception error) { Log("native buy pause gate error " + error); return false; }
        }

        [S3MM.Hook(BuyPauseMethod)]
        public static void Pause()
        {
            if (KeepBuyRunning()) { Log("native buy suppressed GameUtils.Pause"); return; }
            S3MM.Chain.CallNextVoid();
        }

        [S3MM.Hook(BuySpeedMethod)]
        public static void LockGameSpeed(Gameflow.GameSpeed speed)
        {
            if (speed == Gameflow.GameSpeed.Pause && KeepBuyRunning())
            { Log("native buy suppressed Gameflow.LockGameSpeed(Pause)"); return; }
            S3MM.Chain.CallNextVoid<Gameflow.GameSpeed>(speed);
        }

        [S3MM.Hook(BuyHudMethod)]
        public static void OpenBuyFromHud(Sims3.Gameplay.UI.HudModel self)
        {
            Predicate<int> open = AppDomain.CurrentDomain.GetData("TS3MP.NativeBuyHudEntry") as Predicate<int>;
            if (open == null) S3MM.Chain.CallNextVoid<Sims3.Gameplay.UI.HudModel>(self);
            else OpenBuildBuyFromHud(open, 0);
        }

        [S3MM.Hook(BuildHudMethod)]
        public static void OpenBuildFromHud(Sims3.Gameplay.UI.HudModel self)
        {
            Predicate<int> open = AppDomain.CurrentDomain.GetData("TS3MP.NativeBuyHudEntry") as Predicate<int>;
            if (open == null) S3MM.Chain.CallNextVoid<Sims3.Gameplay.UI.HudModel>(self);
            else OpenBuildBuyFromHud(open, 1);
        }

        private static void OpenBuildBuyFromHud(Predicate<int> open, int destination)
        {
            try { open(destination); }
            catch (Exception error) { Log("native build/buy HUD entry failed " + error); }
        }

        private static Lot ReplicatedCameraFloorLot()
        {
            Predicate<ulong> replicated = AppDomain.CurrentDomain.GetData("TS3MP.ReplicatedDisplayFloors") as Predicate<ulong>;
            if (replicated == null || Sims3.UI.Responder.Instance == null || !Sims3.UI.Responder.Instance.InLiveMode)
                return null;
            Lot focus = LotManager.FocusLot;
            if (focus == null || focus == LotManager.ActiveLot || !replicated(focus.LotId)) return null;
            return LotManager.GetLotAtPoint(CameraController.GetTarget()) == focus ? focus : null;
        }

        private static bool RefreshReplicatedFloorButtons(ulong lotId)
        {
            try
            {
                Lot lot = ReplicatedCameraFloorLot();
                if (lot == null || lot.LotId != lotId) return false;
                if (sPuckRefreshMethod == null)
                {
                    Type puck = typeof(Sims3.UI.Responder).Assembly.GetType("Sims3.UI.Hud.Puck");
                    if (puck == null) return false;
                    sPuckInstanceField = puck.GetField("sInstance", BindingFlags.Static | BindingFlags.NonPublic);
                    sPuckControllerField = puck.GetField("mPuckController", BindingFlags.Instance | BindingFlags.NonPublic);
                    if (sPuckInstanceField == null || sPuckControllerField == null) return false;
                    sPuckRefreshMethod = sPuckControllerField.FieldType.GetMethod("UpdateEnabledLevel",
                        BindingFlags.Instance | BindingFlags.NonPublic);
                    if (sPuckRefreshMethod == null) return false;
                }
                object instance = sPuckInstanceField.GetValue(null);
                object controller = instance == null ? null : sPuckControllerField.GetValue(instance);
                if (controller == null) return false;
                sPuckRefreshMethod.Invoke(controller, null);
                Log("native floor HUD buttons lot=" + lotId + " current=" + lot.CurrentLotDisplayLevel +
                    " up=" + lot.CanLevelUp(true) + " down=" + lot.CanLevelDown(true));
                return true;
            }
            catch (Exception error)
            {
                Log("native floor HUD button refresh failed " + error);
                return false;
            }
        }

        [S3MM.Hook(CanLevelUpMethod)]
        public static bool CanLevelUp(Sims3.Gameplay.UI.HudModel self, bool fogEnabled)
        {
            Lot lot = ReplicatedCameraFloorLot();
            return lot != null ? lot.CanLevelUp(fogEnabled) :
                S3MM.Chain.CallNext<bool, Sims3.Gameplay.UI.HudModel, bool>(self, fogEnabled);
        }

        [S3MM.Hook(CanLevelDownMethod)]
        public static bool CanLevelDown(Sims3.Gameplay.UI.HudModel self, bool fogEnabled)
        {
            Lot lot = ReplicatedCameraFloorLot();
            return lot != null ? lot.CanLevelDown(fogEnabled) :
                S3MM.Chain.CallNext<bool, Sims3.Gameplay.UI.HudModel, bool>(self, fogEnabled);
        }

        [S3MM.Hook(LevelUpMethod)]
        public static void LevelUp(Sims3.Gameplay.UI.HudModel self, bool all, bool noRoof)
        {
            Lot lot = all || noRoof ? null : ReplicatedCameraFloorLot();
            if (lot == null)
                S3MM.Chain.CallNextVoid<Sims3.Gameplay.UI.HudModel, bool, bool>(self, all, noRoof);
            else
                ChangeReplicatedCameraFloor(lot, true);
        }

        [S3MM.Hook(LevelDownMethod)]
        public static void LevelDown(Sims3.Gameplay.UI.HudModel self, bool all)
        {
            Lot lot = all ? null : ReplicatedCameraFloorLot();
            if (lot == null)
                S3MM.Chain.CallNextVoid<Sims3.Gameplay.UI.HudModel, bool>(self, all);
            else
                ChangeReplicatedCameraFloor(lot, false);
        }

        private static void ChangeReplicatedCameraFloor(Lot lot, bool up)
        {
            Camera.UnlockFromSim();
            int current = lot.CurrentLotDisplayLevel;
            int next = up ? lot.NextCameraLevelUp() : lot.NextCameraLevelDown();
            if (up ? next > current : next < current)
            {
                lot.ChangeDisplayLevel(next - current);
                Log("native floor HUD camera lot=" + lot.LotId + " display=" + current + "/" + lot.CurrentLotDisplayLevel);
            }
            RefreshReplicatedFloorButtons(lot.LotId);
        }

        [S3MM.Hook(EditorBuildMethod)]
        public static void OpenBuildFromEditor(Sims3.Gameplay.UI.BuildBuyModel self, ulong lot, EventArgs args)
        {
            Predicate<int> open = AppDomain.CurrentDomain.GetData("TS3MP.NativeBuyHudEntry") as Predicate<int>;
            if (open == null) S3MM.Chain.CallNextVoid<Sims3.Gameplay.UI.BuildBuyModel, ulong, EventArgs>(self, lot, args);
            else if (EditorTargetsSimLot(lot)) OpenBuildBuyFromHud(open, 1);
        }

        [S3MM.Hook(EditorBuyMethod)]
        public static void OpenBuyFromEditor(Sims3.Gameplay.UI.BuildBuyModel self, ulong lot, EventArgs args)
        {
            Predicate<int> open = AppDomain.CurrentDomain.GetData("TS3MP.NativeBuyHudEntry") as Predicate<int>;
            if (open == null) S3MM.Chain.CallNextVoid<Sims3.Gameplay.UI.BuildBuyModel, ulong, EventArgs>(self, lot, args);
            else if (EditorTargetsSimLot(lot)) OpenBuildBuyFromHud(open, 0);
        }

        private static bool EditorTargetsSimLot(ulong lot)
        {
            Sim actor = Sim.ActiveActor;
            return actor != null && actor.LotCurrent != null && actor.LotCurrent.LotId == lot;
        }

        [S3MM.Hook(BuyPieMethod)]
        public static List<InteractionObjectPair> BuyPieMenu(Sim self, IActor actor)
        {
            Predicate<Sim> blocked = AppDomain.CurrentDomain.GetData("TS3MP.NativeBuyPieBlocked") as Predicate<Sim>;
            if (blocked != null && blocked(self)) return new List<InteractionObjectPair>();
            return S3MM.Chain.CallNext<List<InteractionObjectPair>, Sim, IActor>(self, actor);
        }

        [S3MM.Hook("Sims3.Gameplay.Actors.Sim:ToTooltipString")]
        public static string BuyStatusTooltip(Sim self)
        {
            string original = S3MM.Chain.CallNext<string, Sim>(self);
            var tooltip = AppDomain.CurrentDomain.GetData("TS3MP.NativeBuyTooltipStatus") as Converter<Sim, string>;
            string label = tooltip == null ? null : tooltip(self);
            if (String.IsNullOrEmpty(label)) return original;
            return String.IsNullOrEmpty(original) ? label : original + "\n" + label;
        }

        [S3MM.Hook("Sims3.Gameplay.Interactions.InteractionInstance:RunInteractionWithoutCleanup")]
        public static bool WatchRun(InteractionInstance self)
        {
            long ordinal = 0;
            if (sLoaded)
            {
                lock (Gate) ordinal = ++sCalls;
                if (ordinal <= SampleLimit)
                {
                    try
                    {
                        Log("enter n=" + ordinal + " id=" + (self == null ? "null" : self.Id.ToString())
                            + " type=" + (self == null ? "null" : self.GetType().FullName)
                            + " actor=" + (self == null || self.InstanceActor == null ? "none" : self.InstanceActor.ObjectId.Value.ToString())
                            + " group=" + (self == null ? "none" : self.GroupId.ToString()));
                    }
                    catch { CountLogError(); }
                }
            }

            bool returned = false;
            try
            {
                object registration = AppDomain.CurrentDomain.GetData(GateKey);
                Predicate<InteractionInstance> gate = registration as Predicate<InteractionInstance>;
                if (registration != null && gate == null)
                {
                    Log("gate incompatible registration n=" + ordinal);
                    returned = true;
                    return false;
                }
                if (ordinal <= SampleLimit) Log("gate n=" + ordinal + " active=" + (gate != null));
                if (gate != null)
                {
                    bool allowed = false;
                    try { allowed = gate(self); }
                    catch (Exception error)
                    {
                        Log("gate error n=" + ordinal + " " + error);
                    }
                    if (!allowed)
                    {
                        if (ordinal <= SampleLimit) Log("denied n=" + ordinal);
                        returned = true;
                        return false;
                    }
                }
                // Exactly one forwarding call; exceptions and return values stay EA-owned.
                bool result = S3MM.Chain.CallNext<bool, InteractionInstance>(self);
                returned = true;
                return result;
            }
            finally
            {
                if (ordinal != 0)
                {
                    lock (Gate) { if (returned) ++sCompleted; else ++sThrew; }
                    if (ordinal <= SampleLimit) Log("exit n=" + ordinal + " returned=" + returned);
                }
            }
        }

        private static void CountLogError()
        {
            lock (Gate) ++sLogErrors;
        }

        private static void Log(string message)
        {
            try { S3MM.Log.Info("TS3MP_INTERACTION run=" + sRun + " " + message); }
            catch { CountLogError(); }
        }
    }
}
