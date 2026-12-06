using Sims3.Gameplay.Utilities;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private static string ModText(string key, params object[] arguments)
        {
            return Localization.LocalizeString(false, "TheSims3Online:" + key, arguments);
        }
    }
}
