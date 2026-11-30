using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Microsoft.Extensions.Logging;
using Questionable.Controller.Steps.Common;
using Questionable.Controller.Steps.Movement;
using Questionable.Controller.Utils;
using Questionable.Data;
using Questionable.Functions;
using Questionable.Model;
using Questionable.Model.Common;
using Questionable.Model.Questing;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
namespace Questionable.Controller.Steps.Shared;

internal static class AetheryteShortcut
{
    internal sealed class Factory(AetheryteData aetheryteData, TerritoryData territoryData, IClientState clientState)
        : ITaskFactory
    {
        public IEnumerable<ITask> CreateAllTasks(Quest quest, QuestSequence sequence, QuestStep step)
        {
            if (step.AetheryteShortcut == null)
            {
                yield break;
            }

            yield return new Task(step, quest.Id, step.AetheryteShortcut.Value,
                aetheryteData.TerritoryIds[step.AetheryteShortcut.Value]);
            yield return new WaitAtEnd.WaitDelay(TimeSpan.FromSeconds(1));

            if (MoveAwayFromAetheryteExecutor.AppliesTo(step.AetheryteShortcut.Value) &&
                step.AethernetShortcut?.From != step.AetheryteShortcut.Value)
            {
                yield return new WaitCondition.Task(
                    () => clientState.TerritoryType == aetheryteData.TerritoryIds[step.AetheryteShortcut.Value],
                    $"Wait(territory: {territoryData.GetNameAndId(aetheryteData.TerritoryIds[step.AetheryteShortcut.Value])})");
                yield return new MoveAwayFromAetheryte(step.AetheryteShortcut.Value);
            }
        }
    }

    /// <param name="ExpectedTerritoryId">
    ///     If using an aethernet shortcut after, the aetheryte's territory-id and the step's
    ///     territory-id can differ, we always use the aetheryte's territory-id.
    /// </param>
    internal sealed record Task
    (
        QuestStep? Step,
        ElementId? ElementId,
        EAetheryteLocation TargetAetheryte,
        uint ExpectedTerritoryId) : ISkippableTask
    {
        public override string ToString()
        {
            return $"UseAetheryte({TargetAetheryte})";
        }
    }

    internal sealed class UseAetheryteShortcut
    (
        ILogger<UseAetheryteShortcut> logger,
        AetheryteFunctions aetheryteFunctions,
        QuestFunctions questFunctions,
        GameFunctions gameFunctions,
        AlliedSocietyData alliedSocietyData,
        TerritoryData territoryData,
        IClientState clientState,
        IObjectTable objectTable,
        IChatGui chatGui,
        ICondition condition,
        AetheryteData aetheryteData,
        ExtraConditionUtils extraConditionUtils,
        IDataManager dataManager) : TaskExecutor<Task>
    {
        private DateTime _continueAt;
        private bool _teleported;
        private EAetheryteLocation _targetAetheryte;

        /// <summary>MoveTo 在目標位於別張地圖時排的工作：建立當下不決定目的地，開始那一幀才挑最近已開啟的乙太之光。</summary>
        private bool IsAutoTarget => Task.TargetAetheryte == EAetheryteLocation.None;

        protected override bool Start()
        {
            if (ShouldSkipTeleport())
            {
                return false;
            }

            // 上一步引發的換區可能還沒開始讀取；先等一秒再判斷是否已抵達，避免剛好被傳走時又自己傳送一次。
            if (IsAutoTarget)
            {
                _continueAt = DateTime.Now.AddSeconds(1);
            }

            return true;
        }

        public override ETaskResult Update()
        {
            if (DateTime.Now < _continueAt)
            {
                return ETaskResult.StillRunning;
            }

            if (!_teleported)
            {
                if (IsAutoTarget && clientState.TerritoryType == Task.ExpectedTerritoryId)
                {
                    logger.LogInformation("Already in territory {TerritoryId}, auto aetheryte shortcut not needed", Task.ExpectedTerritoryId);
                    return ETaskResult.TaskComplete;
                }

                _teleported = DoTeleport();
                return ETaskResult.StillRunning;
            }

            if (clientState.TerritoryType == Task.ExpectedTerritoryId)
            {
                return ETaskResult.TaskComplete;
            }

            return ETaskResult.StillRunning;
        }

        /// <summary>
        /// 與步驟的 <c>StepIf.Item</c> 同義：NotInInventory=false＝身上已有就略過傳送。
        /// 傳送工作排在略過步驟的檢查之前，所以只靠 StepIf 會先白傳送一趟。背包讀不到時回 false（照常傳送）。
        /// </summary>
        private static unsafe bool MatchesItemCondition(SkipItemConditions itemCondition, uint itemId)
        {
            InventoryManager* inventoryManager = InventoryManager.Instance();
            if (inventoryManager == null)
                return false;

            int itemCount = inventoryManager->GetInventoryItemCount(itemId, false, false)
                            + inventoryManager->GetInventoryItemCount(itemId, true, false);
            return itemCondition.NotInInventory ? itemCount == 0 : itemCount > 0;
        }

        private bool ShouldSkipTeleport()
        {
            uint territoryType = clientState.TerritoryType;
            _targetAetheryte = Task.TargetAetheryte;
            if (IsAutoTarget)
            {
                if (Task.Step == null || !TryResolveAutoTarget(Task.Step, territoryType, out _targetAetheryte))
                    return true;
            }

            if (Task.Step != null)
            {
                SkipAetheryteCondition skipConditions = Task.Step.SkipConditions?.AetheryteShortcutIf ?? new();
                if (skipConditions is { Never: false })
                {
                    if (skipConditions.InTerritory.Contains(territoryType))
                    {
                        logger.LogInformation("Skipping aetheryte teleport due to SkipCondition (InTerritory)");
                        return true;
                    }

                    if (skipConditions.QuestsCompleted.Count > 0 &&
                        skipConditions.QuestsCompleted.All(questFunctions.IsQuestComplete))
                    {
                        logger.LogInformation("Skipping aetheryte, all prequisite quests are complete");
                        return true;
                    }

                    if (skipConditions.QuestsAccepted.Count > 0 &&
                        skipConditions.QuestsAccepted.All(questFunctions.IsQuestAccepted))
                    {
                        logger.LogInformation("Skipping aetheryte, all prequisite quests are accepted");
                        return true;
                    }

                    if (skipConditions.AetheryteLocked != null &&
                        !aetheryteFunctions.IsAetheryteUnlocked(skipConditions.AetheryteLocked.Value))
                    {
                        logger.LogInformation("Skipping aetheryte teleport due to SkipCondition (AetheryteLocked)");
                        return true;
                    }

                    if (skipConditions.AetheryteUnlocked != null &&
                        aetheryteFunctions.IsAetheryteUnlocked(skipConditions.AetheryteUnlocked.Value))
                    {
                        logger.LogInformation("Skipping aetheryte teleport due to SkipCondition (AetheryteUnlocked)");
                        return true;
                    }

                    if (Task.ElementId != null)
                    {
                        QuestProgressInfo? questWork = questFunctions.GetQuestProgressInfo(Task.ElementId);
                        if (skipConditions.RequiredQuestVariablesNotMet &&
                            questWork != null &&
                            !QuestWorkUtils.MatchesRequiredQuestWorkConfig(Task.Step.RequiredQuestVariables, questWork,
                                logger))
                        {
                            logger.LogInformation("Skipping aetheryte teleport, as required variables do not match");
                            return true;
                        }
                    }


                    if (skipConditions.NearPosition is { } nearPosition &&
                        clientState.TerritoryType == nearPosition.TerritoryId)
                    {
                        if (Vector3.Distance(nearPosition.Position, objectTable[0]!.Position) <=
                            nearPosition.MaximumDistance)
                        {
                            logger.LogInformation("Skipping aetheryte shortcut, as we're near the position");
                            return true;
                        }
                    }

                    if (skipConditions.NotNearPosition is { } notNearPosition &&
                        clientState.TerritoryType == notNearPosition.TerritoryId)
                    {
                        if (notNearPosition.MaximumDistance <=
                            Vector3.Distance(notNearPosition.Position, objectTable[0]!.Position))
                        {
                            logger.LogInformation("Skipping aetheryte shortcut, as we're not near the position");
                            return true;
                        }
                    }

                    if (skipConditions.Item is { } itemCondition && Task.Step.ItemId is { } itemId &&
                        MatchesItemCondition(itemCondition, itemId))
                    {
                        logger.LogInformation("Skipping aetheryte shortcut, item condition (NotInInventory={NotInInventory}) matches for itemId {ItemId}",
                            itemCondition.NotInInventory, itemId);
                        return true;
                    }

                    if (skipConditions.ExtraCondition != null && skipConditions.ExtraCondition != EExtraSkipCondition.None &&
                        extraConditionUtils.MatchesExtraCondition(skipConditions.ExtraCondition.Value))
                    {
                        logger.LogInformation("Skipping step, extra condition {} matches", skipConditions.ExtraCondition);
                        return true;
                    }
                }

                if (Task.ExpectedTerritoryId == territoryType)
                {
                    if (!skipConditions.Never)
                    {
                        if (skipConditions is { InSameTerritory: true })
                        {
                            logger.LogDebug("Ignoring InSameTerritory, obsolete due to distance check");
                            //logger.LogInformation("Skipping aetheryte teleport due to SkipCondition (InSameTerritory)");
                            //return true;
                        }

                        Vector3 pos = objectTable[0]!.Position;
                        if (Task.Step.Position == null)
                        {
                            if (aetheryteData.CalculateDistance(pos, territoryType, _targetAetheryte) < 100)
                            {
                                logger.LogInformation("Skipping aetheryte teleport, we're already there");
                                return true;
                            }
                            logger.LogInformation("No step position, teleporting to aetheryte");
                            return false;
                        }
                        float distance_target = (pos - Task.Step.Position.Value).Length();
                        float distance_aetheryte_to_target = aetheryteData.CalculateDistance(Task.Step.Position.Value, territoryType, _targetAetheryte);
                        if (distance_target < Task.Step.CalculateActualStopDistance())
                        {
                            logger.LogInformation("Skipping aetheryte teleport, we're near the target");
                            return true;
                        }

                        float distance_aethernet_from = 99999;
                        float distance_aethernet_to = 99999;
                        if (Task.Step.AethernetShortcut != null)
                        {
                            distance_aethernet_from = aetheryteData.CalculateDistance(pos, territoryType, Task.Step.AethernetShortcut.From);
                            distance_aethernet_to = aetheryteData.CalculateDistance(Task.Step.Position.Value, territoryType, Task.Step.AethernetShortcut.To);
                        }
                        // if aetheryte route is further from the destination than just walking there, skip it
                        logger.LogDebug($"target direct: {distance_target}. target if tp: {30 + distance_aetheryte_to_target}" +
                                        (Task.Step.AethernetShortcut != null ? $", target if aethernet: {distance_aethernet_from + distance_aethernet_to + 30}" : ""));
                        if (distance_target < (30 + distance_aetheryte_to_target) ||
                            (Task.Step.AethernetShortcut != null && distance_target < (distance_aethernet_from + distance_aethernet_to + 30)))
                        {
                            logger.LogInformation("Skipping aetheryte teleport, it's a shorter distance to walk there");
                            return true;
                        }
                    }
                }
            }

            logger.LogInformation("Not skipping aetheryte teleport");
            return false;
        }

        /// <summary>
        ///     自動傳送的退路一律是「略過、照舊等玩家抵達」，不擲例外：步驟自己有傳送捷徑或都市傳送網捷徑、已在目標地圖、
        ///     需要坐騎、還不會傳送、地圖裡沒有已開啟的乙太之光，都不傳送。
        /// </summary>
        private bool TryResolveAutoTarget(QuestStep step, uint territoryType, out EAetheryteLocation target)
        {
            target = EAetheryteLocation.None;
            if (step.AetheryteShortcut != null || step.AethernetShortcut != null)
            {
                logger.LogInformation("Skipping auto aetheryte shortcut, step has its own aetheryte/aethernet shortcut");
                return false;
            }

            if (territoryType == step.TerritoryId)
            {
                logger.LogInformation("Skipping auto aetheryte shortcut, already in territory {TerritoryId}", step.TerritoryId);
                return false;
            }

            if (step.Mount != null ||
                (step.Action is { } action && action.RequiresMount()) ||
                alliedSocietyData.IsAlliedSocietyMount(gameFunctions.GetMountId()))
            {
                logger.LogInformation("Skipping auto aetheryte shortcut, step needs the current mount");
                return false;
            }

            if (!aetheryteFunctions.IsTeleportUnlocked())
            {
                logger.LogInformation("Skipping auto aetheryte shortcut, teleport is not unlocked");
                return false;
            }

            Vector3 position = step.Position
                               ?? (step.Aetheryte is { } aetheryte && aetheryteData.Locations.TryGetValue(aetheryte, out Vector3 a) ? a
                                   : step.AethernetShard is { } shard && aetheryteData.Locations.TryGetValue(shard, out Vector3 b) ? b
                                   : Vector3.Zero);
            if (aetheryteData.NearestAetheryteTo(step.TerritoryId, position, aetheryteFunctions.IsAetheryteUnlocked) is not { } nearest)
            {
                logger.LogInformation("Skipping auto aetheryte shortcut, no unlocked aetheryte in territory {TerritoryId}", step.TerritoryId);
                chatGui.PrintError(
                    $"「{territoryData.GetName(step.TerritoryId) ?? step.TerritoryId.ToString(System.Globalization.CultureInfo.InvariantCulture)}」沒有可傳送的乙太之光（沒有或還沒開啟），無法自動傳送；請手動前往，抵達後會繼續。",
                    CommandHandler.MessageTag, CommandHandler.TagColor);
                return false;
            }

            logger.LogInformation("Auto aetheryte shortcut to {Aetheryte} for territory {TerritoryId}", nearest, step.TerritoryId);
            target = nearest;
            return true;
        }

        private bool DoTeleport()
        {
            if (!aetheryteFunctions.CanTeleport(_targetAetheryte))
            {
                if (!aetheryteFunctions.IsTeleportUnlocked())
                {
                    throw new TaskException("Teleport is not unlocked, attune to any aetheryte first.");
                }

                _continueAt = DateTime.Now.AddSeconds(1);
                logger.LogTrace("Waiting for teleport cooldown...");
                return false;
            }

            _continueAt = DateTime.Now.AddSeconds(8);

            if (!aetheryteFunctions.IsAetheryteUnlocked(_targetAetheryte))
            {
                throw new ManualActionRequiredException(
                    $"Aetheryte {_targetAetheryte} is not unlocked",
                    $"還沒有開啟過乙太之光「{GetAetheryteName(_targetAetheryte)}」，無法傳送過去，已停下自動任務。請先手動前往開啟後，再按開始繼續。");
            }

            ProgressContext =
                InteractionProgressContext.FromActionUseOrDefault(() =>
                    aetheryteFunctions.TeleportAetheryte(_targetAetheryte));
            if (ProgressContext != null)
            {
                logger.LogInformation("Travelling via aetheryte...");
                return true;
            }
            else
            {
                chatGui.Print("Unable to teleport to aetheryte.", CommandHandler.MessageTag, CommandHandler.TagColor);
                throw new TaskException("Unable to teleport to aetheryte");
            }
        }

        /// <summary>遊戲表裡的地名（台服即繁中）；查不到時退回列舉名。</summary>
        private string GetAetheryteName(EAetheryteLocation aetheryte)
        {
            string? name = dataManager.GetExcelSheet<Lumina.Excel.Sheets.Aetheryte>()
                .GetRowOrDefault((uint)aetheryte)?.PlaceName.ValueNullable?.Name.ToString();
            return string.IsNullOrEmpty(name) ? aetheryte.ToString() : name;
        }

        public override bool WasInterrupted()
        {
            return condition[ConditionFlag.InCombat] || base.WasInterrupted();
        }

        public override bool ShouldInterruptOnDamage()
        {
            return true;
        }
    }

    internal sealed record MoveAwayFromAetheryte(EAetheryteLocation TargetAetheryte) : ITask
    {
        public override string ToString()
        {
            return $"MoveAway({TargetAetheryte})";
        }
    }

    internal sealed class MoveAwayFromAetheryteExecutor
    (
        MoveExecutor moveExecutor,
        AetheryteData aetheryteData,
        IClientState clientState,
        IObjectTable objectTable) : TaskExecutor<MoveAwayFromAetheryte>
    {
        private static readonly Dictionary<EAetheryteLocation, List<Vector3>> AetherytesToMoveFrom = new()
        {
            {
                EAetheryteLocation.SolutionNine,
                [
                    new(0f, 8.8f, 15.5f),
                    new(0f, 8.8f, -15.5f),
                    new(15.5f, 8.8f, 0f),
                    new(-15.5f, 8.8f, 0f)
                ]
            }
        };

        public static bool AppliesTo(EAetheryteLocation location)
        {
            return AetherytesToMoveFrom.ContainsKey(location);
        }

        protected override bool Start()
        {
            // only relevant if we're actually near the s9 aetheryte at the end
            Vector3 playerPosition = objectTable[0]!.Position;
            if (aetheryteData.CalculateDistance(playerPosition, clientState.TerritoryType, Task.TargetAetheryte) >= 20)
            {
                return false;
            }

            Vector3 closestPoint = AetherytesToMoveFrom[Task.TargetAetheryte]
                .MinBy(x => Vector3.Distance(x, playerPosition));
            MoveTask task = new(aetheryteData.TerritoryIds[Task.TargetAetheryte],
                closestPoint, false, 0.25f, DisableNavmesh: true,
                InteractionType: EInteractionType.None, RestartNavigation: false);
            return moveExecutor.Start(task);
        }

        public override ETaskResult Update()
        {
            return moveExecutor.Update();
        }

        public override bool ShouldInterruptOnDamage()
        {
            return true;
        }
    }
}
