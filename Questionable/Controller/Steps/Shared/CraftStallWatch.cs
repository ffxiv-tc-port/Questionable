namespace Questionable.Controller.Steps.Shared;

/// <summary>
/// 製作步驟交給 Artisan 之後的出口：Artisan 一直沒開始做，或做到一半停下而數量仍不夠，就該停下讓人處理
/// （Artisan 放棄或拒絕時只在聊天欄報錯，IPC 不回報給呼叫端）。不分品質要求。
/// 每個製作工作一個實例；在框架執行緒上每幀呼叫 <see cref="Update"/>。
/// </summary>
internal sealed class CraftStallWatch(long startedAtMs)
{
    internal enum EResult
    {
        None,
        NeverStarted,
        StoppedShort,
    }

    /// <summary>Artisan 選配方的逾時是 15 秒；再留餘裕給換職業與排在它前面的工作。</summary>
    public const long NeverStartedMilliseconds = 60_000;

    /// <summary>Artisan 停下之後要持續不夠這麼久才判；收工那一刻背包數量可能還沒更新。</summary>
    public const long SettleMilliseconds = 5_000;

    private bool _sawCrafting;
    private long? _shortSinceMs;

    public EResult Update(bool isCrafting, int owned, int required, long nowMs)
    {
        if (isCrafting)
        {
            _sawCrafting = true;
            _shortSinceMs = null;
            return EResult.None;
        }

        if (owned >= required)
        {
            _shortSinceMs = null;
            return EResult.None;
        }

        if (!_sawCrafting)
        {
            return nowMs - startedAtMs >= NeverStartedMilliseconds ? EResult.NeverStarted : EResult.None;
        }

        _shortSinceMs ??= nowMs;
        return nowMs - _shortSinceMs.Value >= SettleMilliseconds ? EResult.StoppedShort : EResult.None;
    }
}
