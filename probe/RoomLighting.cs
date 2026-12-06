using System;
using System.Collections.Generic;
using Sims3.Gameplay.Abstracts;
using Sims3.Gameplay.Core;
#if NATIVE_BUILD_TRACE
using Sims3.Gameplay;
using Sims3.SimIFace;
#endif

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        // Compare manual changes only on the active Sim's lot. Revisit the
        // canonical setting on entry, since the game may unload distant lots.
        private const uint LampAuto = 0xffffffc9, LampOff = 0xffffffca, LampOn = 0xffffffcb;
        private sealed class RoomLamp
        {
            public ulong Id, Lot;
            public uint Setting;
            public bool Applied, WaitingLogged;
        }
        private static readonly Dictionary<ulong, RoomLamp> sRoomLamps = new Dictionary<ulong, RoomLamp>();
        private static readonly Dictionary<ulong, uint> sObservedLamps = new Dictionary<ulong, uint>();
        private static LightGameObject[] sLotLamps;
        private static Lot sLampLot;
        private static DateTime sNextLampCheck;
        private static readonly List<ulong> sReplicatedVisibilityLots = new List<ulong>();
#if NATIVE_BUILD_TRACE
        private static readonly Dictionary<ulong, bool> sRevealedFoundationSlabs = new Dictionary<ulong, bool>();
#endif

        private static void ResetRoomLighting()
        {
            sRoomLamps.Clear(); sObservedLamps.Clear(); sLampLot = null; sLotLamps = null; sNextLampCheck = DateTime.MinValue;
            sReplicatedVisibilityLots.Clear();
#if NATIVE_BUILD_TRACE
            sRevealedFoundationSlabs.Clear();
#endif
        }

        private static void QueueReplicatedLotVisibility(ulong lot)
        {
            if (lot != 0 && !sReplicatedVisibilityLots.Contains(lot)) sReplicatedVisibilityLots.Add(lot);
        }

#if NATIVE_BUILD_TRACE
        private static void RevealReplicatedFoundationSlab(ulong lotId, int level)
        {
            if (level != 1 || !GameStates.IsLiveState || sRevealedFoundationSlabs.ContainsKey(lotId)) return;
            Lot cameraLot = LotManager.GetLotAtPoint(CameraController.GetTarget());
            if (cameraLot == null || cameraLot.LotId != lotId) return;
            LotDisplayLevelInfo before = World.LotGetDisplayLevelInfo(lotId);
            if (before.mCurrent != 0 || before.mMax < level || before.mMaxAvailableLevel < level) return;

            // Stock foundation placement raises the displayed floor to the new slab.
            World.LotSetDisplayLevel(lotId, level);
            LotDisplayLevelInfo after = World.LotGetDisplayLevelInfo(lotId);
            if (after.mCurrent == level) sRevealedFoundationSlabs[lotId] = true;
            Log("construction foundation slab display lot=" + lotId +
                " current=" + before.mCurrent + "/" + after.mCurrent + " requested=" + level);
        }
#endif

        private static void FlushReplicatedLotVisibility()
        {
#if NATIVE_BUILD_TRACE
            try { PollReplicatedBasementView(); }
            catch (Exception error) { Log("construction basement view refresh failed " + error.Message); }
            try { PollReplicatedBasementVisits(); }
            catch (Exception error) { Log("construction basement visitor access failed " + error.Message); }
#endif
            foreach (ulong id in sReplicatedVisibilityLots)
            {
                try
                {
                    Lot lot = LotManager.GetLot(id);
                    if (lot == null || lot.IsWorldLot) continue;
                    lot.UpdateVisibility();
#if NATIVE_BUILD_TRACE
                    Sims3.SimIFace.LotDisplayLevelInfo display = Sims3.SimIFace.World.LotGetDisplayLevelInfo(id);
                    Log("construction visibility refreshed lot=" + id + " displayed=" + display.mCurrent +
                        " range=" + display.mMin + "/" + display.mMax);
#endif
                }
                catch (Exception error) { Log("construction visibility refresh failed lot=" + id + " " + error.Message); }
            }
            sReplicatedVisibilityLots.Clear();
        }

        private static void InvalidateRoomLampCache(ulong lot)
        {
            if (sLampLot == null || sLampLot.LotId != lot) return;
            sLotLamps = null;
            sNextLampCheck = DateTime.MinValue;
        }

        private static void ReceiveRoomLamp(uint type, ulong sim, ulong id, ulong lot)
        {
            int slot = sim == PlayerNetworkBase + 1 ? 1 : sim == PlayerNetworkBase + 2 ? 2 : 0;
            if (slot == 0 || (!sRoomLamps.ContainsKey(id) && sRoomLamps.Count >= 512)) return;
            RoomLamp saved = new RoomLamp { Id = id, Lot = lot, Setting = type };
            sRoomLamps[id] = saved;
            LightGameObject lamp = FindNetworkObject(id) as LightGameObject;
            ApplyRoomLamp(lamp, saved);
        }

        private static uint LampSetting(LightGameObject lamp)
        { return !lamp.CurrentlyBeingControlled() ? LampAuto : lamp.IsLightOn() ? LampOn : LampOff; }

        private static void ApplyRoomLamp(LightGameObject lamp, RoomLamp saved)
        {
            if (lamp == null || lamp.HasBeenDestroyed || lamp.LotCurrent == null ||
                lamp.LotCurrent.LotId != saved.Lot || NetworkObjectId(lamp) != saved.Id) return;
            saved.Applied = false;
            try
            {
                uint actual = LampSetting(lamp);
                if (actual != saved.Setting && !lamp.InteractionsDisabled)
                {
                    if (saved.Setting == LampAuto) lamp.SetAutoLights(LightGameObject.LightsToChange.ThisLight);
                    else lamp.SwitchLight(saved.Setting == LampOn, true);
                    actual = LampSetting(lamp);
                }
                if (actual == saved.Setting)
                {
                    saved.Applied = true;
                    if (lamp.LotCurrent == sLampLot) sObservedLamps[saved.Id] = actual;
                    Log("room lamp applied id=" + saved.Id + " lot=" + saved.Lot +
                        " requested=" + saved.Setting + " observed=" + actual);
                }
                else if (!saved.WaitingLogged)
                {
                    saved.WaitingLogged = true;
                    Log("room lamp waiting id=" + saved.Id + " lot=" + saved.Lot +
                        " requested=" + saved.Setting + " observed=" + actual);
                }
            }
            catch (Exception error)
            {
                if (!saved.WaitingLogged)
                {
                    saved.WaitingLogged = true;
                    Log("room lamp waiting id=" + saved.Id + " lot=" + saved.Lot + " " + error.Message);
                }
            }
        }

        private static void PollRoomLighting()
        {
            if (!PlayerNetworkTransportEnabled || !PlayerBootstrapComplete || DateTime.UtcNow < sNextLampCheck) return;
            sNextLampCheck = DateTime.UtcNow.AddSeconds(1);
            Sims3.Gameplay.Actors.Sim actor = Sims3.Gameplay.Actors.Sim.ActiveActor;
            Lot lot = actor == null ? null : actor.LotCurrent;
            if (lot == null || lot.IsWorldLot || !sRecoveryReadySent) return;
            if (lot != sLampLot)
            {
                sLampLot = lot;
                sLotLamps = null;
                sObservedLamps.Clear();
            }
            if (sLotLamps == null)
            {
                sLotLamps = lot.GetObjects<LightGameObject>();
                var listed = new Dictionary<ulong, bool>();
                foreach (LightGameObject lamp in sLotLamps)
                {
                    if (lamp == null || lamp.HasBeenDestroyed || lamp.LotCurrent != lot) continue;
                    ulong id = NetworkObjectId(lamp);
                    listed[id] = true;
                }
                foreach (ulong id in new List<ulong>(sObservedLamps.Keys))
                    if (!listed.ContainsKey(id)) sObservedLamps.Remove(id);
            }
            foreach (LightGameObject lamp in sLotLamps)
            {
                if (lamp == null || lamp.HasBeenDestroyed || lamp.LotCurrent != lot) continue;
                ulong id = NetworkObjectId(lamp);
                uint previous;
                bool observed = sObservedLamps.TryGetValue(id, out previous);
                RoomLamp saved;
                if (sRoomLamps.TryGetValue(id, out saved) && (!saved.Applied || !observed))
                {
                    ApplyRoomLamp(lamp, saved);
                    continue;
                }
                uint current = LampSetting(lamp);
                if (!observed) sObservedLamps[id] = current;
                else if (current != previous && PublishShared(current, PlayerNetworkBase + (ulong)sPlayerSlot, id, lot.LotId))
                    sObservedLamps[id] = current;
            }
        }
    }
}
