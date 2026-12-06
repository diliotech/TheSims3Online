using System;
using System.Collections.Generic;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.Interactions;
using Sims3.SimIFace;
using Sims3.SimIFace.CAS;

namespace Sims3.SimIFace
{
    public struct Vector3 { public float x,y,z; public Vector3(float a,float b,float c) { x=a;y=b;z=c; } }
    public struct ResourceKey
    {
        public ulong Id;
        public static readonly ResourceKey kInvalidResourceKey=new ResourceKey();
        public static bool operator ==(ResourceKey a,ResourceKey b) { return a.Id==b.Id; }
        public static bool operator !=(ResourceKey a,ResourceKey b) { return a.Id!=b.Id; }
        public override bool Equals(object other) { return other is ResourceKey && (ResourceKey)other==this; }
        public override int GetHashCode() { return Id.GetHashCode(); }
    }
}
namespace Sims3.SimIFace.CAS
{
    public enum OutfitCategories : uint { None=0,Naked=1,Everyday=2,Formalwear=4,Outerwear=0x40000,Supernatural=0x80000 }
    public sealed class SimOutfit { public ResourceKey Key; }
}
namespace Sims3.Gameplay.Interactions { public sealed class InteractionInstance { } }
namespace Sims3.Gameplay.Core
{
    public sealed class Lot { public ulong LotId; }
    public static class LotManager
    {
        public static readonly Lot First=new Lot { LotId=1 }, Second=new Lot { LotId=2 };
        public static Lot GetLotAtPoint(Vector3 point) { return point.x<100?First:Second; }
    }
}
namespace Sims3.Gameplay.CAS
{
    public sealed class SimDescription
    {
#if SERVER_DIVERGENCE_TEST
        public Sims3.Gameplay.Skills.SkillManager SkillManager = new Sims3.Gameplay.Skills.SkillManager();
#endif
        public Sim CreatedSim;
        public ulong Id;
        public bool MissingOutfits;
        public Household Household=new Household();
        public int GetOutfitCount(OutfitCategories category) { return MissingOutfits?0:3; }
        public SimOutfit GetOutfit(OutfitCategories category,int index)
        { return MissingOutfits?null:new SimOutfit { Key=new ResourceKey { Id=((ulong)category<<32)+(ulong)index+1 } }; }
    }
    public sealed class Household
    {
        public int FamilyFunds=20000,Sets;
        public void SetFamilyFunds(int value,bool notify) { FamilyFunds=value;++Sets; }
    }
}
namespace Sims3.Gameplay.Actors
{
    public sealed class Queue
    {
        public readonly List<InteractionInstance> InteractionList=new List<InteractionInstance>();
        public InteractionInstance RunningInteraction,TransitionInteraction;
    }
    public sealed class Routing { public object RoutingParent; }
    public sealed class Sim
    {
        public bool HasBeenDestroyed,IsRouting,AcceptOutfit=true,IgnorePosition,IgnoreOutfit;
        public SimDescription SimDescription;
        public Queue InteractionQueue=new Queue();
        public Routing RoutingComponent=new Routing();
        public InteractionInstance CurrentInteraction;
        public readonly object Standing=new object();
        public object Posture;
        public Vector3 Position,ForwardVector=new Vector3(0,0,1);
        public Lot LotCurrent;
        public OutfitCategories CurrentOutfitCategory=OutfitCategories.Everyday;
        public int CurrentOutfitIndex,PositionSets,ForwardSets,OutfitSets;
        public void SetPosition(Vector3 value) { ++PositionSets; if(!IgnorePosition) { Position=value; LotCurrent=LotManager.GetLotAtPoint(value); } }
        public void SetForward(Vector3 value) { ++ForwardSets; ForwardVector=value; }
        public bool SwitchToOutfitWithoutSpin(OutfitCategories category,int index)
        {
            ++OutfitSets; if(!AcceptOutfit) return false;
            if(!IgnoreOutfit) { CurrentOutfitCategory=category; CurrentOutfitIndex=index; } return true;
        }
    }
}
namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const ulong PlayerNetworkBase=0x5453335000000000;
        private static bool PlayerModeEnabled=true,MultiplayerSessionFailed;
        private static bool PlayerNetworkTransportEnabled,sRecoveryReadySent;
        private static bool sPlayerRegistrationPublished=true;
#if !SERVER_DIVERGENCE_TEST
        private static bool PlayerRecoveryApplied=true;
        private static bool sApplyingServerRepair;
        private static bool ServerRepairPending(ulong sim) { return false; }
#endif
        private static bool PlayerRecoveryPreparationSafe(Sim actor) { return false; }
        private static int sPlayerSlot=1,AvailableSlots=256;
        private static string Failure;
        private static readonly object sPublishLock=new object();
        private static readonly Dictionary<int,SimDescription> sPlayerSims=new Dictionary<int,SimDescription>();
        private static readonly HashSet<ulong> Locks=new HashSet<ulong>();
        private sealed class Frame { public uint Type; public ulong Sim,First,Second; }
        private static readonly List<Frame> Frames=new List<Frame>();
        private static readonly List<string> Logs=new List<string>();
        private static void Log(string value) { Logs.Add(value); }
        private static void FailMultiplayerSession(string code,string reason) { MultiplayerSessionFailed=true; Failure=code; }
        private static SimDescription FindNetworkSim(ulong id)
        { foreach(SimDescription sim in sPlayerSims.Values) if(sim.Id==id) return sim; return null; }
        private static ulong NetworkSimId(SimDescription sim) { return sim.Id; }
        private static bool IsLocalPlayerSim(SimDescription sim) { return sim.Id==PlayerNetworkBase+(ulong)sPlayerSlot; }
        private static bool WirePositionLocked(ulong id) { return Locks.Contains(id); }
        private static bool CanPublishCount(uint count) { return count<=AvailableSlots; }
        private static bool PublishSharedLocked(uint type,ulong sim,ulong first,ulong second)
        {
            if (PlayerModeEnabled && !sPlayerRegistrationPublished) return false;
            Frames.Add(new Frame { Type=type,Sim=sim,First=first,Second=second }); return true;
        }
        private static void Require(bool value,string message) { if(!value) throw new Exception(message); }
        private static Sim Fresh(int slot)
        {
            Sim sim=new Sim(); sim.SimDescription=new SimDescription { CreatedSim=sim,Id=PlayerNetworkBase+(ulong)slot };
            sim.Posture=sim.Standing; sim.LotCurrent=LotManager.First; return sim;
        }
        private static void Reset(Sim owner,Sim replica)
        {
            StopPlayerStateMonitor(); sPlayerSims.Clear(); Locks.Clear(); Frames.Clear(); Logs.Clear(); Failure=null;
            PlayerModeEnabled=true; MultiplayerSessionFailed=false; AvailableSlots=256; sPlayerSlot=1;
            sPlayerRegistrationPublished=PlayerRecoveryApplied=true;
            if(owner!=null) sPlayerSims.Add(1,owner.SimDescription);
            if(replica!=null) sPlayerSims.Add(2,replica.SimDescription);
            StartPlayerStateMonitor();
        }
        private static void Passes(int count) { for(int index=0;index<count;++index) PollPlayerStateMonitor(); }
        private static unsafe ulong Pair(float low,float high) { return ((ulong)*(uint*)&high<<32)|*(uint*)&low; }
        private static unsafe void Part(int part,ulong sim,uint sequence,Vector3 position,Vector3 forward,ulong lot,uint categoryCode,int index)
        {
            ulong first=part==0?Pair(position.x,position.y):(part==1?Pair(forward.x,forward.z):lot);
            uint tail=part==0?*(uint*)&position.z:(part==1?*(uint*)&forward.y:(categoryCode<<16)|(uint)index);
            ReceivePlayerStateFrame(PlayerStatePosition+(uint)part,sim,first,((ulong)sequence<<32)|tail);
        }
        private static void Snapshot(ulong sim,uint sequence)
        {
            Vector3 position=new Vector3(120,2,10),forward=new Vector3(1,0,0);
            Part(0,sim,sequence,position,forward,2,18,2); Part(1,sim,sequence,position,forward,2,18,2); Part(2,sim,sequence,position,forward,2,18,2);
        }
        private static void BusyCase(Action<Sim> busy,string name)
        {
            Sim owner=Fresh(1),replica=Fresh(2); Reset(owner,replica); busy(owner); Passes(3);
            Require(Frames.Count==0,"owner must not publish while "+name);
            owner=Fresh(1); replica=Fresh(2); Reset(owner,replica); busy(replica); Snapshot(NetworkSimId(replica.SimDescription),1); Passes(2);
            Require(replica.PositionSets==0 && replica.OutfitSets==0,"replica must not reconcile while "+name);
        }
        public static void RunTests()
        {
            Sim owner=Fresh(1),replica=Fresh(2); Reset(owner,replica);
            PlayerNetworkTransportEnabled=true; sPlayerRegistrationPublished=false; PlayerRecoveryApplied=false;
            Passes(42);
            Require(Frames.Count==0 && !MultiplayerSessionFailed && sPlayerStateSequence==0,
                "recovering Sim may be instantiated and idle before its D0 registration can enter the transport");
            sPlayerRegistrationPublished=true; Passes(2);
            Require(Frames.Count==0 && !MultiplayerSessionFailed, "unapplied recovery cannot overwrite the saved pose");
            PlayerRecoveryApplied=true; sPlayerRegistrationPublished=false; Passes(2);
            Require(Frames.Count==0 && !MultiplayerSessionFailed, "completed recovery still needs registration");
            sPlayerRegistrationPublished=true; Passes(1);
            Require(Frames.Count==3 && sPlayerStateSequence==1 && !MultiplayerSessionFailed,
                "first eligible pump publishes all three frames with sequence one");
            PlayerNetworkTransportEnabled=false; Reset(owner,replica);
            Passes(1); Require(Frames.Count==0,"owner idle must stabilize before publishing"); Passes(1);
            Require(Frames.Count==3 && Frames[0].Type==PlayerStatePosition && Frames[1].Type==PlayerStateForward && Frames[2].Type==PlayerStateOutfit,"snapshot must publish three atomic frames");
            Require((Frames[0].Second>>32)==1 && (Frames[1].Second>>32)==1 && (Frames[2].Second>>32)==1,"three frames must share one sequence");
            Passes(19); Require(Frames.Count==3,"full snapshot must wait periodic budget"); Passes(1); Require(Frames.Count==6,"full state must repeat after 20 pumps");
            owner.CurrentOutfitCategory=OutfitCategories.Outerwear; owner.CurrentOutfitIndex=2; Passes(1);
            Require(Frames.Count==9 && (((uint)Frames[8].Second>>16)==18),"outfit change must publish immediately with category bit index");

            BusyCase(delegate(Sim sim) { sim.InteractionQueue.InteractionList.Add(new InteractionInstance()); },"queue nonempty");
            BusyCase(delegate(Sim sim) { sim.InteractionQueue.RunningInteraction=new InteractionInstance(); },"running stack nonempty");
            BusyCase(delegate(Sim sim) { sim.InteractionQueue.TransitionInteraction=new InteractionInstance(); },"transition nonempty");
            BusyCase(delegate(Sim sim) { sim.CurrentInteraction=new InteractionInstance(); },"current interaction exists");
            BusyCase(delegate(Sim sim) { sim.IsRouting=true; },"routing");
            BusyCase(delegate(Sim sim) { sim.RoutingComponent.RoutingParent=new object(); },"vehicle/routing parent exists");
            BusyCase(delegate(Sim sim) { sim.Posture=new object(); },"posture owns transform");
            BusyCase(delegate(Sim sim) { sim.Posture=null; },"posture not ready");
            BusyCase(delegate(Sim sim) { Locks.Add(NetworkSimId(sim.SimDescription)); },"group locks exist");

            owner=Fresh(1); replica=Fresh(2); Reset(owner,replica); ulong id=NetworkSimId(replica.SimDescription);
            Vector3 position=new Vector3(120,2,10),forward=new Vector3(1,0,0);
            Part(0,id,1,position,forward,2,18,2); Part(1,id,2,position,forward,2,18,2); Part(2,id,2,position,forward,2,18,2); Passes(1);
            Require(replica.PositionSets==0,"mixed sequence fragments must not apply partial state");
            Part(0,id,1,position,forward,2,18,2); Passes(1); Require(replica.PositionSets==0,"old fragment must not complete newer snapshot");
            Part(0,id,2,position,forward,2,18,2); Passes(1);
            Require(replica.PositionSets==1 && replica.ForwardSets==1 && replica.OutfitSets==1 && replica.LotCurrent.LotId==2 && replica.CurrentOutfitCategory==OutfitCategories.Outerwear && replica.CurrentOutfitIndex==2,
                "complete newer state must reconcile position/lot/direction/outfit together");
            Passes(10); Require(!MultiplayerSessionFailed && replica.PositionSets==1 && replica.OutfitSets==1,"confirmed correction must not repeat per pump");
            Snapshot(NetworkSimId(owner.SimDescription),3); Passes(1); Require(owner.PositionSets==0 && owner.OutfitSets==0,"owner must never apply echoed state");

            owner=Fresh(1); replica=Fresh(2); Reset(owner,replica); id=NetworkSimId(replica.SimDescription); Snapshot(id,1);
            replica.InteractionQueue.InteractionList.Add(new InteractionInstance()); ObservePlayerStateQueue(replica); replica.InteractionQueue.InteractionList.Clear(); Passes(1);
            Require(replica.PositionSets==0,"any queue activity must invalidate cached owner-idle indication");
            Snapshot(id,2); Passes(1); Require(replica.PositionSets==1,"fresh idle snapshot may reconcile after local action");

            owner=Fresh(1); replica=Fresh(2); Reset(owner,replica); id=NetworkSimId(replica.SimDescription);
            Part(0,id,1,position,forward,2,18,2); InvalidatePlayerState(id); Part(1,id,1,position,forward,2,18,2); Part(2,id,1,position,forward,2,18,2); Passes(1);
            Require(replica.PositionSets==0,"command/start invalidation must reject delayed tail fragments");
            Snapshot(id,2); Passes(1); Require(replica.PositionSets==1,"later complete sequence must restore fresh idle indication");

            owner=Fresh(1); replica=Fresh(2); Reset(owner,replica); id=NetworkSimId(replica.SimDescription);
            Part(0,id,1,position,forward,2,18,2); Passes(41); Part(1,id,1,position,forward,2,18,2); Part(2,id,1,position,forward,2,18,2); Passes(1);
            Require(replica.PositionSets==0,"expired partial state must not become fresh on late fragments");

            owner=Fresh(1); Reset(owner,null); id=PlayerNetworkBase+2; Snapshot(id,1); Passes(5); replica=Fresh(2); sPlayerSims.Add(2,replica.SimDescription); Passes(1);
            Require(replica.PositionSets==1 && !MultiplayerSessionFailed,"not-yet-instantiated replica must wait then reconcile within TTL");
            owner=Fresh(1); Reset(owner,null); Snapshot(id,1); Passes(41); replica=Fresh(2); sPlayerSims.Add(2,replica.SimDescription); Passes(1);
            Require(replica.PositionSets==0 && !MultiplayerSessionFailed,"expired state while waiting for spawn must be harmless");

            owner=Fresh(1); replica=Fresh(2); Reset(owner,replica); id=NetworkSimId(replica.SimDescription); Snapshot(id,uint.MaxValue); Passes(1);
            replica.Position=new Vector3(); replica.LotCurrent=LotManager.First; Snapshot(id,1); Passes(1);
            Require(replica.PositionSets==2,"sequence comparison must survive uint wrap");

            owner=Fresh(1); replica=Fresh(2); Reset(owner,replica); id=NetworkSimId(replica.SimDescription);
            Part(2,id,1,position,forward,2,20,0); Require(Failure=="PLAYER_STATE_CATEGORY","invalid category ordinal must fail session");
            owner=Fresh(1); replica=Fresh(2); Reset(owner,replica); owner.CurrentOutfitCategory=OutfitCategories.None; Passes(3);
            Require(Frames.Count==0 && !MultiplayerSessionFailed,"transient missing category must wait without inventing outfit");
            owner.CurrentOutfitCategory=OutfitCategories.Everyday|OutfitCategories.Formalwear; Passes(2);
            Require(Frames.Count==0 && !MultiplayerSessionFailed,"multibit transition category must wait");

            owner=Fresh(1); replica=Fresh(2); Reset(owner,replica); id=NetworkSimId(replica.SimDescription); replica.SimDescription.MissingOutfits=true; Snapshot(id,1); Passes(1);
            Require(Failure=="PLAYER_STATE_OUTFIT","replica missing exported outfit must fail instead of generating outfit");
            owner=Fresh(1); replica=Fresh(2); Reset(owner,replica); id=NetworkSimId(replica.SimDescription); replica.AcceptOutfit=false; Snapshot(id,1); Passes(1);
            Require(Failure=="PLAYER_STATE_OUTFIT_SWITCH","refused no-spin switch must fail replication");
            owner=Fresh(1); replica=Fresh(2); Reset(owner,replica); id=NetworkSimId(replica.SimDescription); replica.IgnorePosition=true; Snapshot(id,1); Passes(3);
            Require(Failure=="PLAYER_STATE_POSITION_VERIFY","failed position/lot correction must be detected");
            owner=Fresh(1); replica=Fresh(2); Reset(owner,replica); id=NetworkSimId(replica.SimDescription); replica.IgnoreOutfit=true; Snapshot(id,1); Passes(11);
            Require(Failure=="PLAYER_STATE_OUTFIT_VERIFY","failed outfit correction must be detected");

            owner=Fresh(1); replica=Fresh(2); Reset(owner,replica); AvailableSlots=2; Passes(3); Require(Frames.Count==0,"insufficient ring capacity must emit no partial snapshot");
            AvailableSlots=3; Passes(1); Require(Frames.Count==3,"reserved capacity must publish complete triplet");
            owner=Fresh(1); replica=Fresh(2); Reset(owner,replica); AvailableSlots=2; Passes(43);
            Require(Failure=="PLAYER_STATE_BACKLOG","persistent inability to send state must fail explicitly");

            owner=Fresh(1); replica=Fresh(2); Reset(owner,replica); id=NetworkSimId(replica.SimDescription); Snapshot(id,1); StopPlayerStateMonitor(); Passes(3);
            Require(replica.PositionSets==0 && sPlayerStateSnapshots.Count==0,"world quit must discard monitor state");

            owner=Fresh(1); replica=Fresh(2); Reset(owner,replica); owner.LotCurrent=LotManager.Second; Passes(3);
            Require(Frames.Count==0 && !MultiplayerSessionFailed,"transient source lot bookkeeping mismatch must wait without false fatal");
            owner.LotCurrent=LotManager.First; Passes(1); Require(Frames.Count==3,"consistent source lot must resume publication");

            owner=Fresh(1); replica=Fresh(2); Reset(owner,replica); PlayerModeEnabled=false; StartPlayerStateMonitor(); Passes(3);
            Require(Frames.Count==0,"late multiplayer config must not publish observer-mode state");
            PlayerModeEnabled=true; Passes(2); Require(Frames.Count==3 && sPlayerStateMonitorStarted,"armed monitor must start after late multiplayer configuration");
            StopPlayerStateMonitor(); Passes(3); Require(Frames.Count==3,"stopped world must not auto-start monitor");
            Console.WriteLine("PlayerStateMonitorHarness: production monitor scenarios passed, including early return before owner registration and recovery.");
        }
    }
    public static class Program { public static void Main() { Bootstrap.RunTests(); } }
}
