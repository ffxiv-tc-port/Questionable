using Dalamud.Bindings.ImGui;
using Dalamud.Game.Text;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using ECommons.LanguageHelpers;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Microsoft.Extensions.Logging;
using Questionable.Controller;
using Questionable.Data;
using Questionable.Controller.Steps;
using Questionable.Controller.Steps.Shared;
using Questionable.Functions;
using Questionable.Model;
using Questionable.Model.Questing;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
namespace Questionable.Windows.QuestComponents;

internal sealed partial class ActiveQuestComponent
(
    QuestController questController,
    MovementController movementController,
    CombatController combatController,
    GatheringController gatheringController,
    QuestFunctions questFunctions,
    ICommandManager commandManager,
    Configuration configuration,
    QuestRegistry questRegistry,
    PriorityWindow priorityWindow,
    UiUtils uiUtils,
    IChatGui chatGui,
    IDalamudPluginInterface pluginInterface,
    ClassJobUtils classJobUtils,
    ILogger<ActiveQuestComponent> logger)
{
    //private readonly IPlayerState _playerState;
    private readonly IChatGui _chatGui = chatGui;
    private readonly ClassJobUtils _classJobUtils = classJobUtils;
    private readonly CombatController _combatController = combatController;
    private readonly ICommandManager _commandManager = commandManager;
    private readonly Configuration _configuration = configuration;
    private readonly GatheringController _gatheringController = gatheringController;
    private readonly ILogger<ActiveQuestComponent> _logger = logger;
    private readonly MovementController _movementController = movementController;
    private readonly IDalamudPluginInterface _pluginInterface = pluginInterface;
    private readonly PriorityWindow _priorityWindow = priorityWindow;

    private readonly QuestController _questController = questController;
    private readonly QuestFunctions _questFunctions = questFunctions;
    private readonly QuestRegistry _questRegistry = questRegistry;
    private readonly UiUtils _uiUtils = uiUtils;
    [GeneratedRegex(@"\s\s+", RegexOptions.IgnoreCase, "en-US")]
    private static partial Regex MultipleWhitespaceRegex();

    // ToIconString() 每次都 new 一個字串，而這兩個圖示每幀都畫。
    private static readonly string ClockIcon = SeIconChar.Clock.ToIconString();
    private static readonly string HyadelynIcon = SeIconChar.Hyadelyn.ToIconString();

    public event EventHandler? Reload;

    /// <summary>
    /// 與 <c>ImGui.Text(_questController.ToStatString())</c> 同一段文字，但直接內插進 ImGui 的緩衝區：
    /// 沒有工作時（停著）不配置字串。改 <see cref="QuestController.ToStatString"/> 的格式要兩邊一起改。
    /// </summary>
    private void DrawStatString()
    {
        TaskQueue taskQueue = _questController.TaskQueue;
        if (taskQueue.CurrentTaskExecutor?.CurrentTask is { } currentTask)
        {
            ImGui.Text($"{currentTask} (+{taskQueue.RemainingTasks.Count()})");
        }
        else
        {
            ImGui.Text($"- (+{taskQueue.RemainingTasks.Count()})");
        }
    }

    /// <summary>與 <c>QuestsToStopAfter.Any(未完成且可取得)</c> 同結果；捕獲 this 的 lambda 每幀都會 new 委派。</summary>
    private bool HasPendingStopQuest()
    {
        foreach(ElementId x in _configuration.Stop.QuestsToStopAfter)
        {
            if (!_questFunctions.IsQuestComplete(x) && !_questFunctions.IsQuestUnobtainable(x))
            {
                return true;
            }
        }

        return false;
    }

    public void Draw(bool isMinimized)
    {
        (QuestController.QuestProgress Progress, QuestController.ECurrentQuestType Type)? currentQuestDetails = _questController.CurrentQuestDetails;
        QuestController.QuestProgress? currentQuest = currentQuestDetails?.Progress;
        QuestController.ECurrentQuestType? currentQuestType = currentQuestDetails?.Type;
        if (currentQuest != null)
        {
            DrawQuestNames(currentQuest, currentQuestType);
            QuestProgressInfo? questWork = DrawQuestWork(currentQuest, isMinimized);

            if (_combatController.IsRunning)
            {
                ImGui.TextColored(ImGuiColors.DalamudOrange, "In Combat".Loc());
            }
            else if (_questController.CurrentTaskState is { } currentTaskState)
            {
                using var _ = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudOrange);
                ImGui.TextUnformatted(currentTaskState);
            }
            else if (_questController.AutoContinuationStatus is { } autoStatus)
            {
                DrawAutoContinuationStatus(autoStatus);
            }
            else if (_questController.IsIdleBecauseMsqPaused)
            {
                DrawMsqPausedHint();
            }
            else if (_questController.IsIdleBecauseMsqUnavailable)
            {
                DrawMsqUnavailableHint();
            }
            else
            {
                using var _ = ImRaii.Disabled();
                ImGui.TextUnformatted(_questController.DebugState ?? string.Empty);
            }

            try
            {
                QuestSequence? currentSequence = currentQuest.Quest.FindSequence(currentQuest.Sequence);
                QuestStep? currentStep = currentSequence?.FindStep(currentQuest.Step);
                if (!isMinimized)
                {
                    using (var color = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudOrange, currentStep is { InteractionType: EInteractionType.Instruction or EInteractionType.WaitForManualProgress or EInteractionType.Snipe }))
                    {
                        ImGui.TextUnformatted(currentStep?.Comment ??
                                              currentSequence?.Comment ??
                                              currentQuest.Quest.Root.Comment ?? string.Empty);
                    }

                    //var nextStep = _questController.GetNextStep();
                    //ImGui.BeginDisabled(nextStep.Step == null);
                    DrawStatString();
                    //ImGui.EndDisabled();
                }

                DrawQuestButtons(currentQuest, currentStep, questWork, isMinimized);
            }
            catch(Exception e)
            {
                ImGui.TextColored(ImGuiColors.DalamudRed, e.ToString());
                _logger.LogError(e, "Could not handle active quest buttons");
            }

            DrawSimulationControls();
        }
        else
        {
            ImGui.Text("No active quest".Loc());
            if (_questController.AutoContinuationStatus is { } autoStatus)
            {
                DrawAutoContinuationStatus(autoStatus);
            }

            if (_configuration.Advanced.StopMSQ)
            {
                DrawMsqPausedHint();
            }
            else if (_questController.IsIdleBecauseMsqUnavailable)
            {
                DrawMsqUnavailableHint();
            }
            if (!isMinimized)
            {
                ImGui.TextColored(ImGuiColors.DalamudGrey, $"{_questRegistry.Count} {"quests loaded".Loc()}");
                // 有多少內建路線在目前的遊戲版本上根本用不到 —— 這是「起疑才查」的資訊,
                // 放 tooltip 不佔列上版面。
                if (_questRegistry.SkippedQuestCount > 0 && ImGui.IsItemHovered())
                {
                    ImGui.SetTooltip(
                        "?? more quest paths ship with the plugin, but the quests they would complete don't exist in this version of the game."
                            .Loc(_questRegistry.SkippedQuestCount));
                }
            }

            if (ImGuiComponents.IconButton(FontAwesomeIcon.Stop))
            {
                _movementController.Stop();
                _questController.Stop("Manual (no active quest)");
                _gatheringController.Stop("Manual (no active quest)");
            }

            ImGui.SameLine();
            if (ImGuiComponents.IconButton(FontAwesomeIcon.SortAmountDown))
            {
                _priorityWindow.ToggleOrUncollapse();
            }

            DrawAutoModeToggle();
        }

#if REPORTING
        if (!_configuration.General.ReportsDisabled)
        {
            Vector4? reportButtonColor = _configuration.General.DismissedReportWarning ? null : ImGuiColors.DalamudRed;
            ImGui.SameLine();
            if (ImGuiComponents.IconButton(FontAwesomeIcon.ExclamationCircle, reportButtonColor))
            {
                // TODO report
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Report issue to QST developers".Loc());
        }
#endif
    }

    private void DrawQuestNames(QuestController.QuestProgress currentQuest,
        QuestController.ECurrentQuestType? currentQuestType)
    {
        if (currentQuestType == QuestController.ECurrentQuestType.Simulated)
        {
            using var _ = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudRed);
            ImGui.TextUnformatted(
                $"Simulated Quest: {Shorten(currentQuest.Quest.Info.Name)} ({currentQuest.Quest.Id}) / {currentQuest.Sequence} / {currentQuest.Step}");
        }
        else if (currentQuestType == QuestController.ECurrentQuestType.Gathering)
        {
            using var _ = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.ParsedGold);
            ImGui.TextUnformatted(
                $"Gathering: {Shorten(currentQuest.Quest.Info.Name)} ({currentQuest.Quest.Id}) / {currentQuest.Sequence} / {currentQuest.Step}");
        }
        else
        {
            QuestController.QuestProgress? startedQuest = _questController.StartedQuest;
            if (startedQuest != null)
            {
                if (startedQuest.Quest.Source == Quest.ESource.UserDirectory)
                {
                    ImGui.PushFont(UiBuilder.IconFont);
                    ImGui.TextColored(ImGuiColors.DalamudOrange, FontAwesomeIcon.FilePen.ToIconString());
                    ImGui.PopFont();
                    ImGui.SameLine(0);

                    if (ImGui.IsItemHovered())
                    {
                        ImGui.SetTooltip(
                            "This quest is loaded from your 'pluginConfigs\\Questionable\\Quests' directory.\nThis gets loaded even if Questionable ships with a newer/different version of the quest.".Loc());
                    }
                }

                ImGui.TextUnformatted(
                    $"{"Quest".Loc()}: {Shorten(startedQuest.Quest.Info.Name)} ({startedQuest.Quest.Id}) / {startedQuest.Sequence} / {startedQuest.Step}");

                if (startedQuest.Quest.Root.Disabled)
                {
                    ImGui.SameLine();
                    ImGui.TextColored(ImGuiColors.DalamudRed, "Disabled".Loc());
                }

                bool hasLevelCondition = _configuration.Stop.Enabled && _configuration.Stop.LevelToStopAfter;
                bool hasQuestConditions = _configuration.Stop.Enabled &&
                                          HasPendingStopQuest();

                if (hasLevelCondition || hasQuestConditions)
                {
                    ImGui.SameLine();

                    // Tooltip color based on status
                    Vector4 iconColor = ImGuiColors.ParsedPurple;

                    if (hasLevelCondition)
                    {
                        unsafe
                        {
                            short currentLevel = PlayerState.Instance()->CurrentLevel;
                            if (currentLevel > 0 && currentLevel >= _configuration.Stop.TargetLevel)
                            {
                                iconColor = ImGuiColors.ParsedGreen;
                            }
                            else if (currentLevel > 0)
                            {
                                iconColor = ImGuiColors.ParsedBlue;
                            }
                        }
                    }

                    ImGui.TextColored(iconColor, ClockIcon);
                    if (ImGui.IsItemHovered())
                    {
                        using var tooltip = ImRaii.Tooltip();
                        ImGui.Text("Stop Conditions:".Loc());
                        ImGui.Separator();

                        // Level stop condition
                        if (hasLevelCondition)
                        {
                            unsafe
                            {
                                int currentLevel = PlayerState.Instance()->CurrentLevel;
                                ImGui.BulletText($"{"Stop at level".Loc()} {_configuration.Stop.TargetLevel}");
                                if (currentLevel > 0)
                                {
                                    ImGui.SameLine();
                                    if (currentLevel >= _configuration.Stop.TargetLevel)
                                    {
                                        ImGui.TextColored(ImGuiColors.ParsedGreen, $"({"Current".Loc()}: {currentLevel} - {"Reached!".Loc()})");
                                    }
                                    else
                                    {
                                        ImGui.TextColored(ImGuiColors.ParsedBlue, $"({"Current".Loc()}: {currentLevel})");
                                    }
                                }
                            }
                        }

                        // Quest stop conditions
                        if (hasQuestConditions)
                        {
                            if (hasLevelCondition)
                            {
                                ImGui.Spacing();
                            }

                            ImGui.BulletText("Stop after completing any of these quests:".Loc());
                            ImGui.Indent();
                            foreach(ElementId questId in _configuration.Stop.QuestsToStopAfter)
                            {
                                if (_questRegistry.TryGetQuest(questId, out Quest? quest))
                                {
                                    (Vector4 color, FontAwesomeIcon icon, string _) = _uiUtils.GetQuestStyle(questId);
                                    _uiUtils.ChecklistItem($"{quest.Info.Name} ({questId})", color, icon);
                                }
                            }
                            ImGui.Unindent();
                        }
                    }
                }


                List<PriorityQuestInfo> priorityQuests = _questFunctions.NextPriorityQuestsThatCanBeAccepted;
                bool anyAvailable = false;
                bool anyUnavailable = false;
                foreach (var p in priorityQuests)
                {
                    if (p.IsAvailable) anyAvailable = true;
                    else anyUnavailable = true;
                    if (anyAvailable && anyUnavailable) break;
                }
                if (anyAvailable || anyUnavailable)
                {
                    ImGui.SameLine();
                    ImGui.TextColored(ImGuiColors.DalamudYellow, HyadelynIcon);
                    if (ImGui.IsItemHovered())
                    {
                        List<ElementId> availablePriorityQuests = priorityQuests
                            .Where(x => x.IsAvailable)
                            .Select(x => x.QuestId)
                            .ToList();
                        List<PriorityQuestInfo> unavailablePriorityQuests = priorityQuests
                            .Where(x => !x.IsAvailable)
                            .ToList();
                        using var tooltip = ImRaii.Tooltip();
                        ImGui.Text(
                            "Certain priority quest (e.g. class quests) may be started/completed by\nthe plugin prior to continuing, usually at a teleport step.".Loc());
                        ImGui.Separator();
                        ImGui.Text("Available priority quests:".Loc());
                        if (availablePriorityQuests.Count > 0)
                        {
                            foreach(ElementId questId in availablePriorityQuests)
                            {
                                if (_questRegistry.TryGetQuest(questId, out Quest? quest))
                                {
                                    ImGui.BulletText($"{quest.Info.Name} ({questId})");
                                }
                            }
                        }
                        else
                        {
                            ImGui.BulletText("(none)".Loc());
                        }

                        if (unavailablePriorityQuests.Count > 0)
                        {
                            ImGui.Text("Unavailable priority quests:".Loc());
                            foreach((ElementId questId, string? reason) in unavailablePriorityQuests)
                            {
                                if (_questRegistry.TryGetQuest(questId, out Quest? quest))
                                {
                                    ImGui.BulletText($"{quest.Info.Name} ({questId}) - {reason}");
                                }
                            }
                        }
                    }
                }
            }

            QuestController.QuestProgress? nextQuest = _questController.NextQuest;
            if (nextQuest != null)
            {
                using var _ = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudYellow);
                ImGui.TextUnformatted(
                    $"{"Next Quest".Loc()}: {Shorten(nextQuest.Quest.Info.Name)} ({nextQuest.Quest.Id}) / {nextQuest.Sequence} / {nextQuest.Step}");
            }
        }
    }

    private QuestProgressInfo? DrawQuestWork(QuestController.QuestProgress currentQuest, bool isMinimized)
    {
        QuestProgressInfo? questWork = _questFunctions.GetQuestProgressInfo(currentQuest.Quest.Id);

        if (questWork != null)
        {
            if (isMinimized)
            {
                return questWork;
            }


            Vector4 color;
            unsafe
            {
                Vector4* ptr = ImGui.GetStyleColorVec4(ImGuiCol.TextDisabled);
                if (ptr != null)
                {
                    color = *ptr;
                }
                else
                {
                    color = ImGuiColors.ParsedOrange;
                }
            }

            using var styleColor = ImRaii.PushColor(ImGuiCol.Text, color);
            ImGui.Text($"{questWork}");

            if (ImGui.IsItemClicked())
            {
                string progressText = MultipleWhitespaceRegex().Replace(questWork.ToString(), " ");
                ImGui.SetClipboardText(progressText);
                _chatGui.Print($"Copied '{progressText}' to clipboard");
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip(questWork.Tooltip);
                ImGui.SameLine();
                ImGui.PushFont(UiBuilder.IconFont);
                ImGui.Text(FontAwesomeIcon.Copy.ToIconString());
                ImGui.PopFont();
            }

            if (currentQuest.Quest.Info.AlliedSociety != EAlliedSociety.None)
            {
                ImGui.SameLine();
                ImGui.Text($"/ {_classJobUtils.GetDisplayName(questWork.ClassJob)}");
            }
        }
        else if (currentQuest.Quest.Id is QuestId)
        {
            using var disabled = ImRaii.Disabled();

            if (currentQuest.Quest.Id == _questController.NextQuest?.Quest.Id)
            {
                ImGui.TextUnformatted("(Next quest in story line not accepted)".Loc());
            }
            else
            {
                ImGui.TextUnformatted("(Not accepted)".Loc());
            }
        }

        return questWork;
    }

    private void DrawQuestButtons(QuestController.QuestProgress currentQuest, QuestStep? currentStep,
        QuestProgressInfo? questProgressInfo, bool isMinimized)
    {
        using (ImRaii.Disabled(_questController.IsRunning))
        {
            if (ImGuiComponents.IconButton(FontAwesomeIcon.Play))
            {
                // if we haven't accepted this quest, mark it as next quest so that we can optionally use aetherytes to travel
                if (questProgressInfo == null)
                {
                    _questController.SetNextQuest(currentQuest.Quest);
                }

                _questController.Start("UI start");
            }

            if (!isMinimized)
            {
                ImGui.SameLine();

                if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.StepForward, "Step".Loc()))
                {
                    _questController.StartSingleStep("UI step");
                }
            }
        }

        ImGui.SameLine();

        if (ImGuiComponents.IconButton(FontAwesomeIcon.Stop))
        {
            _movementController.Stop();
            _questController.Stop("UI stop");
            _gatheringController.Stop("UI stop");
        }

        DrawAutoModeToggle();

        if (isMinimized)
        {
            ImGui.SameLine();
            if (ImGuiComponents.IconButton(FontAwesomeIcon.RedoAlt))
            {
                Reload?.Invoke(this, EventArgs.Empty);
            }
        }
        else
        {
            bool lastStep = currentStep ==
                            currentQuest.Quest.FindSequence(currentQuest.Sequence)?.Steps.LastOrDefault();
            bool colored = currentStep != null
                           && !lastStep
                           && currentStep.InteractionType == EInteractionType.Instruction
                           && _questController.HasCurrentTaskMatching(out WaitAtEnd.WaitNextStepOrSequence? _);

            using (ImRaii.Disabled(lastStep))
            {
                using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.ParsedGreen, colored))
                {
                    if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.ArrowCircleRight, "Skip".Loc()))
                    {
                        _movementController.Stop();
                        _questController.Skip(currentQuest.Quest.Id, currentQuest.Sequence);
                    }

                    if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    {
                        DisabledAwareTooltip.SetTooltip("Skip the current step of the quest path.".Loc());
                    }
                }
            }

            if (_commandManager.Commands.ContainsKey("/questinfo"))
            {
                ImGui.SameLine();
                if (ImGuiComponents.IconButton(FontAwesomeIcon.Atlas))
                {
                    _commandManager.ProcessCommand($"/questinfo {currentQuest.Quest.Id}");
                }

                if (ImGui.IsItemHovered())
                {
                    ImGui.SetTooltip($"{"Show information about".Loc()} '{currentQuest.Quest.Info.Name}' {"in Quest Map plugin.".Loc()}");
                }
            }

#if DEBUG
            ImGui.SameLine();
            if (ImGuiComponents.IconButton(FontAwesomeIcon.Edit))
            {
                IQuestInfo info = currentQuest.Quest.Info;
                (bool success, string filename) = QuestRegistry.OpenEditor(_questRegistry.AssemblyLocation, $"{info.QuestId}_{info.SimplifiedName}.json");
                _logger.LogDebug($"OpenEditor {success}: {filename}");
            }
#endif
        }
    }

    private void DrawAutoModeToggle()
    {
        ImGui.SameLine();
        bool autoMode = _configuration.General.AutoMode;
        if (ImGui.Checkbox($"{"Auto".Loc()}###QuestionableAutoMode", ref autoMode))
        {
            _configuration.General.AutoMode = autoMode;
            _pluginInterface.SavePluginConfig(_configuration);
            if (!autoMode && _questController.IsAutoContinuationPending)
            {
                _questController.Stop("Auto disabled");
            }
        }

        if (ImGui.IsItemHovered())
        {
            using var tooltip = ImRaii.Tooltip();
            using var wrap = ImRaii.TextWrapPos(ImGui.GetFontSize() * 35.0f);
            ImGui.TextUnformatted(
                "When enabled, questing started with the Play button does not stop when there is no quest to do right now; it keeps waiting for the next quest, for up to ?? seconds.\nIf pathfinding fails, the current step is retried up to ?? times, waiting longer each time (2, 4, 8, 16, 30 seconds).\nStops that need your attention (unsupported steps, task errors, level too low, being knocked out), stop conditions, paused main scenario quests, ESC, logging out and the Stop button still stop questing.\nWhile waiting, Questionable still counts as running for other plugins (for example, YesAlready stays paused)."
                    .Loc(QuestController.MaxAutoWaitForNextQuestSeconds, QuestController.MaxAutoRetryCount));
        }
    }

    private static void DrawAutoContinuationStatus(string autoStatus)
    {
        ImGui.TextColored(ImGuiColors.DalamudOrange, autoStatus);
        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip(
                "Questionable is still running and continues by itself; press Stop to end the wait.".Loc());
        }
    }

    private static void DrawMsqPausedHint()
    {
        ImGui.TextColored(ImGuiColors.DalamudOrange, "Main scenario quests are paused".Loc());
        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("You can turn this off in the Advanced tab of the settings.".Loc());
        }
    }

    private static void DrawMsqUnavailableHint()
    {
        ImGui.TextColored(ImGuiColors.DalamudOrange, "The next main scenario quest can't be accepted yet".Loc());
        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip(
                "Possible reasons: your level is too low, a required quest isn't finished, there are several main scenario quests to choose from, or no Grand Company is chosen in the settings.".Loc());
        }
    }

    private void DrawSimulationControls()
    {
        if (_questController.SimulatedQuest == null)
        {
            return;
        }

        QuestController.QuestProgress? simulatedQuest = _questController.SimulatedQuest;

        ImGui.Separator();
        ImGui.TextColored(ImGuiColors.DalamudRed, "Quest sim active (experimental)".Loc());
        ImGui.Text($"{"Sequence".Loc()}: {simulatedQuest.Sequence}");

        ImGui.BeginDisabled(simulatedQuest.Sequence == 0);
        if (ImGuiComponents.IconButton(FontAwesomeIcon.Minus))
        {
            _movementController.Stop();
            _questController.Stop("Sim-");

            byte oldSequence = simulatedQuest.Sequence;
            byte newSequence = simulatedQuest.Quest.Root.QuestSequence
                .Select(x => x.Sequence)
                .LastOrDefault(x => x < oldSequence, byte.MinValue);

            _questController.SimulatedQuest.SetSequence(newSequence);
        }

        ImGui.EndDisabled();

        ImGui.SameLine();
        ImGui.BeginDisabled(simulatedQuest.Sequence >= 255);
        if (ImGuiComponents.IconButton(FontAwesomeIcon.Plus))
        {
            _movementController.Stop();
            _questController.Stop("Sim+");

            byte oldSequence = simulatedQuest.Sequence;
            byte newSequence = simulatedQuest.Quest.Root.QuestSequence
                .Select(x => x.Sequence)
                .FirstOrDefault(x => x > oldSequence, byte.MaxValue);

            simulatedQuest.SetSequence(newSequence);
        }

        ImGui.EndDisabled();

        QuestSequence? simulatedSequence = simulatedQuest.Quest.FindSequence(simulatedQuest.Sequence);
        if (simulatedSequence != null)
        {
            using var _ = ImRaii.PushId("SimulatedStep");

            ImGui.Text($"{"Step".Loc()}: {simulatedQuest.Step} / {simulatedSequence.Steps.Count - 1}");

            ImGui.BeginDisabled(simulatedQuest.Step == 0);
            if (ImGuiComponents.IconButton(FontAwesomeIcon.Minus))
            {
                _movementController.Stop();
                _questController.Stop("SimStep-");

                simulatedQuest.SetStep(Math.Min(simulatedQuest.Step - 1,
                    simulatedSequence.Steps.Count - 1));
            }

            ImGui.EndDisabled();

            ImGui.SameLine();
            ImGui.BeginDisabled(simulatedQuest.Step >= simulatedSequence.Steps.Count);
            if (ImGuiComponents.IconButton(FontAwesomeIcon.Plus))
            {
                _movementController.Stop();
                _questController.Stop("SimStep+");

                simulatedQuest.SetStep(
                    simulatedQuest.Step == simulatedSequence.Steps.Count - 1
                        ? 255
                        : (simulatedQuest.Step + 1));
            }

            ImGui.EndDisabled();

            if (ImGui.Button("Skip current task".Loc()))
            {
                _questController.SkipSimulatedTask();
            }

            ImGui.SameLine();
            if (ImGui.Button("Clear sim".Loc()))
            {
                _questController.StopSimulate();

                _movementController.Stop();
                _questController.Stop("ClearSim");
            }
        }
    }

    private static string Shorten(string text)
    {
        if (text.Length > 35)
        {
            return string.Concat(text.AsSpan(0, 30).Trim(), ((SeIconChar)57434).ToIconString());
        }

        return text;
    }
}
