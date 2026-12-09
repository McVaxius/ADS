using ADS.Models;
using ADS.Localization;
using Dalamud.Configuration;

namespace ADS;

public sealed class Configuration : IPluginConfiguration
{
    public const string DefaultDtrIconEnabled = "\uE044";
    public const string DefaultDtrIconDisabled = "\uE04C";

    public int Version { get; set; } = 25;
    public UiLanguage? UiLanguage { get; set; }
    public uint UiAccentRgb { get; set; } = Windows.AdsPresentation.ReferenceAccent;
    public AethertekUI.MaterialColorSettings UiColors { get; set; } = new();
    public bool UiStylingEnabled { get; set; } = true;
    private int uiHighlightContrastPercent = 50;
    public int UiHighlightContrastPercent
    {
        get => uiHighlightContrastPercent;
        set => uiHighlightContrastPercent = System.Math.Clamp(value, 0, 100);
    }
    public bool UiWindowsLocked { get; set; }
    public bool UiCompact { get; set; } = true;
    public bool UiLcarsSoundsMuted { get; set; } = true;
    public bool UiShowTitlebarStatus { get; set; } = true;
    public bool UiDetailedTitlebarStatus { get; set; } = true;
    public bool UiCompactVisibleOnMainWindow { get; set; }
    public bool UiTransparencyVisibleOnMainWindow { get; set; }
    public bool UiCompactDefaultsApplied { get; set; }
    public bool UiLanguageVisibleOnMainWindow { get; set; } = true;
    [Newtonsoft.Json.JsonExtensionData]
    public Dictionary<string, Newtonsoft.Json.Linq.JToken>? AdditionalSettings { get; set; }

    internal bool ApplyCompactDefaults()
    {
        if (UiCompactDefaultsApplied) return false;
        UiCompact = true;
        UiCompactVisibleOnMainWindow = UiTransparencyVisibleOnMainWindow = false;
        UiCompactDefaultsApplied = true;
        return true;
    }
    public bool UiTransparencyEnabled { get; set; } = true;
    private int uiWindowOpacityPercent = 100;
    public int UiWindowOpacityPercent { get => uiWindowOpacityPercent; set => uiWindowOpacityPercent = System.Math.Clamp(value, 10, 100); }
    public bool UiAutoFade { get; set; } = true;
    private int uiFadedOpacityPercent = 50;
    public int UiFadedOpacityPercent { get => uiFadedOpacityPercent; set => uiFadedOpacityPercent = System.Math.Clamp(value, 10, 100); }
    private int uiUnfocusedDelaySeconds = 10;
    public int UiUnfocusedDelaySeconds { get => uiUnfocusedDelaySeconds; set => uiUnfocusedDelaySeconds = System.Math.Clamp(value, 0, 3600); }
    private bool requestedPluginEnabled = true;
    // Keep the serialized field and setter for older configs/callers. Ownership controls execution.
    public bool PluginEnabled { get => true; set => requestedPluginEnabled = value; }

    internal bool NormalizePluginEnabled()
    {
        var changed = !requestedPluginEnabled;
        requestedPluginEnabled = true;
        return changed;
    }
    public bool OpenMainWindowOnLoad { get; set; } = false;
    public bool OpenQuickControlsOnLoad { get; set; } = false;
    public bool DisableAutoDutyOnStart { get; set; } = false;
    public bool DtrBarEnabled { get; set; } = true;
    public int DtrBarMode { get; set; } = 1;
    public string DtrIconEnabled { get; set; } = DefaultDtrIconEnabled;
    public string DtrIconDisabled { get; set; } = DefaultDtrIconDisabled;
    public bool ShowDebugSections { get; set; }
    public RelicPurchaseTestState RelicPurchaseTest { get; set; } = new();
    public bool DebugModeEnabled { get; set; } = false;
    private DebugReturnPolicy debugReturnPolicy = DebugReturnPolicy.RestartFromEntrance;
    public DebugReturnPolicy DebugReturnPolicy
    {
        get => debugReturnPolicy;
        set => debugReturnPolicy = Enum.IsDefined(value) ? value : DebugReturnPolicy.RestartFromEntrance;
    }
    public bool FrameworkHitchProfilerEnabled { get; set; } = false;
    public bool ConsiderTreasureCoffers { get; set; } = true;
    public bool EnableBmraiVbmInRegularDuties { get; set; } = true;
    public bool TreasureDoorJiggleRecoveryEnabled { get; set; } = true;
    public bool ResetCameraBeforeInteractEnabled { get; set; } = true;
    public bool ProcessDialogRulesOutsideOwnedDuty { get; set; } = true;
    public bool RuleEditorNewRowCurrentArea { get; set; } = true;
    public bool RuleEditorNewRowCurrentLabel { get; set; } = false;
    public int RuleEditorFilterMode { get; set; } = 0;
    public bool RuleEditorSeedObjectPosition { get; set; } = false;
    public string ActiveObjectRulePreset { get; set; } = "DEFAULT";
    public List<string> ObjectRulePresetsHoldingStartupRotation { get; set; } = [];
    public string ActiveDialogRulePreset { get; set; } = "DEFAULT";
    public string BotologyUpdatesCheckoutPath { get; set; } = string.Empty;
    public Dictionary<string, bool> DutyBmrPolicyOverrides { get; set; } = [];
    public List<string> ObjectRuleSelectedContextFileNames { get; set; } = [];
    public bool ObjectRuleEditorCompactMode { get; set; }
    public bool ObjectRuleShardMigrationComplete { get; set; }
    public List<string> PendingLegacyObjectRulePresets { get; set; } = [];
    public bool HigherLowerDiagnosticsEnabled { get; set; } = false;
    public bool HigherLowerAutomationEnabled { get; set; } = true;
    public bool HigherLowerVfxDataminingEnabled { get; set; } = false;
    public bool ReflectionToolsEnabled { get; set; } = true;
    public bool ReflectionQueenLunatenderDisabled { get; set; } = false;
    public bool ReflectionHuntsDisabled { get; set; } = false;
    public bool ReflectionMaxLoadDistanceMinimized { get; set; } = false;
    public float ReflectionMinimizedMaxLoadDistance { get; set; } = 100f;
    public bool ReflectionHasOriginalMaxLoadDistance { get; set; } = false;
    public float ReflectionOriginalMaxLoadDistance { get; set; } = 500f;
    public LootRollMode LootMode { get; set; } = LootRollMode.Off;
    public bool LazyLootWarningDismissed { get; set; } = false;
    public bool LootGlamourNeedingEnabled { get; set; } = false;
    public bool LootRegistrableNeedingEnabled { get; set; } = false;
    public bool LootRegistrableMountsEnabled { get; set; } = true;
    public bool LootRegistrableMinionsEnabled { get; set; } = true;
    public bool LootRegistrableFashionAccessoriesEnabled { get; set; } = true;
    public bool LootRegistrableFacewearEnabled { get; set; } = true;
    public bool LootRegistrableOrchestrionRollsEnabled { get; set; } = true;
    public bool LootRegistrableFadedOrchestrionCopiesEnabled { get; set; } = true;
    public bool LootRegistrableEmotesHairstylesEnabled { get; set; } = true;
    public bool LootRegistrableBardingsEnabled { get; set; } = true;
    public bool LootRegistrableTripleTriadCardsEnabled { get; set; } = true;
    public string TreasureDutyRecoveryKey { get; set; } = string.Empty;
    public DateTime TreasureDutyRecoveryUtc { get; set; } = DateTime.MinValue;
    public string TreasureDutyRecoveryRole { get; set; } = string.Empty;
    public bool BmraiTreasureFollowCleanupPending { get; set; } = false;
    public DesynthSource DesynthSource { get; set; } = DesynthSource.ActiveWhitelist;
    public DesynthInventoryScope DesynthInventoryScope { get; set; } = DesynthInventoryScope.InventoryOnly;
    public string DesynthActivePreset { get; set; } = "DEFAULT";
    public bool DesynthSkillUpFilterEnabled { get; set; } = false;
    public int DesynthSkillUpThreshold { get; set; } = 50;
    public bool DesynthProtectGearsets { get; set; } = true;
    public List<string> DesynthCategories { get; set; } = ["InventoryEquipment"];
    public bool DesynthContextMenuEnabled { get; set; } = true;
    public bool GearSaleConfirmationEnabled { get; set; } = true;
    public bool WizardHubSeen { get; set; }
    public bool RulesGuideOfferConsumed { get; set; }
    public bool RulesGuideVisited { get; set; }
    public bool ObjectExplorerGuideOfferConsumed { get; set; }
    public bool ObjectExplorerGuideVisited { get; set; }
    public bool DutyOperationsWizardCompleted { get; set; }
    public bool RulesDataWizardCompleted { get; set; }
    public bool UtilitiesWizardCompleted { get; set; }
    public bool TreasureFollowWizardCompleted { get; set; }
    public bool DiagnosticsRecoveryWizardCompleted { get; set; }

    public void Save()
        => Plugin.PluginInterface.SavePluginConfig(this);
}
