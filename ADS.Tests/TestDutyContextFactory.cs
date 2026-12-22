using ADS.Models;

namespace ADS.Tests;

internal static class TestDutyContextFactory
{
    public static DutyContextSnapshot Create(
        DutyCategory? category = DutyCategory.FourMan,
        bool pluginEnabled = true,
        bool loggedIn = true,
        bool inDuty = true,
        bool betweenAreas = false,
        bool occupied = false,
        bool cutscene = false,
        uint territoryId = 777,
        uint cfcId = 888,
        string? alliance = null,
        bool inCombat = false,
        bool casting = false,
        bool occupied39 = false,
        bool watchingCutscene = false,
        bool watchingCutscene78 = false,
        uint contentTypeId = 1,
        bool hasNpcParty = false,
        uint mapId = 1,
        string dutyName = "Test Duty")
        => new()
        {
            PluginEnabled = pluginEnabled,
            IsLoggedIn = loggedIn,
            BoundByDuty = inDuty,
            BoundByDuty56 = false,
            BetweenAreas = betweenAreas,
            BetweenAreas51 = false,
            Jumping = false,
            Jumping61 = false,
            Occupied33 = false,
            OccupiedInQuestEvent = occupied,
            OccupiedInEvent = false,
            OccupiedInCutSceneEvent = cutscene,
            WatchingCutscene = watchingCutscene,
            WatchingCutscene78 = watchingCutscene78,
            InCombat = inCombat,
            HasNpcParty = hasNpcParty,
            Mounted = false,
            Casting = casting,
            Occupied39 = occupied39,
            TerritoryTypeId = territoryId,
            MapId = mapId,
            ContentFinderConditionId = cfcId,
            ContentTypeRowId = contentTypeId,
            Alliance = alliance,
            CurrentDuty = category is null ? null : CreateDuty(category.Value, territoryId, cfcId, dutyName),
        };

    private static DutyCatalogEntry CreateDuty(DutyCategory category, uint territoryId, uint cfcId, string dutyName)
        => new()
        {
            ContentFinderConditionId = cfcId,
            TerritoryTypeId = territoryId,
            Name = dutyName,
            EnglishName = dutyName,
            ContentTypeName = "Test",
            ExpansionName = "Test",
            SupportNote = string.Empty,
            LevelRequired = 1,
            SortKey = 1,
            ExVersion = 1,
            ContentTypeRowId = 1,
            ContentMemberTypeRowId = 1,
            PartySize = category == DutyCategory.Solo ? 1 : 4,
            Category = category,
            SupportLevel = DutySupportLevel.Unsupported,
            ClearanceStatus = DutyClearanceStatus.NotCleared,
            IsPlannedTest = false,
            IsMainScenario = false,
        };
}
