using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using ECommons.ImGuiMethods;
using ECommons.LanguageHelpers;
using FFXIVClientStructs.FFXIV.Common.Math;
using Questionable.Controller;
using Questionable.Data;
using Questionable.Model;
using Questionable.Validation;
using Questionable.Windows.Common;
using System;
using System.Globalization;
namespace Questionable.Windows;

internal sealed class QuestValidationWindow : LWindow
{
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly QuestController _questController;
    private readonly QuestData _questData;
    private readonly QuestValidator _questValidator;

    public QuestValidationWindow(QuestValidator questValidator, QuestData questData,
        QuestController questController, IDalamudPluginInterface pluginInterface)
        : base("Quest Validation###QuestionableValidator")
    {
        _questValidator = questValidator;
        _questData = questData;
        _questController = questController;
        _pluginInterface = pluginInterface;

        SizeCondition = ImGuiCond.Once;
    }

    public override void PreDraw()
    {
        // 初始與最小尺寸跟字級走；Window 會再乘 GlobalScale，所以先除掉。
        Size = new System.Numerics.Vector2(600, 200).Scale() / ImGuiHelpers.GlobalScale;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new System.Numerics.Vector2(600, 200).Scale() / ImGuiHelpers.GlobalScale
        };
        base.PreDraw();
    }

    public override void DrawContent()
    {
        using var table = ImRaii.Table("QuestSelection", 5, ImGuiTableFlags.Borders | ImGuiTableFlags.ScrollY);
        if (!table)
        {
            ImGui.Text("Not table".Loc());
            return;
        }

        ImGui.TableSetupColumn("Quest".Loc(), ImGuiTableColumnFlags.WidthFixed, 50f.Scale());
        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 200f.Scale());
        ImGui.TableSetupColumn("Seq".Loc(), ImGuiTableColumnFlags.WidthFixed, 30f.Scale());
        ImGui.TableSetupColumn("Step".Loc(), ImGuiTableColumnFlags.WidthFixed, 30f.Scale());
        ImGui.TableSetupColumn("Issue".Loc(), ImGuiTableColumnFlags.None, 200);
        ImGui.TableHeadersRow();

        foreach(ValidationIssue validationIssue in _questValidator.Issues)
        {
            ImGui.TableNextRow();

            if (ImGui.TableNextColumn())
            {
                ImGui.TextUnformatted(validationIssue.ElementId?.ToString() ?? string.Empty);

                if (validationIssue.ElementId != null)
                {
                    IQuestInfo quest = _questData.GetQuestInfo(validationIssue.ElementId);
                    bool copy = ImGuiComponents.IconButton(FontAwesomeIcon.Copy);
                    if (ImGui.IsItemHovered())
                    {
                        ImGui.SetTooltip("Copy as file name".Loc());
                    }
                    if (copy)
                    {
                        string fileName = $"{quest.QuestId}_{quest.SimplifiedName}.json";
                        ImGui.SetClipboardText(fileName);
                    }
                    ImGui.SameLine();
                    bool sim = ImGuiComponents.IconButton(FontAwesomeIcon.Play, new(16));
                    if (ImGui.IsItemHovered())
                    {
                        ImGui.SetTooltip("Simulate quest".Loc());
                    }
                    if (sim)
                    {
                        _questController.SimulateQuest(quest, validationIssue.Sequence ?? 0, 0);
                    }
                }
            }

            if (ImGui.TableNextColumn())
            {
                ImGui.TextUnformatted(validationIssue.ElementId != null
                    ? _questData.GetQuestInfo(validationIssue.ElementId).Name
                    : validationIssue.AlliedSociety.ToString());
            }

            if (ImGui.TableNextColumn())
            {
                ImGui.TextUnformatted(validationIssue.Sequence?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);
            }

            if (ImGui.TableNextColumn())
            {
                ImGui.TextUnformatted(validationIssue.Step?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);
            }

            if (ImGui.TableNextColumn())
            {
                // ReSharper disable once UnusedVariable
                using (IDisposable font = _pluginInterface.UiBuilder.IconFontFixedWidthHandle.Push())
                {
                    if (validationIssue.Severity == EIssueSeverity.Error)
                    {
                        using var color = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudRed);
                        ImGui.TextUnformatted(FontAwesomeIcon.ExclamationTriangle.ToIconString());
                    }
                    else
                    {
                        using var color = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.ParsedBlue);
                        ImGui.TextUnformatted(FontAwesomeIcon.InfoCircle.ToIconString());
                    }
                }

                ImGui.SameLine();
                ImGui.TextUnformatted(validationIssue.Description);
            }
        }
    }
}
