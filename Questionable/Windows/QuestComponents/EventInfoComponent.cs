using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility.Raii;
using ECommons.LanguageHelpers;
using Humanizer;
using Humanizer.Localisation;
using Questionable.Controller;
using Questionable.Data;
using Questionable.Functions;
using Questionable.Model;
using Questionable.Model.Questing;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Numerics;
namespace Questionable.Windows.QuestComponents;

internal sealed class EventInfoComponent
(
    QuestData questData,
    QuestRegistry questRegistry,
    QuestFunctions questFunctions,
    UiUtils uiUtils,
    QuestController questController,
    QuestTooltipComponent questTooltipComponent,
    Configuration configuration)
{
    private readonly Configuration _configuration = configuration;
    [SuppressMessage("ReSharper", "CollectionNeverUpdated.Local")]
    private readonly List<EventQuest> _eventQuests =
    [
        new("Limited Time Items".Loc(), [new UnlockLinkId(568)], DateTime.MaxValue),
        new("Valentione's Day 2026", [new QuestId(5325)], AtDailyReset(new(2026, 2, 16))) // January 15, 2026 at 6:59 a.m. (PST) 
    ];
    private readonly QuestController _questController = questController;

    private readonly QuestData _questData = questData;
    private readonly QuestFunctions _questFunctions = questFunctions;
    private readonly QuestRegistry _questRegistry = questRegistry;
    private readonly QuestTooltipComponent _questTooltipComponent = questTooltipComponent;
    private readonly UiUtils _uiUtils = uiUtils;

    // 只在繪製執行緒用：每次 DrawEventQuest 開頭清空重填，不跨幀保留內容。
    private readonly List<ElementId> _startableQuests = [];

    // 鍵是 _eventQuests 裡固定的 ElementId 物件，數量跟著活動清單、不會長大。
    private readonly FormattedTextCache<ElementId> _eventQuestPushIds =
        new(static id => $"##EventQuestSelection{id}", 64, ReferenceEqualityComparer.Instance);

    public bool ShouldDraw => _configuration.General.ShowIncompleteSeasonalEvents && AnyIncomplete();

    private bool AnyIncomplete()
    {
        foreach(EventQuest eventQuest in _eventQuests)
        {
            if (IsIncomplete(eventQuest))
            {
                return true;
            }
        }

        return false;
    }

    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    private static DateTime AtDailyReset(DateOnly date)
    {
        return new(date, new(14, 59), DateTimeKind.Utc);
    }

    public void Draw()
    {
        foreach(EventQuest eventQuest in _eventQuests)
        {
            if (IsIncomplete(eventQuest))
            {
                DrawEventQuest(eventQuest);
            }
        }
    }

    private void DrawEventQuest(EventQuest eventQuest)
    {
        if (eventQuest.EndsAtUtc != DateTime.MaxValue)
        {
            string time = (eventQuest.EndsAtUtc - DateTime.UtcNow).Humanize(
                1,
                CultureInfo.InvariantCulture,
                minUnit: TimeUnit.Minute,
                maxUnit: TimeUnit.Day);
            ImGui.Text($"{eventQuest.Name} ({time})");
        }
        else
        {
            ImGui.Text(eventQuest.Name);
        }

        // 照改前的求值時點先整份算完再畫：同一幀按下播放會改任務控制器狀態，後面的列不受影響。
        List<ElementId> startableQuests = _startableQuests;
        startableQuests.Clear();
        foreach(ElementId x in eventQuest.QuestIds)
        {
            if (_questRegistry.IsKnownQuest(x) &&
                _questFunctions.IsReadyToAcceptQuest(x) &&
                x != _questController.StartedQuest?.Quest.Id &&
                x != _questController.NextQuest?.Quest.Id)
            {
                startableQuests.Add(x);
            }
        }

        foreach(ElementId questId in eventQuest.QuestIds)
        {
            if (!_questData.TryGetQuestInfo(questId, out IQuestInfo? questInfo) ||
                _questFunctions.IsQuestComplete(questId))
            {
                continue;
            }

            using (ImRaii.PushId(_eventQuestPushIds.Get(questId)))
            {
                string questName = questInfo.Name;
                if (startableQuests.Contains(questId) &&
                    _questRegistry.TryGetQuest(questId, out Quest? quest))
                {
                    if (ImGuiComponents.IconButton(FontAwesomeIcon.Play))
                    {
                        _questController.SetNextQuest(quest);
                        _questController.Start("SeasonalEventSelection");
                    }

                    bool hovered = ImGui.IsItemHovered();

                    ImGui.SameLine();
                    ImGui.AlignTextToFramePadding();
                    ImGui.Text(questName);
                    hovered |= ImGui.IsItemHovered();

                    if (hovered)
                    {
                        _questTooltipComponent.Draw(quest.Info);
                    }
                }
                else
                {
                    ImGui.SetCursorPosX(ImGui.GetCursorPosX());

                    (Vector4 Color, FontAwesomeIcon Icon, string Status) style = _uiUtils.GetQuestStyle(questId);
                    if (_uiUtils.ChecklistItem(questName, style.Color, style.Icon, ImGui.GetStyle().FramePadding.X))
                    {
                        _questTooltipComponent.Draw(questInfo);
                    }
                }
            }
        }
    }

    private bool IsIncomplete(EventQuest eventQuest)
    {
        if (eventQuest.EndsAtUtc <= DateTime.UtcNow)
        {
            return false;
        }

        foreach(ElementId questId in eventQuest.QuestIds)
        {
            if (ShouldShowQuest(questId))
            {
                return true;
            }
        }

        return false;
    }

    public IEnumerable<ElementId> GetCurrentlyActiveEventQuests()
    {
        return _eventQuests
            .Where(x => x.EndsAtUtc >= DateTime.UtcNow)
            .SelectMany(x => x.QuestIds)
            .Where(ShouldShowQuest);
    }

    // 活動清單照國際服排程寫死；本客戶端表裡沒有的任務（台服可能還沒開放）一律不顯示。
    private bool ShouldShowQuest(ElementId elementId)
    {
        return _questData.TryGetQuestInfo(elementId, out _) &&
               !_questFunctions.IsQuestComplete(elementId) &&
               !_questFunctions.IsQuestUnobtainable(elementId);
    }

    private sealed record EventQuest(string Name, List<ElementId> QuestIds, DateTime EndsAtUtc);
}
