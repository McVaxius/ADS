using System.Globalization;
using System.Runtime.InteropServices;
using ADS.Models;
using Dalamud.Game;
using Dalamud.Game.Command;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.Exd;
using Lumina.Excel.Sheets;

namespace ADS.Services;

public sealed class LootAutomationService
{
    private const string RollSignature = "41 83 F8 ?? 0F 83 ?? ?? ?? ?? 48 89 5C 24 08";
    private const uint FixedContentsCofferAction = 29153;
    private static readonly TimeSpan RestoreCooldown = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan SameLootRetryDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SignatureRetryCooldown = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LootDiagnosticCooldown = TimeSpan.FromSeconds(10);
    private static readonly InventoryType[] UniqueLootContainers =
    [
        .. GearCleanupPolicy.Bags,
        InventoryType.EquippedItems,
        .. GearCleanupPolicy.Armoury,
        InventoryType.ArmorySoulCrystal,
        InventoryType.ArmoryWaist,
    ];

    private readonly IDataManager dataManager;
    private readonly ICommandManager commandManager;
    private readonly ISigScanner sigScanner;
    private readonly Func<string, string> searchCurrentCharacterItemsJson;
    private readonly Func<string, string> searchCharacterStorageItemsJson;
    private readonly Func<ulong> currentContentId;
    private readonly Configuration configuration;
    private readonly IPluginLog log;
    private readonly Dictionary<uint, uint[]> fadedCopyResultCache = [];
    private readonly Dictionary<string, DateTime> nextDiagnosticLogUtcByKey = [];

    private RollItemRaw? rollItemRaw;
    private string activeOwnershipKey = string.Empty;
    private bool lazyLootDisabledForOwnership;
    private DateTime nextRestoreAttemptUtc = DateTime.MinValue;
    private DateTime nextSignatureScanUtc = DateTime.MinValue;
    private DateTime nextFailureLogUtc = DateTime.MinValue;
    private uint lastAttemptItemId;
    private uint lastAttemptIndex;
    private RollResult lastAttemptResult = RollResult.UnAwarded;
    private DateTime lastAttemptUtc = DateTime.MinValue;
    internal Func<LootRollMode>? QueryEffectiveMode { get; set; }
    private LootRollMode EffectiveMode => QueryEffectiveMode?.Invoke() ?? configuration.LootMode;

    public LootAutomationService(
        IDataManager dataManager,
        ICommandManager commandManager,
        ISigScanner sigScanner,
        Func<string, string> searchCurrentCharacterItemsJson,
        Func<string, string> searchCharacterStorageItemsJson,
        Func<ulong> currentContentId,
        Configuration configuration,
        IPluginLog log)
    {
        this.dataManager = dataManager;
        this.commandManager = commandManager;
        this.sigScanner = sigScanner;
        this.searchCurrentCharacterItemsJson = searchCurrentCharacterItemsJson;
        this.searchCharacterStorageItemsJson = searchCharacterStorageItemsJson;
        this.currentContentId = currentContentId;
        this.configuration = configuration;
        this.log = log;
    }

    private unsafe delegate bool RollItemRaw(Loot* loot, RollResult option, uint lootItemIndex);

    private enum RegistrableCategory
    {
        Mount,
        Minion,
        FashionAccessory,
        Facewear,
        OrchestrionRoll,
        FadedOrchestrionCopy,
        EmoteHairstyle,
        Barding,
        TripleTriadCard,
    }

    public string Status { get; private set; } = "Loot off.";

    public bool IsActive
        => EffectiveMode != LootRollMode.Off;

    public void Update(DutyContextSnapshot context, OwnershipMode ownershipMode)
    {
        if (EffectiveMode == LootRollMode.Off)
        {
            ResetOwnershipLatch();
            Status = "Loot off.";
            return;
        }

        if (!context.IsLoggedIn)
        {
            ResetOwnershipLatch();
            Status = "Loot waiting for login.";
            return;
        }

        var ownsStartOrLeaveFlow = IsOwnedOrLeaving(ownershipMode);
        var safeForLoot = IsSafeForLoot(context);
        var needGreedVisible = GameInteractionHelper.IsAddonVisible("NeedGreed");
        var notificationLootVisible = GameInteractionHelper.IsAddonVisible("_NotificationLoot");
        var visibleLootPresent = needGreedVisible || notificationLootVisible;
        var visibleLootAssistEligible = safeForLoot && visibleLootPresent;

        if (!ownsStartOrLeaveFlow && !visibleLootAssistEligible)
        {
            ResetOwnershipLatch(resetAttempts: !visibleLootPresent);
            if (visibleLootPresent)
            {
                Status = "Loot visible; waiting for stable game state.";
                LogLootDiagnostic(
                    "unsafe-visible-loot",
                    $"Loot visible outside ADS ownership but game state is unsafe; needGreed={needGreedVisible}, notificationLoot={notificationLootVisible}, territory={context.TerritoryTypeId.ToString(CultureInfo.InvariantCulture)}, cfc={context.ContentFinderConditionId.ToString(CultureInfo.InvariantCulture)}.");
            }
            else
            {
                Status = "Loot waiting for ADS ownership or visible loot.";
            }

            return;
        }

        if (ownsStartOrLeaveFlow)
            EnsureOwnershipLatch(context);
        else
            ResetOwnershipLatch(resetAttempts: false);

        if (ownsStartOrLeaveFlow && context.InInstancedDuty)
            EnsureLazyLootDisabledForOwnership();

        if (!safeForLoot)
        {
            Status = "Loot armed; waiting for stable game state.";
            if (visibleLootPresent)
            {
                LogLootDiagnostic(
                    "unsafe-owned-loot",
                    $"Loot visible during ADS ownership but game state is unsafe; needGreed={needGreedVisible}, notificationLoot={notificationLootVisible}, territory={context.TerritoryTypeId.ToString(CultureInfo.InvariantCulture)}, cfc={context.ContentFinderConditionId.ToString(CultureInfo.InvariantCulture)}.");
            }

            return;
        }

        if (!ownsStartOrLeaveFlow)
        {
            LogLootDiagnostic(
                "visible-loot-assist",
                $"Visible loot assist active outside ADS ownership; mode={EffectiveMode}, needGreed={needGreedVisible}, notificationLoot={notificationLootVisible}, territory={context.TerritoryTypeId.ToString(CultureInfo.InvariantCulture)}, cfc={context.ContentFinderConditionId.ToString(CultureInfo.InvariantCulture)}.");
        }

        if (!needGreedVisible)
        {
            var restoreAttempted = false;
            if (notificationLootVisible)
            {
                restoreAttempted = true;
                if (TryRestoreMinimizedLoot())
                    needGreedVisible = GameInteractionHelper.IsAddonVisible("NeedGreed");
            }

            if (!needGreedVisible)
            {
                if (!restoreAttempted)
                    Status = $"Loot {EffectiveMode}; waiting for loot window.";
                return;
            }
        }

        var now = DateTime.UtcNow;
        if (!TryGetNextLootItem(now, out var index, out var lootItem, out var blockedDuplicateItemId))
        {
            if (blockedDuplicateItemId != 0)
            {
                var duplicateName = TryGetItem(blockedDuplicateItemId, out var duplicateItem)
                    ? duplicateItem.Name.ToString()
                    : $"item {blockedDuplicateItemId.ToString(CultureInfo.InvariantCulture)}";
                Status = $"Loot {EffectiveMode}; waiting {GetRemainingSeconds(lastAttemptUtc + SameLootRetryDelay):0.0}s to retry {duplicateName}.";
                return;
            }

            ResetAttemptState();
            Status = $"Loot {EffectiveMode}; NeedGreed visible but no eligible loot rows.";
            return;
        }

        var itemId = NormalizeItemId(lootItem.ItemId);
        var hasItem = TryGetItem(itemId, out var item);
        var itemName = hasItem ? item.Name.ToString() : $"item {itemId.ToString(CultureInfo.InvariantCulture)}";
        var decision = hasItem
            ? ResolveDecision(lootItem, itemId, item)
            : ResolveMissingItemDecision(lootItem);
        var emptySlots = ReadMainBagEmptySlots();
        decision = decision with
        {
            Result = ApplyInventoryCapacity(decision.Result, emptySlots),
            Reason = $"beforeCapacity=({decision.Reason}), mainBagEmptySlots={emptySlots?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}, final={FormatRollResult(ApplyInventoryCapacity(decision.Result, emptySlots))}",
        };
        if (TryRoll(decision.Result, index))
        {
            lastAttemptItemId = itemId;
            lastAttemptIndex = index;
            lastAttemptResult = decision.Result;
            lastAttemptUtc = now;
            Status = $"Loot {EffectiveMode}; {FormatRollResult(decision.Result)} {itemName}.";
            log.Information(
                $"[ADS][Loot] Rolled {FormatRollResult(decision.Result)} on {EscapeLogText(itemName)} ({itemId}) slot={index.ToString(CultureInfo.InvariantCulture)}; {decision.Reason}");
            return;
        }

        Status = $"Loot {EffectiveMode}; failed to roll {itemName}.";
        LogRollFailure(itemId, index, "native roll call failed");
    }

    private void EnsureOwnershipLatch(DutyContextSnapshot context)
    {
        var key = $"{context.TerritoryTypeId.ToString(CultureInfo.InvariantCulture)}:{context.ContentFinderConditionId.ToString(CultureInfo.InvariantCulture)}";
        if (string.Equals(activeOwnershipKey, key, StringComparison.Ordinal))
            return;

        activeOwnershipKey = key;
        lazyLootDisabledForOwnership = false;
        ResetAttemptState();
    }

    private void ResetOwnershipLatch(bool resetAttempts = true)
    {
        activeOwnershipKey = string.Empty;
        lazyLootDisabledForOwnership = false;
        if (resetAttempts)
            ResetAttemptState();
    }

    private void EnsureLazyLootDisabledForOwnership()
    {
        if (lazyLootDisabledForOwnership)
            return;

        lazyLootDisabledForOwnership = true;
        if (GameInteractionHelper.TrySendChatCommand(commandManager, "/xldisableplugin lazyloot", log))
        {
            log.Information("[ADS][Loot] Disabled LazyLoot for this ADS-owned duty.");
            return;
        }

        log.Warning("[ADS][Loot] Failed to send /xldisableplugin lazyloot for this ADS-owned duty.");
    }

    private bool TryRestoreMinimizedLoot()
    {
        if (EffectiveMode == LootRollMode.Off)
            return false;
        var now = DateTime.UtcNow;
        if (now < nextRestoreAttemptUtc)
        {
            Status = $"Loot {EffectiveMode}; minimized loot restore cooling down.";
            return false;
        }

        nextRestoreAttemptUtc = now + RestoreCooldown;
        if (EffectiveMode != LootRollMode.Off && GameInteractionHelper.TryFireAddonCallback("_Notification", true, 0, 2))
        {
            Status = "Loot notification restored; waiting for NeedGreed.";
            LogLootDiagnostic("restore-minimized-loot", "Restored minimized loot via _Notification true 0 2.");
            return true;
        }

        Status = "Loot notification visible; restore callback failed.";
        LogLootDiagnostic("restore-minimized-loot-failed", "Failed minimized loot restore via _Notification true 0 2.", warning: true);
        return false;
    }

    private RollDecision ResolveMissingItemDecision(LootItem lootItem)
    {
        var baseDesired = MapBaseMode(EffectiveMode);
        var hardCap = GetHardCap(lootItem);
        var final = ResultMerge(baseDesired, hardCap);
        var reason =
            $"base={EffectiveMode}/{FormatRollResult(baseDesired)}, " +
            $"registrable=unknown(itemSheet=missing), " +
            $"needMissing={configuration.LootRegistrableNeedingEnabled}, " +
            $"glamour=unknown(itemSheet=missing), " +
            $"glamourNeedMissing={configuration.LootGlamourNeedingEnabled}, " +
            $"override=none(itemSheet=missing), " +
            $"rollStateCap={FormatRollResult(GetRollStateCap(lootItem))}, " +
            $"lootModeCap={FormatRollResult(GetLootModeCap(lootItem))}, " +
            $"liveCap={FormatRollResult(hardCap)}, " +
            $"final={FormatRollResult(final)}";
        return new RollDecision(final, reason);
    }

    private RollDecision ResolveDecision(LootItem lootItem, uint itemId, Item item)
    {
        var baseDesired = MapBaseMode(EffectiveMode);
        var desired = baseDesired;
        var registrableReason = "not-registrable";
        var glamourReason = item.EquipSlotCategory.RowId == 0 ? "not-equippable" : "disabled";
        var overrideReason = "none(not-registrable)";

        if (TryClassifyRegistrable(itemId, item, out var category, out var categoryLabel, out var registrationItemIds))
        {
            var categoryEnabled = IsCategoryEnabled(category);
            var inventoryCount = GetInventoryCount(itemId);
            var alreadyRegistered = IsAlreadyRegistered(itemId, registrationItemIds);
            var ownership = inventoryCount > 0 || alreadyRegistered ? AethertekUI.Dalamud.XaItemOwnershipState.Owned
                : ResolveItemOwnership(itemId, requiresRegistration: true, out _);
            var owned = ownership == AethertekUI.Dalamud.XaItemOwnershipState.Owned;
            var ownershipKnown = ownership != AethertekUI.Dalamud.XaItemOwnershipState.Unknown;
            var missing = ownership == AethertekUI.Dalamud.XaItemOwnershipState.Missing;
            desired = MissingDesired(desired, categoryEnabled && configuration.LootRegistrableNeedingEnabled, ownership);

            if (categoryEnabled && missing && configuration.LootRegistrableNeedingEnabled)
            {
                overrideReason = "need-missing";
            }
            else if (!categoryEnabled)
            {
                overrideReason = "none(category-disabled)";
            }
            else if (missing)
            {
                overrideReason = "none(need-missing-disabled)";
            }
            else if (owned)
            {
                overrideReason = "none(owned)";
            }
            else
            {
                overrideReason = "none(ownership-unknown)";
            }

            registrableReason =
                $"{categoryLabel}, categoryEnabled={categoryEnabled}, " +
                $"inventory={inventoryCount.ToString(CultureInfo.InvariantCulture)}, " +
                $"registered={alreadyRegistered}, ownershipKnown={ownershipKnown}, owned={owned}, missing={missing}";
        }

        if (configuration.LootGlamourNeedingEnabled && item.EquipSlotCategory.RowId != 0)
        {
            var ownership = ResolveItemOwnership(itemId, requiresRegistration: false, out glamourReason);
            desired = MissingDesired(desired, configuration.LootGlamourNeedingEnabled, ownership);
            if (ownership == AethertekUI.Dalamud.XaItemOwnershipState.Missing)
            {
                overrideReason = "need-missing-glamour";
            }
        }

        var rollStateCap = GetRollStateCap(lootItem);
        var lootModeCap = GetLootModeCap(lootItem);
        var hardCap = ResultMerge(rollStateCap, lootModeCap);
        var uniqueOwnedCap = item.IsUnique
            && (GetInventoryCount(itemId) > 0 || HasLiveUniqueItem(itemId) || IsItemActionUnlocked(itemId));
        var ownedCofferContent = !uniqueOwnedCap && hardCap != RollResult.Passed && item.IsUnique
            ? FindOwnedArmCofferContent(item) : 0u;
        if (uniqueOwnedCap || ownedCofferContent != 0)
            hardCap = RollResult.Passed;

        var final = ResultMerge(desired, hardCap);
        var reason =
            $"base={EffectiveMode}/{FormatRollResult(baseDesired)}, " +
            $"registrable={registrableReason}, " +
            $"needMissing={configuration.LootRegistrableNeedingEnabled}, " +
            $"glamour={glamourReason}, " +
            $"glamourNeedMissing={configuration.LootGlamourNeedingEnabled}, " +
            $"override={overrideReason}, " +
            $"desired={FormatRollResult(desired)}, " +
            $"rollStateCap={FormatRollResult(rollStateCap)}, " +
            $"lootModeCap={FormatRollResult(lootModeCap)}, " +
            $"uniqueOwnedCap={uniqueOwnedCap}, " +
            $"ownedCofferContent={ownedCofferContent}, " +
            $"liveCap={FormatRollResult(hardCap)}, " +
            $"final={FormatRollResult(final)}";
        return new RollDecision(final, reason);
    }

    internal static RollResult MissingDesired(RollResult configured, bool enabled, AethertekUI.Dalamud.XaItemOwnershipState ownership)
        => enabled && ownership == AethertekUI.Dalamud.XaItemOwnershipState.Missing ? RollResult.Needed : configured;

    internal static RollResult ApplyInventoryCapacity(RollResult desired, int? emptySlots)
        => emptySlots == 0 ? RollResult.Passed : desired;

    private static unsafe int? ReadMainBagEmptySlots()
    {
        try
        {
            var inventory = InventoryManager.Instance();
            if (inventory == null)
                return null;
            foreach (var type in new[] { InventoryType.Inventory1, InventoryType.Inventory2,
                         InventoryType.Inventory3, InventoryType.Inventory4 })
            {
                var bag = inventory->GetInventoryContainer(type);
                if (bag == null || !bag->IsLoaded || bag->Items == null || bag->Size != 35)
                    return null;
            }
            return checked((int)inventory->GetEmptySlotsInBag());
        }
        catch { return null; }
    }

    private AethertekUI.Dalamud.XaItemOwnershipState ResolveItemOwnership(uint itemId, bool requiresRegistration, out string reason)
    {
        var contentId = currentContentId();
        var inventory = ReadOwnershipCount(itemId, contentId);
        var registered = ReadItemActionUnlocked(itemId);
        var nativeOwned = inventory > 0 || registered == true;
        if (nativeOwned) { reason = "owned(native inventory/registration)"; return AethertekUI.Dalamud.XaItemOwnershipState.Owned; }
        try
        {
            var storage = AethertekUI.Dalamud.XaItemOwnership.QueryStates(searchCurrentCharacterItemsJson,
                searchCharacterStorageItemsJson, new[] { itemId }, contentId, DateTimeOffset.UtcNow).GetValueOrDefault(itemId);
            var ownership = AethertekUI.Dalamud.XaItemOwnership.Resolve(nativeOwned,
                inventory == 0 && (!requiresRegistration || registered == false), storage);
            if (ownership != AethertekUI.Dalamud.XaItemOwnershipState.Unknown)
            {
                reason = ownership == AethertekUI.Dalamud.XaItemOwnershipState.Owned
                    ? "owned(current-character XA Database storage)" : "missing(no native or recorded storage copy)";
                return ownership;
            }
            return PreserveBaseForGlamour(itemId, "current character identity is unavailable", out reason);
        }
        catch (Exception ex)
        {
            return PreserveBaseForGlamour(itemId, $"IPC failure ({ex.GetType().Name})", out reason);
        }
    }

    private AethertekUI.Dalamud.XaItemOwnershipState PreserveBaseForGlamour(uint itemId, string detail, out string reason)
    {
        reason = $"unavailable({detail})";
        LogLootDiagnostic(
            "xa-database-glamour",
            $"XA Database glamour ownership is unavailable for item {itemId.ToString(CultureInfo.InvariantCulture)}: {detail}; preserving configured loot mode.",
            warning: true);
        return AethertekUI.Dalamud.XaItemOwnershipState.Unknown;
    }

    private bool TryClassifyRegistrable(
        uint itemId,
        Item item,
        out RegistrableCategory category,
        out string label,
        out IReadOnlyList<uint> registrationItemIds)
    {
        registrationItemIds = [itemId];
        if (IsFadedOrchestrionCopy(item))
        {
            category = RegistrableCategory.FadedOrchestrionCopy;
            label = "faded orchestrion copy";
            registrationItemIds = GetFadedCopyResultIds(itemId, item);
            return true;
        }

        var actionId = GetItemActionId(item);
        (category, label) = actionId switch
        {
            1322 => (RegistrableCategory.Mount, "mount"),
            853 => (RegistrableCategory.Minion, "minion"),
            20086 => (RegistrableCategory.FashionAccessory, "fashion accessory"),
            37312 => (RegistrableCategory.Facewear, "facewear"),
            25183 => (RegistrableCategory.OrchestrionRoll, "orchestrion roll"),
            2633 => (RegistrableCategory.EmoteHairstyle, "emote/hairstyle"),
            1013 => (RegistrableCategory.Barding, "barding"),
            3357 => (RegistrableCategory.TripleTriadCard, "Triple Triad card"),
            _ => (default, string.Empty),
        };

        return !string.IsNullOrWhiteSpace(label);
    }

    private bool IsCategoryEnabled(RegistrableCategory category)
        => category switch
        {
            RegistrableCategory.Mount => configuration.LootRegistrableMountsEnabled,
            RegistrableCategory.Minion => configuration.LootRegistrableMinionsEnabled,
            RegistrableCategory.FashionAccessory => configuration.LootRegistrableFashionAccessoriesEnabled,
            RegistrableCategory.Facewear => configuration.LootRegistrableFacewearEnabled,
            RegistrableCategory.OrchestrionRoll => configuration.LootRegistrableOrchestrionRollsEnabled,
            RegistrableCategory.FadedOrchestrionCopy => configuration.LootRegistrableFadedOrchestrionCopiesEnabled,
            RegistrableCategory.EmoteHairstyle => configuration.LootRegistrableEmotesHairstylesEnabled,
            RegistrableCategory.Barding => configuration.LootRegistrableBardingsEnabled,
            RegistrableCategory.TripleTriadCard => configuration.LootRegistrableTripleTriadCardsEnabled,
            _ => false,
        };

    private uint[] GetFadedCopyResultIds(uint itemId, Item item)
    {
        if (fadedCopyResultCache.TryGetValue(itemId, out var cached))
            return cached;

        var results = Array.Empty<uint>();
        try
        {
            var recipes = dataManager.GetExcelSheet<Recipe>();
            results = recipes
                .Where(recipe => recipe.Ingredient.Any(ingredient => ingredient.RowId == item.RowId))
                .Select(recipe => recipe.ItemResult.RowId)
                .Where(rowId => rowId != 0)
                .Distinct()
                .ToArray();
        }
        catch (Exception ex)
        {
            log.Warning(ex, $"[ADS][Loot] Failed to resolve faded orchestrion copy recipe for item {itemId}.");
        }

        fadedCopyResultCache[itemId] = results;
        return results;
    }

    private static RollResult GetHardCap(LootItem lootItem)
        => ResultMerge(GetRollStateCap(lootItem), GetLootModeCap(lootItem));

    private static RollResult GetRollStateCap(LootItem lootItem)
        => lootItem.RollState switch
        {
            RollState.UpToNeed => RollResult.Needed,
            RollState.UpToGreed => RollResult.Greeded,
            _ => RollResult.Passed,
        };

    private static RollResult GetLootModeCap(LootItem lootItem)
        => lootItem.LootMode switch
        {
            FFXIVClientStructs.FFXIV.Client.Game.UI.LootMode.Normal => RollResult.Needed,
            FFXIVClientStructs.FFXIV.Client.Game.UI.LootMode.GreedOnly => RollResult.Greeded,
            _ => RollResult.Passed,
        };

    private unsafe bool TryGetNextLootItem(DateTime now, out uint index, out LootItem lootItem, out uint blockedDuplicateItemId)
    {
        blockedDuplicateItemId = 0;
        var loot = Loot.Instance();
        if (loot == null)
        {
            index = 0;
            lootItem = default;
            return false;
        }

        var span = loot->Items;
        for (index = 0; index < span.Length; index++)
        {
            lootItem = span[(int)index];
            lootItem.ItemId = NormalizeItemId(lootItem.ItemId);

            if (lootItem.ChestObjectId is 0 or 0xE0000000)
                continue;
            if (lootItem.RollResult != RollResult.UnAwarded)
                continue;
            if (lootItem.RollState is RollState.Rolled or RollState.Unavailable or RollState.Unknown)
                continue;
            if (lootItem.ItemId == 0)
                continue;
            if (lootItem.LootMode is FFXIVClientStructs.FFXIV.Client.Game.UI.LootMode.LootMasterGreedOnly
                or FFXIVClientStructs.FFXIV.Client.Game.UI.LootMode.Unavailable)
            {
                continue;
            }

            if (IsSameLootAttempt(lootItem.ItemId, index) && now - lastAttemptUtc < SameLootRetryDelay)
            {
                blockedDuplicateItemId = lootItem.ItemId;
                continue;
            }

            return true;
        }

        lootItem = default;
        return false;
    }

    private unsafe bool TryRoll(RollResult result, uint index)
    {
        try
        {
            if (EffectiveMode == LootRollMode.Off)
                return false;
            if (rollItemRaw == null)
            {
                var now = DateTime.UtcNow;
                if (now < nextSignatureScanUtc)
                    return false;

                nextSignatureScanUtc = now + SignatureRetryCooldown;
                rollItemRaw = Marshal.GetDelegateForFunctionPointer<RollItemRaw>(sigScanner.ScanText(RollSignature));
            }

            var loot = Loot.Instance();
            return loot != null && EffectiveMode != LootRollMode.Off && rollItemRaw.Invoke(loot, result, index);
        }
        catch (Exception ex)
        {
            rollItemRaw = null;
            LogNativeRollException(ex);
            return false;
        }
    }

    private bool TryGetItem(uint itemId, out Item item)
    {
        var sheet = dataManager.GetExcelSheet<Item>();
        return sheet.TryGetRow(itemId, out item);
    }

    private static RollResult MapBaseMode(LootRollMode mode)
        => mode switch
        {
            LootRollMode.Need => RollResult.Needed,
            LootRollMode.Greed => RollResult.Greeded,
            LootRollMode.Pass => RollResult.Passed,
            _ => RollResult.Passed,
        };

    internal static RollResult ResultMerge(params RollResult[] results)
        => results.Max() switch
        {
            RollResult.Needed => RollResult.Needed,
            RollResult.Greeded => RollResult.Greeded,
            _ => RollResult.Passed,
        };

    private int GetInventoryCount(uint itemId) => ReadInventoryCount(itemId).GetValueOrDefault();

    private static unsafe int? ReadInventoryCount(uint itemId)
    {
        try
        {
            var inventory = InventoryManager.Instance();
            return inventory == null ? null : inventory->GetInventoryItemCount(itemId);
        }
        catch
        {
            return null;
        }
    }

    private uint FindOwnedArmCofferContent(Item item)
    {
        if (GetItemActionId(item) != FixedContentsCofferAction)
            return 0;

        // Resolve the description and reward names from the same sheet. CN Dalamud
        // supplies Chinese text if the client has no English pack.
        var items = dataManager.GetExcelSheet<Item>(ClientLanguage.English);
        if (!items.TryGetRow(item.RowId, out var coffer)
            || ReadArmCofferContents(coffer.Description.ExtractText()) is not { } contents)
            return 0;

        return FindLiveItem(itemId =>
        {
            if (!items.TryGetRow(itemId, out var held) || !held.IsUnique || held.LevelItem.RowId != contents.ItemLevel
                || held.EquipSlotCategory.ValueNullable is not { } slot)
                return false;

            return (slot.MainHand == 1 && string.Equals(held.Name.ExtractText(), contents.Weapon, StringComparison.OrdinalIgnoreCase))
                || (slot.OffHand == 1 && string.Equals(held.Name.ExtractText(), contents.Shield, StringComparison.OrdinalIgnoreCase));
        });
    }

    internal static (string Weapon, string Shield, uint ItemLevel)? ReadArmCofferContents(string description)
    {
        const string prefix = "A set of arms containing ";
        var sentence = description.AsSpan();
        var lineBreak = sentence.IndexOfAny('\r', '\n');
        if (lineBreak >= 0)
            sentence = sentence[..lineBreak];

        var english = sentence.StartsWith(prefix, StringComparison.Ordinal) && sentence.EndsWith(".", StringComparison.Ordinal);
        const string chineseSuffix = "的套装。";
        var chinese = sentence.EndsWith(chineseSuffix, StringComparison.Ordinal);
        if (!english && !chinese)
            return null;

        var levelMarker = english ? "IL: " : "（装备品级：";
        var levelStart = description.LastIndexOf(levelMarker, StringComparison.Ordinal);
        if (levelStart < 0)
            return null;
        var levelText = description.AsSpan(levelStart + levelMarker.Length).Trim();
        if (chinese && !levelText.EndsWith("）", StringComparison.Ordinal))
            return null;
        if (!uint.TryParse(levelText.TrimEnd(english ? '.' : '）'), NumberStyles.None, CultureInfo.InvariantCulture, out var itemLevel)
            || itemLevel == 0)
            return null;

        var names = english ? sentence[prefix.Length..^1] : sentence[..^chineseSuffix.Length];
        var separator = english ? " and " : "和";
        var split = names.IndexOf(separator, StringComparison.Ordinal);
        if (split < 0 || names[(split + separator.Length)..].Contains(separator, StringComparison.Ordinal))
            return null;

        var weapon = names[..split].Trim();
        var shield = names[(split + separator.Length)..].Trim();
        if (english)
        {
            weapon = WithoutArticle(weapon);
            shield = WithoutArticle(shield);
        }
        return weapon.IsEmpty || shield.IsEmpty ? null : (weapon.ToString(), shield.ToString(), itemLevel);

        static ReadOnlySpan<char> WithoutArticle(ReadOnlySpan<char> name)
        {
            if (name.StartsWith("a ", StringComparison.OrdinalIgnoreCase))
                return name[2..];
            if (name.StartsWith("an ", StringComparison.OrdinalIgnoreCase))
                return name[3..];
            if (name.StartsWith("the ", StringComparison.OrdinalIgnoreCase))
                return name[4..];
            return name;
        }
    }

    private static bool HasLiveUniqueItem(uint itemId) => FindLiveItem(heldItemId => heldItemId == itemId) != 0;

    private static unsafe uint FindLiveItem(Func<uint, bool> matches)
    {
        try
        {
            var inventory = InventoryManager.Instance();
            if (inventory == null)
                return 0;

            foreach (var type in UniqueLootContainers)
            {
                var itemId = FindLiveItemInContainer(inventory->GetInventoryContainer(type), matches);
                if (itemId != 0)
                    return itemId;
            }
        }
        catch
        {
            return 0;
        }

        return 0;
    }

    internal static unsafe uint FindLiveItemInContainer(InventoryContainer* container, Func<uint, bool> matches)
    {
        if (container == null || !container->IsLoaded || container->Items == null)
            return 0;

        for (var index = 0; index < container->Size; index++)
        {
            ref readonly var slot = ref container->Items[index];
            if (!slot.IsSymbolic && slot.ItemId != 0 && slot.Quantity > 0 && matches(slot.ItemId))
                return slot.ItemId;
        }

        return 0;
    }

    private static unsafe int? ReadOwnershipCount(uint itemId, ulong contentId)
    {
        try
        {
            var inventory = InventoryManager.Instance();
            if (inventory == null)
                return null;

            // Include equipped and Armoury copies of either quality for the broader ownership check.
            var count = inventory->GetInventoryItemCount(itemId, false, true, true)
                + inventory->GetInventoryItemCount(itemId, true, true, true);
            var order = ItemOrderModule.Instance();
            if (contentId == 0 || order == null || order->CharacterContentId != contentId)
                return count;

            var firstPremium = inventory->GetInventoryContainer(InventoryType.PremiumSaddleBag1);
            var secondPremium = inventory->GetInventoryContainer(InventoryType.PremiumSaddleBag2);
            // Premium IsLoaded is unreliable; use the same read readiness as XADB.
            var premiumReadable = (GameInteractionHelper.IsAddonVisible("InventoryBuddy")
                    || GameInteractionHelper.IsAddonVisible("InventoryBuddy2"))
                && order->PremiumSaddleBagSorter != null && order->PremiumSaddleBagSorter->Items.LongCount == 70
                && firstPremium != null && secondPremium != null
                && firstPremium->Items != null && secondPremium->Items != null
                && firstPremium->Size == 35 && secondPremium->Size == 35;
            foreach (var type in new[] { InventoryType.SaddleBag1, InventoryType.SaddleBag2,
                         InventoryType.PremiumSaddleBag1, InventoryType.PremiumSaddleBag2 })
            {
                var container = inventory->GetInventoryContainer(type);
                var premium = type is InventoryType.PremiumSaddleBag1 or InventoryType.PremiumSaddleBag2;
                if (container == null || container->Items == null
                    || (premium ? !premiumReadable : !container->IsLoaded))
                    continue;
                for (var index = 0; index < container->Size; index++)
                {
                    var slot = container->GetInventorySlot(index);
                    if (slot != null && !slot->IsSymbolic && NormalizeItemId(slot->ItemId) == itemId)
                        count += (int)slot->Quantity;
                }
            }
            return count;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsItemActionUnlocked(uint itemId) => ReadItemActionUnlocked(itemId) == true;

    private static unsafe bool? ReadItemActionUnlocked(uint itemId)
    {
        try
        {
            var exdItem = ExdModule.GetItemRowById(itemId);
            var uiState = UIState.Instance();
            return exdItem == null || uiState == null ? null : uiState->IsItemActionUnlocked(exdItem) switch
            { 1 => true, 2 => false, _ => (bool?)null };
        }
        catch
        {
            return null;
        }
    }

    private static bool IsAlreadyRegistered(uint itemId, IReadOnlyList<uint> registrationItemIds)
    {
        if (registrationItemIds.Count == 0)
            return IsItemActionUnlocked(itemId);

        return registrationItemIds.All(IsItemActionUnlocked);
    }

    private static bool IsFadedOrchestrionCopy(Item item)
        => item.FilterGroup == 12 && item.ItemUICategory.RowId == 94;

    private static uint GetItemActionId(Item item)
    {
        try
        {
            return item.ItemAction.Value.Action.Value.RowId;
        }
        catch
        {
            return 0;
        }
    }

    private bool IsSameLootAttempt(uint itemId, uint index)
        => itemId == lastAttemptItemId && index == lastAttemptIndex && lastAttemptResult != RollResult.UnAwarded;

    private void ResetAttemptState()
    {
        lastAttemptItemId = 0;
        lastAttemptIndex = 0;
        lastAttemptResult = RollResult.UnAwarded;
        lastAttemptUtc = DateTime.MinValue;
    }

    private void LogLootDiagnostic(string key, string message, bool warning = false)
    {
        var now = DateTime.UtcNow;
        if (nextDiagnosticLogUtcByKey.TryGetValue(key, out var nextLogUtc) && now < nextLogUtc)
            return;

        nextDiagnosticLogUtcByKey[key] = now + LootDiagnosticCooldown;
        if (warning)
            log.Warning($"[ADS][Loot] {message}");
        else
            log.Information($"[ADS][Loot] {message}");
    }

    private void LogRollFailure(uint itemId, uint index, string reason)
    {
        var now = DateTime.UtcNow;
        if (now < nextFailureLogUtc)
            return;

        nextFailureLogUtc = now + SignatureRetryCooldown;
        log.Warning(
            $"[ADS][Loot] Roll failure item={itemId.ToString(CultureInfo.InvariantCulture)} slot={index.ToString(CultureInfo.InvariantCulture)} reason={reason}.");
    }

    private void LogNativeRollException(Exception ex)
    {
        var now = DateTime.UtcNow;
        if (now < nextFailureLogUtc)
            return;

        nextFailureLogUtc = now + SignatureRetryCooldown;
        log.Warning(ex, "[ADS][Loot] Native loot roll failed.");
    }

    private static bool IsOwnedOrLeaving(OwnershipMode ownershipMode)
        => ownershipMode is OwnershipMode.OwnedStartOutside
            or OwnershipMode.OwnedStartInside
            or OwnershipMode.OwnedResumeInside
            or OwnershipMode.Leaving;

    private static bool IsSafeForLoot(DutyContextSnapshot context)
        => !context.IsUnsafeTransition
           && !context.IsCutscene;

    private static uint NormalizeItemId(uint itemId)
        => itemId >= 1_000_000 ? itemId - 1_000_000 : itemId;

    private static double GetRemainingSeconds(DateTime untilUtc)
        => Math.Max(0, (untilUtc - DateTime.UtcNow).TotalSeconds);

    private static string FormatRollResult(RollResult result)
        => result switch
        {
            RollResult.Needed => "Need",
            RollResult.Greeded => "Greed",
            RollResult.Passed => "Pass",
            _ => result.ToString(),
        };

    private static string EscapeLogText(string value)
        => (value ?? string.Empty)
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("'", "\\'", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);

    private readonly record struct RollDecision(RollResult Result, string Reason);
}
