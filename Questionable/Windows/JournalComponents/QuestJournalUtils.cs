using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using ECommons.LanguageHelpers;
using Questionable.Controller;
using Questionable.Functions;
using Questionable.Model;
using Questionable.Model.Questing;
using System.Collections.Generic;
namespace Questionable.Windows.JournalComponents;

internal sealed class QuestJournalUtils
(
    QuestController questController,
    QuestFunctions questFunctions,
    ICommandManager commandManager,
    Configuration configuration,
    IDalamudPluginInterface pluginInterface)
{
    private readonly ICommandManager _commandManager = commandManager;
    private readonly Configuration _configuration = configuration;
    private readonly IDalamudPluginInterface _pluginInterface = pluginInterface;
    private readonly QuestController _questController = questController;
    private readonly QuestFunctions _questFunctions = questFunctions;

    // IQuestInfo.QuestId 不可變；以物件參照當鍵（ElementId 的 Equals 只比型別與 Value，和 ToString 不一定一一對應）。
    private readonly FormattedTextCache<IQuestInfo> _questPopupIds =
        new(static q => $"##QuestPopup{q.QuestId}", 16384, ReferenceEqualityComparer.Instance);

    public void ShowContextMenu(IQuestInfo questInfo, Quest? quest, string label)
    {
        string popupId = _questPopupIds.Get(questInfo);
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
        {
            ImGui.OpenPopup(popupId);
        }

        using var popup = ImRaii.Popup(popupId);
        if (!popup)
        {
            return;
        }

        using (ImRaii.Disabled(quest == null))
        {
            if (ImGui.MenuItem("Add to Priority Quests".Loc()) && quest != null)
            {
                _questController.AddQuestPriority(quest.Id);
            }
        }

        using (ImRaii.Disabled(!_questFunctions.IsReadyToAcceptQuest(questInfo.QuestId)))
        {
            if (ImGui.MenuItem("Start as next quest".Loc()))
            {
                _questController.SetNextQuest(quest);
                _questController.Start(label);
            }

            if (ImGui.MenuItem("Set as next quest".Loc()))
            {
                _questController.SetNextQuest(quest);
            }
        }

        bool openInQuestMap = _commandManager.Commands.ContainsKey("/questinfo");
        using (ImRaii.Disabled(!(questInfo.QuestId is QuestId) || !openInQuestMap))
        {
            if (ImGui.MenuItem("View in Quest Map".Loc()))
            {
                _commandManager.ProcessCommand($"/questinfo {questInfo.QuestId}");
            }
        }

        if (ImGui.MenuItem("Add to Stop condition".Loc()))
        {
            _configuration.Stop.QuestsToStopAfter.Add(questInfo.QuestId);
            _pluginInterface.SavePluginConfig(_configuration);
        }
    }

    internal static void ShowFilterContextMenu(QuestJournalComponent journalUi)
    {
        if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Filter, "Filter".Loc()))
        {
            ImGui.OpenPopup("##QuestFilters");
        }

        using var popup = ImRaii.Popup("##QuestFilters");
        if (!popup)
        {
            return;
        }

        if (ImGui.Checkbox("Show only Available Quests".Loc(), ref journalUi.Filter.AvailableOnly) ||
            ImGui.Checkbox("Hide Quests Without Path".Loc(), ref journalUi.Filter.HideNoPaths) ||
            ImGui.Checkbox("Hide Completed Quests".Loc(), ref journalUi.Filter.HideCompleted))
        {
            journalUi.UpdateFilter();
        }
    }

    public void ShowQuestGroupContextMenu(string note, List<IQuestInfo> quests)
    {
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
        {
            ImGui.OpenPopup($"##QuestGroupPopup{note}");
        }

        using var popup = ImRaii.Popup($"##QuestGroupPopup{note}");
        if (!popup)
        {
            return;
        }

        if (ImGui.MenuItem("Add all to Priority Quests".Loc()))
        {
            foreach(IQuestInfo quest in quests)
            {
                _questController.AddQuestPriority(quest.QuestId);
            }
        }

        if (ImGui.MenuItem("Remove all from Priority Quests".Loc()))
        {
            foreach(IQuestInfo quest in quests)
            {
                _questController.RemoveQuestPriority(quest.QuestId);
            }
        }
    }
}
