using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using Sims3.Gameplay;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Abstracts;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.Interfaces;
using Sims3.Gameplay.Interactions;
using Sims3.Gameplay.Objects.Vehicles;
using Sims3.SimIFace;
using Sims3.SimIFace.CustomContent;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const uint InventorySnapshotAnnouncement = 0xffffffa3;
        private const uint InventoryEnvelopeVersionKey = 0x54534901;
        private const uint InventoryEnvelopeTokensKey = 0x54534902;
        private const uint InventoryEnvelopeIndicesKey = 0x54534903;
        private const uint InventoryEnvelopeTypesKey = 0x54534904;
        private const uint InventoryEnvelopeStacksKey = 0x54534905;
        private const uint InventoryEnvelopeHiddenKey = 0x54534906;
        private const uint InventoryEnvelopeOriginsKey = 0x54534907;
        private const uint InventoryEnvelopeParentOwnersKey = 0x54534908;
        private const uint InventoryEnvelopeParentTokensKey = 0x54534909;
        private const int InventoryFingerprintPumps = 60;
        private const int InventoryAnnouncePumps = 100;
        private const int InventoryPublishPumps = 20;
        private sealed class InventoryObjectIdentity
        { public ulong Owner, Token; public IGameObject Object; }
        private static bool sNetworkInventoryStarted, sApplyingNetworkInventory, sNetworkInventoryDirty, sNetworkInventoryAnnouncementPending;
        private static int sNetworkInventoryEpoch;
        private static int sNetworkInventoryPumps, sNetworkInventoryLastScan, sNetworkInventoryLastAnnounce, sNetworkInventoryLastPublishAttempt;
        private static ulong sNetworkInventoryGeneration, sNetworkInventoryPublishedGeneration, sNetworkInventoryFingerprint, sNetworkInventoryLastChecksum;
        private static ulong sNetworkInventoryTokenCounter;
        private static bool sNetworkInventoryHasFingerprint;
        private static Sim sNetworkInventoryOwner;
        private static Inventory sNetworkInventoryObserved;
        private static InventoryEventCallback sNetworkInventoryCallback;
        private static readonly InventoryCommandBarrier sNetworkInventoryBarrier = new InventoryCommandBarrier();
        private static readonly Dictionary<string, InventoryObjectIdentity> sNetworkInventoryObjects = new Dictionary<string, InventoryObjectIdentity>();
        private static readonly Dictionary<ulong, InventoryObjectIdentity> sNetworkInventoryLocalObjects = new Dictionary<ulong, InventoryObjectIdentity>();
        private static readonly Dictionary<Type, FieldInfo[]> sNetworkInventoryReferenceFields = new Dictionary<Type, FieldInfo[]>();
        private static readonly MethodInfo sInventoryAddToExplicitStack = typeof(Inventory).GetMethod("AddInternal",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null,
            new Type[] { typeof(IGameObject), typeof(uint), typeof(bool) }, null);

        private static void StartNetworkInventory()
        {
            StopNetworkInventory();
            if (!PlayerModeEnabled || MultiplayerSessionFailed) return;
            sNetworkInventoryStarted = sNetworkInventoryDirty = true;
            Log("inventory sync enabled codec=" + InventoryWireVersion + " owner-authoritative=True staging=True native-state=True");
        }

        private static void StopNetworkInventory()
        {
            if (sNetworkInventoryObserved != null && sNetworkInventoryCallback != null)
                sNetworkInventoryObserved.EventCallback -= sNetworkInventoryCallback;
            ++sNetworkInventoryEpoch;
            sNetworkInventoryStarted = sApplyingNetworkInventory = sNetworkInventoryDirty = sNetworkInventoryAnnouncementPending = false;
            sNetworkInventoryObserved = null; sNetworkInventoryCallback = null; sNetworkInventoryOwner = null;
            sNetworkInventoryPumps = sNetworkInventoryLastScan = sNetworkInventoryLastAnnounce = sNetworkInventoryLastPublishAttempt = 0;
            sNetworkInventoryGeneration = sNetworkInventoryPublishedGeneration = sNetworkInventoryFingerprint = sNetworkInventoryLastChecksum = 0;
            sNetworkInventoryTokenCounter = 0;
            sNetworkInventoryHasFingerprint = false;
            sNetworkInventoryBarrier.Clear();
            sNetworkInventoryObjects.Clear(); sNetworkInventoryLocalObjects.Clear();
            sNetworkInventoryReferenceFields.Clear();
        }

        private static string InventoryIdentityKey(ulong owner, ulong token)
        { return owner.ToString(CultureInfo.InvariantCulture) + ":" + token.ToString(CultureInfo.InvariantCulture); }

        private static string NetworkInventoryPath(ulong owner, ulong generation, string extension)
        { return sPlayerSessionDirectory + "\\inventory\\" + owner + "-" + generation + extension; }

        private static ulong NewNetworkInventoryToken(IGameObject value)
        { return PlayerNetworkTransportEnabled ? EpochRevision(++sNetworkInventoryTokenCounter) : value.ObjectId.Value; }

        private static ulong AppliedNetworkInventoryGeneration(ulong owner)
        { return owner == PlayerNetworkBase + (ulong)sPlayerSlot ? sNetworkInventoryPublishedGeneration : sNetworkInventoryBarrier.AppliedGeneration(owner); }

        private static void ResetNetworkInventoryOwner(ulong owner) { sNetworkInventoryBarrier.ResetOwner(owner); }

        private static bool RequestCanonicalInventoryRepair(ulong owner, ulong generation, ulong checksum)
        {
            SimDescription description = FindNetworkSim(owner);
            if (description == null || description.CreatedSim == null || !CanCommitNetworkInventory(description.CreatedSim)) return false;
            sNetworkInventoryBarrier.ResetOwner(owner);
            sNetworkInventoryBarrier.Announce(owner, generation, checksum);
            PendingInventorySnapshot pending = sNetworkInventoryBarrier.Select(owner);
            if (pending == null) return false;
            ApplyNetworkInventory(pending, description.CreatedSim);
            if (sNetworkInventoryBarrier.AppliedGeneration(owner) != generation) return false;
            if (owner == PlayerNetworkBase + (ulong)sPlayerSlot)
            { sNetworkInventoryHasFingerprint = false; sNetworkInventoryDirty = true; }
            return true;
        }

        private static void RememberNetworkInventoryObject(ulong owner, ulong token, IGameObject value)
        {
            string key = InventoryIdentityKey(owner, token);
            InventoryObjectIdentity previous;
            if (sNetworkInventoryObjects.TryGetValue(key, out previous) && previous.Object != null && !Object.ReferenceEquals(previous.Object, value))
                sNetworkInventoryLocalObjects.Remove(previous.Object.ObjectId.Value);
            if (!sNetworkInventoryObjects.ContainsKey(key) && sNetworkInventoryObjects.Count >= 65536)
                throw new InvalidOperationException("inventory identity session limit exceeded");
            InventoryObjectIdentity identity = new InventoryObjectIdentity { Owner = owner, Token = token, Object = value };
            sNetworkInventoryObjects[key] = identity; sNetworkInventoryLocalObjects[value.ObjectId.Value] = identity;
        }

        private static List<InventoryReplicaItem> CaptureInventoryItems(Inventory inventory)
        {
            List<InventoryReplicaItem> items = new List<InventoryReplicaItem>();
            if (inventory == null) return items;
            foreach (KeyValuePair<uint, InventoryStack> stack in inventory.InventoryItems)
            {
                if (stack.Value == null || stack.Value.List == null) throw new InvalidOperationException("inventory contains an invalid stack");
                foreach (InventoryItem item in stack.Value.List)
                {
                    IGameObject value = item == null ? null : item.Object;
                    CarOwnable driveCar = value as CarOwnable;
                    if (driveCar != null && sDriveCars.ContainsValue(driveCar)) continue;
                    if (value == null || value.HasBeenDestroyed) throw new InvalidOperationException("inventory contains a missing/destroyed item");
                    InventoryObjectIdentity identity;
                    ulong origin = inventory.Owner is Sim ? NetworkSimId(((Sim)inventory.Owner).SimDescription) : 0;
                    ulong token = value.ObjectId.Value;
                    if (sNetworkInventoryLocalObjects.TryGetValue(value.ObjectId.Value, out identity) && Object.ReferenceEquals(identity.Object, value))
                    { origin = identity.Owner; token = identity.Token; }
                    items.Add(new InventoryReplicaItem { OriginOwner = origin, Token = token, Object = value,
                        Stack = stack.Key, Hidden = stack.Value.Hidden, Type = WireTypeId(value.GetType()), TableIndex = -1 });
                    if (items.Count > NetworkInventoryItemLimit) throw new InvalidOperationException("inventory exceeds synchronization item limit");
                }
            }
            return items;
        }

        private static List<InventoryReplicaItem> CaptureInventoryTree(Inventory inventory)
        {
            List<InventoryReplicaItem> items = new List<InventoryReplicaItem>();
            Dictionary<ulong, bool> seen = new Dictionary<ulong, bool>();
            ulong owner = inventory.Owner is Sim ? NetworkSimId(((Sim)inventory.Owner).SimDescription) : 0;
            CaptureInventoryTree(inventory, owner, 0, 0, 0, items, seen); return items;
        }

        private static void CaptureInventoryTree(Inventory inventory, ulong owner, ulong parentOwner, ulong parentToken, int depth,
            List<InventoryReplicaItem> items, Dictionary<ulong, bool> seen)
        {
            if (depth > 12) throw new InvalidOperationException("inventory nesting exceeds limit");
            foreach (InventoryReplicaItem item in CaptureInventoryItems(inventory))
            {
                if (seen.ContainsKey(item.Object.ObjectId.Value)) throw new InvalidOperationException("inventory contains a cyclic/duplicate object");
                seen.Add(item.Object.ObjectId.Value, true);
                if (item.OriginOwner == 0) item.OriginOwner = owner;
                InventoryObjectIdentity known;
                SimDescription origin = FindNetworkSim(owner);
                if (PlayerNetworkTransportEnabled && origin != null && IsLocalPlayerSim(origin) &&
                    (!sNetworkInventoryLocalObjects.TryGetValue(item.Object.ObjectId.Value, out known) || !Object.ReferenceEquals(known.Object, item.Object)))
                {
                    item.Token = NewNetworkInventoryToken(item.Object);
                    RememberNetworkInventoryObject(item.OriginOwner, item.Token, item.Object);
                }
                item.ParentOwner = parentOwner; item.ParentToken = parentToken; items.Add(item);
                if (items.Count > NetworkInventoryItemLimit) throw new InvalidOperationException("inventory tree exceeds item limit");
                if (item.Object.Inventory != null)
                    CaptureInventoryTree(item.Object.Inventory, owner, item.OriginOwner, item.Token, depth + 1, items, seen);
            }
        }

        private static bool IsInNetworkInventory(IGameObject value, Inventory inventory)
        {
            for (int depth = 0; value != null && depth < 16; ++depth)
            {
                Inventory parent = Inventory.ParentInventory(value);
                if (parent == inventory) return true;
                value = parent == null ? null : parent.Owner;
            }
            return false;
        }

        private static ulong LogicalNetworkInventoryDigest(Sim actor)
        {
            if (actor == null || actor.Inventory == null) return 0;
            List<InventoryReplicaItem> items = CaptureInventoryTree(actor.Inventory);
            items.Sort(delegate(InventoryReplicaItem left, InventoryReplicaItem right)
            { int owner = left.OriginOwner.CompareTo(right.OriginOwner); return owner == 0 ? left.Token.CompareTo(right.Token) : owner; });
            // Stack numbers are local engine IDs. Name each stack by its first
            // logical member so equivalent stacks hash alike on different PCs.
            Dictionary<string, string> groups = new Dictionary<string, string>();
            WireWriter writer = new WireWriter(); writer.Token("TS3INVDIGEST1");
            foreach (InventoryReplicaItem item in items)
            {
                string parent = item.ParentOwner + ":" + item.ParentToken + ":" + item.Stack;
                string group;
                if (!groups.TryGetValue(parent, out group)) { group = InventoryIdentityKey(item.OriginOwner, item.Token); groups.Add(parent, group); }
                writer.Token(item.OriginOwner.ToString(CultureInfo.InvariantCulture)); writer.Token(item.Token.ToString(CultureInfo.InvariantCulture));
                writer.Token(item.Type); writer.Token(item.ParentOwner.ToString(CultureInfo.InvariantCulture)); writer.Token(item.ParentToken.ToString(CultureInfo.InvariantCulture));
                writer.Token(group); writer.Token(item.Hidden ? "1" : "0");
            }
            return WireHash(writer.Text.ToString());
        }

        private static bool RestoreOwnNetworkInventory(Sim actor, ulong generation, string manifestKey, string packageKey)
        {
            if (!sPlayerRestoring || sPlayerRecoveryApplied) throw new InvalidOperationException("own inventory restore is only allowed during recovery");
            if (!sNetworkInventoryStarted || actor == null || !CanCommitNetworkInventory(actor)) return false;
            ulong owner = NetworkSimId(actor.SimDescription);
            if (!String.Equals(RecoveryArtifactPath(manifestKey), NetworkInventoryPath(owner, generation, ".wire"), StringComparison.OrdinalIgnoreCase) ||
                !String.Equals(RecoveryArtifactPath(packageKey), NetworkInventoryPath(owner, generation, ".package"), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("recovery inventory references do not match their owner/revision");
            if (sNetworkInventoryBarrier.AppliedGeneration(owner) == generation) return true;
            string payload = ReadInteractionPayloadFile(RecoveryArtifactPath(manifestKey));
            DecodeInventoryManifest(payload, owner, generation);
            sNetworkInventoryBarrier.Announce(owner, generation, WireHash(payload));
            PendingInventorySnapshot pending = sNetworkInventoryBarrier.Select(owner);
            if (pending != null) ApplyNetworkInventory(pending, actor);
            return sNetworkInventoryBarrier.AppliedGeneration(owner) == generation;
        }

        private static bool InventoryHasInUseItems(Inventory inventory)
        { return InventoryHasInUseItems(inventory, 0); }

        private static bool InventoryHasInUseItems(Inventory inventory, int depth)
        {
            if (inventory == null) return false;
            if (depth > 12) return true;
            foreach (InventoryStack stack in inventory.InventoryItems.Values)
            {
                if (stack == null || stack.List == null || stack.InUse) return true;
                foreach (InventoryItem item in stack.List)
                    if (item == null || item.InUse || item.Object == null || InventoryHasInUseItems(item.Object.Inventory, depth + 1)) return true;
            }
            return false;
        }

        private static bool CanCommitNetworkInventory(Sim actor)
        { return NetworkInventoryCommitDeferReason(actor) == null; }

        private static string NetworkInventoryCommitDeferReason(Sim actor)
        {
            if (MultiplayerSessionFailed) return "session-failed";
            if (actor == null || actor.HasBeenDestroyed || actor.Inventory == null) return "target-unavailable";
            if (InventoryHasInUseItems(actor.Inventory)) return "target-inventory-in-use";
            // Only this inventory's owner must be idle. Other players may keep
            // executing independent actions; inspect their actual item references.
            foreach (SimDescription description in sPlayerSims.Values)
                if (description != null && description.CreatedSim != null)
                {
                    string reason = NetworkInventoryPlayerDeferReason(description.CreatedSim, actor.Inventory);
                    if (reason != null) return "player=" + NetworkSimId(description) + " " + reason;
                }
            return NetworkInventoryPlayerDeferReason(actor, actor.Inventory);
        }

        private static string NetworkInventoryPlayerDeferReason(Sim actor, Inventory replacing)
        {
            if (actor == null || actor.HasBeenDestroyed || actor.SimDescription == null || actor.InteractionQueue == null || actor.Posture == null)
                return "player-state-unavailable";
            bool initialPreparation = actor.Inventory == replacing && PlayerRecoveryPreparationSafe(actor);
            if (actor.Inventory == replacing)
            {
                if (actor.IsRouting || (actor.RoutingComponent != null && actor.RoutingComponent.RoutingParent != null)) return "routing-or-vehicle";
                if (!initialPreparation && (actor.CurrentInteraction != null || actor.InteractionQueue.RunningInteraction != null || actor.InteractionQueue.TransitionInteraction != null))
                    return "interaction-running";
                if (!initialPreparation) foreach (InteractionInstance interaction in actor.InteractionQueue.InteractionList) return "interaction-queued";
                if (!initialPreparation && WirePositionLocked(NetworkSimId(actor.SimDescription))) return "wire-locked";
            }
            try
            {
                if (NetworkInventoryReferenceInUse(actor.GetObjectInLeftHand(), replacing) ||
                    NetworkInventoryReferenceInUse(actor.GetObjectInRightHand(), replacing) || NetworkInventoryReferenceInUse(actor.GetObjectInMouth(), replacing))
                    return "inventory-object-in-hand-or-mouth";
                if (initialPreparation) return null;
                if (NetworkInventoryReferenceInUse(actor.Posture.Container, replacing)) return "posture-container-in-inventory";
                if (NetworkInventoryFieldsReference(actor.Posture, replacing)) return "posture-item-reference";
                if (NetworkInventoryInteractionReferences(actor.CurrentInteraction, replacing) ||
                    NetworkInventoryInteractionReferences(actor.InteractionQueue.RunningInteraction, replacing) ||
                    NetworkInventoryInteractionReferences(actor.InteractionQueue.TransitionInteraction, replacing)) return "interaction-item-reference";
                foreach (InteractionInstance interaction in actor.InteractionQueue.InteractionList)
                    if (NetworkInventoryInteractionReferences(interaction, replacing)) return "queued-item-reference";
            }
            catch (Exception error) { return "reference-inspection=" + error.GetType().Name; }
            return null;
        }

        private static bool NetworkInventoryReferenceInUse(object value, Inventory replacing)
        {
            IGameObject reference = value as IGameObject;
            if (reference == null && value is ObjectGuid) reference = GameObject.GetObject<IGameObject>((ObjectGuid)value);
            return reference != null && (replacing.Contains(reference) || IsInNetworkInventory(reference, replacing));
        }

        private static bool NetworkInventoryFieldsReference(object value, Inventory replacing)
        {
            if (value == null) return false;
            foreach (FieldInfo field in NetworkInventoryReferenceFields(value.GetType()))
                {
                    object member = field.GetValue(value);
                    if (NetworkInventoryReferenceInUse(member, replacing)) return true;
                    System.Collections.IEnumerable collection = member as System.Collections.IEnumerable;
                    if (collection == null || member is string) continue;
                    int count = 0;
                    foreach (object entry in collection)
                    {
                        if (++count > 4096) throw new InvalidOperationException("inventory reference collection exceeds limit");
                        if (NetworkInventoryReferenceInUse(entry, replacing)) return true;
                    }
                }
            return false;
        }

        private static FieldInfo[] NetworkInventoryReferenceFields(Type type)
        {
            FieldInfo[] fields;
            if (sNetworkInventoryReferenceFields.TryGetValue(type, out fields)) return fields;
            // Only immutable metadata is reused. Field values and collection
            // members are still inspected on every inventory safety check.
            List<FieldInfo> collected = new List<FieldInfo>();
            for (Type current = type; current != null && current != typeof(Object); current = current.BaseType)
                collected.AddRange(current.GetFields(WireFields));
            fields = collected.ToArray(); sNetworkInventoryReferenceFields[type] = fields;
            return fields;
        }

        private static bool NetworkInventoryInteractionReferences(InteractionInstance interaction, Inventory replacing)
        {
            return interaction != null && (NetworkInventoryReferenceInUse(interaction.Target, replacing) ||
                NetworkInventoryFieldsReference(interaction, replacing) || NetworkInventoryFieldsReference(interaction.InteractionDefinition, replacing));
        }

        private static ulong InventoryBytesHash(ulong hash, byte[] bytes)
        {
            foreach (byte value in bytes) { hash ^= value; hash = unchecked(hash * 1099511628211UL); }
            return hash;
        }

        private static ulong FingerprintNetworkInventory(Inventory inventory)
        {
            ObjectIdTable objects = new ObjectIdTable(); inventory.AddToObjectIdTable(objects);
            ResKeyTable resources = new ResKeyTable();
            MemoryStream stream = new MemoryStream(); BinaryWriter binary = new BinaryWriter(stream);
            PropertyStreamWriter writer = new PropertyStreamWriter();
            try
            {
                if (!writer.Open(binary) || !inventory.ExportContent(resources, objects, writer) || !writer.Close())
                    throw new InvalidOperationException("EA inventory property export failed");
                ulong hash = InventoryBytesHash(14695981039346656037UL, stream.ToArray());
                hash = InventoryBytesHash(hash, resources.ByteArray); hash = InventoryBytesHash(hash, objects.ByteArray);
                // Native persistence omits the UI's deliberate stack layout.
                foreach (InventoryReplicaItem item in CaptureInventoryTree(inventory))
                    hash ^= WireHash(item.OriginOwner + ":" + item.Token + ":" + item.ParentOwner + ":" + item.ParentToken + ":" + item.Stack + ":" + item.Hidden + ":" + item.Type);
                return hash;
            }
            finally { binary.Close(); stream.Close(); }
        }

        private sealed class InventoryOnlyRoot : IExportableContent
        {
            public ulong InventoryId;
            public bool ExportContent(ResKeyTable resources, ObjectIdTable objects, IPropertyStreamWriter writer) { return false; }
            public bool ImportContent(ResKeyTable resources, ObjectIdTable objects, IPropertyStreamReader reader)
            {
                int count; int[] indices;
                // HouseholdContents.ExportContent stores resource-table indices
                // here. Deliberately do NOT visit/import its Household child.
                if (!reader.ReadInt32(0x68d30928, out count, 0) || count != 3 || !reader.ReadInt32(0xa3b065d7, out indices) || indices == null || indices.Length != count)
                    throw new InvalidOperationException("inventory package is not a singleton household envelope");
                if (indices[0] < 0 || indices[0] >= resources.Count) throw new InvalidOperationException("inventory resource index is invalid");
                ResourceKey key = resources[indices[0]];
                if (key.TypeId != 0xb4dd716b || key.InstanceId == 0) throw new InvalidOperationException("inventory package resource type is invalid");
                InventoryId = key.InstanceId; return true;
            }
        }

        private sealed class InventoryEnvelope : IExportableContent
        {
            public Inventory Inventory;
            public List<InventoryReplicaItem> Items;
            public bool Imported;
            public bool ExportContent(ResKeyTable resources, ObjectIdTable objects, IPropertyStreamWriter writer)
            {
                if (Inventory == null || Items == null) return false;
                if (!Inventory.ExportContent(resources, objects, writer)) return false;
                ulong[] origins = new ulong[Items.Count], tokens = new ulong[Items.Count], parentOwners = new ulong[Items.Count], parentTokens = new ulong[Items.Count];
                int[] indices = new int[Items.Count];
                uint[] stacks = new uint[Items.Count]; bool[] hidden = new bool[Items.Count]; string[] types = new string[Items.Count];
                for (int i = 0; i < Items.Count; ++i)
                {
                    InventoryReplicaItem item = Items[i]; int index = objects.GetIndex(item.Object.ObjectId);
                    // EA's Inventory.ExportContent swallows individual export
                    // failures and invalidates their IDs. Never silently omit one.
                    if (index < 0 || objects[index] != item.Object.ObjectId) throw new InvalidOperationException("EA omitted an inventory item during export");
                    item.TableIndex = index; origins[i] = item.OriginOwner; tokens[i] = item.Token; parentOwners[i] = item.ParentOwner; parentTokens[i] = item.ParentToken;
                    indices[i] = index; stacks[i] = item.Stack; hidden[i] = item.Hidden; types[i] = item.Type;
                }
                return writer.WriteInt32(InventoryEnvelopeVersionKey, 1) && writer.WriteUint64(InventoryEnvelopeTokensKey, tokens) &&
                    writer.WriteInt32(InventoryEnvelopeIndicesKey, indices) && writer.WriteString(InventoryEnvelopeTypesKey, types) &&
                    writer.WriteUint32(InventoryEnvelopeStacksKey, stacks) && writer.WriteBool(InventoryEnvelopeHiddenKey, hidden) &&
                    writer.WriteUint64(InventoryEnvelopeOriginsKey, origins) && writer.WriteUint64(InventoryEnvelopeParentOwnersKey, parentOwners) &&
                    writer.WriteUint64(InventoryEnvelopeParentTokensKey, parentTokens);
            }
            public bool ImportContent(ResKeyTable resources, ObjectIdTable objects, IPropertyStreamReader reader)
            {
                int version; ulong[] origins, tokens, parentOwners, parentTokens; int[] indices; uint[] stacks; bool[] hidden; string[] types;
                if (!reader.ReadInt32(InventoryEnvelopeVersionKey, out version, 0) || version != 1 ||
                    !reader.ReadUint64(InventoryEnvelopeTokensKey, out tokens) || !reader.ReadInt32(InventoryEnvelopeIndicesKey, out indices) ||
                    !reader.ReadString(InventoryEnvelopeTypesKey, out types) || !reader.ReadUint32(InventoryEnvelopeStacksKey, out stacks) ||
                    !reader.ReadBool(InventoryEnvelopeHiddenKey, out hidden) || !reader.ReadUint64(InventoryEnvelopeOriginsKey, out origins) ||
                    !reader.ReadUint64(InventoryEnvelopeParentOwnersKey, out parentOwners) || !reader.ReadUint64(InventoryEnvelopeParentTokensKey, out parentTokens) ||
                    tokens == null || tokens.Length > NetworkInventoryItemLimit || origins == null || parentOwners == null || parentTokens == null ||
                    origins.Length != tokens.Length || parentOwners.Length != tokens.Length || parentTokens.Length != tokens.Length ||
                    indices == null || types == null || stacks == null || hidden == null || indices.Length != tokens.Length ||
                    types.Length != tokens.Length || stacks.Length != tokens.Length || hidden.Length != tokens.Length)
                    throw new InvalidOperationException("inventory resource envelope metadata is invalid");
                // The native loader has already created/remapped these objects.
                // Keep cleanup references before EA's object callbacks can fail.
                Items = new List<InventoryReplicaItem>();
                for (int i = 0; i < tokens.Length; ++i)
                {
                    IGameObject value = indices[i] < 0 || indices[i] >= objects.Count ? null : GameObject.GetObject<IGameObject>(objects[indices[i]]);
                    Items.Add(new InventoryReplicaItem { OriginOwner = origins[i], Token = tokens[i], ParentOwner = parentOwners[i], ParentToken = parentTokens[i],
                        TableIndex = indices[i], Type = types[i], Stack = stacks[i], Hidden = hidden[i], Object = value });
                }
                // Native remapping can return before a script proxy is ready.
                // EA silently skips GetObject==null, so wait for normal initialized
                // gameplay objects before asking EA to restore their content.
                ResolveImportedInventoryItems(Items, Inventory, objects);
                // Import only into the detached stage. EA clears this Inventory,
                // imports each object's complete script/components and rebinds IDs.
                if (Inventory == null || !Inventory.IsEmpty || !Inventory.ImportContent(resources, objects, reader))
                    throw new InvalidOperationException("EA could not import inventory into the empty stage");
                // Script callbacks can rebind the proxy; the remapped table is
                // authoritative, not the reference observed before ImportContent.
                ResolveImportedInventoryItems(Items, Inventory, objects);
                Dictionary<string, InventoryReplicaItem> map = new Dictionary<string, InventoryReplicaItem>();
                foreach (InventoryReplicaItem item in Items)
                {
                    if (item.Object == null || item.Object.HasBeenDestroyed || WireTypeId(item.Object.GetType()) != item.Type || !IsInNetworkInventory(item.Object, Inventory))
                        throw new InvalidOperationException("inventory imported item identity/type is invalid " + DescribeImportedInventoryItem(item, Inventory, objects));
                    map.Add(InventoryIdentityKey(item.OriginOwner, item.Token), item);
                }
                foreach (InventoryReplicaItem item in Items)
                {
                    Inventory parent = Inventory;
                    if (item.ParentToken != 0)
                    {
                        InventoryReplicaItem parentItem;
                        if (!map.TryGetValue(InventoryIdentityKey(item.ParentOwner, item.ParentToken), out parentItem))
                            throw new InvalidOperationException("inventory imported parent identity is missing");
                        parent = parentItem.Object.Inventory;
                    }
                    if (parent == null || Inventory.ParentInventory(item.Object) != parent)
                        throw new InvalidOperationException("inventory imported parent does not match snapshot");
                }
                if (CaptureInventoryTree(Inventory).Count != Items.Count) throw new InvalidOperationException("EA inventory import omitted/added an item");
                int cleared = ClearStagedInventoryUseFlags(Inventory, 0);
                if (cleared != 0) Log("inventory detached stage cleared transient in-use markers=" + cleared);
                ApplyStagedInventoryLayout(Items);
                Imported = true; return true;
            }
        }

        private static int ClearStagedInventoryUseFlags(Inventory inventory, int depth)
        {
            if (depth > 12) throw new InvalidOperationException("staged inventory nesting exceeds limit");
            int cleared = 0;
            foreach (InventoryStack stack in inventory.InventoryItems.Values)
            {
                if (stack.InUse) { stack.InUse = false; ++cleared; }
                foreach (InventoryItem item in stack.List)
                {
                    if (item.InUse) { item.InUse = false; ++cleared; }
                    if (item.Object.Inventory != null)
                        cleared += ClearStagedInventoryUseFlags(item.Object.Inventory, depth + 1);
                }
            }
            return cleared;
        }

        private static void ResolveImportedInventoryItems(List<InventoryReplicaItem> items, Inventory stage, ObjectIdTable objects)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(5); int yields = 0;
            while (true)
            {
                InventoryReplicaItem pending = null;
                foreach (InventoryReplicaItem item in items)
                {
                    if (item.TableIndex < 0 || item.TableIndex >= objects.Count)
                        throw new InvalidOperationException("inventory imported object table index is invalid index=" + item.TableIndex);
                    // Keep existing references for cleanup if EA explicitly
                    // destroyed/rejected an object. A destroyed item is not a
                    // pending initialization and must never be recreated.
                    IGameObject value = GameObject.GetObject<IGameObject>(objects[item.TableIndex]);
                    if (value == null)
                    {
                        if (item.Object != null && item.Object.HasBeenDestroyed)
                            throw new InvalidOperationException("inventory imported object was destroyed " + DescribeImportedInventoryItem(item, stage, objects));
                        pending = item; continue;
                    }
                    item.Object = value;
                    if (value.HasBeenDestroyed || WireTypeId(value.GetType()) != item.Type)
                        throw new InvalidOperationException("inventory imported object type/lifetime mismatch " + DescribeImportedInventoryItem(item, stage, objects));
                }
                if (pending == null) return;
                if (MultiplayerSessionFailed || !sNetworkWorldReady)
                    throw new InvalidOperationException("inventory script readiness wait interrupted by session shutdown");
                if (yields >= 120 || DateTime.UtcNow >= deadline)
                    throw new InvalidOperationException("inventory native script proxy not ready after " + yields + " yields " + DescribeImportedInventoryItem(pending, stage, objects));
                Simulator.Sleep(0); ++yields;
            }
        }

        private static string DescribeImportedInventoryItem(InventoryReplicaItem item, Inventory stage, ObjectIdTable objects)
        {
            IGameObject value = item.Object;
            string detail = "origin=" + item.OriginOwner + " token=" + item.Token + " index=" + item.TableIndex + " expected=" + item.Type +
                " actual=" + (value == null ? "null" : WireTypeId(value.GetType())) +
                " destroyed=" + (value != null && value.HasBeenDestroyed);
            try
            {
                ObjectGuid remappedId = item.TableIndex < 0 || item.TableIndex >= objects.Count ? ObjectGuid.InvalidObjectGuid : objects[item.TableIndex];
                IGameObject remapped = GameObject.GetObject<IGameObject>(remappedId);
                detail += " object=" + (value == null ? "null" : value.ObjectId.Value.ToString(CultureInfo.InvariantCulture)) +
                    " remapped=" + remappedId.Value + " remappedType=" + (remapped == null ? "null" : WireTypeId(remapped.GetType())) +
                    " sameObject=" + Object.ReferenceEquals(value, remapped);
                IScriptProxy proxy = Simulator.GetProxy(remappedId), preInit = Simulator.GetProxyPreInit(remappedId);
                detail += " proxy=" + (proxy == null ? "null" : proxy.GetType().FullName) +
                    " proxyTarget=" + (proxy == null || proxy.Target == null ? "null" : proxy.Target.GetType().FullName) +
                    " preInit=" + (preInit == null ? "null" : preInit.GetType().FullName) +
                    " preInitTarget=" + (preInit == null || preInit.Target == null ? "null" : preInit.Target.GetType().FullName);
            }
            catch (Exception error) { detail += " remapDiagnostic=" + error.GetType().Name; }
            try
            {
                Inventory parent = value == null ? null : Inventory.ParentInventory(value);
                detail += " parent=" + (parent == null || parent.Owner == null ? "null" : parent.Owner.ObjectId.Value.ToString(CultureInfo.InvariantCulture)) +
                    " stage=" + (stage == null || stage.Owner == null ? "null" : stage.Owner.ObjectId.Value.ToString(CultureInfo.InvariantCulture)) +
                    " parentIsStage=" + Object.ReferenceEquals(parent, stage) +
                    " stageContains=" + (value != null && stage != null && stage.Contains(value)) +
                    " inStageTree=" + (value != null && stage != null && IsInNetworkInventory(value, stage));
            }
            catch (Exception error) { detail += " parentDiagnostic=" + error.GetType().Name; }
            return detail;
        }

        private static void ApplyStagedInventoryLayout(List<InventoryReplicaItem> items)
        {
            Dictionary<string, List<InventoryReplicaItem>> groups = new Dictionary<string, List<InventoryReplicaItem>>();
            foreach (InventoryReplicaItem item in items)
            {
                if (item.ParentToken == 0) continue; // The root is rebuilt by the live transaction.
                string key = InventoryIdentityKey(item.ParentOwner, item.ParentToken);
                List<InventoryReplicaItem> group;
                if (!groups.TryGetValue(key, out group)) { group = new List<InventoryReplicaItem>(); groups.Add(key, group); }
                group.Add(item);
            }
            foreach (List<InventoryReplicaItem> group in groups.Values)
            {
                Inventory parent = Inventory.ParentInventory(group[0].Object);
                foreach (InventoryReplicaItem item in group)
                    if (parent == null || Inventory.ParentInventory(item.Object) != parent || !parent.TryToRemove(item.Object, false))
                        throw new InvalidOperationException("could not detach imported nested inventory stack");
                Dictionary<uint, uint> stacks = new Dictionary<uint, uint>();
                foreach (InventoryReplicaItem item in group)
                    if (!AddNetworkInventoryItem(parent, item, stacks)) throw new InvalidOperationException("could not restore nested inventory stack layout");
            }
        }

        private static bool AddNetworkInventoryItem(Inventory inventory, InventoryReplicaItem item, Dictionary<uint, uint> stacks)
        {
            Inventory parent = Inventory.ParentInventory(item.Object);
            if (parent != null && parent != inventory && !parent.TryToRemove(item.Object, false))
                throw new InvalidOperationException("inventory item detach rejected type=" + item.Type + " origin=" + item.OriginOwner +
                    " token=" + item.Token + " parentInUse=" + InventoryHasInUseItems(parent));
            uint stack;
            bool existing = stacks.TryGetValue(item.Stack, out stack);
            if (!(existing ? inventory.CanAddToStack(item.Object, stack) : inventory.CanAdd(item.Object)))
                throw new InvalidOperationException("inventory item add rejected type=" + item.Type + " token=" + item.Token +
                    " stack=" + stack + " capacity=" + inventory.mMaxInventoryCapacity);
            // EA's CreateNewStack and TryToAddToStack destroy purgeable items (including fish) on
            // NPCs. A remote avatar and a recovering avatar before selection can both be NPCs.
            // Use the same native insertion with explicit stack and testPurge=false, as in EA import.
            if (sInventoryAddToExplicitStack == null) throw new MissingMethodException("Inventory.AddInternal(IGameObject,uint,bool)");
            uint installed = (uint)sInventoryAddToExplicitStack.Invoke(inventory, new object[] { item.Object, stack, false });
            if (installed == 0 || (existing && installed != stack) || !inventory.Contains(item.Object))
                throw new InvalidOperationException("inventory item missing after insertion type=" + item.Type +
                    " token=" + item.Token + " stack=" + installed);
            if (!existing) stacks.Add(item.Stack, installed);
            inventory.SetStackHidden(installed, item.Hidden);
            return true;
        }

        private sealed class GameInventoryTransaction : IInventoryReplicaTransaction
        {
            private readonly Sim mActor; private readonly Inventory mInventory;
            public GameInventoryTransaction(Sim actor) { mActor = actor; mInventory = actor.Inventory; }
            public bool CanCommit { get { return CanCommitNetworkInventory(mActor); } }
            public int Capacity { get { return mInventory.mMaxInventoryCapacity; } set { mInventory.mMaxInventoryCapacity = value; } }
            public List<InventoryReplicaItem> Capture() { return CaptureInventoryItems(mInventory); }
            public bool Remove(InventoryReplicaItem item) { return mInventory.TryToRemove(item.Object, false); }
            public bool Contains(InventoryReplicaItem item) { return mInventory.Contains(item.Object); }
            public bool Add(InventoryReplicaItem item, Dictionary<uint, uint> stacks)
            { return AddNetworkInventoryItem(mInventory, item, stacks); }
            public void Destroy(InventoryReplicaItem item)
            { if (item.Object != null && !item.Object.HasBeenDestroyed) item.Object.Destroy(); }
        }

        private static void ObserveNetworkInventoryOwner(Sim owner)
        {
            if (sNetworkInventoryOwner == owner && sNetworkInventoryObserved == owner.Inventory) return;
            if (sNetworkInventoryObserved != null && sNetworkInventoryCallback != null) sNetworkInventoryObserved.EventCallback -= sNetworkInventoryCallback;
            sNetworkInventoryOwner = owner; sNetworkInventoryObserved = owner.Inventory;
            sNetworkInventoryCallback = delegate(uint stack, InventoryEvent kind, IGameObject value)
            {
                if (!sApplyingNetworkInventory)
                {
                    sNetworkInventoryDirty = true;
                    if (value != null && !value.HasBeenDestroyed)
                    {
                        ulong logical = NetworkSimId(owner.SimDescription), token = 0;
                        InventoryObjectIdentity known;
                        if (!sNetworkInventoryLocalObjects.TryGetValue(value.ObjectId.Value, out known) || !Object.ReferenceEquals(known.Object, value))
                        { token = NewNetworkInventoryToken(value); RememberNetworkInventoryObject(logical, token, value); }
                    }
                }
            };
            if (sNetworkInventoryObserved != null) sNetworkInventoryObserved.EventCallback += sNetworkInventoryCallback;
            sNetworkInventoryDirty = true; sNetworkInventoryHasFingerprint = false;
        }

        private static void PublishNetworkInventory(Sim owner, ulong fingerprint)
        {
            // A canceled interaction can still own an inventory stack while
            // its final callbacks run. Export only settled item state.
            if (InventoryHasInUseItems(owner.Inventory)) { sNetworkInventoryDirty = true; return; }
            int epoch = sNetworkInventoryEpoch;
            if (owner.Household == null || owner.Household.SimDescriptions.Count != 1 || owner.Household.AllSimDescriptions.Count != 1 || owner.Inventory == null)
                throw new InvalidOperationException("inventory owner household is not a singleton");
            if (PlayerNetworkTransportEnabled && (sNetworkInventoryGeneration >> 32) < OwnPlayerIncarnation) sNetworkInventoryGeneration = EpochRevision(0);
            ulong logical = NetworkSimId(owner.SimDescription), generation = sNetworkInventoryGeneration + 1;
            if (generation == 0) throw new InvalidOperationException("inventory generation exhausted");
            List<InventoryReplicaItem> items = CaptureInventoryTree(owner.Inventory);
            LogInventoryNativeResources(logical, generation, "before-store", items);
            HouseholdContents contents = new HouseholdContents(owner.Household);
            ulong contentId = DownloadContent.GenerateGUID(), inventoryId = 0, originalInventoryId = 0;
            try
            {
                ObjectIdTable table = new ObjectIdTable(); owner.Inventory.AddToObjectIdTable(table);
                InventoryEnvelope envelope = new InventoryEnvelope { Inventory = owner.Inventory, Items = items };
                inventoryId = DownloadContent.StoreInventory(envelope, table);
                if (inventoryId == 0 || contents.Inventories == null || contents.Inventories.Length != 3)
                    throw new InvalidOperationException("native inventory storage failed");
                originalInventoryId = contents.Inventories[0]; contents.Inventories[0] = inventoryId;
                // Both native inventories contain the same live object GUIDs.
                // Keep the original storage alive until the envelope package is
                // exported/copied; its dynamic resources may be shared natively.
                contents.ContentId = contentId;
                if (!DownloadContent.StoreHouseholdContents(contents, contentId)) throw new InvalidOperationException("native inventory package storage failed");
                string exported = DownloadContent.ExportLotContentsToExportBin(contentId);
                if (String.IsNullOrEmpty(exported)) throw new InvalidOperationException("native inventory package export failed");
                string source = exported;
                if (!NativeFileExists(source)) source = sPlayerLibrary + "\\" + PlayerFileName(exported);
                if (!NativeFileExists(source) && !source.EndsWith(".package")) source += ".package";
                if (!NativeFileExists(source)) throw new InvalidOperationException("native inventory exported package is missing");
                NativeCreateDirectory(sPlayerSessionDirectory + "\\inventory");
                string packagePath = NetworkInventoryPath(logical, generation, ".package");
                if (NativeFileExists(packagePath)) throw new InvalidOperationException("inventory snapshot generation package already exists");
                if (!NativeCopyFile(source, packagePath)) throw new InvalidOperationException("native inventory package copy failed");
                LogInventoryNativeResources(logical, generation, "after-export", items);
                InventoryManifest manifest = new InventoryManifest { Owner = logical, Generation = generation, StateHash = fingerprint,
                    Capacity = owner.Inventory.mMaxInventoryCapacity, PackageFingerprint = NativeFileFingerprint(packagePath) };
                foreach (InventoryReplicaItem item in items) manifest.Items.Add(item);
                string payload = EncodeInventoryManifest(manifest);
                // A UI/native IO yield can permit a real inventory mutation.
                // Do not announce an envelope that no longer describes its owner.
                if (epoch != sNetworkInventoryEpoch) return;
                if (owner.HasBeenDestroyed || owner.Inventory != sNetworkInventoryObserved || FingerprintNetworkInventory(owner.Inventory) != fingerprint)
                { sNetworkInventoryDirty = true; sNetworkInventoryGeneration = generation; return; }
                WriteInteractionPayloadFile(NetworkInventoryPath(logical, generation, ".wire"), payload);
                if (epoch != sNetworkInventoryEpoch) return;
                if (owner.HasBeenDestroyed || owner.Inventory != sNetworkInventoryObserved || FingerprintNetworkInventory(owner.Inventory) != fingerprint)
                { sNetworkInventoryDirty = true; sNetworkInventoryGeneration = generation; return; }
                sNetworkInventoryGeneration = sNetworkInventoryPublishedGeneration = generation; sNetworkInventoryLastChecksum = WireHash(payload);
                sNetworkInventoryFingerprint = fingerprint; sNetworkInventoryHasFingerprint = true; sNetworkInventoryDirty = false;
                sNetworkInventoryAnnouncementPending = true;
                bool announced = TryAnnounceNetworkInventory(logical);
                foreach (InventoryReplicaItem item in items)
                    RememberNetworkInventoryObject(item.OriginOwner, item.Token, item.Object);
                Log("inventory snapshot staged sim=" + logical + " generation=" + generation + " items=" + items.Count + " announced=" + announced + " fingerprint=" + manifest.PackageFingerprint);
            }
            finally
            {
                if (contentId != 0) DownloadContent.DeleteHouseholdContents(contentId);
                if (contents.Inventories != null) foreach (ulong stored in contents.Inventories) if (stored != 0) DownloadContent.DeleteInventory(stored);
                if (originalInventoryId != 0 && originalInventoryId != inventoryId) DownloadContent.DeleteInventory(originalInventoryId);
            }
        }

        private static void LogInventoryNativeResources(ulong owner, ulong generation, string phase, List<InventoryReplicaItem> items)
        {
            int count = 0;
            foreach (InventoryReplicaItem item in items)
            {
                if (++count > 16) { Log("inventory native resource phase=" + phase + " sim=" + owner + " generation=" + generation + " remaining=" + (items.Count - 16)); break; }
                try
                {
                    GameObject value = item.Object as GameObject;
                    Log("inventory native resource phase=" + phase + " sim=" + owner + " generation=" + generation +
                        " origin=" + item.OriginOwner + " token=" + item.Token + " type=" + item.Type +
                        " key=" + (value == null ? "none" : value.GetResourceKey().ToString()) +
                        " catalogModel=" + (value == null ? "none" : value.CatalogModelKey.ToString()) +
                        " destroyed=" + (item.Object == null || item.Object.HasBeenDestroyed));
                }
                catch (Exception error) { Log("inventory native resource diagnostic phase=" + phase + " token=" + item.Token + " error=" + error.GetType().Name + ":" + error.Message); }
            }
        }

        private static void ReceiveNetworkInventory(ulong owner, ulong generation, ulong checksum)
        {
            if (!sNetworkInventoryStarted || MultiplayerSessionFailed || owner <= PlayerNetworkBase || owner > PlayerNetworkBase + 2 || generation == 0) return;
            SimDescription description = FindNetworkSim(owner);
            if (PlayerNetworkTransportEnabled && (generation >> 32) != PlayerIncarnation((int)(owner - PlayerNetworkBase))) return;
            if (description != null && IsLocalPlayerSim(description)) return;
            try { sNetworkInventoryBarrier.Announce(owner, generation, checksum); }
            catch (Exception error) { FailMultiplayerSession("INVENTORY_SEQUENCE", error.GetType().Name + ": " + error.Message); }
        }

        private static bool IsNetworkInventoryReadyForReplay(ulong owner)
        {
            if (!PlayerModeEnabled || !sNetworkInventoryStarted) return true;
            SimDescription description = FindNetworkSim(owner);
            if (description != null && IsLocalPlayerSim(description)) return true;
            return sNetworkInventoryBarrier.HasApplied(owner);
        }

        private static bool IsNetworkInventoryReadyForReplay(ulong owner, ulong command)
        {
            if (!PlayerModeEnabled || !sNetworkInventoryStarted) return true;
            SimDescription description = FindNetworkSim(owner);
            if (description != null && IsLocalPlayerSim(description)) return true;
            return sNetworkInventoryBarrier.Ready(owner, command);
        }

        private static void PinNetworkInventoryForReplay(ulong owner, ulong command)
        {
            if (!PlayerModeEnabled || MultiplayerSessionFailed || owner == PlayerNetworkBase + (ulong)sPlayerSlot) return;
            try
            {
                if (owner <= PlayerNetworkBase || owner > PlayerNetworkBase + 2) throw new InvalidOperationException("B0 inventory owner is invalid");
                if (!sNetworkInventoryStarted) throw new InvalidOperationException("inventory synchronization is not active when B0 arrives");
                sNetworkInventoryBarrier.Pin(owner, command);
            }
            catch (Exception error) { FailMultiplayerSession("INVENTORY_COMMAND_BASELINE", error.GetType().Name + ": " + error.Message); }
        }

        private static void ReleaseNetworkInventoryReplay(ulong owner, ulong command)
        { sNetworkInventoryBarrier.Release(owner, command); }

        private static bool TryAnnounceNetworkInventory(ulong owner)
        {
            if (!sNetworkInventoryHasFingerprint || sNetworkInventoryPublishedGeneration == 0) return false;
            if (!PublishShared(InventorySnapshotAnnouncement, owner, sNetworkInventoryPublishedGeneration, sNetworkInventoryLastChecksum))
            { sNetworkInventoryAnnouncementPending = true; return false; }
            sNetworkInventoryAnnouncementPending = false;
            sNetworkInventoryLastAnnounce = sNetworkInventoryPumps; return true;
        }

        private static void PruneTransmittedInventoryCommands()
        {
            foreach (InventorySourceCommand command in sNetworkInventoryBarrier.Sources())
            {
                WireAction action = FindWireAction(command.Owner, command.Command);
                InteractionInstance item;
                if (WireCommandReadyToStart(command.Command) || (action != null && (action.Terminal == 3 || action.Terminal == 4)) ||
                    (action != null && action.Terminal == 2 && !sSentChats.ContainsKey(command.Command)) ||
                    (sWireLocalActions.TryGetValue(command.Command, out item) && item.Cancelled))
                    sNetworkInventoryBarrier.ReleaseSource(command.Owner, command.Command);
            }
        }

        private static bool HasUnsentInventoryCommand(ulong owner, ulong except)
        {
            PruneTransmittedInventoryCommands();
            foreach (InventorySourceCommand command in sNetworkInventoryBarrier.Sources())
                if (command.Owner == owner && command.Command != except) return true;
            return false;
        }

        private static bool CanSendNetworkInventoryCommand(ulong owner, ulong command)
        { return !PlayerModeEnabled || (sNetworkInventoryStarted && !MultiplayerSessionFailed && sNetworkInventoryBarrier.CanSend(owner, command)); }

        private static bool InventoryCommandWaitCancelled(InteractionInstance item, ulong owner, ulong command, int epoch)
        {
            WireAction action = FindWireAction(owner, command);
            return !sNetworkInventoryStarted || !sNetworkWorldReady || MultiplayerSessionFailed || sNetworkInventoryEpoch != epoch ||
                item == null || item.Cancelled || (action != null && (action.Terminal == 3 || action.Terminal == 4));
        }

        private static bool PrepareNetworkInventoryCommandAtStart(InteractionInstance item, ulong owner, ulong command, Sim actor)
        {
            if (!PlayerModeEnabled) return true;
            if (actor == null || actor.SimDescription == null || !IsLocalPlayerSim(actor.SimDescription) ||
                NetworkSimId(actor.SimDescription) != owner || item == null || WireInteractionSourceId(item) != command) return true;
            int epoch = sNetworkInventoryEpoch, yields = 0;
            DateTime deadline = DateTime.UtcNow.AddSeconds(30);
            bool acquired = false;
            try
            {
                while (!sNetworkInventoryBarrier.CanSend(owner, command))
                {
                    if (InventoryCommandWaitCancelled(item, owner, command, epoch)) return false;
                    if (DateTime.UtcNow >= deadline || ++yields >= 1000000)
                        throw new InvalidOperationException("inventory pre-command baseline preparation timed out sim=" + owner + " id=" + command);
                    if (!sPlayerLibraryCreated || actor.Inventory == null || HasUnsentInventoryCommand(owner, command) ||
                        !sNetworkInventoryBarrier.TryAcquirePublication(owner, command)) { Simulator.Sleep(0); continue; }
                    acquired = true;
                    try
                    {
                        // This task alone suppresses helper/package RNG. Other
                        // Sims keep their own random decision streams on yields.
                        using (SuppressInteractionRandomForCurrentTask())
                        {
                            ObserveNetworkInventoryOwner(actor);
                            ulong fingerprint = FingerprintNetworkInventory(actor.Inventory);
                            if (!sNetworkInventoryHasFingerprint || fingerprint != sNetworkInventoryFingerprint)
                                PublishNetworkInventory(actor, fingerprint);
                            if (InventoryCommandWaitCancelled(item, owner, command, epoch)) return false;
                            if (sNetworkInventoryHasFingerprint && sNetworkInventoryFingerprint == fingerprint && TryAnnounceNetworkInventory(owner))
                                sNetworkInventoryBarrier.Prepared(owner, command, sNetworkInventoryPublishedGeneration);
                        }
                    }
                    finally { sNetworkInventoryBarrier.ReleasePublication(owner, command); acquired = false; }
                    if (!sNetworkInventoryBarrier.CanSend(owner, command)) Simulator.Sleep(0);
                }
                // CallChat needs to run its picker before serialization. Freeze
                // periodic snapshots until that deferred B0 has been sent too.
                if (ShouldDeferWireCommandCapture(item)) return true;
                while (!WireCommandReadyToStart(command))
                {
                    if (InventoryCommandWaitCancelled(item, owner, command, epoch))
                    { sNetworkInventoryBarrier.ReleaseSource(owner, command); return false; }
                    // Once sent, the server can legitimately defer a command until
                    // the previous group's replicas have drained. It sends a
                    // commitment or a terminal rejection when that wait ends.
                    if (!sWireTransmitted.ContainsKey(command) &&
                        (DateTime.UtcNow >= deadline || ++yields >= 1000000))
                        throw new InvalidOperationException("inventory pre-command B0 transmission timed out sim=" + owner + " id=" + command);
                    Simulator.Sleep(0);
                }
                sNetworkInventoryBarrier.ReleaseSource(owner, command); return true;
            }
            catch (Exception error)
            {
                sNetworkInventoryBarrier.ReleaseSource(owner, command);
                FailMultiplayerSession("INVENTORY_COMMAND_PREPARE", error.GetType().Name + ": " + error.Message); return false;
            }
            finally { if (acquired) sNetworkInventoryBarrier.ReleasePublication(owner, command); }
        }

        private static void DestroyStagedInventory(Inventory inventory, List<InventoryReplicaItem> items, Inventory live)
        {
            try
            {
                if (items != null)
                    foreach (InventoryReplicaItem item in items)
                        if (item.Object != null && !item.Object.HasBeenDestroyed && (live == null || !IsInNetworkInventory(item.Object, live)))
                        { if (inventory.Contains(item.Object)) inventory.TryToRemove(item.Object, false); item.Object.Destroy(); }
            }
            finally { DisposeStagedInventory(inventory, live); }
        }

        private static void DisposeStagedInventory(Inventory stage, Inventory live)
        {
            try { stage.Dispose(); }
            finally
            {
                // EA ImportContent and Dispose -> DestroyItems both clear the OWNER's UI stack list.
                // The temporary inventory borrowed the Sim as owner. Rebuild the display from the
                // actual surviving stacks after cleanup, including when import deferred or rolled back.
                if (live != null && live.Owner != null && !live.Owner.HasBeenDestroyed && live.Owner.InventoryComp != null)
                {
                    InventoryModel model = live.Owner.InventoryComp.InventoryUIModel;
                    if (model != null && model.Inventory == live)
                    {
                        model.ClearInvalidItemStacks();
                        foreach (uint stack in live.InventoryItems.Keys)
                            model.StackModifiedCallback(stack, InventoryEvent.kStackCreated, null);
                        model.StackModifiedCallback(0, InventoryEvent.kInvalidEvent, null);
                        Log("inventory UI restored owner=" + live.Owner.ObjectId + " stacks=" + live.InventoryItems.Count +
                            " visible=" + model.InventoryItems.Count);
                    }
                }
            }
        }

        private static void ApplyNetworkInventory(PendingInventorySnapshot pending, Sim actor)
        {
            string deferReason = NetworkInventoryCommitDeferReason(actor);
            if (deferReason != null)
            {
                if (pending.LastDeferReason != deferReason || sNetworkInventoryPumps - pending.LastDeferPump >= 100)
                {
                    pending.LastDeferReason = deferReason; pending.LastDeferPump = sNetworkInventoryPumps;
                    Log("inventory snapshot deferred sim=" + pending.Owner + " generation=" + pending.Generation + " reason=" + deferReason);
                }
                return;
            }
            string payload = ReadInteractionPayloadFile(NetworkInventoryPath(pending.Owner, pending.Generation, ".wire"));
            if (WireHash(payload) != pending.Checksum) throw new InvalidOperationException("inventory manifest checksum mismatch");
            InventoryManifest manifest = DecodeInventoryManifest(payload, pending.Owner, pending.Generation);
            // An item keeps its origin across gifts/transfers. Never create a
            // second live copy while the prior owner's state/action still holds
            // that identity in a different registered inventory.
            foreach (InventoryReplicaItem item in manifest.Items)
            {
                InventoryObjectIdentity known;
                if (!sNetworkInventoryObjects.TryGetValue(InventoryIdentityKey(item.OriginOwner, item.Token), out known) ||
                    known.Object == null || known.Object.HasBeenDestroyed || IsInNetworkInventory(known.Object, actor.Inventory)) continue;
                foreach (SimDescription description in sPlayerSims.Values)
                    if (description != null && description.CreatedSim != null && description.CreatedSim != actor &&
                        IsInNetworkInventory(known.Object, description.CreatedSim.Inventory))
                    {
                        if (++pending.OwnershipDeferrals > 250)
                            throw new InvalidOperationException("inventory transfer ownership did not converge for item " + item.OriginOwner + ":" + item.Token);
                        return;
                    }
            }
            pending.OwnershipDeferrals = 0;
            string source = NetworkInventoryPath(pending.Owner, pending.Generation, ".package");
            if (NativeFileFingerprint(source) != manifest.PackageFingerprint) throw new InvalidOperationException("inventory package checksum/size mismatch");
            string libraryName = "TS3MP_INV_" + sPlayerSessionName + "_" + pending.Owner + "_" + pending.Generation + ".package";
            string libraryPath = sPlayerLibrary + "\\" + libraryName;
            if (!NativeCopyFile(source, libraryPath) || NativeFileFingerprint(libraryPath) != manifest.PackageFingerprint)
                throw new InvalidOperationException("inventory local package copy verification failed");
            if (!CanCommitNetworkInventory(actor)) return;
            ulong contentId = 0, storedInventory = 0;
            Inventory stage = new Inventory(actor, manifest.Capacity);
            InventoryEnvelope imported = new InventoryEnvelope { Inventory = stage };
            try
            {
                sApplyingNetworkInventory = true;
                contentId = DownloadContent.ImportHouseholdContentsFromExportBin(libraryName);
                if (contentId == 0) throw new InvalidOperationException("native inventory package import failed");
                InventoryOnlyRoot root = new InventoryOnlyRoot();
                if (!DownloadContent.ImportHouseholdContents(root, contentId) || root.InventoryId == 0)
                    throw new InvalidOperationException("native inventory package root is invalid");
                storedInventory = root.InventoryId;
                if (!DownloadContent.ImportInventory(storedInventory, imported) || !imported.Imported)
                    throw new InvalidOperationException("native inventory object import failed");
                if (imported.Items.Count != manifest.Items.Count) throw new InvalidOperationException("inventory manifest/resource count mismatch");
                for (int i = 0; i < manifest.Items.Count; ++i)
                {
                    InventoryReplicaItem expected = manifest.Items[i], actual = imported.Items[i];
                    if (actual.OriginOwner != expected.OriginOwner || actual.Token != expected.Token || actual.ParentOwner != expected.ParentOwner ||
                        actual.ParentToken != expected.ParentToken || actual.Type != expected.Type || actual.TableIndex != expected.TableIndex || actual.Stack != expected.Stack || actual.Hidden != expected.Hidden)
                        throw new InvalidOperationException("inventory manifest/resource identity mismatch");
                    expected.Object = actual.Object;
                }
                if (!CanCommitNetworkInventory(actor)) return;
                string reason;
                if (!CommitInventoryReplica(new GameInventoryTransaction(actor), manifest, out reason))
                { if (reason != null) throw new InvalidOperationException(reason); return; }
                foreach (InventoryReplicaItem item in manifest.Items)
                    RememberNetworkInventoryObject(item.OriginOwner, item.Token, item.Object);
                sNetworkInventoryBarrier.Applied(manifest.Owner, manifest.Generation);
                Log("inventory snapshot applied sim=" + manifest.Owner + " generation=" + manifest.Generation + " items=" + manifest.Items.Count + " ea-persisted-state=True");
            }
            finally
            {
                try { DestroyStagedInventory(stage, imported.Items, actor.Inventory); }
                finally
                {
                    if (storedInventory != 0) DownloadContent.DeleteInventory(storedInventory);
                    if (contentId != 0) DownloadContent.DeleteHouseholdContents(contentId);
                    sApplyingNetworkInventory = false;
                }
            }
        }

        private static void PollNetworkInventory()
        {
            if (!sNetworkInventoryStarted && PlayerModeEnabled && !MultiplayerSessionFailed) StartNetworkInventory();
            if (!sNetworkInventoryStarted || MultiplayerSessionFailed) return;
            try
            {
                using (SuppressInteractionRandomForCurrentTask())
                {
                ++sNetworkInventoryPumps;
                SimDescription description;
                if (sPlayerSims.TryGetValue(sPlayerSlot, out description) && description != null && description.CreatedSim != null && sPlayerLibraryCreated && PlayerRecoveryApplied)
                {
                    Sim owner = description.CreatedSim;
                    ObserveNetworkInventoryOwner(owner);
                    bool sourceFrozen = HasUnsentInventoryCommand(NetworkSimId(description), 0);
                    if (!sourceFrozen && !sNetworkInventoryBarrier.IsPublishing(NetworkSimId(description)) &&
                        (sNetworkInventoryDirty || !sNetworkInventoryHasFingerprint || sNetworkInventoryPumps - sNetworkInventoryLastScan >= InventoryFingerprintPumps) &&
                        (sNetworkInventoryLastPublishAttempt == 0 || sNetworkInventoryPumps - sNetworkInventoryLastPublishAttempt >= InventoryPublishPumps))
                    {
                        ulong ownerId = NetworkSimId(description);
                        if (!sNetworkInventoryBarrier.TryAcquirePublication(ownerId, 0)) return;
                        try
                        {
                        sNetworkInventoryLastScan = sNetworkInventoryPumps;
                        ulong fingerprint = FingerprintNetworkInventory(owner.Inventory);
                        if (!sNetworkInventoryHasFingerprint || fingerprint != sNetworkInventoryFingerprint)
                        { sNetworkInventoryLastPublishAttempt = sNetworkInventoryPumps; PublishNetworkInventory(owner, fingerprint); }
                        else sNetworkInventoryDirty = false;
                        }
                        finally { sNetworkInventoryBarrier.ReleasePublication(ownerId, 0); }
                    }
                    if (!sNetworkInventoryBarrier.IsPublishing(NetworkSimId(description)) && sNetworkInventoryHasFingerprint &&
                        (sNetworkInventoryAnnouncementPending || (!PlayerNetworkTransportEnabled &&
                            sNetworkInventoryPumps - sNetworkInventoryLastAnnounce >= InventoryAnnouncePumps)))
                    {
                        TryAnnounceNetworkInventory(NetworkSimId(description));
                    }
                }
                List<PendingInventorySnapshot> pending = sNetworkInventoryBarrier.SelectAll();
                foreach (PendingInventorySnapshot snapshot in pending)
                {
                    if (MultiplayerSessionFailed) return;
                    SimDescription peer = FindNetworkSim(snapshot.Owner);
                    if (peer != null && peer.CreatedSim != null && !IsLocalPlayerSim(peer)) ApplyNetworkInventory(snapshot, peer.CreatedSim);
                }
                }
            }
            catch (Exception error) { FailMultiplayerSession("INVENTORY_SYNC", error.GetType().Name + ": " + error.Message); }
        }

        private static bool TryGetNetworkInventoryIdentity(IGameObject value, out ulong owner, out ulong token)
        {
            owner = token = 0;
            if (!PlayerModeEnabled || value == null || value.HasBeenDestroyed) return false;
            CarOwnable driveCar = value as CarOwnable;
            if (driveCar != null && sDriveCars.ContainsValue(driveCar)) return false;
            InventoryObjectIdentity known;
            if (sNetworkInventoryLocalObjects.TryGetValue(value.ObjectId.Value, out known) && Object.ReferenceEquals(known.Object, value))
            { owner = known.Owner; token = known.Token; return true; }
            Inventory inventory = Inventory.ParentInventory(value); Sim sim = null;
            for (int depth = 0; inventory != null && depth < 16; ++depth)
            {
                sim = inventory.Owner as Sim; if (sim != null) break;
                inventory = inventory.Owner == null ? null : Inventory.ParentInventory(inventory.Owner);
            }
            if (sim == null || sim.SimDescription == null || !IsLocalPlayerSim(sim.SimDescription)) return false;
            owner = NetworkSimId(sim.SimDescription); token = NewNetworkInventoryToken(value);
            RememberNetworkInventoryObject(owner, token, value);
            sNetworkInventoryDirty = true; return true;
        }

        private static IGameObject FindNetworkInventoryObject(ulong owner, ulong token, string expectedType)
        {
            InventoryObjectIdentity known;
            if (!sNetworkInventoryObjects.TryGetValue(InventoryIdentityKey(owner, token), out known) || known.Object == null || known.Object.HasBeenDestroyed) return null;
            if (WireTypeId(known.Object.GetType()) != expectedType) throw new InvalidOperationException("inventory logical item type mismatch");
            return known.Object;
        }
    }
}
