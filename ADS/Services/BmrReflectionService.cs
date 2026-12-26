using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using ADS.Models;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace ADS.Services;

public sealed class BmrReflectionService : IDisposable
{
    public const uint QueenLunatenderOid = 0x35DF;
    public const float DefaultFallbackMaxLoadDistance = 500f;
    public const float DefaultMinimizedMaxLoadDistance = 100f;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
    };
    private static readonly TimeSpan StablePollInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan UnavailablePollInterval = TimeSpan.FromSeconds(1);
    private const double SlowReflectionLogThresholdMs = 25d;
    private static readonly object ReflectionMetadataLock = new();
    private static readonly Dictionary<(Type Type, string Name), FieldInfo?> FieldCache = [];
    private static readonly Dictionary<(Type Type, string Name), PropertyInfo?> PropertyCache = [];
    private static readonly Dictionary<(Type Type, string Name, string Signature), MethodInfo?> MethodCache = [];

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly Configuration configuration;
    private readonly IPluginLog log;
    private readonly object syncRoot = new();
    private readonly Dictionary<uint, object> removedRegistryEntries = [];
    private readonly HashSet<uint> dutySuppressedOids = [];
    private uint dutyPolicyCfc;
    private uint dutyPolicyQuest;
    private readonly Dictionary<string, WeakReference<object>> dutyDeathPresetOverrides = new(StringComparer.Ordinal);
    private bool protectingDutyDeathPresets;
    private volatile bool dutyDeathPresetProvidersChanged;

    private BmrReflectionStatus lastStatus;
    private object? trackedRegistry;
    private string lastAvailabilityKey = string.Empty;
    private string lastAction = "No reflection action yet.";
    private bool pendingRegistryRestore;
    private bool pendingMaxLoadDistanceRestore;
    private bool clearMaxLoadDistanceDesiredAfterRestore;
    private DateTime nextReflectionPollUtc = DateTime.MinValue;
    private string lastReflectionPollRequestKey = string.Empty;
    private IExposedPlugin? cachedBmrPlugin;
    private DateTime cachedBmrPluginExpiresUtc = DateTime.MinValue;
    private DateTime nextSlowReflectionLogUtc = DateTime.MinValue;
    private string slowestReflectionSection = "none";
    private double slowestReflectionSectionMs;

    public BmrReflectionService(
        IDalamudPluginInterface pluginInterface,
        Configuration configuration,
        IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.configuration = configuration;
        this.log = log;

        lastStatus = BuildDisabledStatus("Reflection tools disabled.");
        pluginInterface.ActivePluginsChanged += OnActivePluginsChanged;
    }

    public BmrReflectionStatus Status
    {
        get
        {
            lock (syncRoot)
                return lastStatus;
        }
    }

    public bool QueenLunatenderDisabled
    {
        get
        {
            lock (syncRoot)
                return configuration.ReflectionQueenLunatenderDisabled;
        }
    }

    public bool HuntsDisabled
    {
        get
        {
            lock (syncRoot)
                return configuration.ReflectionHuntsDisabled;
        }
    }

    public float CurrentMaxLoadDistance
    {
        get
        {
            lock (syncRoot)
                return lastStatus.CurrentMaxLoadDistance ?? float.NaN;
        }
    }

    public void Dispose()
    {
        pluginInterface.ActivePluginsChanged -= OnActivePluginsChanged;
        ReleaseDutyPolicy();
        UpdateDutyPolicyCleanup();
    }

    public void ReleaseDutyPolicy()
    {
        lock (syncRoot)
        {
            (dutyPolicyCfc, dutyPolicyQuest) = (0, 0);
            RestoreDutyDeathPresets();
        }
    }

    // Native cleanup is called from the framework path, including excluded-territory frames.
    public void UpdateDutyPolicyCleanup()
    {
        lock (syncRoot)
        {
            if (dutyPolicyCfc != 0 || dutyPolicyQuest != 0 || dutySuppressedOids.Count == 0) return;
            try
            {
                var provider = FindBmrPlugin();
                if (provider is not { IsLoaded: true } || !TryResolveContext(provider, out var context, out _)) return;
                RestoreOwnedDutyRegistry(context);
            }
            catch (Exception ex) { log.Warning(ex, "[ADS] BMR duty-policy cleanup failed."); }
        }
    }

    private void RestoreOwnedDutyRegistry(BmrReflectionContext context)
    {
        if (!ReferenceEquals(trackedRegistry, context.RegisteredModules))
        {
            removedRegistryEntries.Clear();
            dutySuppressedOids.Clear();
            return;
        }
        foreach (var oid in dutySuppressedOids.ToArray())
        {
            if (configuration.ReflectionToolsEnabled
                && (configuration.ReflectionQueenLunatenderDisabled && oid == QueenLunatenderOid
                    || configuration.ReflectionHuntsDisabled && removedRegistryEntries.TryGetValue(oid, out var hunt) && IsHuntInfo(hunt))) continue;
            if (!removedRegistryEntries.Remove(oid, out var info)) continue;
            if (!context.RegisteredModules.Contains(oid)) context.RegisteredModules[oid] = info;
            RestoreDutyActors(context, oid);
        }
        dutySuppressedOids.Clear();
    }

    public void SetDutyPolicy(DutyContextSnapshot context, OwnershipMode mode, bool disableBmr)
    {
        var identity = ResolveDutyPolicyIdentity(context, mode, disableBmr);
        lock (syncRoot)
        {
            (dutyPolicyCfc, dutyPolicyQuest) = identity;
            var ownsDuty = mode is OwnershipMode.OwnedStartOutside or OwnershipMode.OwnedStartInside or OwnershipMode.OwnedResumeInside
                || mode == OwnershipMode.Leaving && protectingDutyDeathPresets;
            // Respawn transitions can briefly clear the duty flags.
            var insideDuty = context.InInstancedDuty || protectingDutyDeathPresets && context.IsUnsafeTransition;
            if (ownsDuty && insideDuty && context.PluginEnabled && context.IsLoggedIn
                && !AutomationTerritoryPolicy.IsAutomationExcludedTerritory(context.TerritoryTypeId))
                ProtectDutyDeathPresets();
            else
                RestoreDutyDeathPresets();
        }
    }

    internal const string BundledHost = "BMRVariantLoader";

    internal static object? GetBundledBossMod(IDalamudPluginInterface ipc)
    {
        try
        {
            var call = ipc.GetIpcSubscriber<object?>("BMRVariantLoader.Suite.GetBundledBackend.v1");
            return call.HasFunction ? call.InvokeFunc() : null;
        }
        catch { return null; }
    }

    private object? ResolveProviderInstance(IExposedPlugin provider)
        => provider.InternalName == BundledHost ? GetBundledBossMod(pluginInterface)
            : GetLocalPlugin(provider) is { } local ? GetFieldValue(local, "instance") : null;

    private static bool SupportsDeathPresetOverride(string name) => name is "BossModReborn" or "GmcBossMod" or "GodMod" or BundledHost;

    private void OnActivePluginsChanged(IActivePluginsChangedEventArgs args)
    {
        if (args.AffectedInternalNames.Any(SupportsDeathPresetOverride))
            dutyDeathPresetProvidersChanged = true;
    }

    private void ProtectDutyDeathPresets()
    {
        if (protectingDutyDeathPresets && !dutyDeathPresetProvidersChanged)
            return;

        protectingDutyDeathPresets = true;
        dutyDeathPresetProvidersChanged = false;
        foreach (var provider in pluginInterface.InstalledPlugins)
        {
            if (!provider.IsLoaded || !SupportsDeathPresetOverride(provider.InternalName))
                continue;

            try
            {
                var instance = ResolveProviderInstance(provider);
                if (instance is null && provider.InternalName == BundledHost)
                {
                    dutyDeathPresetProvidersChanged = true;
                    continue;
                }
                var rotationManager = instance?.GetType().Assembly.GetType("BossMod.Autorotation.RotationModuleManager");
                var config = rotationManager?.GetField("Config", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                var setting = config?.GetType().GetField("ClearPresetOnDeath");
                if (setting?.FieldType != typeof(bool))
                {
                    log.Warning("[ADS] Could not read {Provider} Clear Preset on Death for this duty.", provider.InternalName);
                    continue;
                }

                if (setting.GetValue(config) is true)
                {
                    setting.SetValue(config, false);
                    dutyDeathPresetOverrides[provider.InternalName] = new(config!);
                    log.Information("[ADS] Disabled {Provider} Clear Preset on Death for the owned duty.", provider.InternalName);
                }
            }
            catch (Exception ex)
            {
                log.Warning(ex, "[ADS] Could not disable {Provider} Clear Preset on Death.", provider.InternalName);
            }
        }
    }

    private void RestoreDutyDeathPresets()
    {
        if (!protectingDutyDeathPresets)
            return;

        protectingDutyDeathPresets = false;
        foreach (var (provider, reference) in dutyDeathPresetOverrides)
        {
            try
            {
                if (reference.TryGetTarget(out var config))
                {
                    var setting = config.GetType().GetField("ClearPresetOnDeath");
                    if (setting?.GetValue(config) is false)
                    {
                        setting.SetValue(config, true);
                        // A native config save during the duty can include the temporary value.
                        FireConfigModified(config);
                    }
                }
            }
            catch (Exception ex)
            {
                log.Warning(ex, "[ADS] Could not restore {Provider} Clear Preset on Death.", provider);
            }
        }
        dutyDeathPresetOverrides.Clear();
    }

    internal static (uint Cfc, uint Quest) ResolveDutyPolicyIdentity(DutyContextSnapshot context, OwnershipMode mode, bool disabled)
        => disabled && context.PluginEnabled && context.IsLoggedIn && context.InInstancedDuty
            && !AutomationTerritoryPolicy.IsAutomationExcludedTerritory(context.TerritoryTypeId)
            && !context.IsUnsafeTransition && context.CurrentDuty is { Category: DutyCategory.Solo } duty
            && context.ContentFinderConditionId == duty.ContentFinderConditionId && context.TerritoryTypeId == duty.TerritoryTypeId
            && mode is OwnershipMode.OwnedStartOutside or OwnershipMode.OwnedStartInside or OwnershipMode.OwnedResumeInside or OwnershipMode.Leaving
                ? (duty.ContentFinderConditionId, duty.LinkedQuestId) : (0, 0);

    internal static bool MatchesDutyModuleInfo(object info, uint cfc, uint quest)
    {
        if (!TryGetUIntMember(info, "GroupID", out var group)) return false;
        return GetMemberValue(info, "GroupType")?.ToString() switch
        {
            "CFC" => cfc != 0 && group == cfc,
            "Quest" => quest != 0 && group == quest,
            _ => false,
        };
    }

    public void Update()
    {
        lock (syncRoot)
        {
            var now = DateTime.UtcNow;
            var requestKey = BuildUpdateRequestKeyLocked();
            if (now < nextReflectionPollUtc
                && string.Equals(requestKey, lastReflectionPollRequestKey, StringComparison.Ordinal))
            {
                return;
            }

            var updateStopwatch = Stopwatch.StartNew();
            slowestReflectionSection = "none";
            slowestReflectionSectionMs = 0d;
            try
            {
                UpdateLocked();
                lastReflectionPollRequestKey = BuildUpdateRequestKeyLocked();
                nextReflectionPollUtc = now + GetNextPollIntervalLocked(lastStatus);
            }
            catch (Exception ex)
            {
                var message = $"Reflection update failed: {ex.Message}";
                lastAction = message;
                SetStatusLocked(BuildUnavailableStatus(null, false, message));
                LogAvailabilityChange(lastStatus);
                lastReflectionPollRequestKey = BuildUpdateRequestKeyLocked();
                nextReflectionPollUtc = now + UnavailablePollInterval;
            }
            finally
            {
                updateStopwatch.Stop();
                ReportSlowReflectionUpdateLocked(updateStopwatch.Elapsed.TotalMilliseconds);
            }
        }
    }

    public string GetStatusJson()
    {
        lock (syncRoot)
            return JsonSerializer.Serialize(lastStatus, JsonOptions);
    }

    public object CaptureStatusPayload()
    {
        lock (syncRoot)
            return lastStatus;
    }

    public void SetToolsEnabled(bool enabled)
    {
        lock (syncRoot)
        {
            if (configuration.ReflectionToolsEnabled == enabled)
                return;

            configuration.ReflectionToolsEnabled = enabled;
            if (!enabled)
            {
                pendingRegistryRestore = removedRegistryEntries.Count > 0;
                pendingMaxLoadDistanceRestore = configuration.ReflectionHasOriginalMaxLoadDistance;
                clearMaxLoadDistanceDesiredAfterRestore = false;
            }

            configuration.Save();
            lastAction = enabled
                ? "Reflection tools enabled."
                : "Reflection tools disabled; queued in-session restore.";
            QueueImmediateUpdateLocked();
        }
    }

    public bool RequestQueenLunatenderDisabled(bool disabled)
    {
        lock (syncRoot)
        {
            if (configuration.ReflectionQueenLunatenderDisabled == disabled
                && !HasPendingRegistryRestoreLocked()
                && (!disabled || configuration.ReflectionToolsEnabled))
            {
                return true;
            }

            configuration.ReflectionToolsEnabled = true;
            configuration.ReflectionQueenLunatenderDisabled = disabled;
            configuration.Save();
            lastAction = disabled
                ? "Queued Queen Lunatender disable."
                : "Queued Queen Lunatender restore.";
            QueueImmediateUpdateLocked();
            return true;
        }
    }

    public bool RequestHuntsDisabled(bool disabled)
    {
        lock (syncRoot)
        {
            if (configuration.ReflectionHuntsDisabled == disabled
                && !HasPendingRegistryRestoreLocked()
                && (!disabled || configuration.ReflectionToolsEnabled))
            {
                return true;
            }

            configuration.ReflectionToolsEnabled = true;
            configuration.ReflectionHuntsDisabled = disabled;
            configuration.Save();
            lastAction = disabled
                ? "Queued hunt module disable."
                : "Queued hunt module restore.";
            QueueImmediateUpdateLocked();
            return true;
        }
    }

    public bool RequestMaxLoadDistance(float value)
    {
        if (!float.IsFinite(value) || value <= 0f)
            return false;

        lock (syncRoot)
        {
            var clampedValue = Math.Clamp(value, 0.1f, DefaultFallbackMaxLoadDistance);
            if (configuration.ReflectionToolsEnabled
                && configuration.ReflectionMaxLoadDistanceMinimized
                && Math.Abs(configuration.ReflectionMinimizedMaxLoadDistance - clampedValue) < 0.001f
                && !pendingMaxLoadDistanceRestore)
            {
                return true;
            }

            configuration.ReflectionToolsEnabled = true;
            configuration.ReflectionMinimizedMaxLoadDistance = clampedValue;
            configuration.ReflectionMaxLoadDistanceMinimized = true;
            configuration.Save();
            lastAction = $"Queued BMR MaxLoadDistance set to {configuration.ReflectionMinimizedMaxLoadDistance.ToString("0.###", CultureInfo.InvariantCulture)}.";
            QueueImmediateUpdateLocked();
            return true;
        }
    }

    public bool RequestMinimizeMaxLoadDistance()
    {
        lock (syncRoot)
        {
            var minimizedValue = configuration.ReflectionMinimizedMaxLoadDistance;
            if (!float.IsFinite(minimizedValue) || minimizedValue <= 0f)
                minimizedValue = DefaultMinimizedMaxLoadDistance;
            minimizedValue = Math.Clamp(minimizedValue, 0.1f, DefaultFallbackMaxLoadDistance);

            if (configuration.ReflectionToolsEnabled
                && configuration.ReflectionMaxLoadDistanceMinimized
                && Math.Abs(configuration.ReflectionMinimizedMaxLoadDistance - minimizedValue) < 0.001f
                && !pendingMaxLoadDistanceRestore)
            {
                return true;
            }

            configuration.ReflectionToolsEnabled = true;
            configuration.ReflectionMaxLoadDistanceMinimized = true;
            configuration.ReflectionMinimizedMaxLoadDistance = minimizedValue;
            configuration.Save();
            lastAction = $"Queued BMR MaxLoadDistance minimization to {configuration.ReflectionMinimizedMaxLoadDistance.ToString("0.###", CultureInfo.InvariantCulture)}.";
            QueueImmediateUpdateLocked();
            return true;
        }
    }

    public bool RequestResetMaxLoadDistance()
    {
        lock (syncRoot)
        {
            if (!configuration.ReflectionMaxLoadDistanceMinimized
                && !pendingMaxLoadDistanceRestore
                && !configuration.ReflectionHasOriginalMaxLoadDistance)
            {
                return true;
            }

            configuration.ReflectionToolsEnabled = true;
            configuration.ReflectionMaxLoadDistanceMinimized = false;
            pendingMaxLoadDistanceRestore = true;
            clearMaxLoadDistanceDesiredAfterRestore = true;
            configuration.Save();
            lastAction = "Queued BMR MaxLoadDistance reset.";
            QueueImmediateUpdateLocked();
            return true;
        }
    }

    private void QueueImmediateUpdateLocked()
    {
        nextReflectionPollUtc = DateTime.MinValue;
        lastReflectionPollRequestKey = string.Empty;
    }

    private bool HasPendingRegistryRestoreLocked()
        => pendingRegistryRestore || removedRegistryEntries.Count > 0;

    private string BuildUpdateRequestKeyLocked()
        => string.Create(
            CultureInfo.InvariantCulture,
            $"{configuration.ReflectionToolsEnabled}|{configuration.ReflectionQueenLunatenderDisabled}|{configuration.ReflectionHuntsDisabled}|{configuration.ReflectionMaxLoadDistanceMinimized}|{configuration.ReflectionMinimizedMaxLoadDistance:0.###}|{configuration.ReflectionHasOriginalMaxLoadDistance}|{configuration.ReflectionOriginalMaxLoadDistance:0.###}|{pendingRegistryRestore}|{pendingMaxLoadDistanceRestore}|{clearMaxLoadDistanceDesiredAfterRestore}|{removedRegistryEntries.Count}|{dutyPolicyCfc}|{dutyPolicyQuest}");

    private TimeSpan GetNextPollIntervalLocked(BmrReflectionStatus status)
    {
        if (pendingRegistryRestore || pendingMaxLoadDistanceRestore)
            return UnavailablePollInterval;

        if (!configuration.ReflectionToolsEnabled && removedRegistryEntries.Count == 0)
            return StablePollInterval;

        return status is { BmrLoaded: true, ReflectionReady: true }
            ? StablePollInterval
            : UnavailablePollInterval;
    }

    private void UpdateLocked()
    {
        var exposedPlugin = MeasureReflection("find-bmr", FindBmrPlugin);
        var bmrInstalled = exposedPlugin is not null;
        var bmrLoaded = exposedPlugin?.IsLoaded == true;

        var shouldResolveInternals = configuration.ReflectionToolsEnabled
                                     || dutyPolicyCfc != 0 || dutyPolicyQuest != 0
                                     || pendingRegistryRestore
                                     || pendingMaxLoadDistanceRestore
                                     || removedRegistryEntries.Count > 0;

        if (!shouldResolveInternals)
        {
            SetStatusLocked(BuildDisabledStatus(bmrInstalled
                ? "Reflection tools disabled."
                : "Install or enable God Mod Companion to use the Boss Mod Reborn reflection tools."));
            LogAvailabilityChange(lastStatus);
            return;
        }

        if (exposedPlugin is null)
        {
            SetStatusLocked(BuildUnavailableStatus(null, false, "Install or enable God Mod Companion to use its Boss Mod Reborn backend."));
            LogAvailabilityChange(lastStatus);
            return;
        }

        if (!bmrLoaded)
        {
            SetStatusLocked(BuildUnavailableStatus(exposedPlugin, false, "BossMod Reborn installed but not loaded."));
            LogAvailabilityChange(lastStatus);
            return;
        }

        var resolveStopwatch = Stopwatch.StartNew();
        var resolvedContext = TryResolveContext(exposedPlugin, out var context, out var error);
        resolveStopwatch.Stop();
        RecordReflectionSection("resolve-context", resolveStopwatch.Elapsed.TotalMilliseconds);
        if (!resolvedContext)
        {
            SetStatusLocked(BuildUnavailableStatus(exposedPlugin, bmrLoaded, error));
            LogAvailabilityChange(lastStatus);
            return;
        }

        if (!ReferenceEquals(trackedRegistry, context.RegisteredModules))
        {
            removedRegistryEntries.Clear();
            dutySuppressedOids.Clear();
            trackedRegistry = context.RegisteredModules;
        }

        var knownHuntOids = MeasureReflection("hunt-oids", () => FindKnownHuntOids(context.RegisteredModules));
        var disabledOids = new HashSet<uint>();
        if (configuration.ReflectionToolsEnabled)
        {
            if (configuration.ReflectionQueenLunatenderDisabled)
                disabledOids.Add(QueenLunatenderOid);
            if (configuration.ReflectionHuntsDisabled)
            {
                foreach (var oid in knownHuntOids)
                    disabledOids.Add(oid);
            }
        }

        if (dutyPolicyCfc != 0 || dutyPolicyQuest != 0)
        {
            foreach (DictionaryEntry entry in context.RegisteredModules)
                if (entry.Value is not null && TryConvertUInt(entry.Key, out var oid)
                    && MatchesDutyModuleInfo(entry.Value, dutyPolicyCfc, dutyPolicyQuest))
                { disabledOids.Add(oid); dutySuppressedOids.Add(oid); }
            foreach (var (oid, info) in removedRegistryEntries)
                if (MatchesDutyModuleInfo(info, dutyPolicyCfc, dutyPolicyQuest))
                { disabledOids.Add(oid); dutySuppressedOids.Add(oid); }
        }

        var registryResult = MeasureReflection("registry", () => ApplyRegistryState(context, disabledOids));
        var maxLoadDistanceResult = MeasureReflection("max-load-distance", () => ApplyMaxLoadDistanceState(context));

        pendingRegistryRestore = false;
        if (pendingMaxLoadDistanceRestore && maxLoadDistanceResult.ResetApplied)
        {
            pendingMaxLoadDistanceRestore = false;
            clearMaxLoadDistanceDesiredAfterRestore = false;
        }

        var currentMaxLoadDistance = maxLoadDistanceResult.CurrentValue;
        var queueState = disabledOids.Count == 0
            ? "ready"
            : $"ready; disabling {disabledOids.Count} registry OID(s)";

        if (registryResult.AnyChanged)
        {
            lastAction = $"BMR registry updated: removed {registryResult.RemovedRegistryEntries}, restored {registryResult.RestoredRegistryEntries}, live removed {registryResult.RemovedLiveModules}.";
        }
        else if (maxLoadDistanceResult.Changed)
        {
            lastAction = maxLoadDistanceResult.Action;
        }

        SetStatusLocked(new BmrReflectionStatus
        {
            ToolsEnabled = configuration.ReflectionToolsEnabled,
            BmrInstalled = true,
            BmrLoaded = true,
            BmrName = exposedPlugin.Name,
            BmrInternalName = exposedPlugin.InternalName,
            BmrVersion = exposedPlugin.Version?.ToString(),
            ReflectionReady = true,
            ReflectionState = queueState,
            QueenDesiredDisabled = configuration.ReflectionQueenLunatenderDisabled,
            HuntsDesiredDisabled = configuration.ReflectionHuntsDisabled,
            MaxLoadDistanceDesiredMinimized = configuration.ReflectionMaxLoadDistanceMinimized,
            MinimizedMaxLoadDistance = configuration.ReflectionMinimizedMaxLoadDistance,
            CurrentMaxLoadDistance = currentMaxLoadDistance,
            HasCapturedMaxLoadDistance = configuration.ReflectionHasOriginalMaxLoadDistance,
            CapturedMaxLoadDistance = configuration.ReflectionHasOriginalMaxLoadDistance
                ? configuration.ReflectionOriginalMaxLoadDistance
                : null,
            QueenActuallyDisabled = !context.RegisteredModules.Contains(QueenLunatenderOid),
            HuntsActuallyDisabled = knownHuntOids.Count > 0 && knownHuntOids.All(oid => !context.RegisteredModules.Contains(oid)),
            DisabledRegistryEntryCount = removedRegistryEntries.Count,
            RemovedLiveModuleCount = registryResult.RemovedLiveModules,
            RestoredRegistryEntryCount = registryResult.RestoredRegistryEntries,
            RegisteredModuleCount = context.RegisteredModules.Count,
            KnownHuntModuleCount = knownHuntOids.Count,
            LastAction = lastAction,
            UpdatedAtUtc = DateTime.UtcNow,
        });
        LogAvailabilityChange(lastStatus);
    }

    private IExposedPlugin? FindBmrPlugin()
    {
        if (GetBundledBossMod(pluginInterface) != null)
        {
            var owner = pluginInterface.InstalledPlugins.FirstOrDefault(plugin => plugin.InternalName == BundledHost);
            if (owner != null) return owner;
        }
        var now = DateTime.UtcNow;
        if (cachedBmrPlugin is not null && now < cachedBmrPluginExpiresUtc && LooksLikeBmr(cachedBmrPlugin))
            return cachedBmrPlugin;

        foreach (var plugin in pluginInterface.InstalledPlugins)
        {
            if (LooksLikeBmr(plugin))
            {
                cachedBmrPlugin = plugin;
                cachedBmrPluginExpiresUtc = now.AddSeconds(2);
                return plugin;
            }
        }

        cachedBmrPlugin = null;
        cachedBmrPluginExpiresUtc = DateTime.MinValue;
        return null;
    }

    private bool TryResolveContext(IExposedPlugin exposedPlugin, out BmrReflectionContext context, out string error)
    {
        context = default!;
        error = string.Empty;

        var instance = ResolveProviderInstance(exposedPlugin);
        if (instance is null)
        {
            error = "BossMod Reborn plugin instance not available yet.";
            return false;
        }

        var bossModuleManager = GetFieldValue(instance, "_bossmod");
        if (bossModuleManager is null)
        {
            error = "BossMod Reborn _bossmod manager not initialized yet.";
            return false;
        }

        var assembly = instance.GetType().Assembly;
        var registryType = assembly.GetType("BossMod.BossModuleRegistry");
        if (registryType is null)
        {
            error = "BossMod.BossModuleRegistry type not found.";
            return false;
        }

        var registeredModules = GetStaticFieldValue(registryType, "RegisteredModules") as IDictionary;
        if (registeredModules is null)
        {
            error = "BossModuleRegistry.RegisteredModules is not available.";
            return false;
        }

        var managerType = bossModuleManager.GetType();
        var config = GetStaticFieldValue(managerType, "Config");
        if (config is null)
        {
            error = "BossModuleManager.Config not available.";
            return false;
        }

        var pendingModules = GetFieldValue(bossModuleManager, "PendingModules") as IList;
        var loadedModules = GetFieldValue(bossModuleManager, "LoadedModules") as IList;
        if (pendingModules is null || loadedModules is null)
        {
            error = "BossModuleManager pending/loaded module lists not available.";
            return false;
        }

        var unloadModule = FindMethod(managerType, "UnloadModule", typeof(int));

        context = new BmrReflectionContext(
            exposedPlugin,
            instance,
            bossModuleManager,
            registeredModules,
            config,
            pendingModules,
            loadedModules,
            unloadModule);
        return true;
    }

    private RegistryApplyResult ApplyRegistryState(BmrReflectionContext context, HashSet<uint> disabledOids)
    {
        var removedRegistry = 0;
        var restoredRegistry = 0;
        var removedLive = 0;

        foreach (var (oid, info) in removedRegistryEntries.ToArray())
        {
            if (disabledOids.Contains(oid))
                continue;

            if (!context.RegisteredModules.Contains(oid))
            {
                context.RegisteredModules[oid] = info;
                restoredRegistry++;
            }

            removedRegistryEntries.Remove(oid);
            if (dutySuppressedOids.Remove(oid)) RestoreDutyActors(context, oid);
        }

        foreach (var oid in disabledOids)
        {
            if (!context.RegisteredModules.Contains(oid))
                continue;

            var info = context.RegisteredModules[oid];
            if (info is not null)
                removedRegistryEntries[oid] = info;
            context.RegisteredModules.Remove(oid);
            removedRegistry++;
        }

        if (disabledOids.Count > 0)
            removedLive = RemoveLiveModules(context, disabledOids);

        return new RegistryApplyResult(removedRegistry, restoredRegistry, removedLive);
    }

    private static void RestoreDutyActors(BmrReflectionContext context, uint oid)
    {
        var world = GetMemberValue(context.BossModuleManager, "WorldState");
        if (world is null || GetMemberValue(world, "Actors") is not IEnumerable actors) return;
        foreach (var actor in actors)
            if (actor is not null && TryGetUIntMember(actor, "OID", out var actorOid) && actorOid == oid)
                FindMethod(context.BossModuleManager.GetType(), "ActorAdded", actor.GetType())?.Invoke(context.BossModuleManager, [actor]);
    }

    private MaxLoadDistanceApplyResult ApplyMaxLoadDistanceState(BmrReflectionContext context)
    {
        if (!TryGetFloatMember(context.Config, "MaxLoadDistance", out var currentValue))
            return new MaxLoadDistanceApplyResult(null, false, false, "BMR MaxLoadDistance not available.");

        if (pendingMaxLoadDistanceRestore)
        {
            var resetValue = configuration.ReflectionHasOriginalMaxLoadDistance
                ? configuration.ReflectionOriginalMaxLoadDistance
                : DefaultFallbackMaxLoadDistance;
            resetValue = Math.Clamp(resetValue, 0.1f, DefaultFallbackMaxLoadDistance);

            var changed = SetMaxLoadDistance(context.Config, resetValue, out var notified);
            if (clearMaxLoadDistanceDesiredAfterRestore)
                configuration.ReflectionMaxLoadDistanceMinimized = false;
            configuration.ReflectionHasOriginalMaxLoadDistance = false;
            configuration.ReflectionOriginalMaxLoadDistance = DefaultFallbackMaxLoadDistance;
            configuration.Save();
            if (changed && !notified)
                FireConfigModified(context.Config);

            return new MaxLoadDistanceApplyResult(
                resetValue,
                changed,
                true,
                $"BMR MaxLoadDistance reset to {resetValue.ToString("0.###", CultureInfo.InvariantCulture)}.");
        }

        if (!configuration.ReflectionToolsEnabled || !configuration.ReflectionMaxLoadDistanceMinimized)
            return new MaxLoadDistanceApplyResult(currentValue, false, false, string.Empty);

        var minimizedValue = configuration.ReflectionMinimizedMaxLoadDistance;
        if (!float.IsFinite(minimizedValue) || minimizedValue <= 0f)
        {
            minimizedValue = DefaultMinimizedMaxLoadDistance;
            configuration.ReflectionMinimizedMaxLoadDistance = minimizedValue;
            configuration.Save();
        }

        minimizedValue = Math.Clamp(minimizedValue, 0.1f, DefaultFallbackMaxLoadDistance);
        if (!configuration.ReflectionHasOriginalMaxLoadDistance)
        {
            configuration.ReflectionOriginalMaxLoadDistance = currentValue;
            configuration.ReflectionHasOriginalMaxLoadDistance = true;
            configuration.Save();
        }

        var minimizedChanged = SetMaxLoadDistance(context.Config, minimizedValue, out var minimizedNotified);
        if (minimizedChanged && !minimizedNotified)
            FireConfigModified(context.Config);

        return new MaxLoadDistanceApplyResult(
            minimizedValue,
            minimizedChanged,
            false,
            $"BMR MaxLoadDistance minimized to {minimizedValue.ToString("0.###", CultureInfo.InvariantCulture)}.");
    }

    private int RemoveLiveModules(BmrReflectionContext context, HashSet<uint> disabledOids)
    {
        var removed = 0;

        for (var i = context.PendingModules.Count - 1; i >= 0; --i)
        {
            var module = context.PendingModules[i];
            if (module is null || !ShouldRemoveModule(module, disabledOids))
                continue;

            DisposeModule(module);
            context.PendingModules.RemoveAt(i);
            removed++;
        }

        for (var i = context.LoadedModules.Count - 1; i >= 0; --i)
        {
            var module = context.LoadedModules[i];
            if (module is null || !ShouldRemoveModule(module, disabledOids))
                continue;

            if (!TryInvokeLoadedUnload(context, i, module))
            {
                DisposeModule(module);
                context.LoadedModules.RemoveAt(i);
            }

            removed++;
        }

        return removed;
    }

    private static bool TryInvokeLoadedUnload(BmrReflectionContext context, int index, object module)
    {
        if (context.UnloadModule is null)
            return false;

        try
        {
            context.UnloadModule.Invoke(context.BossModuleManager, [index]);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool ShouldRemoveModule(object module, HashSet<uint> disabledOids)
    {
        if (TryGetModulePrimaryOid(module, out var oid) && disabledOids.Contains(oid))
            return true;

        var info = GetFieldValue(module, "Info");
        return info is not null
               && TryGetUIntMember(info, "PrimaryActorOID", out oid)
               && disabledOids.Contains(oid);
    }

    private static bool TryGetModulePrimaryOid(object module, out uint oid)
    {
        oid = 0;
        var primaryActor = GetFieldValue(module, "PrimaryActor");
        return primaryActor is not null && TryGetUIntMember(primaryActor, "OID", out oid);
    }

    private HashSet<uint> FindKnownHuntOids(IDictionary registeredModules)
    {
        var huntOids = new HashSet<uint>();
        foreach (DictionaryEntry entry in registeredModules)
        {
            if (TryConvertUInt(entry.Key, out var oid) && entry.Value is not null && IsHuntInfo(entry.Value))
                huntOids.Add(oid);
        }

        foreach (var (oid, info) in removedRegistryEntries)
        {
            if (IsHuntInfo(info))
                huntOids.Add(oid);
        }

        return huntOids;
    }

    private static bool IsHuntInfo(object info)
    {
        var category = GetMemberValue(info, "Category")?.ToString();
        var groupType = GetMemberValue(info, "GroupType")?.ToString();
        return string.Equals(category, "Hunt", StringComparison.Ordinal)
               || string.Equals(groupType, "Hunt", StringComparison.Ordinal);
    }

    private bool SetMaxLoadDistance(object config, float value, out bool notified)
    {
        notified = false;
        if (TryGetFloatMember(config, "MaxLoadDistance", out var current) && Math.Abs(current - value) < 0.001f)
            return false;

        var applied = ApplyMaxLoadDistanceViaIpc(pluginInterface, config, value);
        if (applied == false)
            throw new InvalidOperationException("BMR MaxLoadDistance configuration IPC failed or its live readback did not match.");
        if (applied == true)
        {
            notified = true;
            return true;
        }
        if (TrySetMember(config, "MaxLoadDistance", value))
            return true;

        lastAction = "BMR MaxLoadDistance member not writable.";
        return false;
    }

    internal static bool? ApplyMaxLoadDistanceViaIpc(IDalamudPluginInterface ipc, object config, float value)
    {
        var loaded = ipc.InstalledPlugins.Where(p => p.IsLoaded && p.InternalName is "BossMod" or "BossModReborn" or "GmcBossMod").ToArray();
        if (loaded.Length == 0 ? GetBundledBossMod(ipc) == null
            : loaded.Length != 1 || loaded[0].InternalName is not ("BossModReborn" or "GmcBossMod"))
            return null;
        var call = ipc.GetIpcSubscriber<List<string>, bool, List<string>>("BossMod.Configuration");
        if (!call.HasFunction)
            return null;
        var result = call.InvokeFunc([config.GetType().Name, "MaxLoadDistance", value.ToString("R", CultureInfo.InvariantCulture)], true);
        return result is { Count: 0 } && TryGetFloatMember(config, "MaxLoadDistance", out var readback)
            && Math.Abs(readback - value) < 0.001f;
    }

    private void FireConfigModified(object config)
    {
        try
        {
            // Avoid retaining provider config types after a reload.
            const BindingFlags members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var type = config.GetType();
            var modified = type.GetField("Modified", members)?.GetValue(config)
                           ?? type.GetProperty("Modified", members)?.GetValue(config);
            var fire = modified?.GetType().GetMethod("Fire", members, binder: null, Type.EmptyTypes, modifiers: null);
            fire?.Invoke(modified, null);
        }
        catch (Exception ex)
        {
            lastAction = $"BMR config Modified.Fire failed: {ex.Message}";
            log.Warning(ex, "[ADS] BMR reflection could not fire config Modified event.");
        }
    }

    private BmrReflectionStatus BuildDisabledStatus(string state)
    {
        var exposedPlugin = FindBmrPlugin();
        return new BmrReflectionStatus
        {
            ToolsEnabled = configuration.ReflectionToolsEnabled,
            BmrInstalled = exposedPlugin is not null,
            BmrLoaded = exposedPlugin?.IsLoaded == true,
            BmrName = exposedPlugin?.Name ?? string.Empty,
            BmrInternalName = exposedPlugin?.InternalName ?? string.Empty,
            BmrVersion = exposedPlugin?.Version?.ToString(),
            ReflectionReady = false,
            ReflectionState = state,
            QueenDesiredDisabled = configuration.ReflectionQueenLunatenderDisabled,
            HuntsDesiredDisabled = configuration.ReflectionHuntsDisabled,
            MaxLoadDistanceDesiredMinimized = configuration.ReflectionMaxLoadDistanceMinimized,
            MinimizedMaxLoadDistance = configuration.ReflectionMinimizedMaxLoadDistance,
            HasCapturedMaxLoadDistance = configuration.ReflectionHasOriginalMaxLoadDistance,
            CapturedMaxLoadDistance = configuration.ReflectionHasOriginalMaxLoadDistance
                ? configuration.ReflectionOriginalMaxLoadDistance
                : null,
            LastAction = lastAction,
            UpdatedAtUtc = DateTime.UtcNow,
        };
    }

    private BmrReflectionStatus BuildUnavailableStatus(IExposedPlugin? exposedPlugin, bool bmrLoaded, string error)
        => new()
        {
            ToolsEnabled = configuration.ReflectionToolsEnabled,
            BmrInstalled = exposedPlugin is not null,
            BmrLoaded = bmrLoaded,
            BmrName = exposedPlugin?.Name ?? string.Empty,
            BmrInternalName = exposedPlugin?.InternalName ?? string.Empty,
            BmrVersion = exposedPlugin?.Version?.ToString(),
            ReflectionReady = false,
            ReflectionState = "unavailable",
            Error = error,
            QueenDesiredDisabled = configuration.ReflectionQueenLunatenderDisabled,
            HuntsDesiredDisabled = configuration.ReflectionHuntsDisabled,
            MaxLoadDistanceDesiredMinimized = configuration.ReflectionMaxLoadDistanceMinimized,
            MinimizedMaxLoadDistance = configuration.ReflectionMinimizedMaxLoadDistance,
            HasCapturedMaxLoadDistance = configuration.ReflectionHasOriginalMaxLoadDistance,
            CapturedMaxLoadDistance = configuration.ReflectionHasOriginalMaxLoadDistance
                ? configuration.ReflectionOriginalMaxLoadDistance
                : null,
            LastAction = lastAction,
            UpdatedAtUtc = DateTime.UtcNow,
        };

    private void SetStatusLocked(BmrReflectionStatus status)
        => lastStatus = status;

    private void LogAvailabilityChange(BmrReflectionStatus status)
    {
        var key = $"{status.ToolsEnabled}|{status.BmrInstalled}|{status.BmrLoaded}|{status.ReflectionReady}|{status.ReflectionState}|{status.Error}";
        if (string.Equals(key, lastAvailabilityKey, StringComparison.Ordinal))
            return;

        lastAvailabilityKey = key;
        log.Information($"[ADS] BMR reflection status changed: enabled={status.ToolsEnabled}, installed={status.BmrInstalled}, loaded={status.BmrLoaded}, ready={status.ReflectionReady}, state={status.ReflectionState}, error={status.Error ?? "(none)"}");
    }

    private T MeasureReflection<T>(string section, Func<T> action)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            return action();
        }
        finally
        {
            stopwatch.Stop();
            RecordReflectionSection(section, stopwatch.Elapsed.TotalMilliseconds);
        }
    }

    private void RecordReflectionSection(string section, double elapsedMs)
    {
        if (elapsedMs <= slowestReflectionSectionMs)
            return;

        slowestReflectionSection = section;
        slowestReflectionSectionMs = elapsedMs;
    }

    private void ReportSlowReflectionUpdateLocked(double elapsedMs)
    {
        if (elapsedMs < SlowReflectionLogThresholdMs)
            return;

        var now = DateTime.UtcNow;
        if (now < nextSlowReflectionLogUtc)
            return;

        nextSlowReflectionLogUtc = now.AddSeconds(5);
        log.Warning(
            "[ADS][HITCH] BMR reflection slow elapsedMs={ElapsedMs:0.0}; slowSection={SlowSection}; slowSectionMs={SlowSectionMs:0.0}; state={State}; pendingRegistryRestore={PendingRegistryRestore}; pendingMaxLoadDistanceRestore={PendingMaxLoadDistanceRestore}.",
            elapsedMs,
            slowestReflectionSection,
            slowestReflectionSectionMs,
            lastStatus.ReflectionState,
            pendingRegistryRestore,
            pendingMaxLoadDistanceRestore);
    }

    private static bool LooksLikeBmr(IExposedPlugin plugin)
    {
        var name = plugin.Name ?? string.Empty;
        var internalName = plugin.InternalName ?? string.Empty;

        return string.Equals(name, "BossMod Reborn", StringComparison.OrdinalIgnoreCase)
               || string.Equals(name, "BossModReborn", StringComparison.OrdinalIgnoreCase)
               || string.Equals(internalName, "BossModReborn", StringComparison.OrdinalIgnoreCase)
               || string.Equals(internalName, "GmcBossMod", StringComparison.OrdinalIgnoreCase)
               || string.Equals(internalName, "BossmodReborn", StringComparison.OrdinalIgnoreCase)
               || (name.Contains("BossMod", StringComparison.OrdinalIgnoreCase)
                   && name.Contains("Reborn", StringComparison.OrdinalIgnoreCase));
    }

    private static object? GetLocalPlugin(IExposedPlugin exposedPlugin)
    {
        var type = exposedPlugin.GetType();
        var field = FindField(type, "<plugin>P")
                    ?? FindField(type, "plugin")
                    ?? FindFields(type).FirstOrDefault(fieldInfo => fieldInfo.FieldType.FullName?.Contains("LocalPlugin", StringComparison.Ordinal) == true);
        return field?.GetValue(exposedPlugin);
    }

    private static void DisposeModule(object module)
    {
        if (module is IDisposable disposable)
            disposable.Dispose();
    }

    private static object? GetFieldValue(object instance, string name)
        => FindField(instance.GetType(), name)?.GetValue(instance);

    private static object? GetStaticFieldValue(Type type, string name)
        => FindField(type, name)?.GetValue(null);

    private static object? GetMemberValue(object instance, string name)
    {
        var type = instance.GetType();
        var field = FindField(type, name);
        if (field is not null)
            return field.GetValue(instance);

        var property = FindProperty(type, name);
        return property?.GetValue(instance);
    }

    private static bool TrySetMember(object instance, string name, object value)
    {
        var type = instance.GetType();
        var field = FindField(type, name);
        if (field is not null)
        {
            field.SetValue(instance, value);
            return true;
        }

        var property = FindProperty(type, name);
        if (property?.CanWrite == true)
        {
            property.SetValue(instance, value);
            return true;
        }

        return false;
    }

    private static bool TryGetFloatMember(object instance, string name, out float value)
    {
        value = 0f;
        var raw = GetMemberValue(instance, name);
        if (raw is null)
            return false;

        try
        {
            value = Convert.ToSingle(raw, CultureInfo.InvariantCulture);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryGetUIntMember(object instance, string name, out uint value)
    {
        value = 0;
        var raw = GetMemberValue(instance, name);
        return TryConvertUInt(raw, out value);
    }

    private static bool TryConvertUInt(object? raw, out uint value)
    {
        value = 0;
        if (raw is null)
            return false;

        try
        {
            value = Convert.ToUInt32(raw, CultureInfo.InvariantCulture);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static FieldInfo? FindField(Type type, string name)
    {
        var key = (type, name);
        lock (ReflectionMetadataLock)
        {
            if (FieldCache.TryGetValue(key, out var cached))
                return cached;
        }

        var field = FindFields(type).FirstOrDefault(field => string.Equals(field.Name, name, StringComparison.Ordinal));
        lock (ReflectionMetadataLock)
            FieldCache[key] = field;
        return field;
    }

    private static IEnumerable<FieldInfo> FindFields(Type type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            foreach (var field in current.GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                yield return field;
        }
    }

    private static PropertyInfo? FindProperty(Type type, string name)
    {
        var key = (type, name);
        lock (ReflectionMetadataLock)
        {
            if (PropertyCache.TryGetValue(key, out var cached))
                return cached;
        }

        for (var current = type; current is not null; current = current.BaseType)
        {
            var property = current.GetProperty(name, BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (property is not null)
            {
                lock (ReflectionMetadataLock)
                    PropertyCache[key] = property;
                return property;
            }
        }

        lock (ReflectionMetadataLock)
            PropertyCache[key] = null;
        return null;
    }

    private static MethodInfo? FindMethod(Type type, string name, params Type[] parameterTypes)
    {
        var signature = string.Join("|", parameterTypes.Select(parameterType => parameterType.FullName ?? parameterType.Name));
        var key = (type, name, signature);
        lock (ReflectionMetadataLock)
        {
            if (MethodCache.TryGetValue(key, out var cached))
                return cached;
        }

        for (var current = type; current is not null; current = current.BaseType)
        {
            var method = current.GetMethod(
                name,
                BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                binder: null,
                types: parameterTypes,
                modifiers: null);
            if (method is not null)
            {
                lock (ReflectionMetadataLock)
                    MethodCache[key] = method;
                return method;
            }
        }

        lock (ReflectionMetadataLock)
            MethodCache[key] = null;
        return null;
    }

    private sealed record BmrReflectionContext(
        IExposedPlugin ExposedPlugin,
        object Instance,
        object BossModuleManager,
        IDictionary RegisteredModules,
        object Config,
        IList PendingModules,
        IList LoadedModules,
        MethodInfo? UnloadModule);

    private readonly record struct RegistryApplyResult(
        int RemovedRegistryEntries,
        int RestoredRegistryEntries,
        int RemovedLiveModules)
    {
        public bool AnyChanged => RemovedRegistryEntries > 0 || RestoredRegistryEntries > 0 || RemovedLiveModules > 0;
    }

    private readonly record struct MaxLoadDistanceApplyResult(
        float? CurrentValue,
        bool Changed,
        bool ResetApplied,
        string Action);
}
