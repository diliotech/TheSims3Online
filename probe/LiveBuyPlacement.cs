using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using Sims3.Gameplay;
using Sims3.Gameplay.Abstracts;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.Objects.Fireplaces;
using Sims3.Metadata;
using Sims3.SimIFace;
using Sims3.SimIFace.BuildBuy;
using Sims3.SimIFace.CAS;
using Sims3.UI;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const uint LiveBuyPlacementFrame = 0xffffffd7;
        private sealed class BuyPlacement
        {
            internal ulong Id, Lot, LocalId;
            internal string Mode, Style, CatalogReadback, FireplaceRecipe;
            internal bool CatalogStyle;
            internal ResourceKey Key;
            internal int Level;
            internal Vector3 Position, Forward;
            internal GameObject LocalObject;
        }
        private sealed class BuyPlacementFrame
        {
            internal ulong Sim, Revision, Hash;
        }
        private sealed class PendingBuyDesign
        {
            internal GameObject Object;
            internal ObjectGuid LocalId;
            internal DesignModeSwap Swap;
            internal string Preset;
            internal ulong Id, Revision;
            internal Lot Lot;
            internal DateTime CheckAfter, AttemptDeadline;
            internal int Attempts;
        }
        private static readonly Dictionary<ulong, BuyPlacement> sBuyPlacementKnown = new Dictionary<ulong, BuyPlacement>();
        private static readonly Dictionary<ulong, BuyPlacement> sBuyPlacementDirty = new Dictionary<ulong, BuyPlacement>();
        private static readonly Dictionary<ulong, ObjectGuid> sBuyPlacementCandidates = new Dictionary<ulong, ObjectGuid>();
        private static readonly Dictionary<ulong, DateTime> sBuyPlacementMissing = new Dictionary<ulong, DateTime>();
#if NATIVE_BUILD_TRACE
        private static readonly Dictionary<ulong, BuyPlacement> sBuyPlacementRemoved = new Dictionary<ulong, BuyPlacement>();
        private static bool sBuyPlacementUndoConfirmed;
        private static bool sNativeCatalogSelection;
        private static uint sBuyPlacementUndoCount, sBuyPlacementRedoCount;

        private static void ObserveBuyUndoHistory(uint undo, uint redo)
        {
            if (sBuyPlacementCaptureLot == null) return;
            if (undo < sBuyPlacementUndoCount && redo > sBuyPlacementRedoCount) sBuyPlacementUndoConfirmed = true;
            sBuyPlacementUndoCount = undo;
            sBuyPlacementRedoCount = redo;
        }
#endif
        private static readonly Queue<BuyPlacementFrame> sBuyPlacementIncoming = new Queue<BuyPlacementFrame>();
        private static readonly Dictionary<ulong, PendingBuyDesign> sPendingBuyDesigns = new Dictionary<ulong, PendingBuyDesign>();
        private static string sBuyPlacementUpload;
        private static ulong sBuyPlacementSequence, sBuyPlacementInFlight, sBuyPlacementHash;
        private static bool sApplyingBuyPlacement;
        private static DateTime sBuyPlacementPoll;
        private static Lot sBuyPlacementCaptureLot;
        private static readonly Type sBuyCatalogPanelType = typeof(CompositorUtil).Assembly.GetType("Sims3.UI.BBCatalogPreviewPanelController");
        private static readonly FieldInfo sBuyCatalogObject = sBuyCatalogPanelType == null ? null :
            sBuyCatalogPanelType.GetField("mObjectGuid", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo sBuyCatalogTarget = sBuyCatalogPanelType == null ? null :
            sBuyCatalogPanelType.GetField("mTargetObjectGuid", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo sBuyCatalogPreset = sBuyCatalogPanelType == null ? null :
            sBuyCatalogPanelType.GetField("mCurrentPresetString", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo sBuyCatalogDefaultPreset = sBuyCatalogPanelType == null ? null :
            sBuyCatalogPanelType.GetField("mDefaultPreset", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo sBuyCatalogProductKey = sBuyCatalogPanelType == null ? null :
            sBuyCatalogPanelType.GetField("mObjectProductKey", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo sBuyCatalogPresetToLoad = sBuyCatalogPanelType == null ? null :
            sBuyCatalogPanelType.GetField("mPresetToLoad", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo sBuyCatalogSelectedPreset = sBuyCatalogPanelType == null ? null :
            sBuyCatalogPanelType.GetMethod("GetSelectedPresetGridItemTag", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly Dictionary<Type, FieldInfo> sBuyCatalogOwnerFields = new Dictionary<Type, FieldInfo>();
        private static BuyPlacement sHeldBuyCatalogStyle;

        private static void ResetBuyPlacements()
        {
#if NATIVE_BUILD_TRACE
            sBuyPlacementRemoved.Clear();
            sBuyPlacementUndoConfirmed = false;
            sNativeCatalogSelection = false;
#endif
            foreach (PendingBuyDesign design in sPendingBuyDesigns.Values) if (design.Swap != null) design.Swap.Dispose();
            sPendingBuyDesigns.Clear();
            sBuyPlacementKnown.Clear();
            sBuyPlacementDirty.Clear();
            sBuyPlacementCandidates.Clear();
            sBuyPlacementMissing.Clear();
            sBuyPlacementIncoming.Clear();
            sBuyPlacementUpload = null;
            sBuyPlacementSequence = sBuyPlacementInFlight = 0;
            sApplyingBuyPlacement = false;
            sBuyPlacementPoll = DateTime.MinValue;
            sBuyPlacementCaptureLot = null;
            sHeldBuyCatalogStyle = null;
        }

        private static string BuyPlacementPath(ulong sim, ulong revision)
        { return sPlayerSessionDirectory + "\\actions\\buy-" + sim + "-" + revision + ".wire"; }

        private static bool BuyPlacementObject(GameObject obj, ulong lot)
        {
            return obj != null && !(obj is Sim) && !(obj is PlumbBob) && !obj.HasBeenDestroyed && obj.InWorld &&
                !obj.InInventory && !obj.IsOnHandTool && obj.LotCurrent != null && obj.LotCurrent.LotId == lot;
        }

        private static BuyPlacement ReadBuyObject(GameObject obj, ulong lot, bool captureFireplace = true)
        {
            if (!BuyPlacementObject(obj, lot)) return null;
            ResourceKey key = obj.GetResourceKeyForClone(false);
            if (key == ResourceKey.kInvalidResourceKey || key.TypeId == 0 || key.InstanceId == 0) return null;
            string style = ObjectDesigner.GetObjectDesignPreset(obj.ObjectId) ?? String.Empty;
            if (style.Length > 131072) throw new InvalidOperationException("design preset exceeds placement limit");
            Vector3 p = obj.Position, f = obj.ForwardVector;
            if (!FiniteCoordinate(p.x) || !FiniteCoordinate(p.y) || !FiniteCoordinate(p.z) ||
                !FiniteCoordinate(f.x) || !FiniteCoordinate(f.y) || !FiniteCoordinate(f.z) ||
                f.LengthSqr() < 0.8f || f.LengthSqr() > 1.2f || obj.Level < -5 || obj.Level > 10) return null;
            ulong id = NetworkObjectId(obj);
            var item = new BuyPlacement { Id = id, Lot = lot, Key = key, Style = style, Position = p, Forward = f,
                Level = obj.Level, LocalObject = obj, LocalId = obj.ObjectId.Value,
                Mode = (id & ~LiveBuyObjectMask) == LiveBuyObjectPrefix ? "new" : "base" };
#if NATIVE_BUILD_TRACE
            if (captureFireplace && obj is Fireplace) item.FireplaceRecipe = ReadFireplaceRecipe(obj.ObjectId, lot);
#endif
            return item;
        }

        private static void BaselineBuyLot(Lot lot)
        {
            if (lot == null) return;
            sBuyPlacementCandidates.Clear();
            sBuyPlacementMissing.Clear();
#if NATIVE_BUILD_TRACE
            sBuyPlacementRemoved.Clear();
            sBuyPlacementUndoConfirmed = false;
            sBuyPlacementUndoCount = sBuyPlacementRedoCount = 0;
#endif
            sHeldBuyCatalogStyle = null;
            sBuyPlacementCaptureLot = lot;
#if NATIVE_BUILD_TRACE
            ulong catalogLot = lot.LotId;
            sNativeCatalogSelection = EnsureNativeBuildWalls() && SurfaceRequest(69, ref catalogLot, 0, null, null) == 1;
            Log("buy placement native catalog selection ready=" + sNativeCatalogSelection);
#endif
            foreach (GameObject obj in lot.GetObjects<GameObject>())
            {
                try
                {
                    BuyPlacement item = ReadBuyObject(obj, lot.LotId);
                    if (item != null) sBuyPlacementKnown[item.Id] = item;
                }
                catch (Exception error) { Log("buy placement baseline skipped " + error.Message); }
            }
        }

        private static void OnBuyObjectSold(object sender, World.HandToolEventArgs args)
        {
            if (PlayerNetworkTransportEnabled && args != null)
                ObserveBuyPlacement(0, args.ObjectId, true, "hand-tool-sold");
        }

        private static void OnBuyObjectEdited(object sender, World.HandToolEventArgs args)
        {
            if (!PlayerNetworkTransportEnabled) return;
            World.HandToolEditEventArgs edit = args as World.HandToolEditEventArgs;
            if (edit == null) return;
            if (edit.EditType == World.eEditTypeHandTool.kEditTypeDeleted)
                ObserveBuyPlacement(0, edit.ObjectId, true, "hand-tool-deleted");
            else if (edit.EditType == World.eEditTypeHandTool.kEditTypePlaced && sBuyPlacementCaptureLot != null)
                CaptureBuyCatalogStyle(edit.ObjectId);
        }

        private static object GetBuyCatalogPanel(object target)
        {
            if (target == null || sBuyCatalogPanelType.IsInstanceOfType(target)) return target;
            Type type = target.GetType();
            FieldInfo field;
            if (!sBuyCatalogOwnerFields.TryGetValue(type, out field))
            {
                field = type.GetField("mCatalogPreviewController", BindingFlags.Instance | BindingFlags.NonPublic);
                if (field != null && field.FieldType != sBuyCatalogPanelType) field = null;
                sBuyCatalogOwnerFields[type] = field;
            }
            return field == null ? null : field.GetValue(target);
        }

        private static void CaptureBuyCatalogStyle(ObjectGuid id)
        {
            if (!id.IsValid || sApplyingBuyPlacement || sBuyCatalogObject == null || sBuyCatalogPreset == null ||
                World.OnHandToolEditCallback == null) return;
            try
            {
                foreach (Delegate handler in World.OnHandToolEditCallback.GetInvocationList())
                {
                    object panel = GetBuyCatalogPanel(handler.Target);
                    if (panel == null) continue;
                    bool previewMatches = (ObjectGuid)sBuyCatalogObject.GetValue(panel) == id;
                    bool targetMatches = sBuyCatalogTarget != null && (ObjectGuid)sBuyCatalogTarget.GetValue(panel) == id;
                    if (!previewMatches && !targetMatches) continue;
                    GameObject obj = id.ObjectFromId<GameObject>();
                    if (obj == null || obj is Sim || obj.HasBeenDestroyed) continue;
                    ResourceKey key = obj.GetResourceKeyForClone(false);
                    if (key == ResourceKey.kInvalidResourceKey || key.TypeId == 0 || key.InstanceId == 0) continue;
                    string preset = ReadBuyCatalogSelection(panel, id, key, previewMatches);
                    if (String.IsNullOrEmpty(preset) || preset.Length > 131072) continue;
                    if (sHeldBuyCatalogStyle != null && sHeldBuyCatalogStyle.LocalId == id.Value &&
                        sHeldBuyCatalogStyle.Style == preset) return;
                    ReadBuyDesign(preset);
                    sHeldBuyCatalogStyle = new BuyPlacement { LocalId = id.Value, LocalObject = obj, Key = key, Style = preset };
                    return;
                }
            }
            catch (Exception error) { Log("buy placement catalog style sample skipped " + error.Message); }
        }

        private static bool SameCatalogProduct(ResourceKey first, ResourceKey second)
        { return first.TypeId == second.TypeId && first.InstanceId == second.InstanceId; }

        private static string ReadBuyCatalogSelection(object panel, ObjectGuid id, ResourceKey key, bool previewMatches)
        {
            // The EA catalog uses the selected preset identifier as part of the product resource group.
            BuildBuyPreset selected = sBuyCatalogPresetToLoad == null ? null :
                sBuyCatalogPresetToLoad.GetValue(panel) as BuildBuyPreset;
            if (selected == null && previewMatches)
            {
                string current = sBuyCatalogPreset.GetValue(panel) as string;
                if (!String.IsNullOrEmpty(current)) return current;
                if (sBuyCatalogSelectedPreset != null)
                {
                    try { selected = sBuyCatalogSelectedPreset.Invoke(panel, null) as BuildBuyPreset; }
                    catch (TargetInvocationException) { }
                }
            }
            if (selected != null && selected.Product != null && SameCatalogProduct(selected.Product.ProductResourceKey, key))
            {
                ResourceKey selectionKey = selected.Product.ProductResourceKey;
                selectionKey.GroupId |= selected.ID;
                string xml = UserToolUtils.GetPresetString(selectionKey);
                if (!String.IsNullOrEmpty(xml)) return xml;
            }

            if (!previewMatches) return null;
            ResourceKey panelKey = sBuyCatalogProductKey == null ? ResourceKey.kInvalidResourceKey :
                (ResourceKey)sBuyCatalogProductKey.GetValue(panel);
            if (SameCatalogProduct(panelKey, key) && panelKey.GroupId != key.GroupId)
            {
                string xml = UserToolUtils.GetPresetString(panelKey);
                if (!String.IsNullOrEmpty(xml)) return xml;
            }
            if (sHeldBuyCatalogStyle != null && sHeldBuyCatalogStyle.LocalId == id.Value) return sHeldBuyCatalogStyle.Style;
            return sBuyCatalogDefaultPreset == null ? null : sBuyCatalogDefaultPreset.GetValue(panel) as string;
        }

        private static string ReadBuyProductVariant(ObjectGuid id, ResourceKey cloneKey)
        {
            try
            {
                ResourceKey productKey = World.ObjectGetProductKey(id);
                if (!SameCatalogProduct(productKey, cloneKey) || productKey.GroupId == cloneKey.GroupId) return null;
                string preset = UserToolUtils.GetPresetString(productKey);
                if (String.IsNullOrEmpty(preset) || preset.Length > 131072) return null;
                ReadBuyDesign(preset);
                return preset;
            }
            catch (Exception) { return null; }
        }

#if NATIVE_BUILD_TRACE
        private static string ReadSelectedBuyCatalogVariant(ObjectGuid id, ulong lot, ResourceKey key)
        {
            if (!sNativeCatalogSelection) return null;
            try
            {
                var words = new uint[] { (uint)id.Value, (uint)(id.Value >> 32), (uint)key.InstanceId,
                    (uint)(key.InstanceId >> 32), key.TypeId, key.GroupId };
                if (SurfaceRequest(69, ref lot, 1, null, words) != 1) return null;
                uint presetId = words[0];
                key.GroupId |= presetId;
                string preset = UserToolUtils.GetPresetString(key);
                if (String.IsNullOrEmpty(preset) || preset.Length > 131072) return null;
                ReadBuyDesign(preset);
                Log("buy placement stock catalog swatch local=" + id.Value + " instance=" + key.InstanceId +
                    " preset=" + presetId + " presetHash=" + WireHash(preset));
                return preset;
            }
            catch (Exception error)
            {
                Log("buy placement stock catalog swatch skipped local=" + id.Value + " " + error.Message);
                return null;
            }
        }
#endif

        private static void ObserveBuyPlacement(ulong lot, ObjectGuid id, bool removed, string removalSource = "destruction")
        {
            if (sApplyingBuyPlacement || sBuyPlacementCaptureLot == null || id.Value == 0) return;
            ulong activeLot = sBuyPlacementCaptureLot.LotId;
            if (lot != activeLot && (!removed || lot != 0)) return;
            if (!removed)
            {
                CaptureBuyCatalogStyle(id);
                sBuyPlacementCandidates[id.Value] = id;
                return;
            }
            ulong identity;
            if (!sLiveBuyObjectIds.TryGetValue(id.Value, out identity)) identity = id.Value;
            BuyPlacement previous;
            if (!sBuyPlacementKnown.TryGetValue(identity, out previous) || previous.Lot != activeLot) return;
            QueueBuyRemoval(previous, removalSource);
            sBuyPlacementCandidates.Remove(id.Value);
        }

        private static void QueueBuyRemoval(BuyPlacement previous, string source)
        {
            CancelBuyDesign(previous.LocalId);
#if NATIVE_BUILD_TRACE
            sBuyPlacementRemoved[previous.LocalId] = previous;
#endif
            previous.Mode = "remove";
            previous.Style = String.Empty;
            if (previous.LocalObject is LightGameObject) InvalidateRoomLampCache(previous.Lot);
            sBuyPlacementDirty[previous.Id] = previous;
            sBuyPlacementKnown.Remove(previous.Id);
            sBuyPlacementMissing.Remove(previous.Id);
            Log("buy placement removal captured id=" + previous.Id + " lot=" + previous.Lot + " source=" + source);
        }

        private static BuyPlacement FindUndoPlacement(BuyPlacement item)
        {
#if NATIVE_BUILD_TRACE
            if (sBuyPlacementUndoConfirmed)
            {
                BuyPlacement exact;
                if (sBuyPlacementRemoved.TryGetValue(item.LocalId, out exact) &&
                    exact.Lot == item.Lot && exact.Key == item.Key) return exact;
                BuyPlacement match = null;
                foreach (BuyPlacement removed in sBuyPlacementRemoved.Values)
                {
                    if (removed.Lot != item.Lot || removed.Key != item.Key || removed.Level != item.Level ||
                        removed.Position != item.Position || removed.Forward != item.Forward) continue;
                    if (match != null) return null;
                    match = removed;
                }
                return match;
            }
#endif
            return null;
        }

        private static void DetectBuyRemovals(Lot lot, Dictionary<ulong, bool> roster, DateTime now)
        {
            foreach (BuyPlacement previous in new List<BuyPlacement>(sBuyPlacementKnown.Values))
            {
                if (previous.Lot != lot.LotId || Object.ReferenceEquals(previous.LocalObject, null)) continue;
                GameObject obj = previous.LocalObject;
                if (obj.HasBeenDestroyed || !Objects.IsValid(new ObjectGuid(previous.LocalId)))
                {
                    QueueBuyRemoval(previous, "destroyed-object");
                    continue;
                }
                // The hand tool temporarily takes objects out of the lot while moving them.
                if (obj.IsOnHandTool || (obj.InWorld && !obj.InInventory && roster.ContainsKey(previous.LocalId)))
                {
                    sBuyPlacementMissing.Remove(previous.Id);
                    continue;
                }
                DateTime missingSince;
                if (!sBuyPlacementMissing.TryGetValue(previous.Id, out missingSince))
                    sBuyPlacementMissing[previous.Id] = now;
                else if (now - missingSince >= TimeSpan.FromMilliseconds(600))
                    QueueBuyRemoval(previous, "object-left-lot-roster");
            }
        }

        private static void PollBuyPlacements()
        {
            if (!PlayerNetworkTransportEnabled || MultiplayerSessionFailed || !PlayerBootstrapComplete) return;
            if (sBuyPlacementIncoming.Count > 0) ApplyBuyPlacement(sBuyPlacementIncoming.Dequeue());
            PollBuyDesigns();
            if (sBuyPlacementCaptureLot != null && (GameStates.IsBuyState || NativeBuyPlacementTransitionPending()))
                CaptureBuyCatalogStyle(World.HandToolGetObjectHeld());
            if (sBuyPlacementCaptureLot != null &&
                (!GameStates.IsBuyState || DateTime.UtcNow >= sBuyPlacementPoll))
            {
                sBuyPlacementPoll = DateTime.UtcNow.AddMilliseconds(350);
                Lot lot = sBuyPlacementCaptureLot;
                GameObject[] objects = lot.GetObjects<GameObject>();
                var roster = new Dictionary<ulong, bool>();
                foreach (GameObject obj in objects)
                    if (obj != null) roster[obj.ObjectId.Value] = true;
                DetectBuyRemovals(lot, roster, DateTime.UtcNow);
                foreach (GameObject obj in objects)
                {
                    try
                    {
                        BuyPlacement item = ReadBuyObject(obj, lot.LotId), previous;
                        if (item == null) continue;
                        if (!sBuyPlacementKnown.TryGetValue(item.Id, out previous))
                        {
                            BuyPlacement restored = FindUndoPlacement(item);
                            if (restored == null && !sBuyPlacementCandidates.ContainsKey(obj.ObjectId.Value)) continue;
                            // A network tombstone is final. Undo creates a fresh network identity even
                            // when the game's history restores the same local object ID.
                            string restoredSuffix = restored == null ? String.Empty :
                                ":undo:" + restored.Id.ToString(CultureInfo.InvariantCulture);
                            item.Id = LiveBuyObjectPrefix | (WireHash(
                                sPlayerSlot.ToString(CultureInfo.InvariantCulture) + ":" +
                                PlayerIncarnation(sPlayerSlot).ToString(CultureInfo.InvariantCulture) + ":" +
                                obj.ObjectId.Value.ToString(CultureInfo.InvariantCulture) + restoredSuffix) & LiveBuyObjectMask);
                            item.Mode = "new";
#if NATIVE_BUILD_TRACE
                            if (restored != null)
                            {
                                sBuyPlacementRemoved.Remove(restored.LocalId);
                                sLiveBuyObjects.Remove(restored.Id);
                                sLiveBuyObjectIds.Remove(restored.LocalId);
                                Log("buy placement restored id=" + item.Id + " replaced=" + restored.Id);
                            }
#endif
                            sLiveBuyObjects.Add(item.Id, obj);
                            sLiveBuyObjectIds[obj.ObjectId.Value] = item.Id;
                            BuyPlacement held = sHeldBuyCatalogStyle;
                            string catalogStyle = null;
                            if (held != null && held.LocalId == item.LocalId)
                            {
                                sHeldBuyCatalogStyle = null;
                                if (Object.ReferenceEquals(held.LocalObject, obj) && held.Key == item.Key)
                                    catalogStyle = held.Style;
                            }
                            string selectedStyle = null;
#if NATIVE_BUILD_TRACE
                            selectedStyle = ReadSelectedBuyCatalogVariant(obj.ObjectId, lot.LotId, item.Key);
#endif
                            if (selectedStyle != null) catalogStyle = selectedStyle;
                            else if (String.IsNullOrEmpty(catalogStyle) || catalogStyle == item.Style)
                            {
                                catalogStyle = ReadBuyProductVariant(obj.ObjectId, item.Key);
                                if (!String.IsNullOrEmpty(catalogStyle) && catalogStyle != item.Style)
                                    Log("buy placement native catalog variant local=" + obj.ObjectId.Value + " presetHash=" + WireHash(catalogStyle));
                            }
                            if (!String.IsNullOrEmpty(catalogStyle) && catalogStyle != item.Style)
                            {
                                item.CatalogStyle = true;
                                item.CatalogReadback = item.Style;
                                item.Style = catalogStyle;
                            }
                        }
                        else
                        {
#if NATIVE_BUILD_TRACE
                            if (obj is Fireplace && item.FireplaceRecipe == null && previous.FireplaceRecipe != null)
                                item.FireplaceRecipe = "1:14:root";
#endif
                            if (previous.CatalogStyle && previous.CatalogReadback == item.Style)
                            {
                                item.CatalogStyle = true;
                                item.CatalogReadback = item.Style;
                                item.Style = previous.Style;
                            }
                            if (previous.Position == item.Position && previous.Forward == item.Forward &&
                                previous.Level == item.Level && previous.Style == item.Style &&
                                previous.FireplaceRecipe == item.FireplaceRecipe)
                            {
                                if (previous.CatalogStyle && !item.CatalogStyle) sBuyPlacementKnown[item.Id] = item;
                                continue;
                            }
                        }
                        sBuyPlacementKnown[item.Id] = item;
                        sBuyPlacementDirty[item.Id] = item;
                        if (obj is LightGameObject) InvalidateRoomLampCache(item.Lot);
                        sBuyPlacementCandidates.Remove(obj.ObjectId.Value);
#if NATIVE_BUILD_TRACE
                        if (item.Level != 0)
                            Log("buy placement elevated source id=" + item.Id + " lot=" + item.Lot +
                                " local=" + item.LocalId + " level=" + item.Level + " position=" + item.Position);
#endif
                        if (previous == null || previous.Style != item.Style)
                            Log("buy placement style id=" + item.Id + " source=" + (item.CatalogStyle ? "held-catalog" : "object") +
                                " presetHash=" + WireHash(item.Style) + " objectPresetHash=" + WireHash(item.CatalogReadback ?? item.Style));
                    }
                    catch (Exception error) { Log("buy placement sample rejected " + error.Message); }
                }
                if (!GameStates.IsBuyState && sBuyPlacementMissing.Count == 0 && !NativeBuyPlacementTransitionPending())
                {
                    sBuyPlacementCaptureLot = null;
                    sHeldBuyCatalogStyle = null;
#if NATIVE_BUILD_TRACE
                    sBuyPlacementRemoved.Clear();
#endif
                }
#if NATIVE_BUILD_TRACE
                sBuyPlacementUndoConfirmed = false;
#endif
            }

            if (sBuyPlacementUpload == null && sBuyPlacementDirty.Count != 0)
            {
                BuyPlacement item = null;
                foreach (BuyPlacement pending in sBuyPlacementDirty.Values)
                {
                    if (item == null) item = pending;
                    if (pending.Mode == "remove") { item = pending; break; }
                }
                ulong sim = PlayerNetworkBase + (ulong)sPlayerSlot;
                sBuyPlacementInFlight = NextEpochSequence(ref sBuyPlacementSequence);
                sBuyPlacementUpload = EncodeBuyPlacement(sim, sBuyPlacementInFlight, item);
                sBuyPlacementHash = WireHash(sBuyPlacementUpload);
                sBuyPlacementDirty.Remove(item.Id);
            }
            if (sBuyPlacementUpload == null) return;
            try
            {
                ulong sim = PlayerNetworkBase + (ulong)sPlayerSlot;
                WriteInteractionPayloadFile(BuyPlacementPath(sim, sBuyPlacementInFlight), sBuyPlacementUpload);
                if (PublishShared(LiveBuyPlacementFrame, sim, sBuyPlacementInFlight, sBuyPlacementHash))
                {
                    Log("buy placement sent revision=" + sBuyPlacementInFlight);
                    sBuyPlacementUpload = null;
                }
            }
            catch (Exception error) { Log("buy placement upload pending " + error.Message); }
        }

        private static string EncodeBuyPlacement(ulong sim, ulong revision, BuyPlacement item)
        {
            var writer = new WireWriter();
            bool multipart = item.Mode != "remove" && !String.IsNullOrEmpty(item.FireplaceRecipe);
            writer.Token(multipart ? "TS3BUY2" : "TS3BUY1");
            foreach (ulong value in new ulong[] { sim, revision, item.Id, item.Lot })
                writer.Token(value.ToString(CultureInfo.InvariantCulture));
            writer.Token(item.Mode);
            foreach (ulong value in new ulong[] { item.Key.TypeId, item.Key.GroupId, item.Key.InstanceId })
                writer.Token(value.ToString(CultureInfo.InvariantCulture));
            writer.Token(item.Level.ToString(CultureInfo.InvariantCulture));
            foreach (float value in new float[] { item.Position.x, item.Position.y, item.Position.z,
                item.Forward.x, item.Forward.y, item.Forward.z })
                writer.Token(value.ToString("R", CultureInfo.InvariantCulture));
            writer.Token(item.Style);
            if (multipart) writer.Token(item.FireplaceRecipe);
            return writer.Text.ToString();
        }

        private static void ApplyBuyPlacement(BuyPlacementFrame frame)
        {
            if (frame.Sim == PlayerNetworkBase + (ulong)sPlayerSlot &&
                (uint)(frame.Revision >> 32) == PlayerIncarnation(sPlayerSlot)) return;
            GameObject created = null;
            ulong lotId = 0;
            sApplyingBuyPlacement = true;
            try
            {
                string text = ReadInteractionPayloadFile(BuyPlacementPath(frame.Sim, frame.Revision));
                if (WireHash(text) != frame.Hash) throw new InvalidOperationException("placement checksum");
                var reader = new WireReader(text);
                string version = reader.Token();
                if ((version != "TS3BUY1" && version != "TS3BUY2") || UInt64.Parse(reader.Token()) != frame.Sim ||
                    UInt64.Parse(reader.Token()) != frame.Revision) throw new InvalidOperationException("placement identity");
                ulong id = UInt64.Parse(reader.Token());
                lotId = UInt64.Parse(reader.Token());
                string mode = reader.Token();
                uint type = UInt32.Parse(reader.Token()), group = UInt32.Parse(reader.Token());
                var key = new ResourceKey(UInt64.Parse(reader.Token()), type, group);
                int level = Int32.Parse(reader.Token());
                Vector3 position = ReadBuyVector(reader), forward = ReadBuyVector(reader);
                string style = reader.Token();
                string fireplace = version == "TS3BUY2" ? reader.Token() : null;
                reader.End();
                Lot lot = LotManager.GetLot(lotId);
                if (lot == null || lot.IsWorldLot || LotManager.GetLotAtPoint(position) != lot)
                    throw new InvalidOperationException("placement outside the indicated lot");
                GameObject obj = FindNetworkObject(id) as GameObject;
                if (obj != null && (!BuyPlacementObject(obj, lotId) || obj.GetResourceKeyForClone(false) != key))
                    throw new InvalidOperationException("placement target mismatch");
                if (mode == "remove")
                {
                    if (obj != null)
                    {
                        CancelBuyDesign(obj.ObjectId.Value);
#if NATIVE_BUILD_TRACE
                        ClearReplicatedWallOpening(obj, lotId);
                        if (obj is Fireplace) RemoveReplicatedFireplaceParts(obj.ObjectId, lotId);
#endif
                        obj.Destroy();
                    }
                    sBuyPlacementKnown.Remove(id);
                }
                else
                {
#if NATIVE_BUILD_TRACE
                    bool elevatedPlacement = level != 0 || (obj != null && obj.Level != 0);
                    bool placementMoved = obj != null && (obj.Level != level || obj.Position != position || obj.ForwardVector != forward);
#endif
                    if (obj == null)
                    {
                        if (mode != "new") throw new InvalidOperationException("placement base object missing");
                        created = GlobalFunctions.CreateObject(key, position, level, forward) as GameObject;
                        if (!BuyPlacementObject(created, lotId)) throw new InvalidOperationException("placement spawn failed");
                        obj = created;
#if NATIVE_BUILD_TRACE
                        SuspendReplicatedWallOpeningPortal(obj);
                        CommitReplicatedWallOpening(obj, lotId);
#endif
                    }
                    else
                    {
#if NATIVE_BUILD_TRACE
                        if (IsReplicatedWallOpening(obj)) MoveReplicatedWallOpening(obj, lotId, position, level, forward);
                        else
#endif
                        {
                            obj.InternalOnSetLevel(level);
                            obj.SetPosition(position);
                            obj.SetForward(forward);
                        }
                    }
#if NATIVE_BUILD_TRACE
                    if (elevatedPlacement && !IsReplicatedWallOpening(obj) && !(obj is Fireplace) &&
                        (created != null || placementMoved))
                        CommitReplicatedObjectPlacement(obj.ObjectId, lotId, level);
                    if (fireplace != null)
                    {
                        if (!(obj is Fireplace)) throw new InvalidOperationException("multipart object is not a fireplace");
                        BuyPlacement previous;
                        if (!sBuyPlacementKnown.TryGetValue(id, out previous) || previous.FireplaceRecipe != fireplace)
                            ApplyReplicatedFireplaceParts(obj, lot, fireplace, previous);
                    }
#endif
                    TryApplyBuyDesign(obj.ObjectId, obj, lot, style, id, frame.Revision, created != null);
                    if (created != null)
                    {
                        sLiveBuyObjects[id] = obj;
                        sLiveBuyObjectIds[obj.ObjectId.Value] = id;
                    }
                    BuyPlacement applied = ReadBuyObject(obj, lotId, fireplace != null);
                    if (applied != null)
                    {
                        if (applied.FireplaceRecipe == null) applied.FireplaceRecipe = fireplace;
                        sBuyPlacementKnown[id] = applied;
                    }
#if NATIVE_BUILD_TRACE
                    if (level != 0 || obj.Level != level)
                        Log("buy placement elevated receiver id=" + id + " lot=" + lotId +
                            " local=" + obj.ObjectId.Value + " level=" + level + "/" + obj.Level +
                            " position=" + position + "/" + obj.Position + " inWorld=" + obj.InWorld);
#endif
                    created = null;
                }
                if (obj is LightGameObject) InvalidateRoomLampCache(lotId);
#if NATIVE_BUILD_TRACE
                if (obj is LightGameObject || obj is Fireplace || IsReplicatedWallOpening(obj)) QueueReplicatedLotVisibility(lotId);
#else
                if (obj is LightGameObject) QueueReplicatedLotVisibility(lotId);
#endif
                Log("buy placement applied " + mode + " id=" + id + " revision=" + frame.Revision);
            }
            catch (Exception error)
            {
                if (created != null && !created.HasBeenDestroyed)
                {
#if NATIVE_BUILD_TRACE
                    ClearReplicatedWallOpening(created, lotId);
                    if (created is Fireplace)
                    {
                        try { RemoveReplicatedFireplaceParts(created.ObjectId, lotId); }
                        catch (Exception cleanupError) { Log("replicated fireplace cleanup failed " + cleanupError.Message); }
                    }
#endif
                    created.Destroy();
                }
                Log("buy placement receive failed revision=" + frame.Revision + " " + error);
            }
            finally { sApplyingBuyPlacement = false; }
        }

#if NATIVE_BUILD_TRACE
        private static void CommitReplicatedObjectPlacement(ObjectGuid id, ulong lot, int level)
        {
            if (!EnsureNativeBuildWalls()) return;
            var words = new uint[] { (uint)id.Value, (uint)(id.Value >> 32) };
            int result = SurfaceRequest(64, ref lot, level, null, words);
            Log("buy placement native commit local=" + id.Value + " level=" + level + " result=" + result +
                (result == 1 ? " visibility=" + words[0].ToString("X4") + " transform=" + words[1].ToString("X2") : ""));
        }

        private const int MaxFireplaceParts = 24;
        private const int MinFireplaceLevel = -7, MaxFireplaceLevel = 5;

        private static uint[] ReadFireplaceRoster(ObjectGuid root, ulong lot, out int count)
        {
            var parts = new uint[MaxFireplaceParts * 6];
            parts[0] = (uint)root.Value;
            parts[1] = (uint)(root.Value >> 32);
            count = SurfaceRequest(44, ref lot, 0, null, parts);
            if (count < 0 || count > MaxFireplaceParts)
                throw new InvalidOperationException("fireplace parts could not be read");
            return parts;
        }

        private static string ReadFireplaceRecipe(ObjectGuid root, ulong lot)
        {
            int count;
            uint[] parts = ReadFireplaceRoster(root, lot, out count);
            if (count == 0) return null;
            var writer = new WireWriter();
            writer.Token(count.ToString(CultureInfo.InvariantCulture));
            for (int i = 0; i < count; ++i)
            {
                int start = 6 * i;
                var id = new ObjectGuid(parts[start] | ((ulong)parts[start + 1] << 32));
                if (id == root) { writer.Token("root"); continue; }
                writer.Token("part");
                writer.Token(parts[start + 4].ToString(CultureInfo.InvariantCulture));
                writer.Token(parts[start + 5].ToString(CultureInfo.InvariantCulture));
                writer.Token((parts[start + 2] | ((ulong)parts[start + 3] << 32)).ToString(CultureInfo.InvariantCulture));
                writer.Token(Objects.GetLevel(id).ToString(CultureInfo.InvariantCulture));
                Vector3 p = Objects.GetPosition(id), f = Objects.GetForward(id);
                foreach (float value in new float[] { p.x, p.y, p.z, f.x, f.y, f.z })
                    writer.Token(value.ToString("R", CultureInfo.InvariantCulture));
                string style = ObjectDesigner.GetObjectDesignPreset(id) ?? String.Empty;
                if (style.Length > 131072) throw new InvalidOperationException("fireplace part material limit");
                writer.Token(style);
                if (writer.Text.Length > 256 * 1024) throw new InvalidOperationException("fireplace recipe limit");
            }
            return writer.Text.ToString();
        }

        private static bool UpdateFireplaceRoster(ObjectGuid root, ulong lot, ObjectGuid[] parts)
        {
            int count = parts == null ? 0 : parts.Length;
            var words = new uint[2 + count * 2];
            words[0] = (uint)root.Value;
            words[1] = (uint)(root.Value >> 32);
            for (int i = 0; i < count; ++i)
            {
                words[2 + i * 2] = (uint)parts[i].Value;
                words[3 + i * 2] = (uint)(parts[i].Value >> 32);
            }
            return SurfaceRequest(parts == null ? 46U : 45U, ref lot, count, null, words) == 1;
        }

        private static ObjectGuid[] FireplaceRosterIds(ObjectGuid root, ulong lot)
        {
            int count;
            uint[] words = ReadFireplaceRoster(root, lot, out count);
            var ids = new ObjectGuid[count];
            for (int i = 0; i < count; ++i) ids[i] = new ObjectGuid(words[i * 6] | ((ulong)words[i * 6 + 1] << 32));
            return ids;
        }

        private static void DestroyFireplaceParts(ObjectGuid root, ObjectGuid[] parts)
        {
            foreach (ObjectGuid id in parts)
            {
                if (id == root || !id.IsValid) continue;
                CancelBuyDesign(id.Value);
                if (Objects.IsValid(id)) Simulator.DestroyObject(id);
            }
        }

        private static void RemoveReplicatedFireplaceParts(ObjectGuid root, ulong lot)
        {
            ObjectGuid[] parts = FireplaceRosterIds(root, lot);
            if (parts.Length == 0) return;
            if (!UpdateFireplaceRoster(root, lot, null)) throw new InvalidOperationException("fireplace detach failed");
            DestroyFireplaceParts(root, parts);
        }

        private static void ApplyReplicatedFireplaceParts(GameObject fireplace, Lot lot, string recipe, BuyPlacement previous)
        {
            ObjectGuid root = fireplace.ObjectId;
            ObjectGuid[] old = FireplaceRosterIds(root, lot.LotId);
            var reader = new WireReader(recipe);
            int count = Int32.Parse(reader.Token(), CultureInfo.InvariantCulture);
            if (count < 1 || count > MaxFireplaceParts) throw new InvalidOperationException("fireplace part count");
            var ready = new ObjectGuid[count];
            bool detached = false;
            ulong lotId = lot.LotId;
            try
            {
                int roots = 0, preparedLevels = 0;
                for (int i = 0; i < count; ++i)
                {
                    string role = reader.Token();
                    if (role == "root") { ready[i] = root; ++roots; continue; }
                    if (role != "part") throw new InvalidOperationException("fireplace part role");
                    uint type = UInt32.Parse(reader.Token(), CultureInfo.InvariantCulture);
                    uint group = UInt32.Parse(reader.Token(), CultureInfo.InvariantCulture);
                    ulong instance = UInt64.Parse(reader.Token(), CultureInfo.InvariantCulture);
                    int level = Int32.Parse(reader.Token(), CultureInfo.InvariantCulture);
                    Vector3 position = ReadBuyVector(reader), forward = ReadBuyVector(reader);
                    string style = reader.Token();
                    Vector3 offset = position - fireplace.Position;
                    if (type != 0x319e4f1d || instance == 0 || level < MinFireplaceLevel || level > MaxFireplaceLevel ||
                        !FiniteCoordinate(position.x) || !FiniteCoordinate(position.y) || !FiniteCoordinate(position.z) ||
                        !FiniteCoordinate(forward.x) || !FiniteCoordinate(forward.y) || !FiniteCoordinate(forward.z) ||
                        offset.x * offset.x + offset.z * offset.z > 16 || forward.LengthSqr() < 0.8f ||
                        forward.LengthSqr() > 1.2f || LotManager.GetLotAtPoint(position) != lot || style.Length > 131072)
                        throw new InvalidOperationException("fireplace part outside supported placement");
                    int levelBit = 1 << (level - MinFireplaceLevel);
                    if ((preparedLevels & levelBit) == 0)
                    {
                        var coordinates = new byte[] { 0, 0, unchecked((byte)level), 0 };
                        if (SurfaceRequest(38, ref lotId, SurfaceFloor, coordinates, null) != 1)
                            throw new InvalidOperationException("fireplace level unavailable level=" + level);
                        preparedLevels |= levelBit;
                    }
                    var init = new Simulator.ObjectInitParameters
                    {
                        CreateAtPosition = position,
                        CreateAtLevel = level,
                        CreateFacing = forward
                    };
                    ready[i] = Simulator.CreateObject(new ResourceKey(instance, type, group), null, init);
                    if (!ready[i].IsValid || Objects.GetLotId(ready[i]) != lot.LotId)
                        throw new InvalidOperationException("fireplace part spawn failed");
                    if (!String.IsNullOrEmpty(style))
                    {
                        TryApplyBuyDesign(ready[i], null, lot, style, 0, 0);
                    }
                }
                reader.End();
                if (roots != 1) throw new InvalidOperationException("fireplace recipe root");
                if (old.Length != 0)
                {
                    detached = UpdateFireplaceRoster(root, lot.LotId, null);
                    if (!detached) throw new InvalidOperationException("fireplace previous roster detach failed");
                }
                if (!UpdateFireplaceRoster(root, lot.LotId, ready))
                    throw new InvalidOperationException("fireplace parts attachment failed");
            }
            catch
            {
                DestroyFireplaceParts(root, ready);
                if (previous != null)
                {
                    fireplace.InternalOnSetLevel(previous.Level);
                    fireplace.SetPosition(previous.Position);
                    fireplace.SetForward(previous.Forward);
                }
                if (detached && !UpdateFireplaceRoster(root, lot.LotId, old))
                    Log("fireplace previous roster restore failed root=" + root.Value);
                throw;
            }
            DestroyFireplaceParts(root, old);
            Log("buy fireplace parts attached root=" + root.Value + " count=" + ready.Length);
        }

        private static bool IsReplicatedWallOpening(GameObject obj)
        { return obj is CommonDoor || obj is Windows; }

        private static void ClearReplicatedWallOpening(GameObject obj, ulong lot)
        {
            if (!IsReplicatedWallOpening(obj)) return;
            SuspendReplicatedWallOpeningPortal(obj);
            if (!UpdateReplicatedWallOpening(obj.ObjectId.Value, lot, 1))
                World.SetWallCutoutStateForObject(obj.ObjectId, false);
        }

        private static void SuspendReplicatedWallOpeningPortal(GameObject obj)
        {
            if (IsReplicatedWallOpening(obj) && obj.PortalComponent != null)
                obj.PortalComponent.OnHandToolPickup(ePickupTypeHandTool.kPickupTypeGrabbed);
        }

        private static void CommitReplicatedWallOpening(GameObject obj, ulong lot)
        {
            if (!IsReplicatedWallOpening(obj)) return;
            ulong localId = obj.ObjectId.Value;
            if (!UpdateReplicatedWallOpening(localId, lot, 0))
                throw new InvalidOperationException("wall opening has no valid attachment id=" + localId);
            obj.OnHandToolPlacementBase();
            Door door = obj as Door;
            if (door != null) door.OnBuildBuyExit();
            Log("buy wall opening attached local=" + localId + " lot=" + lot + " door=" + (obj is CommonDoor) +
                " portalComponent=" + (obj.PortalComponent != null));
        }

        private static bool UpdateReplicatedWallOpening(ulong localId, ulong lot, int kind)
        {
            var words = new uint[] { (uint)localId, (uint)(localId >> 32) };
            return EnsureNativeBuildWalls() && SurfaceRequest(24, ref lot, kind, null, words) == 1;
        }

        private static void MoveReplicatedWallOpening(GameObject obj, ulong lot, Vector3 position, int level, Vector3 forward)
        {
            Vector3 oldPosition = obj.Position, oldForward = obj.ForwardVector;
            int oldLevel = obj.Level;
            if (oldPosition == position && oldForward == forward && oldLevel == level) return;
            try
            {
                ClearReplicatedWallOpening(obj, lot);
                obj.InternalOnSetLevel(level);
                obj.SetPosition(position);
                obj.SetForward(forward);
                CommitReplicatedWallOpening(obj, lot);
            }
            catch
            {
                ClearReplicatedWallOpening(obj, lot);
                obj.InternalOnSetLevel(oldLevel);
                obj.SetPosition(oldPosition);
                obj.SetForward(oldForward);
                CommitReplicatedWallOpening(obj, lot);
                throw;
            }
        }
#endif

        private static bool NativeBuyPlacementTransitionPending()
        {
#if NATIVE_BUY_TRIAL
            return NativeBuyTrialActive();
#else
            return false;
#endif
        }

        private static Vector3 ReadBuyVector(WireReader reader)
        {
            float x = Single.Parse(reader.Token(), CultureInfo.InvariantCulture);
            float y = Single.Parse(reader.Token(), CultureInfo.InvariantCulture);
            float z = Single.Parse(reader.Token(), CultureInfo.InvariantCulture);
            return new Vector3(x, y, z);
        }

        private static void TryApplyBuyDesign(ObjectGuid localId, GameObject obj, Lot lot, string preset, ulong id, ulong revision,
            bool newlyPlaced = false)
        {
            // The game can report no preset while preparing a new design.
            // Empty contains no compositor data to rebuild on this replica.
            if (preset.Length == 0) return;
            PendingBuyDesign pending;
            if (sPendingBuyDesigns.TryGetValue(localId.Value, out pending) &&
                Object.ReferenceEquals(pending.Object, obj) && pending.Preset == preset)
            {
                pending.Revision = revision;
                return;
            }
            try
            {
                CancelBuyDesign(localId.Value);
                string current = ObjectDesigner.GetObjectDesignPreset(localId) ?? String.Empty;
                // A newly spawned model can have the correct stored XML and still render the factory material.
                if (!newlyPlaced && preset == current) return;
                sPendingBuyDesigns.Add(localId.Value, new PendingBuyDesign {
                    Object = obj, LocalId = localId, Lot = lot, Preset = preset, Id = id, Revision = revision
                });
            }
            catch (Exception error)
            {
                Log("buy placement material skipped id=" + id + " revision=" + revision +
                    " object=" + localId.Value + " presetHash=" + WireHash(preset) + " " + error.Message);
            }
        }

        private static void CancelBuyDesign(ulong id)
        {
            PendingBuyDesign pending;
            if (!sPendingBuyDesigns.TryGetValue(id, out pending)) return;
            sPendingBuyDesigns.Remove(id);
            if (pending.Swap != null) pending.Swap.Dispose();
        }

        private static void PollBuyDesigns()
        {
            if (sPendingBuyDesigns.Count == 0) return;
            DateTime now = DateTime.UtcNow;
            foreach (KeyValuePair<ulong, PendingBuyDesign> entry in
                new List<KeyValuePair<ulong, PendingBuyDesign>>(sPendingBuyDesigns))
            {
                ulong localId = entry.Key;
                PendingBuyDesign pending = entry.Value;
                if (now < pending.CheckAfter) continue;
                try
                {
                    if (!Objects.IsValid(pending.LocalId) ||
                        (pending.Object != null && !Object.ReferenceEquals(FindNetworkObject(pending.Id), pending.Object)))
                    {
                        CancelBuyDesign(localId);
                        continue;
                    }
                    int level = pending.Object == null ? Objects.GetLevel(pending.LocalId) : pending.Object.Level;
                    int display = pending.Lot.CurrentLotDisplayLevel;
                    if (level > display || (level < 0 && display >= 0))
                    {
                        if (pending.Swap != null)
                        {
                            pending.Swap.Dispose();
                            pending.Swap = null;
                            --pending.Attempts;
                        }
                        pending.CheckAfter = now.AddSeconds(1);
                        continue;
                    }
                    if (pending.Swap != null && !pending.Swap.IsMaterialBuilt)
                    {
                        if (now < pending.AttemptDeadline) continue;
                        pending.Swap.Dispose();
                        pending.Swap = null;
                    }
                    if (pending.Swap == null)
                    {
                        if (pending.Attempts >= 3) throw new InvalidOperationException("material build timed out with floor displayed");
                        pending.Swap = new DesignModeSwap();
                        StartBuyDesign(pending.Swap, pending.LocalId, pending.Preset);
                        pending.AttemptDeadline = now.AddSeconds(5);
                        ++pending.Attempts;
                        Log("buy placement material started id=" + pending.Id + " revision=" + pending.Revision +
                            " object=" + localId + " floor=" + level + "/" + display + " attempt=" + pending.Attempts);
                        continue;
                    }
                    sApplyingBuyPlacement = true;
                    pending.Swap.ApplyToObject();
                    string actual = ObjectDesigner.GetObjectDesignPreset(pending.LocalId) ?? String.Empty;
                    ulong expectedMaterial = BuyMaterialValueHash(pending.Preset);
                    ulong actualMaterial = BuyMaterialValueHash(actual);
                    if (actual != pending.Preset && (expectedMaterial == 0 || expectedMaterial != actualMaterial))
                    {
                        Log("buy placement material readback differs id=" + pending.Id + " revision=" + pending.Revision +
                            " object=" + localId + " materialHash=" + expectedMaterial + " readbackMaterialHash=" + actualMaterial);
                        pending.Swap.Dispose();
                        pending.Swap = null;
                        if (pending.Attempts >= 3) throw new InvalidOperationException("material readback differs with floor displayed");
                        pending.CheckAfter = now.AddSeconds(1);
                        continue;
                    }
                    BuyPlacement known;
                    if (sBuyPlacementKnown.TryGetValue(pending.Id, out known)) known.Style = actual;
                    Log("buy placement material completed id=" + pending.Id + " revision=" + pending.Revision +
                        " object=" + localId + " presetHash=" + WireHash(pending.Preset) + " readbackHash=" + WireHash(actual) +
                        " materialHash=" + expectedMaterial + " readbackMaterialHash=" + actualMaterial);
                    CancelBuyDesign(localId);
                }
                catch (Exception error)
                {
                    CancelBuyDesign(localId);
                    Log("buy placement material skipped id=" + pending.Id + " revision=" + pending.Revision +
                        " object=" + localId + " presetHash=" + WireHash(pending.Preset) + " " + error.Message);
                }
                finally { sApplyingBuyPlacement = false; }
            }
        }

        private static KeyValuePair<string, Dictionary<string, Complate>> ReadBuyDesign(string preset)
        {
            object parsed = SimBuilder.GetPresetEntryFromPresetString(preset);
            if (!(parsed is KeyValuePair<string, Dictionary<string, Complate>>))
                throw new InvalidOperationException("placement design preset invalid");
            var entry = (KeyValuePair<string, Dictionary<string, Complate>>)parsed;
            Complate primary;
            if (String.IsNullOrEmpty(entry.Key) || entry.Value == null ||
                !entry.Value.TryGetValue(entry.Key, out primary) || primary == null)
                throw new InvalidOperationException("placement design has no object material");
            return entry;
        }

        private static ulong BuyMaterialValueHash(string preset)
        {
            if (String.IsNullOrEmpty(preset)) return 0;
            try
            {
                var entry = ReadBuyDesign(preset);
                var tokens = new List<string>();
                foreach (KeyValuePair<string, Complate> part in entry.Value)
                    foreach (Complate.Variable value in part.Value.Variables)
                        tokens.Add(part.Key + "\u0001" + value.Name + "\u0001" + value.Value);
                tokens.Sort(StringComparer.Ordinal);
                return WireHash(String.Join("\u0002", tokens.ToArray()));
            }
            catch { return 0; }
        }

        private static void StartBuyDesign(DesignModeSwap swap, ObjectGuid objectId, string preset)
        {
            var entry = ReadBuyDesign(preset);
            Complate primary = entry.Value[entry.Key];
            var patterns = new SortedList<string, Complate>(entry.Value);
            var stencils = new SortedList<string, bool>();
            foreach (Complate.Variable variable in primary.Variables)
            {
                if (variable.Type != Complate.Variable.Types.Bool) continue;
                string name = variable.Name.ToLowerInvariant();
                if (name.StartsWith("stencil ") && name.EndsWith(" enabled"))
                    stencils[variable.Name] = Boolean.Parse(variable.Value);
            }
            if (!swap.SetSourceObject(objectId)) throw new InvalidOperationException("placement design source missing");
            if (!Complate.SetupDesignSwap(swap, patterns, preset, false, stencils))
                throw new InvalidOperationException("placement design compositor rejected the preset");
        }
    }
}
