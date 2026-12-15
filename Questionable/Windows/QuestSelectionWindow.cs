using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using ECommons.ImGuiMethods;
using ECommons.LanguageHelpers;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using Questionable.Controller;
using Questionable.Controller.GameUi;
using Questionable.Data;
using Questionable.Functions;
using Questionable.Model;
using Questionable.Model.Questing;
using Questionable.Utils;
using Questionable.Windows.Common;
using Questionable.Windows.QuestComponents;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
namespace Questionable.Windows;

internal sealed class QuestSelectionWindow : LWindow
{
    private const string WindowId = "###QuestionableQuestSelection";
    private readonly IChatGui _chatGui;
    private readonly IClientState _clientState;
    private readonly IGameGuiAdapter _gameGui;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly QuestController _questController;
    private readonly QuestData _questData;
    private readonly QuestFunctions _questFunctions;
    private readonly QuestRegistry _questRegistry;
    private readonly QuestTooltipComponent _questTooltipComponent;
    private readonly TerritoryData _territoryData;
    private readonly UiUtils _uiUtils;
    private List<IQuestInfo> _offeredQuests = [];
    private bool _onlyAvailableQuests = true;

    private List<IQuestInfo> _quests = [];

    public QuestSelectionWindow(
        QuestData questData,
        IGameGuiAdapter gameGui,
        IChatGui chatGui,
        QuestFunctions questFunctions,
        QuestController questController,
        QuestRegistry questRegistry,
        IDalamudPluginInterface pluginInterface,
        TerritoryData territoryData,
        IClientState clientState,
        UiUtils uiUtils,
        QuestTooltipComponent questTooltipComponent)
        : base($"{"Quest Selection".Loc()}{WindowId}")
    {
        _questData = questData;
        _gameGui = gameGui;
        _chatGui = chatGui;
        _questFunctions = questFunctions;
        _questController = questController;
        _questRegistry = questRegistry;
        _pluginInterface = pluginInterface;
        _territoryData = territoryData;
        _clientState = clientState;
        _uiUtils = uiUtils;
        _questTooltipComponent = questTooltipComponent;

        SizeCondition = ImGuiCond.Once;
    }

    public override void PreDraw()
    {
        // 初始與最小尺寸跟字級走；Window 會再乘 GlobalScale，所以先除掉。
        Size = new Vector2(500, 200).Scale() / ImGuiHelpers.GlobalScale;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(500, 200).Scale() / ImGuiHelpers.GlobalScale
        };
        base.PreDraw();
    }

    public unsafe void OpenForTarget(IGameObject? gameObject)
    {
        if (gameObject != null)
        {
            uint targetId = GameFunctions.GetBaseID(gameObject);
            string targetName = gameObject.Name.ToString();
            WindowName = $"{"Quests starting with".Loc()} {targetName} [{targetId}]{WindowId}";

            _quests = _questData.GetAllByIssuerDataId(targetId);
            if (_gameGui.TryGetAddonByName("SelectIconString", out AddonSelectIconString* addonSelectIconString))
            {
                List<string?> answers = InteractionUiController.GetChoices(addonSelectIconString);
                List<IQuestInfo> matched = _quests
                    .Where(x => answers.Any(y => GameFunctions.GameStringEquals(x.GameName, y)))
                    .ToList();
                HashSet<IQuestInfo> kept = matched
                    .GroupBy(x => x.GameName)
                    .SelectMany(NarrowSameNameQuests)
                    .ToHashSet();
                _offeredQuests = matched.Where(kept.Contains).ToList();
            }
            else
            {
                _offeredQuests = [];
            }
        }
        else
        {
            _quests = [];
            _offeredQuests = [];
        }

        IsOpenAndUncollapsed = _quests.Count > 0;
    }

    // 同一 NPC 的同名任務（各職業版「冒險者入門」等）遊戲只列角色能接的那個；
    // 全部被濾掉時保留原組，不藏起遊戲確實列出的選項。
    private IEnumerable<IQuestInfo> NarrowSameNameQuests(IGrouping<string, IQuestInfo> group)
    {
        List<IQuestInfo> quests = group.ToList();
        if (quests.Count < 2)
            return quests;

        List<IQuestInfo> acceptable = quests
            .Where(x => _questFunctions.IsReadyToAcceptQuest(x.QuestId) || _questFunctions.IsQuestAccepted(x.QuestId))
            .ToList();
        return acceptable.Count > 0 ? acceptable : quests;
    }

    public unsafe void OpenForCurrentZone()
    {
        uint territoryId = _clientState.TerritoryType;
        string territoryName = _territoryData.GetNameAndId(territoryId);
        WindowName = $"{"Quests starting in".Loc()} {territoryName}{WindowId}";

        _quests = _questRegistry.AllQuests
            .Where(x => x.FindSequence(0)?.FindStep(0)?.TerritoryId == territoryId)
            .Select(x => _questData.GetQuestInfo(x.Id))
            .ToList();

        foreach(MarkerInfo unacceptedQuest in Map.Instance()->UnacceptedQuestMarkers)
        {
            QuestId questId = QuestId.FromRowId(unacceptedQuest.ObjectiveId);
            if (_quests.All(q => q.QuestId != questId))
            {
                _quests.Add(_questData.GetQuestInfo(questId));
            }
        }

        _offeredQuests = [];
        IsOpenAndUncollapsed = true;
    }

    public override void OnClose()
    {
        _quests = [];
        _offeredQuests = [];
    }

    public override void DrawContent()
    {
        if (_offeredQuests.Count != 0)
        {
            ImGui.Checkbox("Only show quests currently offered".Loc(), ref _onlyAvailableQuests);
        }

        using var table = ImRaii.Table("QuestSelection", 4, ImGuiTableFlags.Borders | ImGuiTableFlags.ScrollY);
        if (!table)
        {
            ImGui.Text("Not table".Loc());
            return;
        }

        float statusIconSize;
        using (IDisposable _ = _pluginInterface.UiBuilder.IconFontFixedWidthHandle.Push())
        {
            statusIconSize = ImGui.CalcTextSize(FontAwesomeIcon.Copy.ToIconString()).X;
        }

        ImGui.PushFont(UiBuilder.IconFont);
        float actionIconSize = ImGui.CalcTextSize(FontAwesomeIcon.Copy.ToIconString()).X +
                               ImGui.CalcTextSize(FontAwesomeIcon.Copy.ToIconString()).X +
                               ImGui.CalcTextSize(FontAwesomeIcon.Copy.ToIconString()).X +
                               6 * ImGui.GetStyle().FramePadding.X +
                               2 * ImGui.GetStyle().ItemSpacing.X;
        ImGui.PopFont();

        ImGui.TableSetupColumn("Id".Loc(), ImGuiTableColumnFlags.WidthFixed, 50f.Scale());
        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, statusIconSize);
        ImGui.TableSetupColumn("Name".Loc(), ImGuiTableColumnFlags.None, 200);
        ImGui.TableSetupColumn("Actions".Loc(), ImGuiTableColumnFlags.WidthFixed, actionIconSize);
        ImGui.TableHeadersRow();

        foreach(IQuestInfo quest in (_offeredQuests.Count != 0 && _onlyAvailableQuests) ? _offeredQuests : _quests)
        {
            ImGui.TableNextRow();

            string questId = quest.QuestId.ToString();
            bool isKnownQuest = _questRegistry.TryGetQuest(quest.QuestId, out Quest? knownQuest);

            if (ImGui.TableNextColumn())
            {
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted(questId);
            }

            if (ImGui.TableNextColumn())
            {
                ImGui.AlignTextToFramePadding();
                (Vector4 color, FontAwesomeIcon icon, string _) = _uiUtils.GetQuestStyle(quest.QuestId);
                using (IDisposable _ = _pluginInterface.UiBuilder.IconFontFixedWidthHandle.Push())
                {
                    if (isKnownQuest)
                    {
                        ImGui.TextColored(color, icon.ToIconString());
                    }
                    else
                    {
                        ImGui.TextColored(ImGuiColors.DalamudGrey, icon.ToIconString());
                    }
                }

                if (ImGui.IsItemHovered())
                {
                    _questTooltipComponent.Draw(quest);
                }
            }

            if (ImGui.TableNextColumn())
            {
                ImGui.AlignTextToFramePadding();

                if (knownQuest != null && knownQuest.Root.Disabled)
                {
                    using IDisposable _ = _pluginInterface.UiBuilder.IconFontFixedWidthHandle.Push();
                    ImGui.TextColored(ImGuiColors.DalamudOrange, FontAwesomeIcon.Ban.ToIconString());
                    ImGui.SameLine();
                }

                ImGui.TextUnformatted(quest.Name);
            }

            if (ImGui.TableNextColumn())
            {
                using var id = ImRaii.PushId(questId);

                bool copy = ImGuiComponents.IconButton(FontAwesomeIcon.Copy);
                if (ImGui.IsItemHovered())
                {
                    ImGui.SetTooltip("Copy as file name".Loc());
                }
                if (copy)
                {
                    CopyToClipboard(quest, true);
                }
                else if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
                {
                    CopyToClipboard(quest, false);
                }

                ImGui.SameLine();

                if (knownQuest != null &&
                    knownQuest.FindSequence(0)?.LastStep()?.InteractionType is EInteractionType.AcceptQuest &&
                    _questFunctions.IsReadyToAcceptQuest(quest.QuestId))
                {
                    ImGui.BeginDisabled(_questController.NextQuest != null || _questController.SimulatedQuest != null);

                    bool startNextQuest = ImGuiComponents.IconButton(FontAwesomeIcon.Play);
                    if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    {
                        DisabledAwareTooltip.SetTooltip("Start as next quest".Loc());
                    }
                    if (startNextQuest)
                    {
                        _questController.SetNextQuest(knownQuest);
                        _questController.Start("QuestSelectionWindow");
                    }

                    ImGui.SameLine();

                    bool setNextQuest = ImGuiComponents.IconButton(FontAwesomeIcon.AngleDoubleRight);
                    if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    {
                        DisabledAwareTooltip.SetTooltip("Set as next quest".Loc());
                    }
                    if (setNextQuest)
                    {
                        _questController.SetNextQuest(knownQuest);
                    }

                    ImGui.EndDisabled();
                }
            }
        }
    }

    private void CopyToClipboard(IQuestInfo quest, bool suffix)
    {
        string fileName = $"{quest.QuestId}_{quest.SimplifiedName}{(suffix ? ".json" : "")}";
        ImGui.SetClipboardText(fileName);
        _chatGui.Print($"Copied '{fileName}' to clipboard");
    }
}
