using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Sims3.Gameplay;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Autonomy;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Interactions;
using Sims3.Gameplay.Interfaces;

// This fixture compiles the production lifecycle, callback wrapper and command
// capture files unchanged. EA queue cancellation order matches the extracted IL:
// set Cancelled/CancelledReason, QueueChanged, then remove/finish later.
namespace Sims3.Gameplay.Interfaces { public interface IGameObject { } }
namespace Sims3.Gameplay.Core
{
    public sealed class Lot : IGameObject { }
    public sealed class Terrain : IGameObject { }
}
namespace Sims3.SimIFace
{
    public static class Simulator
    {
        public static int Sleeps;
        public static Action OnSleep;
        public static void Sleep(uint ticks) { ++Sleeps;if(OnSleep!=null)OnSleep(); }
    }
}
namespace Sims3.Gameplay
{
    public sealed class Inventory
    {
        public IGameObject Owner;
        public static readonly Dictionary<IGameObject,Inventory> Parents=new Dictionary<IGameObject,Inventory>();
        public static Inventory ParentInventory(IGameObject item)
        { Inventory parent;return Parents.TryGetValue(item,out parent)?parent:null; }
    }
}
namespace Sims3.Gameplay.CAS { public sealed class SimDescription { public Sim CreatedSim; public ulong SimDescriptionId; } }
namespace Sims3.Gameplay.Actors
{
    [Flags] public enum ExitReason { None=0, HigherPriorityNext=16, UserCanceled=32, Finished=64, CanceledByScript=512 }
    public sealed class Sim : IGameObject
    {
        public sealed class LeaveConversationImmediately : InteractionInstance { }
        public SimDescription SimDescription;
        public Sims3.Gameplay.ActorSystems.InteractionQueue InteractionQueue;
        public ExitReason ExitReason;
        public string Position="fixture";
        public bool HasBeenDestroyed,IsRouting;
        public readonly object Standing=new object();
        public object Posture;
        public readonly RoutingFixture RoutingComponent=new RoutingFixture();
        public InteractionInstance CurrentInteraction;
        public void AddExitReason(ExitReason reason) { ExitReason |= reason; }
    }
    public sealed class RoutingFixture { public object RoutingParent; }
}
namespace Sims3.Gameplay.Autonomy
{
    public class InteractionObjectPair
    {
        public object Definition, Target, Tuning;
        private Type mTargetType = typeof(Sim);
        public int Starts, Completions, Failures;
        public Action<Sim> StartAction;
        public virtual void CallbackOnStart(Sim actor) { ++Starts; if(StartAction!=null) StartAction(actor); }
        public virtual void CallbackOnCompletion(Sim actor) { ++Completions; }
        public virtual void CallbackOnFailure(Sim actor) { ++Failures; }
        public virtual void ClearCallbacks() { }
        public virtual void PersistPostLoad() { }
        public virtual object Clone() { return MemberwiseClone(); }
    }
}
namespace Sims3.Gameplay.Interactions
{
    [Flags] public enum InteractionFlags { None=0, Continuation=8, UserDirected=64, Autonomous=128 }
    public struct InteractionInstanceParameters { public InteractionFlags Flags; }
    public class InteractionInstance
    {
        public ulong Id, GroupId;
        public Sim InstanceActor;
        public IGameObject Target;
        public bool Cancelled;
        public ExitReason CancelledReason;
        public InteractionInstance LinkedInteractionInstance;
        public InteractionObjectPair InteractionObjectPair = new InteractionObjectPair();
        public object InteractionDefinition = new object();
        public InteractionFlags Flags = InteractionFlags.UserDirected;
        public List<object> SelectedObjects = new List<object>();
        private int mInteractionState;
        public int StandardExits, RunCalls;
        public bool StandardEntryCalled { get { return mInteractionState>=1; } }
        public void StandardExit(bool removeFromUseList,bool validateUseList)
        {
            if(removeFromUseList||validateUseList) throw new Exception("aborted pre-start must preserve UseList");
            ++StandardExits; mInteractionState=3;
        }
        // Matches the entry guard at InteractionInstance.il:5313-5318.
        // Do not check Cancelled here: EA clears exit reasons then calls Run.
        public bool RunInteractionWithoutCleanup()
        { if(StandardEntryCalled)return false; ++RunCalls;mInteractionState=1;return true; }
        public bool Autonomous { get { return (Flags & InteractionFlags.Autonomous)!=0; } }
        public InteractionInstanceParameters GetInteractionParameters() { return new InteractionInstanceParameters { Flags=Flags }; }
    }
}
namespace Sims3.Gameplay.Socializing { public class SocialInteractionB : InteractionInstance { } }
namespace Sims3.Gameplay.ActorSystems
{
    public sealed class InteractionQueue
    {
        public readonly List<InteractionInstance> InteractionList=new List<InteractionInstance>();
        public readonly List<ulong> Stops=new List<ulong>();
        private readonly Stack<InteractionInstance> mRunningInteractions=new Stack<InteractionInstance>();
        public InteractionInstance RunningInteraction, TransitionInteraction;
        public Action QueueChanged;
        public bool HoldRunning;
        public bool IsRunning(InteractionInstance item,bool includeHead)
        { return RunningInteraction==item || mRunningInteractions.Contains(item) || (includeHead && InteractionList.Count>0 && InteractionList[0]==item); }
        public void PushRunningInteraction(InteractionInstance item)
        {
            InteractionList.Remove(item);
            mRunningInteractions.Push(item);
            RunningInteraction=item;
        }
        public void PopRunningInteraction()
        {
            mRunningInteractions.Pop();
            RunningInteraction=mRunningInteractions.Count==0 ? null : mRunningInteractions.Peek();
        }
        public bool CancelInteraction(ulong id,ExitReason reason)
        {
            InteractionInstance item=InteractionList.Find(delegate(InteractionInstance entry) { return entry.Id==id; });
            if (item==null) return false;
            item.Cancelled=true; item.CancelledReason=reason; Stops.Add(id);
            if (QueueChanged!=null) QueueChanged();
            if (!HoldRunning) Remove(item);
            return true;
        }
        public void Remove(InteractionInstance item)
        {
            InteractionList.Remove(item);
            if (RunningInteraction==item) RunningInteraction=null;
            if (TransitionInteraction==item) TransitionInteraction=null;
        }
    }
}
namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private sealed class StoredObject : IGameObject { }
        private sealed class LiveBuy : InteractionInstance { public ulong PurchaseLot = 0; }
        private const ulong LiveBuyObjectMask = 0x000000ffffffffffUL;
        private static bool BuyPresenceBlocks(Sim target) { return false; }
        private const ulong PlayerNetworkBase=0x5453335000000000;
        private static bool PlayerModeEnabled=true, sNetworkWorldReady=true;
        private static bool PlayerNetworkTransportEnabled;
        private static bool PlayerRecoveryApplied=true,NetworkClockReadyForCommand=true,sPlayerCheckpointPublishing;
        private static bool EnsurePlayerRecoveryReady() { return true; }
        private static int RecoveryCheckpointRequests;
        private static void RequestPlayerRecoveryCheckpoint() { ++RecoveryCheckpointRequests; }
        private static void ObservePlayerProfiles(string phase, ulong source, ulong id, ulong order) { }
        private static readonly Dictionary<int,ulong> FixtureIncarnations=new Dictionary<int,ulong>();
        private static ulong PlayerIncarnation(int slot) { ulong result;return FixtureIncarnations.TryGetValue(slot,out result)?result:0; }
        private static ulong EpochRevision(ulong local) { if(local>UInt32.MaxValue)throw new InvalidOperationException("epoch overflow");return (PlayerIncarnation(sPlayerSlot)<<32)|local; }
        private sealed class WireWriter
        {
            public readonly System.Text.StringBuilder Text=new System.Text.StringBuilder();
            public void Token(string value) { Text.Append(value.Length).Append(':').Append(value); }
            public void Count(int count) { Token(count.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
        }
        private static bool TryGetNetworkInventoryIdentity(IGameObject item,out ulong owner,out ulong token) { owner=token=0;return false; }
        private static ulong NetworkObjectId(IGameObject item) { Sim actor=item as Sim;return actor!=null?NetworkSimId(actor.SimDescription):(ulong)(uint)item.GetHashCode(); }
        private static bool PlayerStateCanReconcile(Sim sim)
        { return !sim.IsRouting&&sim.Posture==sim.Standing&&sim.CurrentInteraction==null&&sim.InteractionQueue.InteractionList.Count==0&&sim.InteractionQueue.RunningInteraction==null&&sim.InteractionQueue.TransitionInteraction==null&&!WirePositionLocked(NetworkSimId(sim.SimDescription)); }
        private static bool sPlayerSelected=true,sPlayerExported=true;
        private static string sPlayerSessionName="fixture-room";
        private static readonly Dictionary<int,bool> sPendingPlayerImports=new Dictionary<int,bool>();
        private static bool CheckPlayerBootstrapDeadline() { return !MultiplayerSessionFailed; }
        private static readonly object sPublishLock=new object();
        private static readonly IntPtr sFailureFixtureBuffer=Marshal.AllocHGlobal(25000);
        private static unsafe byte* sBufferPtr;
        private static unsafe bool PlayerConfigurationReady
        { get { return sBufferPtr!=null && *(uint*)(sBufferPtr+12288)==0x3143504d && *(uint*)(sBufferPtr+12300)==1; } }
        private static unsafe void WriteNativeText(byte* destination,string value,int capacity)
        {
            if(value.Length>=capacity) throw new ArgumentException("too long");
            char* text=(char*)destination; for(int index=0;index<value.Length;++index) text[index]=value[index]; text[value.Length]='\0';
        }
        private static int sPlayerSlot=1;
        private static string sPlayerSessionDirectory="fixture";
        private static readonly Dictionary<int,SimDescription> sPlayerSims=new Dictionary<int,SimDescription>();
        private static readonly Dictionary<ulong,bool> sSentChats=new Dictionary<ulong,bool>();
        private static readonly List<string> Logs=new List<string>();
        private static readonly List<uint> SentStatuses=new List<uint>();
        private static readonly List<string> SentDrained=new List<string>();
        private static readonly List<string> WrittenPayloads=new List<string>();
        private static bool CaptureAccepted=true, ApplyAccepted=true, FailWrite;
        private static bool FailRead,ThrowApply,InventoryReady=true,SendReady=true,DeferCapture,InventoryPrepareReady=true,TravelPrepareReady=true;
        private static bool RecordOrder;
        private static int Assertions,RandomSuppressionDepth;
        private static Action<InteractionInstance> InventoryPrepareAction,TravelPrepareAction;
        private static Action<ulong,ulong> ApplyAction;
        private static readonly List<string> Order=new List<string>();
        private static readonly List<ulong> SentCommands=new List<ulong>();
        private static readonly HashSet<string> InventoryPins=new HashSet<string>();
        private static readonly List<string> PinCalls=new List<string>(),ReleaseCalls=new List<string>(),ReadyCalls=new List<string>();
        private static readonly HashSet<string> PendingTravel=new HashSet<string>(),PendingDecisions=new HashSet<string>();
        private static int Applied;
        private static void Log(string value) { Logs.Add(value); }
        private static string ActionKey(ulong sim,ulong id) { return sim+":"+id; }
        private static void RegisterInteractionDecisionMember(InteractionInstance item,ulong sim,ulong id)
        { if(RecordOrder)Order.Add("recorder"); }
        private static bool HasPendingNetworkTravel(ulong sim,ulong id) { return PendingTravel.Contains(ActionKey(sim,id)); }
        private static bool HasPendingInteractionDecisions(ulong sim,ulong id) { return PendingDecisions.Contains(ActionKey(sim,id)); }
        private static void ObserveNetworkTravelLifecycle(ulong sim,ulong id,uint status) { }
        private static bool ShouldDeferWireCommandCapture(InteractionInstance item) { return DeferCapture; }
        // Phone classification has its own UI-policy harness. Every interaction
        // here is a neutral fixture so this boundary must allow it through.
        private static bool RejectSessionPhoneInteraction(InteractionInstance item,Sim actor) { return false; }
        private static bool CanSendNetworkInventoryCommand(ulong sim,ulong id) { return SendReady; }
        private static void PinNetworkInventoryForReplay(ulong sim,ulong id)
        { string key=ActionKey(sim,id);PinCalls.Add(key);InventoryPins.Add(key); }
        private static void ReleaseNetworkInventoryReplay(ulong sim,ulong id)
        { string key=ActionKey(sim,id);ReleaseCalls.Add(key);InventoryPins.Remove(key); }
        private static bool IsNetworkInventoryReadyForReplay(ulong sim,ulong id)
        { ReadyCalls.Add(ActionKey(sim,id));return InventoryReady; }
        private sealed class RandomSuppression : IDisposable
        {
            public RandomSuppression() { ++RandomSuppressionDepth; }
            public void Dispose() { --RandomSuppressionDepth; }
        }
        private static IDisposable SuppressInteractionRandomForCurrentTask() { return new RandomSuppression(); }
        private static bool PrepareNetworkInventoryCommandAtStart(InteractionInstance item,ulong sim,ulong id,Sim actor)
        {
            Require(RandomSuppressionDepth==1,"inventory preparation must suppress generic interaction RNG");
            if(RecordOrder)Order.Add("baseline");if(InventoryPrepareAction!=null)InventoryPrepareAction(item);
            return InventoryPrepareReady&&!item.Cancelled;
        }
        private static void ConfigureNetworkTravelPosture(InteractionInstance item) { }
        private static bool PrepareNetworkTravelAtStart(InteractionInstance item,ulong sim,ulong id,Sim actor)
        {
            Require(RandomSuppressionDepth==1,"travel preparation must suppress generic interaction RNG");
            if(RecordOrder)Order.Add("travel");if(TravelPrepareAction!=null)TravelPrepareAction(item);
            return TravelPrepareReady&&!item.Cancelled;
        }
        private static SimDescription FindNetworkSim(ulong id)
        { foreach(SimDescription sim in sPlayerSims.Values) if(sim.SimDescriptionId==id) return sim; return null; }
        private static ulong NetworkSimId(SimDescription sim) { return sim.SimDescriptionId; }
        private static bool IsLocalPlayerSim(SimDescription sim)
        { return sim!=null && sim.SimDescriptionId==PlayerNetworkBase+(ulong)sPlayerSlot; }
        private static bool PublishShared(uint kind,ulong sim,ulong id,ulong packed)
        { if(kind==WireLifecycle) SentStatuses.Add((uint)packed);if(kind==RichInteractionCommand)SentCommands.Add(id);if(kind==WireGroupDrained)SentDrained.Add(ActionKey(sim,id));return true; }
        private static bool TryCaptureInteraction(InteractionInstance item,out string payload,out string reason)
        { payload="fixture"; reason="fixture-rejected"; return CaptureAccepted; }
        private static void WriteInteractionPayloadFile(string path,string payload)
        { if(FailWrite) throw new InvalidOperationException("fixture write failure");WrittenPayloads.Add(path+"="+payload); }
        private static string ReadInteractionPayloadFile(string path) { if(FailRead)throw new InvalidOperationException("fixture read failure");return "fixture"; }
        private static ulong WireHash(string payload) { return 1; }
        private static bool ApplyInteractionPayload(ulong sim,ulong id,string payload)
        { ++Applied;if(ThrowApply)throw new InvalidOperationException("fixture reconstruction failure");if(ApplyAction!=null)ApplyAction(sim,id);return ApplyAccepted; }
        private static bool ApplyInteractionPayload(ulong sim,ulong id,string payload,out string rejection)
        { rejection=ApplyAccepted?null:"fixture reconstruction rejected";return ApplyInteractionPayload(sim,id,payload); }
        private static bool WireRideCarTargetUnavailable(string payload) { return false; }
        private static void Require(bool value,string message) { ++Assertions;if(!value) throw new Exception(message); }
        private static Sim Fresh(int slot)
        {
            Sim sim=new Sim(); sim.SimDescription=new SimDescription { CreatedSim=sim,SimDescriptionId=PlayerNetworkBase+(ulong)slot };
            sim.Posture=sim.Standing;
            sim.InteractionQueue=new Sims3.Gameplay.ActorSystems.InteractionQueue();
            sim.InteractionQueue.QueueChanged=delegate { ObserveWireQueue(sim); };
            return sim;
        }
        private static unsafe void Reset(params Sim[] sims)
        {
            sBufferPtr=(byte*)sFailureFixtureBuffer.ToPointer();
            for(int index=0;index<25000;++index) sBufferPtr[index]=0;
            *(uint*)(sBufferPtr+12288)=0x3143504d; *(uint*)(sBufferPtr+12292)=1; *(uint*)(sBufferPtr+12300)=1;
            ResetMultiplayerFailure(); sNetworkWorldReady=true;PlayerNetworkTransportEnabled=false;
            PlayerRecoveryApplied=NetworkClockReadyForCommand=true;sPlayerCheckpointPublishing=false;RecoveryCheckpointRequests=0;FixtureIncarnations.Clear();SentDrained.Clear();WrittenPayloads.Clear();
            sPlayerSelected=sPlayerExported=true;sPendingPlayerImports.Clear();
            Sims3.SimIFace.Simulator.Sleeps=0;Sims3.SimIFace.Simulator.OnSleep=null;
            ResetWireLifecycle(); ResetWireInteractions(); sSentChats.Clear(); Logs.Clear(); SentStatuses.Clear(); sPlayerSims.Clear();
            Inventory.Parents.Clear();
            CaptureAccepted=ApplyAccepted=true; FailWrite=false; Applied=0; sPlayerSlot=1;
            FailRead=ThrowApply=DeferCapture=RecordOrder=false;InventoryReady=SendReady=InventoryPrepareReady=TravelPrepareReady=true;
            InventoryPrepareAction=TravelPrepareAction=null;ApplyAction=null;RandomSuppressionDepth=0;
            Order.Clear();SentCommands.Clear();InventoryPins.Clear();PinCalls.Clear();ReleaseCalls.Clear();ReadyCalls.Clear();PendingTravel.Clear();PendingDecisions.Clear();
            foreach(Sim sim in sims) sPlayerSims.Add((int)(sim.SimDescription.SimDescriptionId-PlayerNetworkBase),sim.SimDescription);
        }
        private static InteractionInstance Item(Sim sim,ulong id,ulong group)
        {
            InteractionInstance item=new InteractionInstance { Id=id,GroupId=group,InstanceActor=sim,Target=sim };
            sim.InteractionQueue.InteractionList.Add(item); return item;
        }
        private static void Track(Sim sim,InteractionInstance item,ulong source)
        {
            BeginWireSimulation(NetworkSimId(sim.SimDescription),source,item.Target);
            AttachWireCallbacks(item,NetworkSimId(sim.SimDescription),source);
            EnableWireTransport(NetworkSimId(sim.SimDescription),source);
            if(IsLocalPlayerSim(sim.SimDescription)) sWireTransmitted[source]=true;
        }
        private static void Finish(InteractionInstance item,bool succeeded)
        {
            item.InstanceActor.InteractionQueue.Remove(item);
            if(succeeded) item.InteractionObjectPair.CallbackOnCompletion(item.InstanceActor);
            else item.InteractionObjectPair.CallbackOnFailure(item.InstanceActor);
        }
        private static bool StartAndRun(InteractionInstance item)
        {
            item.InstanceActor.InteractionQueue.RunningInteraction=item;
            item.InteractionObjectPair.CallbackOnStart(item.InstanceActor);
            item.InstanceActor.ExitReason=ExitReason.None; // EA Queue clears this after the void callback.
            return item.RunInteractionWithoutCleanup();
        }
        private static int Count(uint status) { return SentStatuses.FindAll(delegate(uint item) { return item==status; }).Count; }
        private static void Passes(int count) { for(int i=0;i<count;++i) FlushWireLifecycle(); }

        public static void RunTests()
        {
            Sim owner=Fresh(1); Reset(owner);
            InteractionInstance root=Item(owner,10,10); Track(owner,root,10);
            InteractionInstance child=Item(owner,11,10); child.Flags=InteractionFlags.Continuation;
            owner.InteractionQueue.RunningInteraction=child; ObserveWireQueue(owner); Finish(root,true); Passes(5);
            Require(Count(2)==0 && WirePositionLocked(NetworkSimId(owner.SimDescription)),"root completion must preserve child and lock");
            Finish(child,true); Passes(2); Require(Count(2)==0,"completion must stabilize over several passes");
            Passes(1); Require(Count(2)==1 && !WirePositionLocked(NetworkSimId(owner.SimDescription)),"whole group completes once and unlocks");

            owner=Fresh(1); Reset(owner); root=Item(owner,20,20); CaptureWireAction(owner,root);
            child=Item(owner,21,20); InteractionInstance unrelated=Item(owner,22,22); ObserveWireQueue(owner);
            CaptureWireAction(owner,child);
            Require(sWireOutgoing.Count==1,"UserDirected child without Continuation must not be duplicated");
            owner.InteractionQueue.HoldRunning=true;
            owner.InteractionQueue.CancelInteraction(root.Id,ExitReason.UserCanceled);
            Require(FindWireAction(NetworkSimId(owner.SimDescription),20).Terminal==4,"QueueChanged must notice click before Cleanup");
            Require(child.Cancelled && !unrelated.Cancelled,"cancel only proven group members");
            FlushWireLifecycle(); Require(Count(4)==0,"cancel must wait until command B0 has been transmitted");
            FlushWireInteractions(); FlushWireLifecycle();
            Require(Count(4)==0&&sWireOutgoing.Count==0&&sWireStatuses.Count==0&&!sWireTransmitted.ContainsKey(20),"canceled unsent command and its statuses must be abandoned together");
            Require(HasManualWireActivity(owner),"pending canceled Run must suppress snapshots until group exits");

            owner=Fresh(1); Reset(owner); root=Item(owner,30,30); Track(owner,root,30); child=Item(owner,31,30); ObserveWireQueue(owner);
            root.Cancelled=true; root.CancelledReason=ExitReason.HigherPriorityNext; ObserveWireQueue(owner); Finish(root,false); Passes(5);
            Require(Count(3)==0 && Count(4)==0 && !child.Cancelled,"HigherPriorityNext must not stop valid continuation");
            Finish(child,true); Passes(3); Require(Count(2)==1,"preemption followed by child success completes group");

            owner=Fresh(1); Sim remote=Fresh(2); Reset(owner,remote);
            root=Item(remote,901,901); Track(remote,root,40); child=Item(remote,902,901); ObserveWireQueue(remote);
            Require(StartAndRun(root),"active replica fixture must execute its real start callback and Run before owner completion");
            unrelated=Item(remote,903,903); ReceiveWireLifecycle(NetworkSimId(remote.SimDescription),40,(1UL<<32)|2);
            Require(!root.Cancelled && !child.Cancelled && !unrelated.Cancelled && FindWireAction(NetworkSimId(remote.SimDescription),40).OwnerCompleted,
                "owner completion must remain a hint while the actual replica group still runs");
            Passes(3); Require(Count(4)==0&&FindWireAction(NetworkSimId(remote.SimDescription),40).Terminal==0,"completion hint cannot echo cancellation or stop a live group");
            InteractionInstance late=Item(remote,904,901); ObserveWireQueue(remote);
            Require(!late.Cancelled&&WirePositionLocked(NetworkSimId(remote.SimDescription)),"owner completion hint must allow a proven late continuation and retain its lock");
            Finish(root,true);Finish(child,true);Finish(late,true);Passes(3);
            Require(FindWireAction(NetworkSimId(remote.SimDescription),40).Terminal==2&&!WirePositionLocked(NetworkSimId(remote.SimDescription)),
                "replica completion becomes terminal only after its own group naturally empties");
            ReceiveWireLifecycle(NetworkSimId(remote.SimDescription),40,(1UL<<32)|4);
            Require(FindWireAction(NetworkSimId(remote.SimDescription),40).Terminal==4,"received explicit cancel supersedes completion");

            owner=Fresh(1); remote=Fresh(2); Reset(owner,remote);
            root=Item(remote,1001,1001); Track(remote,root,50);
            InteractionInstance socialB=Item(owner,1002,1002); socialB.LinkedInteractionInstance=root; root.LinkedInteractionInstance=socialB;
            ObserveWireQueue(owner); owner.InteractionQueue.CancelInteraction(socialB.Id,ExitReason.UserCanceled); Passes(1);
            Require(root.Cancelled && Count(4)==1,"local recipient SocialB must cancel original remote command and linked pair");
            Require(FindWireAction(NetworkSimId(remote.SimDescription),50).Terminal==4,"SocialB cancellation must address initiator source ID");

            owner=Fresh(1); Reset(owner); CaptureAccepted=false; root=Item(owner,60,60); CaptureWireAction(owner,root);
            Require(sWireOutgoing.Count==0 && root.Cancelled && FindWireAction(NetworkSimId(owner.SimDescription),60).Terminal==3,
                "unserializable interaction must be cancelled before execution without a network proposal");
            Require(!MultiplayerSessionFailed,"one unsupported interaction must not end the whole multiplayer session");
            Finish(root,true); Passes(4);
            Require(sWireStatuses.Count==0 && !WirePositionLocked(NetworkSimId(owner.SimDescription)),"rejected capture must unlock locally without pending transport status");
            Require(Logs.Exists(delegate(string line) { return line.Contains("rich capture cancelled"); }),"rejected codec outcome must be diagnosed as local cancellation");

            owner=Fresh(1); Reset(owner); root=Item(owner,70,70); CaptureWireAction(owner,root); root.InteractionObjectPair.CallbackOnStart(owner);
            FailWrite=true; FlushWireInteractions(); FlushWireInteractions(); FlushWireInteractions(); Passes(2);
            Require(sWireOutgoing.Count==0 && sWireStatuses.Count==0,"abandoned payload must not leave forever-waiting statuses");
            Require(MultiplayerSessionFailed,"payload IO failure must fail the multiplayer session");
            Finish(root,true); Passes(3); Require(!WirePositionLocked(NetworkSimId(owner.SimDescription)),"abandoned delivery must unlock after actual local completion");

            owner=Fresh(1); remote=Fresh(2); Reset(owner,remote);
            ReceiveWireInteraction(NetworkSimId(remote.SimDescription),80,1);
            ReceiveWireLifecycle(NetworkSimId(remote.SimDescription),80,(1UL<<32)|4); FlushWireInteractions();
            Require(Applied==0,"terminal arriving before pending apply must prevent ghost action");

            owner=Fresh(1); remote=Fresh(2); Reset(owner,remote); root=Item(remote,1101,1101); Track(remote,root,90);
            remote.InteractionQueue.InteractionList.Remove(root); remote.InteractionQueue.RunningInteraction=root;
            ReceiveWireLifecycle(NetworkSimId(remote.SimDescription),90,(1UL<<32)|4);
            Require(root.Cancelled && remote.ExitReason==ExitReason.UserCanceled,"stack-only member must get exact exit reason");

            owner=Fresh(1); remote=Fresh(2); Reset(owner,remote); root=Item(remote,1151,1151); Track(remote,root,95);
            InteractionInstance nested=Item(remote,1152,1152), queuedChild=Item(remote,1153,1151);
            unrelated=Item(remote,1154,1154);
            remote.InteractionQueue.PushRunningInteraction(root);
            remote.InteractionQueue.PushRunningInteraction(nested);
            remote.CurrentInteraction=nested;
            ReceiveWireLifecycle(NetworkSimId(remote.SimDescription),95,(1UL<<32)|4);
            Require(root.Cancelled && nested.Cancelled && queuedChild.Cancelled,
                "cancellation discovers hidden root, unobserved nested run in another group, and queued continuation");
            Require(!unrelated.Cancelled, "a separate queued command must survive compound cancellation");
            Passes(5);
            Require(WirePositionLocked(NetworkSimId(remote.SimDescription)),
                "a hidden running member must hold the claim until the stack unwinds");
            remote.CurrentInteraction=null;
            remote.InteractionQueue.PopRunningInteraction();
            remote.InteractionQueue.PopRunningInteraction();
            Passes(3);
            Require(!WirePositionLocked(NetworkSimId(remote.SimDescription)),
                "compound cancellation releases the claim once the stack has unwound");

            owner=Fresh(1); remote=Fresh(2); Reset(owner,remote); root=Item(remote,1201,1201); Track(remote,root,100);
            StartAndRun(root); remote.InteractionQueue.RunningInteraction=null;
            remote.InteractionQueue.InteractionList.Remove(root); remote.InteractionQueue.TransitionInteraction=root;
            ReceiveWireLifecycle(NetworkSimId(remote.SimDescription),100,(1UL<<32)|2);
            Require(!root.Cancelled && remote.ExitReason==ExitReason.None&&WirePositionLocked(NetworkSimId(remote.SimDescription)),
                "transition-only member must keep running after owner completion hint");
            Finish(root,true);Passes(3);
            Require(FindWireAction(NetworkSimId(remote.SimDescription),100).Terminal==2&&!WirePositionLocked(NetworkSimId(remote.SimDescription)),
                "transition-only member releases after natural completion, never an injected Finished exit");

            owner=Fresh(1); remote=Fresh(2); Reset(owner,remote); root=Item(remote,1301,1301); Track(remote,root,110);
            StartAndRun(root);
            socialB=Item(owner,1302,1302); socialB.LinkedInteractionInstance=root; ObserveWireQueue(owner);
            owner.InteractionQueue.HoldRunning=true;
            ReceiveWireLifecycle(NetworkSimId(remote.SimDescription),110,(2UL<<32)|2);
            owner.InteractionQueue.CancelInteraction(socialB.Id,ExitReason.UserCanceled); Passes(1);
            Require(Count(4)==1 && FindWireAction(NetworkSimId(remote.SimDescription),110).Terminal==4,
                "local participant click must supersede already received completion2");

            owner=Fresh(1); remote=Fresh(2); Reset(owner,remote); root=Item(owner,1401,1401); root.SelectedObjects.Add(remote);
            Track(owner,root,1401); unrelated=Item(remote,1402,1402); ObserveWireQueue(remote);
            Require(WirePositionLocked(NetworkSimId(remote.SimDescription)) && MatchWireMember(remote,unrelated)==null,
                "selected player gets a participation lock, never speculative child attribution");

            owner=Fresh(1); remote=Fresh(2); Reset(owner,remote); root=Item(remote,1501,1501); Track(remote,root,1501);
            InteractionInstance generatedWait=Item(owner,1502,1502); generatedWait.Flags=InteractionFlags.None;
            CaptureWireAction(owner,generatedWait);
            Require(sWireOutgoing.Count==1 && MatchWireMember(owner,generatedWait)!=null,
                "unbound generated action without UserDirected must be proposed as a new server-controlled root");

            owner=Fresh(1); remote=Fresh(2); Reset(owner,remote);
            ReceiveWireInteraction(NetworkSimId(remote.SimDescription),1601,2); FlushWireInteractions();
            Require(MultiplayerSessionFailed && sMultiplayerFailureCode=="REPLAY_PAYLOAD" && Applied==0,
                "checksum mismatch must fail session before replay");

            owner=Fresh(1); remote=Fresh(2); Reset(owner,remote); ApplyAccepted=false;
            ReceiveWireInteraction(NetworkSimId(remote.SimDescription),1701,1); FlushWireInteractions();
            Require(MultiplayerSessionFailed && sMultiplayerFailureCode=="REPLAY_RECONSTRUCTION" && Applied==1,
                "factory/queue replay rejection must fail session");

            owner=Fresh(1); Reset(owner);
            for(ulong index=0;index<129;++index) ReceiveWireInteraction(PlayerNetworkBase+2,1801+index,1);
            Require(MultiplayerSessionFailed && sMultiplayerFailureCode=="REPLAY_QUEUE_FULL","incoming overflow must fail session instead of discarding command");

            owner=Fresh(1); Reset(owner);
            for(ulong index=0;index<64;++index) sWireOutgoing.Enqueue(new PendingWireAction { SimId=NetworkSimId(owner.SimDescription),SourceId=1901+index,Payload="fixture" });
            root=Item(owner,2001,2001); CaptureWireAction(owner,root);
            Require(MultiplayerSessionFailed && sMultiplayerFailureCode=="CAPTURE_QUEUE_FULL","outgoing overflow must fail session instead of skipping manual command");

            owner=Fresh(1); Reset(owner); ReceiveWireInteraction(PlayerNetworkBase+2,2101,1); FlushWireInteractions();
            Require(!MultiplayerSessionFailed && sWireIncoming.Count==1 && Applied==0,"peer not spawned yet must remain pending without fatal");
            remote=Fresh(2); sPlayerSims.Add(2,remote.SimDescription); FlushWireInteractions();
            Require(!MultiplayerSessionFailed && Applied==1,"pending command must replay after peer import");

            owner=Fresh(1); Reset(owner); root=Item(owner,2201,2201); Track(owner,root,2201); Finish(root,false); Passes(3);
            Require(!MultiplayerSessionFailed && Count(3)==1,"ordinary interaction Run=false/route failure must remain lifecycle3, never fatal");

            // 21. EA clears exit reasons after CallbackOnStart, so only its
            // StandardEntryCalled guard can prevent a cancelled pre-start Run.
            owner=Fresh(1); Reset(owner); root=Item(owner,2301,2301);
            InteractionObjectPair original=root.InteractionObjectPair;Track(owner,root,2301);
            root.Cancelled=true;root.CancelledReason=ExitReason.UserCanceled;RecordOrder=true;
            Require(!StartAndRun(root),"pre-start cancellation must abort actual EA-style Run entry");
            Require(root.StandardExits==1&&root.RunCalls==0&&original.Starts==0&&Order.Count==0&&!MultiplayerSessionFailed,
                "pre-start cancellation must preserve ordinary cancellation, skip preparation/original callback/body and avoid fatal");
            root.InteractionObjectPair.CallbackOnStart(owner);
            Require(root.StandardExits==1,"aborted start must not repeat StandardExit when entry guard is already set");

            // 22. A yielding inventory preparation can observe a user cancel.
            owner=Fresh(1); Reset(owner);root=Item(owner,2401,2401);original=root.InteractionObjectPair;Track(owner,root,2401);RecordOrder=true;
            InventoryPrepareAction=delegate(InteractionInstance current) { current.Cancelled=true;current.CancelledReason=ExitReason.UserCanceled; };
            Require(!StartAndRun(root)&&root.RunCalls==0&&original.Starts==0&&String.Join(",",Order.ToArray())=="baseline",
                "cancel during inventory preparation must skip travel and Original.Start");
            Require(root.StandardExits==1&&RandomSuppressionDepth==0&&!MultiplayerSessionFailed,"cancelled yielding preparation must dispose RNG suppression and set entry guard without fatal");

            // 23. A false preparation has the same entry guard even without a click.
            owner=Fresh(1); Reset(owner);root=Item(owner,2501,2501);original=root.InteractionObjectPair;Track(owner,root,2501);
            InventoryPrepareReady=false;
            Require(!StartAndRun(root)&&root.StandardExits==1&&root.RunCalls==0&&original.Starts==0,"inventory false must not fall through a void callback into Run");

            // 24. Unexpected preparation exceptions are visible failures and
            // still cannot invoke the original start/body after recovery.
            owner=Fresh(1); Reset(owner);root=Item(owner,2601,2601);original=root.InteractionObjectPair;Track(owner,root,2601);RecordOrder=true;
            InventoryPrepareAction=delegate { throw new InvalidOperationException("fixture preparation failure"); };
            Require(!StartAndRun(root)&&MultiplayerSessionFailed&&sMultiplayerFailureCode=="INTERACTION_START_PREPARE",
                "prepare exception must fail the session visibly");
            Require(root.StandardExits==1&&original.Starts==0&&root.RunCalls==0&&RandomSuppressionDepth==0&&String.Join(",",Order.ToArray())=="baseline",
                "prepare exception must unwind suppression and stop the original entry path");

            // 25. Travel can also cancel/fail after the inventory baseline.
            owner=Fresh(1); Reset(owner);root=Item(owner,2701,2701);original=root.InteractionObjectPair;Track(owner,root,2701);RecordOrder=true;
            TravelPrepareAction=delegate(InteractionInstance current) { current.Cancelled=true; };TravelPrepareReady=false;
            Require(!StartAndRun(root)&&root.StandardExits==1&&original.Starts==0&&root.RunCalls==0&&String.Join(",",Order.ToArray())=="baseline,travel",
                "travel false/cancel must abort before original start and body");

            // 26. Completed2 may precede B0 and an A6-deferred replay. Its
            // receipt alone must never create a phantom position/inventory lock.
            owner=Fresh(1);remote=Fresh(2);Reset(owner,remote);ulong remoteId=NetworkSimId(remote.SimDescription);
            ReceiveWireLifecycle(remoteId,2801,(2UL<<32)|2);
            Require(FindWireAction(remoteId,2801).OwnerCompleted&&!IsWireActionStopped(remoteId,2801)&&!WirePositionLocked(remoteId),
                "early owner completion is a hint and must not lock or hard-stop an unadmitted replay");
            InteractionInstance replay=null;Sim replayActor=remote;
            ApplyAction=delegate(ulong sim,ulong source)
            {
                replay=new InteractionInstance { Id=92801,GroupId=92801,InstanceActor=replayActor,Target=replayActor };
                BeginWireSimulation(sim,source,replayActor);AttachWireCallbacks(replay,sim,source);
                sWireRemoteActions[ActionKey(sim,source)]=replay;PendingTravel.Add(ActionKey(sim,source));
            };
            ReceiveWireInteraction(remoteId,2801,1);FlushWireInteractions();Passes(8);
            Require(Applied==1&&HasPendingNetworkTravel(remoteId,2801)&&WirePositionLocked(remoteId)&&!FindWireAction(remoteId,2801).Released,
                "pending travel must retain the admitted group lock despite empty local queue");
            Require(FindWireAction(remoteId,2801).Terminal==0&&!replay.Cancelled,"completion hint cannot kill an A6-pending original interaction");
            PendingTravel.Remove(ActionKey(remoteId,2801));remote.InteractionQueue.InteractionList.Add(replay);
            Require(StartAndRun(replay)&&replay.RunCalls==1,"early owner success must permit one real replay Run");
            Finish(replay,true);Passes(3);
            Require(FindWireAction(remoteId,2801).Terminal==2&&!WirePositionLocked(remoteId)&&Count(4)==0,
                "completed hinted replay must release the group without a synthetic user cancellation");

            // 27. Completion can arrive while the actual replica Run has only
            // just started. It must not abort movement or its continuations.
            owner=Fresh(1);remote=Fresh(2);Reset(owner,remote);root=Item(remote,2901,2901);Track(remote,root,2901);StartAndRun(root);
            ReceiveWireLifecycle(NetworkSimId(remote.SimDescription),2901,(2UL<<32)|2);
            Require(root.RunCalls==1&&!root.Cancelled&&root.CancelledReason==ExitReason.None&&FindWireAction(NetworkSimId(remote.SimDescription),2901).Terminal==0,
                "owner success after actual start must not stop a replica before its own Run can move");
            late=Item(remote,2902,2901);ObserveWireQueue(remote);
            Require(!late.Cancelled&&WirePositionLocked(NetworkSimId(remote.SimDescription)),"success hint must preserve a later continuation and lock");
            Finish(root,true);Passes(5);
            Require(FindWireAction(NetworkSimId(remote.SimDescription),2901).Terminal==0&&WirePositionLocked(NetworkSimId(remote.SimDescription)),
                "local root completion must keep an owner-completed group alive while its continuation runs");
            Finish(late,true);Passes(2);
            Require(FindWireAction(NetworkSimId(remote.SimDescription),2901).Terminal==0,"replica completion must still stabilize for three empty passes");
            Passes(1);
            Require(FindWireAction(NetworkSimId(remote.SimDescription),2901).Terminal==2&&!WirePositionLocked(NetworkSimId(remote.SimDescription)),
                "owner-completed replica group must terminalize and unlock after natural local completion");
            late=Item(remote,2903,2901);ObserveWireQueue(remote);
            Require(FindWireAction(NetworkSimId(remote.SimDescription),2901).Terminal==0&&FindWireAction(NetworkSimId(remote.SimDescription),2901).OwnerCompleted&&WirePositionLocked(NetworkSimId(remote.SimDescription))&&!late.Cancelled,
                "a proven continuation after natural empty must reopen only the local group while retaining the owner's completion hint");
            Require(StartAndRun(late)&&late.RunCalls==1,"late continuation must execute its real Run after the group had already emptied");
            Finish(late,true);Passes(3);
            Require(FindWireAction(NetworkSimId(remote.SimDescription),2901).Terminal==2&&!WirePositionLocked(NetworkSimId(remote.SimDescription)),
                "the late continuation must finish naturally and release its reacquired group lock");
            Reset(owner,remote);root=Item(remote,2911,2911);Track(remote,root,2911);StartAndRun(root);
            ReceiveWireLifecycle(NetworkSimId(remote.SimDescription),2911,(2UL<<32)|2);
            ReceiveWireLifecycle(NetworkSimId(remote.SimDescription),2911,(2UL<<32)|4);
            Require(root.Cancelled&&root.CancelledReason==ExitReason.UserCanceled&&FindWireAction(NetworkSimId(remote.SimDescription),2911).Terminal==4,
                "explicit cancellation after owner completion hint must still interrupt the live replica immediately");

            // 28. Terminal2 cannot overtake pending RNG decisions. Explicit
            // cancel4 still propagates immediately while that publication waits.
            owner=Fresh(1);Reset(owner);root=Item(owner,3001,3001);Track(owner,root,3001);StartAndRun(root);
            PendingDecisions.Add(ActionKey(NetworkSimId(owner.SimDescription),3001));Finish(root,true);Passes(5);
            Require(Count(2)==0&&sWireStatuses.Exists(delegate(WireStatus state) { return state.Status==2; }),"pending RNG must hold terminal2 publication");
            // Model a start receipt still awaiting a native-ring publication
            // retry when the explicit cancellation supersedes this command.
            int startsBeforeCancel=Count(1);
            sWireStatuses.Add(new WireStatus { Sim=NetworkSimId(owner.SimDescription),Id=3001,Status=1 });
            NotifyWireLifecycle(NetworkSimId(owner.SimDescription),3001,4,owner);FlushWireLifecycle();
            Require(Count(4)==1&&Count(2)==0&&Count(1)==startsBeforeCancel,"RNG terminal2 gate must never hold explicit cancel4 or publish an obsolete start1");
            Require(!sWireStatuses.Exists(delegate(WireStatus state) { return state.Sim==NetworkSimId(owner.SimDescription)&&state.Id==3001&&state.Status<=2; }),
                "cancel4 must purge obsolete start/completion statuses before the RNG publication gate");
            int startsBeforeRngDrain=Count(1);
            PendingDecisions.Remove(ActionKey(NetworkSimId(owner.SimDescription),3001));Passes(4);
            Require(Count(4)==1&&Count(2)==0&&Count(1)==startsBeforeRngDrain&&sWireStatuses.Count==0,
                "draining pending RNG after cancel4 must never publish or retain obsolete lifecycle1/2");

            // 29. A cancelled unsent head cannot block the following command,
            // even when inventory readiness would hold the head indefinitely.
            owner=Fresh(1);Reset(owner);root=Item(owner,3101,3101);child=Item(owner,3102,3102);
            CaptureWireAction(owner,root);CaptureWireAction(owner,child);SendReady=false;root.Cancelled=true;root.CancelledReason=ExitReason.UserCanceled;
            FlushWireInteractions();Require(sWireOutgoing.Count==1&&SentCommands.Count==0&&!MultiplayerSessionFailed,"cancelled head must purge before inventory send gate");
            SendReady=true;FlushWireInteractions();
            Require(SentCommands.Count==1&&SentCommands[0]==3102&&sWireOutgoing.Count==0&&!sWireTransmitted.ContainsKey(3101),
                "second B0 must progress after cancelled head without a ghost first command");

            // 30. A live source B0 must wait for its inventory publication gate.
            owner=Fresh(1);Reset(owner);root=Item(owner,3201,3201);CaptureWireAction(owner,root);SendReady=false;
            FlushWireInteractions();Require(SentCommands.Count==0&&sWireOutgoing.Count==1,"live command must wait inventory source gate");
            SendReady=true;FlushWireInteractions();FlushWireInteractions();
            Require(SentCommands.Count==1&&sWireTransmitted.ContainsKey(3201),"ready inventory must release B0 once");

            // 31. Receive pins the exact command before queue admission and
            // retains that pin until the requested baseline is actually ready.
            owner=Fresh(1);remote=Fresh(2);Reset(owner,remote);remoteId=NetworkSimId(remote.SimDescription);InventoryReady=false;
            ReceiveWireInteraction(remoteId,3301,1);ReceiveWireInteraction(remoteId,3301,1);
            Require(PinCalls.Count==1&&InventoryPins.Contains(ActionKey(remoteId,3301)),"duplicate pending B0 must pin only once");
            FlushWireInteractions();Require(Applied==0&&ReleaseCalls.Count==0&&ReadyCalls.Count==1&&ReadyCalls[0]==ActionKey(remoteId,3301),
                "baseline readiness must be command scoped and retain pin while waiting");
            InventoryReady=true;FlushWireInteractions();
            Require(Applied==1&&ReleaseCalls.Count==1&&InventoryPins.Count==0,"successful replay must release pin in finally");

            // 32. Terminal skip and local echo return paths both release pins.
            owner=Fresh(1);remote=Fresh(2);Reset(owner,remote);remoteId=NetworkSimId(remote.SimDescription);
            ReceiveWireInteraction(remoteId,3401,1);ReceiveWireLifecycle(remoteId,3401,(2UL<<32)|4);FlushWireInteractions();
            Require(Applied==0&&ReadyCalls.Count==0&&InventoryPins.Count==0&&ReleaseCalls.Count==1&&!WirePositionLocked(remoteId),
                "hard-stop before admission must release inventory pin without readiness/read/apply or phantom lock");
            Reset(owner,remote);ReceiveWireInteraction(NetworkSimId(owner.SimDescription),3402,1);FlushWireInteractions();
            Require(Applied==0&&InventoryPins.Count==0&&ReleaseCalls.Count==1&&!MultiplayerSessionFailed,"local command echo must release pin through finally");

            // 33. Every read/checksum/factory/queue failure releases its pin.
            for(int failureMode=0;failureMode<4;++failureMode)
            {
                owner=Fresh(1);remote=Fresh(2);Reset(owner,remote);remoteId=NetworkSimId(remote.SimDescription);
                FailRead=failureMode==1;ThrowApply=failureMode==2;ApplyAccepted=failureMode!=3;
                ReceiveWireInteraction(remoteId,3501+(ulong)failureMode,failureMode==0?2UL:1UL);FlushWireInteractions();
                Require(MultiplayerSessionFailed&&ReleaseCalls.Count==1&&InventoryPins.Count==0,"replay failure mode "+failureMode+" must release its pin exactly once");
            }

            // 34. Dynamic wrappers can defer serialization until their picker
            // result exists while remaining tracked by the same root command.
            owner=Fresh(1);Reset(owner);root=Item(owner,3601,3601);DeferCapture=true;CaptureWireAction(owner,root);
            Require(sWireOutgoing.Count==0&&MatchWireMember(owner,root)!=null&&!MultiplayerSessionFailed,"deferred picker wrapper must remain tracked without premature serialization");
            DeferCapture=false;CaptureWireAction(owner,root);
            Require(sWireOutgoing.Count==1&&sWirePositionLocks[NetworkSimId(owner.SimDescription)]==1,"resolved picker command must capture once without duplicate locks");

            // 35. Preparation order is observable through production Recorder
            // and Pair methods, including scoped RNG suppression boundaries.
            owner=Fresh(1);Reset(owner);root=Item(owner,3701,3701);original=root.InteractionObjectPair;Track(owner,root,3701);RecordOrder=true;
            Sim startingActor=owner;
            original.StartAction=delegate
            {
                Require(RandomSuppressionDepth==0&&!FindWireAction(NetworkSimId(startingActor.SimDescription),3701).Started,
                    "original start callback must run outside preparation suppression and before Recorder.Started");Order.Add("original");
            };
            Require(StartAndRun(root),"successful prepared start must reach original Run");
            Require(String.Join(",",Order.ToArray())=="baseline,travel,original,recorder"&&original.Starts==1&&root.RunCalls==1&&root.StandardExits==0,
                "start order must be inventory baseline then travel then original callback then lifecycle recorder");
            Require(FindWireAction(NetworkSimId(owner.SimDescription),3701).Started&&RandomSuppressionDepth==0,"successful start must record lifecycle and leave no RNG suppression leak");

            // 36. A replica can lose a member with UserCanceled even when the
            // click did not originate from this player's selected actor. That
            // is shared failure3, never a local-only disappearance or click4.
            owner=Fresh(1);remote=Fresh(2);Reset(owner,remote);
            root=Item(remote,3801,3801);Track(remote,root,3801);StartAndRun(root);
            child=Item(remote,3802,3801);child.Flags=InteractionFlags.Continuation;
            unrelated=Item(remote,3803,3803);ObserveWireQueue(remote);
            remote.InteractionQueue.HoldRunning=true;
            remote.InteractionQueue.CancelInteraction(root.Id,ExitReason.UserCanceled);
            Require(FindWireAction(NetworkSimId(remote.SimDescription),3801).Terminal==3&&child.Cancelled&&!unrelated.Cancelled,
                "replica UserCanceled must immediately stop only its shared group with failure3");
            FlushWireLifecycle();
            Require(Count(3)==1&&Count(4)==0&&!MultiplayerSessionFailed,"replica cancellation must publish failure3 before group queue cleanup without fatal");
            Reset(owner,remote);root=Item(remote,3811,3811);Track(remote,root,3811);child=Item(remote,3812,3811);ObserveWireQueue(remote);
            root.Cancelled=true;root.CancelledReason=ExitReason.UserCanceled;Finish(root,false);FlushWireLifecycle();
            Require(FindWireAction(NetworkSimId(remote.SimDescription),3811).Terminal==3&&child.Cancelled&&Count(3)==1&&Count(4)==0,
                "replica UserCanceled seen only by failure callback must also stop group and report failure3");

            // 37. Run/route failure in any replica must stop a still-running
            // continuation immediately. HigherPriorityNext is a normal handoff.
            owner=Fresh(1);remote=Fresh(2);Reset(owner,remote);
            root=Item(remote,3901,3901);Track(remote,root,3901);child=Item(remote,3902,3901);
            unrelated=Item(remote,3903,3903);ObserveWireQueue(remote);remote.InteractionQueue.HoldRunning=true;
            Finish(root,false);
            Require(FindWireAction(NetworkSimId(remote.SimDescription),3901).Terminal==3&&child.Cancelled&&!unrelated.Cancelled,
                "ordinary replica callback failure must stop live group before empty-pass stabilization");
            FlushWireLifecycle();Require(Count(3)==1&&!MultiplayerSessionFailed,"ordinary replica failure must fan out immediately without killing session");
            Reset(owner,remote);root=Item(remote,3911,3911);Track(remote,root,3911);child=Item(remote,3912,3911);ObserveWireQueue(remote);
            root.Cancelled=true;root.CancelledReason=ExitReason.HigherPriorityNext;Finish(root,false);FlushWireLifecycle();
            Require(FindWireAction(NetworkSimId(remote.SimDescription),3911).Terminal==0&&!child.Cancelled&&Count(3)==0&&Count(4)==0,
                "replica HigherPriorityNext handoff must preserve live continuation and never emit failure/cancel");

            // 38. A late genuine failure can override success2 in both local
            // publication and remote receipt; ordinary Finished cleanup is not
            // a genuine Run failure and must not manufacture failure3.
            owner=Fresh(1);remote=Fresh(2);Reset(owner,remote);root=Item(remote,4001,4001);Track(remote,root,4001);StartAndRun(root);
            remote.InteractionQueue.HoldRunning=true;
            ReceiveWireLifecycle(NetworkSimId(remote.SimDescription),4001,(2UL<<32)|2);
            Require(!root.Cancelled&&FindWireAction(NetworkSimId(remote.SimDescription),4001).Terminal==0,"owner success hint must leave active replica callback state untouched");
            root.Cancelled=true;root.CancelledReason=ExitReason.Finished;Finish(root,false);Passes(3);
            Require(FindWireAction(NetworkSimId(remote.SimDescription),4001).Terminal==2&&Count(3)==0,
                "natural Finished cleanup after owner hint must finish locally without manufacturing failure3");
            late=Item(remote,4002,4001);AttachWireCallbacks(late,NetworkSimId(remote.SimDescription),4001);
            Finish(late,false);FlushWireLifecycle();
            Require(FindWireAction(NetworkSimId(remote.SimDescription),4001).Terminal==3&&Count(3)==1,
                "a genuine callback failure in a newly registered member after success2 must override success and publish failure3");
            Reset(owner,remote);root=Item(owner,4011,4011);Track(owner,root,4011);StartAndRun(root);
            NotifyWireLifecycle(NetworkSimId(owner.SimDescription),4011,2,owner);
            ReceiveWireLifecycle(NetworkSimId(owner.SimDescription),4011,(2UL<<32)|3);
            Require(FindWireAction(NetworkSimId(owner.SimDescription),4011).Terminal==3&&root.CancelledReason==ExitReason.CanceledByScript,
                "received replica failure3 after local success2 must stop the original with script cancellation");
            Reset(owner,remote);root=Item(remote,4021,4021);Track(remote,root,4021);StartAndRun(root);
            child=Item(remote,4022,4021);ObserveWireQueue(remote);ReceiveWireLifecycle(NetworkSimId(remote.SimDescription),4021,(2UL<<32)|2);
            Finish(root,false);FlushWireLifecycle();
            Require(FindWireAction(NetworkSimId(remote.SimDescription),4021).Terminal==3&&child.Cancelled&&Count(3)==1,
                "real callback failure after owner completion hint must still interrupt the unfinished replica group immediately");

            // 39. Actor2 can operate on an item in player1's inventory. The
            // current owner is a participant even after Run takes the item out.
            owner=Fresh(1);remote=Fresh(2);Sim third=Fresh(3);Reset(owner,remote,third);
            IGameObject carried=new StoredObject();Inventory holder=new Inventory { Owner=owner };
            Inventory.Parents[carried]=holder;
            root=Item(remote,4101,4101);root.Target=carried;Track(remote,root,4101);
            ulong ownerId=NetworkSimId(owner.SimDescription);remoteId=NetworkSimId(remote.SimDescription);
            Require(FindWireAction(remoteId,4101).Participants.Contains(ownerId)&&FindWireAction(remoteId,4101).Participants.Contains(remoteId)&&FindWireAction(remoteId,4101).Participants.Count==2,
                "an inventory target must add its current Sim owner to the actor's participant set");
            Require(WirePositionLocked(ownerId)&&WirePositionLocked(remoteId)&&!WirePositionLocked(NetworkSimId(third.SimDescription)),
                "inventory target locks only actor and item owner, never an unrelated player");
            Require(StartAndRun(root),"inventory target fixture must enter actual callback/Run path");
            Inventory.Parents.Remove(carried);ObserveWireQueue(remote);
            Require(FindWireAction(remoteId,4101).Participants.Contains(ownerId)&&WirePositionLocked(ownerId)&&WirePositionLocked(remoteId),
                "removing an item from inventory during Run must retain its former owner's participation lock");
            ReceiveWireLifecycle(remoteId,4101,(2UL<<32)|2);Finish(root,true);Passes(2);
            Require(WirePositionLocked(ownerId)&&WirePositionLocked(remoteId),"both inventory participants remain locked throughout empty-pass stabilization");
            Passes(1);
            Require(FindWireAction(remoteId,4101).Terminal==2&&!WirePositionLocked(ownerId)&&!WirePositionLocked(remoteId),
                "natural completion releases actor and inventory owner's locks together");

            // 40. A selected item may live inside a container which itself is
            // carried by another Sim. Follow actual parent inventories to Sim1.
            owner=Fresh(1);remote=Fresh(2);third=Fresh(3);Reset(owner,remote,third);
            IGameObject container=new StoredObject(),selectedItem=new StoredObject();
            Inventory.Parents[container]=new Inventory { Owner=owner };
            Inventory.Parents[selectedItem]=new Inventory { Owner=container };
            root=Item(remote,4201,4201);root.SelectedObjects.Add(selectedItem);root.SelectedObjects.Add("non-object parameter");Track(remote,root,4201);
            ownerId=NetworkSimId(owner.SimDescription);remoteId=NetworkSimId(remote.SimDescription);
            Require(FindWireAction(remoteId,4201).Participants.Count==2&&FindWireAction(remoteId,4201).Participants.Contains(ownerId),
                "selected nested inventory item must resolve the enclosing container's actual Sim owner");
            Require(WirePositionLocked(ownerId)&&WirePositionLocked(remoteId)&&!WirePositionLocked(NetworkSimId(third.SimDescription)),
                "selected nested item must lock owner1 and actor2 without globally serializing player3");
            Inventory.Parents.Remove(selectedItem);ObserveWireQueue(remote);
            Require(WirePositionLocked(ownerId)&&FindWireAction(remoteId,4201).Participants.Count==2,
                "selected item leaving its nested container must not discard its recorded owner's lock");
            ReceiveWireLifecycle(remoteId,4201,(2UL<<32)|2);Finish(root,true);Passes(3);
            Require(!WirePositionLocked(ownerId)&&!WirePositionLocked(remoteId)&&FindWireAction(remoteId,4201).Terminal==2,
                "nested inventory participation releases cleanly only at completed group lifetime");

            // Network commands are proposals until the server echoes the exact
            // admitted B0. Source confirmation must never create a second Run.
            owner=Fresh(1);Reset(owner);PlayerNetworkTransportEnabled=true;
            root=Item(owner,4301,4301);CaptureWireAction(owner,root);FlushWireInteractions();
            Require(sWireTransmitted.ContainsKey(4301)&&!WireCommandReadyToStart(4301),"enqueueing B0 cannot release source Run before server admission");
            ReceiveWireInteraction(NetworkSimId(owner.SimDescription),4301,1);
            Require(WireCommandReadyToStart(4301)&&sWireIncoming.Count==0&&PinCalls.Count==0&&Applied==0,"own committed B0 releases original without pinning or reconstructing replay");
            ReceiveWireInteraction(NetworkSimId(owner.SimDescription),4301,1);
            Require(!MultiplayerSessionFailed&&sWireCommitted.Count==1,"identical server commit is idempotent");
            ReceiveWireInteraction(NetworkSimId(owner.SimDescription),4301,2);
            Require(MultiplayerSessionFailed,"server cannot confirm different captured payload");
            owner=Fresh(1);Reset(owner);PlayerNetworkTransportEnabled=true;
            ReceiveWireInteraction(NetworkSimId(owner.SimDescription),4399,1);
            Require(MultiplayerSessionFailed&&!WireCommandReadyToStart(4399),"unknown source command cannot be admitted by a stray server echo");
            owner=Fresh(1);Reset(owner);sWireTransmitted[4401]=true;
            Require(WireCommandReadyToStart(4401),"legacy fixture keeps previous transmission gate");

            // A fast-loading client cannot execute while a peer package is
            // still missing. The real bootstrap predicate and preparation are
            // extracted unchanged; only cooperative scheduling is a fixture.
            owner=Fresh(1);Reset(owner);PlayerNetworkTransportEnabled=true;sPendingPlayerImports[2]=true;
            root=Item(owner,4501,4501);original=root.InteractionObjectPair;Track(owner,root,4501);RecordOrder=true;
            InteractionInstance waiting=root;InteractionObjectPair waitingOriginal=original;
            Sims3.SimIFace.Simulator.OnSleep=delegate
            {
                Require(Order.Count==0&&waiting.RunCalls==0&&waitingOriginal.Starts==0,"bootstrap wait must precede inventory/travel/original start and Run");
                if(Sims3.SimIFace.Simulator.Sleeps==3)sPendingPlayerImports.Remove(2);
            };
            Require(StartAndRun(root)&&Sims3.SimIFace.Simulator.Sleeps==3&&root.RunCalls==1&&original.Starts==1,"source resumes one original Run after peer bootstrap becomes complete");
            Require(Order.Count>=2&&Order[0]=="baseline"&&Order[1]=="travel","successful bootstrap guard preserves inventory and travel preparation order");

            owner=Fresh(1);Reset(owner);PlayerNetworkTransportEnabled=true;sPendingPlayerImports[2]=true;
            root=Item(owner,4502,4502);original=root.InteractionObjectPair;Track(owner,root,4502);RecordOrder=true;waiting=root;
            Sims3.SimIFace.Simulator.OnSleep=delegate { waiting.Cancelled=true; };
            Require(!StartAndRun(root)&&root.RunCalls==0&&original.Starts==0&&Order.Count==0&&root.StandardExits==1,"cancel during bootstrap wait must abort before any baseline or Run");

            owner=Fresh(1);remote=Fresh(2);Reset(owner,remote);PlayerNetworkTransportEnabled=true;sPendingPlayerImports[2]=true;
            root=Item(remote,4503,4503);original=root.InteractionObjectPair;Track(remote,root,4503);RecordOrder=true;
            Sims3.SimIFace.Simulator.OnSleep=delegate { sPendingPlayerImports.Remove(2); };
            Require(StartAndRun(root)&&Sims3.SimIFace.Simulator.Sleeps==1&&original.Starts==1,"replica also waits until local bootstrap completes");

            owner=Fresh(1);Reset(owner);PlayerNetworkTransportEnabled=true;sPendingPlayerImports[2]=true;
            root=Item(owner,4504,4504);original=root.InteractionObjectPair;Track(owner,root,4504);RecordOrder=true;
            Sims3.SimIFace.Simulator.OnSleep=delegate { sNetworkWorldReady=false; };
            Require(!StartAndRun(root)&&root.RunCalls==0&&original.Starts==0&&Order.Count==0,"world teardown during bootstrap wait cannot release a stale command");

            // Server root identities are opaque across reconnects even though
            // EA reuses small local interaction IDs in a fresh GameVM.
            owner=Fresh(1);Reset(owner);PlayerNetworkTransportEnabled=true;FixtureIncarnations[1]=2;
            root=Item(owner,4601,4601);ulong opaque=(2UL<<32)|4601;
            Require(WireInteractionSourceId(root)==opaque,"wire source must combine server incarnation and EA local ID");
            CaptureWireAction(owner,root);FlushWireInteractions();
            Require(sWireLocalActions.ContainsKey(opaque)&&sWireTransmitted.ContainsKey(opaque)&&!sWireLocalActions.ContainsKey(4601),"source dictionaries must use compound identity");
            Require(WrittenPayloads.Count==2&&WrittenPayloads[1].Contains(".claims=")&&WrittenPayloads[1].Contains("TS3CLAIM1"),"claims must be uploaded after wire content and before B0");
            ReceiveWireInteraction(NetworkSimId(owner.SimDescription),(1UL<<32)|4601,1);
            Require(!MultiplayerSessionFailed&&sWireCommitted.Count==0&&PinCalls.Count==0,"old incarnation echo must be ignored before replay pinning");
            ReceiveWireInteraction(NetworkSimId(owner.SimDescription),opaque,1);
            Require(sWireCommitted.ContainsKey(opaque)&&sWireIncoming.Count==0&&Applied==0,"current incarnation echo releases only the original");
            ReceiveWireLifecycle(NetworkSimId(owner.SimDescription),opaque,3);
            Require(!StartAndRun(root)&&!MultiplayerSessionFailed&&root.RunCalls==0,"server conflict failure stops only the proposed action without session fatal");

            owner=Fresh(1);remote=Fresh(2);Reset(owner,remote);PlayerNetworkTransportEnabled=true;FixtureIncarnations[2]=1;
            ulong remoteSource=(1UL<<32)|4701;remoteId=NetworkSimId(remote.SimDescription);
            root=Item(remote,4701,4701);Track(remote,root,remoteSource);FindWireAction(remoteId,remoteSource).ServerAdmitted=true;
            Require(StartAndRun(root),"admitted replica begins original member");
            ReceiveWireLifecycle(remoteId,remoteSource,(2UL<<32)|2);Passes(4);
            Require(SentDrained.Count==0,"owner completion hint may not acknowledge a still-running replica as drained");
            Finish(root,true);Passes(2);Require(SentDrained.Count==0,"local drain receipt must respect empty-pass stabilization");
            Passes(1);Require(SentDrained.Count==1&&FindWireAction(remoteId,remoteSource).Released,"drain receipt follows local cleanup and lock release");
            Passes(4);Require(SentDrained.Count==1,"repeated empty polls cannot duplicate drain receipt");
            // A forced cancellation can remove the queue member before its
            // yielding vehicle exit finishes. The server must keep the claim.
            owner=Fresh(1);remote=Fresh(2);Reset(owner,remote);PlayerNetworkTransportEnabled=true;
            remoteId=NetworkSimId(remote.SimDescription);remoteSource=4704;
            root=Item(remote,4704,4704);Track(remote,root,remoteSource);
            WireAction driveExit=FindWireAction(remoteId,remoteSource);
            driveExit.ServerAdmitted=true;driveExit.DriveExitPending=true;
            Finish(root,false);Passes(6);
            Require(SentDrained.Count==0&&!driveExit.Released&&WirePositionLocked(remoteId),
                "pending GetOut retains the claim and suppresses DRAIN after queue removal");
            driveExit.DriveExitPending=false;Passes(2);
            Require(SentDrained.Count==0,"completed GetOut still respects empty-pass stabilization");
            Passes(1);
            Require(SentDrained.Count==1&&driveExit.Released&&!WirePositionLocked(remoteId),
                "finished GetOut releases the claim and publishes exactly one DRAIN");
            Passes(3);Require(SentDrained.Count==1,"finished GetOut does not publish duplicate DRAIN");

            owner=Fresh(1);remote=Fresh(2);Reset(owner,remote);PlayerNetworkTransportEnabled=true;FixtureIncarnations[2]=1;
            remoteSource=(1UL<<32)|4701;remoteId=NetworkSimId(remote.SimDescription);
            root=Item(remote,4701,4701);Track(remote,root,remoteSource);FindWireAction(remoteId,remoteSource).ServerAdmitted=true;
            Require(StartAndRun(root),"admitted replica restarts for finality checks");
            ReceiveWireLifecycle(remoteId,remoteSource,(2UL<<32)|2);Finish(root,true);Passes(3);
            child=Item(remote,4702,4701);child.Flags=InteractionFlags.Continuation;ObserveWireQueue(remote);
            Require(StartAndRun(child)&&!child.Cancelled,"owner hint alone still permits proven native continuations before server finality");
            ReceiveServerActionFinalized(remoteId,remoteSource,88);
            Require(FindWireAction(remoteId,remoteSource).ServerFinalized&&child.Cancelled&&RecoveryCheckpointRequests==1,"server finality stops a late member and requests an idle checkpoint");
            InteractionInstance finalizedChild=Item(remote,4703,4701);finalizedChild.Flags=InteractionFlags.Continuation;ObserveWireQueue(remote);
            Require(finalizedChild.Cancelled&&!StartAndRun(finalizedChild)&&finalizedChild.RunCalls==0,"a root finalized by the server cannot reopen or execute a stale child");
            ReceiveServerActionFinalized(remoteId,remoteSource,88);
            Require(RecoveryCheckpointRequests==1&&!MultiplayerSessionFailed,"duplicate finality is idempotent and never fatal");

            // Clock alignment can run while every mod action is waiting before
            // Original.CallbackOnStart; it cannot move an active EA simulation.
            owner=Fresh(1);Reset(owner);root=Item(owner,4801,4801);Track(owner,root,4801);
            Require(NetworkClockCanRebasePlayers(),"standing pending network prelude must not deadlock initial clock alignment");
            owner.CurrentInteraction=root;Require(NetworkClockCanRebasePlayers(),"current pointer to a registered unstarted prelude is safe");
            FindWireAction(NetworkSimId(owner.SimDescription),4801).Started=true;
            Require(!NetworkClockCanRebasePlayers(),"started root holds calendar correction until cleanup");
            owner=Fresh(1);Reset(owner);owner.IsRouting=true;
            Require(!NetworkClockCanRebasePlayers(),"active routing cannot be rebased");
            owner=Fresh(1);Reset(owner);root=Item(owner,4802,4802);
            Require(!NetworkClockCanRebasePlayers(),"unknown native queued action prevents rebase");

            owner=Fresh(1);remote=Fresh(2);third=Fresh(3);Reset(owner,remote,third);
            root=Item(owner,4901,4901);root.Target=remote;Track(owner,root,4901);
            unrelated=Item(third,4902,4902);Track(third,unrelated,4902);
            ReceiveWireInteraction(NetworkSimId(owner.SimDescription),4903,1);
            ResetWireOwnerForIncarnation(NetworkSimId(remote.SimDescription));
            Require(root.Cancelled&&FindWireAction(NetworkSimId(owner.SimDescription),4901).ServerFinalized,"new incarnation terminates roots that referenced the departed Sim");
            Require(!unrelated.Cancelled&&!FindWireAction(NetworkSimId(third.SimDescription),4902).ServerFinalized,"incarnation reset preserves independent players' roots");
            Require(!MultiplayerSessionFailed,"targeted incarnation cleanup never tears down healthy session");

            // EA generates local stance cleanup on each replica after social
            // interaction. It must not consume a second server command.
            owner=Fresh(1);remote=Fresh(2);Reset(owner,remote);
            Sim.LeaveConversationImmediately cleanup=new Sim.LeaveConversationImmediately
                { Id=5001,GroupId=5001,InstanceActor=remote,Target=owner };
            remote.InteractionQueue.InteractionList.Add(cleanup);
            CaptureWireAction(remote,cleanup);
            Require(GateInteractionExecution(cleanup)&&!cleanup.Cancelled&&sWireOutgoing.Count==0,
                "remote local conversation cleanup runs without an unadmitted command");
            cleanup.InstanceActor=owner;
            CaptureWireAction(owner,cleanup);
            Require(GateInteractionExecution(cleanup)&&sWireOutgoing.Count==0,
                "selected Sim conversation cleanup also stays out of server claims");

            owner=Fresh(1);remote=Fresh(2);Reset(owner,remote);
            root=Item(owner,5011,5011);root.Target=remote;Track(owner,root,5011);
            owner.InteractionQueue.Remove(root);
            root.Cancelled=true;root.CancelledReason=ExitReason.UserCanceled;
            FlushWireLifecycle();
            Require(FindWireAction(NetworkSimId(owner.SimDescription),5011).Terminal==4&&Count(4)==1,
                "cancellation remains publishable after the member leaves the queue");

            owner=Fresh(1);remote=Fresh(2);Reset(owner,remote);
            root=Item(remote,5021,5021);Track(remote,root,5021);
            remote.InteractionQueue.Remove(root);remote.CurrentInteraction=root;
            ReceiveWireLifecycle(NetworkSimId(remote.SimDescription),5021,(2UL<<32)|4);
            Require(root.Cancelled&&remote.ExitReason==ExitReason.UserCanceled,
                "remote cancellation stops a social member retained only as CurrentInteraction");

            owner=Fresh(1);remote=Fresh(2);Reset(owner,remote);
            root=Item(remote,5022,5022);Track(remote,root,5022);
            socialB=new Sims3.Gameplay.Socializing.SocialInteractionB
                { Id=5023,GroupId=5023,InstanceActor=owner,Cancelled=true,CancelledReason=ExitReason.HigherPriorityNext };
            root.LinkedInteractionInstance=socialB;socialB.LinkedInteractionInstance=root;
            owner.CurrentInteraction=socialB;
            ReceiveWireLifecycle(NetworkSimId(remote.SimDescription),5022,4);
            Require(root.Cancelled&&(owner.ExitReason&ExitReason.UserCanceled)!=ExitReason.None&&
                FindWireAction(NetworkSimId(remote.SimDescription),5022).Members.Count==2,
                "terminal cancellation discovers a late SocialB and signals it even if EA has already marked it cancelled");

            owner=Fresh(1);remote=Fresh(2);Reset(owner,remote);PlayerNetworkTransportEnabled=true;InventoryReady=false;
            remoteId=NetworkSimId(remote.SimDescription);remoteSource=5024;
            ReceiveWireInteraction(remoteId,remoteSource,1);
            ReceiveWireLifecycle(remoteId,remoteSource,3);
            DiscardStoppedWireReplays(remoteId);Passes(3);
            Require(Applied==0&&InventoryPins.Count==0&&SentDrained.Count==1&&Count(3)==0,
                "dropping a terminal commit before construction releases its inventory pin and acknowledges drain once");

            owner=Fresh(1);Reset(owner);root=Item(owner,5031,5031);Track(owner,root,5031);
            owner.CurrentInteraction=root;Finish(root,true);Passes(3);
            Require(FindWireAction(NetworkSimId(owner.SimDescription),5031).Released,
                "stale CurrentInteraction pointer cannot keep a completed group reserved");

            Console.WriteLine("WireLifecycleHarness: lifecycle/epoch/admission/drain/finality/clock scenarios passed ("+Assertions+" checks; production lifecycle/capture/callback/coordination code)");
        }
    }
    public static class Program { public static void Main() { Bootstrap.RunTests(); } }
}
