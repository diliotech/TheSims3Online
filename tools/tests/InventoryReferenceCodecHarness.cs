using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using Sims3.Gameplay.Abstracts;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Controllers;
using Sims3.Gameplay.Interactions;
using Sims3.Gameplay.Interfaces;
using Sims3.Gameplay.Objects.Electronics;
using Sims3.Gameplay.Objects.Vehicles;
using Sims3.SimIFace;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        // The selected codec also contains singleton reconstruction branches;
        // these interactions are never exercised by this reference-only fixture.
        private static class ManualDrive { public static readonly InteractionDefinition Singleton=null; }
        private static class RideAlong { public static readonly InteractionDefinition Singleton=null; }
        private static class LeaveRide { public static readonly InteractionDefinition Singleton=null; }
        private static class ManualDriveCar { public static readonly InteractionDefinition Singleton=null; }
        private static class RideAlongCar { public static readonly InteractionDefinition Singleton=null; }
        private const ulong PlayerNetworkBase=0x5453335000000000UL;
        private const ulong DriveCarNetworkOffset=0x100UL;
        private static bool PlayerModeEnabled=true;
        private static readonly Dictionary<int,Household> sPlayerHouseholds=new Dictionary<int,Household>();
        private static readonly Dictionary<ulong,IGameObject> FixtureObjects=new Dictionary<ulong,IGameObject>();
        private static readonly Dictionary<ulong,CarOwnable> sDriveCars=new Dictionary<ulong,CarOwnable>();
        private static readonly Dictionary<ulong,SimDescription> FixtureSims=new Dictionary<ulong,SimDescription>();
        private static readonly Dictionary<SimDescription,ulong> FixtureSimIds=new Dictionary<SimDescription,ulong>();
        private static readonly Dictionary<Sim,ulong> FixtureActors=new Dictionary<Sim,ulong>();
        private static readonly Dictionary<IPhoneCell,ulong> FixturePhoneOwners=new Dictionary<IPhoneCell,ulong>();
        private static readonly Dictionary<string,IPhoneCell> FixturePhones=new Dictionary<string,IPhoneCell>();
        private static readonly Dictionary<string,InventoryObjectIdentity> sNetworkInventoryObjects=new Dictionary<string,InventoryObjectIdentity>();
        private static readonly Dictionary<ulong,InventoryObjectIdentity> sNetworkInventoryLocalObjects=new Dictionary<ulong,InventoryObjectIdentity>();
        private static int Assertions;
        private static void Require(bool condition,string message) { ++Assertions; if(!condition)throw new Exception(message); }
        private static void Log(string value) { }
        private static ulong NetworkSimId(SimDescription value) { return FixtureSimIds[value]; }
        private static SimDescription FindNetworkSim(ulong id) { SimDescription value;return FixtureSims.TryGetValue(id,out value)?value:null; }
        private static IGameObject FindNetworkObject(ulong id)
        {
            if(id>PlayerNetworkBase+DriveCarNetworkOffset&&id<=PlayerNetworkBase+DriveCarNetworkOffset+8)
            {CarOwnable car;return sDriveCars.TryGetValue(id-DriveCarNetworkOffset,out car)?car:null;}
            IGameObject value;return FixtureObjects.TryGetValue(id,out value)?value:null;
        }
        private static ulong NetworkObjectId(IGameObject value)
        {
            foreach(KeyValuePair<ulong,CarOwnable> pair in sDriveCars)
                if(Object.ReferenceEquals(pair.Value,value))return pair.Key+DriveCarNetworkOffset;
            return value.ObjectId.Value;
        }
        // Native world/inventory lookups are fixture boundaries. The production
        // encoder, decoder, identity registry, schemas and tag validation run intact.
        private static bool TryGetNetworkInventoryIdentity(IGameObject value,out ulong owner,out ulong token)
        {
            InventoryObjectIdentity identity;owner=token=0;
            if(!sNetworkInventoryLocalObjects.TryGetValue(value.ObjectId.Value,out identity)||!Object.ReferenceEquals(identity.Object,value))return false;
            owner=identity.Owner;token=identity.Token;return true;
        }
        private static IGameObject FindNetworkInventoryObject(ulong owner,ulong token,string type)
        {
            InventoryObjectIdentity identity;
            if(!sNetworkInventoryObjects.TryGetValue(InventoryIdentityKey(owner,token),out identity))return null;
            if(WireTypeId(identity.Object.GetType())!=type)throw new InvalidOperationException("fixture inventory logical item type mismatch");
            return identity.Object;
        }
        private static WirePersonalPhoneReference WireCapturePersonalPhone(IPhoneCell value)
        { return new WirePersonalPhoneReference {Owner=FixturePhoneOwners[value],Type=WireTypeId(value.GetType())}; }
        private static IPhoneCell WireFindPersonalPhone(Sim actor,string type)
        { IPhoneCell value;return FixturePhones.TryGetValue(FixtureActors[actor]+":"+type,out value)?value:null; }
        private static string Encode(object value) { WireWriter writer=new WireWriter();WireWriteValue(writer,value,0);return writer.Text.ToString(); }
        private static object Decode(string value) { WireReader reader=new WireReader(value);object result=WireReadValue(reader,0);reader.End();return result; }
        private static string Tokens(params string[] values) { WireWriter writer=new WireWriter();foreach(string value in values)writer.Token(value);return writer.Text.ToString(); }
        private static void Reject(string payload,string message)
        { bool rejected=false;try{Decode(payload);}catch(InvalidOperationException){rejected=true;}Require(rejected,message); }
        private static T Fresh<T>() { return (T)Fresh(typeof(T)); }
        private static object Fresh(Type type) { object value=FormatterServices.GetUninitializedObject(type);GC.SuppressFinalize(value);return value; }
        private static IGameObject FreshGameObject(Type type,ulong id)
        {
            IGameObject value=(IGameObject)Fresh(type);
            Type proxyType=Assembly.Load("ScriptCore").GetType("ScriptCore.ScriptProxy",true);
            object proxy=Fresh(proxyType);
            proxyType.GetField("mObjectId",BindingFlags.Instance|BindingFlags.NonPublic).SetValue(proxy,new ObjectGuid(id));
            typeof(ScriptObject).GetField("mParent",BindingFlags.Instance|BindingFlags.NonPublic).SetValue(value,proxy);
            Require(value.ObjectId.Value==id,"EA ObjectId uses fixture managed ScriptProxy without native services");return value;
        }
        private static Type PhoneType(string name) { return typeof(Phone).GetNestedType(name,BindingFlags.Public|BindingFlags.NonPublic); }
        private static bool HasField(List<FieldInfo> fields,string name) { return fields.Exists(delegate(FieldInfo field){return field.Name==name;}); }

        public static void RunInventoryReferenceTests()
        {
            Require(WireInteractionVersion=="TS3IW4","wire version includes inventory and typed hit identity schema");
            IGameObject source=FreshGameObject(typeof(PhoneCell),101),replica=FreshGameObject(typeof(PhoneCell),901),wrong=FreshGameObject(typeof(PhoneSmart),902);
            ulong origin=PlayerNetworkBase+1,otherOwner=PlayerNetworkBase+2,token=10001;
            RememberNetworkInventoryObject(origin,token,source);FixtureObjects[101]=source;
            string item=Encode(source),guid=Encode(new ObjectGuid(101));
            Require(item.StartsWith("9:inventory"),"registered item selects stable inventory tag before personal phone fallback");
            Require(guid.StartsWith("7:guidref9:inventory"),"ObjectGuid points through semantic inventory identity");
            GameObjectHit hit=new GameObjectHit();hit.mId=101;hit.mType=(GameObjectHitType)1;hit.mLayerMask=0x47;hit.mPoint=new Vector3(1.25f,2.5f,-3f);
            string hitPayload=Encode(hit);
            RememberNetworkInventoryObject(origin,token,replica);FixtureObjects.Clear();FixtureObjects[901]=replica;
            Require(Object.ReferenceEquals(Decode(item),replica),"inventory identity resolves to a different local object of identical EA type");
            Require(((ObjectGuid)Decode(guid)).Value==901,"inventory ObjectGuid resolves source101 to replica901");
            GameObjectHit restored=(GameObjectHit)Decode(hitPayload);
            Require(restored.mId==901&&restored.mType==hit.mType&&restored.mLayerMask==hit.mLayerMask&&restored.mPoint.x==1.25f&&restored.mPoint.y==2.5f&&restored.mPoint.z==-3f,"hit typed ObjectGuid remaps while retaining hit parameters");
            Require(!sNetworkInventoryLocalObjects.ContainsKey(101),"replacement removes stale local identity mapping");
            Require(Encode(replica)==item,"transferred or reimported item keeps origin owner/token rather than adopting holder or local id");
            Require(Tokens("inventory",otherOwner.ToString(),token.ToString(),WireTypeId(typeof(PhoneCell)))!=item,"current holder and origin owner are distinct identities");
            Reject(Tokens("inventory",otherOwner.ToString(),token.ToString(),WireTypeId(typeof(PhoneCell))),"moving holder must not fabricate a new origin token");
            RememberNetworkInventoryObject(origin,token,wrong);Reject(item,"same origin/token with wrong concrete EA type fails");
            RememberNetworkInventoryObject(origin,token,replica);sNetworkInventoryObjects.Clear();Reject(item,"missing inventory token fails explicitly");
            RememberNetworkInventoryObject(origin,token,replica);
            Reject(Tokens("inventory","1",token.ToString(),WireTypeId(typeof(PhoneCell))),"nonplayer origin owner fails");
            Reject(Tokens("inventory",origin.ToString(),"0",WireTypeId(typeof(PhoneCell))),"zero inventory token fails");
            Reject(Tokens("inventory",origin.ToString(),UInt64.MaxValue.ToString(),WireTypeId(typeof(PhoneCell))),"invalid inventory token fails");
            Require(((ObjectGuid)Decode(Encode(new ObjectGuid(0)))).Value==0&&((ObjectGuid)Decode(Encode(new ObjectGuid(UInt64.MaxValue)))).Value==UInt64.MaxValue,"zero and invalid raw GUID sentinels are preserved");
            Require(((ObjectGuid)Decode(Encode(new ObjectGuid(123456789)))).Value==123456789,"unresolved nonlogical raw GUID remains unchanged");
            CarOwnable driveCar=(CarOwnable)FreshGameObject(typeof(CarSedan),313);
            sDriveCars[origin]=driveCar;
            RememberNetworkInventoryObject(origin,token+1,driveCar);
            string drivePayload=Encode(driveCar);
            Require(drivePayload.StartsWith("4:game"),"registered drive sedan takes logical game identity before transient inventory token");
            Require(Object.ReferenceEquals(Decode(drivePayload),driveCar),"logical drive sedan resolves despite transient inventory registration");
            sDriveCars.Clear();
            Reject(Tokens("guidref","null"),"guidref requires an actual IGameObject");
            Reject(Tokens("guidref","int",WireTypeId(typeof(ulong)),"901"),"guidref rejects a number masquerading as an object");

            List<object> selected=new List<object>();selected.Add(replica);selected.Add(new ObjectGuid(901));selected.Add(replica);
            List<object> selectedCopy=(List<object>)Decode(Encode(selected));
            Require(Object.ReferenceEquals(selectedCopy[0],replica)&&Object.ReferenceEquals(selectedCopy[0],selectedCopy[2])&&((ObjectGuid)selectedCopy[1]).Value==901,"selected object graph preserves inventory and GUID references");

            sNetworkInventoryLocalObjects.Clear();sNetworkInventoryObjects.Clear();
            Sim actor=Fresh<Sim>();SimDescription sim=Fresh<SimDescription>();
            typeof(SimDescription).GetField("mSim",BindingFlags.Instance|BindingFlags.NonPublic).SetValue(sim,actor);
            FixtureSims[origin]=sim;FixtureSimIds[sim]=origin;FixtureActors[actor]=origin;
            FixturePhoneOwners[(IPhoneCell)source]=origin;FixturePhones[origin+":"+WireTypeId(typeof(PhoneCell))]=(IPhoneCell)replica;
            string fallback=Encode(source);
            Require(fallback.StartsWith("13:personalphone"),"phone not registered in inventory uses personal phone semantic fallback");
            Require(Object.ReferenceEquals(Decode(fallback),replica),"personal phone fallback resolves through owner/type rather than source local GUID");

            foreach(string name in new string[]{"Call","Answer","CallIntelligenceAgency"})
            {
                FieldInfo handset=PhoneType(name).GetField("mHandset",BindingFlags.Instance|BindingFlags.NonPublic);
                Require(handset!=null&&!WireInstanceDataField(handset),"Phone."+name+" runtime handset remains local factory state");
            }
            Type chat=PhoneType("CallChat");List<FieldInfo> chatFields=WireGetFields(chat,true);
            Require(HasField(chatFields,"mSimToCall")&&HasField(chatFields,"mDescription")&&!HasField(chatFields,"mHandset"),"late call receiver inputs survive while runtime handset is excluded");
            Type definition=chat.GetNestedType("Definition",BindingFlags.Public|BindingFlags.NonPublic);
            Require(HasField(WireGetFields(definition,false),"Receiver"),"Phone receiver definition choice remains serializable");
            Console.WriteLine("inventory reference codec: "+Assertions+" assertions passed using production bodies and extracted EA types; native lookups stubbed; no game launched");
        }
    }
}

internal static class InventoryReferenceCodecHarness
{
    private static string sReferences;
    public static int Main(string[] args)
    {
        try
        {
            sReferences=args[0];AppDomain.CurrentDomain.AssemblyResolve+=delegate(object sender,ResolveEventArgs request)
            {string file=Path.Combine(sReferences,new AssemblyName(request.Name).Name+".dll");return File.Exists(file)?Assembly.LoadFrom(file):null;};
            TS3MultiplayerObservation.Bootstrap.RunInventoryReferenceTests();return 0;
        }
        catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
    }
}
