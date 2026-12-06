using System;
using System.Collections.Generic;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.Utilities;

namespace Sims3.SimIFace
{
    public static class Gameflow { public enum GameSpeed { Pause, Normal, Fast } }
}
namespace Sims3.Gameplay
{
    public static class GameStates
    {
        public static bool IsLiveState = true, IsBuyState, IsCasState = false;
        public static object GetInWorldSubState() { return typeof(GameStates); }
    }
    public static class Gameflow
    {
        public enum SetGameSpeedContext { Automation }
        public static event Action<Sims3.SimIFace.Gameflow.GameSpeed,bool> GameSpeedChanged;
        public static Sims3.SimIFace.Gameflow.GameSpeed CurrentGameSpeed = Sims3.SimIFace.Gameflow.GameSpeed.Normal;
        public static Sims3.SimIFace.Gameflow.GameSpeed sPersistedGameSpeed = Sims3.SimIFace.Gameflow.GameSpeed.Normal;
        public static bool GameSpeedLocked;
        public static void JustUnlockGameSpeed() { GameSpeedLocked=false; }
        public static void SetGameSpeed(Sims3.SimIFace.Gameflow.GameSpeed speed,SetGameSpeedContext context) { CurrentGameSpeed=sPersistedGameSpeed=speed; }
        public static void LockGameSpeed(Sims3.SimIFace.Gameflow.GameSpeed speed)
        { GameSpeedLocked=true; if(GameSpeedChanged!=null)GameSpeedChanged(speed,true); }
    }
}
namespace Sims3.Gameplay.Utilities
{
    public enum TimeUnit { Seconds,Minutes,Hours,Days }
    public struct AlarmHandle { public int Id; public AlarmHandle(int id) {Id=id;} }
    public static class SimClock
    {
        public static long NativeTicks=10000, Advanced;
        public static long TicksAdvanced {get {return Advanced;} set {Advanced=value;}}
        public static long CurrentTicks {get {return NativeTicks+Advanced;}}
        public static long ConvertToTicks(float value,TimeUnit unit)
        { return (long)(value*(unit==TimeUnit.Minutes?37.5:unit==TimeUnit.Hours?2250:unit==TimeUnit.Days?54000:0.625)); }
        public static float ConvertFromTicks(long value,TimeUnit unit)
        { return (float)(value/(unit==TimeUnit.Minutes?37.5:unit==TimeUnit.Hours?2250:unit==TimeUnit.Days?54000:0.625)); }
    }
    public sealed class AlarmManager
    {
        public sealed class Timer { public long At; public int CallbackCount; }
        private readonly Dictionary<AlarmHandle,List<Timer>> mTimers=new Dictionary<AlarmHandle,List<Timer>>();
        public static AlarmManager Global;
        public int Updates;
        public bool ThrowOnUpdate;
        public Timer Add(int handle,long at) {var timer=new Timer {At=at};AlarmHandle key=new AlarmHandle(handle);if(!mTimers.ContainsKey(key))mTimers.Add(key,new List<Timer>());mTimers[key].Add(timer);return timer;}
        public void UpdateAlarmTime(AlarmHandle handle,float value,TimeUnit unit)
        {
            if(ThrowOnUpdate)throw new InvalidOperationException("fixture alarm mutation rejected");
            ++Updates; long delta=SimClock.ConvertToTicks(value,unit);
            foreach(Timer timer in mTimers[handle])timer.At+=delta;
        }
    }
}
namespace Sims3.Gameplay.Core
{
    public sealed class Lot {public AlarmManager AlarmManager;}
    public static class LotManager {public static readonly List<Lot> AllLots=new List<Lot>();}
}
namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const ulong PlayerNetworkBase=0x5453335000000000;
        private static bool PlayerNetworkTransportEnabled=true,PlayerModeEnabled=true,MultiplayerSessionFailed,sNetworkWorldReady=true,sPlayerSelected=true,Safe=true;
        private static int sPlayerSlot=1,Checks;
        private static readonly List<string> Logs=new List<string>();
        private static ulong LastType,LastSim,LastSequence,LastTicks;
        private static bool NativeBuyAuthorized;
        private static bool NativeBuyTrialActive() {return NativeBuyAuthorized;}
        private static bool NetworkClockCanRebasePlayers() {return Safe;}
        private static bool PublishShared(uint type,ulong sim,ulong sequence,ulong ticks) {LastType=type;LastSim=sim;LastSequence=sequence;LastTicks=ticks;return true;}
        private static void SessionPolicyError(string code,Exception ex) {throw new Exception(code,ex);}
        private static void ScheduleNetworkPump() {}
        private static void Log(string value) {Logs.Add(value);}
        private static void FailMultiplayerSession(string code,string detail) {MultiplayerSessionFailed=true;Logs.Add(code+":"+detail);}
        private static void Require(bool value,string message) {++Checks;if(!value)throw new Exception(message);}
        private static void Reset()
        {
            StopSessionClock();SimClock.NativeTicks=10000;SimClock.Advanced=0;AlarmManager.Global=new AlarmManager();LotManager.AllLots.Clear();
            Sims3.Gameplay.GameStates.IsLiveState=true;Sims3.Gameplay.GameStates.IsBuyState=NativeBuyAuthorized=false;
            PlayerNetworkTransportEnabled=PlayerModeEnabled=sNetworkWorldReady=sPlayerSelected=Safe=true;MultiplayerSessionFailed=false;Logs.Clear();
            Sims3.Gameplay.Gameflow.GameSpeedLocked=false;Sims3.Gameplay.Gameflow.CurrentGameSpeed=Sims3.SimIFace.Gameflow.GameSpeed.Normal;
            Sims3.Gameplay.Gameflow.sPersistedGameSpeed=Sims3.SimIFace.Gameflow.GameSpeed.Normal;
            LastType=LastSim=LastSequence=LastTicks=0;StartSessionClock();
        }
        private static void Reference(long ticks)
        {
            sWorldClockHasReference=true;sWorldClockMeasuredRate=40;sWorldClockReferenceAt=DateTime.UtcNow;sWorldClockReferenceTicks=ticks;
            sWorldClockNextProbe=DateTime.UtcNow.AddSeconds(1);
        }
        public static void RunTests()
        {
            Reset();sPlayerSelected=false;Sims3.Gameplay.Gameflow.CurrentGameSpeed=Sims3.SimIFace.Gameflow.GameSpeed.Pause;
            Sims3.Gameplay.Gameflow.sPersistedGameSpeed=Sims3.SimIFace.Gameflow.GameSpeed.Pause;Sims3.Gameplay.Gameflow.GameSpeedLocked=true;
            PollSessionClock();Require(Sims3.Gameplay.Gameflow.CurrentGameSpeed==Sims3.SimIFace.Gameflow.GameSpeed.Normal&&!Sims3.Gameplay.Gameflow.GameSpeedLocked,
                "a paused base save resumes before player selection and clock bootstrap");
            sPlayerSelected=true;PollSessionClock();Require(Sims3.Gameplay.Gameflow.GameSpeedLocked,
                "Normal speed is locked once the player is selected");
            Reset();Sims3.Gameplay.Gameflow.CurrentGameSpeed=Sims3.SimIFace.Gameflow.GameSpeed.Pause;
            Sims3.Gameplay.Gameflow.GameSpeedLocked=true;PollSessionClock();
            Require(Sims3.Gameplay.Gameflow.CurrentGameSpeed==Sims3.SimIFace.Gameflow.GameSpeed.Pause&&Sims3.Gameplay.Gameflow.GameSpeedLocked,
                "a non-persisted pause lock stays with its owning system");
            Reset();Require(!NetworkClockReadyForCommand,"network commands must wait for initial reference");
            PlayerNetworkTransportEnabled=false;Require(NetworkClockReadyForCommand,"legacy fixtures do not wait for server clock");PlayerNetworkTransportEnabled=true;
            PollSessionClock();Require(LastType==WorldClockProbeFrame&&LastSim==PlayerNetworkBase+1&&LastSequence==1&&LastTicks==10000,"clock probe uses assigned owner and actual engine ticks before D0");
            Require(Sims3.Gameplay.Gameflow.GameSpeedLocked&&Sims3.Gameplay.Gameflow.CurrentGameSpeed==Sims3.SimIFace.Gameflow.GameSpeed.Normal,"network clock preserves Normal speed lock");
            Reset();AlarmManager local=new AlarmManager();LotManager.AllLots.Add(new Lot {AlarmManager=AlarmManager.Global});LotManager.AllLots.Add(new Lot {AlarmManager=local});LotManager.AllLots.Add(new Lot {AlarmManager=local});
            AlarmManager.Timer first=AlarmManager.Global.Add(1,12000),second=AlarmManager.Global.Add(1,13000),third=local.Add(2,15000);
            long remaining1=first.At-SimClock.CurrentTicks,remaining2=second.At-SimClock.CurrentTicks,remaining3=third.At-SimClock.CurrentTicks;
            Reference(10100);PollSessionClock();
            Require(NetworkClockReadyForCommand,"a safe forward rebase opens command gate");
            Require(SimClock.CurrentTicks>=10095&&SimClock.CurrentTicks<=10105,"actual engine calendar is advanced, not only a displayed label");
            Require(first.At-SimClock.CurrentTicks==remaining1&&second.At-SimClock.CurrentTicks==remaining2&&third.At-SimClock.CurrentTicks==remaining3,"all managers and every timer of one handle retain remaining durations");
            Require(AlarmManager.Global.Updates==1&&local.Updates==1,"Global fallback and shared lot managers are deduplicated");
            Require(first.CallbackCount==0&&second.CallbackCount==0&&third.CallbackCount==0,"rebasing does not execute alarm callbacks");
            Require(sWorldClockRebaseVersion==1,"rebase invalidates rate interval across its own artificial jump");
            Reset();Reference(10200);Safe=false;PollSessionClock();Require(SimClock.CurrentTicks==10000&&!NetworkClockReadyForCommand,"busy player/route/active root defers calendar mutation");
            Safe=true;PollSessionClock();Require(NetworkClockReadyForCommand&&SimClock.CurrentTicks>=10195,"an idle pass completes the deferred alignment");
            Reset();Reference(9900);PollSessionClock();Require(SimClock.CurrentTicks==10000&&!NetworkClockReadyForCommand,"ahead calendar is never rewound");
            Reset();Reference(10000);PollSessionClock();Require(NetworkClockReadyForCommand,"within-tolerance sample needs no mutation");
            sWorldClockReferenceAt=DateTime.UtcNow.AddSeconds(-11);Require(!NetworkClockReadyForCommand,"expired reference closes new admissions");
            long before=SimClock.CurrentTicks;PollSessionClock();Require(SimClock.CurrentTicks==before,"expired extrapolation cannot rebase calendar");
            Reset();Reference(10000);sWorldClockReferenceAt=DateTime.UtcNow.AddSeconds(-11);
            sWorldClockNextProbe=DateTime.MinValue;Sims3.Gameplay.GameStates.IsLiveState=false;
            Sims3.Gameplay.GameStates.IsBuyState=true;
            PollSessionClock();Require(LastSequence==0,"unapproved Buy mode cannot send clock probes");
            NativeBuyAuthorized=true;
            PollSessionClock();Require(LastSequence==1&&LastTicks==10000,"approved Buy mode refreshes the actual clock");
            Require(!NetworkClockReadyForCommand,"Buy mode cannot bypass an expired server reference");
            ReceiveServerWorldClock(PlayerNetworkBase+1,LastSequence,LastTicks);
            PollSessionClock();Require(NetworkClockReadyForCommand,"a fresh reference admits replicated actions with Buy mode open");
            Reset();sWorldClockMeasuredRate=40;sWorldClockProbes[4]=new WorldClockProbe {Sent=DateTime.UtcNow.AddSeconds(-1),Ticks=10000};
            ReceiveServerWorldClock(PlayerNetworkBase+1,4,10100);Require(sWorldClockHasReference&&sWorldClockReferenceTicks>=10119&&sWorldClockReferenceTicks<=10121,"reference compensates a positive local round trip without comparing OS epochs");
            long accepted=sWorldClockReferenceTicks;
            sWorldClockProbes[5]=new WorldClockProbe {Sent=DateTime.UtcNow.AddSeconds(-3),Ticks=10000};ReceiveServerWorldClock(PlayerNetworkBase+1,5,999999);
            Require(sWorldClockReferenceTicks==accepted,"local task stalls must not be mistaken for symmetric network latency");
            sWorldClockProbes[3]=new WorldClockProbe {Sent=DateTime.UtcNow,Ticks=10000};ReceiveServerWorldClock(PlayerNetworkBase+1,3,1);
            Require(sWorldClockReferenceTicks==accepted,"out-of-order clock reply cannot replace a newer reference");
            sWorldClockProbes[5]=new WorldClockProbe {Sent=DateTime.UtcNow,Ticks=10000};ReceiveServerWorldClock(PlayerNetworkBase+2,5,1);
            Require(sWorldClockReferenceTicks==accepted,"clock reply for a different player cannot alter the local estimate");
            Reset();long delta=RebaseWorldClockForward(200000);Require(delta<=54000&&delta>53995,"large bootstrap gap is split into bounded one-day mutations");
            Require(RebaseWorldClockForward(0)==0&&RebaseWorldClockForward(-1)==0,"no backward or empty mutation");
            Reset();local=new AlarmManager {ThrowOnUpdate=true};LotManager.AllLots.Add(new Lot {AlarmManager=local});first=AlarmManager.Global.Add(1,12000);local.Add(2,13000);
            Reference(10100);PollSessionClock();Require(MultiplayerSessionFailed,"EA mutation failure stops the session instead of hiding partial correction");
            Require(SimClock.CurrentTicks==10000&&first.At==12000,"completed handles and calendar are restored on a rejected subsequent mutation");
            StopSessionClock();Require(!sWorldClockHasReference&&sWorldClockProbes.Count==0&&!sWorldClockAligned,"teardown clears all per-connection clock state");
            Console.WriteLine("WorldClockHarness: "+Checks+" checks passed; production clock/probe/rebase code, real engine facilities stubbed.");
        }
    }
}
public static class Program {public static int Main() {try {TS3MultiplayerObservation.Bootstrap.RunTests();return 0;}catch(Exception ex){Console.Error.WriteLine(ex);return 1;}}}
