using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Dalamud.Game;
using Dalamud.Memory;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.Command;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using Lumina.Text.ReadOnly;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace ADS.Services;

public static class GameInteractionHelper
{
    internal const uint AetheryteTicketItemId = 7569;

    public enum SelectYesNoClickMethod
    {
        ButtonEvent,
        FireCallbackInt,
        LegacyCallback,
    }

    private static readonly object SheetLookupLock = new();
    private static readonly Dictionary<uint, string> TerritoryNameCache = new();

    public static unsafe bool IsAddonVisible(string addonName)
    {
        try
        {
            var addon = RaptureAtkUnitManager.Instance()->GetAddonByName(addonName);
            return addon != null && addon->IsVisible;
        }
        catch
        {
            return false;
        }
    }

    public static void FireAddonCallback(string addonName, bool updateState, params object[] args)
        => TryFireAddonCallback(addonName, updateState, args);

    public static unsafe bool TryFireAddonCallback(string addonName, bool updateState, params object[] args)
        => TryFireAddonCallback(addonName, updateState, requireVisible: true, args);

    internal static unsafe bool TryFireHiddenAddonCallback(string addonName, bool updateState, params object[] args)
        => TryFireAddonCallback(addonName, updateState, requireVisible: false, args);

    private static unsafe bool TryFireAddonCallback(string addonName, bool updateState, bool requireVisible, params object[] args)
    {
        try
        {
            var addon = RaptureAtkUnitManager.Instance()->GetAddonByName(addonName);
            if (addon == null || (requireVisible && !addon->IsVisible))
                return false;

            var atkValues = new AtkValue[args.Length];
            for (var i = 0; i < args.Length; i++)
            {
                atkValues[i] = args[i] switch
                {
                    int intVal => new AtkValue { Type = AtkValueType.Int, Int = intVal },
                    uint uintVal => new AtkValue { Type = AtkValueType.UInt, UInt = uintVal },
                    bool boolVal => new AtkValue { Type = AtkValueType.Bool, Byte = (byte)(boolVal ? 1 : 0) },
                    _ => new AtkValue { Type = AtkValueType.Int, Int = Convert.ToInt32(args[i], CultureInfo.InvariantCulture) },
                };
            }

            fixed (AtkValue* ptr = atkValues)
            {
                addon->FireCallback((uint)atkValues.Length, ptr, updateState);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public static unsafe bool ClickYesIfVisible(IPluginLog? log = null)
        => TrySelectYesNo(true, Plugin.GameGui, log);

    public static unsafe bool TryGetSelectYesNoPromptText(IGameGui gameGui, out string promptText)
        => TryGetSelectYesNoPromptText(gameGui, out promptText, preserveVisibleSpacing: false);

    private static unsafe bool TryGetSelectYesNoPromptText(IGameGui gameGui, out string promptText, bool preserveVisibleSpacing)
    {
        promptText = string.Empty;
        try
        {
            nint addonPtr = gameGui.GetAddonByName("SelectYesno", 1);
            if (addonPtr == nint.Zero)
                return false;

            return TryGetSelectYesNoPromptText((AddonSelectYesno*)addonPtr, out promptText, preserveVisibleSpacing);
        }
        catch
        {
            promptText = string.Empty;
            return false;
        }
    }

    internal static unsafe bool TryGetSelectYesNoPromptText(AddonSelectYesno* addon, out string promptText,
        bool preserveVisibleSpacing = false)
    {
        promptText = string.Empty;
        if (addon == null || !addon->AtkUnitBase.IsVisible)
            return false;
        var promptNode = addon->PromptText;
        if (promptNode == null || !promptNode->NodeText.StringPtr.HasValue)
            return false;
        // The return matcher preserves French <nbsp> spacing just like the evaluator.
        promptText = preserveVisibleSpacing
            ? new ReadOnlySeString(promptNode->NodeText.AsSpan().ToArray()).ToString()
            : MemoryHelper.ReadSeStringNullTerminated(new IntPtr(promptNode->NodeText.StringPtr)).TextValue?.Trim() ?? string.Empty;
        return !string.IsNullOrWhiteSpace(promptText);
    }

    internal static bool IsAetheryteTicketPrompt(string prompt, uint ticketCount, ClientLanguage language,
        ISeStringEvaluator evaluator)
    {
        const uint ticketPromptRow = 102686;
        try
        {
            var expected = NormalizeAddonPrompt(
                evaluator.EvaluateFromAddon(ticketPromptRow, [AetheryteTicketItemId, ticketCount], language).ToString());
            return expected.Length > 0 && expected == NormalizeAddonPrompt(prompt);
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static bool TryAcceptReturnToEntrance(IPluginLog? log)
        => IsReturnToEntrancePromptVisible() && ClickYesIfVisible(log);

    internal static unsafe bool TryOpenReturnToEntrance(IPluginLog? log)
    {
        try
        {
            var state = UIState.Instance();
            nint addonAddress = Plugin.GameGui.GetAddonByName("SelectYesno", 1);
            var confirmation = (AddonSelectYesno*)addonAddress;
            if (state == null || state->Revive.State != ReviveState.Revivable ||
                (confirmation != null && confirmation->AtkUnitBase.IsVisible))
                return false;

            var agent = AgentRevive.Instance();
            if (agent == null || agent->IsAddonShown())
                return false;

            agent->ShowAddon();
            return true;
        }
        catch (Exception ex)
        {
            log?.Warning(ex, "[ADS] Failed to open the completed-duty Return dialog.");
            return false;
        }
    }

    internal static bool IsReturnToEntrancePromptVisible()
        => TryGetSelectYesNoPromptText(Plugin.GameGui, out var prompt, preserveVisibleSpacing: true)
           && IsReturnToEntrancePrompt(prompt, Plugin.ClientState.ClientLanguage,
               row => Plugin.DataManager.GetExcelSheet<Addon>(Plugin.ClientState.ClientLanguage).GetRow(row).Text.ToMacroString(),
               Plugin.SeStringEvaluator);

    internal static bool IsReturnToEntrancePrompt(string prompt, ClientLanguage language,
        Func<uint, string?> getMacro, ISeStringEvaluator evaluator)
    {
        // Same evaluated Addon rows, destination binding, and normalization as MOGTOME GamePrompt.Return.
        foreach (var row in new uint[] { 118, 119, 194, 197 })
        {
            try
            {
                var macro = getMacro(row);
                const string binding = "<string(gstr56)>";
                if (macro == null || !macro.Contains(binding, StringComparison.Ordinal)
                    || HasUnresolvedReturnPayload(macro.Replace(binding, string.Empty, StringComparison.Ordinal)))
                    continue;

                var destination = evaluator.EvaluateMacroString(binding, language: language);
                if (HasUnresolvedReturnPayload(destination.ToMacroString()) || string.IsNullOrWhiteSpace(destination.ToString()))
                    continue;

                var evaluated = evaluator.EvaluateFromAddon(row, language: language);
                if (HasUnresolvedReturnPayload(evaluated.ToMacroString()))
                    continue;

                var expected = NormalizeAddonPrompt(evaluated.ToString());
                if (expected.Contains(NormalizeAddonPrompt(destination.ToString()), StringComparison.Ordinal)
                    && expected == NormalizeAddonPrompt(prompt))
                    return true;
            }
            catch (Exception)
            {
                // Missing game data or unresolved native parameters never authorize a Yes click.
            }
        }

        return false;
    }

    private static bool HasUnresolvedReturnPayload(string macro)
        => Regex.IsMatch(Regex.Replace(macro,
            @"<(?:-|br|nbsp|shy|colortype\(\d+\)|edgecolortype\(\d+\)|color\([^)]*\)|edgecolor\([^)]*\))>", string.Empty), "<[^>]+>");

    internal static string NormalizeAddonPrompt(string value)
    {
        var result = new StringBuilder();
        var space = false;
        foreach (var c in value.Normalize(NormalizationForm.FormC))
        {
            if (c is '\u00ad' or '\u200b' or '\ufeff') continue;
            if (char.IsWhiteSpace(c)) { space = result.Length > 0; continue; }
            if (space) result.Append(' ');
            result.Append(c);
            space = false;
        }
        return result.ToString();
    }

    public static unsafe bool TrySelectYesNo(bool yes, IGameGui gameGui, IPluginLog? log = null)
        => TrySelectYesNo(yes, gameGui, SelectYesNoClickMethod.ButtonEvent, log);

    public static unsafe bool TrySelectYesNo(bool yes, IGameGui gameGui, SelectYesNoClickMethod method, IPluginLog? log = null)
    {
        try
        {
            nint addonPtr = gameGui.GetAddonByName("SelectYesno", 1);
            if (addonPtr == nint.Zero)
                return false;

            var addon = (AddonSelectYesno*)addonPtr;
            if (addon == null || !addon->AtkUnitBase.IsVisible)
                return false;

            var clicked = method switch
            {
                SelectYesNoClickMethod.ButtonEvent => TryClickSelectYesNoButton(addon, yes, log),
                SelectYesNoClickMethod.FireCallbackInt => TrySelectYesNoCallbackInt(addon, yes, log),
                SelectYesNoClickMethod.LegacyCallback => TrySelectYesNoLegacyCallback(&addon->AtkUnitBase, yes, log),
                _ => false,
            };

            if (clicked)
                log?.Information($"[ADS] Sent {(yes ? "Yes" : "No")} to SelectYesno via {DescribeSelectYesNoClickMethod(method)}.");

            return clicked;
        }
        catch (Exception ex)
        {
            log?.Warning(ex, $"[ADS] SelectYesno {DescribeSelectYesNoClickMethod(method)} failed for {(yes ? "Yes" : "No")}.");
            return false;
        }
    }

    public static string DescribeSelectYesNoClickMethod(SelectYesNoClickMethod method)
        => method switch
        {
            SelectYesNoClickMethod.ButtonEvent => "button event",
            SelectYesNoClickMethod.FireCallbackInt => "FireCallbackInt",
            SelectYesNoClickMethod.LegacyCallback => "legacy callback",
            _ => method.ToString(),
        };

    public static unsafe bool TryClickAddonNodeButton(
        string addonName,
        uint nodeId,
        IGameGui gameGui,
        IPluginLog? log = null)
    {
        try
        {
            nint addonPtr = gameGui.GetAddonByName(addonName, 1);
            if (addonPtr == nint.Zero)
                return false;

            var addon = (AtkUnitBase*)addonPtr;
            if (addon == null || !addon->IsVisible)
                return false;

            var node = addon->GetNodeById(nodeId);
            if (node == null || !node->IsVisible())
                return false;

            var atkEvent = node->AtkEventManager.Event;
            while (atkEvent != null && atkEvent->State.EventType != AtkEventType.ButtonClick)
                atkEvent = atkEvent->NextEvent;

            if (atkEvent == null)
            {
                atkEvent = node->AtkEventManager.Event;
                while (atkEvent != null
                       && atkEvent->State.EventType is not (AtkEventType.MouseClick or AtkEventType.MouseDown or AtkEventType.MouseUp))
                {
                    atkEvent = atkEvent->NextEvent;
                }
            }

            if (atkEvent == null)
                return false;

            return TryDispatchRegisteredClick(atkEvent);
        }
        catch (Exception ex)
        {
            log?.Warning(ex, $"[ADS] Failed to click {addonName} node {nodeId}.");
            return false;
        }
    }

    internal static unsafe bool TryDispatchRegisteredClick(AtkEvent* registeredEvent)
    {
        if (registeredEvent == null || registeredEvent->Listener == null ||
            registeredEvent->Listener->VirtualTable == null ||
            registeredEvent->Listener->VirtualTable->ReceiveEvent == null ||
            registeredEvent->Param > int.MaxValue ||
            registeredEvent->State.StateFlags.HasFlag(AtkEventStateFlags.IsGlobalEvent) ||
            registeredEvent->State.EventType is not (AtkEventType.ButtonClick or AtkEventType.MouseClick or
                AtkEventType.MouseDown or AtkEventType.MouseUp)) return false;

        // Preserve the registered receiver and supply initialized event data;
        // the currency-shop category handler dereferences its data argument.
        // Do not let the receiver modify the node's persistent event registration.
        var click = *registeredEvent;
        var data = new AtkEventData();
        click.Listener->ReceiveEvent(click.State.EventType, (int)click.Param, &click, &data);
        return true;
    }

    private static unsafe bool TryClickSelectYesNoButton(AddonSelectYesno* addon, bool yes, IPluginLog? log)
    {
        var button = yes ? addon->YesButton : addon->NoButton;
        if (button == null)
            return false;

        var ownerNode = button->AtkComponentBase.OwnerNode;
        if (ownerNode == null)
            return false;

        if (!button->IsEnabled)
        {
            log?.Warning($"[ADS] SelectYesno {(yes ? "Yes" : "No")} button is not enabled.");
            return false;
        }

        var eventNode = ownerNode->AtkResNode;
        var atkEvent = eventNode.AtkEventManager.Event;
        while (atkEvent != null && atkEvent->State.EventType != AtkEventType.ButtonClick)
            atkEvent = atkEvent->NextEvent;

        if (atkEvent == null)
            atkEvent = eventNode.AtkEventManager.Event;
        if (atkEvent == null)
            return false;

        addon->AtkUnitBase.ReceiveEvent(atkEvent->State.EventType, (int)atkEvent->Param, atkEvent);
        return true;
    }

    private static unsafe bool TrySelectYesNoCallbackInt(AddonSelectYesno* addon, bool yes, IPluginLog? log)
    {
        if (addon->AtkUnitBase.FireCallbackInt(yes ? 0 : 1))
            return true;

        log?.Warning($"[ADS] SelectYesno FireCallbackInt returned false for {(yes ? "Yes" : "No")}.");
        return false;
    }

    private static unsafe bool TrySelectYesNoLegacyCallback(AtkUnitBase* addon, bool yes, IPluginLog? log)
    {
        var callbackIndex = yes ? 0 : 1;
        var atkValues = stackalloc AtkValue[2];
        atkValues[0] = default;
        atkValues[1] = default;
        atkValues[0].Type = AtkValueType.Int;
        atkValues[0].Int = callbackIndex;
        atkValues[1].Type = AtkValueType.Int;
        atkValues[1].Int = 0;
        addon->FireCallback(2, atkValues);
        return true;
    }

    public static unsafe bool TryInteractWithObject(ITargetManager targetManager, IGameObject gameObject, IPluginLog? log = null)
    {
        try
        {
            targetManager.Target = gameObject;

            var targetSystem = TargetSystem.Instance();
            if (targetSystem == null)
                return false;

            var nativeObject = (GameObject*)gameObject.Address;
            if (nativeObject == null)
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

    public static unsafe bool TryUseGeneralAction(uint actionId, IPluginLog? log = null)
    {
        try
        {
            var actionManager = ActionManager.Instance();
            if (actionManager == null)
                return false;

            actionManager->UseAction(ActionType.GeneralAction, actionId);
            return true;
        }
        catch (Exception ex)
        {
            log?.Warning(ex, $"[ADS] Failed to use general action {actionId}.");
            return false;
        }
    }

    public static unsafe bool TryCloseAddon(string addonName, IPluginLog? log = null)
    {
        try
        {
            var addon = RaptureAtkUnitManager.Instance()->GetAddonByName(addonName);
            if (addon == null || !addon->IsVisible)
                return false;

            addon->Close(true);
            return true;
        }
        catch (Exception ex)
        {
            log?.Warning(ex, $"[ADS] Failed to close addon {addonName}.");
            return false;
        }
    }

    public static unsafe bool TrySendChatCommand(ICommandManager commandManager, string command, IPluginLog? log = null)
    {
        try
        {
            if (commandManager.ProcessCommand(command))
                return true;

            var uiModule = UIModule.Instance();
            if (uiModule == null)
                return false;

            var bytes = Encoding.UTF8.GetBytes(command);
            var utf8String = Utf8String.FromSequence(bytes);
            uiModule->ProcessChatBoxEntry(utf8String, nint.Zero);
            return true;
        }
        catch (Exception ex)
        {
            log?.Warning(ex, $"[ADS] Failed to send chat command: {command}");
            return false;
        }
    }

    public static string GetTerritoryName(IDataManager dataManager, uint territoryId)
    {
        lock (SheetLookupLock)
        {
            if (TerritoryNameCache.TryGetValue(territoryId, out var cachedName))
                return cachedName;
        }

        var resolvedName = $"Territory {territoryId}";
        try
        {
            var sheet = dataManager.GetExcelSheet<TerritoryType>();
            if (sheet != null && sheet.TryGetRow(territoryId, out var territory))
            {
                var placeName = territory.PlaceName.Value.Name.ToString().Trim();
                if (!string.IsNullOrWhiteSpace(placeName))
                    resolvedName = placeName;
            }
        }
        catch
        {
            // Fall through to the generic territory label.
        }

        lock (SheetLookupLock)
            TerritoryNameCache[territoryId] = resolvedName;
        return resolvedName;
    }

    public static bool IsInnTerritory(IDataManager dataManager, ushort territoryId)
    {
        var sheet = dataManager.GetExcelSheet<TerritoryType>();
        return sheet != null && sheet.TryGetRow(territoryId, out var territory)
            && territory.TerritoryIntendedUse.RowId == 2;
    }
}
