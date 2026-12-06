using System;
using System.Collections.Generic;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Core;
using Sims3.SimIFace;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const uint PlayerDisconnected = 0xffffffad;
        private static readonly Dictionary<int, bool> sDisconnectedPlayerSlots = new Dictionary<int, bool>();

        private static void StartPlayerPresence() { sDisconnectedPlayerSlots.Clear(); }
        private static void StopPlayerPresence() { sDisconnectedPlayerSlots.Clear(); }
        private static bool IsPlayerDisconnected(int slot) { return sDisconnectedPlayerSlots.ContainsKey(slot); }
        private static bool IsPlayerDisconnected(ulong sim)
        { return sim > PlayerNetworkBase && sim <= PlayerNetworkBase + 8 && IsPlayerDisconnected((int)(sim - PlayerNetworkBase)); }

        // Called on the simulator thread, only for relay-origin control frames.
        // A departed slot remains terminal until a new world/session is started.
        private static void ReceivePlayerDisconnect(ulong sim)
        {
            if (!PlayerModeEnabled || MultiplayerSessionFailed || sim <= PlayerNetworkBase || sim > PlayerNetworkBase + 8) return;
            int slot = (int)(sim - PlayerNetworkBase);
            if (IsPlayerDisconnected(slot)) return;
            if (slot == sPlayerSlot) { FailMultiplayerSession("PRESENCE_OWN_DISCONNECT", "O servidor removeu esta instancia da sessao multiplayer."); return; }
            sDisconnectedPlayerSlots[slot] = true;
            ForgetBuyPresence(sim);
            sRecoveryExpectedPeers[slot] = false;
            sPendingPlayerImports.Remove(slot);
            try
            {
                // End shared actions before destroying any actor they reference.
                foreach (WireAction action in new List<WireAction>(sWireActions.Values))
                {
                    if (action.Sim != sim && !action.Participants.Contains(sim)) continue;
                    if (action.ServerFinalized) continue;
                    if (action.Terminal != 4) action.Terminal = 3;
                    StopWireGroup(action, action.Terminal);
                }
                DiscardStoppedWireReplays(sim);
                SimDescription description;
                Household household;
                sPlayerSims.TryGetValue(slot, out description);
                sPlayerHouseholds.TryGetValue(slot, out household);
                if (household == null && description != null) household = description.Household;
                string name = household == null ? "<no household>" : household.Name;
                if (household != null && household.AllSimDescriptions != null)
                    foreach (SimDescription member in household.AllSimDescriptions)
                        if (member != description) throw new InvalidOperationException("departed player household contains another Sim");

                // Remove the whitelist first. The dead-world sweep can finish
                // any orphaned native actor if its regular Dispose path fails.
                sPlayerSims.Remove(slot); sPlayerHouseholds.Remove(slot); sPlayerLots.Remove(slot);
                sPlayerPlaced.Remove(slot); sPlayerArrivalEffects.Remove(slot);
                sPlayerSpawnPositions.Remove(slot); sPlayerSpawnForwards.Remove(slot);
                InvalidatePlayerState(sim);
                Sim actor = description == null ? null : description.CreatedSim;
                if (description != null) description.Dispose();
                if (actor != null && !actor.HasBeenDestroyed) actor.Destroy();
                if (description != null && (description.IsValidDescription || description.Household != null ||
                    (description.CreatedSim != null && !description.CreatedSim.HasBeenDestroyed)))
                    throw new InvalidOperationException("departed Sim description was not fully disposed");
                if (actor != null && !actor.HasBeenDestroyed) throw new InvalidOperationException("departed Sim actor survived destruction");
                if (household != null)
                {
                    if (!household.HasBeenDestroyed) household.Destroy();
                    if (Household.sHouseholdList != null && Household.sHouseholdList.Contains(household)) household.Dispose();
                    if (Household.sHouseholdList != null && Household.sHouseholdList.Contains(household))
                        throw new InvalidOperationException("departed household survived disposal");
                }
                ReleaseImportedPlayerContent(slot);
                Log("player disconnected slot=" + slot + " sim=" + sim + " name=" + name + " actor/description/household=disposed");
            }
            catch (Exception error) { FailMultiplayerSession("PRESENCE_REMOVE", error.GetType().Name + ": " + error.Message); }
        }
    }
}
