using System;
using System.Collections.Generic;
using Sims3.Gameplay;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.PetSystems;
using Sims3.Gameplay.Roles;
using Sims3.Gameplay.Services;
using Sims3.Gameplay.Situations;
using Sims3.Gameplay.Seasons;
using Sims3.Gameplay.ActorSystems;
using Sims3.Gameplay.Objects.Vehicles;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;
using Sims3.UI;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const int DeadWorldDescriptionBatch = 16;
        private const int DeadWorldActorBatch = 8;
        private const int DeadWorldHouseholdBatch = 4;
        private static readonly List<SimDescription> sDeadWorldDescriptions = new List<SimDescription>();
        private static readonly List<Sim> sDeadWorldActors = new List<Sim>();
        private static readonly List<Household> sDeadWorldHouseholds = new List<Household>();
        private static readonly Dictionary<string, int> sDeadWorldErrors = new Dictionary<string, int>();
        private static readonly Dictionary<string, bool> sDeadWorldStoppedComponents = new Dictionary<string, bool>();
        private static readonly List<Service> sDeadWorldServices = new List<Service>();
        private static readonly List<SimDescription> sDeadWorldServiceDescriptions = new List<SimDescription>();
        private static readonly List<Role> sDeadWorldRoles = new List<Role>();
        private static int sDeadWorldServiceIndex;
        private static int sDeadWorldRoleIndex;
        private static int sDeadWorldServicesStopped;
        private static int sDeadWorldServicePoolDescriptionsRemoved;
        private static SimDescription sDeadWorldOwner;
        private static bool sDeadWorldCycleActive;
        private static bool sDeadWorldHasRemainders = true;
        private static int sDeadWorldDescriptionIndex;
        private static int sDeadWorldActorIndex;
        private static int sDeadWorldHouseholdIndex;
        private static int sDeadWorldCycle;
        private static int sDeadWorldDescriptionsRemoved;
        private static int sDeadWorldActorsRemoved;
        private static int sDeadWorldHouseholdsRemoved;
        private static bool sBaselinePreparationMode;
        private static bool sBaselinePreparationReady;

        private static unsafe void StartBaselinePreparation()
        {
            sBaselinePreparationMode = false;
            sBaselinePreparationReady = false;
            if (!PlayerConfigurationReady || *(uint*)(sBufferPtr + 12292) != 2) return;
            uint products = (uint)GameUtils.GetProductFlags();
            if (products != (uint)ProductVersion.BaseGame)
            {
                Log("baseline preparation refused nativeProductFlags=" + products);
                StyledNotification.Show(new StyledNotification.Format(ModText("Base.ActiveExpansions"), StyledNotification.NotificationStyle.kGameMessageNegative));
                return;
            }
            sBaselinePreparationMode = true;
            Log("baseline preparation ready nativeProductFlags=" + products + "; select a temporary household in Live mode");
            StyledNotification.Show(new StyledNotification.Format(ModText("Base.Ready"), StyledNotification.NotificationStyle.kGameMessagePositive));
        }

        private static void StopBaselinePreparation()
        {
            sBaselinePreparationMode = false;
            sBaselinePreparationReady = false;
        }

        private static bool DeadWorldSweepPending
        { get { return sDeadWorldCycleActive || sDeadWorldHasRemainders ||
            sDeadWorldServiceIndex < sDeadWorldServices.Count || sDeadWorldRoleIndex < sDeadWorldRoles.Count; } }

        private static void ResetDeadWorldSweep()
        {
            sDeadWorldDescriptions.Clear();
            sDeadWorldActors.Clear();
            sDeadWorldHouseholds.Clear();
            sDeadWorldErrors.Clear();
            sDeadWorldStoppedComponents.Clear();
            sDeadWorldServices.Clear();
            sDeadWorldServiceDescriptions.Clear();
            sDeadWorldRoles.Clear();
            sDeadWorldServiceIndex = sDeadWorldRoleIndex = 0;
            sDeadWorldServicesStopped = sDeadWorldServicePoolDescriptionsRemoved = 0;
            sDeadWorldOwner = null;
            sDeadWorldCycleActive = false;
            sDeadWorldHasRemainders = true;
            sDeadWorldDescriptionIndex = sDeadWorldActorIndex = sDeadWorldHouseholdIndex = 0;
            sDeadWorldCycle = 0;
            sDeadWorldDescriptionsRemoved = sDeadWorldActorsRemoved = sDeadWorldHouseholdsRemoved = 0;
        }

        private static bool DeadWorldCanSweep()
        {
            if (sBaselinePreparationMode)
            {
                Sim selected = PlumbBob.SelectedActor;
                return GameStates.IsLiveState && selected != null && !selected.HasBeenDestroyed &&
                    selected.SimDescription != null && selected.SimDescription.IsValidDescription &&
                    selected.SimDescription.Household != null;
            }
            if (MultiplayerSessionFailed || !PlayerModeEnabled || !sPlayerSelected || sPlayerTaskQueued) return false;
            SimDescription own;
            return sPlayerSims.TryGetValue(sPlayerSlot, out own) && own != null && own.IsValidDescription &&
                own.CreatedSim != null && !own.CreatedSim.HasBeenDestroyed;
        }

        private static bool DeadWorldPlayerMarker(Household household)
        {
            if (household == null) return false;
            string marker = household.BioText;
            if (PlayerNetworkTransportEnabled) return marker == PlayerMarker(1) || marker == PlayerMarker(2);
            return marker == "TS3MP/v1:host" || marker == "TS3MP/v1:guest";
        }

        private static bool DeadWorldKeepDescription(SimDescription description)
        {
            if (description == null) return false;
            if (sBaselinePreparationMode)
            {
                Sim selected = PlumbBob.SelectedActor;
                return selected != null && selected.SimDescription != null &&
                    description.Household == selected.SimDescription.Household;
            }
            foreach (SimDescription player in sPlayerSims.Values)
                if (description == player) return true;
            // No adoption, baby, pet or NPC added to a player's household inherits
            // this exemption. Import is protected by sPlayerTaskQueued until the
            // description has entered sPlayerSims.
            return false;
        }

        private static bool DeadWorldKeepHousehold(Household household)
        {
            if (household == null) return false;
            if (sBaselinePreparationMode)
            {
                Sim selected = PlumbBob.SelectedActor;
                return selected != null && selected.SimDescription != null && selected.SimDescription.Household == household;
            }
            if (DeadWorldPlayerMarker(household)) return true;
            foreach (SimDescription player in sPlayerSims.Values)
                if (player != null && player.Household == household) return true;
            return false;
        }

        private static List<Household> DeadWorldAllHouseholds()
        {
            return Household.sHouseholdList == null ? new List<Household>() : new List<Household>(Household.sHouseholdList);
        }

        private static bool DeadWorldTechnicalHousehold(Household household)
        {
            // Some managers keep direct references to their special households.
            // Retain only these empty technical containers, never their residents.
            return household != null && !DeadWorldKeepHousehold(household) && household.IsSpecialHousehold &&
                (household.AllSimDescriptions == null || household.AllSimDescriptions.Count == 0);
        }

        private delegate void DeadWorldShutdownAction();

        private static void DeadWorldStopComponent(string name, DeadWorldShutdownAction action)
        {
            if (sDeadWorldStoppedComponents.ContainsKey(name)) return;
            try
            {
                action();
                sDeadWorldStoppedComponents[name] = true;
                Log("dead-world producer stopped component=" + name);
            }
            catch (Exception ex) { DeadWorldError("producer:" + name, 0, ex); }
        }

        private static bool StopDeadWorldPopulation()
        {
            if (!DeadWorldCanSweep()) return false;
            Services.AllowAddNPC = false;
            DeadWorldStopComponent("strays", delegate { StrayPets.Shutdown(); });
            DeadWorldStopComponent("pet-adoption", delegate { PetAdoption.Shutdown(); });
            DeadWorldStopComponent("npc-parties", delegate { NpcParty.PostWorldShutdown(); });
            DeadWorldStopComponent("aliens", delegate { AlienUtils.Shutdown(); });
            DeadWorldStopComponent("holidays", delegate {
                if (HolidayManager.Instance != null) HolidayManager.Instance.ClearCurrentHoliday();
            });
            DeadWorldStopComponent("pet-household-alarms", delegate {
                Household pets = Household.PetHousehold;
                if (pets != null) AlarmManager.Global.OnDispose(pets);
            });
            try
            {
                TrafficManager.Enabled = false;
                if (TrafficManager.Singleton != null)
                {
                    TrafficManager.Shutdown();
                    Log("dead-world producer stopped component=generated-traffic");
                }
            }
            catch (Exception ex) { DeadWorldError("producer:traffic", 0, ex); }

            RoleManager manager = RoleManager.sRoleManager;
            if (manager != null)
            {
                try
                {
                    // Preserve the singleton for engine consumers. Its periodic
                    // role-population task is the producer that must be stopped.
                    if (manager.mRoleTask != ObjectGuid.InvalidObjectGuid)
                    {
                        Simulator.DestroyObject(manager.mRoleTask);
                        manager.mRoleTask = ObjectGuid.InvalidObjectGuid;
                        Log("dead-world producer stopped component=role-task");
                    }
                    if (sDeadWorldRoleIndex >= sDeadWorldRoles.Count)
                    {
                        sDeadWorldRoles.Clear();
                        sDeadWorldRoleIndex = 0;
                        Dictionary<Role, bool> seen = new Dictionary<Role, bool>();
                        if (manager.mRoles != null) foreach (List<Role> roles in manager.mRoles.Values)
                        {
                            if (roles == null) continue;
                            foreach (Role role in roles)
                                if (role != null && !DeadWorldKeepRole(role) && !seen.ContainsKey(role))
                                { seen.Add(role, true); sDeadWorldRoles.Add(role); }
                        }
                    }
                }
                catch (Exception ex) { DeadWorldError("producer:roles", 0, ex); }
            }
            int roleWork = 0;
            while (sDeadWorldRoleIndex < sDeadWorldRoles.Count && roleWork++ < 16)
            {
                if (!DeadWorldCanSweep()) return false;
                Role role = sDeadWorldRoles[sDeadWorldRoleIndex++];
                if (role == null || DeadWorldKeepRole(role)) continue;
                try { role.RemoveSimFromRole(); }
                catch (Exception ex) { DeadWorldError("role", 0, ex); }
            }

            if (sDeadWorldServiceIndex >= sDeadWorldServices.Count)
            {
                sDeadWorldServices.Clear();
                sDeadWorldServiceIndex = 0;
                if (Services.AllServices != null) sDeadWorldServices.AddRange(Services.AllServices);
                // Cancel every producer's alarms before processing its pool in
                // bounded work. AllowAddNPC=false blocks replenishment meanwhile.
                foreach (Service service in sDeadWorldServices)
                {
                    if (service == null) continue;
                    try { AlarmManager.Global.OnDispose(service); }
                    catch (Exception ex) { DeadWorldError("service-alarms", 0, ex); }
                }
            }
            int serviceWork = 0;
            while (sDeadWorldServiceIndex < sDeadWorldServices.Count && serviceWork++ < 2)
            {
                if (!DeadWorldCanSweep()) return false;
                Service service = sDeadWorldServices[sDeadWorldServiceIndex++];
                if (service == null) continue;
                try
                {
                    List<SimDescription> pool = service.Pool == null ? new List<SimDescription>() : new List<SimDescription>(service.Pool);
                    bool protectedPlayer = false;
                    foreach (SimDescription description in pool)
                    {
                        if (DeadWorldKeepDescription(description)) { protectedPlayer = true; continue; }
                        if (description != null && !sDeadWorldServiceDescriptions.Contains(description)) sDeadWorldServiceDescriptions.Add(description);
                    }
                    if (protectedPlayer)
                    {
                        // The mod never puts players in a service pool, but a
                        // corrupted/external mod must not turn this into player
                        // deletion through ClearServicePool/ServiceSituation.Exit.
                        Services.Remove(service);
                        Log("dead-world service detached with protected player type=" + service.GetType().FullName);
                    }
                    else
                    {
                        Service.Destroy(service);
                        // Large pools use the normal 16-description sweep rather
                        // than ClearServicePool's unbounded dispose loop.
                        if (pool.Count <= DeadWorldDescriptionBatch)
                        {
                            service.ClearServicePool();
                            foreach (SimDescription description in pool)
                                if (description != null && !description.IsValidDescription && description.CreatedSim == null)
                                    ++sDeadWorldServicePoolDescriptionsRemoved;
                        }
                        Log("dead-world service stopped type=" + service.GetType().FullName + " pool=" + pool.Count);
                    }
                    if (!Services.AllServices.Contains(service)) ++sDeadWorldServicesStopped;
                }
                catch (Exception ex) { DeadWorldError("service:" + service.GetType().FullName, 0, ex); }
            }
            return sDeadWorldServiceIndex >= sDeadWorldServices.Count && sDeadWorldRoleIndex >= sDeadWorldRoles.Count;
        }

        private static bool DeadWorldKeepRole(Role role)
        {
            // SimInRole's getter dereferences mSim without checking null in this
            // game build. An unassigned role has no player to protect.
            try
            {
                Sim actor = role == null ? null : role.SimInRole;
                return actor != null && DeadWorldKeepDescription(actor.SimDescription);
            }
            catch (NullReferenceException) { return false; }
        }

        private static List<SimDescription> DeadWorldAllDescriptions(List<Household> households, Sim[] actors)
        {
            Dictionary<SimDescription, bool> seen = new Dictionary<SimDescription, bool>();
            List<SimDescription> result = new List<SimDescription>();
            foreach (Household household in households)
            {
                if (household == null || household.AllSimDescriptions == null) continue;
                foreach (SimDescription description in household.AllSimDescriptions)
                    DeadWorldAddDescription(result, seen, description);
            }
            // Includes homeless descriptions held by urnstones. The direct list
            // above also covers previous-traveler and special service families,
            // which EverySimDescription/GetHouseholdsLivingInWorld exclude.
            foreach (SimDescription description in SimDescription.GetSimDescriptionsInWorld())
                DeadWorldAddDescription(result, seen, description);
            foreach (Sim actor in actors)
                if (actor != null) DeadWorldAddDescription(result, seen, actor.SimDescription);
            foreach (SimDescription description in sDeadWorldServiceDescriptions)
                DeadWorldAddDescription(result, seen, description);
            return result;
        }

        private static void DeadWorldAddDescription(List<SimDescription> list, Dictionary<SimDescription, bool> seen, SimDescription description)
        {
            if (description == null || seen.ContainsKey(description)) return;
            seen.Add(description, true);
            list.Add(description);
        }

        private static void BeginDeadWorldCycle()
        {
            sDeadWorldDescriptions.Clear();
            sDeadWorldActors.Clear();
            sDeadWorldHouseholds.Clear();
            sDeadWorldHouseholds.AddRange(DeadWorldAllHouseholds());
            Sim[] actors = Sims3.Gameplay.Queries.GetObjects<Sim>();
            sDeadWorldActors.AddRange(actors);
            sDeadWorldDescriptions.AddRange(DeadWorldAllDescriptions(sDeadWorldHouseholds, actors));
            sDeadWorldDescriptionIndex = sDeadWorldActorIndex = sDeadWorldHouseholdIndex = 0;
            sDeadWorldDescriptionsRemoved = sDeadWorldActorsRemoved = sDeadWorldHouseholdsRemoved = 0;
            sDeadWorldCycleActive = true;
            ++sDeadWorldCycle;
            if (sDeadWorldCycle == 1)
                Log("dead-world cleanup started sims=" + actors.Length + " descriptions=" + sDeadWorldDescriptions.Count +
                    " households=" + sDeadWorldHouseholds.Count + " registeredPlayers=" + sPlayerSims.Count);
        }

        // Execute only from the serialized simulator pump, after selecting the
        // local player. Never invoke from UI callbacks or while import is queued.
        // No save operation is performed here.
        private static void ApplyDeadWorldSweep()
        {
            if (!DeadWorldCanSweep()) return;
            SimDescription owner = sBaselinePreparationMode ? PlumbBob.SelectedActor.SimDescription : sPlayerSims[sPlayerSlot];
            if (sDeadWorldOwner != owner)
            {
                ResetDeadWorldSweep();
                sDeadWorldOwner = owner;
            }
            try
            {
                if (sBaselinePreparationMode)
                {
                    foreach (SimDescription description in owner.Household.AllSimDescriptions)
                        RemoveStartingCareer(description);
                }
                else foreach (SimDescription description in sPlayerSims.Values)
                    RemoveStartingCareer(description);
                if (!StopDeadWorldPopulation()) return;
                if (!sDeadWorldCycleActive) BeginDeadWorldCycle();
                int work = 0;
                while (sDeadWorldDescriptionIndex < sDeadWorldDescriptions.Count && work++ < DeadWorldDescriptionBatch)
                {
                    if (!DeadWorldCanSweep()) return;
                    SimDescription description = sDeadWorldDescriptions[sDeadWorldDescriptionIndex++];
                    if (description == null || DeadWorldKeepDescription(description)) continue;
                    try
                    {
                        bool hadDescription = description.IsValidDescription || description.Household != null;
                        Sim actor = description.CreatedSim;
                        bool hadActor = actor != null && !actor.HasBeenDestroyed;
                        if (!hadDescription && !hadActor) continue;
                        // The game's Dispose removes the description from its
                        // family, destroys CreatedSim, clears aging/pregnancy and
                        // relationships, and ends its service/assigned role.
                        description.Dispose();
                        if (!description.IsValidDescription && description.Household == null)
                            sDeadWorldDescriptionsRemoved += hadDescription ? 1 : 0;
                        if (hadActor && (description.CreatedSim == null || actor.HasBeenDestroyed)) ++sDeadWorldActorsRemoved;
                    }
                    catch (Exception ex) { DeadWorldError("description", description.SimDescriptionId, ex); }
                }
                if (sDeadWorldDescriptionIndex < sDeadWorldDescriptions.Count) return;

                work = 0;
                while (sDeadWorldActorIndex < sDeadWorldActors.Count && work++ < DeadWorldActorBatch)
                {
                    if (!DeadWorldCanSweep()) return;
                    Sim actor = sDeadWorldActors[sDeadWorldActorIndex++];
                    if (actor == null || actor.HasBeenDestroyed || DeadWorldKeepDescription(actor.SimDescription)) continue;
                    ulong id = actor.ObjectId.Value;
                    try
                    {
                        // Covers instantiated Sims absent from any household,
                        // including broken/orphan actors with no description.
                        if (actor.SimDescription != null) actor.Destroy();
                        else
                        {
                            ObjectGuid objectId = actor.ObjectId;
                            World.RemoveObjectFromObjectManager(objectId);
                            Simulator.DestroyObject(objectId);
                        }
                        ++sDeadWorldActorsRemoved;
                    }
                    catch (Exception ex) { DeadWorldError("actor", id, ex); }
                }
                if (sDeadWorldActorIndex < sDeadWorldActors.Count) return;

                work = 0;
                while (sDeadWorldHouseholdIndex < sDeadWorldHouseholds.Count && work++ < DeadWorldHouseholdBatch)
                {
                    if (!DeadWorldCanSweep()) return;
                    Household household = sDeadWorldHouseholds[sDeadWorldHouseholdIndex++];
                    if (household == null || DeadWorldKeepHousehold(household) || DeadWorldTechnicalHousehold(household)) continue;
                    try
                    {
                        // Never let Household.DisposeEachMember perform an
                        // unbounded or unchecked deletion. All members must have
                        // passed the per-description whitelist first.
                        if (household.AllSimDescriptions != null && household.AllSimDescriptions.Count != 0) continue;
                        bool existed = Household.sHouseholdList != null && Household.sHouseholdList.Contains(household);
                        if (!household.HasBeenDestroyed) household.Destroy();
                        // Empty transient/special families can outlive their
                        // native proxy; Dispose detaches their persist group and
                        // removes the entry from sHouseholdList/its home lot.
                        if (DeadWorldCanSweep() && !DeadWorldKeepHousehold(household) && Household.sHouseholdList != null &&
                            Household.sHouseholdList.Contains(household) &&
                            (household.AllSimDescriptions == null || household.AllSimDescriptions.Count == 0)) household.Dispose();
                        if (existed && (Household.sHouseholdList == null || !Household.sHouseholdList.Contains(household)))
                            ++sDeadWorldHouseholdsRemoved;
                    }
                    catch (Exception ex) { DeadWorldError("household", household.HouseholdId, ex); }
                }

                if (sDeadWorldDescriptionIndex < sDeadWorldDescriptions.Count || sDeadWorldActorIndex < sDeadWorldActors.Count ||
                    sDeadWorldHouseholdIndex < sDeadWorldHouseholds.Count) return;
                VerifyDeadWorldInvariant();
                sDeadWorldCycleActive = false;
                sDeadWorldDescriptions.Clear();
                sDeadWorldActors.Clear();
                sDeadWorldHouseholds.Clear();
                if (!sDeadWorldHasRemainders) sDeadWorldServiceDescriptions.Clear();
            }
            catch (Exception ex) { DeadWorldError("sweep", 0, ex); sDeadWorldHasRemainders = true; }
        }

        private static void VerifyDeadWorldInvariant()
        {
            Sim[] actors = Sims3.Gameplay.Queries.GetObjects<Sim>();
            List<Household> households = DeadWorldAllHouseholds();
            List<SimDescription> descriptions = DeadWorldAllDescriptions(households, actors);
            int sims = 0, playerSims = 0, families = 0, playerFamilies = 0, technicalFamilies = 0,
                validDescriptions = 0, nonPlayerDescriptions = 0, missingPlayers = 0;
            foreach (Sim actor in actors)
            {
                if (actor == null || actor.HasBeenDestroyed) continue;
                ++sims;
                if (DeadWorldKeepDescription(actor.SimDescription)) ++playerSims;
            }
            foreach (Household household in households)
            {
                if (household == null) continue;
                ++families;
                if (DeadWorldKeepHousehold(household)) ++playerFamilies;
                else if (DeadWorldTechnicalHousehold(household)) ++technicalFamilies;
            }
            foreach (SimDescription description in descriptions)
            {
                if (description == null || !description.IsValidDescription) continue;
                ++validDescriptions;
                if (!DeadWorldKeepDescription(description)) ++nonPlayerDescriptions;
            }
            if (sBaselinePreparationMode)
            {
                Sim selected = PlumbBob.SelectedActor;
                if (selected == null || selected.HasBeenDestroyed || selected.SimDescription == null ||
                    !selected.SimDescription.IsValidDescription) ++missingPlayers;
            }
            else foreach (SimDescription player in sPlayerSims.Values)
                if (player == null || !player.IsValidDescription || player.CreatedSim == null || player.CreatedSim.HasBeenDestroyed) ++missingPlayers;
            int allowedPlayers = sBaselinePreparationMode ? playerSims : sPlayerSims.Count;
            sDeadWorldHasRemainders = sims != playerSims || families != playerFamilies + technicalFamilies ||
                nonPlayerDescriptions != 0 || missingPlayers != 0 || playerSims > allowedPlayers ||
                (!sBaselinePreparationMode && sPlayerSims.Count > 2);
            if (sBaselinePreparationMode && !sDeadWorldHasRemainders && !sBaselinePreparationReady)
            {
                sBaselinePreparationReady = true;
                Log("baseline preparation cleanup complete; save as a new game, then close normally");
                StyledNotification.Show(new StyledNotification.Format(ModText("Base.Cleaned"), StyledNotification.NotificationStyle.kGameMessagePositive));
            }
            if (sDeadWorldCycle == 1 || sDeadWorldDescriptionsRemoved != 0 || sDeadWorldActorsRemoved != 0 ||
                sDeadWorldHouseholdsRemoved != 0 || sDeadWorldHasRemainders || sDeadWorldCycle % 20 == 0)
                Log("dead-world sweep cycle=" + sDeadWorldCycle + " removedSims=" + sDeadWorldActorsRemoved +
                    " removedDescriptions=" + sDeadWorldDescriptionsRemoved + " removedHouseholds=" + sDeadWorldHouseholdsRemoved +
                    " servicesStopped=" + sDeadWorldServicesStopped + " servicePoolDescriptionsRemoved=" + sDeadWorldServicePoolDescriptionsRemoved +
                    " simsRemaining=" + sims + " playerSims=" + playerSims + " nonPlayerSims=" + (sims - playerSims) +
                    " householdsRemaining=" + families + " playerHouseholds=" + playerFamilies +
                    " technicalHouseholds=" + technicalFamilies + " nonPlayerHouseholds=" + (families - playerFamilies - technicalFamilies) +
                    " validDescriptions=" + validDescriptions +
                    " nonPlayerDescriptions=" + nonPlayerDescriptions + " registeredPlayers=" + sPlayerSims.Count +
                    " missingPlayers=" + missingPlayers + " invariant=" + !sDeadWorldHasRemainders);
        }

        private static void DeadWorldError(string component, ulong id, Exception error)
        {
            string key = component + ":" + id;
            int count;
            sDeadWorldErrors.TryGetValue(key, out count);
            sDeadWorldErrors[key] = ++count;
            if (count <= 3 || count % 100 == 0)
                Log("dead-world cleanup error component=" + component + " id=" + id + " attempt=" + count +
                    " " + error.GetType().Name + " " + error.Message);
            sDeadWorldHasRemainders = true;
            if (MultiplayerSessionRequested && MultiplayerWorldActive)
                FailMultiplayerSession("DEAD_WORLD_POLICY", component + " id=" + id + ": " + error.GetType().Name + ": " + error.Message);
        }
    }
}
