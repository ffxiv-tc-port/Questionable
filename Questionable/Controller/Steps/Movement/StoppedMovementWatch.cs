using System;
using System.Numerics;

namespace Questionable.Controller.Steps.Movement;

internal enum EStoppedMovementAction
{
    /// <summary>還在觀察（玩家還在動，或停下還不到 <see cref="StoppedMovementWatch.QuietTime"/>）。</summary>
    Wait,

    /// <summary>玩家手動移動過、已停手：從目前位置重新尋路。</summary>
    ResumeAfterManualMovement,

    /// <summary>原本就有的「中斷了就重新出發一次」。</summary>
    RestartOnce,

    /// <summary>照原本的行為當作這段移動完成。</summary>
    CompleteAsBefore,

    /// <summary>重試／接續都用完：停下自動任務並提示玩家。</summary>
    GiveUp,
}

/// <summary>移動步驟的路徑在離目的地還遠時停了，決定接下來怎麼做。純狀態機：不碰遊戲、不打 IPC。</summary>
/// <remarks>
/// 「手動移動」＝路徑沒在跑、角色卻在位移：vnavmesh 偵測到移動輸入就取消路徑，取消之後還在動的只有玩家自己。
/// 擊退／墜落也會被算成手動，代價只是多用掉一次接續（本來就會重新出發）。
/// 被 Questionable 自己停掉的移動、以及走到 vnavmesh 路徑終點（目的地不在 navmesh 上）照舊：重新出發一次後當作完成。
/// </remarks>
internal sealed class StoppedMovementWatch
{
    internal const float MovementThreshold = 0.3f;
    internal const float PathEndTolerance = 1.5f;
    internal const int MaxManualResumes = 10;
    internal static readonly TimeSpan QuietTime = TimeSpan.FromSeconds(1);

    /// <summary>等不到停手的上限（同 vnavmesh 讓位上限）：移動平台、漂浮、別的插件持續推動角色時不無聲卡住。</summary>
    internal static readonly TimeSpan MaxWaitForStill = TimeSpan.FromSeconds(30);

    private Vector3? _anchor;
    private DateTime _lastMovedAt;
    private bool _sawMovement;
    private DateTime? _waitingSince;

    public int ManualResumes { get; private set; }

    public bool CanRestartOnce { get; private set; }

    public bool SawMovement => _sawMovement;

    /// <summary>最近一次 <see cref="EStoppedMovementAction.GiveUp"/> 是因為等停手超過 <see cref="MaxWaitForStill"/>。</summary>
    public bool WaitTimedOut { get; private set; }

    /// <summary>每個移動步驟開始時呼叫。</summary>
    public void Reset(bool canRestartOnce)
    {
        PathActive();
        ManualResumes = 0;
        CanRestartOnce = canRestartOnce;
        WaitTimedOut = false;
    }

    /// <summary>路徑在算或在跑的每一幀呼叫：清掉這一次停下的觀察。</summary>
    public void PathActive()
    {
        _anchor = null;
        _sawMovement = false;
        _waitingSince = null;
    }

    /// <summary>路徑沒在算也沒在跑的每一幀呼叫。</summary>
    public void Observe(Vector3 position, DateTime now)
    {
        if (_anchor is not { } anchor)
        {
            _anchor = position;
            _lastMovedAt = now;
            return;
        }

        if (Vector3.Distance(position, anchor) > MovementThreshold)
        {
            _anchor = position;
            _lastMovedAt = now;
            _sawMovement = true;
        }
    }

    /// <summary>只在「離目的地還遠、同一個區域、這一步允許重新出發」時呼叫。</summary>
    /// <param name="stoppedByQuestionable">MovementController 已經沒有目的地＝我們自己停的（互動範圍內推不動等）。</param>
    /// <param name="pathEnd">最後一次交給 vnavmesh 的路徑終點；<see langword="null"/>＝不知道。</param>
    public EStoppedMovementAction Decide(DateTime now, bool stoppedByQuestionable, Vector3 position, Vector3? pathEnd)
    {
        if (stoppedByQuestionable)
            return ConsumeRestartOnce();

        if (_anchor == null || now - _lastMovedAt < QuietTime)
        {
            _waitingSince ??= now;
            if (now - _waitingSince.Value < MaxWaitForStill)
                return EStoppedMovementAction.Wait;

            WaitTimedOut = true;
            return EStoppedMovementAction.GiveUp;
        }

        if (_sawMovement)
        {
            if (ManualResumes >= MaxManualResumes)
                return EStoppedMovementAction.GiveUp;

            ManualResumes++;
            PathActive();
            return EStoppedMovementAction.ResumeAfterManualMovement;
        }

        if (pathEnd is { } end && Vector3.Distance(position, end) <= PathEndTolerance)
            return ConsumeRestartOnce();

        if (!CanRestartOnce)
            return EStoppedMovementAction.GiveUp;

        CanRestartOnce = false;
        PathActive();
        return EStoppedMovementAction.RestartOnce;
    }

    private EStoppedMovementAction ConsumeRestartOnce()
    {
        if (!CanRestartOnce)
            return EStoppedMovementAction.CompleteAsBefore;

        CanRestartOnce = false;
        PathActive();
        return EStoppedMovementAction.RestartOnce;
    }
}
