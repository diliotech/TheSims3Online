using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using Sims3.Gameplay;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Abstracts;
using Sims3.Gameplay.ActorSystems;
using Sims3.Gameplay.Autonomy;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.EventSystem;
using Sims3.Gameplay.Interactions;
using Sims3.Gameplay.Interfaces;
using Sims3.Gameplay.Objects.Vehicles;
using Sims3.Gameplay.Socializing;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;
using Sims3.UI;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        [Tunable]
        protected static bool kInstantiator = false;
        private static EventListener sSelected;
        private static EventListener sDirected;
        private static EventListener sSuccess;
        private static EventListener sCanceled;
        private static int sEventCount;
        private static IntPtr sBuffer = IntPtr.Zero;
        private static unsafe byte* sBufferPtr;
        private static AlarmHandle sAutoLoadAlarm = AlarmHandle.kInvalidHandle;
        private static int sAutoLoadAttempts;
        private static bool sApplyingRemote;
        private static ulong sLastPositionSim;
        private static Vector3 sLastPosition;
        private static int sPositionTicks;
        private static int sScanTicks;
        private static readonly Dictionary<ulong, Sim> sObservedSims = new Dictionary<ulong, Sim>();
        private static readonly Dictionary<ulong, InteractionQueue.QueueChangedCallback> sQueueCallbacks = new Dictionary<ulong, InteractionQueue.QueueChangedCallback>();
        private static readonly Dictionary<ulong, bool> sSeenInteractions = new Dictionary<ulong, bool>();
        private static readonly Dictionary<ulong, bool> sSentChats = new Dictionary<ulong, bool>();
        private static readonly Dictionary<ulong, bool> sSentCancels = new Dictionary<ulong, bool>();
        private static readonly Dictionary<ulong, InteractionInstance> sRemoteChats = new Dictionary<ulong, InteractionInstance>();
        private static readonly Dictionary<ulong, bool> sRemoteInteractionIds = new Dictionary<ulong, bool>();
        private static readonly Dictionary<ulong, ulong[]> sPendingDefinitions = new Dictionary<ulong, ulong[]>();
        private static readonly Dictionary<ulong, Vector3> sPendingDestinations = new Dictionary<ulong, Vector3>();
        private static readonly Dictionary<ulong, List<object>> sPendingParameters = new Dictionary<ulong, List<object>>();
        private static readonly Dictionary<ulong, bool> sInvalidParameters = new Dictionary<ulong, bool>();
        private sealed class ParameterPacket { public ulong Header; public ulong Value; }
        private const uint RingCapacity = 256;
        private const uint PositionSnapshot = 0xfffffff0;
        private const uint ChatInteraction = 0xfffffff1;
        private const uint InteractionObserved = 0xfffffff2;
        private const uint CancelChat = 0xfffffff3;
        private const uint InteractionCommand = 0xfffffff4;
        private const uint InteractionDefinitionHeader = 0xfffffff5;
        private const uint InteractionDestination = 0xfffffff6;
        private const uint InteractionParameter = 0xfffffff7;
        private const uint BuildObjectHeader = 0xffffffe0;
        private const uint BuildObjectData = 0xffffffe1;
        private const uint BuildObjectTransform = 0xffffffe2;
        private const uint BuildObjectForward = 0xffffffe3;
        private const uint BuildObjectDestroy = 0xffffffe4;
        private const uint BuildWallsChanged = 0xffffffe5;
        private static readonly object sPublishLock = new object();
        private sealed class BuildSnapshot
        {
            public ulong ObjectId, InstanceId;
            public uint TypeId, GroupId, X, Y, Z, ForwardX, ForwardY, ForwardZ;
            public int Level, Stage;
        }
        private static readonly Dictionary<ulong, BuildSnapshot> sBuildSnapshots = new Dictionary<ulong, BuildSnapshot>();
        private static readonly Dictionary<ulong, ulong> sBuildObjectMap = new Dictionary<ulong, ulong>();
        private static bool sApplyingBuild;
        private static WindowBase sTickWindow;
        private static int sUiTickCount;
        private static bool sSimulatorThreadReported;
        private const uint BuildThreadObservation = 0xffffffe6;
        private const uint BuildApplySuccess = 0xffffffe7;
        private const uint SelectionAnnouncement = 0xffffffde;
        private static unsafe byte* sBubblePtr;
        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();
        [DllImport("TS3ModBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int TS3PublishEvent(uint eventType, ulong simId, ulong actorId, ulong targetId);
        [DllImport("TS3ModBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int TS3BridgePing();
        private static bool sBridgeAvailable = true;
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHGetFolderPathW(IntPtr owner, int folder, IntPtr token, uint flags, StringBuilder path);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetEnvironmentVariableW(string name, StringBuilder buffer, uint size);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteFile(IntPtr file, byte[] buffer, uint count, out uint written, IntPtr overlapped);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr file);

        static Bootstrap()
        {
            InitializeBuffer();
            World.OnWorldLoadFinishedEventHandler += OnWorldLoad;
            World.OnWorldQuitEventHandler += OnWorldQuit;
            Log("bootstrap");
            // Save loading is owned by the launcher's native worldFile switch.
        }

        private static void ScheduleAutoLoad()
        {
            try
            {
                string saveId = ReadAutoLoadSave();
                if (String.IsNullOrEmpty(saveId)) return;
                sAutoLoadAlarm = AlarmManager.Global.AddAlarmRepeating(1f, TimeUnit.Seconds, TryAutoLoad, 1f, TimeUnit.Seconds, "TS3AutoLoadSave", AlarmType.NeverPersisted, null);
                Log("autoload scheduled save=" + saveId);
                try { StyledNotification.Show(new StyledNotification.Format(ModText("Debug.AutoloadScheduled", saveId), StyledNotification.NotificationStyle.kGameMessagePositive)); } catch { }
            }
            catch (Exception ex) { Log("autoload schedule error=" + ex.GetType().Name + " " + ex.Message); }
        }

        private static void TryAutoLoad()
        {
            string saveId = ReadAutoLoadSave();
            if (String.IsNullOrEmpty(saveId)) return;
            if (++sAutoLoadAttempts > 30)
            {
                if (sAutoLoadAlarm != AlarmHandle.kInvalidHandle) AlarmManager.Global.RemoveAlarm(sAutoLoadAlarm);
                sAutoLoadAlarm = AlarmHandle.kInvalidHandle;
                Log("autoload stopped after attempts=" + sAutoLoadAttempts);
                return;
            }
            try
            {
                ScriptCore.LoadSaveManager manager = ScriptCore.LoadSaveManager.Instance;
                if (manager == null) { Log("autoload waiting manager attempt=" + sAutoLoadAttempts); return; }
                LoadSaveFileInfo info = manager.CreateLoadSaveFileInfo(saveId);
                if (info == null || info.NativeHandle == 0) { Log("autoload save not found id=" + saveId + " attempt=" + sAutoLoadAttempts); return; }
                bool loaded = manager.LoadGame(info);
                Log("autoload loadgame id=" + saveId + " result=" + loaded + " attempt=" + sAutoLoadAttempts);
                if (loaded)
                {
                    if (sAutoLoadAlarm != AlarmHandle.kInvalidHandle) AlarmManager.Global.RemoveAlarm(sAutoLoadAlarm);
                    sAutoLoadAlarm = AlarmHandle.kInvalidHandle;
                }
            }
            catch (Exception ex) { Log("autoload error=" + ex.GetType().Name + " " + ex.Message); }
        }

        private static string ReadAutoLoadSave()
        {
            StringBuilder value = new StringBuilder(260);
            uint length = GetEnvironmentVariableW("TS3_AUTOLOAD_SAVE", value, (uint)value.Capacity);
            return length == 0 ? null : value.ToString();
        }

        private static unsafe void InitializeBuffer()
        {
            try
            {
                sBuffer = Marshal.AllocHGlobal(16777220);
                sBufferPtr = (byte*)sBuffer.ToPointer();
                for (int i = 0; i < 155888; i++) sBufferPtr[i] = 0;
                string marker = "TS3NETRINGV002!!";
                for (int i = 0; i < marker.Length; i++) sBufferPtr[i] = (byte)marker[i];
                sBridgeAvailable = true;
            }
            catch (Exception ex) { sBridgeAvailable = false; Log("bridge allocation failed: " + ex.GetType().Name); }
        }

        private static unsafe bool PublishShared(uint eventType, ulong sim, ulong actor, ulong target)
        {
            lock (sPublishLock) return PublishSharedLocked(eventType, sim, actor, target);
        }

        private static bool sPlayerRegistrationPublished;
        private static unsafe bool PublishSharedLocked(uint eventType, ulong sim, ulong actor, ulong target)
        {
            if (MultiplayerSessionFailed) { PublishPendingMultiplayerFailure(); return false; }
            if (sBufferPtr == null) return false;
            bool legacyCommand = (eventType >= 0xffffffe0 && eventType <= 0xffffffe5) || eventType == 0xffffffe7 ||
                (eventType >= 0xfffffff0 && eventType <= 0xfffffff7 && eventType != 0xfffffff2);
            if (legacyCommand && (!PlayerConfigurationReady || PlayerNetworkTransportEnabled)) return false;
            // Creating/selecting the local actor can yield before its household
            // export publishes D0. Owner-only frames must follow D0 in this same
            // FIFO; otherwise the relay correctly rejects an unknown owner.
            if (PlayerModeEnabled && !sPlayerRegistrationPublished &&
                ((eventType >= 0xffffffa0 && eventType <= 0xffffffac) || eventType == DriveHorn || eventType == DriveImpact ||
                 eventType == DriveCarContactStart || eventType == DriveCarContactFinish ||
                 (eventType >= DriveParkStart && eventType <= DriveParkPushFinish) ||
                 (eventType >= DriveRideRequest && eventType <= DriveRadio) ||
                 (eventType >= 0xffffffb0 && eventType <= 0xffffffb3))) return false;
            uint write = *(uint*)(sBufferPtr + 16);
            uint read = *(uint*)(sBufferPtr + 20);
            if (unchecked(write - read) >= RingCapacity)
            {
                *(uint*)(sBufferPtr + 24) = *(uint*)(sBufferPtr + 24) + 1;
                FailMultiplayerSession("TRANSPORT_RING_FULL", "A fila compartilhada do multiplayer esta cheia. A replicacao foi interrompida.");
                return false;
            }
            byte* slot = sBufferPtr + 64 + (write % RingCapacity) * 32;
            *(uint*)slot = eventType;
            *(ulong*)(slot + 4) = sim;
            *(ulong*)(slot + 12) = actor;
            *(ulong*)(slot + 20) = target;
            *(uint*)(sBufferPtr + 16) = unchecked(write + 1);
            if (eventType == PlayerSpawnAnnouncement && sim == PlayerNetworkBase + (ulong)sPlayerSlot)
                sPlayerRegistrationPublished = true;
            return true;
        }

        private static void OnWorldLoad(object sender, EventArgs args)
        {
            SetMultiplayerWorldState(1);
            // EA raises WorldLoadFinished in a non-yielding event context.
            // Recovery/bootstrap perform native IO and may Sleep while the
            // bridge completes it. Run the initialization on a simulator task.
            try { Simulator.AddObject(new Sims3.Gameplay.OneShotFunctionTask(new Sims3.Gameplay.Function(InitializeLoadedWorld))); }
            catch (Exception ex) { FailMultiplayerSession("WORLD_LOAD_SCHEDULE", ex.GetType().Name + ": " + ex.Message); }
        }

        private static void InitializeLoadedWorld()
        {
            if (MultiplayerWorldQuitting || MultiplayerSessionFailed) return;
#if DRIVE_NATIVE_MOTION_TRIAL
            // The isolated PMA probe owns only its disposable test scene.
            // Do not start player bootstrap, event listeners, or the network pump.
            try { RunLocalNativeMotionTrial(); }
            catch (Exception ex) { Log("LOCAL DRIVE NATIVE MOTION start failed " + ex.GetType().Name + " " + ex.Message); }
            return;
#endif
            try
            {
                StartBaselinePreparation();
                SchedulePlayerBootstrap();
                if (MultiplayerSessionFailed) return;
                if (PlayerModeEnabled) { RestorePlayerNormalSpeed(); ApplySessionPolicy(); LogSessionPolicy(); }
                Unsubscribe();
                sEventCount = 0;
                sSelected = EventTracker.AddListener(EventTypeId.kEventSimSelected, OnEvent);
                sDirected = EventTracker.AddListener(EventTypeId.kUserDirectedInteraction, OnEvent);
                sSuccess = EventTracker.AddListener(EventTypeId.kInteractionSuccess, OnEvent);
                sCanceled = EventTracker.AddListener(EventTypeId.kInteractionCanceled, OnEvent);
                PublishShared(BuildThreadObservation, 5, 0, 1);
                try { InitializeBubbleProjection(); } catch (Exception ex) { PublishShared(BuildThreadObservation, 7, 0, 1); Log("bubble mapping error=" + ex.GetType().Name); }
                AnnounceSelection();
                try { AttachInteractionQueues(); } catch (Exception ex) { Log("queue attach error=" + ex.GetType().Name); FailMultiplayerSession("QUEUE_SUBSCRIBE", ex.GetType().Name + ": " + ex.Message); }
                try { SubscribeBuildObservation(); } catch (Exception ex) { Log("build subscribe error=" + ex.GetType().Name); }
                try { SubscribeUiTick(); }
                catch (Exception ex) { Log("ui tick subscription error=" + ex.GetType().Name); PublishShared(BuildThreadObservation, 4, 0, 1); FailMultiplayerSession("UI_TICK_SUBSCRIBE", ex.GetType().Name + ": " + ex.Message); }
                if (MultiplayerSessionFailed) return;
                StartNetworkPump();
                Log("world-loaded listeners=4 player-bootstrap=v35 network-pump=ui-simulator");
            }
            catch (Exception ex)
            {
                PublishShared(BuildThreadObservation, 9, 0, 1); Log("world-load error=" + ex.GetType().Name + " " + ex.Message + " " + ex.StackTrace);
                FailMultiplayerSession("WORLD_LOAD", ex.GetType().Name + ": " + ex.Message);
            }
            if (MultiplayerSessionFailed) return;
            try { StyledNotification.Show(new StyledNotification.Format(sBridgeAvailable ? ModText("Debug.NetworkReady") : ModText("Debug.NetworkQueueFailed"), StyledNotification.NotificationStyle.kGameMessagePositive)); }
            catch (Exception ex) { Log("notification error=" + ex.GetType().Name); }
        }

        private static ListenerAction OnEvent(Event e)
        {
            if (MultiplayerSessionFailed) { PublishPendingMultiplayerFailure(); return ListenerAction.Keep; }
            try
            {
                if (sApplyingRemote && e.Id == EventTypeId.kEventSimSelected) return ListenerAction.Keep;
                if (e.Id == EventTypeId.kEventSimSelected) AnnounceSelection();
                sEventCount++;
                if (sEventCount == 1 && sBridgeAvailable)
                {
                    Log("first game event: " + e.Id);
                    try { StyledNotification.Show(new StyledNotification.Format(ModText("Debug.FirstEvent"), StyledNotification.NotificationStyle.kGameMessagePositive)); } catch { }
                }
                Sim sim = e.Actor as Sim;
                if (PlayerModeEnabled && sim != null && !IsLocalPlayerSim(sim.SimDescription))
                {
                    if (e.Id == EventTypeId.kInteractionSuccess || e.Id == EventTypeId.kInteractionCanceled)
                        Log("remote outcome sim=" + NetworkSimId(sim.SimDescription) + " event=" + e.Id + " position=" + sim.Position);
                    return ListenerAction.Keep;
                }
                string simId = sim != null && sim.SimDescription != null
                    ? sim.SimDescription.SimDescriptionId.ToString() : "unknown";
                string actorId = sim != null ? sim.ObjectId.Value.ToString() : "unknown";
                string targetId = e.TargetObject != null ? e.TargetObject.ObjectId.Value.ToString() : "none";
                if (sBridgeAvailable)
                {
                    try
                    {
                        ulong description = sim != null && sim.SimDescription != null ? NetworkSimId(sim.SimDescription) : 0UL;
                        ulong actor = sim != null ? sim.ObjectId.Value : 0UL;
                        ulong target = e.TargetObject != null ? e.TargetObject.ObjectId.Value : 0UL;
                        if (!PublishShared((uint)e.Id, description, actor, target)) Log("shared slot full");
                    }
                    catch (DllNotFoundException) { sBridgeAvailable = false; Log("bridge unavailable: DLL not found"); FailMultiplayerSession("BRIDGE_DLL", "Biblioteca da ponte multiplayer ausente."); }
                    catch (EntryPointNotFoundException) { sBridgeAvailable = false; Log("bridge unavailable: missing export"); FailMultiplayerSession("BRIDGE_EXPORT", "Exportacao da ponte multiplayer ausente."); }
                    catch (BadImageFormatException) { sBridgeAvailable = false; Log("bridge unavailable: incompatible architecture"); FailMultiplayerSession("BRIDGE_ARCHITECTURE", "Arquitetura da ponte multiplayer incompativel."); }
                }
                Log("event=" + e.Id + " simDescriptionId=" + simId + " actorObjectId=" + actorId + " targetObjectId=" + targetId);
            }
            catch (Exception ex) { Log("event error=" + ex.GetType().Name); FailMultiplayerSession("EVENT_OBSERVATION", ex.GetType().Name + ": " + ex.Message); }
            return ListenerAction.Keep;
        }

        private static void OnWorldQuit(object sender, EventArgs args)
        {
            SetMultiplayerWorldState(2);
            StopNetworkPump();
            StopBaselinePreparation();
            ResetPlayerBootstrap();
            DetachInteractionQueues();
            UnsubscribeUiTick();
            UnsubscribeBuildObservation();
            Unsubscribe();
            Log("world-quit");
            ResetMultiplayerFailure();
        }

        private static unsafe void ProcessInbound()
        {
            if (MultiplayerSessionFailed) { PublishPendingMultiplayerFailure(); return; }
            if (sBufferPtr == null) return;
            PollPlayerBootstrap();
            if (MultiplayerSessionFailed) return;
            try { UpdateBubbleProjection(); } catch (Exception ex) { Log("bubble projection error=" + ex.GetType().Name); }
            try { UpdatePlayerNameProjection(); } catch (Exception ex) { Log("player label projection error=" + ex.GetType().Name); }
            if (!sSimulatorThreadReported)
            {
                sSimulatorThreadReported = true;
                PublishShared(BuildThreadObservation, 1, 0, 1);
            }
            if (++sScanTicks >= 90) { sScanTicks = 0; try { AttachInteractionQueues(); } catch (Exception ex) { Log("queue scan error=" + ex.GetType().Name); FailMultiplayerSession("QUEUE_SCAN", ex.GetType().Name + ": " + ex.Message); } }
            if (MultiplayerSessionFailed) return;
            PublishPosition();
            Sim selected = PlumbBob.SelectedActor;
            if (selected != null) ObserveQueue(selected);
            if (sBufferPtr[8300] != 2) return;
            uint type = *(uint*)(sBufferPtr + 8304);
            ulong simId = *(ulong*)(sBufferPtr + 8308);
            ulong data1 = *(ulong*)(sBufferPtr + 8316);
            ulong data2 = *(ulong*)(sBufferPtr + 8324);
            sBufferPtr[8300] = 0;
            if (simId == 0) return;
            if (type >= LampAuto && type <= LampOn) { ReceiveRoomLamp(type, simId, data1, data2); return; }
            if (type == 0xffffffc2) { ReceiveServerWorldClock(simId, data1, data2); return; }
            if (type == 0xffffffc3 || type == PlayerCheckpointAnnouncement || type == PlayerRecoveryReady)
            {
                ReceivePlayerRecovery(type, simId, data1, data2);
                if (type == PlayerRecoveryReady && simId > PlayerNetworkBase && simId <= PlayerNetworkBase + 2 &&
                    PlayerIncarnation((int)(simId - PlayerNetworkBase)) == data1)
                    ObservePlayerProfiles("ready", simId, data1, data2);
                return;
            }
            if (type == 0xffffffc4) { ReceiveServerActionFinalized(simId, data1, data2); return; }
            if (type == ServerStateRepair) { ReceiveServerRepair(simId, data1, data2); return; }
            if (type == PlayerDisconnected) { ReceivePlayerDisconnect(simId); return; }
            if (IsPlayerDisconnected(simId)) return;
            if (type == 0xffffffd0) { ReceivePlayerSpawn(simId, data1); return; }
            if (type == PlayerFundsState || type == PlayerRelationshipState) { ReceivePlayerSessionState(type, simId, data1, data2); return; }
            if (type == InventorySnapshotAnnouncement) { ReceiveNetworkInventory(simId, data1, data2); return; }
            if (type == NetworkTravelAnnouncement) { ReceiveNetworkTravel(simId, data1, data2); return; }
            if (type == ManualWalkPoseStart || type == ManualWalkPoseFinish) { ReceiveManualWalkPose(type, simId, data1, data2); return; }
            if (type == DrivePoseStart || type == DrivePoseFinish) { ReceiveDrivePose(type, simId, data1, data2); return; }
            if (type == DriveHorn) { ReceiveDriveHorn(simId, data1, data2); return; }
            if (type == DriveImpact) { ReceiveDriveImpact(simId, data1, data2); return; }
            if (type == DriveCarContactStart || type == DriveCarContactFinish)
            { ReceiveDriveCarContact(type, simId, data1, data2); return; }
            if (type == DriveParkStart || type == DriveParkFinish)
            { ReceiveDriveParkedPose(type, simId, data1, data2); return; }
            if (type == DriveParkPushStart || type == DriveParkPushFinish)
            { ReceiveDriveParkedCarPush(type, simId, data1, data2); return; }
            if (type == DriveRideRequest) { ReceiveDriveRideRequest(simId, data1, data2); return; }
            if (type == DriveRideResponse) { ReceiveDriveRideResponse(simId, data1, data2); return; }
            if (type == DriveRideExit) { ReceiveDriveRideExit(simId, data1); return; }
            if (type == DriveRadio) { ReceiveDriveRadio(simId, data1, data2); return; }
            if (type >= InteractionRandomStream && type <= InteractionRandomValue) { ReceiveInteractionDecisionFrame(type, simId, data1, data2); return; }
            if (type == InteractionEventJournal) { ReceiveInteractionEventJournal(simId, data1, data2); return; }
            if (type >= PlayerStatePosition && type <= PlayerStateOutfit) { ReceivePlayerStateFrame(type, simId, data1, data2); return; }
            if (type == WireLifecycle) { if ((uint)data2 == 1) InvalidatePlayerState(simId); ReceiveWireLifecycle(simId, data1, data2); return; }
            if (PlayerModeEnabled && type == PositionSnapshot) return;
            // Selection belongs to this client. The other player's selection is
            // only an announcement, never a request to change our active family.
            if (PlayerModeEnabled && type == (uint)EventTypeId.kEventSimSelected) return;
            if (type == RichInteractionCommand) { InvalidatePlayerState(simId); ReceiveWireInteraction(simId, data1, data2); return; }
            if (type == LiveBuyPlacementFrame)
            {
                sBuyPlacementIncoming.Enqueue(new BuyPlacementFrame { Sim = simId, Revision = data1, Hash = data2 });
                return;
            }
            if (type == BuyPresenceFrame) { ReceiveBuyPresence(simId, data1, data2); return; }
#if NATIVE_BUILD_TRACE
            if (type == BuildWallFrame) { sWallIncoming.Enqueue(new WallPacket { Sim = simId, Revision = data1, Hash = data2 }); return; }
#endif
            if (PlayerModeEnabled && IsLocalPlayerSim(FindNetworkSim(simId))) return;
            if (type >= BuildObjectHeader && type <= BuildWallsChanged)
            {
                ReceiveBuildObservation(type, simId, data1, data2);
                return;
            }
            if (type == BuildApplySuccess) { Log("build peer confirmed lot=" + simId + " source=" + data1 + " local=" + data2); return; }
            if (type == InteractionDefinitionHeader)
            {
                sPendingDefinitions[simId] = new ulong[] { data1, data2 };
                sPendingDestinations.Remove(simId);
                sPendingParameters[simId] = new List<object>();
                sInvalidParameters.Remove(simId);
                return;
            }
            if (type == InteractionParameter)
            {
                List<object> values;
                if (!sPendingParameters.TryGetValue(simId, out values)) return;
                uint index = (uint)data1, kind = (uint)(data1 >> 32);
                if (index != values.Count || index >= 64) { sInvalidParameters[simId] = true; return; }
                object value = null;
                switch (kind)
                {
                    case 0: break;
                    case 1: value = FindNetworkObject(data2); if (value == null) sInvalidParameters[simId] = true; break;
                    case 2: value = FindNetworkSim(data2); if (value == null) sInvalidParameters[simId] = true; break;
                    case 3: value = unchecked((int)data2); break;
                    case 4: value = unchecked((long)data2); break;
                    case 5: value = data2; break;
                    case 6: value = data2 != 0; break;
                    case 7: { uint bits = (uint)data2; value = *(float*)&bits; break; }
                    case 8: value = *(double*)&data2; break;
                    case 9: value = new ObjectGuid(data2); break;
                    default: sInvalidParameters[simId] = true; break;
                }
                values.Add(value);
                return;
            }
            if (type == InteractionDestination)
            {
                uint xBits = (uint)data1, yBits = (uint)(data1 >> 32), zBits = (uint)data2;
                float x = *(float*)&xBits, y = *(float*)&yBits, z = *(float*)&zBits;
                if (!float.IsNaN(x) && !float.IsNaN(y) && !float.IsNaN(z) && Math.Abs(x) < 4096f && Math.Abs(y) < 4096f && Math.Abs(z) < 4096f)
                    sPendingDestinations[simId] = new Vector3(x, y, z);
                return;
            }
            try
            {
                SimDescription description = FindNetworkSim(simId);
                if (description == null || description.CreatedSim == null) return;
                sApplyingRemote = true;
                if (type == (uint)EventTypeId.kEventSimSelected) PlumbBob.SelectActor(description.CreatedSim);
                else if (type == PositionSnapshot)
                {
                    if (WirePositionLocked(simId)) return;
                    uint xBits = (uint)data1, yBits = (uint)(data1 >> 32), zBits = (uint)data2;
                    float x = *(float*)&xBits, y = *(float*)&yBits, z = *(float*)&zBits;
                    if (!float.IsNaN(x) && !float.IsNaN(y) && !float.IsNaN(z) &&
                        Math.Abs(x) < 4096f && Math.Abs(y) < 4096f && Math.Abs(z) < 4096f)
                    {
                        Sim remote = description.CreatedSim;
                        // Never teleport a Sim while an action is running, queued,
                        // or while a posture such as sitting owns its transform.
                        if (remote.InteractionQueue == null || remote.InteractionQueue.Count != 0 ||
                            remote.CurrentInteraction != null || remote.Posture != remote.Standing) return;
                        Vector3 before = remote.Position;
                        float dx = before.x - x, dy = before.y - y, dz = before.z - z;
                        if (dx * dx + dy * dy + dz * dz > 0.25f)
                            remote.SetPosition(new Vector3(x, y, z));
                    }
                }
                else if (type == ChatInteraction)
                {
                    SimDescription targetDescription = FindNetworkSim(data1);
                    if (!sRemoteChats.ContainsKey(data2) && targetDescription != null && targetDescription.CreatedSim != null && description.CreatedSim.InteractionQueue != null)
                    {
                        InteractionInstance interaction = new SocialInteractionA.Definition("Chat", null, null, false).CreateInstance(
                            targetDescription.CreatedSim, description.CreatedSim,
                            new InteractionPriority(InteractionPriorityLevel.UserDirected), false, true);
                        if (interaction != null)
                        {
                            sRemoteChats[data2] = interaction;
                            sRemoteInteractionIds[interaction.Id] = true;
                            if (description.CreatedSim.InteractionQueue.Add(interaction))
                                StyledNotification.Show(new StyledNotification.Format(ModText("Debug.RemoteSocialQueued"), StyledNotification.NotificationStyle.kGameMessagePositive));
                            else { sRemoteChats.Remove(data2); sRemoteInteractionIds.Remove(interaction.Id); }
                        }
                    }
                }
                else if (type == CancelChat)
                {
                    if (PlayerModeEnabled && CancelWireInteraction(simId, data1)) return;
                    InteractionInstance remoteInteraction;
                    if (sRemoteChats.TryGetValue(data1, out remoteInteraction) && description.CreatedSim.InteractionQueue != null)
                    {
                        if (description.CreatedSim.InteractionQueue.CancelInteraction(remoteInteraction.Id))
                            StyledNotification.Show(new StyledNotification.Format(ModText("Debug.RemoteSocialCanceled"), StyledNotification.NotificationStyle.kGameMessagePositive));
                        sRemoteChats.Remove(data1);
                    }
                }
                else if (type == InteractionCommand)
                {
                    ulong[] pending;
                    if (sRemoteChats.ContainsKey(data1)) return;
                    if (!sPendingDefinitions.TryGetValue(simId, out pending)) { Log("command rejected sim=" + simId + " id=" + data1 + " reason=missing-header"); return; }
                    sPendingDefinitions.Remove(simId);
                    List<object> parameters;
                    if (!sPendingParameters.TryGetValue(simId, out parameters) || sInvalidParameters.ContainsKey(simId)) { Log("remote interaction rejected: invalid parameters"); sPendingParameters.Remove(simId); return; }
                    sPendingParameters.Remove(simId);
                    IGameObject target = FindNetworkObject(pending[0]);
                    if (target == null || description.CreatedSim.InteractionQueue == null) { Log("command rejected sim=" + simId + " id=" + data1 + " reason=missing-target-or-queue target=" + pending[0]); return; }
                    InteractionDefinition matched = null;
                    InteractionObjectPair matchedPair = null;
                    foreach (InteractionObjectPair pair in target.GetAllInteractionsForActor(description.CreatedSim))
                    {
                        InteractionDefinition definition = pair.InteractionDefinition;
                        if (definition == null || DefinitionHash(definition) != pending[1]) continue;
                        if (matched != null) { matched = null; break; }
                        matched = definition;
                        matchedPair = pair;
                    }
                    if (matched == null) { Log("command rejected sim=" + simId + " id=" + data1 + " reason=definition-missing-or-ambiguous hash=" + pending[1]); return; }
                    GameObjectHit hit = new GameObjectHit();
                    Vector3 receivedDestination;
                    if (sPendingDestinations.TryGetValue(simId, out receivedDestination)) hit = InteractionInstance.CreateFakeGameObjectHit(receivedDestination);
                    else { hit.mType = GameObjectHitType.Object; hit.mId = target.ObjectId.Value; hit.mPoint = target.Position; }
                    InteractionInstanceParameters instanceParameters = new InteractionInstanceParameters(matchedPair, description.CreatedSim,
                        new InteractionPriority(InteractionPriorityLevel.UserDirected), false, true, hit, parameters);
                    InteractionInstance instance = matched.CreateInstanceFromParameters(ref instanceParameters);
                    if (instance == null) { Log("command rejected sim=" + simId + " id=" + data1 + " reason=create-instance-null"); return; }
                    TerrainInteraction terrain = instance as TerrainInteraction;
                    Vector3 destination;
                    if (terrain != null)
                    {
                        if (!sPendingDestinations.TryGetValue(simId, out destination)) return;
                        sPendingDestinations.Remove(simId);
                        Terrain.GoHere goHere = terrain as Terrain.GoHere;
                        if (goHere != null) goHere.SetDestination(destination, false);
                        else terrain.SetTargetPosition(destination);
                    }
                    sRemoteChats[data1] = instance;
                    sRemoteInteractionIds[instance.Id] = true;
                    bool added = description.CreatedSim.InteractionQueue.Add(instance);
                    Log("command applied sim=" + simId + " source=" + data1 + " local=" + instance.Id + " definition=" + matched.GetType().FullName + " queueAdded=" + added + " hit=" + hit.mType);
                    if (!added) { sRemoteChats.Remove(data1); sRemoteInteractionIds.Remove(instance.Id); }
                }
            }
            finally { sApplyingRemote = false; }
        }

        private static void AnnounceSelection()
        {
            Sim sim = PlumbBob.SelectedActor;
            if (sim != null && sim.SimDescription != null && (!PlayerModeEnabled || IsLocalPlayerSim(sim.SimDescription)))
                PublishShared(SelectionAnnouncement, NetworkSimId(sim.SimDescription), sim.ObjectId.Value, 0);
        }

        private static unsafe void InitializeBubbleProjection()
        {
            if (sBubblePtr != null) return;
            if (sBufferPtr == null) { PublishShared(BuildThreadObservation, 7, 0, 2); return; }
            sBubblePtr = sBufferPtr + 8336;
            PublishShared(BuildThreadObservation, sBubblePtr == null ? 7UL : 6UL, 0, 1);
        }

        private static unsafe void UpdateBubbleProjection()
        {
            if (sBubblePtr == null) return;
            int sequence = *(int*)(sBubblePtr + 4);
            if (sequence == 0) return;
            ulong simId = *(ulong*)(sBubblePtr + 8);
            bool visible = false;
            Vector2 screen = new Vector2();
            SimDescription description = FindNetworkSim(simId);
            if (description != null && description.CreatedSim != null)
                visible = World.GetObjectScreenSpacePos(description.CreatedSim.ObjectId, new Vector3(0f, 2f, 0f), out screen);
            if (*(int*)(sBubblePtr + 4) != sequence) return;
            lock (sPublishLock)
            {
                *(float*)(sBubblePtr + 24) = screen.x;
                *(float*)(sBubblePtr + 28) = screen.y;
                *(int*)(sBubblePtr + 20) = visible ? 1 : 0;
                *(int*)(sBubblePtr + 16) = sequence;
            }
        }

        private static bool sBuildSubscribed;
        private static bool sInBuildMode;
        private static void SubscribeUiTick()
        {
            UnsubscribeUiTick();
            sTickWindow = UIManager.GetSceneWindow();
            // WorldLoadFinished can precede creation of the scene window. The
            // simulator task and alarm remain available while UI attachment waits.
            if (sTickWindow == null) return;
            if (sTickWindow != null) sTickWindow.Tick += OnUiTick;
            sUiTickCount = 0;
            sSimulatorThreadReported = false;
        }
        private static void UnsubscribeUiTick()
        {
            if (sTickWindow != null) sTickWindow.Tick -= OnUiTick;
            sTickWindow = null;
        }
        private static void OnUiTick(WindowBase sender, UIEventArgs args)
        {
            if (MultiplayerSessionFailed) { PublishPendingMultiplayerFailure(); return; }
            PresentDriveCamera();
            // The engine can restore Pause after the world-load callback. A
            // paused simulator cannot run the queued correction task, so the
            // live UI tick must release that inherited speed first.
            if (sSessionClockStarted && PlayerModeEnabled &&
                Sims3.Gameplay.Gameflow.CurrentGameSpeed == Sims3.SimIFace.Gameflow.GameSpeed.Pause)
                LockSessionSpeed();
            ++sUiTickCount;
            // Transport and queue observation must not wait for a game-minute
            // alarm. Game mutations still run only on a simulator task.
            if (sUiTickCount % 2 == 0) ScheduleNetworkPump();
            if (sUiTickCount == 1 || sUiTickCount % 600 == 0)
                PublishShared(BuildThreadObservation, 2, 0, (ulong)sUiTickCount);
        }
        private static void SubscribeBuildObservation()
        {
            if (sBuildSubscribed) return;
            World.OnObjectPlacedInLotEventHandler += OnBuildObjectPlaced;
            World.OnObjectPendingDestructionEventHandler += OnBuildObjectDestroyed;
            World.OnHandToolSoldCallback += OnBuyObjectSold;
            World.OnHandToolEditCallback += OnBuyObjectEdited;
            World.OnObjectLotUpdateEventHandler += OnBuildObjectUpdated;
            World.OnWallsChangedCallback += OnBuildWallsChanged;
#if NATIVE_BUILD_TRACE
            World.OnUndoRedoStateChangeCallback += OnConstructionHistoryChanged;
#endif
            LotManager.EnteringBuildBuyMode += OnEnterBuildMode;
            LotManager.ExitingBuildBuyMode += OnExitBuildMode;
            sBuildSubscribed = true;
            Log("build observation subscribed");
        }

        private static void UnsubscribeBuildObservation()
        {
            if (!sBuildSubscribed) return;
            World.OnObjectPlacedInLotEventHandler -= OnBuildObjectPlaced;
            World.OnObjectPendingDestructionEventHandler -= OnBuildObjectDestroyed;
            World.OnHandToolSoldCallback -= OnBuyObjectSold;
            World.OnHandToolEditCallback -= OnBuyObjectEdited;
            World.OnObjectLotUpdateEventHandler -= OnBuildObjectUpdated;
            World.OnWallsChangedCallback -= OnBuildWallsChanged;
#if NATIVE_BUILD_TRACE
            World.OnUndoRedoStateChangeCallback -= OnConstructionHistoryChanged;
#endif
            LotManager.EnteringBuildBuyMode -= OnEnterBuildMode;
            LotManager.ExitingBuildBuyMode -= OnExitBuildMode;
            sInBuildMode = false;
            sBuildSnapshots.Clear();
            sBuildObjectMap.Clear();
            sBuildSubscribed = false;
        }

        private static void OnEnterBuildMode() { sInBuildMode = true; PublishShared(BuildThreadObservation, 3, 0, 1); Log("build mode entered"); }
        private static void OnExitBuildMode()
        {
            sInBuildMode = false;
            Log("build mode exited");
        }

        private static unsafe void ReceiveBuildObservation(uint type, ulong lot, ulong data1, ulong data2)
        {
            if (type == BuildWallsChanged) { Log("build receive walls changed lot=" + lot + "; geometry unavailable"); return; }
            if (type == BuildObjectDestroy) { ApplyBuildDestroy(lot, data1); return; }
            BuildSnapshot snapshot;
            if (type == BuildObjectHeader)
            {
                sBuildSnapshots[lot] = new BuildSnapshot { ObjectId = data1, TypeId = (uint)(data2 >> 32), GroupId = (uint)data2, Stage = 1 };
                return;
            }
            if (!sBuildSnapshots.TryGetValue(lot, out snapshot)) { Log("build receive incomplete: missing header lot=" + lot); return; }
            if (type == BuildObjectData && snapshot.Stage == 1)
            {
                snapshot.InstanceId = data1; snapshot.X = (uint)data2; snapshot.Y = (uint)(data2 >> 32); snapshot.Stage = 2; return;
            }
            if (type == BuildObjectTransform && snapshot.Stage == 2)
            {
                snapshot.Level = unchecked((int)data1); snapshot.Z = (uint)(data1 >> 32);
                snapshot.ForwardX = (uint)data2; snapshot.ForwardY = (uint)(data2 >> 32); snapshot.Stage = 3; return;
            }
            if (type == BuildObjectForward && snapshot.Stage == 3)
            {
                snapshot.ForwardZ = (uint)data1;
                uint xb = snapshot.X, yb = snapshot.Y, zb = snapshot.Z, fxb = snapshot.ForwardX, fyb = snapshot.ForwardY, fzb = snapshot.ForwardZ;
                float x = *(float*)&xb, y = *(float*)&yb, z = *(float*)&zb;
                float fx = *(float*)&fxb, fy = *(float*)&fyb, fz = *(float*)&fzb;
                sBuildSnapshots.Remove(lot);
                ApplyBuildObject(lot, snapshot, data2 == 1, new Vector3(x, y, z), new Vector3(fx, fy, fz));
                return;
            }
            Log("build receive incomplete: unexpected frame lot=" + lot + " type=" + type + " stage=" + snapshot.Stage);
            sBuildSnapshots.Remove(lot);
        }

        private static void OnBuildObjectPlaced(object sender, EventArgs e)
        {
            World.OnObjectPlacedInLotEventArgs a = e as World.OnObjectPlacedInLotEventArgs;
            if (PlayerNetworkTransportEnabled)
            {
                if (a != null) ObserveBuyPlacement(a.LotId, a.ObjectId, false);
                return;
            }
            if (sInBuildMode && !sApplyingBuild && a != null) CaptureBuildObject(a.LotId, a.ObjectId.Value, "placed");
        }
        private static void OnBuildObjectUpdated(object sender, EventArgs e)
        {
            World.OnObjectLotUpdateEventArgs a = e as World.OnObjectLotUpdateEventArgs;
            if (PlayerNetworkTransportEnabled) return;
            if (sInBuildMode && !sApplyingBuild && a != null) CaptureBuildObject(a.LotId, a.ObjectId.Value, "updated");
        }
        private static void OnBuildObjectDestroyed(object sender, EventArgs e)
        {
            World.OnObjectPendingDestructionEventArgs a = e as World.OnObjectPendingDestructionEventArgs;
            if (PlayerNetworkTransportEnabled)
            {
                if (a != null) ObserveBuyPlacement(a.LotId, a.ObjectId, true);
                return;
            }
            if (!sInBuildMode || sApplyingBuild || a == null || a.LotId == 0 || a.ObjectId.Value == 0) return;
            if (!PublishShared(BuildObjectDestroy, a.LotId, a.ObjectId.Value, 0)) Log("build destroy dropped: ring full");
            else Log("build destroy lot=" + a.LotId + " object=" + a.ObjectId.Value);
        }
        private static void OnBuildWallsChanged(object sender, World.WallsEventArgs e)
        {
#if NATIVE_BUILD_TRACE
            if (e != null && NativeBuyTrialActive() && sNativeBuyDestination == InWorldState.SubState.BuildMode)
                Log("construction walls changed lot=" + e.LotId);
#endif
            if (PlayerNetworkTransportEnabled) return;
            if (!sInBuildMode || sApplyingBuild || e == null || e.LotId == 0) return;
            if (!PublishShared(BuildWallsChanged, e.LotId, 0, 0)) Log("build walls notification dropped: ring full");
            else Log("build walls changed lot=" + e.LotId + " geometry unavailable");
        }

#if NATIVE_BUILD_TRACE
        private static void OnConstructionHistoryChanged(object sender, EventArgs e)
        {
            var history = e as World.UndoRedoStateChangeEventArgs;
            if (history != null && NativeBuyTrialActive())
            {
                ObserveBuyUndoHistory(history.UndoListLen, history.RedoListLen);
                if (sNativeBuyDestination != InWorldState.SubState.BuildMode) return;
                Log("construction history lot=" + sNativeBuyTrialLot.LotId +
                    " undo=" + history.UndoListLen + " redo=" + history.RedoListLen);
                ConfirmWallEdit(history.UndoListLen, history.RedoListLen);
            }
        }
#endif

        private static unsafe void CaptureBuildObject(ulong lot, ulong id, string reason)
        {
            if (lot == 0 || id == 0) return;
            try
            {
                GameObject obj = GameObject.GetObject<GameObject>(new ObjectGuid(id));
                if (obj == null || obj is Sim || obj.HasBeenDestroyed || !obj.InWorld || obj.InInventory) return;
                ResourceKey key = obj.GetResourceKeyForClone(false);
                if (key == ResourceKey.kInvalidResourceKey || key.InstanceId == 0) return;
                Vector3 pos = obj.Position, forward = obj.ForwardVector;
                uint x = *(uint*)&pos.x, y = *(uint*)&pos.y, z = *(uint*)&pos.z;
                uint fx = *(uint*)&forward.x, fy = *(uint*)&forward.y, fz = *(uint*)&forward.z;
                lock (sPublishLock)
                {
                    if (!CanPublishCount(4)) { Log("build object dropped: ring full id=" + id); return; }
                    PublishSharedLocked(BuildObjectHeader, lot, id, ((ulong)key.TypeId << 32) | key.GroupId);
                    PublishSharedLocked(BuildObjectData, lot, key.InstanceId, ((ulong)y << 32) | x);
                    PublishSharedLocked(BuildObjectTransform, lot, ((ulong)z << 32) | unchecked((uint)obj.Level), ((ulong)fy << 32) | fx);
                    PublishSharedLocked(BuildObjectForward, lot, fz, reason == "placed" ? 1UL : 0UL);
                }
                Log("build capture " + reason + " lot=" + lot + " object=" + id + " key=" + key + " position=" + pos + " level=" + obj.Level);
            }
            catch (Exception ex) { Log("build capture error id=" + id + " " + ex.GetType().Name); }
        }

        private static bool IsSafeBuildLot(ulong lot)
        {
            Sim selected = PlumbBob.SelectedActor;
            return selected != null && selected.LotCurrent != null && selected.LotCurrent.LotId == lot;
        }

        private static bool FiniteCoordinate(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value) && Math.Abs(value) < 4096f;
        }

        private static void ApplyBuildObject(ulong lot, BuildSnapshot snapshot, bool placed, Vector3 position, Vector3 forward)
        {
            if (!IsSafeBuildLot(lot) || snapshot.ObjectId == 0 || snapshot.InstanceId == 0 || snapshot.Level < -5 || snapshot.Level > 10 ||
                !FiniteCoordinate(position.x) || !FiniteCoordinate(position.y) || !FiniteCoordinate(position.z) ||
                !FiniteCoordinate(forward.x) || !FiniteCoordinate(forward.y) || !FiniteCoordinate(forward.z))
            { Log("build apply rejected invalid lot or transform id=" + snapshot.ObjectId); return; }
            ResourceKey key = new ResourceKey(snapshot.InstanceId, snapshot.TypeId, snapshot.GroupId);
            ulong localId;
            if (!sBuildObjectMap.TryGetValue(snapshot.ObjectId, out localId)) localId = snapshot.ObjectId;
            GameObject obj = GameObject.GetObject<GameObject>(new ObjectGuid(localId));
            try
            {
                sApplyingBuild = true;
                if (obj != null)
                {
                    if (obj is Sim || obj.HasBeenDestroyed || obj.InInventory || obj.IsOnHandTool || obj.LotCurrent == null || obj.LotCurrent.LotId != lot || obj.GetResourceKeyForClone(false) != key)
                    { Log("build apply rejected existing object mismatch id=" + snapshot.ObjectId); return; }
                }
                else
                {
                    if (!placed) { Log("build apply rejected missing object id=" + snapshot.ObjectId); return; }
                    obj = GlobalFunctions.CreateObject(key, position, snapshot.Level, forward) as GameObject;
                    if (obj == null) { Log("build create failed id=" + snapshot.ObjectId); return; }
                }
                sBuildObjectMap[snapshot.ObjectId] = obj.ObjectId.Value;
                obj.InternalOnSetLevel(snapshot.Level);
                obj.SetPosition(position);
                obj.SetForward(forward);
                Log("build applied object source=" + snapshot.ObjectId + " local=" + obj.ObjectId.Value + " lot=" + lot);
                PublishShared(BuildApplySuccess, lot, snapshot.ObjectId, obj.ObjectId.Value);
            }
            catch (Exception ex) { Log("build apply exception id=" + snapshot.ObjectId + " " + ex.GetType().Name); }
            finally { sApplyingBuild = false; }
        }

        private static void ApplyBuildDestroy(ulong lot, ulong sourceId)
        {
            ulong localId;
            if (!IsSafeBuildLot(lot) || !sBuildObjectMap.TryGetValue(sourceId, out localId))
            { Log("build destroy rejected unmapped object id=" + sourceId); return; }
            GameObject obj = GameObject.GetObject<GameObject>(new ObjectGuid(localId));
            if (obj == null || obj is Sim || obj.HasBeenDestroyed || obj.InInventory || obj.IsOnHandTool || obj.LotCurrent == null || obj.LotCurrent.LotId != lot)
            { Log("build destroy rejected unsafe object id=" + sourceId); return; }
            try { sApplyingBuild = true; obj.Destroy(); sBuildObjectMap.Remove(sourceId); Log("build destroyed source=" + sourceId + " local=" + localId); PublishShared(BuildApplySuccess, lot, sourceId, 0); }
            catch (Exception ex) { Log("build destroy exception id=" + sourceId + " " + ex.GetType().Name); }
            finally { sApplyingBuild = false; }
        }

        private static unsafe void PublishPosition()
        {
            // Multiplayer transforms/outfits use one owner-idle atomic snapshot.
            // The legacy unsequenced position stream remains for observer mode.
            if (!PlayerConfigurationReady || PlayerNetworkTransportEnabled || PlayerModeEnabled) return;
            Sim selected = PlumbBob.SelectedActor;
            if (selected == null || selected.SimDescription == null) return;
            Vector3 position = selected.Position;
            ulong id = NetworkSimId(selected.SimDescription);
            float dx = position.x - sLastPosition.x, dy = position.y - sLastPosition.y, dz = position.z - sLastPosition.z;
            sPositionTicks++;
            if (id == sLastPositionSim && dx * dx + dy * dy + dz * dz < 0.0625f && sPositionTicks < 20) return;
            uint x = *(uint*)&position.x, y = *(uint*)&position.y, z = *(uint*)&position.z;
            if (PublishShared(PositionSnapshot, id, ((ulong)y << 32) | x, z))
            {
                sLastPositionSim = id;
                sLastPosition = position;
                sPositionTicks = 0;
            }
        }

        private static void AttachInteractionQueues()
        {
            foreach (Sim sim in Sims3.Gameplay.Queries.GetObjects<Sim>())
            {
                if (sim == null || sim.InteractionQueue == null || sim.SimDescription == null) continue;
                ulong id = sim.ObjectId.Value;
                if (sObservedSims.ContainsKey(id)) continue;
                Sim captured = sim;
                InteractionQueue.QueueChangedCallback callback = delegate { ObserveQueue(captured); };
                sObservedSims.Add(id, sim);
                sQueueCallbacks.Add(id, callback);
                sim.InteractionQueue.QueueChanged += callback;
                ObserveInteractionCausalQueue(sim);
            }
        }

        private static void DetachInteractionQueues()
        {
            foreach (KeyValuePair<ulong, Sim> item in sObservedSims)
            {
                InteractionQueue.QueueChangedCallback callback;
                if (item.Value != null && item.Value.InteractionQueue != null && sQueueCallbacks.TryGetValue(item.Key, out callback))
                    item.Value.InteractionQueue.QueueChanged -= callback;
            }
            sObservedSims.Clear(); sQueueCallbacks.Clear(); sSeenInteractions.Clear();
            sSentChats.Clear(); sSentCancels.Clear(); sRemoteChats.Clear(); sRemoteInteractionIds.Clear(); sPendingDefinitions.Clear(); sPendingDestinations.Clear();
            sPendingParameters.Clear(); sInvalidParameters.Clear();
        }

        private static void ObserveQueue(Sim actor)
        {
            if (MultiplayerSessionFailed) { PublishPendingMultiplayerFailure(); return; }
            if (!PlayerConfigurationReady || (PlayerNetworkTransportEnabled && !PlayerModeEnabled)) return;
            if ((sApplyingRemote && !PlayerModeEnabled) || actor == null || actor.SimDescription == null || actor.InteractionQueue == null) return;
            try
            {
                if (PlayerModeEnabled) ObservePlayerStateQueue(actor);
                if (PlayerModeEnabled) { ObserveInteractionCausalQueue(actor); ObserveWireQueue(actor); }
                if (PlayerModeEnabled && !IsLocalPlayerSim(actor.SimDescription)) return;
                foreach (InteractionInstance item in new List<InteractionInstance>(actor.InteractionQueue.InteractionList))
                {
                    if (item == null || item.InteractionDefinition == null) continue;
                    if (sRemoteInteractionIds.ContainsKey(item.Id)) continue;
                    if (!PlayerModeEnabled && item.Cancelled && sSentChats.ContainsKey(item.Id) && !sSentCancels.ContainsKey(item.Id))
                    {
                        if (PublishShared(CancelChat, NetworkSimId(actor.SimDescription), item.Id, 0)) sSentCancels.Add(item.Id, true);
                    }
                    TerrainInteraction terrainItem = item as TerrainInteraction;
                    if (PlayerModeEnabled)
                    {
                        if (!item.Cancelled && !item.Autonomous && item.Target != null) CaptureWireAction(actor, item);
                        continue;
                    }
                    List<ParameterPacket> packets;
                    if (!item.Cancelled && !item.Autonomous && (PlayerModeEnabled ? IsLocalPlayerSim(actor.SimDescription) : actor.IsSelectable) && !sSentChats.ContainsKey(item.Id) && item.Target != null &&
                        TryEncodeParameters(item, out packets))
                    {
                        lock (sPublishLock)
                        {
                            if (CanPublishCount((uint)(packets.Count + (terrainItem != null ? 3 : 2))))
                            {
                                bool header = PublishSharedLocked(InteractionDefinitionHeader, NetworkSimId(actor.SimDescription), NetworkObjectId(item.Target), DefinitionHash(item.InteractionDefinition));
                                bool destination = header && (terrainItem == null || PublishDestination(NetworkSimId(actor.SimDescription), terrainItem.GetTargetPosition()));
                                foreach (ParameterPacket packet in packets)
                                    destination = destination && PublishSharedLocked(InteractionParameter, NetworkSimId(actor.SimDescription), packet.Header, packet.Value);
                                if (header && destination && PublishSharedLocked(InteractionCommand, NetworkSimId(actor.SimDescription), item.Id, 0))
                                {
                                    sSentChats.Add(item.Id, true);
                                    Log("command sent sim=" + NetworkSimId(actor.SimDescription) + " id=" + item.Id + " definition=" + item.InteractionDefinition.GetType().FullName + " target=" + NetworkObjectId(item.Target));
                                }
                            }
                        }
                    }
                    if (sSeenInteractions.ContainsKey(item.Id)) continue;
                    if (sSeenInteractions.Count >= 16384) return;
                    ulong target = item.Target != null ? NetworkObjectId(item.Target) : 0UL;
                    ulong hash = DefinitionHash(item.InteractionDefinition);
                    if (PublishShared(InteractionObserved, NetworkSimId(actor.SimDescription), target, hash))
                        sSeenInteractions.Add(item.Id, true);
                }
            }
            catch (Exception ex) { Log("queue observe error=" + ex.GetType().Name); FailMultiplayerSession("QUEUE_OBSERVATION", ex.GetType().Name + ": " + ex.Message); }
        }

        private static unsafe bool TryEncodeParameters(InteractionInstance item, out List<ParameterPacket> packets)
        {
            packets = new List<ParameterPacket>();
            if (item.SelectedObjects == null) return true;
            if (item.SelectedObjects.Count > 64) return false;
            foreach (object value in item.SelectedObjects)
            {
                uint kind; ulong encoded;
                if (value == null) { kind = 0; encoded = 0; }
                else if (value is IGameObject) { kind = 1; encoded = NetworkObjectId((IGameObject)value); }
                else if (value is SimDescription) { kind = 2; encoded = NetworkSimId((SimDescription)value); }
                else if (value is int) { kind = 3; encoded = unchecked((ulong)(long)(int)value); }
                else if (value is long) { kind = 4; encoded = unchecked((ulong)(long)value); }
                else if (value is ulong) { kind = 5; encoded = (ulong)value; }
                else if (value is bool) { kind = 6; encoded = (bool)value ? 1UL : 0UL; }
                else if (value is float) { kind = 7; float f = (float)value; encoded = *(uint*)&f; }
                else if (value is double) { kind = 8; double d = (double)value; encoded = *(ulong*)&d; }
                else if (value is ObjectGuid) { kind = 9; encoded = ((ObjectGuid)value).Value; }
                else { Log("interaction parameter unsupported: " + value.GetType().FullName); return false; }
                packets.Add(new ParameterPacket { Header = ((ulong)kind << 32) | (uint)packets.Count, Value = encoded });
            }
            return true;
        }

        private static unsafe bool CanPublishCount(uint count)
        {
            if (sBufferPtr == null) return false;
            uint write = *(uint*)(sBufferPtr + 16), read = *(uint*)(sBufferPtr + 20);
            return count <= RingCapacity && unchecked(write - read) <= RingCapacity - count;
        }

        private static unsafe bool PublishDestination(ulong sim, Vector3 position)
        {
            uint x = *(uint*)&position.x, y = *(uint*)&position.y, z = *(uint*)&position.z;
            return PublishShared(InteractionDestination, sim, ((ulong)y << 32) | x, z);
        }

        private static ulong DefinitionHash(InteractionDefinition definition)
        {
            string name = definition.GetType().FullName;
            SocialInteractionA.Definition social = definition as SocialInteractionA.Definition;
            if (social != null) name += ":" + social.ActionKey;
            ulong hash = 14695981039346656037UL;
            foreach (char ch in name) { hash ^= ch; hash = unchecked(hash * 1099511628211UL); }
            return hash;
        }

        private static ulong NetworkObjectId(IGameObject value)
        {
            if (value == null) return 0;
            ulong purchaseId;
            GameObject purchased;
            if (sLiveBuyObjectIds.TryGetValue(value.ObjectId.Value, out purchaseId) &&
                sLiveBuyObjects.TryGetValue(purchaseId, out purchased) && purchased == value) return purchaseId;
            Sim sim = value as Sim;
            if (sim != null && sim.SimDescription != null)
            {
                ulong id = NetworkSimId(sim.SimDescription);
                if (id > 0x5453335000000000UL && id <= 0x5453335000000008UL) return id;
            }
            CarOwnable car = value as CarOwnable;
            if (car != null)
                foreach (KeyValuePair<ulong, CarOwnable> pair in sDriveCars)
                    if (pair.Value == car) return pair.Key + DriveCarNetworkOffset;
            return value.ObjectId.Value;
        }

        private static IGameObject FindNetworkObject(ulong id)
        {
            if ((id & ~LiveBuyObjectMask) == LiveBuyObjectPrefix)
            {
                GameObject purchased;
                return sLiveBuyObjects.TryGetValue(id, out purchased) && !purchased.HasBeenDestroyed ? purchased : null;
            }
            if (id > PlayerNetworkBase + DriveCarNetworkOffset && id <= PlayerNetworkBase + DriveCarNetworkOffset + 8)
            {
                CarOwnable car;
                return sDriveCars.TryGetValue(id - DriveCarNetworkOffset, out car) && car != null && !car.HasBeenDestroyed ? car : null;
            }
            if (id > 0x5453335000000000UL && id <= 0x5453335000000008UL)
            {
                SimDescription description = FindNetworkSim(id);
                return description != null ? description.CreatedSim : null;
            }
            return GameObject.GetObject<IGameObject>(new ObjectGuid(id));
        }

        private static void Unsubscribe()
        {
            if (sSelected != null) EventTracker.RemoveListener(sSelected);
            if (sDirected != null) EventTracker.RemoveListener(sDirected);
            if (sSuccess != null) EventTracker.RemoveListener(sSuccess);
            if (sCanceled != null) EventTracker.RemoveListener(sCanceled);
            sSelected = sDirected = sSuccess = sCanceled = null;
        }

        private static void Log(string message)
        {
            try { LogToNativeBridge(message); } catch { }
        }
    }
}
