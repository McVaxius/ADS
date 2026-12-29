using ADS.Models;
using System.Globalization;
using System.Numerics;
using System.Text;
using Dalamud.Game.ClientState.Objects;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using MapSheet = Lumina.Excel.Sheets.Map;
using MountSheet = Lumina.Excel.Sheets.Mount;

namespace ADS.Services;

public sealed partial class ExecutionService
{
    internal Func<DateTime> ReadUtcNow { get; set; } = static () => DateTime.UtcNow;
    private DateTime? cutscenePausedAtUtc;
    // New timers created during the hold receive their full budget when UTC deadlines resume.
    private DateTime TimerUtcNow => cutscenePausedAtUtc ?? ReadUtcNow();
    private bool dragonsNeckCentering;
    private DateTime nextDragonsNeckCenterUtc;

    internal bool RefreshCutsceneHold(DutyContextSnapshot context, bool pluginEnabled)
    {
        CancelDisabledTreasureCofferWork(context);
        if (ReleaseDisallowedActivityOwnership(context))
            return false;
        if (pluginEnabled && context.IsLoggedIn
            && (context.InInstancedDuty || context.CurrentDuty is not null || context.TerritoryTypeId == 0)
            && !context.IsUnsafeTransition && context.IsCutscene
            && (IsActiveOwnedDutyMode() || CurrentMode == OwnershipMode.Leaving))
        {
            cutscenePausedAtUtc ??= ReadUtcNow();
            CancelDragonsNeckCentering();
            StopNavigationIfNeeded();
            cardinalHoldInputService.Release("cutscene hold");
            treasureDoorStrafeInputService.Release("cutscene hold");
            ObserveTreasureFollowerRouteTransit(context, "cutscene hold");
            SetPhase(ExecutionPhase.TransitionHold, "Cutscene active; ADS movement and timers are paused.");
            return true;
        }

        ResumeCutsceneTimers();
        return false;
    }

    private void ResumeCutsceneTimers()
    {
        if (cutscenePausedAtUtc is not { } pausedAt)
            return;

        cutscenePausedAtUtc = null;
        var duration = ReadUtcNow() - pausedAt;
        if (duration <= TimeSpan.Zero)
            return;

        ShiftPausedTimer(ref interactionDispatchSettleUntilUtc, duration);
        ShiftPausedTimer(ref nextInteractAttemptUtc, duration);
        ShiftPausedTimer(ref nextNavigationCommandUtc, duration);
        ShiftPausedTimer(ref recoveryTargetReachedUtc, duration);
        ShiftPausedTimer(ref recoveryNavigationLastProgressUtc, duration);
        ShiftPausedTimer(ref pendingProgressionInteractResultUntilUtc, duration);
        ShiftPausedTimer(ref pendingProgressionInteractAfterWaitUntilUtc, duration);
        ShiftPausedTimer(ref interactArrivalWaitUntilUtc, duration);
        ShiftPausedTimer(ref treasureCofferRouteStartedUtc, duration);
        ShiftPausedTimer(ref treasureCofferLastProgressUtc, duration);
        ShiftPausedTimer(ref treasureCofferLockedNextRetryUtc, duration);
        ShiftPausedTimer(ref treasureRouteStuckLastProgressUtc, duration);
        ShiftPausedTimer(ref aquapolisRouteWiggleLastProgressUtc, duration);
        ShiftPausedTimer(ref aquapolisRouteWiggleUntilUtc, duration);
        ShiftPausedTimer(ref treasureFollowerDoorFollowThroughReachedUtc, duration);
        ShiftPausedTimer(ref treasureFollowerPostTransitSettleUntilUtc, duration);
        ShiftPausedTimer(ref treasureDoorNudgeLastProgressUtc, duration);
        ShiftPausedTimer(ref treasureDoorNudgeUntilUtc, duration);
        ShiftPausedTimer(ref manualDestinationLastProgressUtc, duration);
        ShiftPausedTimer(ref forceMarchArrivalWaitUntilUtc, duration);
        ShiftPausedTimer(ref closeRangeInteractFallbackLastProgressUtc, duration);
        ShiftPausedTimer(ref nextMountedCombatAttemptUtc, duration);
        ShiftPausedTimer(ref nextLeaveUiAttemptUtc, duration);
        ShiftPausedTimer(ref leaveLootDistributionWaitUntilUtc, duration);
        ShiftPausedTimer(ref leaveTreasureSweepClearSinceUtc, duration);
        ShiftPausedTimer(ref leaveTreasureSweepGraceUntilUtc, duration);
        ShiftPausedTimer(ref livePartyDamageProgressUntilUtc, duration);
        ShiftPausedTimer(ref activeCardinalHoldUntilUtc, duration);
    }

    private static void ShiftPausedTimer(ref DateTime timestamp, TimeSpan duration)
    {
        if (timestamp != DateTime.MinValue && timestamp != DateTime.MaxValue)
            timestamp += duration;
    }

    internal Func<bool> QueryPhoenixDownRecoveryHold { get; set; } = () => false;
    public bool IsPhoenixDownRecoveryHoldActive { get; private set; }

    internal bool RefreshPhoenixDownRecoveryHold(DutyContextSnapshot context, bool pluginEnabled)
    {
        CancelDisabledTreasureCofferWork(context);
        if (ReleaseDisallowedActivityOwnership(context))
            return false;
        var requested = false;
        if (pluginEnabled && context.IsLoggedIn && context.InInstancedDuty && !context.IsUnsafeTransition
            && (IsActiveOwnedDutyMode() || CurrentMode == OwnershipMode.Leaving && !explicitLeaveRequested))
        {
            try { requested = QueryPhoenixDownRecoveryHold(); }
            catch { /* Fren Rider absent or an older version: no hold request. */ }
        }

        if (requested && !IsPhoenixDownRecoveryHoldActive)
        {
            // Stop only on entry. Subsequent ticks must leave Fren Rider's recovery
            // navigation alone, and retain ADS ownership and the current run.
            ReleaseHyperFocus("Phoenix Down recovery");
            ReleaseCrystalTowerMovement(context, restore: true);
            InterruptCardinalHold("Phoenix Down recovery");
            StopMovementAssists();
            ClearInteractableCommitment();
            ClearCommittedForceMarchManualDestination();
        }
        if (!requested && IsPhoenixDownRecoveryHoldActive)
            nextNavigationCommandUtc = DateTime.MinValue;
        IsPhoenixDownRecoveryHoldActive = requested;
        if (requested)
            SetPhase(ExecutionPhase.RecoveryHint, "Phoenix Down recovery; duty progression paused. Ownership retained.");
        return requested;
    }
    private const float NavigationPhaseRange = 6f;
    private const float PreferredInteractArrivalRange = 0.8f;
    private const float CloseRecoveryInteractAttemptRange = 1.5f;
    internal const float DirectInteractAttemptRange = 2.0f;
    internal const float InteractableIdentityMatchRange = 2.0f;
    private const int RequiredInteractionAttemptLimit = 3;
    private const float PreferredMonsterArrivalRange = 2.0f;
    private const float PreferredFollowArrivalRange = 3.0f;
    private const float PreferredRecoveryArrivalRange = 2.0f;
    private const float PreferredFrontierArrivalRange = 4.0f;
    private const float ForceMarchArrivalRange = 1.0f;
    private const float TreasureFollowerRouteVerticalCap = 5.0f;
    private const float BossFightCombatGhostRange = 5.0f;
    private const float RequiredInteractionConsumedRelocationRange = 20.0f;
    private static readonly TimeSpan PostTeleportBossPriorityWindow = TimeSpan.FromSeconds(30);
    private (uint Territory, uint Duty, string Preset, Vector3 Position, DateTime At)? beforeDutyTeleport;
    private bool observedDutyTeleportTransition;
    private DateTime postTeleportBossPriorityUntilUtc;
    private const float TreasureDoorFollowThroughDistance = 10.0f;
    private const float TreasureDoorFollowThroughArrivalRange = 2.0f;
    private const float TreasureDoorFollowThroughStaleVerticalDelta = 20.0f;
    private const float TreasureDoorPlannerSameFloorVerticalDelta = 6.0f;
    private const uint AquapolisTerritoryTypeId = 558;
    private const uint BigCheekedCakeMonsters = 6942069; // Hello adventurer, are you enjoying my ai slop today :D
    private const uint PraetoriumMagitekCannonActionId = 1128;
    private const uint PraetoriumPhotonStreamActionId = 1129;
    private const float MountedCombatClusterRadius = 6.0f;
    private const float PhotonStreamFrontDotThreshold = 0.5f;
    private const float PraetoriumTrailingPackDotThreshold = 0.65f;
    private const float PraetoriumRearTargetMaxVerticalDelta = 10.0f;
    private const float DefaultMountedCombatActionRange = 50.0f;
    private const float PraetoriumBlindRearFallbackDistance = 1.0f;
    private const float RecoveryGhostRetireRadius = 8.0f;
    private const float RecoveryClusterArrivalRange = RecoveryGhostRetireRadius;
    private const float RecoveryTargetSimilarityRadius = RecoveryGhostRetireRadius;
    private const float RecoveryNavigationNoProgressDistance = 0.5f;
    private const float CloseRangeInteractFallbackHorizontalDistance = 2.5f;
    private const float CloseRangeInteractFallbackVerticalCap = 4.0f;
    private const float CloseRangeInteractFallbackProgressMargin = 0.2f;
    private const float TreasureCofferProgressMargin = 2.0f;
    private const float TreasureRouteStuckProgressDistance = 0.5f;
    private const float TreasureRouteStuckNudgeXOffset = 0.5f;
    private const float AquapolisRouteWiggleSideOffset = 1.25f;
    private const int TreasureFollowerDoorFollowThroughNudgeAttemptLimit = 2;
    private const float TreasureDoorNudgeProgressDistance = 0.5f;
    //private const float LeaveTreasureSweepHorizontalRange = 20.0f;
    private const float LeaveTreasureSweepHorizontalRange = 100.0f;
    private const float LeaveTreasureSweepVerticalCap = 5.0f;
    private const float ManualDestinationSatisfiedByProgressionRadius = 8.0f;
    private const float ManualDestinationNoProgressDistance = 0.5f;
    private const float InteractableRetryIdentityPositionBucketSize = 5.0f;
    private static readonly TimeSpan InteractAttemptCooldown = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan PreInteractMovementSettleDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan CloseRangeInteractFallbackNoProgressTimeout = TimeSpan.FromSeconds(3.0);
    private static readonly TimeSpan RequiredInteractionRetryDelay = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan NavigationRetryCooldown = TimeSpan.FromSeconds(2.0);
    private static readonly TimeSpan MapFlagNavigationRetryCooldown = TimeSpan.FromSeconds(6.0);
    private static readonly TimeSpan MountedCombatAttemptCooldown = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan RecoveryTruthSettleDelay = TimeSpan.FromSeconds(1.0);
    private static readonly TimeSpan RecoveryNavigationNoProgressTimeout = TimeSpan.FromSeconds(12.0);
    private static readonly TimeSpan ProgressionInteractResultSettleDelay = TimeSpan.FromSeconds(6.0);
    private static readonly TimeSpan TreasureCofferNoProgressTimeout = TimeSpan.FromSeconds(30.0);
    private static readonly TimeSpan TreasureCofferMaxNavigationDuration = TimeSpan.FromSeconds(75.0);
    private static readonly TimeSpan TreasureCofferLockedRetryDelay = TimeSpan.FromSeconds(15.0);
    private static readonly TimeSpan TreasureRouteStuckTimeout = TimeSpan.FromSeconds(10.0);
    private static readonly TimeSpan AquapolisRouteWiggleHoldDuration = TimeSpan.FromSeconds(1.0);
    private static readonly TimeSpan ManualDestinationNoProgressTimeout = TimeSpan.FromSeconds(12.0);
    private static readonly TimeSpan TreasureDoorNudgeStuckTimeout = TimeSpan.FromSeconds(10.0);
    private static readonly TimeSpan TreasureDoorNudgeHoldDuration = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan TreasureFollowerDoorFollowThroughTruthTimeout = TimeSpan.FromSeconds(8.0);
    private static readonly TimeSpan TreasureFollowerPostTransitSettleDelay = TimeSpan.FromSeconds(2.0);
    private static readonly TimeSpan TreasureFollowerPostCutsceneSettleDelay = TimeSpan.FromSeconds(4.0);
    private static readonly TimeSpan LeaveUiRetryCooldown = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan LeaveLootDistributionDelay = TimeSpan.FromSeconds(10.0);
    private static readonly TimeSpan LeaveTreasureSweepSettleDelay = TimeSpan.FromSeconds(2.0);
    private static readonly TimeSpan LeaveFinalCofferSpawnGrace = TimeSpan.FromSeconds(2.0);
    private static readonly TimeSpan LeavePromptLogCooldown = TimeSpan.FromSeconds(5.0);
    private static readonly TimeSpan LivePartyDamageProgressWindow = TimeSpan.FromSeconds(4.0);
    private const float LivePartyDamageProgressRange = 35.0f;
    private const string TreasureCofferLockedTightMessage = "The coffer is locked tight.";
    private const string TreasureDoorLockonCommand = "/lockon";

    private readonly IDataManager dataManager;
    private readonly IObjectTable objectTable;
    private readonly ITargetManager targetManager;
    private readonly ICommandManager commandManager;
    private readonly ObservationMemoryService observationMemoryService;
    private readonly DungeonFrontierService dungeonFrontierService;
    private readonly MapFlagService mapFlagService;
    private readonly ObjectPriorityRuleService objectPriorityRuleService;
    private readonly HyperFocusLeaseService hyperFocusLeaseService;
    private readonly TreasureDoorStrafeInputService treasureDoorStrafeInputService;
    private readonly CardinalHoldInputService cardinalHoldInputService;
    private readonly Configuration configuration;
    private readonly IPluginLog? log;
    private readonly Dictionary<uint, MountedCombatAction[]> mountedCombatActionCache = [];
    private readonly HashSet<uint> loggedMountedCombatActionMounts = [];
    private string? committedInteractableKey;
    private uint committedInteractableMapId;
    private PlannerObjectiveKind committedInteractableObjectiveKind = PlannerObjectiveKind.None;
    private ulong lastInteractGameObjectId;
    private bool interactionAttemptDispatched;
    private bool interactionAttemptIsTreasureCoffer;
    private ulong interactionCancellationGeneration;
    private DateTime interactionDispatchSettleUntilUtc;
    private (uint Territory, uint Content) interactionAttemptDuty;
    private OwnershipMode interactionAttemptOwnerMode;
    private DateTime nextInteractAttemptUtc;
    private string? treasureDoorLockonBeforeRetryKey;
    private DateTime nextNavigationCommandUtc;
    private ulong movementTargetGameObjectId;
    private bool navigationActive;
    private bool navigationTargetsTreasureCoffer;
    private ulong hyperFocusTargetGameObjectId;
    private bool mapFlagNavigationActive;
    private bool unsafeTransitionNavigationStopLatched;
    private bool treasureDungeonCombatStopLatched;
    private PlannerObjectiveKind recoveryTargetObjectiveKind = PlannerObjectiveKind.None;
    private Vector3? recoveryTargetPosition;
    private DateTime recoveryTargetReachedUtc;
    private PlannerObjectiveKind recoveryNavigationObjectiveKind = PlannerObjectiveKind.None;
    private string? recoveryNavigationTargetKey;
    private Vector3? recoveryNavigationBaselinePosition;
    private DateTime recoveryNavigationLastProgressUtc;
    private ObservedInteractable? pendingProgressionInteractable;
    private DungeonFrontierPoint? pendingTreasureDoorTransitionPoint;
    private DungeonFrontierPoint? pendingSatisfiedManualDestination;
    private string? pendingSatisfiedManualInteractableKey;
    private DateTime pendingProgressionInteractResultUntilUtc;
    private DateTime pendingProgressionInteractAfterWaitUntilUtc;
    private int pendingRequiredInteractionAttemptsSent;
    private bool pendingTreasureFollowerLootFollowThrough;
    private ObservedInteractable? pendingCloseRecoveryInteractable;
    private DungeonFrontierPoint? committedForceMarchManualDestination;
    private DungeonFrontierPoint? forceMarchArrivalWaitPoint;
    private DateTime forceMarchArrivalWaitUntilUtc;
    private string? interactArrivalWaitKey;
    private DateTime interactArrivalWaitUntilUtc;
    private bool interactArrivalWaitIncludesMovementSettle;
    private string? treasureCofferRouteKey;
    private DateTime treasureCofferRouteStartedUtc;
    private DateTime treasureCofferLastProgressUtc;
    private float treasureCofferBestHorizontalDistance = float.MaxValue;
    private string? treasureCofferLockedRetryKey;
    private DateTime treasureCofferLockedNextRetryUtc;
    private string? treasureRouteStuckTargetKey;
    private Vector3? treasureRouteStuckBaselinePosition;
    private DateTime treasureRouteStuckLastProgressUtc;
    private int treasureRouteStuckOffsetAttempt;
    private string? aquapolisRouteWiggleTargetKey;
    private Vector3? aquapolisRouteWiggleBaselinePosition;
    private DateTime aquapolisRouteWiggleLastProgressUtc;
    private int aquapolisRouteWiggleAttempt;
    private DateTime aquapolisRouteWiggleUntilUtc = DateTime.MinValue;
    private Vector3 aquapolisRouteWiggleDestination;
    private string? treasureFollowerDoorFollowThroughCandidateKey;
    private DungeonFrontierPoint? treasureFollowerDoorFollowThroughCandidatePoint;
    private DungeonFrontierPoint? treasureFollowerDoorFollowThroughPoint;
    private bool treasureFollowerDoorFollowThroughTransitObserved;
    private bool treasureFollowerDoorFollowThroughReached;
    private DateTime treasureFollowerDoorFollowThroughReachedUtc = DateTime.MinValue;
    private bool treasureFollowerRouteTransitHoldLatched;
    private bool treasureFollowerRouteTransitCutsceneSeen;
    private DateTime treasureFollowerPostTransitSettleUntilUtc = DateTime.MinValue;
    private string treasureFollowerPostTransitSettleReason = string.Empty;
    private bool treasureFollowerPostTransitSettleStopSent;
    private string? treasureDoorNudgeTargetKey;
    private Vector3? treasureDoorNudgeBaselinePosition;
    private DateTime treasureDoorNudgeLastProgressUtc;
    private int treasureDoorNudgeAttempt;
    private DateTime treasureDoorNudgeUntilUtc = DateTime.MinValue;
    private StrafeDirection treasureDoorNudgeDirection = StrafeDirection.None;
    private string? manualDestinationNoProgressTargetKey;
    private ulong? manualDestinationNavigationTargetId;
    private Vector3? manualDestinationNoProgressBaselinePosition;
    private DateTime manualDestinationLastProgressUtc;
    private string currentManualDestinationTarget = string.Empty;
    private float? currentManualDestinationDistance;
    private string? closeRangeInteractFallbackKey;
    private DateTime closeRangeInteractFallbackLastProgressUtc;
    private float closeRangeInteractFallbackBestHorizontalDistance = float.MaxValue;
    private DateTime nextMountedCombatAttemptUtc;
    private DateTime nextLeaveUiAttemptUtc;
    private DateTime leaveLootDistributionWaitUntilUtc;
    private DateTime leaveTreasureSweepClearSinceUtc;
    private DateTime leaveTreasureSweepGraceUntilUtc;
    private bool leaveTreasureInteractionSent;
    private bool leaveTreasureSweepStarted;
    private bool leaveTreasureSweepGraceLogged;
    private bool leaveTreasureSweepClearLogged;
    private bool leaveLootDistributionWaitLogged;
    private bool leaveDutyExitArmed;
    private bool explicitLeaveRequested;
    private bool releaseAfterCompletionSweep;
    private (uint Territory, uint Content)? activeCompletionTreasureSweepDuty;
    private bool leaveReturnPromptOpened;
    private bool leaveRespawnAccepted;
    private (uint Territory, uint Content)? completedDuty;
    public (uint Territory, uint Content)? CompletionTreasureSweepWithoutExitDuty { get; private set; }
    public bool CompletionTreasureSweepCompleted { get; private set; }
    private string lastLoggedLeaveTreasureKey = string.Empty;
    private string lastLoggedLeavePromptKey = string.Empty;
    private DateTime lastLoggedLeavePromptAtUtc = DateTime.MinValue;
    private readonly Dictionary<ulong, uint> recentVisiblePartyMemberHp = [];
    private readonly Dictionary<ulong, uint> recentNearbyMonsterHp = [];
    private DateTime livePartyDamageProgressUntilUtc;
    private string lastMountedCombatYieldObjective = string.Empty;
    private string lastMountedCombatPhotonFallbackKey = string.Empty;
    private string lastMountedCombatRearPreferenceKey = string.Empty;
    private string lastMountedCombatAggressionModeKey = string.Empty;
    private string lastMountedCombatNoMagitekCannonResolutionKey = string.Empty;
    private string lastMountedCombatBlindRearFallbackKey = string.Empty;
    private readonly HashSet<string> loggedLiveTargetNavigationModes = [];
    private string? bossFightCombatGhostKey;
    private string bossFightCombatGhostName = string.Empty;
    private uint bossFightCombatGhostMapId;
    private string currentDialogAutomationStatus = string.Empty;
    private bool higherLowerAutomationHold;
    private bool higherLowerBlocksDutyExit;
    private string higherLowerAutomationStatus = string.Empty;
    private DateTime higherLowerLastActivityUtc = DateTime.MinValue;
    private bool higherLowerOwnedMovementHoldLogged;
    private bool higherLowerDutyExitHoldLogged;
    private bool treasureFollowerBmraiOwnsMovement;
    private string treasureFollowerBmraiMovementStatus = "No treasure portal opener captured.";
    private string lastTreasureFollowerBmraiMovementHoldLogKey = string.Empty;
    private string lastTreasureFollowerAdsNavFallbackLogKey = string.Empty;
    private string lastTreasureFollowerSelectYesnoPreserveLogKey = string.Empty;
    private string lastTreasureFollowerDoorFollowThroughRetargetLogKey = string.Empty;
    private string? activeDebugCommandRuleIdentity;
    private readonly CardinalHoldGhostTracker cardinalHoldGhosts = new();
    private CardinalHoldRule? activeCardinalHold;
    private DateTime activeCardinalHoldUntilUtc = DateTime.MinValue;

    public ExecutionService(
        IDataManager dataManager,
        IObjectTable objectTable,
        ITargetManager targetManager,
        ICommandManager commandManager,
        ObservationMemoryService observationMemoryService,
        DungeonFrontierService dungeonFrontierService,
        MapFlagService mapFlagService,
        ObjectPriorityRuleService objectPriorityRuleService,
        HyperFocusLeaseService hyperFocusLeaseService,
        TreasureDoorStrafeInputService treasureDoorStrafeInputService,
        CardinalHoldInputService cardinalHoldInputService,
        Configuration configuration,
        IPluginLog? log = null)
    {
        this.dataManager = dataManager;
        this.objectTable = objectTable;
        this.targetManager = targetManager;
        this.commandManager = commandManager;
        this.observationMemoryService = observationMemoryService;
        this.dungeonFrontierService = dungeonFrontierService;
        this.mapFlagService = mapFlagService;
        this.objectPriorityRuleService = objectPriorityRuleService;
        this.hyperFocusLeaseService = hyperFocusLeaseService;
        this.treasureDoorStrafeInputService = treasureDoorStrafeInputService;
        this.cardinalHoldInputService = cardinalHoldInputService;
        this.configuration = configuration;
        this.log = log;
    }

    private readonly record struct MountedCombatAction(uint ActionId, string Name, bool TargetArea, float Range);
    private readonly record struct MountedCombatTarget(ObservedMonster Observed, IGameObject GameObject, float HorizontalDistance, float Distance3d, float VerticalDelta);
    private readonly record struct MountedCombatClusterTarget(ObservedMonster Observed, IGameObject GameObject, float HorizontalDistance, float Distance3d, float VerticalDelta, int ClusterCount);
    private readonly record struct MountedCombatTargetResolution(MountedCombatAction Action, MountedCombatTarget Target, bool UseGroundTarget, string TargetSummary, bool UsedRearPreference);
    private readonly record struct TreasureRouteNavigationDecision(Vector3 Destination, bool ForceNavigationRestart, bool NudgeApplied, int NudgeAttempt, bool CandidateFailed);
    private readonly record struct TreasureDoorNavigationDecision(Vector3 Destination, ulong NavigationTargetId, string StatusText, bool StuckRecoveryExhausted);
    private readonly record struct RecoveryGhostTarget(string Key, Vector3 Position);

    public OwnershipMode CurrentMode { get; private set; } = OwnershipMode.Idle;
    public ExecutionPhase CurrentPhase { get; private set; } = ExecutionPhase.Idle;
    public string LastStatus { get; private set; } = "Idle.";

    public TreasureDungeonRole TreasureDungeonRole { get; private set; } = ADS.Models.TreasureDungeonRole.MapOpener;

    public string TreasureDungeonRoleDisplayName { get; private set; } = TreasureDungeonRoleInference.MapSeekerDisplayName;

    public string TreasureDungeonRoleSource { get; private set; } = "Default";

    public string TreasureDungeonRoleDetail { get; private set; } = "No external treasure-role source was active; ADS shows Map Seeker outside treasure duties.";

    public bool TreasureDungeonRoleAllowsOutsideBmraiFollow { get; private set; } = true;

    private TreasureDungeonRole EffectiveTreasureDungeonRole
        => dungeonFrontierService.EffectiveTreasureDungeonRole;

    public string CurrentManualDestinationTarget
        => currentManualDestinationTarget;

    public float? CurrentManualDestinationDistance
        => currentManualDestinationDistance;

    public double? ManualDestinationLastProgressAgeSeconds
        => manualDestinationNoProgressTargetKey is null || manualDestinationLastProgressUtc == DateTime.MinValue
            ? null
            : Math.Max(0, (TimerUtcNow - manualDestinationLastProgressUtc).TotalSeconds);

    public bool TreasureFollowerDoorFollowThroughActive
        => treasureFollowerDoorFollowThroughCandidateKey is not null;

    public string TreasureFollowerDoorFollowThroughCandidateKey
        => treasureFollowerDoorFollowThroughCandidateKey ?? string.Empty;

    public string TreasureFollowerDoorFollowThroughCandidateName
        => treasureFollowerDoorFollowThroughCandidatePoint?.Name ?? string.Empty;

    public string TreasureFollowerDoorFollowThroughTarget
        => treasureFollowerDoorFollowThroughPoint is { } point
            ? $"{point.Name} @ {FormatVector(point.Position)}"
            : string.Empty;

    public string TreasureFollowerDoorFollowThroughStage
    {
        get
        {
            if (HasPendingTreasureFollowerDoorFollowThrough())
                return treasureFollowerDoorFollowThroughReached ? "ClearThroughReached" : "ClearThrough";

            return EffectiveTreasureDungeonRole == ADS.Models.TreasureDungeonRole.Follower
                   && dungeonFrontierService.CurrentMode == FrontierMode.TreasureDungeon
                   && dungeonFrontierService.CurrentTarget is { IsTreasurePassageCandidate: true }
                ? "DoorThroat"
                : string.Empty;
        }
    }

    public double TreasureFollowerPostTransitSettleRemainingSeconds
        => GetRemainingSeconds(treasureFollowerPostTransitSettleUntilUtc);

    public bool IsOwned
        => CurrentMode is OwnershipMode.OwnedStartOutside or OwnershipMode.OwnedStartInside or OwnershipMode.OwnedResumeInside or OwnershipMode.Leaving;

    public void SetTreasureDungeonRole(TreasureDungeonRoleInference inference)
    {
        TreasureDungeonRole = inference.Role;
        TreasureDungeonRoleDisplayName = inference.DisplayName;
        TreasureDungeonRoleSource = inference.Source;
        TreasureDungeonRoleDetail = inference.Detail;
        TreasureDungeonRoleAllowsOutsideBmraiFollow = inference.AllowsOutsideBmraiFollow;
        ClearTreasureFollowerDoorFollowThrough(resetStuckTracking: true);
        ClearTreasureFollowerPostTransitSettle("treasure role changed");
    }

    public bool HandleChatMessage(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return false;

        if (TryArmTreasureDoorLockonRetry(message))
            return true;

        if (TryHandleCommittedInteractLocationFailure(message))
            return true;

        if (!message.Contains(TreasureCofferLockedTightMessage, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!IsActiveOwnedDutyMode()
            || committedInteractableObjectiveKind != PlannerObjectiveKind.TreasureCoffer
            || string.IsNullOrWhiteSpace(committedInteractableKey))
        {
            return false;
        }

        var now = TimerUtcNow;
        ArmTreasureCofferLockedRetry(committedInteractableKey, now, "locked-tight chat");
        observationMemoryService.ClearTreasureCofferSuppression(committedInteractableKey, "locked-tight chat");
        StopMovementAssists();
        SetPhase(
            ExecutionPhase.AttemptingInteractableObjective,
            $"Treasure coffer reported locked tight. ADS is holding the committed coffer and will retry in {TreasureCofferLockedRetryDelay.TotalSeconds:0}s.");
        return true;
    }

    private bool TryArmTreasureDoorLockonRetry(string message)
    {
        if (!IsTreasureDoorViewFailureMessage(message))
            return false;

        if (!IsActiveOwnedDutyMode()
            || committedInteractableObjectiveKind != PlannerObjectiveKind.TreasureDoor
            || string.IsNullOrWhiteSpace(committedInteractableKey)
            || pendingProgressionInteractable is not { Classification: InteractableClass.TreasureDoor } pendingDoor
            || pendingTreasureDoorTransitionPoint is null
            || !string.Equals(pendingDoor.Key, committedInteractableKey, StringComparison.Ordinal))
        {
            return false;
        }

        treasureDoorLockonBeforeRetryKey = committedInteractableKey;
        log?.Information(
            $"[ADS] Treasure door {pendingDoor.Name} reported view obstruction. ADS will send {TreasureDoorLockonCommand} before the next same-door retry.");
        SetPhase(
            ExecutionPhase.AttemptingInteractableObjective,
            $"Treasure door {pendingDoor.Name} reported not in view; ADS will lock on before the next same-door retry.");
        return true;
    }

    private static bool IsTreasureDoorViewFailureMessage(string message)
    {
        var normalized = NormalizeChatMessageForMatch(message);
        return normalized.Contains("not in view", StringComparison.Ordinal)
               || normalized.Contains("cannot see", StringComparison.Ordinal)
               || normalized.Contains("can not see", StringComparison.Ordinal);
    }

    private bool TryHandleCommittedInteractLocationFailure(string message)
    {
        if (!IsInteractLocationFailureMessage(message))
            return false;

        if (!IsActiveOwnedDutyMode()
            || string.IsNullOrWhiteSpace(committedInteractableKey))
        {
            return false;
        }

        var pendingInteractable = pendingProgressionInteractable;
        var interactableName = pendingInteractable?.Name ?? committedInteractableKey;
        if (pendingInteractable is not null && IsRetryCapablePendingInteractable(pendingInteractable))
        {
            ArmCloseInteractRecovery(pendingInteractable);
            pendingProgressionInteractResultUntilUtc = DateTime.MinValue;
            pendingProgressionInteractAfterWaitUntilUtc = DateTime.MinValue;
            StopMovementAssists();
            log?.Information($"[ADS] Interactable {interactableName} reported invalid interaction location; ADS retained the pending target and armed a {PreferredInteractArrivalRange:0.0}y retry approach.");
            SetPhase(
                ExecutionPhase.AttemptingInteractableObjective,
                $"Interactable {interactableName} reported invalid location; ADS will re-resolve it and close-navigate to {PreferredInteractArrivalRange:0.0}y before retrying.");
            return true;
        }

        var isTreasureDoor = committedInteractableObjectiveKind == PlannerObjectiveKind.TreasureDoor
                             || pendingInteractable?.Classification == InteractableClass.TreasureDoor;
        var attemptText = pendingRequiredInteractionAttemptsSent > 0
            ? $" attempt {pendingRequiredInteractionAttemptsSent}/{RequiredInteractionAttemptLimit}"
            : string.Empty;
        var detail = $"reported invalid interaction location{attemptText}; ADS is releasing the committed interactable so planner can re-resolve live truth instead of retrying from the same commitment.";

        if (isTreasureDoor)
            log?.Warning($"[ADS] Treasure door {interactableName} {detail}");
        else
            log?.Information($"[ADS] Interactable {interactableName} {detail}");

        ClearInteractableCommitment();
        StopMovementAssists();
        SetPhase(
            ExecutionPhase.AttemptingInteractableObjective,
            $"Interactable {interactableName} reported invalid location; ADS cleared the attempt window and will replan.");
        return true;
    }

    private static bool IsInteractLocationFailureMessage(string message)
        => NormalizeChatMessageForMatch(message)
            .Contains("unable to execute action from this location", StringComparison.Ordinal);

    private static string NormalizeChatMessageForMatch(string message)
    {
        var builder = new StringBuilder(message.Length);
        var previousWasSpace = true;
        foreach (var character in message.Normalize(NormalizationForm.FormKC))
        {
            var normalized = char.ToLowerInvariant(character);
            if (char.IsLetterOrDigit(normalized))
            {
                builder.Append(normalized);
                previousWasSpace = false;
                continue;
            }

            if (!previousWasSpace)
            {
                builder.Append(' ');
                previousWasSpace = true;
            }
        }

        if (builder.Length > 0 && builder[^1] == ' ')
            builder.Length--;

        return builder.ToString();
    }

    public void ReleaseHeldMovementKeys(string reason)
    {
        CancelDragonsNeckCentering();
        ReleaseHyperFocus(reason);
        InterruptCardinalHold(reason);
        var hadNudge = treasureDoorNudgeTargetKey != null || treasureDoorNudgeUntilUtc != DateTime.MinValue;
        var hadAquapolisWiggle = aquapolisRouteWiggleTargetKey != null || aquapolisRouteWiggleUntilUtc != DateTime.MinValue;
        ClearBossFightCombatGhost(reason);
        ClearTreasureFollowerDoorFollowThrough(resetStuckTracking: true);
        ClearTreasureFollowerPostTransitSettle(reason);
        ResetTreasureDoorJiggleTracking(releaseKeys: true);
        if (hadNudge)
            log?.Information($"[ADS] Cleared treasure door strafe nudge recovery during {reason}.");
        if (hadAquapolisWiggle)
            log?.Information($"[ADS] Cleared Aquapolis passage vnav side-step recovery during {reason}.");
    }

    private bool IsActiveOwnedDutyMode()
        => CurrentMode is OwnershipMode.OwnedStartOutside or OwnershipMode.OwnedStartInside or OwnershipMode.OwnedResumeInside;

    public void SetHigherLowerAutomationHold(bool hold, string status, bool blocksDutyExit, DateTime lastActivityUtc)
    {
        higherLowerAutomationHold = hold;
        higherLowerBlocksDutyExit = blocksDutyExit;
        higherLowerAutomationStatus = status;
        higherLowerLastActivityUtc = lastActivityUtc;
        if (!hold)
            higherLowerOwnedMovementHoldLogged = false;
        if (!blocksDutyExit)
            higherLowerDutyExitHoldLogged = false;
    }

    public void SetTreasureFollowerBmraiMovementAuthority(bool ownsMovement, string status)
    {
        treasureFollowerBmraiOwnsMovement = ownsMovement;
        treasureFollowerBmraiMovementStatus = string.IsNullOrWhiteSpace(status)
            ? "BMRAI/VBM treasure follow status unavailable."
            : status;
        if (!ownsMovement)
            lastTreasureFollowerBmraiMovementHoldLogKey = string.Empty;
        else
            treasureDoorStrafeInputService.Release("BMRAI/VBM treasure follow movement authority");
    }

    private string BuildTreasureRoleStatus()
        => $"Treasure role: {TreasureDungeonRoleDisplayName} ({TreasureDungeonRoleSource}).";

    private (uint Territory, uint Cfc)? explicitActivityDuty;

    internal bool ReleaseDisallowedActivityOwnership(DutyContextSnapshot context)
    {
        var policy = AutomationTerritoryPolicy.GetPolicy(context);
        var sameInstance = explicitActivityDuty == (context.TerritoryTypeId, context.ContentFinderConditionId);
        if (IsOwned && (policy == ActivityOwnershipPolicy.Excluded
            || policy == ActivityOwnershipPolicy.ExplicitOnly && !sameInstance))
        {
            Stop(context, AutomationTerritoryPolicy.GetReason(policy));
            return true;
        }
        if (!context.IsUnsafeTransition && !context.IsCutscene && context.TerritoryTypeId != 0
            && (!sameInstance || !context.InInstancedDuty))
            explicitActivityDuty = null;
        return false;
    }

    internal static string? GetStartBlocker(DutyContextSnapshot context, bool fromOutside)
    {
        var policy = AutomationTerritoryPolicy.GetPolicy(context);
        if (policy == ActivityOwnershipPolicy.Excluded)
            return AutomationTerritoryPolicy.GetReason(policy);
        if (fromOutside && policy == ActivityOwnershipPolicy.ExplicitOnly)
            return AutomationTerritoryPolicy.GetReason(policy);
        if (!fromOutside && !context.InInstancedDuty)
            return "Start inside requires being inside instanced duty.";
        if (!fromOutside && policy == ActivityOwnershipPolicy.ExplicitOnly
            && (!context.IsLoggedIn || context.IsUnsafeTransition || context.TerritoryTypeId == 0 || context.ContentFinderConditionId == 0))
            return "Wait for the current instance identity before starting this activity.";
        return null;
    }

    public bool StartDutyFromOutside()
    {
        CaptureRaidOwnership(default, manual: true);
        ResetCrystalTowerRuntime(crystalTowerLastContext, restoreMovement: true);
        CancelDebugReturn();
        explicitActivityDuty = null;
        CancelInteractionPause();
        ResetCompletionTreasureSweep();
        ResetLeaveState();
        InterruptCardinalHold("outside start");
        ClearInteractableCommitment();
        ClearCommittedForceMarchManualDestination();
        ClearBossFightCombatGhost("outside start");
        ClearTreasureFollowerPostTransitSettle("outside start");
        ResetRecoveryHold();
        CurrentMode = OwnershipMode.OwnedStartOutside;
        SetPhase(ExecutionPhase.OutsideQueue, "Queued outside start. ADS will claim ownership when you enter instanced duty.");
        return true;
    }

    public bool StartDutyFromInside(DutyContextSnapshot context, bool sweepWithoutExit = false)
    {
        if (GetStartBlocker(context, fromOutside: false) is { } blocker)
        {
            SetPhase(CurrentPhase, blocker);
            return false;
        }
        CaptureRaidOwnership(ReadRaidState(context), manual: true);
        ResetCrystalTowerRuntime(context, restoreMovement: true);
        CancelDebugReturn();
        CancelInteractionPause();
        ResetCompletionTreasureSweep();
        ResetLeaveState();
        InterruptCardinalHold("inside start");
        ClearInteractableCommitment();
        ClearCommittedForceMarchManualDestination();
        ClearBossFightCombatGhost("inside start");
        ClearTreasureFollowerPostTransitSettle("inside start");
        ResetRecoveryHold();
        if (!context.InInstancedDuty || sweepWithoutExit
            && (!context.IsLoggedIn || context.TerritoryTypeId == 0 || context.ContentFinderConditionId == 0))
        {
            CurrentMode = OwnershipMode.Idle;
            SetPhase(
                ExecutionPhase.Idle,
                "Start inside requires being inside instanced duty.");
            return false;
        }

        CurrentMode = OwnershipMode.OwnedStartInside;
        explicitActivityDuty = (context.TerritoryTypeId, context.ContentFinderConditionId);
        if (sweepWithoutExit)
            CompletionTreasureSweepWithoutExitDuty = (context.TerritoryTypeId, context.ContentFinderConditionId);
        SetPhase(
            ExecutionPhase.WaitingForTruth,
            $"Owned inside {context.CurrentDuty?.EnglishName}. ADS now runs the staged execution phase engine for this duty. {BuildTreasureRoleStatus()}");
        return true;
    }

    public bool ResumeDutyFromInside(DutyContextSnapshot context)
    {
        if (GetStartBlocker(context, fromOutside: false) is { } blocker)
        {
            SetPhase(CurrentPhase, blocker);
            return false;
        }
        CaptureRaidOwnership(ReadRaidState(context), manual: true);
        ResetCrystalTowerRuntime(context, restoreMovement: true);
        CancelDebugReturn();
        CancelInteractionPause();
        ResetCompletionTreasureSweep();
        ResetLeaveState();
        InterruptCardinalHold("inside resume");
        ClearInteractableCommitment();
        ClearCommittedForceMarchManualDestination();
        ClearBossFightCombatGhost("inside resume");
        ClearTreasureFollowerPostTransitSettle("inside resume");
        ResetRecoveryHold();
        if (!context.InInstancedDuty)
        {
            CurrentMode = OwnershipMode.Idle;
            SetPhase(
                ExecutionPhase.Idle,
                "Resume requires being inside instanced duty.");
            return false;
        }

        CurrentMode = OwnershipMode.OwnedResumeInside;
        explicitActivityDuty = (context.TerritoryTypeId, context.ContentFinderConditionId);
        SetPhase(
            ExecutionPhase.WaitingForTruth,
            $"Resumed ownership inside {context.CurrentDuty?.EnglishName}. ADS execution phases are active. {BuildTreasureRoleStatus()}");
        return true;
    }

    public bool LeaveDuty(DutyContextSnapshot context, bool considerTreasureCoffers)
        => BeginLeaveDuty(context, considerTreasureCoffers);

    private bool BeginLeaveDuty(DutyContextSnapshot context, bool considerTreasureCoffers, string? raidSessionId = null)
    {
        ReadRaidState(context); // Cancel an inherited exit before accepting this new explicit request.
        CancelDebugReturn();
        IsPhoenixDownRecoveryHoldActive = false;
        InterruptCardinalHold("leave request");
        if (!context.InInstancedDuty)
        {
            SetPhase(CurrentPhase, "Leave requires being inside duty.");
            return false;
        }

        CancelInteractionPause();
        ResetCrystalTowerRuntime(context, restoreMovement: true);
        ReleaseHyperFocus("leave request");
        StopMovementAssists();
        ClearInteractableCommitment();
        ClearCommittedForceMarchManualDestination();
        ClearBossFightCombatGhost("manual leave request");
        ClearTreasureFollowerPostTransitSettle("manual leave request");
        ResetCompletionTreasureSweep();
        ResetLeaveState();
        explicitLeaveRequested = true;
        raidLeaveSessionId = raidSessionId;
        considerTreasureCoffers &= AreTreasureCoffersEnabled(context);
        if (considerTreasureCoffers)
            BeginLeaveTreasureSweep(TimerUtcNow, "manual leave request");
        CurrentMode = OwnershipMode.Leaving;
        SetPhase(
            ExecutionPhase.LeavingDuty,
            considerTreasureCoffers
                ? "Leave requested. Final treasure sweep started before duty exit."
                : "Leave requested. Treasure-coffer scan is off; preparing duty exit.");
        if (raidSessionId is null)
            TryHandleLeaveRespawn(context);
        return true;
    }

    internal bool IsLeaveRequested => CurrentMode == OwnershipMode.Leaving && explicitLeaveRequested;

    internal void ResetDutyCompletion()
    {
        completedDuty = null;
        ResetCompletionTreasureSweep();
    }

    private void ResetCompletionTreasureSweep()
    {
        CompletionTreasureSweepWithoutExitDuty = null;
        CompletionTreasureSweepCompleted = false;
    }

    internal void ObserveDutyCompletion(DutyContextSnapshot context)
    {
        // BoundByDuty and duty identity can temporarily disappear during an entrance respawn.
        if (!context.IsLoggedIn || !context.IsUnsafeTransition && !context.InInstancedDuty)
        {
            ResetDutyCompletion();
            return;
        }

        if (context.IsUnsafeTransition)
            return;
        var duty = (context.TerritoryTypeId, context.ContentFinderConditionId);
        if (completedDuty != duty)
            completedDuty = null;
        if (CompletionTreasureSweepWithoutExitDuty is not null && CompletionTreasureSweepWithoutExitDuty != duty)
            ResetCompletionTreasureSweep();
    }

    internal void MarkDutyCompleted(DutyContextSnapshot context, uint territoryId, uint contentId)
    {
        ObserveDutyCompletion(context);
        if (context.IsLoggedIn && context.InInstancedDuty
            && territoryId != 0 && contentId != 0
            && context.TerritoryTypeId == territoryId && context.ContentFinderConditionId == contentId)
            completedDuty = (territoryId, contentId);
    }

    public bool BeginDutyCompletionTreasureSweep(DutyContextSnapshot context, string dutyName)
    {
        if (!context.InInstancedDuty)
        {
            SetPhase(CurrentPhase, $"Duty completed: {dutyName}, but ADS is already outside duty.");
            return false;
        }

        var duty = (context.TerritoryTypeId, context.ContentFinderConditionId);
        var raid = ReadRaidState(context);
        if (raid.Enabled && (!raid.Matches(context) || !raid.AdsLootEnabled))
        {
            CompleteDuty(dutyName);
            return true;
        }
        if ((CurrentMode == OwnershipMode.Leaving && !explicitLeaveRequested
             && activeCompletionTreasureSweepDuty == duty && leaveTreasureSweepStarted)
            || (CompletionTreasureSweepCompleted && CompletionTreasureSweepWithoutExitDuty == duty))
            return true;

        CancelInteractionPause();
        ResetCrystalTowerRuntime(context, restoreMovement: true);
        ReleaseHyperFocus("duty completion treasure sweep");
        StopMovementAssists();
        ClearInteractableCommitment();
        ClearCommittedForceMarchManualDestination();
        ClearBossFightCombatGhost("duty completion treasure sweep");
        ClearTreasureFollowerPostTransitSettle("duty completion treasure sweep");
        ResetRecoveryHold();
        ResetLeaveState();
        BeginLeaveTreasureSweep(TimerUtcNow, $"DutyCompleted for {dutyName}");
        activeCompletionTreasureSweepDuty = duty;
        releaseAfterCompletionSweep = context.CurrentDuty?.ContentTypeRowId == 30
                                      || CompletionTreasureSweepWithoutExitDuty == duty || raid.Enabled
                                      || HasDadChestOverride(context);
        CurrentMode = OwnershipMode.Leaving;
        SetPhase(
            ExecutionPhase.LeavingDuty,
            $"Duty completed: {dutyName}. Final treasure sweep started; ADS will "
            + (releaseAfterCompletionSweep ? "release ownership after coffers and loot settle." : "arm duty exit after coffers and loot settle."));
        return true;
    }

    public void Stop(DutyContextSnapshot context, string? idleStatus = null)
    {
        ClearDutyTeleportPriority();
        ClearRaidOwnership();
        ResetCrystalTowerRuntime(context, restoreMovement: true);
        CancelDebugReturn();
        explicitActivityDuty = null;
        ResumeCutsceneTimers();
        CancelInteractionPause();
        IsPhoenixDownRecoveryHoldActive = false;
        ReleaseHyperFocus("stop");
        InterruptCardinalHold("stop");
        StopMovementAssists();
        ClearInteractableCommitment();
        ClearCommittedForceMarchManualDestination();
        ClearBossFightCombatGhost("stop");
        ClearTreasureFollowerPostTransitSettle("stop");
        ResetRecoveryHold();
        ResetCompletionTreasureSweep();
        ResetLeaveState();
        CurrentMode = string.IsNullOrWhiteSpace(idleStatus)
            ? (context.InInstancedDuty ? OwnershipMode.Observing : OwnershipMode.Idle)
            : OwnershipMode.Idle;
        SetPhase(
            CurrentMode == OwnershipMode.Observing ? ExecutionPhase.ObservingOnly : ExecutionPhase.Idle,
            idleStatus ?? (CurrentMode == OwnershipMode.Observing
                ? "Ownership released. ADS returned to observing-only mode."
                : "ADS stopped and ownership was released."));
    }

    public void CompleteDuty(string dutyName)
    {
        ClearRaidOwnership();
        ResetCrystalTowerRuntime(crystalTowerLastContext, restoreMovement: true);
        CancelDebugReturn();
        CancelInteractionPause();
        ReleaseHyperFocus("duty complete");
        ResetCardinalHolds("duty complete");
        StopMovementAssists();
        ClearInteractableCommitment();
        ClearCommittedForceMarchManualDestination();
        ClearBossFightCombatGhost("duty complete");
        ClearTreasureFollowerPostTransitSettle("duty complete");
        ResetRecoveryHold();
        ResetLeaveState();
        CurrentMode = OwnershipMode.Observing;
        SetPhase(
            ExecutionPhase.ObservingOnly,
            $"Duty completed: {dutyName}. ADS stopped automation and cleared recovery follow-through; use Start/Resume for another run.");
    }

    public void ResetCardinalHoldGhosts(string reason)
        => ResetCardinalHolds(reason);

    public void Update(
        DutyContextSnapshot context,
        PlannerSnapshot planner,
        ObservationSnapshot observation,
        bool pluginEnabled,
        bool considerTreasureCoffers,
        string dialogAutomationStatus,
        bool sessionDebugEnabled = false)
    {
        ObserveDutyTeleport(context, pluginEnabled);
        CancelDisabledTreasureCofferWork(context);
        RefreshCrystalTowerLifetime(context, pluginEnabled);
        if (!CanCenterInDragonsNeck(context, pluginEnabled))
            CancelDragonsNeckCentering();
        if (ReleaseDisallowedActivityOwnership(context))
            return;
        if (RefreshRaidProgressionHold(context))
            return;
        if (RefreshCutsceneHold(context, pluginEnabled))
            return;

        if (RefreshPhoenixDownRecoveryHold(context, pluginEnabled))
        {
            CancelInteractionPause();
            return;
        }
        if (RefreshInteractionActionHold(context, pluginEnabled,
                interactionAttemptDispatched && IsNativeInteractionActive(context), TimerUtcNow))
            return;
        if (TryHandleDragonsNeckCombat(context, pluginEnabled))
            return;
        currentDialogAutomationStatus = dialogAutomationStatus;
        UpdateDebugRuleCommand(context, planner, pluginEnabled, sessionDebugEnabled);
        if (!pluginEnabled
            || context.IsUnsafeTransition
            || !IsActiveOwnedDutyMode()
            || !context.InInstancedDuty
            || planner.ObjectiveKind != PlannerObjectiveKind.HyperFixatedAttackTarget)
        {
            ReleaseHyperFocus("ADS hyper-focus objective no longer active");
        }

        if (!pluginEnabled
            || !IsActiveOwnedDutyMode()
            || !context.InInstancedDuty
            || context.IsUnsafeTransition
            || context.InCombat
            || planner.Mode != PlannerMode.Recovery)
        {
            ResetRecoveryNavigationProgress();
        }

        UpdateCardinalGhostRecovery(context);
        UpdateUnsafeTransitionNavigationStop(context);
        UpdateTreasureFollowerRouteTransitClearStop(context, planner);
        ResetTreasureDungeonCombatNavigationStopLatchIfClear(context, planner);
        if (!context.InCombat)
            ClearBossFightCombatGhost("combat cleared");

        if (!pluginEnabled)
        {
            InterruptCardinalHold("plugin disabled");
            StopMovementAssists();
            ClearInteractableCommitment();
            ClearCommittedForceMarchManualDestination();
            ClearBossFightCombatGhost("plugin disabled");
            ClearTreasureFollowerPostTransitSettle("plugin disabled");
            ResetCompletionTreasureSweep();
            ResetLeaveState();
            CurrentMode = OwnershipMode.Idle;
            SetPhase(ExecutionPhase.Idle, "ADS disabled.");
            return;
        }

        if (context.IsUnsafeTransition)
        {
            InterruptCardinalHold("unsafe transition");
            ClearBossFightCombatGhost("unsafe transition");
            UpdateUnsafeTransitionHold(context);
            return;
        }

        if (TryHandleCrystalTower(context, observation))
            return;

        if (TryUpdateCardinalHold(context))
            return;

        switch (CurrentMode)
        {
            case OwnershipMode.OwnedStartOutside:
                var outsideRaid = ReadRaidState(context);
                if (outsideRaid.Enabled)
                {
                    Stop(context, "Raid mode cancelled the queued outside start; waiting for a fresh pull countdown.");
                    return;
                }
                if (!context.InInstancedDuty)
                {
                    ResetCardinalHolds("outside start waiting outside duty");
                    StopMovementAssists();
                    ClearInteractableCommitment();
                    ClearCommittedForceMarchManualDestination();
                    ClearBossFightCombatGhost("outside start waiting outside duty");
                    ClearTreasureFollowerPostTransitSettle("outside start waiting outside duty");
                    SetPhase(ExecutionPhase.OutsideQueue, "Waiting to enter instanced duty from outside.");
                    return;
                }

                UpdateOwnedPhase(context, planner, observation, $"Owned after outside start in {context.CurrentDuty?.EnglishName}.");
                return;

            case OwnershipMode.OwnedStartInside:
            case OwnershipMode.OwnedResumeInside:
                if (!context.InInstancedDuty)
                {
                    ResetCardinalHolds("duty ended");
                    StopMovementAssists();
                    ClearInteractableCommitment();
                    ClearCommittedForceMarchManualDestination();
                    ClearBossFightCombatGhost("duty ended");
                    ClearTreasureFollowerPostTransitSettle("duty ended");
                    ResetLeaveState();
                    CurrentMode = OwnershipMode.Idle;
                    SetPhase(ExecutionPhase.Idle, "Duty ended; ADS ownership released.");
                    return;
                }

                UpdateOwnedPhase(context, planner, observation, $"Owned in {context.CurrentDuty?.EnglishName}.");
                return;

            case OwnershipMode.Leaving:
                if (!context.InInstancedDuty)
                {
                    ResetCardinalHolds("duty exit detected");
                    StopMovementAssists();
                    ClearInteractableCommitment();
                    ClearCommittedForceMarchManualDestination();
                    ClearBossFightCombatGhost("duty exit detected");
                    ClearTreasureFollowerPostTransitSettle("duty exit detected");
                    observationMemoryService.Reset();
                    dungeonFrontierService.Reset();
                    ResetLeaveState();
                    CurrentMode = OwnershipMode.Idle;
                    SetPhase(ExecutionPhase.Idle, "Duty exit detected; ADS ownership released.");
                    return;
                }

                UpdateLeaveDuty(context, observation, considerTreasureCoffers);
                return;

            case OwnershipMode.Failed:
                if (!context.InInstancedDuty)
                {
                    ResetCardinalHolds("failure cleared outside duty");
                    StopMovementAssists();
                    ClearInteractableCommitment();
                    ClearCommittedForceMarchManualDestination();
                    ClearBossFightCombatGhost("failure cleared outside duty");
                    ResetLeaveState();
                    CurrentMode = OwnershipMode.Idle;
                    SetPhase(ExecutionPhase.Idle, "Failure state cleared outside duty.");
                    return;
                }

                SetPhase(ExecutionPhase.Failure, "ADS is in a failure state until the current unsupported ownership context clears.");
                return;
        }

        if (context.InInstancedDuty)
        {
            InterruptCardinalHold("ownership observing");
            StopMovementAssists();
            ClearInteractableCommitment();
            ClearCommittedForceMarchManualDestination();
            ClearBossFightCombatGhost("ownership observing");
            ClearTreasureFollowerPostTransitSettle("ownership observing");
            ResetLeaveState();
            CurrentMode = OwnershipMode.Observing;
            SetPhase(ExecutionPhase.ObservingOnly, "Observing only; ADS does not currently own this duty.");
            return;
        }

        StopMovementAssists();
        ResetCardinalHolds("ownership idle");
        ClearInteractableCommitment();
        ClearCommittedForceMarchManualDestination();
        ClearBossFightCombatGhost("ownership idle");
        ClearTreasureFollowerPostTransitSettle("ownership idle");
        ResetLeaveState();
        CurrentMode = OwnershipMode.Idle;
        SetPhase(ExecutionPhase.Idle, "Idle.");
    }

    internal Func<bool> QueryInteractionDialog { get; set; } = () =>
        GameInteractionHelper.IsAddonVisible("SelectYesno")
        || GameInteractionHelper.IsAddonVisible("SelectString")
        || GameInteractionHelper.IsAddonVisible("SelectIconString")
        || GameInteractionHelper.IsAddonVisible("Talk");

    private bool IsNativeInteractionActive(DutyContextSnapshot context)
        => context.IsInteractionActionActive || QueryInteractionDialog();

    internal void CancelInteractionPause(DutyContextSnapshot? context = null, bool allowRestore = false)
    {
        unchecked { interactionCancellationGeneration++; }
        interactionAttemptDispatched = false;
        interactionAttemptIsTreasureCoffer = false;
        interactionDispatchSettleUntilUtc = DateTime.MinValue;
        interactionAttemptDuty = default;
        ReleaseInteractionVbmPause(context, allowRestore);
    }

    internal bool CancelDisabledTreasureCofferWork(DutyContextSnapshot context)
    {
        if (AreTreasureCoffersEnabled(context))
            return false;

        var cofferAttempt = interactionAttemptIsTreasureCoffer;
        var cofferCommitment = committedInteractableObjectiveKind is PlannerObjectiveKind.TreasureCoffer or PlannerObjectiveKind.TreasureFollowerLoot
            || cofferAttempt && committedInteractableKey is not null
            || pendingProgressionInteractable is { } pending
                && IsTreasureCofferWork(context, pending)
            || pendingCloseRecoveryInteractable is { } recovery
                && IsTreasureCofferWork(context, recovery)
            || treasureCofferRouteKey is not null
            || treasureCofferLockedRetryKey is not null;
        var cofferNavigation = navigationTargetsTreasureCoffer;
        var cofferSweep = leaveTreasureSweepStarted || leaveTreasureInteractionSent;
        if (cofferCommitment)
            ClearInteractableCommitment();
        if (cofferNavigation)
        {
            navigationTargetsTreasureCoffer = false;
            StopNavigationForTreasureRouteNudge();
        }
        if (cofferAttempt || cofferCommitment)
            CancelInteractionPause(context, allowRestore: true);

        // Keep the explicit leave/completion owner and any unrelated exit prompt.
        leaveTreasureSweepStarted = false;
        leaveTreasureInteractionSent = false;
        leaveTreasureSweepClearSinceUtc = DateTime.MinValue;
        leaveTreasureSweepGraceUntilUtc = DateTime.MinValue;
        leaveLootDistributionWaitUntilUtc = DateTime.MinValue;
        leaveTreasureSweepGraceLogged = false;
        leaveTreasureSweepClearLogged = false;
        leaveLootDistributionWaitLogged = false;
        lastLoggedLeaveTreasureKey = string.Empty;
        return cofferAttempt || cofferCommitment || cofferNavigation || cofferSweep;
    }

    internal bool RefreshInteractionActionHold(DutyContextSnapshot context, bool pluginEnabled,
        bool nativeInteractionActive, DateTime now)
    {
        CancelDisabledTreasureCofferWork(context);
        if (!pluginEnabled || !context.IsLoggedIn || !context.InInstancedDuty || context.IsUnsafeTransition
            || !(IsActiveOwnedDutyMode() || CurrentMode == OwnershipMode.Leaving)
            || interactionAttemptDispatched && (interactionAttemptDuty != (context.TerritoryTypeId, context.ContentFinderConditionId)
                || interactionAttemptOwnerMode != CurrentMode))
        {
            CancelInteractionPause();
            return false;
        }

        if (!interactionAttemptDispatched)
            return false;

        // The original settle time is only a floor. An active action or dialog
        // keeps movement and VBM paused regardless of the retry timer.
        if (nativeInteractionActive || now < interactionDispatchSettleUntilUtc)
        {
            StopMovementAssists();
            SetPhase(ExecutionPhase.AttemptingInteractableObjective,
                "Interaction is active; ADS is holding movement until the native action and dialog finish.");
            return true;
        }

        interactionAttemptDispatched = false;
        if (committedInteractableKey is null)
            interactionAttemptIsTreasureCoffer = false;
        interactionDispatchSettleUntilUtc = DateTime.MinValue;
        ReleaseInteractionVbmPause(context, allowRestore: true);
        return false;
    }

    private void UpdateDebugRuleCommand(
        DutyContextSnapshot context,
        PlannerSnapshot planner,
        bool pluginEnabled,
        bool sessionDebugEnabled)
    {
        if (!pluginEnabled
            || !context.IsLoggedIn
            || !context.InInstancedDuty
            || context.IsUnsafeTransition
            || planner.Mode == PlannerMode.UnsafeTransition
            || !IsActiveOwnedDutyMode()
            || planner.ActiveRule is not { } activeRule)
        {
            activeDebugCommandRuleIdentity = null;
            return;
        }

        if (!objectPriorityRuleService.TryGetRuleActivationIdentity(
                activeRule,
                out var identity,
                out var isSavedCustomOverride))
        {
            return;
        }

        if (string.Equals(activeDebugCommandRuleIdentity, identity, StringComparison.Ordinal))
            return;

        activeDebugCommandRuleIdentity = identity;
        var command = activeRule.DebugCommand?.Trim();
        if (!sessionDebugEnabled
            || !isSavedCustomOverride
            || string.IsNullOrWhiteSpace(command))
        {
            return;
        }

        if (GameInteractionHelper.TrySendChatCommand(commandManager, command, log))
        {
            log?.Information($"[ADS][DebugRule] Sent the one-shot debug command for active rule {identity}.");
            return;
        }

        log?.Warning($"[ADS][DebugRule] Failed to send the one-shot debug command for active rule {identity}; this activation will not retry.");
    }

    private void ObserveDutyTeleport(DutyContextSnapshot context, bool pluginEnabled)
    {
        if (!pluginEnabled || !context.IsLoggedIn || !IsActiveOwnedDutyMode()
            || !objectPriorityRuleService.HoldStartupRotation || objectTable.LocalPlayer is { IsDead: true })
        {
            ClearDutyTeleportPriority();
            return;
        }

        if (context.IsUnsafeTransition)
        {
            observedDutyTeleportTransition |= beforeDutyTeleport.HasValue;
            postTeleportBossPriorityUntilUtc = DateTime.MinValue;
            return;
        }

        if (context.IsCutscene)
            return;

        if (!context.InInstancedDuty || context.TerritoryTypeId == 0 || context.ContentFinderConditionId == 0)
        {
            ClearDutyTeleportPriority();
            return;
        }

        if (objectTable.LocalPlayer is not { } player)
            return;

        var preset = objectPriorityRuleService.ActivePresetName;
        if (beforeDutyTeleport is { } from && (from.Territory != context.TerritoryTypeId
            || from.Duty != context.ContentFinderConditionId || !StringComparer.OrdinalIgnoreCase.Equals(from.Preset, preset)))
            ClearDutyTeleportPriority();

        var now = TimerUtcNow;
        if (beforeDutyTeleport is { } origin && IsDutyTeleportDisplacement(origin.Position, player.Position,
                now - origin.At, observedDutyTeleportTransition, context.InCombat, context.Jumping || context.Jumping61))
            postTeleportBossPriorityUntilUtc = now + PostTeleportBossPriorityWindow;

        beforeDutyTeleport = (context.TerritoryTypeId, context.ContentFinderConditionId, preset, player.Position, now);
        observedDutyTeleportTransition = false;
    }

    internal static bool IsDutyTeleportDisplacement(Vector3 from, Vector3 to, TimeSpan elapsed, bool sawTransition, bool inCombat, bool jumping)
        => Vector3.Distance(from, to) >= RequiredInteractionConsumedRelocationRange
            && (sawTransition || !inCombat && !jumping && elapsed > TimeSpan.Zero && elapsed <= TimeSpan.FromMilliseconds(250));

    private void ClearDutyTeleportPriority()
    {
        beforeDutyTeleport = null;
        observedDutyTeleportTransition = false;
        postTeleportBossPriorityUntilUtc = DateTime.MinValue;
    }

    private void UpdateOwnedPhase(DutyContextSnapshot context, PlannerSnapshot planner, ObservationSnapshot observation, string prefix)
    {
        if (!context.InCombat && !planner.IsCheckpointShortcut)
            PreferReturnShortcut = false;

        if (context.IsUnsafeTransition || planner.Mode == PlannerMode.UnsafeTransition)
        {
            ObserveTreasureFollowerRouteTransit(context, "unsafe transition hold");
            if (pendingProgressionInteractable is not null)
            {
                observationMemoryService.MarkProgressionInteractionSent(context, pendingProgressionInteractable);
                TryRetirePendingSatisfiedManualDestination(pendingProgressionInteractable, objectTable.LocalPlayer?.Position);
            }

            ClearInteractableCommitment();
            CompleteOrClearCommittedForceMarchForUnsafeTransition(context, "unsafe transition");
            ClearBossFightCombatGhost("unsafe transition");
            ResetRecoveryHold();
            StopMovementAssists(preserveTreasureFollowerDoorFollowThrough: ShouldPreserveTreasureFollowerDoorFollowThroughForTransit(context));
            SetPhase(ExecutionPhase.TransitionHold, $"{prefix} Waiting for safe post-transition duty truth before advancing.");
            return;
        }

        if (planner.ObjectiveKind == PlannerObjectiveKind.HyperFixatedAttackTarget)
        {
            TryAdvanceHyperFixatedAttackTarget(planner, observation, prefix);
            return;
        }

        if (ShouldHoldTreasureFollowerRouteTransit(context, planner))
        {
            ObserveTreasureFollowerRouteTransit(context, "treasure route transit hold");
            StopNavigationForTreasureRouteTransit();
            SetPhase(
                ExecutionPhase.TransitionHold,
                $"{prefix} Waiting for treasure entry/passage movement to settle.");
            return;
        }

        if (TryHoldTreasureFollowerPostTransitSettle(prefix))
            return;

        if (higherLowerAutomationHold)
        {
            PauseMovementAssistsForHigherLower();
            LogHigherLowerOwnedMovementHoldOnce();
            SetPhase(
                ExecutionPhase.AttemptingInteractableObjective,
                $"{prefix} {higherLowerAutomationStatus}");
            return;
        }

        if (TryHoldForceMarchArrivalWait(context, observation, prefix))
            return;

        if (committedForceMarchManualDestination is not null)
        {
            TryFirePraetoriumMountedCombatAction(context, observation, prefix, preserveMovement: true);
            if (TryAdvanceCommittedForceMarchManualDestination(context, planner, prefix))
                return;
        }

        if (IsForceMarchPlannerObjective(planner.ObjectiveKind))
        {
            TryFirePraetoriumMountedCombatAction(context, observation, prefix, preserveMovement: true);
            TryAdvanceFrontierObjective(context, planner, $"{prefix}");
            return;
        }

        if (TryHoldPendingProgressionInteractResult(context, planner, observation, prefix))
            return;

        if (GameInteractionHelper.IsAddonVisible("SelectYesno"))
        {
            StopMovementAssistsForSelectYesno(planner);
            SetPhase(
                ExecutionPhase.AttemptingInteractableObjective,
                $"{prefix} {BuildSelectYesnoHoldStatus("SelectYesno is visible; ADS is holding movement while dialog automation resolves the prompt.")}");
            return;
        }

        var settlingInteractable = ResolveCommittedInteractable(context, observation);
        if (settlingInteractable is not null && IsInteractMovementSettleActive(settlingInteractable))
        {
            TryAdvanceInteractableObjective(
                context,
                settlingInteractable,
                $"{prefix} Retaining the committed target during the pre-interact movement settle.");
            return;
        }

        if (TryHoldTreasureFollowerCombatYield(context, planner, observation, prefix))
            return;

        if ((context.InCombat || planner.Mode == PlannerMode.Combat)
            && !ShouldBypassCombatHold(context, planner, observation))
        {
            ResetRecoveryHold();
            StopMovementAssists(preserveTreasureFollowerDoorFollowThrough: HasPendingTreasureFollowerDoorFollowThrough());
            SetPhase(ExecutionPhase.CombatHold, BuildCombatHoldStatus(prefix, planner, observation));
            return;
        }

        if (TryAdvancePendingTreasureFollowerDoorFollowThrough(context, planner, prefix))
            return;

        var lockedRetryInteractable = ResolveCommittedInteractable(context, observation);
        if (lockedRetryInteractable is not null
            && TryAdvanceCommittedTreasureCofferLockedRetry(context, lockedRetryInteractable, prefix))
        {
            return;
        }

        if (TryAdvancePraetoriumMountedCombat(context, planner, observation, prefix))
            return;

        if ((planner.Mode != PlannerMode.Progression || !IsFrontierLikePlannerObjective(planner.ObjectiveKind))
            && !ShouldPreserveTreasureFollowerDoorFollowThroughForTransit(context))
            ClearTreasureFollowerDoorFollowThrough(resetStuckTracking: true);

        if (planner.Mode == PlannerMode.Recovery)
        {
            TryAdvanceRecoveryObjective(planner, observation, $"{prefix}");
            return;
        }

        ResetRecoveryHold();

        if (planner.Mode == PlannerMode.Progression)
        {
            var plannerInteractable = IsInteractablePlannerObjective(planner.ObjectiveKind)
                ? ResolveObservedInteractable(planner, observation)
                : null;
            var committedInteractable = ResolveCommittedInteractable(context, observation);
            if (committedInteractable is not null)
            {
                if (plannerInteractable is not null
                    && !IsEquivalentProgressionInteractable(plannerInteractable, committedInteractable)
                    && ShouldSwitchToPlannerInteractable(
                        context,
                        committedInteractable,
                        committedInteractableObjectiveKind,
                        plannerInteractable,
                        planner.ObjectiveKind,
                        out var switchReason))
                {
                    PrepareInteractableSwitch(
                        context,
                        committedInteractable,
                        committedInteractableObjectiveKind,
                        plannerInteractable,
                        planner.ObjectiveKind,
                        switchReason);
                    CommitInteractable(plannerInteractable, planner.ObjectiveKind);
                    TryAdvanceInteractableObjective(context, plannerInteractable, $"{prefix} {switchReason}");
                    return;
                }

                if (IsStickyInteractableCommitment(committedInteractableObjectiveKind, committedInteractable)
                    && planner.ObjectiveKind == committedInteractableObjectiveKind)
                {
                    var stickyTarget = committedInteractableObjectiveKind == PlannerObjectiveKind.TreasureFollowerLoot
                        ? "treasure follower sack"
                        : "treasure coffer";
                    TryAdvanceInteractableObjective(context, committedInteractable, $"{prefix} Following through on the committed {stickyTarget} so ADS does not bounce between loot and competing objectives.");
                    return;
                }

                if (planner.ObjectiveKind is PlannerObjectiveKind.RequiredInteractable
                    or PlannerObjectiveKind.CombatFriendlyInteractable
                    or PlannerObjectiveKind.ExpendableInteractable
                    or PlannerObjectiveKind.OptionalInteractable
                    or PlannerObjectiveKind.TreasureDoor
                    or PlannerObjectiveKind.TreasureCoffer
                    or PlannerObjectiveKind.TreasureFollowerLoot)
                {
                    var replannedInteractable = plannerInteractable;
                    if (replannedInteractable is not null && !IsEquivalentProgressionInteractable(replannedInteractable, committedInteractable))
                    {
                        CommitInteractable(replannedInteractable, planner.ObjectiveKind);
                        TryAdvanceInteractableObjective(context, replannedInteractable, $"{prefix} Switching follow-through to the planner's newer interactable selection.");
                        return;
                    }
                }
                else
                {
                    if (committedInteractableObjectiveKind == PlannerObjectiveKind.TreasureCoffer)
                    {
                        ClearInteractableCommitment();
                    }
                    else
                    {
                        var playerPosition = objectTable.LocalPlayer?.Position;
                        var committedDistance = playerPosition.HasValue
                            ? GetHorizontalDistance(committedInteractable.Position, playerPosition.Value)
                            : (float?)null;
                        if (committedDistance.HasValue && committedDistance.Value > NavigationPhaseRange)
                        {
                            ClearInteractableCommitment();
                        }
                    }
                }
            }

            committedInteractable = ResolveCommittedInteractable(context, observation);
            if (committedInteractable is not null)
            {
                TryAdvanceInteractableObjective(context, committedInteractable, $"{prefix} Following through on the previously selected interactable.");
                return;
            }

            if (ShouldContinueCommittedManualDestination(planner)
                && TryAdvanceCommittedManualDestination(context, $"{prefix}"))
            {
                return;
            }

            if (planner.ObjectiveKind is PlannerObjectiveKind.Monster or PlannerObjectiveKind.BossFightMonster)
            {
                TryAdvanceMonsterObjective(context, planner, observation, $"{prefix}");
                return;
            }

            if (planner.ObjectiveKind == PlannerObjectiveKind.FollowTarget)
            {
                TryAdvanceFollowObjective(planner, observation, $"{prefix}");
                return;
            }

            if (planner.ObjectiveKind is PlannerObjectiveKind.Frontier
                or PlannerObjectiveKind.MapXzDestination
                or PlannerObjectiveKind.XyzDestination
                or PlannerObjectiveKind.MapXzForceMarchDestination
                or PlannerObjectiveKind.XyzForceMarchDestination)
            {
                TryAdvanceFrontierObjective(context, planner, $"{prefix}");
                return;
            }

            if (planner.ObjectiveKind is PlannerObjectiveKind.RequiredInteractable
                or PlannerObjectiveKind.CombatFriendlyInteractable
                or PlannerObjectiveKind.ExpendableInteractable
                or PlannerObjectiveKind.OptionalInteractable
                or PlannerObjectiveKind.TreasureDoor
                or PlannerObjectiveKind.TreasureCoffer
                or PlannerObjectiveKind.TreasureFollowerLoot)
            {
                var selectedInteractable = plannerInteractable;
                if (selectedInteractable is null)
                {
                    StopMovementAssists();
                    SetPhase(ExecutionPhase.ReadyForInteractableObjective, $"{prefix} Interactable objective armed but not currently resolved in live object truth: {planner.Objective}");
                    return;
                }

                CommitInteractable(selectedInteractable, planner.ObjectiveKind);
                TryAdvanceInteractableObjective(context, selectedInteractable, $"{prefix}");
                return;
            }
        }

        if (dungeonFrontierService.TreasureFollowerDoorChaseHoldActive)
        {
            StopMovementAssists();
            var holdStatus = string.IsNullOrWhiteSpace(dungeonFrontierService.CurrentLabelStatus)
                ? "Waiting for treasure follower door-chase gate before chasing passage doors."
                : dungeonFrontierService.CurrentLabelStatus;
            SetPhase(ExecutionPhase.WaitingForTruth, $"{prefix} {holdStatus}");
            return;
        }

        StopMovementAssists();
        SetPhase(ExecutionPhase.WaitingForTruth, $"{prefix} Waiting for a stronger live objective signal.");
    }

    private void UpdateUnsafeTransitionHold(DutyContextSnapshot context)
    {
        PreferReturnShortcut = false;
        ObserveTreasureFollowerRouteTransit(context, "unsafe transition hold");
        if (pendingProgressionInteractable is not null)
        {
            observationMemoryService.MarkProgressionInteractionSent(context, pendingProgressionInteractable);
            TryRetirePendingSatisfiedManualDestination(pendingProgressionInteractable, objectTable.LocalPlayer?.Position);
        }

        ClearInteractableCommitment();
        CompleteOrClearCommittedForceMarchForUnsafeTransition(context, "unsafe transition hold");
        ClearBossFightCombatGhost("unsafe transition hold");
        ResetRecoveryHold();
        StopMovementAssists(preserveTreasureFollowerDoorFollowThrough: ShouldPreserveTreasureFollowerDoorFollowThroughForTransit(context));
        SetPhase(
            ExecutionPhase.TransitionHold,
            $"Unsafe transition active ({FormatUnsafeTransitionFlags(context)}); ADS stopped navigation and is waiting for stable post-transition duty truth.");
    }

    private void CompleteOrClearCommittedForceMarchForUnsafeTransition(DutyContextSnapshot context, string reason)
    {
        var committedDestination = committedForceMarchManualDestination;
        ClearCommittedForceMarchManualDestination();
        if (committedDestination is null)
            return;

        if (context.BetweenAreas || context.BetweenAreas51)
        {
            dungeonFrontierService.RetireManualDestination(
                committedDestination,
                DungeonFrontierService.ForceMarchTransitionReason,
                $"after {FormatUnsafeTransitionFlags(context)} transition while force-march was committed during {reason}.");
        }
    }

    private void TryAdvanceRecoveryObjective(PlannerSnapshot planner, ObservationSnapshot observation, string prefix)
    {
        var playerPosition = objectTable.LocalPlayer?.Position;
        if (!playerPosition.HasValue)
        {
            StopMovementAssists();
            SetPhase(ExecutionPhase.RecoveryHint, $"{prefix} Recovery phase selected but local player position was unavailable: {planner.Objective}");
            return;
        }

        var ghostTarget = ResolveRecoveryGhostTarget(planner, observation, playerPosition.Value);
        if (!ghostTarget.HasValue)
        {
            ResetRecoveryHold();
            StopMovementAssists();
            SetPhase(ExecutionPhase.RecoveryHint, $"{prefix} Recovery phase selected but no matching ghost position was resolved: {planner.Objective}");
            return;
        }

        var targetDistance = Vector3.Distance(playerPosition.Value, ghostTarget.Value.Position);
        if (targetDistance > RecoveryClusterArrivalRange)
        {
            ResetRecoveryArrivalHold();
            if (TryRetireRecoveryGhostForNoProgress(planner, ghostTarget.Value, playerPosition.Value, prefix))
                return;

            var preferredApproachPoint = BuildPreferredApproachPoint(playerPosition.Value, ghostTarget.Value.Position, PreferredRecoveryArrivalRange);
            TryBeginNavigation(BuildRecoveryTargetId(planner), preferredApproachPoint);
            SetPhase(
                ExecutionPhase.NavigatingToRecoveryObjective,
                $"{prefix} Recovering toward {planner.Objective} ({targetDistance:0.0}y) using ghost memory.");
            return;
        }

        StopMovementAssists();
        var now = TimerUtcNow;
        if (!MatchesRecoveryTarget(planner.ObjectiveKind, ghostTarget.Value.Position))
        {
            recoveryTargetObjectiveKind = planner.ObjectiveKind;
            recoveryTargetPosition = ghostTarget.Value.Position;
            recoveryTargetReachedUtc = now;
            SetPhase(
                ExecutionPhase.RecoveryHint,
                $"{prefix} Reached the recovery cluster area for {planner.Objective} ({targetDistance:0.0}y). Holding briefly for stronger live truth.");
            return;
        }

        if (now - recoveryTargetReachedUtc < RecoveryTruthSettleDelay)
        {
            SetPhase(
                ExecutionPhase.RecoveryHint,
                $"{prefix} Reached the recovery cluster area for {planner.Objective} ({targetDistance:0.0}y). Holding briefly for stronger live truth.");
            return;
        }

        var retiredCount = observationMemoryService.RetireNearbyRecoveryGhosts(
            planner.ObjectiveKind,
            ghostTarget.Value.Position,
            RecoveryGhostRetireRadius);
        ResetRecoveryHold();
        SetPhase(
            ExecutionPhase.RecoveryHint,
            retiredCount > 0
                ? $"{prefix} Reached the recovery cluster area for {planner.Objective} ({targetDistance:0.0}y). No stronger live truth appeared, so ADS retired {retiredCount} nearby ghost hint(s) and will advance to the next recovery candidate."
                : $"{prefix} Reached the recovery cluster area for {planner.Objective} ({targetDistance:0.0}y). Waiting for stronger live truth.");
    }

    private void TryAdvanceHyperFixatedAttackTarget(PlannerSnapshot planner, ObservationSnapshot observation, string prefix)
    {
        var observedMonster = ResolveObservedMonster(planner, observation);
        if (observedMonster is null || planner.TargetGameObjectId is not > 0)
        {
            ReleaseHyperFocus("exact live hyper-focus target disappeared");
            SetPhase(
                ExecutionPhase.ReadyForMonsterObjective,
                $"{prefix} Hyper-focus target is no longer available in live BattleNpc truth; FrenRider lease released.");
            return;
        }

        if (!hyperFocusLeaseService.EnsureLease(out var leaseStatus))
        {
            StopMovementAssists();
            ClearHyperFocusTarget();
            SetPhase(
                ExecutionPhase.Failure,
                $"{prefix} Hyper-focus lease unavailable; ADS stopped target movement. {leaseStatus}");
            return;
        }

        var gameObject = ResolveGameObject(observedMonster);
        if (gameObject is null || gameObject.GameObjectId != planner.TargetGameObjectId.Value)
        {
            ReleaseHyperFocus("exact live hyper-focus game object disappeared");
            SetPhase(
                ExecutionPhase.ReadyForMonsterObjective,
                $"{prefix} Hyper-focus target {observedMonster.Name} was no longer targetable; FrenRider lease released.");
            return;
        }

        var playerPosition = objectTable.LocalPlayer?.Position;
        if (!playerPosition.HasValue)
        {
            StopMovementAssists();
            SetPhase(
                ExecutionPhase.ReadyForMonsterObjective,
                $"{prefix} Local player position was unavailable while retaining hyper-focus target {observedMonster.Name}.");
            return;
        }

        hyperFocusTargetGameObjectId = gameObject.GameObjectId;
        targetManager.Target = gameObject;
        var targetDistance = Vector3.Distance(gameObject.Position, playerPosition.Value);
        if (targetDistance > PreferredMonsterArrivalRange)
        {
            LogLiveTargetNavigation("hyper-focus", gameObject.GameObjectId, observedMonster.Name, playerPosition.Value, gameObject.Position, targetDistance, mountedCombat: false);
            TryBeginNavigation(gameObject.GameObjectId, gameObject.Position);
            SetPhase(
                ExecutionPhase.NavigatingToMonsterObjective,
                $"{prefix} Hyper-focused {observedMonster.Name} ({targetDistance:0.0}y); FrenRider lease active and ADS is approaching the exact target to {PreferredMonsterArrivalRange:0.0}y.");
            return;
        }

        StopMovementAssists();
        SetPhase(
            ExecutionPhase.ReadyForMonsterObjective,
            $"{prefix} Hyper-focused exact target {observedMonster.Name} at {targetDistance:0.0}y; FrenRider lease active and combat owns actions.");
    }

    private void ReleaseHyperFocus(string reason)
    {
        if (!hyperFocusLeaseService.IsActive && hyperFocusTargetGameObjectId == 0)
            return;

        StopMovementAssists();
        ClearHyperFocusTarget();
        hyperFocusLeaseService.Release(reason);
    }

    private void ClearHyperFocusTarget()
    {
        if (hyperFocusTargetGameObjectId == 0)
            return;

        if (targetManager.Target?.GameObjectId == hyperFocusTargetGameObjectId)
            targetManager.Target = null;

        hyperFocusTargetGameObjectId = 0;
    }

    private void TryAdvanceMonsterObjective(DutyContextSnapshot context, PlannerSnapshot planner, ObservationSnapshot observation, string prefix)
    {
        var observedMonster = ResolveObservedMonster(planner, observation);
        var objectiveLabel = planner.ObjectiveKind == PlannerObjectiveKind.BossFightMonster
            ? "boss-fight target"
            : "monster pack";
        if (observedMonster is null)
        {
            StopMovementAssists();
            SetPhase(ExecutionPhase.ReadyForMonsterObjective, $"{prefix} {objectiveLabel} objective armed but not currently resolved in live object truth: {planner.Objective}");
            return;
        }

        var gameObject = ResolveGameObject(observedMonster);
        if (gameObject is null)
        {
            StopMovementAssists();
            SetPhase(ExecutionPhase.ReadyForMonsterObjective, $"{prefix} {objectiveLabel} objective is on the planner but no live game object was resolved yet: {planner.Objective}");
            return;
        }

        var playerPosition = objectTable.LocalPlayer?.Position;
        var targetDistance = playerPosition.HasValue
            ? Vector3.Distance(gameObject.Position, playerPosition.Value)
            : float.MaxValue;

        if (!playerPosition.HasValue)
        {
            StopMovementAssists();
            SetPhase(ExecutionPhase.ReadyForMonsterObjective, $"{prefix} Local player position was unavailable while resolving {observedMonster.Name}.");
            return;
        }

        targetManager.Target = gameObject;
        if (context.InCombat && commandManager.Commands.ContainsKey("/gmai") && ReadNavigationState("BossMod.AI.IsEnabled"))
        {
            StopMovementAssists();
            SetPhase(ExecutionPhase.CombatHold, $"{prefix} Engaged {observedMonster.Name}; God Mod owns combat movement.");
            return;
        }
        if (planner.ObjectiveKind == PlannerObjectiveKind.BossFightMonster && context.InCombat)
        {
            if (IsBossFightCombatGhosted(observedMonster))
            {
                StopMovementAssists();
                SetPhase(
                    ExecutionPhase.CombatHold,
                    $"{prefix} BossFight target {observedMonster.Name} already reached {BossFightCombatGhostRange:0.0}y in this combat. ADS is holding progression and combat owns movement until combat clears.");
                return;
            }

            if (targetDistance <= BossFightCombatGhostRange)
            {
                ArmBossFightCombatGhost(observedMonster, targetDistance);
                StopMovementAssists();
                SetPhase(
                    ExecutionPhase.CombatHold,
                    $"{prefix} BossFight target {observedMonster.Name} reached {targetDistance:0.0}y (<= {BossFightCombatGhostRange:0.0}y). ADS stopped navigation and combat owns movement until combat clears.");
                return;
            }
        }

        if (targetDistance > PreferredMonsterArrivalRange)
        {
            LogLiveTargetNavigation("monster", gameObject.GameObjectId, observedMonster.Name, playerPosition.Value, gameObject.Position, targetDistance, mountedCombat: false);
            TryBeginNavigation(gameObject.GameObjectId, gameObject.Position);
            SetPhase(
                ExecutionPhase.NavigatingToMonsterObjective,
                $"{prefix} Navigating toward {objectiveLabel} {observedMonster.Name} ({targetDistance:0.0}y) using the live target position as the navmesh destination with a close combat arrival target.");
            return;
        }

        StopMovementAssists();
        SetPhase(
            ExecutionPhase.ReadyForMonsterObjective,
            $"{prefix} Positioned near {objectiveLabel} {observedMonster.Name} ({targetDistance:0.0}y). Waiting for combat tooling / aggro to take over.");
    }

    private bool TryAdvancePraetoriumMountedCombat(DutyContextSnapshot context, PlannerSnapshot planner, ObservationSnapshot observation, string prefix)
    {
        if (!IsPraetoriumMountedCombatContext(context))
        {
            lastMountedCombatYieldObjective = string.Empty;
            lastMountedCombatPhotonFallbackKey = string.Empty;
            lastMountedCombatRearPreferenceKey = string.Empty;
            lastMountedCombatAggressionModeKey = string.Empty;
            lastMountedCombatNoMagitekCannonResolutionKey = string.Empty;
            lastMountedCombatBlindRearFallbackKey = string.Empty;
            return false;
        }

        if (!TryBuildPraetoriumMountedCombatState(context, observation, out var localPlayerPosition, out var mountedActions, out var targets))
            return false;

        if (IsForceMarchPlannerObjective(planner.ObjectiveKind))
        {
            var objectiveKey = planner.TargetName ?? planner.Objective;
            if (!string.Equals(lastMountedCombatYieldObjective, objectiveKey, StringComparison.Ordinal))
            {
                lastMountedCombatYieldObjective = objectiveKey;
                log?.Information(
                    $"[ADS] Praetorium mounted combat is yielding to planner force-march objective {objectiveKey} so ADS keeps honoring the authored bypass contract instead of stopping to clear incidental mounted trash.");
            }

            return false;
        }

        lastMountedCombatYieldObjective = string.Empty;

        if (TryFireReadyMountedCombatAction(localPlayerPosition, mountedActions, targets, prefix, preserveMovement: false))
            return true;

        if (AnyTargetsInMountedCombatRange(localPlayerPosition, mountedActions, targets))
        {
            StopMovementAssists();
            SetPhase(
                ExecutionPhase.MountedDutyCombat,
                $"{prefix} Mounted Praetorium combat is holding near {targets.Count} live enemy target(s) while the current mount weapons cool down.");
            return true;
        }

        var approachTarget = targets
            .OrderBy(x => x.HorizontalDistance)
            .FirstOrDefault();
        LogLiveTargetNavigation("mounted-combat", approachTarget.GameObject.GameObjectId, approachTarget.Observed.Name, localPlayerPosition, approachTarget.GameObject.Position, approachTarget.HorizontalDistance, mountedCombat: true);
        TryBeginNavigation(approachTarget.GameObject.GameObjectId, approachTarget.GameObject.Position);
        SetPhase(
            ExecutionPhase.MountedDutyCombat,
            $"{prefix} Mounted Praetorium combat is moving toward {approachTarget.Observed.Name} (XZ {approachTarget.HorizontalDistance:0.0}y, Y {approachTarget.VerticalDelta:0.0}y) using the live target position as the navmesh destination to enter mount weapon range while no force-march objective is active.");
        return true;
    }

    private bool TryFirePraetoriumMountedCombatAction(
        DutyContextSnapshot context,
        ObservationSnapshot observation,
        string prefix,
        bool preserveMovement)
    {
        return TryBuildPraetoriumMountedCombatState(context, observation, out var localPlayerPosition, out var mountedActions, out var targets, requireTargets: false)
               && TryFireReadyMountedCombatAction(localPlayerPosition, mountedActions, targets, prefix, preserveMovement);
    }

    private bool TryBuildPraetoriumMountedCombatState(
        DutyContextSnapshot context,
        ObservationSnapshot observation,
        out Vector3 localPlayerPosition,
        out MountedCombatAction[] mountedActions,
        out List<MountedCombatTarget> targets,
        bool requireTargets = true)
    {
        localPlayerPosition = default;
        mountedActions = [];
        targets = [];

        if (!IsPraetoriumMountedCombatContext(context))
            return false;

        var localPlayer = objectTable.LocalPlayer;
        if (localPlayer is null)
            return false;

        var mountId = localPlayer.CurrentMount?.RowId ?? 0;
        if (!TryGetCurrentMountCombatActions(mountId, out mountedActions))
            return false;

        var playerPosition = localPlayer.Position;
        localPlayerPosition = playerPosition;
        targets = observation.LiveMonsters
            .Where(x => MatchesCurrentMap(context, x.MapId))
            .Select(x => (Observed: x, GameObject: ResolveGameObject(x)))
            .Where(x => x.GameObject is not null && x.GameObject.IsTargetable)
            .Select(x =>
            {
                var horizontalDistance = GetHorizontalDistance(playerPosition, x.GameObject!.Position);
                var verticalDelta = MathF.Abs(x.GameObject.Position.Y - playerPosition.Y);
                return new MountedCombatTarget(
                    x.Observed,
                    x.GameObject!,
                    horizontalDistance,
                    Vector3.Distance(playerPosition, x.GameObject.Position),
                    verticalDelta);
            })
            .ToList();
        return !requireTargets || targets.Count > 0;
    }

    private bool TryFireReadyMountedCombatAction(
        Vector3 localPlayerPosition,
        IReadOnlyCollection<MountedCombatAction> mountedActions,
        IReadOnlyCollection<MountedCombatTarget> targets,
        string prefix,
        bool preserveMovement)
    {
        var readyActions = mountedActions
            .Where(x => IsMountedCombatActionReady(x.ActionId))
            .OrderBy(x => GetMountedCombatPriority(x.ActionId))
            .ThenBy(x => x.ActionId)
            .ToArray();

        var magitekCannon = readyActions.FirstOrDefault(x => x.ActionId == PraetoriumMagitekCannonActionId);
        if (magitekCannon.ActionId != 0)
        {
            LogMountedCombatAggressionMode(targets.Count, preserveMovement);
            if (TryResolveMountedCombatTarget(localPlayerPosition, magitekCannon, targets, out var magitekResolution))
            {
                lastMountedCombatPhotonFallbackKey = string.Empty;
                lastMountedCombatNoMagitekCannonResolutionKey = string.Empty;
                return TryExecuteMountedCombatResolution(magitekResolution, prefix, preserveMovement);
            }

            if (TryExecuteBlindRearMagitekCannonFallback(localPlayerPosition, magitekCannon, prefix, preserveMovement))
            {
                lastMountedCombatPhotonFallbackKey = string.Empty;
                lastMountedCombatNoMagitekCannonResolutionKey = string.Empty;
                return true;
            }

            LogMountedCombatNoMagitekCannonResolution(localPlayerPosition, magitekCannon, targets, preserveMovement);
        }

        var photonStream = readyActions.FirstOrDefault(x => x.ActionId == PraetoriumPhotonStreamActionId);
        if (photonStream.ActionId != 0
            && TryResolveMountedCombatTarget(localPlayerPosition, photonStream, targets, out var photonResolution))
        {
            LogMountedCombatPhotonFallback(photonResolution.Target);
            return TryExecuteMountedCombatResolution(photonResolution, prefix, preserveMovement);
        }

        foreach (var action in readyActions.Where(x => x.ActionId != PraetoriumMagitekCannonActionId && x.ActionId != PraetoriumPhotonStreamActionId))
        {
            if (!TryResolveMountedCombatTarget(localPlayerPosition, action, targets, out var resolution))
                continue;

            if (TryExecuteMountedCombatResolution(resolution, prefix, preserveMovement))
            {
                return true;
            }
        }

        return false;
    }

    private bool TryObserveMountedCombatSendWindow(
        MountedCombatAction action,
        string targetName,
        string prefix,
        bool preserveMovement)
    {
        if (TimerUtcNow >= nextMountedCombatAttemptUtc)
            return true;

        if (preserveMovement)
            return false;

        StopMovementAssists();
        SetPhase(
            ExecutionPhase.MountedDutyCombat,
            $"{prefix} Mounted Praetorium combat is active near {targetName}; waiting for the next {action.Name} send window.");
        return false;
    }

    private bool TryExecuteMountedCombatResolution(
        MountedCombatTargetResolution resolution,
        string prefix,
        bool preserveMovement)
    {
        if (!TryObserveMountedCombatSendWindow(resolution.Action, resolution.Target.Observed.Name, prefix, preserveMovement))
            return false;

        var used = resolution.UseGroundTarget
            ? TryUseGroundTargetAction(resolution.Action.ActionId, resolution.Target.GameObject.Position)
            : TryUseTargetedAction(resolution.Action.ActionId, resolution.Target.GameObject);
        if (!used)
            return false;

        if (resolution.Action.ActionId == PraetoriumMagitekCannonActionId)
        {
            if (resolution.UsedRearPreference)
                LogMountedCombatRearPreference(resolution.Target);
            else
                lastMountedCombatRearPreferenceKey = string.Empty;

            lastMountedCombatNoMagitekCannonResolutionKey = string.Empty;
            lastMountedCombatBlindRearFallbackKey = string.Empty;
        }

        nextMountedCombatAttemptUtc = TimerUtcNow + MountedCombatAttemptCooldown;
        ReportMountedCombatAction(prefix, resolution.Action.Name, resolution.Target.Observed.Name, preserveMovement, resolution.TargetSummary);
        return true;
    }

    private bool TryResolveMountedCombatTarget(
        Vector3 localPlayerPosition,
        MountedCombatAction action,
        IReadOnlyCollection<MountedCombatTarget> targets,
        out MountedCombatTargetResolution resolution)
    {
        if (action.ActionId == PraetoriumMagitekCannonActionId)
            return TryGetPreferredMagitekCannonTarget(localPlayerPosition, action, targets, out resolution);

        if (action.ActionId == PraetoriumPhotonStreamActionId)
            return TryGetPreferredPhotonStreamTarget(action, targets, out resolution);

        if (action.TargetArea)
        {
            if (TryGetBestMountedGroundTarget(targets, action, out var groundTarget))
            {
                resolution = new MountedCombatTargetResolution(
                    action,
                    new MountedCombatTarget(
                        groundTarget.Observed,
                        groundTarget.GameObject,
                        groundTarget.HorizontalDistance,
                        groundTarget.Distance3d,
                        groundTarget.VerticalDelta),
                    UseGroundTarget: true,
                    $"covering about {groundTarget.ClusterCount} nearby enemy target(s)",
                    UsedRearPreference: false);
                return true;
            }

            resolution = default;
            return false;
        }

        if (TryGetBestMountedTargetForAction(action.ActionId, targets, out var targetedTarget)
            || TryGetNearestMountedCombatTargetInRange(targets, action, out targetedTarget))
        {
            resolution = new MountedCombatTargetResolution(
                action,
                targetedTarget,
                UseGroundTarget: false,
                $"XZ {targetedTarget.HorizontalDistance:0.0}y, Y {targetedTarget.VerticalDelta:0.0}y",
                UsedRearPreference: false);
            return true;
        }

        resolution = default;
        return false;
    }

    private bool TryGetPreferredMagitekCannonTarget(
        Vector3 localPlayerPosition,
        MountedCombatAction action,
        IReadOnlyCollection<MountedCombatTarget> targets,
        out MountedCombatTargetResolution resolution)
    {
        var inEnvelopeTargets = targets
            .Where(target => IsMountedCombatTargetWithinRearPreferenceEnvelope(localPlayerPosition, action, target))
            .OrderBy(target => target.HorizontalDistance)
            .ThenBy(target => target.VerticalDelta)
            .ToArray();
        if (inEnvelopeTargets.Length == 0)
        {
            resolution = default;
            return false;
        }

        var localPlayer = objectTable.LocalPlayer;
        if (localPlayer is not null)
        {
            var rearCandidates = inEnvelopeTargets
                .Where(target => IsMountedCombatTargetBehind(localPlayerPosition, localPlayer.Rotation, target))
                .ToArray();
            var trailingCandidates = inEnvelopeTargets
                .Where(target => IsMountedCombatTargetInTrailingPack(localPlayerPosition, localPlayer.Rotation, target))
                .ToArray();
            var preferredCandidates = rearCandidates.Length > 0 ? rearCandidates : trailingCandidates;

            if (preferredCandidates.Length > 0 && action.TargetArea)
            {
                if (TryGetBestMountedClusterTarget(preferredCandidates, out var preferredTrailingTarget))
                {
                    resolution = new MountedCombatTargetResolution(
                        action,
                        new MountedCombatTarget(
                            preferredTrailingTarget.Observed,
                            preferredTrailingTarget.GameObject,
                            preferredTrailingTarget.HorizontalDistance,
                            preferredTrailingTarget.Distance3d,
                            preferredTrailingTarget.VerticalDelta),
                        UseGroundTarget: true,
                        rearCandidates.Length > 0
                            ? $"strict rear trailing-pack preference (XZ {preferredTrailingTarget.HorizontalDistance:0.0}y, Y {preferredTrailingTarget.VerticalDelta:0.0}y, cluster {preferredTrailingTarget.ClusterCount})"
                            : $"aggressive trailing-pack preference (XZ {preferredTrailingTarget.HorizontalDistance:0.0}y, Y {preferredTrailingTarget.VerticalDelta:0.0}y, cluster {preferredTrailingTarget.ClusterCount})",
                        UsedRearPreference: true);
                    return true;
                }
            }
            else if (preferredCandidates.Length > 0
                     && (TryGetBestMountedTargetForAction(action.ActionId, preferredCandidates, out var targetedRearTarget)
                         || TryGetNearestMountedCombatTarget(preferredCandidates, out targetedRearTarget)))
            {
                resolution = new MountedCombatTargetResolution(
                    action,
                    targetedRearTarget,
                    UseGroundTarget: false,
                    rearCandidates.Length > 0
                        ? $"strict rear trailing-pack preference (XZ {targetedRearTarget.HorizontalDistance:0.0}y, Y {targetedRearTarget.VerticalDelta:0.0}y)"
                        : $"aggressive trailing-pack preference (XZ {targetedRearTarget.HorizontalDistance:0.0}y, Y {targetedRearTarget.VerticalDelta:0.0}y)",
                    UsedRearPreference: true);
                return true;
            }
        }

        if (action.TargetArea)
        {
            var directShotTarget = inEnvelopeTargets[0];
            resolution = new MountedCombatTargetResolution(
                action,
                directShotTarget,
                UseGroundTarget: true,
                $"aggressive direct shot on refresh (XZ {directShotTarget.HorizontalDistance:0.0}y, Y {directShotTarget.VerticalDelta:0.0}y)",
                UsedRearPreference: false);
            return true;
        }
        else if (TryGetBestMountedTargetForAction(action.ActionId, inEnvelopeTargets, out var targetedTarget)
                 || TryGetNearestMountedCombatTarget(inEnvelopeTargets, out targetedTarget))
        {
            resolution = new MountedCombatTargetResolution(
                action,
                targetedTarget,
                UseGroundTarget: false,
                $"aggressive direct shot on refresh (XZ {targetedTarget.HorizontalDistance:0.0}y, Y {targetedTarget.VerticalDelta:0.0}y)",
                UsedRearPreference: false);
            return true;
        }

        resolution = default;
        return false;
    }

    private static bool TryGetBestMountedClusterTarget(
        IReadOnlyCollection<MountedCombatTarget> targets,
        out MountedCombatClusterTarget selectedTarget)
    {
        var clusterRadiusSquared = MountedCombatClusterRadius * MountedCombatClusterRadius;
        var bestTarget = default(MountedCombatClusterTarget);
        var found = false;
        foreach (var target in targets)
        {
            var clusterCount = 0;
            foreach (var otherTarget in targets)
            {
                if (Vector3.DistanceSquared(target.GameObject.Position, otherTarget.GameObject.Position) <= clusterRadiusSquared)
                    clusterCount++;
            }

            var candidate = new MountedCombatClusterTarget(target.Observed, target.GameObject, target.HorizontalDistance, target.Distance3d, target.VerticalDelta, clusterCount);
            if (!found
                || candidate.ClusterCount > bestTarget.ClusterCount
                || (candidate.ClusterCount == bestTarget.ClusterCount && candidate.HorizontalDistance < bestTarget.HorizontalDistance))
            {
                bestTarget = candidate;
                found = true;
            }
        }

        selectedTarget = bestTarget;
        return found;
    }

    private bool TryGetPreferredPhotonStreamTarget(
        MountedCombatAction action,
        IReadOnlyCollection<MountedCombatTarget> targets,
        out MountedCombatTargetResolution resolution)
    {
        var localPlayer = objectTable.LocalPlayer;
        if (localPlayer is null)
        {
            resolution = default;
            return false;
        }

        var frontTargets = targets
            .Where(target => IsMountedCombatTargetInFront(localPlayer.Position, localPlayer.Rotation, target))
            .ToArray();
        if (frontTargets.Length == 0)
        {
            resolution = default;
            return false;
        }

        if (action.TargetArea)
        {
            if (TryGetNearestMountedGroundTargetInRange(frontTargets, action, out var groundTarget))
            {
                resolution = new MountedCombatTargetResolution(
                    action,
                    groundTarget,
                    UseGroundTarget: true,
                    $"front-facing fallback (XZ {groundTarget.HorizontalDistance:0.0}y, Y {groundTarget.VerticalDelta:0.0}y)",
                    UsedRearPreference: false);
                return true;
            }
        }
        else if (TryGetBestMountedTargetForAction(action.ActionId, frontTargets, out var targetedTarget)
                 || TryGetNearestMountedCombatTargetInRange(frontTargets, action, out targetedTarget))
        {
            resolution = new MountedCombatTargetResolution(
                action,
                targetedTarget,
                UseGroundTarget: false,
                $"front-facing fallback (XZ {targetedTarget.HorizontalDistance:0.0}y, Y {targetedTarget.VerticalDelta:0.0}y)",
                UsedRearPreference: false);
            return true;
        }

        resolution = default;
        return false;
    }

    private void LogMountedCombatPhotonFallback(MountedCombatTarget target)
    {
        var fallbackKey = $"{target.GameObject.GameObjectId}:{target.Observed.Name}";
        if (string.Equals(lastMountedCombatPhotonFallbackKey, fallbackKey, StringComparison.Ordinal))
            return;

        lastMountedCombatPhotonFallbackKey = fallbackKey;
        log?.Information(
            $"[ADS] Mounted Praetorium combat is falling back to 1129 Photon Stream on {target.Observed.Name} because 1128 Magitek Cannon is not currently usable; fallback remains front-facing only.");
    }

    private void LogMountedCombatRearPreference(MountedCombatTarget target)
    {
        var preferenceKey = $"{target.GameObject.GameObjectId}:{target.Observed.Name}";
        if (string.Equals(lastMountedCombatRearPreferenceKey, preferenceKey, StringComparison.Ordinal))
            return;

        lastMountedCombatRearPreferenceKey = preferenceKey;
        var localPlayerPosition = objectTable.LocalPlayer?.Position;
        if (!localPlayerPosition.HasValue)
        {
            log?.Information($"[ADS] Mounted Praetorium combat preferred aggressive trailing 1128 target {target.Observed.Name}.");
            return;
        }

        log?.Information($"[ADS] Mounted Praetorium combat preferred aggressive trailing 1128 target {target.Observed.Name} (XZ {target.HorizontalDistance:0.0}y, Y {target.VerticalDelta:0.0}y).");
    }

    private void LogMountedCombatAggressionMode(int targetCount, bool preserveMovement)
    {
        var mode = preserveMovement ? "force-march" : "cleanup";
        var aggressionKey = $"{mode}:{targetCount}";
        if (string.Equals(lastMountedCombatAggressionModeKey, aggressionKey, StringComparison.Ordinal))
            return;

        lastMountedCombatAggressionModeKey = aggressionKey;
        log?.Information(
            preserveMovement
                ? $"[ADS] Mounted Praetorium combat entered aggressive 1128 force-march mode with {targetCount} live target(s). ADS will keep firing 1128 on refresh while preserving authored movement."
                : $"[ADS] Mounted Praetorium combat entered aggressive 1128 cleanup mode with {targetCount} live target(s). ADS will keep firing 1128 on refresh before considering 1129.");
    }

    private bool TryExecuteBlindRearMagitekCannonFallback(
        Vector3 localPlayerPosition,
        MountedCombatAction action,
        string prefix,
        bool preserveMovement)
    {
        if (!preserveMovement || action.ActionId != PraetoriumMagitekCannonActionId || !action.TargetArea)
            return false;

        var localPlayer = objectTable.LocalPlayer;
        if (localPlayer is null)
            return false;

        if (!TryObserveMountedCombatSendWindow(action, "blind rear fallback", prefix, preserveMovement))
            return false;

        var fallbackPosition = BuildMountedCombatBlindRearFallbackPosition(localPlayerPosition, localPlayer.Rotation);
        if (!TryUseGroundTargetAction(action.ActionId, fallbackPosition))
            return false;

        LogMountedCombatBlindRearFallback(fallbackPosition);
        lastMountedCombatRearPreferenceKey = string.Empty;
        lastMountedCombatNoMagitekCannonResolutionKey = string.Empty;
        nextMountedCombatAttemptUtc = TimerUtcNow + MountedCombatAttemptCooldown;
        ReportMountedCombatAction(
            prefix,
            action.Name,
            "blind rear fallback",
            preserveMovement,
            $"1.0y directly behind the player at {FormatVector(fallbackPosition)}");
        return true;
    }

    private void LogMountedCombatBlindRearFallback(Vector3 fallbackPosition)
    {
        const string fallbackKey = "force-march-blind-rear";
        if (string.Equals(lastMountedCombatBlindRearFallbackKey, fallbackKey, StringComparison.Ordinal))
            return;

        lastMountedCombatBlindRearFallbackKey = fallbackKey;
        log?.Information(
            $"[ADS] Mounted Praetorium combat used blind rear 1128 fallback during force-march because no valid mounted target resolved; ground target placed 1.0y behind the player at {FormatVector(fallbackPosition)}.");
    }

    private void LogMountedCombatNoMagitekCannonResolution(
        Vector3 localPlayerPosition,
        MountedCombatAction action,
        IReadOnlyCollection<MountedCombatTarget> targets,
        bool preserveMovement)
    {
        var localPlayerRotation = objectTable.LocalPlayer?.Rotation ?? 0f;
        var inEnvelopeTargets = targets
            .Where(target => IsMountedCombatTargetWithinRearPreferenceEnvelope(localPlayerPosition, action, target))
            .ToArray();
        var trailingTargets = inEnvelopeTargets
            .Where(target => IsMountedCombatTargetInTrailingPack(localPlayerPosition, localPlayerRotation, target))
            .ToArray();
        var resolutionKey = $"{preserveMovement}:{targets.Count}:{inEnvelopeTargets.Length}:{trailingTargets.Length}";
        if (string.Equals(lastMountedCombatNoMagitekCannonResolutionKey, resolutionKey, StringComparison.Ordinal))
            return;

        lastMountedCombatNoMagitekCannonResolutionKey = resolutionKey;
        log?.Information(
            preserveMovement
                ? $"[ADS] Mounted Praetorium combat kept force-march 1128 priority but found no viable send target this tick (live={targets.Count}, in-envelope={inEnvelopeTargets.Length}, trailing={trailingTargets.Length}). ADS will retry on the next refresh without dropping authored movement."
                : $"[ADS] Mounted Praetorium combat kept 1128 cleanup priority but found no viable send target this tick (live={targets.Count}, in-envelope={inEnvelopeTargets.Length}, trailing={trailingTargets.Length}). ADS will retry on the next refresh before falling back to movement.");
    }

    private static int GetMountedCombatPriority(uint actionId)
        => actionId switch
        {
            PraetoriumMagitekCannonActionId => 0,
            PraetoriumPhotonStreamActionId => 1,
            _ => 2,
        };

    private void LogLiveTargetNavigation(
        string navigationMode,
        ulong gameObjectId,
        string targetName,
        Vector3 playerPosition,
        Vector3 targetPosition,
        float targetDistance,
        bool mountedCombat)
    {
        var logKey = $"{navigationMode}:{gameObjectId}";
        if (!loggedLiveTargetNavigationModes.Add(logKey))
            return;

        log?.Information(
            $"[ADS] Live-target navigation mode {navigationMode} is using {targetName} at {FormatVector(targetPosition)} as the /vnav destination instead of a generated stand-off point; player {FormatVector(playerPosition)}, distance {targetDistance:0.0}y, mountedCombat={mountedCombat}.");
    }

    private void ReportMountedCombatAction(
        string prefix,
        string actionName,
        string targetName,
        bool preserveMovement,
        string targetSummary)
    {
        if (preserveMovement)
        {
            log?.Information(
                $"[ADS] Mounted Praetorium combat opportunistically fired {actionName} at {targetName} ({targetSummary}) while force-march navigation remains active.");
            return;
        }

        SetPhase(
            ExecutionPhase.MountedDutyCombat,
            $"{prefix} Mounted Praetorium combat fired {actionName} at {targetName}, {targetSummary}.");
    }

    private bool AnyTargetsInMountedCombatRange(
        Vector3 localPlayerPosition,
        IEnumerable<MountedCombatAction> mountedActions,
        IReadOnlyCollection<MountedCombatTarget> targets)
    {
        return mountedActions.Any(action => TryResolveMountedCombatTarget(localPlayerPosition, action, targets, out _));
    }

    private void TryAdvanceFollowObjective(PlannerSnapshot planner, ObservationSnapshot observation, string prefix)
    {
        var followTarget = ResolveObservedFollowTarget(planner, observation);
        if (followTarget is null)
        {
            StopMovementAssists();
            SetPhase(ExecutionPhase.ReadyForFollowObjective, $"{prefix} Follow objective armed but not currently resolved in live object truth: {planner.Objective}");
            return;
        }

        var gameObject = ResolveGameObject(followTarget);
        if (gameObject is null)
        {
            StopMovementAssists();
            SetPhase(ExecutionPhase.ReadyForFollowObjective, $"{prefix} Follow objective is on the planner but no live targetable game object was resolved yet: {planner.Objective}");
            return;
        }

        var playerPosition = objectTable.LocalPlayer?.Position;
        if (!playerPosition.HasValue)
        {
            StopMovementAssists();
            SetPhase(ExecutionPhase.ReadyForFollowObjective, $"{prefix} Local player position was unavailable while following {followTarget.Name}.");
            return;
        }

        var targetDistance = Vector3.Distance(gameObject.Position, playerPosition.Value);
        targetManager.Target = gameObject;
        if (targetDistance > PreferredFollowArrivalRange)
        {
            var preferredApproachPoint = BuildPreferredApproachPoint(playerPosition.Value, gameObject.Position, PreferredFollowArrivalRange);
            TryBeginNavigation(gameObject.GameObjectId, preferredApproachPoint);
            SetPhase(
                ExecutionPhase.NavigatingToFollowObjective,
                $"{prefix} Following live anchor {followTarget.Name} ({targetDistance:0.0}y) until a live monster or interactable appears.");
            return;
        }

        StopMovementAssists();
        SetPhase(
            ExecutionPhase.ReadyForFollowObjective,
            $"{prefix} Holding near live anchor {followTarget.Name} ({targetDistance:0.0}y) until a live monster or interactable appears.");
    }

    private void TryAdvanceFrontierObjective(DutyContextSnapshot context, PlannerSnapshot planner, string prefix)
    {
        var wantsMapXzDestination = planner.ObjectiveKind is PlannerObjectiveKind.MapXzDestination or PlannerObjectiveKind.MapXzForceMarchDestination;
        var wantsXyzDestination = planner.ObjectiveKind is PlannerObjectiveKind.XyzDestination or PlannerObjectiveKind.XyzForceMarchDestination;
        var frontierPoint = dungeonFrontierService.CurrentTarget;
        if (frontierPoint is null
            || !string.Equals(frontierPoint.Name, planner.TargetName ?? string.Empty, StringComparison.OrdinalIgnoreCase))
        {
            StopMovementAssists();
            SetPhase(
                GetFrontierHintPhase(wantsMapXzDestination, wantsXyzDestination),
                $"{prefix} Frontier objective armed but no current waypoint was resolved: {planner.Objective}");
            return;
        }

        var isManualMapXzDestination = wantsMapXzDestination
            || frontierPoint.IsManualMapXzDestination;
        var isManualXyzDestination = wantsXyzDestination
            || frontierPoint.IsManualXyzDestination;
        if (frontierPoint.AllowCombatBypass
            && planner.ObjectiveKind is PlannerObjectiveKind.MapXzForceMarchDestination or PlannerObjectiveKind.XyzForceMarchDestination)
        {
            RefreshCommittedForceMarchManualDestination(frontierPoint, "planner selected the authored force-march handoff");
        }

        TryAdvanceFrontierPoint(context, frontierPoint, isManualMapXzDestination, isManualXyzDestination, prefix);
    }

    private bool TryAdvanceCommittedManualDestination(DutyContextSnapshot context, string prefix)
    {
        var frontierPoint = dungeonFrontierService.GetCurrentOrRememberedManualDestination(objectTable.LocalPlayer?.Position);
        if (frontierPoint is null)
            return false;

        var destinationLabel = frontierPoint.IsManualXyzDestination ? "manual XYZ destination" : "manual Map XZ destination";
        var destinationCompletion = frontierPoint.IsManualXyzDestination
            ? "configured XYZ point"
            : "configured XZ point";
        TryAdvanceFrontierPoint(
            context,
            frontierPoint,
            frontierPoint.IsManualMapXzDestination,
            frontierPoint.IsManualXyzDestination,
            $"{prefix} Following through on the committed {destinationLabel} until ADS reaches the {destinationCompletion} or hits BetweenAreas.");
        return true;
    }

    private bool ReleaseOutOfScopeAuthoredMovement(DutyContextSnapshot context, ObjectPriorityRule? rule)
    {
        if (rule is null || rule.Enabled && objectPriorityRuleService.MatchesCurrentDutyScopeForEditor(rule, context))
            return false;

        // Recheck before arrival can consume a destination or another navigation command is sent.
        StopMovementAssists();
        ClearCommittedForceMarchManualDestination();
        SetPhase(ExecutionPhase.TransitionHold, "Authored movement scope changed; waiting for a current duty/alliance rule.");
        return true;
    }

    private bool TryAdvanceCommittedForceMarchManualDestination(DutyContextSnapshot context, PlannerSnapshot planner, string prefix)
    {
        var committedDestination = committedForceMarchManualDestination;
        if (committedDestination is null)
            return false;

        if (ReleaseOutOfScopeAuthoredMovement(context, committedDestination.SourceRule))
            return true;

        var playerPosition = objectTable.LocalPlayer?.Position;
        var navigationPoint = RebuildCommittedForceMarchManualDestination(committedDestination, playerPosition);
        if (playerPosition.HasValue
            && TryGetForceMarchCompletionReason(
                committedDestination,
                playerPosition.Value,
                out var completionReason,
                out _,
                out _,
                out _))
        {
            dungeonFrontierService.RetireManualDestination(
                navigationPoint,
                completionReason,
                BuildForceMarchCompletionDetail(committedDestination, playerPosition.Value, completionReason));
            ClearCommittedForceMarchManualDestinationIfMatches(navigationPoint);

            StopMovementAssists();
            if (TryBeginForceMarchArrivalWait(navigationPoint, prefix))
                return true;

            var destinationLabel = navigationPoint.IsManualXyzDestination ? "force-march XYZ destination" : "force-march map XZ destination";
            SetPhase(
                GetFrontierHintPhase(navigationPoint.IsManualMapXzDestination, navigationPoint.IsManualXyzDestination),
                $"{prefix} Reached committed {destinationLabel} {navigationPoint.Name}. ADS ghosted this manual handoff and is waiting for live progression truth.");
            return true;
        }

        TryAdvanceFrontierPoint(
            context,
            navigationPoint,
            navigationPoint.IsManualMapXzDestination,
            navigationPoint.IsManualXyzDestination,
            $"{prefix} Continuing committed force-march manual destination follow-through.");
        return true;
    }

    private void RefreshCommittedForceMarchManualDestination(DungeonFrontierPoint point, string detail)
    {
        var wasNewCommit = committedForceMarchManualDestination is null
            || !string.Equals(committedForceMarchManualDestination.Key, point.Key, StringComparison.Ordinal);

        committedForceMarchManualDestination = point;

        if (wasNewCommit)
        {
            log?.Information(
                $"[ADS] Committed force-march {(point.IsManualXyzDestination ? "XYZ" : "map XZ")} destination {point.Name} at {FormatVector(point.Position)} because {detail}; ADS will keep navigating it until the force-march completion gate succeeds.");
        }
    }

    private void ClearCommittedForceMarchManualDestination()
    {
        committedForceMarchManualDestination = null;
        forceMarchArrivalWaitPoint = null;
        forceMarchArrivalWaitUntilUtc = default;
        lastMountedCombatYieldObjective = string.Empty;
    }

    private bool TryBeginForceMarchArrivalWait(DungeonFrontierPoint point, string prefix)
    {
        var seconds = point.SourceRule?.WaitAtDestinationSeconds ?? 0f;
        if (!point.IsManualXyzDestination || !float.IsFinite(seconds) || seconds <= 0f)
            return false;

        var now = TimerUtcNow;
        forceMarchArrivalWaitPoint = point;
        forceMarchArrivalWaitUntilUtc = seconds < (DateTime.MaxValue - now).TotalSeconds
            ? now.AddSeconds(seconds) : DateTime.MaxValue;
        SetPhase(ExecutionPhase.XyzDestinationHint,
            $"{prefix} Reached {point.Name}. Holding here for {seconds:0.##}s before continuing the route.");
        return true;
    }

    private bool TryHoldForceMarchArrivalWait(DutyContextSnapshot context, ObservationSnapshot observation, string prefix)
    {
        if (forceMarchArrivalWaitPoint is not { } point)
            return false;

        if (TimerUtcNow >= forceMarchArrivalWaitUntilUtc || !MatchesCurrentMap(context, point.MapId)
            || objectTable.LocalPlayer is not { IsDead: false }
            || point.SourceRule is { } rule && (!rule.Enabled || !objectPriorityRuleService.MatchesCurrentDutyScopeForEditor(rule, context)))
        {
            forceMarchArrivalWaitPoint = null;
            forceMarchArrivalWaitUntilUtc = default;
            return false;
        }

        TryFirePraetoriumMountedCombatAction(context, observation, prefix, preserveMovement: false);
        return true;
    }

    private void ClearCommittedForceMarchManualDestinationIfMatches(DungeonFrontierPoint point)
    {
        var committedDestination = committedForceMarchManualDestination;
        if (committedDestination is null)
            return;

        if (string.Equals(committedDestination.Key, point.Key, StringComparison.Ordinal))
            ClearCommittedForceMarchManualDestination();
    }

    private static bool IsForceMarchPlannerObjective(PlannerObjectiveKind objectiveKind)
        => objectiveKind is PlannerObjectiveKind.MapXzForceMarchDestination or PlannerObjectiveKind.XyzForceMarchDestination;

    private static bool IsFrontierLikePlannerObjective(PlannerObjectiveKind objectiveKind)
        => objectiveKind is PlannerObjectiveKind.Frontier
            or PlannerObjectiveKind.MapXzDestination
            or PlannerObjectiveKind.XyzDestination
            or PlannerObjectiveKind.MapXzForceMarchDestination
            or PlannerObjectiveKind.XyzForceMarchDestination;

    private bool ShouldHoldTreasureFollowerRouteTransit(DutyContextSnapshot context, PlannerSnapshot planner)
    {
        if (!context.IsTreasureRouteTransitHold
            || TreasureDungeonRole != ADS.Models.TreasureDungeonRole.Follower)
        {
            return false;
        }

        return true;
    }

    private bool ShouldPreserveTreasureFollowerDoorFollowThroughForTransit(DutyContextSnapshot context)
        => context.IsTreasureRouteTransitHold
           && TreasureDungeonRole == ADS.Models.TreasureDungeonRole.Follower
           && HasPendingTreasureFollowerDoorFollowThrough();

    private bool HasPendingTreasureFollowerDoorFollowThrough()
        => treasureFollowerDoorFollowThroughCandidateKey is not null;

    private void ObserveTreasureFollowerDoorFollowThroughTransit(DutyContextSnapshot context)
    {
        if (!context.IsTreasureRouteTransitHold || !HasPendingTreasureFollowerDoorFollowThrough())
            return;

        treasureFollowerDoorFollowThroughTransitObserved = true;
    }

    private void ObserveTreasureFollowerRouteTransit(DutyContextSnapshot context, string reason)
    {
        if (!context.IsTreasureRouteTransitHold
            || TreasureDungeonRole != ADS.Models.TreasureDungeonRole.Follower)
        {
            return;
        }

        dungeonFrontierService.LatchTreasureFollowerCandidateForRouteTransit(reason);
        ObserveTreasureFollowerDoorFollowThroughTransit(context);
    }

    private static DungeonFrontierPoint RebuildCommittedForceMarchManualDestination(DungeonFrontierPoint point, Vector3? playerPosition)
    {
        if (!point.UsePlayerYForNavigation || !playerPosition.HasValue)
            return point;

        return new DungeonFrontierPoint
        {
            Key = point.Key,
            Name = point.Name,
            Position = new Vector3(point.Position.X, playerPosition.Value.Y, point.Position.Z),
            LevelRowId = point.LevelRowId,
            MapId = point.MapId,
            Priority = point.Priority,
            MapCoordinates = point.MapCoordinates,
            UsePlayerYForNavigation = point.UsePlayerYForNavigation,
            IsAreaBoundary = point.IsAreaBoundary,
            ConnectedMapId = point.ConnectedMapId,
            ManualDestinationKind = point.ManualDestinationKind,
            AllowCombatBypass = point.AllowCombatBypass,
            ArrivalRadiusXz = point.ArrivalRadiusXz,
            ArrivalRadius3d = point.ArrivalRadius3d,
            TreasureRouteIndex = point.TreasureRouteIndex,
            TreasureRoomIndex = point.TreasureRoomIndex,
            TreasurePassageGroup = point.TreasurePassageGroup,
            TreasureClearThroughPosition = point.TreasureClearThroughPosition,
            IsLiveTreasureDoorCandidate = point.IsLiveTreasureDoorCandidate,
            IsTreasureFollowerStagingPoint = point.IsTreasureFollowerStagingPoint,
        };
    }

    private static bool IsFrontierDestinationReached(
        DungeonFrontierPoint frontierPoint,
        Vector3 playerPosition,
        bool isMapXzDestination,
        bool isXyzDestination,
        bool enforceVerticalArrivalCap,
        float? forcedArrivalRangeXz,
        float? forcedVerticalArrivalCap,
        out float targetHorizontalDistance,
        out float targetDistance,
        out float targetVerticalDelta,
        out float arrivalRange,
        out float xyzArrivalRange)
    {
        targetHorizontalDistance = GetHorizontalDistance(frontierPoint.Position, playerPosition);
        targetDistance = Vector3.Distance(frontierPoint.Position, playerPosition);
        targetVerticalDelta = MathF.Abs(frontierPoint.Position.Y - playerPosition.Y);
        arrivalRange = forcedArrivalRangeXz
            ?? (isMapXzDestination && frontierPoint.ArrivalRadiusXz > 0f
            ? frontierPoint.ArrivalRadiusXz
            : PreferredFrontierArrivalRange);
        var useForcedXzArrivalForXyz = isXyzDestination && forcedArrivalRangeXz.HasValue;
        xyzArrivalRange = useForcedXzArrivalForXyz
            ? arrivalRange
            : isXyzDestination && frontierPoint.ArrivalRadius3d > 0f
            ? frontierPoint.ArrivalRadius3d
            : PreferredFrontierArrivalRange;

        var verticalArrivalCap = forcedVerticalArrivalCap ?? TreasureFollowerRouteVerticalCap;
        if (enforceVerticalArrivalCap && targetVerticalDelta > verticalArrivalCap)
            return false;

        return isXyzDestination && !useForcedXzArrivalForXyz
            ? targetDistance <= xyzArrivalRange
            : targetHorizontalDistance <= arrivalRange;
    }

    private static bool TryGetForceMarchCompletionReason(
        DungeonFrontierPoint frontierPoint,
        Vector3 playerPosition,
        out string reason,
        out float targetHorizontalDistance,
        out float targetDistance,
        out float targetVerticalDelta)
    {
        reason = string.Empty;
        targetHorizontalDistance = GetHorizontalDistance(frontierPoint.Position, playerPosition);
        targetDistance = Vector3.Distance(frontierPoint.Position, playerPosition);
        targetVerticalDelta = MathF.Abs(frontierPoint.Position.Y - playerPosition.Y);

        if (!frontierPoint.IsForceMarchManualDestination)
            return false;

        if (frontierPoint.IsManualMapXzDestination && targetHorizontalDistance <= ForceMarchArrivalRange)
        {
            reason = DungeonFrontierService.ForceMarchMapXzArrivedReason;
            return true;
        }

        if (!frontierPoint.IsManualXyzDestination)
            return false;

        if (targetDistance <= ForceMarchArrivalRange)
        {
            reason = DungeonFrontierService.ForceMarchXyzArrivedReason;
            return true;
        }

        if (IsForceMarchYUnreliable(frontierPoint, playerPosition)
            && targetHorizontalDistance <= ForceMarchArrivalRange)
        {
            reason = DungeonFrontierService.ForceMarchXyzXzFallbackArrivedReason;
            return true;
        }

        return false;
    }

    private static bool IsForceMarchYUnreliable(DungeonFrontierPoint frontierPoint, Vector3 playerPosition)
        => frontierPoint.UsePlayerYForNavigation
           || !float.IsFinite(frontierPoint.Position.Y)
           || !float.IsFinite(playerPosition.Y);

    private static string BuildForceMarchCompletionDetail(
        DungeonFrontierPoint frontierPoint,
        Vector3 playerPosition,
        string reason)
    {
        var targetHorizontalDistance = GetHorizontalDistance(frontierPoint.Position, playerPosition);
        var targetDistance = Vector3.Distance(frontierPoint.Position, playerPosition);
        var targetVerticalDelta = MathF.Abs(frontierPoint.Position.Y - playerPosition.Y);
        return reason switch
        {
            var value when value == DungeonFrontierService.ForceMarchMapXzArrivedReason
                => $"after force-march Map XZ arrival (XZ {targetHorizontalDistance:0.0}y <= {ForceMarchArrivalRange:0.0}y, Y {targetVerticalDelta:0.0}y).",
            var value when value == DungeonFrontierService.ForceMarchXyzArrivedReason
                => $"after force-march XYZ arrival (3D {targetDistance:0.0}y <= {ForceMarchArrivalRange:0.0}y, XZ {targetHorizontalDistance:0.0}y, Y {targetVerticalDelta:0.0}y).",
            var value when value == DungeonFrontierService.ForceMarchXyzXzFallbackArrivedReason
                => $"after force-march XYZ XZ-fallback arrival with unreliable Y (XZ {targetHorizontalDistance:0.0}y <= {ForceMarchArrivalRange:0.0}y, 3D {targetDistance:0.0}y, Y {targetVerticalDelta:0.0}y).",
            _ => $"after force-march arrival (3D {targetDistance:0.0}y, XZ {targetHorizontalDistance:0.0}y, Y {targetVerticalDelta:0.0}y).",
        };
    }

    private static string BuildTreasureRouteRadiusStatus(
        DungeonFrontierPoint frontierPoint,
        bool isTreasureFollowerPassageCandidate)
    {
        if (!frontierPoint.IsTreasureRoutePoint)
            return string.Empty;

        var preSweepRadius = frontierPoint.ArrivalRadiusXz > 0f
            ? frontierPoint.ArrivalRadiusXz
            : PreferredFrontierArrivalRange;
        if (isTreasureFollowerPassageCandidate)
        {
            return $" Treasure follower passage reach uses XZ <= {PreferredFrontierArrivalRange:0.0}y and Y <= {TreasureFollowerRouteVerticalCap:0.0}y; door follow-through completion uses XZ <= {TreasureDoorFollowThroughArrivalRange:0.0}y and stale cross-floor detection uses Y > {TreasureDoorFollowThroughStaleVerticalDelta:0.0}y; frontier pre-sweep currently uses XZ <= {preSweepRadius:0.0}y and Y <= {TreasureFollowerRouteVerticalCap:0.0}y.";
        }

        return $" Treasure route reach uses XZ <= {PreferredFrontierArrivalRange:0.0}y (not 3D XYZ); pre-sweep currently uses XZ <= {preSweepRadius:0.0}y.";
    }

    private void TryAdvanceFrontierPoint(DutyContextSnapshot context, DungeonFrontierPoint frontierPoint, bool isMapXzDestination, bool isXyzDestination, string prefix)
    {
        if (frontierPoint.IsTreasureFollowerStagingPoint && !AreTreasureCoffersEnabled(context))
        {
            CancelDisabledTreasureCofferWork(context);
            return;
        }
        if (ReleaseOutOfScopeAuthoredMovement(context, frontierPoint.SourceRule))
            return;

        var playerPosition = objectTable.LocalPlayer?.Position;
        var isTreasureRoutePoint = IsTreasureRouteFrontierPoint();
        var isTreasureFollowerRoutePoint = isTreasureRoutePoint && EffectiveTreasureDungeonRole == ADS.Models.TreasureDungeonRole.Follower;
        var isTreasureFollowerPassageCandidate = isTreasureFollowerRoutePoint && frontierPoint.IsTreasurePassageCandidate;
        var isAquapolisRouteWiggleTarget = IsAquapolisRouteWiggleTarget(context, frontierPoint);
        var frontierLabel = dungeonFrontierService.CurrentMode == FrontierMode.HeadingScout
            ? "forward scout"
            : dungeonFrontierService.CurrentMode == FrontierMode.TreasureDungeon
                ? frontierPoint.IsTreasureFollowerStagingPoint
                    ? "treasure-dungeon follower staging point"
                    : isTreasureFollowerPassageCandidate ? "treasure-dungeon follower passage candidate" : "treasure-dungeon route point"
            : isMapXzDestination
                ? "map XZ destination"
            : isXyzDestination
                ? "XYZ destination"
                : frontierPoint.IsAreaBoundary
                    ? "area boundary"
                    : "map frontier";
        var frontierReason = isMapXzDestination
            ? "because a human-authored Map XZ destination is configured for this no-live-object gap."
            : isXyzDestination
                ? "because a human-authored XYZ destination is configured for this no-live-object gap."
            : dungeonFrontierService.CurrentMode == FrontierMode.TreasureDungeon
                ? frontierPoint.IsTreasureFollowerStagingPoint
                    ? frontierPoint.TreasurePassageGroup == "StagingCoffer"
                        ? "because ADS inferred this client is a treasure-dungeon follower and is staging near the live coffer before room combat."
                        : "because ADS inferred this client is a treasure-dungeon follower and is staging before room combat."
                    : isTreasureFollowerPassageCandidate
                    ? "because ADS inferred this client is a treasure-dungeon follower and is sweeping current-room passage candidates after live blockers are gone."
                    : isTreasureFollowerRoutePoint
                        ? "because ADS inferred this client is a treasure-dungeon follower and is using the authored static treasure route."
                    : "because ADS inferred map-opener/default treasure role and LootGoblin-derived treasure-dungeon routing data is available for this territory with no live duty objects currently visible."
            : dungeonFrontierService.CurrentMode == FrontierMode.HeadingScout
                ? "because Lumina frontier labels were unavailable and no live duty objects are currently visible."
                : frontierPoint.IsAreaBoundary
                    ? "because the active map exposes this game-authored same-territory area boundary and no live duty objects are currently visible."
                    : "because no live duty objects are currently visible.";
        var treasureRouteRadiusStatus = BuildTreasureRouteRadiusStatus(
            frontierPoint,
            isTreasureFollowerPassageCandidate);
        if (!isTreasureRoutePoint)
            ResetTreasureRouteStuckTracking();

        if (!playerPosition.HasValue)
        {
            StopMovementAssists();
            SetPhase(
                GetFrontierHintPhase(isMapXzDestination, isXyzDestination),
                $"{prefix} Local player position was unavailable while resolving {frontierLabel} {frontierPoint.Name}.");
            return;
        }

        var isManualDestination = isMapXzDestination || isXyzDestination;
        var destinationReached = IsFrontierDestinationReached(
            frontierPoint,
            playerPosition.Value,
            isMapXzDestination,
            isXyzDestination,
            isTreasureFollowerPassageCandidate,
            null,
            null,
            out var targetHorizontalDistance,
            out var targetDistance,
            out var targetVerticalDelta,
            out var arrivalRange,
            out var xyzArrivalRange);
        if (frontierPoint.IsAreaBoundary)
            destinationReached = false;

        string? forceMarchCompletionReason = null;
        if (frontierPoint.IsForceMarchManualDestination)
        {
            destinationReached = TryGetForceMarchCompletionReason(
                frontierPoint,
                playerPosition.Value,
                out var completionReason,
                out targetHorizontalDistance,
                out targetDistance,
                out targetVerticalDelta);
            forceMarchCompletionReason = destinationReached
                ? completionReason
                : null;
            arrivalRange = ForceMarchArrivalRange;
            xyzArrivalRange = ForceMarchArrivalRange;
        }
        if (isTreasureFollowerPassageCandidate && targetVerticalDelta > TreasureFollowerRouteVerticalCap)
        {
            StopNavigationForTreasureRouteNudge();
            var failureDetail =
                $"Player {FormatVector(playerPosition.Value)}, candidate {FormatVector(frontierPoint.Position)}, XZ {targetHorizontalDistance:0.0}y, 3D {targetDistance:0.0}y, Y {targetVerticalDelta:0.0}/{TreasureFollowerRouteVerticalCap:0.0}y before navigation.";
            dungeonFrontierService.MarkTreasureFollowerCandidateFailed(frontierPoint, "OffFloorVerticalGate", failureDetail);
            ResetTreasureRouteStuckTracking();
            SetPhase(
                ExecutionPhase.FrontierHint,
                $"{prefix} Treasure follower skipped off-floor passage candidate {frontierPoint.Name} (Y {targetVerticalDelta:0.0}/{TreasureFollowerRouteVerticalCap:0.0}y); ADS is trying another forward-eligible candidate.{treasureRouteRadiusStatus}");
            return;
        }

        if (TryAdvanceTreasureFollowerPassageFollowThrough(
                frontierPoint,
                playerPosition.Value,
                destinationReached,
                targetHorizontalDistance,
                targetDistance,
                targetVerticalDelta,
                treasureRouteRadiusStatus,
                prefix))
        {
            return;
        }

        if (!destinationReached)
        {
            if (isManualDestination
                && !isTreasureRoutePoint
                && TryRetireManualDestinationForNoProgress(
                    frontierPoint,
                    playerPosition.Value,
                    isXyzDestination,
                    targetHorizontalDistance,
                    targetDistance,
                    targetVerticalDelta,
                    prefix))
            {
                return;
            }

            var bmraiMovementLabel = $"{frontierLabel} {frontierPoint.Name}";
            if (TryHoldTreasureFollowerBmraiMovement(
                    frontierPoint,
                    bmraiMovementLabel,
                    GetFrontierNavigatingPhase(isMapXzDestination, isXyzDestination),
                    prefix))
            {
                return;
            }

            LogTreasureFollowerAdsNavFallback(frontierPoint, bmraiMovementLabel);

            var frontierTargetId = BuildFrontierTargetId(frontierPoint);
            var canUseMapFlagNavigation = dungeonFrontierService.CurrentMode == FrontierMode.Label
                                          || isMapXzDestination;
            var usedMapFlagNavigation = canUseMapFlagNavigation
                && TryBeginMapFlagNavigation(context, frontierTargetId, frontierPoint);
            var treasureRouteNudgeApplied = false;
            var treasureRouteNudgeAttempt = 0;
            var treasureRouteNudgeDestination = Vector3.Zero;
            if (!usedMapFlagNavigation)
            {
                var originalNavigationDestination = isTreasureRoutePoint || isMapXzDestination || isXyzDestination || frontierPoint.IsAreaBoundary
                    ? frontierPoint.Position
                    : BuildPreferredApproachPoint(playerPosition.Value, frontierPoint.Position, PreferredFrontierArrivalRange);
                var navigationDecision = ResolveTreasureRouteNavigationDecision(
                    context,
                    frontierPoint,
                    playerPosition.Value,
                    originalNavigationDestination);
                if (navigationDecision.CandidateFailed)
                {
                    StopNavigationForTreasureRouteNudge();
                    var failureDetail =
                        $"Player {FormatVector(playerPosition.Value)}, candidate {FormatVector(frontierPoint.Position)}, XZ {targetHorizontalDistance:0.0}y, 3D {targetDistance:0.0}y, Y {targetVerticalDelta:0.0} after {TreasureRouteStuckTimeout.TotalSeconds:0}s no-progress windows and {treasureRouteStuckOffsetAttempt} stuck nudge attempt(s).";
                    dungeonFrontierService.MarkTreasureFollowerCandidateFailed(frontierPoint, "StuckRecoveryExhausted", failureDetail);
                    ResetTreasureRouteStuckTracking();
                    SetPhase(
                        ExecutionPhase.FrontierHint,
                        $"{prefix} Treasure follower passage candidate {frontierPoint.Name} exhausted door-throat stuck recovery without transition; ADS is entering the room retry cooldown.");
                    return;
                }

                if (navigationDecision.ForceNavigationRestart)
                    StopNavigationForTreasureRouteNudge();

                if (navigationDecision.NudgeApplied)
                {
                    if (!isAquapolisRouteWiggleTarget)
                        CommitTreasureRouteStuckNudge(frontierPoint, playerPosition.Value, navigationDecision.NudgeAttempt);

                    treasureRouteNudgeApplied = true;
                    treasureRouteNudgeAttempt = navigationDecision.NudgeAttempt;
                    treasureRouteNudgeDestination = navigationDecision.Destination;
                    if (!isAquapolisRouteWiggleTarget)
                    {
                        log?.Information(
                            $"[ADS] Treasure route stuck nudge attempt {treasureRouteNudgeAttempt} for {frontierPoint.Name}: original {FormatVector(frontierPoint.Position)}, adjusted {FormatVector(treasureRouteNudgeDestination)} after XYZ movement stayed under {TreasureRouteStuckProgressDistance:0.0}y for {TreasureRouteStuckTimeout.TotalSeconds:0}s.");
                    }
                }

                TryBeginNavigation(frontierTargetId, navigationDecision.Destination, frontierPoint.IsTreasureFollowerStagingPoint, context);
            }

            if (frontierPoint.IsTreasureFollowerStagingPoint && !AreTreasureCoffersEnabled(context))
            {
                CancelDisabledTreasureCofferWork(context);
                return;
            }
            var navigationMethod = usedMapFlagNavigation
                ? "via map flag and /vnav moveflag"
                : "via direct /vnav moveto";
            var treasureRouteNudgeStatus = treasureRouteNudgeApplied
                ? isAquapolisRouteWiggleTarget
                    ? $"; Aquapolis passage recovery side-step {FormatAquapolisRouteWiggleSide(treasureRouteNudgeAttempt)} to {FormatVector(treasureRouteNudgeDestination)}"
                    : $"; applied stuck nudge attempt {treasureRouteNudgeAttempt} from {FormatVector(frontierPoint.Position)} to {FormatVector(treasureRouteNudgeDestination)}"
                : string.Empty;
            SetPhase(
                GetFrontierNavigatingPhase(isMapXzDestination, isXyzDestination),
                frontierPoint.IsAreaBoundary
                    ? $"{prefix} Advancing through {frontierLabel} {frontierPoint.Name} (XZ {targetHorizontalDistance:0.0}y, Y {targetVerticalDelta:0.0}) {navigationMethod}. ADS will keep seeking the game marker until the existing unsafe-transition hold takes over. {frontierReason}"
                    : isXyzDestination
                    ? $"{prefix} Advancing toward {frontierLabel} {frontierPoint.Name} (3D {targetDistance:0.0}y, XZ {targetHorizontalDistance:0.0}y, Y {targetVerticalDelta:0.0}; ghost radius {xyzArrivalRange:0.0}y) {navigationMethod}{treasureRouteNudgeStatus} {frontierReason}{treasureRouteRadiusStatus}"
                    : $"{prefix} Advancing toward {frontierLabel} {frontierPoint.Name} (XZ {targetHorizontalDistance:0.0}y, Y {targetVerticalDelta:0.0}; ghost radius {arrivalRange:0.0}y) {navigationMethod}{treasureRouteNudgeStatus} {frontierReason}{treasureRouteRadiusStatus}");
            return;
        }

        StopMovementAssists();
        if (frontierPoint.IsTreasureFollowerStagingPoint)
        {
            observationMemoryService.MarkTreasureFollowerContainerChecked(
                frontierPoint.MapId == 0 ? context.MapId : frontierPoint.MapId,
                Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Treasure,
                frontierPoint.Name,
                frontierPoint.Position,
                "one-shot follower staging arrival");
            dungeonFrontierService.MarkTreasureFollowerCofferSeekReached(frontierPoint, playerPosition.Value, "ExecutionArrival");
        }

        if (isMapXzDestination || isXyzDestination)
        {
            if (frontierPoint.IsForceMarchManualDestination)
            {
                dungeonFrontierService.RetireManualDestination(
                    frontierPoint,
                    forceMarchCompletionReason ?? DungeonFrontierService.ForceMarchMapXzArrivedReason,
                    BuildForceMarchCompletionDetail(
                        frontierPoint,
                        playerPosition.Value,
                        forceMarchCompletionReason ?? DungeonFrontierService.ForceMarchMapXzArrivedReason));
            }
            else
            {
                dungeonFrontierService.MarkVisited(frontierPoint, playerPosition.Value);
            }
        }

        if (!frontierPoint.AllowCombatBypass
            && (isMapXzDestination || isXyzDestination)
            && TryAdvancePraetoriumOnFootForceMarchHandoff(context, frontierPoint, prefix, playerPosition.Value))
        {
            return;
        }

        if (frontierPoint.AllowCombatBypass && (isMapXzDestination || isXyzDestination))
        {
            ClearCommittedForceMarchManualDestinationIfMatches(frontierPoint);
            if (TryBeginForceMarchArrivalWait(frontierPoint, prefix))
                return;

            SetPhase(
                GetFrontierHintPhase(isMapXzDestination, isXyzDestination),
                isXyzDestination
                    ? $"{prefix} Reached force-march {frontierLabel} {frontierPoint.Name} (3D {targetDistance:0.0}y, XZ {targetHorizontalDistance:0.0}y, Y {targetVerticalDelta:0.0}). ADS ghosted this manual handoff and will not resume it after combat."
                    : $"{prefix} Reached force-march {frontierLabel} {frontierPoint.Name} (XZ {targetHorizontalDistance:0.0}y, Y {targetVerticalDelta:0.0}). ADS ghosted this manual handoff and will not resume it after combat.");
            return;
        }

        SetPhase(
            GetFrontierHintPhase(isMapXzDestination, isXyzDestination),
            isXyzDestination
                ? $"{prefix} Reached {frontierLabel} {frontierPoint.Name} (3D {targetDistance:0.0}y, XZ {targetHorizontalDistance:0.0}y, Y {targetVerticalDelta:0.0}). Waiting for live duty objects or duty completion.{treasureRouteRadiusStatus}"
                : $"{prefix} Reached {frontierLabel} {frontierPoint.Name} (XZ {targetHorizontalDistance:0.0}y, Y {targetVerticalDelta:0.0}). Waiting for live duty objects or duty completion.{treasureRouteRadiusStatus}");
    }

    private bool TryAdvanceTreasureFollowerPassageFollowThrough(
        DungeonFrontierPoint frontierPoint,
        Vector3 playerPosition,
        bool candidateReached,
        float candidateHorizontalDistance,
        float candidateDistance,
        float candidateVerticalDelta,
        string treasureRouteRadiusStatus,
        string prefix)
    {
        if (!IsTreasureFollowerPassageCandidate(frontierPoint))
            return false;

        if (HasPendingTreasureFollowerDoorFollowThrough())
        {
            var pendingCandidate = treasureFollowerDoorFollowThroughCandidatePoint;
            var pendingFollowThroughPoint = treasureFollowerDoorFollowThroughPoint;
            if (pendingCandidate is null || pendingFollowThroughPoint is null)
            {
                ClearTreasureFollowerDoorFollowThrough(resetStuckTracking: true);
                return false;
            }

            return TryAdvanceStoredTreasureFollowerDoorFollowThrough(
                pendingCandidate,
                pendingFollowThroughPoint,
                playerPosition,
                BuildTreasureRouteRadiusStatus(pendingCandidate, isTreasureFollowerPassageCandidate: true),
                prefix);
        }

        if (!candidateReached)
            return false;

        var newFollowThroughPoint = BuildTreasureFollowerDoorFollowThroughPoint(frontierPoint, playerPosition);
        treasureFollowerDoorFollowThroughCandidateKey = frontierPoint.Key;
        treasureFollowerDoorFollowThroughCandidatePoint = frontierPoint;
        treasureFollowerDoorFollowThroughPoint = newFollowThroughPoint;
        treasureFollowerDoorFollowThroughTransitObserved = false;
        treasureFollowerDoorFollowThroughReached = false;
        treasureFollowerDoorFollowThroughReachedUtc = DateTime.MinValue;
        lastTreasureFollowerDoorFollowThroughRetargetLogKey = string.Empty;
        dungeonFrontierService.MarkTreasureFollowerCandidateReached(frontierPoint);
        ResetTreasureRouteStuckTracking();
        StopNavigationForTreasureRouteNudge();
        ResetTreasureDoorJiggleTracking(releaseKeys: true);
        log?.Information(
            $"[ADS] Treasure follower door follow-through active for {frontierPoint.Name} ({frontierPoint.TreasureRouteSource}, {frontierPoint.TreasurePassageGroup}, room {frontierPoint.TreasureRoomIndex}) after candidate reach XZ {candidateHorizontalDistance:0.0}y; target {FormatVector(newFollowThroughPoint.Position)}.");

        return TryAdvanceStoredTreasureFollowerDoorFollowThrough(
            frontierPoint,
            newFollowThroughPoint,
            playerPosition,
            treasureRouteRadiusStatus,
            prefix);
    }

    private bool TryAdvancePendingTreasureFollowerDoorFollowThrough(
        DutyContextSnapshot context,
        PlannerSnapshot planner,
        string prefix)
    {
        if (!HasPendingTreasureFollowerDoorFollowThrough())
            return false;

        if (EffectiveTreasureDungeonRole != ADS.Models.TreasureDungeonRole.Follower)
        {
            ClearTreasureFollowerDoorFollowThrough(resetStuckTracking: true);
            return false;
        }

        if (dungeonFrontierService.CurrentTarget is { IsManualDestination: true } manualTarget)
        {
            log?.Information(
                $"[ADS] Treasure follower door follow-through cleared for manual destination override {manualTarget.Name}.");
            ClearTreasureFollowerDoorFollowThrough(resetStuckTracking: true);
            return false;
        }

        if (treasureFollowerDoorFollowThroughTransitObserved)
        {
            if (dungeonFrontierService.TreasureFollowerHeldCandidateTransitObserved)
            {
                StopMovementAssists(preserveTreasureFollowerDoorFollowThrough: true);
                SetPhase(
                    ExecutionPhase.TransitionHold,
                    $"{prefix} Treasure follower door follow-through observed route transit and is waiting for frontier route consumption before planner retargets resume.");
                return true;
            }

            var resolvedCandidate = treasureFollowerDoorFollowThroughCandidatePoint;
            log?.Information(
                $"[ADS] Treasure follower door follow-through resolved after observed transit for {resolvedCandidate?.Name ?? "held passage candidate"}; refreshed planner targets may resume.");
            ClearTreasureFollowerDoorFollowThrough(resetStuckTracking: true);
            return false;
        }

        var candidate = treasureFollowerDoorFollowThroughCandidatePoint;
        var followThroughPoint = treasureFollowerDoorFollowThroughPoint;
        if (candidate is null || followThroughPoint is null)
        {
            ClearTreasureFollowerDoorFollowThrough(resetStuckTracking: true);
            return false;
        }

        var playerPosition = objectTable.LocalPlayer?.Position;
        if (!playerPosition.HasValue)
        {
            StopMovementAssists(preserveTreasureFollowerDoorFollowThrough: true);
            SetPhase(
                ExecutionPhase.FrontierHint,
                $"{prefix} Treasure follower door follow-through for {candidate.Name} is held because local player position is unavailable.");
            return true;
        }

        LogTreasureFollowerDoorFollowThroughRetargetHold(planner, candidate, followThroughPoint);
        return TryAdvanceStoredTreasureFollowerDoorFollowThrough(
            candidate,
            followThroughPoint,
            playerPosition.Value,
            BuildTreasureRouteRadiusStatus(candidate, isTreasureFollowerPassageCandidate: true),
            prefix);
    }

    private bool TryAdvanceStoredTreasureFollowerDoorFollowThrough(
        DungeonFrontierPoint candidate,
        DungeonFrontierPoint followThroughPoint,
        Vector3 playerPosition,
        string treasureRouteRadiusStatus,
        string prefix)
    {
        var candidateHorizontalDistance = GetHorizontalDistance(candidate.Position, playerPosition);
        var candidateDistance = Vector3.Distance(candidate.Position, playerPosition);
        var candidateVerticalDelta = MathF.Abs(candidate.Position.Y - playerPosition.Y);

        if (treasureFollowerDoorFollowThroughReached)
            return HoldReachedTreasureFollowerDoorFollowThrough(candidate, followThroughPoint, playerPosition, candidateHorizontalDistance, candidateDistance, candidateVerticalDelta, treasureRouteRadiusStatus, prefix);

        if (TryAdvanceTreasureDoorFollowThroughPoint(
                followThroughPoint,
                prefix,
                "Treasure follower door",
                "after reaching the movement-only passage candidate",
                pauseForSelectYesno: false,
                stopMovementOnReach: false,
                maxNudgeAttempts: TreasureFollowerDoorFollowThroughNudgeAttemptLimit,
                out var reachedFollowThrough,
                out var staleCrossFloorTarget,
                out var stuckRecoveryExhausted))
        {
            if (reachedFollowThrough)
            {
                var followThroughHorizontalDistance = GetHorizontalDistance(followThroughPoint.Position, playerPosition);
                var followThroughDistance = Vector3.Distance(followThroughPoint.Position, playerPosition);
                var followThroughVerticalDelta = MathF.Abs(followThroughPoint.Position.Y - playerPosition.Y);
                treasureFollowerDoorFollowThroughReached = true;
                treasureFollowerDoorFollowThroughReachedUtc = TimerUtcNow;
                SetPhase(
                    ExecutionPhase.FrontierHint,
                    $"{prefix} Treasure follower door follow-through for passage candidate {candidate.Name} reached {FormatVector(followThroughPoint.Position)} (follow-through XZ {followThroughHorizontalDistance:0.0}y, 3D {followThroughDistance:0.0}y, Y {followThroughVerticalDelta:0.0}y). ADS is holding this committed clear-through until transition, combat, stale-floor evidence, or timeout.{treasureRouteRadiusStatus}");
            }

            return true;
        }

        if (stuckRecoveryExhausted)
        {
            StopNavigationForTreasureRouteNudge();
            var failureDetail =
                $"Clear-through target {FormatVector(followThroughPoint.Position)} made no progress after {TreasureDoorNudgeStuckTimeout.TotalSeconds:0}s windows and {TreasureFollowerDoorFollowThroughNudgeAttemptLimit} strafe-nudge attempt(s). Player {FormatVector(playerPosition)}, candidate {FormatVector(candidate.Position)}, candidate XZ {candidateHorizontalDistance:0.0}y, 3D {candidateDistance:0.0}y, Y {candidateVerticalDelta:0.0}y.";
            dungeonFrontierService.MarkTreasureFollowerCandidateFailed(candidate, "DoorFollowThroughStuckRecoveryExhausted", failureDetail);
            ClearTreasureFollowerDoorFollowThrough(resetStuckTracking: true);
            SetPhase(
                ExecutionPhase.FrontierHint,
                $"{prefix} Treasure follower door follow-through for passage candidate {candidate.Name} exhausted clear-through strafe-nudge recovery; ADS is entering the room retry cooldown.{treasureRouteRadiusStatus}");
            return true;
        }

        if (staleCrossFloorTarget)
        {
            StopNavigationForTreasureRouteNudge();
            var staleDetail =
                $"Follow-through target {FormatVector(followThroughPoint.Position)} became Y {MathF.Abs(followThroughPoint.Position.Y - playerPosition.Y):0.0}y from player {FormatVector(playerPosition)} after candidate reach XZ {candidateHorizontalDistance:0.0}y, 3D {candidateDistance:0.0}y, Y {candidateVerticalDelta:0.0}y.";
            dungeonFrontierService.MarkTreasureFollowerCandidateFailed(candidate, "DoorFollowThroughStaleFloor", staleDetail);
            ClearTreasureFollowerDoorFollowThrough(resetStuckTracking: true);
            SetPhase(
                ExecutionPhase.FrontierHint,
                $"{prefix} Treasure follower door follow-through for passage candidate {candidate.Name} became stale across floors; ADS marked that same-room passage group failed and is trying another candidate.{treasureRouteRadiusStatus}");
            return true;
        }

        ClearTreasureFollowerDoorFollowThrough(resetStuckTracking: true);
        return false;
    }

    private bool HoldReachedTreasureFollowerDoorFollowThrough(
        DungeonFrontierPoint candidate,
        DungeonFrontierPoint followThroughPoint,
        Vector3 playerPosition,
        float candidateHorizontalDistance,
        float candidateDistance,
        float candidateVerticalDelta,
        string treasureRouteRadiusStatus,
        string prefix)
    {
        var now = TimerUtcNow;
        var reachedUtc = treasureFollowerDoorFollowThroughReachedUtc == DateTime.MinValue
            ? now
            : treasureFollowerDoorFollowThroughReachedUtc;
        treasureFollowerDoorFollowThroughReachedUtc = reachedUtc;
        var elapsed = now - reachedUtc;
        if (elapsed >= TreasureFollowerDoorFollowThroughTruthTimeout)
        {
            var followThroughHorizontalDistance = GetHorizontalDistance(followThroughPoint.Position, playerPosition);
            var followThroughDistance = Vector3.Distance(followThroughPoint.Position, playerPosition);
            var followThroughVerticalDelta = MathF.Abs(followThroughPoint.Position.Y - playerPosition.Y);
            var failureDetail =
                $"Clear-through target {FormatVector(followThroughPoint.Position)} stayed reached for {elapsed.TotalSeconds:0.0}s without transition or combat. Follow-through XZ {followThroughHorizontalDistance:0.0}y, 3D {followThroughDistance:0.0}y, Y {followThroughVerticalDelta:0.0}y; candidate XZ {candidateHorizontalDistance:0.0}y, 3D {candidateDistance:0.0}y, Y {candidateVerticalDelta:0.0}y.";
            dungeonFrontierService.MarkTreasureFollowerCandidateFailed(candidate, "DoorFollowThroughTruthTimeout", failureDetail);
            ClearTreasureFollowerDoorFollowThrough(resetStuckTracking: true);
            SetPhase(
                ExecutionPhase.FrontierHint,
                $"{prefix} Treasure follower door follow-through for passage candidate {candidate.Name} timed out after reaching clear-through without refreshed truth; ADS is entering the room retry cooldown.{treasureRouteRadiusStatus}");
            return true;
        }

        StopNavigationForTreasureRouteNudge();
        var remaining = Math.Max(0, (TreasureFollowerDoorFollowThroughTruthTimeout - elapsed).TotalSeconds);
        SetPhase(
            ExecutionPhase.FrontierHint,
            $"{prefix} Treasure follower door follow-through for passage candidate {candidate.Name} is holding after clear-through reach; waiting {remaining:0.0}s for transition or combat before retrying.{treasureRouteRadiusStatus}");
        return true;
    }

    private void LogTreasureFollowerDoorFollowThroughRetargetHold(
        PlannerSnapshot planner,
        DungeonFrontierPoint candidate,
        DungeonFrontierPoint followThroughPoint)
    {
        var currentTarget = dungeonFrontierService.CurrentTarget;
        if (planner.Mode == PlannerMode.Progression
            && planner.ObjectiveKind == PlannerObjectiveKind.Frontier
            && currentTarget is not null
            && string.Equals(currentTarget.Key, candidate.Key, StringComparison.Ordinal))
        {
            lastTreasureFollowerDoorFollowThroughRetargetLogKey = string.Empty;
            return;
        }

        var plannerTarget = planner.TargetName ?? planner.Objective;
        var frontierTarget = currentTarget is null
            ? "none"
            : $"{currentTarget.Name} ({currentTarget.TreasureRouteSource}, {currentTarget.TreasurePassageGroup}, room {currentTarget.TreasureRoomIndex}, key {currentTarget.Key})";
        var retargetKey = $"{candidate.Key}:{planner.Mode}:{planner.ObjectiveKind}:{plannerTarget}:{currentTarget?.Key}";
        if (string.Equals(retargetKey, lastTreasureFollowerDoorFollowThroughRetargetLogKey, StringComparison.Ordinal))
            return;

        lastTreasureFollowerDoorFollowThroughRetargetLogKey = retargetKey;
        var equivalence = IsSameTreasureFollowerPassageGroup(candidate, currentTarget)
            ? "same treasure room/passage group"
            : "different planner/frontier target";
        log?.Information(
            $"[ADS] Treasure follower door follow-through hold kept committed candidate {candidate.Name} ({candidate.TreasureRouteSource}, {candidate.TreasurePassageGroup}, room {candidate.TreasureRoomIndex}) toward {FormatVector(followThroughPoint.Position)}; ignoring planner {planner.Mode}/{planner.ObjectiveKind} '{plannerTarget}' and frontier {frontierTarget} ({equivalence}) until follow-through resolves.");
    }

    private bool IsTreasureRouteFrontierPoint()
        => dungeonFrontierService.CurrentMode == FrontierMode.TreasureDungeon;

    private bool IsTreasureFollowerPassageCandidate(DungeonFrontierPoint frontierPoint)
        => IsTreasureRouteFrontierPoint()
           && EffectiveTreasureDungeonRole == ADS.Models.TreasureDungeonRole.Follower
           && frontierPoint.IsTreasurePassageCandidate;

    private bool IsTreasureFollowerBmraiMovementTarget(DungeonFrontierPoint? frontierPoint)
    {
        if (EffectiveTreasureDungeonRole != ADS.Models.TreasureDungeonRole.Follower)
            return false;

        if (frontierPoint is null)
            return dungeonFrontierService.CurrentMode == FrontierMode.HeadingScout;

        if (frontierPoint.IsManualDestination)
            return false;

        return frontierPoint.IsTreasureRoutePoint
               || dungeonFrontierService.CurrentMode == FrontierMode.HeadingScout
               || frontierPoint.Key.StartsWith("treasure-follower-door-follow-through:", StringComparison.Ordinal);
    }

    private bool TryHoldTreasureFollowerBmraiMovement(
        DungeonFrontierPoint? frontierPoint,
        string movementLabel,
        ExecutionPhase phase,
        string prefix)
    {
        if (!IsTreasureFollowerBmraiMovementTarget(frontierPoint) || !treasureFollowerBmraiOwnsMovement)
            return false;

        StopNavigationForTreasureRouteNudge();
        ResetTreasureRouteStuckTracking();
        ResetManualDestinationNoProgressTracking(clearStatus: true);
        ResetTreasureDoorJiggleTracking(releaseKeys: true);
        LogTreasureFollowerBmraiMovementHold(frontierPoint, movementLabel);
        SetPhase(
            phase,
            $"{prefix} BMRAI/VBM owns treasure follower movement; ADS is not sending vnav for {movementLabel}. {treasureFollowerBmraiMovementStatus}");
        return true;
    }

    private void LogTreasureFollowerBmraiMovementHold(DungeonFrontierPoint? frontierPoint, string movementLabel)
    {
        var key = $"{frontierPoint?.Key ?? "none"}:{movementLabel}:{treasureFollowerBmraiMovementStatus}";
        if (string.Equals(key, lastTreasureFollowerBmraiMovementHoldLogKey, StringComparison.Ordinal))
            return;

        lastTreasureFollowerBmraiMovementHoldLogKey = key;
        log?.Information(
            $"[ADS] Treasure follower movement held for BMRAI/VBM: target='{EscapeLogText(movementLabel)}', frontierKey='{frontierPoint?.Key ?? "none"}', status='{EscapeLogText(treasureFollowerBmraiMovementStatus)}'.");
    }

    private void LogTreasureFollowerAdsNavFallback(DungeonFrontierPoint? frontierPoint, string movementLabel)
    {
        if (!IsTreasureFollowerBmraiMovementTarget(frontierPoint) || treasureFollowerBmraiOwnsMovement)
            return;

        var key = $"{frontierPoint?.Key ?? "none"}:{movementLabel}:{treasureFollowerBmraiMovementStatus}";
        if (string.Equals(key, lastTreasureFollowerAdsNavFallbackLogKey, StringComparison.Ordinal))
            return;

        lastTreasureFollowerAdsNavFallbackLogKey = key;
        log?.Information(
            $"[ADS] Treasure follower using ADS nav fallback for {EscapeLogText(movementLabel)}: {EscapeLogText(treasureFollowerBmraiMovementStatus)}");
    }

    private static bool IsSameTreasureFollowerPassageGroup(DungeonFrontierPoint left, DungeonFrontierPoint? right)
        => right is not null
           && left.TreasureRoomIndex > 0
           && right.TreasureRoomIndex > 0
           && left.TreasureRoomIndex == right.TreasureRoomIndex
           && string.Equals(left.TreasurePassageGroup, right.TreasurePassageGroup, StringComparison.Ordinal);

    private TreasureRouteNavigationDecision ResolveTreasureRouteNavigationDecision(
        DutyContextSnapshot context,
        DungeonFrontierPoint frontierPoint,
        Vector3 playerPosition,
        Vector3 originalDestination,
        int maxFollowerPassageNudgeAttempts = 2)
    {
        if (!IsTreasureRouteFrontierPoint())
            return new TreasureRouteNavigationDecision(originalDestination, ForceNavigationRestart: false, NudgeApplied: false, NudgeAttempt: 0, CandidateFailed: false);

        if (IsAquapolisRoutePassageTarget(context, frontierPoint))
        {
            ResetStandardTreasureRouteStuckTracking();
            if (IsAquapolisRouteWiggleHoldActive(context))
            {
                ResetAquapolisRouteWiggleTracking();
                return new TreasureRouteNavigationDecision(originalDestination, ForceNavigationRestart: false, NudgeApplied: false, NudgeAttempt: 0, CandidateFailed: false);
            }

            return ResolveAquapolisRouteWiggleNavigationDecision(frontierPoint, playerPosition, originalDestination);
        }

        ResetAquapolisRouteWiggleTracking();
        var now = TimerUtcNow;
        if (!string.Equals(treasureRouteStuckTargetKey, frontierPoint.Key, StringComparison.Ordinal)
            || !treasureRouteStuckBaselinePosition.HasValue)
        {
            StartTreasureRouteStuckTracking(frontierPoint, playerPosition, now);
            return new TreasureRouteNavigationDecision(originalDestination, ForceNavigationRestart: false, NudgeApplied: false, NudgeAttempt: 0, CandidateFailed: false);
        }

        if (Vector3.Distance(treasureRouteStuckBaselinePosition.Value, playerPosition) > TreasureRouteStuckProgressDistance)
        {
            StartTreasureRouteStuckTracking(frontierPoint, playerPosition, now);
            return new TreasureRouteNavigationDecision(originalDestination, ForceNavigationRestart: false, NudgeApplied: false, NudgeAttempt: 0, CandidateFailed: false);
        }

        if (now - treasureRouteStuckLastProgressUtc < TreasureRouteStuckTimeout)
        {
            return new TreasureRouteNavigationDecision(
                BuildTreasureRouteNavigationDestination(originalDestination, treasureRouteStuckOffsetAttempt),
                ForceNavigationRestart: false,
                NudgeApplied: false,
                NudgeAttempt: treasureRouteStuckOffsetAttempt,
                CandidateFailed: false);
        }

        var maxNudgeAttempts = EffectiveTreasureDungeonRole == ADS.Models.TreasureDungeonRole.Follower && frontierPoint.IsTreasurePassageCandidate
            ? maxFollowerPassageNudgeAttempts
            : 2;
        if (treasureRouteStuckOffsetAttempt >= maxNudgeAttempts)
        {
            if (EffectiveTreasureDungeonRole == ADS.Models.TreasureDungeonRole.Follower && frontierPoint.IsTreasurePassageCandidate)
            {
                return new TreasureRouteNavigationDecision(
                    originalDestination,
                    ForceNavigationRestart: false,
                    NudgeApplied: false,
                    NudgeAttempt: treasureRouteStuckOffsetAttempt,
                    CandidateFailed: true);
            }

            treasureRouteStuckOffsetAttempt = 3;
            treasureRouteStuckBaselinePosition = playerPosition;
            treasureRouteStuckLastProgressUtc = now;
            return new TreasureRouteNavigationDecision(originalDestination, ForceNavigationRestart: false, NudgeApplied: false, NudgeAttempt: 0, CandidateFailed: false);
        }

        var nextAttempt = treasureRouteStuckOffsetAttempt + 1;
        return new TreasureRouteNavigationDecision(
            BuildTreasureRouteNavigationDestination(originalDestination, nextAttempt),
            ForceNavigationRestart: true,
            NudgeApplied: true,
            NudgeAttempt: nextAttempt,
            CandidateFailed: false);
    }

    private static bool IsAquapolisRouteWiggleTarget(DutyContextSnapshot context, DungeonFrontierPoint frontierPoint)
        => IsAquapolisRoutePassageTarget(context, frontierPoint)
           && !IsAquapolisRouteWiggleHoldActive(context);

    private static bool IsAquapolisRoutePassageTarget(DutyContextSnapshot context, DungeonFrontierPoint frontierPoint)
        => context.TerritoryTypeId == AquapolisTerritoryTypeId
           && frontierPoint.IsTreasurePassageCandidate
           && frontierPoint.TreasureRoomIndex is >= 2 and <= 7;

    private static bool IsAquapolisRouteWiggleHoldActive(DutyContextSnapshot context)
        => context.BetweenAreas
           || context.BetweenAreas51
           || context.IsCutscene;

    private TreasureRouteNavigationDecision ResolveAquapolisRouteWiggleNavigationDecision(
        DungeonFrontierPoint frontierPoint,
        Vector3 playerPosition,
        Vector3 originalDestination)
    {
        var now = TimerUtcNow;
        if (!string.Equals(aquapolisRouteWiggleTargetKey, frontierPoint.Key, StringComparison.Ordinal)
            || !aquapolisRouteWiggleBaselinePosition.HasValue)
        {
            StartAquapolisRouteWiggleTracking(frontierPoint, playerPosition, now, resetNextSide: true);
            return new TreasureRouteNavigationDecision(originalDestination, ForceNavigationRestart: false, NudgeApplied: false, NudgeAttempt: 0, CandidateFailed: false);
        }

        if (now < aquapolisRouteWiggleUntilUtc)
        {
            return new TreasureRouteNavigationDecision(
                aquapolisRouteWiggleDestination,
                ForceNavigationRestart: false,
                NudgeApplied: true,
                NudgeAttempt: aquapolisRouteWiggleAttempt,
                CandidateFailed: false);
        }

        if (aquapolisRouteWiggleUntilUtc != DateTime.MinValue)
        {
            ResumeAquapolisRouteWiggleTrackingAfterSideStep(frontierPoint, playerPosition, now);
            return new TreasureRouteNavigationDecision(
                originalDestination,
                ForceNavigationRestart: true,
                NudgeApplied: false,
                NudgeAttempt: aquapolisRouteWiggleAttempt,
                CandidateFailed: false);
        }

        if (GetHorizontalDistance(aquapolisRouteWiggleBaselinePosition.Value, playerPosition) >= TreasureRouteStuckProgressDistance)
        {
            StartAquapolisRouteWiggleTracking(frontierPoint, playerPosition, now, resetNextSide: true);
            return new TreasureRouteNavigationDecision(originalDestination, ForceNavigationRestart: false, NudgeApplied: false, NudgeAttempt: 0, CandidateFailed: false);
        }

        if (now - aquapolisRouteWiggleLastProgressUtc < TreasureRouteStuckTimeout)
            return new TreasureRouteNavigationDecision(originalDestination, ForceNavigationRestart: false, NudgeApplied: false, NudgeAttempt: aquapolisRouteWiggleAttempt, CandidateFailed: false);

        aquapolisRouteWiggleAttempt = aquapolisRouteWiggleAttempt >= 2 ? 1 : aquapolisRouteWiggleAttempt + 1;
        aquapolisRouteWiggleDestination = BuildAquapolisRouteWiggleDestination(frontierPoint.Position, playerPosition, aquapolisRouteWiggleAttempt);
        aquapolisRouteWiggleUntilUtc = now + AquapolisRouteWiggleHoldDuration;
        log?.Information(
            $"[ADS] Aquapolis passage recovery side-step {FormatAquapolisRouteWiggleSide(aquapolisRouteWiggleAttempt)} started for {frontierPoint.Name}; XZ movement stayed under {TreasureRouteStuckProgressDistance:0.0}y for {TreasureRouteStuckTimeout.TotalSeconds:0}s. Destination {FormatVector(aquapolisRouteWiggleDestination)}.");

        return new TreasureRouteNavigationDecision(
            aquapolisRouteWiggleDestination,
            ForceNavigationRestart: true,
            NudgeApplied: true,
            NudgeAttempt: aquapolisRouteWiggleAttempt,
            CandidateFailed: false);
    }

    private void StartTreasureRouteStuckTracking(DungeonFrontierPoint frontierPoint, Vector3 playerPosition, DateTime now)
    {
        treasureRouteStuckTargetKey = frontierPoint.Key;
        treasureRouteStuckBaselinePosition = playerPosition;
        treasureRouteStuckLastProgressUtc = now;
        treasureRouteStuckOffsetAttempt = 0;
    }

    private void CommitTreasureRouteStuckNudge(DungeonFrontierPoint frontierPoint, Vector3 playerPosition, int offsetAttempt)
    {
        treasureRouteStuckTargetKey = frontierPoint.Key;
        treasureRouteStuckBaselinePosition = playerPosition;
        treasureRouteStuckLastProgressUtc = TimerUtcNow;
        treasureRouteStuckOffsetAttempt = offsetAttempt;
    }

    private void ResetTreasureRouteStuckTracking()
    {
        ResetStandardTreasureRouteStuckTracking();
        ResetAquapolisRouteWiggleTracking();
    }

    private void ResetStandardTreasureRouteStuckTracking()
    {
        treasureRouteStuckTargetKey = null;
        treasureRouteStuckBaselinePosition = null;
        treasureRouteStuckLastProgressUtc = DateTime.MinValue;
        treasureRouteStuckOffsetAttempt = 0;
    }

    private void StartAquapolisRouteWiggleTracking(
        DungeonFrontierPoint frontierPoint,
        Vector3 playerPosition,
        DateTime now,
        bool resetNextSide)
    {
        aquapolisRouteWiggleTargetKey = frontierPoint.Key;
        aquapolisRouteWiggleBaselinePosition = playerPosition;
        aquapolisRouteWiggleLastProgressUtc = now;
        aquapolisRouteWiggleUntilUtc = DateTime.MinValue;
        aquapolisRouteWiggleDestination = Vector3.Zero;
        if (resetNextSide)
            aquapolisRouteWiggleAttempt = 0;
    }

    private void ResumeAquapolisRouteWiggleTrackingAfterSideStep(
        DungeonFrontierPoint frontierPoint,
        Vector3 playerPosition,
        DateTime now)
    {
        aquapolisRouteWiggleTargetKey = frontierPoint.Key;
        aquapolisRouteWiggleBaselinePosition = playerPosition;
        aquapolisRouteWiggleLastProgressUtc = now;
        aquapolisRouteWiggleUntilUtc = DateTime.MinValue;
        aquapolisRouteWiggleDestination = Vector3.Zero;
    }

    private void ResetAquapolisRouteWiggleTracking()
    {
        aquapolisRouteWiggleTargetKey = null;
        aquapolisRouteWiggleBaselinePosition = null;
        aquapolisRouteWiggleLastProgressUtc = DateTime.MinValue;
        aquapolisRouteWiggleAttempt = 0;
        aquapolisRouteWiggleUntilUtc = DateTime.MinValue;
        aquapolisRouteWiggleDestination = Vector3.Zero;
    }

    private void PauseTreasureFollowerDoorFollowThrough()
    {
        if (HasPendingTreasureFollowerDoorFollowThrough())
            ResetTreasureRouteStuckTracking();
    }

    private void ClearTreasureFollowerDoorFollowThrough(bool resetStuckTracking, bool clearCandidateHold = true)
    {
        treasureFollowerDoorFollowThroughCandidateKey = null;
        treasureFollowerDoorFollowThroughCandidatePoint = null;
        treasureFollowerDoorFollowThroughPoint = null;
        treasureFollowerDoorFollowThroughTransitObserved = false;
        treasureFollowerDoorFollowThroughReached = false;
        treasureFollowerDoorFollowThroughReachedUtc = DateTime.MinValue;
        lastTreasureFollowerDoorFollowThroughRetargetLogKey = string.Empty;
        if (clearCandidateHold)
            dungeonFrontierService.ClearTreasureFollowerCandidateHold("treasure follower door follow-through cleared");

        if (resetStuckTracking)
            ResetTreasureRouteStuckTracking();
    }

    private bool TryRetireManualDestinationForNoProgress(
        DungeonFrontierPoint frontierPoint,
        Vector3 playerPosition,
        bool isXyzDestination,
        float targetHorizontalDistance,
        float targetDistance,
        float targetVerticalDelta,
        string prefix)
    {
        var now = TimerUtcNow;
        currentManualDestinationTarget = frontierPoint.Name;
        currentManualDestinationDistance = isXyzDestination
            ? targetDistance
            : targetHorizontalDistance;
        manualDestinationNavigationTargetId = BuildFrontierTargetId(frontierPoint);

        if (frontierPoint.IsForceMarchManualDestination)
            return false;

        if (!string.Equals(manualDestinationNoProgressTargetKey, frontierPoint.Key, StringComparison.Ordinal)
            || !manualDestinationNoProgressBaselinePosition.HasValue)
        {
            StartManualDestinationNoProgressTracking(frontierPoint, playerPosition, now);
            return false;
        }

        var playerMovement = Vector3.Distance(playerPosition, manualDestinationNoProgressBaselinePosition.Value);
        if (playerMovement >= ManualDestinationNoProgressDistance)
        {
            StartManualDestinationNoProgressTracking(frontierPoint, playerPosition, now);
            return false;
        }

        var noProgressAge = now - manualDestinationLastProgressUtc;
        if (noProgressAge < ManualDestinationNoProgressTimeout)
            return false;

        var destinationLabel = isXyzDestination ? "XYZ destination" : "map XZ destination";
        var detail =
            $"because player movement stayed under {ManualDestinationNoProgressDistance:0.0}y for {ManualDestinationNoProgressTimeout.TotalSeconds:0}s while navigating to {destinationLabel}; player {FormatVector(playerPosition)}, target {FormatVector(frontierPoint.Position)}, 3D {targetDistance:0.0}y, XZ {targetHorizontalDistance:0.0}y, Y {targetVerticalDelta:0.0}.";
        StopMovementAssists();
        dungeonFrontierService.RetireManualDestination(frontierPoint, "ManualDestinationNoProgress", detail);
        ClearCommittedForceMarchManualDestinationIfMatches(frontierPoint);
        ResetManualDestinationNoProgressTracking(clearStatus: true);
        SetPhase(
            GetFrontierHintPhase(frontierPoint.IsManualMapXzDestination, frontierPoint.IsManualXyzDestination),
            $"{prefix} Ghosted stuck manual {destinationLabel} {frontierPoint.Name} after {noProgressAge.TotalSeconds:0.0}s without player movement; ADS will replan.");
        return true;
    }

    private void StartManualDestinationNoProgressTracking(DungeonFrontierPoint frontierPoint, Vector3 playerPosition, DateTime now)
    {
        manualDestinationNoProgressTargetKey = frontierPoint.Key;
        manualDestinationNoProgressBaselinePosition = playerPosition;
        manualDestinationLastProgressUtc = now;
    }

    private void ResetManualDestinationNoProgressTracking(bool clearStatus)
    {
        manualDestinationNoProgressTargetKey = null;
        manualDestinationNavigationTargetId = null;
        manualDestinationNoProgressBaselinePosition = null;
        manualDestinationLastProgressUtc = DateTime.MinValue;
        if (!clearStatus)
            return;

        currentManualDestinationTarget = string.Empty;
        currentManualDestinationDistance = null;
    }

    private static Vector3 BuildTreasureRouteNavigationDestination(Vector3 originalDestination, int offsetAttempt)
        => offsetAttempt switch
        {
            1 => new Vector3(originalDestination.X + TreasureRouteStuckNudgeXOffset, originalDestination.Y, originalDestination.Z),
            2 => new Vector3(originalDestination.X - TreasureRouteStuckNudgeXOffset, originalDestination.Y, originalDestination.Z),
            _ => originalDestination,
        };

    private static Vector3 BuildAquapolisRouteWiggleDestination(Vector3 targetPosition, Vector3 playerPosition, int attempt)
    {
        var flatDelta = new Vector3(targetPosition.X - playerPosition.X, 0f, targetPosition.Z - playerPosition.Z);
        var flatDistance = flatDelta.Length();
        var forward = flatDistance <= float.Epsilon
            ? Vector3.UnitZ
            : Vector3.Normalize(flatDelta);
        var side = new Vector3(-forward.Z, 0f, forward.X);
        var sideSign = attempt % 2 == 1 ? 1f : -1f;

        return new Vector3(
            playerPosition.X + (side.X * AquapolisRouteWiggleSideOffset * sideSign),
            playerPosition.Y,
            playerPosition.Z + (side.Z * AquapolisRouteWiggleSideOffset * sideSign));
    }

    private static string FormatAquapolisRouteWiggleSide(int attempt)
        => attempt % 2 == 1 ? "left" : "right";

    private static DungeonFrontierPoint BuildTreasureFollowerDoorFollowThroughPoint(
        DungeonFrontierPoint candidate,
        Vector3 playerPosition)
        => new()
        {
            Key = $"treasure-follower-door-follow-through:{candidate.Key}",
            Name = $"{candidate.Name} follow-through",
            Position = candidate.TreasureClearThroughPosition
                ?? BuildTreasureDoorFollowThroughPosition(playerPosition, candidate.Position),
            LevelRowId = candidate.LevelRowId,
            MapId = candidate.MapId,
            Priority = candidate.Priority,
            ManualDestinationKind = ManualDestinationKind.None,
            ArrivalRadiusXz = TreasureDoorFollowThroughArrivalRange,
            TreasureRouteIndex = candidate.TreasureRouteIndex,
            TreasureRoomIndex = candidate.TreasureRoomIndex,
            TreasurePassageGroup = candidate.TreasurePassageGroup,
            TreasureClearThroughPosition = candidate.TreasureClearThroughPosition,
        };

    private bool TryAdvancePraetoriumOnFootForceMarchHandoff(
        DutyContextSnapshot context,
        DungeonFrontierPoint frontierPoint,
        string prefix,
        Vector3 playerPosition)
    {
        //if (context.Mounted || context.TerritoryTypeId != PraetoriumTerritoryTypeId) //because AI was too stupid to understand
        if (context.Mounted)
            return false;

        var nextForceMarchDestination = dungeonFrontierService.FindNextForceMarchManualDestinationAfter(context, playerPosition, frontierPoint);
        if (nextForceMarchDestination is null)
            return false;

        RefreshCommittedForceMarchManualDestination(
            nextForceMarchDestination,
            $"the prior authored Praetorium waypoint {frontierPoint.Name} completed and the next authored waypoint is a force-march handoff");
        TryAdvanceFrontierPoint(
            context,
            nextForceMarchDestination,
            nextForceMarchDestination.IsManualMapXzDestination,
            nextForceMarchDestination.IsManualXyzDestination,
            $"{prefix} Continuing directly into the next authored Praetorium force-march handoff.");
        return true;
    }

    private void TryAdvanceInteractableObjective(DutyContextSnapshot context, ObservedInteractable observedInteractable, string prefix)
    {
        var isTreasureCoffer = IsTreasureCofferWork(context, observedInteractable);
        interactionAttemptIsTreasureCoffer = isTreasureCoffer;
        if (isTreasureCoffer && !AreTreasureCoffersEnabled(context))
        {
            CancelDisabledTreasureCofferWork(context);
            return;
        }
        // Check native action/dialog truth before out-of-range retry navigation.
        if (IsNativeInteractionActive(context))
        {
            StopMovementAssists();
            SetPhase(ExecutionPhase.AttemptingInteractableObjective,
                $"{prefix} Interaction is already active; ADS is retaining {observedInteractable.Name} and will not send another direct interact until it finishes.");
            return;
        }
        var gameObject = ResolveGameObject(observedInteractable);
        if (gameObject is null)
        {
            StopMovementAssists();
            SetPhase(ExecutionPhase.ReadyForInteractableObjective, $"{prefix} Interactable objective is selected, but no live game object was resolved yet: {observedInteractable.Name}");
            return;
        }

        var player = objectTable.LocalPlayer;
        var playerPosition = player?.Position;
        var targetHorizontalDistance = playerPosition.HasValue
            ? GetHorizontalDistance(gameObject.Position, playerPosition.Value)
            : float.MaxValue;
        var targetDistance = playerPosition.HasValue
            ? Vector3.Distance(gameObject.Position, playerPosition.Value)
            : float.MaxValue;
        var targetVerticalDelta = playerPosition.HasValue
            ? MathF.Abs(gameObject.Position.Y - playerPosition.Value.Y)
            : float.MaxValue;

        if (!playerPosition.HasValue)
        {
            StopMovementAssists();
            SetPhase(ExecutionPhase.ReadyForInteractableObjective, $"{prefix} Local player position was unavailable while resolving {observedInteractable.Name}.");
            return;
        }

        var now = TimerUtcNow;
        if (TryHoldTreasureCofferLockedRetry(context, observedInteractable, prefix, now))
            return;

        StageSatisfiedManualDestinationForLiveProgression(context, observedInteractable, playerPosition.Value);

        var effectiveRule = objectPriorityRuleService.GetEffectiveRule(
            context,
            observedInteractable,
            targetDistance,
            targetVerticalDelta);
        var waitBeforeInteractSeconds = effectiveRule?.WaitAtDestinationSeconds ?? 0f;
        var waitAfterInteractSeconds = effectiveRule?.WaitAfterInteractSeconds ?? 0f;
        var interactionCoordinates = observedInteractable.Classification is InteractableClass.Required or InteractableClass.Expendable
            ? effectiveRule?.WorldCoordinates
            : null;
        var hasInteractionPosition = !string.IsNullOrWhiteSpace(interactionCoordinates);
        if (hasInteractionPosition)
        {
            if (!ObjectPriorityRuleService.TryParseWorldCoordinates(interactionCoordinates!, out var interactionPosition))
            {
                StopMovementAssists();
                SetPhase(ExecutionPhase.ReadyForInteractableObjective,
                    $"{prefix} {observedInteractable.Name} has an invalid interaction position. Enter a world X,Y,Z point in Coords.");
                return;
            }

            if (Vector3.DistanceSquared(playerPosition.Value, interactionPosition) > PreferredInteractArrivalRange * PreferredInteractArrivalRange)
            {
                ResetInteractArrivalWait();
                TryBeginNavigation(gameObject.GameObjectId, interactionPosition, context: context);
                SetPhase(ExecutionPhase.NavigatingToInteractableObjective,
                    $"{prefix} Moving to the configured interaction position for {observedInteractable.Name}.");
                return;
            }
        }

        if (TrySkipStuckTreasureCoffer(observedInteractable, targetHorizontalDistance, prefix))
            return;

        var preferredApproachPoint = BuildPreferredInteractApproachPoint(playerPosition.Value, gameObject.Position);
        var interactionReach = GetInteractionReach(targetDistance, player!.HitboxRadius, gameObject.HitboxRadius);
        var interactionPolicy = GetInteractionAttemptPolicy(IsCloseInteractRecoveryArmedFor(observedInteractable));
        var usingCloseRangeInteractFallback = interactionPolicy.AllowCloseXzFallback
            && interactionReach > interactionPolicy.AttemptRange
            && ShouldUseCloseRangeInteractFallback(observedInteractable, targetHorizontalDistance, targetVerticalDelta);
        if (interactionReach > interactionPolicy.AttemptRange && !usingCloseRangeInteractFallback)
        {
            if (hasInteractionPosition)
            {
                StopMovementAssists();
                SetPhase(ExecutionPhase.ReadyForInteractableObjective,
                    $"{prefix} {observedInteractable.Name} is out of reach from its configured interaction position.");
                return;
            }

            TryBeginNavigation(gameObject.GameObjectId, preferredApproachPoint, isTreasureCoffer, context);
            if (isTreasureCoffer && !AreTreasureCoffersEnabled(context))
            {
                CancelDisabledTreasureCofferWork(context);
                return;
            }

            var phase = targetDistance > NavigationPhaseRange
                ? ExecutionPhase.NavigatingToInteractableObjective
                : ExecutionPhase.ApproachingInteractableObjective;
            var verb = phase == ExecutionPhase.NavigatingToInteractableObjective
                ? "Navigating toward"
                : "Close-navigating toward";
            SetPhase(
                phase,
                $"{prefix} {verb} {observedInteractable.Name} (XZ {targetHorizontalDistance:0.0}y, 3D {targetDistance:0.0}y, Y {targetVerticalDelta:0.0}) with a full XYZ stand-off target.");
            return;
        }

        var movementWasActive =
            navigationActive
            || mapFlagNavigationActive
            || movementTargetGameObjectId != 0;
        StopMovementAssists();
        if (TryHoldInteractArrivalWait(
                observedInteractable,
                waitBeforeInteractSeconds,
                movementWasActive,
                targetHorizontalDistance,
                targetDistance,
                targetVerticalDelta,
                prefix,
                now))
        {
            return;
        }

        if (context.IsInteractionOccupied)
        {
            StopMovementAssists();
            SetPhase(
                ExecutionPhase.AttemptingInteractableObjective,
                $"{prefix} Interaction is already active; ADS is retaining {observedInteractable.Name} and will not send another direct interact until it finishes.");
            return;
        }

        if (now < nextInteractAttemptUtc && lastInteractGameObjectId == observedInteractable.GameObjectId)
        {
            var cooldownReason = usingCloseRangeInteractFallback
                ? $"Holding close-XZ interact fallback on {observedInteractable.Name} after {CloseRangeInteractFallbackNoProgressTimeout.TotalSeconds:0}s with no XZ progress (XZ {targetHorizontalDistance:0.0}y, 3D {targetDistance:0.0}y, Y {targetVerticalDelta:0.0}); waiting for interact cooldown/result."
                : $"Waiting for interact cooldown/result on {observedInteractable.Name}.";
            SetPhase(ExecutionPhase.AttemptingInteractableObjective, $"{prefix} {cooldownReason}");
            return;
        }

        var cancellationGeneration = interactionCancellationGeneration;
        var vbmPaused = TryPauseInteractionVbm(context);
        if (isTreasureCoffer && !AreTreasureCoffersEnabled(context))
            CancelDisabledTreasureCofferWork(context);
        if (cancellationGeneration != interactionCancellationGeneration)
            return;
        if (!vbmPaused)
        {
            StopMovementAssists();
            lastInteractGameObjectId = observedInteractable.GameObjectId;
            nextInteractAttemptUtc = now + InteractAttemptCooldown;
            SetPhase(ExecutionPhase.AttemptingInteractableObjective,
                $"{prefix} VBM interaction pause could not be verified; direct interaction was not sent.");
            return;
        }
        var sentTreasureDoorLockonBeforeRetry = TrySendTreasureDoorLockonBeforeRetry(observedInteractable, gameObject);
        if (isTreasureCoffer && !AreTreasureCoffersEnabled(context))
            CancelDisabledTreasureCofferWork(context);
        if (cancellationGeneration != interactionCancellationGeneration)
            return;
        var interacted = TryInteractWithObject(context, gameObject, isTreasureCoffer);
        if (isTreasureCoffer && !AreTreasureCoffersEnabled(context))
            CancelDisabledTreasureCofferWork(context);
        if (cancellationGeneration != interactionCancellationGeneration)
            return;
        if (interacted)
        {
            interactionAttemptDispatched = true;
            interactionDispatchSettleUntilUtc = now + InteractAttemptCooldown;
            interactionAttemptDuty = (context.TerritoryTypeId, context.ContentFinderConditionId);
            interactionAttemptOwnerMode = CurrentMode;
            var isTreasureFollowerLoot = committedInteractableObjectiveKind == PlannerObjectiveKind.TreasureFollowerLoot
                && observedInteractable.Classification == InteractableClass.TreasureCoffer;
            var isTreasureFollowerLootFollowThrough = isTreasureFollowerLoot
                && IsTreasureFollowerLootSackName(observedInteractable.Name);
            var isTreasureFollowerOneShotContainer = isTreasureFollowerLoot
                && !isTreasureFollowerLootFollowThrough;
            if (observedInteractable.Classification == InteractableClass.TreasureCoffer
                && !isTreasureFollowerLoot)
            {
                if (IsTreasureCofferLockedRetryActive(observedInteractable))
                {
                    ArmTreasureCofferLockedRetry(observedInteractable.Key, now, "retry interact sent");
                    observationMemoryService.ClearTreasureCofferSuppression(observedInteractable.Key, "locked-tight retry interact");
                }
                else
                {
                    observationMemoryService.MarkTreasureInteractionSent(observedInteractable);
                }
            }
            else if (isTreasureFollowerOneShotContainer)
            {
                observationMemoryService.MarkTreasureFollowerContainerChecked(
                    observedInteractable,
                    "one-shot follower direct interact");
            }
            else
            {
                var isRequiredLikeInteractable = observedInteractable.Classification is InteractableClass.Required or InteractableClass.TreasureDoor;
                var previousPendingProgressionInteractable = pendingProgressionInteractable;
                var continuingRequiredFollowThrough = isRequiredLikeInteractable
                    && previousPendingProgressionInteractable is not null
                    && IsEquivalentProgressionInteractable(previousPendingProgressionInteractable, observedInteractable);
                pendingProgressionInteractable = observedInteractable;
                pendingTreasureFollowerLootFollowThrough = isTreasureFollowerLootFollowThrough;
                pendingProgressionInteractResultUntilUtc = isTreasureFollowerLootFollowThrough
                    ? now + InteractAttemptCooldown
                    : isRequiredLikeInteractable
                        ? now + RequiredInteractionRetryDelay
                        : now + ProgressionInteractResultSettleDelay;
                pendingProgressionInteractAfterWaitUntilUtc = waitAfterInteractSeconds > 0f
                    ? now + TimeSpan.FromSeconds(waitAfterInteractSeconds)
                    : DateTime.MinValue;
                if (pendingProgressionInteractAfterWaitUntilUtc > pendingProgressionInteractResultUntilUtc)
                    pendingProgressionInteractResultUntilUtc = pendingProgressionInteractAfterWaitUntilUtc;
                pendingRequiredInteractionAttemptsSent = isRequiredLikeInteractable
                    ? (continuingRequiredFollowThrough ? pendingRequiredInteractionAttemptsSent + 1 : 1)
                    : 0;
                pendingTreasureDoorTransitionPoint = observedInteractable.Classification == InteractableClass.TreasureDoor
                    ? BuildTreasureDoorFollowThroughPoint(context, observedInteractable, playerPosition.Value)
                    : null;
                if (isRequiredLikeInteractable)
                {
                    var retryIdentity = continuingRequiredFollowThrough && previousPendingProgressionInteractable is not null
                        ? DescribeProgressionInteractableReuse(previousPendingProgressionInteractable, observedInteractable)
                        : "new required follow-through window";
                    log?.Information(
                        $"[ADS] Required interact follow-through on {observedInteractable.Name} sent attempt {pendingRequiredInteractionAttemptsSent}/{RequiredInteractionAttemptLimit} using {retryIdentity}.");
                }
            }

            lastInteractGameObjectId = observedInteractable.GameObjectId;
            nextInteractAttemptUtc = now + InteractAttemptCooldown;
            var interactResult = isTreasureFollowerOneShotContainer
                ? $"Direct interact sent to treasure follower container {observedInteractable.Name}; ADS marked it checked until duty reset and will not retry this non-sack container."
                : isTreasureFollowerLootFollowThrough
                    ? $"Direct interact sent to treasure follower sack {observedInteractable.Name}; ADS will keep retrying until it disappears."
                : observedInteractable.Classification switch
                {
                    InteractableClass.Required => $"Direct interact sent to {observedInteractable.Name} (required attempt {pendingRequiredInteractionAttemptsSent}/{RequiredInteractionAttemptLimit}).",
                    InteractableClass.TreasureDoor => $"Direct interact sent to treasure door {observedInteractable.Name} (attempt {pendingRequiredInteractionAttemptsSent}/{RequiredInteractionAttemptLimit}).",
                    InteractableClass.Expendable => $"Direct interact sent to {observedInteractable.Name}; ADS will keep retrying this expendable until it disappears.",
                    _ => $"Direct interact sent to {observedInteractable.Name}.",
                };
            if (usingCloseRangeInteractFallback)
            {
                interactResult = $"{interactResult} Close-XZ fallback engaged after {CloseRangeInteractFallbackNoProgressTimeout.TotalSeconds:0}s with no XZ progress (XZ {targetHorizontalDistance:0.0}y, 3D {targetDistance:0.0}y, Y {targetVerticalDelta:0.0}).";
            }
            if (sentTreasureDoorLockonBeforeRetry)
            {
                interactResult = $"{interactResult} Sent {TreasureDoorLockonCommand} before retry after view-obstruction chat.";
            }

            SetPhase(ExecutionPhase.AttemptingInteractableObjective, $"{prefix} {interactResult}");
            if (isTreasureFollowerOneShotContainer)
                ClearInteractableCommitment();

            return;
        }

        ReleaseInteractionVbmPause(context, allowRestore: true);
        if (isTreasureCoffer && !AreTreasureCoffersEnabled(context))
            CancelDisabledTreasureCofferWork(context);
        if (committedInteractableKey is null)
            interactionAttemptIsTreasureCoffer = false;
        if (cancellationGeneration != interactionCancellationGeneration)
            return;
        nextInteractAttemptUtc = now + InteractAttemptCooldown;
        if (hasInteractionPosition)
            lastInteractGameObjectId = observedInteractable.GameObjectId;
        else if (targetDistance > PreferredInteractArrivalRange)
        {
            if (usingCloseRangeInteractFallback)
            {
                SetPhase(
                    ExecutionPhase.AttemptingInteractableObjective,
                    $"{prefix} Direct interact did not land for {observedInteractable.Name}; holding close-XZ interact fallback and retrying from XZ {targetHorizontalDistance:0.0}y (3D {targetDistance:0.0}y, Y {targetVerticalDelta:0.0}).");
                return;
            }

            TryBeginNavigation(gameObject.GameObjectId, preferredApproachPoint, isTreasureCoffer, context);
            if (isTreasureCoffer && !AreTreasureCoffersEnabled(context))
            {
                CancelDisabledTreasureCofferWork(context);
                return;
            }
            SetPhase(
                ExecutionPhase.ApproachingInteractableObjective,
                $"{prefix} Direct interact did not land for {observedInteractable.Name} at XZ {targetHorizontalDistance:0.0}y (3D {targetDistance:0.0}y, Y {targetVerticalDelta:0.0}); continuing close-nav toward the full XYZ stand-off target.");
            return;
        }

        SetPhase(ExecutionPhase.ReadyForInteractableObjective, $"{prefix} Direct interact attempt failed for {observedInteractable.Name}; waiting to retry.");
    }

    private void StageSatisfiedManualDestinationForLiveProgression(
        DutyContextSnapshot context,
        ObservedInteractable observedInteractable,
        Vector3 playerPosition)
    {
        pendingSatisfiedManualDestination = null;
        pendingSatisfiedManualInteractableKey = null;

        if (observedInteractable.Classification is not (InteractableClass.Required or InteractableClass.CombatFriendly or InteractableClass.Expendable))
            return;

        var frontierPoint = dungeonFrontierService.FindNearbyUnvisitedManualDestination(
            context,
            playerPosition,
            observedInteractable.Position,
            ManualDestinationSatisfiedByProgressionRadius,
            requirePlayerNear: true);
        if (frontierPoint is null)
            return;

        if (frontierPoint.IsForceMarchManualDestination)
            return;

        pendingSatisfiedManualDestination = frontierPoint;
        pendingSatisfiedManualInteractableKey = observedInteractable.Key;
    }

    private void TryRetirePendingSatisfiedManualDestination(ObservedInteractable observedInteractable, Vector3? playerPosition)
    {
        var frontierPoint = pendingSatisfiedManualDestination;
        var interactableKey = pendingSatisfiedManualInteractableKey;
        pendingSatisfiedManualDestination = null;
        pendingSatisfiedManualInteractableKey = null;

        if (frontierPoint is null
            || !string.Equals(interactableKey, observedInteractable.Key, StringComparison.Ordinal))
        {
            return;
        }

        var interactableDistanceFromManual = frontierPoint.IsManualXyzDestination
            ? Vector3.Distance(frontierPoint.Position, observedInteractable.Position)
            : GetHorizontalDistance(frontierPoint.Position, observedInteractable.Position);
        var distanceLabel = frontierPoint.IsManualXyzDestination ? "3D" : "XZ";
        var detail = playerPosition.HasValue
            ? frontierPoint.IsManualXyzDestination
                ? $"after staging into nearby live progression interactable {observedInteractable.Name} ({distanceLabel} player {Vector3.Distance(frontierPoint.Position, playerPosition.Value):0.0}y, {distanceLabel} interactable {interactableDistanceFromManual:0.0}y)"
                : $"after staging into nearby live progression interactable {observedInteractable.Name} ({distanceLabel} player {GetHorizontalDistance(frontierPoint.Position, playerPosition.Value):0.0}y, {distanceLabel} interactable {interactableDistanceFromManual:0.0}y)"
            : $"after staging into nearby live progression interactable {observedInteractable.Name} ({distanceLabel} interactable {interactableDistanceFromManual:0.0}y)";
        dungeonFrontierService.RetireManualDestination(frontierPoint, "SatisfiedByLiveProgression", detail);
    }

    private void CommitInteractable(ObservedInteractable interactable, PlannerObjectiveKind objectiveKind)
    {
        if (committedInteractableKey == interactable.Key && committedInteractableObjectiveKind == objectiveKind)
            return;

        if (!string.IsNullOrWhiteSpace(treasureDoorLockonBeforeRetryKey)
            && (objectiveKind != PlannerObjectiveKind.TreasureDoor
                || !string.Equals(treasureDoorLockonBeforeRetryKey, interactable.Key, StringComparison.Ordinal)))
        {
            ResetTreasureDoorLockonBeforeRetry();
        }

        var switchingTreasureCofferIdentity = objectiveKind != PlannerObjectiveKind.TreasureCoffer || committedInteractableKey != interactable.Key;
        if (switchingTreasureCofferIdentity)
        {
            ResetTreasureCofferLockedRetry();
            ResetTreasureCofferRouteTracking();
        }

        if (committedInteractableKey != interactable.Key || committedInteractableObjectiveKind != objectiveKind)
            ResetCloseRangeInteractFallbackTracking();

        committedInteractableKey = interactable.Key;
        committedInteractableMapId = interactable.MapId;
        committedInteractableObjectiveKind = objectiveKind;
        lastInteractGameObjectId = 0;
        nextInteractAttemptUtc = DateTime.MinValue;
    }

    private static bool IsStickyInteractableCommitment(PlannerObjectiveKind objectiveKind, ObservedInteractable interactable)
        => objectiveKind == PlannerObjectiveKind.TreasureCoffer
           || (objectiveKind == PlannerObjectiveKind.TreasureFollowerLoot
               && IsTreasureFollowerLootSackName(interactable.Name));

    private static bool IsTreasureFollowerLootSackName(string name)
        => name.Trim().Contains("sack", StringComparison.OrdinalIgnoreCase);

    private bool TryAdvanceCommittedTreasureCofferLockedRetry(
        DutyContextSnapshot context,
        ObservedInteractable interactable,
        string prefix)
    {
        if (!IsTreasureCofferLockedRetryActive(interactable))
            return false;

        var now = TimerUtcNow;
        if (TryHoldTreasureCofferLockedRetry(context, interactable, prefix, now))
            return true;

        TryAdvanceInteractableObjective(
            context,
            interactable,
            $"{prefix} Retrying locked treasure coffer after {TreasureCofferLockedRetryDelay.TotalSeconds:0}s.");
        return true;
    }

    private bool TryHoldTreasureCofferLockedRetry(
        DutyContextSnapshot context,
        ObservedInteractable interactable,
        string prefix,
        DateTime now)
    {
        if (committedInteractableObjectiveKind == PlannerObjectiveKind.TreasureFollowerLoot)
            return false;

        if (!IsTreasureCofferLockedRetryActive(interactable))
            return false;

        observationMemoryService.ClearTreasureCofferSuppression(interactable.Key, "locked-tight retry hold");

        if (context.InCombat)
        {
            StopMovementAssists();
            SetPhase(
                ExecutionPhase.CombatHold,
                $"{prefix} Treasure coffer {interactable.Name} is locked tight; ADS is holding this coffer until combat clears.");
            return true;
        }

        if (now < treasureCofferLockedNextRetryUtc)
        {
            StopMovementAssists();
            SetPhase(
                ExecutionPhase.AttemptingInteractableObjective,
                $"{prefix} Treasure coffer {interactable.Name} is locked tight; retry in {(treasureCofferLockedNextRetryUtc - now).TotalSeconds:0.0}s.");
            return true;
        }

        return false;
    }

    private void ArmTreasureCofferLockedRetry(string interactableKey, DateTime now, string reason)
    {
        treasureCofferLockedRetryKey = interactableKey;
        treasureCofferLockedNextRetryUtc = now + TreasureCofferLockedRetryDelay;
        log?.Information($"[ADS] Treasure coffer {interactableKey} reported locked tight; retry armed for {TreasureCofferLockedRetryDelay.TotalSeconds:0}s after {reason}.");
    }

    private bool IsTreasureCofferLockedRetryActive(ObservedInteractable interactable)
        => interactable.Classification == InteractableClass.TreasureCoffer
           && IsTreasureCofferLockedRetryActive(interactable.Key);

    private bool IsTreasureCofferLockedRetryActive(string interactableKey)
        => !string.IsNullOrWhiteSpace(treasureCofferLockedRetryKey)
           && string.Equals(treasureCofferLockedRetryKey, interactableKey, StringComparison.Ordinal);

    private void ResetTreasureCofferLockedRetry()
    {
        treasureCofferLockedRetryKey = null;
        treasureCofferLockedNextRetryUtc = DateTime.MinValue;
    }

    private static bool IsInteractablePlannerObjective(PlannerObjectiveKind objectiveKind)
        => objectiveKind is PlannerObjectiveKind.RequiredInteractable
            or PlannerObjectiveKind.CombatFriendlyInteractable
            or PlannerObjectiveKind.ExpendableInteractable
            or PlannerObjectiveKind.OptionalInteractable
            or PlannerObjectiveKind.TreasureDoor
            or PlannerObjectiveKind.TreasureCoffer
            or PlannerObjectiveKind.TreasureFollowerLoot;

    private bool ShouldSwitchToPlannerInteractable(
        DutyContextSnapshot context,
        ObservedInteractable currentInteractable,
        PlannerObjectiveKind currentObjectiveKind,
        ObservedInteractable plannerInteractable,
        PlannerObjectiveKind plannerObjectiveKind,
        out string reason)
    {
        reason = string.Empty;
        var playerPosition = objectTable.LocalPlayer?.Position;
        var currentDistance = playerPosition.HasValue
            ? Vector3.Distance(playerPosition.Value, currentInteractable.Position)
            : (float?)null;
        var currentVerticalDelta = playerPosition.HasValue
            ? MathF.Abs(currentInteractable.Position.Y - playerPosition.Value.Y)
            : (float?)null;
        var plannerDistance = playerPosition.HasValue
            ? Vector3.Distance(playerPosition.Value, plannerInteractable.Position)
            : (float?)null;
        var plannerVerticalDelta = playerPosition.HasValue
            ? MathF.Abs(plannerInteractable.Position.Y - playerPosition.Value.Y)
            : (float?)null;
        var currentPriority = objectPriorityRuleService.GetEffectivePriority(context, currentInteractable, currentDistance, currentVerticalDelta);
        var plannerPriority = objectPriorityRuleService.GetEffectivePriority(context, plannerInteractable, plannerDistance, plannerVerticalDelta);

        if (currentObjectiveKind == PlannerObjectiveKind.TreasureDoor
            && pendingProgressionInteractable is { Classification: InteractableClass.TreasureDoor }
            && pendingTreasureDoorTransitionPoint is not null)
        {
            if (ShouldSwitchFromStaleTreasureDoorFollowThrough(
                    plannerInteractable,
                    plannerObjectiveKind,
                    playerPosition,
                    out var staleReason))
            {
                reason = $"Switching from stale treasure door follow-through on {currentInteractable.Name} to same-floor planner target {plannerInteractable.Name}. {staleReason}";
                return true;
            }

            reason = $"Holding committed treasure door follow-through on {currentInteractable.Name}; ADS will not switch to {plannerInteractable.Name} until the opened-door follow-through resolves.";
            return false;
        }

        if (plannerPriority < currentPriority)
        {
            reason = $"Switching from stale {currentInteractable.Classification} target {currentInteractable.Name} to higher-priority planner target {plannerInteractable.Name} ({plannerPriority} < {currentPriority}).";
            return true;
        }

        if (currentObjectiveKind == PlannerObjectiveKind.ExpendableInteractable
            && plannerObjectiveKind != PlannerObjectiveKind.ExpendableInteractable
            && plannerPriority <= currentPriority)
        {
            reason = $"Breaking stale expendable follow-through on {currentInteractable.Name} so ADS can switch to planner target {plannerInteractable.Name} ({plannerPriority} <= {currentPriority}).";
            return true;
        }

        return false;
    }

    private bool ShouldSwitchFromStaleTreasureDoorFollowThrough(
        ObservedInteractable plannerInteractable,
        PlannerObjectiveKind plannerObjectiveKind,
        Vector3? playerPosition,
        out string reason)
    {
        reason = string.Empty;
        var transitionPoint = pendingTreasureDoorTransitionPoint;
        if (!playerPosition.HasValue || transitionPoint is null)
            return false;

        if (plannerObjectiveKind is not (PlannerObjectiveKind.TreasureDoor or PlannerObjectiveKind.TreasureCoffer)
            || plannerInteractable.Classification is not (InteractableClass.TreasureDoor or InteractableClass.TreasureCoffer))
        {
            return false;
        }

        var followThroughVerticalDelta = MathF.Abs(transitionPoint.Position.Y - playerPosition.Value.Y);
        var plannerVerticalDelta = MathF.Abs(plannerInteractable.Position.Y - playerPosition.Value.Y);
        if (followThroughVerticalDelta <= TreasureDoorFollowThroughStaleVerticalDelta
            || plannerVerticalDelta > TreasureDoorPlannerSameFloorVerticalDelta)
        {
            return false;
        }

        reason = $"Pending follow-through {transitionPoint.Name} at {FormatVector(transitionPoint.Position)} is Y {followThroughVerticalDelta:0.0}y from player {FormatVector(playerPosition.Value)}, while planner target is Y {plannerVerticalDelta:0.0}y from player.";
        return true;
    }

    private void PrepareInteractableSwitch(
        DutyContextSnapshot context,
        ObservedInteractable currentInteractable,
        PlannerObjectiveKind currentObjectiveKind,
        ObservedInteractable plannerInteractable,
        PlannerObjectiveKind plannerObjectiveKind,
        string switchReason)
    {
        if (currentObjectiveKind != PlannerObjectiveKind.TreasureDoor
            || currentInteractable.Classification != InteractableClass.TreasureDoor)
        {
            return;
        }

        if (!ShouldSwitchFromStaleTreasureDoorFollowThrough(
                plannerInteractable,
                plannerObjectiveKind,
                objectTable.LocalPlayer?.Position,
                out var staleReason))
        {
            return;
        }

        observationMemoryService.MarkProgressionInteractionSent(context, currentInteractable);
        TryRetirePendingSatisfiedManualDestination(currentInteractable, objectTable.LocalPlayer?.Position);
        log?.Information($"[ADS] Retired stale treasure door follow-through on {currentInteractable.Name} before planner switch. {staleReason} {switchReason}");
    }

    private static PlannerObjectiveKind GetObjectiveKindForInteractable(InteractableClass classification)
        => classification switch
        {
            InteractableClass.CombatFriendly => PlannerObjectiveKind.CombatFriendlyInteractable,
            InteractableClass.Expendable => PlannerObjectiveKind.ExpendableInteractable,
            InteractableClass.Optional => PlannerObjectiveKind.OptionalInteractable,
            InteractableClass.TreasureDoor => PlannerObjectiveKind.TreasureDoor,
            InteractableClass.TreasureCoffer => PlannerObjectiveKind.TreasureCoffer,
            _ => PlannerObjectiveKind.RequiredInteractable,
        };

    private bool ShouldBypassCombatHold(DutyContextSnapshot context, PlannerSnapshot planner, ObservationSnapshot observation)
    {
        if (IsPraetoriumMountedCombatContext(context))
            return true;

        if (committedForceMarchManualDestination is not null)
            return true;

        if (!context.InCombat)
        {
            ResetLivePartyDamageProgress();
            return false;
        }

        if (planner.Mode == PlannerMode.Progression
            && planner.ObjectiveKind == PlannerObjectiveKind.BossFightMonster)
        {
            return ResolveBossFightCombatGhost(planner, observation) is null;
        }

        if (planner.Mode == PlannerMode.Progression
            && planner.ObjectiveKind is PlannerObjectiveKind.CombatFriendlyInteractable
                or PlannerObjectiveKind.MapXzForceMarchDestination
                or PlannerObjectiveKind.XyzForceMarchDestination)
        {
            return true;
        }

        if (pendingProgressionInteractable?.Classification == InteractableClass.CombatFriendly)
            return true;

        return HasRecentLivePartyDamageProgression();
    }

    private static bool ShouldContinueCommittedManualDestination(PlannerSnapshot planner)
        => planner.ObjectiveKind is not (
            PlannerObjectiveKind.RequiredInteractable
            or PlannerObjectiveKind.CombatFriendlyInteractable
            or PlannerObjectiveKind.ExpendableInteractable
            or PlannerObjectiveKind.OptionalInteractable
            or PlannerObjectiveKind.TreasureDoor
            or PlannerObjectiveKind.TreasureCoffer
            or PlannerObjectiveKind.TreasureFollowerLoot
            or PlannerObjectiveKind.BossFightMonster
            or PlannerObjectiveKind.MapXzDestination
            or PlannerObjectiveKind.XyzDestination
            or PlannerObjectiveKind.MapXzForceMarchDestination
            or PlannerObjectiveKind.XyzForceMarchDestination);

    private ObservedInteractable? ResolveCommittedInteractable(DutyContextSnapshot context, ObservationSnapshot observation)
    {
        if (string.IsNullOrWhiteSpace(committedInteractableKey))
            return null;

        if (!MatchesCurrentMap(context, committedInteractableMapId))
        {
            ClearInteractableCommitment();
            return null;
        }

        var interactable = observation.LiveInteractables.FirstOrDefault(x =>
            x.Key == committedInteractableKey
            && MatchesCurrentMap(context, x.MapId));
        if (interactable is not null)
        {
            if (committedInteractableObjectiveKind == PlannerObjectiveKind.TreasureFollowerLoot
                && observationMemoryService.IsTreasureFollowerContainerChecked(interactable))
            {
                ClearInteractableCommitment();
                return null;
            }

            if (IsInteractableStillAllowedInContext(context, interactable))
                return interactable;

            ClearInteractableCommitment();
            return null;
        }

        ClearInteractableCommitment();
        return null;
    }

    private void ClearInteractableCommitment()
    {
        if (!interactionAttemptDispatched)
            interactionAttemptIsTreasureCoffer = false;
        ResetTreasureDoorLockonBeforeRetry();
        committedInteractableKey = null;
        committedInteractableMapId = 0;
        committedInteractableObjectiveKind = PlannerObjectiveKind.None;
        lastInteractGameObjectId = 0;
        nextInteractAttemptUtc = DateTime.MinValue;
        ResetTreasureCofferLockedRetry();
        ResetTreasureCofferRouteTracking();
        ResetCloseRangeInteractFallbackTracking();
        ClearPendingProgressionInteractResult();
        ResetInteractArrivalWait();
    }

    internal static float GetInteractionReach(float centerDistance, float playerHitboxRadius, float targetHitboxRadius)
        => MathF.Max(0f, centerDistance - playerHitboxRadius - targetHitboxRadius);

    internal static (float AttemptRange, bool AllowCloseXzFallback) GetInteractionAttemptPolicy(bool closeRecoveryArmed)
        => closeRecoveryArmed
            ? (CloseRecoveryInteractAttemptRange, false)
            : (DirectInteractAttemptRange, true);

    private bool IsCloseInteractRecoveryArmedFor(ObservedInteractable interactable)
        => pendingCloseRecoveryInteractable is not null
           && IsEquivalentProgressionInteractable(pendingCloseRecoveryInteractable, interactable);

    private void ArmCloseInteractRecovery(ObservedInteractable interactable)
    {
        if (IsCloseInteractRecoveryArmedFor(interactable))
            return;

        pendingCloseRecoveryInteractable = interactable;
        ResetCloseRangeInteractFallbackTracking();
    }

    private bool IsRetryCapablePendingInteractable(ObservedInteractable interactable)
        => interactable.Classification is InteractableClass.Required
               or InteractableClass.TreasureDoor
               or InteractableClass.Expendable
           || (pendingTreasureFollowerLootFollowThrough
               && interactable.Classification == InteractableClass.TreasureCoffer
               && IsTreasureFollowerLootSackName(interactable.Name));

    private bool TrySkipStuckTreasureCoffer(ObservedInteractable observedInteractable, float targetHorizontalDistance, string prefix)
    {
        if (observedInteractable.Classification != InteractableClass.TreasureCoffer)
            return false;

        if (committedInteractableObjectiveKind == PlannerObjectiveKind.TreasureFollowerLoot)
            return false;

        if (IsTreasureCofferLockedRetryActive(observedInteractable))
            return false;

        var now = TimerUtcNow;
        if (treasureCofferRouteKey != observedInteractable.Key)
        {
            treasureCofferRouteKey = observedInteractable.Key;
            treasureCofferRouteStartedUtc = now;
            treasureCofferLastProgressUtc = now;
            treasureCofferBestHorizontalDistance = targetHorizontalDistance;
            return false;
        }

        if (targetHorizontalDistance + TreasureCofferProgressMargin < treasureCofferBestHorizontalDistance)
        {
            treasureCofferBestHorizontalDistance = targetHorizontalDistance;
            treasureCofferLastProgressUtc = now;
            return false;
        }

        if (targetHorizontalDistance <= NavigationPhaseRange)
            return false;

        var noProgressTooLong = now - treasureCofferLastProgressUtc > TreasureCofferNoProgressTimeout;
        var routeTooLong = now - treasureCofferRouteStartedUtc > TreasureCofferMaxNavigationDuration;
        if (!noProgressTooLong && !routeTooLong)
            return false;

        var reason = routeTooLong
            ? $"route exceeded {TreasureCofferMaxNavigationDuration.TotalSeconds:0}s"
            : $"no XZ progress for {TreasureCofferNoProgressTimeout.TotalSeconds:0}s";
        var bestHorizontalDistance = treasureCofferBestHorizontalDistance;
        observationMemoryService.MarkTreasureCofferSkipped(observedInteractable, reason);
        ClearInteractableCommitment();
        StopMovementAssists();
        SetPhase(
            ExecutionPhase.ReadyForInteractableObjective,
            $"{prefix} Skipping optional treasure coffer after {reason}; best XZ was {bestHorizontalDistance:0.0}y and current XZ is {targetHorizontalDistance:0.0}y.");
        return true;
    }

    private void ResetTreasureCofferRouteTracking()
    {
        treasureCofferRouteKey = null;
        treasureCofferRouteStartedUtc = DateTime.MinValue;
        treasureCofferLastProgressUtc = DateTime.MinValue;
        treasureCofferBestHorizontalDistance = float.MaxValue;
    }

    private bool ShouldUseCloseRangeInteractFallback(ObservedInteractable observedInteractable, float targetHorizontalDistance, float targetVerticalDelta)
    {
        var now = TimerUtcNow;
        var retryIdentity = BuildInteractableRetryIdentity(observedInteractable);
        if (!string.Equals(closeRangeInteractFallbackKey, retryIdentity, StringComparison.Ordinal))
        {
            closeRangeInteractFallbackKey = retryIdentity;
            closeRangeInteractFallbackLastProgressUtc = now;
            closeRangeInteractFallbackBestHorizontalDistance = targetHorizontalDistance;
            return false;
        }

        if (targetHorizontalDistance > CloseRangeInteractFallbackHorizontalDistance
            || targetVerticalDelta > CloseRangeInteractFallbackVerticalCap)
        {
            closeRangeInteractFallbackLastProgressUtc = now;
            closeRangeInteractFallbackBestHorizontalDistance = targetHorizontalDistance;
            return false;
        }

        if (targetHorizontalDistance + CloseRangeInteractFallbackProgressMargin < closeRangeInteractFallbackBestHorizontalDistance)
        {
            closeRangeInteractFallbackBestHorizontalDistance = targetHorizontalDistance;
            closeRangeInteractFallbackLastProgressUtc = now;
            return false;
        }

        return now - closeRangeInteractFallbackLastProgressUtc >= CloseRangeInteractFallbackNoProgressTimeout;
    }

    private void ResetCloseRangeInteractFallbackTracking()
    {
        closeRangeInteractFallbackKey = null;
        closeRangeInteractFallbackLastProgressUtc = DateTime.MinValue;
        closeRangeInteractFallbackBestHorizontalDistance = float.MaxValue;
    }

    private bool IsEquivalentProgressionInteractable(ObservedInteractable left, ObservedInteractable right)
    {
        if (string.Equals(left.Key, right.Key, StringComparison.Ordinal))
            return true;

        if (left.GameObjectId != 0 && right.GameObjectId != 0 && left.GameObjectId == right.GameObjectId)
            return true;

        return (left.MapId == 0 || right.MapId == 0 || left.MapId == right.MapId)
               && left.ObjectKind == right.ObjectKind
               && left.DataId == right.DataId
               && left.Classification == right.Classification
               && string.Equals(left.Name, right.Name, StringComparison.OrdinalIgnoreCase)
               && GetHorizontalDistance(left.Position, right.Position) <= InteractableIdentityMatchRange;
    }

    private string DescribeProgressionInteractableReuse(ObservedInteractable previous, ObservedInteractable current)
    {
        if (string.Equals(previous.Key, current.Key, StringComparison.Ordinal))
            return "the same live interactable key";

        if (previous.GameObjectId != 0 && current.GameObjectId != 0 && previous.GameObjectId == current.GameObjectId)
            return "the same live object id";

        if (GetHorizontalDistance(previous.Position, current.Position) <= CloseRangeInteractFallbackHorizontalDistance)
            return "the same close-XZ retry pocket after live re-resolution";

        return "a newly resolved live interactable match";
    }

    private static string BuildInteractableRetryIdentity(ObservedInteractable interactable)
    {
        var positionBucket = BuildRetryIdentityPositionBucket(interactable.Position);
        return $"{interactable.MapId}:{interactable.ObjectKind}:{interactable.DataId}:{interactable.Classification}:{interactable.Name}:{positionBucket}";
    }

    private static string BuildRetryIdentityPositionBucket(Vector3 position)
        => $"{MathF.Round(position.X / InteractableRetryIdentityPositionBucketSize, 0):0},{MathF.Round(position.Y / InteractableRetryIdentityPositionBucketSize, 0):0},{MathF.Round(position.Z / InteractableRetryIdentityPositionBucketSize, 0):0}";

    private bool TrySendTreasureDoorLockonBeforeRetry(ObservedInteractable interactable, IGameObject gameObject)
    {
        if (interactable.Classification != InteractableClass.TreasureDoor
            || string.IsNullOrWhiteSpace(treasureDoorLockonBeforeRetryKey))
        {
            return false;
        }

        if (!string.Equals(treasureDoorLockonBeforeRetryKey, interactable.Key, StringComparison.Ordinal))
        {
            ResetTreasureDoorLockonBeforeRetry();
            return false;
        }

        ResetTreasureDoorLockonBeforeRetry();
        targetManager.Target = gameObject;
        var sent = GameInteractionHelper.TrySendChatCommand(commandManager, TreasureDoorLockonCommand, log);
        if (sent)
        {
            log?.Information($"[ADS] Sent {TreasureDoorLockonCommand} before retrying treasure door {interactable.Name} after view-obstruction chat.");
        }
        else
        {
            log?.Warning($"[ADS] Failed to send {TreasureDoorLockonCommand} before retrying treasure door {interactable.Name}; retrying interact normally.");
        }

        return sent;
    }

    private void ResetTreasureDoorLockonBeforeRetry()
    {
        treasureDoorLockonBeforeRetryKey = null;
    }

    private bool TryHoldPendingProgressionInteractResult(DutyContextSnapshot context, PlannerSnapshot planner, ObservationSnapshot observation, string prefix)
    {
        CancelDisabledTreasureCofferWork(context);
        if (pendingProgressionInteractable is null)
            return false;

        var pendingInteractable = pendingProgressionInteractable;
        if (!IsInteractableStillAllowedInContext(context, pendingInteractable))
        {
            log?.Information($"[ADS] Cleared interact follow-through for {pendingInteractable.Name} after the live map/rule context changed.");
            ClearInteractableCommitment();
            return false;
        }

        var pendingLiveInteractable = ResolvePendingProgressionInteractable(context, observation, pendingInteractable);
        if (pendingLiveInteractable is not null && !IsInteractableStillAllowedInContext(context, pendingLiveInteractable))
        {
            log?.Information($"[ADS] Cleared interact follow-through for {pendingLiveInteractable.Name} after the live map/rule context changed.");
            ClearInteractableCommitment();
            return false;
        }

        if (GameInteractionHelper.IsAddonVisible("SelectYesno"))
        {
            StopMovementAssistsForSelectYesno(planner);
            SetPhase(
                ExecutionPhase.AttemptingInteractableObjective,
                $"{prefix} {BuildSelectYesnoHoldStatus($"SelectYesno is visible during {pendingInteractable.Name} follow-through; ADS is holding movement while dialog automation resolves the prompt.")}");
            return true;
        }

        if (context.IsInteractionActionActive)
        {
            StopMovementAssists();
            SetPhase(
                ExecutionPhase.AttemptingInteractableObjective,
                $"{prefix} Interaction is active for {pendingInteractable.Name}; ADS is retaining the pending target without retrying or replanning.");
            return true;
        }

        if (pendingInteractable.Classification == InteractableClass.Required
            && planner.ObjectiveKind == PlannerObjectiveKind.BossFightMonster
            && TimerUtcNow < postTeleportBossPriorityUntilUtc
            && ResolveObservedMonster(planner, observation) is { } boss
            && objectTable.LocalPlayer is { } player)
        {
            var interactable = pendingLiveInteractable ?? pendingInteractable;
            var bossPriority = objectPriorityRuleService.GetEffectiveBattleNpcPriority(context, boss,
                Vector3.Distance(player.Position, boss.Position), MathF.Abs(player.Position.Y - boss.Position.Y));
            var interactablePriority = objectPriorityRuleService.GetEffectivePriority(context, interactable,
                Vector3.Distance(player.Position, interactable.Position), MathF.Abs(player.Position.Y - interactable.Position.Y));
            if (bossPriority < interactablePriority)
            {
                log?.Information($"[ADS] After teleport, {boss.Name} ({bossPriority}) preempted {interactable.Name} ({interactablePriority}).");
                ClearInteractableCommitment();
                postTeleportBossPriorityUntilUtc = DateTime.MinValue;
                return false;
            }
        }

        var isTreasureFollowerLootFollowThrough = pendingTreasureFollowerLootFollowThrough
            && pendingInteractable.Classification == InteractableClass.TreasureCoffer
            && IsTreasureFollowerLootSackName(pendingInteractable.Name);
        var pendingObjectiveKind = isTreasureFollowerLootFollowThrough
            ? PlannerObjectiveKind.TreasureFollowerLoot
            : GetObjectiveKindForInteractable(pendingInteractable.Classification);

        if (planner.Mode == PlannerMode.Progression && IsInteractablePlannerObjective(planner.ObjectiveKind))
        {
            var plannerInteractable = ResolveObservedInteractable(planner, observation);
            if (plannerInteractable is not null
                && !IsEquivalentProgressionInteractable(plannerInteractable, pendingInteractable)
                && ShouldSwitchToPlannerInteractable(
                    context,
                    pendingInteractable,
                    pendingObjectiveKind,
                    plannerInteractable,
                    planner.ObjectiveKind,
                    out var switchReason))
            {
                PrepareInteractableSwitch(
                    context,
                    pendingInteractable,
                    pendingObjectiveKind,
                    plannerInteractable,
                    planner.ObjectiveKind,
                    switchReason);
                log?.Information($"[ADS] Clearing stale interact follow-through on {pendingInteractable.Name}. {switchReason}");
                ClearInteractableCommitment();
                return false;
            }
        }

        var isExpendableFollowThrough = pendingInteractable.Classification == InteractableClass.Expendable;
        var isTreasureDoorFollowThrough = pendingInteractable.Classification == InteractableClass.TreasureDoor;
        var isRequiredFollowThrough = pendingInteractable.Classification is InteractableClass.Required or InteractableClass.TreasureDoor;
        if (isRequiredFollowThrough && context.IsUnsafeTransition)
        {
            ClearInteractableCommitment();
            StopMovementAssists();
            SetPhase(
                ExecutionPhase.AttemptingInteractableObjective,
                $"{prefix} Required interact follow-through for {pendingInteractable.Name} ended because BetweenAreas is active.");
            return true;
        }

        if (context.Mounted)
        {
            log?.Information($"[ADS] Required interact follow-through on {pendingInteractable.Name} is closing because Mounted became true after the interact.");
            observationMemoryService.MarkProgressionInteractionSent(context, pendingInteractable);
            TryRetirePendingSatisfiedManualDestination(pendingInteractable, objectTable.LocalPlayer?.Position);
            ClearInteractableCommitment();
            StopMovementAssists();
            SetPhase(
                ExecutionPhase.AttemptingInteractableObjective,
                $"{prefix} Interact follow-through finished for {pendingInteractable.Name}; Mounted became active after the interact, so ADS treated that interactable position as consumed and is waiting for refreshed duty truth.");
            return true;
        }

        var playerPosition = objectTable.LocalPlayer?.Position;
        if (isRequiredFollowThrough
            && pendingLiveInteractable is not null
            && playerPosition.HasValue)
        {
            var pendingHorizontalDistance = GetHorizontalDistance(pendingLiveInteractable.Position, playerPosition.Value);
            if (pendingHorizontalDistance >= RequiredInteractionConsumedRelocationRange)
            {
                log?.Information($"[ADS] Required interact follow-through on {pendingInteractable.Name} is closing because the player relocated to XZ {pendingHorizontalDistance:0.0}y from the live interactable after the interact.");
                observationMemoryService.MarkProgressionInteractionSent(context, pendingInteractable);
                TryRetirePendingSatisfiedManualDestination(pendingInteractable, playerPosition);
                ClearInteractableCommitment();
                StopMovementAssists();
                SetPhase(
                    ExecutionPhase.AttemptingInteractableObjective,
                    $"{prefix} Required interact follow-through for {pendingInteractable.Name} stayed live, but the player was displaced to XZ {pendingHorizontalDistance:0.0}y after the interact. ADS is treating that interactable position as consumed and suppressing it until duty reset.");
                return true;
            }
        }

        var now = TimerUtcNow;
        var treasureDoorReadyForFollowThrough = isTreasureDoorFollowThrough
            && pendingLiveInteractable is null
            && pendingProgressionInteractAfterWaitUntilUtc <= now;
        if (now < pendingProgressionInteractResultUntilUtc)
        {
            if (treasureDoorReadyForFollowThrough)
            {
                if (TryAdvanceTreasureDoorFollowThrough(prefix, out var reachedTreasureDoorTransitionPoint, out var staleTreasureDoorFollowThrough))
                {
                    if (reachedTreasureDoorTransitionPoint)
                    {
                        observationMemoryService.MarkProgressionInteractionSent(context, pendingInteractable);
                        dungeonFrontierService.RetireCenotePassageAfterFollowThrough(context, pendingInteractable);
                        TryRetirePendingSatisfiedManualDestination(pendingInteractable, playerPosition);
                        ClearInteractableCommitment();
                    }

                    return true;
                }

                if (staleTreasureDoorFollowThrough)
                {
                    ClearStaleTreasureDoorFollowThrough(context, pendingInteractable, playerPosition, prefix);
                    return true;
                }
            }

            StopMovementAssists();
            var holdReason = pendingProgressionInteractAfterWaitUntilUtc > now
                ? $"Holding configured post-interact wait on {pendingInteractable.Name} for another {(pendingProgressionInteractAfterWaitUntilUtc - now).TotalSeconds:0.0}s before ADS retries or replans."
                    : isRequiredFollowThrough
                        ? $"Holding still for required interact follow-through on {pendingInteractable.Name} (attempt {pendingRequiredInteractionAttemptsSent}/{RequiredInteractionAttemptLimit})."
                        : isTreasureFollowerLootFollowThrough
                            ? $"Waiting for treasure follower sack result on {pendingInteractable.Name}; ADS will retry on cooldown until it disappears."
                            : isExpendableFollowThrough
                                ? $"Waiting for interact result on {pendingInteractable.Name}; ADS will keep this expendable selected until it disappears."
                                : $"Waiting for interact result on {pendingInteractable.Name}; ADS will not select another objective until the interact follow-through window finishes.";
            SetPhase(
                ExecutionPhase.AttemptingInteractableObjective,
                $"{prefix} {holdReason}");
            return true;
        }

        if (pendingLiveInteractable is not null
            && (!isRequiredFollowThrough || pendingRequiredInteractionAttemptsSent < RequiredInteractionAttemptLimit)
            && IsRetryCapablePendingInteractable(pendingLiveInteractable))
        {
            ArmCloseInteractRecovery(pendingLiveInteractable);
        }

        if (isRequiredFollowThrough && pendingLiveInteractable is not null)
        {
            if (pendingRequiredInteractionAttemptsSent >= RequiredInteractionAttemptLimit)
            {
                log?.Information($"[ADS] Required interact follow-through on {pendingInteractable.Name} hit the {RequiredInteractionAttemptLimit}-attempt limit and is releasing the attempt window.");
                ClearInteractableCommitment();
                StopMovementAssists();
                SetPhase(
                    ExecutionPhase.AttemptingInteractableObjective,
                    $"{prefix} Required interact follow-through finished {RequiredInteractionAttemptLimit} sent attempt(s) for {pendingInteractable.Name}; ADS is releasing this attempt window.");
                return true;
            }

            TryAdvanceInteractableObjective(
                context,
                pendingLiveInteractable,
                $"{prefix} Required interact follow-through is still live, so ADS is retrying attempt {pendingRequiredInteractionAttemptsSent + 1}/{RequiredInteractionAttemptLimit} while holding the target steady.");
            return true;
        }

        if (isTreasureFollowerLootFollowThrough && pendingLiveInteractable is not null)
        {
            TryAdvanceInteractableObjective(
                context,
                pendingLiveInteractable,
                $"{prefix} Treasure follower sack follow-through is still live and targetable, so ADS is retrying it on cooldown.");
            return true;
        }

        if (isExpendableFollowThrough && pendingLiveInteractable is not null)
        {
            TryAdvanceInteractableObjective(
                context,
                pendingLiveInteractable,
                $"{prefix} Expendable interact follow-through is still live, so ADS is retrying it from the same <1y XZ stand-off.");
            return true;
        }

        if (treasureDoorReadyForFollowThrough)
        {
            if (TryAdvanceTreasureDoorFollowThrough(prefix, out var reachedTreasureDoorTransitionPointAfterWindow, out var staleTreasureDoorFollowThroughAfterWindow))
            {
                if (reachedTreasureDoorTransitionPointAfterWindow)
                {
                    observationMemoryService.MarkProgressionInteractionSent(context, pendingInteractable);
                    dungeonFrontierService.RetireCenotePassageAfterFollowThrough(context, pendingInteractable);
                    TryRetirePendingSatisfiedManualDestination(pendingInteractable, playerPosition);
                    ClearInteractableCommitment();
                }

                return true;
            }

            if (staleTreasureDoorFollowThroughAfterWindow)
            {
                ClearStaleTreasureDoorFollowThrough(context, pendingInteractable, playerPosition, prefix);
                return true;
            }
        }

        if (!isTreasureFollowerLootFollowThrough)
            observationMemoryService.MarkProgressionInteractionSent(context, pendingInteractable);
        TryRetirePendingSatisfiedManualDestination(pendingInteractable, objectTable.LocalPlayer?.Position);
        ClearInteractableCommitment();
        StopMovementAssists();
        var completionReason = isRequiredFollowThrough
            ? $"Required interact follow-through finished for {pendingInteractable.Name}; the object is gone, so ADS is waiting for refreshed duty truth before selecting another objective."
            : isTreasureFollowerLootFollowThrough
                ? $"Treasure follower sack follow-through finished for {pendingInteractable.Name}; the object is gone, so ADS is waiting for refreshed duty truth before selecting another objective."
                : isExpendableFollowThrough
                    ? $"Expendable interact follow-through finished for {pendingInteractable.Name}; the object is gone, so ADS is waiting for refreshed duty truth before selecting another objective."
                    : $"Interact follow-through finished for {pendingInteractable.Name}; waiting for refreshed duty truth before selecting another objective.";
        SetPhase(
            ExecutionPhase.AttemptingInteractableObjective,
            $"{prefix} {completionReason}");
        return true;
    }

    private void ClearStaleTreasureDoorFollowThrough(
        DutyContextSnapshot context,
        ObservedInteractable pendingInteractable,
        Vector3? playerPosition,
        string prefix)
    {
        var transitionPoint = pendingTreasureDoorTransitionPoint;
        var staleSummary = transitionPoint is not null && playerPosition.HasValue
            ? $"target {transitionPoint.Name} at {FormatVector(transitionPoint.Position)} was Y {MathF.Abs(transitionPoint.Position.Y - playerPosition.Value.Y):0.0}y from player {FormatVector(playerPosition.Value)}"
            : "target no longer had enough live position truth";

        observationMemoryService.MarkProgressionInteractionSent(context, pendingInteractable);
        TryRetirePendingSatisfiedManualDestination(pendingInteractable, playerPosition);
        ClearInteractableCommitment();
        StopMovementAssists();
        log?.Information($"[ADS] Cleared stale treasure door follow-through for {pendingInteractable.Name}; {staleSummary}. ADS will replan from refreshed live duty truth.");
        SetPhase(
            ExecutionPhase.AttemptingInteractableObjective,
            $"{prefix} Treasure door follow-through for {pendingInteractable.Name} became stale across floors; ADS marked the opened door consumed and is replanning from live duty truth.");
    }

    private void ClearPendingProgressionInteractResult()
    {
        pendingProgressionInteractable = null;
        pendingTreasureDoorTransitionPoint = null;
        pendingSatisfiedManualDestination = null;
        pendingSatisfiedManualInteractableKey = null;
        pendingProgressionInteractResultUntilUtc = DateTime.MinValue;
        pendingProgressionInteractAfterWaitUntilUtc = DateTime.MinValue;
        pendingRequiredInteractionAttemptsSent = 0;
        pendingTreasureFollowerLootFollowThrough = false;
        pendingCloseRecoveryInteractable = null;
        ResetTreasureDoorJiggleTracking(releaseKeys: true);
    }

    private bool TryAdvanceTreasureDoorFollowThrough(string prefix, out bool reachedTransitionPoint, out bool staleCrossFloorTarget)
        => TryAdvanceTreasureDoorFollowThroughPoint(
            pendingTreasureDoorTransitionPoint,
            prefix,
            "Treasure door",
            "after the interact",
            pauseForSelectYesno: true,
            stopMovementOnReach: true,
            maxNudgeAttempts: null,
            out reachedTransitionPoint,
            out staleCrossFloorTarget,
            out _);

    private bool TryAdvanceTreasureDoorFollowThroughPoint(
        DungeonFrontierPoint? frontierPoint,
        string prefix,
        string label,
        string contextText,
        bool pauseForSelectYesno,
        bool stopMovementOnReach,
        int? maxNudgeAttempts,
        out bool reachedTransitionPoint,
        out bool staleCrossFloorTarget,
        out bool stuckRecoveryExhausted)
    {
        reachedTransitionPoint = false;
        staleCrossFloorTarget = false;
        stuckRecoveryExhausted = false;
        var playerPosition = objectTable.LocalPlayer?.Position;
        if (frontierPoint is null || !playerPosition.HasValue)
        {
            ResetTreasureDoorJiggleTracking(releaseKeys: true);
            return false;
        }

        if (pauseForSelectYesno && GameInteractionHelper.IsAddonVisible("SelectYesno"))
        {
            StopMovementAssistsForSelectYesno();
            SetPhase(
                ExecutionPhase.AttemptingInteractableObjective,
                $"{prefix} {BuildSelectYesnoHoldStatus($"{label} follow-through is paused because SelectYesno is visible; ADS is waiting for dialog automation.")}");
            return true;
        }

        var targetHorizontalDistance = GetHorizontalDistance(frontierPoint.Position, playerPosition.Value);
        var targetDistance = Vector3.Distance(frontierPoint.Position, playerPosition.Value);
        var targetVerticalDelta = MathF.Abs(frontierPoint.Position.Y - playerPosition.Value.Y);
        if (targetVerticalDelta > TreasureDoorFollowThroughStaleVerticalDelta)
        {
            staleCrossFloorTarget = true;
            ResetTreasureDoorJiggleTracking(releaseKeys: true);
            return false;
        }

        var arrivalRange = frontierPoint.ArrivalRadiusXz > 0f
            ? frontierPoint.ArrivalRadiusXz
            : PreferredFrontierArrivalRange;
        if (targetHorizontalDistance > arrivalRange)
        {
            var bmraiMovementLabel = $"{label} follow-through {frontierPoint.Name}";
            if (TryHoldTreasureFollowerBmraiMovement(
                    frontierPoint,
                    bmraiMovementLabel,
                    ExecutionPhase.AttemptingInteractableObjective,
                    prefix))
            {
                return true;
            }

            LogTreasureFollowerAdsNavFallback(frontierPoint, bmraiMovementLabel);

            var navigationDecision = ResolveTreasureDoorFollowThroughNavigation(frontierPoint, playerPosition.Value, maxNudgeAttempts);
            if (navigationDecision.StuckRecoveryExhausted)
            {
                stuckRecoveryExhausted = true;
                ResetTreasureDoorJiggleTracking(releaseKeys: true);
                return false;
            }

            TryBeginNavigation(navigationDecision.NavigationTargetId, navigationDecision.Destination);
            SetPhase(
                ExecutionPhase.AttemptingInteractableObjective,
                $"{prefix} {label} follow-through is advancing through {frontierPoint.Name} {contextText} (XZ {targetHorizontalDistance:0.0}y, 3D {targetDistance:0.0}y, Y {targetVerticalDelta:0.0}y).{navigationDecision.StatusText}");
            return true;
        }

        reachedTransitionPoint = true;
        ResetTreasureDoorJiggleTracking(releaseKeys: true);
        if (stopMovementOnReach)
            StopMovementAssists();
        else
            StopNavigationForTreasureRouteNudge();
        SetPhase(
            ExecutionPhase.AttemptingInteractableObjective,
            $"{prefix} {label} follow-through reached {frontierPoint.Name} (XZ {targetHorizontalDistance:0.0}y, 3D {targetDistance:0.0}y, Y {targetVerticalDelta:0.0}y) and is waiting for refreshed duty truth.");
        return true;
    }

    private TreasureDoorNavigationDecision ResolveTreasureDoorFollowThroughNavigation(
        DungeonFrontierPoint frontierPoint,
        Vector3 playerPosition,
        int? maxNudgeAttempts)
    {
        var originalTargetId = BuildFrontierTargetId(frontierPoint);
        if (!configuration.TreasureDoorJiggleRecoveryEnabled)
        {
            ResetTreasureDoorJiggleTracking(releaseKeys: true);
            return new TreasureDoorNavigationDecision(frontierPoint.Position, originalTargetId, string.Empty, StuckRecoveryExhausted: false);
        }

        var now = TimerUtcNow;
        if (!string.Equals(treasureDoorNudgeTargetKey, frontierPoint.Key, StringComparison.Ordinal)
            || !treasureDoorNudgeBaselinePosition.HasValue)
        {
            StartTreasureDoorJiggleTracking(frontierPoint, playerPosition, now);
            return new TreasureDoorNavigationDecision(frontierPoint.Position, originalTargetId, string.Empty, StuckRecoveryExhausted: false);
        }

        if (now < treasureDoorNudgeUntilUtc)
        {
            var direction = treasureDoorNudgeDirection == StrafeDirection.None
                ? GetTreasureDoorNudgeDirection(treasureDoorNudgeAttempt)
                : treasureDoorNudgeDirection;
            var includePressed = !treasureDoorStrafeInputService.IsHolding(direction);
            treasureDoorStrafeInputService.Hold(direction, includePressed, out var strafeStatus);
            return new TreasureDoorNavigationDecision(
                frontierPoint.Position,
                originalTargetId,
                $" Door-frame recovery is holding {TreasureDoorStrafeInputService.FormatDirection(direction)} attempt {treasureDoorNudgeAttempt} while vnav continues to the door target. {strafeStatus}",
                StuckRecoveryExhausted: false);
        }

        if (treasureDoorNudgeUntilUtc != DateTime.MinValue)
        {
            ResumeTreasureDoorJiggleTrackingAfterNudge(frontierPoint, playerPosition, now);
            return new TreasureDoorNavigationDecision(frontierPoint.Position, originalTargetId, string.Empty, StuckRecoveryExhausted: false);
        }

        if (GetHorizontalDistance(treasureDoorNudgeBaselinePosition.Value, playerPosition) > TreasureDoorNudgeProgressDistance)
        {
            ResumeTreasureDoorJiggleTrackingAfterNudge(frontierPoint, playerPosition, now);
            return new TreasureDoorNavigationDecision(frontierPoint.Position, originalTargetId, string.Empty, StuckRecoveryExhausted: false);
        }

        if (now - treasureDoorNudgeLastProgressUtc < TreasureDoorNudgeStuckTimeout)
            return new TreasureDoorNavigationDecision(frontierPoint.Position, originalTargetId, string.Empty, StuckRecoveryExhausted: false);

        if (maxNudgeAttempts.HasValue && treasureDoorNudgeAttempt >= maxNudgeAttempts.Value)
        {
            return new TreasureDoorNavigationDecision(
                frontierPoint.Position,
                originalTargetId,
                string.Empty,
                StuckRecoveryExhausted: true);
        }

        treasureDoorNudgeAttempt = treasureDoorNudgeAttempt >= 2 ? 1 : treasureDoorNudgeAttempt + 1;
        treasureDoorNudgeDirection = GetTreasureDoorNudgeDirection(treasureDoorNudgeAttempt);
        treasureDoorNudgeUntilUtc = now + TreasureDoorNudgeHoldDuration;
        treasureDoorNudgeBaselinePosition = playerPosition;
        treasureDoorNudgeLastProgressUtc = now;
        treasureDoorStrafeInputService.Hold(treasureDoorNudgeDirection, includePressed: true, out var nudgeStrafeStatus);
        log?.Information(
            $"[ADS] Treasure door follow-through raw strafe {TreasureDoorStrafeInputService.FormatDirection(treasureDoorNudgeDirection)} attempt {treasureDoorNudgeAttempt} started for {frontierPoint.Name}; XZ movement stayed under {TreasureDoorNudgeProgressDistance:0.0}y for {TreasureDoorNudgeStuckTimeout.TotalSeconds:0}s while vnav continues to {FormatVector(frontierPoint.Position)}. {nudgeStrafeStatus}");

        return new TreasureDoorNavigationDecision(
            frontierPoint.Position,
            originalTargetId,
            $" Door-frame recovery is holding {TreasureDoorStrafeInputService.FormatDirection(treasureDoorNudgeDirection)} attempt {treasureDoorNudgeAttempt} while vnav continues to the door target. {nudgeStrafeStatus}",
            StuckRecoveryExhausted: false);
    }

    private void StartTreasureDoorJiggleTracking(DungeonFrontierPoint frontierPoint, Vector3 playerPosition, DateTime now)
    {
        ResetTreasureDoorJiggleTracking(releaseKeys: true);
        treasureDoorNudgeTargetKey = frontierPoint.Key;
        treasureDoorNudgeBaselinePosition = playerPosition;
        treasureDoorNudgeLastProgressUtc = now;
    }

    private void ResumeTreasureDoorJiggleTrackingAfterNudge(DungeonFrontierPoint frontierPoint, Vector3 playerPosition, DateTime now)
    {
        treasureDoorNudgeTargetKey = frontierPoint.Key;
        treasureDoorNudgeBaselinePosition = playerPosition;
        treasureDoorNudgeLastProgressUtc = now;
        treasureDoorNudgeUntilUtc = DateTime.MinValue;
        treasureDoorNudgeDirection = StrafeDirection.None;
        treasureDoorStrafeInputService.Release("treasure door nudge hold complete");
    }

    private static StrafeDirection GetTreasureDoorNudgeDirection(int attempt)
        => attempt % 2 == 1 ? StrafeDirection.Left : StrafeDirection.Right;

    private void ResetTreasureDoorJiggleTracking(bool releaseKeys)
    {
        treasureDoorNudgeTargetKey = null;
        treasureDoorNudgeBaselinePosition = null;
        treasureDoorNudgeLastProgressUtc = DateTime.MinValue;
        treasureDoorNudgeAttempt = 0;
        treasureDoorNudgeUntilUtc = DateTime.MinValue;
        treasureDoorNudgeDirection = StrafeDirection.None;
        if (releaseKeys)
            treasureDoorStrafeInputService.Release("treasure door nudge reset");
    }

    private static DungeonFrontierPoint BuildTreasureDoorFollowThroughPoint(
        DutyContextSnapshot context,
        ObservedInteractable observedInteractable,
        Vector3 playerPosition)
        => new()
        {
            Key = $"treasure-door-follow-through:{context.TerritoryTypeId}:{observedInteractable.Key}",
            Name = $"{observedInteractable.Name} follow-through",
            Position = BuildTreasureDoorFollowThroughPosition(playerPosition, observedInteractable.Position),
            LevelRowId = 0,
            MapId = context.MapId,
            Priority = 0,
            ManualDestinationKind = ManualDestinationKind.None,
            ArrivalRadiusXz = TreasureDoorFollowThroughArrivalRange,
        };

    private static Vector3 BuildTreasureDoorFollowThroughPosition(Vector3 playerPosition, Vector3 doorPosition)
    {
        var flatDelta = new Vector3(doorPosition.X - playerPosition.X, 0f, doorPosition.Z - playerPosition.Z);
        var flatDistance = flatDelta.Length();
        if (flatDistance <= float.Epsilon)
            return doorPosition;

        var flatDirection = Vector3.Normalize(flatDelta);
        return new Vector3(
            doorPosition.X + (flatDirection.X * TreasureDoorFollowThroughDistance),
            doorPosition.Y,
            doorPosition.Z + (flatDirection.Z * TreasureDoorFollowThroughDistance));
    }

    private bool TryHoldInteractArrivalWait(
        ObservedInteractable observedInteractable,
        float waitBeforeInteractSeconds,
        bool movementWasActive,
        float targetHorizontalDistance,
        float targetDistance,
        float targetVerticalDelta,
        string prefix,
        DateTime now)
    {
        if (!string.Equals(interactArrivalWaitKey, observedInteractable.Key, StringComparison.Ordinal))
        {
            var configuredWait = waitBeforeInteractSeconds > 0f
                ? TimeSpan.FromSeconds(waitBeforeInteractSeconds)
                : TimeSpan.Zero;
            var movementSettle = movementWasActive
                ? PreInteractMovementSettleDelay
                : TimeSpan.Zero;
            var arrivalWait = configuredWait > movementSettle
                ? configuredWait
                : movementSettle;
            if (arrivalWait <= TimeSpan.Zero)
                return false;

            interactArrivalWaitKey = observedInteractable.Key;
            interactArrivalWaitUntilUtc = now + arrivalWait;
            interactArrivalWaitIncludesMovementSettle = movementWasActive;
        }

        if (now >= interactArrivalWaitUntilUtc)
            return false;

        StopMovementAssists();
        var waitReason = interactArrivalWaitIncludesMovementSettle
            ? waitBeforeInteractSeconds > PreInteractMovementSettleDelay.TotalSeconds
                ? "pre-interact movement settle and configured wait"
                : "pre-interact movement settle"
            : "configured pre-interact wait";
        SetPhase(
            ExecutionPhase.AttemptingInteractableObjective,
            $"{prefix} Holding {waitReason} on {observedInteractable.Name} for another {(interactArrivalWaitUntilUtc - now).TotalSeconds:0.0}s after arriving in range (XZ {targetHorizontalDistance:0.0}y, 3D {targetDistance:0.0}y, Y {targetVerticalDelta:0.0}y).");
        return true;
    }

    private bool IsInteractMovementSettleActive(ObservedInteractable interactable)
        => interactArrivalWaitIncludesMovementSettle
           && string.Equals(interactArrivalWaitKey, interactable.Key, StringComparison.Ordinal)
           && TimerUtcNow < interactArrivalWaitUntilUtc;

    private void ResetInteractArrivalWait()
    {
        interactArrivalWaitKey = null;
        interactArrivalWaitUntilUtc = DateTime.MinValue;
        interactArrivalWaitIncludesMovementSettle = false;
    }

    private string BuildSelectYesnoHoldStatus(string fallback)
        => string.IsNullOrWhiteSpace(currentDialogAutomationStatus)
            ? fallback
            : $"{fallback} Dialog automation status: {currentDialogAutomationStatus}";

    private void StopMovementAssistsForSelectYesno(PlannerSnapshot? planner = null)
    {
        var hadPendingTreasureFollowerDoorFollowThrough = HasPendingTreasureFollowerDoorFollowThrough();
        var preserveTreasureFollowerDoorFollowThrough = ShouldPreserveTreasureFollowerDoorFollowThroughForSelectYesno(planner);
        StopMovementAssists(preserveTreasureFollowerDoorFollowThrough);
        if (preserveTreasureFollowerDoorFollowThrough && !hadPendingTreasureFollowerDoorFollowThrough)
            ResetTreasureRouteStuckTracking();

        if (preserveTreasureFollowerDoorFollowThrough)
            LogTreasureFollowerSelectYesnoPreserveOnce();
        else
            lastTreasureFollowerSelectYesnoPreserveLogKey = string.Empty;
    }

    private bool ShouldPreserveTreasureFollowerDoorFollowThroughForSelectYesno(PlannerSnapshot? planner)
    {
        if (EffectiveTreasureDungeonRole != ADS.Models.TreasureDungeonRole.Follower)
            return false;

        if (HasPendingTreasureFollowerDoorFollowThrough())
            return true;

        if (dungeonFrontierService.CurrentMode != FrontierMode.TreasureDungeon
            || dungeonFrontierService.CurrentTarget is not { IsTreasurePassageCandidate: true })
        {
            return false;
        }

        return planner is null
               || (planner.Mode == PlannerMode.Progression
                   && planner.ObjectiveKind == PlannerObjectiveKind.Frontier);
    }

    private void LogTreasureFollowerSelectYesnoPreserveOnce()
    {
        var key = treasureFollowerDoorFollowThroughCandidateKey
                  ?? dungeonFrontierService.CurrentTarget?.Key
                  ?? "unknown";
        if (string.Equals(key, lastTreasureFollowerSelectYesnoPreserveLogKey, StringComparison.Ordinal))
            return;

        lastTreasureFollowerSelectYesnoPreserveLogKey = key;
        log?.Information("[ADS] treasure follower selectyesno action=preserve-door-follow-through");
    }

    private static ObservedInteractable? ResolvePendingProgressionInteractable(
        DutyContextSnapshot context,
        ObservationSnapshot observation,
        ObservedInteractable pendingInteractable)
    {
        var liveInteractable = observation.LiveInteractables.FirstOrDefault(x =>
            x.Key == pendingInteractable.Key
            && MatchesCurrentMap(context, x.MapId));
        if (liveInteractable is not null)
            return liveInteractable;

        return observation.LiveInteractables.FirstOrDefault(x =>
            MatchesCurrentMap(context, x.MapId)
            && MatchesCurrentMap(context, pendingInteractable.MapId)
            && x.MapId == pendingInteractable.MapId
            && x.ObjectKind == pendingInteractable.ObjectKind
            && x.DataId == pendingInteractable.DataId
            && x.Classification == pendingInteractable.Classification
            && string.Equals(x.Name, pendingInteractable.Name, StringComparison.OrdinalIgnoreCase)
            && GetHorizontalDistance(x.Position, pendingInteractable.Position) <= InteractableIdentityMatchRange);
    }

    private bool IsInteractableStillAllowedInContext(DutyContextSnapshot context, ObservedInteractable interactable)
    {
        if (!AreTreasureCoffersEnabled(context) && IsTreasureCofferWork(context, interactable))
            return false;
        if (!MatchesCurrentMap(context, interactable.MapId))
            return false;

        var playerPosition = objectTable.LocalPlayer?.Position;
        var distance = playerPosition.HasValue
            ? Vector3.Distance(playerPosition.Value, interactable.Position)
            : (float?)null;
        var verticalDelta = playerPosition.HasValue
            ? MathF.Abs(interactable.Position.Y - playerPosition.Value.Y)
            : (float?)null;
        return !objectPriorityRuleService.ShouldIgnoreInteractable(context, interactable, distance, verticalDelta);
    }

    private static bool MatchesCurrentMap(DutyContextSnapshot context, uint mapId)
        => context.MapId == 0 || mapId == 0 || context.MapId == mapId;

    private bool MatchesRecoveryTarget(PlannerObjectiveKind objectiveKind, Vector3 position)
    {
        return recoveryTargetPosition.HasValue
            && recoveryTargetObjectiveKind == objectiveKind
            && Vector3.Distance(recoveryTargetPosition.Value, position) <= RecoveryTargetSimilarityRadius;
    }

    private void UpdateLeaveDuty(DutyContextSnapshot context, ObservationSnapshot observation, bool considerTreasureCoffers)
        => UpdateLeaveDuty(context, observation, considerTreasureCoffers, () => TrySendLeaveDutyUi(context));

    internal void UpdateLeaveDuty(DutyContextSnapshot context, ObservationSnapshot observation, bool considerTreasureCoffers,
        Action sendLeaveUi, DateTime? nowUtc = null)
    {
        if (HoldOrCancelRaidLeave(context))
            return;
        CancelDisabledTreasureCofferWork(context);
        considerTreasureCoffers &= raidLeaveSessionId is null && AreTreasureCoffersEnabled(context);
        if (TryHandleLeaveRespawn(context))
            return;

        var now = nowUtc ?? TimerUtcNow;
        var request = releaseAfterCompletionSweep ? "Duty completed." : "Leave requested.";
        var completionAction = releaseAfterCompletionSweep ? "releasing ownership" : "duty exit";
        if (considerTreasureCoffers && !leaveTreasureSweepStarted)
            BeginLeaveTreasureSweep(now, "leave state");

        if (higherLowerBlocksDutyExit)
        {
            HoldLeaveDutyForHigherLower(now, considerTreasureCoffers);
            return;
        }

        if (context.InCombat)
        {
            StopMovementAssists();
            leaveTreasureSweepClearSinceUtc = DateTime.MinValue;
            SetPhase(ExecutionPhase.LeavingDuty, $"{request} Waiting for combat to clear before {completionAction}.");
            return;
        }

        if (considerTreasureCoffers
            && !leaveDutyExitArmed
            && GameInteractionHelper.IsAddonVisible("SelectYesno"))
        {
            StopMovementAssists();
            SetPhase(
                ExecutionPhase.LeavingDuty,
                BuildSelectYesnoHoldStatus($"{request} SelectYesno is visible; ADS is waiting for dialog automation before continuing the treasure sweep."));
            return;
        }

        if (considerTreasureCoffers && leaveTreasureInteractionSent && now < nextInteractAttemptUtc)
        {
            StopMovementAssists();
            SetPhase(ExecutionPhase.LeavingDuty, $"{request} Final treasure sweep is waiting for the treasure interaction result.");
            return;
        }

        var playerPosition = objectTable.LocalPlayer?.Position;
        if (considerTreasureCoffers && playerPosition.HasValue)
        {
            var nearbyTreasure = FindNearestLeaveSweepTreasureCoffer(context, observation, playerPosition.Value);
            if (nearbyTreasure is not null)
            {
                leaveTreasureSweepClearSinceUtc = DateTime.MinValue;
                leaveLootDistributionWaitUntilUtc = DateTime.MinValue;
                leaveTreasureSweepClearLogged = false;
                leaveLootDistributionWaitLogged = false;
                LogLeaveTreasureFound(nearbyTreasure);
                var previousInteractGameObjectId = lastInteractGameObjectId;
                var previousInteractAttemptUtc = nextInteractAttemptUtc;
                TryAdvanceInteractableObjective(
                    context,
                    nearbyTreasure,
                    $"{request} Final treasure sweep is clearing nearby treasure before {completionAction}.");
                if (lastInteractGameObjectId == nearbyTreasure.GameObjectId
                    && (previousInteractGameObjectId != lastInteractGameObjectId
                        || nextInteractAttemptUtc > previousInteractAttemptUtc))
                {
                    leaveTreasureInteractionSent = true;
                    log?.Information($"[ADS] Final treasure sweep interacted with {nearbyTreasure.Name}; waiting for dialog automation and loot distribution before {completionAction}.");
                }
                return;
            }
        }

        if (considerTreasureCoffers)
        {
            if (now < leaveTreasureSweepGraceUntilUtc)
            {
                StopMovementAssists();
                LogLeaveTreasureGraceActive(now);
                SetPhase(
                    ExecutionPhase.LeavingDuty,
                    $"{request} Final coffer grace active for {(leaveTreasureSweepGraceUntilUtc - now).TotalSeconds:0.0}s before sweep-clear.");
                return;
            }

            if (leaveTreasureSweepClearSinceUtc == DateTime.MinValue)
            {
                leaveTreasureSweepClearSinceUtc = now;
                LogLeaveTreasureSweepClear();
            }

            if (now - leaveTreasureSweepClearSinceUtc < LeaveTreasureSweepSettleDelay)
            {
                StopMovementAssists();
                SetPhase(ExecutionPhase.LeavingDuty, $"{request} Final treasure sweep is clear; waiting for the nearby treasure list to settle before {completionAction}.");
                return;
            }

            if (leaveTreasureInteractionSent || HasDadChestOverride(context))
            {
                var raidLoot = ReadRaidState(context).Enabled;
                if (raidLoot || HasDadChestOverride(context))
                {
                    if (ReadDutyLootOutstanding() != false)
                    {
                        StopMovementAssists();
                        SetPhase(ExecutionPhase.LeavingDuty,
                            $"{(raidLoot ? "Raid" : "DAD")} final chest work is waiting for native loot distribution before {completionAction}.");
                        return;
                    }
                }
                else
                {
                    if (leaveLootDistributionWaitUntilUtc == DateTime.MinValue)
                    {
                        leaveLootDistributionWaitUntilUtc = now + LeaveLootDistributionDelay;
                        LogLeaveLootDistributionWait();
                    }

                    if (now < leaveLootDistributionWaitUntilUtc)
                    {
                        StopMovementAssists();
                        SetPhase(
                            ExecutionPhase.LeavingDuty,
                            $"{request} Final treasure sweep is clear, waiting {(leaveLootDistributionWaitUntilUtc - now).TotalSeconds:0.0}s for loot distribution before {completionAction}.");
                        return;
                    }
                }
            }
        }

        if (releaseAfterCompletionSweep)
        {
            CompletionTreasureSweepCompleted = considerTreasureCoffers && leaveTreasureSweepStarted
                && CompletionTreasureSweepWithoutExitDuty == (context.TerritoryTypeId, context.ContentFinderConditionId)
                && activeCompletionTreasureSweepDuty == CompletionTreasureSweepWithoutExitDuty;
            CompleteDuty(context.CurrentDuty?.EnglishName ?? $"territory {context.TerritoryTypeId}");
            return;
        }

        ArmLeaveDutyExit(considerTreasureCoffers ? "final treasure sweep complete" : "treasure sweep disabled");
        StopMovementAssists();
        if (!HoldOrCancelRaidLeave(context, nativeDispatch: true))
            sendLeaveUi();
    }

    private bool TryHandleLeaveRespawn(DutyContextSnapshot context)
        => TryHandleLeaveRespawn(context, objectTable.LocalPlayer?.IsDead,
            () => GameInteractionHelper.TryAcceptReturnToEntrance(log),
            () => GameInteractionHelper.TryOpenReturnToEntrance(log));

    internal bool TryHandleLeaveRespawn(DutyContextSnapshot context, bool? isDead,
        Func<bool> tryAcceptReturn, Func<bool>? tryOpenReturn = null)
    {
        ObserveDutyCompletion(context);
        if (!IsLeaveRequested || !context.IsLoggedIn || completedDuty is null)
            return false;

        if (context.IsUnsafeTransition)
            return true;

        if (!context.InInstancedDuty || isDead == false)
            return false;

        StopMovementAssists();
        if (raidLeaveSessionId is not null || ReadRaidState(context).Enabled)
        {
            SetPhase(ExecutionPhase.LeavingDuty, "Raid mode waits for manual recovery before leaving duty.");
            return true;
        }
        if (isDead == true && !leaveRespawnAccepted)
        {
            if (tryAcceptReturn())
            {
                leaveRespawnAccepted = true;
                log?.Information("[ADS] Confirmed return to entrance for an explicit leave after duty completion.");
            }
            else if (!context.InCombat && !context.IsCutscene && !leaveReturnPromptOpened && tryOpenReturn?.Invoke() == true)
            {
                leaveReturnPromptOpened = true;
                log?.Information("[ADS] Opened Return to entrance for an explicit leave after duty completion.");
            }
        }

        SetPhase(ExecutionPhase.LeavingDuty, leaveRespawnAccepted
            ? "Leave requested. Return to entrance confirmed; waiting for respawn before duty exit."
            : "Leave requested. Waiting for the completed-duty return prompt and a living player before duty exit.");
        return true;
    }

    private ObservedInteractable? FindNearestLeaveSweepTreasureCoffer(
        DutyContextSnapshot context,
        ObservationSnapshot observation,
        Vector3 playerPosition)
        => observation.LiveInteractables
            .Where(x => IsLeaveSweepTreasureCoffer(x)
                && MatchesCurrentMap(context, x.MapId)
                && IsInteractableStillAllowedInContext(context, x))
            .Select(x => new
            {
                Interactable = x,
                GameObject = ResolveGameObject(x),
                HorizontalDistance = GetHorizontalDistance(x.Position, playerPosition),
                VerticalDelta = MathF.Abs(x.Position.Y - playerPosition.Y),
            })
            .Where(x => x.GameObject is not null
                && x.HorizontalDistance <= LeaveTreasureSweepHorizontalRange
                && x.VerticalDelta <= LeaveTreasureSweepVerticalCap)
            .OrderBy(x => x.HorizontalDistance)
            .Select(x => x.Interactable)
            .FirstOrDefault();

    private static bool IsLeaveSweepTreasureCoffer(ObservedInteractable interactable)
        => interactable.Classification == InteractableClass.TreasureCoffer
           || LooksLikeLeaveSweepTreasureCofferName(interactable.Name);

    private bool IsTreasureCofferWork(DutyContextSnapshot context, ObservedInteractable interactable)
        => interactable.Classification == InteractableClass.TreasureCoffer
           || committedInteractableKey == interactable.Key
               && committedInteractableObjectiveKind is PlannerObjectiveKind.TreasureCoffer or PlannerObjectiveKind.TreasureFollowerLoot
           || interactable.Classification != InteractableClass.TreasureDoor
               && !TreasureDungeonData.TryGetInteractableClassification(context.TerritoryTypeId, interactable.Name, out _)
               && LooksLikeLeaveSweepTreasureCofferName(interactable.Name,
                   includeSacks: TreasureDungeonData.IsSupportedDutyTerritory(context.TerritoryTypeId));

    private static bool LooksLikeLeaveSweepTreasureCofferName(string name, bool includeSacks = true)
    {
        var normalized = name.Trim();
        return normalized.Contains("coffer", StringComparison.OrdinalIgnoreCase)
               || includeSacks && normalized.Contains("sack", StringComparison.OrdinalIgnoreCase)
               || normalized.Contains("treasure chest", StringComparison.OrdinalIgnoreCase)
               || normalized.Equals("chest", StringComparison.OrdinalIgnoreCase)
               || normalized.EndsWith(" chest", StringComparison.OrdinalIgnoreCase);
    }

    private void BeginLeaveTreasureSweep(DateTime now, string reason)
    {
        leaveTreasureSweepStarted = true;
        leaveTreasureSweepGraceUntilUtc = now + LeaveFinalCofferSpawnGrace;
        leaveDutyExitArmed = false;
        log?.Information($"[ADS] Final treasure sweep started ({reason}); final coffer grace active for {LeaveFinalCofferSpawnGrace.TotalSeconds:0.0}s.");
    }

    private void HoldLeaveDutyForHigherLower(DateTime now, bool considerTreasureCoffers)
    {
        if (higherLowerAutomationHold)
            PauseMovementAssistsForHigherLower();
        else
            StopMovementAssists();

        leaveDutyExitArmed = false;
        nextLeaveUiAttemptUtc = DateTime.MinValue;
        if (considerTreasureCoffers)
        {
            leaveTreasureSweepClearSinceUtc = DateTime.MinValue;
            leaveTreasureSweepGraceUntilUtc = now + LeaveFinalCofferSpawnGrace;
            leaveTreasureSweepGraceLogged = false;
            leaveTreasureSweepClearLogged = false;
            leaveLootDistributionWaitUntilUtc = DateTime.MinValue;
            leaveLootDistributionWaitLogged = false;
        }

        LogHigherLowerDutyExitHoldOnce();
        SetPhase(
            ExecutionPhase.LeavingDuty,
            $"Leave requested. Higher/Lower activity is blocking duty exit; ADS is holding leave UI and will re-run final treasure sweep after the quiet grace. {higherLowerAutomationStatus}");
    }

    private void LogLeaveTreasureGraceActive(DateTime now)
    {
        if (leaveTreasureSweepGraceLogged)
            return;

        leaveTreasureSweepGraceLogged = true;
        log?.Information($"[ADS] Final coffer grace active; ADS will keep scanning until {(leaveTreasureSweepGraceUntilUtc - now).TotalSeconds:0.0}s elapse.");
    }

    private void LogLeaveTreasureFound(ObservedInteractable treasure)
    {
        if (string.Equals(lastLoggedLeaveTreasureKey, treasure.Key, StringComparison.Ordinal))
            return;

        lastLoggedLeaveTreasureKey = treasure.Key;
        log?.Information($"[ADS] Final treasure sweep found {treasure.Name} at {FormatVector(treasure.Position)}; clearing it before completing the sweep.");
    }

    private void LogLeaveTreasureSweepClear()
    {
        if (leaveTreasureSweepClearLogged)
            return;

        leaveTreasureSweepClearLogged = true;
        log?.Information($"[ADS] Final treasure sweep clear; settling for {LeaveTreasureSweepSettleDelay.TotalSeconds:0.0}s before completing the sweep.");
    }

    private void LogLeaveLootDistributionWait()
    {
        if (leaveLootDistributionWaitLogged)
            return;

        leaveLootDistributionWaitLogged = true;
        log?.Information($"[ADS] Final treasure sweep loot wait started for {LeaveLootDistributionDelay.TotalSeconds:0.0}s before completing the sweep.");
    }

    private void ArmLeaveDutyExit(string reason)
    {
        if (leaveDutyExitArmed)
            return;

        leaveDutyExitArmed = true;
        log?.Information($"[ADS] Final treasure sweep safe; duty exit armed ({reason}).");
    }

    private void ResetRecoveryHold()
    {
        ResetRecoveryArrivalHold();
        ResetRecoveryNavigationProgress();
    }

    private void ResetRecoveryArrivalHold()
    {
        recoveryTargetObjectiveKind = PlannerObjectiveKind.None;
        recoveryTargetPosition = null;
        recoveryTargetReachedUtc = DateTime.MinValue;
    }

    private bool TryRetireRecoveryGhostForNoProgress(
        PlannerSnapshot planner,
        RecoveryGhostTarget ghostTarget,
        Vector3 playerPosition,
        string prefix)
    {
        var now = TimerUtcNow;
        if (recoveryNavigationObjectiveKind != planner.ObjectiveKind
            || !string.Equals(recoveryNavigationTargetKey, ghostTarget.Key, StringComparison.Ordinal)
            || !recoveryNavigationBaselinePosition.HasValue)
        {
            StartRecoveryNavigationProgressTracking(planner.ObjectiveKind, ghostTarget.Key, playerPosition, now);
            return false;
        }

        var playerMovement = Vector3.Distance(playerPosition, recoveryNavigationBaselinePosition.Value);
        if (playerMovement >= RecoveryNavigationNoProgressDistance)
        {
            StartRecoveryNavigationProgressTracking(planner.ObjectiveKind, ghostTarget.Key, playerPosition, now);
            return false;
        }

        var noProgressAge = now - recoveryNavigationLastProgressUtc;
        if (noProgressAge < RecoveryNavigationNoProgressTimeout)
            return false;

        StopMovementAssists();
        var retired = observationMemoryService.RetireRecoveryGhost(planner.ObjectiveKind, ghostTarget.Key);
        SetPhase(
            ExecutionPhase.RecoveryHint,
            retired
                ? $"{prefix} Recovery navigation made less than {RecoveryNavigationNoProgressDistance:0.0}y of player movement for {noProgressAge.TotalSeconds:0.0}s toward {planner.Objective}. ADS stopped navigation, retired the selected ghost, and will replan."
                : $"{prefix} Recovery navigation made less than {RecoveryNavigationNoProgressDistance:0.0}y of player movement for {noProgressAge.TotalSeconds:0.0}s toward {planner.Objective}. ADS stopped navigation; the selected ghost was already absent, so ADS will replan.");
        return true;
    }

    private void StartRecoveryNavigationProgressTracking(
        PlannerObjectiveKind objectiveKind,
        string targetKey,
        Vector3 playerPosition,
        DateTime now)
    {
        recoveryNavigationObjectiveKind = objectiveKind;
        recoveryNavigationTargetKey = targetKey;
        recoveryNavigationBaselinePosition = playerPosition;
        recoveryNavigationLastProgressUtc = now;
    }

    private void ResetRecoveryNavigationProgress()
    {
        recoveryNavigationObjectiveKind = PlannerObjectiveKind.None;
        recoveryNavigationTargetKey = null;
        recoveryNavigationBaselinePosition = null;
        recoveryNavigationLastProgressUtc = DateTime.MinValue;
    }

    private void ResetLeaveState()
    {
        raidLeaveSessionId = null;
        explicitLeaveRequested = false;
        releaseAfterCompletionSweep = false;
        activeCompletionTreasureSweepDuty = null;
        leaveReturnPromptOpened = false;
        leaveRespawnAccepted = false;
        nextLeaveUiAttemptUtc = DateTime.MinValue;
        leaveLootDistributionWaitUntilUtc = DateTime.MinValue;
        leaveTreasureSweepClearSinceUtc = DateTime.MinValue;
        leaveTreasureSweepGraceUntilUtc = DateTime.MinValue;
        leaveTreasureInteractionSent = false;
        leaveTreasureSweepStarted = false;
        leaveTreasureSweepGraceLogged = false;
        leaveTreasureSweepClearLogged = false;
        leaveLootDistributionWaitLogged = false;
        leaveDutyExitArmed = false;
        higherLowerDutyExitHoldLogged = false;
        lastLoggedLeaveTreasureKey = string.Empty;
        lastLoggedLeavePromptKey = string.Empty;
        lastLoggedLeavePromptAtUtc = DateTime.MinValue;
    }

    private string BuildCombatHoldStatus(string prefix, PlannerSnapshot planner, ObservationSnapshot observation)
    {
        var ghostedBoss = ResolveBossFightCombatGhost(planner, observation);
        if (ghostedBoss is not null)
        {
            return $"{prefix} BossFight target {ghostedBoss.Name} already reached {BossFightCombatGhostRange:0.0}y in this combat. ADS is holding progression and combat owns movement until combat clears.";
        }

        return $"{prefix} Combat is active, so ADS is holding progression until combat clears.";
    }

    private void ArmBossFightCombatGhost(ObservedMonster observedMonster, float targetDistance)
    {
        if (IsBossFightCombatGhosted(observedMonster))
            return;

        bossFightCombatGhostKey = observedMonster.Key;
        bossFightCombatGhostName = observedMonster.Name;
        bossFightCombatGhostMapId = observedMonster.MapId;
        log?.Information(
            $"[ADS] BossFight combat ghost armed for {observedMonster.Name} at {targetDistance:0.0}y (key {observedMonster.Key}). ADS will hold combat movement for this live boss until combat clears.");
    }

    private void ClearBossFightCombatGhost(string reason)
    {
        if (string.IsNullOrWhiteSpace(bossFightCombatGhostKey))
            return;

        log?.Information($"[ADS] Cleared BossFight combat ghost for {bossFightCombatGhostName} during {reason}.");
        bossFightCombatGhostKey = null;
        bossFightCombatGhostName = string.Empty;
        bossFightCombatGhostMapId = 0;
    }

    private ObservedMonster? ResolveBossFightCombatGhost(PlannerSnapshot planner, ObservationSnapshot observation)
    {
        if (string.IsNullOrWhiteSpace(bossFightCombatGhostKey)
            || planner.ObjectiveKind != PlannerObjectiveKind.BossFightMonster)
        {
            return null;
        }

        var observedMonster = ResolveObservedMonster(planner, observation);
        return observedMonster is not null && IsBossFightCombatGhosted(observedMonster)
            ? observedMonster
            : null;
    }

    private bool IsBossFightCombatGhosted(ObservedMonster observedMonster)
    {
        if (string.IsNullOrWhiteSpace(bossFightCombatGhostKey))
            return false;

        return string.Equals(observedMonster.Key, bossFightCombatGhostKey, StringComparison.Ordinal)
            && (bossFightCombatGhostMapId == 0
                || observedMonster.MapId == 0
                || observedMonster.MapId == bossFightCombatGhostMapId);
    }

    private bool HasRecentLivePartyDamageProgression()
    {
        var now = TimerUtcNow;
        var localPlayer = objectTable.LocalPlayer;
        if (localPlayer == null)
        {
            ResetLivePartyDamageProgress();
            return false;
        }

        var partyMemberNames = BuildOtherPartyMemberNames(localPlayer.Name.TextValue);
        if (partyMemberNames.Count == 0)
        {
            ResetLivePartyDamageProgress();
            return false;
        }

        var visiblePartyMemberIds = new HashSet<ulong>();
        var visibleMonsterIds = new HashSet<ulong>();
        var hasVisiblePartyMember = false;
        foreach (var obj in objectTable)
        {
            if (obj.ObjectKind != Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc
                || obj is not ICharacter playerCharacter)
                continue;

            if (!partyMemberNames.Contains(playerCharacter.Name.TextValue))
                continue;

            if (Vector3.Distance(localPlayer.Position, playerCharacter.Position) > LivePartyDamageProgressRange)
                continue;

            hasVisiblePartyMember = true;
            visiblePartyMemberIds.Add(playerCharacter.GameObjectId);
            if (recentVisiblePartyMemberHp.TryGetValue(playerCharacter.GameObjectId, out var previousHp)
                && playerCharacter.CurrentHp < previousHp)
            {
                livePartyDamageProgressUntilUtc = now + LivePartyDamageProgressWindow;
            }

            recentVisiblePartyMemberHp[playerCharacter.GameObjectId] = playerCharacter.CurrentHp;
        }

        PruneHitPointCache(recentVisiblePartyMemberHp, visiblePartyMemberIds);
        if (!hasVisiblePartyMember)
        {
            recentNearbyMonsterHp.Clear();
            return livePartyDamageProgressUntilUtc > now;
        }

        foreach (var obj in objectTable)
        {
            if (obj is not IBattleNpc battleNpc || battleNpc.CurrentHp <= 1)
                continue;

            if (Vector3.Distance(localPlayer.Position, obj.Position) > LivePartyDamageProgressRange)
                continue;

            visibleMonsterIds.Add(obj.GameObjectId);
            if (recentNearbyMonsterHp.TryGetValue(obj.GameObjectId, out var previousHp)
                && battleNpc.CurrentHp < previousHp)
            {
                livePartyDamageProgressUntilUtc = now + LivePartyDamageProgressWindow;
            }

            recentNearbyMonsterHp[obj.GameObjectId] = battleNpc.CurrentHp;
        }

        PruneHitPointCache(recentNearbyMonsterHp, visibleMonsterIds);
        return livePartyDamageProgressUntilUtc > now;
    }

    private void ResetLivePartyDamageProgress()
    {
        recentVisiblePartyMemberHp.Clear();
        recentNearbyMonsterHp.Clear();
        livePartyDamageProgressUntilUtc = DateTime.MinValue;
    }

    private static void PruneHitPointCache(Dictionary<ulong, uint> cache, HashSet<ulong> visibleIds)
    {
        if (cache.Count == 0)
            return;

        foreach (var key in cache.Keys.Where(key => !visibleIds.Contains(key)).ToArray())
            cache.Remove(key);
    }

    private static HashSet<string> BuildOtherPartyMemberNames(string localPlayerName)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < Plugin.PartyList.Length; i++)
        {
            var member = Plugin.PartyList[i];
            if (member is null)
                continue;

            var name = member.Name.TextValue.Trim();
            if (string.IsNullOrWhiteSpace(name)
                || string.Equals(name, localPlayerName, StringComparison.Ordinal))
            {
                continue;
            }

            names.Add(name);
        }

        return names;
    }

    private bool TryBeginNavigation(ulong gameObjectId, Vector3 destination, bool isTreasureCoffer = false, DutyContextSnapshot? context = null)
    {
        if (isTreasureCoffer && (context is null || !AreTreasureCoffersEnabled(context)))
            return false;
        if (IsTreasureFollowerPostTransitSettleActive())
        {
            StopNavigationForTreasureFollowerPostTransitSettle();
            return false;
        }

        if (manualDestinationNavigationTargetId.HasValue
            && manualDestinationNavigationTargetId.Value != gameObjectId)
        {
            ResetManualDestinationNoProgressTracking(clearStatus: true);
        }

        var now = TimerUtcNow;
        if (navigationActive && !mapFlagNavigationActive && movementTargetGameObjectId == gameObjectId)
        {
            if (now < nextNavigationCommandUtc)
                return true;
            if (commandManager.Commands.ContainsKey("/gmai") && GodModRouteStillActive(destination))
            {
                nextNavigationCommandUtc = now + NavigationRetryCooldown;
                return true;
            }
        }

        var cancellationGeneration = interactionCancellationGeneration;
        if (TrySendCommand(string.Format(
                CultureInfo.InvariantCulture,
                "/vnav moveto {0:F2} {1:F2} {2:F2}",
                destination.X,
                destination.Y,
                destination.Z)))
        {
            navigationActive = true;
            navigationTargetsTreasureCoffer = isTreasureCoffer;
            mapFlagNavigationActive = false;
            movementTargetGameObjectId = gameObjectId;
            nextNavigationCommandUtc = now + NavigationRetryCooldown;
            if (isTreasureCoffer && (context is null || !AreTreasureCoffersEnabled(context) || cancellationGeneration != interactionCancellationGeneration))
            {
                StopNavigationForTreasureRouteNudge();
                return false;
            }
            return true;
        }

        return false;
    }

    private static bool ReadNavigationState(string endpoint)
    {
        try
        {
            var ipc = Plugin.PluginInterface.GetIpcSubscriber<bool>(endpoint);
            return ipc.HasFunction && ipc.InvokeFunc();
        }
        catch { return false; }
    }

    private static bool GodModRouteStillActive(Vector3 destination)
    {
        if (ReadNavigationState("vnavmesh.SimpleMove.PathfindInProgress"))
            return true;
        if (!ReadNavigationState("vnavmesh.Path.IsRunning"))
            return false;
        try
        {
            var path = Plugin.PluginInterface.GetIpcSubscriber<List<Vector3>>("vnavmesh.Path.ListWaypoints").InvokeFunc();
            return path is { Count: > 0 } && Vector3.DistanceSquared(path[^1], destination) <= 4;
        }
        catch { return false; }
    }

    private bool TryBeginMapFlagNavigation(DutyContextSnapshot context, ulong targetId, DungeonFrontierPoint frontierPoint)
    {
        if (frontierPoint.IsTreasureFollowerStagingPoint && !AreTreasureCoffersEnabled(context))
            return false;
        var targetName = frontierPoint.Name;
        var destination = frontierPoint.Position;

        if (IsTreasureFollowerPostTransitSettleActive())
        {
            StopNavigationForTreasureFollowerPostTransitSettle();
            return false;
        }

        if (manualDestinationNavigationTargetId.HasValue
            && manualDestinationNavigationTargetId.Value != targetId)
        {
            ResetManualDestinationNoProgressTracking(clearStatus: true);
        }

        var now = TimerUtcNow;
        if (navigationActive && mapFlagNavigationActive && movementTargetGameObjectId == targetId && now < nextNavigationCommandUtc)
            return true;

        if (!mapFlagService.TryPlaceFlag(context.TerritoryTypeId, destination, targetName, out var flagStatus))
        {
            LogMapXzMoveflagResult(context, frontierPoint, destination, "flag-placement-failed", flagStatus);
            return false;
        }

        if (frontierPoint.IsTreasureFollowerStagingPoint && !AreTreasureCoffersEnabled(context))
            return false;
        var cancellationGeneration = interactionCancellationGeneration;
        var moveflagSent = TrySendCommand("/vnav moveflag");
        LogMapXzMoveflagResult(context, frontierPoint, destination, moveflagSent ? "sent" : "send-failed", flagStatus);
        if (!moveflagSent)
            return false;

        navigationActive = true;
        navigationTargetsTreasureCoffer = frontierPoint.IsTreasureFollowerStagingPoint;
        mapFlagNavigationActive = true;
        movementTargetGameObjectId = targetId;
        nextNavigationCommandUtc = now + MapFlagNavigationRetryCooldown;
        if (frontierPoint.IsTreasureFollowerStagingPoint
            && (!AreTreasureCoffersEnabled(context) || cancellationGeneration != interactionCancellationGeneration))
        {
            StopNavigationForTreasureRouteNudge();
            return false;
        }
        return true;
    }

    private void LogMapXzMoveflagResult(
        DutyContextSnapshot context,
        DungeonFrontierPoint frontierPoint,
        Vector3 destination,
        string moveflagResult,
        string flagStatus)
    {
        if (frontierPoint.MapCoordinates is not { } mapCoordinates)
            return;

        var mapId = frontierPoint.MapId != 0 ? frontierPoint.MapId : context.MapId;
        var mapSheet = dataManager.GetExcelSheet<MapSheet>();
        if (mapId != 0 && mapSheet.TryGetRow(mapId, out var map))
        {
            log?.Information(
                $"[ADS] Map XZ moveflag navigation {frontierPoint.Name}: authored map XZ {mapCoordinates.X:0.0},{mapCoordinates.Y:0.0}; active map row {map.RowId}; converted world XZ {destination.X:0.00},{destination.Z:0.00}; sizeFactor {map.SizeFactor}; offsets X={map.OffsetX},Y={map.OffsetY}; flag placement result: {flagStatus}; /vnav moveflag result: {moveflagResult}.");
            return;
        }

        log?.Information(
            $"[ADS] Map XZ moveflag navigation {frontierPoint.Name}: authored map XZ {mapCoordinates.X:0.0},{mapCoordinates.Y:0.0}; active map row {mapId}; converted world XZ {destination.X:0.00},{destination.Z:0.00}; map row details unavailable; flag placement result: {flagStatus}; /vnav moveflag result: {moveflagResult}.");
    }

    private static Vector3 BuildPreferredApproachPoint(Vector3 playerPosition, Vector3 objectPosition, float preferredArrivalRange = PreferredInteractArrivalRange)
    {
        var flatDelta = new Vector3(objectPosition.X - playerPosition.X, 0f, objectPosition.Z - playerPosition.Z);
        var flatDistance = flatDelta.Length();
        if (flatDistance <= preferredArrivalRange || flatDistance <= float.Epsilon)
            return objectPosition;

        var flatDirection = Vector3.Normalize(flatDelta);
        return new Vector3(
            objectPosition.X - (flatDirection.X * preferredArrivalRange),
            objectPosition.Y,
            objectPosition.Z - (flatDirection.Z * preferredArrivalRange));
    }

    private static Vector3 BuildPreferredInteractApproachPoint(Vector3 playerPosition, Vector3 objectPosition)
    {
        return BuildPreferredApproachPoint(playerPosition, objectPosition);
    }

    private static float GetHorizontalDistance(Vector3 a, Vector3 b)
    {
        var x = a.X - b.X;
        var z = a.Z - b.Z;
        return MathF.Sqrt((x * x) + (z * z));
    }

    private static bool IsPraetoriumMountedCombatContext(DutyContextSnapshot context)
        => context.InInstancedDuty
            && context.Mounted;  //added the ;
            //&& context.TerritoryTypeId == PraetoriumTerritoryTypeId; //no . bad AI

    private bool TryGetCurrentMountCombatActions(uint mountId, out MountedCombatAction[] mountedActions)
    {
        mountedActions = [];

        if (mountId == 0)
            return false;

        if (mountedCombatActionCache.TryGetValue(mountId, out var cachedActions))
        {
            mountedActions = cachedActions;
            LogMountedCombatActionPriority(mountId, mountedActions);
            return mountedActions.Length > 0;
        }

        var mountSheet = dataManager.GetExcelSheet<MountSheet>();
        if (mountSheet is null
            || !mountSheet.TryGetRow(mountId, out var mount)
            || mount.MountAction.ValueNullable is not { Action: { Count: > 0 } actionRefs })
        {
            mountedCombatActionCache[mountId] = [];
            return false;
        }

        mountedActions = actionRefs
            .Where(x => x.RowId != 0 && x.ValueNullable is not null)
            .Select(x => new MountedCombatAction(
                x.RowId,
                x.Value.Name.ToString(),
                x.Value.TargetArea,
                MathF.Max(0f, ActionManager.GetActionRange(x.RowId))))
            .ToArray();
        mountedCombatActionCache[mountId] = mountedActions;
        LogMountedCombatActionPriority(mountId, mountedActions);
        return mountedActions.Length > 0;
    }

    private static unsafe bool IsMountedCombatActionReady(uint actionId)
    {
        var actionManager = ActionManager.Instance();
        return actionManager is not null && actionManager->GetActionStatus(ActionType.Action, actionId) == 0;
    }

    private static bool TryGetBestMountedGroundTarget(
        IReadOnlyCollection<MountedCombatTarget> targets,
        MountedCombatAction action,
        out MountedCombatClusterTarget selectedTarget)
    {
        var clusterRadiusSquared = MountedCombatClusterRadius * MountedCombatClusterRadius;

        var bestTarget = default(MountedCombatClusterTarget);
        var found = false;
        foreach (var target in targets)
        {
            if (!IsMountedCombatTargetWithinActionRange(action, target))
                continue;

            var clusterCount = 0;
            foreach (var otherTarget in targets)
            {
                if (Vector3.DistanceSquared(target.GameObject.Position, otherTarget.GameObject.Position) <= clusterRadiusSquared)
                    clusterCount++;
            }

            var candidate = new MountedCombatClusterTarget(target.Observed, target.GameObject, target.HorizontalDistance, target.Distance3d, target.VerticalDelta, clusterCount);
            if (!found
                || candidate.ClusterCount > bestTarget.ClusterCount
                || (candidate.ClusterCount == bestTarget.ClusterCount && candidate.HorizontalDistance < bestTarget.HorizontalDistance))
            {
                bestTarget = candidate;
                found = true;
            }
        }

        selectedTarget = bestTarget;
        return found;
    }

    private static bool TryGetNearestMountedGroundTargetInRange(
        IEnumerable<MountedCombatTarget> targets,
        MountedCombatAction action,
        out MountedCombatTarget selectedTarget)
    {
        foreach (var target in targets.OrderBy(x => x.HorizontalDistance))
        {
            if (IsMountedCombatTargetWithinActionRange(action, target))
            {
                selectedTarget = target;
                return true;
            }
        }

        selectedTarget = default;
        return false;
    }

    private static unsafe bool TryGetBestMountedTargetForAction(
        uint actionId,
        IEnumerable<MountedCombatTarget> targets,
        out MountedCombatTarget selectedTarget)
    {
        foreach (var target in targets.OrderBy(x => x.HorizontalDistance))
        {
            var nativeObject = (GameObject*)target.GameObject.Address;
            if (nativeObject is null)
                continue;

            if (ActionManager.CanUseActionOnTarget(actionId, nativeObject))
            {
                selectedTarget = target;
                return true;
            }
        }

        selectedTarget = default;
        return false;
    }

    private static bool TryGetNearestMountedCombatTarget(
        IEnumerable<MountedCombatTarget> targets,
        out MountedCombatTarget selectedTarget)
    {
        foreach (var target in targets.OrderBy(x => x.HorizontalDistance))
        {
            selectedTarget = target;
            return true;
        }

        selectedTarget = default;
        return false;
    }

    private void LogMountedCombatActionPriority(uint mountId, IReadOnlyCollection<MountedCombatAction> mountedActions)
    {
        if (mountedActions.Count == 0)
            return;

        if (!loggedMountedCombatActionMounts.Add(mountId))
            return;

        var actionSummary = string.Join(
            ", ",
            mountedActions
                .OrderBy(action => GetMountedCombatPriority(action.ActionId))
                .ThenBy(action => action.ActionId)
                .Select(action => $"{action.Name}({action.ActionId})"));
        log?.Information(
            $"[ADS] Mounted Praetorium combat resolved mount {mountId} actions: {actionSummary}. Priority policy: 1128 Magitek Cannon first, aggressively retrying trailing-pack shots on refresh while movement continues; 1129 Photon Stream only when 1128 is unavailable and the target is in front.");
    }

    private static bool IsMountedCombatTargetInFront(Vector3 localPlayerPosition, float localPlayerRotation, MountedCombatTarget target)
    {
        var flatDelta = new Vector2(
            target.GameObject.Position.X - localPlayerPosition.X,
            target.GameObject.Position.Z - localPlayerPosition.Z);
        if (flatDelta.LengthSquared() <= 0.01f)
            return true;

        var toTarget = Vector2.Normalize(flatDelta);
        var forward = new Vector2(MathF.Sin(localPlayerRotation), MathF.Cos(localPlayerRotation));
        return Vector2.Dot(forward, toTarget) >= PhotonStreamFrontDotThreshold;
    }

    private static bool IsMountedCombatTargetBehind(Vector3 localPlayerPosition, float localPlayerRotation, MountedCombatTarget target)
    {
        var flatDelta = new Vector2(
            target.GameObject.Position.X - localPlayerPosition.X,
            target.GameObject.Position.Z - localPlayerPosition.Z);
        if (flatDelta.LengthSquared() <= 0.01f)
            return false;

        var toTarget = Vector2.Normalize(flatDelta);
        var forward = new Vector2(MathF.Sin(localPlayerRotation), MathF.Cos(localPlayerRotation));
        return Vector2.Dot(forward, toTarget) < 0f;
    }

    private static bool IsMountedCombatTargetInTrailingPack(Vector3 localPlayerPosition, float localPlayerRotation, MountedCombatTarget target)
    {
        var flatDelta = new Vector2(
            target.GameObject.Position.X - localPlayerPosition.X,
            target.GameObject.Position.Z - localPlayerPosition.Z);
        if (flatDelta.LengthSquared() <= 0.01f)
            return true;

        var toTarget = Vector2.Normalize(flatDelta);
        var forward = new Vector2(MathF.Sin(localPlayerRotation), MathF.Cos(localPlayerRotation));
        return Vector2.Dot(forward, toTarget) <= PraetoriumTrailingPackDotThreshold;
    }

    private static bool IsMountedCombatTargetWithinRearPreferenceEnvelope(
        Vector3 localPlayerPosition,
        MountedCombatAction action,
        MountedCombatTarget target)
    {
        return IsMountedCombatTargetWithinActionRange(action, target);
    }

    private static bool TryGetNearestMountedCombatTargetInRange(
        IEnumerable<MountedCombatTarget> targets,
        MountedCombatAction action,
        out MountedCombatTarget selectedTarget)
    {
        foreach (var target in targets.OrderBy(x => x.HorizontalDistance))
        {
            if (IsMountedCombatTargetWithinActionRange(action, target))
            {
                selectedTarget = target;
                return true;
            }
        }

        selectedTarget = default;
        return false;
    }

    private static float GetMountedCombatActionRange(MountedCombatAction action)
        => action.Range > 0f ? action.Range : DefaultMountedCombatActionRange;

    private static bool IsMountedCombatTargetWithinActionRange(MountedCombatAction action, MountedCombatTarget target)
        => target.HorizontalDistance <= GetMountedCombatActionRange(action)
           && target.VerticalDelta <= PraetoriumRearTargetMaxVerticalDelta;

    private static Vector3 BuildMountedCombatBlindRearFallbackPosition(Vector3 localPlayerPosition, float localPlayerRotation)
    {
        var forward = new Vector2(MathF.Sin(localPlayerRotation), MathF.Cos(localPlayerRotation));
        var fallbackPosition = new Vector2(localPlayerPosition.X, localPlayerPosition.Z) - (forward * PraetoriumBlindRearFallbackDistance);
        return new Vector3(fallbackPosition.X, localPlayerPosition.Y, fallbackPosition.Y);
    }

    private ObservedMonster? ResolveObservedMonster(PlannerSnapshot planner, ObservationSnapshot observation)
    {
        var candidates = planner.TargetGameObjectId is { } targetGameObjectId && targetGameObjectId > 0
            ? observation.LiveMonsters.Where(x => x.GameObjectId == targetGameObjectId)
            : observation.LiveMonsters.Where(x => x.Name.Equals(planner.TargetName ?? string.Empty, StringComparison.OrdinalIgnoreCase));

        if (planner.TargetDistance.HasValue)
        {
            return candidates
                .OrderBy(x => MathF.Abs(Vector3.Distance(x.Position, objectTable.LocalPlayer?.Position ?? x.Position) - planner.TargetDistance.Value))
                .FirstOrDefault();
        }

        return candidates.FirstOrDefault();
    }

    private ObservedMonster? ResolveObservedFollowTarget(PlannerSnapshot planner, ObservationSnapshot observation)
    {
        var candidates = observation.LiveFollowTargets
            .Where(x => x.Name.Equals(planner.TargetName ?? string.Empty, StringComparison.OrdinalIgnoreCase));

        if (planner.TargetDistance.HasValue)
        {
            return candidates
                .OrderBy(x => MathF.Abs(Vector3.Distance(x.Position, objectTable.LocalPlayer?.Position ?? x.Position) - planner.TargetDistance.Value))
                .FirstOrDefault();
        }

        return candidates.FirstOrDefault();
    }

    private static ulong BuildRecoveryTargetId(PlannerSnapshot planner)
    {
        var nameHash = (ulong)(planner.TargetName?.GetHashCode(StringComparison.OrdinalIgnoreCase) ?? 0);
        return 0xF000000000000000UL | ((ulong)planner.ObjectiveKind << 32) | (nameHash & 0x00000000FFFFFFFFUL);
    }

    private static ExecutionPhase GetFrontierNavigatingPhase(bool isMapXzDestination, bool isXyzDestination)
        => isXyzDestination
            ? ExecutionPhase.NavigatingToXyzDestination
            : isMapXzDestination
                ? ExecutionPhase.NavigatingToMapXzDestination
                : ExecutionPhase.NavigatingToFrontierObjective;

    private static ExecutionPhase GetFrontierHintPhase(bool isMapXzDestination, bool isXyzDestination)
        => isXyzDestination
            ? ExecutionPhase.XyzDestinationHint
            : isMapXzDestination
                ? ExecutionPhase.MapXzDestinationHint
                : ExecutionPhase.FrontierHint;

    private static ulong BuildFrontierTargetId(DungeonFrontierPoint frontierPoint)
        => 0xE000000000000000UL | (ComputeStableHash(frontierPoint.Key) & 0x0FFFFFFFFFFFFFFFUL);

    private static ulong ComputeStableHash(string value)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;

        var hash = offsetBasis;
        foreach (var character in value)
        {
            hash ^= character;
            hash *= prime;
        }

        return hash;
    }

    private RecoveryGhostTarget? ResolveRecoveryGhostTarget(PlannerSnapshot planner, ObservationSnapshot observation, Vector3 playerPosition)
    {
        if (planner.ObjectiveKind == PlannerObjectiveKind.MonsterGhost)
        {
            var monster = observation.MonsterGhosts
                .Where(x => x.Name.Equals(planner.TargetName ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                .OrderBy(x => MathF.Abs(Vector3.Distance(x.Position, playerPosition) - (planner.TargetDistance ?? Vector3.Distance(x.Position, playerPosition))))
                .FirstOrDefault();
            return monster is null ? null : new RecoveryGhostTarget(monster.Key, monster.Position);
        }

        if (planner.ObjectiveKind == PlannerObjectiveKind.InteractableGhost)
        {
            var interactable = observation.InteractableGhosts
                .Where(x => x.Name.Equals(planner.TargetName ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                .OrderBy(x => MathF.Abs(Vector3.Distance(x.Position, playerPosition) - (planner.TargetDistance ?? Vector3.Distance(x.Position, playerPosition))))
                .FirstOrDefault();
            return interactable is null ? null : new RecoveryGhostTarget(interactable.Key, interactable.Position);
        }

        return null;
    }

    private ObservedInteractable? ResolveObservedInteractable(PlannerSnapshot planner, ObservationSnapshot observation)
    {
        var expectedClass = planner.ObjectiveKind switch
        {
            PlannerObjectiveKind.RequiredInteractable => InteractableClass.Required,
            PlannerObjectiveKind.CombatFriendlyInteractable => InteractableClass.CombatFriendly,
            PlannerObjectiveKind.ExpendableInteractable => InteractableClass.Expendable,
            PlannerObjectiveKind.OptionalInteractable => InteractableClass.Optional,
            PlannerObjectiveKind.TreasureDoor => InteractableClass.TreasureDoor,
            PlannerObjectiveKind.TreasureCoffer => InteractableClass.TreasureCoffer,
            PlannerObjectiveKind.TreasureFollowerLoot => InteractableClass.TreasureCoffer,
            _ => (InteractableClass?)null,
        };

        if (!expectedClass.HasValue)
            return null;

        var candidates = observation.LiveInteractables
            .Where(x => x.Name.Equals(planner.TargetName ?? string.Empty, StringComparison.OrdinalIgnoreCase)
                && x.Classification == expectedClass.Value
                && (!planner.IsCheckpointShortcut || x.GameObjectId == planner.TargetGameObjectId));

        if (planner.ObjectiveKind == PlannerObjectiveKind.TreasureFollowerLoot)
            candidates = candidates.Where(x => !observationMemoryService.IsTreasureFollowerContainerChecked(x));

        if (planner.TargetDistance.HasValue)
        {
            return candidates
                .OrderBy(x => MathF.Abs(Vector3.Distance(x.Position, objectTable.LocalPlayer?.Position ?? x.Position) - planner.TargetDistance.Value))
                .FirstOrDefault();
        }

        return candidates.FirstOrDefault();
    }

    private IGameObject? ResolveGameObject(ObservedInteractable observedInteractable)
    {
        foreach (var gameObject in objectTable)
        {
            if (gameObject is null || !gameObject.IsTargetable)
                continue;

            if (observedInteractable.GameObjectId != 0 && gameObject.GameObjectId == observedInteractable.GameObjectId)
                return gameObject;
        }

        return null;
    }

    private IGameObject? ResolveGameObject(ObservedMonster observedMonster)
    {
        foreach (var gameObject in objectTable)
        {
            if (gameObject is null || !gameObject.IsTargetable)
                continue;

            if (observedMonster.GameObjectId != 0 && gameObject.GameObjectId == observedMonster.GameObjectId)
                return gameObject;
        }

        return null;
    }

    private unsafe bool TryUseGroundTargetAction(uint actionId, Vector3 targetPosition)
    {
        try
        {
            var actionManager = ActionManager.Instance();
            if (actionManager == null)
                return false;

            var position = targetPosition;
            actionManager->UseActionLocation(ActionType.Action, actionId, 0xE0000000, &position, 0xFFFF);
            return true;
        }
        catch (Exception ex)
        {
            log?.Warning(ex, $"[ADS] Ground-target action failed for action {actionId}.");
            return false;
        }
    }

    private unsafe bool TryUseTargetedAction(uint actionId, IGameObject gameObject)
    {
        try
        {
            var actionManager = ActionManager.Instance();
            if (actionManager == null)
                return false;

            targetManager.Target = gameObject;
            actionManager->UseAction(ActionType.Action, actionId);
            return true;
        }
        catch (Exception ex)
        {
            log?.Warning(ex, $"[ADS] Targeted action failed for {gameObject.Name.TextValue} using action {actionId}.");
            return false;
        }
    }

    internal Func<IGameObject, bool>? DispatchInteractionOverride { get; set; }

    private unsafe bool TryInteractWithObject(DutyContextSnapshot context, IGameObject gameObject, bool isTreasureCoffer)
    {
        try
        {
            if (isTreasureCoffer && !AreTreasureCoffersEnabled(context))
                return false;
            var cancellationGeneration = interactionCancellationGeneration;
            targetManager.Target = gameObject;
            if (cancellationGeneration != interactionCancellationGeneration
                || isTreasureCoffer && !AreTreasureCoffersEnabled(context))
                return false;

            if (DispatchInteractionOverride is { } dispatch)
                return dispatch(gameObject);

            var targetSystem = TargetSystem.Instance();
            if (targetSystem == null)
                return false;

            var nativeObject = (GameObject*)gameObject.Address;
            if (nativeObject == null || cancellationGeneration != interactionCancellationGeneration
                || isTreasureCoffer && !AreTreasureCoffersEnabled(context))
                return false;

            targetSystem->InteractWithObject(nativeObject, false);
            return true;
        }
        catch (Exception ex)
        {
            log?.Warning(ex, $"[ADS] Direct non-camera interact failed for {gameObject.Name.TextValue}.");
            return false;
        }
    }

    private unsafe void TrySendLeaveDutyUi(DutyContextSnapshot context)
    {
        if (HoldOrCancelRaidLeave(context, nativeDispatch: true))
            return;
        var now = TimerUtcNow;
        if (GameInteractionHelper.TryGetSelectYesNoPromptText(Plugin.GameGui, out var selectYesnoPrompt))
        {
            if (!IsLeaveDutyConfirmationPrompt(selectYesnoPrompt))
            {
                LogLeavePromptRejected(selectYesnoPrompt, now);
                SetPhase(
                    ExecutionPhase.LeavingDuty,
                    $"Leave requested. SelectYesno is visible but is not a leave-duty prompt, so ADS is waiting for dialog automation: {selectYesnoPrompt}");
                return;
            }

            if (HoldOrCancelRaidLeave(context, nativeDispatch: true))
                return;
            if (GameInteractionHelper.TrySelectYesNo(true, Plugin.GameGui, log))
            {
                nextLeaveUiAttemptUtc = now + LeaveUiRetryCooldown;
                LogLeavePromptClicked(selectYesnoPrompt, now);
                SetPhase(ExecutionPhase.LeavingDuty, "Leave requested. Confirmed the duty-exit prompt after final treasure sweep; waiting for the zone-out.");
                return;
            }

            LogLeavePromptClickFailed(selectYesnoPrompt, now);
            SetPhase(ExecutionPhase.LeavingDuty, "Leave requested. Leave-duty prompt was visible, but ADS could not confirm it yet.");
            return;
        }

        if (GameInteractionHelper.IsAddonVisible("SelectYesno"))
        {
            SetPhase(ExecutionPhase.LeavingDuty, "Leave requested. SelectYesno is visible, but ADS could not read the prompt; waiting before duty-exit confirmation.");
            return;
        }

        if (now < nextLeaveUiAttemptUtc)
        {
            SetPhase(ExecutionPhase.LeavingDuty, "Leave requested. Waiting for the next leave-duty UI retry window.");
            return;
        }

        nextLeaveUiAttemptUtc = now + LeaveUiRetryCooldown;

        var agentModule = AgentModule.Instance();
        if (agentModule != null)
        {
            var contentsFinderMenuAgent = agentModule->GetAgentByInternalId(AgentId.ContentsFinderMenu);
            if (contentsFinderMenuAgent != null && !HoldOrCancelRaidLeave(context, nativeDispatch: true))
                contentsFinderMenuAgent->Show();
        }

        if (GameInteractionHelper.IsAddonVisible("ContentsFinderMenu"))
        {
            if (HoldOrCancelRaidLeave(context, nativeDispatch: true))
                return;
            GameInteractionHelper.FireAddonCallback("ContentsFinderMenu", true, 0);
            if (HoldOrCancelRaidLeave(context, nativeDispatch: true))
                return;
            GameInteractionHelper.FireAddonCallback("ContentsFinderMenu", false, -2);
            SetPhase(ExecutionPhase.LeavingDuty, "Leave requested. Opened Contents Finder and sent the Leave Duty callback.");
            return;
        }

        if (HoldOrCancelRaidLeave(context, nativeDispatch: true))
            return;
        if (GameInteractionHelper.TrySendChatCommand(commandManager, "/dutyfinder", log))
        {
            SetPhase(ExecutionPhase.LeavingDuty, "Leave requested. Opening Duty Finder so ADS can send the Leave Duty callback.");
            return;
        }

        SetPhase(ExecutionPhase.LeavingDuty, "Leave requested, but ADS could not open the leave-duty UI yet.");
    }

    private static bool IsLeaveDutyConfirmationPrompt(string prompt)
    {
        var normalized = string.Join(
                ' ',
                prompt.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToLowerInvariant();
        if (normalized.Length == 0)
            return false;

        var asksToLeave = normalized.Contains("leave", StringComparison.Ordinal)
                          || normalized.Contains("exit", StringComparison.Ordinal)
                          || normalized.Contains("abandon", StringComparison.Ordinal);
        var dutyScoped = normalized.Contains("duty", StringComparison.Ordinal)
                         || normalized.Contains("instance", StringComparison.Ordinal)
                         || normalized.Contains("instanced", StringComparison.Ordinal);
        return asksToLeave && dutyScoped;
    }

    private void LogLeavePromptClicked(string prompt, DateTime now)
        => LogLeavePrompt(
            "clicked",
            prompt,
            now,
            static promptText => $"[ADS] Leave SelectYesno prompt recognized and clicked: {promptText}");

    private void LogLeavePromptClickFailed(string prompt, DateTime now)
        => LogLeavePrompt(
            "click-failed",
            prompt,
            now,
            static promptText => $"[ADS] Leave SelectYesno prompt recognized but Yes click failed: {promptText}",
            warning: true);

    private void LogLeavePromptRejected(string prompt, DateTime now)
        => LogLeavePrompt(
            "rejected",
            prompt,
            now,
            static promptText => $"[ADS] SelectYesno visible during ADS leave but rejected as non-leave prompt: {promptText}");

    private void LogLeavePrompt(
        string outcome,
        string prompt,
        DateTime now,
        Func<string, string> buildMessage,
        bool warning = false)
    {
        var logKey = $"{outcome}|{prompt}";
        if (string.Equals(lastLoggedLeavePromptKey, logKey, StringComparison.Ordinal)
            && now - lastLoggedLeavePromptAtUtc < LeavePromptLogCooldown)
        {
            return;
        }

        lastLoggedLeavePromptKey = logKey;
        lastLoggedLeavePromptAtUtc = now;

        var message = buildMessage(prompt);
        if (warning)
            log?.Warning(message);
        else
            log?.Information(message);
    }

    private void LogHigherLowerOwnedMovementHoldOnce()
    {
        if (higherLowerOwnedMovementHoldLogged)
            return;

        higherLowerOwnedMovementHoldLogged = true;
        var mode = CurrentMode == OwnershipMode.Leaving ? "leaving" : "owned";
        log?.Information($"[ADS][HLAUTO] hlauto movement-hold mode={mode} action=preempt-progression");
    }

    private void LogHigherLowerDutyExitHoldOnce()
    {
        if (higherLowerDutyExitHoldLogged)
            return;

        higherLowerDutyExitHoldLogged = true;
        var lastActivityAge = higherLowerLastActivityUtc == DateTime.MinValue
            ? "none"
            : Math.Max(0, (ReadUtcNow() - higherLowerLastActivityUtc).TotalSeconds).ToString("0.0", CultureInfo.InvariantCulture);
        log?.Information($"[ADS][HLAUTO] hlauto duty-exit-hold mode=leaving lastActivityAge={lastActivityAge}s");
    }

    private bool CanCenterInDragonsNeck(DutyContextSnapshot context, bool pluginEnabled)
        => pluginEnabled && context.PluginEnabled && IsActiveOwnedDutyMode()
            && context.IsLoggedIn && context.InInstancedDuty && context.InCombat
            && context.ContentFinderConditionId == 81 && context.TerritoryTypeId == 142
            && !context.IsUnsafeTransition && !context.IsCutscene && !context.IsInteractionOccupied;

    private bool TryHandleDragonsNeckCombat(DutyContextSnapshot context, bool pluginEnabled)
    {
        if (!CanCenterInDragonsNeck(context, pluginEnabled)
            || objectTable.LocalPlayer is not { IsDead: false })
        {
            CancelDragonsNeckCentering();
            return false;
        }

        if (!dragonsNeckCentering)
        {
            StopMovementAssists();
            ReleaseHyperFocus("Dragon's Neck center movement");
            dragonsNeckCentering = true;
        }
        var now = TimerUtcNow;
        if (now >= nextDragonsNeckCenterUtc)
        {
            // Keep the independent rotation provider running. BossMod AI must
            // yield movement instead of dodging away from the arena center.
            foreach (var provider in new[] { "/bmrai", "/vbmai" })
                if (commandManager.Commands.ContainsKey(provider))
                    TrySendCommand($"{provider} off");
            TryBeginNavigation(0, new Vector3(-258.08f, 19.07f, 18.11f));
            nextDragonsNeckCenterUtc = now.AddSeconds(8);
        }
        SetPhase(ExecutionPhase.CombatHold,
            "Dragon's Neck: BossMod AI off; return to the arena center every 8 seconds until combat ends.");
        return true;
    }

    private void CancelDragonsNeckCentering()
    {
        if (!dragonsNeckCentering)
            return;
        StopNavigationIfNeeded();
        dragonsNeckCentering = false;
        nextDragonsNeckCenterUtc = DateTime.MinValue;
    }

    private void StopMovementAssists(bool preserveTreasureFollowerDoorFollowThrough = false)
    {
        CancelDragonsNeckCentering();
        cardinalHoldInputService.Release("movement assists stopped");
        StopNavigationIfNeeded();
        ResetRecoveryNavigationProgress();
        movementTargetGameObjectId = 0;
        mapFlagNavigationActive = false;
        nextNavigationCommandUtc = DateTime.MinValue;
        if (!preserveTreasureFollowerDoorFollowThrough)
        {
            ClearTreasureFollowerDoorFollowThrough(resetStuckTracking: true);
        }
        else
        {
            PauseTreasureFollowerDoorFollowThrough();
        }
        ResetManualDestinationNoProgressTracking(clearStatus: true);
        ResetTreasureDoorJiggleTracking(releaseKeys: true);
    }

    private void PauseMovementAssistsForHigherLower()
    {
        ResetRecoveryNavigationProgress();
        navigationActive = false;
        navigationTargetsTreasureCoffer = false;
        movementTargetGameObjectId = 0;
        mapFlagNavigationActive = false;
        nextNavigationCommandUtc = DateTime.MinValue;
        PauseTreasureFollowerDoorFollowThrough();
        ResetAquapolisRouteWiggleTracking();
        ResetManualDestinationNoProgressTracking(clearStatus: true);
        ResetTreasureDoorJiggleTracking(releaseKeys: true);
    }

    private void UpdateUnsafeTransitionNavigationStop(DutyContextSnapshot context)
    {
        if (context.IsUnsafeTransition)
        {
            ObserveTreasureFollowerRouteTransit(context, "unsafe transition navigation stop");
            StopNavigationForUnsafeTransition(context);
            return;
        }

        if (!unsafeTransitionNavigationStopLatched)
            return;

        unsafeTransitionNavigationStopLatched = false;
        log?.Information("[ADS] Unsafe transition cleared; objective handling can resume.");
    }

    private void UpdateTreasureFollowerRouteTransitClearStop(DutyContextSnapshot context, PlannerSnapshot planner)
    {
        if (ShouldHoldTreasureFollowerRouteTransit(context, planner))
        {
            ObserveTreasureFollowerRouteTransit(context, "route transit latch");
            treasureFollowerRouteTransitHoldLatched = true;
            if (context.IsCutscene)
                treasureFollowerRouteTransitCutsceneSeen = true;
            return;
        }

        if (!treasureFollowerRouteTransitHoldLatched)
            return;

        treasureFollowerRouteTransitHoldLatched = false;
        if (TreasureDungeonRole != ADS.Models.TreasureDungeonRole.Follower)
        {
            treasureFollowerRouteTransitCutsceneSeen = false;
            return;
        }

        TrySendCommand("/vnav stop");
        navigationActive = false;
        navigationTargetsTreasureCoffer = false;
        movementTargetGameObjectId = 0;
        mapFlagNavigationActive = false;
        nextNavigationCommandUtc = DateTime.MinValue;
        ResetTreasureRouteStuckTracking();
        ResetAquapolisRouteWiggleTracking();
        ResetManualDestinationNoProgressTracking(clearStatus: true);
        ResetTreasureDoorJiggleTracking(releaseKeys: true);
        PauseTreasureFollowerDoorFollowThrough();
        dungeonFrontierService.SuppressTreasureFollowerHeadingScoutForPostTransitSettle("route transit hold clear");
        StartTreasureFollowerPostTransitSettle(
            treasureFollowerRouteTransitCutsceneSeen ? "cutscene route transit hold clear" : "route transit hold clear",
            treasureFollowerRouteTransitCutsceneSeen);
        treasureFollowerRouteTransitCutsceneSeen = false;
    }

    private void StartTreasureFollowerPostTransitSettle(string reason, bool cutsceneSeen)
    {
        var now = TimerUtcNow;
        var delay = cutsceneSeen ? TreasureFollowerPostCutsceneSettleDelay : TreasureFollowerPostTransitSettleDelay;
        treasureFollowerPostTransitSettleUntilUtc = now + delay;
        treasureFollowerPostTransitSettleReason = reason;
        treasureFollowerPostTransitSettleStopSent = false;
        StopNavigationForTreasureFollowerPostTransitSettle();
        log?.Information(
            $"[ADS] Treasure follower post-transit settle started for {delay.TotalSeconds:0.0}s after {reason}; vnav stopped and follower door follow-through preserved.");
    }

    private bool TryHoldTreasureFollowerPostTransitSettle(string prefix)
    {
        if (treasureFollowerPostTransitSettleUntilUtc == DateTime.MinValue)
            return false;

        var now = TimerUtcNow;
        if (now >= treasureFollowerPostTransitSettleUntilUtc)
        {
            var reason = treasureFollowerPostTransitSettleReason;
            ClearTreasureFollowerPostTransitSettle("settle complete");
            log?.Information($"[ADS] Treasure follower post-transit settle ended after {reason}; movement may resume.");
            return false;
        }

        StopNavigationForTreasureFollowerPostTransitSettle();
        var remaining = Math.Max(0, (treasureFollowerPostTransitSettleUntilUtc - now).TotalSeconds);
        SetPhase(
            ExecutionPhase.TransitionHold,
            $"{prefix} Waiting {remaining:0.0}s for treasure follower post-transit settle before sending new movement.");
        return true;
    }

    private bool IsTreasureFollowerPostTransitSettleActive()
        => treasureFollowerPostTransitSettleUntilUtc != DateTime.MinValue
           && TimerUtcNow < treasureFollowerPostTransitSettleUntilUtc;

    private void StopNavigationForTreasureFollowerPostTransitSettle()
    {
        ResetRecoveryNavigationProgress();
        if (!treasureFollowerPostTransitSettleStopSent || navigationActive || mapFlagNavigationActive || movementTargetGameObjectId != 0)
            TrySendCommand("/vnav stop");

        treasureFollowerPostTransitSettleStopSent = true;
        navigationActive = false;
        navigationTargetsTreasureCoffer = false;
        movementTargetGameObjectId = 0;
        mapFlagNavigationActive = false;
        nextNavigationCommandUtc = DateTime.MinValue;
        ResetTreasureRouteStuckTracking();
        ResetAquapolisRouteWiggleTracking();
        ResetManualDestinationNoProgressTracking(clearStatus: true);
        ResetTreasureDoorJiggleTracking(releaseKeys: true);
        PauseTreasureFollowerDoorFollowThrough();
    }

    private void ClearTreasureFollowerPostTransitSettle(string reason)
    {
        if (treasureFollowerPostTransitSettleUntilUtc == DateTime.MinValue)
            return;

        treasureFollowerPostTransitSettleUntilUtc = DateTime.MinValue;
        treasureFollowerPostTransitSettleReason = string.Empty;
        treasureFollowerPostTransitSettleStopSent = false;
        treasureFollowerRouteTransitCutsceneSeen = false;
    }

    private void ResetTreasureDungeonCombatNavigationStopLatchIfClear(DutyContextSnapshot context, PlannerSnapshot planner)
    {
        if (IsTreasureFollowerCombatSignal(context, planner))
            return;

        treasureDungeonCombatStopLatched = false;
    }

    private bool TryHoldTreasureFollowerCombatYield(
        DutyContextSnapshot context,
        PlannerSnapshot planner,
        ObservationSnapshot observation,
        string prefix)
    {
        if (!IsTreasureFollowerCombatSignal(context, planner)
            || !IsTreasureFollowerDuty(context)
            || ShouldBypassCombatHold(context, planner, observation))
        {
            return false;
        }

        ResetRecoveryHold();
        StopMovementAssistsForTreasureFollowerCombatYield(planner);
        SetPhase(ExecutionPhase.CombatHold, BuildCombatHoldStatus(prefix, planner, observation));
        return true;
    }

    private static bool IsTreasureFollowerCombatSignal(DutyContextSnapshot context, PlannerSnapshot planner)
        => context.InCombat || planner.Mode == PlannerMode.Combat;

    private bool IsTreasureFollowerDuty(DutyContextSnapshot context)
        => context.InInstancedDuty
           && TreasureDungeonData.IsSupportedDutyTerritory(context.TerritoryTypeId)
           && EffectiveTreasureDungeonRole == ADS.Models.TreasureDungeonRole.Follower;

    private void StopMovementAssistsForTreasureFollowerCombatYield(PlannerSnapshot planner)
    {
        var recordedFreshMovement = navigationActive || mapFlagNavigationActive || movementTargetGameObjectId != 0;
        var hadPendingDoorFollowThrough = HasPendingTreasureFollowerDoorFollowThrough();
        var shouldSendStop = !treasureDungeonCombatStopLatched || recordedFreshMovement;

        if (shouldSendStop)
            TrySendCommand("/vnav stop");

        navigationActive = false;
        navigationTargetsTreasureCoffer = false;
        movementTargetGameObjectId = 0;
        mapFlagNavigationActive = false;
        nextNavigationCommandUtc = DateTime.MinValue;
        ClearTreasureFollowerDoorFollowThrough(resetStuckTracking: true, clearCandidateHold: false);
        ResetManualDestinationNoProgressTracking(clearStatus: true);
        ResetTreasureDoorJiggleTracking(releaseKeys: true);
        treasureDungeonCombatStopLatched = true;

        if (shouldSendStop || hadPendingDoorFollowThrough)
        {
            log?.Information(
                $"[ADS] Treasure-dungeon follower combat yield active ({planner.Mode}/{planner.ObjectiveKind}); " +
                "ADS stopped vnav and cleared follower door follow-through so combat owns movement.");
        }
    }

    private void StopNavigationForUnsafeTransition(DutyContextSnapshot context)
    {
        InterruptCardinalHold("unsafe transition navigation stop");
        ResetRecoveryNavigationProgress();
        if (unsafeTransitionNavigationStopLatched)
            return;

        TrySendCommand("/vnav stop");
        navigationActive = false;
        navigationTargetsTreasureCoffer = false;
        movementTargetGameObjectId = 0;
        mapFlagNavigationActive = false;
        nextNavigationCommandUtc = DateTime.MinValue;
        nextInteractAttemptUtc = DateTime.MinValue;
        nextMountedCombatAttemptUtc = DateTime.MinValue;
        lastInteractGameObjectId = 0;
        if (!ShouldPreserveTreasureFollowerDoorFollowThroughForTransit(context))
        {
            ClearTreasureFollowerDoorFollowThrough(resetStuckTracking: true);
        }
        else
        {
            PauseTreasureFollowerDoorFollowThrough();
        }
        ResetManualDestinationNoProgressTracking(clearStatus: true);
        ResetAquapolisRouteWiggleTracking();
        ResetTreasureDoorJiggleTracking(releaseKeys: true);
        unsafeTransitionNavigationStopLatched = true;

        log?.Information(
            "[ADS] Unsafe transition observed ({Flags}); forced /vnav stop before waiting for stable duty truth.",
            FormatUnsafeTransitionFlags(context));
    }

    private void StopNavigationIfNeeded()
    {
        if (!navigationActive)
            return;

        TrySendCommand("/vnav stop");
        navigationActive = false;
        navigationTargetsTreasureCoffer = false;
    }

    private bool TryUpdateCardinalHold(DutyContextSnapshot context)
    {
        if (!IsActiveOwnedDutyMode() || !context.InInstancedDuty || !context.IsLoggedIn)
        {
            InterruptCardinalHold("duty ownership unavailable");
            return false;
        }

        var player = objectTable.LocalPlayer;
        if (player is null || player.IsDead)
        {
            InterruptCardinalHold("local player unavailable");
            return false;
        }

        var now = TimerUtcNow;
        if (activeCardinalHold is { } active)
        {
            if (!active.Rule.Enabled || !objectPriorityRuleService.MatchesCurrentDutyScopeForEditor(active.Rule, context))
            {
                InterruptCardinalHold("authored duty/alliance scope changed");
                StopNavigationIfNeeded();
                SetPhase(ExecutionPhase.TransitionHold, "Authored movement scope changed; waiting for a current duty/alliance rule.");
                return true;
            }
            if (now >= activeCardinalHoldUntilUtc)
            {
                cardinalHoldInputService.Release("cardinal hold complete");
                cardinalHoldGhosts.Consume(active.Key);
                activeCardinalHold = null;
                activeCardinalHoldUntilUtc = DateTime.MinValue;
                log?.Information($"[ADS][CardinalHold] Completed and ghosted {active.Direction} hold '{active.Key}'.");
                return false;
            }

            StopNavigationIfNeeded();
            if (!cardinalHoldInputService.Hold(active.Direction, player.Rotation, out var status))
            {
                InterruptCardinalHold($"input failure: {status}");
                return false;
            }

            SetPhase(
                ExecutionPhase.CardinalHold,
                $"Holding world-{active.Direction.ToString().ToLowerInvariant()} for {(activeCardinalHoldUntilUtc - now).TotalSeconds:0.0}s. {status}");
            return true;
        }

        var selected = objectPriorityRuleService.GetActiveCardinalHoldRule(context, player.Position, cardinalHoldGhosts.IsGhosted);
        if (selected is null)
            return false;

        StopMovementAssists();
        TrySendCommand("/vnav stop");
        if (!cardinalHoldInputService.Hold(selected.Value.Direction, player.Rotation, out var startStatus))
        {
            InterruptCardinalHold($"input failure: {startStatus}");
            return false;
        }

        activeCardinalHold = selected;
        activeCardinalHoldUntilUtc = now + selected.Value.Duration;
        log?.Information(
            $"[ADS][CardinalHold] Started {selected.Value.Direction} for {selected.Value.Duration.TotalSeconds:0.###}s from radius {selected.Value.ActivationRadius:0.###}y; priority={selected.Value.Rule.Priority}.");
        SetPhase(ExecutionPhase.CardinalHold, $"Started world-{selected.Value.Direction.ToString().ToLowerInvariant()} hold. {startStatus}");
        return true;
    }

    private void UpdateCardinalGhostRecovery(DutyContextSnapshot context)
    {
        if (!context.InInstancedDuty || !context.IsLoggedIn)
            return;
        if (context.IsUnsafeTransition || objectTable.LocalPlayer is not { } player)
            return;

        var resetCount = cardinalHoldGhosts.ObserveStableDutyPosition(player.Position);
        if (resetCount > 0)
            log?.Information($"[ADS][CardinalHold] Reset {resetCount} cardinal ghost(s) after stable in-duty relocation of at least {CardinalHoldPolicy.RecoveryRelocationDistance:0}y.");
    }

    private void InterruptCardinalHold(string reason)
    {
        cardinalHoldInputService.Release(reason);
        if (activeCardinalHold is null)
            return;

        log?.Information($"[ADS][CardinalHold] Interrupted unconsumed hold during {reason}.");
        activeCardinalHold = null;
        activeCardinalHoldUntilUtc = DateTime.MinValue;
    }

    private void ResetCardinalHolds(string reason)
    {
        InterruptCardinalHold(reason);
        var count = cardinalHoldGhosts.Reset();
        if (count > 0)
            log?.Information($"[ADS][CardinalHold] Reset {count} cardinal ghost(s) during {reason}.");
    }

    private void StopNavigationForTreasureRouteNudge()
    {
        if (navigationActive)
            TrySendCommand("/vnav stop");

        navigationActive = false;
        navigationTargetsTreasureCoffer = false;
        movementTargetGameObjectId = 0;
        mapFlagNavigationActive = false;
        nextNavigationCommandUtc = DateTime.MinValue;
    }

    private void StopNavigationForTreasureRouteTransit()
    {
        ResetRecoveryNavigationProgress();
        StopNavigationForTreasureRouteNudge();
        ResetTreasureRouteStuckTracking();
        PauseTreasureFollowerDoorFollowThrough();
    }

    private bool TrySendCommand(string command)
    {
        try
        {
            return commandManager.ProcessCommand(command);
        }
        catch (Exception ex)
        {
            log?.Warning(ex, $"[ADS] Command failed: {command}");
            return false;
        }
    }

    private static string FormatUnsafeTransitionFlags(DutyContextSnapshot context)
    {
        var flags = new List<string>();
        if (context.BetweenAreas)
            flags.Add("BetweenAreas");
        if (context.BetweenAreas51)
            flags.Add("BetweenAreas51");

        return flags.Count == 0 ? "none" : string.Join(", ", flags);
    }

    private double GetRemainingSeconds(DateTime untilUtc)
        => untilUtc == DateTime.MinValue
            ? 0
            : Math.Max(0, (untilUtc - TimerUtcNow).TotalSeconds);

    private static string FormatVector(Vector3 value)
        => string.Create(CultureInfo.InvariantCulture, $"{value.X:0.00},{value.Y:0.00},{value.Z:0.00}");

    private static string EscapeLogText(string value)
        => (value ?? string.Empty)
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("'", "\\'", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);

    private void SetPhase(ExecutionPhase phase, string status)
    {
        if (phase != CurrentPhase)
            log?.Information($"[ADS] Execution phase -> {phase}: {status}");

        CurrentPhase = phase;
        LastStatus = status;
    }
}
