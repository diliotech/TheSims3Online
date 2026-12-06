// Regression for WorldLoadFinished's non-yielding callback. The actual handler
// and initialization body are extracted unchanged from production source.
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const {spawnSync} = require('node:child_process');
const {extractMethod} = require('./csharp-method-source');
const root = path.resolve(__dirname, '..');
const directory = path.join(root, 'artifacts', 'world-load-dispatch-tests');
fs.mkdirSync(directory, {recursive:true});
const source = path.join(root, 'probe', 'Observation.cs');
const methods = ['private static void OnWorldLoad(', 'private static void InitializeLoadedWorld()'].map(signature => extractMethod(source, signature));
const harness = path.join(directory, 'WorldLoadDispatchHarness.cs');
fs.writeFileSync(harness, `using System;
using System.Collections.Generic;
using Sims3.Gameplay.EventSystem;
using Sims3.SimIFace;
using Sims3.UI;
namespace Sims3.Gameplay {
 public delegate void Function();
 public sealed class OneShotFunctionTask {
  public readonly Function Callback; public OneShotFunctionTask(Function callback){Callback=callback;}
 }
}
namespace Sims3.SimIFace {
 public static class Simulator {
  public static bool Yielding,FailSchedule;
  public static int Enqueues,Sleeps;
  public static Queue<Sims3.Gameplay.OneShotFunctionTask> Tasks=new Queue<Sims3.Gameplay.OneShotFunctionTask>();
  public static void AddObject(object value){
   if(FailSchedule)throw new InvalidOperationException("fixture task scheduling failed");
   Sims3.Gameplay.OneShotFunctionTask task=value as Sims3.Gameplay.OneShotFunctionTask;
   if(task==null)throw new Exception("Expected the gameplay OneShotFunctionTask");
   Enqueues++;Tasks.Enqueue(task);
  }
  public static void Sleep(uint ticks){if(!Yielding)throw new InvalidOperationException("Cannot yield in this non-yielding context");Sleeps++;}
  public static void Dispatch(){
   if(Tasks.Count!=1)throw new Exception("Expected exactly one queued initialization");
   bool before=Yielding;Yielding=true;try{Tasks.Dequeue().Callback();}finally{Yielding=before;}
  }
 }
}
namespace Sims3.Gameplay.EventSystem {
 public enum EventTypeId{kEventSimSelected,kUserDirectedInteraction,kInteractionSuccess,kInteractionCanceled}
 public static class EventTracker {
  public static int Listeners;
  public static object AddListener(EventTypeId id,Action<object> callback){Listeners++;return new object();}
 }
}
namespace Sims3.UI {
 public static class StyledNotification {
  public enum NotificationStyle{kGameMessagePositive}
  public sealed class Format{public Format(string text,NotificationStyle style){}}
  public static int Shown;public static void Show(Format value){Shown++;}
 }
}
namespace TS3MultiplayerObservation {
 public partial class Bootstrap {
  private static string ModText(string key, params object[] arguments) { return key; }
  private static bool MultiplayerWorldQuitting,MultiplayerSessionFailed,PlayerModeEnabled=true,sBridgeAvailable=true;
  private const uint BuildThreadObservation=0xffffffe6;
  private static int sEventCount=777,WorldState,WorldStateWrites,BootstrapCalls,PumpStarts,PolicyCalls,Unsubscribes,QueueAttaches,UiSubscriptions;
  private static object sSelected,sDirected,sSuccess,sCanceled;
  private static string FailureCode;
  private static bool FailBootstrap,ThrowBootstrap,ThrowUi,ThrowPump;
  private static int Checks;
  private static void Require(bool condition,string text){Checks++;if(!condition)throw new Exception(text);}
  private static void SetMultiplayerWorldState(int state){WorldState=state;WorldStateWrites++;}
  private static void FailMultiplayerSession(string code,string message){MultiplayerSessionFailed=true;FailureCode=code;}
  private static void SchedulePlayerBootstrap(){
   BootstrapCalls++;Require(Simulator.Yielding,"bootstrap must run in a yielding simulator task");
   Simulator.Sleep(0);if(ThrowBootstrap)throw new InvalidOperationException("fixture native IO failure");
   if(FailBootstrap)FailMultiplayerSession("BOOTSTRAP_TEST","fixture bootstrap failure");
  }
  private static void ApplySessionPolicy(){PolicyCalls++;}
  private static void StartBaselinePreparation(){}
  private static void RestorePlayerNormalSpeed(){}
  private static void LogSessionPolicy(){}
  private static void Unsubscribe(){Unsubscribes++;}
  private static void OnEvent(object value){}
  private static bool PublishShared(uint type,ulong a,ulong b,ulong c){return true;}
  private static void InitializeBubbleProjection(){}
  private static void AnnounceSelection(){}
  private static void AttachInteractionQueues(){QueueAttaches++;}
  private static void SubscribeBuildObservation(){}
  private static void SubscribeUiTick(){UiSubscriptions++;if(ThrowUi)throw new InvalidOperationException("fixture UI failure");}
  private static void StartNetworkPump(){PumpStarts++;if(ThrowPump)throw new InvalidOperationException("fixture pump failure");}
  private static void Log(string text){}
  private static class AutonomyRestrictions{public static int GetLevel(){return 0;}public static int GetLevel(bool pets){return 0;}}
  ${methods.join('\n')}
  private static void Reset(){
   MultiplayerWorldQuitting=MultiplayerSessionFailed=FailBootstrap=ThrowBootstrap=ThrowUi=ThrowPump=false;
   PlayerModeEnabled=sBridgeAvailable=true;FailureCode=null;sEventCount=777;
   WorldState=WorldStateWrites=BootstrapCalls=PumpStarts=PolicyCalls=Unsubscribes=QueueAttaches=UiSubscriptions=0;
   sSelected=sDirected=sSuccess=sCanceled=null;
   Simulator.Tasks.Clear();Simulator.Yielding=Simulator.FailSchedule=false;Simulator.Enqueues=Simulator.Sleeps=0;
   EventTracker.Listeners=0;StyledNotification.Shown=0;
  }
  private static void Schedule(){OnWorldLoad(null,EventArgs.Empty);}
  public static int Main(){try{
   Reset();Schedule();
   Require(WorldState==1&&WorldStateWrites==1,"callback publishes loading/world state immediately");
   Require(Simulator.Enqueues==1&&Simulator.Tasks.Count==1,"one callback enqueues exactly one simulator task");
   Require(BootstrapCalls==0&&Simulator.Sleeps==0,"callback performs no bootstrap/native IO or yield");
   Require(EventTracker.Listeners==0&&PumpStarts==0&&StyledNotification.Shown==0,"callback performs no gameplay initialization or notification");
   Require(!MultiplayerSessionFailed&&!Simulator.Yielding,"non-yielding callback succeeds without changing its context");
   Simulator.Dispatch();
   Require(BootstrapCalls==1&&Simulator.Sleeps==1,"deferred initialization executes yielding bootstrap once");
   Require(EventTracker.Listeners==4&&PumpStarts==1&&QueueAttaches==1&&UiSubscriptions==1,"deferred task installs listeners/queues and starts pump");
   Require(PolicyCalls==1&&Unsubscribes==1&&sEventCount==0&&StyledNotification.Shown==1,"existing initialization work remains in deferred body");
   Require(Simulator.Tasks.Count==0&&!Simulator.Yielding&&!MultiplayerSessionFailed,"dispatch finishes and restores previous context");

   Reset();Simulator.FailSchedule=true;Schedule();
   Require(FailureCode=="WORLD_LOAD_SCHEDULE"&&MultiplayerSessionFailed,"enqueue failure reports precise scheduling error");
   Require(BootstrapCalls==0&&Simulator.Sleeps==0&&Simulator.Tasks.Count==0&&PumpStarts==0,"enqueue failure performs no bootstrap or pump side effects");

   Reset();Schedule();MultiplayerWorldQuitting=true;Simulator.Dispatch();
   Require(BootstrapCalls==0&&Simulator.Sleeps==0&&EventTracker.Listeners==0&&PumpStarts==0&&StyledNotification.Shown==0,"quit before dispatch suppresses all stale initialization");
   Reset();Schedule();MultiplayerSessionFailed=true;Simulator.Dispatch();
   Require(BootstrapCalls==0&&Simulator.Sleeps==0&&EventTracker.Listeners==0&&PumpStarts==0&&StyledNotification.Shown==0,"session failure before dispatch suppresses all stale initialization");

   Reset();FailBootstrap=true;Schedule();Simulator.Dispatch();
   Require(FailureCode=="BOOTSTRAP_TEST"&&BootstrapCalls==1&&Simulator.Sleeps==1,"bootstrap failure occurs inside yielding task");
   Require(EventTracker.Listeners==0&&PumpStarts==0&&StyledNotification.Shown==0,"bootstrap failure blocks the rest of world initialization");
   Reset();ThrowBootstrap=true;Schedule();Simulator.Dispatch();
   Require(FailureCode=="WORLD_LOAD"&&PumpStarts==0&&StyledNotification.Shown==0,"native IO exception is reported from deferred world-load body");
   Reset();ThrowUi=true;Schedule();Simulator.Dispatch();
   Require(FailureCode=="UI_TICK_SUBSCRIBE"&&PumpStarts==0&&StyledNotification.Shown==0,"deferred UI subscription failure cannot start pump");
   Reset();ThrowPump=true;Schedule();Simulator.Dispatch();
   Require(FailureCode=="WORLD_LOAD"&&StyledNotification.Shown==0,"deferred pump exception follows existing fatal boundary");
   Console.WriteLine("WorldLoadDispatchHarness: "+Checks+" checks passed (production callback and deferred initializer)");return 0;
  }catch(Exception error){Console.Error.WriteLine(error);return 1;}}
 }
}
`);
const output=path.join(directory,'WorldLoadDispatchHarness.exe');
function run(command,args){const result=spawnSync(command,args,{encoding:'utf8',windowsHide:true});if(result.stdout)process.stdout.write(result.stdout);if(result.stderr)process.stderr.write(result.stderr);if(result.error)throw result.error;if(result.status!==0)process.exit(result.status||1);return result.stdout;}
run('C:/Windows/Microsoft.NET/Framework/v4.0.30319/csc.exe',['/nologo','/target:exe','/platform:x86','/warn:0','/out:'+output,harness]);
const result=run(output,[]);
fs.writeFileSync(path.join(directory,'result.json'),JSON.stringify({passed:true,source,sourceSha256:crypto.createHash('sha256').update(fs.readFileSync(source)).digest('hex'),methods:['OnWorldLoad','InitializeLoadedWorld'],result:result.trim(),scope:'CLR dispatch regression with production source and controlled EA API doubles; TS3 runtime validation remains separate.'},null,2)+'\n');
