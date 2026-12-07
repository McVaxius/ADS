using ADS.Models;
using ADS.Services;

namespace ADS.Tests;

public sealed class DutyMaturityManifestTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    public void AllVariantCriterionRowsUseFourManCapacityDespiteSheetPartyComposition(int sheetPartySize)
    {
        Assert.Equal(4, DutyCatalogService.ResolvePartySize(30, sheetPartySize));
        Assert.Equal(DutyCategory.FourMan,
            DutyCatalogService.ClassifyDutyCategory(1069, 30, 3, sheetPartySize, "V&C Dungeon"));
        Assert.Equal(sheetPartySize, DutyCatalogService.ResolvePartySize(2, sheetPartySize));
    }

    [Theory]
    [InlineData(3u, "行会令", 4, DutyCategory.GuildHest)]
    [InlineData(9u, "寻宝", 8, DutyCategory.TreasureDungeon)]
    [InlineData(21u, "深层迷宫", 4, DutyCategory.DeepDungeon)]
    [InlineData(37u, "诛灭战", 0, DutyCategory.AllianceRaid)]
    [InlineData(5u, "大型任务", 2, DutyCategory.Other)]
    public void DutyCategoriesUseSheetIdsWhenLabelsAreChinese(uint type, string label, int partySize, DutyCategory expected)
        => Assert.Equal(expected, DutyCatalogService.ClassifyDutyCategory(0, type, 0, partySize, label));

    [Fact]
    public void ChangedDropdownsAndNoteRoundTripThroughManifest()
    {
        var source = CreateDuty();
        source.ClearanceStatus = DutyClearanceStatus.OnePlayerUnsyncCleared;
        source.SupportLevel = DutySupportLevel.ActiveSupported;
        source.IsPlannedTest = true;
        source.IsMainScenario = true;
        source.SupportNote = "tried it, last map bit tricky, do later";

        var manifest = DutyCatalogService.BuildMaturityManifest([source]);

        var row = Assert.Single(manifest.Duties);
        Assert.Equal(source.ContentFinderConditionId, row.ContentFinderConditionId);
        Assert.Equal(source.TerritoryTypeId, row.TerritoryTypeId);
        Assert.Equal(source.EnglishName, row.DutyEnglishName);
        Assert.Equal(source.ClearanceStatus, row.ClearanceStatus);
        Assert.Equal(source.SupportLevel, row.SupportLevel);
        Assert.True(row.IsPlannedTest);
        Assert.True(row.IsMainScenario);
        Assert.Equal(source.SupportNote, row.SupportNote);

        var target = CreateDuty();
        var applied = DutyCatalogService.ApplyMaturityManifest([target], manifest);

        Assert.Equal(1, applied);
        Assert.Equal(source.ClearanceStatus, target.ClearanceStatus);
        Assert.Equal(source.SupportLevel, target.SupportLevel);
        Assert.True(target.IsPlannedTest);
        Assert.True(target.IsMainScenario);
        Assert.Equal(source.SupportNote, target.SupportNote);
    }

    [Fact]
    public void DefaultResetRowIsRemovedFromOverrides()
    {
        var source = CreateDuty();
        source.ClearanceStatus = DutyClearanceStatus.NotCleared;
        source.SupportLevel = DutySupportLevel.PassiveOnly;
        source.IsPlannedTest = false;
        source.IsMainScenario = false;
        source.SupportNote = DutyCatalogService.DefaultSupportNote;

        var manifest = DutyCatalogService.BuildMaturityManifest([source]);

        Assert.Empty(manifest.Duties);
    }

    [Fact]
    public void MainScenarioOnlyRowIsSavedAndApplied()
    {
        var source = CreateDuty();
        source.IsMainScenario = true;

        var manifest = DutyCatalogService.BuildMaturityManifest([source]);

        var row = Assert.Single(manifest.Duties);
        Assert.True(row.IsMainScenario);

        var target = CreateDuty();
        var applied = DutyCatalogService.ApplyMaturityManifest([target], manifest);

        Assert.Equal(1, applied);
        Assert.True(target.IsMainScenario);
    }

    [Fact]
    public void MissingMainScenarioFlagDefaultsFalse()
    {
        var manifest = new DutyMaturityManifest
        {
            Duties =
            [
                new DutyMaturityRow
                {
                    ContentFinderConditionId = 101,
                    TerritoryTypeId = 202,
                    DutyEnglishName = "Test Duty",
                    SupportLevel = DutySupportLevel.ActiveSupported,
                },
            ],
        };

        var target = CreateDuty();
        var applied = DutyCatalogService.ApplyMaturityManifest([target], manifest);

        Assert.Equal(1, applied);
        Assert.False(target.IsMainScenario);
    }

    private static DutyCatalogEntry CreateDuty()
        => new()
        {
            ContentFinderConditionId = 101,
            TerritoryTypeId = 202,
            Name = "Test Duty",
            EnglishName = "Test Duty",
            ContentTypeName = "Dungeon",
            ExpansionName = "Test",
            SupportNote = DutyCatalogService.DefaultSupportNote,
            LevelRequired = 1,
            SortKey = 1,
            ExVersion = 1,
            ContentTypeRowId = 1,
            ContentMemberTypeRowId = 4,
            PartySize = 4,
            Category = DutyCategory.FourMan,
            SupportLevel = DutySupportLevel.PassiveOnly,
            ClearanceStatus = DutyClearanceStatus.NotCleared,
            IsPlannedTest = false,
            IsMainScenario = false,
        };
}
