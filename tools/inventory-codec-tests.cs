using System;
using System.Collections.Generic;
using Sims3.Gameplay;
using Sims3.Gameplay.Interfaces;

// This executable uses the production InventoryWireCodec.cs unchanged, plus
// the production WireWriter/Reader extracted by test-network-inventory.js.
// No TS3 assembly, native game function, save or live process is loaded.
namespace Sims3.Gameplay.Interfaces { public interface IGameObject { } }
namespace Sims3.Gameplay
{
    public enum InventoryEvent { kInvalidEvent, kStackCreated }
    public class InventoryOwner
    {
        public ulong ObjectId = 1;
        public bool HasBeenDestroyed;
        public InventoryComponent InventoryComp = new InventoryComponent();
    }
    public class InventoryComponent { public InventoryModel InventoryUIModel; }
    public class InventoryModel
    {
        public Inventory Inventory;
        public readonly List<uint> InventoryItems = new List<uint>();
        public int Invalidations;
        public void ClearInvalidItemStacks() { InventoryItems.Clear(); }
        public void StackModifiedCallback(uint stack, InventoryEvent kind, IGameObject obj)
        {
            if (kind == InventoryEvent.kInvalidEvent) ++Invalidations;
            else if (!Inventory.Hidden[stack]) InventoryItems.Add(stack);
        }
    }
    public class Inventory
    {
        // Models the 1.67 AddInternal purge branch for an unselected/NPC Sim.
        public int mMaxInventoryCapacity = 3;
        public bool Npc, Purged, RejectStack;
        public readonly Dictionary<IGameObject, uint> Items = new Dictionary<IGameObject, uint>();
        public readonly Dictionary<uint, bool> Hidden = new Dictionary<uint, bool>();
        public Dictionary<uint, bool> InventoryItems { get { return Hidden; } }
        public InventoryOwner Owner;
        // EA Dispose -> DestroyItems clears the shared owner's UI model, even on an empty stage.
        public void Dispose() { Owner.InventoryComp.InventoryUIModel.ClearInvalidItemStacks(); }
        public static Inventory ParentInventory(IGameObject obj) { return null; }
        public bool TryToRemove(IGameObject obj, bool destroy) { return Items.Remove(obj); }
        public bool Contains(IGameObject obj) { return Items.ContainsKey(obj); }
        public bool CanAdd(IGameObject obj) { return !Contains(obj) && Items.Count < mMaxInventoryCapacity; }
        public bool CanAddToStack(IGameObject obj, uint id) { return !RejectStack && Items.ContainsValue(id) && CanAdd(obj); }
        private uint AddInternal(IGameObject obj, uint stack, bool testPurge)
        {
            if (stack == 0) stack = (uint)Items.Count + 100;
            if (Npc && testPurge) Purged = true;
            else Items.Add(obj, stack);
            return stack;
        }
        public void SetStackHidden(uint id, bool hidden) { Hidden[id] = hidden; }
    }
}

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const ulong PlayerNetworkBase = 0x5453335000000000UL;
        private sealed class FakeItem : Sims3.Gameplay.Interfaces.IGameObject { public string Name; }
        private static int sAssertions;
        private static bool InventoryHasInUseItems(Inventory value) { return false; }
        private static void Log(string message) { }
        private static void Check(bool value, string message)
        { ++sAssertions; if (!value) throw new Exception("ASSERT: " + message); }
        private static void Reject(Action action, string message)
        { bool rejected = false; try { action(); } catch (InvalidOperationException) { rejected = true; } Check(rejected, message); }

        private static InventoryReplicaItem Item(ulong token, uint stack, int index)
        {
            return new InventoryReplicaItem { OriginOwner = PlayerNetworkBase + 1, Token = token, Stack = stack,
                Type = "Sims3GameplayObjects|Test.InventoryObject", TableIndex = index, Object = new FakeItem { Name = token.ToString() } };
        }
        private static InventoryManifest Manifest(params InventoryReplicaItem[] items)
        {
            InventoryManifest manifest = new InventoryManifest { Owner = PlayerNetworkBase + 2, Generation = 8,
                Capacity = 100, StateHash = 123, PackageFingerprint = "14:1234567890abcdef" };
            manifest.Items.AddRange(items); return manifest;
        }

        private sealed class FakeTransaction : IInventoryReplicaTransaction
        {
            public readonly List<InventoryReplicaItem> Current = new List<InventoryReplicaItem>();
            public readonly List<InventoryReplicaItem> Destroyed = new List<InventoryReplicaItem>();
            public bool Ready = true;
            public int RemoveCalls, AddCalls, FailRemoveAt = -1, FailAddAt = -1, ThrowAfterAddAt = -1;
            public int Changes;
            private int mCapacity = 30; private uint mNextStack = 1000;
            public bool CanCommit { get { return Ready; } }
            public int Capacity { get { return mCapacity; } set { ++Changes; mCapacity = value; } }
            public List<InventoryReplicaItem> Capture() { return new List<InventoryReplicaItem>(Current); }
            public bool Contains(InventoryReplicaItem item)
            { foreach (InventoryReplicaItem existing in Current) if (Object.ReferenceEquals(existing.Object, item.Object)) return true; return false; }
            public bool Remove(InventoryReplicaItem item)
            {
                ++RemoveCalls; if (RemoveCalls == FailRemoveAt) return false;
                for (int i = 0; i < Current.Count; ++i)
                    if (Object.ReferenceEquals(Current[i].Object, item.Object)) { Current.RemoveAt(i); ++Changes; return true; }
                return false;
            }
            public bool Add(InventoryReplicaItem item, Dictionary<uint, uint> stacks)
            {
                ++AddCalls; if (AddCalls == FailAddAt) return false;
                uint stack; if (!stacks.TryGetValue(item.Stack, out stack)) { stack = ++mNextStack; stacks.Add(item.Stack, stack); }
                Current.Add(new InventoryReplicaItem { OriginOwner = item.OriginOwner, Token = item.Token,
                    ParentOwner = item.ParentOwner, ParentToken = item.ParentToken, Object = item.Object,
                    Type = item.Type, Stack = stack, Hidden = item.Hidden, TableIndex = item.TableIndex });
                ++Changes;
                if (AddCalls == ThrowAfterAddAt) throw new InvalidOperationException("EA callback threw after insertion");
                return true;
            }
            public void Destroy(InventoryReplicaItem item) { Destroyed.Add(item); }
        }

        public static int Main()
        {
            Inventory avatar = new Inventory { Npc = true };
            Dictionary<uint, uint> restoredStacks = new Dictionary<uint, uint>();
            InventoryReplicaItem fish = Item(30, 8, 0), secondFish = Item(31, 8, 1), otherFish = Item(32, 9, 2);
            fish.Hidden = secondFish.Hidden = true;
            Check(AddNetworkInventoryItem(avatar, fish, restoredStacks) && avatar.Contains(fish.Object) && !avatar.Purged,
                "explicit-stack restore keeps a purgeable item on an NPC avatar or the owner before selection");
            avatar.RejectStack = true;
            Reject(delegate { AddNetworkInventoryItem(avatar, secondFish, restoredStacks); }, "native stack compatibility still required");
            avatar.RejectStack = false;
            Check(AddNetworkInventoryItem(avatar, secondFish, restoredStacks) && avatar.Items[secondFish.Object] == avatar.Items[fish.Object],
                "additional purgeable item survives on the same stack");
            Check(AddNetworkInventoryItem(avatar, otherFish, restoredStacks) && avatar.Items[otherFish.Object] != avatar.Items[fish.Object] &&
                avatar.Hidden[avatar.Items[fish.Object]] && !avatar.Hidden[avatar.Items[otherFish.Object]], "distinct stacks retain visibility");
            Reject(delegate { AddNetworkInventoryItem(avatar, Item(33, 11, 3), restoredStacks); }, "new stacks still obey native capacity");
            InventoryOwner simOwner = new InventoryOwner();
            Inventory backpack = new Inventory { Owner = simOwner }, stage = new Inventory { Owner = simOwner };
            InventoryModel model = simOwner.InventoryComp.InventoryUIModel = new InventoryModel { Inventory = backpack };
            backpack.Hidden.Add(3, true); backpack.Hidden.Add(4, false); backpack.Hidden.Add(5, false);
            DisposeStagedInventory(stage, backpack);
            Check(model.InventoryItems.Count == 2 && model.InventoryItems.Contains(4) && model.InventoryItems.Contains(5),
                "disposing a stage restores book and fish to the real UI alongside the hidden phone stack");
            DisposeStagedInventory(stage, backpack);
            Check(model.InventoryItems.Count == 2 && model.Invalidations == 2, "retry restores the UI once without duplicate icons");
            backpack.Hidden.Clear(); backpack.Hidden.Add(9, true);
            DisposeStagedInventory(stage, backpack);
            Check(model.InventoryItems.Count == 0 && model.Invalidations == 3, "hidden-only surviving inventory clears stale icons too");
            InventoryReplicaItem box = Item(10, 5, 2), child = Item(11, 6, 3);
            child.ParentOwner = box.OriginOwner; child.ParentToken = box.Token; child.Hidden = true;
            InventoryManifest manifest = Manifest(box, child);
            string encoded = EncodeInventoryManifest(manifest);
            InventoryManifest decoded = DecodeInventoryManifest(encoded, manifest.Owner, manifest.Generation);
            Check(decoded.Items.Count == 2 && decoded.Items[1].ParentToken == 10 && decoded.Items[1].Hidden, "nested state roundtrip");
            Check(decoded.Items[0].OriginOwner != decoded.Owner && decoded.Items[0].OriginOwner == box.OriginOwner, "transfer preserves origin identity");
            Check(EncodeInventoryManifest(decoded) == encoded, "canonical manifest roundtrip");
            Reject(delegate { DecodeInventoryManifest(encoded + "0:", manifest.Owner, manifest.Generation); }, "trailing data rejected");
            Reject(delegate { DecodeInventoryManifest(encoded, manifest.Owner, 9); }, "announcement generation must match");
            Reject(delegate { DecodeInventoryManifest(encoded, PlayerNetworkBase + 1, manifest.Generation); }, "announcement owner must match");
            Reject(delegate { DecodeInventoryManifest(encoded.Substring(0, encoded.Length - 1), manifest.Owner, manifest.Generation); }, "truncated wire rejected");
            InventoryManifest bad = Manifest(Item(10, 5, 2), Item(10, 5, 3));
            Reject(delegate { EncodeInventoryManifest(bad); }, "same origin/token duplicate rejected");
            bad.Items[1].OriginOwner = PlayerNetworkBase + 2;
            Check(DecodeInventoryManifest(EncodeInventoryManifest(bad), bad.Owner, bad.Generation).Items.Count == 2, "same token under distinct origins accepted");
            bad.Items[1].TableIndex = bad.Items[0].TableIndex;
            Reject(delegate { EncodeInventoryManifest(bad); }, "remap table duplicates rejected");
            bad = Manifest(Item(10, 5, 2)); bad.Items[0].ParentOwner = PlayerNetworkBase + 1; bad.Items[0].ParentToken = 99;
            Reject(delegate { EncodeInventoryManifest(bad); }, "missing parent rejected");
            bad.Items[0].ParentToken = 10;
            Reject(delegate { EncodeInventoryManifest(bad); }, "parent cycle rejected");
            bad = Manifest(Item(10, 5, 2), Item(11, 5, 3)); bad.Items[1].Hidden = true;
            Reject(delegate { EncodeInventoryManifest(bad); }, "inconsistent stack flags rejected");
            bad = Manifest(Item(10, 5, 2)); bad.PackageFingerprint = "268435457:1234567890abcdef";
            Reject(delegate { EncodeInventoryManifest(bad); }, "oversize native package rejected");
            bad.PackageFingerprint = "14:1234567890abcdeF";
            Reject(delegate { EncodeInventoryManifest(bad); }, "noncanonical native hash rejected");
            bad.PackageFingerprint = "0:1234567890abcdef";
            Reject(delegate { EncodeInventoryManifest(bad); }, "empty native package rejected");
            bad = Manifest(Item(10, 5, 2)); bad.Items[0].Type = "non-ASCII-\u00e1";
            Reject(delegate { EncodeInventoryManifest(bad); }, "non-ASCII type rejected by actual wire writer");

            InventoryReplicaItem old1 = Item(1, 9, 0), old2 = Item(2, 9, 1);
            FakeTransaction transaction = new FakeTransaction(); transaction.Current.Add(old1); transaction.Current.Add(old2);
            string reason;
            Check(CommitInventoryReplica(transaction, manifest, out reason), "complete staged replacement succeeds");
            Check(transaction.Current.Count == 1 && transaction.Contains(box) && !transaction.Contains(child), "only staged roots installed");
            Check(transaction.Destroyed.Count == 2 && transaction.Capacity == 100 && reason == null, "old objects destroyed only after success");

            transaction = new FakeTransaction(); transaction.Current.Add(old1); transaction.Current.Add(old2); transaction.Ready = false;
            Check(!CommitInventoryReplica(transaction, manifest, out reason) && reason == null && transaction.Changes == 0, "active interaction defers without mutation");

            transaction = new FakeTransaction(); transaction.Current.Add(old1); transaction.Current.Add(old2); transaction.FailRemoveAt = 2;
            Check(!CommitInventoryReplica(transaction, manifest, out reason), "partial detachment failure rolls back");
            Check(transaction.Current.Count == 2 && transaction.Contains(old1) && transaction.Contains(old2) && transaction.Capacity == 30 && transaction.Destroyed.Count == 0, "rollback restores old inventory and capacity");
            Check(transaction.Current[0].Stack == transaction.Current[1].Stack, "rollback merges removed item into surviving original stack");

            transaction = new FakeTransaction(); transaction.Current.Add(old1); transaction.Current.Add(old2); transaction.FailAddAt = 2;
            InventoryManifest replacement = Manifest(Item(20, 7, 4), Item(21, 7, 5));
            Check(!CommitInventoryReplica(transaction, replacement, out reason), "partial staged add failure rolls back");
            Check(transaction.Current.Count == 2 && transaction.Contains(old1) && transaction.Contains(old2) && transaction.Destroyed.Count == 0, "failed replacement destroys no previous item");
            Check(reason.Contains("rollback restored"), "rollback result reports restoration");

            transaction = new FakeTransaction(); transaction.Current.Add(old1); transaction.ThrowAfterAddAt = 1;
            Check(!CommitInventoryReplica(transaction, replacement, out reason), "callback exception after insert rolls back");
            Check(transaction.Current.Count == 1 && transaction.Contains(old1) && !transaction.Contains(replacement.Items[0]) && transaction.Destroyed.Count == 0, "partially inserted item is detached before restoration");

            transaction = new FakeTransaction(); transaction.Current.Add(old1);
            Check(CommitInventoryReplica(transaction, Manifest(), out reason) && transaction.Current.Count == 0 && transaction.Destroyed.Count == 1, "empty snapshot removes inventory items");

            ulong owner = PlayerNetworkBase + 1, peer = PlayerNetworkBase + 2;
            InventoryCommandBarrier barrier = new InventoryCommandBarrier();
            Reject(delegate { barrier.Pin(owner, 100); }, "B0 without preceding A3 is a protocol failure");
            barrier.Announce(owner, 1, 111); barrier.Pin(owner, 100);
            barrier.Announce(owner, 2, 222); // Item was consumed after B0 100.
            Check(barrier.Select(owner).Generation == 1, "post-consumption A3 cannot replace the B0 baseline");
            Check(!barrier.Ready(owner, 100), "B0 waits until its exact baseline is imported");
            Reject(delegate { barrier.Applied(owner, 2); }, "applying a later generation across a pin is rejected");
            barrier.Applied(owner, 1);
            Check(barrier.Ready(owner, 100) && barrier.Select(owner) == null, "post-consumption snapshot remains blocked until command admission");
            barrier.Release(owner, 100);
            Check(barrier.Select(owner).Generation == 2, "post-consumption snapshot becomes eligible after admission");
            barrier.Applied(owner, 2);
            Check(barrier.Select(owner) == null && !barrier.Ready(owner, 100), "completed baseline pin leaves no replay gate");

            barrier = new InventoryCommandBarrier();
            barrier.Announce(owner, 10, 110); barrier.Pin(owner, 100);
            barrier.Announce(owner, 20, 220); barrier.Pin(owner, 200);
            barrier.Announce(owner, 30, 330);
            Check(barrier.Select(owner).Generation == 10, "two pending B0s retain the first revision");
            barrier.Applied(owner, 10);
            Check(barrier.Ready(owner, 100) && !barrier.Ready(owner, 200), "second command cannot leapfrog first pin");
            barrier.Release(owner, 100);
            Check(barrier.Select(owner).Generation == 20, "second command retains its own earlier revision despite newer A3");
            barrier.Applied(owner, 20); barrier.Release(owner, 200);
            Check(barrier.Select(owner).Generation == 30, "latest state waits behind both commands");

            barrier = new InventoryCommandBarrier();
            barrier.Announce(owner, 1, 1); barrier.Pin(owner, 10); barrier.Pin(owner, 20); barrier.Applied(owner, 1);
            Check(barrier.Ready(owner, 10) && !barrier.Ready(owner, 20), "same-revision commands preserve FIFO admission");
            barrier.Release(owner, 10);
            Check(barrier.Ready(owner, 20), "releasing same-revision head admits next command without another import");
            barrier.Pin(owner, 20); barrier.Release(owner, 20); barrier.Release(owner, 20);
            Check(barrier.Select(owner) == null, "duplicate pin/release operations are idempotent");

            barrier = new InventoryCommandBarrier();
            barrier.Announce(owner, 1, 1); barrier.Pin(owner, 10);
            barrier.Announce(owner, 2, 2); barrier.Pin(owner, 20);
            barrier.Announce(owner, 3, 3); barrier.Release(owner, 10); // Hard cancel head before admission.
            Check(barrier.Select(owner).Generation == 2, "canceling first B0 releases its obsolete baseline");
            barrier.Release(owner, 20);
            Check(barrier.Select(owner).Generation == 3, "canceling remaining B0 permits latest inventory state");
            barrier.Announce(peer, 7, 77); barrier.Pin(peer, 70);
            Check(barrier.SelectAll().Count == 2, "another owner progresses independently");
            Reject(delegate { barrier.Announce(peer, 7, 78); }, "conflicting checksums on a pinned generation are rejected");

            barrier = new InventoryCommandBarrier(); barrier.Announce(owner, 1, 1);
            for (ulong command = 1; command <= 128; ++command) barrier.Pin(owner, command);
            Reject(delegate { barrier.Pin(owner, 129); }, "replay pin backpressure is bounded");
            barrier.Release(owner, 64); barrier.Pin(owner, 129);
            Check(barrier.HasPin(owner, 129), "cancel releases replay queue capacity");
            barrier.Clear();
            Reject(delegate { barrier.Pin(owner, 1); }, "world reset removes stale baseline state");

            barrier = new InventoryCommandBarrier();
            Check(!barrier.CanSend(owner, 10), "queued UI capture cannot send B0 before source start preparation");
            Check(barrier.TryAcquirePublication(owner, 10) && !barrier.TryAcquirePublication(owner, 0), "cooperative publication mutex excludes a yielding second exporter");
            barrier.Prepared(owner, 10, 1);
            Check(!barrier.CanSend(owner, 10), "B0 cannot send while its baseline publication task still holds mutex");
            barrier.ReleasePublication(owner, 10);
            Check(barrier.CanSend(owner, 10), "B0 send opens after A3 baseline preparation completes");
            Check(!barrier.TryAcquirePublication(owner, 0) && !barrier.TryAcquirePublication(owner, 20), "unsent B0 freezes periodic and later-command snapshots");
            Reject(delegate { barrier.Prepared(owner, 10, 2); }, "backpressure cannot silently change prepared baseline");
            barrier.ReleaseSource(owner, 10);
            Check(!barrier.CanSend(owner, 10) && barrier.TryAcquirePublication(owner, 0), "transmission/cancel releases source barrier and periodic publication");
            barrier.ReleasePublication(owner, 0);
            for (ulong command = 1; command <= 64; ++command) barrier.Prepared(owner, command, 1);
            Reject(delegate { barrier.Prepared(owner, 65, 1); }, "source preparation backpressure is bounded");
            barrier.ReleaseSource(owner, 1); barrier.Prepared(owner, 65, 1);
            Check(barrier.CanSend(owner, 65), "source cancellation releases preparation capacity");
            Console.WriteLine("Inventory production codec/transaction: " + sAssertions + " assertions passed; no game assemblies loaded.");
            return 0;
        }
    }
}
