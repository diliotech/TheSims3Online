using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using Sims3.Gameplay;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Careers;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.Interactions;
using Sims3.SimIFace;
using Sims3.SimIFace.CAS;
using Sims3.SimIFace.CustomContent;
using Sims3.UI.CAS;

namespace TS3MultiplayerObservation
{
    public partial class Bootstrap
    {
        private const ulong PlayerNetworkBase = 0x5453335000000000UL;
        private const uint PlayerSpawnAnnouncement = 0xffffffd0;
        private static bool sPlayerMode;
        private static bool sPlayerTaskQueued;
        private static bool sPlayerExported, sPlayerAnnouncementPublished;
        private static bool sPlayerSelected;
        private static bool sPlayerCreationPending, sPlayerCreationClosed, sPlayerCreationCanceled;
        private static bool sPlayerOpenCas;
        private static CASLogic sPlayerCreationLogic;
        private static ICASModel sPlayerCASRandomizedModel;
        private static readonly PropertyInfo sPlayerCASPreview = typeof(CASLogic).GetProperty("PreviewSim", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo sPlayerCASSetState = typeof(CASController).GetMethod("SetCurrentState",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static bool sPlayerConfigAttempted;
        private static bool sPlayerLibraryCreated;
        private static int sPlayerSlot;
        private static int sPlayerPollTicks;
        private static int sPlayerAttempts;
        private static int sPlayerBootstrapPumps;
        private static string sPlayerIdentity;
        private static string sPlayerDisplayName;
        private static string sPlayerSessionDirectory;
        private static string sPlayerLibrary;
        private static string sPlayerSessionName;
        private static readonly Dictionary<int, SimDescription> sPlayerSims = new Dictionary<int, SimDescription>();
        private static readonly Dictionary<int, Household> sPlayerHouseholds = new Dictionary<int, Household>();
        private static readonly Dictionary<int, Lot> sPlayerLots = new Dictionary<int, Lot>();
        private static readonly Dictionary<int, Vector3> sPlayerSpawnPositions = new Dictionary<int, Vector3>();
        private static readonly Dictionary<int, Vector3> sPlayerSpawnForwards = new Dictionary<int, Vector3>();
        private static readonly Dictionary<int, bool> sPlayerPlaced = new Dictionary<int, bool>();
        private static readonly Dictionary<int, bool> sPlayerArrivalEffects = new Dictionary<int, bool>();
        private static readonly Dictionary<int, bool> sPendingPlayerImports = new Dictionary<int, bool>();
        private static int sPlayerPlacementSlot;

        private static bool PlayerModeEnabled { get { return sPlayerMode; } }

        private static unsafe bool PlayerConfigurationReady
        {
            get { return sBufferPtr != null && (*(uint*)(sBufferPtr + 12288) == 0x3143504d || *(uint*)(sBufferPtr + 12288) == 0x3243504d) && *(uint*)(sBufferPtr + 12300) == 1; }
        }

        private static unsafe bool PlayerNetworkTransportEnabled
        { get { return PlayerConfigurationReady && *(uint*)(sBufferPtr + 12288) == 0x3243504d; } }

        private static unsafe string PlayerConfigurationString(int offset, int capacity)
        {
            StringBuilder value = new StringBuilder(capacity);
            char* source = (char*)(sBufferPtr + 12288 + offset);
            for (int index = 0; index < capacity; index++)
            {
                char c = source[index];
                if (c == '\0') return value.ToString();
                value.Append(c);
            }
            return null;
        }

        private static string PlayerMarker(int slot)
        {
            if (PlayerNetworkTransportEnabled) return "TS3MP/v2:" + sPlayerSessionName + ":player-" + slot;
            return "TS3MP/v1:" + (slot == sPlayerSlot ? sPlayerIdentity : (slot == 1 ? "host" : "guest"));
        }

        private static bool PlayerFileExists(string path)
        {
            return NativeFileExists(path);
        }

        private static string PlayerFileName(string path)
        {
            int slash = Math.Max(path.LastIndexOf('\\'), path.LastIndexOf('/'));
            return slash < 0 ? path : path.Substring(slash + 1);
        }

        private static unsafe void SchedulePlayerBootstrap()
        {
            if (MultiplayerSessionFailed) { PublishPendingMultiplayerFailure(); return; }
            if (sPlayerConfigAttempted || !PlayerConfigurationReady) return;
            ResetPlayerBootstrap();
            sPlayerConfigAttempted = true;
            if (*(uint*)(sBufferPtr + 12292) != 1) return;
            uint slot = *(uint*)(sBufferPtr + 12296);
            sPlayerSlot = slot == 1 ? 1 : slot == 2 ? 2 : 0;
            sPlayerIdentity = PlayerConfigurationString(16, 64);
            sPlayerDisplayName = PlayerConfigurationString(144, 64);
            sPlayerSessionDirectory = PlayerConfigurationString(272, 1024);
            sPlayerLibrary = PlayerConfigurationString(2320, 1024);
            sPlayerOpenCas = NativeFileExists(sPlayerLibrary + "\\TS3MP-open-cas.flag");
            if (sPlayerSlot == 0 || String.IsNullOrEmpty(sPlayerIdentity) || String.IsNullOrEmpty(sPlayerSessionDirectory))
            { FailMultiplayerSession("BOOTSTRAP_CONFIG", "Configuracao multiplayer sem slot, identidade ou diretorio de sessao."); return; }
            if (sPlayerIdentity != (PlayerNetworkTransportEnabled ? "player-" + sPlayerSlot : (sPlayerSlot == 1 ? "host" : "guest")))
            { FailMultiplayerSession("BOOTSTRAP_IDENTITY", "A identidade multiplayer nao corresponde ao slot configurado."); return; }
            if (String.IsNullOrEmpty(sPlayerLibrary)) { FailMultiplayerSession("BOOTSTRAP_LIBRARY", "Caminho Library ausente na configuracao multiplayer."); return; }
            sPlayerSessionDirectory = sPlayerSessionDirectory.TrimEnd('\\', '/');
            string sessionName = PlayerFileName(sPlayerSessionDirectory);
            StringBuilder safeSession = new StringBuilder();
            foreach (char c in sessionName) if (Char.IsLetterOrDigit(c) || c == '_' || c == '-') safeSession.Append(c);
            sPlayerSessionName = safeSession.Length == 0 ? "session" : safeSession.ToString();
            if (PlayerNetworkTransportEnabled)
            {
                uint products = (uint)GameUtils.GetProductFlags();
                if (products != (uint)ProductVersion.BaseGame)
                { FailMultiplayerSession("BASE_GAME_REQUIRED", "O multiplayer exige somente o jogo base. Pacotes ativos no motor: " + products + ". Inicie pelos atalhos atualizados do multiplayer."); return; }
                Log("base-game policy verified nativeProductFlags=" + products);
            }
            LoadPlayerRecoveryBootstrap();
            sPlayerMode = true;
            // Reserve both homes before creating either household. Both copies
            // choose the same lots regardless of the clients' loading order.
            foreach (Household house in Household.GetHouseholdsLivingInWorld())
            {
                for (int player = 1; player <= 2; player++)
                {
                    if (house.BioText != PlayerMarker(player)) continue;
                    if (house.SimDescriptions.Count != 1 || sPlayerHouseholds.ContainsKey(player))
                    { FailMultiplayerSession("BOOTSTRAP_HOUSEHOLD", "Familia multiplayer duplicada ou com quantidade invalida de Sims: " + PlayerMarker(player)); return; }
                    sPlayerHouseholds.Add(player, house);
                    sPlayerSims.Add(player, house.SimDescriptions[0]);
                    if (house.LotHome != null) sPlayerLots[player] = house.LotHome;
                }
            }
            List<Lot> available = new List<Lot>();
            foreach (Lot lot in LotManager.AllLots)
                if (lot != null && lot.IsResidentialLot && !lot.IsWorldLot && lot.Household == null) available.Add(lot);
            available.Sort(delegate(Lot left, Lot right) { return left.LotId.CompareTo(right.LotId); });
            int next = 0;
            for (int player = 1; player <= 2; player++)
                if (!sPlayerLots.ContainsKey(player) && next < available.Count) sPlayerLots.Add(player, available[next++]);
            if (!sPlayerLots.ContainsKey(1) || !sPlayerLots.ContainsKey(2))
            { FailMultiplayerSession("BOOTSTRAP_LOTS", "O save multiplayer precisa de dois lotes residenciais disponiveis."); return; }
            int otherSlot = sPlayerSlot == 1 ? 2 : 1;
            // The native file can become ready even while a paused game's
            // simulation alarms are not consuming event announcements.
            if (!PlayerNetworkTransportEnabled || PlayerExpectedConnected(otherSlot)) sPendingPlayerImports[otherSlot] = true;
            else sDisconnectedPlayerSlots[otherSlot] = true;
            Log("player bootstrap scheduled slot=" + sPlayerSlot + " identity=" + sPlayerIdentity + " lot1=" + sPlayerLots[1].LotId + " lot2=" + sPlayerLots[2].LotId + " spawnLot=" + sPlayerLots[1].LotId);
            QueuePlayerBootstrapTask();
        }

        private static void ResetPlayerBootstrap()
        {
            StopPlayerCASRandomizedGuard();
            if (sPlayerCreationLogic != null) sPlayerCreationLogic.ClosingDown -= OnPlayerCreationClosed;
            sPlayerCreationLogic = null;
            sPlayerCreationPending = sPlayerCreationClosed = sPlayerCreationCanceled = false;
            sPlayerOpenCas = true;
            sPlayerRegistrationPublished = false;
            sPlayerMode = false;
            sPlayerTaskQueued = false;
            sPlayerExported = false;
            sPlayerAnnouncementPublished = false;
            sPlayerSelected = false;
            sPlayerConfigAttempted = false;
            sPlayerLibraryCreated = false;
            sPlayerPollTicks = sPlayerAttempts = sPlayerBootstrapPumps = 0;
            sPlayerSims.Clear();
            sPlayerHouseholds.Clear();
            sPlayerLots.Clear();
            sPlayerSpawnPositions.Clear();
            sPlayerSpawnForwards.Clear();
            sPlayerPlaced.Clear();
            sPlayerArrivalEffects.Clear();
            sPlayerPlacementSlot = 0;
            sPendingPlayerImports.Clear();
        }

        private static void QueuePlayerBootstrapTask()
        {
            if (MultiplayerSessionFailed) { PublishPendingMultiplayerFailure(); return; }
            if (!sPlayerMode || sPlayerTaskQueued) return;
            sPlayerTaskQueued = true;
            try { Simulator.AddObject(new OneShotFunctionTask(new Function(PlayerBootstrapTask))); }
            catch (Exception ex)
            {
                sPlayerTaskQueued = false;
                FailMultiplayerSession("BOOTSTRAP_SCHEDULE", ex.GetType().Name + ": " + ex.Message);
                if (!MultiplayerSessionRequested) throw;
            }
        }

        private static bool PlayerBootstrapComplete
        { get { return sPlayerSelected && sPlayerExported && sPendingPlayerImports.Count == 0 && PlayerRecoveryApplied; } }

        private static bool PrepareNetworkBootstrapForCommand(InteractionInstance interaction, ulong sim, ulong source)
        {
            if (!PlayerNetworkTransportEnabled) return true;
            string session = sPlayerSessionName;
            DateTime deadline = DateTime.UtcNow.AddMinutes(15);
            bool logged = false;
            for (;;)
            {
                if (!PlayerModeEnabled || !sNetworkWorldReady || MultiplayerSessionFailed || interaction == null ||
                    interaction.Cancelled || IsWireActionStopped(sim, source) || session != sPlayerSessionName) return false;
                if (PlayerBootstrapComplete && NetworkClockReadyForCommand && !sPlayerCheckpointPublishing && EnsurePlayerRecoveryReady()) return true;
                if (!CheckPlayerBootstrapDeadline()) return false;
                if (DateTime.UtcNow >= deadline)
                {
                    FailMultiplayerSession("BOOTSTRAP_COMMAND_TIMEOUT", "A interacao " + source + " aguardou a inicializacao dos jogadores por 15 minutos.");
                    return false;
                }
                if (!logged)
                {
                    Log("rich command awaiting-player-bootstrap sim=" + sim + " id=" + source);
                    logged = true;
                }
                // No baseline/B0/Run before the peer package is imported. The
                // presence handler removes disconnected imports, allowing the
                // surviving client to proceed without a privileged host.
                Simulator.Sleep(0);
            }
        }

        private static bool CheckPlayerBootstrapDeadline()
        {
            if (MultiplayerSessionFailed) return false;
            if (sPlayerCreationPending) return true;
            if (!sPlayerMode || PlayerBootstrapComplete) return true;
            if (!MultiplayerBootstrapDeadlineReached(sPlayerSelected && sPlayerExported, PlayerBootstrapComplete, sPlayerAttempts, sPlayerBootstrapPumps)) return true;
            FailMultiplayerSession("BOOTSTRAP_TIMEOUT", "Inicializacao multiplayer incompleta apos " + sPlayerAttempts +
                " tentativas/" + sPlayerBootstrapPumps + " ciclos: selected=" + sPlayerSelected + " exported=" + sPlayerExported + " peersPending=" + sPendingPlayerImports.Count);
            return false;
        }

        private static void PollPlayerBootstrap()
        {
            if (MultiplayerSessionFailed) { PublishPendingMultiplayerFailure(); return; }
            if (!sPlayerMode && !sPlayerConfigAttempted && PlayerConfigurationReady) SchedulePlayerBootstrap();
            if (MultiplayerSessionFailed) return;
            if (sPlayerMode && !PlayerBootstrapComplete) ++sPlayerBootstrapPumps;
            if (!CheckPlayerBootstrapDeadline()) return;
            if (!sPlayerMode || ++sPlayerPollTicks < 20) return;
            sPlayerPollTicks = 0;
            if (sPlayerExported && (!sPlayerAnnouncementPublished || !PlayerNetworkTransportEnabled))
                sPlayerAnnouncementPublished = PublishShared(PlayerSpawnAnnouncement, PlayerNetworkBase + (ulong)sPlayerSlot,
                    (ulong)sPlayerSlot, PlayerNetworkTransportEnabled ? OwnPlayerIncarnation : 0);
            if (!PlayerBootstrapComplete) QueuePlayerBootstrapTask();
        }

        private static void ReceivePlayerSpawn(ulong networkId, ulong slot)
        {
            if (MultiplayerSessionFailed) return;
            if (IsPlayerDisconnected(networkId)) return;
            if (!sPlayerMode || slot < 1 || slot > 2 || networkId != PlayerNetworkBase + slot || (int)slot == sPlayerSlot) return;
            if (!sPlayerSims.ContainsKey((int)slot)) sPendingPlayerImports[(int)slot] = true;
        }

        private static void PlayerBootstrapTask()
        {
            try
            {
                if (MultiplayerSessionFailed || !sPlayerMode) return;
                if (!CheckPlayerBootstrapDeadline()) return;
                Sim starter = sPlayerCreationPending ?
                    (Sim.ActiveActor == null ? PlumbBob.SelectedActor : Sim.ActiveActor) : WaitForPlayerWorldState();
                if (starter == null || GameStates.GetInWorldSubState() == null) return;
                sPlayerAttempts++;
                // The selected household from the base save is temporary, but
                // its jobs can create a boss before the dead-world sweep runs.
                if (starter.SimDescription != null && starter.SimDescription.Household != null)
                    foreach (SimDescription description in starter.SimDescription.Household.AllSimDescriptions)
                        RemoveStartingCareer(description);
                if (!PreparePlayerSpawnPositions(starter)) return;
                if (!sPlayerLibraryCreated)
                {
                    if (!NativeCreateDirectory(sPlayerLibrary)) throw new InvalidOperationException("native Library creation failed");
                    sPlayerLibraryCreated = true;
                }
                SimDescription own;
                if (!sPlayerSims.TryGetValue(sPlayerSlot, out own))
                {
                    if (sPlayerRestoring)
                    {
                        own = ImportStoredPlayerHousehold(sPlayerSlot, RecoveryArtifactPath(sOwnRecovery.FamilyKey));
                        if (own == null) return;
                        Log("player recovered household slot=" + sPlayerSlot + " incarnation=" + OwnPlayerIncarnation + " sim=" + own.SimDescriptionId);
                    }
                    else
                    {
                        Lot home = sPlayerLots[sPlayerSlot];
                        if (home.Household != null) throw new InvalidOperationException("reserved home is already occupied");
                        own = ImportPersonalSimTemplate();
                        Household house;
                        if (own == null)
                        {
                            own = Genetics.MakeSim(CASAgeGenderFlags.YoungAdult, RandomUtil.CoinFlip() ? CASAgeGenderFlags.Male : CASAgeGenderFlags.Female, GameUtils.GetCurrentWorld(), uint.MaxValue);
                            if (own == null) throw new InvalidOperationException("Genetics.MakeSim returned null");
                            Genetics.AssignRandomTraits(own);
                            own.FirstName = SimUtils.GetRandomGivenName(own.IsMale, GameUtils.GetCurrentWorld());
                            own.LastName = SimUtils.GetRandomFamilyName(GameUtils.GetCurrentWorld());
                            house = Household.Create();
                            house.Add(own);
                        }
                        else house = own.Household;
                        house.SetName(String.IsNullOrEmpty(sPlayerDisplayName) ? ModText("Session.PlayerName", sPlayerSlot.ToString()) : sPlayerDisplayName);
                        house.BioText = PlayerMarker(sPlayerSlot);
                        sPlayerSims.Add(sPlayerSlot, own);
                        sPlayerHouseholds.Add(sPlayerSlot, house);
                        if (sPlayerOpenCas)
                        {
                            Log("player prepared for CAS slot=" + sPlayerSlot + " sim=" + own.SimDescriptionId + " household=" + house.HouseholdId);
                            OpenPlayerCreationCAS(own);
                            return;
                        }
                        if (!ValidatePersonalSim(own))
                        { FailMultiplayerSession("PLAYER_CREATION_INVALID", "O Sim inicial nao atende as regras do multiplayer."); return; }
                        home.MoveIn(house);
                        sPlayerAttempts = sPlayerBootstrapPumps = 0;
                        Log("player entered world without CAS slot=" + sPlayerSlot + " sim=" + own.SimDescriptionId +
                            " household=" + house.HouseholdId + " lot=" + home.LotId);
                    }
                }
                if (sPlayerCreationPending)
                {
                    if (!sPlayerCreationClosed || GameStates.IsCasState) return;
                    if (sPlayerCreationCanceled)
                    { FailMultiplayerSession("PLAYER_CREATION_CANCELED", "A criacao do Sim foi cancelada. Inicie uma nova sessao para criar o jogador."); return; }
                    if (own == null || !own.IsValidDescription || own.Household == null ||
                        own.Household.SimDescriptions.Count != 1 || own.Household.SimDescriptions[0] != own ||
                        own.Age != CASAgeGenderFlags.YoungAdult || own.CreatedSim != null ||
                        !ValidatePersonalSim(own))
                    { FailMultiplayerSession("PLAYER_CREATION_INVALID", "O CAS nao retornou um unico Sim valido ainda fora do mundo."); return; }
                    Lot home = sPlayerLots[sPlayerSlot];
                    if (home.Household != null) throw new InvalidOperationException("reserved home is already occupied after CAS");
                    home.MoveIn(own.Household);
                    sPlayerCreationPending = false;
                    sPlayerAttempts = sPlayerBootstrapPumps = 0;
                    Log("player creation confirmed slot=" + sPlayerSlot + " sim=" + own.SimDescriptionId +
                        " name=" + own.FullName + " household=" + own.Household.HouseholdId + " lot=" + home.LotId);
                }
                Sim local = EnsurePlayerInstance(sPlayerSlot, own);
                if (local != null && !ApplyOwnPlayerRecovery(local)) return;
                if (local != null && !sPlayerSelected)
                {
                    bool selectionResult = PlumbBob.ForceSelectActor(local);
                    sPlayerSelected = selectionResult && Sim.ActiveActor == local && Household.ActiveHousehold == own.Household;
                    Log("player select slot=" + sPlayerSlot + " result=" + sPlayerSelected + " selected=" + (Sim.ActiveActor == null ? 0UL : Sim.ActiveActor.SimDescription.SimDescriptionId) + " household=" + own.Household.HouseholdId + " members=" + own.Household.SimDescriptions.Count);
                    if (sPlayerSelected) { Camera.FocusOnSelectedSim(); PlayPlayerArrivalOnce(sPlayerSlot, local); }
                }
                if (local != null && !sPlayerExported) ExportPlayerHousehold(own.Household);
                List<int> pending = new List<int>(sPendingPlayerImports.Keys);
                foreach (int remoteSlot in pending) ImportPlayerHousehold(remoteSlot);
            }
            catch (Exception ex)
            {
                Log("player bootstrap error attempt=" + sPlayerAttempts + " " + ex.GetType().Name + " " + ex.Message);
                FailMultiplayerSession("BOOTSTRAP_EXCEPTION", "Tentativa " + sPlayerAttempts + ": " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                sPlayerTaskQueued = false;
                CheckPlayerBootstrapDeadline();
            }
        }

        private static Sim WaitForPlayerWorldState()
        {
            DateTime deadline = DateTime.UtcNow.AddMinutes(2);
            while (!MultiplayerSessionFailed && sPlayerMode)
            {
                Sim starter = Sim.ActiveActor == null ? PlumbBob.SelectedActor : Sim.ActiveActor;
                if (GameStates.GetInWorldSubState() != null)
                {
                    LockSessionSpeed();
                    if (starter != null) return starter;
                }
                if (DateTime.UtcNow >= deadline)
                {
                    FailMultiplayerSession("PLAYER_WORLD_ENTRY", "O save nao disponibilizou a familia provisoria para abrir o CAS.");
                    return null;
                }
                Simulator.Sleep(0);
            }
            return null;
        }

        private static void ShowPlayerCASLoading()
        {
            // SessionUiPolicy blocks ordinary modal dialogs. This EA transition
            // screen is safe to construct while the save/menu guards stay active.
            bool modalsEnabled = Sims3.UI.ModalDialog.EnableModalDialogs;
            try
            {
                Sims3.UI.ModalDialog.EnableModalDialogs = true;
                CASExitLoadScreen.Show(false);
            }
            finally { Sims3.UI.ModalDialog.EnableModalDialogs = modalsEnabled; }
        }

        private static void ClosePlayerCASLoadingOnEntry()
        {
            DateTime deadline = DateTime.UtcNow.AddMinutes(2);
            DateTime nextTransitionRequest = DateTime.UtcNow.AddSeconds(5);
            DateTime casEntered = DateTime.MinValue, previewReady = DateTime.MinValue;
            while (sPlayerCreationPending && !sPlayerCreationClosed && !MultiplayerSessionFailed)
            {
                if (DateTime.UtcNow >= deadline)
                { FailMultiplayerSession("PLAYER_CAS_ENTRY", "O editor de Sims nao abriu depois do carregamento."); break; }
                if (GameStates.IsCasState)
                {
                    if (casEntered == DateTime.MinValue) casEntered = DateTime.UtcNow;
                    if (previewReady == DateTime.MinValue && sPlayerCASPreview != null && sPlayerCreationLogic != null &&
                        sPlayerCASPreview.GetValue(sPlayerCreationLogic, null) != null) previewReady = DateTime.UtcNow;
                    if ((previewReady != DateTime.MinValue && (DateTime.UtcNow - previewReady).TotalSeconds >= 2) ||
                        (DateTime.UtcNow - casEntered).TotalSeconds >= 8) break;
                }
                else if (DateTime.UtcNow >= nextTransitionRequest && GameStates.GetInWorldSubState() != null)
                {
                    GameStates.TransitionToCASMode();
                    nextTransitionRequest = DateTime.UtcNow.AddSeconds(5);
                }
                Simulator.Sleep(0);
            }
            if (sPlayerCreationPending && !sPlayerCreationClosed && !MultiplayerSessionFailed && GameStates.IsCasState)
                EnforceSessionUiPolicy();
            CASExitLoadScreen.Close();
            DateTime closeDeadline = DateTime.UtcNow.AddSeconds(15);
            while (CASExitLoadScreen.Loading() && DateTime.UtcNow < closeDeadline &&
                sPlayerCreationPending && !sPlayerCreationClosed && !MultiplayerSessionFailed)
                Simulator.Sleep(0);
            if (CASExitLoadScreen.Loading())
            { Log("player CAS loading screen still active after close request"); return; }
            if (sPlayerCreationPending && !sPlayerCreationClosed && !MultiplayerSessionFailed && GameStates.IsCasState)
            {
                CASController controller = CASController.Singleton;
                if (controller != null && sPlayerCASSetState != null)
                    try
                    {
                        bool changed = (bool)sPlayerCASSetState.Invoke(controller, new object[] { CASState.Basics });
                        // SetCurrentState prepares the sheet but does not activate it.
                        // EA calls Activate after selecting Basics when a Sim is added.
                        controller.Activate(false);
                        sPlayerCASRandomizedModel = Sims3.UI.Responder.Instance.CASModel;
                        sPlayerCASRandomizedModel.OnSimRandomized += OnPlayerCASRandomized;
                        Log("player CAS basics selected changed=" + changed + " state=" + controller.CurrentState.mTopState + "/" + controller.CurrentState.mMidState);
                    }
                    catch (Exception error) { Log("player CAS basics selection failed " + error.GetType().Name + " " + error.Message); }
                EnforceSessionUiPolicy();
                StartSessionCASAgeTick();
            }
        }

        private static void OnPlayerCASRandomized()
        {
            if (!sPlayerCreationPending || !GameStates.IsCasState || sPlayerCASRandomizedModel == null) return;
            try
            {
                if (sPlayerCASRandomizedModel.Age != CASAgeGenderFlags.YoungAdult)
                    sPlayerCASRandomizedModel.Age = CASAgeGenderFlags.YoungAdult;
                Simulator.AddObject(new OneShotFunctionTask(new Function(ReapplyPlayerCASAgeButtons)));
                Log("player CAS randomize kept young adult and age buttons blocked");
            }
            catch (Exception error)
            { FailMultiplayerSession("PLAYER_CAS_RANDOMIZE_GUARD", error.GetType().Name + ": " + error.Message); }
        }

        private static void ReapplyPlayerCASAgeButtons()
        {
            if (!sPlayerCreationPending || !GameStates.IsCasState || sSessionCASBasicsInstance == null) return;
            object basics = sSessionCASBasicsInstance.GetValue(null);
            if (basics != null) GuardSessionCASAgeButtons(basics);
        }

        private static void StopPlayerCASRandomizedGuard()
        {
            if (sPlayerCASRandomizedModel == null) return;
            sPlayerCASRandomizedModel.OnSimRandomized -= OnPlayerCASRandomized;
            sPlayerCASRandomizedModel = null;
        }

        private static bool ValidatePersonalSim(SimDescription sim)
        {
            if (sim == null || !sim.IsValidDescription || sim.Age != CASAgeGenderFlags.YoungAdult ||
                sim.Species != CASAgeGenderFlags.Human || sim.CreatedSim != null ||
                sim.Household == null || sim.Household.SimDescriptions.Count != 1 ||
                sim.Household.SimDescriptions[0] != sim || sim.GetOutfitCount(OutfitCategories.Everyday) == 0)
                return false;
            foreach (OutfitCategories category in Enum.GetValues(typeof(OutfitCategories)))
            {
                uint flag = (uint)category;
                if (flag == 0 || (flag & (flag - 1)) != 0) continue;
                int count = sim.GetOutfitCount(category);
                if (count > 32) return false;
                for (int index = 0; index < count; index++)
                {
                    SimOutfit outfit = sim.GetOutfit(category, index);
                    if (outfit == null) return false;
                    foreach (CASPart part in outfit.Parts)
                    {
                        ResourceKeyContentCategory type = Sims3.UI.UIUtils.GetCustomContentType(part.Key);
                        if ((type & ResourceKeyContentCategory.kResourceKeyContentCategoryMask) != ResourceKeyContentCategory.kInstalled ||
                            Sims3.UI.UIUtils.ExtractProductVersion(type) != ProductVersion.BaseGame) return false;
                    }
                }
            }
            return true;
        }

        private static SimDescription ImportPersonalSimTemplate()
        {
            const string package = "TS3MP_personal_template.package";
            string source = sPlayerLibrary + "\\" + package;
            if (!NativeFileExists(source)) return null;
            ulong contentId = 0;
            Household house = null;
            bool adopted = false;
            try
            {
                contentId = DownloadContent.ImportHouseholdContentsFromExportBin(package);
                if (contentId == 0) throw new InvalidOperationException("template package could not be opened");
                HouseholdContents contents = new HouseholdContents();
                if (!DownloadContent.ImportHouseholdContents(contents, contentId)) throw new InvalidOperationException("template import failed");
                house = contents.Household;
                SimDescription sim = house != null && house.SimDescriptions.Count == 1 ? house.SimDescriptions[0] : null;
                if (!ValidatePersonalSim(sim)) throw new InvalidOperationException("template contains unsupported Sim or CAS content");
                sImportedPlayerContentIds[sPlayerSlot] = contentId;
                adopted = true;
                Log("player personal template accepted sim=" + sim.SimDescriptionId);
                return sim;
            }
            catch (Exception error)
            {
                Log("player personal template rejected " + error.GetType().Name + " " + error.Message);
                if (house != null) house.Destroy();
                int separator = Math.Max(sPlayerLibrary.LastIndexOf('\\'), sPlayerLibrary.LastIndexOf('/'));
                if (separator > 0) NativeFileRequest(6, sPlayerLibrary.Substring(0, separator) + "\\TS3MP-template-rejected.flag", String.Empty);
                return null;
            }
            finally { if (!adopted && contentId != 0) DownloadContent.DeleteHouseholdContents(contentId); }
        }

        private static void OpenPlayerCreationCAS(SimDescription own)
        {
            CASLogic logic = CASLogic.GetSingleton();
            CASChangeReporter.Instance.ClearChanges();
            logic.CASMode = CASMode.Full;
            logic.LoadSim(own, OutfitCategories.Everyday, 0);
            logic.UseTempSimDesc = true;
            logic.ClosingDown += OnPlayerCreationClosed;
            sPlayerCreationLogic = logic;
            sPlayerCreationPending = true;
            sPlayerCreationClosed = sPlayerCreationCanceled = false;
            ShowPlayerCASLoading();
            GameStates.TransitionToCASMode();
            Simulator.AddObject(new OneShotFunctionTask(new Function(ClosePlayerCASLoadingOnEntry)));
            Log("player CAS requested slot=" + sPlayerSlot + " sim=" + own.SimDescriptionId + " instantiated=" + (own.CreatedSim != null));
        }

        private static void ResumePlayerCreationAfterCAS()
        {
            try
            {
                DateTime returnDeadline = DateTime.UtcNow.AddMinutes(2);
                while (sPlayerCreationPending && !MultiplayerSessionFailed)
                {
                    if (GameStates.IsLiveState) break;
                    if (DateTime.UtcNow >= returnDeadline)
                    { FailMultiplayerSession("PLAYER_CAS_RETURN", "O jogo nao voltou ao mundo depois do editor de Sims."); return; }
                    Simulator.Sleep(0);
                }
                if (!sPlayerCreationPending || MultiplayerSessionFailed) return;
                // CAS replaces the scene window and returns the base save in Pause.
                // Reattach the live tick and release the inherited pause before
                // asking the normal bootstrap task to place or export the Sim.
                SubscribeUiTick();
                LockSessionSpeed();
                ScheduleNetworkPump();
                QueuePlayerBootstrapTask();
            }
            catch (Exception ex)
            { FailMultiplayerSession("PLAYER_CREATION_RETURN", ex.GetType().Name + ": " + ex.Message); }
        }

        private static void OnPlayerCreationClosed()
        {
            StopPlayerCASRandomizedGuard();
            RestoreSessionCASAgeTick();
            RestoreSessionCASTriggers();
            if (sPlayerCreationLogic != null) sPlayerCreationLogic.ClosingDown -= OnPlayerCreationClosed;
            sPlayerCreationLogic = null;
            sPlayerCreationCanceled = CASChangeReporter.Instance.CasCancelled;
            sPlayerCreationClosed = true;
            Log("player CAS closed slot=" + sPlayerSlot + " canceled=" + sPlayerCreationCanceled);
            ShowPlayerCASLoading();
            Simulator.AddObject(new OneShotFunctionTask(new Function(ResumePlayerCreationAfterCAS)));
        }

        private static void RemoveStartingCareer(SimDescription description)
        {
            if (description == null || description.Occupation == null) return;
            string career = description.Occupation.Guid.ToString();
            description.Occupation.LeaveJob(false, Career.LeaveJobReason.kQuit);
            if (description.Occupation != null)
                throw new InvalidOperationException("starting career could not be removed from sim " + description.SimDescriptionId);
            Log("starting career removed sim=" + description.SimDescriptionId + " career=" + career);
        }

        private static Sim EnsurePlayerInstance(int slot, SimDescription description)
        {
            if (IsPlayerDisconnected(slot)) return null;
            ulong incarnation = PlayerIncarnation(slot);
            SimDescription registered;
            if (!sPlayerSims.TryGetValue(slot, out registered) || registered != description) return null;
            RemoveStartingCareer(description);
            Sim sim = description.CreatedSim;
            if (sim != null && sPlayerPlaced.ContainsKey(slot)) return sim;
            Lot home = sPlayerLots[slot];
            bool returning = slot == sPlayerSlot && sPlayerRestoring;
            Lot spawnLot = returning ? sOwnRecovery.SpawnLot : sPlayerLots[1];
            Vector3 position, forward;
            if (returning) { position = sOwnRecovery.Position; forward = sOwnRecovery.Forward; }
            else {
                if (!sPlayerSpawnPositions.TryGetValue(slot, out position)) return null;
                forward = sPlayerSpawnForwards[slot];
            }
            bool reused = sim != null;
            if (sim == null) sim = description.Instantiate(position);
            else sim.SetPosition(position);
            if (IsPlayerDisconnected(slot) || PlayerIncarnation(slot) != incarnation ||
                !sPlayerSims.TryGetValue(slot, out registered) || registered != description)
            {
                if (sim != null && !sim.HasBeenDestroyed) sim.Destroy();
                return null;
            }
            if (sim != null)
            {
                sim.SetForward(forward);
                if (LotManager.GetLotAtPoint(sim.Position) != spawnLot)
                { Log("player instantiate waiting for spawn lot slot=" + slot + " lot=" + spawnLot.LotId + " homeLot=" + home.LotId); return null; }
                sPlayerPlaced[slot] = true;
            }
            if (sim != null) { ApplySessionPolicy(); AttachInteractionQueues(); }
            Log("player instantiate slot=" + slot + " sim=" + description.SimDescriptionId + " result=" + (sim != null) + " lot=" + spawnLot.LotId + " homeLot=" + home.LotId + " position=" + position + " reused=" + reused);
            return sim;
        }

        private static bool PreparePlayerSpawnPositions(Sim footprint)
        {
            if (sPlayerSpawnPositions.Count == 2) return true;
            Lot spawnLot = sPlayerLots[1];
            Vector3 center = spawnLot.GetCenterPosition();
            List<ObjectGuid> ignored = new List<ObjectGuid>();
            ignored.Add(footprint.ObjectId);
            foreach (SimDescription description in sPlayerSims.Values)
                if (description.CreatedSim != null && !ignored.Contains(description.CreatedSim.ObjectId)) ignored.Add(description.CreatedSim.ObjectId);
            // Reserve both arrivals before any player is instantiated. Fixed start positions and
            // search direction avoid consuming the two games' different random streams.
            // The game's placement service checks the Sim footprint and routability.
            for (int slot = 1; slot <= 2; slot++)
            {
                if (sPlayerSpawnPositions.ContainsKey(slot)) continue;
                Vector3 seed = slot == 2 && sPlayerSpawnPositions.ContainsKey(1) ? sPlayerSpawnPositions[1] : center;
                seed.x += slot == 1 ? -1.5f : 3f;
                seed.y = World.GetTerrainHeight(seed.x, seed.z);
                World.FindGoodLocationParams parameters = new World.FindGoodLocationParams(seed,
                    FindGoodLocationBooleans.Routable | FindGoodLocationBooleans.PreferEmptyTiles | FindGoodLocationBooleans.OnlyCardinalDirections);
                parameters.InitialSearchDirection = 0;
                parameters.DirectionToSelect = 0;
                parameters.FacingMask = 1;
                parameters.RequiredRoomID = 0;
                parameters.MaximumSearchRadius = 32f;
                parameters.PlacementCheckFunc = new ValidatePlacementDelegate(ValidatePlayerSpawnPlacement);
                Vector3 position, forward;
                bool found;
                string strategy = "fixed-fgl";
                sPlayerPlacementSlot = slot;
                try
                {
                    found = World.FindGoodLocation(footprint.ObjectId, parameters, ignored.ToArray(), out position, out forward);
                    if (!found || !ValidatePlayerSpawnPlacement(position.x, position.y, position.z, 0f))
                    {
                        Log("player fixed placement unavailable slot=" + slot + " lot=" + spawnLot.LotId + " footprint=" + footprint.ObjectId.Value + " found=" + found + " position=" + position);
                        // The same save can contain a selected actor whose footprint cannot
                        // satisfy a forced orientation or outdoor-room constraint. Retry
                        // with the EA constructor's normal placement parameters first.
                        parameters = new World.FindGoodLocationParams(seed);
                        parameters.PlacementCheckFunc = new ValidatePlacementDelegate(ValidatePlayerSpawnPlacement);
                        parameters.MaximumSearchRadius = 32f;
                        strategy = "default-fgl";
                        found = World.FindGoodLocation(footprint.ObjectId, parameters, ignored.ToArray(), out position, out forward);
                    }
                    if (!found || !ValidatePlayerSpawnPlacement(position.x, position.y, position.z, 0f))
                    {
                        // Lot.GetRandomPosition validates the EA terrain/room/floor rules
                        // without depending on the selected Sim's footprint. It is the
                        // same public path used by the previously working bootstrap.
                        strategy = "ea-lot-position";
                        forward = Vector3.UnitZ;
                        found = TryPlayerLotSpawnPosition(slot, spawnLot, out position);
                    }
                }
                finally { sPlayerPlacementSlot = 0; }
                if (!found || position == Vector3.OutOfWorld || position == Vector3.Invalid || LotManager.GetLotAtPoint(position) != spawnLot)
                { Log("player spawn position waiting slot=" + slot + " lot=" + spawnLot.LotId); return false; }
                sPlayerSpawnPositions[slot] = position;
                sPlayerSpawnForwards[slot] = forward;
                Log("player spawn position slot=" + slot + " lot=" + spawnLot.LotId + " homeLot=" + sPlayerLots[slot].LotId + " position=" + position + " strategy=" + strategy);
            }
            return true;
        }

        private static bool ValidatePlayerSpawnPlacement(float x, float y, float z, float angle)
        {
            if (Single.IsNaN(x) || Single.IsNaN(y) || Single.IsNaN(z) || Single.IsInfinity(x) || Single.IsInfinity(y) || Single.IsInfinity(z)) return false;
            if (LotManager.GetLotAtPoint(new Vector3(x, y, z)) != sPlayerLots[1]) return false;
            foreach (KeyValuePair<int, Vector3> reserved in sPlayerSpawnPositions)
            {
                if (reserved.Key == sPlayerPlacementSlot) continue;
                float dx = x - reserved.Value.x, dz = z - reserved.Value.z;
                if (dx * dx + dz * dz < 2.25f) return false;
            }
            return true;
        }

        private static bool TryPlayerLotSpawnPosition(int slot, Lot lot, out Vector3 position)
        {
            position = Vector3.Invalid;
            for (int attempt = 0; attempt < 24; attempt++)
            {
                Vector3 candidate;
                if (slot == 2 && sPlayerSpawnPositions.ContainsKey(1) && attempt < 16)
                    candidate = lot.GetRandomPosition(false, true, (TerrainType)48, sPlayerSpawnPositions[1], attempt < 8 ? 12f : 24f, new sbyte[0]);
                else candidate = lot.GetRandomPosition(false, true);
                if (candidate == Vector3.OutOfWorld || candidate == Vector3.Invalid || !ValidatePlayerSpawnPlacement(candidate.x, candidate.y, candidate.z, 0f)) continue;
                position = candidate;
                return true;
            }
            return false;
        }

        private static void ExportPlayerHousehold(Household house)
        {
            ExportPlayerHouseholdPackage(house, RecoveryArtifactPath(PlayerFamilyKey(sPlayerSlot)));
            sPlayerExported = true;
            sPlayerAnnouncementPublished = PublishShared(PlayerSpawnAnnouncement, PlayerNetworkBase + (ulong)sPlayerSlot,
                (ulong)sPlayerSlot, PlayerNetworkTransportEnabled ? OwnPlayerIncarnation : 0);
        }

        private static void ExportPlayerHouseholdPackage(Household house, string destination)
        {
            HouseholdContents contents = new HouseholdContents(house);
            ulong contentId = DownloadContent.GenerateGUID();
            contents.ContentId = contentId;
            string package = null;
            try
            {
                if (!DownloadContent.StoreHouseholdContents(contents, contentId)) throw new InvalidOperationException("StoreHouseholdContents failed");
                package = DownloadContent.ExportLotContentsToExportBin(contentId);
                if (String.IsNullOrEmpty(package)) throw new InvalidOperationException("ExportLotContentsToExportBin failed");
                string source = package;
                if (!PlayerFileExists(source)) source = sPlayerLibrary + "\\" + PlayerFileName(package);
                if (!PlayerFileExists(source) && !source.EndsWith(".package")) source += ".package";
                if (!PlayerFileExists(source)) throw new InvalidOperationException("exported Library package not found: " + package);
                if (!NativeCopyFile(source, destination)) throw new InvalidOperationException("native copy export failed");
                Log("player exported slot=" + sPlayerSlot + " package=" + package + " household=" + house.HouseholdId + " members=" + house.SimDescriptions.Count + " destination=" + destination);
            }
            finally { DownloadContent.DeleteHouseholdContents(contentId); }
        }

        private static void ImportPlayerHousehold(int slot)
        {
            if (IsPlayerDisconnected(slot)) { sPendingPlayerImports.Remove(slot); return; }
            SimDescription existing;
            if (sPlayerSims.TryGetValue(slot, out existing))
            {
                Sim existingPeer = EnsurePlayerInstance(slot, existing);
                if (existingPeer != null)
                {
                    PlayPlayerArrivalOnce(slot, existingPeer);
                    sPendingPlayerImports.Remove(slot);
                    Log("player peer reused slot=" + slot + " sim=" + existing.SimDescriptionId + " household=" + existing.Household.HouseholdId + " members=" + existing.Household.SimDescriptions.Count);
                }
                return;
            }
            SimDescription imported = ImportStoredPlayerHousehold(slot, RecoveryArtifactPath(PeerPlayerFamilyKey(slot)));
            if (imported == null) return;
            Sim peer = EnsurePlayerInstance(slot, imported);
            if (peer == null) return;
            PlayPlayerArrivalOnce(slot, peer);
            sPendingPlayerImports.Remove(slot);
            Log("player imported slot=" + slot + " incarnation=" + PlayerIncarnation(slot) + " sim=" + peer.SimDescription.SimDescriptionId + " name=" + peer.FullName + " household=" + imported.Household.HouseholdId + " members=" + imported.Household.SimDescriptions.Count + " lot=" + sPlayerLots[slot].LotId);
        }

        private static SimDescription FindNetworkSim(ulong id)
        {
            if (id > PlayerNetworkBase && id <= PlayerNetworkBase + 2)
            {
                SimDescription description;
                return sPlayerSims.TryGetValue((int)(id - PlayerNetworkBase), out description) ? description : null;
            }
            return SimDescription.Find(id);
        }

        private static ulong NetworkSimId(SimDescription description)
        {
            if (description == null) return 0;
            if (sPlayerMode) foreach (KeyValuePair<int, SimDescription> pair in sPlayerSims)
                if (pair.Value == description) return PlayerNetworkBase + (ulong)pair.Key;
            return description.SimDescriptionId;
        }

        private static bool IsLocalPlayerSim(SimDescription description)
        {
            if (!sPlayerMode) return true;
            SimDescription local;
            return description != null && sPlayerSims.TryGetValue(sPlayerSlot, out local) && local == description;
        }

        private static void PlayPlayerArrival(Sim sim)
        {
            bool fading = false;
            try
            {
                sim.SetOpacity(0f, 0f);
                VisualEffect effect = VisualEffect.Create("repoTeleport");
                if (effect != null)
                {
                    effect.SetPosAndOrient(sim.Position, sim.ForwardVector, sim.UpVector);
                    effect.SubmitOneShotEffect((VisualEffect.TransitionType)0);
                }
                sim.FadeIn(false);
                fading = true;
                Log("player arrival effect=repoTeleport sim=" + sim.SimDescription.SimDescriptionId);
            }
            catch (Exception ex)
            {
                Log("player arrival error=" + ex.GetType().Name + " " + ex.Message);
                FailMultiplayerSession("PLAYER_ARRIVAL", ex.GetType().Name + ": " + ex.Message);
            }
            finally { if (!fading) sim.SetOpacity(1f, 0f); }
        }

        private static void PlayPlayerArrivalOnce(int slot, Sim sim)
        {
            if (sPlayerArrivalEffects.ContainsKey(slot)) return;
            sPlayerArrivalEffects[slot] = true;
            PlayPlayerArrival(sim);
        }
    }
}
