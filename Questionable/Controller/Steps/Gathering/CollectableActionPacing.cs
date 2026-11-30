using System;

namespace Questionable.Controller.Steps.Gathering;

/// <summary>
/// 收藏品採集兩個動作之間的節奏：動作間隔至少 <see cref="ActionSpacing"/>，
/// 用了會改變專注狀態的動作後最多等 <see cref="ScrutinyTimeout"/>，等不到就交回呼叫端重算動作（不是放棄）。
/// </summary>
/// <remarks>只在框架執行緒使用；每個任務執行器自己一份（執行器是 transient）。</remarks>
internal sealed class CollectableActionPacing
{
    public static readonly TimeSpan ScrutinyTimeout = TimeSpan.FromSeconds(5);

    /// <summary>採集動作有 2.5 秒的冷卻，提早送會被遊戲拒絕。</summary>
    public static readonly TimeSpan ActionSpacing = TimeSpan.FromMilliseconds(2500);

    internal enum ScrutinyCheck
    {
        NotExpecting,
        Waiting,
        Reached,
        TimedOut,
    }

    private DateTime _expectedSince;
    private DateTime _lastActionAt = DateTime.MinValue;

    public bool? ExpectedScrutiny { get; private set; }

    public bool CanUseAction() => CanUseAction(DateTime.Now);

    internal bool CanUseAction(DateTime now) => now - _lastActionAt >= ActionSpacing;

    /// <param name="expectedScrutiny"><see langword="null"/>＝這個動作不改變專注狀態，不用等。</param>
    public void OnActionUsed(bool? expectedScrutiny) => OnActionUsed(expectedScrutiny, DateTime.Now);

    internal void OnActionUsed(bool? expectedScrutiny, DateTime now)
    {
        _lastActionAt = now;
        _expectedSince = now;
        ExpectedScrutiny = expectedScrutiny;
    }

    /// <returns><see cref="ScrutinyCheck.Reached"/>／<see cref="ScrutinyCheck.TimedOut"/> 之後不再等待，下一次回 <see cref="ScrutinyCheck.NotExpecting"/>。</returns>
    public ScrutinyCheck CheckScrutiny(bool scrutinyActive) => CheckScrutiny(scrutinyActive, DateTime.Now);

    internal ScrutinyCheck CheckScrutiny(bool scrutinyActive, DateTime now)
    {
        if (ExpectedScrutiny == null)
        {
            return ScrutinyCheck.NotExpecting;
        }

        if (scrutinyActive != ExpectedScrutiny)
        {
            if (now - _expectedSince < ScrutinyTimeout)
            {
                return ScrutinyCheck.Waiting;
            }

            ExpectedScrutiny = null;
            return ScrutinyCheck.TimedOut;
        }

        ExpectedScrutiny = null;
        return ScrutinyCheck.Reached;
    }
}
