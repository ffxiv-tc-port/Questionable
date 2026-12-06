using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using ECommons.LanguageHelpers;
using Microsoft.Extensions.Logging;
using System;
using System.Linq;
namespace Questionable.Controller.CombatModules;

/// <summary>
/// 用 WrathCombo 的自動循環打任務怪；選目標與靠近照舊由 <see cref="CombatController"/> 做。
/// </summary>
/// <remarks>
/// 本檔契約：只在框架執行緒呼叫。租約只在一場戰鬥期間持有（Start 拿、Stop 交還），
/// 只交還自己拿到的那一把；拿不到或 WrathCombo 不接受＝這場不接手，聊天欄說一次原因。
/// 端點簽章逐字對 WrathCombo <c>Services/IPC/Provider.cs</c>；改簽章要換端點名，不可同名改型別。
/// </remarks>
internal sealed class WrathComboModule : ICombatModule, IDisposable
{
    internal const string WrathInternalName = "WrathCombo";
    internal const string RegisterForLeaseEndpoint = "WrathCombo.RegisterForLease";
    internal const string SetAutoRotationStateEndpoint = "WrathCombo.SetAutoRotationState";
    internal const string SetCurrentJobAutoRotationReadyEndpoint = "WrathCombo.SetCurrentJobAutoRotationReady";
    internal const string ReleaseControlEndpoint = "WrathCombo.ReleaseControl";
    private const string LeaseDisplayName = "Questionable";

    private readonly ILogger<WrathComboModule> _logger;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly Configuration _configuration;
    private readonly IChatGui _chatGui;

    private readonly ICallGateSubscriber<string, string, Guid?> _registerForLease;
    private readonly ICallGateSubscriber<Guid, bool, WrathSetResult> _setAutoRotationState;
    private readonly ICallGateSubscriber<Guid, WrathSetResult> _setCurrentJobAutoRotationReady;
    private readonly ICallGateSubscriber<Guid, object> _releaseControl;

    private readonly WrathLeaseSession _session;

    /// <summary>上一次說過的退回原因；WrathCombo 接手成功後清掉，同一原因不重複說。</summary>
    private string? _lastFallbackNotice;

    public WrathComboModule(
        ILogger<WrathComboModule> logger,
        IDalamudPluginInterface pluginInterface,
        Configuration configuration,
        IChatGui chatGui)
    {
        _logger = logger;
        _pluginInterface = pluginInterface;
        _configuration = configuration;
        _chatGui = chatGui;

        _registerForLease = pluginInterface.GetIpcSubscriber<string, string, Guid?>(RegisterForLeaseEndpoint);
        _setAutoRotationState =
            pluginInterface.GetIpcSubscriber<Guid, bool, WrathSetResult>(SetAutoRotationStateEndpoint);
        _setCurrentJobAutoRotationReady =
            pluginInterface.GetIpcSubscriber<Guid, WrathSetResult>(SetCurrentJobAutoRotationReadyEndpoint);
        _releaseControl = pluginInterface.GetIpcSubscriber<Guid, object>(ReleaseControlEndpoint);

        _session = new WrathLeaseSession(Register, SetAutoRotation, SetJobReady, Release);
    }

    public bool CanHandleFight(CombatController.CombatData combatData)
    {
        return WrathComboRules.CanHandleFight(_configuration.General.CombatModule, IsWrathLoaded);
    }

    public bool Start(CombatController.CombatData combatData)
    {
        WrathStartOutcome outcome = _session.Start(out WrathSetResult detail);
        if (outcome == WrathStartOutcome.Started)
        {
            _lastFallbackNotice = null;
            _logger.LogInformation("WrathCombo auto-rotation engaged with lease {Lease}", _session.Lease);
            return true;
        }

        string reason = outcome switch
        {
            WrathStartOutcome.LeaseRefused =>
                "Wrath Combo refused to give Questionable control (you may have revoked it in Wrath Combo recently)".Loc(),
            WrathStartOutcome.AutoRotationRejected => "Wrath Combo did not turn on auto-rotation (??)".Loc(detail),
            _ => "Wrath Combo could not ready the current job for auto-rotation (??)".Loc(detail),
        };
        _logger.LogInformation("WrathCombo combat module not taking over: {Outcome} ({Detail})", outcome, detail);
        NotifyFallbackOnce(reason);
        return false;
    }

    public bool Stop()
    {
        if (_session.ReleaseOwn())
        {
            _logger.LogInformation("Released WrathCombo lease");
        }

        return true;
    }

    public void Update(IGameObject nextTarget)
    {
    }

    public bool CanAttack(IBattleNpc target)
    {
        return true;
    }

    public void Dispose()
    {
        _session.ReleaseOwn();
    }

    private bool IsWrathLoaded()
    {
        try
        {
            return _registerForLease.HasFunction &&
                   _pluginInterface.InstalledPlugins.Any(x => x.InternalName == WrathInternalName && x.IsLoaded);
        }
        catch (Exception e)
        {
            _logger.LogInformation(e, "Could not check whether WrathCombo is loaded");
            return false;
        }
    }

    private void NotifyFallbackOnce(string reason)
    {
        if (reason == _lastFallbackNotice)
        {
            return;
        }

        _lastFallbackNotice = reason;
        if (_configuration.Notifications.Enabled)
        {
            _chatGui.Print("Wrath Combo is not fighting for Questionable here: ??. Fight yourself or pick another combat module.".Loc(reason),
                CommandHandler.MessageTag, CommandHandler.TagColor);
        }
    }

    // 下面四支把 IPC 失敗（端點不在、型別對不上、對方擲例外）一律收成「沒做到」，不往外擲。
    private Guid? Register()
    {
        try
        {
            return _registerForLease.InvokeFunc(_pluginInterface.InternalName, LeaseDisplayName);
        }
        catch (Exception e)
        {
            _logger.LogInformation(e, "WrathCombo RegisterForLease failed");
            return null;
        }
    }

    private WrathSetResult SetAutoRotation(Guid lease, bool enabled)
    {
        try
        {
            return _setAutoRotationState.InvokeFunc(lease, enabled);
        }
        catch (Exception e)
        {
            _logger.LogInformation(e, "WrathCombo SetAutoRotationState failed");
            return WrathSetResult.IGNORED;
        }
    }

    private WrathSetResult SetJobReady(Guid lease)
    {
        try
        {
            return _setCurrentJobAutoRotationReady.InvokeFunc(lease);
        }
        catch (Exception e)
        {
            _logger.LogInformation(e, "WrathCombo SetCurrentJobAutoRotationReady failed");
            return WrathSetResult.IGNORED;
        }
    }

    private void Release(Guid lease)
    {
        try
        {
            _releaseControl.InvokeAction(lease);
        }
        catch (Exception e)
        {
            // 跟 WrathCombo 同批卸載時對方可能已經不在；租約會隨它卸載一起消失。
            _logger.LogInformation(e, "WrathCombo ReleaseControl failed");
        }
    }
}

/// <summary>數值逐一對 WrathCombo <c>Services/IPC/Enums.cs</c> 的 <c>SetResult</c>。</summary>
internal enum WrathSetResult
{
    IGNORED = -1,
    Okay = 0,
    OkayWorking = 1,
    IPCDisabled = 10,
    InvalidLease = 11,
    BlacklistedLease = 12,
    Duplicate = 13,
    PlayerNotAvailable = 14,
    InvalidConfiguration = 15,
    InvalidValue = 16,
}

internal enum WrathStartOutcome
{
    Started,
    LeaseRefused,
    AutoRotationRejected,
    JobNotReady,
}

internal static class WrathComboRules
{
    /// <summary>沒選 WrathCombo 時不問 <paramref name="isWrathLoaded"/>（列舉已安裝插件會配置）。</summary>
    public static bool CanHandleFight(Configuration.ECombatModule selected, Func<bool> isWrathLoaded) =>
        selected == Configuration.ECombatModule.WrathCombo && isWrathLoaded();

    /// <summary>Duplicate＝這把租約已經是這個值，對我們來說等於成功。</summary>
    public static bool IsAccepted(WrathSetResult result) =>
        result is WrathSetResult.Okay or WrathSetResult.OkayWorking or WrathSetResult.Duplicate;
}

/// <summary>
/// 一場戰鬥的 WrathCombo 租約：拿到、開自動循環、本職業就緒；任何一步不成就交還並回報原因。
/// </summary>
/// <remarks>
/// 不變式：<see cref="Lease"/> 非 null ⇔ 這把是自己拿到、還沒交還的；<see cref="ReleaseOwn"/> 只交還它。
/// WrathCombo 回 InvalidLease＝它已經收回了，丟掉不交還、重拿一次。
/// </remarks>
internal sealed class WrathLeaseSession(
    Func<Guid?> register,
    Func<Guid, bool, WrathSetResult> setAutoRotation,
    Func<Guid, WrathSetResult> setJobReady,
    Action<Guid> release)
{
    public Guid? Lease { get; private set; }

    public WrathStartOutcome Start(out WrathSetResult detail)
    {
        for (int attempt = 0; ; ++attempt)
        {
            Lease ??= register();
            if (Lease is not { } lease)
            {
                detail = WrathSetResult.IGNORED;
                return WrathStartOutcome.LeaseRefused;
            }

            detail = setAutoRotation(lease, true);
            if (detail == WrathSetResult.InvalidLease && attempt == 0)
            {
                Lease = null;
                continue;
            }

            if (!WrathComboRules.IsAccepted(detail))
            {
                DropOrRelease(detail);
                return WrathStartOutcome.AutoRotationRejected;
            }

            detail = setJobReady(lease);
            if (!WrathComboRules.IsAccepted(detail))
            {
                DropOrRelease(detail);
                return WrathStartOutcome.JobNotReady;
            }

            return WrathStartOutcome.Started;
        }
    }

    /// <summary>交還自己手上的租約；沒有就什麼都不做。回是否真的交還了。</summary>
    public bool ReleaseOwn()
    {
        if (Lease is not { } lease)
        {
            return false;
        }

        Lease = null;
        release(lease);
        return true;
    }

    private void DropOrRelease(WrathSetResult result)
    {
        if (result == WrathSetResult.InvalidLease)
        {
            Lease = null;
        }
        else
        {
            ReleaseOwn();
        }
    }
}
