using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Plugin.Services;
using Microsoft.Extensions.Logging;
using Questionable.Functions;
using Questionable.Model;
using Questionable.Model.Common;
using Questionable.Model.Questing;
using System;
namespace Questionable.Controller.Steps.Interactions;

internal static class Aetheryte
{
    internal sealed class Factory : SimpleTaskFactory
    {
        public override ITask? CreateTask(Quest quest, QuestSequence sequence, QuestStep step)
        {
            if (step.InteractionType != EInteractionType.AttuneAetheryte)
            {
                return null;
            }

            ArgumentNullException.ThrowIfNull(step.Aetheryte);

            return new Attune(step.Aetheryte.Value);
        }
    }

    internal sealed record Attune(EAetheryteLocation AetheryteLocation) : ITask
    {
        public bool ShouldRedoOnInterrupt()
        {
            return true;
        }
        public override string ToString()
        {
            return $"AttuneAetheryte({AetheryteLocation})";
        }
    }

    internal sealed class DoAttune
    (
        AetheryteFunctions aetheryteFunctions,
        GameFunctions gameFunctions,
        ICondition condition,
        ILogger<DoAttune> logger) : RetriedInteractionExecutor<Attune>(condition, logger)
    {
        protected override bool Start()
        {
            if (!aetheryteFunctions.IsAetheryteUnlocked(Task.AetheryteLocation))
            {
                Logger.LogInformation("Attuning to aetheryte {Aetheryte}", Task.AetheryteLocation);
                return true;
            }

            Logger.LogInformation("Already attuned to aetheryte {Aetheryte}", Task.AetheryteLocation);
            return false;
        }

        protected override bool IsDone()
        {
            return aetheryteFunctions.IsAetheryteUnlocked(Task.AetheryteLocation);
        }

        protected override bool Interact()
        {
            return gameFunctions.InteractWith((uint)Task.AetheryteLocation, ObjectKind.Aetheryte);
        }
    }
}
