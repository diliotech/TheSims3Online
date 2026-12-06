using System;
using System.Collections.Generic;
using System.Reflection;
using Sims3.Gameplay;
using Sims3.Gameplay.UI;
using Sims3.SimIFace;
using Sims3.UI;
using Sims3.UI.CAS;
using Sims3.UI.Hud;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private static bool sSessionUiPolicyStarted, sSessionUiPreviousModals;
        private static FieldInfo sSessionPuckInstance, sSessionPuckController, sSessionPuckOptions, sSessionPuckCommon;
        private static FieldInfo sSessionPuckMenuInfo, sSessionQueuedOption, sSessionEditTownEnabled, sSessionSaveDisabled;
        private static bool sSessionPreviousEditTown;
        private static FieldInfo sSessionCASPuckInstance, sSessionCASPuckCommon, sSessionCASBasicsInstance;
        private static readonly List<FieldInfo> sSessionCASPuckButtons = new List<FieldInfo>();
        private static readonly List<FieldInfo> sSessionCASAgeButtons = new List<FieldInfo>();
        private static MethodInfo sSessionCASAgeClickMethod;
        private static object sSessionCASAgeHandlerTarget;
        private static UIEventHandler<UIButtonClickEventArgs> sSessionCASAgeOriginalHandler;
        private static readonly Dictionary<Button, UIEventHandler<UIButtonClickEventArgs>> sSessionCASAgeOriginalClicks =
            new Dictionary<Button, UIEventHandler<UIButtonClickEventArgs>>();
        private static readonly UIEventHandler<UIButtonClickEventArgs> sSessionCASBlockedAgeClick = OnSessionCASBlockedAgeClick;
        private static WindowBase sSessionCASAgeTickScene;
        private static readonly UIEventHandler<UIEventArgs> sSessionCASAgeTick = OnSessionCASAgeTick;
        private static bool sSessionPreviousStoreKnown;
        private static uint sSessionPreviousStore;
        private static MethodInfo sSessionCASTriggerMethod;
        private static WindowBase sSessionCASScene;
        private static object sSessionCASTriggerPuck;
        private static UIEventHandler<UITriggerEventArgs> sSessionCASOriginalTrigger;
        private static readonly UIEventHandler<UITriggerEventArgs> sSessionCASBlockedTrigger = OnSessionCASTriggerDown;
        private static readonly Dictionary<WindowBase, bool> sSessionUiDisabledButtons = new Dictionary<WindowBase, bool>();
        private static readonly Dictionary<OptionsModel, bool> sSessionUiSaveModels = new Dictionary<OptionsModel, bool>();
        private static readonly List<FieldInfo> sSessionKnownDialogFields = new List<FieldInfo>();
#if NATIVE_BUY_TRIAL
        private static WindowBase sSessionBuildBuyScene;
#endif

        private static FieldInfo SessionUiField(Type type, string name, bool isStatic)
        {
            FieldInfo field = type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic |
                (isStatic ? BindingFlags.Static : BindingFlags.Instance));
            if (field == null) throw new MissingFieldException(type.FullName, name);
            return field;
        }

        private static void StartSessionUiPolicy()
        {
            StopSessionUiPolicy();
            if (!PlayerModeEnabled || MultiplayerSessionFailed) return;
            sSessionCASPuckButtons.Clear();
            sSessionCASAgeButtons.Clear();
            try
            {
                Type puck = typeof(HudController).Assembly.GetType("Sims3.UI.Hud.Puck", true);
                sSessionPuckInstance = SessionUiField(puck, "sInstance", true);
                sSessionPuckController = SessionUiField(puck, "mPuckController", false);
                Type controller = sSessionPuckController.FieldType;
                sSessionPuckOptions = SessionUiField(controller, "mOptionsButton", false);
                sSessionPuckCommon = SessionUiField(controller, "mPuckCommon", false);
                Type common = sSessionPuckCommon.FieldType;
                sSessionPuckMenuInfo = SessionUiField(common, "mOptionsMenuInfo", false);
                sSessionQueuedOption = SessionUiField(common, "mQueuedMenuOption", false);
                Type editTown = typeof(HudController).Assembly.GetType("Sims3.UI.GameEntry.EditTownController", true);
                sSessionEditTownEnabled = SessionUiField(editTown, "sEditTownEnabled", true);
                sSessionPreviousEditTown = (bool)sSessionEditTownEnabled.GetValue(null);
                sSessionSaveDisabled = SessionUiField(typeof(OptionsModel), "mUIDisableSave", false);
                Type casPuck = typeof(CASController).Assembly.GetType("Sims3.UI.CAS.CASPuck", true);
                sSessionCASPuckInstance = SessionUiField(casPuck, "gSingleton", true);
                sSessionCASPuckCommon = SessionUiField(casPuck, "mPuckCommon", false);
                sSessionCASTriggerMethod = casPuck.GetMethod("OnTriggerDown", BindingFlags.Instance | BindingFlags.NonPublic);
                if (sSessionCASTriggerMethod == null) throw new MissingMethodException(casPuck.FullName, "OnTriggerDown");
                foreach (string name in new string[] { "mCloseButton", "mOptionsButton", "mSimOptionsButton",
                    "mShareSimButton", "mSaveSimButton", "mInGameStoreButton" })
                    sSessionCASPuckButtons.Add(SessionUiField(casPuck, name, false));
                Type casBasics = typeof(CASController).Assembly.GetType("Sims3.UI.CAS.CASBasics", true);
                sSessionCASBasicsInstance = SessionUiField(casBasics, "gSingleton", true);
                sSessionCASAgeClickMethod = casBasics.GetMethod("OnAgeButtonClick", BindingFlags.Instance | BindingFlags.NonPublic);
                if (sSessionCASAgeClickMethod == null) throw new MissingMethodException(casBasics.FullName, "OnAgeButtonClick");
                foreach (string name in new string[] { "mAgeToddlerButton", "mAgeChildButton", "mAgeTeenButton",
                    "mAgeAdultButton", "mAgeElderButton" })
                    sSessionCASAgeButtons.Add(SessionUiField(casBasics, name, false));
                sSessionPreviousStoreKnown = DeviceConfig.GetOption("EnableInGameStore", out sSessionPreviousStore);
                DeviceConfig.SetOption("EnableInGameStore", 0u);
                sSessionUiPreviousModals = ModalDialog.EnableModalDialogs;
                sSessionUiPolicyStarted = true;
                PopupMenu.OnOptionsMenuPreAddCallback += OnSessionOptionsMenuPreAdd;
                // These EA dialogs keep their active instance here. Reading only
                // known classes avoids initializing every UI type by reflection.
                foreach (string name in new string[] { "SimpleMessageDialog", "TwoButtonDialog", "ThreeButtonDialog",
                    "StringInputDialog", "ObjectPickerDialog", "PopupMenu", "CommandConsoleDialog" })
                {
                    Type dialog = typeof(ModalDialog).Assembly.GetType("Sims3.UI." + name, false);
                    if (dialog == null) continue;
                    FieldInfo active = dialog.GetField("sDialog", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (active != null && typeof(ModalDialog).IsAssignableFrom(active.FieldType)) sSessionKnownDialogFields.Add(active);
                }
                EnforceSessionUiPolicy();
                Log("session UI protected save=False edit-town=False options-menu=False modal-dialogs=False");
            }
            catch (Exception error) { FailMultiplayerSession("SESSION_UI_START", error.GetType().Name + ": " + error.Message); }
        }

        private static object SessionUiPuckCommon(out object controller)
        {
            controller = null;
            if (sSessionPuckInstance == null) return null;
            object puck = sSessionPuckInstance.GetValue(null);
            if (puck == null) return null;
            controller = sSessionPuckController.GetValue(puck);
            return controller == null ? null : sSessionPuckCommon.GetValue(controller);
        }

        private static void OnSessionOptionsMenuPreAdd(int index, ref bool enabled, ref string tooltip)
        {
            if (!sSessionUiPolicyStarted || !PlayerModeEnabled) return;
            try
            {
                object controller;
                object common = SessionUiPuckCommon(out controller);
                // This event is shared with other popup menus. Only the Puck's
                // active menu proves that its indexed entries are session controls.
                object casPuck = sSessionCASPuckInstance == null ? null : sSessionCASPuckInstance.GetValue(null);
                object casCommon = casPuck == null ? null : sSessionCASPuckCommon.GetValue(casPuck);
                if ((common == null || sSessionPuckMenuInfo.GetValue(common) == null) &&
                    (casCommon == null || sSessionPuckMenuInfo.GetValue(casCommon) == null)) return;
                enabled = false;
                tooltip = ModText("Session.OptionUnavailable");
            }
            catch (Exception error) { FailMultiplayerSession("SESSION_UI_MENU", error.GetType().Name + ": " + error.Message); }
        }

        private static void EnforceSessionUiPolicy()
        {
            if (!sSessionUiPolicyStarted || !PlayerModeEnabled || MultiplayerSessionFailed) return;
            try
            {
#if NATIVE_BUY_TRIAL
                AttachSessionBuildBuyTriggers();
#endif
                // EA Show methods check this flag before constructing dialogs
                // and acquiring pause tokens. Direct-construction exceptions are
                // canceled below when their active window is observable.
                ModalDialog.EnableModalDialogs = false;
                uint storeOption;
                if (DeviceConfig.GetOption("EnableInGameStore", out storeOption) && storeOption != 0u)
                    DeviceConfig.SetOption("EnableInGameStore", 0u);
                sSessionEditTownEnabled.SetValue(null, false);
                Sims3.Gameplay.UI.Responder responder = Sims3.Gameplay.UI.Responder.Instance;
                OptionsModel options = responder == null ? null : responder.OptionsModel as OptionsModel;
                if (options != null)
                {
                    if (!sSessionUiSaveModels.ContainsKey(options)) sSessionUiSaveModels.Add(options, (bool)sSessionSaveDisabled.GetValue(options));
                    // OptionsModel.SaveGameTask checks this before any save IO.
                    options.UIDisableSave = true;
                }
                object controller;
                object common = SessionUiPuckCommon(out controller);
                if (controller != null)
                {
                    WindowBase button = sSessionPuckOptions.GetValue(controller) as WindowBase;
                    if (button != null)
                    {
                        if (!sSessionUiDisabledButtons.ContainsKey(button)) sSessionUiDisabledButtons.Add(button, button.Enabled);
                        button.Enabled = false;
                    }
                }
                if (common != null)
                {
                    sSessionQueuedOption.SetValue(common, Enum.ToObject(sSessionQueuedOption.FieldType, 17)); // Invalid, not SaveGame(0).
                    if (sSessionPuckMenuInfo.GetValue(common) != null) PopupMenu.CloseOptions();
                }
                if (sPlayerCreationPending && GameStates.IsCasState)
                {
                    object casPuck = sSessionCASPuckInstance.GetValue(null);
                    if (casPuck != null)
                    {
                        GuardSessionCASTriggers(casPuck);
                        foreach (FieldInfo field in sSessionCASPuckButtons)
                            DisableSessionUiButton(field.GetValue(casPuck) as WindowBase);
                        object casCommon = sSessionCASPuckCommon.GetValue(casPuck);
                        if (casCommon != null && sSessionPuckMenuInfo.GetValue(casCommon) != null)
                            PopupMenu.CloseOptions();
                    }
                    object basics = sSessionCASBasicsInstance.GetValue(null);
                    if (basics != null) GuardSessionCASAgeButtons(basics);
                }
                WindowBase modalWindow = UIManager.GetModalWindow();
                if (modalWindow != null)
                    foreach (FieldInfo field in sSessionKnownDialogFields)
                    {
                        ModalDialog dialog = field.GetValue(null) as ModalDialog;
                        if (dialog != null && dialog.ModalDialogWindow == modalWindow)
                        { dialog.OnTriggerCancel(); Log("session modal canceled type=" + dialog.GetType().FullName); break; }
                    }
            }
            catch (Exception error) { FailMultiplayerSession("SESSION_UI_POLICY", error.GetType().Name + ": " + error.Message); }
        }

#if NATIVE_BUY_TRIAL
        private static void AttachSessionBuildBuyTriggers()
        {
            WindowBase scene = UIManager.GetSceneWindow();
            if (ReferenceEquals(scene, sSessionBuildBuyScene)) return;
            DetachSessionBuildBuyTriggers();
            if (scene == null) return;
            scene.TriggerDown += OnSessionBuildBuyTrigger;
            sSessionBuildBuyScene = scene;
        }

        private static void DetachSessionBuildBuyTriggers()
        {
            if (sSessionBuildBuyScene != null) sSessionBuildBuyScene.TriggerDown -= OnSessionBuildBuyTrigger;
            sSessionBuildBuyScene = null;
        }

        private static void OnSessionBuildBuyTrigger(WindowBase sender, UITriggerEventArgs args)
        {
            const uint BuildShortcut = 0x02440002u, BuyShortcut = 0x02440003u;
            if (args.Handled || (args.TriggerCode != BuildShortcut && args.TriggerCode != BuyShortcut) ||
                (!GameStates.IsLiveState && !NativeBuildBuyStateMatches()) ||
                Sims3.UI.GameEntry.PuckCommon.OptionsMenuActive) return;
            var designer = CASCompositorController.Instance;
            if (designer != null && designer.DesignModeToolActiveOrStarting) return;
            int mode = args.TriggerCode == BuildShortcut ? 1 : 0;
            if (OpenBuyFromHud(mode) || sNativeBuyHudQueued) args.Handled = true;
        }
#endif

        private static void DisableSessionUiButton(WindowBase button)
        {
            if (button == null) return;
            if (!sSessionUiDisabledButtons.ContainsKey(button)) sSessionUiDisabledButtons.Add(button, button.Enabled);
            button.Enabled = false;
        }

        private static void GuardSessionCASAgeButtons(object basics)
        {
            int attached = 0;
            if (sSessionCASAgeHandlerTarget != basics)
            {
                sSessionCASAgeHandlerTarget = basics;
                sSessionCASAgeOriginalHandler = (UIEventHandler<UIButtonClickEventArgs>)Delegate.CreateDelegate(
                    typeof(UIEventHandler<UIButtonClickEventArgs>), basics, sSessionCASAgeClickMethod);
            }
            UIEventHandler<UIButtonClickEventArgs> original = sSessionCASAgeOriginalHandler;
            foreach (FieldInfo field in sSessionCASAgeButtons)
            {
                Button button = field.GetValue(basics) as Button;
                if (button == null) continue;
                button.Click -= original;
                if (!sSessionCASAgeOriginalClicks.ContainsKey(button))
                {
                    button.Click += sSessionCASBlockedAgeClick;
                    sSessionCASAgeOriginalClicks.Add(button, original);
                    attached++;
                }
                DisableSessionUiButton(button);
            }
            if (attached != 0)
            {
                if (sPlayerCASRandomizedModel != null)
                {
                    sPlayerCASRandomizedModel.OnSimRandomized -= OnPlayerCASRandomized;
                    sPlayerCASRandomizedModel.OnSimRandomized += OnPlayerCASRandomized;
                }
                Log("player CAS age buttons blocked count=" + attached);
            }
        }

        private static void StartSessionCASAgeTick()
        {
            WindowBase scene = UIManager.GetSceneWindow();
            if (scene == sSessionCASAgeTickScene) return;
            RestoreSessionCASAgeTick();
            if (scene == null) return;
            scene.Tick += sSessionCASAgeTick;
            sSessionCASAgeTickScene = scene;
        }

        private static void OnSessionCASAgeTick(WindowBase sender, UIEventArgs args)
        {
            if (!sPlayerCreationPending || !GameStates.IsCasState || MultiplayerSessionFailed) return;
            try
            {
                object basics = sSessionCASBasicsInstance == null ? null : sSessionCASBasicsInstance.GetValue(null);
                if (basics != null) GuardSessionCASAgeButtons(basics);
            }
            catch (Exception error)
            { FailMultiplayerSession("PLAYER_CAS_AGE_GUARD", error.GetType().Name + ": " + error.Message); }
        }

        private static void RestoreSessionCASAgeTick()
        {
            if (sSessionCASAgeTickScene != null)
                try { sSessionCASAgeTickScene.Tick -= sSessionCASAgeTick; } catch { }
            sSessionCASAgeTickScene = null;
        }

        private static void OnSessionCASBlockedAgeClick(WindowBase sender, UIButtonClickEventArgs args)
        {
            args.Handled = true;
            DisableSessionUiButton(sender);
        }

        private static void GuardSessionCASTriggers(object casPuck)
        {
            WindowBase scene = UIManager.GetSceneWindow();
            if (scene == null || (sSessionCASScene == scene && sSessionCASTriggerPuck == casPuck)) return;
            RestoreSessionCASTriggers();
            UIEventHandler<UITriggerEventArgs> original = (UIEventHandler<UITriggerEventArgs>)Delegate.CreateDelegate(
                typeof(UIEventHandler<UITriggerEventArgs>), casPuck, sSessionCASTriggerMethod);
            scene.TriggerDown -= original;
            scene.TriggerDown += sSessionCASBlockedTrigger;
            sSessionCASScene = scene;
            sSessionCASTriggerPuck = casPuck;
            sSessionCASOriginalTrigger = original;
        }

        private static void OnSessionCASTriggerDown(WindowBase sender, UITriggerEventArgs args)
        {
            if (sPlayerCreationPending && (args.TriggerCode == 0x0254400Au || args.TriggerCode == 0x02440005u))
            { args.Handled = true; return; }
            if (sSessionCASOriginalTrigger != null) sSessionCASOriginalTrigger(sender, args);
        }

        private static void RestoreSessionCASTriggers()
        {
            if (sSessionCASScene != null)
            {
                try
                {
                    sSessionCASScene.TriggerDown -= sSessionCASBlockedTrigger;
                    if (sSessionCASOriginalTrigger != null) sSessionCASScene.TriggerDown += sSessionCASOriginalTrigger;
                }
                catch { }
            }
            sSessionCASScene = null;
            sSessionCASTriggerPuck = null;
            sSessionCASOriginalTrigger = null;
        }

        private static void StopSessionUiPolicy()
        {
#if NATIVE_BUY_TRIAL
            DetachSessionBuildBuyTriggers();
#endif
            RestoreSessionCASAgeTick();
            RestoreSessionCASTriggers();
            foreach (KeyValuePair<Button, UIEventHandler<UIButtonClickEventArgs>> pair in sSessionCASAgeOriginalClicks)
                try { pair.Key.Click -= sSessionCASBlockedAgeClick; pair.Key.Click += pair.Value; } catch { }
            sSessionCASAgeOriginalClicks.Clear();
            sSessionCASAgeHandlerTarget = null; sSessionCASAgeOriginalHandler = null;
            if (sSessionUiPolicyStarted)
            {
                PopupMenu.OnOptionsMenuPreAddCallback -= OnSessionOptionsMenuPreAdd;
                ModalDialog.EnableModalDialogs = sSessionUiPreviousModals;
                if (sSessionPreviousStoreKnown) DeviceConfig.SetOption("EnableInGameStore", sSessionPreviousStore);
                if (sSessionEditTownEnabled != null) sSessionEditTownEnabled.SetValue(null, sSessionPreviousEditTown);
                foreach (KeyValuePair<OptionsModel, bool> model in sSessionUiSaveModels) model.Key.UIDisableSave = model.Value;
                foreach (KeyValuePair<WindowBase, bool> button in sSessionUiDisabledButtons)
                    try { button.Key.Enabled = button.Value; } catch { }
            }
            sSessionUiPolicyStarted = false;
            sSessionKnownDialogFields.Clear(); sSessionUiSaveModels.Clear(); sSessionUiDisabledButtons.Clear();
            sSessionCASPuckButtons.Clear(); sSessionCASAgeButtons.Clear();
        }
    }
}
