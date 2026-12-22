using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using ADS.Localization;
using ADS.Models;
using ADS.Services;
using ADS.Windows;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Game.Chat;
using Dalamud.Game.ClientState.Objects;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.DutyState;
using Dalamud.Game.Gui;
using Dalamud.Game.Gui.ContextMenu;
using Dalamud.Game.Gui.Dtr;
using Dalamud.Game.Gui.Toast;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.IoC;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using ECommons;
using FFXIVClientStructs.FFXIV.Client.Game;
using LuminaMap = Lumina.Excel.Sheets.Map;

namespace ADS;

public sealed class Plugin : IDalamudPlugin
{
    private static readonly TimeSpan TreasureDutyRecoveryTtl = TimeSpan.FromHours(8);
    private static readonly TimeSpan TreasureDutyRecoveryRefreshInterval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RemoteJsonStaleCheckInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan FrameworkSlowLogCooldown = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ObjectExplorerMapFlagInspectionInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan HigherLowerRecentSignalWindow = TimeSpan.FromSeconds(20);
    private const double FrameworkSlowLogThresholdMs = 10d;

    internal enum RemoteJsonReloadStep
    {
        ObjectRules,
        DialogRules,
        DutyMaturity,
        TreasureRoutes,
        DutyBmrPolicy,
    }

    internal sealed class RemoteJsonReloadBatch(RemoteJsonUpdateCompletion completion)
    {
        private readonly Queue<RemoteJsonReloadStep> steps = new(BuildRemoteJsonReloadSteps(completion));
        private bool reloadFailed;

        internal int RemainingSteps => steps.Count;
        internal bool ManualUpdate => completion.ManualUpdate;

        internal void RunNext(Func<RemoteJsonReloadStep, bool> reload)
        {
            if (!steps.TryDequeue(out var step))
                return;

            var success = false;
            try
            {
                success = reload(step);
            }
            finally
            {
                reloadFailed |= !success;
            }
        }

        internal bool TryRestart(DutyContextSnapshot context, OwnershipMode mode, Action stop, Func<bool> startInside)
            => completion.Success && completion.ManualUpdate && steps.Count == 0 && !reloadFailed
               && completion.OwnedDutyRestart?.TryRestart(context, mode, stop, startInside) == true;
    }

    private sealed record FrameworkSlowUpdateContext(
        uint territoryTypeId,
        uint mapId,
        bool betweenAreas,
        bool betweenAreas51,
        bool dialogVisible,
        string dialogRule,
        string dialogStatus,
        int pendingHigherLowerVfxCount,
        int trackedHigherLowerVfxCount);

    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] internal static IToastGui ToastGui { get; private set; } = null!;
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;
    [PluginService] internal static IDtrBar DtrBar { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static ISeStringEvaluator SeStringEvaluator { get; private set; } = null!;
    [PluginService] internal static IAetheryteList AetheryteList { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static IPartyList PartyList { get; private set; } = null!;
    [PluginService] internal static ITargetManager TargetManager { get; private set; } = null!;
    [PluginService] internal static IDutyState DutyState { get; private set; } = null!;
    [PluginService] internal static IPlayerState PlayerState { get; private set; } = null!;
    [PluginService] internal static IKeyState KeyState { get; private set; } = null!;
    [PluginService] internal static ISigScanner SigScanner { get; private set; } = null!;
    [PluginService] internal static IGameInteropProvider GameInteropProvider { get; private set; } = null!;
    [PluginService] internal static IContextMenu ContextMenu { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static ITextureProvider TextureProvider { get; private set; } = null!;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
    };
    private static readonly JsonSerializerOptions ShopStatusJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public string Name
        => PluginInfo.DisplayName;

    public Configuration Configuration { get; }
    internal UiFonts Fonts { get; }
    internal UiAppearance Appearance { get; }
    public WindowSystem WindowSystem { get; } = new(PluginInfo.InternalName);
    public DutyCatalogService DutyCatalogService { get; }
    public DutyBmrPolicyService DutyBmrPolicyService { get; }
    public DutyContextService DutyContextService { get; }
    public ObjectPriorityRuleService ObjectPriorityRuleService { get; }
    internal ObjectRulePromotionService ObjectRulePromotionService { get; }
    internal ObjectRuleCheckoutState ObjectRuleCheckoutState { get; }
    public ObservationMemoryService ObservationMemoryService { get; }
    public DialogYesNoRuleService DialogYesNoRuleService { get; }
    public DungeonFrontierService DungeonFrontierService { get; }
    public ObjectivePlannerService ObjectivePlannerService { get; }
    public ExecutionService ExecutionService { get; }
    public HyperFocusLeaseService HyperFocusLeaseService { get; }
    public DialogAutomationService DialogAutomationService { get; }
    public AdsIpcService AdsIpcService { get; }
    public BmrReflectionService BmrReflectionService { get; }
    public ReflectionIpcService ReflectionIpcService { get; }
    public MapFlagService MapFlagService { get; }
    public InnEntryService InnEntryService { get; }
    public UtilityAutomationService UtilityAutomationService { get; }
    internal RelicPurchaseTestService RelicPurchaseTestService { get; }
    public DesynthPolicyService DesynthPolicyService { get; }
    public DesynthPresetStore DesynthPresetStore { get; }
    public DesynthDutyLedgerStore DesynthDutyLedgerStore { get; }
    public ShopListPresetStore ShopListPresetStore { get; }
    public ShopListService ShopListService { get; }
    public DesynthContextMenuService DesynthContextMenuService { get; }
    public AdsOperatorApiService AdsOperatorApiService { get; }
    public LootAutomationService LootAutomationService { get; }
    public TreasureFollowerDutyExitMonitorService TreasureFollowerDutyExitMonitorService { get; }
    public RemoteJsonUpdateService RemoteJsonUpdateService { get; }
    public TreasureDungeonRoleDetector TreasureDungeonRoleDetector { get; }
    public TreasurePortalOpenerRelayService TreasurePortalOpenerRelayService { get; }
    public TreasurePortalOpenerTracker TreasurePortalOpenerTracker { get; }
    public BossModMultiboxFollowService BossModMultiboxFollowService { get; }
    public TreasureFollowerAutoMoveAssistService TreasureFollowerAutoMoveAssistService { get; }
    public TreasureHighLowDiagnosticService TreasureHighLowDiagnosticService { get; }
    public HigherLowerServerEventTraceService HigherLowerServerEventTraceService { get; }
    public ExplorerSnapshotExportService ExplorerSnapshotExportService { get; }
    public HigherLowerVfxTraceService HigherLowerVfxTraceService { get; }
    public HigherLowerCardVfxSolverService HigherLowerCardVfxSolverService { get; }
    public HigherLowerAutomationService HigherLowerAutomationService { get; }
    public TreasureDoorStrafeInputService TreasureDoorStrafeInputService { get; }
    public CardinalHoldInputService CardinalHoldInputService { get; }
    public DebugStrafeService DebugStrafeService { get; }
    public QstCompanionWarningService QstCompanionWarningService { get; }
    internal CameraRecoveryService CameraRecoveryService { get; }
    internal SoloDutyLeaveNoticeService SoloDutyLeaveNoticeService { get; }
    internal XaSlaveSkipperService XaSlaveSkipperService { get; }

    private readonly MainWindow mainWindow;
    private readonly ConfigWindow configWindow;
    private readonly ObjectExplorerWindow objectExplorerWindow;
    private readonly GhostListWindow ghostListWindow;
    private readonly FrontierLabelWindow frontierLabelWindow;
    private readonly QuickControlWindow quickControlWindow;
    private readonly InventoryUtilityWindow inventoryUtilityWindow;
    private readonly LootWindow lootWindow;
    private readonly LazyLootWarningWindow lazyLootWarningWindow;
    private readonly ObjectRuleEditorWindow objectRuleEditorWindow;
    private readonly RuleGuideWindow ruleGuideWindow;
    private readonly DialogRuleEditorWindow dialogRuleEditorWindow;
    private readonly DutyMaturityEditorWindow dutyMaturityEditorWindow;
    private readonly HigherLowerWindow higherLowerWindow;
    private readonly TreasureRouteEditorWindow treasureRouteEditorWindow;
    private readonly ServerEventExplorerWindow serverEventExplorerWindow;
    private readonly VfxExplorerWindow vfxExplorerWindow;
    private readonly ReflectionWindow reflectionWindow;
    private readonly DesynthesisWindow desynthesisWindow;
    private readonly GearSalePreviewWindow gearSalePreviewWindow;
    private readonly ShopListsWindow shopListsWindow;
    private readonly WizardWindow wizardWindow;
    private IDtrBarEntry? dtrEntry;
    private string objectExplorerStatus = "Ready.";
    private readonly MapFlagMonitorPolicy mapFlagMonitorPolicy = new();
    private DateTime nextObjectExplorerMapFlagInspectionUtc = DateTime.MinValue;
    private uint lastOwnedTreasureRoleInferenceDutyKey;
    private OwnershipMode lastOwnedTreasureRoleInferenceMode = OwnershipMode.Idle;
    private bool treasureDutyRecoveryAttemptedThisLoad;
    private readonly Queue<RemoteJsonReloadBatch> pendingRemoteJsonReloads = new();
    private RemoteJsonOwnedDutyRestart? pendingRemoteJsonOwnedDutyRestart;
    private DateTime nextRemoteJsonStaleCheckUtc;
    private DateTime nextRemoteJsonReloadDeferredLogUtc = DateTime.MinValue;
    private DateTime nextFrameworkSlowLogUtc = DateTime.MinValue;
    private DateTime nextUiSlowLogUtc = DateTime.MinValue;
    private double lastFrameworkSlowUpdateMs;
    private string lastFrameworkSlowUpdateSection = "none";
    private DateTime lastFrameworkSlowUpdateUtc = DateTime.MinValue;
    private FrameworkSlowUpdateContext? lastFrameworkSlowUpdateContext;
    private double lastUiSlowDrawMs;
    private DateTime lastUiSlowDrawUtc = DateTime.MinValue;
    private uint parkedAutomationExcludedTerritoryId;

    public Plugin()
    {
        var loadedConfiguration = PluginInterface.GetPluginConfig() as Configuration;
        var loadedExistingConfiguration = loadedConfiguration is not null;
        Configuration = loadedConfiguration ?? new Configuration();
        Ui.SetLanguage(Ui.ResolveLanguage(Configuration.UiLanguage, ClientState.ClientLanguage));
        var assetRoot = PluginInterface.AssemblyLocation.DirectoryName!;
        Fonts = new UiFonts(PluginInterface.UiBuilder, assetRoot);
        Appearance = new UiAppearance(this);
        var configurationChanged = ApplyConfigurationMigrations(Configuration);
        if (configurationChanged)
            Configuration.Save();
        ECommonsMain.Init(PluginInterface, this);

        var configDirectory = PluginInterface.GetPluginConfigDirectory();
        TreasureDungeonData.Configure(configDirectory, Log);
        TreasureDungeonRoleDetector = new TreasureDungeonRoleDetector(PluginInterface, ObjectTable, Log, configDirectory);
        TreasurePortalOpenerRelayService = new TreasurePortalOpenerRelayService(Log);
        TreasurePortalOpenerTracker = new TreasurePortalOpenerTracker(ObjectTable, PartyList, PlayerState, TreasurePortalOpenerRelayService, Log);
        BossModMultiboxFollowService = new BossModMultiboxFollowService(PluginInterface, CommandManager, Configuration, Log);
        TreasureFollowerAutoMoveAssistService = new TreasureFollowerAutoMoveAssistService(ObjectTable, PartyList, CommandManager, Log);
        DutyCatalogService = new DutyCatalogService(DataManager, Log, configDirectory);
        DutyBmrPolicyService = new DutyBmrPolicyService(Log, configDirectory, DutyCatalogService.Entries, Configuration);
        DutyContextService = new DutyContextService(ClientState, Condition, DutyCatalogService, PartyList);
        ObjectRulePromotionService = new ObjectRulePromotionService(DutyCatalogService.Entries);
        ObjectRuleCheckoutState = new ObjectRuleCheckoutState(ObjectRulePromotionService, Configuration, Configuration.Save);
        ObjectPriorityRuleService = new ObjectPriorityRuleService(
            Log,
            DataManager,
            configDirectory,
            DutyCatalogService.Entries,
            Configuration,
            Configuration.Save,
            message => ToastGui.ShowNormal(message));
        RemoteJsonUpdateService = new RemoteJsonUpdateService(Log, configDirectory, DutyCatalogService.Entries);
        RemoteJsonUpdateService.TryStartStartupRefresh("startup");
        nextRemoteJsonStaleCheckUtc = DateTime.UtcNow + RemoteJsonStaleCheckInterval;
        DialogYesNoRuleService = new DialogYesNoRuleService(Log, configDirectory, Configuration, Configuration.Save);
        ObservationMemoryService = new ObservationMemoryService(ObjectTable, PartyList, Log, ObjectPriorityRuleService);
        DungeonFrontierService = new DungeonFrontierService(DataManager, ObjectTable, Log, ObjectPriorityRuleService, ObservationMemoryService);
        ObjectivePlannerService = new ObjectivePlannerService(ObjectTable, ObjectPriorityRuleService, DungeonFrontierService, ObservationMemoryService);
        MapFlagService = new MapFlagService(PluginInterface, DataManager, ClientState, Condition, Log);
        HyperFocusLeaseService = HyperFocusLeaseService.Create(PluginInterface);
        TreasureDoorStrafeInputService = new TreasureDoorStrafeInputService(KeyState, Log);
        CardinalHoldInputService = new CardinalHoldInputService(KeyState, Log);
        ExecutionService = new ExecutionService(DataManager, ObjectTable, TargetManager, CommandManager, ObservationMemoryService, DungeonFrontierService, MapFlagService, ObjectPriorityRuleService, HyperFocusLeaseService, TreasureDoorStrafeInputService, CardinalHoldInputService, Configuration, Log);
        CameraRecoveryService = new CameraRecoveryService(
            new DalamudCameraRecoveryRuntime(KeyState, CommandManager, Log),
            new SystemCameraRecoveryClock(),
            message => Log.Warning(message));
        SoloDutyLeaveNoticeService = new SoloDutyLeaveNoticeService(
            message => ToastGui.ShowNormal(message),
            message => Log.Warning(message));
        DialogAutomationService = new DialogAutomationService(GameGui, DialogYesNoRuleService, Log,
            () => DataManager.GetExcelSheet<Lumina.Excel.Sheets.Addon>().GetRowOrDefault(102631)?.Text.ExtractText());
        TreasureHighLowDiagnosticService = new TreasureHighLowDiagnosticService(GameGui, ObjectTable, ClientState, DataManager, Log, Configuration, configDirectory, assetRoot);
        HigherLowerServerEventTraceService = new HigherLowerServerEventTraceService(ObjectTable, ClientState, PartyList, SigScanner, GameInteropProvider, TreasureHighLowDiagnosticService, Log);
        ExecutionService.ReadCrystalTowerEvents = HigherLowerServerEventTraceService.GetRowsSnapshot;
        ExplorerSnapshotExportService = new ExplorerSnapshotExportService(ObjectTable, Log, configDirectory);
        HigherLowerVfxTraceService = new HigherLowerVfxTraceService(ObjectTable, ClientState, TreasureHighLowDiagnosticService, Log);
        HigherLowerCardVfxSolverService = new HigherLowerCardVfxSolverService(TreasureHighLowDiagnosticService, HigherLowerVfxTraceService, HigherLowerServerEventTraceService, DataManager, Log);
        HigherLowerVfxTraceService.AttachCardSolver(HigherLowerCardVfxSolverService);
        HigherLowerAutomationService = new HigherLowerAutomationService(TreasureHighLowDiagnosticService, HigherLowerCardVfxSolverService, ObjectTable, TargetManager, CommandManager, Configuration, GameGui, Log);
        DebugStrafeService = new DebugStrafeService(KeyState, Log);
        if (Configuration.DebugModeEnabled)
            DebugStrafeService.Enable();
        QstCompanionWarningService = new QstCompanionWarningService(
            command => CommandManager.ProcessCommand(command),
            message => Log.Warning(message));
        XaSlaveSkipperService = new XaSlaveSkipperService(
            IsTextAdvanceEnabled,
            IsXaSlaveAvailable,
            command => CommandManager.ProcessCommand(command),
            message => ToastGui.ShowNormal(message),
            message => Log.Warning(message));
        InnEntryService = new InnEntryService(DataManager, ObjectTable, TargetManager, CommandManager, ClientState, Condition, Log);
        DesynthPolicyService = new DesynthPolicyService();
        DesynthPresetStore = new DesynthPresetStore(configDirectory, Log);
        DesynthDutyLedgerStore = new DesynthDutyLedgerStore(configDirectory, Log);
        ShopListPresetStore = new ShopListPresetStore(configDirectory, Log);
        UtilityAutomationService = new UtilityAutomationService(
            DataManager,
            ObjectTable,
            TargetManager,
            CommandManager,
            ClientState,
            Condition,
            Configuration,
            DesynthPolicyService,
            DesynthPresetStore,
            DesynthDutyLedgerStore,
            () => ExecutionService.IsOwned,
            () => InnEntryService.IsRunning,
            Log,
            InnEntryService);
        RelicPurchaseTestService = new RelicPurchaseTestService(
            Configuration.RelicPurchaseTest,
            new RelicPurchaseTestRuntime(this),
            Configuration.Save,
            message => Log.Information("[ADS][RelicTest] {Message}", message),
            new SystemShopPurchaseClock());
        Log.Information("[ADS][InnRepair] startup; build=I403-manual-inn-destinations-03; pid={Pid}; utc={Utc}", Environment.ProcessId, DateTime.UtcNow);
        Log.Information("[ADS][Cutscene] startup; build=ads-cutscene-route-20261018-01");
        Log.Information("[ADS][NpcSale] startup; build=ads-poetics-examples-20261015-06");
        DesynthContextMenuService = new DesynthContextMenuService(ContextMenu, DataManager, Configuration, DesynthPresetStore, Log);
        var searchCurrentCharacterItemsJson = PluginInterface
            .GetIpcSubscriber<string, string>("XA.Database.SearchCurrentCharacterItemsJson");
        var searchCharacterStorageItemsJson = PluginInterface
            .GetIpcSubscriber<string, string>("XA.Database.SearchCharacterStorageItemsJson");
        ShopListService = new ShopListService(
            ShopListPresetStore,
            DataManager,
            UtilityAutomationService,
            searchCurrentCharacterItemsJson.InvokeFunc,
            Log);
        LootAutomationService = new LootAutomationService(
            DataManager,
            CommandManager,
            SigScanner,
            searchCurrentCharacterItemsJson.InvokeFunc,
            searchCharacterStorageItemsJson.InvokeFunc,
            () => ClientState.IsLoggedIn && PlayerState.IsLoaded ? PlayerState.ContentId : 0,
            Configuration,
            Log);
        TreasureFollowerDutyExitMonitorService = new TreasureFollowerDutyExitMonitorService(CommandManager, Log);
        BmrReflectionService = new BmrReflectionService(PluginInterface, Configuration, Log);
        AdsOperatorApiService = new AdsOperatorApiService(this);
        AdsIpcService = new AdsIpcService(
            PluginInterface,
            StartDutyFromOutside,
            StartDutyFromInside,
            ResumeDutyFromInside,
            LeaveDuty,
            () =>
            {
                OpenLootUi();
                return true;
            },
            () =>
            {
                ToggleLootUi();
                return true;
            },
            mode => StartRepair(mode, scheduled: true),
            StartExtractMateria,
            StartDesynth,
            StartShopPurchase,
            StartGilShopPurchase,
            StartCurrencyShopPurchase,
            StartCompanyActionPurchase,
            StartNpcSale,
            () => JsonSerializer.Serialize(UtilityAutomationService.NpcSaleStatus, ShopStatusJsonOptions),
            UtilityAutomationService.CancelNpcSale,
            PreviewGearSaleJson,
            StartGearSale,
            GetGearSaleStatusJson,
            UtilityAutomationService.CancelGearSale,
            StartGearMove,
            StartAutoEquip,
            StartGuardedShopPurchase,
            CancelShopPurchase,
            SetShopKeepOpen,
            CancelUtility,
            OpenDesynthConfigUiIpc,
            IsDutyOwned,
            () => ExecutionService.IsPhoenixDownRecoveryHoldActive,
            GetStatusJson,
            GetCurrentAnalysisJson,
            GetCapabilitiesJson,
            Invoke,
            GetConfigurationJson,
            PatchConfigurationJson,
            GetDesynthStatusJson,
            GetExtractMateriaStatusJson,
            GetShopPurchaseStatusJson,
            ShopListService.GetShopListPresetsJson,
            ShopListService.PreviewShopListPresetJson,
            StartShopListPresetJson,
            ShopListService.GetShopListPresetStatusJson,
            ShopListService.CancelShopListPreset,
            ShopListService.SearchShopCatalogJson,
            OpenPlayerObjectExplorer,
            Log,
            StartRaidDutyFromInside,
            LeaveRaidDuty,
            GetDutyMaturityJson);
        ReflectionIpcService = new ReflectionIpcService(PluginInterface, BmrReflectionService);
        ExecutionService.QueryPhoenixDownRecoveryHold = () =>
            PluginInterface.GetIpcSubscriber<bool>("FrenRider.PhoenixDown.ShouldPauseDutyProgression").InvokeFunc();
        var raidRuntimeState = PluginInterface.GetIpcSubscriber<string>("FrenRider.Raid.GetRuntimeStateJson");
        ExecutionService.RaidPolicy.QueryRuntimeStateJson = () =>
            raidRuntimeState.HasFunction ? raidRuntimeState.InvokeFunc() : null;
        var dadLootState = PluginInterface.GetIpcSubscriber<string>(DadDutyLootPolicy.StateChannel);
        ExecutionService.DadLootPolicy.QueryRuntimeStateJson = () =>
            dadLootState.HasFunction ? dadLootState.InvokeFunc() : null;
        ExecutionService.DadLootPolicy.Log = message => Log.Information($"[ADS][DutyLoot] {message}");
        LootAutomationService.QueryEffectiveMode = () => ExecutionService.GetEffectiveLootMode(DutyContextService.Current);

        mainWindow = new MainWindow(this);
        configWindow = new ConfigWindow(this);
        objectExplorerWindow = new ObjectExplorerWindow(this);
        ghostListWindow = new GhostListWindow(this);
        frontierLabelWindow = new FrontierLabelWindow(this);
        quickControlWindow = new QuickControlWindow(this);
        inventoryUtilityWindow = new InventoryUtilityWindow(this);
        lootWindow = new LootWindow(this);
        lazyLootWarningWindow = new LazyLootWarningWindow(this);
        objectRuleEditorWindow = new ObjectRuleEditorWindow(this);
        ruleGuideWindow = new RuleGuideWindow(this, Configuration.UiCompact);
        dialogRuleEditorWindow = new DialogRuleEditorWindow(this);
        dutyMaturityEditorWindow = new DutyMaturityEditorWindow(this);
        higherLowerWindow = new HigherLowerWindow(this);
        treasureRouteEditorWindow = new TreasureRouteEditorWindow(this);
        serverEventExplorerWindow = new ServerEventExplorerWindow(this);
        vfxExplorerWindow = new VfxExplorerWindow(this);
        reflectionWindow = new ReflectionWindow(this);
        desynthesisWindow = new DesynthesisWindow(this);
        gearSalePreviewWindow = new GearSalePreviewWindow(this);
        shopListsWindow = new ShopListsWindow(this);
        wizardWindow = new WizardWindow(this);
        WindowSystem.AddWindow(mainWindow);
        WindowSystem.AddWindow(configWindow);
        WindowSystem.AddWindow(objectExplorerWindow);
        WindowSystem.AddWindow(ghostListWindow);
        WindowSystem.AddWindow(frontierLabelWindow);
        WindowSystem.AddWindow(quickControlWindow);
        WindowSystem.AddWindow(inventoryUtilityWindow);
        WindowSystem.AddWindow(lootWindow);
        WindowSystem.AddWindow(lazyLootWarningWindow);
        WindowSystem.AddWindow(objectRuleEditorWindow);
        WindowSystem.AddWindow(ruleGuideWindow);
        WindowSystem.AddWindow(dialogRuleEditorWindow);
        WindowSystem.AddWindow(dutyMaturityEditorWindow);
        WindowSystem.AddWindow(higherLowerWindow);
        WindowSystem.AddWindow(treasureRouteEditorWindow);
        WindowSystem.AddWindow(serverEventExplorerWindow);
        WindowSystem.AddWindow(vfxExplorerWindow);
        WindowSystem.AddWindow(reflectionWindow);
        WindowSystem.AddWindow(desynthesisWindow);
        WindowSystem.AddWindow(gearSalePreviewWindow);
        WindowSystem.AddWindow(shopListsWindow);
        WindowSystem.AddWindow(wizardWindow);
        UpdateVfxCaptureForTerritory(ClientState.TerritoryType);

        if (WizardCatalog.ShouldAutoOpen(loadedExistingConfiguration, Configuration))
        {
            wizardWindow.OpenHub();
            Configuration.WizardHubSeen = true;
            Configuration.Save();
        }

        RegisterCommands();

        // ADS diagnostic windows should remain available when opened by slash command during cutscenes.
        PluginInterface.UiBuilder.DisableCutsceneUiHide = true;
        PluginInterface.UiBuilder.Draw += DrawUi;
        PluginInterface.UiBuilder.OpenMainUi += OpenMainUi;
        PluginInterface.UiBuilder.OpenConfigUi += OpenConfigUi;
        Framework.Update += OnFrameworkUpdate;
        ClientState.TerritoryChanged += OnTerritoryChanged;
        ClientState.Logout += OnLogout;
        DutyState.DutyStarted += OnDutyStarted;
        DutyState.DutyCompleted += OnDutyCompleted;
        ChatGui.ChatMessage += OnChatMessage;

        SetupDtrBar();
        UpdateDtrBar();

        Log.Information($"[ADS] {RemoteJsonUpdateService.LastUpdateStatus}");
        Log.Information($"[ADS] Loaded version {PluginInfo.GetVersion()} from {PluginInterface.AssemblyLocation.FullName}");
        Log.Information("[ADS][Shop] verification build=ads-vmx-mgp-cleanup-client5-20261022-03");
        Log.Information("[ADS] Fishing verification marker fish-collection-client7-20261003-14; exact-item vendor discovery available.");
        Log.Information("[ADS][Shop] startup build=I496-gil-menu-02; native gil shop exit and handler selector; culture-invariant confirmation numbers");
        Log.Information("[ADS][UI] build=devhub-explorer-map-resize-20261011-02; approved Object Explorer map/table; session map divider and reset; independent selection; truthful flag copying; guarded manual DNav; retained support export and AutoDuty controls");
        Log.Information("[ADS][Loot] build=devhub-all-storage-20261011-02; equipment and both saddlebag sides checked live; recorded retainers, armoire and glamour dresser included");
        Log.Information("[ADS][Performance] build=devhub-I544-profiler-20261011-01; opt-in framework and UI timing from 10 ms; five-second log cooldown per category");

        if (Configuration.OpenMainWindowOnLoad)
            OpenMainUi();
        if (Configuration.OpenQuickControlsOnLoad)
            quickControlWindow.IsOpen = true;
        if (!Configuration.LazyLootWarningDismissed && IsLazyLootLoaded())
            lazyLootWarningWindow.IsOpen = true;

        Log.Information("[ADS] Plugin loaded.");
    }

    public void Dispose()
    {
        ExecutionService.CancelCrystalTower(DutyContextService.Current);
        ExecutionService.CancelInteractionPause();
        XaSlaveSkipperService.EndOwnershipRun();
        CameraRecoveryService.Dispose();
        DebugStrafeService.Release("plugin dispose");
        CardinalHoldInputService.Release("plugin dispose");
        ExecutionService.ReleaseHeldMovementKeys("plugin dispose");
        Framework.Update -= OnFrameworkUpdate;
        ClientState.TerritoryChanged -= OnTerritoryChanged;
        ClientState.Logout -= OnLogout;
        DutyState.DutyStarted -= OnDutyStarted;
        PluginInterface.UiBuilder.Draw -= DrawUi;
        PluginInterface.UiBuilder.OpenMainUi -= OpenMainUi;
        PluginInterface.UiBuilder.OpenConfigUi -= OpenConfigUi;
        DutyState.DutyCompleted -= OnDutyCompleted;
        ChatGui.ChatMessage -= OnChatMessage;

        InnEntryService.Cancel("plugin dispose");
        ExecutionService.CancelDebugReturn();
        RelicPurchaseTestService.Stop("Plugin unloaded; saved progress is retained.");
        UtilityAutomationService.Cancel("plugin dispose");
        DesynthContextMenuService.Dispose();
        UnregisterCommands();
        HigherLowerServerEventTraceService.Dispose();
        HigherLowerVfxTraceService.Dispose();
        TreasureHighLowDiagnosticService.Dispose();
        AdsIpcService.Dispose();
        ReflectionIpcService.Dispose();
        BmrReflectionService.Dispose();
        TreasurePortalOpenerRelayService.Dispose();
        RemoteJsonUpdateService.Dispose();
        WindowSystem.RemoveAllWindows();
        dtrEntry?.Remove();
        configWindow.Dispose();
        mainWindow.Dispose();
        objectExplorerWindow.Dispose();
        ghostListWindow.Dispose();
        frontierLabelWindow.Dispose();
        quickControlWindow.Dispose();
        inventoryUtilityWindow.Dispose();
        lootWindow.Dispose();
        lazyLootWarningWindow.Dispose();
        objectRuleEditorWindow.Dispose();
        ruleGuideWindow.Dispose();
        dialogRuleEditorWindow.Dispose();
        dutyMaturityEditorWindow.Dispose();
        higherLowerWindow.Dispose();
        treasureRouteEditorWindow.Dispose();
        serverEventExplorerWindow.Dispose();
        vfxExplorerWindow.Dispose();
        reflectionWindow.Dispose();
        desynthesisWindow.Dispose();
        gearSalePreviewWindow.Dispose();
        shopListsWindow.Dispose();
        wizardWindow.Dispose();
        Appearance.Dispose();
        Fonts.Dispose();
        Ui.Resources.ReleaseAllResources();
        ECommonsMain.Dispose();
    }

    private void DrawUi()
    {
        var profile = Configuration.FrameworkHitchProfilerEnabled;
        var startedAt = profile ? Stopwatch.GetTimestamp() : 0;
        try
        {
            Appearance.Draw();
        }
        finally
        {
            if (profile && Configuration.FrameworkHitchProfilerEnabled)
                ReportUiSlowDraw(Stopwatch.GetElapsedTime(startedAt, Stopwatch.GetTimestamp()).TotalMilliseconds);
        }
    }

    public void SetUiLanguage(UiLanguage language)
    {
        if (!Enum.IsDefined(language) || Configuration.UiLanguage == language) return;
        Configuration.UiLanguage = language;
        Configuration.Save();
        // DrawUi applies the saved choice with its font at the next frame boundary.
    }

    public void OpenMainUi()
        => mainWindow.IsOpen = true;

    public void OpenConfigUi()
        => configWindow.IsOpen = true;

    public void OpenWizardUi()
        => wizardWindow.OpenHub();

    public void OpenRulesWalkthroughUi()
        => wizardWindow.OpenWizard(WizardCatalog.RulesDataId);

    public void OpenDesynthConfigUi()
        => desynthesisWindow.IsOpen = true;

    public void OpenShopListsUi()
        => shopListsWindow.IsOpen = true;

    private bool OpenDesynthConfigUiIpc()
    {
        OpenDesynthConfigUi();
        return true;
    }

    public void ToggleMainUi()
        => mainWindow.IsOpen = !mainWindow.IsOpen;

    public void ToggleObjectExplorerUi()
        => objectExplorerWindow.IsOpen = !objectExplorerWindow.IsOpen;

    public void OpenObjectExplorerUi()
        => objectExplorerWindow.IsOpen = true;

    public bool OpenPlayerObjectExplorer()
    {
        objectExplorerWindow.OpenPlayers();
        return true;
    }

    public void ToggleGhostListUi()
        => ghostListWindow.IsOpen = !ghostListWindow.IsOpen;

    public void ToggleFrontierLabelUi()
        => frontierLabelWindow.IsOpen = !frontierLabelWindow.IsOpen;

    public void ToggleQuickControlUi()
    {
        if (quickControlWindow.IsOpen)
            DebugStrafeService.Release("mini close");

        quickControlWindow.IsOpen = !quickControlWindow.IsOpen;
    }

    public void ToggleLootUi()
        => lootWindow.IsOpen = !lootWindow.IsOpen;

    public void ToggleInventoryUi()
        => inventoryUtilityWindow.IsOpen = !inventoryUtilityWindow.IsOpen;

    public string? InventoryUtilityBlocker => !ClientState.IsLoggedIn ? "A logged-in character is required."
        : UtilityAutomationService.IsRunning ? $"ADS is already running {UtilityAutomationService.ActiveTaskName}."
        : ExecutionService.IsOwned ? "ADS owns active duty execution."
        : InnEntryService.IsRunning ? "ADS inn entry is running." : null;

    public bool StartAutoEquip()
    {
        if (!CanStartManualUtility("recommended equipment")) return false;
        var accepted = UtilityAutomationService.StartAutoEquip();
        PrintStatus(UtilityAutomationService.StatusMessage);
        return accepted;
    }

    public bool StartGearMove(bool allUnprotected = false)
    {
        if (!CanStartManualUtility("equipment moving")) return false;
        gearSalePreviewWindow.CloseSelection();
        var accepted = UtilityAutomationService.StartGearMove(allUnprotected);
        PrintStatus(UtilityAutomationService.StatusMessage);
        return accepted;
    }

    public bool PreviewGearSale(GearCleanupScope scope)
    {
        if (!CanStartManualUtility("equipment selling")) return false;
        gearSalePreviewWindow.CloseSelection();
        if (!UtilityAutomationService.TryPreviewGearSale(scope, out var selection))
        { PrintStatus(UtilityAutomationService.StatusMessage); return false; }
        if (!Configuration.GearSaleConfirmationEnabled) return StartConfirmedGearSale(selection!);
        gearSalePreviewWindow.Show(selection!);
        return true;
    }

    private static bool TryGearScope(string scope, out GearCleanupScope result)
        => Enum.TryParse(scope, true, out result) && Enum.IsDefined(result)
            && scope.Equals(result.ToString(), StringComparison.OrdinalIgnoreCase);

    public string PreviewGearSaleJson(string scope)
    {
        if (!TryGearScope(scope, out var parsed))
            return JsonSerializer.Serialize(new { available = false, message = "Scope must be inventory, armoury or both." }, ShopStatusJsonOptions);
        var available = UtilityAutomationService.TryPreviewGearSale(parsed, out var selection, out var message);
        return JsonSerializer.Serialize(new { available, scope, message, items = selection?.Items.Select(item => new
        { itemId = item.Item.ItemId, item.Name, container = item.Container.ToString(), slot = item.Slot,
            quantity = item.Item.Quantity, highQuality = (item.Item.Flags & InventoryItem.ItemFlags.HighQuality) != 0 }) }, ShopStatusJsonOptions);
    }

    public bool StartGearSale(string operationId, string scope, bool localOnly)
    {
        if (!TryGearScope(scope, out var parsed))
            return UtilityAutomationService.RejectGearSaleStart("Scope must be inventory, armoury or both.");
        if (!CanStartManualUtility("equipment selling"))
            return UtilityAutomationService.RejectGearSaleStart("Equipment selling is blocked by ADS duty, inn or territory ownership.");
        var accepted = UtilityAutomationService.StartGearSale(operationId, parsed, localOnly);
        if (accepted) gearSalePreviewWindow.CloseSelection();
        return accepted;
    }

    public string GetGearSaleStatusJson(string operationId)
    {
        var receipt = UtilityAutomationService.GearSaleStatus;
        if (receipt.OperationId != operationId)
            receipt = new(operationId, string.Empty, false, false, null, 0, 0, 0,
                "No equipment sale receipt matches this operation ID.", LastStartError: receipt.LastStartError);
        return JsonSerializer.Serialize(receipt, ShopStatusJsonOptions);
    }

    public bool StartConfiguredNpcSale()
        => StartNpcSale($"manual-npc-{Guid.NewGuid():N}", localOnly: false);

    public void OpenLootUi()
        => lootWindow.IsOpen = true;

    private static bool IsLazyLootLoaded()
    {
        try
        {
            return PluginInterface.InstalledPlugins.Any(plugin =>
                plugin.IsLoaded
                && string.Equals(plugin.InternalName, "LazyLoot", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[ADS][Loot] LazyLoot availability check failed.");
            return false;
        }
    }

    public void DisableQstCompanion()
        => SetCompanionPluginEnabled(QstCompanionWarningService.InternalName, "QSTcomp", false);

    public void SetCompanionPluginEnabled(string internalName, string label, bool enabled)
    {
        var command = $"/{(enabled ? "xlenableplugin" : "xldisableplugin")} {internalName}";
        try
        {
            var installed = PluginInterface.InstalledPlugins.FirstOrDefault(candidate =>
                string.Equals(candidate.InternalName, internalName, StringComparison.OrdinalIgnoreCase));
            if (installed is null)
            {
                PrintStatus($"{label} is unavailable; {internalName} is not installed.");
                return;
            }
            PrintStatus(CommandManager.ProcessCommand(command)
                ? $"{label}: sent {command}."
                : $"{label}: command failed: {command}.");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, $"[ADS] Companion command failed: {command}.");
            PrintStatus($"{label}: command failed: {ex.Message}");
        }
    }

    // RSR's IPC enums use byte values: StateCommandType.Off = 0, OtherCommandType.Settings = 0.
    private enum RsrStateCommandType : byte { Off }
    private enum RsrOtherCommandType : byte { Settings }

    public void ResetRsrHealing()
    {
        var failures = new List<string>();
        try
        {
            PluginInterface.GetIpcSubscriber<RsrStateCommandType, object>("RotationSolverReborn.ChangeOperatingMode")
                .InvokeAction(RsrStateCommandType.Off);
        }
        catch (Exception ex)
        {
            failures.Add("Off");
            Log.Warning(ex, "[ADS] RSR Off IPC failed.");
        }

        // Keep these eleven commands aligned with Coppelia.RestoreHealingAfterOff.
        string[] settings =
        [
            "AutoHeal true", "UseGroundBeneficialAbility true", "HealWhenNothingTodo true",
            "HealthAreaAbilityHot 0.70", "HealthAreaSpellHot 0.70", "HealthAreaAbility 0.90", "HealthAreaSpell 0.80",
            "HealthSingleAbilityHot 0.80", "HealthSingleSpellHot 0.70", "HealthSingleAbility 0.85", "HealthSingleSpell 0.80",
        ];
        foreach (var setting in settings)
        {
            try
            {
                PluginInterface.GetIpcSubscriber<RsrOtherCommandType, string, object>("RotationSolverReborn.OtherCommand")
                    .InvokeAction(RsrOtherCommandType.Settings, setting);
            }
            catch (Exception ex)
            {
                failures.Add(setting);
                Log.Warning(ex, $"[ADS] RSR healing setting failed: {setting}.");
            }
        }
        PrintStatus(failures.Count == 0
            ? "RSR healing reset: Off and all eleven healing settings sent."
            : $"RSR healing reset incomplete; check that RotationSolverReborn is loaded. Failed: {string.Join(", ", failures)}.");
    }

    public void OpenFrontierLabelUi()
        => frontierLabelWindow.IsOpen = true;

    public void ToggleRuleEditorUi()
        => objectRuleEditorWindow.IsOpen = !objectRuleEditorWindow.IsOpen;

    public void OpenRuleEditorUi()
        => objectRuleEditorWindow.IsOpen = true;

    public void OpenRuleEditorUi(DutyCatalogEntry duty)
        => objectRuleEditorWindow.OpenForDuty(duty);

    public void OpenRuleGuideUi()
        => ruleGuideWindow.OpenForTool(ToolGuide.Rules);

    public void OpenObjectExplorerGuideUi()
        => ruleGuideWindow.OpenForTool(ToolGuide.ObjectExplorer);

    public void ToggleDialogRuleEditorUi()
        => dialogRuleEditorWindow.IsOpen = !dialogRuleEditorWindow.IsOpen;

    public void OpenDialogRuleEditorUi()
        => dialogRuleEditorWindow.IsOpen = true;

    public void OpenDutyMaturityEditorUi()
        => dutyMaturityEditorWindow.IsOpen = true;

    public void OpenMissingDutyWorkUi()
        => dutyMaturityEditorWindow.OpenMissingDutyWork();

    public void ToggleHigherLowerUi()
        => higherLowerWindow.IsOpen = !higherLowerWindow.IsOpen;

    public void OpenHigherLowerUi()
        => higherLowerWindow.IsOpen = true;

    public void ToggleTreasureRouteEditorUi()
        => treasureRouteEditorWindow.IsOpen = !treasureRouteEditorWindow.IsOpen;

    public void OpenTreasureRouteEditorUi()
        => treasureRouteEditorWindow.OpenForCurrentTerritory();

    public void ToggleServerEventExplorerUi()
        => serverEventExplorerWindow.IsOpen = !serverEventExplorerWindow.IsOpen;

    public void OpenServerEventExplorerUi()
        => serverEventExplorerWindow.IsOpen = true;

    public void ToggleVfxExplorerUi()
    {
        vfxExplorerWindow.IsOpen = !vfxExplorerWindow.IsOpen;
        UpdateVfxCaptureForTerritory(ClientState.TerritoryType);
    }

    public void OpenVfxExplorerUi()
    {
        vfxExplorerWindow.IsOpen = true;
        UpdateVfxCaptureForTerritory(ClientState.TerritoryType);
    }

    private void UpdateVfxCaptureForTerritory(uint territoryType)
        => HigherLowerVfxTraceService.SetCaptureScope(territoryType, ClientState.IsLoggedIn
            && (vfxExplorerWindow.IsOpen || IsTreasureDutyTerritory(territoryType)));

    private bool IsTreasureDutyTerritory(uint territoryType)
        => TreasureDungeonData.IsSupportedDutyTerritory(territoryType)
           || DutyCatalogService.ResolveCurrentDuty(0, territoryType)?.Category == DutyCategory.TreasureDungeon;

    public void ToggleReflectionUi()
        => reflectionWindow.IsOpen = !reflectionWindow.IsOpen;

    public void OpenReflectionUi()
        => reflectionWindow.IsOpen = true;

    public void ToggleDebugStrafeLeft()
        => PrintStatus(DebugStrafeService.ToggleLeft(DutyContextService.Current.IsLoggedIn, Configuration.PluginEnabled));

    public void ToggleDebugStrafeRight()
        => PrintStatus(DebugStrafeService.ToggleRight(DutyContextService.Current.IsLoggedIn, Configuration.PluginEnabled));

    public void SaveConfiguration()
    {
        Configuration.Save();
        UpdateDtrBar();
    }

    public void ForceRemoteJsonUpdate()
    {
        DutyContextService.Update(Configuration.PluginEnabled);
        var context = DutyContextService.Current;
        pendingRemoteJsonOwnedDutyRestart?.Observe(context, ExecutionService.CurrentMode);
        if (ExecutionService.ReadRaidState(context).Enabled)
            pendingRemoteJsonOwnedDutyRestart?.Cancel();
        else if (pendingRemoteJsonOwnedDutyRestart is not { IsPending: true })
            pendingRemoteJsonOwnedDutyRestart = RemoteJsonOwnedDutyRestart.Capture(context, ExecutionService.CurrentMode);

        RemoteJsonUpdateService.TryStartUpdate(force: true, "manual request", manualUpdate: true,
            pendingRemoteJsonOwnedDutyRestart);
    }

    public void SetLootMode(LootRollMode mode)
    {
        if (Configuration.LootMode == mode)
        {
            PrintStatus($"Loot mode: {mode}.");
            return;
        }

        var previous = Configuration.LootMode;
        Configuration.LootMode = mode;
        SaveConfiguration();
        Log.Information($"[ADS][Loot] Loot mode {previous} -> {mode}.");
        PrintStatus($"Loot mode: {mode}.");
    }

    public void SetLootGlamourNeedingEnabled(bool enabled)
    {
        if (Configuration.LootGlamourNeedingEnabled == enabled)
            return;

        Configuration.LootGlamourNeedingEnabled = enabled;
        SaveConfiguration();
    }

    public void SetLootRegistrableNeedingEnabled(bool enabled, bool printStatus = false)
    {
        if (Configuration.LootRegistrableNeedingEnabled == enabled)
        {
            if (printStatus)
                PrintStatus($"Loot registrable Need missing: {(enabled ? "ON" : "OFF")}.");
            return;
        }

        Configuration.LootRegistrableNeedingEnabled = enabled;
        SaveConfiguration();
        if (printStatus)
            PrintStatus($"Loot registrable Need missing: {(enabled ? "ON" : "OFF")}.");
    }

    public void SetLootRegistrableMountsEnabled(bool enabled)
    {
        if (Configuration.LootRegistrableMountsEnabled == enabled)
            return;

        Configuration.LootRegistrableMountsEnabled = enabled;
        SaveConfiguration();
    }

    public void SetLootRegistrableMinionsEnabled(bool enabled)
    {
        if (Configuration.LootRegistrableMinionsEnabled == enabled)
            return;

        Configuration.LootRegistrableMinionsEnabled = enabled;
        SaveConfiguration();
    }

    public void SetLootRegistrableFashionAccessoriesEnabled(bool enabled)
    {
        if (Configuration.LootRegistrableFashionAccessoriesEnabled == enabled)
            return;

        Configuration.LootRegistrableFashionAccessoriesEnabled = enabled;
        SaveConfiguration();
    }

    public void SetLootRegistrableFacewearEnabled(bool enabled)
    {
        if (Configuration.LootRegistrableFacewearEnabled == enabled)
            return;

        Configuration.LootRegistrableFacewearEnabled = enabled;
        SaveConfiguration();
    }

    public void SetLootRegistrableOrchestrionRollsEnabled(bool enabled)
    {
        if (Configuration.LootRegistrableOrchestrionRollsEnabled == enabled)
            return;

        Configuration.LootRegistrableOrchestrionRollsEnabled = enabled;
        SaveConfiguration();
    }

    public void SetLootRegistrableFadedOrchestrionCopiesEnabled(bool enabled)
    {
        if (Configuration.LootRegistrableFadedOrchestrionCopiesEnabled == enabled)
            return;

        Configuration.LootRegistrableFadedOrchestrionCopiesEnabled = enabled;
        SaveConfiguration();
    }

    public void SetLootRegistrableEmotesHairstylesEnabled(bool enabled)
    {
        if (Configuration.LootRegistrableEmotesHairstylesEnabled == enabled)
            return;

        Configuration.LootRegistrableEmotesHairstylesEnabled = enabled;
        SaveConfiguration();
    }

    public void SetLootRegistrableBardingsEnabled(bool enabled)
    {
        if (Configuration.LootRegistrableBardingsEnabled == enabled)
            return;

        Configuration.LootRegistrableBardingsEnabled = enabled;
        SaveConfiguration();
    }

    public void SetLootRegistrableTripleTriadCardsEnabled(bool enabled)
    {
        if (Configuration.LootRegistrableTripleTriadCardsEnabled == enabled)
            return;

        Configuration.LootRegistrableTripleTriadCardsEnabled = enabled;
        SaveConfiguration();
    }

    public void ResetWindowPositions()
    {
        mainWindow.QueueResetToOrigin();
        configWindow.QueueResetToOrigin();
        objectExplorerWindow.QueueResetToOrigin();
        ghostListWindow.QueueResetToOrigin();
        frontierLabelWindow.QueueResetToOrigin();
        quickControlWindow.QueueResetToOrigin();
        inventoryUtilityWindow.QueueResetToOrigin();
        lootWindow.QueueResetToOrigin();
        objectRuleEditorWindow.QueueResetToOrigin();
        dialogRuleEditorWindow.QueueResetToOrigin();
        dutyMaturityEditorWindow.QueueResetToOrigin();
        higherLowerWindow.QueueResetToOrigin();
        treasureRouteEditorWindow.QueueResetToOrigin();
        serverEventExplorerWindow.QueueResetToOrigin();
        vfxExplorerWindow.QueueResetToOrigin();
        reflectionWindow.QueueResetToOrigin();
        desynthesisWindow.QueueResetToOrigin();
        shopListsWindow.QueueResetToOrigin();
    }

    public void JumpWindows()
    {
        mainWindow.QueueRandomVisibleJump();
        configWindow.QueueRandomVisibleJump();
        objectExplorerWindow.QueueRandomVisibleJump();
        ghostListWindow.QueueRandomVisibleJump();
        frontierLabelWindow.QueueRandomVisibleJump();
        quickControlWindow.QueueRandomVisibleJump();
        inventoryUtilityWindow.QueueRandomVisibleJump();
        lootWindow.QueueRandomVisibleJump();
        objectRuleEditorWindow.QueueRandomVisibleJump();
        dialogRuleEditorWindow.QueueRandomVisibleJump();
        dutyMaturityEditorWindow.QueueRandomVisibleJump();
        higherLowerWindow.QueueRandomVisibleJump();
        treasureRouteEditorWindow.QueueRandomVisibleJump();
        serverEventExplorerWindow.QueueRandomVisibleJump();
        vfxExplorerWindow.QueueRandomVisibleJump();
        reflectionWindow.QueueRandomVisibleJump();
        desynthesisWindow.QueueRandomVisibleJump();
        shopListsWindow.QueueRandomVisibleJump();
    }

    public string ObjectExplorerStatus
        => objectExplorerStatus;

    public bool DhogNavWhitelistAvailable
    {
        get
        {
            try { return PluginInterface.GetIpcSubscriber<string, bool>("DhogNav.AddWhitelistedPlayer").HasFunction; }
            catch (Exception) { return false; }
        }
    }

    public bool TryWhitelistExplorerPlayer(ulong gameObjectId)
    {
        try
        {
            var add = PluginInterface.GetIpcSubscriber<string, bool>("DhogNav.AddWhitelistedPlayer");
            if (!add.HasFunction)
            {
                objectExplorerStatus = "DhogNav whitelist is unavailable. Load a compatible DhogNav plugin.";
                return false;
            }
            // Resolve the live player on click; never trust an old row's name or home world.
            if (ObjectTable.SearchById(gameObjectId) is not IPlayerCharacter player)
            {
                objectExplorerStatus = "Player is no longer loaded. Refresh the explorer and try again.";
                return false;
            }
            var name = player.Name.TextValue.Trim();
            var homeServer = player.HomeWorld.Value.Name.ToString().Trim();
            if (name.Length == 0 || homeServer.Length == 0 || name.Contains('@') || homeServer.Contains('@'))
            {
                objectExplorerStatus = "Player name or home server is unavailable.";
                return false;
            }
            var added = add.InvokeFunc($"{name}@{homeServer}");
            objectExplorerStatus = added
                ? "Player saved to DhogNav's whitelist."
                : "DhogNav could not save the player. Finish or cancel whitelist editing and check DhogNav's save status.";
            return added;
        }
        catch (Exception)
        {
            objectExplorerStatus = "DhogNav whitelist request failed. Check that DhogNav is loaded.";
            return false;
        }
    }

    public string ObjectExplorerMapFlagStatus
        => mapFlagMonitorPolicy.BuildCurrentStatus(ObjectTable.LocalPlayer?.Position);

    public bool DhogNavTeleportAvailable
    {
        get
        {
            try
            {
                return PluginInterface.GetIpcSubscriber<uint, System.Numerics.Vector3, string>("DhogNav.Teleport.GetStatus.v1").HasFunction
                    && PluginInterface.GetIpcSubscriber<uint, System.Numerics.Vector3, string>("DhogNav.Teleport.Request.v1").HasFunction;
            }
            catch (Exception) { return false; }
        }
    }

    internal string? GetExplorerTeleportBlockReason(ObjectExplorerWindow.ObjectExplorerRow row, uint territory)
    {
        if (!DhogNavTeleportAvailable)
            return "Compatible DhogNav teleport IPC is unavailable.";
        if (!TryResolveExplorerTeleportDestination(row, territory, out var position))
            return "Object or territory changed. Refresh the explorer.";
        try
        {
            var json = PluginInterface.GetIpcSubscriber<uint, System.Numerics.Vector3, string>("DhogNav.Teleport.GetStatus.v1")
                .InvokeFunc(territory, position);
            return TryReadExplorerTeleportReply(json, execute: false, out var reason) ? null : reason;
        }
        catch (Exception) { return "DhogNav teleport status is unavailable."; }
    }

    internal bool TryTeleportExplorerObject(ObjectExplorerWindow.ObjectExplorerRow row, uint territory)
    {
        var reason = GetExplorerTeleportBlockReason(row, territory);
        if (reason != null)
        {
            objectExplorerStatus = $"DhogNav teleport: {reason}";
            return false;
        }

        // Resolve again after the status call. The provider also refreshes all action-time guards.
        if (!TryResolveExplorerTeleportDestination(row, territory, out var position))
        {
            objectExplorerStatus = "DhogNav teleport: Object or territory changed. Refresh the explorer.";
            return false;
        }
        try
        {
            var json = PluginInterface.GetIpcSubscriber<uint, System.Numerics.Vector3, string>("DhogNav.Teleport.Request.v1")
                .InvokeFunc(territory, position);
            var completed = TryReadExplorerTeleportReply(json, execute: true, out reason);
            objectExplorerStatus = completed ? "DhogNav teleport completed." : $"DhogNav teleport: {reason}";
            return completed;
        }
        catch (Exception)
        {
            // A lost reply may follow a successful move. Never retry an uncertain request.
            objectExplorerStatus = "DhogNav teleport result is unconfirmed. Check your position before another request.";
            return false;
        }
    }

    private static bool TryResolveExplorerTeleportDestination(ObjectExplorerWindow.ObjectExplorerRow row, uint territory,
        out System.Numerics.Vector3 position)
    {
        position = default;
        if (!ClientState.IsLoggedIn || ObjectTable.LocalPlayer is null || territory == 0 || ClientState.TerritoryType != territory
            || row.GameObjectAddress == nint.Zero
            || ObjectTable.SearchById(row.GameObjectId) is not { } current
            || current.Address != row.GameObjectAddress || current.BaseId != row.BaseId
            || current.ObjectKind.ToString() != row.ObjectKind)
            return false;
        position = current.Position;
        return float.IsFinite(position.X) && float.IsFinite(position.Y) && float.IsFinite(position.Z);
    }

    internal static bool TryReadExplorerTeleportReply(string json, bool execute, out string reason)
    {
        reason = execute
            ? "DhogNav teleport result is unconfirmed. Check your position before another request."
            : "DhogNav teleport status is unavailable.";
        try
        {
            using var document = JsonDocument.Parse(json);
            var reply = document.RootElement;
            if (reply.ValueKind != JsonValueKind.Object
                || !reply.TryGetProperty("version", out var version) || !version.TryGetInt32(out var number) || number != 1
                || !reply.TryGetProperty("allowed", out var allowed) || allowed.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                || !reply.TryGetProperty("executed", out var executed) || executed.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                || !reply.TryGetProperty("reason", out var detail) || detail.ValueKind != JsonValueKind.String)
                return false;
            if (allowed.GetBoolean() && executed.GetBoolean() == execute && string.IsNullOrEmpty(detail.GetString()))
            {
                reason = string.Empty;
                return true;
            }
            if (!allowed.GetBoolean() && !executed.GetBoolean() && !string.IsNullOrWhiteSpace(detail.GetString()))
                reason = detail.GetString()!;
            return false;
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    internal bool TryGetExplorerFlagCoordinates(out System.Numerics.Vector2 worldXZ, out System.Numerics.Vector3? worldXYZ)
        => mapFlagMonitorPolicy.TryGetCoordinates(MapFlagService.ReadCurrentFlag(), ClientState.TerritoryType, out worldXZ, out worldXYZ);

    public ExplorerSnapshotExportResult ExportExplorerSnapshot()
        => ExplorerSnapshotExportService.Export(
            PluginInfo.GetVersion(),
            DutyContextService.Current,
            HigherLowerServerEventTraceService.GetRowsSnapshot());

    public bool TryPlaceObjectFlag(string objectName, System.Numerics.Vector3 worldPosition)
        => TryPlaceObjectFlag(objectName, worldPosition, null);

    internal bool TryPlaceObjectFlag(string objectName, System.Numerics.Vector3 worldPosition, uint? renderedMapId)
    {
        var context = DutyContextService.Current;
        if (renderedMapId.HasValue && (context.IsUnsafeTransition || context.CurrentMapId != renderedMapId))
        {
            objectExplorerStatus = "Map unavailable.";
            return false;
        }
        var territoryId = context.TerritoryTypeId != 0
            ? context.TerritoryTypeId
            : ClientState.TerritoryType;

        var result = MapFlagService.TryPlaceFlag(territoryId, renderedMapId ?? 0, worldPosition, objectName, out var status);
        if (result)
        {
            var queryAvailable = MapFlagService.TryQueryFlagDestination(out var destination, out var destinationStatus);

            var observation = MapFlagService.ReadCurrentFlag();
            if (observation.Kind == MapFlagObservationKind.Present)
            {
                mapFlagMonitorPolicy.RecordBaseline(
                    observation.Snapshot!.Value,
                    GetMapFlagDestinationQueryResult(queryAvailable, destination),
                    destination,
                    destinationStatus,
                    DateTime.UtcNow);
            }
        }

        objectExplorerStatus = status;
        return result;
    }

    public bool TryExplorerNavigation(System.Numerics.Vector3 worldPosition, bool useFly)
    {
        var command = string.Create(
            CultureInfo.InvariantCulture,
            $"{(useFly ? "/vnav flyto" : "/vnav moveto")} {worldPosition.X:0.00} {worldPosition.Y:0.00} {worldPosition.Z:0.00}");
        try
        {
            var result = CommandManager.ProcessCommand(command);
            objectExplorerStatus = result
                ? $"Sent {(useFly ? "flyto" : "moveto")} to {worldPosition.X:0.00}, {worldPosition.Y:0.00}, {worldPosition.Z:0.00}."
                : $"Failed to send {command}.";
            return result;
        }
        catch (Exception ex)
        {
            objectExplorerStatus = $"Explorer navigation failed: {ex.Message}";
            Log.Warning(ex, $"[ADS] Explorer navigation command failed: {command}");
            return false;
        }
    }

    public void CreateRuleFromExplorer(string objectName, string objectKind, uint baseId, System.Numerics.Vector3 worldPosition, string classificationOverride = "")
    {
        var context = DutyContextService.Current;
        var seededRule = ObjectPriorityRuleService.CreateBlankRule();
        seededRule.DutyEnglishName = context.CurrentDuty?.EnglishName ?? string.Empty;
        seededRule.TerritoryTypeId = context.TerritoryTypeId;
        seededRule.ContentFinderConditionId = context.ContentFinderConditionId;
        seededRule.ObjectKind = objectKind;
        seededRule.BaseId = 0;
        seededRule.ObjectName = objectName;
        seededRule.NameMatchMode = "Exact";
        seededRule.Classification = classificationOverride;
        seededRule.Layer = context.InInstancedDuty
            ? ObjectPriorityRuleService.GetActiveLayerName(context) ?? string.Empty
            : string.Empty;

        System.Numerics.Vector2? mapCoordinates = null;
        var mapCoordinateStatus = string.Empty;
        if (TryGetExplorerMapCoordinates(context, worldPosition, out var resolvedMapCoordinates, out mapCoordinateStatus))
            mapCoordinates = resolvedMapCoordinates;

        ObjectRuleSeedHelper.ApplyCoordinates(
            seededRule,
            classificationOverride,
            worldPosition,
            Configuration.RuleEditorSeedObjectPosition,
            mapCoordinates,
            out var coordinateNote);

        var classificationNote = string.IsNullOrWhiteSpace(classificationOverride)
            ? "Auto classification left blank."
            : $"Classification override: {classificationOverride}.";
        var baseIdNote = $"Observed BaseId {baseId}.";
        if (ObjectRuleSeedHelper.IsMapXzDestinationClassification(classificationOverride)
            && !string.IsNullOrWhiteSpace(mapCoordinateStatus))
        {
            coordinateNote = $"{coordinateNote} {mapCoordinateStatus}";
        }

        seededRule.Notes = context.InInstancedDuty
            ? $"Seeded from Object Explorer at {worldPosition.X:0.0},{worldPosition.Y:0.0},{worldPosition.Z:0.0} on layer {seededRule.Layer}. {baseIdNote} {coordinateNote} {classificationNote}"
            : $"Seeded from Object Explorer at {worldPosition.X:0.0},{worldPosition.Y:0.0},{worldPosition.Z:0.0}. {baseIdNote} {coordinateNote} {classificationNote}";

        objectRuleEditorWindow.CreateRuleFromExplorer(seededRule);
        objectRuleEditorWindow.IsOpen = true;
    }

    private bool TryGetExplorerMapCoordinates(
        DutyContextSnapshot context,
        System.Numerics.Vector3 worldPosition,
        out System.Numerics.Vector2 mapCoordinates,
        out string status)
    {
        mapCoordinates = default;
        if (context.MapId == 0)
        {
            status = "Current map row is unknown.";
            return false;
        }

        var mapSheet = DataManager.GetExcelSheet<LuminaMap>();
        if (mapSheet is null || !mapSheet.TryGetRow(context.MapId, out var map))
        {
            status = $"Current map row {context.MapId} was unavailable.";
            return false;
        }

        if (context.TerritoryTypeId != 0 && map.TerritoryType.RowId != context.TerritoryTypeId)
        {
            status = $"Current map row {context.MapId} did not match territory {context.TerritoryTypeId}.";
            return false;
        }

        mapCoordinates = MapUtil.WorldToMap(new System.Numerics.Vector2(worldPosition.X, worldPosition.Z), map);
        status = $"Map row {map.RowId}.";
        return true;
    }

    internal string? GetDutyUiActionBlocker(string action)
    {
        if (action == "Stop") return null;
        var context = DutyContextService.Current;
        if (AutomationTerritoryPolicy.IsAutomationExcludedTerritory(ClientState.TerritoryType)
            || AutomationTerritoryPolicy.IsAutomationExcludedTerritory(context.TerritoryTypeId))
            return AutomationTerritoryPolicy.InactiveStatus;
        if (action is "Start Outside" or "Start Inside" or "Resume")
        {
            if (action == "Start Outside" && ExecutionService.ReadRaidState(context).Enabled)
                return "Raid mode replaces queued outside takeover; use a pull countdown or an explicit inside start.";
            var liveType = DutyCatalogService?.ResolveContentType(0, ClientState.TerritoryType) ?? 0;
            if (AutomationTerritoryPolicy.GetPolicy(ClientState.TerritoryType, liveType) == ActivityOwnershipPolicy.ExplicitOnly
                && (ClientState.TerritoryType != context.TerritoryTypeId || action == "Start Outside"))
                return AutomationTerritoryPolicy.GetReason(ActivityOwnershipPolicy.ExplicitOnly);
            return ExecutionService.GetStartBlocker(context, action == "Start Outside");
        }
        if (!context.InInstancedDuty)
            return action switch
            {
                "Start Inside" => "Start inside requires being inside instanced duty.",
                "Resume" => "Resume requires being inside instanced duty.",
                _ => null,
            };
        return null;
    }

    private bool RejectDutyOwnershipRequest(string action)
    {
        if (GetDutyUiActionBlocker(action) is not { } blocker)
            return false;
        PrintStatus($"{action} is unavailable: {blocker}");
        return true;
    }

    public bool StartDutyFromOutside()
    {
        if (RejectDutyOwnershipRequest("Start Outside"))
            return false;
        pendingRemoteJsonOwnedDutyRestart?.Cancel();

        DisableAutoDutyForDutyStart();
        QueueDutyOwnershipRemoteUpdate();
        ResetOwnedTreasureRoleInferenceLatch();
        InferAndApplyTreasureDungeonRole("outside start");
        TreasurePortalOpenerTracker.BeginEntryCycle("outside start");
        TreasurePortalOpenerRelayService.Clear("new treasure cycle");
        var result = ExecutionService.StartDutyFromOutside();
        if (result)
            ReportXaSlaveSkipperLifecycleResult(XaSlaveSkipperService.BeginOwnershipRun());
        PrintStatus(ExecutionService.LastStatus);
        UpdateDtrBar();
        return result;
    }

    public bool StartDutyFromInside()
        => StartDutyFromInside(sweepWithoutExit: false);

    private bool StartRaidDutyFromInside()
    {
        if (UtilityAutomationService.IsRunning || InnEntryService.IsRunning)
            return false;
        DutyContextService.Update(Configuration.PluginEnabled);
        return ExecutionService.CanStartRaidDuty(DutyContextService.Current)
               && StartDutyFromInside(sweepWithoutExit: false, raidStart: true);
    }

    internal bool StartDutyFromInside(bool sweepWithoutExit, bool raidStart = false)
    {
        if (raidStart && (UtilityAutomationService.IsRunning || InnEntryService.IsRunning
            || !ExecutionService.CanStartRaidDuty(DutyContextService.Current)))
            return false;
        if (!raidStart)
        {
            DutyContextService.Update(Configuration.PluginEnabled);
            ExecutionService.InvalidateRaidCountdownForOperator(DutyContextService.Current);
        }
        if (RejectDutyOwnershipRequest("Start Inside"))
            return false;
        pendingRemoteJsonOwnedDutyRestart?.Cancel();

        DisableAutoDutyForDutyStart();
        QueueDutyOwnershipRemoteUpdate();
        TreasurePortalOpenerTracker.BeginEntryCycle("inside start", preserveRecentDirectOpener: true);
        InferAndApplyTreasureDungeonRole("inside start", resetFollowerProgressForOwnership: true);
        var result = raidStart
            ? !UtilityAutomationService.IsRunning && !InnEntryService.IsRunning
              && ExecutionService.StartRaidDutyFromInside(DutyContextService.Current)
            : ExecutionService.StartDutyFromInside(DutyContextService.Current, sweepWithoutExit);
        if (result)
        {
            ReportXaSlaveSkipperLifecycleResult(XaSlaveSkipperService.BeginOwnershipRun());
            RememberOwnedTreasureRoleInference(DutyContextService.Current, OwnershipMode.OwnedStartInside);
            WriteTreasureDutyRecoveryMarker(DutyContextService.Current, "inside start", force: true);
        }
        PrintStatus(ExecutionService.LastStatus);
        UpdateDtrBar();
        return result;
    }

    private void DisableAutoDutyForDutyStart()
    {
        if (!Configuration.DisableAutoDutyOnStart)
            return;
        if (!GameInteractionHelper.TrySendChatCommand(CommandManager, "/xldisableplugin AutoDuty", Log))
            Log.Warning("[ADS] Failed to dispatch automatic AutoDuty disable command; continuing duty start.");
    }

    private bool IsTextAdvanceEnabled()
    {
        try
        {
            return PluginInterface.GetIpcSubscriber<bool>("TextAdvance.IsEnabled").InvokeFunc();
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "[ADS][Skipper] TextAdvance.IsEnabled was unavailable.");
            return false;
        }
    }

    private bool IsXaSlaveAvailable()
    {
        try
        {
            return PluginInterface.InstalledPlugins.Any(plugin =>
                plugin.IsLoaded
                && string.Equals(plugin.InternalName, "XASlave", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[ADS][Skipper] XA Slave availability check failed.");
            return false;
        }
    }

    public bool ResumeDutyFromInside()
    {
        DutyContextService.Update(Configuration.PluginEnabled);
        ExecutionService.InvalidateRaidCountdownForOperator(DutyContextService.Current);
        if (RejectDutyOwnershipRequest("Resume"))
            return false;
        pendingRemoteJsonOwnedDutyRestart?.Cancel();

        QueueDutyOwnershipRemoteUpdate();
        TreasurePortalOpenerTracker.BeginEntryCycle("inside resume", preserveRecentDirectOpener: true);
        InferAndApplyTreasureDungeonRole("inside resume");
        var result = ExecutionService.ResumeDutyFromInside(DutyContextService.Current);
        if (result)
        {
            ReportXaSlaveSkipperLifecycleResult(XaSlaveSkipperService.BeginOwnershipRun());
            RememberOwnedTreasureRoleInference(DutyContextService.Current, OwnershipMode.OwnedResumeInside);
            WriteTreasureDutyRecoveryMarker(DutyContextService.Current, "inside resume", force: true);
        }
        PrintStatus(ExecutionService.LastStatus);
        UpdateDtrBar();
        return result;
    }

    public bool LeaveDuty()
        => LeaveDuty(raidManaged: false);

    private bool LeaveRaidDuty() => LeaveDuty(raidManaged: true);

    private bool LeaveDuty(bool raidManaged)
    {
        pendingRemoteJsonOwnedDutyRestart?.Cancel();
        DutyContextService.Update(Configuration.PluginEnabled);
        if (!raidManaged)
            ExecutionService.InvalidateRaidCountdownForOperator(DutyContextService.Current);
        if (RejectAutomationActionInExcludedTerritory("Duty leave"))
            return false;

        var shouldClearTreasureFollow =
            ExecutionService.TreasureDungeonRole == TreasureDungeonRole.Follower ||
            BossModMultiboxFollowService.FollowerMovementOwnedByBmrai ||
            BossModMultiboxFollowService.BmraiFollowCommandAccepted == true ||
            BossModMultiboxFollowService.CleanupPending;

        var result = raidManaged
            ? ExecutionService.LeaveRaidDuty(DutyContextService.Current)
            : ExecutionService.LeaveDuty(DutyContextService.Current,
                ExecutionService.AreTreasureCoffersEnabled(DutyContextService.Current));
        TreasurePortalOpenerTracker.ClearPendingOpener("leave duty");
        TreasurePortalOpenerRelayService.Clear("leave duty");
        BossModMultiboxFollowService.Clear("leave duty request", shouldClearTreasureFollow);
        if (result)
            TreasureFollowerDutyExitMonitorService.Disarm("ADS leave duty request");
        PrintStatus(ExecutionService.LastStatus);
        UpdateDtrBar();
        return result;
    }

    public bool StartInnEntry()
    {
        if (RejectAutomationActionInExcludedTerritory("Inn entry"))
            return false;

        if (UtilityAutomationService.IsRunning)
        {
            PrintStatus($"Inn entry not started: {UtilityAutomationService.ActiveTaskName} is active.");
            return false;
        }

        var result = InnEntryService.StartManualEntry();
        PrintStatus(result ? InnEntryService.StatusMessage : $"Inn entry not started: {InnEntryService.StatusMessage}");
        return result;
    }

    public void StopOwnership()
    {
        DutyContextService.Update(Configuration.PluginEnabled);
        ExecutionService.InvalidateRaidCountdownForOperator(DutyContextService.Current);
        StopOwnership(null);
    }

    private void StopOwnership(string? idleStatus, bool stopRelicTest = true)
    {
        pendingRemoteJsonOwnedDutyRestart?.Cancel();
        if (stopRelicTest)
            RelicPurchaseTestService.Stop();
        var stoppedInn = InnEntryService.IsRunning;
        var stoppedUtility = UtilityAutomationService.IsRunning;
        DebugStrafeService.Release("ADS stop");
        ExecutionService.Stop(DutyContextService.Current, idleStatus);
        BmrReflectionService.ReleaseDutyPolicy();
        ReportXaSlaveSkipperLifecycleResult(XaSlaveSkipperService.Synchronize(ExecutionService.CurrentMode));
        ResetOwnedTreasureRoleInferenceLatch();
        ClearTreasureDutyRecoveryMarker("ownership stop");
        TreasurePortalOpenerTracker.ClearPendingOpener("ownership stop");
        TreasurePortalOpenerRelayService.Clear("ownership stop");
        BossModMultiboxFollowService.Clear("ownership stop");
        TreasureFollowerDutyExitMonitorService.Disarm("ownership stop");
        InnEntryService.Cancel("operator stop");
        gearSalePreviewWindow?.CloseSelection();
        UtilityAutomationService.Cancel("operator stop");
        var stoppedText = stoppedInn || stoppedUtility
            ? $" Stopped manual automation: {string.Join(", ", new[]
            {
                stoppedInn ? "enterinn" : string.Empty,
                stoppedUtility ? "utility" : string.Empty,
            }.Where(static value => !string.IsNullOrWhiteSpace(value)))}."
            : string.Empty;
        PrintStatus($"{ExecutionService.LastStatus}{stoppedText}");
        UpdateDtrBar();
    }

    public bool StartSelfRepair()
    {
        if (!CanStartManualUtility("self-repair"))
            return false;

        var result = UtilityAutomationService.StartSelfRepair();
        PrintStatus(result ? UtilityAutomationService.StatusMessage : $"Self-repair not started: {UtilityAutomationService.StatusMessage}");
        return result;
    }

    public bool StartNpcRepair(bool scheduled = false)
    {
        if (!CanStartManualUtility("NPC repair"))
            return false;

        var result = UtilityAutomationService.StartNpcRepair(scheduled);
        PrintStatus(result ? UtilityAutomationService.StatusMessage : $"NPC repair not started: {UtilityAutomationService.StatusMessage}");
        return result;
    }

    public bool StartNpcRepairNoInn()
        => StartNpcRepairNoInn(null);

    public bool StartNpcRepairNoInn(string? destination)
    {
        if (destination != null && !UtilityAutomationService.TryGetInnDestination(destination, out _, out _))
        {
            PrintStatus("Unknown repair city. Use uldah, gridania, limsa, ishgard, crystarium, sharlayan, or tuliyollal.");
            return false;
        }
        if (!CanStartManualUtility("NPC repair without inn fallback"))
            return false;

        var result = UtilityAutomationService.StartNpcRepairNoInn(destination);
        PrintStatus(result ? UtilityAutomationService.StatusMessage : $"NPC repair not started: {UtilityAutomationService.StatusMessage}");
        return result;
    }

    public bool StartNpcRepairYesInn(string? destination = null)
    {
        if (destination != null && !UtilityAutomationService.TryGetInnDestination(destination, out _, out _))
        {
            PrintStatus("Unknown inn destination. Use uldah, gridania, limsa, ishgard, crystarium, sharlayan, or tuliyollal.");
            return false;
        }
        if (!CanStartManualUtility("NPC repair and inn room return"))
            return false;

        var result = UtilityAutomationService.StartNpcRepairYesInn(destination);
        PrintStatus(result ? UtilityAutomationService.StatusMessage : $"NPC repair not started: {UtilityAutomationService.StatusMessage}");
        return result;
    }

    public bool StartNpcRepairNoTeleportNoInn()
    {
        if (!CanStartManualUtility("NPC repair without inn fallback or teleport"))
            return false;

        var result = UtilityAutomationService.StartNpcRepairNoTeleportNoInn();
        PrintStatus(result ? UtilityAutomationService.StatusMessage : $"NPC repair not started: {UtilityAutomationService.StatusMessage}");
        return result;
    }

    public bool StartRepair(string mode, bool scheduled = false)
    {
        var normalized = NormalizeRepairMode(mode);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            PrintStatus("Repair mode must be self, npc, npc-yes-inn[-city], npc-no-inn[-city], or npc-no-teleport-no-inn.");
            return false;
        }

        return normalized switch
        {
            "self" => StartSelfRepair(),
            "npc" => StartNpcRepair(scheduled),
            "npc-yes-inn" => StartNpcRepairYesInn(),
            "npc-no-inn" => StartNpcRepairNoInn(),
            "npc-no-teleport-no-inn" => StartNpcRepairNoTeleportNoInn(),
            _ when normalized.StartsWith("npc-no-inn-", StringComparison.Ordinal)
                => StartNpcRepairNoInn(normalized["npc-no-inn-".Length..]),
            _ => StartNpcRepairYesInn(normalized["npc-yes-inn-".Length..]),
        };
    }

    public bool StartExtractMateria()
    {
        if (!CanStartManualUtility("materia extraction"))
            return false;

        var result = UtilityAutomationService.StartExtractMateria();
        PrintStatus(result ? UtilityAutomationService.StatusMessage : $"Materia extraction not started: {UtilityAutomationService.StatusMessage}");
        return result;
    }

    public bool StartDesynthFromInventory()
        => StartDesynth("inventory-only");

    public bool StartDesynth(string mode)
    {
        if (RejectAutomationActionInExcludedTerritory("Desynthesis"))
            return false;

        if (!DesynthPolicyService.TryParseMode(mode, out var parsedMode))
        {
            PrintStatus("Desynthesis mode must be configured, all, whitelist, last-duty, skillups, inventory-only, everywhere-skip-gearsets, or everywhere.");
            return false;
        }

        // IPC may arrive after duty exit but before ADS's next framework duty-context tick.
        DesynthDutyLedgerStore.Update(
            Condition[ConditionFlag.BoundByDuty] || Condition[ConditionFlag.BoundByDuty56]
                || Condition[ConditionFlag.BoundByDuty95],
            ClientState.TerritoryType,
            Configuration.DesynthSource == DesynthSource.LastDutyGains,
            CaptureRegularInventoryCounts);

        if (!CanStartManualUtility($"{mode} desynthesis"))
            return false;

        var result = UtilityAutomationService.StartDesynth(parsedMode);
        PrintStatus(result ? UtilityAutomationService.StatusMessage : $"Desynthesis not started: {UtilityAutomationService.StatusMessage}");
        return result;
    }

    /// <summary>
    /// Toggle shop reuse across consecutive purchases. Returns the value that is now in effect.
    /// </summary>
    /// <remarks>
    /// While on, a successful purchase leaves its shop open so the next purchase from the same shop
    /// skips navigate/interact/open. Turning it back OFF closes whatever it left standing, which is the
    /// supported way to end a chain -- CancelUtility cannot, because every cancel path early-returns
    /// unless a run is active and a held shop only exists once the run is terminal. A failed run still
    /// closes its own UI. See ShopPurchaseRunner.KeepShopOpen.
    /// </remarks>
    public bool SetShopKeepOpen(bool enabled)
    {
        UtilityAutomationService.ShopKeepOpen = enabled;
        if (!enabled && UtilityAutomationService.ReleaseHeldShopUi())
            Log.Information("[ADS][Shop] Closed the shop left open by shop reuse.");
        return UtilityAutomationService.ShopKeepOpen;
    }

    public bool StartShopPurchase(uint itemId, int quantity)
        => StartShopPurchaseCore(itemId, quantity, null, null, null);

    public bool StartGilShopPurchase(string operationId, uint itemId, int quantity)
    {
        if (string.IsNullOrWhiteSpace(operationId) || operationId.Length > 128)
            return RejectShopPurchaseStart("A correlated purchase requires a nonempty operation ID of at most 128 characters.");
        return StartShopPurchaseCore(itemId, quantity, new ShopCurrencyIdentity(ShopCurrencyKind.Gil, 1), null, null, operationId: operationId);
    }

    public bool StartGuardedShopPurchase(string requestJson, Func<string, bool> authorize)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(authorize);
            using var document = JsonDocument.Parse(requestJson);
            var root = document.RootElement;
            var operationId = root.GetProperty("operationId").GetString();
            var claimCertificates = root.TryGetProperty("claimAchievementCertificates", out var claim) && claim.GetBoolean();
            if (string.IsNullOrWhiteSpace(operationId) || operationId.Length > 128 ||
                !root.GetProperty("itemId").TryGetUInt32(out var itemId) || itemId == 0 ||
                !Enum.TryParse<ShopCurrencyKind>(root.GetProperty("currencyKind").GetString(), true, out var kind) ||
                !Enum.IsDefined(kind) || !root.GetProperty("currencyItemId").TryGetUInt32(out var currencyItemId) || currencyItemId == 0)
                return RejectShopPurchaseStart("Guarded purchase requires an operation ID, item and exact currency identity.");
            bool Guard(ShopPurchaseCheckpoint checkpoint) => authorize(JsonSerializer.Serialize(new
            {
                operationId, checkpoint.ItemId, checkpoint.Quantity, checkpoint.ItemCountBefore,
                currencyKind = checkpoint.Currency.Kind.ToString(), currencyItemId = checkpoint.Currency.ItemId,
                checkpoint.CurrencyBefore, checkpoint.CurrencyCost,
            }, ShopStatusJsonOptions));
            return StartShopPurchaseCore(itemId, 1, new ShopCurrencyIdentity(kind, currencyItemId),
                checkpoint =>
                {
                    if (!Guard(checkpoint)) throw new InvalidOperationException("The purchase owner did not authorize the verified quote.");
                }, _ => { }, Guard, operationId, claimAchievementCertificates: claimCertificates);
        }
        catch (Exception ex)
        {
            return RejectShopPurchaseStart($"Invalid guarded purchase: {ex.Message}");
        }
    }

    public bool StartCurrencyShopPurchase(string requestJson)
    {
        if (!ShopPurchaseRequest.TryParseCurrencyJson(requestJson, out var request, out var currency, out var error))
            return RejectShopPurchaseStart(error);
        return StartShopPurchaseCore(request.ItemId, request.Quantity, currency, null, null,
            operationId: request.OperationId, maximumCurrencySpend: request.MaximumCurrencySpend,
            allowTravel: request.AllowTravel, keepShopOpen: request.KeepShopOpen);
    }

    public bool StartCompanyActionPurchase(string operationId, uint actionId, int quantity)
    {
        if (string.IsNullOrWhiteSpace(operationId) || operationId.Length > 128 || quantity is < 1 or > 16)
            return RejectShopPurchaseStart("Company action purchasing requires an operation ID and a quantity between 1 and 16.");
        return StartShopPurchaseCore(actionId, quantity,
            new ShopCurrencyIdentity(ShopCurrencyKind.FreeCompanyCredit, 0), null, null,
            operationId: operationId, companyAction: true);
    }

    public bool StartNpcSale(string operationId, bool localOnly)
    {
        if (AutomationTerritoryPolicy.IsNpcSaleExcludedTerritory(ClientState.TerritoryType,
                DutyContextService.Current.TerritoryTypeId, localOnly))
            return UtilityAutomationService.RejectNpcSaleStart(operationId, AutomationTerritoryPolicy.InactiveStatus);
        if (ExecutionService.IsOwned)
            return UtilityAutomationService.RejectNpcSaleStart(operationId, "ADS owns active duty execution.");
        if (InnEntryService.IsRunning)
            return UtilityAutomationService.RejectNpcSaleStart(operationId, "ADS inn entry is running.");
        return UtilityAutomationService.StartNpcSale(operationId, localOnly);
    }

    public bool CancelShopPurchase(string operationId)
    {
        var status = UtilityAutomationService.ShopPurchaseStatus;
        return !string.IsNullOrWhiteSpace(operationId) && status.OperationId == operationId
            && (status.Running ? CancelUtility() : UtilityAutomationService.ReleaseHeldShopUi(operationId));
    }

    internal bool StartRelicPurchase(uint itemId, Action<ShopPurchaseCheckpoint> beforeSubmit, Action<ShopPurchaseCheckpoint> verified)
        => StartShopPurchaseCore(itemId, 1, RelicPurchaseTestService.Currency, beforeSubmit, verified);

    private bool StartShopPurchaseCore(uint itemId, int quantity, ShopCurrencyIdentity? currency,
        Action<ShopPurchaseCheckpoint>? beforeSubmit, Action<ShopPurchaseCheckpoint>? verified,
        Func<ShopPurchaseCheckpoint, bool>? confirmationGuard = null, string? operationId = null, bool companyAction = false,
        bool claimAchievementCertificates = false, long? maximumCurrencySpend = null, bool allowTravel = true,
        bool keepShopOpen = false)
    {
        if (RejectAutomationActionInExcludedTerritory("Shop purchase"))
            return currency.HasValue ? RejectShopPurchaseStart(AutomationTerritoryPolicy.InactiveStatus) : false;

        if (!ShopPurchaseRequest.TryCreate(itemId, quantity, out var request, out var error))
            return RejectShopPurchaseStart(error);
        request = request with { OperationId = operationId, CompanyAction = companyAction,
            ClaimAchievementCertificates = claimAchievementCertificates, MaximumCurrencySpend = maximumCurrencySpend,
            AllowTravel = allowTravel, KeepShopOpen = keepShopOpen };
        if (ExecutionService.IsOwned)
            return RejectShopPurchaseStart("Cannot start shop purchasing while ADS owns active duty execution.");
        if (InnEntryService.IsRunning)
            return RejectShopPurchaseStart("Cannot start shop purchasing while /ads enterinn is running.");

        var result = currency.HasValue
            ? beforeSubmit != null
                ? UtilityAutomationService.StartShopPurchase(request, currency.Value, beforeSubmit, verified!, confirmationGuard)
                : UtilityAutomationService.StartShopPurchase(request, currency.Value)
            : UtilityAutomationService.StartShopPurchase(request);
        PrintStatus(result
            ? UtilityAutomationService.StatusMessage
            : $"Shop purchase not started: {UtilityAutomationService.ShopPurchaseStatus.LastStartError}");
        return result;
    }

    internal bool StartShopListBatch(out string status, Guid? rowId = null)
    {
        if (AutomationTerritoryPolicy.IsAutomationExcludedTerritory(ClientState.TerritoryType)
            || AutomationTerritoryPolicy.IsAutomationExcludedTerritory(DutyContextService.Current.TerritoryTypeId))
        {
            status = $"Shop-list purchasing is unavailable: {AutomationTerritoryPolicy.InactiveStatus}";
            PrintStatus(status);
            return false;
        }
        if (ExecutionService.IsOwned)
        {
            status = "Cannot start shop-list purchasing while ADS owns active duty execution.";
            PrintStatus(status);
            return false;
        }
        if (InnEntryService.IsRunning)
        {
            status = "Cannot start shop-list purchasing while /ads enterinn is running.";
            PrintStatus(status);
            return false;
        }

        var result = ShopListService.TryStartBatch(out status, rowId);
        PrintStatus(result ? status : $"Shop list not started: {status}");
        return result;
    }

    public string StartShopListPresetJson(string requestJson)
    {
        if (AutomationTerritoryPolicy.IsAutomationExcludedTerritory(ClientState.TerritoryType)
            || AutomationTerritoryPolicy.IsAutomationExcludedTerritory(DutyContextService.Current.TerritoryTypeId))
        {
            return ShopListService.RejectShopListPresetStartJson(
                requestJson,
                $"Shop-list purchasing is unavailable: {AutomationTerritoryPolicy.InactiveStatus}");
        }

        return ShopListService.StartShopListPresetJson(requestJson);
    }

    public bool RejectShopPurchaseStart(string message)
    {
        UtilityAutomationService.RejectShopPurchaseStart(message);
        PrintStatus($"Shop purchase not started: {message}");
        return false;
    }

    public bool CancelUtility()
    {
        var wasRunning = UtilityAutomationService.IsRunning;
        gearSalePreviewWindow?.CloseSelection();
        RelicPurchaseTestService.Stop();
        UtilityAutomationService.Cancel("IPC/operator request");
        return wasRunning;
    }

    public bool SelectDesynthPreset(string name, out string error)
    {
        var preset = DesynthPresetStore.Presets.FirstOrDefault(x => string.Equals(x.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (preset == null)
        {
            error = $"Preset '{name}' was not found.";
            return false;
        }

        Configuration.DesynthActivePreset = preset.Name;
        SaveConfiguration();
        error = string.Empty;
        return true;
    }

    public bool DeleteDesynthPreset(string name, out string error)
    {
        if (!DesynthPresetStore.Delete(name, out error))
            return false;

        if (string.Equals(Configuration.DesynthActivePreset, name, StringComparison.OrdinalIgnoreCase))
        {
            Configuration.DesynthActivePreset = DesynthPresetStore.DefaultPresetName;
            SaveConfiguration();
        }

        return true;
    }

    public bool RenameDesynthPreset(string name, string newName, out string error)
    {
        var wasActive = string.Equals(Configuration.DesynthActivePreset, name, StringComparison.OrdinalIgnoreCase);
        if (!DesynthPresetStore.Rename(name, newName, out error))
            return false;

        if (wasActive)
        {
            Configuration.DesynthActivePreset = DesynthPresetStore.Get(newName).Name;
            SaveConfiguration();
        }

        return true;
    }

    public bool TryMutateActiveDesynthPresetItem(string value, bool add, out string error)
    {
        if (!TryResolveDesynthItemId(value, out var itemId))
        {
            error = $"Could not resolve item '{value}' by ID or exact name.";
            return false;
        }

        return add
            ? DesynthPresetStore.AddItem(Configuration.DesynthActivePreset, itemId, out error)
            : DesynthPresetStore.RemoveItem(Configuration.DesynthActivePreset, itemId, out error);
    }

    public bool ImportDesynthPresetsRaw(string value, out string error)
    {
        if (!DesynthPresetStore.ImportRaw(value, out error))
            return false;
        NormalizeActiveDesynthPreset();
        return true;
    }

    public bool ImportDesynthPresetsBase64(string value, out string error)
    {
        if (!DesynthPresetStore.ImportBase64(value, out error))
            return false;
        NormalizeActiveDesynthPreset();
        return true;
    }

    public bool ImportDesynthPresetsClipboard(string value, out string error)
    {
        if (!DesynthPresetStore.ImportClipboard(value, out error))
            return false;
        NormalizeActiveDesynthPreset();
        return true;
    }

    public string GetCapabilitiesJson()
        => AdsOperatorApiService.GetCapabilitiesJson();

    private string GetDutyMaturityJson(uint territoryTypeId, uint contentFinderConditionId)
        => Framework.IsInFrameworkUpdateThread
            ? DutyMaturityIpc.Query(DutyCatalogService.Entries, territoryTypeId, contentFinderConditionId)
            : Framework.RunOnFrameworkThread(() =>
                DutyMaturityIpc.Query(DutyCatalogService.Entries, territoryTypeId, contentFinderConditionId))
                .GetAwaiter().GetResult();

    public string Invoke(string action, string payloadJson)
        => AdsOperatorApiService.Invoke(action, payloadJson);

    public string GetConfigurationJson()
        => AdsOperatorApiService.GetConfigurationJson();

    public string PatchConfigurationJson(string patchJson)
        => AdsOperatorApiService.PatchConfigurationJson(patchJson);

    public string GetDesynthStatusJson()
        => JsonSerializer.Serialize(new
        {
            running = UtilityAutomationService.IsDesynthRunning,
            mode = UtilityAutomationService.ActiveDesynthModeName,
            source = UtilityAutomationService.ActiveDesynthSourceName,
            scope = UtilityAutomationService.ActiveDesynthScopeName,
            preset = UtilityAutomationService.ActiveDesynthPresetName,
            ledgerStatus = DesynthDutyLedgerStore.LastStatus,
            eligible = UtilityAutomationService.DesynthEligibleCount,
            completed = UtilityAutomationService.DesynthCompletedCount,
            status = UtilityAutomationService.StatusMessage,
            success = UtilityAutomationService.LastDesynthSuccessMessage,
            failure = UtilityAutomationService.LastDesynthFailureMessage,
        });

    public string GetExtractMateriaStatusJson()
        => JsonSerializer.Serialize(new
        {
            running = UtilityAutomationService.IsExtractMateriaRunning,
            done = UtilityAutomationService.ExtractMateriaDone,
            succeeded = UtilityAutomationService.ExtractMateriaSucceeded,
            status = UtilityAutomationService.ExtractMateriaStatusMessage,
            success = UtilityAutomationService.ExtractMateriaSuccessMessage,
            failure = UtilityAutomationService.ExtractMateriaFailureMessage,
            completedAtUtc = UtilityAutomationService.ExtractMateriaCompletedUtc == DateTime.MinValue
                ? null
                : UtilityAutomationService.ExtractMateriaCompletedUtc.ToString("O"),
        });

    public string GetShopPurchaseStatusJson()
        => JsonSerializer.Serialize(UtilityAutomationService.ShopPurchaseStatus, ShopStatusJsonOptions);

    public bool TryResolveDesynthItemId(string value, out uint itemId)
    {
        if (uint.TryParse(value?.Trim(), out itemId) && itemId > 0)
        {
            itemId = DesynthPolicyService.NormalizeBaseItemId(itemId);
            return true;
        }

        var name = value?.Trim() ?? string.Empty;
        var match = DataManager.GetExcelSheet<Lumina.Excel.Sheets.Item>()
            .FirstOrDefault(x => x.Name.ToString().Equals(name, StringComparison.OrdinalIgnoreCase));
        itemId = match.RowId;
        return itemId > 0;
    }

    private void NormalizeActiveDesynthPreset()
    {
        if (DesynthPresetStore.Presets.Any(x => string.Equals(x.Name, Configuration.DesynthActivePreset, StringComparison.OrdinalIgnoreCase)))
            return;

        Configuration.DesynthActivePreset = DesynthPresetStore.DefaultPresetName;
        SaveConfiguration();
    }

    public bool IsDutyOwned()
        => DutyOwnershipPolicy.IsDutyOwned(
            DutyContextService.Current.InInstancedDuty,
            ExecutionService.CurrentMode);

    public string GetStatusJson()
        => JsonSerializer.Serialize(
            new
            {
                pluginEnabled = Configuration.PluginEnabled,
                holdStartupRotation = ObjectPriorityRuleService.HoldStartupRotation,
                considerTreasureCoffers = ExecutionService.AreTreasureCoffersEnabled(DutyContextService.Current),
                frameworkHitchProfilerEnabled = Configuration.FrameworkHitchProfilerEnabled,
                lootMode = ExecutionService.GetEffectiveLootMode(DutyContextService.Current).ToString(),
                lootGlamourNeedingEnabled = Configuration.LootGlamourNeedingEnabled,
                lootRegistrableNeedingEnabled = Configuration.LootRegistrableNeedingEnabled,
                lootStatus = LootAutomationService.Status,
                processDialogRulesOutsideOwnedDuty = Configuration.ProcessDialogRulesOutsideOwnedDuty,
                higherLowerVfxDataminingEnabled = Configuration.HigherLowerVfxDataminingEnabled,
                reflection = BmrReflectionService.CaptureStatusPayload(),
                version = PluginInfo.GetVersion(),
                lastFrameworkSlowUpdateMs = !Configuration.FrameworkHitchProfilerEnabled || lastFrameworkSlowUpdateUtc == DateTime.MinValue
                    ? null
                    : (double?)lastFrameworkSlowUpdateMs,
                lastFrameworkSlowUpdateSection = !Configuration.FrameworkHitchProfilerEnabled || lastFrameworkSlowUpdateUtc == DateTime.MinValue
                    ? string.Empty
                    : lastFrameworkSlowUpdateSection,
                lastFrameworkSlowUpdateUtc = !Configuration.FrameworkHitchProfilerEnabled || lastFrameworkSlowUpdateUtc == DateTime.MinValue
                    ? null
                    : lastFrameworkSlowUpdateUtc.ToString("O"),
                lastFrameworkSlowUpdateContext = Configuration.FrameworkHitchProfilerEnabled
                    ? lastFrameworkSlowUpdateContext
                    : null,
                lastUiSlowDrawMs = !Configuration.FrameworkHitchProfilerEnabled || lastUiSlowDrawUtc == DateTime.MinValue
                    ? null
                    : (double?)lastUiSlowDrawMs,
                lastUiSlowDrawUtc = !Configuration.FrameworkHitchProfilerEnabled || lastUiSlowDrawUtc == DateTime.MinValue
                    ? null
                    : lastUiSlowDrawUtc.ToString("O"),
                ownershipMode = ExecutionService.CurrentMode.ToString(),
                executionPhase = ExecutionService.CurrentPhase.ToString(),
                interactionVbmPauseActive = ExecutionService.IsInteractionVbmPauseActive,
                interactionVbmPauseStatus = ExecutionService.InteractionVbmPauseStatus,
                executionStatus = ExecutionService.LastStatus,
                completionTreasureSweep = ExecutionService.CompletionTreasureSweepWithoutExitDuty is { } sweepDuty
                    ? new
                    {
                        territoryTypeId = sweepDuty.Territory,
                        contentFinderConditionId = sweepDuty.Content,
                        withoutExit = true,
                        completed = ExecutionService.CompletionTreasureSweepCompleted,
                    }
                    : null,
                treasureDungeonRole = ExecutionService.TreasureDungeonRoleDisplayName,
                treasureDungeonRoleBehavior = ExecutionService.TreasureDungeonRole.ToString(),
                effectiveTreasureDungeonRole = DungeonFrontierService.EffectiveTreasureDungeonRole.ToString(),
                treasureDungeonRoleSource = ExecutionService.TreasureDungeonRoleSource,
                treasureDungeonRoleDetail = ExecutionService.TreasureDungeonRoleDetail,
                treasurePortalOpenerSource = TreasurePortalOpenerTracker.Current?.Source ?? string.Empty,
                treasurePortalOpenerName = TreasurePortalOpenerTracker.Current?.OpenerName ?? string.Empty,
                treasurePortalOpenerPartySlot = TreasurePortalOpenerTracker.Current?.PartySlot,
                treasurePortalOpenerObjectId = FormatOptionalId(TreasurePortalOpenerTracker.Current?.GameObjectId),
                treasurePortalOpenerEntityId = FormatOptionalId(TreasurePortalOpenerTracker.Current?.EntityId),
                treasurePortalOpenerContentId = FormatOptionalId(TreasurePortalOpenerTracker.Current?.ContentId),
                treasurePortalOpenerAgeSeconds = TreasurePortalOpenerTracker.CurrentAgeSeconds,
                treasureFollowTargetName = TreasurePortalOpenerTracker.Current?.OpenerName ?? string.Empty,
                treasureFollowTargetSlot = TreasurePortalOpenerTracker.Current?.PartySlot,
                treasureFollowTargetSource = TreasurePortalOpenerTracker.Current?.Source ?? string.Empty,
                treasureFollowTargetContentId = FormatOptionalId(TreasurePortalOpenerTracker.Current?.ContentId),
                treasureFollowTargetLocal = TreasurePortalOpenerTracker.Current?.IsLocalOpener,
                treasurePortalInteractionWitnessSource = TreasurePortalOpenerTracker.LastInteractionWitnessSource,
                treasurePortalInteractionWitnessName = TreasurePortalOpenerTracker.LastInteractionWitnessName,
                treasurePortalInteractionWitnessTarget = TreasurePortalOpenerTracker.LastInteractionWitnessTarget,
                treasurePortalInteractionWitnessAgeSeconds = TreasurePortalOpenerTracker.LastInteractionWitnessAgeSeconds,
                treasurePortalRelayStatus = TreasurePortalOpenerTracker.RelayStatus,
                treasurePortalFallbackEligibleAtUtc = TreasurePortalOpenerTracker.FallbackEligibleAtUtc?.ToString("O"),
                treasurePortalFallbackRemainingSeconds = TreasurePortalOpenerTracker.FallbackRemainingSeconds,
                treasurePortalFallbackReason = TreasurePortalOpenerTracker.FallbackReason,
                treasurePortalFollowApplied = BossModMultiboxFollowService.FollowApplied,
                treasurePortalFollowLeaderContentId = FormatOptionalId(BossModMultiboxFollowService.FollowLeaderContentId),
                treasurePortalFollowMethod = BossModMultiboxFollowService.FollowMethod,
                treasurePortalFollowStatus = BossModMultiboxFollowService.FollowStatus,
                bmraiFollowCommandMethod = BossModMultiboxFollowService.BmraiFollowCommandMethod,
                bmraiFollowCommandText = BossModMultiboxFollowService.BmraiFollowCommandText,
                bmraiFollowCommandAccepted = BossModMultiboxFollowService.BmraiFollowCommandAccepted,
                bmraiFollowCommandAtUtc = BossModMultiboxFollowService.BmraiFollowCommandAtUtc?.ToString("O"),
                bmraiFollowCommandStatus = BossModMultiboxFollowService.BmraiFollowCommandStatus,
                bmraiFollowCommandTargetName = BossModMultiboxFollowService.BmraiFollowCommandTargetName,
                bmraiFollowCommandTargetSlot = BossModMultiboxFollowService.BmraiFollowCommandTargetSlot,
                bmraiFollowCommandTargetContentId = FormatOptionalId(BossModMultiboxFollowService.BmraiFollowCommandTargetContentId),
                bmraiFollowCommandTargetSource = BossModMultiboxFollowService.BmraiFollowCommandTargetSource,
                treasureFollowerMovementOwnedByBmrai = BossModMultiboxFollowService.FollowerMovementOwnedByBmrai,
                treasureFollowerMovementStatus = BossModMultiboxFollowService.FollowerMovementStatus,
                treasureFollowerAutoMoveAssistStatus = TreasureFollowerAutoMoveAssistService.Status,
                treasureFollowerAutoMoveAssistTargetName = TreasureFollowerAutoMoveAssistService.TargetName,
                treasureFollowerAutoMoveAssistDistanceXz = TreasureFollowerAutoMoveAssistService.DistanceXz,
                treasureFollowerAutoMoveAssistCommandSentAtUtc = TreasureFollowerAutoMoveAssistService.CommandSentAtUtc?.ToString("O"),
                treasureDutyRecoveryKey = Configuration.TreasureDutyRecoveryKey,
                treasureDutyRecoveryUtc = Configuration.TreasureDutyRecoveryUtc == DateTime.MinValue
                    ? string.Empty
                    : Configuration.TreasureDutyRecoveryUtc.ToString("O"),
                treasureDutyRecoveryRole = Configuration.TreasureDutyRecoveryRole,
                bmraiTreasureFollowCleanupPending = Configuration.BmraiTreasureFollowCleanupPending,
                treasureFollowerDutyExitMonitorArmed = TreasureFollowerDutyExitMonitorService.Armed,
                treasureFollowerDutyExitMonitorCleanupSent = TreasureFollowerDutyExitMonitorService.CleanupSent,
                treasureFollowerDutyExitMonitorStatus = TreasureFollowerDutyExitMonitorService.Status,
                treasureFollowerDutyExitMonitorArmedAtUtc = TreasureFollowerDutyExitMonitorService.ArmedAtUtc?.ToString("O"),
                treasureFollowerDutyExitMonitorCleanupSentAtUtc = TreasureFollowerDutyExitMonitorService.CleanupSentAtUtc?.ToString("O"),
                treasureFollowerDutyExitMonitorDutyKey = TreasureFollowerDutyExitMonitorService.DutyKey,
                treasureFollowerDutyExitMonitorSource = TreasureFollowerDutyExitMonitorService.Source,
                frontierRouteSource = DungeonFrontierService.CurrentTreasureRouteSource,
                frontierRouteKey = DungeonFrontierService.CurrentTarget?.Key,
                treasureFollowerRouteHoldReason = DungeonFrontierService.TreasureFollowerRouteHoldReason,
                treasureFollowerEntryMapOpenerRoleActive = DungeonFrontierService.TreasureFollowerEntryMapOpenerRoleActive,
                treasureFollowerEntryProofDutyKey = DungeonFrontierService.TreasureFollowerEntryProofDutyKey,
                treasureFollowerHeldCandidateKey = DungeonFrontierService.TreasureFollowerHeldCandidateKey,
                treasureFollowerHeldCandidateName = DungeonFrontierService.TreasureFollowerHeldCandidateName,
                treasureFollowerHeldCandidateTransitObserved = DungeonFrontierService.TreasureFollowerHeldCandidateTransitObserved,
                treasureFollowerLastFailedCandidateKey = DungeonFrontierService.TreasureFollowerLastFailedCandidateKey,
                treasureFollowerLastFailedCandidateReason = DungeonFrontierService.TreasureFollowerLastFailedCandidateReason,
                treasureFollowerRoomProofSource = DungeonFrontierService.TreasureFollowerRoomProofSource,
                treasureFollowerDoorAttemptStage = DungeonFrontierService.TreasureFollowerDoorAttemptStage,
                treasureFollowerDoorAttemptRoom = DungeonFrontierService.TreasureFollowerDoorAttemptRoom,
                treasureFollowerDoorAttemptGroup = DungeonFrontierService.TreasureFollowerDoorAttemptGroup,
                treasureFollowerDoorChaseGateState = DungeonFrontierService.TreasureFollowerDoorChaseGateState,
                treasureFollowerDoorChaseGateRoomIndex = DungeonFrontierService.TreasureFollowerDoorChaseGateRoomIndex,
                treasureFollowerDoorChaseGateTransitionSeenActive = DungeonFrontierService.TreasureFollowerDoorChaseGateTransitionSeenActive,
                treasureFollowerDoorChaseGateSettleRemainingSeconds = DungeonFrontierService.TreasureFollowerDoorChaseGateSettleRemainingSeconds,
                treasureFollowerDoorChaseHoldActive = DungeonFrontierService.TreasureFollowerDoorChaseHoldActive,
                treasureFollowerRoomRetryCooldownRemainingSeconds = DungeonFrontierService.TreasureFollowerRoomRetryCooldownRemainingSeconds,
                treasureFollowerCofferSeekRoomIndex = DungeonFrontierService.TreasureFollowerCofferSeekRoomIndex,
                treasureFollowerCofferSeekState = DungeonFrontierService.TreasureFollowerCofferSeekStateName,
                treasureFollowerCofferSeekTargetKey = DungeonFrontierService.TreasureFollowerCofferSeekTargetKey,
                treasureFollowerCofferSeekTargetName = DungeonFrontierService.TreasureFollowerCofferSeekTargetName,
                treasureFollowerCofferSeekTargetPosition = DungeonFrontierService.TreasureFollowerCofferSeekTargetPosition is { } cofferSeekPosition
                    ? BuildPositionPayload(cofferSeekPosition)
                    : null,
                treasureFollowerCofferSeekReached = DungeonFrontierService.TreasureFollowerCofferSeekReached,
                treasureFollowerCofferSeekAttempted = DungeonFrontierService.TreasureFollowerCofferSeekAttempted,
                treasureFollowerCofferSeekLastReason = DungeonFrontierService.TreasureFollowerCofferSeekLastReason,
                treasureFollowerDoorFollowThroughActive = ExecutionService.TreasureFollowerDoorFollowThroughActive,
                treasureFollowerDoorFollowThroughCandidateKey = ExecutionService.TreasureFollowerDoorFollowThroughCandidateKey,
                treasureFollowerDoorFollowThroughCandidateName = ExecutionService.TreasureFollowerDoorFollowThroughCandidateName,
                treasureFollowerDoorFollowThroughTarget = ExecutionService.TreasureFollowerDoorFollowThroughTarget,
                treasureFollowerDoorFollowThroughStage = ExecutionService.TreasureFollowerDoorFollowThroughStage,
                treasureFollowerPostTransitSettleRemainingSeconds = ExecutionService.TreasureFollowerPostTransitSettleRemainingSeconds,
                liveTreasureDoorCandidateCount = DungeonFrontierService.LiveTreasureDoorCandidateCount,
                dialogVisible = DialogAutomationService.DialogVisible,
                dialogPrompt = DialogAutomationService.DialogPrompt,
                dialogRule = DialogAutomationService.DialogRule,
                dialogStatus = DialogAutomationService.DialogStatus,
                dialogLastAction = DialogAutomationService.DialogLastAction,
                dialogLastFailure = DialogAutomationService.DialogLastFailure,
                dialogLastActionAtUtc = DialogAutomationService.DialogLastActionAtUtc == DateTime.MinValue
                    ? null
                    : DialogAutomationService.DialogLastActionAtUtc.ToString("O"),
                higherLowerAutomation = HigherLowerAutomationService.CaptureDebugState(),
                manualDestinationTarget = ExecutionService.CurrentManualDestinationTarget,
                manualDestinationDistance = ExecutionService.CurrentManualDestinationDistance,
                manualDestinationLastProgressAgeSeconds = ExecutionService.ManualDestinationLastProgressAgeSeconds,
                manualDestinationLastGhostReason = DungeonFrontierService.LastGhostedManualDestinationReason,
                utilityRunning = UtilityAutomationService.IsRunning,
                utilitySuppressesGenericYesNo = UtilityAutomationService.SuppressesGenericYesNo,
                utilityTask = UtilityAutomationService.ActiveTaskName,
                utilityMode = UtilityAutomationService.ActiveModeName,
                utilityStatus = UtilityAutomationService.StatusMessage,
                utilityLastSuccess = UtilityAutomationService.LastSuccessMessage,
                utilityLastFailure = UtilityAutomationService.LastFailureMessage,
                utilityCompletedAtUtc = UtilityAutomationService.LastCompletionUtc == DateTime.MinValue
                    ? null
                    : UtilityAutomationService.LastCompletionUtc.ToString("O"),
                utilityExclusive = UtilityAutomationService.IsRunning,
                desynthMode = UtilityAutomationService.ActiveDesynthModeName,
                desynthSource = UtilityAutomationService.ActiveDesynthSourceName,
                desynthScope = UtilityAutomationService.ActiveDesynthScopeName,
                desynthPreset = UtilityAutomationService.ActiveDesynthPresetName,
                desynthLedgerStatus = DesynthDutyLedgerStore.LastStatus,
                desynthEligible = UtilityAutomationService.DesynthEligibleCount,
                desynthCompleted = UtilityAutomationService.DesynthCompletedCount,
                desynthFailure = UtilityAutomationService.LastDesynthFailureMessage,
                duty = DutyContextService.Current.CurrentDuty?.EnglishName,
                territoryTypeId = DutyContextService.Current.TerritoryTypeId,
                mapId = DutyContextService.Current.MapId,
                contentFinderConditionId = DutyContextService.Current.ContentFinderConditionId,
                inInstancedDuty = DutyContextService.Current.InInstancedDuty,
                hasCatalogMetadata = DutyContextService.Current.HasCatalogMetadata,
                dutyCategory = DutyContextService.Current.CurrentDuty?.Category.ToString(),
                supportLevel = DutyContextService.Current.CurrentDuty?.SupportLevel.ToString(),
                clearanceStatus = DutyContextService.Current.CurrentDuty?.ClearanceStatus.ToString(),
                unsafeTransition = DutyContextService.Current.IsUnsafeTransition,
                mounted = DutyContextService.Current.Mounted,
            },
            JsonOptions);

    public string GetCurrentAnalysisJson()
        => JsonSerializer.Serialize(
            new
            {
                plannerMode = ObjectivePlannerService.Current.Mode.ToString(),
                objectiveKind = ObjectivePlannerService.Current.ObjectiveKind.ToString(),
                objective = ObjectivePlannerService.Current.Objective,
                explanation = ObjectivePlannerService.Current.Explanation,
                executionPhase = ExecutionService.CurrentPhase.ToString(),
                interactionVbmPauseActive = ExecutionService.IsInteractionVbmPauseActive,
                interactionVbmPauseStatus = ExecutionService.InteractionVbmPauseStatus,
                executionStatus = ExecutionService.LastStatus,
                treasureDungeonRole = ExecutionService.TreasureDungeonRoleDisplayName,
                treasureDungeonRoleBehavior = ExecutionService.TreasureDungeonRole.ToString(),
                treasureDungeonRoleSource = ExecutionService.TreasureDungeonRoleSource,
                treasureDungeonRoleDetail = ExecutionService.TreasureDungeonRoleDetail,
                treasurePortalOpenerSource = TreasurePortalOpenerTracker.Current?.Source ?? string.Empty,
                treasurePortalOpenerName = TreasurePortalOpenerTracker.Current?.OpenerName ?? string.Empty,
                treasurePortalOpenerPartySlot = TreasurePortalOpenerTracker.Current?.PartySlot,
                treasurePortalOpenerObjectId = FormatOptionalId(TreasurePortalOpenerTracker.Current?.GameObjectId),
                treasurePortalOpenerEntityId = FormatOptionalId(TreasurePortalOpenerTracker.Current?.EntityId),
                treasurePortalOpenerContentId = FormatOptionalId(TreasurePortalOpenerTracker.Current?.ContentId),
                treasurePortalOpenerAgeSeconds = TreasurePortalOpenerTracker.CurrentAgeSeconds,
                treasureFollowTargetName = TreasurePortalOpenerTracker.Current?.OpenerName ?? string.Empty,
                treasureFollowTargetSlot = TreasurePortalOpenerTracker.Current?.PartySlot,
                treasureFollowTargetSource = TreasurePortalOpenerTracker.Current?.Source ?? string.Empty,
                treasureFollowTargetContentId = FormatOptionalId(TreasurePortalOpenerTracker.Current?.ContentId),
                treasureFollowTargetLocal = TreasurePortalOpenerTracker.Current?.IsLocalOpener,
                treasurePortalInteractionWitnessSource = TreasurePortalOpenerTracker.LastInteractionWitnessSource,
                treasurePortalInteractionWitnessName = TreasurePortalOpenerTracker.LastInteractionWitnessName,
                treasurePortalInteractionWitnessTarget = TreasurePortalOpenerTracker.LastInteractionWitnessTarget,
                treasurePortalInteractionWitnessAgeSeconds = TreasurePortalOpenerTracker.LastInteractionWitnessAgeSeconds,
                treasurePortalRelayStatus = TreasurePortalOpenerTracker.RelayStatus,
                treasurePortalFallbackEligibleAtUtc = TreasurePortalOpenerTracker.FallbackEligibleAtUtc?.ToString("O"),
                treasurePortalFallbackRemainingSeconds = TreasurePortalOpenerTracker.FallbackRemainingSeconds,
                treasurePortalFallbackReason = TreasurePortalOpenerTracker.FallbackReason,
                treasurePortalFollowApplied = BossModMultiboxFollowService.FollowApplied,
                treasurePortalFollowLeaderContentId = FormatOptionalId(BossModMultiboxFollowService.FollowLeaderContentId),
                treasurePortalFollowMethod = BossModMultiboxFollowService.FollowMethod,
                treasurePortalFollowStatus = BossModMultiboxFollowService.FollowStatus,
                bmraiFollowCommandMethod = BossModMultiboxFollowService.BmraiFollowCommandMethod,
                bmraiFollowCommandText = BossModMultiboxFollowService.BmraiFollowCommandText,
                bmraiFollowCommandAccepted = BossModMultiboxFollowService.BmraiFollowCommandAccepted,
                bmraiFollowCommandAtUtc = BossModMultiboxFollowService.BmraiFollowCommandAtUtc?.ToString("O"),
                bmraiFollowCommandStatus = BossModMultiboxFollowService.BmraiFollowCommandStatus,
                bmraiFollowCommandTargetName = BossModMultiboxFollowService.BmraiFollowCommandTargetName,
                bmraiFollowCommandTargetSlot = BossModMultiboxFollowService.BmraiFollowCommandTargetSlot,
                bmraiFollowCommandTargetContentId = FormatOptionalId(BossModMultiboxFollowService.BmraiFollowCommandTargetContentId),
                bmraiFollowCommandTargetSource = BossModMultiboxFollowService.BmraiFollowCommandTargetSource,
                treasureFollowerMovementOwnedByBmrai = BossModMultiboxFollowService.FollowerMovementOwnedByBmrai,
                treasureFollowerMovementStatus = BossModMultiboxFollowService.FollowerMovementStatus,
                treasureFollowerAutoMoveAssistStatus = TreasureFollowerAutoMoveAssistService.Status,
                treasureFollowerAutoMoveAssistTargetName = TreasureFollowerAutoMoveAssistService.TargetName,
                treasureFollowerAutoMoveAssistDistanceXz = TreasureFollowerAutoMoveAssistService.DistanceXz,
                treasureFollowerAutoMoveAssistCommandSentAtUtc = TreasureFollowerAutoMoveAssistService.CommandSentAtUtc?.ToString("O"),
                treasureDutyRecoveryKey = Configuration.TreasureDutyRecoveryKey,
                treasureDutyRecoveryUtc = Configuration.TreasureDutyRecoveryUtc == DateTime.MinValue
                    ? string.Empty
                    : Configuration.TreasureDutyRecoveryUtc.ToString("O"),
                treasureDutyRecoveryRole = Configuration.TreasureDutyRecoveryRole,
                bmraiTreasureFollowCleanupPending = Configuration.BmraiTreasureFollowCleanupPending,
                treasureFollowerDutyExitMonitorArmed = TreasureFollowerDutyExitMonitorService.Armed,
                treasureFollowerDutyExitMonitorCleanupSent = TreasureFollowerDutyExitMonitorService.CleanupSent,
                treasureFollowerDutyExitMonitorStatus = TreasureFollowerDutyExitMonitorService.Status,
                dialogVisible = DialogAutomationService.DialogVisible,
                dialogPrompt = DialogAutomationService.DialogPrompt,
                dialogRule = DialogAutomationService.DialogRule,
                dialogStatus = DialogAutomationService.DialogStatus,
                higherLowerVfxDataminingEnabled = Configuration.HigherLowerVfxDataminingEnabled,
                higherLowerAutomation = HigherLowerAutomationService.CaptureDebugState(),
                mounted = DutyContextService.Current.Mounted,
                targetName = ObjectivePlannerService.Current.TargetName,
                targetGameObjectId = ObjectivePlannerService.Current.TargetGameObjectId,
                targetDistance = ObjectivePlannerService.Current.TargetDistance,
                targetVerticalDelta = ObjectivePlannerService.Current.TargetVerticalDelta,
                capturedAtUtc = ObjectivePlannerService.Current.CapturedAtUtc,
                mapId = DutyContextService.Current.MapId,
                frontier = new
                {
                    mode = DungeonFrontierService.CurrentMode.ToString(),
                    treasureDungeonRole = DungeonFrontierService.TreasureDungeonRoleDisplayName,
                    treasureDungeonRoleBehavior = DungeonFrontierService.TreasureDungeonRole.ToString(),
                    effectiveTreasureDungeonRole = DungeonFrontierService.EffectiveTreasureDungeonRole.ToString(),
                    treasureDungeonRoleSource = DungeonFrontierService.TreasureDungeonRoleSource,
                    treasureDungeonRoleDetail = DungeonFrontierService.TreasureDungeonRoleDetail,
                    treasureFollowerRetryCycle = DungeonFrontierService.TreasureFollowerRetryCycle,
                    treasureFollowerRouteHoldReason = DungeonFrontierService.TreasureFollowerRouteHoldReason,
                    treasureFollowerEntryMapOpenerRoleActive = DungeonFrontierService.TreasureFollowerEntryMapOpenerRoleActive,
                    treasureFollowerEntryProofDutyKey = DungeonFrontierService.TreasureFollowerEntryProofDutyKey,
                    treasureFollowerHeldCandidateKey = DungeonFrontierService.TreasureFollowerHeldCandidateKey,
                    treasureFollowerHeldCandidateName = DungeonFrontierService.TreasureFollowerHeldCandidateName,
                    treasureFollowerHeldCandidateTransitObserved = DungeonFrontierService.TreasureFollowerHeldCandidateTransitObserved,
                    treasureFollowerLastFailedCandidateKey = DungeonFrontierService.TreasureFollowerLastFailedCandidateKey,
                    treasureFollowerLastFailedCandidateReason = DungeonFrontierService.TreasureFollowerLastFailedCandidateReason,
                    treasureFollowerRoomProofSource = DungeonFrontierService.TreasureFollowerRoomProofSource,
                    treasureFollowerDoorAttemptStage = DungeonFrontierService.TreasureFollowerDoorAttemptStage,
                    treasureFollowerDoorAttemptRoom = DungeonFrontierService.TreasureFollowerDoorAttemptRoom,
                    treasureFollowerDoorAttemptGroup = DungeonFrontierService.TreasureFollowerDoorAttemptGroup,
                    treasureFollowerDoorChaseGateState = DungeonFrontierService.TreasureFollowerDoorChaseGateState,
                    treasureFollowerDoorChaseGateRoomIndex = DungeonFrontierService.TreasureFollowerDoorChaseGateRoomIndex,
                    treasureFollowerDoorChaseGateTransitionSeenActive = DungeonFrontierService.TreasureFollowerDoorChaseGateTransitionSeenActive,
                    treasureFollowerDoorChaseGateSettleRemainingSeconds = DungeonFrontierService.TreasureFollowerDoorChaseGateSettleRemainingSeconds,
                    treasureFollowerDoorChaseHoldActive = DungeonFrontierService.TreasureFollowerDoorChaseHoldActive,
                    treasureFollowerRoomRetryCooldownRemainingSeconds = DungeonFrontierService.TreasureFollowerRoomRetryCooldownRemainingSeconds,
                    treasureFollowerCofferSeekRoomIndex = DungeonFrontierService.TreasureFollowerCofferSeekRoomIndex,
                    treasureFollowerCofferSeekState = DungeonFrontierService.TreasureFollowerCofferSeekStateName,
                    treasureFollowerCofferSeekTargetKey = DungeonFrontierService.TreasureFollowerCofferSeekTargetKey,
                    treasureFollowerCofferSeekTargetName = DungeonFrontierService.TreasureFollowerCofferSeekTargetName,
                    treasureFollowerCofferSeekTargetPosition = DungeonFrontierService.TreasureFollowerCofferSeekTargetPosition is { } frontierCofferSeekPosition
                        ? BuildPositionPayload(frontierCofferSeekPosition)
                        : null,
                    treasureFollowerCofferSeekReached = DungeonFrontierService.TreasureFollowerCofferSeekReached,
                    treasureFollowerCofferSeekAttempted = DungeonFrontierService.TreasureFollowerCofferSeekAttempted,
                    treasureFollowerCofferSeekLastReason = DungeonFrontierService.TreasureFollowerCofferSeekLastReason,
                    treasureFollowerDoorFollowThroughActive = ExecutionService.TreasureFollowerDoorFollowThroughActive,
                    treasureFollowerDoorFollowThroughCandidateKey = ExecutionService.TreasureFollowerDoorFollowThroughCandidateKey,
                    treasureFollowerDoorFollowThroughCandidateName = ExecutionService.TreasureFollowerDoorFollowThroughCandidateName,
                    treasureFollowerDoorFollowThroughTarget = ExecutionService.TreasureFollowerDoorFollowThroughTarget,
                    treasureFollowerDoorFollowThroughStage = ExecutionService.TreasureFollowerDoorFollowThroughStage,
                    treasureFollowerPostTransitSettleRemainingSeconds = ExecutionService.TreasureFollowerPostTransitSettleRemainingSeconds,
                    liveTreasureDoorCandidateCount = DungeonFrontierService.LiveTreasureDoorCandidateCount,
                    currentTreasureRouteSource = DungeonFrontierService.CurrentTreasureRouteSource,
                    activeMapId = DungeonFrontierService.ActiveMapId,
                    activeMapName = DungeonFrontierService.ActiveMapName,
                    totalPoints = DungeonFrontierService.TotalPoints,
                    visitedPoints = DungeonFrontierService.VisitedPoints,
                    manualMapXzDestinationCount = DungeonFrontierService.ManualMapXzDestinationCount,
                    visitedManualMapXzDestinations = DungeonFrontierService.VisitedManualMapXzDestinations,
                    manualXyzDestinationCount = DungeonFrontierService.ManualXyzDestinationCount,
                    visitedManualXyzDestinations = DungeonFrontierService.VisitedManualXyzDestinations,
                    manualDestinationTarget = ExecutionService.CurrentManualDestinationTarget,
                    manualDestinationDistance = ExecutionService.CurrentManualDestinationDistance,
                    manualDestinationLastProgressAgeSeconds = ExecutionService.ManualDestinationLastProgressAgeSeconds,
                    manualDestinationLastGhostReason = DungeonFrontierService.LastGhostedManualDestinationReason,
                    currentTarget = DungeonFrontierService.CurrentTarget?.Name,
                    currentTargetKey = DungeonFrontierService.CurrentTarget?.Key,
                    currentTargetTreasureRouteSource = DungeonFrontierService.CurrentTarget?.TreasureRouteSource,
                    currentTargetIsLiveTreasureDoorCandidate = DungeonFrontierService.CurrentTarget?.IsLiveTreasureDoorCandidate,
                    currentTargetMapId = DungeonFrontierService.CurrentTarget?.MapId,
                    currentTargetTreasureRoomIndex = DungeonFrontierService.CurrentTarget?.TreasureRoomIndex,
                    currentTargetTreasurePassageGroup = DungeonFrontierService.CurrentTarget?.TreasurePassageGroup,
                    currentTargetPosition = DungeonFrontierService.CurrentTarget is { } frontierPoint
                        ? BuildPositionPayload(frontierPoint.Position)
                        : null,
                    currentTargetMapCoordinates = DungeonFrontierService.CurrentTarget?.MapCoordinates is { } mapCoordinates
                        ? new { x = MathF.Round(mapCoordinates.X, 2), z = MathF.Round(mapCoordinates.Y, 2) }
                        : null,
                    currentTargetWorldCoordinates = DungeonFrontierService.CurrentTarget is { IsManualXyzDestination: true } xyzFrontierPoint
                        ? BuildPositionPayload(xyzFrontierPoint.Position)
                        : null,
                    scoutHeading = DungeonFrontierService.CurrentHeading.HasValue
                        ? BuildPositionPayload(DungeonFrontierService.CurrentHeading.Value)
                        : null,
                },
                observations = new
                {
                    rawLiveMonsterCount = DungeonFrontierService.RawLiveMonsterCount,
                    eligibleMonsterBlockerCount = DungeonFrontierService.EligibleMonsterBlockerCount,
                    gateSuppressedMonsterCount = DungeonFrontierService.GateSuppressedMonsterCount,
                    gateSuppressedMonsterNames = DungeonFrontierService.GateSuppressedMonsterNames,
                    liveMonsters = ObservationMemoryService.Current.LiveMonsters.Select(x => new { x.Name, x.DataId, x.MapId, Position = BuildPositionPayload(x.Position) }),
                    liveFollowTargets = ObservationMemoryService.Current.LiveFollowTargets.Select(x => new { x.Name, x.DataId, x.MapId, Position = BuildPositionPayload(x.Position) }),
                    monsterGhosts = ObservationMemoryService.Current.MonsterGhosts.Select(x => new { x.Name, x.DataId, x.MapId, Position = BuildPositionPayload(x.Position) }),
                    liveInteractables = ObservationMemoryService.Current.LiveInteractables.Select(x => new { x.Name, x.DataId, x.MapId, Position = BuildPositionPayload(x.Position), classification = x.Classification.ToString() }),
                    interactableGhosts = ObservationMemoryService.Current.InteractableGhosts.Select(x => new { x.Name, x.DataId, x.MapId, Position = BuildPositionPayload(x.Position), classification = x.Classification.ToString(), ghostReason = x.GhostReason.ToString() }),
                },
            },
            JsonOptions);

    public string GetHigherLowerLiveProbeJson()
        => JsonSerializer.Serialize(
            new
            {
                liveProbe = TreasureHighLowDiagnosticService.CaptureLiveProbe(),
                vfxDataminingEnabled = Configuration.HigherLowerVfxDataminingEnabled,
                automation = HigherLowerAutomationService.CaptureDebugState(),
            },
            JsonOptions);

    public void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Log.Warning(ex, $"[ADS] Failed to open URL: {url}");
        }
    }

    public void OpenPath(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Log.Warning(ex, $"[ADS] Failed to open path: {path}");
        }
    }

    public void RevealPathInExplorer(string path)
    {
        try
        {
            var fullPath = Path.GetFullPath(path);
            var startInfo = new ProcessStartInfo
            {
                FileName = "explorer.exe",
                UseShellExecute = true,
            };
            if (File.Exists(fullPath))
                startInfo.ArgumentList.Add("/select,");
            startInfo.ArgumentList.Add(File.Exists(fullPath) || Directory.Exists(fullPath)
                ? fullPath
                : Path.GetDirectoryName(fullPath) ?? fullPath);
            Process.Start(startInfo);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, $"[ADS] Failed to reveal path in Explorer: {path}");
        }
    }

    public void PrintStatus(string message)
        => ChatGui.Print($"[ADS] {message}");

    internal static string NormalizeRepairMode(string? mode)
    {
        var normalized = (mode ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.StartsWith("npc-yes-inn-", StringComparison.Ordinal)
            && UtilityAutomationService.TryGetInnDestination(normalized["npc-yes-inn-".Length..], out _, out _))
            return normalized;
        if (normalized.StartsWith("npc-no-inn-", StringComparison.Ordinal)
            && UtilityAutomationService.TryGetInnDestination(normalized["npc-no-inn-".Length..], out _, out _))
            return normalized;
        return normalized switch
        {
            "self" or "selfrepair" or "self-repair" => "self",
            "npc" or "npcrepair" or "npc-repair" => "npc",
            "npc-yes-inn" or "npcyesinn" or "yesinn" or "yes-inn" => "npc-yes-inn",
            "npc-no-inn" or "npcnoinn" or "noinn" or "no-inn" => "npc-no-inn",
            "npc-no-teleport-no-inn" or "npc-no-tp-no-inn" or "npc-no-inn-no-tp" or "npcrepair-no-teleport-no-inn" => "npc-no-teleport-no-inn",
            _ => string.Empty,
        };
    }

    private static object BuildPositionPayload(System.Numerics.Vector3 value)
        => new
        {
            x = MathF.Round(value.X, 2),
            y = MathF.Round(value.Y, 2),
            z = MathF.Round(value.Z, 2),
        };

    private static string FormatOptionalId(ulong? value)
        => value.HasValue ? value.Value.ToString(CultureInfo.InvariantCulture) : string.Empty;

    private void QueueDutyOwnershipRemoteUpdate()
        => RemoteJsonUpdateService.TryStartStaleUpdate("duty ownership");

    private void ApplyTreasureDungeonRole(
        TreasureDungeonRoleInference inference,
        string reason,
        bool resetFollowerProgressForOwnership = false)
    {
        ExecutionService.SetTreasureDungeonRole(inference);
        DungeonFrontierService.SetTreasureDungeonRole(inference, resetFollowerProgressForOwnership);
        Log.Information(
            $"[ADS] Treasure role {reason}: display={inference.DisplayName}, behavior={inference.Role}, source={inference.Source}, character='{inference.CharacterKey}'. {inference.Detail}");
    }

    private void InferAndApplyTreasureDungeonRole(string reason, bool resetFollowerProgressForOwnership = false)
    {
        var inference = TreasureDungeonRoleDetector.Infer();
        ApplyTreasureDungeonRole(inference, $"inference for {reason}", resetFollowerProgressForOwnership);
    }

    private void UpdateDutyRoleSegmentation()
    {
        var context = DutyContextService.Current;
        var supportedTreasureTerritory = TreasureDungeonData.IsSupportedDutyTerritory(context.TerritoryTypeId);
        if (TreasureDungeonRoleInference.IsStableRegularDuty(context, supportedTreasureTerritory))
        {
            if (ExecutionService.TreasureDungeonRole != TreasureDungeonRole.Regular)
            {
                var inferred = TreasureDungeonRoleDetector.Infer();
                var regular = TreasureDungeonRoleInference.SegmentForDuty(inferred, context, supportedTreasureTerritory);
                ApplyTreasureDungeonRole(regular, "stable regular duty classification");
            }

            if (BossModMultiboxFollowService.EnterRegularDuty($"entering regular duty '{context.CurrentDuty!.EnglishName}'"))
            {
                TreasurePortalOpenerTracker.ClearPendingOpener("regular duty entry");
                TreasurePortalOpenerRelayService.Clear("regular duty entry");
            }

            return;
        }

        var stableNonRegularContext = context.IsLoggedIn
                                      && !context.IsUnsafeTransition
                                      && (!context.InInstancedDuty || IsSupportedTreasureDutyContext(context));
        if (!stableNonRegularContext
            || (!BossModMultiboxFollowService.RegularDutyActive
                && ExecutionService.TreasureDungeonRole != TreasureDungeonRole.Regular))
        {
            return;
        }

        BossModMultiboxFollowService.LeaveRegularDuty(
            context.InInstancedDuty ? "entering treasure duty" : "leaving duty");
        TreasurePortalOpenerTracker.BeginEntryCycle("regular duty exit");
        InferAndApplyTreasureDungeonRole(
            context.InInstancedDuty ? "stable treasure duty after regular duty" : "stable outside state after regular duty");
    }

    private void EnsureTreasureDungeonRoleInferredForOwnedDuty()
    {
        var context = DutyContextService.Current;
        var ownershipMode = ExecutionService.CurrentMode;
        if (ownershipMode is not (OwnershipMode.OwnedStartOutside or OwnershipMode.OwnedStartInside or OwnershipMode.OwnedResumeInside)
            || !context.PluginEnabled
            || !context.IsLoggedIn
            || !context.InInstancedDuty)
        {
            if (ownershipMode is not (OwnershipMode.OwnedStartOutside or OwnershipMode.OwnedStartInside or OwnershipMode.OwnedResumeInside))
                ResetOwnedTreasureRoleInferenceLatch();
            return;
        }

        var dutyKey = GetDutyKey(context);
        if (dutyKey == 0
            || (lastOwnedTreasureRoleInferenceDutyKey == dutyKey
                && lastOwnedTreasureRoleInferenceMode == ownershipMode))
        {
            return;
        }

        InferAndApplyTreasureDungeonRole(
            $"{ownershipMode} first owned duty tick",
            resetFollowerProgressForOwnership: ownershipMode is OwnershipMode.OwnedStartOutside or OwnershipMode.OwnedStartInside);
        RememberOwnedTreasureRoleInference(context, ownershipMode);
    }

    private void RememberOwnedTreasureRoleInference(DutyContextSnapshot context, OwnershipMode ownershipMode)
    {
        lastOwnedTreasureRoleInferenceDutyKey = GetDutyKey(context);
        lastOwnedTreasureRoleInferenceMode = ownershipMode;
    }

    private void ResetOwnedTreasureRoleInferenceLatch()
    {
        lastOwnedTreasureRoleInferenceDutyKey = 0;
        lastOwnedTreasureRoleInferenceMode = OwnershipMode.Idle;
    }

    private static uint GetDutyKey(DutyContextSnapshot context)
        => context.TerritoryTypeId != 0
            ? context.TerritoryTypeId
            : context.ContentFinderConditionId;

    private static string BuildTreasureDutyRecoveryKey(DutyContextSnapshot context)
        => $"{context.TerritoryTypeId.ToString(CultureInfo.InvariantCulture)}:{context.ContentFinderConditionId.ToString(CultureInfo.InvariantCulture)}";

    private static bool IsSupportedTreasureDutyContext(DutyContextSnapshot context)
        => context.InInstancedDuty
           && (context.CurrentDuty?.Category == DutyCategory.TreasureDungeon
               || TreasureDungeonData.IsSupportedDutyTerritory(context.TerritoryTypeId));

    private bool ShouldRunHigherLowerHeavyWork(DutyContextSnapshot context)
    {
        if (!IsSupportedTreasureDutyContext(context))
            return false;

        var runtime = TreasureHighLowDiagnosticService.CaptureRuntimeState();
        if (runtime.Active)
            return true;

        var lastSignalUtc = TreasureHighLowDiagnosticService.LastHigherLowerSignalUtc;
        return lastSignalUtc != DateTime.MinValue
               && DateTime.UtcNow - lastSignalUtc <= HigherLowerRecentSignalWindow;
    }

    private bool IsActiveTreasureDutyOwnershipMode()
        => ExecutionService.CurrentMode is OwnershipMode.OwnedStartOutside or OwnershipMode.OwnedStartInside or OwnershipMode.OwnedResumeInside;

    private bool HasTreasureDutyRecoveryMarker()
        => !string.IsNullOrWhiteSpace(Configuration.TreasureDutyRecoveryKey);

    private bool IsTreasureDutyRecoveryStale()
    {
        if (Configuration.TreasureDutyRecoveryUtc == DateTime.MinValue)
            return true;

        var age = DateTime.UtcNow - Configuration.TreasureDutyRecoveryUtc;
        return age > TreasureDutyRecoveryTtl || age < -TimeSpan.FromMinutes(5);
    }

    private bool TreasureDutyRecoveryMatchesCurrentContext(DutyContextSnapshot context)
    {
        var currentKey = BuildTreasureDutyRecoveryKey(context);
        if (string.Equals(Configuration.TreasureDutyRecoveryKey, currentKey, StringComparison.Ordinal))
            return true;

        var parts = Configuration.TreasureDutyRecoveryKey.Split(':', 2);
        if (parts.Length != 2
            || !uint.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var territoryTypeId)
            || !uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var contentFinderConditionId))
        {
            return false;
        }

        return territoryTypeId == context.TerritoryTypeId
               && (contentFinderConditionId == 0
                   || context.ContentFinderConditionId == 0
                   || contentFinderConditionId == context.ContentFinderConditionId);
    }

    private void WriteTreasureDutyRecoveryMarker(DutyContextSnapshot context, string reason, bool force = false)
    {
        if (!IsActiveTreasureDutyOwnershipMode()
            || !context.PluginEnabled
            || !context.IsLoggedIn
            || !IsSupportedTreasureDutyContext(context))
        {
            return;
        }

        var now = DateTime.UtcNow;
        var key = BuildTreasureDutyRecoveryKey(context);
        var role = ExecutionService.TreasureDungeonRole.ToString();
        var keyChanged = !string.Equals(Configuration.TreasureDutyRecoveryKey, key, StringComparison.Ordinal);
        var roleChanged = !string.Equals(Configuration.TreasureDutyRecoveryRole, role, StringComparison.Ordinal);
        var shouldRefreshTime = Configuration.TreasureDutyRecoveryUtc == DateTime.MinValue
                                || now - Configuration.TreasureDutyRecoveryUtc >= TreasureDutyRecoveryRefreshInterval;
        if (!force && !keyChanged && !roleChanged && !shouldRefreshTime)
            return;

        Configuration.TreasureDutyRecoveryKey = key;
        Configuration.TreasureDutyRecoveryUtc = now;
        Configuration.TreasureDutyRecoveryRole = role;
        Configuration.Save();

        if (force || keyChanged || roleChanged)
        {
            Log.Information(
                $"[ADS] Wrote treasure duty recovery marker after {reason}: key={key}, role={role}.");
        }
    }

    private void ClearTreasureDutyRecoveryMarker(string reason)
    {
        if (string.IsNullOrWhiteSpace(Configuration.TreasureDutyRecoveryKey)
            && Configuration.TreasureDutyRecoveryUtc == DateTime.MinValue
            && string.IsNullOrWhiteSpace(Configuration.TreasureDutyRecoveryRole))
        {
            return;
        }

        var previousKey = Configuration.TreasureDutyRecoveryKey;
        Configuration.TreasureDutyRecoveryKey = string.Empty;
        Configuration.TreasureDutyRecoveryUtc = DateTime.MinValue;
        Configuration.TreasureDutyRecoveryRole = string.Empty;
        Configuration.Save();
        Log.Information($"[ADS] Cleared treasure duty recovery marker after {reason}. Previous key={previousKey}.");
    }

    private void TryRecoverTreasureDutyOwnership()
    {
        if (ExecutionService.ReadRaidState(DutyContextService.Current).Enabled)
        {
            treasureDutyRecoveryAttemptedThisLoad = true;
            return;
        }
        if (treasureDutyRecoveryAttemptedThisLoad || !HasTreasureDutyRecoveryMarker())
            return;

        var context = DutyContextService.Current;
        if (!context.PluginEnabled || !context.IsLoggedIn || context.IsUnsafeTransition)
            return;

        if (IsTreasureDutyRecoveryStale())
        {
            treasureDutyRecoveryAttemptedThisLoad = true;
            ClearTreasureDutyRecoveryMarker("stale reload recovery marker");
            return;
        }

        if (!context.InInstancedDuty)
        {
            treasureDutyRecoveryAttemptedThisLoad = true;
            ClearTreasureDutyRecoveryMarker("outside-duty reload cleanup");
            return;
        }

        if (!IsSupportedTreasureDutyContext(context))
        {
            treasureDutyRecoveryAttemptedThisLoad = true;
            ClearTreasureDutyRecoveryMarker("unsupported-duty reload recovery");
            return;
        }

        if (!TreasureDutyRecoveryMatchesCurrentContext(context))
        {
            treasureDutyRecoveryAttemptedThisLoad = true;
            ClearTreasureDutyRecoveryMarker("different-duty reload recovery");
            return;
        }

        treasureDutyRecoveryAttemptedThisLoad = true;
        if (IsActiveTreasureDutyOwnershipMode())
        {
            WriteTreasureDutyRecoveryMarker(context, "already-owned reload recovery", force: true);
            return;
        }

        Log.Information(
            $"[ADS] Recovering owned treasure duty from marker key={Configuration.TreasureDutyRecoveryKey}, storedRole={Configuration.TreasureDutyRecoveryRole}.");
        if (!ResumeDutyFromInside())
            ClearTreasureDutyRecoveryMarker("failed reload recovery");
    }

    private void CleanupTreasureDutyRuntimeOutsideDuty()
    {
        if (DutyContextService.Current.InInstancedDuty)
            return;

        ClearTreasureDutyRecoveryMarker("outside duty");
    }

    private bool ShouldUseTreasureFollowerBmraiFollow()
    {
        var context = DutyContextService.Current;
        if (!IsActiveTreasureDutyOwnershipMode()
            || !context.PluginEnabled
            || !context.IsLoggedIn)
        {
            return false;
        }

        if (ExecutionService.TreasureDungeonRole == TreasureDungeonRole.Follower)
            return true;

        return !context.InInstancedDuty
               && ExecutionService.TreasureDungeonRoleAllowsOutsideBmraiFollow;
    }

    private sealed class RelicPurchaseTestRuntime(Plugin plugin) : IRelicPurchaseTestRuntime
    {
        private UtilityAutomationService Utility => plugin.UtilityAutomationService;
        public ulong CharacterId => ClientState.IsLoggedIn ? PlayerState.ContentId : 0;
        public bool IsReady => CharacterId != 0 && Utility.IsRelicPurchaseReady;
        public string? UnavailableReason =>
            AutomationTerritoryPolicy.IsAutomationExcludedTerritory(ClientState.TerritoryType)
                ? AutomationTerritoryPolicy.InactiveStatus
                : plugin.DutyContextService.Current.InInstancedDuty ? "Leave the duty before testing relic purchases."
                : plugin.ExecutionService.IsOwned || plugin.InnEntryService.IsRunning || Utility.IsRunning
                    ? "Another ADS action is active." : null;
        public ShopPurchaseStatusSnapshot PurchaseStatus => Utility.ShopPurchaseStatus;
        public bool HasPurchaseSubmission => Utility.HasShopPurchaseSubmission;
        public void BeginCleanup()
        {
            plugin.StopOwnership(null, stopRelicTest: false);
            Utility.ReleaseHeldShopUi();
            var stopped = Utility.StopRelicPurchaseNavigation();
            Log.Information("[ADS][RelicTest] Reload/pass navigation cleanup: {Result}.", stopped);
        }
        public string? CleanupBlocker => plugin.InnEntryService.IsRunning ? "inn entry cleanup is still active"
            : Utility.RelicPurchaseCleanupBlocker;
        public void ContinueCleanup() => Utility.ContinueRelicPurchaseCleanup();
        public bool Start(uint itemId, Action<ShopPurchaseCheckpoint> beforeSubmit, Action<ShopPurchaseCheckpoint> verified)
        {
            var expected = RelicPurchaseTestCatalog.Items.Single(item => item.ItemId == itemId);
            var item = DataManager.GetExcelSheet<Lumina.Excel.Sheets.Item>(Dalamud.Game.ClientLanguage.English).GetRowOrDefault(itemId);
            if (item == null || !string.Equals(item.Value.Name.ExtractText(), expected.Name, StringComparison.OrdinalIgnoreCase))
                return plugin.RejectShopPurchaseStart($"Current game data does not match the expected relic item {itemId} ({expected.Name}).");
            return plugin.StartRelicPurchase(itemId, beforeSubmit, verified);
        }
        public void Cancel() => Utility.Cancel("relic purchase test stopped");
        public long ItemCount(uint itemId) => Utility.GetLiveShopItemCount(itemId);
        public long Poetics => Utility.GetAvailableShopCurrency(RelicPurchaseTestService.Currency);
    }

    private unsafe void OnFrameworkUpdate(IFramework framework)
    {
        if (Configuration.PluginEnabled && PlayerState.IsLoaded)
        {
            var timers = FFXIVClientStructs.FFXIV.Client.UI.Misc.InputTimerModule.Instance();
            if (timers != null) timers->AfkTimer = timers->ContentInputTimer = timers->InputTimer = 0;
        }
        var utcNow = DateTime.UtcNow;
        if (utcNow >= nextRemoteJsonStaleCheckUtc)
        {
            nextRemoteJsonStaleCheckUtc = utcNow + RemoteJsonStaleCheckInterval;
            RemoteJsonUpdateService.TryStartStaleUpdate("hourly stale check");
        }

        var frameworkHitchProfilerEnabled = Configuration.FrameworkHitchProfilerEnabled;
        if (!frameworkHitchProfilerEnabled)
            ClearFrameworkHitchState();

        var updateStartedAt = frameworkHitchProfilerEnabled ? Stopwatch.GetTimestamp() : 0;
        var slowestSection = "none";
        var slowestMs = 0d;
        long sectionStartedAt;

        var automationExcludedTerritory = false;
        try
        {
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            else
                sectionStartedAt = 0;
            DutyContextService.Update(Configuration.PluginEnabled);
            var vfxContext = DutyContextService.Current;
            // Collect duty VFX from entry, before the Higher/Lower prompt or runtime probe is active.
            HigherLowerVfxTraceService.SetCaptureScope(vfxContext.TerritoryTypeId, vfxContext.IsLoggedIn
                && (vfxExplorerWindow.IsOpen || vfxContext.CurrentDuty?.Category == DutyCategory.TreasureDungeon
                    || TreasureDungeonData.IsSupportedDutyTerritory(vfxContext.TerritoryTypeId)));
            BmrReflectionService.SetDutyPolicy(DutyContextService.Current, ExecutionService.CurrentMode,
                DutyBmrPolicyService.DisablesBmr(DutyContextService.Current.CurrentDuty));
            BmrReflectionService.UpdateDutyPolicyCleanup();
            DungeonFrontierService.RefreshCutsceneHold(DutyContextService.Current, ExecutionService.AreTreasureCoffersEnabled(DutyContextService.Current));
            automationExcludedTerritory = AutomationTerritoryPolicy.IsAutomationExcludedTerritory(
                DutyContextService.Current.TerritoryTypeId);
            if (automationExcludedTerritory)
            {
                // Only the explicit NPC-sale receipt can run here. Normal duty and
                // utility automation remains parked, including travel aboard a voyage.
                if (UtilityAutomationService.IsNpcSaleRunning
                    && !AutomationTerritoryPolicy.IsNpcSaleExcludedTerritory(ClientState.TerritoryType,
                        DutyContextService.Current.TerritoryTypeId, UtilityAutomationService.IsLocalNpcSaleRunning))
                {
                    UtilityAutomationService.Update();
                    UpdateDtrBar();
                    return;
                }

                if (parkedAutomationExcludedTerritoryId != DutyContextService.Current.TerritoryTypeId)
                {
                    parkedAutomationExcludedTerritoryId = DutyContextService.Current.TerritoryTypeId;
                    StopOwnership(AutomationTerritoryPolicy.InactiveStatus);
                }

                return;
            }

            parkedAutomationExcludedTerritoryId = 0;
            if (ExecutionService.ReleaseDisallowedActivityOwnership(DutyContextService.Current))
                StopOwnership(ExecutionService.LastStatus);

            if (ExecutionService.ReadRaidState(DutyContextService.Current).Enabled)
                pendingRemoteJsonOwnedDutyRestart?.Cancel();
            if (ExecutionService.RefreshRaidProgressionHold(DutyContextService.Current))
            {
                CameraRecoveryService.Release("Raid countdown hold");
                UpdateDtrBar();
                return;
            }

            if (ExecutionService.RefreshDebugReturn(DutyContextService.Current, DebugStrafeService.Enabled, recoverDungeon: true))
            {
                CameraRecoveryService.Release("duty Return settle");
                UpdateDtrBar();
                if (frameworkHitchProfilerEnabled)
                    RecordFrameworkSection(sectionStartedAt, "duty-return-settle", ref slowestSection, ref slowestMs);
                return;
            }

            if (ExecutionService.RefreshCutsceneHold(DutyContextService.Current, Configuration.PluginEnabled))
            {
                CameraRecoveryService.Release("cutscene hold");
                UpdateDtrBar();
                if (frameworkHitchProfilerEnabled)
                    RecordFrameworkSection(sectionStartedAt, "cutscene-hold", ref slowestSection, ref slowestMs);
                return;
            }
            if (ExecutionService.RefreshPhoenixDownRecoveryHold(DutyContextService.Current, Configuration.PluginEnabled))
            {
                ObjectivePlannerService.HoldPhoenixDownRecovery();
                UpdateDtrBar();
                if (frameworkHitchProfilerEnabled)
                    RecordFrameworkSection(sectionStartedAt, "phoenix-recovery-hold", ref slowestSection, ref slowestMs);
                return;
            }
            pendingRemoteJsonOwnedDutyRestart?.Observe(DutyContextService.Current, ExecutionService.CurrentMode);
            ExecutionService.ObserveDutyCompletion(DutyContextService.Current);
            RelicPurchaseTestService.Update();
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "duty-context", ref slowestSection, ref slowestMs);
            TreasureHighLowDiagnosticService.BeginFrameworkTick();
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            SoloDutyLeaveNoticeService.Update(DutyContextService.Current);
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "solo-duty-notice", ref slowestSection, ref slowestMs);
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            CameraRecoveryService.Update(DutyContextService.Current, ExecutionService.IsOwned);
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "camera-recovery", ref slowestSection, ref slowestMs);
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            UpdateObjectExplorerMapFlagMonitor();
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "object-explorer-flag", ref slowestSection, ref slowestMs);
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            DesynthDutyLedgerStore.Update(
                DutyContextService.Current.InInstancedDuty,
                DutyContextService.Current.TerritoryTypeId,
                Configuration.DesynthSource == DesynthSource.LastDutyGains,
                CaptureRegularInventoryCounts);
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "desynth-ledger", ref slowestSection, ref slowestMs);
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            DebugStrafeService.Update(DutyContextService.Current.IsLoggedIn, Configuration.PluginEnabled);
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "debug-strafe", ref slowestSection, ref slowestMs);
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            QueueCompletedRemoteJsonReload();
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "remote-json-complete", ref slowestSection, ref slowestMs);
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            var raidRecoveryDialogHold = ExecutionService.SuppressRaidRecoveryDialogs(DutyContextService.Current);
            DialogAutomationService.Update(
                DutyContextService.Current,
                ExecutionService.CurrentMode,
                Configuration.PluginEnabled,
                Configuration.ProcessDialogRulesOutsideOwnedDuty,
                UtilityAutomationService.SuppressesGenericYesNo
                || raidRecoveryDialogHold,
                raidRecoveryDialogHold ? "Raid mode owns recovery dialogs; Return is manual" : null);
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "dialog", ref slowestSection, ref slowestMs);
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            BmrReflectionService.Update();
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "bmr-reflection", ref slowestSection, ref slowestMs);
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            CleanupTreasureDutyRuntimeOutsideDuty();
            TryRecoverTreasureDutyOwnership();
            EnsureTreasureDungeonRoleInferredForOwnedDuty();
            UpdateDutyRoleSegmentation();
            WriteTreasureDutyRecoveryMarker(DutyContextService.Current, "owned treasure duty tick");
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "duty-housekeeping", ref slowestSection, ref slowestMs);

            if (DutyContextService.Current.IsUnsafeTransition)
            {
                if (frameworkHitchProfilerEnabled)
                    sectionStartedAt = Stopwatch.GetTimestamp();
                ObservationMemoryService.HoldUnsafeTransition();
                DungeonFrontierService.HoldUnsafeTransition(DutyContextService.Current);
                ObjectivePlannerService.Update(
                    DutyContextService.Current,
                    ObservationSnapshot.Empty,
                    ExecutionService.CurrentMode,
                    ExecutionService.AreTreasureCoffersEnabled(DutyContextService.Current));
                ExecutionService.Update(
                    DutyContextService.Current,
                    ObjectivePlannerService.Current,
                    ObservationSnapshot.Empty,
                    Configuration.PluginEnabled,
                    ExecutionService.AreTreasureCoffersEnabled(DutyContextService.Current),
                    DialogAutomationService.DialogStatus,
                    DebugStrafeService.Enabled);
                ReportXaSlaveSkipperLifecycleResult(XaSlaveSkipperService.Synchronize(ExecutionService.CurrentMode));
                TreasureHighLowDiagnosticService.Update(
                    DutyContextService.Current,
                    ObservationSnapshot.Empty,
                    ObjectivePlannerService.Current,
                    DialogAutomationService.DialogStatus);
                TreasureFollowerAutoMoveAssistService.Update(
                    DutyContextService.Current,
                    ExecutionService.TreasureDungeonRole,
                    BossModMultiboxFollowService.FollowerMovementOwnedByBmrai,
                    TreasurePortalOpenerTracker.CurrentOrRecentDirect);
                TreasureFollowerDutyExitMonitorService.Update(
                    DutyContextService.Current,
                    IsSupportedTreasureDutyContext(DutyContextService.Current),
                    ExecutionService.TreasureDungeonRole,
                    ExecutionService.TreasureDungeonRoleDisplayName);
                UpdateDtrBar();
                if (frameworkHitchProfilerEnabled)
                    RecordFrameworkSection(sectionStartedAt, "transition-hold", ref slowestSection, ref slowestMs);
                return;
            }

            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            UpdateJsonReloads();
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "json-reload", ref slowestSection, ref slowestMs);

            var shouldUseTreasureFollowerBmraiFollow = false;
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            shouldUseTreasureFollowerBmraiFollow = ShouldUseTreasureFollowerBmraiFollow();
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "treasure-follow-mode", ref slowestSection, ref slowestMs);
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            HigherLowerServerEventTraceService.Update(DutyContextService.Current);
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "higher-lower-server", ref slowestSection, ref slowestMs);
            var allowHigherLowerHeavyWork = false;
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            allowHigherLowerHeavyWork = ShouldRunHigherLowerHeavyWork(DutyContextService.Current);
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "higher-lower-gate", ref slowestSection, ref slowestMs);
            var treasureInteractionWitness = HigherLowerServerEventTraceService.LastTreasureInteractionWitness;
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            TreasurePortalOpenerSnapshot? followOpener = null;
            if (ExecutionService.TreasureDungeonRole != TreasureDungeonRole.Regular)
            {
                DungeonFrontierService.RecordTreasureInteractionWitness(treasureInteractionWitness);
                var directWitnessOpener = TreasurePortalOpenerTracker.Update(DutyContextService.Current, shouldUseTreasureFollowerBmraiFollow, treasureInteractionWitness);
                if (directWitnessOpener is not null)
                    BossModMultiboxFollowService.ApplyDirectTreasurePortalOpener(
                        directWitnessOpener,
                        DutyContextService.Current,
                        "interaction witness");
                followOpener = TreasurePortalOpenerTracker.CurrentOrRecentDirect;
                if (followOpener is not null)
                {
                    BossModMultiboxFollowService.ReapplyDirectTreasurePortalOpenerIfNeeded(
                        followOpener,
                        DutyContextService.Current,
                        "stable follower duty truth");
                }
            }

            BossModMultiboxFollowService.Update(
                ExecutionService.TreasureDungeonRole,
                ExecutionService.TreasureDungeonRoleDisplayName,
                followOpener,
                shouldUseTreasureFollowerBmraiFollow);
            TreasureFollowerAutoMoveAssistService.Update(
                DutyContextService.Current,
                ExecutionService.TreasureDungeonRole,
                BossModMultiboxFollowService.FollowerMovementOwnedByBmrai,
                followOpener);
            ExecutionService.SetTreasureFollowerBmraiMovementAuthority(
                BossModMultiboxFollowService.FollowerMovementOwnedByBmrai,
                BossModMultiboxFollowService.FollowerMovementStatus);
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "treasure-witness", ref slowestSection, ref slowestMs);
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            TreasureFollowerDutyExitMonitorService.Update(
                DutyContextService.Current,
                IsSupportedTreasureDutyContext(DutyContextService.Current),
                ExecutionService.TreasureDungeonRole,
                ExecutionService.TreasureDungeonRoleDisplayName);
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "td-exit-monitor", ref slowestSection, ref slowestMs);
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            HigherLowerVfxTraceService.Update(DutyContextService.Current, allowHigherLowerHeavyWork, vfxExplorerWindow.IsOpen);
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "higher-lower-vfx", ref slowestSection, ref slowestMs);
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            HigherLowerCardVfxSolverService.Update(DutyContextService.Current, allowHigherLowerHeavyWork);
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "higher-lower-card", ref slowestSection, ref slowestMs);
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            HigherLowerAutomationService.Update(DutyContextService.Current, ExecutionService.CurrentMode, Configuration.PluginEnabled);
            ExecutionService.SetHigherLowerAutomationHold(
                HigherLowerAutomationService.HoldMovement,
                HigherLowerAutomationService.Status,
                HigherLowerAutomationService.BlocksDutyExit,
                HigherLowerAutomationService.LastHigherLowerActivityUtc);
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "higher-lower-auto", ref slowestSection, ref slowestMs);
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            LootAutomationService.Update(DutyContextService.Current, ExecutionService.CurrentMode);
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "loot", ref slowestSection, ref slowestMs);
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            ObservationMemoryService.Update(DutyContextService.Current, ExecutionService.AreTreasureCoffersEnabled(DutyContextService.Current));
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "observation", ref slowestSection, ref slowestMs);
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            DungeonFrontierService.Update(DutyContextService.Current, ObservationMemoryService.Current, ExecutionService.AreTreasureCoffersEnabled(DutyContextService.Current));
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "frontier", ref slowestSection, ref slowestMs);
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            ObjectivePlannerService.Update(
                DutyContextService.Current,
                ObservationMemoryService.Current,
                ExecutionService.CurrentMode,
                ExecutionService.AreTreasureCoffersEnabled(DutyContextService.Current),
                ExecutionService.PreferReturnShortcut);
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "planner", ref slowestSection, ref slowestMs);
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            ExecutionService.Update(
                DutyContextService.Current,
                ObjectivePlannerService.Current,
                ObservationMemoryService.Current,
                Configuration.PluginEnabled,
                ExecutionService.AreTreasureCoffersEnabled(DutyContextService.Current),
                DialogAutomationService.DialogStatus,
                DebugStrafeService.Enabled);
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "execution", ref slowestSection, ref slowestMs);
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            ReportXaSlaveSkipperLifecycleResult(XaSlaveSkipperService.Synchronize(ExecutionService.CurrentMode));
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "xa-slave-skipper", ref slowestSection, ref slowestMs);
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            TreasureHighLowDiagnosticService.Update(
                DutyContextService.Current,
                ObservationMemoryService.Current,
                ObjectivePlannerService.Current,
                DialogAutomationService.DialogStatus);
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "diagnostics", ref slowestSection, ref slowestMs);
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            InnEntryService.Update();
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "inn", ref slowestSection, ref slowestMs);
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            UtilityAutomationService.Update();
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "utility", ref slowestSection, ref slowestMs);
            if (frameworkHitchProfilerEnabled)
                sectionStartedAt = Stopwatch.GetTimestamp();
            UpdateDtrBar();
            if (frameworkHitchProfilerEnabled)
                RecordFrameworkSection(sectionStartedAt, "dtr", ref slowestSection, ref slowestMs);
        }
        finally
        {
            if (frameworkHitchProfilerEnabled)
                ReportFrameworkSlowUpdate(
                    Stopwatch.GetElapsedTime(updateStartedAt, Stopwatch.GetTimestamp()).TotalMilliseconds,
                    slowestSection,
                    slowestMs);
        }
    }

    private void UpdateObjectExplorerMapFlagMonitor()
    {
        if (!objectExplorerWindow.IsOpen && !frontierLabelWindow.IsOpen)
            return;

        var now = DateTime.UtcNow;
        if (now < nextObjectExplorerMapFlagInspectionUtc)
            return;

        nextObjectExplorerMapFlagInspectionUtc = now + ObjectExplorerMapFlagInspectionInterval;
        var observation = MapFlagService.ReadCurrentFlag();
        var decision = mapFlagMonitorPolicy.Observe(observation, now);
        if (decision == MapFlagMonitorDecision.ReportCleared)
            return;

        if (decision != MapFlagMonitorDecision.QueryDestination)
            return;

        var queryAvailable = MapFlagService.TryQueryFlagDestination(out var destination, out var destinationStatus);
        mapFlagMonitorPolicy.RecordQueryResult(
            GetMapFlagDestinationQueryResult(queryAvailable, destination),
            destination,
            destinationStatus,
            now);
    }

    private static MapFlagDestinationQueryResult GetMapFlagDestinationQueryResult(
        bool queryAvailable,
        System.Numerics.Vector3? destination)
        => MapFlagMonitorPolicy.IsFinite(destination)
            ? MapFlagDestinationQueryResult.Resolved
            : queryAvailable
                ? MapFlagDestinationQueryResult.Unresolved
                : MapFlagDestinationQueryResult.Unavailable;

    private void QueueCompletedRemoteJsonReload()
    {
        if (!RemoteJsonUpdateService.TryConsumeCompletedUpdate(out var completion))
            return;

        if (!completion.Success)
        {
            if (completion.ObjectRuleDiskStateMayBePartial)
                ObjectPriorityRuleService.RetainCurrentAfterFailedRemoteUpdate();
            return;
        }

        var batch = new RemoteJsonReloadBatch(completion);
        if (batch.RemainingSteps > 0)
            pendingRemoteJsonReloads.Enqueue(batch);
        Log.Information(completion.ManualUpdate
            ? "[ADS] Manual remote config update completed; queued all five data reloads."
            : $"[ADS] Remote config update completed; queued reload for {string.Join(", ", completion.ChangedFiles)}.");
    }

    internal static IReadOnlyList<RemoteJsonReloadStep> BuildRemoteJsonReloadSteps(RemoteJsonUpdateCompletion completion)
    {
        if (!completion.Success)
            return [];
        if (completion.ManualUpdate)
            return [RemoteJsonReloadStep.ObjectRules, RemoteJsonReloadStep.DialogRules,
                RemoteJsonReloadStep.DutyMaturity, RemoteJsonReloadStep.TreasureRoutes, RemoteJsonReloadStep.DutyBmrPolicy];

        var steps = new List<RemoteJsonReloadStep>();
        foreach (var fileName in completion.ChangedFiles)
        {
            if (RemoteJsonUpdateService.IsObjectRulePath(fileName))
            {
                if (!steps.Contains(RemoteJsonReloadStep.ObjectRules))
                    steps.Add(RemoteJsonReloadStep.ObjectRules);
                continue;
            }

            switch (fileName)
            {
                case RemoteJsonUpdateService.DialogRulesFileName:
                    steps.Add(RemoteJsonReloadStep.DialogRules);
                    break;
                case RemoteJsonUpdateService.DutyMaturityFileName:
                    steps.Add(RemoteJsonReloadStep.DutyMaturity);
                    break;
                case RemoteJsonUpdateService.TreasureRoutesFileName:
                    steps.Add(RemoteJsonReloadStep.TreasureRoutes);
                    break;
                case DutyBmrPolicyService.FileName:
                    steps.Add(RemoteJsonReloadStep.DutyBmrPolicy);
                    break;
            }
        }

        return steps;
    }

    private void UpdateJsonReloads()
    {
        if (ShouldDeferJsonReloads(out var reason))
        {
            if (pendingRemoteJsonReloads.Count > 0 && DateTime.UtcNow >= nextRemoteJsonReloadDeferredLogUtc)
            {
                nextRemoteJsonReloadDeferredLogUtc = DateTime.UtcNow.AddSeconds(5);
                Log.Debug($"[ADS] Deferring {pendingRemoteJsonReloads.Sum(batch => batch.RemainingSteps)} remote config reload step(s): {reason}.");
            }

            return;
        }

        nextRemoteJsonReloadDeferredLogUtc = DateTime.MinValue;
        if (RemoteJsonUpdateService.IsUpdateRunning)
            return;

        if (pendingRemoteJsonReloads.TryPeek(out var batch))
        {
            batch.RunNext(step => RunRemoteJsonReloadStep(step, batch.ManualUpdate));
            if (batch.RemainingSteps == 0)
            {
                pendingRemoteJsonReloads.Dequeue();
                if (ExecutionService.ReadRaidState(DutyContextService.Current).Enabled)
                    pendingRemoteJsonOwnedDutyRestart?.Cancel();
                else if (batch.TryRestart(DutyContextService.Current, ExecutionService.CurrentMode, StopOwnership, StartDutyFromInside))
                    Log.Information("[ADS] Manual Update reloaded all data and restarted the owned duty with Stop -> Start Inside.");
            }
            return;
        }

        if (!RemoteJsonUpdateService.ShouldDeferLocalReloadPolling)
        {
            ObjectPriorityRuleService.ReloadIfChanged();
            DialogYesNoRuleService.ReloadIfChanged();
            TreasureDungeonData.ReloadIfChanged();
        }
    }

    private bool ShouldDeferJsonReloads(out string reason)
        => ShouldDeferJsonReloads(DutyContextService.Current, DialogAutomationService.DialogVisible, out reason);

    internal static bool ShouldDeferJsonReloads(DutyContextSnapshot context, bool dialogVisible, out string reason)
    {
        if (context.BetweenAreas)
        {
            reason = "BetweenAreas active";
            return true;
        }

        if (context.BetweenAreas51)
        {
            reason = "BetweenAreas51 active";
            return true;
        }

        if (dialogVisible)
        {
            reason = "SelectYesno visible";
            return true;
        }

        reason = string.Empty;
        return false;
    }

    private bool RunRemoteJsonReloadStep(RemoteJsonReloadStep step, bool manualUpdate)
        => step switch
        {
            RemoteJsonReloadStep.ObjectRules => manualUpdate
                ? ObjectPriorityRuleService.ReloadAfterManualUpdate()
                : ObjectPriorityRuleService.Reload(),
            RemoteJsonReloadStep.DialogRules => DialogYesNoRuleService.Reload(),
            RemoteJsonReloadStep.DutyMaturity => DutyCatalogService.ReloadMaturity(),
            RemoteJsonReloadStep.TreasureRoutes => TreasureDungeonData.Reload(),
            RemoteJsonReloadStep.DutyBmrPolicy => DutyBmrPolicyService.Reload(),
            _ => throw new ArgumentOutOfRangeException(nameof(step), step, "Unknown remote JSON reload step."),
        };

    private void ReportFrameworkSlowUpdate(double elapsedMs, string slowestSection, double slowestMs)
    {
        if (elapsedMs < FrameworkSlowLogThresholdMs)
            return;

        var now = DateTime.UtcNow;
        var context = DutyContextService.Current;
        var slowContext = new FrameworkSlowUpdateContext(
            context.TerritoryTypeId,
            context.MapId,
            context.BetweenAreas,
            context.BetweenAreas51,
            DialogAutomationService.DialogVisible,
            DialogAutomationService.DialogRule,
            DialogAutomationService.DialogStatus,
            HigherLowerVfxTraceService.PendingCount,
            HigherLowerVfxTraceService.LastTrackedSnapshotCount);
        lastFrameworkSlowUpdateMs = elapsedMs;
        lastFrameworkSlowUpdateSection = slowestSection;
        lastFrameworkSlowUpdateUtc = now;
        lastFrameworkSlowUpdateContext = slowContext;

        if (now < nextFrameworkSlowLogUtc)
            return;

        nextFrameworkSlowLogUtc = now + FrameworkSlowLogCooldown;
        Log.Warning(
            "[ADS][HITCH] framework update slow elapsedMs={ElapsedMs:0.0}; slowSection={SlowSection}; slowSectionMs={SlowSectionMs:0.0}; territory={Territory}; map={Map}; betweenAreas={BetweenAreas}; betweenAreas51={BetweenAreas51}; dialogVisible={DialogVisible}; dialogRule={DialogRule}; dialogStatus={DialogStatus}; pendingHigherLowerVfx={PendingHigherLowerVfx}; trackedHigherLowerVfx={TrackedHigherLowerVfx}; enabled={Enabled}; mode={Mode}; phase={Phase}; uiWindows={UiWindows}.",
            elapsedMs,
            slowestSection,
            slowestMs,
            slowContext.territoryTypeId,
            slowContext.mapId,
            slowContext.betweenAreas,
            slowContext.betweenAreas51,
            slowContext.dialogVisible,
            slowContext.dialogRule,
            slowContext.dialogStatus,
            slowContext.pendingHigherLowerVfxCount,
            slowContext.trackedHigherLowerVfxCount,
            Configuration.PluginEnabled,
            ExecutionService.CurrentMode,
            ExecutionService.CurrentPhase,
            DescribeOpenUiWindows());
    }

    private void ReportUiSlowDraw(double elapsedMs)
    {
        if (elapsedMs < FrameworkSlowLogThresholdMs)
            return;

        var now = DateTime.UtcNow;
        lastUiSlowDrawMs = elapsedMs;
        lastUiSlowDrawUtc = now;
        if (now < nextUiSlowLogUtc)
            return;

        nextUiSlowLogUtc = now + FrameworkSlowLogCooldown;
        var context = DutyContextService.Current;
        Log.Warning(
            "[ADS][HITCH] UI draw slow elapsedMs={ElapsedMs:0.0}; territory={Territory}; map={Map}; enabled={Enabled}; mode={Mode}; phase={Phase}; uiWindows={UiWindows}.",
            elapsedMs,
            context.TerritoryTypeId,
            context.MapId,
            Configuration.PluginEnabled,
            ExecutionService.CurrentMode,
            ExecutionService.CurrentPhase,
            DescribeOpenUiWindows());
    }

    private string DescribeOpenUiWindows()
        => string.Join(",", WindowSystem.Windows.Where(window => window.IsOpen).Select(window => window.GetType().Name));

    private static void RecordFrameworkSection(
        long startedAt,
        string section,
        ref string slowestSection,
        ref double slowestMs)
    {
        var elapsedMs = Stopwatch.GetElapsedTime(startedAt, Stopwatch.GetTimestamp()).TotalMilliseconds;
        if (elapsedMs <= slowestMs)
            return;

        slowestMs = elapsedMs;
        slowestSection = section;
    }

    private void ClearFrameworkHitchState()
    {
        nextFrameworkSlowLogUtc = DateTime.MinValue;
        nextUiSlowLogUtc = DateTime.MinValue;
        lastFrameworkSlowUpdateMs = 0d;
        lastFrameworkSlowUpdateSection = "none";
        lastFrameworkSlowUpdateUtc = DateTime.MinValue;
        lastFrameworkSlowUpdateContext = null;
        lastUiSlowDrawMs = 0d;
        lastUiSlowDrawUtc = DateTime.MinValue;
    }

    private void OnChatMessage(IHandleableChatMessage message)
    {
        var text = message.Message.TextValue;
        var context = DutyContextService.Current;
        var stableRegularDuty = TreasureDungeonRoleInference.IsStableRegularDuty(
            context,
            TreasureDungeonData.IsSupportedDutyTerritory(context.TerritoryTypeId));
        if (!stableRegularDuty
            && ExecutionService.TreasureDungeonRole != TreasureDungeonRole.Regular
            && TreasurePortalOpenerTracker.HandleChatMessage(text)
            && TreasurePortalOpenerTracker.Current is { } portalChatOpener)
        {
            BossModMultiboxFollowService.ApplyDirectTreasurePortalOpener(
                portalChatOpener,
                DutyContextService.Current,
                "portal chat");
        }

        HigherLowerAutomationService.HandleChatMessage(text);
        ExecutionService.HandleChatMessage(text);
    }

    private void OnDutyCompleted(IDutyStateEventArgs args)
    {
        DutyContextService.Update(Configuration.PluginEnabled);
        ExecutionService.MarkDutyCompleted(DutyContextService.Current,
            args.TerritoryType.RowId, args.ContentFinderCondition.RowId);
        OnDutyCompleted(args.TerritoryType.RowId);
    }

    private void OnDutyStarted(IDutyStateEventArgs args)
    {
        ExecutionService.CancelDebugReturn();
        pendingRemoteJsonOwnedDutyRestart?.Cancel();
        ExecutionService.ResetDutyCompletion();
        ObservationMemoryService.Reset();
    }

    private void OnLogout(int type, int code)
    {
        HigherLowerVfxTraceService.SetCaptureScope(0, enabled: false);
        ExecutionService.CancelDebugReturn();
        ExecutionService.CancelInteractionPause();
        pendingRemoteJsonOwnedDutyRestart?.Cancel();
        gearSalePreviewWindow?.CloseSelection();
        UtilityAutomationService.Cancel("logout");
        InnEntryService.Cancel("logout");
        ExecutionService.ResetDutyCompletion();
    }

    private void OnTerritoryChanged(uint territoryType)
    {
        var isTreasureDutyTerritory = IsTreasureDutyTerritory(territoryType);
        HigherLowerVfxTraceService.SetCaptureScope(territoryType,
            ClientState.IsLoggedIn && (vfxExplorerWindow.IsOpen || isTreasureDutyTerritory));
        ExecutionService.ObserveDebugReturnTerritory(territoryType);
        pendingRemoteJsonOwnedDutyRestart?.ObserveTerritory(territoryType);
        if (territoryType is 1359 or 1360)
            ToastGui.ShowNormal(Ui.T("ADS is fully disabled in this area."));
        if (Configuration.PluginEnabled && isTreasureDutyTerritory)
            ToastGui.ShowNormal(Ui.T("ADS: Use the default Strafe Left/Right keybinds in treasure dungeons to avoid getting stuck. This is a stopgap until better navigation is available."));
    }

    private void OnDutyCompleted(uint territoryId)
    {
        DesynthDutyLedgerStore.MarkDutyCompleted();
        ExecutionService.ResetCardinalHoldGhosts("duty completion event");
        var context = DutyContextService.Current;
        var dutyName = context.CurrentDuty?.EnglishName ?? $"territory {territoryId}";
        ClearTreasureDutyRecoveryMarker("duty completion");
        TreasurePortalOpenerTracker.ClearPendingOpener("duty completion");
        TreasurePortalOpenerRelayService.Clear("duty completion");
        BossModMultiboxFollowService.Clear("duty completion");
        if (ExecutionService.IsLeaveRequested)
        {
            Log.Information($"[ADS] DutyCompleted event for {dutyName}; preserving the explicit leave request.");
            return;
        }
        if (!ExecutionService.IsOwned)
        {
            ObservationMemoryService.Reset();
            DungeonFrontierService.Reset();
            Log.Information($"[ADS] DutyCompleted event for {dutyName}; observation memory cleared while ADS was not executing.");
            return;
        }

        var considerTreasureCoffers = ExecutionService.AreTreasureCoffersEnabled(context);
        if ((ShouldRunDutyCompletionTreasureSweep(context, considerTreasureCoffers)
             || ExecutionService.ReadRaidState(context).Enabled && considerTreasureCoffers
             || ExecutionService.HasDadChestOverride(context))
            && ExecutionService.BeginDutyCompletionTreasureSweep(context, dutyName))
        {
            PrintStatus(ExecutionService.LastStatus);
            UpdateDtrBar();
            Log.Information($"[ADS] DutyCompleted event for {dutyName}; ADS kept ownership for the final treasure sweep.");
            return;
        }

        ObservationMemoryService.Reset();
        DungeonFrontierService.Reset();
        ExecutionService.CompleteDuty(dutyName);
        PrintStatus(ExecutionService.LastStatus);
        UpdateDtrBar();
        Log.Information($"[ADS] DutyCompleted event for {dutyName}; ownership released and observation memory cleared.");
    }

    internal static bool ShouldRunDutyCompletionTreasureSweep(DutyContextSnapshot context, bool considerTreasureCoffers)
        => considerTreasureCoffers
           && context.InInstancedDuty
           && (context.CurrentDuty?.Category == DutyCategory.TreasureDungeon
               || context.CurrentDuty?.ContentTypeRowId == 30
               || TreasureDungeonData.IsSupportedDutyTerritory(context.TerritoryTypeId));

    private void RegisterCommands()
    {
        var info = new CommandInfo(OnCommand)
        {
            HelpMessage =
                "/ads - toggle the main window\n" +
                "/ads config - open settings\n" +
                "/ads obj - toggle the object explorer\n" +
                "/ads ghosts - toggle the ghost inspector\n" +
                "/ads labels - toggle the frontier label window\n" +
                "/ads mini - toggle the compact control window\n" +
                "/ads inv - toggle inventory utility controls\n" +
                "/ads gear equip|move|move-all - recommended gear or move unprotected armoury equipment\n" +
                "/ads gear sell inventory|armoury|both - preview and sell eligible white equipment\n" +
                "/ads sell - sell AutoRetainer's configured list through ADS\n" +
                "/ads loot|l - toggle the loot control window\n" +
                "/ads debug on|off|status|release - toggle mini-window debug strafe controls\n" +
                "/ads rules - toggle the rules editor\n" +
                "/ads rules update - download and reload the published rules\n" +
                "/ads dialogs - toggle the dialog rules editor\n" +
                "/ads hl - toggle the Higher/Lower calibration window\n" +
                "/ads treasure - open treasure route editor\n" +
                "/ads events - toggle the server event explorer\n" +
                "/ads vfx - toggle the VFX explorer\n" +
                "/ads reflection - toggle BMR reflection controls\n" +
                "/ads mapeffects - alias for /ads events\n" +
                "/ads ws - reset windows to 1,1\n" +
                "/ads j - jump windows to visible random positions\n" +
                "/ads outside - queue outside ownership\n" +
                "/ads inside - claim ownership inside duty\n" +
                "/ads resume - resume inside duty\n" +
                "/ads leave - request leave state - if chests nearby it will grab them then wait 10 seconds\n" +
                "/ads skipper [on|off] - control XA Slave's current-run dialog/cutscene fallback\n" +
                "/ads enterinn - move to a nearby innkeeper and enter the inn\n" +
                "/ads shopper - open Shop Lists\n" +
                "/ads shop <itemID> <quantity> - buy an exact additional quantity from a supported sheet-resolved shop\n" +
                "/ads repair self|npc|npc-yes-inn|npc-no-inn|npc-no-teleport-no-inn - start reusable repair automation\n" +
                "/ads selfrepair - open self-repair and repair equipped gear\n" +
                "/ads npcrepair - move to a nearby repair NPC and repair equipped gear\n" +
                "/ads npcrepair yesinn [uldah|gridania|limsa|ishgard|crystarium|sharlayan|tuliyollal] - repair near an inn, then enter its room\n" +
                "/ads npcrepair noinn [uldah|gridania|limsa|ishgard|crystarium|sharlayan|tuliyollal] - NPC repair without entering an inn\n" +
                "/ads npcrepair-no-teleport-no-inn - NPC repair only if a mender is within 120y\n" +
                "/ads extractmateria - extract ready materia from gear\n" +
                "/ads desynth - open desynthesis controls\n" +
                "/ads desynth run configured|all|whitelist|last-duty|skillups|inventory-only|everywhere-skip-gearsets|everywhere - run policy-driven desynthesis\n" +
                "/ads desynth stop - stop active utility\n" +
                "/ads desynthfrominventory - desynth inventory equipment directly\n" +
                "/ads lootoff|lootneed|lootgreed|lootpass - set loot rolling mode\n" +
                "/ads lootregon|lootregoff - toggle Need missing registrables\n" +
                "/ads td-monitor-on|td-monitor-off - arm/disarm treasure follower exit cleanup monitor\n" +
                "/ads hldebug on|off|dump|state|trace [seconds]|export|exportpath <tex> [u v w h]|card <1-9> [current|next|previous]|board <left> <right> [label...]|solver|status|folder - Higher/Lower diagnostic file logging\n" +
                "/ads hlauto on|off|status - Higher/Lower guarded automation\n" +
                "/ads stop - drop ownership",
            ShowInHelp = true,
        };

        CommandManager.AddHandler(PluginInfo.Command, info);
        CommandManager.AddHandler(PluginInfo.AliasCommand, new CommandInfo(OnCommand) { HelpMessage = "Alias for /ads." });
        CommandManager.AddHandler(PluginInfo.SecondaryAliasCommand, new CommandInfo(OnCommand) { HelpMessage = "Alias for /ads." });
    }

    private void UnregisterCommands()
    {
        CommandManager.RemoveHandler(PluginInfo.Command);
        CommandManager.RemoveHandler(PluginInfo.AliasCommand);
        CommandManager.RemoveHandler(PluginInfo.SecondaryAliasCommand);
    }

    private void OnCommand(string command, string args)
    {
        if (Appearance.HandleCommand(args ?? string.Empty)) return;
        var trimmed = (args ?? string.Empty).Trim();
        if (trimmed.Equals("dtron", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("dtroff", StringComparison.OrdinalIgnoreCase))
        {
            Configuration.DtrBarEnabled = trimmed.Equals("dtron", StringComparison.OrdinalIgnoreCase);
            Configuration.Save();
            UpdateDtrBar();
            return;
        }
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            ToggleMainUi();
            return;
        }

        if (trimmed.Equals("config", StringComparison.OrdinalIgnoreCase))
        {
            OpenConfigUi();
            return;
        }

        if (trimmed.Equals("obj", StringComparison.OrdinalIgnoreCase))
        {
            ToggleObjectExplorerUi();
            return;
        }

        if (trimmed.Equals("ghosts", StringComparison.OrdinalIgnoreCase))
        {
            ToggleGhostListUi();
            return;
        }

        if (trimmed.Equals("labels", StringComparison.OrdinalIgnoreCase))
        {
            ToggleFrontierLabelUi();
            return;
        }

        if (trimmed.Equals("mini", StringComparison.OrdinalIgnoreCase))
        {
            ToggleQuickControlUi();
            return;
        }

        if (trimmed.Equals("debug", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("debug ", StringComparison.OrdinalIgnoreCase))
        {
            HandleDebugCommand(trimmed);
            return;
        }

        if (trimmed.Equals("loot", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("l", StringComparison.OrdinalIgnoreCase))
        {
            ToggleLootUi();
            return;
        }

        if (trimmed.Equals("lootoff", StringComparison.OrdinalIgnoreCase))
        {
            SetLootMode(LootRollMode.Off);
            return;
        }

        if (trimmed.Equals("lootneed", StringComparison.OrdinalIgnoreCase))
        {
            SetLootMode(LootRollMode.Need);
            return;
        }

        if (trimmed.Equals("lootgreed", StringComparison.OrdinalIgnoreCase))
        {
            SetLootMode(LootRollMode.Greed);
            return;
        }

        if (trimmed.Equals("lootpass", StringComparison.OrdinalIgnoreCase))
        {
            SetLootMode(LootRollMode.Pass);
            return;
        }

        if (trimmed.Equals("lootregon", StringComparison.OrdinalIgnoreCase))
        {
            SetLootRegistrableNeedingEnabled(true, printStatus: true);
            return;
        }

        if (trimmed.Equals("lootregoff", StringComparison.OrdinalIgnoreCase))
        {
            SetLootRegistrableNeedingEnabled(false, printStatus: true);
            return;
        }

        if (trimmed.Equals("td-monitor-on", StringComparison.OrdinalIgnoreCase))
        {
            TreasureFollowerDutyExitMonitorService.Arm(DutyContextService.Current, "manual command");
            PrintStatus(TreasureFollowerDutyExitMonitorService.Status);
            return;
        }

        if (trimmed.Equals("td-monitor-off", StringComparison.OrdinalIgnoreCase))
        {
            TreasureFollowerDutyExitMonitorService.Disarm("manual command");
            PrintStatus(TreasureFollowerDutyExitMonitorService.Status);
            return;
        }

        if (trimmed.Equals("rules update", StringComparison.OrdinalIgnoreCase))
        {
            ForceRemoteJsonUpdate();
            PrintStatus(RemoteJsonUpdateService.LastUpdateStatus);
            return;
        }

        if (trimmed.Equals("rules", StringComparison.OrdinalIgnoreCase))
        {
            ToggleRuleEditorUi();
            return;
        }

        if (trimmed.Equals("dialogs", StringComparison.OrdinalIgnoreCase))
        {
            ToggleDialogRuleEditorUi();
            return;
        }

        if (trimmed.Equals("hl", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("higherlower", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("higher-lower", StringComparison.OrdinalIgnoreCase))
        {
            ToggleHigherLowerUi();
            return;
        }

        if (trimmed.Equals("treasure", StringComparison.OrdinalIgnoreCase))
        {
            OpenTreasureRouteEditorUi();
            return;
        }

        if (trimmed.Equals("events", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("mapeffects", StringComparison.OrdinalIgnoreCase))
        {
            ToggleServerEventExplorerUi();
            return;
        }

        if (trimmed.Equals("vfx", StringComparison.OrdinalIgnoreCase))
        {
            ToggleVfxExplorerUi();
            return;
        }

        if (trimmed.Equals("reflection", StringComparison.OrdinalIgnoreCase))
        {
            ToggleReflectionUi();
            return;
        }

        if (trimmed.Equals("ws", StringComparison.OrdinalIgnoreCase))
        {
            ResetWindowPositions();
            return;
        }

        if (trimmed.Equals("j", StringComparison.OrdinalIgnoreCase))
        {
            JumpWindows();
            return;
        }

        if (trimmed.Equals("outside", StringComparison.OrdinalIgnoreCase))
        {
            StartDutyFromOutside();
            return;
        }

        if (trimmed.Equals("inside", StringComparison.OrdinalIgnoreCase))
        {
            StartDutyFromInside();
            return;
        }

        if (trimmed.Equals("resume", StringComparison.OrdinalIgnoreCase))
        {
            ResumeDutyFromInside();
            return;
        }

        if (trimmed.Equals("leave", StringComparison.OrdinalIgnoreCase))
        {
            LeaveDuty();
            return;
        }

        if (trimmed.Equals("skipper", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("skipper ", StringComparison.OrdinalIgnoreCase))
        {
            HandleSkipperCommand(trimmed);
            return;
        }

        if (trimmed.Equals("enterinn", StringComparison.OrdinalIgnoreCase))
        {
            StartInnEntry();
            return;
        }

        if (trimmed.Equals("shopper", StringComparison.OrdinalIgnoreCase))
        {
            OpenShopListsUi();
            return;
        }

        if (trimmed.Equals("inv", StringComparison.OrdinalIgnoreCase))
        { ToggleInventoryUi(); return; }
        if (trimmed.Equals("sell", StringComparison.OrdinalIgnoreCase))
        { StartConfiguredNpcSale(); return; }
        if (trimmed.Equals("gear", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("gear ", StringComparison.OrdinalIgnoreCase))
        {
            HandleGearCleanupCommand(trimmed);
            return;
        }

        if (trimmed.Equals("shop", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("shop ", StringComparison.OrdinalIgnoreCase))
        {
            if (!ShopPurchaseRequest.TryParseCommand(trimmed, out var purchase, out var error))
            {
                RejectShopPurchaseStart(error);
                return;
            }

            StartShopPurchase(purchase.ItemId, purchase.Quantity);
            return;
        }

        if (trimmed.Equals("repair", StringComparison.OrdinalIgnoreCase))
        {
            PrintStatus("Repair mode must be self, npc, npc-yes-inn, npc-no-inn, or npc-no-teleport-no-inn.");
            return;
        }

        if (trimmed.StartsWith("repair ", StringComparison.OrdinalIgnoreCase))
        {
            StartRepair(trimmed["repair ".Length..]);
            return;
        }

        if (trimmed.Equals("selfrepair", StringComparison.OrdinalIgnoreCase))
        {
            StartSelfRepair();
            return;
        }

        if (trimmed.Equals("npcrepair noinn", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("npcrepair no-inn", StringComparison.OrdinalIgnoreCase))
        {
            StartNpcRepairNoInn();
            return;
        }

        if (trimmed.StartsWith("npcrepair noinn ", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("npcrepair no-inn ", StringComparison.OrdinalIgnoreCase))
        {
            StartNpcRepairNoInn(trimmed[(trimmed.IndexOf(' ', "npcrepair ".Length) + 1)..].Trim());
            return;
        }

        if (trimmed.Equals("npcrepair yesinn", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("npcrepair yes-inn", StringComparison.OrdinalIgnoreCase))
        {
            StartNpcRepairYesInn();
            return;
        }

        if (trimmed.StartsWith("npcrepair yesinn ", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("npcrepair yes-inn ", StringComparison.OrdinalIgnoreCase))
        {
            StartNpcRepairYesInn(trimmed[(trimmed.IndexOf(' ', "npcrepair ".Length) + 1)..].Trim());
            return;
        }

        if (trimmed.Equals("npcrepair-no-teleport-no-inn", StringComparison.OrdinalIgnoreCase))
        {
            StartNpcRepairNoTeleportNoInn();
            return;
        }

        if (trimmed.Equals("npcrepair", StringComparison.OrdinalIgnoreCase))
        {
            StartNpcRepair();
            return;
        }

        if (trimmed.Equals("extractmateria", StringComparison.OrdinalIgnoreCase))
        {
            StartExtractMateria();
            return;
        }

        if (trimmed.Equals("desynthfrominventory", StringComparison.OrdinalIgnoreCase))
        {
            StartDesynthFromInventory();
            return;
        }

        if (trimmed.Equals("desynth", StringComparison.OrdinalIgnoreCase))
        {
            OpenDesynthConfigUi();
            return;
        }

        if (trimmed.Equals("desynth stop", StringComparison.OrdinalIgnoreCase))
        {
            CancelUtility();
            return;
        }

        if (trimmed.StartsWith("desynth run ", StringComparison.OrdinalIgnoreCase))
        {
            StartDesynth(trimmed["desynth run ".Length..].Trim());
            return;
        }

        if (trimmed.Equals("hldebug trace", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("hldebug trace ", StringComparison.OrdinalIgnoreCase))
        {
            var traceText = trimmed.Length == "hldebug trace".Length
                ? string.Empty
                : trimmed["hldebug trace ".Length..].Trim();
            var seconds = TreasureHighLowDiagnosticService.DefaultTraceSeconds;
            if (!string.IsNullOrWhiteSpace(traceText)
                && (!double.TryParse(traceText, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds)
                    || seconds <= 0))
            {
                PrintStatus($"Higher/Lower trace must be: /ads hldebug trace [seconds], max {TreasureHighLowDiagnosticService.MaxTraceSeconds.ToString("0.###", CultureInfo.InvariantCulture)}.");
                return;
            }

            var result = TreasureHighLowDiagnosticService.StartTrace(seconds);
            PrintStatus(result.Message);
            return;
        }

        if (trimmed.Equals("hldebug export", StringComparison.OrdinalIgnoreCase))
        {
            var result = TreasureHighLowDiagnosticService.ExportCurrentTextureProbe();
            PrintStatus(result.Message);
            return;
        }

        if (trimmed.StartsWith("hldebug exportpath ", StringComparison.OrdinalIgnoreCase))
        {
            var exportArgs = trimmed["hldebug exportpath ".Length..]
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (exportArgs.Length is not (1 or 5))
            {
                PrintStatus("Higher/Lower exportpath must be: /ads hldebug exportpath <tex path> [u v w h].");
                return;
            }

            var result = TreasureHighLowDiagnosticService.ExportTexturePath(exportArgs[0], exportArgs.Skip(1).ToArray());
            PrintStatus(result.Message);
            return;
        }

        if (trimmed.Equals("hldebug", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("hldebug dump", StringComparison.OrdinalIgnoreCase))
        {
            PrintStatus(TreasureHighLowDiagnosticService.ForceDump()
                ? "Higher/Lower diagnostic snapshot queued."
                : "Higher/Lower diagnostics require an enabled setting and a treasure dungeon.");
            return;
        }

        if (trimmed.Equals("hldebug state", StringComparison.OrdinalIgnoreCase))
        {
            PrintStatus(TreasureHighLowDiagnosticService.ForceStateProbe()
                ? "Higher/Lower focused state probe queued."
                : "Higher/Lower diagnostics require an enabled setting and a treasure dungeon.");
            return;
        }

        if (trimmed.Equals("hldebug status", StringComparison.OrdinalIgnoreCase))
        {
            var path = TreasureHighLowDiagnosticService.CurrentLogPath;
            PrintStatus(
                $"Higher/Lower diagnostics enabled={TreasureHighLowDiagnosticService.Enabled}; " +
                $"vfxDatamine={TreasureHighLowDiagnosticService.VfxDataminingEnabled}; " +
                $"datamineSession={(string.IsNullOrWhiteSpace(TreasureHighLowDiagnosticService.CurrentDatamineSessionDirectory) ? "(not opened yet)" : TreasureHighLowDiagnosticService.CurrentDatamineSessionDirectory)}; " +
                $"file={(string.IsNullOrWhiteSpace(path) ? "(not opened yet)" : path)}");
            return;
        }

        if (trimmed.Equals("hldebug solver", StringComparison.OrdinalIgnoreCase))
        {
            PrintStatus(HigherLowerCardVfxSolverService.DumpState());
            return;
        }

        if (trimmed.Equals("hldebug folder", StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(TreasureHighLowDiagnosticService.DiagnosticDirectory);
            OpenPath(TreasureHighLowDiagnosticService.DiagnosticDirectory);
            PrintStatus($"Opened Higher/Lower diagnostics folder: {TreasureHighLowDiagnosticService.DiagnosticDirectory}");
            return;
        }

        if (trimmed.StartsWith("hldebug card ", StringComparison.OrdinalIgnoreCase))
        {
            var cardArgs = trimmed["hldebug card ".Length..]
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var role = cardArgs.Length >= 2 ? cardArgs[1] : "current";
            if (cardArgs.Length is < 1 or > 2
                || !int.TryParse(cardArgs[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var card)
                || !TreasureHighLowDiagnosticService.TagKnownCard(card, role))
            {
                PrintStatus("Higher/Lower card tag must be: /ads hldebug card <1-9> [current|next|previous].");
                return;
            }

            PrintStatus($"Higher/Lower known-card tag queued: card={card} role={TreasureHighLowDiagnosticService.NormalizeKnownCardRole(role)}.");
            return;
        }

        if (trimmed.StartsWith("hldebug board ", StringComparison.OrdinalIgnoreCase))
        {
            var boardText = trimmed["hldebug board ".Length..].Trim();
            var boardArgs = boardText.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (boardArgs.Length < 2
                || !TreasureHighLowDiagnosticService.TagKnownBoard(
                    boardArgs[0],
                    boardArgs[1],
                    boardArgs.Length >= 3 ? boardArgs[2] : string.Empty))
            {
                Log.Information($"{TreasureHighLowDiagnosticService.LogPrefix} invalid board tag args text='{boardText.Replace("'", "\\'", StringComparison.Ordinal)}'.");
                PrintStatus("Higher/Lower board tag must be: /ads hldebug board <left> <right> [label...], where cards are 1-9, blank, or unknown.");
                return;
            }

            var left = TreasureHighLowDiagnosticService.NormalizeKnownBoardCardToken(boardArgs[0]);
            var right = TreasureHighLowDiagnosticService.NormalizeKnownBoardCardToken(boardArgs[1]);
            var label = boardArgs.Length >= 3 ? boardArgs[2].Trim() : string.Empty;
            if (label.Length > 80)
                label = label[..80];

            PrintStatus($"Higher/Lower board tag queued: left={left} right={right} label='{label}'.");
            return;
        }

        if (trimmed.Equals("hldebug on", StringComparison.OrdinalIgnoreCase))
        {
            TreasureHighLowDiagnosticService.SetEnabled(true);
            PrintStatus("Higher/Lower diagnostics enabled.");
            return;
        }

        if (trimmed.Equals("hldebug off", StringComparison.OrdinalIgnoreCase))
        {
            TreasureHighLowDiagnosticService.SetEnabled(false);
            PrintStatus("Higher/Lower diagnostics disabled.");
            return;
        }

        if (trimmed.Equals("hlauto status", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("hlauto", StringComparison.OrdinalIgnoreCase))
        {
            PrintStatus(HigherLowerAutomationService.Status);
            return;
        }

        if (trimmed.Equals("hlauto on", StringComparison.OrdinalIgnoreCase))
        {
            HigherLowerAutomationService.SetEnabled(true);
            PrintStatus(HigherLowerAutomationService.Status);
            return;
        }

        if (trimmed.Equals("hlauto off", StringComparison.OrdinalIgnoreCase))
        {
            HigherLowerAutomationService.SetEnabled(false);
            PrintStatus(HigherLowerAutomationService.Status);
            return;
        }

        if (trimmed.Equals("stop", StringComparison.OrdinalIgnoreCase))
        {
            StopOwnership();
            return;
        }

        ToggleMainUi();
    }

    private void HandleSkipperCommand(string command)
    {
        var argument = command.Length == "skipper".Length
            ? string.Empty
            : command["skipper".Length..].Trim();
        PrintStatus(XaSlaveSkipperService.HandleManualCommand(argument).Status);
    }

    private void ReportXaSlaveSkipperLifecycleResult(XaSlaveSkipperResult result)
    {
        if (result.FallbackUnavailable)
            PrintStatus(result.Status);
    }

    internal void SetDebugModeEnabled(bool enabled, string reason)
    {
        if (!enabled) ExecutionService.CancelDebugReturn();
        PrintStatus(enabled ? DebugStrafeService.Enable() : DebugStrafeService.Disable(reason));
        Configuration.DebugModeEnabled = enabled;
        Configuration.Save();
    }

    private void HandleDebugCommand(string trimmed)
    {
        var mode = trimmed.Equals("debug", StringComparison.OrdinalIgnoreCase)
            ? "status"
            : trimmed["debug ".Length..].Trim();

        if (mode.Equals("on", StringComparison.OrdinalIgnoreCase))
        {
            SetDebugModeEnabled(true, "command");
            return;
        }

        if (mode.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            SetDebugModeEnabled(false, "command");
            return;
        }

        if (mode.Equals("release", StringComparison.OrdinalIgnoreCase))
        {
            PrintStatus(DebugStrafeService.Release("command"));
            return;
        }

        if (mode.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            PrintStatus(DebugStrafeService.Status);
            return;
        }

        PrintStatus("Debug mode must be: /ads debug on|off|status|release.");
    }

    private void SetupDtrBar()
    {
        dtrEntry = DtrBar.Get(PluginInfo.ShortDisplayName);
        dtrEntry.OnClick = _ => OpenMainUi();
    }

    private bool CanStartManualUtility(string actionLabel, bool npcSale = false, bool localOnly = false)
    {
        if (RejectAutomationActionInExcludedTerritory(actionLabel, npcSale, localOnly))
            return false;

        if (ExecutionService.IsOwned)
        {
            PrintStatus($"Cannot start {actionLabel} while ADS owns active duty execution.");
            return false;
        }

        if (InnEntryService.IsRunning)
        {
            PrintStatus($"Cannot start {actionLabel} while /ads enterinn is running.");
            return false;
        }

        return true;
    }

    private void HandleGearCleanupCommand(string command)
    {
        if (command.Equals("gear equip", StringComparison.OrdinalIgnoreCase))
        { StartAutoEquip(); return; }
        if (command.Equals("gear move", StringComparison.OrdinalIgnoreCase)
            || command.Equals("gear move-all", StringComparison.OrdinalIgnoreCase))
        {
            StartGearMove(command.Equals("gear move-all", StringComparison.OrdinalIgnoreCase));
            return;
        }
        var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || !parts[1].Equals("sell", StringComparison.OrdinalIgnoreCase)
            || !Enum.TryParse<GearCleanupScope>(parts[2], true, out var scope) || !Enum.IsDefined(scope)
            || !parts[2].Equals(scope.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            PrintStatus("Equipment commands: /ads gear equip, /ads gear move, /ads gear move-all or /ads gear sell armoury|inventory|both.");
            return;
        }
        PreviewGearSale(scope);
    }

    internal bool StartConfirmedGearSale(GearCleanupSelection selection)
    {
        if (!CanStartManualUtility("equipment selling")) return false;
        var accepted = UtilityAutomationService.StartGearSale(selection);
        PrintStatus(UtilityAutomationService.StatusMessage);
        return accepted;
    }

    private bool RejectAutomationActionInExcludedTerritory(string actionLabel, bool npcSale = false, bool localOnly = false)
    {
        var excluded = npcSale
            ? AutomationTerritoryPolicy.IsNpcSaleExcludedTerritory(ClientState.TerritoryType,
                DutyContextService.Current.TerritoryTypeId, localOnly)
            : AutomationTerritoryPolicy.IsAutomationExcludedTerritory(ClientState.TerritoryType)
                || AutomationTerritoryPolicy.IsAutomationExcludedTerritory(DutyContextService.Current.TerritoryTypeId);
        if (!excluded)
        {
            return false;
        }

        PrintStatus($"{actionLabel} is unavailable: {AutomationTerritoryPolicy.InactiveStatus}");
        return true;
    }

    private static unsafe Dictionary<uint, int> CaptureRegularInventoryCounts()
    {
        var result = new Dictionary<uint, int>();
        var manager = InventoryManager.Instance();
        if (manager == null)
            return result;

        var types = new[]
        {
            InventoryType.Inventory1,
            InventoryType.Inventory2,
            InventoryType.Inventory3,
            InventoryType.Inventory4,
        };
        foreach (var type in types)
        {
            var container = manager->GetInventoryContainer(type);
            if (container == null)
                continue;

            for (var index = 0; index < container->Size; index++)
            {
                var item = container->GetInventorySlot(index);
                if (item == null || item->ItemId == 0 || item->Quantity == 0)
                    continue;

                var itemId = DesynthPolicyService.NormalizeBaseItemId(item->ItemId);
                result[itemId] = result.GetValueOrDefault(itemId) + (int)item->Quantity;
            }
        }

        return result;
    }

    public void UpdateDtrBar()
    {
        if (dtrEntry is null)
            return;

        dtrEntry.Shown = Configuration.DtrBarEnabled;
        if (!Configuration.DtrBarEnabled)
            return;

        var glyph = Configuration.PluginEnabled ? Configuration.DtrIconEnabled : Configuration.DtrIconDisabled;
        var state = ExecutionService.CurrentMode switch
        {
            OwnershipMode.Observing => "Obs",
            OwnershipMode.OwnedStartOutside or OwnershipMode.OwnedStartInside or OwnershipMode.OwnedResumeInside => "Run",
            OwnershipMode.Leaving => "Leave",
            OwnershipMode.Failed => "Fail",
            _ => Configuration.PluginEnabled ? "On" : "Off",
        };
        var phase = ExecutionService.CurrentPhase switch
        {
            ExecutionPhase.ObservingOnly => "Observe",
            ExecutionPhase.OutsideQueue => "Queue",
            ExecutionPhase.AwaitingSupportedPilotDuty => "WaitPilot",
            ExecutionPhase.TransitionHold => "Transit",
            ExecutionPhase.CombatHold => "Combat",
            ExecutionPhase.ReadyForMonsterObjective => "Monster",
            ExecutionPhase.NavigatingToMonsterObjective => "MonNav",
            ExecutionPhase.ReadyForInteractableObjective => "Interact",
            ExecutionPhase.NavigatingToRecoveryObjective => "RecNav",
            ExecutionPhase.RecoveryHint => "Recover",
            ExecutionPhase.NavigatingToFrontierObjective => "FrontNav",
            ExecutionPhase.FrontierHint => "Frontier",
            ExecutionPhase.NavigatingToMapXzDestination => "MapXZ",
            ExecutionPhase.MapXzDestinationHint => "MapXZ",
            ExecutionPhase.NavigatingToXyzDestination => "XYZ",
            ExecutionPhase.XyzDestinationHint => "XYZ",
            ExecutionPhase.NavigatingToFollowObjective => "Follow",
            ExecutionPhase.ReadyForFollowObjective => "Follow",
            ExecutionPhase.MountedDutyCombat => "MountAtk",
            ExecutionPhase.WaitingForTruth => "Wait",
            ExecutionPhase.LeavingDuty => "Leaving",
            ExecutionPhase.Failure => "Fail",
            _ => "Idle",
        };

        dtrEntry.Text = Configuration.DtrBarMode switch
        {
            1 => new SeString(new TextPayload($"{glyph} ADS:{state}/{phase}")),
            2 => new SeString(new TextPayload(glyph)),
            _ => new SeString(new TextPayload($"ADS: {state}/{phase}")),
        };

        var tooltipDuty = DutyContextService.Current.CurrentDuty?.EnglishName ?? "No active duty";
        dtrEntry.Tooltip = new SeString(new TextPayload($"{PluginInfo.DisplayName} {state}/{phase}. {tooltipDuty}. Click to open the main window."));
    }

    internal static bool ApplyConfigurationMigrations(Configuration configuration)
    {
        var changed = configuration.NormalizePluginEnabled();
        changed |= configuration.ApplyCompactDefaults();
        if (configuration.Version < 1)
        {
            configuration.Version = 1;
            changed = true;
        }

        if (configuration.Version < 2)
        {
            configuration.ConsiderTreasureCoffers = true;
            configuration.Version = 2;
            changed = true;
        }

        if (configuration.Version < 3)
        {
            configuration.Version = 3;
            changed = true;
        }

        if (configuration.Version < 4)
        {
            configuration.Version = 4;
            changed = true;
        }

        if (configuration.Version < 5)
        {
            configuration.TreasureDoorJiggleRecoveryEnabled = true;
            configuration.Version = 5;
            changed = true;
        }

        if (configuration.Version < 6)
        {
            configuration.ResetCameraBeforeInteractEnabled = true;
            configuration.Version = 6;
            changed = true;
        }

        if (configuration.Version < 7)
        {
            configuration.ProcessDialogRulesOutsideOwnedDuty = true;
            configuration.Version = 7;
            changed = true;
        }

        if (configuration.Version < 8)
        {
            configuration.HigherLowerDiagnosticsEnabled = false;
            configuration.Version = 8;
            changed = true;
        }

        if (configuration.Version < 9)
        {
            configuration.HigherLowerDiagnosticsEnabled = false;
            configuration.Version = 9;
            changed = true;
        }

        if (configuration.Version < 10)
        {
            configuration.HigherLowerAutomationEnabled = false;
            configuration.Version = 10;
            changed = true;
        }

        if (configuration.Version < 11)
        {
            configuration.HigherLowerAutomationEnabled = true;
            configuration.Version = 11;
            changed = true;
        }

        if (configuration.Version < 12)
        {
            configuration.HigherLowerVfxDataminingEnabled = false;
            configuration.Version = 12;
            changed = true;
        }

        if (configuration.Version < 13)
        {
            configuration.ReflectionToolsEnabled = true;
            configuration.ReflectionQueenLunatenderDisabled = false;
            configuration.ReflectionHuntsDisabled = false;
            configuration.ReflectionMaxLoadDistanceMinimized = false;
            configuration.ReflectionMinimizedMaxLoadDistance = BmrReflectionService.DefaultMinimizedMaxLoadDistance;
            configuration.ReflectionHasOriginalMaxLoadDistance = false;
            configuration.ReflectionOriginalMaxLoadDistance = BmrReflectionService.DefaultFallbackMaxLoadDistance;
            configuration.Version = 13;
            changed = true;
        }

        if (configuration.Version < 14)
        {
            configuration.ReflectionToolsEnabled = true;
            configuration.Version = 14;
            changed = true;
        }

        if (configuration.Version < 15)
        {
            configuration.OpenQuickControlsOnLoad = false;
            configuration.Version = 15;
            changed = true;
        }

        if (configuration.Version < 16)
        {
            configuration.BmraiTreasureFollowCleanupPending = true;
            configuration.Version = 16;
            changed = true;
        }

        if (configuration.Version < 17)
        {
            configuration.LootMode = LootRollMode.Off;
            configuration.LootRegistrableNeedingEnabled = false;
            configuration.LootRegistrableMountsEnabled = true;
            configuration.LootRegistrableMinionsEnabled = true;
            configuration.LootRegistrableFashionAccessoriesEnabled = true;
            configuration.LootRegistrableFacewearEnabled = true;
            configuration.LootRegistrableOrchestrionRollsEnabled = true;
            configuration.LootRegistrableFadedOrchestrionCopiesEnabled = true;
            configuration.LootRegistrableEmotesHairstylesEnabled = true;
            configuration.LootRegistrableBardingsEnabled = true;
            configuration.LootRegistrableTripleTriadCardsEnabled = true;
            configuration.Version = 17;
            changed = true;
        }

        if (configuration.Version < 18)
        {
            configuration.DesynthSource = DesynthSource.ActiveWhitelist;
            configuration.DesynthActivePreset = DesynthPresetStore.DefaultPresetName;
            configuration.DesynthSkillUpFilterEnabled = false;
            configuration.DesynthSkillUpThreshold = 50;
            configuration.DesynthProtectGearsets = true;
            configuration.DesynthCategories = ["InventoryEquipment"];
            configuration.DesynthContextMenuEnabled = true;
            configuration.Version = 18;
            changed = true;
        }

        if (configuration.Version < 19)
        {
            configuration.DesynthInventoryScope = DesynthPolicyService.NormalizeScopeFromLegacyCategories(
                configuration.DesynthCategories,
                configuration.DesynthProtectGearsets);
            configuration.Version = 19;
            changed = true;
        }

        if (configuration.Version < 20)
        {
            configuration.RuleEditorNewRowCurrentArea = true;
            configuration.RuleEditorNewRowCurrentLabel = false;
            configuration.RuleEditorFilterMode = 0;
            configuration.RuleEditorSeedObjectPosition = false;
            configuration.Version = 20;
            changed = true;
        }

        if (configuration.Version < 21)
        {
            // Existing configurations should never receive a forced setup popup.
            // Completion remains independent and optional so every flow can be replayed.
            configuration.WizardHubSeen = true;
            configuration.DutyOperationsWizardCompleted = false;
            configuration.RulesDataWizardCompleted = false;
            configuration.UtilitiesWizardCompleted = false;
            configuration.TreasureFollowWizardCompleted = false;
            configuration.DiagnosticsRecoveryWizardCompleted = false;
            configuration.Version = 21;
            changed = true;
        }

        if (configuration.Version < 22)
        {
            configuration.LootGlamourNeedingEnabled = false;
            configuration.Version = 22;
            changed = true;
        }

        if (configuration.Version < 23)
        {
            configuration.Version = 23;
            changed = true;
        }

        if (configuration.Version < 24)
        {
            configuration.ActiveObjectRulePreset = ObjectPriorityRuleService.DefaultPresetName;
            configuration.BotologyUpdatesCheckoutPath = string.Empty;
            configuration.ObjectRuleSelectedContextFileNames = [];
            configuration.ObjectRuleEditorCompactMode = false;
            configuration.ObjectRuleShardMigrationComplete = false;
            configuration.PendingLegacyObjectRulePresets = [];
            configuration.Version = 24;
            changed = true;
        }

        if (configuration.Version < 25)
        {
            configuration.HigherLowerDiagnosticsEnabled = false;
            configuration.Version = 25;
            changed = true;
        }

        configuration.PendingLegacyObjectRulePresets ??= [];
        var normalizedRuleContexts = ObjectRuleEditorWindow.NormalizeSelectedContextFileNames(
            configuration.ObjectRuleSelectedContextFileNames).ToList();
        if (configuration.ObjectRuleSelectedContextFileNames is null
            || !configuration.ObjectRuleSelectedContextFileNames.SequenceEqual(normalizedRuleContexts, StringComparer.Ordinal))
        {
            configuration.ObjectRuleSelectedContextFileNames = normalizedRuleContexts;
            changed = true;
        }
        if (string.IsNullOrWhiteSpace(configuration.ActiveObjectRulePreset))
        {
            configuration.ActiveObjectRulePreset = ObjectPriorityRuleService.DefaultPresetName;
            changed = true;
        }

        changed |= DesynthPolicyService.ApplyScopeToConfiguration(
            configuration,
            DesynthPolicyService.NormalizeScope(configuration.DesynthInventoryScope));

        var clampedDesynthThreshold = Math.Clamp(configuration.DesynthSkillUpThreshold, 0, 1000);
        if (configuration.DesynthSkillUpThreshold != clampedDesynthThreshold)
        {
            configuration.DesynthSkillUpThreshold = clampedDesynthThreshold;
            changed = true;
        }

        var clampedDtrBarMode = Math.Clamp(configuration.DtrBarMode, 0, 2);
        if (configuration.DtrBarMode != clampedDtrBarMode)
        {
            configuration.DtrBarMode = clampedDtrBarMode;
            changed = true;
        }

        var clampedRuleEditorFilterMode = Math.Clamp(configuration.RuleEditorFilterMode, 0, 4);
        if (configuration.RuleEditorFilterMode != clampedRuleEditorFilterMode)
        {
            configuration.RuleEditorFilterMode = clampedRuleEditorFilterMode;
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(configuration.DtrIconEnabled))
        {
            configuration.DtrIconEnabled = Configuration.DefaultDtrIconEnabled;
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(configuration.DtrIconDisabled))
        {
            configuration.DtrIconDisabled = Configuration.DefaultDtrIconDisabled;
            changed = true;
        }

        if (!float.IsFinite(configuration.ReflectionMinimizedMaxLoadDistance) || configuration.ReflectionMinimizedMaxLoadDistance <= 0f)
        {
            configuration.ReflectionMinimizedMaxLoadDistance = BmrReflectionService.DefaultMinimizedMaxLoadDistance;
            changed = true;
        }
        else
        {
            var clampedMinimizedMaxLoadDistance = Math.Clamp(
                configuration.ReflectionMinimizedMaxLoadDistance,
                0.1f,
                BmrReflectionService.DefaultFallbackMaxLoadDistance);
            if (Math.Abs(configuration.ReflectionMinimizedMaxLoadDistance - clampedMinimizedMaxLoadDistance) > 0.001f)
            {
                configuration.ReflectionMinimizedMaxLoadDistance = clampedMinimizedMaxLoadDistance;
                changed = true;
            }
        }

        if (!float.IsFinite(configuration.ReflectionOriginalMaxLoadDistance) || configuration.ReflectionOriginalMaxLoadDistance <= 0f)
        {
            configuration.ReflectionOriginalMaxLoadDistance = BmrReflectionService.DefaultFallbackMaxLoadDistance;
            configuration.ReflectionHasOriginalMaxLoadDistance = false;
            changed = true;
        }

        return changed;
    }
}
