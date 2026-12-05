namespace Questionable.Controller.Steps.Shared;

/// <summary>
/// 把工作交給別的插件（AutoDuty、Lifestream）之後等結果的出口：對方已經閒下來、結果卻沒出現滿
/// <c>idleGraceMs</c>，或從交出去起超過 <c>overallLimitMs</c>，就該停下讓人處理。
/// 每個工作一個實例；在框架執行緒上每幀呼叫 <see cref="Update"/>，結果出現時呼叫端自己先判完成、不再呼叫。
/// </summary>
internal sealed class PluginHandoffWatch(long startedAtMs, long idleGraceMs, long overallLimitMs)
{
    internal enum EResult
    {
        Waiting,
        IdleTooLong,
        OverallLimit,
    }

    private long? _idleSinceMs;

    /// <param name="otherPluginIdle">對方回報已停下／不忙。</param>
    /// <param name="inTransition">讀取畫面、排隊中：這段期間不算閒置，也不判總上限（讀取畫面一定會結束）。</param>
    public EResult Update(bool otherPluginIdle, bool inTransition, long nowMs)
    {
        if (inTransition)
        {
            _idleSinceMs = null;
            return EResult.Waiting;
        }

        if (otherPluginIdle)
        {
            _idleSinceMs ??= nowMs;
            if (nowMs - _idleSinceMs.Value >= idleGraceMs)
            {
                return EResult.IdleTooLong;
            }
        }
        else
        {
            _idleSinceMs = null;
        }

        return nowMs - startedAtMs >= overallLimitMs ? EResult.OverallLimit : EResult.Waiting;
    }
}
