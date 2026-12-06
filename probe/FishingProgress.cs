using System;
using System.Globalization;
using System.Reflection;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Skills;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private static Fishing ExistingFishingSkill(SimDescription sim)
        {
            return sim == null || sim.SkillManager == null ? null : sim.SkillManager.GetSkill<Fishing>(SkillNames.Fishing);
        }

        private static readonly FieldInfo FishingCatchCountField = typeof(Fishing).GetField("mNumberFishCaught",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        private static string FishingCatchCount(Fishing skill)
        {
            return skill == null || FishingCatchCountField == null ? "unknown" :
                Convert.ToString(FishingCatchCountField.GetValue(skill), CultureInfo.InvariantCulture);
        }

        private static unsafe string FishingProgress(SimDescription sim)
        {
            Fishing skill = ExistingFishingSkill(sim);
            if (skill == null || skill.SkillLevel < 0 || skill.SkillLevel > 10) return null;
            float points = skill.SkillPoints;
            uint bits = *(uint*)&points;
            if (bits > 0x7f7fffffU) return null;
            return skill.SkillLevel.ToString(CultureInfo.InvariantCulture) + ":" + bits.ToString(CultureInfo.InvariantCulture);
        }

        private static unsafe void ApplyFishingProgress(SimDescription sim, string expected, string desired)
        {
            if (FishingProgress(sim) != expected || String.IsNullOrEmpty(expected) || desired == expected) return;
            string level = expected.Substring(0, expected.IndexOf(':') + 1);
            uint bits;
            if (!desired.StartsWith(level, StringComparison.Ordinal) ||
                !UInt32.TryParse(desired.Substring(level.Length), NumberStyles.None, CultureInfo.InvariantCulture, out bits) ||
                bits > 0x7f7fffffU) return;
            Fishing skill = ExistingFishingSkill(sim);
            float previous = skill.SkillPoints;
            string catches = FishingCatchCount(skill);
            // EA's persistence imports this field directly. Adding points would replay level and award callbacks.
            skill.SkillPoints = *(float*)&bits;
            Log("fishing xp reconciled sim=" + NetworkSimId(sim) + " level=" + skill.SkillLevel + " before=" +
                previous.ToString("R", CultureInfo.InvariantCulture) + " after=" + skill.SkillPoints.ToString("R", CultureInfo.InvariantCulture) +
                " catchesBefore=" + catches + " catchesAfter=" + FishingCatchCount(skill));
        }
    }
}
