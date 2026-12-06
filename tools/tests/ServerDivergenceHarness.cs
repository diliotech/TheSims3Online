using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Core;
using Sims3.SimIFace;
using Sims3.Gameplay.Skills;

namespace Sims3.Gameplay.Skills
{
    public enum SkillNames { Fishing = 8 }
    public sealed class Fishing
    {
        public int SkillLevel, mNumberFishCaught;
        public float SkillPoints;
    }
    public sealed class SkillManager
    {
        public Fishing Fishing;
        public T GetSkill<T>(SkillNames name) where T : class { return Fishing as T; }
    }
}

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private static ulong OwnPlayerIncarnation=1;
        private static readonly Dictionary<int,ulong> Incarnations=new Dictionary<int,ulong>();
        private static readonly HashSet<ulong> Disconnected=new HashSet<ulong>();
        private static readonly Dictionary<ulong,ulong> Generations=new Dictionary<ulong,ulong>(),Digests=new Dictionary<ulong,ulong>();
        private static readonly Dictionary<string,string> Payloads=new Dictionary<string,string>();
        private static readonly Dictionary<ulong,ulong> sInteractionTraceReceived=new Dictionary<ulong,ulong>(),sInteractionTraceReceivedHashes=new Dictionary<ulong,ulong>();
        private static readonly Dictionary<ulong,object> sPlayerFundsSnapshots=new Dictionary<ulong,object>();
        private sealed class PlayerRelationshipSnapshot { public ulong A,B; }
        private static readonly Dictionary<string,PlayerRelationshipSnapshot> sPlayerRelationshipSnapshots=new Dictionary<string,PlayerRelationshipSnapshot>();
        private static readonly Dictionary<string,ulong> sPlayerRelationshipReporterSequences=new Dictionary<string,ulong>();
        private static bool PlayerBootstrapComplete=true,PlayerRecoveryApplied=true,InventoryMayCommit=true;
        private static string sPlayerSessionDirectory="fixture";
        private static int InventoryRequests,Checks;
        private static void ResetWireOwnerForIncarnation(ulong sim) { }
        private static ulong PlayerIncarnation(int slot) { ulong value;return Incarnations.TryGetValue(slot,out value)?value:1; }
        private static ulong EpochRevision(ulong sequence) { return (OwnPlayerIncarnation<<32)|sequence; }
        private static bool IsPlayerDisconnected(ulong sim) { return Disconnected.Contains(sim); }
        private static string RecoveryArtifactPath(string key)
        { if(key.Contains("..")||key.Contains(":"))throw new Exception("bad key");return sPlayerSessionDirectory+"\\"+key.Replace('/','\\'); }
        private static ulong LogicalNetworkInventoryDigest(Sim actor)
        { ulong value;return Digests.TryGetValue(NetworkSimId(actor.SimDescription),out value)?value:10; }
        private static ulong AppliedNetworkInventoryGeneration(ulong sim) { ulong value;return Generations.TryGetValue(sim,out value)?value:0; }
        private static bool RequestCanonicalInventoryRepair(ulong sim,ulong generation,ulong checksum)
        {
            ++InventoryRequests;if(!InventoryMayCommit)return false;
            Generations[sim]=generation;Digests[sim]=10;return true;
        }
        private static bool NativeCreateDirectory(string path) { return true; }
        private static void WriteInteractionPayloadFile(string path,string payload) { Payloads[path]=payload; }
        private static string ReadInteractionPayloadFile(string path) { return Payloads[path]; }
        private static bool PublishShared(uint type,ulong sim,ulong first,ulong second)
        { Frames.Add(new Frame { Type=type,Sim=sim,First=first,Second=second });return true; }
        private static ulong WireHash(string value)
        { ulong hash=14695981039346656037UL;unchecked { foreach(char letter in value)hash=(hash^letter)*1099511628211UL; }return hash; }
        private sealed class WireWriter
        {
            public readonly StringBuilder Text=new StringBuilder();
            public void Token(string value) { Text.Append(value.Length).Append(':').Append(value); }
        }
        private sealed class WireReader
        {
            private string Text;private int Index;
            public WireReader(string text) { Text=text; }
            public string Token() { int colon=Text.IndexOf(':',Index);int size=Int32.Parse(Text.Substring(Index,colon-Index));Index=colon+1;string value=Text.Substring(Index,size);Index+=size;return value; }
            public void End() { if(Index!=Text.Length)throw new Exception("trailing bytes"); }
        }
        private static void Check(bool value,string message) { ++Checks;Require(value,message); }
        private static void ResetDivergence(out Sim owner,out Sim replica)
        {
            owner=Fresh(1);replica=Fresh(2);Reset(owner,replica);ResetServerDivergence();PlayerNetworkTransportEnabled=true;
            OwnPlayerIncarnation=1;Incarnations.Clear();Disconnected.Clear();Generations.Clear();Digests.Clear();Payloads.Clear();
            InventoryRequests=0;InventoryMayCommit=PlayerBootstrapComplete=PlayerRecoveryApplied=true;
            Generations[NetworkSimId(owner.SimDescription)]=(1UL<<32)|1;Generations[NetworkSimId(replica.SimDescription)]=(1UL<<32)|1;
            sServerReportAt=DateTime.MaxValue;
        }
        private static string Repair(Sim actor,ulong revision,uint sequence,ulong generation,string digest)
        {
            ulong sim=NetworkSimId(actor.SimDescription);
            WireWriter writer=new WireWriter();
            foreach(string token in new string[] { "TS3REPAIR1",sim.ToString(),revision.ToString(),generation.ToString(),"inventory/x.wire","inventory/x.package","7777",
                Pair(120,2).ToString(),(((ulong)sequence<<32)|Bit(10)).ToString(),Pair(1,0).ToString(),((ulong)sequence<<32).ToString(),
                "2",(((ulong)sequence<<32)|(18UL<<16)|2).ToString(),digest })writer.Token(token);
            string text=writer.Text.ToString();Payloads[sPlayerSessionDirectory+"\\control\\repair-"+sim+"-"+revision+".wire"]=text;
            Payloads[RecoveryArtifactPath("inventory/x.wire")]="inventory manifest";
            return text;
        }
        private static unsafe uint Bit(float value) { return *(uint*)&value; }
        private static void SendFishingRepair(Sim actor, ulong revision, ulong generation, uint state, string expected, string desired)
        {
            ulong sim = NetworkSimId(actor.SimDescription);
            WireWriter writer = new WireWriter();
            foreach (string token in new string[] { "TS3FISHXP1", sim.ToString(), revision.ToString(), generation.ToString(),
                state.ToString(), expected, desired }) writer.Token(token);
            string payload = writer.Text.ToString();
            Payloads[sPlayerSessionDirectory+"\\control\\repair-"+sim+"-"+revision+".wire"] = payload;
            ReceiveServerRepair(sim, revision, WireHash(payload));
        }
        private static void PollRepair(int count) { for(int index=0;index<count;++index) {++sPlayerStatePumps;PollServerDivergence();} }

        public static void RunServerDivergenceTests()
        {
            Sim owner,replica;ResetDivergence(out owner,out replica);ulong sim=NetworkSimId(replica.SimDescription),generation=(1UL<<32)|1;
            string payload=Repair(replica,1,7,generation,"10");ReceiveServerRepair(sim,1,WireHash(payload));
            replica.CurrentInteraction=new Sims3.Gameplay.Interactions.InteractionInstance();PollRepair(3);
            Check(replica.PositionSets==0&&replica.OutfitSets==0&&replica.SimDescription.Household.Sets==0,"repair may not mutate transform/outfit/funds during manual action");
            replica.CurrentInteraction=null;PollRepair(12);
            Check(replica.PositionSets==1&&replica.Position.x==120&&replica.CurrentOutfitIndex==2&&replica.SimDescription.Household.FamilyFunds==7777,"idle replica applies canonical transform/outfit/funds");
            Check(sServerRepairs.Count==0&&!MultiplayerSessionFailed,"verified repair drains without fatal");

            ResetDivergence(out owner,out replica);sim=NetworkSimId(owner.SimDescription);
            owner.Position=new Vector3(120,2,10);owner.ForwardVector=new Vector3(1,0,0);owner.LotCurrent=LotManager.Second;
            owner.CurrentOutfitCategory=Sims3.SimIFace.CAS.OutfitCategories.Outerwear;owner.CurrentOutfitIndex=2;PublishPlayerStateSnapshot(owner);
            owner.Position=new Vector3();owner.LotCurrent=LotManager.First;owner.CurrentOutfitCategory=Sims3.SimIFace.CAS.OutfitCategories.Everyday;owner.CurrentOutfitIndex=0;
            payload=Repair(owner,2,1,generation,"10");ReceiveServerRepair(sim,2,WireHash(payload));PollRepair(12);
            Check(owner.PositionSets==1&&owner.CurrentOutfitIndex==2&&owner.SimDescription.Household.FamilyFunds==7777,"server repair overrides same canonical revision even for local owner");
            Check(!sApplyingServerRepair&&!MultiplayerSessionFailed,"own repair guard is released after apply");

            ResetDivergence(out owner,out replica);sim=NetworkSimId(replica.SimDescription);Incarnations[2]=2;
            payload=Repair(replica,3,5,generation,"10");ReceiveServerRepair(sim,3,WireHash(payload));PollRepair(2);
            Check(sServerRepairs.Count==0&&replica.PositionSets==0,"repair from old inventory incarnation is ignored");
            ResetDivergence(out owner,out replica);sim=NetworkSimId(replica.SimDescription);Disconnected.Add(sim);
            payload=Repair(replica,4,5,generation,"10");ReceiveServerRepair(sim,4,WireHash(payload));
            Check(sServerRepairs.Count==0,"departed actor cannot be resurrected by a repair");

            ResetDivergence(out owner,out replica);sim=NetworkSimId(replica.SimDescription);
            payload=Repair(replica,5,5,generation,"10");ReceiveServerRepair(sim,5,WireHash(payload)+1);
            Check(Failure=="SERVER_REPAIR_RECEIVE"&&replica.PositionSets==0,"corrupt repair checksum fails before mutation");

            ResetDivergence(out owner,out replica);sim=NetworkSimId(replica.SimDescription);
            Snapshot(sim,10);payload=Repair(replica,6,9,generation,"10");ReceiveServerRepair(sim,6,WireHash(payload));PollRepair(1);
            Check(sServerRepairs.Count==0&&replica.PositionSets==0,"newer canonical snapshot wins over stale repair");

            ResetDivergence(out owner,out replica);sim=NetworkSimId(replica.SimDescription);Digests[sim]=99;InventoryMayCommit=false;
            payload=Repair(replica,7,11,generation,"10");ReceiveServerRepair(sim,7,WireHash(payload));PollRepair(2);
            Check(replica.PositionSets==0&&replica.SimDescription.Household.Sets==0,"denied inventory commit must not mark repair installed merely because generation already matches");
            InventoryMayCommit=true;PollRepair(12);
            Check(replica.PositionSets==1&&LogicalNetworkInventoryDigest(replica)==10,"inventory repair resumes after safe commit and confirms logical digest");

            ResetDivergence(out owner,out replica);sim=NetworkSimId(replica.SimDescription);Digests[sim]=99;
            payload=Repair(replica,10,11,generation,"10");ReceiveServerRepair(sim,10,WireHash(payload));PollRepair(1);
            Generations[sim]=generation+1;PollRepair(12);
            Check(replica.PositionSets==1&&sServerRepairs.Count==0&&!MultiplayerSessionFailed,"newer inventory generation with exact logical digest completes canonical repair");

            ResetDivergence(out owner,out replica);sim=NetworkSimId(replica.SimDescription);Digests[sim]=99;
            payload=Repair(replica,11,11,generation,"10");ReceiveServerRepair(sim,11,WireHash(payload));PollRepair(1);
            Generations[sim]=generation+1;Digests[sim]=99;PollRepair(1);
            Check(replica.PositionSets==0&&!sServerRepairs[sim].InventoryRequested,"newer generation with wrong logical digest defers all state mutation and rearms inventory retry");
            PollRepair(1);
            Check(InventoryRequests==2&&replica.PositionSets==0,"logical mismatch retries canonical inventory before applying world state");
            PollRepair(12);
            Check(replica.PositionSets==1&&sServerRepairs.Count==0,"retried inventory repair completes after exact digest confirmation");

            ResetDivergence(out owner,out replica);sim=NetworkSimId(owner.SimDescription);
            owner.Position=new Vector3(120,2,10);owner.ForwardVector=new Vector3(1,0,0);owner.LotCurrent=LotManager.Second;
            owner.CurrentOutfitCategory=Sims3.SimIFace.CAS.OutfitCategories.Outerwear;owner.CurrentOutfitIndex=2;PublishPlayerStateSnapshot(owner);
            owner.Position=new Vector3();owner.LotCurrent=LotManager.First;owner.IgnorePosition=true;
            payload=Repair(owner,8,1,generation,"10");ReceiveServerRepair(sim,8,WireHash(payload));PollRepair(1);
            PublishPlayerStateSnapshot(owner);PollRepair(3);
            Check(Failure=="PLAYER_STATE_POSITION_VERIFY","own publication must not replace pending server verification and hide engine refusal");

            ResetDivergence(out owner,out replica);sim=NetworkSimId(replica.SimDescription);Snapshot(sim,5);
            payload=Repair(replica,9,5,generation,"10");ReceiveServerRepair(sim,9,WireHash(payload));
            replica.CurrentInteraction=new Sims3.Gameplay.Interactions.InteractionInstance();InvalidatePlayerState(sim);PollRepair(1);
            replica.CurrentInteraction=null;PollRepair(1);
            Check(replica.PositionSets==0&&replica.SimDescription.Household.Sets==0&&sServerRepairs.Count==0,"new action invalidates an older queued repair even when next owner sequence has not arrived");

            ResetDivergence(out owner,out replica);PublishPlayerStateSnapshot(owner);Snapshot(NetworkSimId(replica.SimDescription),1);
            replica.IsRouting=true;sServerReportAt=DateTime.MinValue;PollServerDivergence();
            int reports=Frames.FindAll(delegate(Frame frame) {return frame.Type==ServerStateReport;}).Count;
            Check(reports==1,"only idle current-generation owner is reported while replica is routing");
            string report=null;foreach(KeyValuePair<string,string> item in Payloads)if(item.Key.Contains("\\state\\"))report=item.Value;
            Require(report!=null,"state report payload must exist");
            WireReader reportReader=new WireReader(report);string[] reportFields=new string[14];
            for(int index=0;index<reportFields.Length;++index)reportFields[index]=reportReader.Token();reportReader.End();
            Check(reportFields[0]=="TS3STATE1"&&reportFields[1]==NetworkSimId(owner.SimDescription).ToString()&&
                (UInt64.Parse(reportFields[2])>>32)==OwnPlayerIncarnation&&reportFields[3]==reportFields[1]&&
                reportFields[4]==generation.ToString()&&reportFields[12]=="10"&&reportFields[13]=="1",
                "report binds reporter epoch, observed owner, applied generation, exact logical digest and idle state");
            ResetDivergence(out owner,out replica); sim=NetworkSimId(replica.SimDescription); Snapshot(sim,5);
            Fishing fish = new Fishing { SkillPoints=1466.26685f, SkillLevel=0, mNumberFishCaught=1 };
            replica.SimDescription.SkillManager.Fishing = fish;
            string expected = FishingProgress(replica.SimDescription), desired = "0:"+Bit(1474.40088f);
            replica.IsRouting = true;
            SendFishingRepair(replica,20,generation,5,expected,desired);
            replica.IsRouting = false;
            SendFishingRepair(replica,21,generation,4,expected,desired);
            SendFishingRepair(replica,22,generation+1,5,expected,desired);
            SendFishingRepair(replica,23,generation,5,expected,"1:"+Bit(1474.40088f));
            Check(FishingProgress(replica.SimDescription)==expected,"busy, stale, different inventory or cross-level fishing repair cannot mutate XP");
            SendFishingRepair(replica,24,generation,5,expected,desired);
            Check(fish.SkillPoints==1474.40088f && FishingCatchCount(fish)=="1" && InventoryRequests==0,"real sample converges without replaying catch or importing inventory");
            SendFishingRepair(replica,24,generation,5,expected,desired);
            Check(fish.SkillPoints==1474.40088f && fish.SkillLevel==0 && fish.mNumberFishCaught==1 && InventoryRequests==0,"duplicate fishing repair preserves journal, level, points and inventory");
            fish.SkillPoints=1490; SendFishingRepair(replica,25,generation,5,expected,desired);
            Check(fish.SkillPoints==1490,"delayed fishing repair cannot roll back new progress");
            owner.SimDescription.SkillManager.Fishing = new Fishing {SkillPoints=1466.26685f}; Snapshot(NetworkSimId(owner.SimDescription),5);
            SendFishingRepair(owner,26,generation,5,expected,desired);
            Check(owner.SimDescription.SkillManager.Fishing.SkillPoints==1466.26685f,"an owner never overwrites its own skill from a repair");
            replica.SimDescription.SkillManager.Fishing=null; SendFishingRepair(replica,27,generation,5,expected,desired);
            Check(replica.SimDescription.SkillManager.Fishing==null && !MultiplayerSessionFailed,"missing fishing skill is never created by a repair");
            Console.WriteLine("Server divergence: "+Checks+" checks passed against production repair/state monitor; no game/native calls.");
        }
    }
}
public static class ServerDivergenceProgram { public static void Main() { TS3MultiplayerObservation.Bootstrap.RunServerDivergenceTests(); } }
