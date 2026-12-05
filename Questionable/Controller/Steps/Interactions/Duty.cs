using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using ECommons.LanguageHelpers;
using FFXIVClientStructs.FFXIV.Client.Game;
using Questionable.Controller.Steps.Common;
using Questionable.Controller.Steps.Shared;
using Questionable.Controller.Utils;
using Questionable.Data;
using Questionable.External;
using Questionable.Functions;
using Questionable.Gear;
using Questionable.Model;
using Questionable.Model.Questing;
using System;
using System.Collections.Generic;
namespace Questionable.Controller.Steps.Interactions;

internal static class Duty
{
    internal sealed class Factory(AutoDutyIpc autoDutyIpc) : ITaskFactory
    {
        public IEnumerable<ITask> CreateAllTasks(Quest quest, QuestSequence sequence, QuestStep step)
        {
            if (step.InteractionType != EInteractionType.Duty)
            {
                yield break;
            }

            ArgumentNullException.ThrowIfNull(step.DutyOptions);

            if (autoDutyIpc.IsConfiguredToRunContent(step.DutyOptions))
            {
                yield return new StartAutoDutyTask(step.DutyOptions.ContentFinderConditionId,
                    quest.Id is QuestId { Value: >= 357 and <= 360 }
                        ? AutoDutyIpc.DutyMode.UnsyncRegular
                        : AutoDutyIpc.DutyMode.Support);
                yield return new WaitAutoDutyTask(step.DutyOptions.ContentFinderConditionId);

                if (!QuestWorkUtils.HasCompletionFlags(step.CompletionQuestVariablesFlags))
                {
                    yield return new WaitAtEnd.WaitNextStepOrSequence();
                }
            }
            else
            {
                if (!step.DutyOptions.LowPriority)
                {
                    yield return new OpenDutyFinderTask(step.DutyOptions.ContentFinderConditionId);
                }
            }
        }
    }

    internal sealed record StartAutoDutyTask
    (
        uint ContentFinderConditionId,
        AutoDutyIpc.DutyMode DutyMode)
        : ITask
    {
        public override string ToString()
        {
            return $"StartAutoDuty({ContentFinderConditionId}, {DutyMode})";
        }
    }

    internal sealed class StartAutoDutyExecutor
    (
        GearStatsCalculator gearStatsCalculator,
        AutoDutyIpc autoDutyIpc,
        TerritoryData territoryData,
        IClientState clientState,
        ICondition condition,
        IChatGui chatGui,
        SendNotification.Executor sendNotificationExecutor) : TaskExecutor<StartAutoDutyTask>, IStoppableTaskExecutor
    {
        /// <summary>AutoDuty 停下來而人還沒進副本，持續這麼久就當它放棄了。</summary>
        internal const long StoppedGraceMilliseconds = 10_000;

        /// <summary>AutoDuty 停在別的階段時「停下」這條出口觸發不了，靠這個總上限收尾。</summary>
        internal const long OverallLimitMilliseconds = 20 * 60_000;

        private PluginHandoffWatch? _handoffWatch;

        public override ETaskResult Update()
        {
            if (!territoryData.TryGetContentFinderCondition(Task.ContentFinderConditionId,
                out TerritoryData.ContentFinderConditionData? cfcData))
            {
                throw new TaskException("Failed to get territory ID for content finder condition");
            }

            if (clientState.TerritoryType == cfcData.TerritoryId)
            {
                return ETaskResult.TaskComplete;
            }

            bool inTransition = condition[ConditionFlag.InDutyQueue] || condition[ConditionFlag.BetweenAreas] ||
                                condition[ConditionFlag.BetweenAreas51];
            long now = Environment.TickCount64;
            _handoffWatch ??= new(now, StoppedGraceMilliseconds, OverallLimitMilliseconds);
            return _handoffWatch.Update(autoDutyIpc.IsStopped(), inTransition, now) switch
            {
                PluginHandoffWatch.EResult.IdleTooLong => throw new ManualActionRequiredException(
                    $"AutoDuty stopped before entering {cfcData.Name}",
                    "AutoDuty stopped before entering ??. Automatic questing has been stopped; run the duty yourself or restart AutoDuty, then press Start again.".Loc(cfcData.Name)),
                PluginHandoffWatch.EResult.OverallLimit => throw new ManualActionRequiredException(
                    $"AutoDuty did not enter {cfcData.Name} within {OverallLimitMilliseconds / 60_000} minutes",
                    "AutoDuty has not entered ?? after ?? minutes. Automatic questing has been stopped; check AutoDuty, then press Start again.".Loc(
                        cfcData.Name, OverallLimitMilliseconds / 60_000)),
                _ => ETaskResult.StillRunning,
            };
        }

        public void StopNow()
        {
            autoDutyIpc.Stop();
        }

        public override bool ShouldInterruptOnDamage()
        {
            return false;
        }
        protected override bool Start()
        {
            if (!territoryData.TryGetContentFinderCondition(Task.ContentFinderConditionId,
                out TerritoryData.ContentFinderConditionData? cfcData))
            {
                throw new TaskException("Failed to get territory ID for content finder condition");
            }

            unsafe
            {
                InventoryManager* inventoryManager = InventoryManager.Instance();
                if (inventoryManager == null)
                {
                    throw new TaskException("Inventory unavailable");
                }

                InventoryContainer* equippedItems = inventoryManager->GetInventoryContainer(InventoryType.EquippedItems);
                if (equippedItems == null)
                {
                    throw new TaskException("Equipped items unavailable");
                }

                short currentItemLevel = gearStatsCalculator.CalculateAverageItemLevel(equippedItems);
                if (cfcData.RequiredItemLevel > currentItemLevel)
                {
                    string errorText =
                        $"Could not use AutoDuty to queue for {cfcData.Name}, required item level: {cfcData.RequiredItemLevel}, current item level: {currentItemLevel}.";
                    if (!sendNotificationExecutor.Start(new SendNotification.Task(EInteractionType.Duty, errorText)))
                    {
                        chatGui.PrintError(errorText, CommandHandler.MessageTag, CommandHandler.TagColor);
                    }

                    return false;
                }
            }

            if (!autoDutyIpc.StartInstance(Task.ContentFinderConditionId, Task.DutyMode))
            {
                throw new ManualActionRequiredException(
                    $"AutoDuty did not start {cfcData.Name}",
                    "AutoDuty did not start ??. Automatic questing has been stopped; check AutoDuty's messages, run the duty yourself or start AutoDuty manually, then press Start again.".Loc(cfcData.Name));
            }

            _handoffWatch = new(Environment.TickCount64, StoppedGraceMilliseconds, OverallLimitMilliseconds);
            return true;
        }
    }

    internal sealed record WaitAutoDutyTask(uint ContentFinderConditionId) : ITask
    {
        public override string ToString()
        {
            return $"Wait(AutoDuty, left instance {ContentFinderConditionId})";
        }
    }

    internal sealed class WaitAutoDutyExecutor
    (
        AutoDutyIpc autoDutyIpc,
        TerritoryData territoryData,
        IClientState clientState) : TaskExecutor<WaitAutoDutyTask>, IStoppableTaskExecutor
    {
        public override ETaskResult Update()
        {
            if (!territoryData.TryGetContentFinderCondition(Task.ContentFinderConditionId,
                out TerritoryData.ContentFinderConditionData? cfcData))
            {
                throw new TaskException("Failed to get territory ID for content finder condition");
            }

            return clientState.TerritoryType != cfcData.TerritoryId && autoDutyIpc.IsStopped()
                ? ETaskResult.TaskComplete
                : ETaskResult.StillRunning;
        }

        public void StopNow()
        {
            autoDutyIpc.Stop();
        }

        public override bool ShouldInterruptOnDamage()
        {
            return false;
        }
        protected override bool Start()
        {
            return true;
        }
    }

    internal sealed record OpenDutyFinderTask(uint ContentFinderConditionId) : ITask
    {
        public override string ToString()
        {
            return $"OpenDutyFinder({ContentFinderConditionId})";
        }
    }

    internal sealed class OpenDutyFinderExecutor
    (
        GameFunctions gameFunctions,
        ICondition condition) : TaskExecutor<OpenDutyFinderTask>
    {
        protected override bool Start()
        {
            if (condition[ConditionFlag.InDutyQueue])
            {
                return false;
            }

            gameFunctions.OpenDutyFinder(Task.ContentFinderConditionId);
            return true;
        }

        public override ETaskResult Update()
        {
            return ETaskResult.TaskComplete;
        }

        public override bool ShouldInterruptOnDamage()
        {
            return false;
        }
    }
}
