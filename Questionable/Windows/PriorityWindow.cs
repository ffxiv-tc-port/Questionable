using Dalamud.Bindings.ImGui;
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
using Questionable.Controller;
using Questionable.Functions;
using Questionable.Model;
using Questionable.Model.Questing;
using Questionable.Windows.Common;
using Questionable.Windows.QuestComponents;
using Questionable.Windows.Utils;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
namespace Questionable.Windows;

internal sealed class PriorityWindow : LWindow
{
    private const string ClipboardPrefix = "qst:priority:";
    private const string LegacyClipboardPrefix = "qst:v1:";
    private const char ClipboardSeparator = ';';

    /// <summary>列上「缺幾個前置任務」的重算間隔，見 <see cref="RefreshMissingPrerequisites"/>。</summary>
    private static readonly TimeSpan MissingPrerequisitesInterval = TimeSpan.FromSeconds(1);

    private readonly IChatGui _chatGui;
    private readonly IDalamudPluginInterface _pluginInterface;

    private readonly QuestController _questController;
    private readonly QuestFunctions _questFunctions;
    private readonly QuestRegistry _questRegistry;
    private readonly QuestSelector _questSelector;
    private readonly QuestTooltipComponent _questTooltipComponent;
    private readonly UiUtils _uiUtils;

    private readonly Dictionary<ElementId, List<Quest>> _missingPrerequisites = [];

    private ElementId? _draggedItem;
    private DateTime _missingPrerequisitesRefreshedAt = DateTime.MinValue;

    public PriorityWindow(QuestController questController, QuestFunctions questFunctions, QuestSelector questSelector,
        QuestTooltipComponent questTooltipComponent, UiUtils uiUtils, IChatGui chatGui, QuestRegistry questRegistry,
        IDalamudPluginInterface pluginInterface)
        : base("Quest Priority".Loc() + "###QuestionableQuestPriority")
    {
        _questController = questController;
        _questFunctions = questFunctions;
        _questSelector = questSelector;
        _questTooltipComponent = questTooltipComponent;
        _uiUtils = uiUtils;
        _chatGui = chatGui;
        _questRegistry = questRegistry;
        _pluginInterface = pluginInterface;

        _questSelector.SuggestionPredicate = quest =>
            !quest.Info.IsMainScenarioQuest &&
            !questFunctions.IsQuestUnobtainable(quest.Id) &&
            questController.ManualPriorityQuests.All(x => x.Id != quest.Id);
        _questSelector.DefaultPredicate = quest => questFunctions.IsQuestAccepted(quest.Id);
        _questSelector.QuestSelected = quest => _questController.ManualPriorityQuests.Add(quest);

        SizeCondition = ImGuiCond.Once;
    }

    public override void PreDraw()
    {
        // 初始與最小尺寸跟字級走；Window 會再乘 GlobalScale，所以先除掉。
        Size = new Vector2(400, 400).Scale() / ImGuiHelpers.GlobalScale;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(400, 30).Scale() / ImGuiHelpers.GlobalScale,
            MaximumSize = default
        };
        base.PreDraw();
    }

    public override void DrawContent()
    {
        if (ImGui.CollapsingHeader("Explanation".Loc()))
        {
            ImGui.TextWrapped(
                "Questionable will generally try to do:".Loc());
            ImGui.BulletText("Priority quests added below, in order".Loc());
            ImGui.BulletText("'Priority' quests: class quests, ARR primals, ARR raids".Loc());
            ImGui.BulletText(
                "Supported quests in your 'To-Do list'\n(quests from your Quest Journal that are always on-screen)".Loc());
            ImGui.BulletText("MSQ quest (if available, unless it is marked as 'ignored'\nin your Journal)".Loc());
            ImGui.TextWrapped(
                "If you don't have any active MSQ quest and there is no Priority Quest added here, it will always try to pick up the next quest in the MSQ first.".Loc());
        }
        ImGui.Separator();
        ImGui.Spacing();
        ImGui.Text("Quests to do first:".Loc());
        _questSelector.DrawSelection();
        DrawQuestList();

        List<ElementId> clipboardItems = ParseClipboardItems();
        ImGui.BeginDisabled(clipboardItems.Count == 0);
        if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Download, "Import from Clipboard".Loc()))
        {
            ImportFromClipboard(clipboardItems);
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.BeginDisabled(_questController.ManualPriorityQuests.Count == 0);
        if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Upload, "Export to Clipboard".Loc()))
        {
            ExportToClipboard();
        }
        if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Check, "Remove finished Quests".Loc()))
        {
            _questController.ManualPriorityQuests.RemoveAll(q => _questFunctions.IsQuestFinishedForPriorityRemoval(q.Id));
        }
        ImGui.SameLine();

        using (ImRaii.Disabled(!ImGui.IsKeyDown(ImGuiKey.ModCtrl)))
        {
            if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Trash, "Clear All".Loc()))
            {
                _questController.ClearQuestPriority();
            }
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            DisabledAwareTooltip.SetTooltip("Hold CTRL to enable this button.".Loc());
        }

        ImGui.EndDisabled();
    }

    private void DrawQuestList()
    {
        List<Quest> priorityQuests = _questController.ManualPriorityQuests;
        Quest? itemToRemove = null;
        Quest? itemToAdd = null;
        Quest? itemToAddPrerequisitesFor = null;
        int indexToAdd = 0;

        RefreshMissingPrerequisites(priorityQuests, false);

        float width = ImGui.GetContentRegionAvail().X;
        List<(Vector2 TopLeft, Vector2 BottomRight)> itemPositions = [];

        for(int i = 0; i < priorityQuests.Count; ++i)
        {
            Vector2 topLeft = ImGui.GetCursorScreenPos() +
                              new Vector2(0, -ImGui.GetStyle().ItemSpacing.Y / 2);
            Quest quest = priorityQuests[i];
            using (ImRaii.PushId($"Quest{quest.Id}"))
            {
                (Vector4 Color, FontAwesomeIcon Icon, string Status) style = _uiUtils.GetQuestStyle(quest.Id);
                bool hovered;
                using (IDisposable _ = _pluginInterface.UiBuilder.IconFontFixedWidthHandle.Push())
                {
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextColored(style.Color, style.Icon.ToIconString());
                    hovered = ImGui.IsItemHovered();
                }

                ImGui.SameLine();
                ImGui.AlignTextToFramePadding();
                ImGui.Text(quest.Info.Name);
                hovered |= ImGui.IsItemHovered();

                if (hovered)
                {
                    _questTooltipComponent.Draw(quest.Info);
                }

                if (priorityQuests.Count > 1)
                {
                    using (ImRaii.PushFont(UiBuilder.IconFont))
                    {
                        int _pad = 4;
#if DEBUG
                        _pad += 4;
#endif
                        ImGui.SameLine(ImGui.GetContentRegionAvail().X +
                                       ImGui.GetStyle().WindowPadding.X -
                                       ImGui.CalcTextSize(FontAwesomeIcon.ArrowsUpDown.ToIconString()).X -
                                       ImGui.CalcTextSize(FontAwesomeIcon.Times.ToIconString()).X -
#if DEBUG
                                       ImGui.CalcTextSize(FontAwesomeIcon.Edit.ToIconString()).X -
#endif
                                       ImGui.GetStyle().FramePadding.X * _pad -
                                       ImGui.GetStyle().ItemSpacing.X);
                    }

                    if (_draggedItem == quest.Id)
                    {
                        ImGuiComponents.IconButton("##Move", FontAwesomeIcon.ArrowsUpDown,
                            ImGui.ColorConvertU32ToFloat4(ImGui.GetColorU32(ImGuiCol.ButtonActive)));
                    }
                    else
                    {
                        ImGuiComponents.IconButton("##Move", FontAwesomeIcon.ArrowsUpDown);
                    }

                    if (_draggedItem == null && ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
                    {
                        _draggedItem = quest.Id;
                    }

                    ImGui.SameLine();
                }
                else
                {
                    using (ImRaii.PushFont(UiBuilder.IconFont))
                    {
                        int _pad = 2;
#if DEBUG
                        _pad += 4;
#endif
                        ImGui.SameLine(ImGui.GetContentRegionAvail().X +
                                       ImGui.GetStyle().WindowPadding.X -
                                       ImGui.CalcTextSize(FontAwesomeIcon.Times.ToIconString()).X -
#if DEBUG
                                       ImGui.CalcTextSize(FontAwesomeIcon.Edit.ToIconString()).X -
#endif
                                       ImGui.GetStyle().FramePadding.X * _pad);
                    }
                }

#if DEBUG
                if (ImGuiComponents.IconButton(FontAwesomeIcon.Edit))
                {
                    (bool success, string filename) = QuestRegistry.OpenEditor(_questRegistry.AssemblyLocation, $"{quest.Info.QuestId}_{quest.Info.SimplifiedName}.json");
                }
                ImGui.SameLine();
#endif

                if (ImGuiComponents.IconButton($"##Remove{i}", FontAwesomeIcon.Times))
                {
                    itemToRemove = quest;
                }

                if (_missingPrerequisites.TryGetValue(quest.Id, out List<Quest>? missing) && missing.Count > 0)
                {
                    string count = missing.Count >= QuestController.MaxPrerequisitesPerAdd
                        ? $"{missing.Count}+"
                        : $"{missing.Count}";
                    ImGui.TextColored(ImGuiColors.DalamudYellow, $"{"Missing prerequisite quests".Loc()}: {count}");
                    ImGui.SameLine();
                    if (ImGui.SmallButton("Add Prerequisites".Loc()))
                    {
                        itemToAddPrerequisitesFor = quest;
                    }
                }
            }

            Vector2 bottomRight = new(topLeft.X + width,
                ImGui.GetCursorScreenPos().Y - ImGui.GetStyle().ItemSpacing.Y + 2);
            itemPositions.Add((topLeft, bottomRight));
        }

        if (!ImGui.IsMouseDragging(ImGuiMouseButton.Left))
        {
            _draggedItem = null;
        }
        else if (_draggedItem != null)
        {
            Quest draggedItem = priorityQuests.Single(x => x.Id == _draggedItem);
            int oldIndex = priorityQuests.IndexOf(draggedItem);

            (Vector2 topLeft, Vector2 bottomRight) = itemPositions[oldIndex];
            ImGui.GetWindowDrawList().AddRect(topLeft, bottomRight, ImGui.GetColorU32(ImGuiColors.DalamudGrey), 3f,
                ImDrawFlags.RoundCornersAll);

            int newIndex = itemPositions.FindIndex(x => ImGui.IsMouseHoveringRect(x.TopLeft, x.BottomRight, true));
            if (newIndex >= 0 && oldIndex != newIndex)
            {
                itemToAdd = priorityQuests.Single(x => x.Id == _draggedItem);
                indexToAdd = newIndex;
            }
        }

        // 清單的增刪一律等整個迴圈跑完才動：迴圈本身是用索引走這個清單，
        // 而且 itemPositions 的每一項要對得上同一輪的列。
        if (itemToRemove != null)
        {
            priorityQuests.Remove(itemToRemove);
        }

        if (itemToAdd != null)
        {
            priorityQuests.Remove(itemToAdd);
            priorityQuests.Insert(indexToAdd, itemToAdd);
        }

        if (itemToAddPrerequisitesFor != null)
        {
            int added = _questController.AddMissingPrerequisites(itemToAddPrerequisitesFor);
            _chatGui.Print($"{"Added prerequisite quests to the priority list".Loc()}: {added}",
                CommandHandler.MessageTag, CommandHandler.TagColor);
        }

        if (itemToRemove != null || itemToAddPrerequisitesFor != null)
        {
            RefreshMissingPrerequisites(priorityQuests, true);
        }
    }

    /// <summary>
    /// 重算每一列「還缺幾個前置任務」。這只是列上的提示數字，而每次重算都要走訪整條前置鏈，
    /// 所以節流成每秒一次；清單在這個視窗裡被改動時強制重算。
    /// ⚠️ 數字最多可能慢一秒（例如剛從別處匯入），但按鈕按下去時是當場重算的，動作永遠是對的。
    /// 只在繪製執行緒上讀寫，不需要鎖。
    /// </summary>
    private void RefreshMissingPrerequisites(List<Quest> priorityQuests, bool force)
    {
        if (!force && DateTime.Now < _missingPrerequisitesRefreshedAt + MissingPrerequisitesInterval)
        {
            return;
        }

        _missingPrerequisites.Clear();
        foreach(Quest quest in priorityQuests)
        {
            _missingPrerequisites[quest.Id] = _questController.GetMissingPrerequisiteQuests(quest);
        }

        _missingPrerequisitesRefreshedAt = DateTime.Now;
    }

    private static List<ElementId> ParseClipboardItems()
    {
        string clipboardText = ImGui.GetClipboardText().Trim();
        return DecodeQuestPriority(clipboardText);
    }

    public static List<ElementId> DecodeQuestPriority(string clipboardText)
    {
        List<ElementId> clipboardItems = [];
        try
        {
            if (!string.IsNullOrEmpty(clipboardText))
            {
                string? prefixToRemove = null;

                if (clipboardText.StartsWith(ClipboardPrefix, StringComparison.InvariantCulture))
                {
                    prefixToRemove = ClipboardPrefix;
                }
                else if (clipboardText.StartsWith(LegacyClipboardPrefix, StringComparison.InvariantCulture))
                {
                    prefixToRemove = LegacyClipboardPrefix;
                }

                if (prefixToRemove != null)
                {
                    clipboardText = clipboardText.Substring(prefixToRemove.Length);
                    string text = Encoding.UTF8.GetString(Convert.FromBase64String(clipboardText));
                    foreach(string part in text.Split(ClipboardSeparator))
                    {
                        ElementId elementId = ElementId.FromString(part);
                        clipboardItems.Add(elementId);
                    }
                }
            }
        }
        catch(Exception)
        {
            clipboardItems.Clear();
        }

        return clipboardItems;
    }

    public string EncodeQuestPriority()
    {
        return ClipboardPrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(
            string.Join(ClipboardSeparator, _questController.ManualPriorityQuests.Select(x => x.Id.ToString()))));
    }

    private void ExportToClipboard()
    {
        string clipboardText = EncodeQuestPriority();
        ImGui.SetClipboardText(clipboardText);
        _chatGui.Print("Copied quests to clipboard.", CommandHandler.MessageTag, CommandHandler.TagColor);
    }

    private void ImportFromClipboard(List<ElementId> questElements)
    {
        _questController.ImportQuestPriority(questElements);
    }
}
