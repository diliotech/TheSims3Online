using System;
using System.Collections.Generic;
using System.Globalization;
using Sims3.Gameplay;
using Sims3.Gameplay.Objects.Vehicles;
using Sims3.Gameplay.UI;
using Sims3.Metadata;
using Sims3.SimIFace;
using Sims3.SimIFace.CAS;
using Sims3.SimIFace.CustomContent;
using Sims3.UI;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private static CarOwnable CreateManualDriveCar(ulong driver, ulong action)
        {
            // The session directory's final component is the shared room UUID,
            // unlike each player's private cache path. A full action ID changes
            // on each actual spawn and is identical on the replaying client.
            string key = sPlayerSessionName + ":" + driver.ToString(CultureInfo.InvariantCulture) +
                ":" + action.ToString(CultureInfo.InvariantCulture);
            ulong appearance = WireHash(key);
            ulong room = WireHash(sPlayerSessionName);
            ulong slot = driver - PlayerNetworkBase;
            string selected = ((room + slot) & 1UL) == 0 ? "CarNormal1" : "CarSedan";
            CarOwnable car = CreateManualDriveCarModel(selected);
            string actual = selected;
            if (car == null && selected != "CarSedan")
            {
                actual = "CarSedan";
                car = CreateManualDriveCarModel(actual);
            }
            if (car == null) throw new InvalidOperationException("manual drive car resource unavailable");
            Log("manual drive appearance driver=" + driver + " action=" + action +
                " room=" + sPlayerSessionName + " selector=" + appearance +
                " slot=" + slot + " selected=" + selected + " actual=" + actual +
                " fallback=" + (selected != actual) + " passengers=" + car.GetPassengerSlots().Length);
            return car;
        }

        private static CarOwnable CreateManualDriveCarModel(string name)
        {
            CarOwnable car = null;
            try
            {
                car = GlobalFunctions.CreateObjectOutOfWorld(name) as CarOwnable;
                if (car != null && car.GetPassengerSlots() != null && car.GetPassengerSlots().Length > 0)
                    return car;
            }
            catch (Exception error)
            { Log("manual drive model unavailable name=" + name + " reason=" + error.GetType().Name); }
            if (car != null && !car.HasBeenDestroyed) car.Destroy();
            return null;
        }

        private static void TryApplyManualDriveCatalogPreset(CarOwnable car, ulong driver, ulong action)
        {
            if (car == null || car.HasBeenDestroyed) return;
            try
            {
                BuildBuyModel model = Sims3.Gameplay.UI.Responder.Instance.BuildBuyModel;
                if (model == null) { Log("manual drive preset fallback no-build-buy-model"); return; }
                uint[] ids = model.GetObjectPresetIdList(car.ObjectId);
                ThumbnailKey thumbnail = model.GetObjectProductThumbnailKey(car.ObjectId, ThumbnailSize.Large);
                if (ids == null || ids.Length == 0 ||
                    thumbnail.mDescKey == ResourceKey.kInvalidResourceKey)
                { Log("manual drive preset fallback no-catalog car=" + car.ObjectId); return; }
                ResourceKey productKey = model.GetObjectProductKey(car.ObjectId);
                List<uint> catalog = new List<uint>();
                for (int i = 0; i < ids.Length; ++i)
                    if (!ObjectDesigner.IsUserDesignPreset((uint)i) &&
                        UIUtils.GetCustomContentTypeFromKeyAndPresetIndex(productKey, (uint)i) !=
                            ResourceKeyContentCategory.kLocalUserCreated)
                        catalog.Add(ids[i]);
                if (catalog.Count == 0)
                { Log("manual drive preset fallback no-EA-presets car=" + car.ObjectId); return; }
                catalog.Sort();
                ulong selector = WireHash(sPlayerSessionName + ":preset:" +
                    driver.ToString(CultureInfo.InvariantCulture) + ":" +
                    action.ToString(CultureInfo.InvariantCulture));
                uint presetId = catalog[(int)(selector % (ulong)catalog.Count)];
                thumbnail.mDescKey.GroupId = (thumbnail.mDescKey.GroupId & 0xff000000) | (presetId & 0xffffff);
                string preset = model.GetPresetString(thumbnail.mDescKey);
                if (String.IsNullOrEmpty(preset))
                { Log("manual drive preset fallback empty preset=" + presetId); return; }
                object parsed = SimBuilder.GetPresetEntryFromPresetString(preset);
                if (!(parsed is KeyValuePair<string, Dictionary<string, Complate>>))
                { Log("manual drive preset fallback unparsable preset=" + presetId); return; }
                KeyValuePair<string, Dictionary<string, Complate>> entry =
                    (KeyValuePair<string, Dictionary<string, Complate>>)parsed;
                if (entry.Value == null || entry.Value.Count == 0)
                { Log("manual drive preset fallback no-material preset=" + presetId); return; }
                CompositorUtil.ApplyPreset(entry);
                SortedList<string, Complate> patterns = new SortedList<string, Complate>();
                foreach (KeyValuePair<string, Complate> part in entry.Value)
                    patterns.Add(part.Key, part.Value);
                Complate primary;
                if (!patterns.TryGetValue(entry.Key, out primary))
                { Log("manual drive preset fallback no-primary preset=" + presetId); return; }
                SortedList<string, bool> stencils = new SortedList<string, bool>();
                foreach (Complate.Variable variable in primary.Variables)
                    if (variable.Type == Complate.Variable.Types.Bool)
                    {
                        string name = variable.Name.ToLowerInvariant();
                        if (name.StartsWith("stencil ") && name.EndsWith(" enabled"))
                            stencils.Add(variable.Name, Boolean.Parse(variable.Value));
                    }
                using (DesignModeSwap swap = new DesignModeSwap())
                {
                    if (!swap.SetSourceObject(car.ObjectId))
                    { Log("manual drive preset fallback no-source preset=" + presetId); return; }
                    swap.ClearOldCompositors();
                    Complate.SetupDesignSwap(swap, patterns,
                        SimBuilder.GetPresetStringFromPresetEntry(entry), true, stencils);
                    swap.ApplyToObject();
                }
                ObjectDesigner.SetPresetInfo(car.ObjectId, preset);
                Log("manual drive catalog preset driver=" + driver + " action=" + action +
                    " car=" + car.ObjectId + " preset=" + presetId + " catalogCount=" + catalog.Count);
            }
            catch (Exception error)
            {
                Log("manual drive catalog preset fallback driver=" + driver + " action=" + action +
                    " reason=" + error.GetType().Name + " " + error.Message);
            }
        }
    }
}
