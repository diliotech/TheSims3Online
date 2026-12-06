using System;
using System.Collections.Generic;
using System.Globalization;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.ActorSystems;
using Sims3.Gameplay.Skills;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        // Read only at READY, local drain, or finalization. Slots share these
        // identifiers even when their local EA object IDs and clocks differ.
        private static void ObservePlayerProfiles(string phase, ulong source, ulong id, ulong order)
        {
            if (!PlayerNetworkTransportEnabled || !PlayerBootstrapComplete || !PlayerRecoveryApplied ||
                MultiplayerSessionFailed) return;
            try
            {
                WireAction action = phase == "ready" ? null : FindWireAction(source, id);
                foreach (KeyValuePair<int, SimDescription> pair in sPlayerSims)
                {
                    SimDescription sim = pair.Value;
                    ulong observed = PlayerNetworkBase + (ulong)pair.Key;
                    if (action != null && action.Sim != observed && !action.Participants.Contains(observed)) continue;
                    if (sim == null || !PlayerStateCanReconcile(sim.CreatedSim) ||
                        sim.SkillManager == null || sim.TraitManager == null || sim.CareerManager == null) continue;
                    List<string> skills = new List<string>(), traits = new List<string>();
                    foreach (Skill skill in sim.SkillManager.List)
                        skills.Add(((ulong)skill.Guid).ToString("X", CultureInfo.InvariantCulture) + ":" +
                            skill.SkillLevel.ToString(CultureInfo.InvariantCulture) + ":" +
                            skill.SkillPoints.ToString("R", CultureInfo.InvariantCulture));
                    foreach (Trait trait in sim.TraitManager.List)
                        traits.Add(((ulong)trait.Guid).ToString("X", CultureInfo.InvariantCulture));
                    skills.Sort(StringComparer.Ordinal);
                    traits.Sort(StringComparer.Ordinal);
                    string career = sim.Occupation == null ? "none" :
                        ((ulong)sim.Occupation.Guid).ToString("X", CultureInfo.InvariantCulture) + ":" +
                        sim.Occupation.CareerLevel.ToString(CultureInfo.InvariantCulture);
                    string prefix = "profile-state session=" + sPlayerSessionName + " reporter=" + sPlayerSlot +
                        " phase=" + phase + " source=" + source + " id=" + id + " order=" + order +
                        " slot=" + pair.Key + " generations=" + PlayerIncarnation(1) + "," + PlayerIncarnation(2);
                    Fishing fishing = ExistingFishingSkill(sim);
                    if (fishing != null) Log("fishing journal session=" + sPlayerSessionName + " reporter=" + sPlayerSlot +
                        " phase=" + phase + " id=" + id + " slot=" + pair.Key + " catches=" + FishingCatchCount(fishing));
                    LogProfileDomain(prefix, "skills", String.Join(",", skills.ToArray()));
                    LogProfileDomain(prefix, "traits", String.Join(",", traits.ToArray()));
                    LogProfileDomain(prefix, "career", career);
                }
            }
            catch (Exception error) { Log("profile-state unavailable reason=" + error.GetType().Name); }
        }

        private static void LogProfileDomain(string prefix, string domain, string values)
        {
            string line = prefix + " domain=" + domain + " hash=" + WireHash(values).ToString("X16", CultureInfo.InvariantCulture);
            // The native ring has a 1,023-character limit. Preserve the digest
            // of every entry even if an unusually large skill list won't fit.
            Log(line + " values=" + (line.Length + 8 + values.Length <= 1023 ? values : "(omitted)"));
        }
    }
}
