using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.Interactions;
using Sims3.Gameplay.ObjectComponents;
using Sims3.Gameplay.Objects.Vehicles;
using Sims3.SimIFace;

// Only engine/native facilities are fixtures. The production travel state
// machine and routing policy are compiled unchanged alongside this file.
namespace Sims3.Gameplay.Interfaces { }
namespace Sims3.Gameplay.Autonomy { public enum CommodityKind { Standing } }
namespace Sims3.Gameplay.ActorSystems.Children
{
    public static class ChildUtils
    {
        public static void SetPosturePrecondition(InteractionInstance interaction,Sims3.Gameplay.Autonomy.CommodityKind posture,Sims3.Gameplay.Autonomy.CommodityKind[] checks)
        { if(checks.Length!=0)throw new Exception("unexpected extra posture checks");interaction.RequiredPosture=posture; }
    }
}
namespace Sims3.SimIFace
{
    public struct Vector3
    {
        public float x,y,z;
        public Vector3(float a,float b,float c) { x=a;y=b;z=c; }
        public static readonly Vector3 Invalid=new Vector3(Single.NaN,Single.NaN,Single.NaN);
        public override string ToString() { return x+","+y+","+z; }
    }
    public struct ObjectGuid { public ulong Id; }
    [Flags] public enum FindGoodLocationBooleans { Routable=1,PreferEmptyTiles=2 }
    public sealed class Route
    {
        public enum RouteOption { BeginAsCar,EnablePlanningAsCar,DisablePlanningAsPedestrian }
        private readonly Dictionary<RouteOption,bool> Options=new Dictionary<RouteOption,bool>();
        public bool GetOption(RouteOption key) { bool value; return Options.TryGetValue(key,out value)&&value; }
        public void SetOption(RouteOption key,bool value) { Options[key]=value; }
    }
    public static class World
    {
        public struct FindGoodLocationParams
        {
            public Vector3 Origin;
            public FindGoodLocationBooleans Flags;
            public float MaximumSearchRadius;
            public int RequiredRoomID;
            public FindGoodLocationParams(Vector3 point,FindGoodLocationBooleans flags)
            { Origin=point;Flags=flags;MaximumSearchRadius=0;RequiredRoomID=0; }
        }
        public static bool FindSucceeds=true;
        public static int FindCalls,RoomCalls,FailuresRemaining;
        public static Vector3? OverridePoint;
        public static FindGoodLocationParams LastParameters;
        public static int GetRoomId(Vector3 point) { ++RoomCalls; return 7; }
        public static bool FindGoodLocation(ObjectGuid actor,FindGoodLocationParams parameters,ObjectGuid[] ignored,out Vector3 point,out Vector3 forward)
        {
            ++FindCalls;LastParameters=parameters;
            if(ignored.Length!=1||ignored[0].Id!=actor.Id) throw new Exception("actor footprint must be ignored once");
            point=OverridePoint.HasValue?OverridePoint.Value:parameters.Origin;
            forward=new Vector3(1,0,0);if(FailuresRemaining>0) { --FailuresRemaining;return false; }return FindSucceeds;
        }
    }
    public static class Simulator
    {
        public static int Sleeps;
        public static Action OnSleep;
        public static void Sleep(uint ticks)
        { if(ticks!=0) throw new Exception("must yield cooperatively");++Sleeps;if(OnSleep!=null)OnSleep(); }
    }
}
namespace Sims3.Gameplay.Interactions
{
    public class InteractionInstance
    {
        public Sim InstanceActor;
        public object Target;
        public bool Cancelled;
        public ulong Id=777;
        public Sims3.Gameplay.Autonomy.CommodityKind? RequiredPosture;
    }
}
namespace Sims3.Gameplay.CAS
{
    public sealed class SimDescription { public Sim CreatedSim;public ulong Id; }
}
namespace Sims3.Gameplay.Objects.Vehicles
{
    public interface IOwnableVehicle { }
    public class Vehicle { public bool HasBeenDestroyed;public Sim Driver; }
    public sealed class OwnedCar : Vehicle,IOwnableVehicle { }
    public sealed class CarNpc : Vehicle { }
    public sealed class Boat : Vehicle,IOwnableVehicle { }
}
namespace Sims3.Gameplay.ObjectComponents
{
    public sealed class RoutingComponent
    {
        public static Action<Route,Vector3,Sim,string,Lot,Lot> sPrePlanProfileCallback;
        public object RoutingParent;
    }
}
namespace Sims3.Gameplay.Actors
{
    public sealed class Queue
    {
        public readonly List<InteractionInstance> Added=new List<InteractionInstance>();
        public InteractionInstance RunningInteraction,TransitionInteraction;
        public bool Accept=true;
        public bool Add(InteractionInstance item) { if(Accept)Added.Add(item);return Accept; }
    }
    public sealed class Inventory
    {
        public readonly List<IOwnableVehicle> Vehicles=new List<IOwnableVehicle>();
        public IEnumerable<T> FindAll<T,U>(bool recursive) { foreach(object value in Vehicles)if(value is T)yield return (T)value; }
    }
    public sealed class Sim
    {
        public interface ISelectVehicleInteraction { Vehicle SelectedVehicle { get; } }
        public bool HasBeenDestroyed,IsRouting;
        public SimDescription SimDescription;
        public readonly object Standing=new object();
        public object Posture;
        public Queue InteractionQueue=new Queue();
        public RoutingComponent RoutingComponent=new RoutingComponent();
        public Vector3 Position,ForwardVector=new Vector3(0,0,1);
        public Lot LotCurrent,LotHome;
        public ObjectGuid ObjectId;
        public InteractionInstance CurrentInteraction;
        public Inventory Inventory=new Inventory();
        public Vehicle Reserved,Preferred;
        public int ClearReserved;
        public void SetReservedVehicle(Vehicle vehicle) { Reserved=vehicle;++ClearReserved; }
        public Vehicle GetReservedVehicle() { return Reserved; }
        public IOwnableVehicle GetPreferredVehicle() { return Preferred as IOwnableVehicle; }
        public bool CanUseVehicleRightNow(IOwnableVehicle vehicle,bool a,bool b) { return vehicle!=null; }
    }
}
namespace Sims3.Gameplay.Core
{
    public sealed class Lot
    {
        public ulong LotId;
        public Vector3 Center,Random;
        public int RandomCalls;
        public readonly List<Vehicle> Vehicles=new List<Vehicle>();
        public Vector3 GetCenterPosition() { return Center; }
        public Vector3 GetRandomPosition(bool a,bool b) { ++RandomCalls;return Random; }
        public IEnumerable<T> GetObjects<T>() { foreach(object value in Vehicles)if(value is T)yield return (T)value; }
    }
    public class VisitLot : InteractionInstance { }
    public class VisitCommunityLot : InteractionInstance { }
    public static class LotManager
    {
        public static readonly Lot First=new Lot { LotId=1,Center=new Vector3(20,0,20),Random=new Vector3(30,0,30) };
        public static readonly Lot Second=new Lot { LotId=2,Center=new Vector3(220,0,20),Random=new Vector3(230,0,30) };
        public static Lot GetLotAtPoint(Vector3 point)
        { if(Single.IsNaN(point.x)||point.x<0||point.x>1000)return null;return point.x<100?First:Second; }
    }
    public static class Terrain
    {
        public class GoHere : InteractionInstance
        { public Vector3 Destination;public Vector3 GetTargetPosition() { return Destination; } }
        public static int Teleports;
        public static bool IgnorePosition,DelayLot;
        public static readonly List<string> Calls=new List<string>();
        public static void Teleport(Sim actor,Vector3 position,Vector3 forward,object teleporter,bool camera,bool naked,bool vfx,bool idle,bool fade)
        {
            if(teleporter!=null||camera||naked||!vfx||idle||fade) throw new Exception("unexpected canonical teleport options");
            ++Teleports;Calls.Add("repoTeleport departure");
            if(!IgnorePosition) { actor.Position=position;actor.ForwardVector=forward;if(!DelayLot)actor.LotCurrent=LotManager.GetLotAtPoint(position); }
            Calls.Add("repoTeleport arrival");
        }
    }
}
namespace Sims3.Gameplay.Pools
{
    internal sealed class SwimHere : Core.Terrain.GoHere { }
    public sealed class DoggySwimHere : Core.Terrain.GoHere { }
}
namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const ulong PlayerNetworkBase=0x5453335000000000;
        private static bool PlayerModeEnabled=true,MultiplayerSessionFailed,sApplyingRemote;
        private static string sPlayerSessionDirectory="session",Failure,CurrentWorld="world-1";
        private static int LocalSlot=1,PresentationCalls,Checks;
        private static bool PublishSucceeds=true;
        private static Action OnWrite,OnRead;
        private static readonly Dictionary<int,SimDescription> sPlayerSims=new Dictionary<int,SimDescription>();
        private static readonly HashSet<string> Stopped=new HashSet<string>();
        private static readonly Dictionary<string,string> Files=new Dictionary<string,string>();
        private sealed class Frame { public uint Type;public ulong Sim,Source,Checksum; }
        private static readonly List<Frame> Frames=new List<Frame>();
        private static readonly List<string> LogLines=new List<string>();
        private static void Log(string value) { LogLines.Add(value); }
        private static void FailMultiplayerSession(string code,string detail) { Failure=code;MultiplayerSessionFailed=true;Log(detail); }
        private static ulong NetworkSimId(SimDescription sim) { return sim.Id; }
        private static SimDescription FindNetworkSim(ulong id)
        { foreach(SimDescription sim in sPlayerSims.Values)if(sim.Id==id)return sim;return null; }
        private static bool IsLocalPlayerSim(SimDescription sim) { return sim.Id==PlayerNetworkBase+(ulong)LocalSlot; }
        private static bool IsWireActionStopped(ulong sim,ulong id) { return Stopped.Contains(NetworkTravelKey(sim,id)); }
        private static string GetWireAction(ulong sim,ulong id) { return NetworkTravelKey(sim,id); }
        private static void NotifyWireLifecycle(ulong sim,ulong id,uint status,Sim actor)
        { Require(status==3,"travel rejection must report action failure");Log("notify group "+NetworkTravelKey(sim,id)); }
        private static void StopWireGroup(string key,uint status)
        { Require(status==3,"travel rejection must stop its group");Stopped.Add(key); }
        private static string WireCurrentWorldKey() { return CurrentWorld; }
        private static string WireTypeId(Type type) { return type.FullName; }
        private static void PreparePlayerPresentationForCommand(Sim actor) { ++PresentationCalls; }
        private static bool PublishShared(uint type,ulong sim,ulong source,ulong checksum)
        { Frames.Add(new Frame { Type=type,Sim=sim,Source=source,Checksum=checksum });return PublishSucceeds; }
        private static void WriteInteractionPayloadFile(string path,string value) { Files[path]=value;if(OnWrite!=null)OnWrite(); }
        private static string ReadInteractionPayloadFile(string path) { if(OnRead!=null)OnRead();return Files[path]; }
        private static ulong WireHash(string value)
        { ulong hash=14695981039346656037UL;unchecked { foreach(char c in value) { hash^=(byte)c;hash*=1099511628211UL; } }return hash; }
        // Primitive fixture codec. Travel's production Encode/Decode and its
        // identity, world, type, coordinates and framing checks run unchanged.
        private sealed class WireWriter
        {
            public readonly StringBuilder Text=new StringBuilder();
            public void Token(string value) { Text.Append(value.Length).Append(':').Append(value); }
        }
        private sealed class WireReader
        {
            private readonly string Text;private int Index;
            public WireReader(string text) { Text=text; }
            public string Token()
            { int colon=Text.IndexOf(':',Index),length=Int32.Parse(Text.Substring(Index,colon-Index));Index=colon+1;string result=Text.Substring(Index,length);Index+=length;return result; }
            public void End() { if(Index!=Text.Length)throw new InvalidOperationException("trailing data"); }
        }
        private static void WireWriteValue(WireWriter writer,object value,int depth)
        {
            if(value is bool) { writer.Token("bool");writer.Token((bool)value?"1":"0");return; }
            Vector3 point=(Vector3)value;writer.Token("v3");
            writer.Token(point.x.ToString("R",CultureInfo.InvariantCulture));writer.Token(point.y.ToString("R",CultureInfo.InvariantCulture));writer.Token(point.z.ToString("R",CultureInfo.InvariantCulture));
        }
        private static object WireReadValue(WireReader reader,int depth)
        {
            string tag=reader.Token();if(tag=="bool")return reader.Token()=="1";
            if(tag!="v3")throw new InvalidOperationException("unexpected primitive type");
            return new Vector3(Single.Parse(reader.Token(),CultureInfo.InvariantCulture),Single.Parse(reader.Token(),CultureInfo.InvariantCulture),Single.Parse(reader.Token(),CultureInfo.InvariantCulture));
        }
        private static T WireExpect<T>(object value) { if(!(value is T))throw new InvalidOperationException("wrong primitive type");return (T)value; }
        private static void Require(bool condition,string message) { ++Checks;if(!condition)throw new Exception(message); }
        private static Sim Fresh(int slot,float x)
        {
            Sim actor=new Sim();actor.Position=new Vector3(x,0,20);actor.LotCurrent=LotManager.GetLotAtPoint(actor.Position);
            actor.LotHome=LotManager.First;actor.Posture=actor.Standing;actor.ObjectId=new ObjectGuid { Id=(ulong)slot };
            actor.SimDescription=new SimDescription { Id=PlayerNetworkBase+(ulong)slot,CreatedSim=actor };return actor;
        }
        private static void Reset(int localSlot,bool preserveFiles)
        {
            StopNetworkTravel();StopPlayerRoutingPolicy();sPlayerSims.Clear();Stopped.Clear();Frames.Clear();LogLines.Clear();
            if(!preserveFiles)Files.Clear();LocalSlot=localSlot;PlayerModeEnabled=true;MultiplayerSessionFailed=false;sApplyingRemote=false;
            Failure=null;CurrentWorld="world-1";PublishSucceeds=true;OnWrite=null;OnRead=null;PresentationCalls=0;
            World.FindSucceeds=true;World.FindCalls=0;World.RoomCalls=0;World.FailuresRemaining=0;World.OverridePoint=null;
            Terrain.Teleports=0;Terrain.IgnorePosition=false;Terrain.DelayLot=false;Terrain.Calls.Clear();
            Simulator.Sleeps=0;Simulator.OnSleep=null;LotManager.First.RandomCalls=0;LotManager.Second.RandomCalls=0;
            LotManager.First.Vehicles.Clear();LotManager.Second.Vehicles.Clear();StartNetworkTravel();StartPlayerRoutingPolicy();
        }
        private static T WithActor<T>(T item,Sim actor) where T:InteractionInstance
        { item.InstanceActor=actor;actor.CurrentInteraction=item;sPlayerSims[actor.SimDescription.Id==PlayerNetworkBase+1?1:2]=actor.SimDescription;return item; }
        private static Terrain.GoHere Go(Sim actor,float x) { return WithActor(new Terrain.GoHere { Destination=new Vector3(x,0,20) },actor); }
        private static Frame OwnerPlan(float destination)
        {
            Reset(1,false);Sim actor=Fresh(1,10);Terrain.GoHere item=Go(actor,destination);
            Require(PrepareNetworkTravelAtStart(item,PlayerNetworkBase+1,101,actor),"owner plan must prepare");
            Require(Frames.Count==1&&Frames[0].Type==NetworkTravelAnnouncement,"owner must publish one A6");return Frames[0];
        }
        private static void Receive(Frame frame) { ReceiveNetworkTravel(frame.Sim,frame.Source,frame.Checksum); }
        private static void ExpectFailure(string code,Action test,string reason)
        { test();Require(MultiplayerSessionFailed&&Failure==code,reason+" actual="+Failure); }

        public static void RunTests()
        {
            Reset(1,false);Sim postureActor=Fresh(1,10);
            InteractionInstance postureItem=WithActor(new VisitCommunityLot { Target=LotManager.Second },postureActor);
            object originalPosture=new object();postureActor.Posture=originalPosture;
            ConfigureNetworkTravelPosture(postureItem);
            Require(postureItem.RequiredPosture==Sims3.Gameplay.Autonomy.CommodityKind.Standing,"visit must request EA standing transition before start");
            Require(postureActor.Posture==originalPosture&&Terrain.Teleports==0&&Simulator.Sleeps==0,"queue preparation must not pop posture, teleport or wait inside queue callback");
            postureItem=WithActor(new Terrain.GoHere(),postureActor);ConfigureNetworkTravelPosture(postureItem);
            Require(postureItem.RequiredPosture.HasValue,"GoHere must request standing transition");
            postureItem=WithActor(new VisitLot(),postureActor);ConfigureNetworkTravelPosture(postureItem);
            Require(postureItem.RequiredPosture.HasValue,"residential visit must request standing transition");
            postureItem=WithActor(new InteractionInstance(),postureActor);ConfigureNetworkTravelPosture(postureItem);
            Require(!postureItem.RequiredPosture.HasValue,"unrelated interactions retain their own posture requirements");
            foreach (Terrain.GoHere swim in new Terrain.GoHere[] {
                new Sims3.Gameplay.Pools.SwimHere(), new Sims3.Gameplay.Pools.DoggySwimHere() })
            {
                swim.Destination=new Vector3(220,0,20);
                WithActor(swim,postureActor);
                ConfigureNetworkTravelPosture(swim);
                Require(!swim.RequiredPosture.HasValue,"swim must retain its native posture transition");
                Require(PrepareNetworkTravelAtStart(swim,PlayerNetworkBase+1,101,postureActor) &&
                    Frames.Count==0 && Terrain.Teleports==0,"swim must use its own route even for distant targets");
            }

            Reset(1,false);Sim actor=Fresh(1,10);Terrain.GoHere item=Go(actor,30);
            Require(PrepareNetworkTravelAtStart(item,PlayerNetworkBase+1,1,actor),"short walk prepare");
            Require(Terrain.Teleports==0&&World.FindCalls==0&&Frames.Count==1,"short GoHere preserves walking but publishes source decision");
            Require(!DecodeNetworkTravel(PlayerNetworkBase+1,1,Files[NetworkTravelPath(PlayerNetworkBase+1,1)]).Enabled,"short decision must be carried to replicas");
            Require(!NetworkTravelRequiresTeleport("go-here",new Vector3(0,0,0),new Vector3(79.99f,0,0),1,1),"below 80m walks");
            Require(NetworkTravelRequiresTeleport("go-here",new Vector3(0,0,0),new Vector3(80,0,0),1,1),"80m teleports");
            Require(!NetworkTravelRequiresTeleport("go-here",new Vector3(0,0,0),new Vector3(0,100,0),1,1),"walking threshold is horizontal");

            Frame frame=OwnerPlan(220);
            Receive(frame);PollNetworkTravel();
            Require(!MultiplayerSessionFailed&&sNetworkTravelIncoming.Count==0,"owner announcement echo must be a no-op");
            Require(Terrain.Teleports==1&&actor!=null&&World.FindCalls==1,"long owner travel must use one safe-point query and teleport");
            Require(World.LastParameters.MaximumSearchRadius==8&&World.LastParameters.RequiredRoomID==7,"GoHere safe point stays near clicked room");
            string payload=Files[NetworkTravelPath(frame.Sim,frame.Source)];
            NetworkTravelPlan plan=DecodeNetworkTravel(frame.Sim,frame.Source,payload);
            Require(plan.Enabled&&plan.Lot==2&&plan.Destination.x==220,"source plan fixes exact destination and lot");
            Require(Terrain.Calls.Count==2&&Terrain.Calls[0].Contains("departure")&&Terrain.Calls[1].Contains("arrival"),"EA teleport must retain both effects");

            Reset(2,true);actor=Fresh(1,15);item=Go(actor,220);
            Require(TryQueueNetworkTravelReplay(item,frame.Sim,frame.Source),"replay travel admission must defer");
            Require(IsNetworkTravelPending(item)&&HasPendingNetworkTravel(frame.Sim,frame.Source),"lifecycle must see deferred replay");
            PollNetworkTravel();Require(actor.InteractionQueue.Added.Count==0&&Terrain.Teleports==0,"B0 without A6 cannot start or relocate");
            Receive(frame);PollNetworkTravel();
            Require(actor.InteractionQueue.Added.Count==1&&!IsNetworkTravelPending(item)&&!sApplyingRemote,"A6 admits exact original replay and restores remote guard");
            Require(Terrain.Teleports==0&&World.FindCalls==0,"poll must not move a Sim before original start");
            Require(PrepareNetworkTravelAtStart(item,frame.Sim,frame.Source,actor),"replica plan prepare");
            Require(Terrain.Teleports==1&&World.FindCalls==0&&actor.Position.x==220&&actor.LotCurrent==LotManager.Second,"replica applies owner endpoint without recomputing randomness");
            Require(PrepareNetworkTravelAtStart(item,frame.Sim,frame.Source,actor)&&Terrain.Teleports==1,"same root must teleport once");
            Require(!TryQueueNetworkTravelReplay(Go(actor,230),frame.Sim,frame.Source),"already-applied continuation must use normal queue");

            Reset(2,true);Receive(frame);PollNetworkTravel();actor=Fresh(1,10);item=Go(actor,220);
            Require(TryQueueNetworkTravelReplay(item,frame.Sim,frame.Source),"A6 before B0 still defers to poll");PollNetworkTravel();
            Require(actor.InteractionQueue.Added.Count==1&&!MultiplayerSessionFailed,"A6 before B0 must be accepted");
            Receive(frame);PollNetworkTravel();Require(!MultiplayerSessionFailed&&actor.InteractionQueue.Added.Count==1,"duplicate A6 must be idempotent");

            Reset(2,true);actor=Fresh(1,10);item=Go(actor,220);TryQueueNetworkTravelReplay(item,frame.Sim,frame.Source);
            item.Cancelled=true;Receive(frame);PollNetworkTravel();
            Require(actor.InteractionQueue.Added.Count==0&&!HasPendingNetworkTravel(frame.Sim,frame.Source)&&Terrain.Teleports==0,"local cancellation while plan pending must discard replay");
            Reset(2,true);actor=Fresh(1,10);item=Go(actor,220);TryQueueNetworkTravelReplay(item,frame.Sim,frame.Source);
            Stopped.Add(NetworkTravelKey(frame.Sim,frame.Source));Receive(frame);PollNetworkTravel();
            Require(actor.InteractionQueue.Added.Count==0&&!HasPendingNetworkTravel(frame.Sim,frame.Source),"terminal cancellation before A6 must discard pending replay");

            Reset(1,false);actor=Fresh(1,10);item=Go(actor,220);Sim capturedActor=actor;Terrain.GoHere capturedItem=item;
            OnWrite=delegate { capturedItem.Cancelled=true; };
            Require(!PrepareNetworkTravelAtStart(item,PlayerNetworkBase+1,11,actor)&&Terrain.Teleports==0&&Frames.Count==0,"cancel during native file yield must prevent source teleport and announcement");

            frame=OwnerPlan(220);payload=Files[NetworkTravelPath(frame.Sim,frame.Source)];
            Reset(2,true);actor=Fresh(1,10);item=Go(actor,220);TryQueueNetworkTravelReplay(item,frame.Sim,frame.Source);
            Files[NetworkTravelPath(frame.Sim,frame.Source)]=payload+"x";Receive(frame);
            ExpectFailure("TRAVEL_REPLAY",delegate { PollNetworkTravel(); },"checksum mismatch must fail before queue admission");
            Require(actor.InteractionQueue.Added.Count==0&&Terrain.Teleports==0,"tampered travel must never move actor");

            frame=OwnerPlan(220);Reset(2,true);Receive(frame);
            ExpectFailure("TRAVEL_PLAN_CONFLICT",delegate { ReceiveNetworkTravel(frame.Sim,frame.Source,frame.Checksum+1); },"two different plans for one root must fail");
            Reset(2,true);CurrentWorld="other-world";Receive(frame);
            ExpectFailure("TRAVEL_REPLAY",delegate { PollNetworkTravel(); },"cross-world travel must fail before apply");
            Reset(2,true);actor=Fresh(1,10);item=Go(actor,230);TryQueueNetworkTravelReplay(item,frame.Sim,frame.Source);Receive(frame);
            ExpectFailure("TRAVEL_REPLAY",delegate { PollNetworkTravel(); },"mismatched click destination must fail before admission");
            Reset(2,true);actor=Fresh(1,10);VisitCommunityLot different=WithActor(new VisitCommunityLot { Target=LotManager.Second },actor);
            TryQueueNetworkTravelReplay(different,frame.Sim,frame.Source);Receive(frame);
            ExpectFailure("TRAVEL_REPLAY",delegate { PollNetworkTravel(); },"wrong concrete interaction must fail before admission");

            Reset(1,false);actor=Fresh(1,10);VisitLot visit=WithActor(new VisitLot { Target=LotManager.Second },actor);
            Require(PrepareNetworkTravelAtStart(visit,PlayerNetworkBase+1,20,actor)&&Terrain.Teleports==1&&actor.LotCurrent==LotManager.Second,"residential visit must relocate before original lot checks");
            Require(World.LastParameters.MaximumSearchRadius==32&&World.LastParameters.RequiredRoomID==0,"visit point query prefers outdoor lot placement");
            Require(PrepareNetworkTravelAtStart(visit,PlayerNetworkBase+1,20,actor)&&Terrain.Teleports==1,"repeat visit start must not duplicate teleport");
            Reset(1,false);actor=Fresh(1,220);VisitCommunityLot community=WithActor(new VisitCommunityLot { Target=LotManager.Second },actor);
            Require(PrepareNetworkTravelAtStart(community,PlayerNetworkBase+1,21,actor)&&Terrain.Teleports==0,"visit already at target lot must retain original interaction");
            Reset(1,false);actor=Fresh(1,10);community=WithActor(new VisitCommunityLot { Target=LotManager.Second },actor);World.FailuresRemaining=1;
            Require(PrepareNetworkTravelAtStart(community,PlayerNetworkBase+1,22,actor)&&Terrain.Teleports==1&&LotManager.Second.RandomCalls==1&&actor.Position.x==230,"visit can use routable same-lot outdoor fallback");
            Require(World.FindCalls==2&&World.LastParameters.MaximumSearchRadius==4&&World.LastParameters.RequiredRoomID==0,"random outdoor seed must also pass footprint-aware routable FGL");
            Reset(1,false);actor=Fresh(1,10);item=Go(actor,220);World.FindSucceeds=false;
            Require(!PrepareNetworkTravelAtStart(item,PlayerNetworkBase+1,23,actor) && !MultiplayerSessionFailed &&
                IsWireActionStopped(PlayerNetworkBase+1,23) && Frames.Count==0 && Files.Count==0,
                "unroutable GoHere must stop only that action before a plan is published");
            Require(Terrain.Teleports==0&&LotManager.Second.RandomCalls==0,"failed exact click placement must not randomize");

            Reset(1,false);actor=Fresh(1,10);item=Go(actor,220);World.OverridePoint=new Vector3(20,0,20);
            Require(!PrepareNetworkTravelAtStart(item,PlayerNetworkBase+1,24,actor) && !MultiplayerSessionFailed &&
                IsWireActionStopped(PlayerNetworkBase+1,24) && Terrain.Teleports==0,"wrong lot must cancel the trip before teleport");
            Require(Terrain.Teleports==0,"wrong lot cannot be silently accepted");
            Reset(1,false);actor=Fresh(1,10);item=Go(actor,30);actor.ForwardVector=new Vector3(0,0,0);
            ExpectFailure("NETWORK_TRAVEL",delegate { PrepareNetworkTravelAtStart(item,PlayerNetworkBase+1,240,actor); },"source must reject an invalid direction before announcing a short walk");
            Require(Frames.Count==0&&Files.Count==0,"invalid source fields must never reach transport");
            Reset(1,false);actor=Fresh(1,10);item=Go(actor,30);actor.Position=Vector3.Invalid;
            ExpectFailure("NETWORK_TRAVEL",delegate { PrepareNetworkTravelAtStart(item,PlayerNetworkBase+1,241,actor); },"invalid actor origin cannot become a short-walk decision");
            Reset(1,false);actor=Fresh(1,10);item=Go(actor,30);
            ExpectFailure("NETWORK_TRAVEL",delegate { PrepareNetworkTravelAtStart(item,PlayerNetworkBase+1,0,actor); },"zero root identity cannot own a plan");
            Reset(1,false);actor=Fresh(1,10);community=WithActor(new VisitCommunityLot { Target=LotManager.Second },actor);World.FindSucceeds=false;
            Require(!PrepareNetworkTravelAtStart(community,PlayerNetworkBase+1,242,actor) && !MultiplayerSessionFailed &&
                IsWireActionStopped(PlayerNetworkBase+1,242),"no routable point anywhere on visit lot must cancel the visit");
            Require(Terrain.Teleports==0&&World.FindCalls==17&&LotManager.Second.RandomCalls==16,"failed visit fallback search must be bounded and never move actor");
            Reset(1,false);actor=Fresh(1,10);item=Go(actor,220);actor.IsRouting=true;
            Require(!PrepareNetworkTravelAtStart(item,PlayerNetworkBase+1,25,actor)&&!MultiplayerSessionFailed&&IsWireActionStopped(PlayerNetworkBase+1,25),"existing route must stop the shared action without a session fatal");
            Require(Terrain.Teleports==0&&Frames.Count==0,"must never destroy an active route or publish a teleport plan");
            Reset(1,false);actor=Fresh(1,10);item=Go(actor,220);actor.InteractionQueue.RunningInteraction=new InteractionInstance();
            Require(!PrepareNetworkTravelAtStart(item,PlayerNetworkBase+1,26,actor)&&!MultiplayerSessionFailed&&IsWireActionStopped(PlayerNetworkBase+1,26),"another running interaction must stop only the shared action");
            Reset(1,false);actor=Fresh(1,10);item=Go(actor,220);actor.Posture=new object();
            Require(!PrepareNetworkTravelAtStart(item,PlayerNetworkBase+1,27,actor)&&!MultiplayerSessionFailed&&IsWireActionStopped(PlayerNetworkBase+1,27),"unsafe posture must stop the shared action without being forcibly popped");
            Reset(1,false);actor=Fresh(1,10);item=Go(actor,220);actor.RoutingComponent.RoutingParent=new OwnedCar();
            Require(!PrepareNetworkTravelAtStart(item,PlayerNetworkBase+1,28,actor)&&!MultiplayerSessionFailed&&IsWireActionStopped(PlayerNetworkBase+1,28)&&Terrain.Teleports==0,"boarded vehicle may not be destroyed/ejected and must not cause session fatal");
            Reset(1,false);actor=Fresh(1,10);item=Go(actor,220);actor.InteractionQueue.TransitionInteraction=new InteractionInstance();
            Require(!PrepareNetworkTravelAtStart(item,PlayerNetworkBase+1,280,actor)&&!MultiplayerSessionFailed&&IsWireActionStopped(PlayerNetworkBase+1,280),"another transition must stop only the shared action");
            Require(LogLines.Exists(delegate(string line) { return line.Contains("transition=777")&&line.Contains("standing=True"); }),"blocked travel must log the individual route/posture/queue guards");
            frame=OwnerPlan(220);Reset(2,true);Receive(frame);PollNetworkTravel();actor=Fresh(1,10);item=Go(actor,220);actor.Posture=new object();
            Require(!PrepareNetworkTravelAtStart(item,frame.Sim,frame.Source,actor)&&!MultiplayerSessionFailed&&IsWireActionStopped(frame.Sim,frame.Source)&&Terrain.Teleports==0,"busy replica must also report group failure without moving or closing the session");

            Reset(1,false);actor=Fresh(1,10);item=Go(actor,220);Terrain.IgnorePosition=true;
            ExpectFailure("NETWORK_TRAVEL",delegate { PrepareNetworkTravelAtStart(item,PlayerNetworkBase+1,29,actor); },"engine rejected position must fail before original Run");
            Reset(1,false);actor=Fresh(1,10);item=Go(actor,220);Terrain.DelayLot=true;capturedActor=actor;
            Simulator.OnSleep=delegate { if(Simulator.Sleeps==3)capturedActor.LotCurrent=LotManager.Second; };
            Require(PrepareNetworkTravelAtStart(item,PlayerNetworkBase+1,30,actor)&&Simulator.Sleeps==3,"original visit checks must wait cooperatively for cached LotCurrent");
            Reset(1,false);actor=Fresh(1,10);item=Go(actor,220);Terrain.DelayLot=true;
            ExpectFailure("NETWORK_TRAVEL",delegate { PrepareNetworkTravelAtStart(item,PlayerNetworkBase+1,31,actor); },"lot bookkeeping wait must have a bound");
            Require(Simulator.Sleeps==120,"lot wait must yield at most 120 times");
            Reset(1,false);actor=Fresh(1,10);item=Go(actor,220);Terrain.DelayLot=true;capturedItem=item;
            Simulator.OnSleep=delegate { capturedItem.Cancelled=true; };
            Require(!PrepareNetworkTravelAtStart(item,PlayerNetworkBase+1,32,actor)&&Simulator.Sleeps==1&&!MultiplayerSessionFailed,"cancel while lot bookkeeping waits must not continue original callback");

            Reset(1,false);actor=Fresh(1,10);item=Go(actor,220);PublishSucceeds=false;
            ExpectFailure("NETWORK_TRAVEL",delegate { PrepareNetworkTravelAtStart(item,PlayerNetworkBase+1,33,actor); },"failed publication must prevent source teleport");
            Require(Terrain.Teleports==0,"source cannot move when peers cannot receive the plan");

            Reset(1,false);actor=Fresh(1,10);item=Go(actor,220);actor.Reserved=new OwnedCar();actor.Preferred=new OwnedCar();
            Route route=new Route();route.SetOption(Route.RouteOption.EnablePlanningAsCar,true);route.SetOption(Route.RouteOption.DisablePlanningAsPedestrian,true);
            PlayerPrePlanRoutePolicy(route,item.Destination,actor,"walk",LotManager.First,LotManager.Second);
            Require(!route.GetOption(Route.RouteOption.EnablePlanningAsCar)&&!route.GetOption(Route.RouteOption.DisablePlanningAsPedestrian),"travel route must avoid taxi and owned-car branches even with a reserved car");
            actor.CurrentInteraction=new InteractionInstance();route.SetOption(Route.RouteOption.EnablePlanningAsCar,true);
            PlayerPrePlanRoutePolicy(route,new Vector3(220,0,20),actor,"walk",LotManager.First,LotManager.Second);
            Require(route.GetOption(Route.RouteOption.EnablePlanningAsCar),"other commands retain available personal vehicle routing");
            actor.Reserved=null;actor.Preferred=null;
            PlayerPrePlanRoutePolicy(route,new Vector3(220,0,20),actor,"walk",LotManager.First,LotManager.Second);
            Require(!route.GetOption(Route.RouteOption.EnablePlanningAsCar),"other commands without personal vehicle retain foot-only policy");
            actor.CurrentInteraction=item;actor.RoutingComponent.RoutingParent=new OwnedCar { Driver=actor };route.SetOption(Route.RouteOption.EnablePlanningAsCar,true);
            PlayerPrePlanRoutePolicy(route,item.Destination,actor,"walk",LotManager.First,LotManager.Second);
            Require(route.GetOption(Route.RouteOption.EnablePlanningAsCar),"route hook must not eject already-boarded actor");

            frame=OwnerPlan(220);Reset(2,true);actor=Fresh(1,10);item=Go(actor,220);actor.InteractionQueue.Accept=false;
            TryQueueNetworkTravelReplay(item,frame.Sim,frame.Source);Receive(frame);
            ExpectFailure("TRAVEL_REPLAY",delegate { PollNetworkTravel(); },"rejected prepared replay must surface failure");
            Require(!sApplyingRemote,"failed queue admission must restore remote guard");
            StopNetworkTravel();Require(!HasPendingNetworkTravel(frame.Sim,frame.Source)&&sNetworkTravelPlans.Count==0&&sNetworkTravelIncoming.Count==0,"stop must release all session travel state");
            Reset(2,true);actor=Fresh(1,10);item=Go(actor,220);TryQueueNetworkTravelReplay(item,frame.Sim,frame.Source);
            Require(sNetworkTravelPending[0].Deadline==DateTime.MinValue,"queued source has no plan deadline before it starts");
            ObserveNetworkTravelLifecycle(frame.Sim,frame.Source,1);
            Require(sNetworkTravelPending[0].Deadline>DateTime.UtcNow,"source start must arm a bounded plan deadline");
            sNetworkTravelPending[0].Deadline=DateTime.UtcNow.AddSeconds(-1);
            ExpectFailure("TRAVEL_PLAN_TIMEOUT",delegate { PollNetworkTravel(); },"missing A6 after source start must produce visible session failure");
            Require(actor.InteractionQueue.Added.Count==0&&Terrain.Teleports==0,"timed-out plan cannot start or move the replay");
            Reset(2,true);actor=Fresh(1,10);item=Go(actor,220);ObserveNetworkTravelLifecycle(frame.Sim,frame.Source,2);
            TryQueueNetworkTravelReplay(item,frame.Sim,frame.Source);
            Require(sNetworkTravelPending[0].Deadline!=DateTime.MinValue,"owner completion before B0 must preserve plan deadline");
            sNetworkTravelPending[0].Deadline=DateTime.UtcNow.AddSeconds(-1);Receive(frame);PollNetworkTravel();
            Require(!MultiplayerSessionFailed&&actor.InteractionQueue.Added.Count==1,"complete authoritative plan wins over deadline in same poll");
            Reset(2,true);for(ulong hint=1;hint<200;hint++)ObserveNetworkTravelLifecycle(frame.Sim,hint,1);
            Require(sNetworkTravelOwnerStarts.Count==128,"early source-start hints must have a memory bound");
            StopNetworkTravel();Require(sNetworkTravelOwnerStarts.Count==0,"session stop must clear travel timing hints");
            Console.WriteLine("NetworkTravelHarness: "+Checks+" checks passed; production travel and routing policy executed without game.");
        }
    }
}
public static class Program { public static int Main() { try { TS3MultiplayerObservation.Bootstrap.RunTests();return 0; }catch(Exception ex) { Console.Error.WriteLine(ex);return 1; } } }
