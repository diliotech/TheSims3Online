using System;
using System.Collections.Generic;
using System.Reflection;
using Sims3.Gameplay;
using Sims3.Gameplay.Abstracts;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Autonomy;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.Interactions;
using Sims3.SimIFace;
using Sims3.SimIFace.BuildBuy;
using Sims3.UI;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const ulong LiveBuyObjectPrefix = 0x5453420000000000UL;
        private const ulong LiveBuyObjectMask = 0x000000ffffffffffUL;
        private static readonly Dictionary<ulong, GameObject> sLiveBuyObjects = new Dictionary<ulong, GameObject>();
        private static readonly Dictionary<ulong, ulong> sLiveBuyObjectIds = new Dictionary<ulong, ulong>();
        private static readonly Dictionary<ResourceKey, string> sLiveBuyLabels = new Dictionary<ResourceKey, string>();

#if NATIVE_BUY_TRIAL
        private static Lot sNativeBuyTrialLot;
        private static DateTime sNativeBuyTrialDeadline;
        private static DateTime sNativeBuyTrialSample;
        private static bool sNativeBuyTrialQueued;
        private static bool sNativeBuyHudQueued;
        private static InWorldState.SubState sNativeBuyDestination;
        private static readonly MethodInfo sBuildBuyTransitionCheck = typeof(GameStates).GetMethod(
            "get_IsCurrentlySwitchingSubStates", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

        private static bool BuildBuyTransitionPending()
        {
            if (sBuildBuyTransitionCheck == null) return KeepNativeBuyRunning() && !NativeBuildBuyStateMatches();
            return (bool)sBuildBuyTransitionCheck.Invoke(null, null);
        }

        private static bool BuyReadyFromHud()
        {
            Sim actor = Sim.ActiveActor;
            return sRecoveryReadySent && (NativeBuyTrial.Allowed(actor, actor) || NativeBuyTrial.CanSwitch(actor)) &&
                !GameUtils.IsPaused() &&
                Sims3.Gameplay.Gameflow.CurrentGameSpeed == Sims3.SimIFace.Gameflow.GameSpeed.Normal &&
                Object.Equals(AppDomain.CurrentDomain.GetData("TS3MP.NativeBuyPauseHooksReady"), true);
        }

        private static bool OpenBuyFromHud(int destination)
        {
#if NATIVE_BUILD_TRACE
            bool build = destination == 1;
            if (build && !Object.Equals(AppDomain.CurrentDomain.GetData("TS3MP.NativeBuildHudHookReady"), true)) return false;
#else
            if (destination != 0) return false;
            const bool build = false;
#endif
            if (sNativeBuyHudQueued || !BuyReadyFromHud() || BuildBuyTransitionPending()) return false;
            Sim actor = Sim.ActiveActor;
            bool switching = NativeBuyTrial.CanSwitch(actor);
            if (switching && sNativeBuyDestination == (build ? InWorldState.SubState.BuildMode : InWorldState.SubState.BuyMode))
                return false;
            sNativeBuyHudQueued = true;
            try
            {
                if (NativeBuyTrial.QueueOpen(actor, actor, build, switching, true)) return true;
            }
            catch
            {
                sNativeBuyHudQueued = false;
                throw;
            }
            sNativeBuyHudQueued = false;
            return false;
        }

        private static void QueueNativeBuyTrial()
        {
            Sim actor = Sim.ActiveActor;
            if (sNativeBuyTrialQueued || !sRecoveryReadySent ||
                !NativeBuyTrial.Allowed(actor, actor) || actor.CurrentInteraction != null ||
                !Object.Equals(AppDomain.CurrentDomain.GetData("TS3MP.NativeBuyPauseHooksReady"), true) ||
                GameUtils.IsPaused() ||
                Sims3.Gameplay.Gameflow.CurrentGameSpeed != Sims3.SimIFace.Gameflow.GameSpeed.Normal) return;
            sNativeBuyTrialQueued = true;
            bool queued = actor.InteractionQueue.Add(NativeBuyTrial.Singleton.CreateInstance(actor, actor,
                new InteractionPriority(InteractionPriorityLevel.UserDirected), false, true));
            Log("native buy trial queued through Sim interaction=" + queued);
        }

        private static bool NativeBuyTrialActive()
        {
            return sNativeBuyTrialLot != null &&
                (DateTime.UtcNow < sNativeBuyTrialDeadline || NativeBuildBuyStateMatches());
        }

        private static bool NativeBuildBuyStateMatches()
        {
            if (sNativeBuyDestination == InWorldState.SubState.BuyMode) return GameStates.IsBuyState;
#if NATIVE_BUILD_TRACE
            if (sNativeBuyDestination == InWorldState.SubState.BuildMode)
                return GameStates.GetInWorldSubState() is BuildModeState;
#endif
            return false;
        }

        private static bool KeepNativeBuyRunning()
        {
            return sNativeBuyTrialLot != null && (NativeBuildBuyStateMatches() ||
                (DateTime.UtcNow < sNativeBuyTrialDeadline && GameStates.NextInWorldStateId == sNativeBuyDestination));
        }

        private static void ObserveNativeBuyTrial()
        {
            if (DateTime.UtcNow < sNativeBuyTrialSample) return;
            sNativeBuyTrialSample = DateTime.UtcNow.AddSeconds(1);
            Log("native buy trial sample ticks=" + Sims3.Gameplay.Utilities.SimClock.CurrentTicks +
                " paused=" + GameUtils.IsPaused() + " speed=" + Sims3.Gameplay.Gameflow.CurrentGameSpeed +
                " commandClockReady=" + NetworkClockReadyForCommand);
        }

        public sealed class NativeBuyTrial : Interaction<Sim, Sim>
        {
            public static readonly InteractionDefinition Singleton = new Definition();

            internal static bool Allowed(Sim actor, Sim target)
            {
                return PlayerModeEnabled && PlayerBootstrapComplete && !MultiplayerSessionFailed &&
                    actor != null && actor == target && actor == Sim.ActiveActor &&
                    actor.LotCurrent != null && !actor.LotCurrent.IsWorldLot &&
                    LotManager.GetLotAtPoint(actor.Position) == actor.LotCurrent &&
                    !GameStates.IsBuildBuyLikeState;
            }

            protected override bool Run()
            {
                return QueueOpen(Actor, Target, false);
            }

            internal static bool CanSwitch(Sim actor)
            {
                return PlayerModeEnabled && PlayerBootstrapComplete && !MultiplayerSessionFailed &&
                    actor != null && actor == Sim.ActiveActor && sNativeBuyTrialLot != null &&
                    actor.LotCurrent == sNativeBuyTrialLot && LotManager.ActiveLot == sNativeBuyTrialLot &&
                    LotManager.GetLotAtPoint(actor.Position) == sNativeBuyTrialLot && NativeBuildBuyStateMatches();
            }

            internal static bool QueueOpen(Sim actor, Sim target, bool build, bool switching = false, bool hud = false)
            {
                if (switching ? !CanSwitch(actor) : !Allowed(actor, target)) return false;
                if (!Object.Equals(AppDomain.CurrentDomain.GetData("TS3MP.NativeBuyPauseHooksReady"), true))
                { Log("native buy trial refused: pause hooks unavailable"); return false; }
                Lot lot = actor.LotCurrent;
                Simulator.AddObject(new Sims3.Gameplay.OneShotFunctionTask(new Sims3.Gameplay.Function(delegate
                {
                    if (hud) sNativeBuyHudQueued = false;
                    if (BuildBuyTransitionPending() ||
                        (switching ? !CanSwitch(actor) : !Allowed(actor, target)) || actor.LotCurrent != lot) return;
                    if (GameUtils.IsPaused() ||
                        Sims3.Gameplay.Gameflow.CurrentGameSpeed != Sims3.SimIFace.Gameflow.GameSpeed.Normal)
                    { Log("native buy trial refused: simulation was not running at normal speed"); return; }
                    InWorldState.SubState originalDestination = sNativeBuyDestination;
                    DateTime originalDeadline = sNativeBuyTrialDeadline;
                    sNativeBuyTrialLot = lot;
                    sNativeBuyDestination = build ? InWorldState.SubState.BuildMode : InWorldState.SubState.BuyMode;
                    sNativeBuyTrialDeadline = DateTime.UtcNow.AddSeconds(5);
                    try
                    {
#if NATIVE_BUILD_TRACE
                        if (build && !BeginWallEditor(lot.LotId))
                            throw new InvalidOperationException("construction native capture is unavailable");
#endif
                        if (!switching) BaselineBuyLot(lot);
                        AppDomain.CurrentDomain.SetData("TS3MP.NativeBuyPauseGate",
                            new Predicate<int>(delegate(int unused) { return KeepNativeBuyRunning(); }));
                        lot.BuildBuyEnabledOnLot = true;
#if NATIVE_BUILD_TRACE
                        if (build) GameStates.TransitionToBuildMode(lot, null);
                        else
#endif
                            GameStates.TransitionToBuyMode(lot, null);
                        if (hud) Log("native build/buy HUD transition requested mode=" + sNativeBuyDestination +
                            " switching=" + switching);
                    }
                    catch (Exception error)
                    {
                        sNativeBuyTrialLot = switching ? lot : null;
                        sNativeBuyDestination = originalDestination;
                        sNativeBuyTrialDeadline = originalDeadline;
                        Log("native buy trial transition failed " + error);
                    }
                })));
                return true;
            }

            private sealed class Definition : InteractionDefinition<Sim, Sim, NativeBuyTrial>
            {
                protected override string GetInteractionName(Sim actor, Sim target, InteractionObjectPair iop)
                { return ModText("Buy.Menu"); }
                protected override bool Test(Sim actor, Sim target, bool autonomous, ref GreyedOutTooltipCallback tooltip)
                { return !autonomous && Allowed(actor, target); }
            }
        }
#if NATIVE_BUILD_TRACE
        public sealed class NativeConstructionTrial : Interaction<Sim, Sim>
        {
            public static readonly InteractionDefinition Singleton = new Definition();

            protected override bool Run()
            { return NativeBuyTrial.QueueOpen(Actor, Target, true); }

            private sealed class Definition : InteractionDefinition<Sim, Sim, NativeConstructionTrial>
            {
                protected override string GetInteractionName(Sim actor, Sim target, InteractionObjectPair iop)
                { return ModText("Build.TraceMenu"); }
                protected override bool Test(Sim actor, Sim target, bool autonomous, ref GreyedOutTooltipCallback tooltip)
                { return !autonomous && NativeBuyTrial.Allowed(actor, target); }
            }
        }
#endif
#endif

        public sealed class LiveBuy : Interaction<Sim, Sim>
        {
            public static readonly InteractionDefinition Singleton = new Definition();
            private ulong mLot;
            private Vector3 mPosition, mForward;
            private int mLevel;
            internal ulong PurchaseLot { get { return mLot; } }

            private static bool CanShop(Sim actor, Sim target)
            {
                if (!PlayerModeEnabled || MultiplayerSessionFailed || actor == null ||
                    actor != target || !actor.InWorld || actor.HasBeenDestroyed) return false;
                Lot lot = actor.LotCurrent;
                return lot != null && !lot.IsWorldLot && LotManager.GetLotAtPoint(actor.Position) == lot;
            }

            private static List<BuildBuyProduct> Products()
            {
                var catalog = new List<BuildBuyProduct>();
                var products = UserToolUtils.GetObjectProductListFiltered(
                    (uint)BuildBuyProduct.eBuyCategory.kBuyCategoryComfort, UInt32.MaxValue,
                    (ulong)BuildBuyProduct.eBuySubCategory.kBuySubCategoryLivingChairs,
                    UInt64.MaxValue, UInt64.MaxValue, 0, UInt32.MaxValue, 0, 0);
                if (products == null) return catalog;
                var keys = new Dictionary<ResourceKey, bool>();
                foreach (object entry in products)
                {
                    BuildBuyProduct product = entry as BuildBuyProduct;
                    if (product == null || !product.ShowInCatalog || Price(product) <= 0 ||
                        product.ProductResourceKey == ResourceKey.kInvalidResourceKey ||
                        keys.ContainsKey(product.ProductResourceKey)) continue;
                    keys.Add(product.ProductResourceKey, true);
                    catalog.Add(product);
                }
                return catalog;
            }

            private static int Price(BuildBuyProduct product)
            { return product.Price > 0 && product.Price < Int32.MaxValue ? (int)product.Price : 0; }

            internal static InteractionDefinition RestoreDefinition(string fingerprint)
            {
                foreach (BuildBuyProduct product in Products())
                {
                    var choice = new Definition(product.ProductResourceKey);
                    if (WireDefinitionFingerprint(choice) == fingerprint) return choice;
                }
                throw new InvalidOperationException("O produto recebido não está no catálogo de compra ao vivo.");
            }

            internal void CapturePlacement()
            {
                if (mLot != 0) return;
                if (!CanShop(Actor, Target)) throw new InvalidOperationException("O Sim precisa estar dentro de um lote.");
                Vector3 forward = Actor.ForwardVector;
                mForward = Math.Abs(forward.x) > Math.Abs(forward.z)
                    ? new Vector3(forward.x < 0 ? -1 : 1, 0, 0)
                    : new Vector3(0, 0, forward.z < 0 ? -1 : 1);
                mPosition = Actor.PositionOnFloor + mForward * 2f;
                mLevel = Actor.Level;
                mLot = Actor.LotCurrent.LotId;
            }

            protected override bool Run()
            {
                GameObject furniture = null;
                bool purchased = false;
                try
                {
                    Definition choice = InteractionDefinition as Definition;
                    if (!CanShop(Actor, Target) || choice == null || mLot == 0 ||
                        Actor.LotCurrent.LotId != mLot || mLevel != Actor.Level ||
                        !FiniteCoordinate(mPosition.x) || !FiniteCoordinate(mPosition.y) || !FiniteCoordinate(mPosition.z) ||
                        mForward.y != 0 || Math.Abs(mForward.x) + Math.Abs(mForward.z) != 1 ||
                        (mForward.x != 0 && mForward.z != 0) ||
                        LotManager.GetLotAtPoint(mPosition) != Actor.LotCurrent ||
                        (mPosition - Actor.PositionOnFloor).LengthSqr() > 16f)
                        return Reject(ModText("Buy.InvalidPosition"));
                    WireAction action = MatchWireMember(Actor, this);
                    if (action == null) return Reject(ModText("Buy.Unconfirmed"));
                    ulong logicalId = LiveBuyObjectPrefix |
                        (WireHash(action.Sim.ToString() + ":" + action.Id.ToString()) & LiveBuyObjectMask);
                    if (sLiveBuyObjects.ContainsKey(logicalId))
                        return Reject(ModText("Buy.Duplicate", action.Id.ToString()));

                    BuildBuyProduct selected = null;
                    foreach (BuildBuyProduct product in Products())
                        if (product.ProductResourceKey == choice.Key) { selected = product; break; }
                    if (selected == null) return Reject(ModText("Buy.Unavailable"));
                    int price = Price(selected);
                    if (Actor.Household == null || Actor.Household.FamilyFunds < price)
                        return Reject(ModText("Buy.InsufficientFunds"));

                    furniture = GlobalFunctions.CreateObjectOutOfWorld(choice.Key) as GameObject;
                    if (furniture == null) return Reject(ModText("Buy.CreateFailed"));
                    furniture.InternalOnSetLevel(mLevel);
                    if (!World.TestObjectPlacement(furniture.ObjectId,
                        TestObjectPlacementBooleans.TemporaryPlacement, new ObjectGuid[0], mPosition, mForward))
                        return Reject(ModText("Buy.BlockedSpace"));
                    furniture.SetPosition(mPosition);
                    furniture.SetForward(mForward);
                    furniture.AddToWorld();
                    if (!furniture.InWorld || furniture.LotCurrent != Actor.LotCurrent)
                        return Reject(ModText("Buy.PlacementFailed"));
                    sLiveBuyObjects.Add(logicalId, furniture);
                    sLiveBuyObjectIds[furniture.ObjectId.Value] = logicalId;
                    try { Actor.Household.ModifyFamilyFunds(-price); }
                    catch
                    {
                        sLiveBuyObjects.Remove(logicalId);
                        sLiveBuyObjectIds.Remove(furniture.ObjectId.Value);
                        throw;
                    }
                    purchased = true;
                    Log("live buy placed lot=" + mLot + " action=" + action.Id + " logical=" + logicalId +
                        " key=" + choice.Key + " object=" + furniture.ObjectId.Value + " price=" + price);
                    return true;
                }
                catch (Exception error)
                {
                    Log("live buy failed: " + error);
                    return Reject(ModText("Buy.UnexpectedError"));
                }
                finally
                {
                    if (!purchased && furniture != null && !furniture.HasBeenDestroyed)
                    {
                        try { furniture.Destroy(); }
                        catch (Exception error) { Log("live buy cleanup failed " + error); }
                    }
                }
            }

            private bool Reject(string reason)
            {
                Log("live buy rejected lot=" + mLot + " reason=" + reason);
                if (Actor != null && Actor.SimDescription != null && IsLocalPlayerSim(Actor.SimDescription))
                    try { StyledNotification.Show(new StyledNotification.Format(reason,
                        StyledNotification.NotificationStyle.kGameMessageNegative)); }
                    catch (Exception error) { Log("live buy notification failed " + error); }
                return false;
            }

            private sealed class Definition : InteractionDefinition<Sim, Sim, LiveBuy>
            {
                public readonly ResourceKey Key;
                public Definition() { }
                public Definition(ResourceKey key) { Key = key; }

                protected override void AddInteractions(InteractionObjectPair iop, Sim actor, Sim target,
                    List<InteractionObjectPair> results)
                {
                    if (Key.InstanceId != 0 || !CanShop(actor, target)) return;
                    try
                    {
                        foreach (BuildBuyProduct product in Products())
                        {
                            sLiveBuyLabels[product.ProductResourceKey] =
                                ModText("Buy.Product", product.CatalogName, Price(product).ToString());
                            results.Add(new InteractionObjectPair(new Definition(product.ProductResourceKey), target));
                        }
                    }
                    catch (Exception error) { Log("live buy catalog failed " + error); }
                }

                public override string[] GetPath(bool isFemale) { return new string[] { ModText("Buy.Menu") }; }
                protected override string GetInteractionName(Sim actor, Sim target, InteractionObjectPair iop)
                {
                    string label;
                    return sLiveBuyLabels.TryGetValue(Key, out label) ? label : ModText("Buy.Menu");
                }
                protected override bool Test(Sim actor, Sim target, bool autonomous, ref GreyedOutTooltipCallback tooltip)
                { return !autonomous && Key.InstanceId != 0 && CanShop(actor, target); }
            }
        }
    }
}
