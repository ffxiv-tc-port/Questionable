using Dalamud.Plugin.Services;
using Microsoft.Extensions.Logging;
using Questionable.Controller.Steps.Common;
using Questionable.Controller.Steps.Shared;
using Questionable.Data;
using Questionable.Model;
using Questionable.Model.Common;
using Questionable.Model.Questing;
using System.Collections.Generic;
using System.Numerics;
namespace Questionable.Controller.Steps.Movement;

internal static class MoveTo
{
    internal sealed class Factory
    (
        IClientState clientState,
        IObjectTable objectTable,
        AetheryteData aetheryteData,
        TerritoryData territoryData,
        Configuration configuration,
        ILogger<Factory> logger) : ITaskFactory
    {
        public IEnumerable<ITask> CreateAllTasks(Quest quest, QuestSequence sequence, QuestStep step)
        {
            if (step.Position != null)
            {
                return CreateMoveTasks(quest, step, step.Position.Value);
            }
            else if (step is { DataId: not null, StopDistance: not null })
            {
                return [new WaitForNearDataId(step.DataId.Value, step.StopDistance.Value)];
            }
            else if (step is
            {
                InteractionType: EInteractionType.AttuneAetheryte
                or EInteractionType.RegisterFreeOrFavoredAetheryte,
                Aetheryte: { } aetheryteLocation
            })
            {
                return CreateMoveTasks(quest, step, aetheryteData.Locations[aetheryteLocation]);
            }
            else if (step is { InteractionType: EInteractionType.AttuneAethernetShard, AethernetShard: { } aethernetShard })
            {
                return CreateMoveTasks(quest, step, aetheryteData.Locations[aethernetShard]);
            }

            return [];
        }

        private IEnumerable<ITask> CreateMoveTasks(Quest quest, QuestStep step, Vector3 destination)
        {
            if (step.InteractionType == EInteractionType.Jump && step.JumpDestination != null &&
                (objectTable[0]!.Position - step.JumpDestination.Position).Length() <=
                (step.JumpDestination.StopDistance ?? 1f))
            {
                logger.LogInformation("We're at the jump destination, skipping movement");
                yield break;
            }

            // 目標在別張地圖：排一個自動傳送（TargetAetheryte=None），真正要不要傳送由 UseAetheryteShortcut 開始那一幀再判。
            // 步驟自己帶傳送或都市傳送網捷徑時由那些工作負責，不另排。
            if (configuration.General.AutoTeleportToOtherTerritory &&
                clientState.TerritoryType != step.TerritoryId &&
                step is { AetheryteShortcut: null, AethernetShortcut: null })
                yield return new AetheryteShortcut.Task(step, quest.Id, EAetheryteLocation.None, step.TerritoryId);

            yield return new WaitCondition.Task(() => clientState.TerritoryType == step.TerritoryId,
                $"Wait(territory: {territoryData.GetNameAndId(step.TerritoryId)})");

            if (!step.DisableNavmesh)
            {
                yield return new WaitNavmesh.Task();
            }

            yield return new MoveTask(step, destination);

            if (step is { Fly: true, Land: true })
            {
                yield return new LandTask();
            }
        }
    }
}
