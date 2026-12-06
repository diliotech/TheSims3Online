using System;
using System.Collections.Generic;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.ActorSystems;
using Sims3.Gameplay.Abstracts;
using Sims3.Gameplay.Autonomy;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Interactions;
using Sims3.Gameplay.Interfaces;
using Sims3.Gameplay.ThoughtBalloons;
using Sims3.SimIFace;

// Exercises the actual production policy against observable EA API stand-ins.
// It starts no game, creates no windows and never calls a native animation API.
namespace Sims3.SimIFace
{
    public struct ObjectGuid { public ulong Value; public ObjectGuid(ulong value) { Value = value; } }
    public enum AwarenessLevel { OverlayNone = 5 }
    public interface IEvent { }
    public delegate void SacsEventHandler(StateMachineClient machine, IEvent evt);
    public sealed class StateMachineClient
    {
        private readonly List<SacsEventHandler> handlers = new List<SacsEventHandler>();
        public int Count { get { return handlers.Count; } }
        public bool RemoveEventHandler(SacsEventHandler handler) { return handlers.Remove(handler); }
        public void AddPersistentStateEnteredEventHandler(string name, SacsEventHandler handler)
        { if (name != "standing_idle" && name != "custom_idle" && name != "dynamic_idle" && name != "DynamicIdle" && name != "chair_idle") throw new Exception("unexpected state"); handlers.Add(handler); }
    }
    public static class Animation { public static int LookVisibilityCalls; public static void SetLookAtsHidden(ObjectGuid id, bool hidden) { LookVisibilityCalls++; } }
}
namespace Sims3.Gameplay.Interactions { public class InteractionInstance { public bool Cancelled; } }
namespace Sims3.Gameplay.CAS { public class SimDescription { public Sim CreatedSim; public ulong Id; } }
namespace Sims3.Gameplay.Abstracts { public class GameObject { } }
namespace Sims3.Gameplay.Interfaces { public interface ISittable { string GetIdleStateName(Sim sim); } }
namespace Sims3.Gameplay.ActorSystems
{
    public class InteractionQueue
    {
        public delegate void QueueChangedCallback();
        public event QueueChangedCallback QueueChanged;
        public readonly List<InteractionInstance> InteractionList = new List<InteractionInstance>();
        public InteractionInstance RunningInteraction, TransitionInteraction;
        public void Add(InteractionInstance interaction) { InteractionList.Add(interaction); Changed(); }
        public void Clear() { InteractionList.Clear(); Changed(); }
        public void Changed() { if (QueueChanged != null) QueueChanged(); }
        public int Subscribers { get { return QueueChanged == null ? 0 : QueueChanged.GetInvocationList().Length; } }
    }
    public class Posture { public StateMachineClient CurrentStateMachine; }
    public sealed class SittingPosture : Posture
    {
        public GameObject Container;
        public void TriggerFacialIdle(StateMachineClient machine, IEvent evt) { }
    }
    public static class SittingHelpers { public static ISittable CastToSittable(GameObject obj) { return obj as ISittable; } }
    public sealed class LookAtManager
    {
        public bool IsEnabled = true;
        public int DisableCalls, EnableCalls;
        public void DisableLookAts() { IsEnabled = false; DisableCalls++; }
        public void EnableLookAts() { IsEnabled = true; EnableCalls++; }
    }
    public class IdleAnimationTrack
    {
        public int Count = 3;
        public void Clear() { Count = 0; }
    }
    public class TimedIdleAnimationTrack : IdleAnimationTrack
    {
        private float mNextAnimTime = 10f;
        public float Next { get { return mNextAnimTime; } }
        public void ResetTimer(float minutes) { mNextAnimTime = 100f + minutes; }
    }
    public sealed class IdleManager
    {
        private static int kStandingIdleChance = 25, kSeatedIdleChance = 25, kMoodIdleChance = 25,
            kBuffIdleChance = 25, kTraitIdleChance = 25, kFacialMoodIdleChance = 25,
            kFacialBuffIdleChance = 25, kFacialTraitIdleChance = 25;
        public static Dictionary<int, string> sMoodIdleAnimations = new Dictionary<int, string> { { 1, "mood" } };
        public static Dictionary<int, string> sTraitIdleAnimations = new Dictionary<int, string> { { 1, "trait" } };
        public static Dictionary<int, string> sBuffIdleAnimations = new Dictionary<int, string> { { 1, "need" } };
        public static int IdleOdds { get { return kStandingIdleChance + kSeatedIdleChance + kMoodIdleChance +
            kBuffIdleChance + kTraitIdleChance + kFacialMoodIdleChance + kFacialBuffIdleChance + kFacialTraitIdleChance; } }
        public bool IsCrying { get { return cryingCauses != 0; } }
        public int cryingCauses = 1;
        public void StopCrying(int causes) { cryingCauses &= ~causes; }
        private IdleAnimationTrack mNonDistress = new IdleAnimationTrack();
        private IdleAnimationTrack[] mDistressImmediate = new IdleAnimationTrack[] { new IdleAnimationTrack() };
        private TimedIdleAnimationTrack[] mDistressTimed = new TimedIdleAnimationTrack[] { new TimedIdleAnimationTrack() };
        public bool DisallowUniqueIdleAnimations;
        public int FacialStops, FacialJazzStops, SoundStops;
        public int Pending { get { return mNonDistress.Count + mDistressImmediate[0].Count + mDistressTimed[0].Count; } }
        public float Timer { get { return mDistressTimed[0].Next; } }
        public void StopFacialIdle(bool jazz) { if (jazz) FacialJazzStops++; else FacialStops++; }
        public void StopIdleSound() { SoundStops++; }
    }
}
namespace Sims3.Gameplay.Autonomy
{
    public sealed class OverlayComponent
    {
        private int mInteractionPartsUsedFlags;
        public int Stops;
        public int Mask { get { return mInteractionPartsUsedFlags; } set { mInteractionPartsUsedFlags = value; } }
        public void StopAllOverlays() { Stops++; }
        public void UpdateInteractionFreeParts(AwarenessLevel level) { mInteractionPartsUsedFlags = 0x1fe; }
    }
}
namespace Sims3.Gameplay.ThoughtBalloons
{
    public sealed class ThoughtBalloonManager
    {
        private readonly List<ulong> mBalloonBlockers = new List<ulong>();
        public object CurrentBalloon = new object();
        public int Killed;
        public bool KillBalloon(object balloon) { if (CurrentBalloon != balloon) throw new Exception("wrong balloon"); CurrentBalloon = null; Killed++; return true; }
        public void OtherBlocker(ulong id) { mBalloonBlockers.Add(id); }
        public int Count { get { return mBalloonBlockers.Count; } }
        public bool Contains(ulong id) { return mBalloonBlockers.Contains(id); }
    }
}
namespace Sims3.Gameplay.Actors
{
    public sealed class Sim
    {
        public bool HasBeenDestroyed, IsRouting;
        public bool InWorld = true;
        public SimDescription SimDescription;
        public InteractionInstance CurrentInteraction;
        public InteractionQueue InteractionQueue = new InteractionQueue();
        public IdleManager IdleManager = new IdleManager();
        public LookAtManager LookAtManager = new LookAtManager();
        public OverlayComponent OverlayComponent = new OverlayComponent();
        public ThoughtBalloonManager ThoughtBalloonManager = new ThoughtBalloonManager();
        public ObjectGuid ObjectId;
        public Posture Standing, Posture;
        public sealed class StandingPosture : Posture { public int Defaults; public void SetDefaultIdleAnim() { Defaults++; } }
        public Sim(ulong id)
        {
            ObjectId = new ObjectGuid(id);
            SimDescription = new SimDescription(); SimDescription.Id = id; SimDescription.CreatedSim = this;
            Standing = new StandingPosture(); Standing.CurrentStateMachine = new StateMachineClient();
            Standing.CurrentStateMachine.AddPersistentStateEnteredEventHandler("standing_idle", ChooseStandingIdle);
            Standing.CurrentStateMachine.AddPersistentStateEnteredEventHandler("custom_idle", PlayCustomIdle);
            Standing.CurrentStateMachine.AddPersistentStateEnteredEventHandler("dynamic_idle", PlayDynamicIdle);
            Posture = Standing;
        }
        public void ChooseStandingIdle(StateMachineClient machine, IEvent evt) { }
        public void ChooseSeatedIdle(StateMachineClient machine, IEvent evt) { }
        public void PlayCustomIdle(StateMachineClient machine, IEvent evt) { }
        public void PlayDynamicIdle(StateMachineClient machine, IEvent evt) { }
    }
}
namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private sealed class Chair : GameObject, ISittable { public string GetIdleStateName(Sim sim) { return "chair_idle"; } }
        private static bool PlayerModeEnabled = true;
        private static readonly Dictionary<int, SimDescription> sPlayerSims = new Dictionary<int, SimDescription>();
        private static readonly List<ulong> locked = new List<ulong>();
        private static readonly List<string> messages = new List<string>();
        private static ulong NetworkSimId(SimDescription description) { return description == null ? 0UL : description.Id; }
        private static bool WirePositionLocked(ulong id) { return locked.Contains(id); }
        private static void Log(string message) { messages.Add(message); }
        private static void SessionPolicyError(string scope, Exception error) { throw new Exception(scope, error); }
        private static void Require(bool condition, string label) { if (!condition) throw new Exception("FAIL: " + label); }
        public static void Main()
        {
            Sim local = new Sim(1), peer = new Sim(2);
            local.ThoughtBalloonManager.OtherBlocker(99);
            sPlayerSims.Add(1, local.SimDescription); sPlayerSims.Add(2, peer.SimDescription);
            StartPlayerPresentationPolicy();
            Require(IdleManager.IdleOdds == 0 && IdleManager.sMoodIdleAnimations.Count == 0 &&
                IdleManager.sTraitIdleAnimations.Count == 0 && IdleManager.sBuffIdleAnimations.Count == 0 &&
                !local.IdleManager.IsCrying, "ambient choices, need-driven clips and idle crying suppressed");
            Require(!local.LookAtManager.IsEnabled && !peer.LookAtManager.IsEnabled, "both local and peer quiet look-at");
            Require(local.IdleManager.DisallowUniqueIdleAnimations && peer.IdleManager.DisallowUniqueIdleAnimations, "both idle generators blocked");
            Require(local.OverlayComponent.Mask == 0x1fe && peer.OverlayComponent.Mask == 0x1fe, "quiet overlay mask");
            Require(local.ThoughtBalloonManager.Count == 2 && local.ThoughtBalloonManager.Killed == 1 && peer.ThoughtBalloonManager.Count == 1, "unique balloon blocker and active balloon suppression");
            Require(local.IdleManager.Pending == 0 && local.IdleManager.Timer > 10f, "idle-only tracks and timers suppressed");
            Require(local.IdleManager.FacialStops == 1 && local.IdleManager.FacialJazzStops == 1, "both facial idle controllers stopped");
            Require(local.Standing.CurrentStateMachine.Count == 0 && local.InteractionQueue.Subscribers == 1, "specific idle callback removed and one queue observer");
            EnforcePlayerPresentationPolicy();
            Require(local.InteractionQueue.Subscribers == 1 && local.ThoughtBalloonManager.Count == 2, "reapply is balanced");

            InteractionInstance manual = new InteractionInstance();
            local.InteractionQueue.Add(manual);
            Require(local.LookAtManager.IsEnabled && !local.IdleManager.DisallowUniqueIdleAnimations && local.OverlayComponent.Mask == 0 && local.Standing.CurrentStateMachine.Count == 0 && IdleManager.IdleOdds == 0, "manual Run restores its animation layers while ambient callbacks and choices stay disabled");
            Require(local.IdleManager.Timer == 10f && local.ThoughtBalloonManager.Count == 2, "timer restored but EA balloons remain disabled during commands");
            local.CurrentInteraction = manual; local.OverlayComponent.Mask = 0x80;
            int stops = local.OverlayComponent.Stops, facialStops = local.IdleManager.FacialStops, jazzStops = local.IdleManager.FacialJazzStops;
            EnforcePlayerPresentationPolicy();
            Require(local.OverlayComponent.Mask == 0x80 && local.OverlayComponent.Stops == stops && local.IdleManager.FacialStops == facialStops && local.IdleManager.FacialJazzStops == jazzStops, "running manual state and facial animation untouched");
            local.CurrentInteraction = null; local.InteractionQueue.Clear();
            EnforcePlayerPresentationPolicy();
            Require(!local.LookAtManager.IsEnabled, "quiet suppression resumes after command");
            local.OverlayComponent.Mask = 0x40;
            PreparePlayerPresentationForCommand(local);
            Require(local.OverlayComponent.Mask == 0x40 && local.LookAtManager.IsEnabled, "producer hook preserves newer manual overlay mask");
            local.IsRouting = true; EnforcePlayerPresentationPolicy();
            Require(local.LookAtManager.IsEnabled, "route outside queue stays protected");
            local.IsRouting = false; local.InteractionQueue.TransitionInteraction = manual; EnforcePlayerPresentationPolicy();
            Require(local.LookAtManager.IsEnabled, "transition outside list stays protected");
            local.InteractionQueue.TransitionInteraction = null; local.InteractionQueue.RunningInteraction = manual; EnforcePlayerPresentationPolicy();
            Require(local.LookAtManager.IsEnabled, "running interaction outside list stays protected");
            local.InteractionQueue.RunningInteraction = null; locked.Add(1); EnforcePlayerPresentationPolicy();
            Require(local.LookAtManager.IsEnabled, "wire receiver chain protected"); locked.Clear();

            SittingPosture sitting = new SittingPosture(); sitting.Container = new Chair(); sitting.CurrentStateMachine = new StateMachineClient();
            sitting.CurrentStateMachine.AddPersistentStateEnteredEventHandler("DynamicIdle", local.ChooseSeatedIdle);
            sitting.CurrentStateMachine.AddPersistentStateEnteredEventHandler("chair_idle", sitting.TriggerFacialIdle);
            local.Posture = sitting;
            EnforcePlayerPresentationPolicy(); EnforcePlayerPresentationPolicy();
            Require(sitting.CurrentStateMachine.Count == 0 && local.Standing.CurrentStateMachine.Count == 3, "seated idles suppressed independently of standing machine");
            local.InteractionQueue.Add(manual);
            Require(sitting.CurrentStateMachine.Count == 0, "seated idle handlers stay disabled during commands");
            local.InteractionQueue.Clear(); local.Posture = local.Standing;

            ThoughtBalloonManager previous = peer.ThoughtBalloonManager;
            peer.ThoughtBalloonManager = new ThoughtBalloonManager();
            EnforcePlayerPresentationPolicy();
            Require(previous.Count == 0 && peer.ThoughtBalloonManager.Count == 1, "replaced manager releases only owned token");
            peer.HasBeenDestroyed = true;
            EnforcePlayerPresentationPolicy();
            Require(peer.InteractionQueue.Subscribers == 0 && peer.ThoughtBalloonManager.Count == 0, "destroyed actor cleanup does not require live native state");
            StopPlayerPresentationPolicy();
            Require(IdleManager.IdleOdds == 200 && IdleManager.sMoodIdleAnimations.Count == 1 &&
                IdleManager.sTraitIdleAnimations.Count == 1 && IdleManager.sBuffIdleAnimations.Count == 1,
                "stopping multiplayer restores ambient tuning");
            Require(local.ThoughtBalloonManager.Count == 1 && local.ThoughtBalloonManager.Contains(99) && local.InteractionQueue.Subscribers == 0, "stop preserves external blocker and balances observer");
            Require(local.LookAtManager.IsEnabled && !local.IdleManager.DisallowUniqueIdleAnimations && local.Standing.CurrentStateMachine.Count == 3, "stop restores owned quiet changes");

            sPlayerSims.Clear(); Sim priorDisabled = new Sim(3); priorDisabled.LookAtManager.IsEnabled = false; priorDisabled.IdleManager.DisallowUniqueIdleAnimations = true;
            sPlayerSims.Add(1, priorDisabled.SimDescription); StartPlayerPresentationPolicy(); StopPlayerPresentationPolicy();
            Require(!priorDisabled.LookAtManager.IsEnabled && priorDisabled.IdleManager.DisallowUniqueIdleAnimations, "preexisting presentation restrictions preserved");
            sPlayerSims.Clear(); sPlayerSims.Add(1, new SimDescription()); StartPlayerPresentationPolicy(); EnforcePlayerPresentationPolicy(); StopPlayerPresentationPolicy();
            PlayerModeEnabled = false; Sim legacy = new Sim(4); sPlayerSims[1] = legacy.SimDescription;
            StartPlayerPresentationPolicy(); EnforcePlayerPresentationPolicy();
            Require(legacy.LookAtManager.IsEnabled && !legacy.IdleManager.DisallowUniqueIdleAnimations && legacy.ThoughtBalloonManager.Count == 0, "legacy mode unchanged");
            Require(messages.Exists(delegate(string line) { return line.IndexOf("player presentation enabled") >= 0 && line.IndexOf("breathing=preserved") >= 0; }), "honest neutral breathing marker");
            Console.WriteLine("Production presentation policy: two players, balanced tokens/hooks/flags/timers, command-before-Run restore, running/transition/wire/routes, manager replacement, destruction, unborn Sim and legacy verified.");
        }
    }
}
