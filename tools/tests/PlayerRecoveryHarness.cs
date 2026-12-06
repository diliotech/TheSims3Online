using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Core;
using Sims3.SimIFace;
using Sims3.SimIFace.CAS;
using Sims3.SimIFace.CustomContent;

namespace Sims3.SimIFace
{
    public struct Vector3 { public float x,y,z; public Vector3(float a,float b,float c){x=a;y=b;z=c;} }
}
namespace Sims3.SimIFace.CAS { public enum OutfitCategories { Everyday=1,Sleep=2 } }
namespace Sims3.Gameplay.Interactions { public sealed class InteractionInstance { } }
namespace Sims3.Gameplay.CAS
{
    public sealed class SimDescription { public ulong SimDescriptionId; public Household Household; public Sim CreatedSim; }
}
namespace Sims3.Gameplay.Actors
{
    public sealed class Sim
    {
        public sealed class Queue { public readonly List<Sims3.Gameplay.Interactions.InteractionInstance> Items=new List<Sims3.Gameplay.Interactions.InteractionInstance>(); }
        public sealed class Routing { public object RoutingParent; }
        public SimDescription SimDescription;
        public Household Household { get { return SimDescription.Household; } }
        public Vector3 Position,ForwardVector=new Vector3(0,0,1);
        public OutfitCategories CurrentOutfitCategory=OutfitCategories.Everyday;
        public int CurrentOutfitIndex;
        public object Inventory=new object();
        public Lot LotCurrent {get{return LotManager.GetLotAtPoint(Position);}}
        public bool Safe=true;
        public bool HasBeenDestroyed,IsRouting;
        public readonly object Standing=new object();
        public object Posture;
        public Queue InteractionQueue=new Queue();
        public Routing RoutingComponent=new Routing();
        public Sim(){Posture=Standing;}
        public void SetPosition(Vector3 value){Position=value;}
        public void SetForward(Vector3 value){ForwardVector=value;}
        public bool SwitchToOutfitWithoutSpin(OutfitCategories value,int index){CurrentOutfitCategory=value;CurrentOutfitIndex=index;return true;}
    }
}
namespace Sims3.Gameplay.Core
{
    public sealed class Household
    {
        public string BioText;
        public readonly List<SimDescription> SimDescriptions=new List<SimDescription>();
        public int FamilyFunds;
        public bool Destroyed;
        public void Destroy(){Destroyed=true;}
        public void SetFamilyFunds(int value,bool test){FamilyFunds=value;}
    }
    public sealed class Lot
    {
        public ulong LotId;
        public bool IsResidentialLot=true,IsWorldLot;
        public Household Household;
        public void MoveIn(Household value){Household=value;}
    }
    public static class LotManager
    {
        public static readonly List<Lot> AllLots=new List<Lot>();
        public static Lot GetLotAtPoint(Vector3 point){return point.x<0?null:AllLots[0];}
    }
}
namespace Sims3.SimIFace.CustomContent
{
    public sealed class HouseholdContents { public Household Household; }
    public static class DownloadContent
    {
        public static Household Next;
        public static int Imports,Deletes;
        public static ulong ImportHouseholdContentsFromExportBin(string file){++Imports;return 55;}
        public static bool ImportHouseholdContents(HouseholdContents contents,ulong id){contents.Household=Next;return true;}
        public static void DeleteHouseholdContents(ulong id){++Deletes;}
    }
}
namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private static string FishingProgress(SimDescription sim) { return null; }
        private const ulong PlayerNetworkBase=0x5453335000000000;
        private static bool PlayerNetworkTransportEnabled=true,PlayerModeEnabled=true,MultiplayerSessionFailed,NetworkClockReadyForCommand=true;
        private static bool sPlayerSelected {get{return BootstrapReady;}}
        private static bool sPlayerExported {get{return BootstrapReady;}}
        private static bool PlayerBootstrapComplete {get{return BootstrapReady&&PlayerRecoveryApplied&&sPendingPlayerImports.Count==0;}}
        private static bool BootstrapReady=true;
        private static int sPlayerSlot=1;
        private static string sPlayerSessionDirectory="C:\\private-cache\\room",sPlayerLibrary="C:\\library",sPlayerSessionName="room";
        private static bool sNetworkInventoryStarted=true,sNetworkInventoryHasFingerprint=true,InventoryAvailable=true;
        private static ulong sNetworkInventoryPublishedGeneration=(1UL<<32)|3,sNetworkInventoryFingerprint=9;
        private static readonly Dictionary<int,SimDescription> sPlayerSims=new Dictionary<int,SimDescription>();
        private static readonly Dictionary<int,Household> sPlayerHouseholds=new Dictionary<int,Household>();
        private static readonly Dictionary<int,Lot> sPlayerLots=new Dictionary<int,Lot>();
        private static readonly Dictionary<int,bool> sDisconnectedPlayerSlots=new Dictionary<int,bool>(),sPlayerPlaced=new Dictionary<int,bool>(),sPlayerArrivalEffects=new Dictionary<int,bool>(),sPendingPlayerImports=new Dictionary<int,bool>();
        private static readonly Dictionary<int,Vector3> sPlayerSpawnPositions=new Dictionary<int,Vector3>(),sPlayerSpawnForwards=new Dictionary<int,Vector3>();
        private static readonly Dictionary<string,string> Files=new Dictionary<string,string>();
        private static readonly HashSet<string> CheckpointDirectories=new HashSet<string>();
        private static readonly List<string> CheckpointOperations=new List<string>();
        private static bool CheckpointDirectoryAvailable=true;
        private static int CheckpointDirectoryAttempts;
        private sealed class WireAction {public bool Released,Started;public readonly List<ulong> Participants=new List<ulong>();}
        private static readonly Dictionary<string,WireAction> sWireActions=new Dictionary<string,WireAction>();
        private static bool IsLocalPlayerSim(SimDescription actor){return true;}
        private static bool InventoryHasInUseItems(object inventory){return false;}
        private static List<Sims3.Gameplay.Interactions.InteractionInstance> SnapshotWireQueue(Sim actor){return actor.InteractionQueue.Items;}
        private static WireAction MatchWireMember(Sim actor,Sims3.Gameplay.Interactions.InteractionInstance item){foreach(WireAction action in sWireActions.Values)return action;return null;}
        private static int Changes,Disconnects,Queues,RestoreCalls,Exports,Checks,SafetyChecks;
        private static readonly List<uint> Sent=new List<uint>();
        private static string Failure;
        private static Action DuringCopy;
        private static bool NativeCreateDirectory(string path)
        {
            ++CheckpointDirectoryAttempts;CheckpointOperations.Add("mkdir:"+path);
            if(!CheckpointDirectoryAvailable)return false;
            CheckpointDirectories.Add(path);return true;
        }
        private static bool NativeCopyFile(string from,string to){Files[to]=Files[from];if(DuringCopy!=null)DuringCopy();return true;}
        private static bool IsPlayerDisconnected(int slot){return sDisconnectedPlayerSlots.ContainsKey(slot);}
        private static bool PlayerFileExists(string path){return Files.ContainsKey(path);}
        private static uint NativeFileRequest(uint op,string source,string target){return Files.ContainsKey(source)?0U:0xffffffff;}
        private static string ReadInteractionPayloadFile(string file){return Files[file];}
        private static string PlayerMarker(int slot){return "marker-"+slot;}
        private static bool PlayerStateVectorsValid(Vector3 position,Vector3 forward){return !Single.IsNaN(position.x)&&forward.z==1;}
        private static bool PlayerStateOutfitExists(Sim actor,OutfitCategories category,int index){return category==OutfitCategories.Sleep&&index==0;}
        private static float PlayerStateDistanceSquared(Vector3 a,Vector3 b){return(a.x-b.x)*(a.x-b.x)+(a.y-b.y)*(a.y-b.y)+(a.z-b.z)*(a.z-b.z);}
        private static bool PlayerStateCanReconcile(Sim actor){++SafetyChecks;return actor.Safe;}
        private static bool CanCommitNetworkInventory(Sim actor){++SafetyChecks;return InventoryAvailable&&(actor.Safe||PlayerRecoveryPreparationSafe(actor));}
        private static bool RestoreOwnNetworkInventory(Sim actor,ulong generation,string manifest,string package){++RestoreCalls;return true;}
        private static void OnPlayerIncarnationChanged(int slot,ulong old,ulong next){++Changes;}
        private static void ReceivePlayerDisconnect(ulong sim){++Disconnects;sPlayerSims.Remove((int)(sim-PlayerNetworkBase));sPlayerHouseholds.Remove((int)(sim-PlayerNetworkBase));sPlayerLots.Remove((int)(sim-PlayerNetworkBase));}
        private static void ResetNetworkInventoryOwner(ulong sim){}
        private static void QueuePlayerBootstrapTask(){++Queues;}
        private static void Log(string text){}
        private static void FailMultiplayerSession(string code,string message){Failure=code;MultiplayerSessionFailed=true;}
        private static bool PublishShared(uint type,ulong sim,ulong actor,ulong target){Sent.Add(type);return true;}
        private static void PublishPlayerStateSnapshot(Sim actor){}
        private static ulong NetworkSimId(SimDescription description){return PlayerNetworkBase+(ulong)sPlayerSlot;}
        private static ulong LogicalNetworkInventoryDigest(Sim actor){return 88;}
        private static ulong FingerprintNetworkInventory(object inventory){return 9;}
        private static void ExportPlayerHouseholdPackage(Household house,string path)
        {
            // Match NativeCopyFile's real precondition: the parent cache
            // directory must exist before a package can be copied into it.
            string parent=path.Substring(0,path.LastIndexOf('\\'));
            if(!CheckpointDirectories.Contains(parent))throw new InvalidOperationException("fixture export parent directory is missing");
            CheckpointOperations.Add("export:"+path);++Exports;Files[path]="family";
        }
        private static void WriteInteractionPayloadFile(string path,string text){Files[path]=text;}
        private static ulong WireHash(string text){ulong value=14695981039346656037;unchecked{foreach(char c in text){value^=c;value*=1099511628211;}}return value;}
        private sealed class WireWriter
        {
            public readonly StringBuilder Text=new StringBuilder();
            public void Token(string value){Text.Append(value.Length).Append(':').Append(value);}
        }
        private sealed class WireReader
        {
            private string Text;private int Index;
            public WireReader(string value){Text=value;}
            public string Token(){int colon=Text.IndexOf(':',Index),length=Int32.Parse(Text.Substring(Index,colon-Index));Index=colon+1;string value=Text.Substring(Index,length);Index+=length;return value;}
            public void End(){if(Index!=Text.Length)throw new Exception("trailing tokens");}
        }
        private static ulong FloatPair(float left,float right)
        {return (ulong)BitConverter.ToUInt32(BitConverter.GetBytes(left),0)|((ulong)BitConverter.ToUInt32(BitConverter.GetBytes(right),0)<<32);}
        private static string Boot(bool restore,ulong incarnation,bool absentPeer=false,ulong lot=1)
        {
            WireWriter writer=new WireWriter();
            string[] values={"TS3BOOT2",incarnation.ToString(),restore?"1":"0",restore?"4294967300":"0",restore?"checkpoints/old.package":"",restore?"inventory/old.wire":"",restore?"inventory/old.package":"",restore?"4294967299":"0",restore?"12345":"-1",FloatPair(15,0).ToString(),((ulong)BitConverter.ToUInt32(BitConverter.GetBytes(20f),0)).ToString(),FloatPair(0,1).ToString(),"0","1",(1UL<<16).ToString(),incarnation.ToString(),"1",absentPeer?"0":"1","0","",absentPeer?"":"checkpoints/peer.package"};
            values[13]=lot.ToString(CultureInfo.InvariantCulture);
            foreach(string value in values)writer.Token(value);return writer.Text.ToString();
        }
        private static Sim Actor()
        {Household house=new Household{BioText="marker-1"};SimDescription description=new SimDescription{SimDescriptionId=800,Household=house};house.SimDescriptions.Add(description);Sim actor=new Sim{SimDescription=description};description.CreatedSim=actor;return actor;}
        private static void Reset()
        {
            StopPlayerRecovery();Files.Clear();sPlayerSims.Clear();sPlayerHouseholds.Clear();sPlayerLots.Clear();sDisconnectedPlayerSlots.Clear();sPendingPlayerImports.Clear();Sent.Clear();sWireActions.Clear();
            LotManager.AllLots.Clear();LotManager.AllLots.Add(new Lot{LotId=1});LotManager.AllLots.Add(new Lot{LotId=2});sPlayerLots[1]=LotManager.AllLots[0];sPlayerLots[2]=LotManager.AllLots[1];
            MultiplayerSessionFailed=false;PlayerNetworkTransportEnabled=true;PlayerModeEnabled=true;NetworkClockReadyForCommand=true;BootstrapReady=true;sPlayerSlot=1;Changes=Disconnects=Queues=RestoreCalls=Exports=SafetyChecks=0;Failure=null;
            DownloadContent.Imports=DownloadContent.Deletes=0;
            DuringCopy=null;InventoryAvailable=true;
            CheckpointDirectories.Clear();CheckpointOperations.Clear();CheckpointDirectoryAvailable=true;CheckpointDirectoryAttempts=0;
        }
        private static void Require(bool value,string message){++Checks;if(!value)throw new Exception(message);}
        public static void RunTests()
        {
            Reset();Files[sPlayerSessionDirectory+"\\client-bootstrap.wire"]=Boot(false,1);LoadPlayerRecoveryBootstrap();
            Require(OwnPlayerIncarnation==1&&EpochRevision(5040)==4294972336UL,"initial identity composed with incarnation");
            Require(!sPlayerRestoring&&PlayerRecoveryApplied,"fresh client must create a fresh Sim");
            Require(!PlayerExpectedConnected(2)&&PeerPlayerFamilyKey(2)=="checkpoints/peer.package","offline peer and latest peer family are restored from bootstrap");
            Require(!EnsurePlayerRecoveryReady()&&Sent.Count==0,"fresh client requires a confirmed checkpoint before ready");
            Sim firstActor=Actor();sPlayerSims[1]=firstActor.SimDescription;
            WireAction waiting=new WireAction();waiting.Participants.Add(PlayerNetworkBase+1);sWireActions["initial"]=waiting;
            firstActor.InteractionQueue.Items.Add(new Sims3.Gameplay.Interactions.InteractionInstance());firstActor.Safe=false;
            Require(PlayerRecoveryPreparationSafe(firstActor),"unstarted waiting prelude cannot deadlock the initial checkpoint");
            waiting.Started=true;Require(!PlayerRecoveryPreparationSafe(firstActor),"started actions cannot be snapshotted under the initial exception");waiting.Started=false;
            PollPlayerRecovery();ReceivePlayerCheckpoint(PlayerNetworkBase+1,sPlayerCheckpointPending,sPlayerCheckpointPendingChecksum);
            Require(EnsurePlayerRecoveryReady()&&Sent[Sent.Count-1]==PlayerRecoveryReady,"checkpoint acknowledgement releases ready before action admission");
            int sentCount=Sent.Count;EnsurePlayerRecoveryReady();Require(Sent.Count==sentCount,"ready must be idempotent");
            Reset();Files[sPlayerSessionDirectory+"\\client-bootstrap.wire"]=Boot(false,1,true);LoadPlayerRecoveryBootstrap();
            Require(PlayerIncarnation(2)==0&&!PlayerExpectedConnected(2),"unassigned peer starts at zero instead of impersonating the first incarnation");
            sDisconnectedPlayerSlots[2]=true;
            ReceivePlayerRejoined(PlayerNetworkBase+2,1,0);
            Require(PlayerIncarnation(2)==1&&!IsPlayerDisconnected(2)&&sPendingPlayerImports.ContainsKey(2)&&Queues==1,"first peer announcement activates a player who joined after bootstrap");
            ReceivePlayerRejoined(PlayerNetworkBase+2,1,0);Require(Queues==1&&Changes==1,"repeated first-join control never creates a duplicate import");
            Reset();Files[sPlayerSessionDirectory+"\\client-bootstrap.wire"]=Boot(true,2,false,2);
            bool refusedLot=false;
            try {LoadPlayerRecoveryBootstrap();} catch(InvalidOperationException e){refusedLot=e.Message.Contains("saved lot");}
            Require(refusedLot,"inconsistent saved lot rejected before Sim creation");
            Reset();Files[sPlayerSessionDirectory+"\\client-bootstrap.wire"]=Boot(true,2);LoadPlayerRecoveryBootstrap();
            Require(OwnPlayerIncarnation==2&&EpochRevision(5040)==8589939632UL,"resumed VM interaction IDs cannot collide with previous VM");
            Require(sPlayerRestoring&&!PlayerRecoveryApplied&&!EnsurePlayerRecoveryReady(),"restoration gates ready/manual actions");
            Sim actor=Actor();actor.Safe=false;Require(!ApplyOwnPlayerRecovery(actor)&&RestoreCalls==0,"unsafe Sim cannot apply recovery");
            actor.Safe=true;Require(ApplyOwnPlayerRecovery(actor)&&RestoreCalls==1,"safe recovery applies inventory exactly once");
            Require(actor.Household.FamilyFunds==12345&&actor.Position.x==15&&actor.Position.z==20&&actor.ForwardVector.z==1&&actor.CurrentOutfitCategory==OutfitCategories.Sleep,"funds transform outfit restore to server checkpoint");
            ApplyOwnPlayerRecovery(actor);Require(RestoreCalls==1,"repeated bootstrap cannot duplicate items");
            Require(EnsurePlayerRecoveryReady()&&Sent.Count==1,"fully restored player can become ready");
            Files[RecoveryArtifactPath(sOwnRecovery.FamilyKey)]="family bytes";DownloadContent.Next=actor.Household;
            SimDescription imported=ImportStoredPlayerHousehold(1,RecoveryArtifactPath(sOwnRecovery.FamilyKey));
            Require(imported==actor.SimDescription&&DownloadContent.Imports==1,"restore imports original singleton description");
            ImportStoredPlayerHousehold(1,RecoveryArtifactPath(sOwnRecovery.FamilyKey));Require(DownloadContent.Imports==1,"repeat bootstrap never imports duplicate family");
            Require(DownloadContent.Deletes==0,"import resource store remains alive for the actual Sim");
            ReleaseImportedPlayerContent(1);Require(DownloadContent.Deletes==1,"resource store released only after departure cleanup");
            sDisconnectedPlayerSlots[2]=true;
            ReceivePlayerRejoined(PlayerNetworkBase+2,2,5);Require(PlayerIncarnation(2)==2&&!sDisconnectedPlayerSlots.ContainsKey(2)&&sPendingPlayerImports.ContainsKey(2)&&Changes==1,"new incarnation clears old departure and schedules exactly one peer import");
            ReceivePlayerRejoined(PlayerNetworkBase+2,2,5);ReceivePlayerRejoined(PlayerNetworkBase+2,1,3);Require(Changes==1,"duplicate and older rejoin controls do nothing");
            ReceivePlayerRejoined(PlayerNetworkBase+1,3,8);Require(MultiplayerSessionFailed&&Failure=="RECOVERY_REPLACED_CLIENT","old live client cannot adopt a replacement connection");
            Reset();Files[sPlayerSessionDirectory+"\\client-bootstrap.wire"]=Boot(false,1);LoadPlayerRecoveryBootstrap();actor=Actor();sPlayerSims[1]=actor.SimDescription;
            PollPlayerRecovery();Require(Exports==1&&sPlayerCheckpointPending!=0&&Files.ContainsKey(RecoveryArtifactPath("checkpoints/"+(PlayerNetworkBase+1)+"-"+sPlayerCheckpointPending+".wire")),"safe idle checkpoint publishes native family and complete manifest");
            Require(CheckpointDirectoryAttempts==1&&CheckpointOperations.Count==2&&
                CheckpointOperations[0]=="mkdir:"+RecoveryArtifactPath("checkpoints")&&CheckpointOperations[1].StartsWith("export:"),
                "first checkpoint creates its private cache directory before exporting or copying the package");
            int beforeSafety=SafetyChecks;for(int poll=0;poll<10000;++poll)PollPlayerRecovery();
#if PLAYER_RECOVERY_PERF
            Console.WriteLine("Recovery poll benchmark: phase=pending pumps=10000 safetyChecks="+(SafetyChecks-beforeSafety));
#else
            Require(SafetyChecks==beforeSafety&&Exports==1,"pending checkpoint avoids unused safety scans in every pump");
#endif
            ulong pending=sPlayerCheckpointPending;ReceivePlayerCheckpoint(PlayerNetworkBase+1,pending,sPlayerCheckpointPendingChecksum);Require(sPlayerCheckpointCommitted==pending&&sPlayerCheckpointPending==0,"only server confirmation commits checkpoint");
            PollPlayerRecovery();Require(Exports==1,"periodic export is bounded");
            beforeSafety=SafetyChecks;for(int poll=0;poll<10000;++poll)PollPlayerRecovery();
#if PLAYER_RECOVERY_PERF
            Console.WriteLine("Recovery poll benchmark: phase=timer-hot pumps=10000 safetyChecks="+(SafetyChecks-beforeSafety));
#else
            Require(SafetyChecks==beforeSafety&&Exports==1,"not-yet-due checkpoint avoids unused safety scans without changing its interval");
#endif
            RequestPlayerRecoveryCheckpoint();PollPlayerRecovery();Require(Exports==2,"server action completion can request immediate idle checkpoint");
            ReceivePlayerCheckpoint(PlayerNetworkBase+1,sPlayerCheckpointPending,0);Require(sPlayerCheckpointPending==0&&!MultiplayerSessionFailed,"transient server refusal releases pending checkpoint without fatal");
            RequestPlayerRecoveryCheckpoint();PollPlayerRecovery();Require(Exports==3,"refused checkpoint can be retried with a fresh immutable revision");
            ReceivePlayerCheckpoint(PlayerNetworkBase+1,sPlayerCheckpointPending,1);Require(MultiplayerSessionFailed&&Failure=="RECOVERY_CHECKPOINT_COMMIT","wrong checkpoint echo is fatal instead of silently accepting different state");
            Require(PlayerFamilyKey(1)=="player-1-1.package","family artifacts include incarnation");
            bool traversal=false;try{RecoveryArtifactPath("../outside");}catch(InvalidOperationException){traversal=true;}Require(traversal,"recovery key cannot escape private cache");
            Reset();Files[sPlayerSessionDirectory+"\\client-bootstrap.wire"]=Boot(false,1);LoadPlayerRecoveryBootstrap();
            string oldFamily=RecoveryArtifactPath(PlayerFamilyKey(2));Files[oldFamily]="old family";
            DuringCopy=delegate{sPlayerIncarnations[2]=2;};
            Require(ImportStoredPlayerHousehold(2,oldFamily)==null&&DownloadContent.Imports==0&&!sPlayerSims.ContainsKey(2),"incarnation change during file IO must abandon old family before native import");

            Reset();Files[sPlayerSessionDirectory+"\\client-bootstrap.wire"]=Boot(false,1);LoadPlayerRecoveryBootstrap();
            actor=Actor();sPlayerSims[1]=actor.SimDescription;CheckpointDirectoryAvailable=false;
            bool directoryFailure=false;
            try{PollPlayerRecovery();}catch(InvalidOperationException error){directoryFailure=error.Message=="native checkpoint directory creation failed";}
            Require(directoryFailure&&CheckpointDirectoryAttempts==1,"checkpoint directory failure reports its explicit cause");
            Require(Exports==0&&CheckpointOperations.Count==1,"failed mkdir cannot attempt a native family export or package copy");
            Require(sPlayerCheckpointPending==0&&sPlayerCheckpointPendingChecksum==0&&Sent.Count==0,
                "failed mkdir cannot publish or leave a pending checkpoint");
            Require(!sPlayerCheckpointPublishing,"failed checkpoint directory creation releases the publication guard");
            bool checkpointArtifact=false;
            foreach(string file in Files.Keys)if(file.StartsWith(RecoveryArtifactPath("checkpoints")+"\\"))checkpointArtifact=true;
            Require(!checkpointArtifact,"failed mkdir leaves neither package nor manifest checkpoint artifacts");
            Reset();Files[sPlayerSessionDirectory+"\\client-bootstrap.wire"]=Boot(false,1);LoadPlayerRecoveryBootstrap();
            actor=Actor();sPlayerSims[1]=actor.SimDescription;
            PollPlayerRecovery();
            ReceivePlayerCheckpoint(PlayerNetworkBase+1,sPlayerCheckpointPending,sPlayerCheckpointPendingChecksum);
            Require(EnsurePlayerRecoveryReady(),"original player published READY");
            ReceivePlayerRejoined(PlayerNetworkBase+2,2,99);
            Require(!PlayerBootstrapComplete&&sPendingPlayerImports.ContainsKey(2),"peer loading blocks interaction bootstrap");
            RequestPlayerRecoveryCheckpoint();PollPlayerRecovery();
            Require(Exports==1,"peer-loading exception is unavailable before server READY echo");
            ReceivePlayerRecovery(PlayerRecoveryReady,PlayerNetworkBase+1,OwnPlayerIncarnation,0);
            actor.Safe=false;PollPlayerRecovery();Require(Exports==1,"busy owner cannot checkpoint while peer loads");
            actor.Safe=true;NetworkClockReadyForCommand=false;PollPlayerRecovery();Require(Exports==1,"stale clock still blocks a survivor's checkpoint");
            NetworkClockReadyForCommand=true;InventoryAvailable=false;PollPlayerRecovery();Require(Exports==1,"an in-use inventory is never exported while a peer loads");
            InventoryAvailable=true;PollPlayerRecovery();
            Require(Exports==2&&sPlayerCheckpointPending!=0,"idle established player can checkpoint while returning peer is still loading");
            Require(!PlayerBootstrapComplete,"checkpoint did not admit commands or finish the loading peer's bootstrap");
            Console.WriteLine("Player recovery: "+Checks+" checks passed using production bootstrap/restore/checkpoint/control code; no game launched.");
        }
    }
}
public static class Program { public static int Main(){try{TS3MultiplayerObservation.Bootstrap.RunTests();return 0;}catch(Exception error){Console.Error.WriteLine(error);return 1;}} }
