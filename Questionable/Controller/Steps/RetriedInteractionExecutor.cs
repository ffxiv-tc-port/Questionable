using Dalamud.Plugin.Services;
using Microsoft.Extensions.Logging;

namespace Questionable.Controller.Steps;

/// <summary>
/// 「完成前反覆跟同一個物件互動」的執行器：每幀先看 <see cref="IsDone"/>，未完成才照 <see cref="InteractionRetry"/> 的節奏呼叫 <see cref="Interact"/>。
/// 受傷一律中斷。
/// </summary>
internal abstract class RetriedInteractionExecutor<T>(ICondition condition, ILogger logger) : TaskExecutor<T>
    where T : class, ITask
{
    private readonly InteractionRetry _retry = new();

    protected ILogger Logger { get; } = logger;

    protected abstract bool IsDone();

    /// <returns>這次真的送出了互動（交給 <see cref="InteractionRetry.OnTried(bool)"/>）。</returns>
    protected abstract bool Interact();

    public sealed override ETaskResult Update()
    {
        if (IsDone())
        {
            return ETaskResult.TaskComplete;
        }

        if (_retry.ShouldSend(condition, Logger, Task))
        {
            bool sent = false;
            ProgressContext = InteractionProgressContext.FromActionUseOrDefault(() => sent = Interact());
            _retry.OnTried(sent);
        }

        return ETaskResult.StillRunning;
    }

    public sealed override bool ShouldInterruptOnDamage()
    {
        return true;
    }
}
