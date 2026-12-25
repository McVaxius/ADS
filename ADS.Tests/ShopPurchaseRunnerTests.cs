using System.Numerics;
using ADS.Models;
using ADS.Services;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace ADS.Tests;

public sealed class ShopPurchaseRunnerTests
{
    [Theory]
    [InlineData("gil", 1)]
    [InlineData("item", 500)]
    [InlineData("tomestone", 28)]
    [InlineData("company-seal", 20)]
    [InlineData("mgp", 29)]
    [InlineData("wolf-mark", 25)]
    [InlineData("allied-seal", 27)]
    [InlineData("currency-manager", 21172)]
    [InlineData("free-company-credit", 0)]
    public void CurrencyRequestsAcceptCatalogIdentitiesAndPreserveOwnership(string kind, uint itemId)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        { operationId = "vmx-owned", itemId = 100, quantity = 105, currencyKind = kind, currencyItemId = itemId, maximumCurrencySpend = 200L });
        Assert.True(ShopPurchaseRequest.TryParseCurrencyJson(json, out var request, out var currency, out var error), error);
        Assert.Equal("vmx-owned", request.OperationId);
        Assert.Equal(200, request.MaximumCurrencySpend);
        Assert.True(request.AllowTravel);
        Assert.Equal(itemId, currency.ItemId);
        Assert.Equal(kind, ShopOfferSelector.CurrencyKindName(currency.Kind));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CurrencyRequestsPreserveExplicitTravelChoice(bool allowTravel)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        { operationId = "stock-owner", itemId = 100, quantity = 3, currencyKind = "gil", currencyItemId = 1, maximumCurrencySpend = 200L, allowTravel });
        Assert.True(ShopPurchaseRequest.TryParseCurrencyJson(json, out var request, out _, out var error), error);
        Assert.Equal(allowTravel, request.AllowTravel);
        Assert.Equal("stock-owner", request.OperationId);
        Assert.Equal(200, request.MaximumCurrencySpend);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("0")]
    [InlineData("\"false\"")]
    [InlineData("[]")]
    [InlineData("{}")]
    public void CurrencyRequestsRejectMalformedTravelChoice(string travelJson)
    {
        var json = "{\"operationId\":\"stock-owner\",\"itemId\":100,\"quantity\":1,\"currencyKind\":\"gil\",\"currencyItemId\":1,\"maximumCurrencySpend\":200,\"allowTravel\":" + travelJson + "}";
        Assert.False(ShopPurchaseRequest.TryParseCurrencyJson(json, out _, out _, out var error));
        Assert.Contains("allowTravel", error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    public void LegacyAndExplicitTravelRequestsRetainTeleportAndApproach(bool? allowTravel)
    {
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        var runner = new ShopPurchaseRunner(new FakeCatalog(Resolution(1, [Offer(10, 100, 1, 2)])), runtime, new FakeClock());
        var request = new ShopPurchaseRequest(100, 1);
        if (allowTravel.HasValue) request = request with { AllowTravel = allowTravel.Value };
        Assert.True(request.AllowTravel);
        Assert.True(runner.Start(request));
        Drive(runner);
        Assert.True(runner.Status.Succeeded);
        Assert.Equal(1, runtime.TeleportCount);
        Assert.Equal(1, runtime.MoveCount);
    }

    [Theory]
    [InlineData("remote")]
    [InlineData("distant")]
    [InlineData("missing")]
    [InlineData("required-approach")]
    public void LocalOnlyRequestsFailWithoutTeleportApproachOrFloorQueries(string scenario)
    {
        var runtime = new FakeRuntime { HasVnavmesh = false, HasLifestream = false };
        var offer = Offer(10, 100, 1, scenario == "remote" ? 2u : 1u);
        if (scenario == "distant") runtime.NpcDistances[100] = 20;
        if (scenario == "missing")
        {
            runtime.MissingNpcIds.Add(100);
            offer = offer with { RequiresFloorResolution = true };
        }
        if (scenario == "required-approach")
        {
            runtime.CurrentTerritoryId = 156;
            offer = offer with { NpcId = 1008119, TerritoryId = 156 };
        }
        var runner = new ShopPurchaseRunner(new FakeCatalog(Resolution(1, [offer])), runtime, new FakeClock());
        var request = new ShopPurchaseRequest(100, 1) { AllowTravel = false };
        Assert.Equal(ShopPurchaseFailureCodes.NoRoute, runner.Preview(request).FailureCode);
        Assert.True(runner.Start(request));
        Drive(runner);
        Assert.Equal(ShopPurchaseFailureCodes.NoRoute, runner.Status.FailureCode);
        Assert.Equal(0, runtime.TeleportCount);
        Assert.Equal(0, runtime.AethernetTransfers);
        Assert.Equal(0, runtime.MoveCount);
        Assert.Equal(0, runtime.StopNavigationCount);
        Assert.Equal(0, runtime.FloorResolveCount);
        Assert.Empty(runtime.InteractedNpcIds);
        Assert.Equal(0, runtime.SubmitCount);
    }

    [Theory]
    [InlineData(2.5f, false)]
    [InlineData(4.5f, true)]
    public void LocalOnlyRequestsBuyFromVerifiedNearbyVendorWithoutTravelPlugins(float distance, bool withinReach)
    {
        var runtime = new FakeRuntime { HasVnavmesh = false, HasLifestream = false, ApplyItemDelta = true, ApplyCurrencyDelta = true };
        runtime.NpcDistances[100] = distance;
        if (withinReach) runtime.NpcWithinInteractionReach.Add(100);
        var runner = CreateRunner(3, runtime, new FakeClock());
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 3)
            { AllowTravel = false, OperationId = "stock-owner", MaximumCurrencySpend = 3 }, false,
            new ShopCurrencyIdentity(ShopCurrencyKind.Item, 500)));
        Drive(runner);
        Assert.True(runner.Status.Succeeded);
        Assert.Equal("stock-owner", runner.Status.OperationId);
        Assert.Equal(3, runner.Status.AcquiredQuantity);
        Assert.Equal([100u], runtime.InteractedNpcIds);
        Assert.Equal(1, runtime.SubmitCount);
        Assert.Equal(0, runtime.TeleportCount);
        Assert.Equal(0, runtime.MoveCount);
        Assert.Equal(0, runtime.StopNavigationCount);
    }

    [Fact]
    public void LocalOnlySelectionUsesNearbyVendorInsteadOfCheaperRemoteOffer()
    {
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        var local = Offer(10, 100, 1) with { Currencies = [new(ShopCurrencyKind.Item, 500, "Fixture Token", 2)] };
        var remote = Offer(11, 101, 1, 2);
        var runner = new ShopPurchaseRunner(new FakeCatalog(Resolution(1, [remote, local])), runtime, new FakeClock());
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1) { AllowTravel = false }));
        Drive(runner);
        Assert.True(runner.Status.Succeeded);
        Assert.Equal([100u], runtime.SubmittedNpcIds);
        Assert.Equal(9_998, runtime.GetAvailableCurrency(local.Currencies[0]));
        Assert.Equal(0, runtime.TeleportCount);
        Assert.Equal(0, runtime.MoveCount);
    }

    [Theory]
    [InlineData("distant")]
    [InlineData("missing")]
    [InlineData("territory-changed")]
    [InlineData("character-changed")]
    public void LocalOnlyRequestsRecheckVendorAndOwnerBeforeInteraction(string scenario)
    {
        var runtime = new FakeRuntime();
        var runner = CreateRunner(1, runtime, new FakeClock());
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1) { AllowTravel = false }));
        runner.Update();
        Assert.Equal("interacting", runner.Status.Phase);
        if (scenario == "distant") runtime.NpcDistances[100] = 20;
        if (scenario == "missing") runtime.MissingNpcIds.Add(100);
        if (scenario == "territory-changed") runtime.CurrentTerritoryId = 2;
        if (scenario == "character-changed") runtime.CharacterId = 2;
        Drive(runner);
        Assert.False(runner.Status.Succeeded);
        Assert.Equal(scenario == "character-changed" ? ShopPurchaseFailureCodes.Cancelled : ShopPurchaseFailureCodes.NoRoute,
            runner.Status.FailureCode);
        Assert.Empty(runtime.InteractedNpcIds);
        Assert.Equal(0, runtime.SubmitCount);
        Assert.Equal(0, runtime.TeleportCount);
        Assert.Equal(0, runtime.MoveCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LocalOnlyFallbackRechecksReachWithoutStartingNavigation(bool fallbackMoved)
    {
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        runtime.NpcValidations[100] = ShopUiValidationResult.Mismatch("wrong first shop");
        var runner = new ShopPurchaseRunner(new FakeCatalog(Resolution(1, [Offer(10, 100, 1), Offer(11, 101, 1)])),
            runtime, new FakeClock());
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1) { AllowTravel = false }));
        if (fallbackMoved) runtime.NpcDistances[101] = 20;
        Drive(runner);
        Assert.Equal(!fallbackMoved, runner.Status.Succeeded);
        Assert.Equal(fallbackMoved ? 0 : 1, runtime.SubmitCount);
        Assert.Equal(fallbackMoved ? new[] { 100u } : new[] { 100u, 101u }, runtime.InteractedNpcIds);
        Assert.Equal(0, runtime.TeleportCount);
        Assert.Equal(0, runtime.MoveCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LocalOnlyRequestsReuseOwnedOpenShopAndStillValidateItsExactRow(bool mismatch)
    {
        var runtime = new FakeRuntime { HasVnavmesh = false, ApplyItemDelta = true, ApplyCurrencyDelta = true };
        var runner = CreateRunner(1, runtime, new FakeClock());
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1) { AllowTravel = false }, true));
        Drive(runner);
        Assert.True(runner.Status.Succeeded);
        Assert.True(runtime.IsAnyShopVisible);
        runtime.MissingNpcIds.Add(100);
        if (mismatch) runtime.Validation = ShopUiValidationResult.Mismatch("owned shop row changed");
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1) { AllowTravel = false }, false));
        Drive(runner);
        Assert.Equal(!mismatch, runner.Status.Succeeded);
        Assert.Equal(mismatch ? 1 : 2, runtime.SubmitCount);
        if (mismatch) Assert.Equal(ShopPurchaseFailureCodes.UiMismatch, runner.Status.FailureCode);
        Assert.Equal([100u], runtime.InteractedNpcIds);
        Assert.Equal(0, runtime.TeleportCount);
        Assert.Equal(0, runtime.MoveCount);
    }

    [Fact]
    public void LocalOnlyRequestsCannotTakeOwnershipOfAnExistingUserShop()
    {
        var runtime = new FakeRuntime { ExpectedShopVisible = true };
        var runner = CreateRunner(1, runtime, new FakeClock());
        Assert.False(runner.Start(new ShopPurchaseRequest(100, 1) { AllowTravel = false }));
        Assert.Equal(ShopPurchaseFailureCodes.UiMismatch, runner.LastStartFailureCode);
        Assert.Equal(0, runtime.SubmitCount);
        Assert.Equal(0, runtime.CloseUiCount);
        Assert.True(runtime.IsAnyShopVisible);
    }

    [Theory]
    [InlineData("gil", 0, "owned", 100)]
    [InlineData("free-company-credit", 1, "owned", 100)]
    [InlineData("item", 0, "owned", 100)]
    [InlineData("unknown", 1, "owned", 100)]
    [InlineData("gil", 1, "", 100)]
    [InlineData("gil", 1, "owned", -1)]
    public void InvalidCurrencyAuthorizationCannotCreateARequest(string kind, uint itemId, string operationId, long cap)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        { operationId, itemId = 100, quantity = 1, currencyKind = kind, currencyItemId = itemId, maximumCurrencySpend = cap });
        Assert.False(ShopPurchaseRequest.TryParseCurrencyJson(json, out _, out _, out var error));
        Assert.NotEmpty(error);
        Assert.False(ShopPurchaseRequest.TryParseCurrencyJson("{}", out _, out _, out _));
    }

    [Theory]
    [InlineData(200, 2, 100, true, true)]
    [InlineData(198, 1, 99, false, true)]
    [InlineData(197, 0, 0, false, true)]
    [InlineData(0, 0, 0, false, true)]
    [InlineData(200, 2, 100, true, false)]
    [InlineData(198, 1, 99, false, false)]
    [InlineData(197, 0, 0, false, false)]
    [InlineData(0, 0, 0, false, false)]
    public void BulkCurrencyCapsAreCumulativeAndCheckedBeforeEveryCallback(long cap, int callbacks, int transactions, bool succeeds, bool allowTravel)
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        var currency = new ShopCurrencyIdentity(ShopCurrencyKind.Item, 500);
        var offer = Offer(10, 100, 100) with
        { ReceiveCount = 5, Currencies = [new(ShopCurrencyKind.Item, 500, "Fixture Token", 2)] };
        var runner = new ShopPurchaseRunner(new FakeCatalog(Resolution(500, [offer])), runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 500)
            { OperationId = "vmx-bulk", MaximumCurrencySpend = cap, AllowTravel = allowTravel }, false, currency));
        DriveWithTime(runner, clock);
        Assert.Equal(succeeds, runner.Status.Succeeded);
        Assert.Equal(callbacks, runtime.SubmitCount);
        Assert.Equal(transactions * 5, runtime.ItemCount);
        Assert.Equal(10_000 - transactions * 2, runtime.GetAvailableCurrency(offer.Currencies[0]));
        Assert.Equal("vmx-bulk", runner.Status.OperationId);
        if (!succeeds) Assert.Equal(ShopPurchaseFailureCodes.InsufficientCurrency, runner.Status.FailureCode);
    }

    [Fact]
    public void CappedPurchaseCannotStartWithoutAnExactCurrencyAndOperation()
    {
        var runtime = new FakeRuntime();
        var runner = CreateRunner(1, runtime, new FakeClock());
        Assert.False(runner.Start(new ShopPurchaseRequest(100, 1) { MaximumCurrencySpend = 100 }));
        Assert.False(runner.Start(new ShopPurchaseRequest(100, 1) { OperationId = "owned", MaximumCurrencySpend = 100 }));
        Assert.Equal(0, runtime.SubmitCount);
    }

    [Fact]
    public void CertificateVisibleRowsMustMatchTheirGlobalReceiveAndCurrency()
    {
        var values = new long[3325];
        values[3] = 3; values[4] = 2;
        values[1066] = 7561; values[456] = 2; values[1310] = 2;
        values[1067] = 6212; values[457] = 2; values[1311] = 1;
        ShopRuntimeExchangeItem[] receives = [new(7545, 1), new(6212, 1), new(7561, 1)];
        ShopCurrencyCost[] costs = [new(ShopCurrencyKind.CurrencyManager, 21172, "Achievement Certificate", 2)];
        ShopUiValidationResult Validate(bool certificate = true) => ExchangeShopRuntimeValidator.ValidateCurrency(values, "", receives,
            21172, "Special Shop 1769813", 7561, 1, costs, certificate);
        Assert.Equal(ShopUiValidationState.Valid, Validate().State);
        Assert.Equal(2, Validate().RuntimeRow);
        Assert.NotEqual(ShopUiValidationState.Valid, Validate(false).State);
        values[1310] = 1;
        Assert.Equal(ShopUiValidationState.Mismatch, Validate().State);
        values[1310] = 2; values[456] = 3;
        Assert.Equal(ShopUiValidationState.Mismatch, Validate().State);
        values[456] = 2; values[3] = 4;
        Assert.Equal(ShopUiValidationState.Mismatch, Validate().State);
    }

    [Theory]
    [InlineData("arrived", true)]
    [InlineData("stuck-at-main", false)]
    [InlineData("character-changed", false)]
    [InlineData("cancelled", false)]
    [InlineData("salvager-arrived", true)]
    [InlineData("salvager-stuck-at-main", false)]
    [InlineData("salvager-cancelled", false)]
    public void CityTransferRequiresActualVendorTerritoryArrival(string scenario, bool succeeds)
    {
        var isSalvager = scenario.StartsWith("salvager-", StringComparison.Ordinal);
        var clock = new FakeClock();
        var runtime = new FakeRuntime
        {
            ApplyItemDelta = true,
            ApplyCurrencyDelta = true,
            AethernetArrives = !isSalvager && scenario != "stuck-at-main",
        };
        var offer = isSalvager
            ? Offer(1770756, 1006005, 1, 128) with { AetheryteRoutes = [new(8, "Limsa Lominsa Lower Decks", Vector3.Zero, 100, 129, 41)] }
            : Offer(1769813, 1008145, 1, 133) with { AetheryteRoutes = [new(2, "Gridania", Vector3.Zero, 100, 132, 27)] };
        var runner = new ShopPurchaseRunner(new FakeCatalog(Resolution(1, [offer])), runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));
        DriveUntil(runner, () => runner.Status.Phase == "teleporting");
        var crystal = Assert.Single(offer.AetheryteRoutes);
        Assert.Equal(crystal.TransferTerritoryId, runtime.CurrentTerritoryId);
        Assert.Empty(runtime.InteractedNpcIds);

        var route = new ResolvedShopRoute(offer.TerritoryId, offer.TerritoryName, offer.NpcPosition, true,
            crystal.AetheryteId, crystal.AetheryteName, crystal.DistanceToNpc,
            TransferTerritoryId: crystal.TransferTerritoryId, AethernetId: crystal.AethernetId);
        var (usesNamedTransfer, command) = DalamudShopPurchaseRuntime.ResolveSalvagerAethernetCommand(route, id => id switch
        {
            8 => (129u, 1u, true, null),
            41 => (128u, 1u, false, "The Aftcastle"),
            _ => default,
        });
        Assert.Equal(isSalvager, usesNamedTransfer);
        Assert.Equal(isSalvager ? "/li The Aftcastle" : null, command);

        if (isSalvager)
        {
            var invalid = DalamudShopPurchaseRuntime.ResolveSalvagerAethernetCommand(route,
                id => id == 8 ? (129u, 1u, true, null) : (128u, 2u, false, "The Aftcastle"));
            Assert.True(invalid.IsSalvagerRoute);
            Assert.Null(invalid.Command);

            clock.Advance(TimeSpan.FromSeconds(2.1));
            runner.Update();
            Assert.Equal(1, runtime.AethernetTransfers);
            clock.Advance(TimeSpan.FromSeconds(2.1));
            runner.Update();
            Assert.Equal(1, runtime.AethernetTransfers);
            Assert.Equal(crystal.TransferTerritoryId, runtime.CurrentTerritoryId);
            Assert.Equal(0, runtime.MoveCount);
            Assert.Equal(0, runtime.MenuSelectCount);
            Assert.Empty(runtime.InteractedNpcIds);
            Assert.Equal(0, runtime.SubmitCount);
            if (succeeds) runtime.CurrentTerritoryId = offer.TerritoryId;
        }

        if (scenario == "character-changed") runtime.CharacterId++;
        if (scenario is "cancelled" or "salvager-cancelled") runner.Cancel("FULL STOP");
        DriveWithTime(runner, clock);
        Assert.Equal(succeeds, runner.Status.Succeeded);
        Assert.Equal(1, runtime.TeleportCount);
        Assert.Equal(isSalvager || scenario is "arrived" or "stuck-at-main" ? 1 : 0, runtime.AethernetTransfers);
        if (isSalvager && succeeds)
        {
            Assert.Equal(1006005u, Assert.Single(runtime.InteractedNpcIds));
            Assert.Equal(1006005u, Assert.Single(runtime.SubmittedNpcIds));
        }
        if (!succeeds) { Assert.Empty(runtime.InteractedNpcIds); Assert.Equal(0, runtime.SubmitCount); }
    }

    [Theory]
    [InlineData("claimed", true)]
    [InlineData("no-award", false)]
    [InlineData("spent-during-dialogue", false)]
    [InlineData("cancelled", false)]
    [InlineData("owner-refused", false)]
    public void CertificateVisitRequiresActualFundsAndAGuardedReceipt(string scenario, bool succeeds)
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        var currency = new ShopCurrencyIdentity(ShopCurrencyKind.CurrencyManager, 21172);
        runtime.SetCurrency(currency, scenario == "spent-during-dialogue" ? 4 : 0);
        var offer = Offer(1769813, 1008145, 1) with
        { Currencies = [new(ShopCurrencyKind.CurrencyManager, 21172, "Achievement Certificate", 2)] };
        var runner = new ShopPurchaseRunner(new FakeCatalog(Resolution(1, [offer])), runtime, clock);
        long quotedBalance = -1;
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1) { ClaimAchievementCertificates = true }, false, currency,
            quote => { quotedBalance = quote.CurrencyBefore; if (scenario == "owner-refused") throw new InvalidOperationException("cap exhausted"); }, _ => { }));
        DriveUntil(runner, () => runner.Status.Phase == "opening-menu");
        if (scenario != "no-award") runtime.SetCurrency(currency, scenario == "spent-during-dialogue" ? 3 : 6);
        if (scenario == "cancelled") runner.Cancel("FULL STOP");
        DriveWithTime(runner, clock);
        Assert.Equal(succeeds, runner.Status.Succeeded);
        Assert.Equal(succeeds ? 1 : 0, runtime.SubmitCount);
        Assert.True(runtime.CloseUiCount > 0);
        if (succeeds)
        {
            Assert.Equal(6, quotedBalance);
            Assert.Equal(6, runner.Status.AchievementCertificatesClaimed);
            Assert.Equal(4, runtime.GetAvailableCurrency(offer.Currencies[0]));
            Assert.Equal(1, runner.VerifiedAcquiredQuantity);
        }
    }

    [Theory]
    [InlineData("success")]
    [InlineData("missing-credit-delta")]
    [InlineData("changed-company")]
    [InlineData("cancelled")]
    [InlineData("unreadable-inventory")]
    public void CompanyActionsUseSeparateInventoryAndRequireVerifiedCreditDeltas(string scenario)
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime
        {
            ApplyItemDelta = true,
            ApplyCurrencyDelta = scenario != "missing-credit-delta",
            ItemCount = 999,
            ShowConfirmationAfterSubmit = true,
            AcceptOwnedConfirmation = true,
        };
        var currency = new ShopCurrencyIdentity(ShopCurrencyKind.FreeCompanyCredit, 0);
        runtime.SetCurrency(currency, 100_000);
        var offer = Offer(10, 100, 2) with
        {
            Kind = ShopOfferKind.CompanyActionShop,
            ReceiveItemName = "Seal Sweetener II",
            Currencies = [new(ShopCurrencyKind.FreeCompanyCredit, 0, "Free Company Credits", 7000)],
        };
        var runner = new ShopPurchaseRunner(new FakeCatalog(Resolution(2, [offer])), runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 2) { CompanyAction = true, OperationId = "fc-owned" }, false, currency));
        DriveUntil(runner, () => runner.Status.Phase == "validating-ui");
        if (scenario == "changed-company") runtime.FreeCompanyId++;
        if (scenario == "cancelled") runner.Cancel("test full stop");
        if (scenario == "unreadable-inventory") runtime.CompanyInventoryReady = false;
        DriveWithTime(runner, clock);
        Assert.Equal("fc-owned", runner.Status.OperationId);
        Assert.True(runner.Status.CompanyAction);
        Assert.Equal(999, runtime.ItemCount);
        Assert.All(runtime.SubmittedBatches, batch => Assert.Equal(1, batch));
        if (scenario == "success")
        {
            Assert.True(runner.Status.Succeeded, runner.Status.FailureMessage);
            Assert.Equal(2, runtime.CompanyActionCount);
            Assert.Equal(86_000, runtime.GetAvailableCurrency(offer.Currencies[0]));
        }
        else
        {
            Assert.False(runner.Status.Succeeded);
            Assert.Equal(scenario == "missing-credit-delta" ? 1 : 0, runtime.SubmitCount);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CompanyActionWaitsForDelayedConfirmationBeforeRefreshingInventory(bool dialogAppears)
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime { AcceptOwnedConfirmation = true };
        var currency = new ShopCurrencyIdentity(ShopCurrencyKind.FreeCompanyCredit, 0);
        runtime.SetCurrency(currency, 100_000);
        var offer = Offer(10, 100, 1) with
        {
            Kind = ShopOfferKind.CompanyActionShop,
            ReceiveItemName = "Seal Sweetener II",
            Currencies = [new(ShopCurrencyKind.FreeCompanyCredit, 0, "Free Company Credits", 7000)],
        };
        var runner = new ShopPurchaseRunner(new FakeCatalog(Resolution(1, [offer])), runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1) { CompanyAction = true }, false, currency));
        DriveUntil(runner, () => runtime.SubmitCount == 1);

        // Submission closes the FC inventory windows before the native dialog may appear.
        runtime.CompanyInventoryReady = false;
        var inventoryPreparationsBeforeDialog = runtime.CompanyInventoryPreparationCount;
        clock.Advance(TimeSpan.FromSeconds(2));
        runner.Update();

        Assert.True(runner.IsRunning);
        Assert.Equal(inventoryPreparationsBeforeDialog, runtime.CompanyInventoryPreparationCount);
        Assert.Equal(0, runtime.AcceptedConfirmationCount);
        Assert.Equal(1, runtime.SubmitCount);
        Assert.Equal(0, runner.VerifiedAcquiredQuantity);

        if (dialogAppears)
        {
            runtime.HasUnexpectedConfirmation = true;
            runner.Update();
            Assert.Equal(1, runtime.AcceptedConfirmationCount);

            runtime.CompanyInventoryReady = true;
            runtime.CompanyActionCount = 1;
            runtime.AdjustCurrency(currency, -7000);
            DriveWithTime(runner, clock);

            Assert.True(runner.Status.Succeeded, runner.Status.FailureMessage);
            Assert.Equal(1, runner.VerifiedAcquiredQuantity);
            Assert.Equal(93_000, runtime.GetAvailableCurrency(offer.Currencies[0]));
            Assert.True(runtime.CompanyInventoryPreparationCount > inventoryPreparationsBeforeDialog);
        }
        else
        {
            DriveWithTime(runner, clock);

            Assert.Equal(ShopPurchaseFailureCodes.Timeout, runner.Status.FailureCode);
            Assert.Equal(inventoryPreparationsBeforeDialog, runtime.CompanyInventoryPreparationCount);
            Assert.Equal(0, runtime.AcceptedConfirmationCount);
            Assert.Equal(0, runner.VerifiedAcquiredQuantity);
        }

        Assert.Equal(1, runtime.SubmitCount);
    }

    [Theory]
    [InlineData("Purchase Seal Sweetener II for 7000 company credits?", true)]
    [InlineData("Purchase Seal Sweetener II for 700 company credits?", false)]
    [InlineData("Purchase Seal Sweetener for 7000 company credits?", false)]
    public void CompanyActionPromptRequiresExactActionAndPrice(string prompt, bool expected)
    {
        var offer = Offer(10, 100, 1) with
        {
            Kind = ShopOfferKind.CompanyActionShop, ReceiveItemName = "Seal Sweetener II",
            Currencies = [new(ShopCurrencyKind.FreeCompanyCredit, 0, "Free Company Credits", 7000)],
        };
        var now = new FakeClock().UtcNow;
        var evaluated = new EvaluatedShopOffer(offer, null, [], true, true, true, null);
        var token = new ShopConfirmationToken(evaluated, 1, now);
        Assert.Equal(expected, token.TryConsumePrompt(prompt, now));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MissingVendorWaitsWithinExistingRunLimitWithoutSendingCommands(bool vendorReturns)
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        var runner = CreateRunner(1, runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));
        DriveUntil(runner, () => runner.Status.Phase == "interacting");
        runtime.MissingNpcIds.Add(100);
        clock.Advance(TimeSpan.FromSeconds(45));
        runner.Update();
        Assert.True(runner.IsRunning);
        Assert.Empty(runtime.InteractedNpcIds);
        Assert.Equal(0, runtime.SubmitCount);
        if (vendorReturns)
        {
            runtime.MissingNpcIds.Remove(100);
            clock.Advance(TimeSpan.FromSeconds(2));
            Drive(runner);
            Assert.True(runner.Status.Succeeded, runner.Status.FailureMessage);
            Assert.Equal(1, runtime.SubmitCount);
        }
        else
        {
            clock.Advance(TimeSpan.FromMinutes(5));
            runner.Update();
            Assert.False(runner.Status.Succeeded);
            Assert.False(runner.IsRunning);
            Assert.Equal(ShopPurchaseFailureCodes.Timeout, runner.Status.FailureCode);
            Assert.Empty(runtime.InteractedNpcIds);
            Assert.Equal(0, runtime.SubmitCount);
        }
    }

    [Fact]
    public void LandingDoesNotConsumeVendorInteractionAttempts()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true, ReadyToInteract = false };
        var runner = CreateRunner(1, runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));
        DriveUntil(runner, () => runner.Status.Phase == "interacting");
        for (var check = 0; check < 4; check++)
        {
            clock.Advance(TimeSpan.FromSeconds(2));
            runner.Update();
        }
        Assert.True(runner.IsRunning);
        Assert.Empty(runtime.InteractedNpcIds);
        runtime.ReadyToInteract = true;
        clock.Advance(TimeSpan.FromSeconds(2));
        Drive(runner);
        Assert.True(runner.Status.Succeeded, runner.Status.FailureMessage);
        Assert.Equal(1, runtime.SubmitCount);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    public void GuardedPurchaseRetainsIdentityAndChecksAuthorizationBeforeSubmitAndConfirmation(bool allowSubmit, bool allowConfirmation, bool allowTravel)
    {
        var runtime = new FakeRuntime { ShowConfirmationAfterSubmit = true, AcceptOwnedConfirmation = true };
        var runner = CreatePoeticsRunner(runtime, new FakeClock());
        ShopPurchaseCheckpoint? receipt = null;
        var confirmed = 0;
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1) { OperationId = "owner-test", AllowTravel = allowTravel }, false, Poetics,
            quote =>
            {
                Assert.Equal(0, runtime.SubmitCount);
                if (!allowSubmit) throw new InvalidOperationException("Budget save refused.");
                receipt = quote;
            }, _ => confirmed++, quote => allowConfirmation && quote == receipt));
        DriveUntil(runner, () => !runner.IsRunning || runtime.AcceptedConfirmationCount == 1);
        Assert.Equal("owner-test", runner.Status.OperationId);
        Assert.Equal(allowSubmit ? 1 : 0, runtime.SubmitCount);
        Assert.Equal(allowSubmit && allowConfirmation ? 1 : 0, runtime.AcceptedConfirmationCount);
        Assert.Equal(0, confirmed);
        if (allowSubmit && allowConfirmation)
        {
            runtime.ItemCount = 1;
            runtime.AdjustCurrency(Poetics, -150);
            runner.Update();
            Assert.True(runner.Status.Succeeded);
            Assert.Equal(1, confirmed);
        }
        else Assert.False(runner.Status.Succeeded);
        Assert.Equal(allowSubmit ? 1 : 0, runtime.SubmitCount);
        runtime.HasUnexpectedConfirmation = false; // Owned UI cleanup has settled.
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));
        Assert.Null(runner.Status.OperationId);
        runner.Cancel("End test");
    }

    [Fact]
    public void SinglePurchaseContinuesOwnedCleanupAfterItsVerifiedResult()
    {
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        var log = System.Reflection.DispatchProxy.Create<Dalamud.Plugin.Services.IPluginLog, ForceMarchLockTests.NoOpProxy>();
        var utility = new UtilityAutomationService(new ShopCatalogService(new BatchSheets()), runtime, new FakeClock(), log);
        Assert.True(utility.StartShopPurchase(new(100, 1)));
        for (var tick = 0; tick < 100 && utility.IsRunning; tick++) utility.Update();
        Assert.True(utility.ShopPurchaseStatus.Succeeded);
        Assert.False(utility.IsRunning);
        var submissions = runtime.SubmitCount;
        // The NPC returns its parent menu after the exchange close completed.
        runtime.IsSelectionMenuVisible = true;
        runtime.OwnedCleanupUpdate = runtime.CloseOwnedShopUi;
        utility.Update();
        Assert.False(runtime.IsSelectionMenuVisible);
        Assert.Equal(submissions, runtime.SubmitCount);
        Assert.Equal(1, utility.ShopPurchaseStatus.AcquiredQuantity);
        Assert.True(utility.ShopPurchaseStatus.Succeeded);
    }

    [Theory]
    [InlineData(1, 1016804, 0, 0, true)]
    [InlineData(1, 0, 1016804, 0, true)]
    [InlineData(1, 0, 0, 1016804, true)]
    [InlineData(1, 0, 1016805, 0, false)]
    [InlineData(1, 0, 0, 1016805, false)]
    [InlineData(1, 0, 0, 0, false)]
    [InlineData(2, 1016804, 1016804, 1016804, false)]
    public void VendorCleanupTracksNativeInteractionWhenOrdinaryTargetIsCleared(ulong character,
        ulong targetNpc, ulong shopNpc, ulong selectorNpc, bool owns)
    {
        Assert.Equal(owns, DalamudShopPurchaseRuntime.MatchesShopCleanupOwner(
            1, character, 1016804, targetNpc, shopNpc, selectorNpc));
    }

    [Theory]
    [InlineData(7, 100, 35, 200, true, false, true)]
    [InlineData(0, 100, 35, 200, true, false, false)]
    [InlineData(8, 100, 35, 200, true, false, false)]
    [InlineData(7, 101, 35, 200, true, false, false)]
    [InlineData(7, 100, 36, 200, true, false, false)]
    [InlineData(7, 100, 35, 201, true, false, false)]
    [InlineData(7, 0, 35, 200, true, false, false)]
    [InlineData(7, 100, 0, 200, true, false, false)]
    [InlineData(7, 100, 35, 0, true, false, false)]
    [InlineData(7, 100, 35, 200, false, false, false)]
    [InlineData(7, 100, 35, 200, true, true, false)]
    public void MgpCleanupRequiresTheSameValidatedExchangeSession(ulong character, long addon, uint addonId,
        long receiver, bool exactOffer, bool foreignTarget, bool owns)
        => Assert.Equal(owns, DalamudShopPurchaseRuntime.MatchesExchangeCleanupSession(
            7, character, 100, (nint)addon, 35, addonId, 200, (nint)receiver, exactOffer, foreignTarget));

    [Fact]
    public void SingleRowOrderPurchasePreservesOtherRowsCreditAndRejectsLiveReordering()
    {
        using var temp = new TempDirectory();
        var store = new ShopListPresetStore(temp.Path);
        Assert.True(store.ConfigureActive(ShopListMode.FillOrderOverMultipleRuns, ShopCurrencyKind.Tomestone, 28, 0, out _));
        Assert.True(store.SetItem(100, 5, 5, false, ShopListOwnershipScope.InventoryOnly, out _));
        Assert.True(store.SetItem(101, 10, 10, false, ShopListOwnershipScope.InventoryOnly, out _));
        var presetId = store.ActivePresetId;
        var selected = store.ActivePreset.Items[0].RowId;
        var other = store.ActivePreset.Items[1].RowId;
        Assert.True(store.SaveOrderProgress(1, presetId, new Dictionary<Guid, long> { [selected] = 2, [other] = 10 }, out _));
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true, ItemCount = 2 };
        var clock = new FakeClock();
        var log = System.Reflection.DispatchProxy.Create<Dalamud.Plugin.Services.IPluginLog, ForceMarchLockTests.NoOpProxy>();
        var utility = new UtilityAutomationService(new ShopCatalogService(new BatchSheets()), runtime, clock, log);
        var service = new ShopListService(store, null!, utility, _ => throw new InvalidOperationException("Inventory-only order queried retainers"), log);
        Assert.False(service.TryStartBatch(out _, Guid.NewGuid()));
        Assert.False(utility.IsRunning);
        Assert.Equal(0, runtime.SubmitCount);
        Assert.True(service.TryStartBatch(out var error, selected), error);
        Assert.Equal(selected, Assert.Single(utility.ShopListBatchStatus.Rows).RowId);
        Assert.False(service.MoveItem(selected, 1, out _));
        for (var tick = 0; tick < 200 && utility.IsRunning; tick++) utility.Update();
        Assert.False(utility.IsRunning);
        Assert.True(utility.ShopListBatchStatus.Succeeded, utility.ShopListBatchStatus.FailureMessage);
        Assert.Equal(5, store.GetOrderProgress(1, presetId)[selected]);
        Assert.Equal(10, store.GetOrderProgress(1, presetId)[other]);
        store.Reload();
        Assert.Equal(10, store.GetOrderProgress(1, presetId)[other]);
        Assert.True(service.MoveItem(selected, 1, out var moveError), moveError);
        Assert.Equal(other, store.ActivePreset.Items[0].RowId);
    }

    [Fact]
    public void FiniteOrderCreditsOnlyVerifiedPurchasesAcrossCurrencyLimitedPassesAndReload()
    {
        using var temp = new TempDirectory();
        var store = new ShopListPresetStore(temp.Path);
        Assert.DoesNotContain("failed", store.LastStatus, StringComparison.OrdinalIgnoreCase);
        Assert.True(store.Create("Order test", out var createError), createError);
        Assert.True(store.ConfigureActive(ShopListMode.FillOrderOverMultipleRuns, ShopCurrencyKind.Tomestone, 28, 0, out var configureError), configureError);
        Assert.True(store.SetItem(100, 60, 60, false, ShopListOwnershipScope.InventoryOnly, out var itemError), itemError);
        var preset = store.ActivePreset;
        var row = preset.Items.Single();
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true, ItemCount = 2 };
        var clock = new FakeClock();
        var log = System.Reflection.DispatchProxy.Create<Dalamud.Plugin.Services.IPluginLog, ForceMarchLockTests.NoOpProxy>();
        var utility = new UtilityAutomationService(new ShopCatalogService(new BatchSheets()), runtime, clock, log);
        var service = new ShopListService(store, null!, utility, _ => throw new InvalidOperationException("Inventory-only order queried retainers"), log);
        Dictionary<Guid, long>? progress = null;
        for (var pass = 0; pass < 4; pass++)
        {
            runtime.SetCurrency(Poetics, 2_000);
            var response = System.Text.Json.JsonDocument.Parse(service.StartShopListPresetJson(System.Text.Json.JsonSerializer.Serialize(new
            {
                version = 1, operationId = $"pass-{pass}", presetId = preset.PresetId,
                supportsFiniteOrderProgress = true, creditedQuantities = progress,
            })));
            Assert.True(response.RootElement.GetProperty("accepted").GetBoolean());
            for (var tick = 0; tick < 200 && utility.IsRunning; tick++) utility.Update();
            Assert.False(utility.IsRunning);
            var status = utility.ShopListBatchStatus;
            Assert.True(status.Succeeded, status.FailureMessage);
            progress = new(status.CreditedQuantities!);
            Assert.Equal(Math.Min(60, 2 + (pass + 1) * 20), progress[row.RowId]);
            Assert.Equal(pass == 2 ? "fulfilled" : pass < 2 ? "partial" : "fulfilled", status.Disposition);
            Assert.False(runtime.ExpectedShopVisible);
            Assert.True(store.SaveOrderProgress(1, preset.PresetId, progress, out var progressError), progressError);
            store.Reload();
            Assert.Equal(progress[row.RowId], store.GetOrderProgress(1, preset.PresetId)[row.RowId]);
            Assert.Empty(store.GetOrderProgress(2, preset.PresetId));
            runtime.ItemCount = 0; // Consume or move everything. Credited progress must remain.
            if (pass == 2) break;
        }
        var callbacks = runtime.SubmitCount;
        var completed = System.Text.Json.JsonDocument.Parse(service.StartShopListPresetJson(System.Text.Json.JsonSerializer.Serialize(new
        {
            version = 1, operationId = "completed-after-reload", presetId = preset.PresetId,
            supportsFiniteOrderProgress = true, creditedQuantities = progress,
        })));
        Assert.Equal("fulfilled", completed.RootElement.GetProperty("disposition").GetString());
        Assert.Equal(callbacks, runtime.SubmitCount);
        Assert.True(store.SaveOrderProgress(1, preset.PresetId, new Dictionary<Guid, long>(), out _));
        Assert.Empty(store.GetOrderProgress(1, preset.PresetId));
        var oldCaller = service.StartShopListPresetJson(System.Text.Json.JsonSerializer.Serialize(new
        { version = 1, operationId = "old-caller", presetId = preset.PresetId }));
        Assert.Contains("Update DAD", oldCaller);
    }

    [Theory]
    [InlineData(ShopListMode.TargetedRefill, false, 5)]
    [InlineData(ShopListMode.SpendUntilCurrencyOrCapacity, true, 20)]
    [InlineData(ShopListMode.FillOrderOverMultipleRuns, false, 5)]
    public void PurchaseTypesRetainTheirSeparateQuotas(ShopListMode mode, bool repeatable, int expected)
    {
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        runtime.SetCurrency(Poetics, 2_000);
        var log = System.Reflection.DispatchProxy.Create<Dalamud.Plugin.Services.IPluginLog, ForceMarchLockTests.NoOpProxy>();
        var utility = new UtilityAutomationService(new ShopCatalogService(new BatchSheets()), runtime, new FakeClock(), log);
        var row = Guid.NewGuid();
        var definition = new ShopListBatchDefinition("types", Guid.NewGuid(), mode, Poetics, 0, [], [],
            [new(row, 100, "Fixture", 5, 5, repeatable, ShopListOwnershipScope.InventoryOnly, 0)])
        { CreditedQuantities = mode == ShopListMode.FillOrderOverMultipleRuns ? new Dictionary<Guid, long> { [row] = 0 } : null };
        Assert.True(utility.StartShopListBatch(definition));
        for (var tick = 0; tick < 200 && utility.IsRunning; tick++) utility.Update();
        Assert.True(utility.ShopListBatchStatus.Succeeded, utility.ShopListBatchStatus.FailureMessage);
        Assert.Equal(expected, runtime.ItemCount);
        Assert.Equal(mode == ShopListMode.FillOrderOverMultipleRuns, utility.ShopListBatchStatus.CreditedQuantities != null);
    }

    [Fact]
    public void FiniteOrderCancellationPreservesVerifiedBundlesButDoesNotCreditUnverifiedDeltas()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        runtime.SetCurrency(Poetics, 100_000);
        var log = System.Reflection.DispatchProxy.Create<Dalamud.Plugin.Services.IPluginLog, ForceMarchLockTests.NoOpProxy>();
        var utility = new UtilityAutomationService(new ShopCatalogService(new BatchSheets()), runtime, clock, log);
        var row = Guid.NewGuid();
        Dictionary<Guid, long> saved = [];
        Assert.True(utility.StartShopListBatch(new("cancel-order", Guid.NewGuid(), ShopListMode.FillOrderOverMultipleRuns,
            Poetics, 0, [], [], [new(row, 100, "Fixture", 120, 120, false, ShopListOwnershipScope.InventoryOnly, 0)])
        { CreditedQuantities = new Dictionary<Guid, long> { [row] = 0 }, SaveProgress = totals => saved = new(totals) }));
        for (var tick = 0; tick < 200 && saved.GetValueOrDefault(row) == 0; tick++) utility.Update();
        Assert.Equal(99, saved[row]);
        runtime.ApplyCurrencyDelta = false;
        for (var tick = 0; tick < 100 && runtime.SubmitCount < 2; tick++) utility.Update();
        utility.Cancel("synthetic cancellation");
        Assert.Equal(99, utility.ShopListBatchStatus.CreditedQuantities![row]);
        Assert.Equal(99, saved[row]);
        Assert.Equal("cancelled", utility.ShopListBatchStatus.Disposition);
        Assert.Empty(utility.ShopListBatchStatus.CompletedNonRepeatableRowIds);
    }

    [Theory]
    [InlineData(1u, 0, 1000, "partial", 0)]
    [InlineData(1u, 2000, 0, "partial", 0)]
    [InlineData(3u, 100, 1000, "partial", 3)]
    [InlineData(3u, 2000, 1000, "fulfilled", 6)]
    public void FiniteOrdersHonorCapacityAffordableBundlesAndRounding(uint bundle, long balance, long capacity, string disposition, long purchased)
    {
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true, Capacity = capacity };
        runtime.SetCurrency(Poetics, balance);
        var log = System.Reflection.DispatchProxy.Create<Dalamud.Plugin.Services.IPluginLog, ForceMarchLockTests.NoOpProxy>();
        var utility = new UtilityAutomationService(new ShopCatalogService(new BatchSheets(bundle)), runtime, new FakeClock(), log);
        var row = Guid.NewGuid();
        Assert.True(utility.StartShopListBatch(new("bundles", Guid.NewGuid(), ShopListMode.FillOrderOverMultipleRuns,
            Poetics, 0, [], [], [new(row, 100, "Fixture", 5, 5, false, ShopListOwnershipScope.InventoryOnly, 0)])
        { CreditedQuantities = new Dictionary<Guid, long> { [row] = 0 } }));
        for (var tick = 0; tick < 200 && utility.IsRunning; tick++) utility.Update();
        Assert.Equal(disposition, utility.ShopListBatchStatus.Disposition);
        Assert.Equal(purchased, utility.ShopListBatchStatus.CreditedQuantities![row]);
        Assert.Equal(purchased, runtime.ItemCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FiniteOrderGenuineFailuresRemainFailures(bool failedWrite)
    {
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        runtime.SetCurrency(Poetics, 100_000);
        if (!failedWrite) runtime.Validation = ShopUiValidationResult.Mismatch("Wrong vendor");
        var log = System.Reflection.DispatchProxy.Create<Dalamud.Plugin.Services.IPluginLog, ForceMarchLockTests.NoOpProxy>();
        var utility = new UtilityAutomationService(new ShopCatalogService(new BatchSheets()), runtime, new FakeClock(), log);
        var row = Guid.NewGuid();
        Assert.True(utility.StartShopListBatch(new("fail", Guid.NewGuid(), ShopListMode.FillOrderOverMultipleRuns,
            Poetics, 0, [], [], [new(row, 100, "Fixture", 120, 120, false, ShopListOwnershipScope.InventoryOnly, 0)])
        { CreditedQuantities = new Dictionary<Guid, long> { [row] = 0 }, SaveProgress = _ => throw new IOException("Cannot save") }));
        for (var tick = 0; tick < 200 && utility.IsRunning; tick++) utility.Update();
        Assert.False(utility.ShopListBatchStatus.Succeeded);
        Assert.Equal(failedWrite ? 99 : 0, utility.ShopListBatchStatus.CreditedQuantities![row]);
        Assert.Equal(failedWrite ? 1 : 0, runtime.SubmitCount);
        Assert.Empty(utility.ShopListBatchStatus.CompletedNonRepeatableRowIds);
    }

    [Fact]
    public void StandaloneOrderPersistsOnlyOnRunAndRequiresExplicitResetWhileIpcRemainsSeparate()
    {
        using var temp = new TempDirectory();
        var store = new ShopListPresetStore(temp.Path);
        Assert.True(store.Create("Standalone", out var createError), createError);
        Assert.True(store.ConfigureActive(ShopListMode.FillOrderOverMultipleRuns, ShopCurrencyKind.Tomestone, 28, 0, out _));
        Assert.True(store.SetItem(100, 5, 5, false, ShopListOwnershipScope.InventoryOnly, out _));
        var presetId = store.ActivePresetId;
        var rowId = store.ActivePreset.Items[0].RowId;
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        var log = System.Reflection.DispatchProxy.Create<Dalamud.Plugin.Services.IPluginLog, ForceMarchLockTests.NoOpProxy>();
        var utility = new UtilityAutomationService(new ShopCatalogService(new BatchSheets()), runtime, new FakeClock(), log);
        var service = new ShopListService(store, null!, utility, _ => throw new InvalidOperationException(), log);
        runtime.SetCurrency(Poetics, 200);
        var before = File.ReadAllText(store.ConfigPath);
        Assert.Equal("ready", service.PreviewActivePreset().Disposition);
        Assert.Equal(before, File.ReadAllText(store.ConfigPath));
        Assert.False(service.StartNewOrder(out _));
        Assert.True(service.TryStartBatch(out _));
        for (var tick = 0; tick < 200 && utility.IsRunning; tick++) utility.Update();
        Assert.Equal(2, store.GetOrderProgress(1, presetId)[rowId]);
        runtime.ItemCount = 0;
        store.Reload();
        runtime.SetCurrency(Poetics, 300);
        Assert.True(service.TryStartBatch(out _));
        for (var tick = 0; tick < 200 && utility.IsRunning; tick++) utility.Update();
        Assert.True(service.IsStandaloneOrderComplete);
        runtime.ItemCount = 0;
        store.Reload();
        var callbacks = runtime.SubmitCount;
        Assert.Equal("fulfilled", service.PreviewActivePreset().Disposition);
        Assert.False(service.TryStartBatch(out _));
        Assert.Equal(callbacks, runtime.SubmitCount);
        runtime.CharacterId = 2;
        Assert.False(service.IsStandaloneOrderComplete);
        Assert.Empty(store.GetOrderProgress(2, presetId));
        runtime.CharacterId = 1;
        runtime.SetCurrency(Poetics, 200);
        var separate = System.Text.Json.JsonDocument.Parse(service.StartShopListPresetJson(System.Text.Json.JsonSerializer.Serialize(new
        { version = 1, operationId = "separate-association", presetId, supportsFiniteOrderProgress = true })));
        Assert.True(separate.RootElement.GetProperty("accepted").GetBoolean());
        for (var tick = 0; tick < 200 && utility.IsRunning; tick++) utility.Update();
        Assert.Equal(2, utility.ShopListBatchStatus.CreditedQuantities![rowId]);
        Assert.Equal(5, store.GetOrderProgress(1, presetId)[rowId]);
        Assert.True(service.StartNewOrder(out var resetError), resetError);
        Assert.Empty(store.GetOrderProgress(1, presetId));
    }

    [Theory]
    [InlineData(ShopListMode.FillOrderOverMultipleRuns, false, false)]
    [InlineData(ShopListMode.TargetedRefill, false, false)]
    [InlineData(ShopListMode.SpendUntilCurrencyOrCapacity, false, false)]
    [InlineData(ShopListMode.FillOrderOverMultipleRuns, true, false)]
    [InlineData(ShopListMode.FillOrderOverMultipleRuns, true, true)]
    public void ShopListBatchDoesNotPublishTerminalSuccessUntilCleanupIsProven(
        ShopListMode mode, bool cleanupExpires, bool clearAfterDeadline)
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true, CleanupBlocked = true, CloseUiAllowed = false };
        runtime.SetCurrency(Poetics, 100);
        var log = System.Reflection.DispatchProxy.Create<Dalamud.Plugin.Services.IPluginLog, ForceMarchLockTests.NoOpProxy>();
        var utility = new UtilityAutomationService(new ShopCatalogService(new BatchSheets()), runtime, clock, log);
        var row = Guid.NewGuid();
        var finiteOrder = mode == ShopListMode.FillOrderOverMultipleRuns;
        const int priorCredit = 2;
        var target = finiteOrder ? priorCredit + 1 : 1;
        Assert.True(utility.StartShopListBatch(new("cleanup", Guid.NewGuid(), mode,
            Poetics, 0, [], [], [new(row, 100, "Fixture", 1, target, mode == ShopListMode.SpendUntilCurrencyOrCapacity,
                ShopListOwnershipScope.InventoryOnly, 0)])
        { CreditedQuantities = finiteOrder ? new Dictionary<Guid, long> { [row] = priorCredit } : null }));
        for (var tick = 0; tick < 80 && runtime.CloseUiAttempts == 0; tick++) utility.Update();
        Assert.True(utility.IsRunning);
        Assert.False(utility.ShopListBatchStatus.Done);
        Assert.Null(utility.ShopListBatchStatus.Succeeded);
        Assert.Null(utility.ShopListBatchStatus.CompletedAtUtc);
        Assert.Equal(1, runtime.SubmitCount);
        Assert.Equal(1, runtime.ItemCount);
        Assert.Equal(1, Assert.Single(utility.ShopListBatchStatus.Rows).PurchasedQuantity);
        Assert.Equal(1, runtime.CloseUiAttempts);
        Assert.Equal(0, runtime.CloseUiCount);
        Assert.Equal(clock.UtcNow.AddSeconds(8), runtime.LastShopListCleanupDeadlineUtc);
        if (finiteOrder)
            Assert.Equal(priorCredit + 1, utility.ShopListBatchStatus.CreditedQuantities![row]);

        runtime.CloseUiAllowed = true;
        clock.Advance(TimeSpan.FromMilliseconds(16));
        utility.Update();
        Assert.Equal(1, runtime.CloseUiCount);
        Assert.False(runtime.IsAnyShopVisible);
        Assert.False(runtime.IsSelectionMenuVisible);
        Assert.False(utility.ShopListBatchStatus.Done);

        // The vendor event remains occupied during the empty frame, then its parent menu returns.
        runtime.IsSelectionMenuVisible = true;
        clock.Advance(TimeSpan.FromSeconds(1));
        utility.Update();
        Assert.False(runtime.IsSelectionMenuVisible);
        Assert.False(utility.ShopListBatchStatus.Done);

        if (cleanupExpires)
            clock.Advance(TimeSpan.FromMilliseconds(clearAfterDeadline ? 6_985 : 6_984));
        var cleanupStillBlocked = cleanupExpires && !clearAfterDeadline;
        runtime.CleanupBlocked = cleanupStillBlocked;
        runtime.ExpectedShopVisible = cleanupStillBlocked;

        utility.Update();
        Assert.False(utility.IsRunning);
        Assert.True(utility.ShopListBatchStatus.Done);
        Assert.Equal(!cleanupExpires, utility.ShopListBatchStatus.Succeeded);
        Assert.NotNull(utility.ShopListBatchStatus.CompletedAtUtc);
        Assert.Equal(cleanupStillBlocked, runtime.IsAnyShopVisible);
        Assert.Equal(2, runtime.CloseUiCount);
        if (cleanupExpires)
        {
            Assert.Equal(ShopPurchaseFailureCodes.UiMismatch, utility.ShopListBatchStatus.FailureCode);
            var detail = clearAfterDeadline
                ? "closure was not confirmed before the eight-second deadline"
                : "Synthetic shop cleanup is pending";
            Assert.Equal($"Order cleanup failed: {detail} (1 verified item(s) purchased this run).",
                utility.ShopListBatchStatus.FailureMessage);
        }
        Assert.Equal(1, runtime.SubmitCount);
        Assert.Equal(1, runtime.ItemCount);
        Assert.Equal(1, Assert.Single(utility.ShopListBatchStatus.Rows).PurchasedQuantity);
        if (finiteOrder)
        {
            Assert.Equal(priorCredit + 1, utility.ShopListBatchStatus.CreditedQuantities![row]);
            runtime.SetCurrency(Poetics, -1);
            Assert.False(utility.StartShopListBatch(new("unknown-balance", Guid.NewGuid(), ShopListMode.FillOrderOverMultipleRuns,
                Poetics, 0, [], [], [new(row, 100, "Fixture", 1, 1, false, ShopListOwnershipScope.InventoryOnly, 0)])));
            Assert.Contains("unavailable", utility.StatusMessage);
        }
    }

    private sealed class BatchSheets(uint bundle = 1) : IShopSheetSource
    {
        public ShopCatalogSnapshot BuildSnapshot() => new(
            new Dictionary<uint, ShopItemSheetRow> { [100] = new(100, "Fixture", 999, 0, false), [28] = new(28, "Poetics", 2000, 0, false) },
            [], [new(10, "Fixture shop", 0, [(100u, bundle, false)], [new(1, 100, 0, 1)], 2, [], false)],
            [new(ShopSheetKind.Special, 10, 100, "Fixture vendor", [], ShopNpcLinkKind.DirectShop, [], false)],
            [new(100, 1, "Fixture territory", Vector3.Zero, 1)], [], [new(1, 28, "Poetics")]);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    public void EditableExpansionOrderUsesItsRealWeaponArmorAccessoryOffersAndPreservesStopRepeat(int expansionIndex, bool stop)
    {
        using var temp = new TempDirectory();
        var store = new ShopListPresetStore(temp.Path);
        var template = ShopListExamples.GearExpansions[expansionIndex].Jobs[0]; // PLD: distinct weapon and armor menus.
        Assert.True(store.AddExample(template, out var error), error);
        var selectedItems = new[] { template.Items[0].ItemId, template.Items[2].ItemId, template.Items[7].ItemId };
        foreach (var row in store.ActivePreset.Items.ToArray())
            if (!selectedItems.Contains(row.ItemId)) Assert.True(store.RemoveItem(row.RowId, out error), error);
        var presetId = store.ActivePresetId;
        var savedRows = store.ActivePreset.Items.Select(row => row.RowId).ToArray();
        var snapshot = PoeticsGearCatalogTests.CreateSnapshot();
        var catalog = new ShopCatalogService(new FixedPoeticsGearSheets(snapshot));
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true, ArriveOnMove = true };
        runtime.SetCurrency(Poetics, 2000);
        runtime.SelectionMenuNpcIds.UnionWith(snapshot.NpcLinks.Select(link => link.NpcId));
        if (stop) runtime.SetItemCount(selectedItems[1], 1); // An already owned unique piece is skipped.
        var clock = new FakeClock();
        var log = System.Reflection.DispatchProxy.Create<Dalamud.Plugin.Services.IPluginLog, ForceMarchLockTests.NoOpProxy>();
        var utility = new UtilityAutomationService(catalog, runtime, clock, log);
        var service = new ShopListService(store, null!, utility, _ => throw new InvalidOperationException("Inventory-only template queried retainers"), log);
        string Start(string id) => service.StartShopListPresetJson(System.Text.Json.JsonSerializer.Serialize(new
        { version = 1, operationId = id, presetId, supportsFiniteOrderProgress = true }));
        void Tick(bool interrupt)
        {
            for (var tick = 0; tick < 250 && utility.IsRunning; tick++)
            {
                utility.Update();
                clock.Advance(TimeSpan.FromMilliseconds(250));
                if (interrupt && runtime.SubmitCount == 1) utility.Cancel("Stop expansion test");
            }
            Assert.False(utility.IsRunning, utility.StatusMessage);
        }
        Assert.Contains("\"accepted\":true", Start("expansion-first"));
        Tick(stop);
        Assert.Equal(stop ? 1 : 3, runtime.SubmitCount);
        if (stop)
        {
            Assert.Contains("\"accepted\":true", Start("expansion-remaining"));
            Tick(false);
        }
        Assert.True(utility.ShopListBatchStatus.Succeeded, utility.ShopListBatchStatus.FailureMessage);
        var expectedCost = selectedItems.Where(item => !stop || item != selectedItems[1])
            .Sum(item => (long)Assert.Single(catalog.Resolve(item, 1).Offers).Currencies.Single().AmountPerTransaction);
        Assert.Equal(2000 - expectedCost, runtime.GetAvailableCurrency(new(ShopCurrencyKind.Tomestone, 28, "Poetics", 1)));
        Assert.All(selectedItems, item => Assert.Equal(1, runtime.GetItemCount(item)));
        Assert.Equal(stop ? 2 : 3, runtime.SubmitCount);
        Assert.True(runtime.MenuSelectCount >= 2);
        Assert.True(runtime.TeleportCount > 0);
        Assert.All(runtime.SubmittedNpcIds, npc => Assert.Contains(npc, selectedItems.Select(item =>
            Assert.Single(catalog.Resolve(item, 1).Offers).NpcId)));
        var before = runtime.SubmitCount;
        var currencyBefore = runtime.GetAvailableCurrency(new(ShopCurrencyKind.Tomestone, 28, "Poetics", 1));
        Assert.Contains("\"disposition\":\"fulfilled\"", Start("expansion-repeat"));
        Tick(false);
        Assert.Equal(before, runtime.SubmitCount);
        Assert.Equal(currencyBefore, runtime.GetAvailableCurrency(new(ShopCurrencyKind.Tomestone, 28, "Poetics", 1)));
        store.Reload();
        Assert.Equal(savedRows, store.ActivePreset.Items.Select(row => row.RowId));
        Assert.Equal(presetId, store.ActivePresetId);
    }

    private sealed class FixedPoeticsGearSheets(ShopCatalogSnapshot snapshot) : IShopSheetSource
    {
        public ShopCatalogSnapshot BuildSnapshot() => snapshot;
    }

    [Theory]
    [InlineData(ShopListMode.TargetedRefill, 2000, false)]
    [InlineData(ShopListMode.TargetedRefill, 900, false)]
    [InlineData(ShopListMode.FillOrderOverMultipleRuns, 900, false)]
    [InlineData(ShopListMode.TargetedRefill, 2000, true)]
    public void UserCreatedTomeListKeepsChosenItemsAndQuantitiesAcrossVendorsFundsRepeatAndStop(
        ShopListMode mode, long balance, bool stop)
    {
        using var temp = new TempDirectory();
        var store = new ShopListPresetStore(temp.Path);
        Assert.True(store.Create("My chosen tome items", out var error), error);
        Assert.True(store.ConfigureActive(mode, ShopCurrencyKind.Tomestone, 28, 0, out error), error);
        foreach (var item in new uint[] { 32546, 32547, 8876, 13582 })
            Assert.True(store.SetItem(item, 1, 1, false, ShopListOwnershipScope.InventoryOnly, out error), error);
        Assert.True(store.SetItem(13582, 3, 3, false, ShopListOwnershipScope.InventoryOnly, out error), error);
        var selected = store.ActivePreset;
        var originalRows = selected.Items.Select(row => row.RowId).ToArray();
        store.Reload();
        Assert.Equal(selected.PresetId, store.ActivePresetId);
        Assert.Equal(3, store.ActivePreset.Items.Single(row => row.ItemId == 13582).RefillToAtLeast);

        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true, CurrentTerritoryId = 820,
            ArriveOnMove = true };
        runtime.SetItemCount(32546, 1); // An owned unique piece must never be bought again.
        runtime.SetCurrency(Poetics, balance);
        var log = System.Reflection.DispatchProxy.Create<Dalamud.Plugin.Services.IPluginLog, ForceMarchLockTests.NoOpProxy>();
        var catalog = new ShopCatalogService(new TomeVendorSheets());
        var clock = new FakeClock();
        var utility = new UtilityAutomationService(catalog, runtime, clock, log);
        var service = new ShopListService(store, null!, utility, _ => throw new InvalidOperationException("Inventory-only list queried retainers"), log);
        Assert.Equal(32547u, Assert.Single(catalog.Search("32547", Poetics, 10).Rows).ItemId);
        var eulmoreOffer = Assert.Single(catalog.Resolve(32547, 1).Offers);
        Assert.Equal(new[] { 6 }, eulmoreOffer.MenuPath);
        Assert.Equal(510u, Assert.Single(eulmoreOffer.Currencies).AmountPerTransaction);
        Assert.Equal(ShopOfferKind.SpecialShopTomestone, eulmoreOffer.Kind);
        Assert.Single(eulmoreOffer.AllOutputs); // Empty sheet receive slots can still contain a count of one.

        string Start(string id) => service.StartShopListPresetJson(System.Text.Json.JsonSerializer.Serialize(new
        { version = 1, operationId = id, presetId = selected.PresetId, supportsFiniteOrderProgress = true }));
        Assert.Contains("\"accepted\":true", Start("custom-tomes"));
        for (var tick = 0; tick < 250 && utility.IsRunning; tick++)
        {
            utility.Update();
            clock.Advance(TimeSpan.FromMilliseconds(250));
            if (stop && runtime.SubmitCount == 1) utility.Cancel("user Stop");
        }
        Assert.False(utility.IsRunning, utility.StatusMessage);
        Assert.Equal(stop ? 1 : balance == 900 ? 2 : 3, runtime.SubmitCount);
        Assert.Equal(1, runtime.GetItemCount(32546));
        Assert.Equal(0, runtime.GetItemCount(8892)); // Offered gear outside the user's list stays untouched.
        Assert.Equal(stop ? balance - 510 : balance == 900 ? 45 : 695,
            runtime.GetAvailableCurrency(new(ShopCurrencyKind.Tomestone, 28, "Poetics", 1)));
        Assert.Contains(1027564u, runtime.SubmittedNpcIds);
        if (!stop) Assert.Contains(1008119u, runtime.SubmittedNpcIds);
        if (mode == ShopListMode.FillOrderOverMultipleRuns)
        {
            Assert.True(utility.ShopListBatchStatus.Succeeded, utility.ShopListBatchStatus.FailureMessage);
            Assert.Equal("partial", utility.ShopListBatchStatus.Disposition);
        }
        runtime.SetCurrency(Poetics, 2000);
        var before = runtime.SubmitCount;
        var remainingResponse = Start("custom-tomes-remaining");
        if (stop || balance == 900) Assert.Contains("\"accepted\":true", remainingResponse);
        else Assert.Contains("\"disposition\":\"fulfilled\"", remainingResponse);
        for (var tick = 0; tick < 250 && utility.IsRunning; tick++)
        { utility.Update(); clock.Advance(TimeSpan.FromMilliseconds(250)); }
        Assert.True(utility.ShopListBatchStatus.Succeeded, utility.ShopListBatchStatus.FailureMessage);
        Assert.Equal(stop ? before + 2 : balance == 900 ? before + 1 : before, runtime.SubmitCount);
        Assert.Equal(3, runtime.GetItemCount(13582));
        Assert.Equal(originalRows, store.ActivePreset.Items.Select(row => row.RowId));
        var completed = runtime.SubmitCount;
        Start("custom-tomes-already-satisfied");
        for (var tick = 0; tick < 20 && utility.IsRunning; tick++) utility.Update();
        Assert.Equal(completed, runtime.SubmitCount);
        Assert.False(runtime.ExpectedShopVisible);
    }

    private sealed class TomeVendorSheets : IShopSheetSource
    {
        public ShopCatalogSnapshot BuildSnapshot()
        {
            // Current sheet identities/costs: Aymark's IL530 healing shop and Auriana's Poetics shops.
            // Positions are fixture coordinates; this is compatibility coverage, not live travel proof.
            var shops = new HashSet<uint> { 1770320, 1769533, 1769781 };
            var links = ShopNpcLinkBuilder.Build(new HashSet<uint>(), shops,
                [new(1027564, "Aymark", [new(ShopNpcEventKind.Unsupported, 0),
                    new(ShopNpcEventKind.Unsupported, 0), new(ShopNpcEventKind.Unsupported, 0),
                    new(ShopNpcEventKind.Unsupported, 0), new(ShopNpcEventKind.Unsupported, 0),
                    new(ShopNpcEventKind.Unsupported, 0), new(ShopNpcEventKind.SpecialShop, 1770320)]),
                 new(1008119, "Auriana", [new(ShopNpcEventKind.SpecialShop, 1769533),
                    new(ShopNpcEventKind.Unsupported, 0), new(ShopNpcEventKind.SpecialShop, 1769781)])], [], []);
            return new(new Dictionary<uint, ShopItemSheetRow>
                {
                    [32546] = new(32546, "Augmented Cryptlurker's Helm of Healing", 1, 0, true),
                    [32547] = new(32547, "Augmented Cryptlurker's Robe of Healing", 1, 0, true),
                    [8876] = new(8876, "Augmented Ironworks Helm of Fending", 1, 0, true),
                    [8892] = new(8892, "Augmented Ironworks Visor of Striking", 1, 0, true),
                    [13582] = new(13582, "Unidentifiable Bone", 999, 0, false),
                    [28] = new(28, "Allagan Tomestones of Poetics", 2000, 0, false),
                }, [],
                [new(1770320, "Allagan Tomestones of Poetics (DoM, IL 530)", 0, [(32546u, 1u, false), (0u, 1u, false)], [new(1, 345, 0, 2)], 4, [], false),
                 new(1770320, "Allagan Tomestones of Poetics (DoM, IL 530)", 1, [(32547u, 1u, false), (0u, 1u, false)], [new(1, 510, 0, 2)], 4, [], false),
                 new(1769533, "Allagan Tomestones of Poetics (DoW)", 0, [(8876u, 1u, false), (0u, 1u, false)], [new(1, 345, 0, 2)], 4, [], false),
                 new(1769533, "Allagan Tomestones of Poetics (DoW)", 1, [(8892u, 1u, false)], [new(1, 345, 0, 2)], 4, [], false),
                 new(1769781, "Allagan Tomestones of Poetics (Special Arms)", 0, [(13582u, 1u, false)], [new(1, 150, 0, 2)], 4, [], false)],
                links, [new(1027564, 820, "Eulmore", Vector3.Zero, 1), new(1008119, 156, "Mor Dhona", Vector3.Zero, 2)],
                [new(134, "Eulmore", 820, Vector3.Zero), new(24, "Revenant's Toll", 156, Vector3.Zero)],
                [new(1, 28, "Allagan Tomestones of Poetics")]);
        }
    }

    [Fact]
    public void RegularGilValidationReturnsTheUniqueVisibleCallbackRow()
    {
        ShopRuntimeGilItem[] items =
        [
            new(33_916, 280, false),
            new(1, 5, false),
        ];

        var result = RegularGilShopRuntimeValidator.Validate(
            262_191,
            items.Length,
            items,
            2,
            [1, 0],
            262_191,
            33_916,
            280);

        Assert.Equal(ShopUiValidationState.Valid, result.State);
        Assert.Equal(1, result.RuntimeRow);
    }

    [Fact]
    public void RegularGilValidationRejectsWrongShopItemPriceAndHqState()
    {
        Assert.Equal(
            ShopUiValidationState.Mismatch,
            ValidateGil(activeShopId: 262_192, items: [new(33_916, 280, false)], visible: [0]).State);
        Assert.Equal(
            ShopUiValidationState.Mismatch,
            ValidateGil(items: [new(1, 280, false)], visible: [0]).State);
        Assert.Equal(
            ShopUiValidationState.Mismatch,
            ValidateGil(items: [new(33_916, 281, false)], visible: [0]).State);
        Assert.Equal(
            ShopUiValidationState.Mismatch,
            ValidateGil(items: [new(33_916, 280, true)], visible: [0]).State);
    }

    [Fact]
    public void RegularGilValidationRejectsDuplicateAndMalformedRuntimeRows()
    {
        Assert.Equal(
            ShopUiValidationState.Mismatch,
            ValidateGil(items: [new(33_916, 280, false), new(33_916, 280, false)], visible: [0, 1]).State);
        Assert.Equal(
            ShopUiValidationState.Mismatch,
            ValidateGil(items: [new(33_916, 280, false)], visible: [0, 0]).State);
        Assert.Equal(
            ShopUiValidationState.Mismatch,
            ValidateGil(items: [new(33_916, 280, false)], visible: [1]).State);

        ShopRuntimeGilItem[] items = [new(33_916, 280, false)];
        Assert.Equal(
            ShopUiValidationState.Mismatch,
            RegularGilShopRuntimeValidator.Validate(262_191, 2, items, 1, [0], 262_191, 33_916, 280).State);
        Assert.Equal(
            ShopUiValidationState.Mismatch,
            RegularGilShopRuntimeValidator.Validate(262_191, 1, items, 2, [0], 262_191, 33_916, 280).State);
    }

    [Fact]
    public void RuntimeCostMatcherAcceptsThreeSlotsAndRequiresExactPopulatedCosts()
    {
        ShopRuntimeCostValue[] runtimeCosts = [new(500, 2), new(0, 0), new(0, 0)];
        ShopCurrencyCost[] expected = [new(ShopCurrencyKind.Item, 500, "Token", 2)];

        Assert.True(ShopRuntimeCostMatcher.Matches(runtimeCosts, expected));
        Assert.False(ShopRuntimeCostMatcher.Matches(
            [new ShopRuntimeCostValue(500, 2), new ShopRuntimeCostValue(501, 1), new ShopRuntimeCostValue(0, 0)],
            expected));
        Assert.False(ShopRuntimeCostMatcher.Matches(
            [new ShopRuntimeCostValue(500, 3), new ShopRuntimeCostValue(0, 0), new ShopRuntimeCostValue(0, 0)],
            expected));
    }

    [Fact]
    public void ExchangeValidationRequiresExactShopItemBundleCostsAndUniqueRow()
    {
        ShopCurrencyCost[] expectedCosts = [new(ShopCurrencyKind.Item, 500, "Token", 2)];
        ShopRuntimeExchangeItem[] receive = [new(29_717, 1)];
        ShopRuntimeCostValue[] costs = [new(500, 2), new(0, 0), new(0, 0)];

        var valid = ExchangeShopRuntimeValidator.Validate(
            "Fixture Exchange",
            receive,
            costs,
            "Fixture Exchange",
            29_717,
            1,
            expectedCosts);

        Assert.Equal(ShopUiValidationState.Valid, valid.State);
        Assert.Equal(0, valid.RuntimeRow);
        Assert.Equal(
            ShopUiValidationState.Mismatch,
            ExchangeShopRuntimeValidator.Validate("Wrong Exchange", receive, costs, "Fixture Exchange", 29_717, 1, expectedCosts).State);
        Assert.Equal(
            ShopUiValidationState.Mismatch,
            ExchangeShopRuntimeValidator.Validate("Fixture Exchange", [new(1_029_717, 1)], costs, "Fixture Exchange", 29_717, 1, expectedCosts).State);
        Assert.Equal(
            ShopUiValidationState.Mismatch,
            ExchangeShopRuntimeValidator.Validate("Fixture Exchange", [new(29_717, 2)], costs, "Fixture Exchange", 29_717, 1, expectedCosts).State);
        Assert.Equal(
            ShopUiValidationState.Mismatch,
            ExchangeShopRuntimeValidator.Validate("Fixture Exchange", receive, [new(500, 3), new(0, 0), new(0, 0)], "Fixture Exchange", 29_717, 1, expectedCosts).State);
        Assert.Equal(
            ShopUiValidationState.Mismatch,
            ExchangeShopRuntimeValidator.Validate(
                "Fixture Exchange",
                [new(29_717, 1), new(29_717, 1)],
                [new(500, 2), new(500, 2)],
                "Fixture Exchange",
                29_717,
                1,
                expectedCosts).State);
        Assert.Equal(
            ShopUiValidationState.Mismatch,
            ExchangeShopRuntimeValidator.Validate(
                "Fixture Exchange",
                [new(29_717, 1), new(1, 1)],
                [new(500, 2), new(0, 0), new(0, 0)],
                "Fixture Exchange",
                29_717,
                1,
                expectedCosts).State);
    }

    [Fact]
    public void CurrencyExchangeUsesDisplayedPricesAndCallbackIndicesWithIndependentItemChecks()
    {
        uint[] ids = [16934, 16933, 16064, 15840, 14899, 13582, 13584, 13586, 13588, 9540, 7885, 6267, 6268, 7777];
        uint[] prices = [500, 100, 40, 75, 350, 150, 150, 150, 150, 200, 25, 15, 20, 250];
        var receives = ids.Select(id => new ShopRuntimeExchangeItem(id, 1)).ToArray();
        var values = Enumerable.Repeat(-1L, 1432).ToArray();
        values[4] = ids.Length;
        for (var row = 0; row < ids.Length; row++)
        {
            values[456 + row] = prices[row];
            values[1066 + row] = ids[row];
            values[1310 + row] = ids.Length - row - 1;
        }
        ShopUiValidationResult Validate(uint currencyId = 28) => ExchangeShopRuntimeValidator.ValidateCurrency(
            values, "Poetics", receives, currencyId, "Poetics", 6267, 1,
            [new(ShopCurrencyKind.Tomestone, 28, "Poetics", 15)]);

        Assert.Equal(ShopUiValidationState.Valid, Validate().State);
        Assert.Equal(2, Validate().RuntimeRow);
        Assert.Equal(ShopUiValidationState.Mismatch, Validate(29).State);
        Assert.Equal(ShopUiValidationState.Mismatch, Validate(0).State);
        values[467] = 20;
        Assert.Equal(ShopUiValidationState.Mismatch, Validate().State);
        values[467] = 15;
        values[1077] = 6268;
        Assert.Equal(ShopUiValidationState.Mismatch, Validate().State);
        values[1077] = 6267;
        values[1321] = values[1322];
        Assert.Equal(ShopUiValidationState.Mismatch, Validate().State);
        values[1321] = -1;
        Assert.Equal(ShopUiValidationState.Mismatch, Validate().State);
        values[4] = 123;
        Assert.Equal(ShopUiValidationState.Mismatch, Validate().State);
        values[4] = 0;
        Assert.Equal(ShopUiValidationState.NotReady, Validate().State);
    }

    [Fact]
    public void AurianaPoeticsRingUsesAccessoryPageAndExactPurchaseRow()
    {
        const uint ring = 8885;
        const int quantity = 1;
        var snapshot = PoeticsGearCatalogTests.CreateSnapshot();
        var catalog = new ShopCatalogService(new FixedPoeticsGearSheets(snapshot));
        var offer = Assert.Single(catalog.Resolve(ring, quantity).Offers);
        Assert.Equal(1008119u, offer.NpcId);
        Assert.Equal(156u, offer.TerritoryId);
        Assert.Equal(1769533u, offer.ShopId);
        Assert.Equal(offer.ShopId, Assert.Single(offer.CallbackPath).HandlerId);
        Assert.Equal(280u, Assert.Single(offer.Currencies).AmountPerTransaction);
        Assert.True(ExchangeShopRuntimeValidator.UsesAurianaPoeticsGearPages(offer));
        Assert.Equal(9u, ExchangeShopRuntimeValidator.AurianaPoeticsGearTab(3)); // Head
        Assert.Equal(10u, ExchangeShopRuntimeValidator.AurianaPoeticsGearTab(12)); // Ring

        var shopRows = snapshot.SpecialShopRows.Where(row => row.ShopId == offer.ShopId).OrderBy(row => row.RowIndex).ToArray();
        var receives = shopRows.Select(row => row.ReceiveItems.Single(item => item.ItemId != 0))
            .Select(item => new ShopRuntimeExchangeItem(item.ItemId, item.Count)).ToArray();

        ShopUiValidationResult ValidatePage(IEnumerable<SpecialShopSheetRow> page)
        {
            var visible = page.ToArray();
            var values = Enumerable.Repeat(-1L, 1432).ToArray();
            values[3] = receives.Length;
            values[4] = visible.Length;
            for (var row = 0; row < visible.Length; ++row)
            {
                var callback = visible[row].RowIndex;
                values[1066 + row] = receives[callback].ItemId;
                values[456 + row] = visible[row].Costs.Single(cost => cost.Amount > 0).Amount;
                values[1310 + row] = callback;
            }
            return ExchangeShopRuntimeValidator.ValidateCurrency(values, offer.ShopName, receives, 28, offer.ShopName,
                ring, offer.ReceiveCount, offer.Currencies, aurianaGearShop: true);
        }

        Assert.Equal(ShopUiValidationState.Mismatch, ValidatePage(shopRows.Take(25)).State);
        var accessoryPage = ValidatePage(shopRows.Skip(25));
        Assert.Equal(ShopUiValidationState.Valid, accessoryPage.State);
        Assert.Equal(34, accessoryPage.RuntimeRow);
        Assert.Equal(offer.SheetRowIndex, accessoryPage.RuntimeRow);

        var runtime = new FakeRuntime { CurrentTerritoryId = 156, ArriveOnMove = true,
            ApplyItemDelta = true, ApplyCurrencyDelta = true, Validation = accessoryPage };
        runtime.SetCurrency(Poetics, 1_000);
        runtime.SelectionMenuNpcIds.Add(offer.NpcId);
        runtime.NpcWithinInteractionReach.Add(offer.NpcId);
        var clock = new FakeClock();
        var runner = new ShopPurchaseRunner(catalog, runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(ring, quantity), false, Poetics));
        DriveWithTime(runner, clock);

        Assert.True(runner.Status.Succeeded, runner.Status.StatusMessage);
        Assert.Equal(offer.NpcId, Assert.Single(runtime.SubmittedNpcIds));
        Assert.Equal(accessoryPage.RuntimeRow, Assert.Single(runtime.SubmittedRuntimeRows));
        Assert.Equal(quantity, Assert.Single(runtime.SubmittedBatches));
        Assert.Equal((long)quantity, runtime.GetItemCount(ring));
        Assert.Equal(720L, runtime.GetAvailableCurrency(offer.Currencies[0]));
    }

    [Fact]
    public void ExchangeAllocatedButEmptyCostsWaitWithoutAcceptingTheRow()
    {
        var result = ExchangeShopRuntimeValidator.Validate("Poetics", [new(6267, 1)],
            [new(0, 0), new(0, 0), new(0, 0)], "Poetics", 6267, 1,
            [new(ShopCurrencyKind.Tomestone, 28, "Poetics", 15)]);
        Assert.Equal(ShopUiValidationState.NotReady, result.State);
        Assert.Equal(-1, result.RuntimeRow);
    }

    [Fact]
    public void UiMismatchNeverSubmitsPurchase()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime
        {
            Validation = ShopUiValidationResult.Mismatch("fixture mismatch"),
        };
        var runner = CreateRunner(3, runtime, clock);

        Assert.True(runner.Start(new ShopPurchaseRequest(100, 3)));
        Drive(runner);

        Assert.Equal(0, runtime.SubmitCount);
        Assert.Equal(ShopPurchaseFailureCodes.UiMismatch, runner.Status.FailureCode);
        Assert.Equal(0, runner.Status.AcquiredQuantity);
    }

    [Fact]
    public void ValidationMismatchAdvancesToNextIdenticalCostNpc()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        runtime.NpcValidations[100] = ShopUiValidationResult.Mismatch("wrong first shop");
        runtime.NpcValidations[101] = ShopUiValidationResult.Valid(0);
        var runner = new ShopPurchaseRunner(
            new FakeCatalog(Resolution(1, [Offer(10, 100, 1), Offer(11, 101, 1)])),
            runtime,
            clock);

        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));
        Drive(runner);

        Assert.True(runner.Status.Succeeded);
        Assert.Equal((uint)101, runner.Status.SelectedOffer?.NpcId);
        Assert.Equal([100u, 101u], runtime.InteractedNpcIds);
        Assert.Equal([101u], runtime.SubmittedNpcIds);
        Assert.True(runtime.CloseUiCount >= 1);
        Assert.True(runtime.Events.IndexOf("close-ui") < runtime.Events.IndexOf("interact:101"));
    }

    [Fact]
    public void ValidationTimeoutAdvancesToNextIdenticalCostNpc()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        runtime.NpcValidations[100] = ShopUiValidationResult.NotReady("first runtime surface unavailable");
        runtime.NpcValidations[101] = ShopUiValidationResult.Valid(0);
        var runner = new ShopPurchaseRunner(
            new FakeCatalog(Resolution(1, [Offer(10, 100, 1), Offer(11, 101, 1)])),
            runtime,
            clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));
        DriveUntil(runner, () => runner.Status.Phase == "validating-ui");

        runner.Update();
        clock.Advance(TimeSpan.FromSeconds(21));
        runner.Update();
        Drive(runner);

        Assert.True(runner.Status.Succeeded);
        Assert.Equal([101u], runtime.SubmittedNpcIds);
        Assert.Contains(runtime.Events, entry => entry == "close-ui");
    }

    [Fact]
    public void InteractionFailureAdvancesToNextIdenticalCostNpc()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        runtime.InteractionResults[100] = false;
        var runner = new ShopPurchaseRunner(
            new FakeCatalog(Resolution(1, [Offer(10, 100, 1), Offer(11, 101, 1)])),
            runtime,
            clock);

        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));
        DriveWithTime(runner, clock);

        Assert.True(runner.Status.Succeeded);
        Assert.Equal(3, runtime.InteractedNpcIds.Count(id => id == 100));
        Assert.Contains((uint)101, runtime.InteractedNpcIds);
        Assert.Equal([101u], runtime.SubmittedNpcIds);
    }

    [Fact]
    public void MenuFailureClosesOwnedUiBeforeAdvancingToNextNpc()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        runtime.SelectionMenuNpcIds.Add(100);
        runtime.MenuSelectResults.Enqueue(false);
        runtime.MenuSelectResults.Enqueue(false);
        runtime.MenuSelectResults.Enqueue(false);
        var runner = new ShopPurchaseRunner(
            new FakeCatalog(Resolution(1, [Offer(10, 100, 1), Offer(11, 101, 1)])),
            runtime,
            clock);

        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));
        DriveWithTime(runner, clock);

        Assert.True(runner.Status.Succeeded);
        Assert.Equal(3, runtime.MenuSelectCount);
        Assert.Equal([101u], runtime.SubmittedNpcIds);
        Assert.True(runtime.Events.IndexOf("close-ui") < runtime.Events.IndexOf("interact:101"));
    }

    [Fact]
    public void BatchesNeverExceedNinetyNineAndVerifiedDeltasAdvanceOnce()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        var runner = CreateRunner(120, runtime, clock);

        Assert.True(runner.Start(new ShopPurchaseRequest(100, 120)));
        Drive(runner);

        Assert.Equal([99, 21], runtime.SubmittedBatches);
        Assert.True(runner.Status.Succeeded);
        Assert.Equal(120, runner.Status.AcquiredQuantity);
        Assert.Equal(0, runner.Status.RemainingQuantity);
        Assert.Equal(120, runtime.ItemCount);
    }

    [Fact]
    public void MissingDeltaNeverDuplicatesCallbackAndTimesOut()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime();
        var runner = CreateRunner(5, runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 5)));
        DriveUntil(runner, () => runtime.SubmitCount == 1);

        for (var index = 0; index < 5; index++)
            runner.Update();
        Assert.Equal(1, runtime.SubmitCount);

        clock.Advance(TimeSpan.FromSeconds(11));
        runner.Update();

        Assert.Equal(1, runtime.SubmitCount);
        Assert.Equal(ShopPurchaseFailureCodes.Timeout, runner.Status.FailureCode);
        Assert.Equal(0, runner.Status.AcquiredQuantity);
    }

    [Fact]
    public void CancellationPreservesPartialAcquisitionTruth()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime { ApplyItemDelta = true };
        var runner = CreateRunner(120, runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 120)));
        DriveUntil(runner, () => runtime.SubmitCount == 1);

        runner.Cancel("test cancellation");

        Assert.False(runner.Status.Running);
        Assert.False(runner.Status.Succeeded);
        Assert.Equal(ShopPurchaseFailureCodes.Cancelled, runner.Status.FailureCode);
        Assert.Equal(99, runner.Status.AcquiredQuantity);
        Assert.Equal(21, runner.Status.RemainingQuantity);
    }

    [Fact]
    public void DeltaTimeoutPreservesPartialAcquisitionTruth()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime { ApplyItemDelta = true };
        var runner = CreateRunner(120, runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 120)));
        DriveUntil(runner, () => runtime.SubmitCount == 1);

        clock.Advance(TimeSpan.FromSeconds(11));
        runner.Update();

        Assert.Equal(ShopPurchaseFailureCodes.Timeout, runner.Status.FailureCode);
        Assert.Equal(99, runner.Status.AcquiredQuantity);
        Assert.Equal(21, runner.Status.RemainingQuantity);
        Assert.Equal(1, runtime.SubmitCount);
    }

    [Fact]
    public void NavigationTimeoutUsesIdenticalCostFallbackAfter120Seconds()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime
        {
            ApplyItemDelta = true,
            ApplyCurrencyDelta = true,
        };
        runtime.NpcDistances[100] = 100;
        runtime.NpcDistances[101] = 0;
        var offers = new[]
        {
            Offer(10, 100, 1),
            Offer(11, 101, 1),
        };
        var runner = new ShopPurchaseRunner(new FakeCatalog(Resolution(1, offers)), runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));

        runner.Update();
        clock.Advance(TimeSpan.FromSeconds(121));
        runner.Update();
        Drive(runner);

        Assert.True(runner.Status.Succeeded);
        Assert.Equal((uint)101, runner.Status.SelectedOffer?.NpcId);
        Assert.Equal(1, runtime.SubmitCount);
        Assert.Equal(2, runtime.StopNavigationCount);
        Assert.True(runtime.Events.IndexOf("stop-navigation") < runtime.Events.LastIndexOf("move:NPC 101"));
    }

    [Fact]
    public void DelayedNavigationStopBlocksInteractionUntilConfirmed()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        runtime.NavigationStopResults.Enqueue(ShopNavigationStopResult.StillRunning);
        runtime.NavigationStopResults.Enqueue(ShopNavigationStopResult.Stopped);
        var runner = CreateRunner(1, runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));

        runner.Update();
        runner.Update();

        Assert.Equal("stopping-navigation", runner.Status.Phase);
        Assert.Equal(1, runtime.StopNavigationCount);
        Assert.Empty(runtime.InteractedNpcIds);
        Assert.Equal(0, runtime.MenuSelectCount);
        Assert.Equal(0, runtime.SubmitCount);

        clock.Advance(TimeSpan.FromSeconds(2.1));
        runner.Update();
        Assert.Equal("interacting", runner.Status.Phase);
        Assert.Empty(runtime.InteractedNpcIds);

        Drive(runner);
        Assert.True(runner.Status.Succeeded);
        Assert.Equal(2, runtime.StopNavigationCount);
        Assert.True(runtime.Events.LastIndexOf("stop-navigation") < runtime.Events.IndexOf("interact:100"));
    }

    [Theory]
    [InlineData((int)ShopNavigationStopResult.StillRunning, false)]
    [InlineData((int)ShopNavigationStopResult.StillRunning, true)]
    [InlineData((int)ShopNavigationStopResult.Unverified, false)]
    [InlineData((int)ShopNavigationStopResult.Unverified, true)]
    public void PersistentUnstoppedNavigationTerminatesNoRouteWithoutCallbacks(
        int stopResultValue, bool releaseViaStatus)
    {
        var stopResult = (ShopNavigationStopResult)stopResultValue;
        var clock = new FakeClock();
        var runtime = new FakeRuntime();
        for (var index = 0; index < 4; index++)
            runtime.NavigationStopResults.Enqueue(stopResult);
        var runner = CreateRunner(1, runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1) { OperationId = "retained-owner" }));

        runner.Update();
        runner.Update();
        for (var index = 0; index < 2 && runner.IsRunning; index++)
        {
            clock.Advance(TimeSpan.FromSeconds(2.1));
            runner.Update();
        }

        Assert.False(runner.IsRunning);
        Assert.Equal(ShopPurchaseFailureCodes.NoRoute, runner.Status.FailureCode);
        Assert.Equal(4, runtime.StopNavigationCount);
        Assert.Empty(runtime.InteractedNpcIds);
        Assert.Equal(0, runtime.MenuSelectCount);
        Assert.Equal(0, runtime.SubmitCount);
        Assert.Contains(
            stopResult == ShopNavigationStopResult.Unverified ? "could not verify" : "still running",
            runner.Status.FailureMessage,
            StringComparison.OrdinalIgnoreCase);

        Assert.Null(runtime.NavigationRunning);
        var terminalEvents = runtime.Events.ToArray();
        var terminalMoveCount = runtime.MoveCount;
        var replacement = new ShopPurchaseRequest(100, 1) { OperationId = "replacement-owner" };
        foreach (var running in new bool?[] { null, true })
        {
            runtime.NavigationRunning = running;
            runner.Update();
            Assert.False(runner.Status.NavigationReleased);
            Assert.False(runner.Start(replacement));
            Assert.Equal(ShopPurchaseFailureCodes.Busy, runner.LastStartFailureCode);
            Assert.Equal("retained-owner", runner.Status.OperationId);
            Assert.Equal(ShopPurchaseFailureCodes.NoRoute, runner.Status.FailureCode);
            Assert.Equal(4, runtime.StopNavigationCount);
            Assert.Equal(terminalMoveCount, runtime.MoveCount);
            Assert.Equal(0, runtime.SubmitCount);
            Assert.Equal(terminalEvents, runtime.Events);
        }

        runtime.NavigationRunning = false;
        if (releaseViaStatus)
            Assert.True(runner.Status.NavigationReleased);
        else
            runner.Update();
        // Check Start before reading Status on the Update path, so the getter cannot hide a missed release.
        Assert.True(runner.Start(replacement));
        Assert.Equal("replacement-owner", runner.Status.OperationId);
        Assert.True(runner.Status.NavigationReleased);
        Assert.Equal(4, runtime.StopNavigationCount);
        Assert.Equal(terminalMoveCount, runtime.MoveCount);
        Assert.Empty(runtime.InteractedNpcIds);
        Assert.Equal(0, runtime.MenuSelectCount);
        Assert.Equal(0, runtime.SubmitCount);
        Assert.Equal(terminalEvents, runtime.Events);
    }

    [Fact]
    public void CandidateFallbackCannotMoveUntilPreviousNavigationStopIsConfirmed()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        runtime.NpcDistances[100] = 100;
        runtime.NpcDistances[101] = 0;
        runtime.NavigationStopResults.Enqueue(ShopNavigationStopResult.StillRunning);
        runtime.NavigationStopResults.Enqueue(ShopNavigationStopResult.Stopped);
        var runner = new ShopPurchaseRunner(
            new FakeCatalog(Resolution(1, [Offer(10, 100, 1), Offer(11, 101, 1)])),
            runtime,
            clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));

        runner.Update();
        clock.Advance(TimeSpan.FromSeconds(121));
        runner.Update();

        Assert.Equal("stopping-navigation", runner.Status.Phase);
        Assert.Equal(["move:NPC 100", "stop-navigation"], runtime.Events);
        Assert.DoesNotContain(101u, runtime.InteractedNpcIds);

        clock.Advance(TimeSpan.FromSeconds(2.1));
        runner.Update();
        Assert.True(runtime.Events.LastIndexOf("stop-navigation") < runtime.Events.IndexOf("move:NPC 101"));

        Drive(runner);
        Assert.True(runner.Status.Succeeded);
        Assert.Equal([101u], runtime.SubmittedNpcIds);
    }

    [Fact]
    public void LiveNpcRetargetCannotMoveUntilPreviousNavigationStopIsConfirmed()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime
        {
            ApplyItemDelta = true,
            ApplyCurrencyDelta = true,
            FloorPosition = new Vector3(10, 3, 10),
        };
        runtime.MissingNpcIds.Add(100);
        runtime.NavigationStopResults.Enqueue(ShopNavigationStopResult.StillRunning);
        runtime.NavigationStopResults.Enqueue(ShopNavigationStopResult.Stopped);
        var offlineOffer = Offer(10, 100, 1) with
        {
            NpcPosition = new Vector3(10, 0, 10),
            RequiresFloorResolution = true,
        };
        var runner = new ShopPurchaseRunner(new FakeCatalog(Resolution(1, [offlineOffer])), runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));
        runner.Update();

        runtime.MissingNpcIds.Remove(100);
        runtime.NpcPositions[100] = new Vector3(20, 5, 20);
        runtime.NpcDistances[100] = 20;
        runner.Update();

        Assert.Equal("stopping-navigation", runner.Status.Phase);
        Assert.Equal([new Vector3(10, 3, 10)], runtime.MoveDestinations);

        clock.Advance(TimeSpan.FromSeconds(2.1));
        runner.Update();
        Assert.Equal([new Vector3(10, 3, 10), new Vector3(20, 5, 20)], runtime.MoveDestinations);
        Assert.True(runtime.Events.LastIndexOf("stop-navigation") < runtime.Events.IndexOf("move:NPC 100", 1));

        runtime.NpcDistances[100] = 0;
        Drive(runner);
        Assert.True(runner.Status.Succeeded);
    }

    [Fact]
    public void AcceptedTeleportPersistsWithoutDuplicateCommands()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime();
        runtime.TeleportArrivalResults.Enqueue(false);
        var runner = new ShopPurchaseRunner(
            new FakeCatalog(Resolution(1, [Offer(10, 100, 1, territoryId: 2)])),
            runtime,
            clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));

        runner.Update();
        Assert.Equal(1, runtime.TeleportCount);
        clock.Advance(TimeSpan.FromSeconds(7));
        runner.Update();

        Assert.True(runner.IsRunning);
        Assert.Equal("teleporting", runner.Status.Phase);
        Assert.Equal(1, runtime.TeleportCount);
        runner.Cancel("test complete");
    }

    [Theory]
    [InlineData("player-returns")]
    [InlineData("timeout")]
    [InlineData("player-returns-late")]
    [InlineData("player-present-but-unavailable")]
    public void AcceptedTeleportWaitsForPlayerAfterZoningClears(string outcome)
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        runtime.TeleportArrivalResults.Enqueue(false);
        var runner = new ShopPurchaseRunner(
            new FakeCatalog(Resolution(1, [Offer(10, 100, 1, territoryId: 2)])),
            runtime,
            clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));
        runner.Update();

        runtime.IsBetweenAreas = true;
        runtime.HasLocalPlayer = false;
        runtime.IsPlayerAvailable = false;
        runner.Update();

        runtime.CurrentTerritoryId = 2;
        runtime.IsBetweenAreas = false;
        runtime.HasLocalPlayer = outcome == "player-present-but-unavailable";
        clock.Advance(TimeSpan.FromSeconds(3));
        runner.Update();

        Assert.Equal(1, runtime.TeleportCount);
        Assert.Equal(0, runtime.MoveCount);
        Assert.Empty(runtime.InteractedNpcIds);
        Assert.Equal(0, runtime.SubmitCount);

        if (runtime.HasLocalPlayer)
        {
            Assert.False(runner.IsRunning);
            Assert.Equal(ShopPurchaseFailureCodes.Cancelled, runner.Status.FailureCode);
            return;
        }

        Assert.True(runner.IsRunning, runner.Status.FailureMessage);
        Assert.Equal("teleporting", runner.Status.Phase);

        if (outcome is "timeout" or "player-returns-late")
        {
            clock.Advance(TimeSpan.FromSeconds(87));
            runner.Update();
            Assert.True(runner.IsRunning, runner.Status.FailureMessage);

            clock.Advance(TimeSpan.FromMilliseconds(1));
            if (outcome == "player-returns-late")
            {
                runtime.HasLocalPlayer = true;
                runtime.IsPlayerAvailable = true;
            }
            runner.Update();
            Assert.False(runner.IsRunning);
            Assert.Equal(ShopPurchaseFailureCodes.Timeout, runner.Status.FailureCode);
            Assert.Equal(1, runtime.TeleportCount);
            Assert.Equal(0, runtime.MoveCount);
            Assert.Empty(runtime.InteractedNpcIds);
            Assert.Equal(0, runtime.SubmitCount);
            return;
        }

        runtime.HasLocalPlayer = true;
        runtime.IsPlayerAvailable = true;
        Drive(runner);

        Assert.True(runner.Status.Succeeded, runner.Status.FailureMessage);
        Assert.Equal(1, runtime.TeleportCount);
        Assert.Equal(1, runtime.SubmitCount);
    }

    [Fact]
    public void ConfirmedTeleportRebasesOnlyGilAndCompletesOneShotPurchase()
    {
        var clock = new FakeClock();
        var gil = new ShopCurrencyIdentity(ShopCurrencyKind.Gil, 1);
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        runtime.TeleportArrivalResults.Enqueue(false);
        runtime.NpcDistances[100] = 20;
        runtime.NpcPositions[100] = new Vector3(20, 0, 0);
        var offer = Offer(10, 100, 1, territoryId: 2) with
        {
            Currencies = [new ShopCurrencyCost(ShopCurrencyKind.Gil, 1, "Gil", 10)],
        };
        var runner = new ShopPurchaseRunner(new FakeCatalog(Resolution(1, [offer])), runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));

        runner.Update();
        runtime.AdjustCurrency(gil, -50);
        runner.Update();
        Assert.True(runner.IsRunning);
        Assert.Equal("teleporting", runner.Status.Phase);

        runtime.CurrentTerritoryId = 2;
        runner.Update();
        Assert.Equal(1, runtime.MoveCount);
        runtime.NpcDistances[100] = 0;
        Drive(runner);

        Assert.True(runner.Status.Succeeded);
        Assert.Equal(1, runtime.TeleportCount);
        Assert.Equal(1, runtime.MoveCount);
        Assert.Equal(1, runtime.SubmitCount);
        Assert.Equal(9_940, runtime.GetAvailableCurrency(offer.Currencies[0]));
    }

    [Fact]
    public void NonGilMutationDuringTeleportStillFailsOnConfirmedArrival()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime();
        runtime.TeleportArrivalResults.Enqueue(false);
        var runner = new ShopPurchaseRunner(
            new FakeCatalog(Resolution(1, [Offer(10, 100, 1, territoryId: 2)])),
            runtime,
            clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));

        runner.Update();
        runtime.AdjustCurrency(new ShopCurrencyIdentity(ShopCurrencyKind.Item, 500), -1);
        runner.Update();
        Assert.True(runner.IsRunning);
        Assert.Equal("teleporting", runner.Status.Phase);

        runtime.CurrentTerritoryId = 2;
        runner.Update();

        Assert.Equal(ShopPurchaseFailureCodes.UiMismatch, runner.Status.FailureCode);
        Assert.Equal(0, runtime.MoveCount);
        Assert.Equal(0, runtime.SubmitCount);
    }

    [Fact]
    public void TeleportTimeoutTriesEachIdenticalCostCandidateOnlyOnceWhenAccepted()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        runtime.TeleportArrivalResults.Enqueue(false);
        runtime.TeleportArrivalResults.Enqueue(true);
        var runner = new ShopPurchaseRunner(
            new FakeCatalog(Resolution(1, [
                Offer(10, 100, 1, territoryId: 2),
                Offer(11, 101, 1, territoryId: 3),
            ])),
            runtime,
            clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));

        runner.Update();
        clock.Advance(TimeSpan.FromSeconds(91));
        runner.Update();
        Drive(runner);

        Assert.True(runner.Status.Succeeded);
        Assert.Equal(2, runtime.TeleportCount);
        Assert.Equal([52u, 53u], runtime.TeleportedAetherytes);
        Assert.Equal([101u], runtime.SubmittedNpcIds);
    }

    [Fact]
    public void FailedTeleportCommandStopsSendingAfterThreeAttempts()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime();
        runtime.TeleportResults.Enqueue(false);
        runtime.TeleportResults.Enqueue(false);
        runtime.TeleportResults.Enqueue(false);
        var runner = new ShopPurchaseRunner(
            new FakeCatalog(Resolution(1, [Offer(10, 100, 1, territoryId: 2)])),
            runtime,
            clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));

        runner.Update();
        for (var index = 0; index < 3 && runner.IsRunning; index++)
        {
            clock.Advance(TimeSpan.FromSeconds(2.1));
            runner.Update();
        }

        Assert.False(runner.IsRunning);
        Assert.Equal(3, runtime.TeleportCount);
        Assert.Equal(ShopPurchaseFailureCodes.NoRoute, runner.Status.FailureCode);
        Assert.Equal(0, runtime.SubmitCount);
    }

    [Fact]
    public void AcceptedNavigationPersistsBeyondSixSecondsWithoutDuplicateCommands()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime();
        runtime.NpcDistances[100] = 100;
        var runner = CreateRunner(1, runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));

        runner.Update();
        Assert.Equal(1, runtime.MoveCount);

        clock.Advance(TimeSpan.FromSeconds(7));
        runner.Update();

        Assert.True(runner.IsRunning);
        Assert.Equal("navigating", runner.Status.Phase);
        Assert.Equal(1, runtime.MoveCount);
    }

    [Fact]
    public void OfflinePlacementResolvesFloorOnlyAfterEnteringTerritory()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime
        {
            ApplyItemDelta = true,
            ApplyCurrencyDelta = true,
            FloorPosition = new Vector3(10, 7, 20),
        };
        runtime.MissingNpcIds.Add(100);
        var offlineOffer = Offer(10, 100, 1, territoryId: 2) with
        {
            NpcPosition = new Vector3(10, 0, 20),
            RequiresFloorResolution = true,
        };
        var runner = new ShopPurchaseRunner(new FakeCatalog(Resolution(1, [offlineOffer])), runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));

        runner.Update();
        Assert.Equal(0, runtime.FloorResolveCount);
        runner.Update();

        Assert.Equal(1, runtime.FloorResolveCount);
        Assert.Equal([new Vector3(10, 7, 20)], runtime.MoveDestinations);
        runtime.MissingNpcIds.Remove(100);
        runtime.NpcDistances[100] = 0;
        Drive(runner);
        Assert.True(runner.Status.Succeeded);
    }

    [Fact]
    public void ReachedOfflineStandOffInteractsWhenNpcCenterIsOutsideNormalDistance()
    {
        var clock = new FakeClock();
        var floorPosition = new Vector3(10, 3, 10);
        var runtime = new FakeRuntime
        {
            ApplyItemDelta = true,
            ApplyCurrencyDelta = true,
            FloorPosition = floorPosition,
        };
        runtime.MissingNpcIds.Add(100);
        var offlineOffer = Offer(10, 100, 1) with
        {
            NpcPosition = new Vector3(10, 0, 10),
            RequiresFloorResolution = true,
        };
        var runner = new ShopPurchaseRunner(new FakeCatalog(Resolution(1, [offlineOffer])), runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));
        DriveUntil(runner, () => runtime.MoveCount == 1);

        runtime.PlayerPosition = floorPosition;
        runtime.MissingNpcIds.Remove(100);
        runtime.NpcPositions[100] = new Vector3(20, 5, 20);
        runtime.NpcDistances[100] = 20;
        Drive(runner);

        Assert.True(runner.Status.Succeeded);
        Assert.Equal([floorPosition], runtime.MoveDestinations);
        Assert.Equal([100u], runtime.InteractedNpcIds);
        Assert.Equal([100u], runtime.SubmittedNpcIds);
    }

    [Fact]
    public void VendorBehindCounterWithinInteractionReachDoesNotStartAnotherPath()
    {
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        runtime.NpcDistances[100] = 4.5f;
        runtime.NpcWithinInteractionReach.Add(100);
        var runner = CreateRunner(1, runtime, new FakeClock());
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));
        Drive(runner);
        Assert.True(runner.Status.Succeeded);
        Assert.Equal(0, runtime.MoveCount);
        Assert.Equal([100u], runtime.InteractedNpcIds);
    }

    [Fact]
    public void ReachingCounterInteractionRangeStopsOwnedPathBeforeInteraction()
    {
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        runtime.NpcDistances[100] = 20;
        var runner = CreateRunner(1, runtime, new FakeClock());
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));
        runner.Update();
        Assert.Equal(1, runtime.MoveCount);
        runtime.NpcDistances[100] = 4.5f;
        runtime.NpcWithinInteractionReach.Add(100);
        Drive(runner);
        Assert.True(runner.Status.Succeeded);
        Assert.Equal(1, runtime.MoveCount);
        Assert.True(runtime.Events.IndexOf("stop-navigation") < runtime.Events.IndexOf("interact:100"));
    }

    [Fact]
    public void FloorResolutionFailureAdvancesBeforeAnyPurchaseCallback()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        runtime.MissingNpcIds.Add(100);
        runtime.FloorResults.Enqueue(false);
        var offlineOffer = Offer(10, 100, 1) with { RequiresFloorResolution = true };
        var runner = new ShopPurchaseRunner(
            new FakeCatalog(Resolution(1, [offlineOffer, Offer(11, 101, 1)])),
            runtime,
            clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));

        runner.Update();
        Assert.Equal(0, runtime.SubmitCount);
        clock.Advance(TimeSpan.FromSeconds(21));
        runner.Update();
        Drive(runner);

        Assert.True(runner.Status.Succeeded);
        Assert.Equal([101u], runtime.SubmittedNpcIds);
        Assert.DoesNotContain(100u, runtime.InteractedNpcIds);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AurianaRequiresApproachPointBeforeStoppingAndInteracting(bool npcInitiallyVisible)
    {
        const uint auriana = 1008119;
        var approach = new Vector3(63.283752f, 31.124842f, -735.31555f);
        var clock = new FakeClock();
        var runtime = new FakeRuntime
        {
            CurrentTerritoryId = 156,
            PlayerPosition = approach + new Vector3(1.01f, 0, 0),
            ApplyItemDelta = true,
            ApplyCurrencyDelta = true,
        };
        runtime.NpcPositions[auriana] = approach + new Vector3(8, 0, 0);
        runtime.NpcDistances[auriana] = 0;
        runtime.NpcWithinInteractionReach.Add(auriana);
        if (!npcInitiallyVisible)
            runtime.MissingNpcIds.Add(auriana);
        runtime.NavigationStopResults.Enqueue(ShopNavigationStopResult.StillRunning);
        runtime.NavigationStopResults.Enqueue(ShopNavigationStopResult.Stopped);
        var offer = Offer(10, auriana, 1, territoryId: 156) with { RequiresFloorResolution = true };
        var runner = new ShopPurchaseRunner(new FakeCatalog(Resolution(1, [offer])), runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));

        runner.Update();
        Assert.Equal([approach], runtime.MoveDestinations);
        Assert.Equal(0, runtime.FloorResolveCount);
        runtime.MissingNpcIds.Remove(auriana);
        runner.Update();
        Assert.Equal("navigating", runner.Status.Phase);
        Assert.Equal([approach], runtime.MoveDestinations);
        Assert.Equal(0, runtime.StopNavigationCount);
        Assert.Empty(runtime.InteractedNpcIds);

        runtime.PlayerPosition = approach + new Vector3(0.99f, 0, 0);
        runner.Update();
        Assert.Equal("stopping-navigation", runner.Status.Phase);
        Assert.Empty(runtime.InteractedNpcIds);
        clock.Advance(TimeSpan.FromSeconds(2));
        Drive(runner);

        Assert.True(runner.Status.Succeeded);
        Assert.Equal([approach], runtime.MoveDestinations);
        Assert.Equal([auriana], runtime.InteractedNpcIds);
        Assert.True(runtime.Events.IndexOf("stop-navigation") < runtime.Events.IndexOf($"interact:{auriana}"));
    }

    [Theory]
    [InlineData(1008119u, 1u)]
    [InlineData(100u, 156u)]
    public void OtherVendorRoutesStillUseLiveNpcPosition(uint npcId, uint territoryId)
    {
        var position = new Vector3(10, 3, 20);
        var runtime = new FakeRuntime { CurrentTerritoryId = territoryId };
        runtime.NpcPositions[npcId] = position;
        runtime.NpcDistances[npcId] = 20;
        var runner = new ShopPurchaseRunner(
            new FakeCatalog(Resolution(1, [Offer(10, npcId, 1, territoryId)])), runtime, new FakeClock());
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));

        runner.Update();
        runner.Update();

        Assert.Equal([position], runtime.MoveDestinations);
        Assert.Equal("navigating", runner.Status.Phase);
        Assert.Empty(runtime.InteractedNpcIds);
    }

    [Fact]
    public void LiveNpcPositionRetargetsAcceptedApproximateNavigationOnce()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime
        {
            ApplyItemDelta = true,
            ApplyCurrencyDelta = true,
            FloorPosition = new Vector3(10, 3, 10),
        };
        runtime.MissingNpcIds.Add(100);
        var offlineOffer = Offer(10, 100, 1) with
        {
            NpcPosition = new Vector3(10, 0, 10),
            RequiresFloorResolution = true,
        };
        var runner = new ShopPurchaseRunner(new FakeCatalog(Resolution(1, [offlineOffer])), runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));
        runner.Update();

        runtime.MissingNpcIds.Remove(100);
        runtime.NpcPositions[100] = new Vector3(20, 5, 20);
        runtime.NpcDistances[100] = 20;
        runner.Update();

        Assert.Equal([new Vector3(10, 3, 10), new Vector3(20, 5, 20)], runtime.MoveDestinations);
        Assert.Equal(1, runtime.StopNavigationCount);
        runtime.NpcDistances[100] = 0;
        Drive(runner);
        Assert.True(runner.Status.Succeeded);
        Assert.Equal(1, runtime.SubmitCount);
    }

    [Fact]
    public void FailedNavigationCommandStopsSendingAfterThreeAttempts()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime();
        runtime.NpcDistances[100] = 100;
        runtime.MoveResults.Enqueue(false);
        runtime.MoveResults.Enqueue(false);
        runtime.MoveResults.Enqueue(false);
        var runner = CreateRunner(1, runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));

        runner.Update();
        for (var index = 0; index < 3 && runner.IsRunning; index++)
        {
            clock.Advance(TimeSpan.FromSeconds(2.1));
            runner.Update();
        }

        Assert.False(runner.IsRunning);
        Assert.Equal(3, runtime.MoveCount);
        Assert.Equal(ShopPurchaseFailureCodes.NoRoute, runner.Status.FailureCode);
        Assert.Equal(0, runtime.StopNavigationCount);
    }

    [Fact]
    public void ShopUiAppearingDuringNavigationStopsOwnedMovementAndFailsClosed()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime();
        runtime.NpcDistances[100] = 100;
        var runner = CreateRunner(1, runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));

        runner.Update();
        runtime.AnyShopVisible = true;
        runner.Update();

        Assert.False(runner.IsRunning);
        Assert.Equal(ShopPurchaseFailureCodes.UiMismatch, runner.Status.FailureCode);
        Assert.Equal(1, runtime.StopNavigationCount);
        Assert.Equal(0, runtime.SubmitCount);
    }

    [Theory]
    [InlineData("Shop")]
    [InlineData("SelectString")]
    [InlineData("Talk")]
    [InlineData("SelectYesno")]
    [InlineData("ShopExchangeItemDialog")]
    [InlineData("ShopExchangeCurrencyDialog")]
    public void PreExistingShopUiRejectsStartBeforeTravelOrCallback(string addonName)
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime
        {
            VisibleBlockingAddon = addonName,
            AnyShopVisible = addonName == "Shop",
            IsSelectionMenuVisible = addonName == "SelectString",
            IsTalkVisible = addonName == "Talk",
            HasUnexpectedConfirmation = addonName is "SelectYesno" or "ShopExchangeItemDialog" or "ShopExchangeCurrencyDialog",
        };
        var diagnostics = new List<string>();
        var runner = new ShopPurchaseRunner(new FakeCatalog(Resolution(1, [Offer(10, 100, 1)])), runtime, clock,
            diagnostic: diagnostics.Add);

        Assert.False(runner.Start(new ShopPurchaseRequest(100, 1)));

        Assert.Contains("existing shop", runner.Status.LastStartError, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"Visible addon: {addonName}.", runner.Status.LastStartError, StringComparison.Ordinal);
        Assert.Contains(diagnostics, diagnostic => diagnostic.Contains($"Visible addon: {addonName}.", StringComparison.Ordinal));
        Assert.Equal(ShopPurchaseFailureCodes.UiMismatch, runner.LastStartFailureCode);
        Assert.Equal(0, runtime.TeleportCount);
        Assert.Equal(0, runtime.MoveCount);
        Assert.Equal(0, runtime.SubmitCount);
        Assert.Equal(0, runtime.MenuSelectCount);
        Assert.Equal(0, runtime.AcceptedConfirmationCount);
        Assert.Equal(0, runtime.CloseUiCount);
    }

    [Fact]
    public void PurchaseCallbackOccursOnlyAfterOwnedNavigationStops()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        var runner = CreateRunner(1, runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));

        Drive(runner);

        Assert.Equal([1], runtime.StopCountsAtSubmit);
        Assert.Equal(1, runtime.StopNavigationCount);
        Assert.True(runner.Status.Succeeded);
    }

    [Fact]
    public void ValidationTimeoutReportsTheUnavailableRuntimeSurface()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime
        {
            Validation = ShopUiValidationResult.NotReady("ShopEventHandler.AgentProxy has no active shop handler."),
        };
        var runner = CreateRunner(1, runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));
        DriveUntil(runner, () => runner.Status.Phase == "validating-ui");

        runner.Update();
        clock.Advance(TimeSpan.FromSeconds(21));
        runner.Update();

        Assert.Equal(ShopPurchaseFailureCodes.UiMismatch, runner.Status.FailureCode);
        Assert.Contains("ShopEventHandler.AgentProxy", runner.Status.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void FallbackCannotChangeOfferAfterPurchaseCallback()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime();
        var offers = new[]
        {
            Offer(10, 100, 1),
            Offer(11, 101, 1),
        };
        var runner = new ShopPurchaseRunner(new FakeCatalog(Resolution(1, offers)), runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));
        DriveUntil(runner, () => runtime.SubmitCount == 1);

        clock.Advance(TimeSpan.FromSeconds(11));
        runner.Update();

        Assert.Equal(ShopPurchaseFailureCodes.Timeout, runner.Status.FailureCode);
        Assert.Equal((uint)100, runner.Status.SelectedOffer?.NpcId);
        Assert.DoesNotContain(101u, runtime.InteractedNpcIds);
    }

    [Fact]
    public void AllInvalidCandidatesReturnUiMismatchWithZeroCallbacks()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime();
        runtime.NpcValidations[100] = ShopUiValidationResult.Mismatch("first invalid row");
        runtime.NpcValidations[101] = ShopUiValidationResult.Mismatch("second invalid row");
        var runner = new ShopPurchaseRunner(
            new FakeCatalog(Resolution(1, [Offer(10, 100, 1), Offer(11, 101, 1)])),
            runtime,
            clock);

        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));
        Drive(runner);

        Assert.Equal(ShopPurchaseFailureCodes.UiMismatch, runner.Status.FailureCode);
        Assert.Equal(0, runtime.SubmitCount);
        Assert.Contains("All 2 identical-cost candidates", runner.Status.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void RequestedItemChangeBeforeCallbackFailsWithoutFallback()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime();
        runtime.NpcDistances[100] = 100;
        var runner = new ShopPurchaseRunner(
            new FakeCatalog(Resolution(1, [Offer(10, 100, 1), Offer(11, 101, 1)])),
            runtime,
            clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));
        runner.Update();

        runtime.ItemCount = 1;
        runner.Update();

        Assert.Equal(ShopPurchaseFailureCodes.UiMismatch, runner.Status.FailureCode);
        Assert.Equal(0, runtime.SubmitCount);
        Assert.DoesNotContain(101u, runtime.InteractedNpcIds);
        Assert.Equal(1, runtime.StopNavigationCount);
    }

    [Fact]
    public void CurrencyChangeBeforeCallbackFailsWithoutFallback()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime();
        runtime.NpcDistances[100] = 100;
        var runner = new ShopPurchaseRunner(
            new FakeCatalog(Resolution(1, [Offer(10, 100, 1), Offer(11, 101, 1)])),
            runtime,
            clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));
        runner.Update();

        runtime.AdjustCurrency(new ShopCurrencyIdentity(ShopCurrencyKind.Item, 500), -1);
        runner.Update();

        Assert.Equal(ShopPurchaseFailureCodes.UiMismatch, runner.Status.FailureCode);
        Assert.Equal(0, runtime.SubmitCount);
        Assert.DoesNotContain(101u, runtime.InteractedNpcIds);
    }

    [Fact]
    public void UnexpectedConfirmationFailsImmediatelyWithoutFallback()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime();
        runtime.NpcDistances[100] = 100;
        var runner = new ShopPurchaseRunner(
            new FakeCatalog(Resolution(1, [Offer(10, 100, 1), Offer(11, 101, 1)])),
            runtime,
            clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));
        runner.Update();

        runtime.HasUnexpectedConfirmation = true;
        runner.Update();

        Assert.Equal(ShopPurchaseFailureCodes.UiMismatch, runner.Status.FailureCode);
        Assert.Equal(0, runtime.SubmitCount);
        Assert.DoesNotContain(101u, runtime.InteractedNpcIds);
        Assert.Equal(1, runtime.StopNavigationCount);
    }

    [Fact]
    public void OwnedImmediateConfirmationIsAcceptedExactlyOnce()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime
        {
            ApplyItemDelta = true,
            ApplyCurrencyDelta = true,
            ShowConfirmationAfterSubmit = true,
            AcceptOwnedConfirmation = true,
        };
        var runner = CreateRunner(1, runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));

        Drive(runner);

        Assert.True(runner.Status.Succeeded);
        Assert.Equal(1, runtime.AcceptedConfirmationCount);
        Assert.Equal(1, runtime.SubmitCount);
    }

    [Fact]
    public void OwnedConfirmationWaitsForReadablePromptWithoutResendingCallback()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime
        {
            ShowConfirmationAfterSubmit = true,
            AcceptOwnedConfirmation = true,
            UnreadableOwnedConfirmationChecks = 1,
        };
        var runner = CreateRunner(1, runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));
        DriveUntil(runner, () => runtime.SubmitCount == 1);

        runner.Update();
        Assert.True(runner.IsRunning);
        Assert.Equal(0, runtime.AcceptedConfirmationCount);
        Assert.Equal(1, runtime.SubmitCount);

        clock.Advance(TimeSpan.FromSeconds(5));
        runner.Update();
        Assert.Equal(1, runtime.AcceptedConfirmationCount);
        runtime.ItemCount = 1;
        runtime.AdjustCurrency(new ShopCurrencyIdentity(ShopCurrencyKind.Item, 500), -1);
        runner.Update();

        Assert.True(runner.Status.Succeeded);
        Assert.Equal(1, runtime.SubmitCount);
    }

    [Fact]
    public void OwnedConfirmationAtTenSecondsIsAcceptedExactlyOnce()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime
        {
            ShowConfirmationAfterSubmit = true,
            AcceptOwnedConfirmation = true,
        };
        var runner = CreateRunner(1, runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));
        DriveUntil(runner, () => runtime.SubmitCount == 1);

        clock.Advance(TimeSpan.FromSeconds(10));
        runner.Update();

        Assert.Equal(1, runtime.AcceptedConfirmationCount);
        Assert.Equal(1, runtime.SubmitCount);
        runtime.ItemCount = 1;
        runtime.AdjustCurrency(new ShopCurrencyIdentity(ShopCurrencyKind.Item, 500), -1);
        runner.Update();

        Assert.True(runner.Status.Succeeded);
        Assert.Equal(1, runtime.AcceptedConfirmationCount);
        Assert.Equal(1, runtime.SubmitCount);
    }

    [Fact]
    public void UnreadableOwnedConfirmationTimesOutWithoutResendOrFallback()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime
        {
            ShowConfirmationAfterSubmit = true,
            AcceptOwnedConfirmation = true,
            UnreadableOwnedConfirmationChecks = int.MaxValue,
        };
        var runner = new ShopPurchaseRunner(
            new FakeCatalog(Resolution(1, [Offer(10, 100, 1), Offer(11, 101, 1)])),
            runtime,
            clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));
        DriveUntil(runner, () => runtime.SubmitCount == 1);

        clock.Advance(TimeSpan.FromSeconds(10).Add(TimeSpan.FromTicks(1)));
        runner.Update();

        Assert.Equal(ShopPurchaseFailureCodes.Timeout, runner.Status.FailureCode);
        Assert.Equal(1, runtime.SubmitCount);
        Assert.Equal(0, runtime.AcceptedConfirmationCount);
        Assert.DoesNotContain(101u, runtime.InteractedNpcIds);
        Assert.Contains("did not resend", runner.Status.FailureMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReadableMismatchedOwnedConfirmationFailsWithoutResendOrFallback()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime
        {
            ShowConfirmationAfterSubmit = true,
            AcceptOwnedConfirmation = false,
        };
        var runner = new ShopPurchaseRunner(
            new FakeCatalog(Resolution(1, [Offer(10, 100, 1), Offer(11, 101, 1)])),
            runtime,
            clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));
        DriveUntil(runner, () => runtime.SubmitCount == 1);

        runner.Update();

        Assert.Equal(ShopPurchaseFailureCodes.UiMismatch, runner.Status.FailureCode);
        Assert.Equal(1, runtime.SubmitCount);
        Assert.Equal(0, runtime.AcceptedConfirmationCount);
        Assert.DoesNotContain(101u, runtime.InteractedNpcIds);
    }

    [Fact]
    public void MultiOutputPurchaseVerifiesEveryCoproductDelta()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        var offer = Offer(10, 100, 1) with
        {
            Outputs =
            [
                new ShopOfferOutput(100, "Fixture Item", 1, 999, false),
                new ShopOfferOutput(200, "Coproduct", 2, 999, false),
            ],
        };
        var runner = new ShopPurchaseRunner(new FakeCatalog(Resolution(1, [offer])), runtime, clock);

        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));
        Drive(runner);

        Assert.True(runner.Status.Succeeded);
        Assert.Equal(2, runtime.GetItemCount(200));
        Assert.Equal(1, runtime.SubmitCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void FeatherBundleVerifiesBothGearReceiptsAndFiveFeatherDebit(bool primaryInArmoury, bool secondaryInArmoury)
    {
        var clock = new FakeClock();
        var currency = new ShopCurrencyCost(ShopCurrencyKind.Item, 12995, "Silver Chocobo Feather", 5);
        var offer = Offer(10, 100, 1) with
        {
            Currencies = [currency],
            Outputs = [new(100, "Weapon", 1, 1, false), new(200, "Armor", 1, 1, false)],
        };
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true, ItemCount = 3 };
        runtime.ArmouryItemCounts[200] = 4;
        if (primaryInArmoury) runtime.ArmouryDestinations.Add(100);
        if (secondaryInArmoury) runtime.ArmouryDestinations.Add(200);
        runtime.SetCurrency(currency.Identity, 10);
        var runner = new ShopPurchaseRunner(new FakeCatalog(Resolution(1, [offer])), runtime, clock);

        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1), false, currency.Identity));
        Drive(runner);

        Assert.True(runner.Status.Succeeded);
        Assert.Equal(1, runner.VerifiedAcquiredQuantity);
        Assert.Equal(1, runtime.SubmitCount);
        Assert.Equal(4, runtime.GetPurchaseOutputCount(100));
        Assert.Equal(5, runtime.GetPurchaseOutputCount(200));
        Assert.Equal(primaryInArmoury ? 3 : 4, runtime.GetItemCount(100));
        Assert.Equal(secondaryInArmoury ? 0 : 1, runtime.GetItemCount(200));
        Assert.Equal(5, runtime.GetAvailableCurrency(currency));
    }

    [Fact]
    public void FeatherBundleWithMissingArmouryReceiptNeverVerifies()
    {
        var clock = new FakeClock();
        var currency = new ShopCurrencyCost(ShopCurrencyKind.Item, 12995, "Silver Chocobo Feather", 5);
        var offer = Offer(10, 100, 1) with
        {
            Currencies = [currency],
            Outputs = [new(100, "Weapon", 1, 1, false), new(200, "Armor", 1, 1, false)],
        };
        var runtime = new FakeRuntime { ApplyItemDelta = false, ApplyCurrencyDelta = true };
        runtime.SetCurrency(currency.Identity, 10);
        var runner = new ShopPurchaseRunner(new FakeCatalog(Resolution(1, [offer])), runtime, clock);

        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1), false, currency.Identity));
        DriveUntil(runner, () => runtime.SubmitCount == 1);
        runtime.ArmouryItemCounts[100] = 1;
        runner.Update();
        Assert.Null(runner.Status.Succeeded);

        clock.Advance(ShopPurchaseTiming.ConfirmationAndVerificationTimeout.Add(TimeSpan.FromTicks(1)));
        runner.Update();

        Assert.False(runner.Status.Succeeded);
        Assert.Equal(ShopPurchaseFailureCodes.Timeout, runner.Status.FailureCode);
        Assert.Equal(0, runner.VerifiedAcquiredQuantity);
        Assert.Equal(1, runtime.SubmitCount);
        Assert.Equal(5, runtime.GetAvailableCurrency(currency));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FeatherBundleRequiresCombinedCapacityBeforeSubmitting(bool spaceLostAfterStart)
    {
        var runtime = new FakeRuntime { BundleFits = spaceLostAfterStart };
        var offer = Offer(10, 100, 1) with
        {
            Outputs = [new(100, "Weapon", 1, 1, false), new(200, "Armor", 1, 1, false)],
        };
        var runner = new ShopPurchaseRunner(new FakeCatalog(Resolution(1, [offer])), runtime, new FakeClock());

        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));
        runtime.BundleFits = false;
        Drive(runner);

        Assert.False(runner.Status.Succeeded);
        Assert.Equal(ShopPurchaseFailureCodes.InventoryCapacity, runner.Status.FailureCode);
        Assert.Equal(0, runtime.SubmitCount);
    }

    [Fact]
    public void FeatherChainReusesVerifiedRowsAndClosesOnlyAfterTheLastBundle()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime { CurrentTerritoryId = 128, SalvagerExchangeCanOpen = true, MenuStepsRemaining = 2,
            ApplyItemDelta = true, ApplyCurrencyDelta = true, OwnedFeatherExchangeVisible = true };
        runtime.SelectionMenuNpcIds.Add(1006005);
        runtime.ArmouryDestinations.UnionWith([101u, 201u]);
        var cost = new ShopCurrencyCost(ShopCurrencyKind.Item, 12995, "Silver Chocobo Feather", 5);
        runtime.AdjustCurrency(cost.Identity, 10);
        var first = Offer(1770756, 1006005, 1, 128,
            [new(ShopMenuPathStepKind.ENpcData, 7, 3276842), new(ShopMenuPathStepKind.TopicSelectShop, 6, 1770756)]) with
        {
            Currencies = [cost],
            Outputs = [new(100, "First weapon", 1, 1, false), new(101, "First armor", 1, 1, false)],
        };
        var second = first with
        {
            ReceiveItemId = 200,
            ReceiveItemName = "Second weapon",
            Outputs = [new(200, "Second weapon", 1, 1, false), new(201, "Second armor", 1, 1, false)],
        };
        var catalog = new FakeCatalog(Resolution(1, [first]));
        var runner = new ShopPurchaseRunner(catalog, runtime, clock);
        var request = new ShopPurchaseRequest(100, 1) { OperationId = "feather-chain", MaximumCurrencySpend = 5, KeepShopOpen = true };
        Assert.True(runner.Start(request, request.KeepShopOpen, cost.Identity));
        DriveWithTime(runner, clock);
        Assert.True(runner.Status.Succeeded);
        Assert.True(runner.Status.ShopHeldOpen);
        Assert.Equal(5, runtime.GetAvailableCurrency(cost));
        Assert.Equal(1, runtime.GetPurchaseOutputCount(101));
        Assert.Equal(0, runtime.CloseUiCount);
        Assert.False(runner.ReleaseHeldShopUi("foreign-chain"));

        catalog.Resolution = Resolution(1, [second]) with { ItemId = 200 };
        runtime.Validation = ShopUiValidationResult.Valid(5);
        var last = request with { ItemId = 200, KeepShopOpen = false };
        Assert.False(runner.Start(last with { OperationId = "foreign-chain" }, last.KeepShopOpen, cost.Identity));
        runtime.OwnedFeatherExchangeVisible = false;
        Assert.False(runner.Start(last, last.KeepShopOpen, cost.Identity));
        Assert.Equal(1, runtime.SubmitCount);
        runtime.OwnedFeatherExchangeVisible = true;
        Assert.True(runner.Start(last, last.KeepShopOpen, cost.Identity));
        Drive(runner);

        Assert.True(runner.Status.Succeeded);
        Assert.False(runner.Status.ShopHeldOpen);
        Assert.Equal(0, runtime.GetAvailableCurrency(cost));
        Assert.Equal(1, runtime.GetPurchaseOutputCount(200));
        Assert.Equal(1, runtime.GetPurchaseOutputCount(201));
        Assert.Equal([0, 5], runtime.SubmittedRuntimeRows);
        Assert.Single(runtime.InteractedNpcIds);
        Assert.Single(runtime.Events, entry => entry == "open-salvager-exchange");
        Assert.Equal(1, runtime.CloseUiCount);
        Assert.False(runtime.IsAnyShopVisible);
    }

    [Fact]
    public void BundleCapacityCountsSharedBagAndArmourySlotsOnce()
    {
        var weapon = ((InventoryType?)InventoryType.ArmoryMainHand, 1L);
        var body = ((InventoryType?)InventoryType.ArmoryBody, 1L);
        var bagItem = ((InventoryType?)null, 1L);

        Assert.True(DalamudShopPurchaseRuntime.FitsPurchaseOutputs([weapon, body], 0, _ => 1));
        Assert.True(DalamudShopPurchaseRuntime.FitsPurchaseOutputs([weapon, body], 1,
            type => type == InventoryType.ArmoryMainHand ? 1 : 0));
        Assert.False(DalamudShopPurchaseRuntime.FitsPurchaseOutputs([weapon, body], 1, _ => 0));
        Assert.False(DalamudShopPurchaseRuntime.FitsPurchaseOutputs([weapon, weapon], 0, _ => 1));
        Assert.True(DalamudShopPurchaseRuntime.FitsPurchaseOutputs([weapon, weapon], 1, _ => 1));
        Assert.False(DalamudShopPurchaseRuntime.FitsPurchaseOutputs([weapon, bagItem], 0, _ => 1));
    }

    [Fact]
    public void RejectedStartOnlyUpdatesLastStartError()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        var runner = CreateRunner(1, runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1) { OperationId = "stock-owner" }));
        Drive(runner);
        Assert.True(runner.Status.Succeeded);

        runtime.HasVnavmesh = false;
        Assert.False(runner.Start(new ShopPurchaseRequest(200, 1) { OperationId = "rejected-owner" }));

        Assert.True(runner.Status.Succeeded);
        Assert.Equal((uint)100, runner.Status.ItemId);
        Assert.Equal("stock-owner", runner.Status.OperationId);
        Assert.Equal(1, runner.Status.AcquiredQuantity);
        Assert.Contains("vnavmesh", runner.Status.LastStartError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CheckpointIsSavedBeforeCallbackAndVerifiedOnlyAfterExactAdditionalPurchase()
    {
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true, ItemCount = 7 };
        var runner = CreatePoeticsRunner(runtime, new FakeClock());
        ShopPurchaseCheckpoint? saved = null;
        ShopPurchaseCheckpoint? verified = null;
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1), false, Poetics,
            checkpoint =>
            {
                Assert.Equal(0, runtime.SubmitCount);
                Assert.True(runner.HasPurchaseSubmission);
                saved = checkpoint;
            },
            checkpoint =>
            {
                Assert.Equal(1, runtime.SubmitCount);
                Assert.Equal(8, runtime.ItemCount);
                verified = checkpoint;
            }));

        Drive(runner);

        Assert.Equal(new ShopPurchaseCheckpoint(100, 1, 7, Poetics, 10_000, 150), saved);
        Assert.Same(saved, verified);
        Assert.True(runner.Status.Succeeded);
        Assert.Equal(1, runtime.SubmitCount);
    }

    [Fact]
    public void CheckpointVerificationWaitsForBothExactDeltas()
    {
        var runtime = new FakeRuntime();
        var runner = CreatePoeticsRunner(runtime, new FakeClock());
        var verified = 0;
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1), false, Poetics, _ => { }, _ => verified++));
        DriveUntil(runner, () => runtime.SubmitCount == 1);

        runtime.ItemCount = 1;
        runtime.AdjustCurrency(Poetics, -149);
        runner.Update();
        Assert.Equal(0, verified);
        Assert.True(runner.IsRunning);

        runtime.AdjustCurrency(Poetics, -1);
        runner.Update();
        runner.Update();
        Assert.Equal(1, verified);
        Assert.True(runner.Status.Succeeded);
    }

    [Theory]
    [InlineData(2, 150)]
    [InlineData(1, 151)]
    public void ContradictoryCheckpointDeltasNeverReportVerified(int itemDelta, int currencyDelta)
    {
        var runtime = new FakeRuntime();
        var runner = CreatePoeticsRunner(runtime, new FakeClock());
        var verified = 0;
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1), false, Poetics, _ => { }, _ => verified++));
        DriveUntil(runner, () => runtime.SubmitCount == 1);

        runtime.ItemCount = itemDelta;
        runtime.AdjustCurrency(Poetics, -currencyDelta);
        runner.Update();

        Assert.False(runner.Status.Succeeded);
        Assert.Equal(ShopPurchaseFailureCodes.UiMismatch, runner.Status.FailureCode);
        Assert.Equal(0, verified);
        Assert.True(runner.HasPurchaseSubmission);
    }

    [Fact]
    public void CheckpointPersistenceFailurePreventsPurchaseAndRetainsSubmissionUncertainty()
    {
        var runtime = new FakeRuntime();
        var runner = CreatePoeticsRunner(runtime, new FakeClock());
        var verified = 0;
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1), false, Poetics,
            _ => throw new IOException("Fixture save failure"), _ => verified++));

        Drive(runner);

        Assert.False(runner.Status.Succeeded);
        Assert.Contains("Fixture save failure", runner.Status.FailureMessage);
        Assert.Equal(0, runtime.SubmitCount);
        Assert.Equal(0, verified);
        Assert.True(runner.HasPurchaseSubmission);
    }

    [Fact]
    public void RejectedCheckpointStartCannotInvokeAnEarlierCompletionHook()
    {
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        var runner = CreatePoeticsRunner(runtime, new FakeClock());
        var earlierVerified = 0;
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1), false, Poetics, _ => { }, _ => earlierVerified++));
        Drive(runner);
        Assert.Equal(1, earlierVerified);

        runtime.HasVnavmesh = false;
        var newSaved = 0;
        var newVerified = 0;
        Assert.False(runner.Start(new ShopPurchaseRequest(100, 1), false, Poetics, _ => newSaved++, _ => newVerified++));
        runner.Update();

        Assert.Equal(0, newSaved);
        Assert.Equal(0, newVerified);
        Assert.Equal(1, earlierVerified);
        Assert.Equal(1, runtime.SubmitCount);
        Assert.True(runner.Status.Succeeded); // Existing public IPC status still describes the earlier run.
    }

    [Fact]
    public void CheckpointHooksDoNotLeakIntoTheNextPublicPurchase()
    {
        var runtime = new FakeRuntime { ApplyItemDelta = true, ApplyCurrencyDelta = true };
        var runner = CreatePoeticsRunner(runtime, new FakeClock());
        var saved = 0;
        var verified = 0;
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1), false, Poetics, _ => saved++, _ => verified++));
        Drive(runner);
        Assert.True(runner.HasPurchaseSubmission);

        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));
        Assert.False(runner.HasPurchaseSubmission);
        Drive(runner);

        Assert.True(runner.Status.Succeeded);
        Assert.Equal(2, runtime.ItemCount);
        Assert.Equal(2, runtime.SubmitCount);
        Assert.Equal(1, saved);
        Assert.Equal(1, verified);
    }

    [Fact]
    public void CheckpointCancellationAfterSubmissionRetainsPendingPurchaseWithoutVerification()
    {
        var runtime = new FakeRuntime();
        var runner = CreatePoeticsRunner(runtime, new FakeClock());
        var saved = 0;
        var verified = 0;
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1), false, Poetics, _ => saved++, _ => verified++));
        DriveUntil(runner, () => runtime.SubmitCount == 1);

        runner.Cancel("Fixture stop");
        runtime.ItemCount = 1;
        runtime.AdjustCurrency(Poetics, -150);
        runner.Update();

        Assert.Equal(1, saved);
        Assert.Equal(0, verified);
        Assert.True(runner.HasPurchaseSubmission);
        Assert.Equal(ShopPurchaseFailureCodes.Cancelled, runner.Status.FailureCode);
    }

    [Fact]
    public void CheckpointEntryRejectsLargerQuantityBeforeStarting()
    {
        var runtime = new FakeRuntime();
        var runner = CreatePoeticsRunner(runtime, new FakeClock());
        var hookCalls = 0;

        Assert.False(runner.Start(new ShopPurchaseRequest(100, 2), false, Poetics,
            _ => hookCalls++, _ => hookCalls++));

        Assert.False(runner.IsRunning);
        Assert.False(runner.HasPurchaseSubmission);
        Assert.Equal(ShopPurchaseFailureCodes.InvalidRequest, runner.LastStartFailureCode);
        Assert.Equal(0, runtime.SubmitCount);
        Assert.Equal(0, hookCalls);
    }

    [Fact]
    public void CheckpointEntryNeverFallsBackToAnotherCurrency()
    {
        var runtime = new FakeRuntime();
        var runner = CreateRunner(1, runtime, new FakeClock());
        var hookCalls = 0;
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1), false, Poetics,
            _ => hookCalls++, _ => hookCalls++));

        Drive(runner);

        Assert.False(runner.Status.Succeeded);
        Assert.False(runner.HasPurchaseSubmission);
        Assert.Equal(0, runtime.SubmitCount);
        Assert.Equal(0, hookCalls);
    }

    [Fact]
    public void OverallTimeoutStopsFutureCallbacks()
    {
        var clock = new FakeClock();
        var runtime = new FakeRuntime();
        var runner = CreateRunner(1, runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));

        clock.Advance(TimeSpan.FromMinutes(5.1));
        runner.Update();

        Assert.Equal(ShopPurchaseFailureCodes.Timeout, runner.Status.FailureCode);
        Assert.Equal(0, runtime.SubmitCount);
        Assert.Equal(0, runtime.StopNavigationCount);
        Assert.Equal(0, runtime.CloseUiCount);
    }

    [Theory]
    [InlineData(1006005u, 128u)]
    [InlineData(1006004u, 133u)]
    [InlineData(1006006u, 131u)]
    public void SalvagerLevel90CompletesBothMenuStepsAndOpensTheExchangeOnceBeforePurchase(uint npcId, uint territory)
    {
        var runtime = new FakeRuntime
        {
            CurrentTerritoryId = territory,
            MenuStepsRemaining = 2,
            ApplyItemDelta = true,
            ApplyCurrencyDelta = true,
        };
        runtime.SelectionMenuNpcIds.Add(npcId);
        var cost = new ShopCurrencyCost(ShopCurrencyKind.Item, 12995, "Silver Chocobo Feather", 5);
        runtime.SetCurrency(cost.Identity, 10);
        var clock = new FakeClock();
        var offer = Offer(1770756, npcId, 1, territory,
        [
            new(ShopMenuPathStepKind.ENpcData, 7, 3276842),
            new(ShopMenuPathStepKind.TopicSelectShop, 6, 1770756),
        ]) with { Currencies = [cost] };
        var runner = new ShopPurchaseRunner(new FakeCatalog(Resolution(1, [offer])), runtime, clock);
        Assert.True(runner.Start(new ShopPurchaseRequest(100, 1)));

        for (var tick = 0; tick < 10 && runtime.MenuSelectCount < 2; tick++)
        {
            runner.Update();
            clock.Advance(TimeSpan.FromSeconds(2));
        }
        Assert.Equal(2, runtime.MenuSelectCount);
        runner.Update();
        Assert.Equal(0, runtime.SubmitCount);
        Assert.DoesNotContain("open-salvager-exchange", runtime.Events);

        runtime.SalvagerExchangeCanOpen = true;
        Drive(runner);

        Assert.True(runner.Status.Succeeded);
        Assert.Equal(1, runtime.ItemCount);
        Assert.Equal(5, runtime.GetAvailableCurrency(cost));
        Assert.Equal(
            ["select-menu:7", "select-menu:6", "open-salvager-exchange", $"submit:{npcId}"],
            runtime.Events.Where(entry => entry.StartsWith("select-menu:", StringComparison.Ordinal)
                || entry == "open-salvager-exchange" || entry.StartsWith("submit:", StringComparison.Ordinal)));
    }

    private static ShopPurchaseRunner CreateRunner(int quantity, FakeRuntime runtime, FakeClock clock)
        => new(new FakeCatalog(Resolution(quantity, [Offer(10, 100, quantity)])), runtime, clock);

    private static readonly ShopCurrencyIdentity Poetics = new(ShopCurrencyKind.Tomestone, 28);

    private static ShopPurchaseRunner CreatePoeticsRunner(FakeRuntime runtime, FakeClock clock)
        => new(new FakeCatalog(Resolution(1,
        [
            Offer(10, 100, 1) with
            {
                Kind = ShopOfferKind.SpecialShopTomestone,
                Currencies = [new ShopCurrencyCost(ShopCurrencyKind.Tomestone, 28, "Poetics", 150)],
            },
        ])), runtime, clock);

    private static ShopUiValidationResult ValidateGil(
        uint activeShopId = 262_191,
        ShopRuntimeGilItem[]? items = null,
        int[]? visible = null)
    {
        items ??= [new ShopRuntimeGilItem(33_916, 280, false)];
        visible ??= [0];
        return RegularGilShopRuntimeValidator.Validate(
            activeShopId,
            items.Length,
            items,
            visible.Length,
            visible,
            262_191,
            33_916,
            280);
    }

    private static ShopCatalogResolution Resolution(int quantity, IReadOnlyList<ShopOffer> offers)
        => new(100, "Fixture Item", 999, false, quantity, offers, 0, 0, 0);

    private static ShopOffer Offer(uint shopId, uint npcId, int transactions, uint territoryId = 1,
        IReadOnlyList<ShopMenuPathStep>? menu = null)
        => new(
            ShopOfferKind.SpecialShopItem,
            shopId,
            $"Shop {shopId}",
            0,
            npcId,
            $"NPC {npcId}",
            territoryId,
            $"Fixture Territory {territoryId}",
            Vector3.Zero,
            menu ?? [new ShopMenuPathStep(ShopMenuPathStepKind.ENpcData, 0, shopId)],
            ShopNpcLinkKind.DirectShop,
            ShopNpcPlacementSource.Level,
            0,
            1,
            "Level",
            100,
            "Fixture Item",
            1,
            transactions,
            [new ShopCurrencyCost(ShopCurrencyKind.Item, 500, "Fixture Token", 1)],
            [],
            false,
            territoryId == 1
                ? []
                : [new ShopRouteCandidate(50 + territoryId, $"Aetheryte {territoryId}", Vector3.Zero, 10)]);

    private static void Drive(ShopPurchaseRunner runner, int maximumUpdates = 100)
    {
        for (var index = 0; index < maximumUpdates && runner.IsRunning; index++)
            runner.Update();
        Assert.False(runner.IsRunning);
    }

    private static void DriveUntil(ShopPurchaseRunner runner, Func<bool> predicate, int maximumUpdates = 100)
    {
        for (var index = 0; index < maximumUpdates && runner.IsRunning && !predicate(); index++)
            runner.Update();
        Assert.True(predicate());
    }

    private static void DriveWithTime(ShopPurchaseRunner runner, FakeClock clock, int maximumUpdates = 100)
    {
        for (var index = 0; index < maximumUpdates && runner.IsRunning; index++)
        {
            runner.Update();
            clock.Advance(TimeSpan.FromSeconds(2.1));
        }

        Assert.False(runner.IsRunning);
    }

    private sealed class FakeCatalog(ShopCatalogResolution resolution) : IShopCatalog
    {
        public ShopCatalogResolution Resolution { get; set; } = resolution;
        public ShopCatalogResolution Resolve(uint itemId, int quantity) => Resolution;
        public ShopCatalogResolution ResolveCompanyAction(uint actionId, int quantity, byte grandCompany) => Resolution;
    }

    private sealed class FakeClock : IShopPurchaseClock
    {
        public DateTime UtcNow { get; private set; } = new(2026, 7, 14, 12, 0, 0, DateTimeKind.Utc);
        public void Advance(TimeSpan value) => UtcNow += value;
    }

    private sealed class FakeRuntime : IShopPurchaseRuntime
    {
        public Action? OwnedCleanupUpdate { get; set; }
        public void UpdateOwnedShopCleanup() => OwnedCleanupUpdate?.Invoke();
        private readonly Dictionary<ShopCurrencyIdentity, long> currencies = new()
        {
            [new ShopCurrencyIdentity(ShopCurrencyKind.Item, 500)] = 10_000,
            [new ShopCurrencyIdentity(ShopCurrencyKind.Gil, 1)] = 10_000,
            [new ShopCurrencyIdentity(ShopCurrencyKind.Tomestone, 28)] = 10_000,
        };

        public bool IsLoggedIn { get; set; } = true;
        public ulong CharacterId { get; set; } = 1;
        public ulong FreeCompanyId { get; set; } = 1;
        public byte FreeCompanyGrandCompany => 2;
        public byte FreeCompanyRank => 8;
        public long CompanyActionCount { get; set; }
        public bool CompanyInventoryReady { get; set; } = true;
        public long GetCompanyActionCount(uint actionId) => CompanyInventoryReady ? CompanyActionCount : -1;
        public long GetCompanyActionCapacity() => 10 - CompanyActionCount;
        public int CompanyInventoryPreparationCount { get; private set; }
        public bool PrepareCompanyActionInventory()
        {
            CompanyInventoryPreparationCount++;
            return CompanyInventoryReady;
        }
        public bool CleanupBlocked { get; set; }
        public bool CloseUiAllowed { get; set; } = true;
        public int CloseUiAttempts { get; private set; }
        public DateTime LastShopListCleanupDeadlineUtc { get; private set; }
        public string? ShopListCleanupBlocker => CleanupBlocked || IsAnyShopVisible || IsSelectionMenuVisible
            ? "Synthetic shop cleanup is pending" : null;

        public void ContinueShopListCleanup(DateTime deadlineUtc, bool attemptClose)
        {
            LastShopListCleanupDeadlineUtc = deadlineUtc;
            if (attemptClose && (IsAnyShopVisible || IsSelectionMenuVisible))
                CloseOwnedShopUi();
        }
        public bool IsBetweenAreas { get; set; }
        public bool HasLocalPlayer { get; set; } = true;
        public bool IsPlayerAvailable { get; set; } = true;
        public uint CurrentTerritoryId { get; set; } = 1;
        public Vector3 PlayerPosition { get; set; } = Vector3.Zero;
        public bool HasVnavmesh { get; set; } = true;
        public bool HasLifestream { get; set; } = true;
        public bool HasUnexpectedConfirmation { get; set; }
        public bool IsSelectionMenuVisible { get; set; }
        public bool IsTalkVisible { get; set; }
        public string? VisibleBlockingAddon { get; set; }
        public bool IsAnyShopVisible => AnyShopVisible || ExpectedShopVisible;
        public bool AnyShopVisible { get; set; }
        public bool ExpectedShopVisible { get; set; }
        public ShopUiValidationResult Validation { get; set; } = ShopUiValidationResult.Valid(0);
        public bool ApplyItemDelta { get; set; }
        public bool ApplyCurrencyDelta { get; set; }
        public bool ShowConfirmationAfterSubmit { get; set; }
        public bool AcceptOwnedConfirmation { get; set; }
        public int UnreadableOwnedConfirmationChecks { get; set; }
        public int AcceptedConfirmationCount { get; private set; }
        public long ItemCount { get; set; }
        public long Capacity { get; set; } = 100_000;
        public bool BundleFits { get; set; } = true;
        public void SetCurrency(ShopCurrencyIdentity currency, long amount) => currencies[currency] = amount;
        private readonly Dictionary<uint, long> additionalItemCounts = [];
        public Dictionary<uint, long> ArmouryItemCounts { get; } = [];
        public HashSet<uint> ArmouryDestinations { get; } = [];
        public void SetItemCount(uint itemId, long quantity) => additionalItemCounts[itemId] = quantity;
        public int SubmitCount { get; private set; }
        public int TeleportCount { get; private set; }
        public int AethernetTransfers { get; private set; }
        public bool AethernetArrives { get; set; } = true;
        public int MoveCount { get; private set; }
        public bool ArriveOnMove { get; set; }
        public int StopNavigationCount { get; private set; }
        public bool? NavigationRunning { get; set; }
        public int CloseUiCount { get; private set; }
        public int MenuSelectCount { get; private set; }
        public int FloorResolveCount { get; private set; }
        public Vector3 FloorPosition { get; set; } = new(1, 0, 1);
        public List<int> SubmittedBatches { get; } = [];
        public List<int> SubmittedRuntimeRows { get; } = [];
        public List<uint> SubmittedNpcIds { get; } = [];
        public List<uint> TeleportedAetherytes { get; } = [];
        public List<int> StopCountsAtSubmit { get; } = [];
        public List<uint> InteractedNpcIds { get; } = [];
        public List<string> Events { get; } = [];
        public List<Vector3> MoveDestinations { get; } = [];
        public Dictionary<uint, float> NpcDistances { get; } = [];
        public HashSet<uint> NpcWithinInteractionReach { get; } = [];
        public Dictionary<uint, Vector3> NpcPositions { get; } = [];
        public HashSet<uint> MissingNpcIds { get; } = [];
        public Dictionary<uint, bool> InteractionResults { get; } = [];
        public Dictionary<uint, ShopUiValidationResult> NpcValidations { get; } = [];
        public HashSet<uint> SelectionMenuNpcIds { get; } = [];
        public Queue<bool> MoveResults { get; } = [];
        public Queue<bool> TeleportResults { get; } = [];
        public Queue<bool> TeleportArrivalResults { get; } = [];
        public Queue<bool> MenuSelectResults { get; } = [];
        public Queue<bool> FloorResults { get; } = [];
        public Queue<ShopNavigationStopResult> NavigationStopResults { get; } = [];

        public bool IsAetheryteUnlocked(uint aetheryteId) => true;
        public bool IsQuestComplete(uint questId) => true;
        public long GetItemCount(uint itemId)
            => itemId == 100 ? ItemCount : additionalItemCounts.GetValueOrDefault(itemId);
        public long GetPurchaseOutputCount(uint itemId)
            => GetItemCount(itemId) + ArmouryItemCounts.GetValueOrDefault(itemId);
        public long GetAvailableCurrency(ShopCurrencyCost currency)
            => currencies.TryGetValue(currency.Identity, out var value) ? value : 0;
        public long GetInventoryCapacity(uint itemId, uint stackSize) => Capacity;
        public bool CanFitPurchaseOutputs(IReadOnlyList<ShopOfferOutput> outputs, int transactions) => BundleFits;
        public bool TryResolveFloor(Vector3 approximatePosition, out Vector3 floorPosition)
        {
            FloorResolveCount++;
            floorPosition = FloorPosition;
            return FloorResults.Count == 0 || FloorResults.Dequeue();
        }
        public bool TryTeleport(ResolvedShopRoute route)
        {
            TeleportCount++;
            TeleportedAetherytes.Add(route.AetheryteId);
            Events.Add($"teleport:{route.AetheryteId}");
            var accepted = TeleportResults.Count == 0 || TeleportResults.Dequeue();
            if (accepted && (TeleportArrivalResults.Count == 0 || TeleportArrivalResults.Dequeue()))
                CurrentTerritoryId = route.TransferTerritoryId != 0 ? route.TransferTerritoryId : route.TerritoryId;
            return accepted;
        }

        public bool TryAethernetTransfer(ResolvedShopRoute route)
        {
            AethernetTransfers++;
            if (AethernetArrives) CurrentTerritoryId = route.TerritoryId;
            return true;
        }

        public bool TryMove(Vector3 destination, string label)
        {
            MoveCount++;
            MoveDestinations.Add(destination);
            Events.Add($"move:{label}");
            var accepted = MoveResults.Count == 0 || MoveResults.Dequeue();
            if (accepted && ArriveOnMove) PlayerPosition = destination;
            return accepted;
        }
        public ShopNavigationStopResult TryStopNavigation()
        {
            StopNavigationCount++;
            Events.Add("stop-navigation");
            return NavigationStopResults.Count == 0
                ? ShopNavigationStopResult.Stopped
                : NavigationStopResults.Dequeue();
        }

        public bool TryGetNavigationRunning(out bool running)
        {
            running = NavigationRunning.GetValueOrDefault();
            return NavigationRunning.HasValue;
        }

        public bool ReadyToInteract { get; set; } = true;
        public bool PrepareInteraction() => ReadyToInteract;

        public bool TryGetNpc(uint npcId, out ShopRuntimeNpc npc)
        {
            if (MissingNpcIds.Contains(npcId))
            {
                npc = default;
                return false;
            }
            var distance = NpcDistances.TryGetValue(npcId, out var configured) ? configured : 0;
            var position = NpcPositions.TryGetValue(npcId, out var configuredPosition)
                ? configuredPosition
                : Vector3.Zero;
            npc = new ShopRuntimeNpc(position, distance, NpcWithinInteractionReach.Contains(npcId));
            return true;
        }

        public bool TryInteractNpc(uint npcId)
        {
            InteractedNpcIds.Add(npcId);
            Events.Add($"interact:{npcId}");
            var accepted = !InteractionResults.TryGetValue(npcId, out var configured) || configured;
            if (!accepted)
                return false;
            if (SelectionMenuNpcIds.Contains(npcId))
                IsSelectionMenuVisible = true;
            else
                ExpectedShopVisible = true;
            return true;
        }

        public bool IsExpectedShopVisible(ShopOfferKind kind) => ExpectedShopVisible;
        public bool OwnedFeatherExchangeVisible { get; set; }
        public bool IsOwnedFeatherExchangeVisible(EvaluatedShopOffer offer) => ExpectedShopVisible && OwnedFeatherExchangeVisible;
        public int MenuStepsRemaining { get; set; } = 1;
        public bool SalvagerExchangeCanOpen { get; set; }

        public bool TrySelectMenu(int index)
        {
            MenuSelectCount++;
            Events.Add($"select-menu:{index}");
            var accepted = MenuSelectResults.Count == 0 || MenuSelectResults.Dequeue();
            if (accepted && --MenuStepsRemaining <= 0)
            {
                IsSelectionMenuVisible = false;
                ExpectedShopVisible = true;
            }
            return accepted;
        }

        public bool TryOpenSalvagerExchange(ShopOffer offer)
        {
            if (!SalvagerExchangeCanOpen)
                return false;
            Events.Add("open-salvager-exchange");
            return true;
        }

        public ShopUiValidationResult ValidateShopUi(EvaluatedShopOffer offer)
            => NpcValidations.TryGetValue(offer.Offer.NpcId, out var validation) ? validation : Validation;

        public bool SubmitPurchase(EvaluatedShopOffer offer, int runtimeRow, int transactionCount)
        {
            SubmitCount++;
            SubmittedNpcIds.Add(offer.Offer.NpcId);
            SubmittedRuntimeRows.Add(runtimeRow);
            SubmittedBatches.Add(transactionCount);
            StopCountsAtSubmit.Add(StopNavigationCount);
            Events.Add($"submit:{offer.Offer.NpcId}");
            if (ApplyItemDelta)
            {
                foreach (var output in offer.Offer.AllOutputs)
                {
                    var delta = (long)output.Count * transactionCount;
                    if (offer.Offer.Kind == ShopOfferKind.CompanyActionShop)
                        CompanyActionCount += delta;
                    else if (ArmouryDestinations.Contains(output.ItemId))
                        ArmouryItemCounts[output.ItemId] = ArmouryItemCounts.GetValueOrDefault(output.ItemId) + delta;
                    else if (output.ItemId == 100)
                        ItemCount += delta;
                    else
                        additionalItemCounts[output.ItemId] = additionalItemCounts.GetValueOrDefault(output.ItemId) + delta;
                }
            }
            if (ApplyCurrencyDelta)
            {
                foreach (var currency in offer.Offer.Currencies)
                    currencies[currency.Identity] -= (long)currency.AmountPerTransaction * transactionCount;
            }

            if (ShowConfirmationAfterSubmit)
                HasUnexpectedConfirmation = true;
            return true;
        }

        public bool IsOwnedConfirmationPending(EvaluatedShopOffer offer, int transactionCount)
        {
            if (!HasUnexpectedConfirmation || UnreadableOwnedConfirmationChecks <= 0)
                return false;
            UnreadableOwnedConfirmationChecks--;
            return true;
        }

        public bool TryAcceptOwnedConfirmation(EvaluatedShopOffer offer, int transactionCount)
        {
            if (!AcceptOwnedConfirmation || !HasUnexpectedConfirmation)
                return false;
            HasUnexpectedConfirmation = false;
            AcceptedConfirmationCount++;
            return true;
        }

        public void CloseOwnedShopUi()
        {
            CloseUiAttempts++;
            if (!CloseUiAllowed)
                return;
            CloseUiCount++;
            ExpectedShopVisible = false;
            IsSelectionMenuVisible = false;
            Events.Add("close-ui");
        }

        public void AdjustCurrency(ShopCurrencyIdentity identity, long delta)
            => currencies[identity] = currencies.GetValueOrDefault(identity) + delta;
    }
}
