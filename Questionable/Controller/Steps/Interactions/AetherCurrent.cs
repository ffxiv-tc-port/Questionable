using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Plugin.Services;
using Microsoft.Extensions.Logging;
using Questionable.Data;
using Questionable.Functions;
using Questionable.Model;
using Questionable.Model.Questing;
using System;
namespace Questionable.Controller.Steps.Interactions;

internal static class AetherCurrent
{
    internal sealed class Factory
    (
        AetherCurrentData aetherCurrentData,
        IChatGui chatGui) : SimpleTaskFactory
    {
        public override ITask? CreateTask(Quest quest, QuestSequence sequence, QuestStep step)
        {
            if (step.InteractionType != EInteractionType.AttuneAetherCurrent)
            {
                return null;
            }

            ArgumentNullException.ThrowIfNull(step.DataId);
            ArgumentNullException.ThrowIfNull(step.AetherCurrentId);

            if (!aetherCurrentData.IsValidAetherCurrent(step.TerritoryId, step.AetherCurrentId.Value))
            {
                chatGui.PrintError(
                    $"Aether current with id {step.AetherCurrentId} is referencing an invalid aether current, will skip attunement",
                    CommandHandler.MessageTag, CommandHandler.TagColor);
                return null;
            }

            return new Attune(step.DataId.Value, step.AetherCurrentId.Value);
        }
    }

    internal sealed record Attune(uint DataId, uint AetherCurrentId) : ITask
    {
        public bool ShouldRedoOnInterrupt()
        {
            return true;
        }
        public override string ToString()
        {
            return $"AttuneAetherCurrent({AetherCurrentId})";
        }
    }

    internal sealed class DoAttune
    (
        GameFunctions gameFunctions,
        ICondition condition,
        ILogger<DoAttune> logger) : RetriedInteractionExecutor<Attune>(condition, logger)
    {
        protected override bool Start()
        {
            if (!gameFunctions.IsAetherCurrentUnlocked(Task.AetherCurrentId))
            {
                Logger.LogInformation("Attuning to aether current {AetherCurrentId} / {DataId}", Task.AetherCurrentId,
                    Task.DataId);
                return true;
            }

            Logger.LogInformation("Already attuned to aether current {AetherCurrentId} / {DataId}",
                Task.AetherCurrentId,
                Task.DataId);
            return false;
        }

        protected override bool IsDone()
        {
            return gameFunctions.IsAetherCurrentUnlocked(Task.AetherCurrentId);
        }

        protected override bool Interact()
        {
            return gameFunctions.InteractWith(Task.DataId, ObjectKind.EventObj);
        }
    }
}
