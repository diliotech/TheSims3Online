using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Sims3.UI;

namespace Sims3.UI
{
    public sealed class UIEventArgs : EventArgs { }
    public delegate void TickHandler(WindowBase sender,UIEventArgs args);
    public sealed class WindowBase
    {
        private TickHandler Handlers;
        public event TickHandler Tick { add { Handlers+=value; } remove { Handlers-=value; } }
        public int Subscribers { get { return Handlers==null?0:Handlers.GetInvocationList().Length; } }
        public void RaiseTick() { if(Handlers!=null) Handlers(this,new UIEventArgs()); }
    }
    public static class UIManager
    {
        public static WindowBase Current;
        public static bool ThrowOnGet;
        public static int Gets;
        public static WindowBase GetSceneWindow()
        { ++Gets; if(ThrowOnGet) throw new InvalidOperationException("fixture genuine UI API exception"); return Current; }
    }
}

namespace Sims3.SimIFace
{
    public static class Gameflow { public enum GameSpeed { Pause, Normal } }
    public enum ProductVersion { BaseGame=1, EP8=256 }
    public static class GameUtils { public static ProductVersion GetProductFlags() { return ProductVersion.BaseGame; } }
    public static class World { public static int GetLunarPhase() { return 4; } public static void ForceLunarPhase(int phase) { } }
    public delegate void Function();
    public sealed class OneShotFunctionTask { public OneShotFunctionTask(Function callback) { } }
    public static class Simulator
    {
        public static bool RejectTask;
        public static int Tasks;
        public static void AddObject(OneShotFunctionTask task)
        { if(RejectTask) throw new InvalidOperationException("fixture scheduler failure"); ++Tasks; }
    }
}
namespace Sims3.SimIFace.Enums
{
    public enum Weather { Fog, Rain, Snow, Hail }
    public enum Season { Summer, Fall, Winter, Spring }
}
namespace Sims3.Gameplay.ActorSystems
{ public sealed class AgingManager { public static AgingManager Singleton; public bool Enabled; } }
namespace Sims3.Gameplay.Controllers { public sealed class FixtureController { } }
namespace Sims3.Gameplay.Autonomy
{
    public enum AutonomyLevel { OffForAllSims }
    public static class AutonomyRestrictions
    {
        public static bool sDisableAutonomyForSelectedSim;
        public static AutonomyLevel GetLevel() { return AutonomyLevel.OffForAllSims; }
        public static AutonomyLevel GetLevel(bool human) { return AutonomyLevel.OffForAllSims; }
        public static void SetLevel(AutonomyLevel level) { }
        public static void SetPetLevel(AutonomyLevel level) { }
    }
}
namespace Sims3.Gameplay.Seasons
{
    public static class SeasonsManager
    {
        public static bool Enabled;
        public static Sims3.SimIFace.Enums.Season CurrentSeason=Sims3.SimIFace.Enums.Season.Summer;
        public static bool IsWeatherEnabled(Sims3.SimIFace.Enums.Weather weather) { return false; }
        public static void SetWeatherEnabled(Sims3.SimIFace.Enums.Weather weather,bool enabled) { }
        public static void ResetWeatherQueue() { }
        public static bool GetSeasonEnabled(Sims3.SimIFace.Enums.Season season) { return season==Sims3.SimIFace.Enums.Season.Summer; }
        public static void SetSeasonEnabled(Sims3.SimIFace.Enums.Season season,bool enabled) { }
        public static void ForceRequestSeason(Sims3.SimIFace.Enums.Season season) { }
    }
    public static class LunarCycleManager { public static void EndLunarCycle() { } }
}
namespace Sims3.Gameplay.StoryProgression
{
    public sealed class StoryProgressionService
    {
        public enum Mode { Disabled }
        public static void SetMode(Mode mode) { }
    }
}
namespace Sims3.Gameplay.UI
{
    public static class OptionsModel
    {
        public static readonly Dictionary<string,uint> Values=new Dictionary<string,uint>();
        public static string RejectKey, MismatchKey;
        public static int Sets;
        public static bool GetOptionSetting(string key,out uint value)
        {
            bool found=Values.TryGetValue(key,out value);
            if(found && key==MismatchKey) ++value;
            return found;
        }
        public static bool SetOptionSetting(string key,uint value)
        { ++Sets; if(key==RejectKey) return false; Values[key]=value; return true; }
        public static void Reset() { Values.Clear(); RejectKey=MismatchKey=null; Sets=0; }
    }
}
namespace Sims3.Gameplay.Utilities
{
    public struct AlarmHandle
    {
        public int Value;
        public static readonly AlarmHandle kInvalidHandle=new AlarmHandle { Value=-1 };
        public static bool operator ==(AlarmHandle a,AlarmHandle b) { return a.Value==b.Value; }
        public static bool operator !=(AlarmHandle a,AlarmHandle b) { return a.Value!=b.Value; }
        public override bool Equals(object value) { return value is AlarmHandle && this==(AlarmHandle)value; }
        public override int GetHashCode() { return Value; }
    }
    public enum TimeUnit { Minutes }
    public enum AlarmType { NeverPersisted }
}
namespace Sims3.Gameplay
{
    public static class Gameflow { public static Sims3.SimIFace.Gameflow.GameSpeed CurrentGameSpeed=Sims3.SimIFace.Gameflow.GameSpeed.Normal; public static bool GameSpeedLocked=true; }
    public sealed class AlarmManager
    {
        public static readonly AlarmManager Global=new AlarmManager();
        public Sims3.Gameplay.Utilities.AlarmHandle AddAlarmRepeating(float delay,Sims3.Gameplay.Utilities.TimeUnit time,
            Action callback,float repeat,Sims3.Gameplay.Utilities.TimeUnit repeatTime,string name,Sims3.Gameplay.Utilities.AlarmType type,object owner)
        { return new Sims3.Gameplay.Utilities.AlarmHandle { Value=1 }; }
        public void RemoveAlarm(Sims3.Gameplay.Utilities.AlarmHandle alarm) { }
    }
}

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private static unsafe byte* sBufferPtr;
        private static bool PlayerModeEnabled;
        private static WindowBase sTickWindow;
        private static int sUiTickCount;
        private static bool sSimulatorThreadReported;
        private const uint BuildThreadObservation=0xffffffe6;
        private static bool PublishShared(uint kind,ulong a,ulong b,ulong c) { return true; }
        private static readonly object sPublishLock = new object();
        private static readonly List<string> Logs = new List<string>();
        private static readonly List<string> ModuleCalls = new List<string>();
        private static string FailModuleAt;
        private static int Assertions;
        private static bool CodecValid=true, ThrowInbound, FailAutonomy;
        private static int InboundCalls, OutgoingCalls, LifecycleCalls, RestrictionCalls;
        private static int DivergenceResets;
        private static bool DeadWorldSweepPending { get { return false; } }
        private static void ResetDeadWorldSweep() { }
        private static void ResetWireInteractions() { }
        private static void ResetWireLifecycle() { }
        private static void ResetServerDivergence() { ++DivergenceResets; }
        private static void ResetRoomLighting() { }
        private static void StopManualDriving() { }
        private static void ResetDriveCollisionWire() { }
        private static void PollManualDriveMenus() { }
        private static void PollDriveParkedPoses() { }
        private static void PresentDriveCamera() { }
        private static void StopManualWalk() { }
        private static void PublishManualWalkStairs() { }
        static partial void PollLocalManualWalkTrial();
        private static void FlushReplicatedLotVisibility() { }
        private static void ResetBuyPlacements() { }
        private static bool sSessionClockStarted, sBaselinePreparationMode;
        private static void LockSessionSpeed() { }
        private static void PollRoomLighting() { }
        private static void PollBuyPlacements() { }
        private static void PollBuyPresence() { }
        private static void StopPlayerRecovery() { ModuleStage("Recovery.Stop"); }
        private static void PollServerDivergence() { ModuleStage("Divergence.Poll"); }
        private static void PollPlayerRecovery() { ModuleStage("Recovery.Poll"); }
        private static void ModuleStage(string name)
        { ModuleCalls.Add(name); if(FailModuleAt==name) FailMultiplayerSession("FIXTURE_MODULE",name); }
        private static void StartInteractionDecisionSync() { ModuleStage("Decisions.Start"); }
        private static void PollInteractionDecisionSync() { ModuleStage("Decisions.Poll"); }
        private static void StopInteractionDecisionSync() { ModuleStage("Decisions.Stop"); }
        private static void StartInteractionTrace() { ModuleStage("Trace.Start"); }
        private static void PollInteractionTrace() { ModuleStage("Trace.Poll"); }
        private static void StopInteractionTrace() { ModuleStage("Trace.Stop"); }
        private static void StartNetworkInventory() { ModuleStage("Inventory.Start"); }
        private static void PollNetworkInventory() { ModuleStage("Inventory.Poll"); }
        private static void StopNetworkInventory() { ModuleStage("Inventory.Stop"); }
        private static void StartNetworkTravel() { ModuleStage("Travel.Start"); }
        private static void PollNetworkTravel() { ModuleStage("Travel.Poll"); }
        private static void StopNetworkTravel() { ModuleStage("Travel.Stop"); }
        private static void StartPlayerPresence() { ModuleStage("Presence.Start"); }
        private static void StopPlayerPresence() { ModuleStage("Presence.Stop"); }
        private static void StartSessionUiPolicy() { ModuleStage("UI.Start"); }
        private static void EnforceSessionUiPolicy() { ModuleStage("UI.Poll"); }
        private static void StopSessionUiPolicy() { ModuleStage("UI.Stop"); }
        private static void StartSessionEventPolicy() { ModuleStage("Events.Start"); }
        private static void EnforceSessionEventPolicy() { ModuleStage("Events.Poll"); }
        private static void StopSessionEventPolicy() { ModuleStage("Events.Stop"); }
        private static void StartPlayerSessionState() { ModuleStage("SessionState.Start"); }
        private static void PollPlayerSessionState() { ModuleStage("SessionState.Poll"); }
        private static void StopPlayerSessionState() { ModuleStage("SessionState.Stop"); }
        private static void StartPlayerMapTags() { ModuleStage("MapTags.Start"); }
        private static void PollPlayerMapTags() { ModuleStage("MapTags.Poll"); }
        private static void StopPlayerMapTags() { ModuleStage("MapTags.Stop"); }
        private static void UpdatePlayerNameProjection() { ModuleStage("Names.Project"); }
        private static void StartSessionClock() { ModuleStage("Clock.Start"); }
        private static void StopSessionClock() { ModuleStage("Clock.Stop"); }
        private static void StartSessionRestrictions() { }
        private static void StopSessionRestrictions() { }
        private static void StartPlayerRoutingPolicy() { }
        private static void StopPlayerRoutingPolicy() { }
        private static void StartPlayerAutonomy() { }
        private static void StopPlayerAutonomy() { }
        private static void StartPlayerStateMonitor() { }
        private static void PollPlayerStateMonitor() { }
        private static void StopPlayerStateMonitor() { }
        private static void StartPlayerPresentationPolicy() { }
        private static void EnforcePlayerPresentationPolicy() { }
        private static void StopPlayerPresentationPolicy() { }
        private static bool ValidateWireCodec() { return CodecValid; }
        private static void PollSessionClock() { ModuleStage("Clock.Poll"); }
        private static void EnforcePlayerAutonomy() { if(FailAutonomy) FailMultiplayerSession("SESSION_POLICY","fixture autonomy enforcement failure"); }
        private static void EnforceSessionRestrictions() { ++RestrictionCalls; }
        private static void ProcessInbound() { ++InboundCalls; if(ThrowInbound) throw new InvalidOperationException("fixture inbound failure"); }
        private static void FlushWireInteractions() { ++OutgoingCalls; }
        private static void FlushWireLifecycle() { ++LifecycleCalls; }
        private static void ApplyDeadWorldSweep() { }
        private static unsafe bool PlayerConfigurationReady
        { get { return sBufferPtr != null && *(uint*)(sBufferPtr+12288)==0x3143504d && *(uint*)(sBufferPtr+12300)==1; } }
        private static void Log(string value) { Logs.Add(value); }
        private static unsafe void WriteNativeText(byte* destination,string value,int capacity)
        {
            if(value==null) value=String.Empty;
            if(value.Length>=capacity) throw new ArgumentException("too long");
            char* text=(char*)destination;
            for(int index=0;index<value.Length;++index) text[index]=value[index];
            text[value.Length]='\0';
        }
        private static unsafe string Text(int offset) { return new string((char*)(sBufferPtr+offset)); }
        private static void Require(bool value,string message) { ++Assertions; if(!value) throw new Exception(message); }
        private static unsafe void Reset(bool enabled)
        {
            for(int index=0;index<25000;++index) sBufferPtr[index]=0;
            ResetMultiplayerFailure(); Logs.Clear(); PlayerModeEnabled=false; sNetworkWorldReady=true;
            CodecValid=true; ThrowInbound=FailAutonomy=false;
            ModuleCalls.Clear(); FailModuleAt=null;
            InboundCalls=OutgoingCalls=LifecycleCalls=RestrictionCalls=0;
            DivergenceResets=0;
            sNetworkTaskQueued=false; sWireCodecChecked=false; sNetworkPumps=0;
            Sims3.SimIFace.Simulator.RejectTask=false; Sims3.SimIFace.Simulator.Tasks=0;
            Sims3.Gameplay.UI.OptionsModel.Reset();
            UnsubscribeUiTick(); UIManager.Current=null; UIManager.Gets=0; UIManager.ThrowOnGet=false;
            *(uint*)(sBufferPtr+12288)=0x3143504d; *(uint*)(sBufferPtr+12292)=enabled?1U:0U; *(uint*)(sBufferPtr+12300)=1;
        }
        public static unsafe void RunTests()
        {
            IntPtr buffer=Marshal.AllocHGlobal(25000); sBufferPtr=(byte*)buffer.ToPointer();
            try
            {
                Reset(false); FailMultiplayerSession("IGNORED","single player");
                Require(!MultiplayerSessionFailed && sNetworkWorldReady && *(uint*)(sBufferPtr+21200)==0,"disabled multiplayer must remain unaffected");

                Reset(true); SetMultiplayerWorldState(1); *(uint*)(sBufferPtr+17000)=1; *(uint*)(sBufferPtr+17004)=5;
                FailMultiplayerSession("BOOTSTRAP_CONFIG","missing identity");
                Require(MultiplayerSessionFailed && !sNetworkWorldReady,"enabled config must latch failure before PlayerModeEnabled");
                Require(*(uint*)(sBufferPtr+21200)==1 && Text(21208)=="BOOTSTRAP_CONFIG" && Text(21336)=="missing identity","dedicated mailbox offsets and UTF16 payload must match native contract");
                Require(*(uint*)(sBufferPtr+17000)==1 && *(uint*)(sBufferPtr+17004)==5,"busy file request must never be overwritten");
                Require(MultiplayerWorldActive && *(uint*)(sBufferPtr+21204)==1,"world-active flag must survive publication");
                FailMultiplayerSession("SECOND","different reason");
                Require(Text(21208)=="BOOTSTRAP_CONFIG" && Logs.Count==1,"first failure must win and be logged once");
                *(uint*)(sBufferPtr+21200)=2; FailMultiplayerSession("THIRD","accepted request");
                Require(*(uint*)(sBufferPtr+21200)==2 && Text(21336)=="missing identity","native accepted request must not be republished");

                Reset(true); WriteNativeText(sBufferPtr+21208,"EXISTING",64); WriteNativeText(sBufferPtr+21336,"native owns pending",1024); *(uint*)(sBufferPtr+21200)=1;
                FailMultiplayerSession("PENDING","retry later");
                Require(Text(21208)=="EXISTING","pending request must not be overwritten");
                *(uint*)(sBufferPtr+21200)=0; PublishPendingMultiplayerFailure();
                Require(*(uint*)(sBufferPtr+21200)==1 && Text(21208)=="PENDING","unpublished failure must retry when independent mailbox becomes idle");

                Reset(true); FailMultiplayerSession(new string('C',100),new string('R',2000));
                Require(Text(21208).Length==63 && Text(21336).Length==1023 && *(ushort*)(sBufferPtr+23382)==0,"fatal payload must fit native bounds and terminators");
                SetMultiplayerWorldState(2); ResetMultiplayerFailure();
                Require(!MultiplayerSessionFailed && !MultiplayerWorldActive && *(uint*)(sBufferPtr+21200)==1 && *(uint*)(sBufferPtr+21204)==2,"world quit resets managed latch but preserves native-owned fatal request");

                Reset(false); PlayerModeEnabled=true; byte* available=sBufferPtr; sBufferPtr=null;
                FailMultiplayerSession("NO_BRIDGE","pending bridge");
                Require(MultiplayerSessionFailed && !sNetworkWorldReady,"known multiplayer failure must latch even while pointer is unavailable");
                sBufferPtr=available; PublishPendingMultiplayerFailure(); Require(Text(21208)=="NO_BRIDGE","publication must resume when bridge returns");

                Require(!MultiplayerBootstrapDeadlineReached(true,false,179,3599),"peer bootstrap below both limits must wait");
                Require(MultiplayerBootstrapDeadlineReached(true,false,180,0),"180th early return must exhaust peer retry budget");
                Require(MultiplayerBootstrapDeadlineReached(true,false,0,3600),"pending task must still exhaust peer pump budget");
                Require(!MultiplayerBootstrapDeadlineReached(true,true,180,3600),"completed bootstrap must not fail at retry boundary");
                Require(!MultiplayerBootstrapDeadlineReached(false,false,29,599),"own bootstrap below limits must wait");
                Require(MultiplayerBootstrapDeadlineReached(false,false,30,0) && MultiplayerBootstrapDeadlineReached(false,false,0,600),"own bootstrap must fail early at 30 attempts/600 pumps");

                Reset(true); SetMultiplayerWorldState(2); FailMultiplayerSession("TEARDOWN","expected cleanup");
                Require(!MultiplayerSessionFailed && *(uint*)(sBufferPtr+21200)==0,"normal world-quit cleanup must not raise fatal");
                *(uint*)(sBufferPtr+21200)=2; SetMultiplayerWorldState(1);
                Require(*(uint*)(sBufferPtr+21200)==0,"new world may reclaim only a quit-acknowledged stale request");
                FailMultiplayerSession("NEW_WORLD","new failure"); Require(Text(21208)=="NEW_WORLD","new world must retain ability to report fatal");
                ResetMultiplayerFailure(); SetMultiplayerWorldState(2); *(uint*)(sBufferPtr+21200)=1; SetMultiplayerWorldState(1);
                Require(*(uint*)(sBufferPtr+21200)==1,"new world must not erase pending native request");
                *(uint*)(sBufferPtr+21200)=2; SetMultiplayerWorldState(1);
                Require(*(uint*)(sBufferPtr+21200)==2,"active native acknowledgement must not be erased");

                Reset(true); PlayerModeEnabled=true; SetMultiplayerWorldState(1); CodecValid=false; RunNetworkPump();
                Require(MultiplayerSessionFailed && Text(21208)=="CODEC_SELFTEST" && InboundCalls==0 && !sNetworkTaskQueued,
                    "real pump must stop immediately when production selftest reports false");
                Reset(true); PlayerModeEnabled=true; SetMultiplayerWorldState(1); ThrowInbound=true; RunNetworkPump();
                Require(MultiplayerSessionFailed && Text(21208)=="PUMP_EXCEPTION" && OutgoingCalls==0 && !sNetworkTaskQueued,
                    "uncaught mod pump exception must publish fatal and skip outgoing actions");
                Reset(true); PlayerModeEnabled=true; SetMultiplayerWorldState(1); RunNetworkPump();
                Require(!MultiplayerSessionFailed && InboundCalls==1 && OutgoingCalls==1 && LifecycleCalls==1,
                    "ordinary pump and ordinary lifecycle outcomes must continue normally");
                Reset(true); PlayerModeEnabled=true; SetMultiplayerWorldState(1); FailAutonomy=true; RunNetworkPump();
                Require(MultiplayerSessionFailed && RestrictionCalls==0 && InboundCalls==0,"failure inside enforcement must gate subsequent stages");
                Reset(true); PlayerModeEnabled=true; SetMultiplayerWorldState(1); Sims3.SimIFace.Simulator.RejectTask=true; ScheduleNetworkPump();
                Require(MultiplayerSessionFailed && Text(21208)=="PUMP_SCHEDULE" && !sNetworkTaskQueued,"failed task scheduling must latch visible failure");
                int tasks=Sims3.SimIFace.Simulator.Tasks; StartNetworkPump(); ScheduleNetworkPump();
                Require(Sims3.SimIFace.Simulator.Tasks==tasks && !sNetworkWorldReady,"latched failure must prevent all later pump startup/scheduling");
                string[] requiredOptions={ "AutonomyLevel","PetAutonomyLevel","EnableStoryProgression","EnableAging","DisableAutonomyForSelectedSim","SimWhileMinimized" };
                foreach(string key in requiredOptions)
                {
                    Reset(true); SetMultiplayerWorldState(1); Sims3.Gameplay.UI.OptionsModel.RejectKey=key; SetSessionOption(key,1);
                    Require(MultiplayerSessionFailed && Text(21208)=="SESSION_OPTION","required option rejection must fail: "+key);
                }
                Reset(true); SetMultiplayerWorldState(1); Sims3.Gameplay.UI.OptionsModel.RejectKey="EnablePets"; SetSessionOption("EnablePets",0);
                Require(!MultiplayerSessionFailed,"unavailable optional DLC setting must remain capability diagnostic");
                Reset(true); SetMultiplayerWorldState(1); Sims3.Gameplay.UI.OptionsModel.MismatchKey="AutonomyLevel"; SetSessionOption("AutonomyLevel",0);
                Require(MultiplayerSessionFailed && Text(21336).Contains("permaneceu 1"),"required successful setter must verify supported readback");
                Reset(true); SetMultiplayerWorldState(1); Sims3.Gameplay.UI.OptionsModel.MismatchKey="RainEnabled"; SetSessionOption("RainEnabled",0);
                Require(!MultiplayerSessionFailed && Logs.Exists(delegate(string line) { return line.Contains("readback mismatch"); }),"optional readback discrepancy must be diagnosed without requiring missing DLC");
                Reset(true); Sims3.Gameplay.UI.OptionsModel.RejectKey="EnableAging"; SetSessionOption("EnableAging",0);
                Require(!MultiplayerSessionFailed,"required setter during inactive world must not fail teardown/loading");
                Reset(false); SetMultiplayerWorldState(1); Sims3.Gameplay.UI.OptionsModel.RejectKey="EnableAging"; SetSessionOption("EnableAging",0);
                Require(!MultiplayerSessionFailed,"required setter must not fail single player");
                Reset(true); SetMultiplayerWorldState(1); Sims3.Gameplay.UI.OptionsModel.Values["AutonomyLevel"]=0; SetSessionOption("AutonomyLevel",0);
                Require(!MultiplayerSessionFailed && Sims3.Gameplay.UI.OptionsModel.Sets==0,"already correct option must not invoke setter");
                Reset(true); PlayerModeEnabled=true; SetMultiplayerWorldState(1); SubscribeUiTick();
                Require(!MultiplayerSessionFailed && sTickWindow==null,"actual SubscribeUiTick must accept transient null scene window at WorldLoadFinished");
                RunNetworkPump();
                Require(!MultiplayerSessionFailed && InboundCalls==1 && OutgoingCalls==1 && LifecycleCalls==1 && sTickWindow==null,
                    "initial one-shot/fallback pump must keep bootstrap/transport working before UI scene exists");
                for(int index=0;index<19;++index) RunNetworkPump();
                WindowBase lateWindow=new WindowBase(); UIManager.Current=lateWindow; RunNetworkPump();
                Require(!MultiplayerSessionFailed && sTickWindow==lateWindow && lateWindow.Subscribers==1 && !sSimulatorThreadReported,
                    "real pump must retry UI attachment after 20 pumps when scene window appears");
                int scheduled=Sims3.SimIFace.Simulator.Tasks; lateWindow.RaiseTick(); lateWindow.RaiseTick();
                Require(Sims3.SimIFace.Simulator.Tasks==scheduled+1 && sUiTickCount==2,"actual attached UI Tick must schedule networking again");
                SubscribeUiTick(); Require(lateWindow.Subscribers==1,"re-subscription must detach previous delegate to avoid duplicate pumps");
                UnsubscribeUiTick(); Require(lateWindow.Subscribers==0 && sTickWindow==null,"actual unsubscribe must detach scene window");
                Reset(true); PlayerModeEnabled=true; SetMultiplayerWorldState(1); UIManager.ThrowOnGet=true; RunNetworkPump();
                Require(MultiplayerSessionFailed && Text(21208)=="PUMP_EXCEPTION","genuine UI API exception must retain fatal treatment; only normal null is deferred");

                string[] startupModules={ "Presence.Start","UI.Start","Events.Start","SessionState.Start","MapTags.Start",
                    "Decisions.Start","Trace.Start","Inventory.Start","Travel.Start","Clock.Start" };
                for(int failed=0;failed<startupModules.Length;++failed)
                {
                    Reset(true); PlayerModeEnabled=true; FailModuleAt=startupModules[failed]; StartNetworkPump();
                    Require(MultiplayerSessionFailed && Text(21208)=="FIXTURE_MODULE" && Text(21336)==startupModules[failed],
                        "module startup failure must reach production fatal mailbox: "+startupModules[failed]);
                    Require(ModuleCalls.Count==failed+1 && ModuleCalls[failed]==startupModules[failed] && Sims3.SimIFace.Simulator.Tasks==0,
                        "startup must not call another module or schedule networking after failure: "+startupModules[failed]);
                }
                Reset(true); PlayerModeEnabled=true; StartNetworkPump();
                Require(!MultiplayerSessionFailed && String.Join(",",ModuleCalls.ToArray())==String.Join(",",startupModules) && Sims3.SimIFace.Simulator.Tasks==1 && DivergenceResets==1,
                    "healthy startup must initialize every sync module in production order and schedule networking");
                ModuleCalls.Clear(); StopNetworkPump();
                Require(!sNetworkWorldReady && String.Join(",",ModuleCalls.ToArray())=="UI.Stop,Events.Stop,SessionState.Stop,MapTags.Stop,Presence.Stop,Names.Project,Trace.Stop,Decisions.Stop,Inventory.Stop,Travel.Stop,Clock.Stop,Recovery.Stop" && DivergenceResets==2,
                    "real stop must release every sync module without leaving the world active");

                string[] pollModules={ "Clock.Poll","UI.Poll","Events.Poll","SessionState.Poll","MapTags.Poll",
                    "Inventory.Poll","Travel.Poll","Decisions.Poll","Trace.Poll","Divergence.Poll","Recovery.Poll" };
                for(int failed=0;failed<pollModules.Length;++failed)
                {
                    Reset(true); PlayerModeEnabled=true; SetMultiplayerWorldState(1); FailModuleAt=pollModules[failed]; RunNetworkPump();
                    Require(MultiplayerSessionFailed && Text(21208)=="FIXTURE_MODULE" && Text(21336)==pollModules[failed] && !sNetworkTaskQueued,
                        "module pump failure must publish fatal and release queued-task guard: "+pollModules[failed]);
                    Require(ModuleCalls.Count==failed+1 && ModuleCalls[failed]==pollModules[failed] && LifecycleCalls==(failed>Array.IndexOf(pollModules,"Trace.Poll")?1:0),
                        "pump must stop at failed module and preserve only lifecycle stages already executed: "+pollModules[failed]);
                    Require(InboundCalls==(failed<Array.IndexOf(pollModules,"SessionState.Poll")?0:1) &&
                        OutgoingCalls==(failed>=Array.IndexOf(pollModules,"Decisions.Poll")?1:0),
                        "module failure must preserve only transport stages already executed: "+pollModules[failed]);
                }
                Reset(true); PlayerModeEnabled=true; SetMultiplayerWorldState(1); RunNetworkPump();
                Require(!MultiplayerSessionFailed && String.Join(",",ModuleCalls.ToArray())==String.Join(",",pollModules) && LifecycleCalls==1,
                    "healthy pump must poll all sync modules in production order before lifecycle");
                Console.WriteLine("SessionFailureHarness: "+Assertions+" assertions passed (production handler/pump/policy + extracted UI subscription + module start/poll/stop failures); no Windows dialog/exit/game invoked");
            }
            finally { sBufferPtr=null; Marshal.FreeHGlobal(buffer); }
        }
    }
    public static class Program { public static void Main() { Bootstrap.RunTests(); } }
}
