using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using ECommons.LanguageHelpers;
using Microsoft.Extensions.Logging;
using Questionable.Controller.Steps.Common;
using Questionable.Data;
using Questionable.External;
using Questionable.Functions;
using Questionable.Model;
using Questionable.Model.Common;
using Questionable.Model.Common.Converter;
using Questionable.Model.Questing;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
namespace Questionable.Controller.Steps.Shared;

internal static class AethernetShortcut
{
    internal sealed class Factory
    (
        AetheryteData aetheryteData,
        TerritoryData territoryData,
        IClientState clientState)
        : ITaskFactory
    {
        public IEnumerable<ITask> CreateAllTasks(Quest quest, QuestSequence sequence, QuestStep step)
        {
            if (step.AethernetShortcut == null)
            {
                yield break;
            }

            yield return new WaitNavmesh.Task();
            yield return new Task(step.AethernetShortcut.From, step.AethernetShortcut.To,
                step.SkipConditions?.AethernetShortcutIf ?? new());

            if (AetheryteShortcut.MoveAwayFromAetheryteExecutor.AppliesTo(step.AethernetShortcut.To))
            {
                yield return new WaitCondition.Task(
                    () => clientState.TerritoryType == aetheryteData.TerritoryIds[step.AethernetShortcut.To],
                    $"Wait(territory: {territoryData.GetNameAndId(aetheryteData.TerritoryIds[step.AethernetShortcut.To])})");
                yield return new AetheryteShortcut.MoveAwayFromAetheryte(step.AethernetShortcut.To);
            }
        }
    }

    internal sealed record Task
    (
        EAetheryteLocation From,
        EAetheryteLocation To,
        SkipAetheryteCondition SkipConditions) : ISkippableTask
    {
        public Task(EAetheryteLocation from,
            EAetheryteLocation to)
            : this(from, to, new())
        {
        }

        public override string ToString()
        {
            return $"UseAethernet({From} -> {To})";
        }
    }

    internal sealed class UseAethernetShortcut
    (
        ILogger<UseAethernetShortcut> logger,
        AetheryteFunctions aetheryteFunctions,
        GameFunctions gameFunctions,
        QuestFunctions questFunctions,
        IClientState clientState,
        IObjectTable objectTable,
        AetheryteData aetheryteData,
        TerritoryData territoryData,
        LifestreamIpc lifestreamIpc,
        MovementController movementController,
        ICondition condition,
        IDataManager dataManager) : TaskExecutor<Task>
    {
        /// <summary>Lifestream 回 false（忙、找不到目的地）時隔 2 秒再請，最多請這麼多次。</summary>
        internal const int MaxTeleportRequests = 5;

        /// <summary>Lifestream 已不忙、人卻沒到，持續這麼久就當它放棄了（它放棄時只在聊天欄報錯、IPC 仍回 true）。</summary>
        internal const long LifestreamIdleGraceMilliseconds = 10_000;

        /// <summary>Lifestream 一直忙卻沒送到時的總上限。</summary>
        internal const long ArrivalLimitMilliseconds = 120_000;

        private DateTime _continueAt = DateTime.MinValue;
        private bool _moving;
        private bool _teleported;
        private int _teleportRequests;
        /// <summary>和 <see cref="_teleported"/> 一起設；<see cref="WaitForArrival"/> 只在傳送送出之後呼叫。</summary>
        private PluginHandoffWatch? _arrivalWatch;
        private bool _triedMounting;
        private EAetheryteLocation? _fallbackAetheryte;
        private DateTime _fallbackTeleportStartedAt = DateTime.MaxValue;

        /// <summary>已經把傳送交給 Lifestream（之後到任務完成前，Lifestream 可能正在替我們跑）。</summary>
        internal bool LifestreamRequested => _teleported;

        /// <summary>
        /// 捷徑兩端有一端不在本版遊戲的 Aetheryte 表裡（例：台服 7.3 沒有蜃景鎮 Phantom Village 的水晶）＝這條捷徑不存在。
        /// 照沒有捷徑處理（略過），不往下查表擲 KeyNotFoundException、也不拿不存在的編號去問遊戲解鎖狀態。
        /// </summary>
        internal static bool IsUndefinedInGameData(EAetheryteLocation from, EAetheryteLocation to,
            IReadOnlyDictionary<EAetheryteLocation, uint> territoryIds)
            => !territoryIds.ContainsKey(from) || !territoryIds.ContainsKey(to);

        protected override bool Start()
        {
            if (IsUndefinedInGameData(Task.From, Task.To, aetheryteData.TerritoryIds))
            {
                logger.LogInformation(
                    "本版遊戲資料沒有都市傳送網捷徑 {From} -> {To} 的其中一端，略過這段捷徑",
                    Task.From, Task.To);
                return false;
            }

            if (!Task.SkipConditions.Never)
            {
                if (Task.SkipConditions.InSameTerritory &&
                    clientState.TerritoryType == aetheryteData.TerritoryIds[Task.To])
                {
                    logger.LogInformation("Skipping aethernet shortcut because the target is in the same territory");
                    return false;
                }

                if (Task.SkipConditions.InTerritory.Contains(clientState.TerritoryType))
                {
                    logger.LogInformation(
                        "Skipping aethernet shortcut because the target is in the specified territory");
                    return false;
                }

                if (Task.SkipConditions.QuestsCompleted.Count > 0 &&
                    Task.SkipConditions.QuestsCompleted.All(questFunctions.IsQuestComplete))
                {
                    logger.LogInformation("Skipping aethernet shortcut, all prequisite quests are complete");
                    return false;
                }

                if (Task.SkipConditions.QuestsAccepted.Count > 0 &&
                    Task.SkipConditions.QuestsAccepted.All(questFunctions.IsQuestAccepted))
                {
                    logger.LogInformation("Skipping aethernet shortcut, all prequisite quests are accepted");
                    return false;
                }

                if (Task.SkipConditions.AetheryteLocked != null &&
                    !aetheryteFunctions.IsAetheryteUnlocked(Task.SkipConditions.AetheryteLocked.Value))
                {
                    logger.LogInformation("Skipping aethernet shortcut because the target aetheryte is locked");
                    return false;
                }

                if (Task.SkipConditions.AetheryteUnlocked != null &&
                    aetheryteFunctions.IsAetheryteUnlocked(Task.SkipConditions.AetheryteUnlocked.Value))
                {
                    logger.LogInformation("Skipping aethernet shortcut because the target aetheryte is unlocked");
                    return false;
                }
            }

            if (aetheryteFunctions.IsAetheryteUnlocked(Task.From) &&
                aetheryteFunctions.IsAetheryteUnlocked(Task.To))
            {
                uint territoryType = clientState.TerritoryType;
                Vector3 playerPosition = objectTable[0]!.Position;

                // closer to the source
                if (aetheryteData.CalculateDistance(playerPosition, territoryType, Task.From) <
                    aetheryteData.CalculateDistance(playerPosition, territoryType, Task.To))
                {
                    if (aetheryteData.CalculateDistance(playerPosition, territoryType, Task.From) <
                        (Task.From.IsFirmamentAetheryte() ? 11f : 4f))
                    {
                        DoTeleport();
                        return true;
                    }
                    else if (Task.From == EAetheryteLocation.SolutionNine)
                    {
                        logger.LogInformation("Moving to S9 aetheryte");
                        List<Vector3> nearbyPoints =
                        [
                            new(0, 8.442986f, 9),
                            new(9, 8.442986f, 0),
                            new(-9, 8.442986f, 0),
                            new(0, 8.442986f, -9)
                        ];

                        Vector3 closestPoint = nearbyPoints.MinBy(x => Vector3.Distance(playerPosition, x));
                        _moving = true;
                        movementController.NavigateTo(EMovementType.Quest, (uint)Task.From, closestPoint, false, true,
                            0.25f);
                        return true;
                    }
                    else
                    {
                        if (territoryData.CanUseMount(territoryType) &&
                            aetheryteData.CalculateDistance(playerPosition, territoryType, Task.From) > 30 &&
                            !gameFunctions.HasStatusPreventingMount())
                        {
                            _triedMounting = gameFunctions.Mount();
                            if (_triedMounting)
                            {
                                _continueAt = DateTime.Now.AddSeconds(0.5);
                                return true;
                            }
                        }

                        MoveTo();
                        return true;
                    }
                }
            }
            else if (clientState.TerritoryType == aetheryteData.TerritoryIds[Task.To])
            {
                logger.LogWarning(
                    "Aethernet shortcut not unlocked (from: {FromAetheryte}, to: {ToAetheryte}), skipping as we are already in the destination territory",
                    Task.From, Task.To);
            }
            else if (aetheryteFunctions.IsTeleportUnlocked() &&
                     FindFallbackAetheryte(Task.To, aetheryteData.TerritoryIds, aetheryteData.Locations,
                         aetheryteFunctions.IsAetheryteUnlocked) is { } fallback)
            {
                logger.LogInformation(
                    "都市傳送網水晶尚未開通（{From} 已開通={FromUnlocked}、{To} 已開通={ToUnlocked}），改用傳送到同一區的乙太之光 {Fallback}，之後走路過去",
                    Task.From, aetheryteFunctions.IsAetheryteUnlocked(Task.From),
                    Task.To, aetheryteFunctions.IsAetheryteUnlocked(Task.To), fallback);
                _fallbackAetheryte = fallback;
                return true;
            }
            else
            {
                throw new TaskException($"Aethernet shortcut not unlocked (from: {Task.From}, to: {Task.To})");
            }

            return false;
        }

        /// <summary>
        /// 目的地那一區裡、已開通的大型乙太之光，離目的地水晶最近的一座；沒有就回 null。
        /// 只在 <see cref="Start"/> 呼叫一次，不進每幀路徑。
        /// </summary>
        internal static EAetheryteLocation? FindFallbackAetheryte(EAetheryteLocation to,
            IReadOnlyDictionary<EAetheryteLocation, uint> territoryIds,
            IReadOnlyDictionary<EAetheryteLocation, Vector3> locations,
            Func<EAetheryteLocation, bool> isUnlocked)
        {
            if (!territoryIds.TryGetValue(to, out uint targetTerritory))
            {
                return null;
            }

            bool hasTargetPosition = locations.TryGetValue(to, out Vector3 targetPosition);
            return territoryIds
                .Where(x => x.Value == targetTerritory && AetheryteConverter.IsLargeAetheryte(x.Key))
                .Select(x => x.Key)
                .Where(isUnlocked)
                .OrderBy(x => hasTargetPosition && locations.TryGetValue(x, out Vector3 p)
                    ? Vector3.Distance(p, targetPosition)
                    : float.MaxValue)
                .ThenBy(x => (uint)x)
                .Select(x => (EAetheryteLocation?)x)
                .FirstOrDefault();
        }

        private void MoveTo()
        {
            logger.LogInformation("Moving to aethernet shortcut");
            _moving = true;
            float distance = Task.From switch
            {
                var _ when Task.From.IsFirmamentAetheryte() => 4.4f,
                EAetheryteLocation.UldahChamberOfRule => 5f,
                var _ when AetheryteConverter.IsLargeAetheryte(Task.From) => 10.9f,
                var _ => 6.9f
            };

            bool goldSaucerAethernetShard = aetheryteData.IsGoldSaucerAetheryte(Task.From) &&
                                            !AetheryteConverter.IsLargeAetheryte(Task.From);
            movementController.NavigateTo(EMovementType.Quest, (uint)Task.From, aetheryteData.Locations[Task.From],
                false, true, distance,
                goldSaucerAethernetShard ? 5f : null);
        }

        private void DoTeleport()
        {
            logger.LogInformation("Using lifestream to teleport to {Destination}", Task.To);
            _teleportRequests++;
            if (lifestreamIpc.Teleport(Task.To))
            {
                _teleported = true;
                _arrivalWatch = new(Environment.TickCount64, LifestreamIdleGraceMilliseconds, ArrivalLimitMilliseconds);
                return;
            }

            if (_teleportRequests >= MaxTeleportRequests)
            {
                throw new ManualActionRequiredException(
                    $"Lifestream rejected the aethernet teleport to {Task.To} {_teleportRequests} times",
                    "Lifestream did not accept the aethernet teleport to ?? (tried ?? times). Automatic questing has been stopped; use the aethernet yourself, then press Start again.".Loc(
                        GetAethernetName(Task.To), _teleportRequests));
            }

            logger.LogInformation("Lifestream did not accept the teleport to {Destination}, retrying ({Attempt}/{Max})",
                Task.To, _teleportRequests, MaxTeleportRequests);
            _continueAt = DateTime.Now.AddSeconds(2);
        }

        private string GetAethernetName(EAetheryteLocation location)
        {
            Lumina.Excel.Sheets.Aetheryte? row = dataManager.GetExcelSheet<Lumina.Excel.Sheets.Aetheryte>()
                .GetRowOrDefault((uint)location);
            string? name = row?.AethernetName.ValueNullable?.Name.ToString();
            if (string.IsNullOrEmpty(name))
            {
                name = row?.PlaceName.ValueNullable?.Name.ToString();
            }

            return string.IsNullOrEmpty(name) ? location.ToString() : name;
        }

        private ETaskResult WaitForArrival()
        {
            bool inTransition = condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51];
            long now = Environment.TickCount64;
            return _arrivalWatch!.Update(!lifestreamIpc.IsBusy, inTransition, now) switch
            {
                PluginHandoffWatch.EResult.IdleTooLong => throw new ManualActionRequiredException(
                    $"Lifestream is no longer busy but we did not arrive at {Task.To}",
                    "Lifestream finished but you did not arrive at ??. Automatic questing has been stopped; use the aethernet yourself, then press Start again.".Loc(
                        GetAethernetName(Task.To))),
                PluginHandoffWatch.EResult.OverallLimit => throw new ManualActionRequiredException(
                    $"Did not arrive at {Task.To} within {ArrivalLimitMilliseconds / 1000}s of asking Lifestream",
                    "Did not arrive at ?? within ?? seconds of asking Lifestream to teleport. Automatic questing has been stopped; check Lifestream, then press Start again.".Loc(
                        GetAethernetName(Task.To), ArrivalLimitMilliseconds / 1000)),
                _ => ETaskResult.StillRunning,
            };
        }

        public override ETaskResult Update()
        {
            if (DateTime.Now < _continueAt)
            {
                return ETaskResult.StillRunning;
            }

            if (_fallbackAetheryte is { } fallback)
            {
                return UpdateFallbackTeleport(fallback);
            }

            if (_triedMounting)
            {
                if (condition[ConditionFlag.Mounted])
                {
                    _triedMounting = false;
                    MoveTo();
                    return ETaskResult.StillRunning;
                }
                else
                {
                    return ETaskResult.StillRunning;
                }
            }

            if (_moving)
            {
                DateTime movementStartedAt = movementController.MovementStartedAt;
                if (movementStartedAt == DateTime.MaxValue || movementStartedAt.AddSeconds(2) >= DateTime.Now)
                {
                    return ETaskResult.StillRunning;
                }

                if (!movementController.IsPathfinding && !movementController.IsPathRunning)
                {
                    _moving = false;
                }

                return ETaskResult.StillRunning;
            }

            if (!_teleported)
            {
                DoTeleport();
                return ETaskResult.StillRunning;
            }

            if (objectTable[0] == null)
            {
                return ETaskResult.StillRunning;
            }
            Vector3? position = objectTable[0]!.Position;
            if (position == null)
            {
                return ETaskResult.StillRunning;
            }

            if (aetheryteData.IsAirshipLanding(Task.To))
            {
                if (aetheryteData.CalculateAirshipLandingDistance(position.Value, clientState.TerritoryType, Task.To) > 5)
                {
                    return WaitForArrival();
                }
            }
            else if (aetheryteData.IsCityAetheryte(Task.To) || aetheryteData.IsGoldSaucerAetheryte(Task.To))
            {
                if (aetheryteData.CalculateDistance(position.Value, clientState.TerritoryType, Task.To) > 20)
                {
                    return WaitForArrival();
                }
            }
            else
            {
                // some overworld location (e.g. 'Tesselation (Lakeland)' would end up here
                if (clientState.TerritoryType != aetheryteData.TerritoryIds[Task.To])
                {
                    return WaitForArrival();
                }
            }


            return ETaskResult.TaskComplete;
        }

        /// <summary>完成條件只看「到了目的地水晶那一區」；區內剩下的路交給後面的移動工作。</summary>
        private ETaskResult UpdateFallbackTeleport(EAetheryteLocation fallback)
        {
            if (_fallbackTeleportStartedAt == DateTime.MaxValue)
            {
                if (!aetheryteFunctions.CanTeleport(fallback))
                {
                    _continueAt = DateTime.Now.AddSeconds(1);
                    return ETaskResult.StillRunning;
                }

                ProgressContext = InteractionProgressContext.FromActionUseOrDefault(() =>
                    aetheryteFunctions.TeleportAetheryte(fallback));
                if (ProgressContext == null)
                {
                    throw new TaskException($"Unable to teleport to aetheryte {fallback} (aethernet fallback)");
                }

                _fallbackTeleportStartedAt = DateTime.Now;
                _continueAt = DateTime.Now.AddSeconds(8);
                return ETaskResult.StillRunning;
            }

            if (clientState.TerritoryType == aetheryteData.TerritoryIds[Task.To])
            {
                return ETaskResult.TaskComplete;
            }

            // 傳送沒成行（Gil 不足、被打斷又沒被判成中斷）時不要無聲地永遠等下去，退回原本的停下。
            if (DateTime.Now > _fallbackTeleportStartedAt.AddSeconds(45) &&
                !condition[ConditionFlag.BetweenAreas] && !condition[ConditionFlag.BetweenAreas51])
            {
                throw new TaskException($"Aethernet fallback teleport to {fallback} did not arrive in the destination territory");
            }

            return ETaskResult.StillRunning;
        }

        public override bool ShouldInterruptOnDamage()
        {
            return true;
        }
    }
}
