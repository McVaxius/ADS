using ADS.Models;

namespace ADS.Services;

internal interface IShopPurchaseClock
{
    DateTime UtcNow { get; }
}

internal sealed class SystemShopPurchaseClock : IShopPurchaseClock
{
    public DateTime UtcNow => DateTime.UtcNow;
}

internal sealed class ShopPurchaseRunner
{
    private enum RunnerPhase
    {
        Idle,
        Resolving,
        Teleporting,
        Navigating,
        StoppingNavigation,
        Interacting,
        OpeningMenu,
        ValidatingUi,
        Purchasing,
        VerifyingInventory,
        Completed,
        Failed,
        Cancelled,
    }

    private static readonly TimeSpan CompleteTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan TravelTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan FloorResolutionTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan NavigationTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan ShopOpeningTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ActionRetryDelay = TimeSpan.FromSeconds(2);
    private const int MaximumAttempts = 3;
    private const int MaximumTransactionsPerCallback = 99;
    private const float InteractionDistance = 3.5f;
    private const float LiveNpcRetargetDistance = 1f;
    private const float RequiredApproachDistance = 1f;

    private System.Numerics.Vector3? RequiredNpcApproach
        => selected == null ? null : GetRequiredNpcApproach(selected.Offer);

    private static System.Numerics.Vector3? GetRequiredNpcApproach(ShopOffer offer)
        => offer.NpcId == 1008119 && offer.TerritoryId == 156
            ? new System.Numerics.Vector3(63.283752f, 31.124842f, -735.31555f)
            : null;

    private readonly IShopCatalog catalog;
    private readonly IShopPurchaseRuntime runtime;
    private readonly IShopPurchaseClock clock;
    private readonly Func<bool> isDutyOwned;
    private readonly Func<bool> isInnEntryRunning;
    private readonly Action<string> diagnostic;

    private RunnerPhase phase;
    private ShopPurchaseRequest request;
    private ulong companyActionOwner;
    private ulong companyActionFreeCompany;

    private long ReadOutputCount(uint itemId) => request.CompanyAction
        ? runtime.GetCompanyActionCount(itemId) : runtime.GetPurchaseOutputCount(itemId);
    private long ReadOutputCapacity(uint itemId, uint stackSize) => request.CompanyAction
        ? runtime.GetCompanyActionCapacity() : runtime.GetInventoryCapacity(itemId, stackSize);
    private ShopCatalogResolution? resolution;
    private ShopOfferSelectionResult? selection;
    private EvaluatedShopOffer? selected;
    private IReadOnlyList<EvaluatedShopOffer> fallbacks = [];
    private int fallbackIndex;
    private DateTime startedAtUtc = DateTime.MinValue;
    private DateTime phaseStartedAtUtc = DateTime.MinValue;
    private DateTime lastActionAtUtc = DateTime.MinValue;
    private int phaseAttempts;
    private int menuPathIndex;
    private bool salvagerExchangeOpenSent;
    private long initialItemCount;
    private long lastVerifiedItemCount;
    private bool anyPurchaseCallbackSent;
    private bool waitingForNpcAvailability;
    private Action<ShopPurchaseCheckpoint>? beforeSubmit;
    private Action<ShopPurchaseCheckpoint>? purchaseVerified;
    private Func<ShopPurchaseCheckpoint, bool>? confirmationGuard;
    private ShopPurchaseCheckpoint? callbackCheckpoint;
    private bool teleportCommandAccepted;
    private bool aethernetTransferAccepted;
    private bool navigationOwned;
    private System.Numerics.Vector3? navigationDestination;
    private bool navigationUsingLiveNpc;
    private Action? navigationStoppedContinuation;
    private bool shopUiOwned;
    private bool interactionSent;
    private long achievementCertificatesClaimed;
    private int callbackTransactions;
    private bool awaitingCompanyActionConfirmation;
    private long currencySpendReserved;
    private long callbackItemCountBefore;
    private IReadOnlyDictionary<uint, long> callbackOutputsBefore = new Dictionary<uint, long>();
    private IReadOnlyDictionary<ShopCurrencyIdentity, long> callbackCurrenciesBefore =
        new Dictionary<ShopCurrencyIdentity, long>();
    private IReadOnlyDictionary<ShopCurrencyIdentity, long> lastVerifiedCurrencies =
        new Dictionary<ShopCurrencyIdentity, long>();
    private IReadOnlyDictionary<uint, long> lastVerifiedOutputs = new Dictionary<uint, long>();
    private readonly List<string> candidateFailures = [];
    private bool sawUiCandidateFailure;
    private bool? keepShopOpenOnSuccessOverride;
    private bool cancelRequested;
    private string lastValidationDiagnostic = string.Empty;
    private string lastStartError = string.Empty;
    private string? lastStartFailureCode;
    private ShopPurchaseStatusSnapshot status = EmptyStatus();

    public ShopPurchaseRunner(
        IShopCatalog catalog,
        IShopPurchaseRuntime runtime,
        IShopPurchaseClock clock,
        Func<bool>? isDutyOwned = null,
        Func<bool>? isInnEntryRunning = null,
        Action<string>? diagnostic = null)
    {
        this.catalog = catalog;
        this.runtime = runtime;
        this.clock = clock;
        this.isDutyOwned = isDutyOwned ?? (() => false);
        this.isInnEntryRunning = isInnEntryRunning ?? (() => false);
        this.diagnostic = diagnostic ?? (_ => { });
    }

    public bool IsRunning => status.Running;
    internal int VerifiedAcquiredQuantity { get; private set; }
    public ShopPurchaseStatusSnapshot Status
    {
        get
        {
            RefreshTerminalNavigationRelease();
            return status with
            {
                LastStartError = lastStartError,
                OperationId = request.OperationId,
                CompanyAction = request.CompanyAction,
                AchievementCertificatesClaimed = achievementCertificatesClaimed,
                NavigationReleased = !navigationOwned,
                ShopHeldOpen = request.KeepShopOpen && shopUiOwned && status.Succeeded == true && runtime.IsAnyShopVisible,
            };
        }
    }
    internal string? LastStartFailureCode => lastStartFailureCode;
    internal bool HasPurchaseSubmission => anyPurchaseCallbackSent || callbackCheckpoint != null;

    public ShopPurchasePreviewResult Preview(ShopPurchaseRequest purchaseRequest)
        => Preview(purchaseRequest, null);

    internal ShopPurchasePreviewResult Preview(
        ShopPurchaseRequest purchaseRequest,
        ShopCurrencyIdentity? requiredCurrency)
    {
        if (!ShopPurchaseRequest.TryCreate(
                purchaseRequest.ItemId,
                purchaseRequest.Quantity,
                out _,
                out var validationError))
        {
            return new ShopPurchasePreviewResult(
                purchaseRequest,
                string.Empty,
                null,
                [],
                ShopPurchaseFailureCodes.InvalidRequest,
                validationError,
                0,
                0,
                0,
                0);
        }

        try
        {
            var (nextResolution, nextSelection) = ResolvePlan(purchaseRequest, requiredCurrency);
            var failureCode = nextSelection.FailureCode;
            var message = nextSelection.Message;
            if (purchaseRequest.AllowTravel && nextSelection.Selected?.Route?.RequiresTeleport == true && !runtime.HasLifestream)
            {
                failureCode = ShopPurchaseFailureCodes.MissingDependency;
                message = "The selected shop route requires the Lifestream plugin.";
            }

            return new ShopPurchasePreviewResult(
                purchaseRequest,
                nextResolution.ItemName,
                nextSelection.Selected == null ? null : ShopOfferSelector.ToStatus(nextSelection.Selected),
                AlternativeStatuses(nextSelection.Selected, nextSelection.Alternatives),
                failureCode,
                message,
                nextResolution.Offers.Count,
                nextResolution.UnsupportedOfferCount,
                nextResolution.NonDivisibleOfferCount,
                nextResolution.UnresolvedRouteCount);
        }
        catch (Exception ex)
        {
            diagnostic($"Shop catalog preview failed: {ex}");
            return new ShopPurchasePreviewResult(
                purchaseRequest,
                string.Empty,
                null,
                [],
                ShopPurchaseFailureCodes.UnsupportedOffer,
                $"Shop catalog resolution failed: {ex.Message}",
                0,
                0,
                0,
                0);
        }
    }

    /// <summary>
    /// Keep a successfully used shop open so the next purchase from the SAME shop can reuse it.
    /// </summary>
    /// <remarks>
    /// Off by default -- this changes nothing unless a caller opts in.
    ///
    /// Normally every purchase pays for a full navigate -> interact -> open -> validate -> buy ->
    /// verify -> close cycle. Measured on a gil shop the character is already standing at, that is
    /// ~1.4s per item, of which 0.7-1.4s is just waiting for the Shop addon to appear. Buying three
    /// baits from one merchant therefore repeats the expensive half three times.
    ///
    /// Worse, closing leaves the character in an unfinished NPC event (the window closes but the
    /// event does not end), and because navigation parks the character on the NPC's exact coordinate
    /// the next run has nothing to walk -- so the event never ends and the next interact is silently
    /// ignored. Holding the shop open sidesteps that entirely.
    ///
    /// The caller owns closing it afterwards, via ReleaseHeldShopUi (which is what turning this back off
    /// does). NOT via Cancel: that early-returns unless a run is active, and a held shop by definition
    /// only exists once the run is terminal.
    /// </remarks>
    public bool KeepShopOpen { get; set; }

    /// <summary>Closes a shop this runner deliberately left open under <see cref="KeepShopOpen"/>, and
    /// reports whether there was one. Never touches a live run's UI.</summary>
    public bool ReleaseHeldShopUi(DateTime? cleanupDeadlineUtc = null)
    {
        if (IsRunning || !shopUiOwned)
            return false;
        CloseOwnedShopUi(cleanupDeadlineUtc);
        return true;
    }

    internal bool ReleaseHeldShopUi(string operationId) =>
        request.KeepShopOpen && request.OperationId == operationId && ReleaseHeldShopUi();

    public bool Start(ShopPurchaseRequest purchaseRequest)
        => StartCore(purchaseRequest, null, null);

    internal bool Start(ShopPurchaseRequest purchaseRequest, bool holdShopOpenOnSuccess)
        => StartCore(purchaseRequest, holdShopOpenOnSuccess, null);

    internal bool Start(
        ShopPurchaseRequest purchaseRequest,
        bool holdShopOpenOnSuccess,
        ShopCurrencyIdentity requiredCurrency)
        => StartCore(purchaseRequest, holdShopOpenOnSuccess, requiredCurrency);

    internal bool Start(
        ShopPurchaseRequest purchaseRequest,
        bool holdShopOpenOnSuccess,
        ShopCurrencyIdentity requiredCurrency,
        Action<ShopPurchaseCheckpoint> beforeSubmit,
        Action<ShopPurchaseCheckpoint> verified,
        Func<ShopPurchaseCheckpoint, bool>? confirmationGuard = null)
    {
        ArgumentNullException.ThrowIfNull(beforeSubmit);
        ArgumentNullException.ThrowIfNull(verified);
        if (purchaseRequest.Quantity != 1)
            return RejectStart("Checkpointed purchases require exactly one additional item.", ShopPurchaseFailureCodes.InvalidRequest);
        return StartCore(purchaseRequest, holdShopOpenOnSuccess, requiredCurrency, beforeSubmit, verified, confirmationGuard);
    }

    private bool StartCore(
        ShopPurchaseRequest purchaseRequest,
        bool? holdShopOpenOnSuccess,
        ShopCurrencyIdentity? requiredCurrency,
        Action<ShopPurchaseCheckpoint>? beforeSubmit = null,
        Action<ShopPurchaseCheckpoint>? verified = null,
        Func<ShopPurchaseCheckpoint, bool>? confirmationGuard = null)
    {
        if (!ShopPurchaseRequest.TryCreate(purchaseRequest.ItemId, purchaseRequest.Quantity, out _, out var validationError))
            return RejectStart(validationError, ShopPurchaseFailureCodes.InvalidRequest);
        if (IsRunning)
            return RejectStart("Cannot start a shop purchase while another shop purchase is active.", ShopPurchaseFailureCodes.Busy);
        RefreshTerminalNavigationRelease();
        if (navigationOwned)
            return RejectStart("Cannot start a shop purchase while another shop purchase is active.", ShopPurchaseFailureCodes.Busy);
        if (purchaseRequest.MaximumCurrencySpend is < 0 ||
            (purchaseRequest.MaximumCurrencySpend.HasValue &&
             (!requiredCurrency.HasValue || string.IsNullOrWhiteSpace(purchaseRequest.OperationId))))
            return RejectStart("A capped currency purchase requires an operation ID and exact currency.", ShopPurchaseFailureCodes.InvalidRequest);
        if (purchaseRequest.KeepShopOpen && (requiredCurrency != ShopMenuRouteResolver.SilverFeatherCurrency
            || purchaseRequest.Quantity != 1 || purchaseRequest.MaximumCurrencySpend != 5))
            return RejectStart("Shop reuse for a currency purchase requires a single five-feather exchange.", ShopPurchaseFailureCodes.InvalidRequest);
        if (purchaseRequest.ClaimAchievementCertificates && (purchaseRequest.CompanyAction ||
            requiredCurrency != new ShopCurrencyIdentity(ShopCurrencyKind.CurrencyManager, 21172)))
            return RejectStart("Certificate claiming requires an exact Achievement Certificate purchase.", ShopPurchaseFailureCodes.InvalidRequest);
        if (isDutyOwned() || isInnEntryRunning())
            return RejectStart("Cannot start a shop purchase while ADS owns a duty or inn entry is active.", ShopPurchaseFailureCodes.Busy);
        if (!runtime.IsPlayerAvailable)
            return RejectStart("Shop purchasing requires a logged-in, available character who is not zoning.", ShopPurchaseFailureCodes.Busy);
        if (purchaseRequest.AllowTravel && !runtime.HasVnavmesh)
            return RejectStart("Shop purchasing requires the vnavmesh plugin.", ShopPurchaseFailureCodes.MissingDependency);
        if (purchaseRequest.CompanyAction && (purchaseRequest.Quantity > 16 || runtime.FreeCompanyId == 0 ||
            runtime.GetCompanyActionCount(purchaseRequest.ItemId) < 0))
            return RejectStart("Company action purchases require readable FC action inventory and at most 16 actions.", ShopPurchaseFailureCodes.InvalidRequest);
        var reusableOwnedShopVisible = shopUiOwned && runtime.IsAnyShopVisible;
        if (runtime.HasUnexpectedConfirmation || runtime.IsSelectionMenuVisible || runtime.IsTalkVisible
            || (!reusableOwnedShopVisible && runtime.IsAnyShopVisible))
            return RejectStart(DescribeBlockingUi("Close existing shop, selection, and confirmation UI before starting shop purchasing."), ShopPurchaseFailureCodes.UiMismatch);

        ShopCatalogResolution nextResolution;
        ShopOfferSelectionResult nextSelection;
        try
        {
            (nextResolution, nextSelection) = ResolvePlan(purchaseRequest, requiredCurrency);
        }
        catch (Exception ex)
        {
            diagnostic($"Shop catalog resolution failed: {ex}");
            return RejectStart($"Shop catalog resolution failed: {ex.Message}", ShopPurchaseFailureCodes.UnsupportedOffer);
        }

        if (purchaseRequest.KeepShopOpen && (nextSelection.Selected is not { Offer: var featherOffer }
            || !ShopMenuRouteResolver.IsSilverFeatherExchange(featherOffer)))
            return RejectStart(nextSelection.Selected == null ? nextSelection.Message : "No supported five-feather exchange is available.",
                nextSelection.FailureCode ?? ShopPurchaseFailureCodes.UnsupportedOffer);

        // Deferred from the entry gate: a shop is on screen, so decide whether it is the one this
        // offer needs. IsExpectedShopVisible only matches the addon KIND, but that is enough to enter
        // ValidatingUi -- ValidateShopUi then checks the live shop id and row against the sheet, so a
        // different gil shop is rejected there rather than being silently bought from.
        var reuseOpenShop = false;
        if (runtime.IsAnyShopVisible)
        {
            if (request.KeepShopOpen)
            {
                if (request.OperationId != purchaseRequest.OperationId)
                    return RejectStart("The visible shop belongs to another feather exchange.", ShopPurchaseFailureCodes.UiMismatch);
                var openOffer = new[] { nextSelection.Selected }.Concat(nextSelection.IdenticalCostFallbacks)
                    .FirstOrDefault(candidate => candidate != null && runtime.IsOwnedFeatherExchangeVisible(candidate));
                if (openOffer == null)
                    return RejectStart("The visible shop does not match this owned feather exchange.", ShopPurchaseFailureCodes.UiMismatch);
                nextSelection = nextSelection with { Selected = openOffer, IdenticalCostFallbacks = [] };
            }

            if (nextSelection.Selected != null && runtime.IsExpectedShopVisible(nextSelection.Selected.Offer.Kind))
                reuseOpenShop = true;
            else
                return RejectStart(DescribeBlockingUi("A different shop is already open; close it before starting shop purchasing."), ShopPurchaseFailureCodes.UiMismatch);
        }
        if (!reuseOpenShop && purchaseRequest.AllowTravel && nextSelection.Selected?.Route?.RequiresTeleport == true && !runtime.HasLifestream)
            return RejectStart("The selected shop route requires the Lifestream plugin.", ShopPurchaseFailureCodes.MissingDependency);

        request = purchaseRequest;
        companyActionOwner = runtime.CharacterId;
        companyActionFreeCompany = runtime.FreeCompanyId;
        resolution = nextResolution;
        selection = nextSelection;
        selected = nextSelection.Selected;
        fallbacks = nextSelection.IdenticalCostFallbacks;
        fallbackIndex = 0;
        initialItemCount = ReadOutputCount(request.ItemId);
        lastVerifiedItemCount = initialItemCount;
        anyPurchaseCallbackSent = false;
        waitingForNpcAvailability = false;
        this.beforeSubmit = beforeSubmit;
        purchaseVerified = verified;
        this.confirmationGuard = confirmationGuard;
        VerifiedAcquiredQuantity = 0;
        callbackCheckpoint = null;
        teleportCommandAccepted = false;
        navigationOwned = false;
        navigationDestination = null;
        navigationUsingLiveNpc = false;
        navigationStoppedContinuation = null;
        shopUiOwned = false;
        interactionSent = false;
        achievementCertificatesClaimed = 0;
        callbackTransactions = 0;
        awaitingCompanyActionConfirmation = false;
        currencySpendReserved = 0;
        callbackOutputsBefore = new Dictionary<uint, long>();
        callbackCurrenciesBefore = new Dictionary<ShopCurrencyIdentity, long>();
        lastVerifiedCurrencies = selected?.Offer.Currencies
            .ToDictionary(currency => currency.Identity, runtime.GetAvailableCurrency)
            ?? new Dictionary<ShopCurrencyIdentity, long>();
        lastVerifiedOutputs = selected?.Offer.AllOutputs
            .ToDictionary(output => output.ItemId, output => ReadOutputCount(output.ItemId))
            ?? new Dictionary<uint, long>();
        candidateFailures.Clear();
        sawUiCandidateFailure = false;
        keepShopOpenOnSuccessOverride = holdShopOpenOnSuccess;
        cancelRequested = false;
        lastValidationDiagnostic = string.Empty;
        startedAtUtc = clock.UtcNow;
        lastStartError = string.Empty;
        lastStartFailureCode = null;
        if (reuseOpenShop)
        {
            // The NPC is already engaged and its shop is open, so navigation, interaction and menu
            // opening are all already done. UpdateValidatingUi needs only `selected`, set above.
            interactionSent = true;
            shopUiOwned = true;
            SetPhase(RunnerPhase.ValidatingUi, $"Reusing the open {selected!.Offer.ShopName}; validating the live shop row.");
        }
        else
            SetPhase(RunnerPhase.Resolving, $"Resolving supported shops for {nextResolution.ItemName}.");
        status = new ShopPurchaseStatusSnapshot(
            true,
            false,
            null,
            PhaseName(phase),
            request.ItemId,
            nextResolution.ItemName,
            request.Quantity,
            0,
            request.Quantity,
            selected == null ? null : ShopOfferSelector.ToStatus(selected),
            AlternativeStatuses(selected, nextSelection.Alternatives),
            null,
            $"Resolving supported shops for {nextResolution.ItemName}.",
            string.Empty,
            string.Empty,
            lastStartError,
            null);
        ReportSelectionDiagnostics(nextSelection);
        return true;
    }

    public bool RejectStart(string message)
        => RejectStart(message, ShopPurchaseFailureCodes.Busy);

    private bool RejectStart(string message, string failureCode)
    {
        lastStartError = string.IsNullOrWhiteSpace(message) ? "Shop purchase was rejected." : message.Trim();
        lastStartFailureCode = failureCode;
        status = status with { LastStartError = lastStartError };
        diagnostic($"Purchase start rejected ({failureCode}): {lastStartError}");
        return false;
    }

    private string DescribeBlockingUi(string message)
        => runtime.VisibleBlockingAddon is { } addonName ? $"{message} Visible addon: {addonName}." : message;

    public void Update()
    {
        if (!IsRunning)
        {
            // Terminal purchase status does not certify failed navigation cleanup. Observe release
            // without issuing another stop, purchase, or movement request.
            RefreshTerminalNavigationRelease();
            return;
        }

        try
        {
            if (!runtime.IsLoggedIn)
            {
                Cancel("The character logged out during the shop purchase.");
                return;
            }

            if (runtime.CharacterId != companyActionOwner)
            {
                Cancel("Character changed during shop purchasing.");
                return;
            }
            if (request.CompanyAction && (runtime.FreeCompanyId == 0 || runtime.FreeCompanyId != companyActionFreeCompany))
            {
                Cancel("Character or Free Company changed during company action purchasing.");
                return;
            }

            if (isDutyOwned() || isInnEntryRunning())
            {
                Cancel("ADS ownership changed during the shop purchase.");
                return;
            }

            if (clock.UtcNow - startedAtUtc > CompleteTimeout)
            {
                if (waitingForNpcAvailability && selected != null)
                    diagnostic($"Vendor unavailable at run limit: {runtime.DescribeNpcAvailability(selected.Offer.NpcId)}");
                Fail(ShopPurchaseFailureCodes.Timeout, "Shop purchase exceeded the five-minute run limit.");
                return;
            }

            if (runtime.IsBetweenAreas)
            {
                if (phase != RunnerPhase.Teleporting)
                    Fail(ShopPurchaseFailureCodes.NoRoute, "Unexpected zoning interrupted the shop purchase.");
                else if (clock.UtcNow - phaseStartedAtUtc > TravelTimeout)
                    Fail(ShopPurchaseFailureCodes.Timeout, "Travel remained in a zoning transition for more than 90 seconds.");
                return;
            }

            if (!runtime.IsPlayerAvailable)
            {
                if (phase == RunnerPhase.Teleporting && teleportCommandAccepted
                    && companyActionOwner != 0 && !runtime.HasLocalPlayer)
                {
                    if (clock.UtcNow - phaseStartedAtUtc > TravelTimeout)
                        Fail(ShopPurchaseFailureCodes.Timeout, "The local player did not load within 90 seconds of starting shop travel.");
                    return;
                }

                Cancel("The player became unavailable during the shop purchase.");
                return;
            }

            if (runtime.HasUnexpectedConfirmation)
            {
                if (phase == RunnerPhase.VerifyingInventory && callbackCheckpoint != null && confirmationGuard != null)
                {
                    var authorized = confirmationGuard(callbackCheckpoint);
                    if (!IsRunning || cancelRequested) return;
                    if (!authorized)
                    {
                        Fail(ShopPurchaseFailureCodes.Cancelled, "The purchase owner withdrew authorization before confirmation.");
                        return;
                    }
                }
                var ownedConfirmationPending = phase == RunnerPhase.VerifyingInventory
                    && selected != null
                    && callbackTransactions > 0
                    && runtime.IsOwnedConfirmationPending(selected, callbackTransactions);
                if (!ownedConfirmationPending)
                {
                    if (phase == RunnerPhase.VerifyingInventory
                        && selected != null
                        && callbackTransactions > 0
                        && runtime.TryAcceptOwnedConfirmation(selected, callbackTransactions))
                    {
                        awaitingCompanyActionConfirmation = false;
                        return;
                    }
                    Fail(ShopPurchaseFailureCodes.UiMismatch, DescribeBlockingUi("An unexpected confirmation dialog appeared; ADS did not accept it."));
                    return;
                }

                if (clock.UtcNow - phaseStartedAtUtc > ShopPurchaseTiming.ConfirmationAndVerificationTimeout)
                {
                    Fail(
                        ShopPurchaseFailureCodes.Timeout,
                        "Timed out waiting for the owned confirmation prompt to become readable; ADS did not resend the purchase callback.");
                }
                return;
            }

            // Reopening the FC inventory can interrupt a purchase dialog that is still appearing.
            if (phase == RunnerPhase.VerifyingInventory && awaitingCompanyActionConfirmation)
            {
                if (clock.UtcNow - phaseStartedAtUtc > ShopPurchaseTiming.ConfirmationAndVerificationTimeout)
                    Fail(ShopPurchaseFailureCodes.Timeout,
                        "Timed out waiting for the owned company-action confirmation; ADS did not resend the purchase callback.");
                return;
            }

            if (request.CompanyAction && phase is RunnerPhase.ValidatingUi or RunnerPhase.Purchasing or RunnerPhase.VerifyingInventory
                && !runtime.PrepareCompanyActionInventory())
            {
                if (clock.UtcNow - phaseStartedAtUtc > ShopOpeningTimeout)
                    Fail(ShopPurchaseFailureCodes.Timeout, "Company action inventory could not be refreshed; no callback repeated.");
                return;
            }

            if ((!request.CompanyAction || phase is RunnerPhase.ValidatingUi or RunnerPhase.Purchasing)
                && phase != RunnerPhase.VerifyingInventory
                && phase != RunnerPhase.Teleporting
                && TryGetExternalBalanceChange(out var balanceChange))
            {
                Fail(ShopPurchaseFailureCodes.UiMismatch, balanceChange);
                return;
            }

            switch (phase)
            {
                case RunnerPhase.Resolving:
                    UpdateResolving();
                    break;
                case RunnerPhase.Teleporting:
                    UpdateTeleporting();
                    break;
                case RunnerPhase.Navigating:
                    UpdateNavigating();
                    break;
                case RunnerPhase.StoppingNavigation:
                    UpdateStoppingNavigation();
                    break;
                case RunnerPhase.Interacting:
                    UpdateInteracting();
                    break;
                case RunnerPhase.OpeningMenu:
                    UpdateOpeningMenu();
                    break;
                case RunnerPhase.ValidatingUi:
                    UpdateValidatingUi();
                    break;
                case RunnerPhase.Purchasing:
                    UpdatePurchasing();
                    break;
                case RunnerPhase.VerifyingInventory:
                    UpdateVerifyingInventory();
                    break;
            }
        }
        catch (Exception ex)
        {
            Fail(ShopPurchaseFailureCodes.UiMismatch, $"Shop purchase failed safely: {ex.Message}");
        }
    }

    public void Cancel(string reason)
    {
        if (!IsRunning || cancelRequested)
            return;

        cancelRequested = true;
        var message = $"Shop purchase cancelled: {reason}";
        if (navigationOwned)
        {
            BeginStoppingNavigation(
                "Stopping ADS-owned navigation after shop purchase cancellation.",
                () => Finish(false, RunnerPhase.Cancelled, ShopPurchaseFailureCodes.Cancelled, message));
            return;
        }

        Finish(false, RunnerPhase.Cancelled, ShopPurchaseFailureCodes.Cancelled, message);
    }

    private void UpdateResolving()
    {
        if (selection?.Selected == null || selected?.Route == null)
        {
            Fail(
                selection?.FailureCode ?? ShopPurchaseFailureCodes.UnsupportedOffer,
                selection?.Message ?? "No supported shop offer was selected.");
            return;
        }

        if (!request.AllowTravel)
        {
            BeginNavigation();
            return;
        }

        if (selected.Route.RequiresTeleport)
        {
            if (!runtime.HasLifestream)
            {
                Fail(ShopPurchaseFailureCodes.MissingDependency, "The selected route requires Lifestream.");
                return;
            }

            BeginTeleport();
            return;
        }

        BeginNavigation();
    }

    private void BeginTeleport()
    {
        teleportCommandAccepted = false;
        aethernetTransferAccepted = false;
        SetPhase(RunnerPhase.Teleporting, $"Teleporting to {selected!.Route!.AetheryteName} for {selected.Offer.NpcName}.");
        TryTeleportNow();
    }

    private void UpdateTeleporting()
    {
        if (selected?.Route == null)
        {
            Fail(ShopPurchaseFailureCodes.NoRoute, "The selected teleport route was lost.");
            return;
        }

        if (clock.UtcNow - phaseStartedAtUtc > TravelTimeout)
        {
            TryFallbackOrFail(ShopPurchaseFailureCodes.Timeout, "Travel to the selected shop timed out.");
            return;
        }

        if (runtime.CurrentTerritoryId == selected.Route.TerritoryId)
        {
            RebaselineTrackedGilAfterTeleport();
            if (TryGetExternalBalanceChange(out var balanceChange))
            {
                Fail(ShopPurchaseFailureCodes.UiMismatch, balanceChange);
                return;
            }
            BeginNavigation();
            return;
        }

        if (teleportCommandAccepted)
        {
            if (!aethernetTransferAccepted && selected.Route.AethernetId != 0 &&
                runtime.CurrentTerritoryId == selected.Route.TransferTerritoryId && clock.UtcNow - lastActionAtUtc >= ActionRetryDelay)
            {
                lastActionAtUtc = clock.UtcNow;
                aethernetTransferAccepted = runtime.TryAethernetTransfer(selected.Route);
                if (aethernetTransferAccepted)
                    diagnostic($"Aethernet transfer {selected.Route.AethernetId} accepted; awaiting actual arrival in {selected.Route.TerritoryId}.");
            }
            return;
        }

        if (phaseAttempts >= MaximumAttempts && clock.UtcNow - lastActionAtUtc >= ActionRetryDelay)
        {
            TryFallbackOrFail(ShopPurchaseFailureCodes.NoRoute, "Lifestream did not accept the selected shop route.");
            return;
        }

        if (clock.UtcNow - lastActionAtUtc >= ActionRetryDelay)
            TryTeleportNow();
    }

    private void TryTeleportNow()
    {
        if (!request.AllowTravel)
        {
            Fail(ShopPurchaseFailureCodes.NoRoute, "Travel is disabled for this purchase; ADS did not teleport.");
            return;
        }
        if (selected?.Route == null || phaseAttempts >= MaximumAttempts)
            return;
        phaseAttempts++;
        lastActionAtUtc = clock.UtcNow;
        teleportCommandAccepted = runtime.TryTeleport(selected.Route);
        if (teleportCommandAccepted)
        {
            SetStatus($"Teleport command accepted; waiting up to 90 seconds to enter {selected.Route.TerritoryName}.");
            diagnostic($"Teleport command accepted on send {phaseAttempts}; zoning monitoring is active without resends.");
        }
        else
        {
            SetStatus($"Lifestream teleport command send {phaseAttempts} of {MaximumAttempts} failed; waiting to retry.");
            diagnostic($"Teleport command send {phaseAttempts} of {MaximumAttempts} failed.");
        }
    }

    private void BeginNavigation()
    {
        if (!request.AllowTravel)
        {
            if (selected == null || !CanInteractWithoutTravel(selected.Offer))
                TryFallbackOrFail(ShopPurchaseFailureCodes.NoRoute,
                    "Travel is disabled for this purchase; the selected vendor is not within interaction reach.");
            else
            {
                interactionSent = false;
                SetPhase(RunnerPhase.Interacting, $"Interacting with nearby {selected.Offer.NpcName} without travel.");
            }
            return;
        }
        navigationDestination = null;
        navigationUsingLiveNpc = false;
        SetPhase(RunnerPhase.Navigating, $"Navigating to {selected!.Offer.NpcName}.");
        TryPrepareNavigationDestination();
    }

    private void UpdateNavigating()
    {
        if (selected?.Route == null)
        {
            Fail(ShopPurchaseFailureCodes.NoRoute, "The selected NPC route was lost.");
            return;
        }

        if (runtime.CurrentTerritoryId != selected.Route.TerritoryId)
        {
            TryFallbackOrFail(ShopPurchaseFailureCodes.NoRoute, "The player is not in the selected shop territory.");
            return;
        }

        if (runtime.HasUnexpectedConfirmation)
        {
            Fail(ShopPurchaseFailureCodes.UiMismatch, DescribeBlockingUi("An unexpected confirmation dialog appeared during navigation; ADS did not accept it."));
            return;
        }

        if (runtime.IsAnyShopVisible || runtime.IsSelectionMenuVisible)
        {
            Fail(ShopPurchaseFailureCodes.UiMismatch, DescribeBlockingUi("A shop or selection window appeared unexpectedly during navigation; ADS stopped before interaction."));
            return;
        }

        var requiredApproach = RequiredNpcApproach;
        var hasNpc = runtime.TryGetNpc(selected.Offer.NpcId, out var npc);
        if (requiredApproach == null && hasNpc && navigationDestination == null)
        {
            navigationDestination = npc.Position;
            navigationUsingLiveNpc = true;
        }

        if (!hasNpc && navigationDestination == null && selected.Route.RequiresFloorResolution)
        {
            if (clock.UtcNow - phaseStartedAtUtc > FloorResolutionTimeout)
            {
                TryFallbackOrFail(
                    ShopPurchaseFailureCodes.NoRoute,
                    "vnavmesh could not resolve a floor for the offline NPC placement after entering its territory.");
                return;
            }

            if (clock.UtcNow - lastActionAtUtc >= ActionRetryDelay)
                TryResolveCatalogFloorNow();
            return;
        }

        var destination = requiredApproach ?? (hasNpc
            ? npc.Position
            : navigationDestination ?? selected.Route.NpcPosition);
        var distance = requiredApproach == null && hasNpc
            ? npc.Distance
            : System.Numerics.Vector3.Distance(runtime.PlayerPosition, destination);
        var reachedOfflineStandOff = requiredApproach == null && hasNpc && HasReachedOfflineInteractionStandOff();
        var arrived = requiredApproach != null
            ? distance <= RequiredApproachDistance
            : distance <= InteractionDistance || (hasNpc && npc.WithinInteractionReach) || reachedOfflineStandOff;
        if (arrived)
        {
            if (reachedOfflineStandOff)
                diagnostic("Reached the floor-resolved offline vendor stand-off; preserving it for the bounded NPC interaction.");
            BeginStoppingNavigation(
                $"Stopping navigation before interacting with {selected.Offer.NpcName}.",
                () =>
                {
                    interactionSent = false;
                    SetPhase(RunnerPhase.Interacting, $"Interacting with {selected.Offer.NpcName}.");
                });
            return;
        }

        if (requiredApproach == null && hasNpc && !navigationUsingLiveNpc)
        {
            var horizontalDifference = System.Numerics.Vector2.Distance(
                new System.Numerics.Vector2(destination.X, destination.Z),
                new System.Numerics.Vector2(navigationDestination!.Value.X, navigationDestination.Value.Z));
            if (horizontalDifference > LiveNpcRetargetDistance)
            {
                var navigationStartedAtUtcBeforeRetarget = phaseStartedAtUtc;
                var liveNpcPosition = npc.Position;
                BeginStoppingNavigation(
                    $"Stopping navigation before retargeting the live position of {selected.Offer.NpcName}.",
                    () =>
                    {
                        navigationDestination = liveNpcPosition;
                        navigationUsingLiveNpc = true;
                        SetPhase(RunnerPhase.Navigating, $"Retargeting the live position of {selected.Offer.NpcName}.");
                        phaseStartedAtUtc = navigationStartedAtUtcBeforeRetarget;
                        diagnostic(
                            $"Live NPC position replaced the approximate catalog destination; retargeting by {horizontalDifference:F2} world units.");
                        TryMoveNow(liveNpcPosition);
                    });
                return;
            }

            navigationUsingLiveNpc = true;
            navigationDestination = npc.Position;
        }

        if (clock.UtcNow - phaseStartedAtUtc > NavigationTimeout)
        {
            diagnostic($"Navigation timed out: liveNpc={hasNpc}, distance={distance:F2}, player={runtime.PlayerPosition}, destination={destination}.");
            TryFallbackOrFail(ShopPurchaseFailureCodes.Timeout, "Navigation to the selected shop NPC timed out.");
            return;
        }

        if (navigationOwned)
            return;

        if (phaseAttempts >= MaximumAttempts && clock.UtcNow - lastActionAtUtc >= ActionRetryDelay)
        {
            TryFallbackOrFail(ShopPurchaseFailureCodes.NoRoute, "vnavmesh rejected three movement command sends for the selected shop NPC.");
            return;
        }

        if (clock.UtcNow - lastActionAtUtc >= ActionRetryDelay)
            TryMoveNow(destination);
    }

    private void TryPrepareNavigationDestination()
    {
        if (selected?.Route == null)
            return;
        if (RequiredNpcApproach is { } approach)
        {
            navigationDestination = approach;
            if (System.Numerics.Vector3.Distance(runtime.PlayerPosition, approach) > RequiredApproachDistance)
                TryMoveNow(approach);
            return;
        }
        if (runtime.TryGetNpc(selected.Offer.NpcId, out var npc))
        {
            navigationDestination = npc.Position;
            navigationUsingLiveNpc = true;
            if (npc.WithinInteractionReach)
            {
                diagnostic("Live vendor is within hitbox-adjusted interaction reach; no movement is needed.");
                return;
            }
            TryMoveNow(npc.Position);
            return;
        }
        if (!selected.Route.RequiresFloorResolution)
        {
            navigationDestination = selected.Route.NpcPosition;
            TryMoveNow(navigationDestination);
            return;
        }
        TryResolveCatalogFloorNow();
    }

    private void TryResolveCatalogFloorNow()
    {
        if (selected?.Route == null || navigationDestination != null)
            return;
        phaseAttempts++;
        lastActionAtUtc = clock.UtcNow;
        if (!runtime.TryResolveFloor(selected.Route.NpcPosition, out var floorPosition))
        {
            SetStatus(
                $"Waiting for vnavmesh to resolve the offline placement floor for {selected.Offer.NpcName} after entering {selected.Route.TerritoryName}.");
            diagnostic($"Offline placement floor query attempt {phaseAttempts} returned no point.");
            return;
        }

        navigationDestination = floorPosition;
        navigationUsingLiveNpc = false;
        phaseAttempts = 0;
        lastActionAtUtc = DateTime.MinValue;
        diagnostic(
            $"Offline placement floor resolved at {floorPosition.X:F2},{floorPosition.Y:F2},{floorPosition.Z:F2}.");
        TryMoveNow(floorPosition);
    }

    private void TryMoveNow(System.Numerics.Vector3? destination = null)
    {
        if (!request.AllowTravel)
        {
            Fail(ShopPurchaseFailureCodes.NoRoute, "Travel is disabled for this purchase; ADS did not start navigation.");
            return;
        }
        if (selected?.Route == null || phaseAttempts >= MaximumAttempts)
            return;
        var target = destination ?? navigationDestination ?? selected.Route.NpcPosition;
        navigationDestination = target;
        lastActionAtUtc = clock.UtcNow;
        if (!runtime.PrepareNavigation(target))
        { SetStatus("Preparing vendor travel; waiting for native mount/takeoff readiness."); return; }
        phaseAttempts++;
        var accepted = runtime.TryMove(target, selected.Offer.NpcName);
        if (accepted)
        {
            navigationOwned = true;
            SetStatus($"Navigation command accepted; monitoring distance to {selected.Offer.NpcName} for up to 120 seconds.");
            diagnostic($"Navigation command accepted on send {phaseAttempts}; distance monitoring is active without resends.");
        }
        else
        {
            SetStatus($"vnavmesh movement command send {phaseAttempts} of {MaximumAttempts} failed; waiting to retry.");
            diagnostic($"Navigation command send {phaseAttempts} of {MaximumAttempts} failed.");
        }
    }

    private void BeginStoppingNavigation(string message, Action continuation)
    {
        if (!navigationOwned)
        {
            continuation();
            return;
        }

        navigationStoppedContinuation = continuation;
        SetPhase(RunnerPhase.StoppingNavigation, message);
        TryStopNavigationNow();
    }

    private void UpdateStoppingNavigation()
    {
        if (!navigationOwned)
        {
            ContinueAfterNavigationStopped();
            return;
        }

        if (clock.UtcNow - lastActionAtUtc >= ActionRetryDelay)
            TryStopNavigationNow();
    }

    private void TryStopNavigationNow()
    {
        if (!navigationOwned || phaseAttempts >= MaximumAttempts)
            return;

        phaseAttempts++;
        lastActionAtUtc = clock.UtcNow;
        var result = runtime.TryStopNavigation();
        diagnostic($"Navigation stop attempt {phaseAttempts} of {MaximumAttempts}: {result}.");
        if (result == ShopNavigationStopResult.Stopped)
        {
            navigationOwned = false;
            ContinueAfterNavigationStopped();
            return;
        }

        SetStatus(
            result == ShopNavigationStopResult.StillRunning
                ? $"Navigation is still running after stop attempt {phaseAttempts} of {MaximumAttempts}; waiting to retry."
                : $"Navigation stop attempt {phaseAttempts} of {MaximumAttempts} could not be verified; waiting to retry.");
        if (phaseAttempts < MaximumAttempts)
            return;

        navigationStoppedContinuation = null;
        Fail(
            ShopPurchaseFailureCodes.NoRoute,
            $"ADS could not verify that its navigation path stopped after {MaximumAttempts} attempts; no NPC or purchase callback was sent.");
    }

    private void ContinueAfterNavigationStopped()
    {
        var continuation = navigationStoppedContinuation;
        navigationStoppedContinuation = null;
        continuation?.Invoke();
    }

    private void UpdateInteracting()
    {
        if (selected == null)
        {
            Fail(ShopPurchaseFailureCodes.NoRoute, "The selected shop NPC was lost.");
            return;
        }

        if (runtime.HasUnexpectedConfirmation)
        {
            Fail(ShopPurchaseFailureCodes.UiMismatch, DescribeBlockingUi("An unexpected confirmation dialog appeared; ADS did not accept it."));
            return;
        }

        if (runtime.IsExpectedShopVisible(selected.Offer.Kind) || runtime.IsSelectionMenuVisible || runtime.IsTalkVisible)
        {
            if (!interactionSent)
            {
                Fail(ShopPurchaseFailureCodes.UiMismatch, DescribeBlockingUi("A shop or selection menu was already open before ADS interacted with the resolved NPC."));
                return;
            }

            SetPhase(RunnerPhase.OpeningMenu, $"Opening {selected.Offer.ShopName}.");
            return;
        }

        if (!request.AllowTravel && !CanInteractWithoutTravel(selected.Offer))
        {
            TryFallbackOrFail(ShopPurchaseFailureCodes.NoRoute,
                "Travel is disabled for this purchase; the selected vendor is no longer within interaction reach.");
            return;
        }

        if (RequiredNpcApproach is { } approach)
        {
            if (System.Numerics.Vector3.Distance(runtime.PlayerPosition, approach) > RequiredApproachDistance)
            {
                BeginNavigation();
                return;
            }
        }
        else if (runtime.TryGetNpc(selected.Offer.NpcId, out var npc) && npc.Distance > InteractionDistance && !npc.WithinInteractionReach)
        {
            if (!HasReachedOfflineInteractionStandOff())
            {
                BeginNavigation();
                return;
            }
        }

        if (!runtime.TryGetNpc(selected.Offer.NpcId, out _))
        {
            waitingForNpcAvailability = true;
            if (clock.UtcNow - lastActionAtUtc >= ActionRetryDelay)
            {
                lastActionAtUtc = clock.UtcNow;
                runtime.PrepareInteraction();
            }
            SetStatus("Waiting for the selected vendor to return within the five-minute purchase limit.");
            return;
        }
        if (waitingForNpcAvailability)
        {
            waitingForNpcAvailability = false;
            phaseStartedAtUtc = clock.UtcNow;
        }

        if (clock.UtcNow - phaseStartedAtUtc > ShopOpeningTimeout
            || (phaseAttempts >= MaximumAttempts && clock.UtcNow - lastActionAtUtc >= ActionRetryDelay))
        {
            diagnostic($"Vendor interaction stopped: {runtime.DescribeNpcAvailability(selected.Offer.NpcId)}");
            TryFallbackOrFail(ShopPurchaseFailureCodes.NoRoute, "The selected shop NPC did not open a supported shop menu.");
            return;
        }

        if (clock.UtcNow - lastActionAtUtc < ActionRetryDelay)
            return;
        lastActionAtUtc = clock.UtcNow;
        if (!runtime.PrepareInteraction())
        { SetStatus("Waiting for native landing/dismount before vendor interaction."); return; }
        phaseAttempts++;
        if (runtime.TryInteractNpc(selected.Offer.NpcId))
        {
            interactionSent = true;
            shopUiOwned = true;
        }
    }

    private bool HasReachedOfflineInteractionStandOff()
        => selected?.Route?.RequiresFloorResolution == true
           && !navigationUsingLiveNpc
           && navigationDestination is { } destination
           && System.Numerics.Vector3.Distance(runtime.PlayerPosition, destination) <= InteractionDistance;

    private void UpdateOpeningMenu()
    {
        if (selected == null)
        {
            Fail(ShopPurchaseFailureCodes.UiMismatch, "The selected shop was lost while opening its menu.");
            return;
        }

        if (runtime.HasUnexpectedConfirmation)
        {
            Fail(ShopPurchaseFailureCodes.UiMismatch, DescribeBlockingUi("An unexpected confirmation dialog appeared; ADS did not accept it."));
            return;
        }

        var needsSalvagerExchangeOpen = ShopMenuRouteResolver.RequiresSalvagerExchangeOpen(selected.Offer)
            && !salvagerExchangeOpenSent;
        if (!needsSalvagerExchangeOpen && runtime.IsExpectedShopVisible(selected.Offer.Kind))
        {
            SetPhase(RunnerPhase.ValidatingUi, "Validating the live shop row against sheet data.");
            return;
        }

        if (clock.UtcNow - phaseStartedAtUtc > ShopOpeningTimeout)
        {
            TryFallbackOrFail(ShopPurchaseFailureCodes.Timeout, "The supported shop addon did not open in time.");
            return;
        }

        if (needsSalvagerExchangeOpen && menuPathIndex == selected.Offer.CallbackPath.Count)
        {
            if (runtime.TryOpenSalvagerExchange(selected.Offer))
            {
                salvagerExchangeOpenSent = true;
                SetStatus("Opening the selected Salvager Lv. 90 item exchange.");
            }
            return;
        }

        if (runtime.IsTalkVisible && request.ClaimAchievementCertificates && selected.Offer.NpcId == 1008145)
        {
            if (clock.UtcNow - lastActionAtUtc >= ActionRetryDelay)
            {
                lastActionAtUtc = clock.UtcNow;
                runtime.TryAdvanceAchievementDialogue();
            }
            return;
        }

        if (!runtime.IsSelectionMenuVisible
            || menuPathIndex >= selected.Offer.MenuPath.Count
            || clock.UtcNow - lastActionAtUtc < ActionRetryDelay)
        {
            return;
        }

        if (phaseAttempts >= MaximumAttempts)
        {
            TryFallbackOrFail(ShopPurchaseFailureCodes.NoRoute, "The selected shop menu did not accept a required menu entry.");
            return;
        }

        var step = selected.Offer.CallbackPath[menuPathIndex];
        ShopMenuPathStep? completedParent = menuPathIndex > 0 ? selected.Offer.CallbackPath[menuPathIndex - 1] : null;
        phaseAttempts++;
        lastActionAtUtc = clock.UtcNow;
        if (!runtime.TrySelectMenu(step, selected.Offer.NpcId, completedParent))
            return;
        menuPathIndex++;
        phaseAttempts = 0;
        SetStatus($"Selected shop menu entry {menuPathIndex} of {selected.Offer.MenuPath.Count}.");
    }

    private void UpdateValidatingUi()
    {
        if (selected == null)
        {
            Fail(ShopPurchaseFailureCodes.UiMismatch, "The selected offer was lost during UI validation.");
            return;
        }

        var validation = runtime.ValidateShopUi(selected);
        ReportValidation(validation);
        switch (validation.State)
        {
            case ShopUiValidationState.Valid:
                SetPhase(RunnerPhase.Purchasing, "Live shop row validated; preparing a bounded purchase batch.");
                break;
            case ShopUiValidationState.Mismatch:
                TryFallbackOrFail(ShopPurchaseFailureCodes.UiMismatch, validation.Message, isUiCandidateFailure: true);
                break;
            default:
                if (clock.UtcNow - phaseStartedAtUtc > ShopOpeningTimeout)
                {
                    TryFallbackOrFail(
                        ShopPurchaseFailureCodes.UiMismatch,
                        $"Timed out validating live shop UI: {validation.Message}",
                        isUiCandidateFailure: true);
                }
                else
                    SetStatus(validation.Message);
                break;
        }
    }

    private void UpdatePurchasing()
    {
        if (selected == null)
        {
            Fail(ShopPurchaseFailureCodes.UiMismatch, "The selected offer was lost before purchase.");
            return;
        }

        RefreshAcquiredTruth();
        if (ReadOutputCount(request.ItemId) != lastVerifiedItemCount)
        {
            Fail(ShopPurchaseFailureCodes.UiMismatch, "Requested-item inventory changed outside a verified purchase callback.");
            return;
        }

        if (status.RemainingQuantity == 0)
        {
            Complete();
            return;
        }

        if (status.RemainingQuantity % selected.Offer.ReceiveCount != 0)
        {
            Fail(ShopPurchaseFailureCodes.UnsupportedOffer, "The remaining quantity is not divisible by the selected shop bundle.");
            return;
        }

        var remainingTransactions = status.RemainingQuantity / (int)selected.Offer.ReceiveCount;
        var outputs = selected.Offer.AllOutputs;
        if (outputs.Any(output => ReadOutputCapacity(output.ItemId, Math.Max(1, output.StackSize))
                    < checked((long)output.Count * remainingTransactions))
            || (!request.CompanyAction && outputs.Count > 1 && !runtime.CanFitPurchaseOutputs(outputs, remainingTransactions)))
        {
            Fail(ShopPurchaseFailureCodes.InventoryCapacity, "Inventory no longer has capacity for every output in the remaining exchange.");
            return;
        }

        var validation = runtime.ValidateShopUi(selected);
        ReportValidation(validation);
        if (validation.State != ShopUiValidationState.Valid)
        {
            TryFallbackOrFail(
                ShopPurchaseFailureCodes.UiMismatch,
                validation.Message,
                isUiCandidateFailure: true);
            return;
        }

        callbackTransactions = Math.Min(
            request.CompanyAction ? 1 : MaximumTransactionsPerCallback,
            status.RemainingQuantity / (int)selected.Offer.ReceiveCount);
        if (callbackTransactions <= 0)
        {
            Fail(ShopPurchaseFailureCodes.UnsupportedOffer, "No exact purchase transaction could be formed for the remaining quantity.");
            return;
        }

        callbackItemCountBefore = lastVerifiedItemCount;
        callbackOutputsBefore = selected.Offer.AllOutputs
            .ToDictionary(output => output.ItemId, output => ReadOutputCount(output.ItemId));
        var before = new Dictionary<ShopCurrencyIdentity, long>();
        foreach (var currency in selected.Offer.Currencies)
        {
            var available = runtime.GetAvailableCurrency(currency);
            var required = checked((long)currency.AmountPerTransaction * callbackTransactions);
            if (available < required)
            {
                Fail(ShopPurchaseFailureCodes.InsufficientCurrency, $"Insufficient {currency.Name} for the next verified purchase batch.");
                return;
            }

            before[currency.Identity] = available;
        }

        callbackCurrenciesBefore = before;
        long nextCurrencySpend = 0;
        if (request.MaximumCurrencySpend.HasValue)
        {
            if (selected.Offer.Currencies.Count != 1)
            {
                Fail(ShopPurchaseFailureCodes.UnsupportedOffer, "A capped currency purchase requires one exact currency.");
                return;
            }
            nextCurrencySpend = checked((long)selected.Offer.Currencies[0].AmountPerTransaction * callbackTransactions);
            if (nextCurrencySpend > request.MaximumCurrencySpend.Value - currencySpendReserved)
            {
                Fail(ShopPurchaseFailureCodes.InsufficientCurrency, "The next purchase batch would exceed maximumCurrencySpend.");
                return;
            }
        }
        if (beforeSubmit != null)
        {
            if (callbackTransactions != 1 || selected.Offer.ReceiveCount != 1
                || selected.Offer.AllOutputs.Count != 1
                || selected.Offer.AllOutputs[0].ItemId != request.ItemId
                || selected.Offer.AllOutputs[0].Count != 1
                || selected.Offer.Currencies.Count != 1)
            {
                Fail(ShopPurchaseFailureCodes.UnsupportedOffer, "Checkpointed purchases require one item and one currency.");
                return;
            }

            var currency = selected.Offer.Currencies[0];
            callbackCheckpoint = new ShopPurchaseCheckpoint(
                request.ItemId,
                1,
                callbackItemCountBefore,
                currency.Identity,
                before[currency.Identity],
                currency.AmountPerTransaction);
            // Persistence must finish before any callback can buy or open a confirmation.
            // An exception leaves the marker intact and Update fails without sending it.
            beforeSubmit(callbackCheckpoint);
            if (!IsRunning || cancelRequested) return;
        }
        if (!runtime.SubmitPurchase(selected, validation.RuntimeRow, callbackTransactions))
        {
            Fail(ShopPurchaseFailureCodes.UiMismatch, "The validated shop callback was not accepted; ADS did not retry it.");
            return;
        }

        anyPurchaseCallbackSent = true;
        awaitingCompanyActionConfirmation = request.CompanyAction;
        currencySpendReserved = checked(currencySpendReserved + nextCurrencySpend);
        SetPhase(
            RunnerPhase.VerifyingInventory,
            $"Verifying inventory and currency deltas for {callbackTransactions} shop transaction(s).");
    }

    private void UpdateVerifyingInventory()
    {
        if (selected == null || callbackTransactions <= 0)
        {
            Fail(ShopPurchaseFailureCodes.UiMismatch, "Purchase verification state was incomplete.");
            return;
        }

        var currentItemCount = ReadOutputCount(request.ItemId);
        var expectedItemDelta = checked((long)selected.Offer.ReceiveCount * callbackTransactions);
        var itemDelta = currentItemCount - callbackItemCountBefore;
        RefreshAcquiredTruth(currentItemCount);
        if (itemDelta < 0 || itemDelta > expectedItemDelta)
        {
            Fail(ShopPurchaseFailureCodes.UiMismatch, "Requested-item inventory changed by an amount that contradicts the submitted shop batch.");
            return;
        }

        var outputsComplete = true;
        foreach (var output in selected.Offer.AllOutputs)
        {
            if (!callbackOutputsBefore.TryGetValue(output.ItemId, out var outputBefore))
            {
                Fail(ShopPurchaseFailureCodes.UiMismatch, "Output verification state was incomplete.");
                return;
            }
            var current = ReadOutputCount(output.ItemId);
            var expectedDelta = checked((long)output.Count * callbackTransactions);
            var actualDelta = current - outputBefore;
            if (actualDelta < 0 || actualDelta > expectedDelta)
            {
                Fail(ShopPurchaseFailureCodes.UiMismatch, $"{output.Name} changed by an amount that contradicts the submitted shop batch.");
                return;
            }
            outputsComplete &= actualDelta == expectedDelta;
        }

        var currenciesComplete = true;
        foreach (var currency in selected.Offer.Currencies)
        {
            if (!callbackCurrenciesBefore.TryGetValue(currency.Identity, out var currencyBefore))
            {
                Fail(ShopPurchaseFailureCodes.UiMismatch, "Currency verification state was incomplete.");
                return;
            }

            var current = runtime.GetAvailableCurrency(currency);
            var expectedDelta = checked((long)currency.AmountPerTransaction * callbackTransactions);
            var actualDelta = currencyBefore - current;
            if (actualDelta < 0 || actualDelta > expectedDelta)
            {
                Fail(ShopPurchaseFailureCodes.UiMismatch, $"{currency.Name} changed by an amount that contradicts the submitted shop batch.");
                return;
            }

            currenciesComplete &= actualDelta == expectedDelta;
        }

        if (itemDelta == expectedItemDelta && outputsComplete && currenciesComplete)
        {
            VerifiedAcquiredQuantity = checked(VerifiedAcquiredQuantity + (int)expectedItemDelta);
            if (callbackCheckpoint != null)
                purchaseVerified!(callbackCheckpoint);
            lastVerifiedItemCount = currentItemCount;
            lastVerifiedCurrencies = selected.Offer.Currencies
                .ToDictionary(currency => currency.Identity, runtime.GetAvailableCurrency);
            lastVerifiedOutputs = selected.Offer.AllOutputs
                .ToDictionary(output => output.ItemId, output => ReadOutputCount(output.ItemId));
            RefreshAcquiredTruth(currentItemCount);
            callbackTransactions = 0;
            callbackCurrenciesBefore = new Dictionary<ShopCurrencyIdentity, long>();
            callbackOutputsBefore = new Dictionary<uint, long>();
            if (status.RemainingQuantity == 0)
                Complete();
            else
                SetPhase(RunnerPhase.ValidatingUi, "Purchase batch verified; revalidating the shop before the next batch.");
            return;
        }

        if (clock.UtcNow - phaseStartedAtUtc > ShopPurchaseTiming.ConfirmationAndVerificationTimeout)
        {
            Fail(ShopPurchaseFailureCodes.Timeout, "Timed out waiting for the exact item and currency deltas; ADS did not resend the callback.");
            return;
        }

        SetStatus("Waiting for the exact item and currency deltas from the submitted shop batch.");
    }

    private void TryFallbackOrFail(string failureCode, string message, bool isUiCandidateFailure = false)
    {
        if (anyPurchaseCallbackSent)
        {
            Fail(failureCode, message);
            return;
        }

        if (navigationOwned)
        {
            BeginStoppingNavigation(
                "Stopping navigation before leaving the current shop candidate.",
                () => TryFallbackOrFail(failureCode, message, isUiCandidateFailure));
            return;
        }

        CloseOwnedShopUi();
        var failedCandidate = selected;
        var failureSummary = failedCandidate == null
            ? message
            : $"shop={failedCandidate.Offer.ShopId}, npc={failedCandidate.Offer.NpcId}, territory={failedCandidate.Offer.TerritoryId}, "
                + $"placement={failedCandidate.Offer.PlacementSource}, path={ShopCatalogBuilder.CallbackPathSignature(failedCandidate.Offer.CallbackPath)}: {message}";
        candidateFailures.Add(failureSummary);
        sawUiCandidateFailure |= isUiCandidateFailure;
        diagnostic($"Candidate {candidateFailures.Count} failed before callback ({failureCode}): {failureSummary}");
        if (fallbackIndex >= fallbacks.Count)
        {
            var finalCode = sawUiCandidateFailure ? ShopPurchaseFailureCodes.UiMismatch : failureCode;
            var finalMessage = candidateFailures.Count <= 1
                ? message
                : $"All {candidateFailures.Count} identical-cost candidates failed before purchase. Last failure: {message}";
            Fail(finalCode, finalMessage);
            return;
        }

        selected = fallbacks[fallbackIndex++];
        teleportCommandAccepted = false;
        navigationDestination = null;
        navigationUsingLiveNpc = false;
        interactionSent = false;
        diagnostic(
            $"Switching to identical-cost fallback {fallbackIndex} of {fallbacks.Count}: shop={selected.Offer.ShopId}, "
            + $"npc={selected.Offer.NpcId}, territory={selected.Offer.TerritoryId}, placement={selected.Offer.PlacementSource}, "
            + $"path={ShopCatalogBuilder.CallbackPathSignature(selected.Offer.CallbackPath)}.");
        status = status with
        {
            SelectedOffer = ShopOfferSelector.ToStatus(selected),
            AlternativeOffers = AlternativeStatuses(selected, selection?.Alternatives ?? []),
        };
        if (!request.AllowTravel)
        {
            SetPhase(RunnerPhase.Resolving, $"Checking nearby fallback {selected.Offer.NpcName} without travel.");
        }
        else if (selected.Route?.RequiresTeleport == true)
        {
            if (!runtime.HasLifestream)
            {
                Fail(ShopPurchaseFailureCodes.MissingDependency, "The identical-cost fallback route requires Lifestream.");
                return;
            }

            BeginTeleport();
        }
        else
        {
            BeginNavigation();
        }
    }

    private ShopSelectionContext BuildSelectionContext(bool companyAction)
        => new(
            runtime.CurrentTerritoryId,
            runtime.PlayerPosition,
            runtime.IsAetheryteUnlocked,
            runtime.IsQuestComplete,
            runtime.GetAvailableCurrency,
            companyAction ? runtime.GetCompanyActionCount : runtime.GetPurchaseOutputCount,
            companyAction ? (_, _) => runtime.GetCompanyActionCapacity() : runtime.GetInventoryCapacity,
            () => companyAction ? runtime.FreeCompanyGrandCompany : runtime.CurrentGrandCompany,
            () => companyAction ? runtime.FreeCompanyRank : runtime.CurrentGrandCompanyRank,
            companyAction ? null : runtime.CanFitPurchaseOutputs);

    private (ShopCatalogResolution Resolution, ShopOfferSelectionResult Selection) ResolvePlan(
        ShopPurchaseRequest purchaseRequest,
        ShopCurrencyIdentity? requiredCurrency = null)
    {
        var nextResolution = purchaseRequest.CompanyAction
            ? catalog.ResolveCompanyAction(purchaseRequest.ItemId, purchaseRequest.Quantity, runtime.FreeCompanyGrandCompany)
            : catalog.Resolve(purchaseRequest.ItemId, purchaseRequest.Quantity);
        if (purchaseRequest.ClaimAchievementCertificates)
            nextResolution = nextResolution with { Offers = nextResolution.Offers.Where(offer => offer.NpcId == 1008145).ToArray() };
        var candidateResolution = nextResolution;
        if (!purchaseRequest.AllowTravel)
        {
            var localOffers = nextResolution.Offers.Where(offer =>
                offer.TerritoryId == runtime.CurrentTerritoryId &&
                (CanInteractWithoutTravel(offer) || shopUiOwned && runtime.IsExpectedShopVisible(offer.Kind))).ToArray();
            if (localOffers.Length == 0 && nextResolution.Offers.Count > 0)
                return (nextResolution, new ShopOfferSelectionResult(null, [], [], ShopPurchaseFailureCodes.NoRoute,
                    "Travel is disabled for this purchase; no supported vendor is within interaction reach and no ADS-owned shop can be reused."));
            candidateResolution = nextResolution with { Offers = localOffers };
        }
        return (nextResolution, ShopOfferSelector.Select(candidateResolution, BuildSelectionContext(purchaseRequest.CompanyAction), requiredCurrency,
            purchaseRequest.ClaimAchievementCertificates));
    }

    private bool CanInteractWithoutTravel(ShopOffer offer)
        => offer.TerritoryId == runtime.CurrentTerritoryId
           && runtime.TryGetNpc(offer.NpcId, out var npc)
           && (npc.WithinInteractionReach || npc.Distance <= InteractionDistance)
           && (GetRequiredNpcApproach(offer) is not { } approach
               || System.Numerics.Vector3.Distance(runtime.PlayerPosition, approach) <= RequiredApproachDistance);

    private void Complete()
        => Finish(
            true,
            RunnerPhase.Completed,
            null,
            $"Purchased exactly {request.Quantity} additional {resolution?.ItemName ?? $"item {request.ItemId}"}.");

    private void Fail(string failureCode, string message)
        => Finish(false, RunnerPhase.Failed, failureCode, message);

    private void Finish(bool succeeded, RunnerPhase terminalPhase, string? failureCode, string message)
    {
        var stopResult = TryFinalNavigationStop();
        if (stopResult == ShopNavigationStopResult.StillRunning)
            message += " Final navigation cleanup reported that the owned path was still running.";
        else if (stopResult == ShopNavigationStopResult.Unverified)
            message += " Final navigation cleanup could not verify that the owned path stopped.";
        RefreshAcquiredTruth();
        // Hold the shop open only when the run succeeded and the caller opted in: a FAILED run must
        // still tear the UI down, or a half-open shop is left for the next caller to trip over.
        if (!((keepShopOpenOnSuccessOverride ?? KeepShopOpen) && succeeded))
            CloseOwnedShopUi();
        navigationStoppedContinuation = null;
        beforeSubmit = null;
        purchaseVerified = null;
        confirmationGuard = null;
        var previous = phase;
        phase = terminalPhase;
        diagnostic($"Phase {PhaseName(previous)} -> {PhaseName(terminalPhase)}: {message}");
        var completed = clock.UtcNow;
        status = status with
        {
            Running = false,
            Done = true,
            Succeeded = succeeded,
            Phase = PhaseName(phase),
            FailureCode = failureCode,
            StatusMessage = message,
            SuccessMessage = succeeded ? message : string.Empty,
            FailureMessage = succeeded ? string.Empty : message,
            LastStartError = lastStartError,
            CompletedAtUtc = completed,
        };
    }

    private void RefreshAcquiredTruth(long? currentItemCount = null)
    {
        if (request.ItemId == 0)
            return;
        var current = currentItemCount ?? ReadOutputCount(request.ItemId);
        var delta = Math.Max(0, current - initialItemCount);
        var acquired = delta > int.MaxValue ? int.MaxValue : (int)delta;
        status = status with
        {
            AcquiredQuantity = acquired,
            RemainingQuantity = Math.Max(0, request.Quantity - acquired),
        };
    }

    private void SetPhase(RunnerPhase next, string message)
    {
        var previous = phase;
        phase = next;
        phaseStartedAtUtc = clock.UtcNow;
        lastActionAtUtc = DateTime.MinValue;
        phaseAttempts = 0;
        lastValidationDiagnostic = string.Empty;
        if (next == RunnerPhase.OpeningMenu)
        {
            menuPathIndex = 0;
            salvagerExchangeOpenSent = false;
        }
        SetStatus(message);
        diagnostic($"Phase {PhaseName(previous)} -> {PhaseName(next)}: {message}");
    }

    private void SetStatus(string message)
    {
        status = status with
        {
            Phase = PhaseName(phase),
            StatusMessage = message,
            LastStartError = lastStartError,
        };
    }

    private void RefreshTerminalNavigationRelease()
    {
        if (!IsRunning && navigationOwned && runtime.TryGetNavigationRunning(out var running) && !running)
            navigationOwned = false;
    }

    private ShopNavigationStopResult? TryFinalNavigationStop()
    {
        if (!navigationOwned)
            return null;

        var result = runtime.TryStopNavigation();
        diagnostic($"Terminal navigation cleanup: {result}.");
        if (result == ShopNavigationStopResult.Stopped)
            navigationOwned = false;
        return result;
    }

    private void ReportValidation(ShopUiValidationResult validation)
    {
        var current = $"{validation.State}:{validation.RuntimeRow}:{validation.Message}";
        if (string.Equals(current, lastValidationDiagnostic, StringComparison.Ordinal))
            return;
        lastValidationDiagnostic = current;
        diagnostic($"Validation {validation.State} row={validation.RuntimeRow}: {validation.Message}");
    }

    private void CloseOwnedShopUi(DateTime? cleanupDeadlineUtc = null)
    {
        if (!shopUiOwned)
            return;
        if (cleanupDeadlineUtc.HasValue)
            runtime.CloseOwnedShopUi(cleanupDeadlineUtc.Value);
        else
            runtime.CloseOwnedShopUi();
        shopUiOwned = false;
    }

    private bool TryGetExternalBalanceChange(out string message)
    {
        message = string.Empty;
        if (selected == null || request.ItemId == 0)
            return false;

        var currentItemCount = ReadOutputCount(request.ItemId);
        if (currentItemCount != lastVerifiedItemCount)
        {
            message = "Requested-item inventory changed outside ADS's verified purchase callback window.";
            return true;
        }

        foreach (var output in selected.Offer.AllOutputs)
        {
            if (!lastVerifiedOutputs.TryGetValue(output.ItemId, out var expected))
            {
                message = $"Tracked {output.Name} state was incomplete before purchase.";
                return true;
            }
            if (ReadOutputCount(output.ItemId) == expected)
                continue;
            message = $"{output.Name} changed outside ADS's verified purchase callback window.";
            return true;
        }

        foreach (var currency in selected.Offer.Currencies)
        {
            if (!lastVerifiedCurrencies.TryGetValue(currency.Identity, out var expected))
            {
                message = $"Tracked {currency.Name} state was incomplete before purchase.";
                return true;
            }

            if (expected < 0)
                continue;

            var actual = runtime.GetAvailableCurrency(currency);
            if (actual == expected)
                continue;
            if (request.ClaimAchievementCertificates && interactionSent && selected.Offer.NpcId == 1008145 &&
                phase is RunnerPhase.Interacting or RunnerPhase.OpeningMenu &&
                currency.Identity == new ShopCurrencyIdentity(ShopCurrencyKind.CurrencyManager, 21172) && actual > expected)
            {
                achievementCertificatesClaimed = checked(achievementCertificatesClaimed + actual - expected);
                lastVerifiedCurrencies = new Dictionary<ShopCurrencyIdentity, long>(lastVerifiedCurrencies) { [currency.Identity] = actual };
                diagnostic($"Jonathas certificate balance increased by {actual - expected}; total claimed this visit={achievementCertificatesClaimed}, balance={actual}. Purchase remains separately guarded.");
                continue;
            }
            message = $"{currency.Name} changed outside ADS's verified purchase callback window.";
            return true;
        }

        return false;
    }

    private void RebaselineTrackedGilAfterTeleport()
    {
        if (selected == null)
            return;

        var trackedGil = selected.Offer.Currencies
            .Where(currency => currency.Kind == ShopCurrencyKind.Gil)
            .ToArray();
        if (trackedGil.Length == 0)
            return;

        var rebased = new Dictionary<ShopCurrencyIdentity, long>(lastVerifiedCurrencies);
        foreach (var currency in trackedGil)
            rebased[currency.Identity] = runtime.GetAvailableCurrency(currency);
        lastVerifiedCurrencies = rebased;
        diagnostic("Confirmed teleport arrival; re-baselined tracked gil while preserving item, output, and non-gil baselines.");
    }

    private void ReportSelectionDiagnostics(ShopOfferSelectionResult result)
    {
        for (var index = 0; index < result.Alternatives.Count; index++)
        {
            var candidate = result.Alternatives[index];
            var route = candidate.Route == null
                ? "unreachable"
                : candidate.Route.RequiresTeleport
                    ? $"teleport:{candidate.Route.AetheryteId}:{candidate.Route.RouteDistance:F1}"
                    : $"same-territory:{candidate.Route.RouteDistance:F1}";
            diagnostic(
                $"Evaluated candidate {index + 1}/{result.Alternatives.Count}: shop={candidate.Offer.ShopId}, npc={candidate.Offer.NpcId}, "
                + $"territory={candidate.Offer.TerritoryId}, placement={candidate.Offer.PlacementSource}, route={route}, "
                + $"gate={candidate.GateSatisfied}, affordable={candidate.Affordable}, capacity={candidate.CapacitySatisfied}, "
                + $"rejection={candidate.EvaluationFailureCode ?? "none"}.");
        }

        if (result.Selected != null)
        {
            diagnostic(
                $"Ranked identical-cost candidates: selected shop={result.Selected.Offer.ShopId}, npc={result.Selected.Offer.NpcId}; "
                + $"fallbacks={result.IdenticalCostFallbacks.Count}.");
        }
        else
        {
            diagnostic($"No candidate selected: failure={result.FailureCode ?? "none"}, message={result.Message}");
        }
    }

    private static IReadOnlyList<ShopPurchaseOfferStatus> AlternativeStatuses(
        EvaluatedShopOffer? current,
        IReadOnlyList<EvaluatedShopOffer> alternatives)
        => alternatives
            .Where(offer => !ReferenceEquals(offer, current))
            .Select(ShopOfferSelector.ToStatus)
            .ToArray();

    private static ShopPurchaseStatusSnapshot EmptyStatus()
        => new(
            false,
            false,
            null,
            "idle",
            0,
            string.Empty,
            0,
            0,
            0,
            null,
            [],
            null,
            "No shop purchase has been started.",
            string.Empty,
            string.Empty,
            string.Empty,
            null);

    private static string PhaseName(RunnerPhase value)
        => value switch
        {
            RunnerPhase.Idle => "idle",
            RunnerPhase.Resolving => "resolving",
            RunnerPhase.Teleporting => "teleporting",
            RunnerPhase.Navigating => "navigating",
            RunnerPhase.StoppingNavigation => "stopping-navigation",
            RunnerPhase.Interacting => "interacting",
            RunnerPhase.OpeningMenu => "opening-menu",
            RunnerPhase.ValidatingUi => "validating-ui",
            RunnerPhase.Purchasing => "purchasing",
            RunnerPhase.VerifyingInventory => "verifying-inventory",
            RunnerPhase.Completed => "completed",
            RunnerPhase.Failed => "failed",
            RunnerPhase.Cancelled => "cancelled",
            _ => "unknown",
        };
}
