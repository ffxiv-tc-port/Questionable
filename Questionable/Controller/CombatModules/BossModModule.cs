using Dalamud.Game.ClientState.Objects.Types;
using Microsoft.Extensions.Logging;
using Questionable.External;
using System;
namespace Questionable.Controller.CombatModules;

internal sealed class BossModModule : ICombatModule, IDisposable
{
    private const string OwnerLogTag = "[CombatTargetOwner]";

    private readonly BossModIpc _bossModIpc;
    private readonly Configuration _configuration;
    private readonly ILogger<BossModModule> _logger;
    private readonly BossModAutoFarmHold _autoFarmHold;

    /// <summary>自己設過 BMR 預設、還沒清掉；卸載時只在這種情況才打 ClearPreset（跟 BMR 同批卸載時對方可能已經不在）。</summary>
    private bool _presetSet;

    /// <summary>上一次記過的「BMR 選目標」狀態；同一結果不重複記。</summary>
    private EAutoFarmHoldOutcome? _lastLoggedOutcome;

    public BossModModule(ILogger<BossModModule> logger, BossModIpc bossModIpc, Configuration configuration)
    {
        _logger = logger;
        _bossModIpc = bossModIpc;
        _configuration = configuration;
        _autoFarmHold = new BossModAutoFarmHold(
            bossModIpc.TryAddTransientStrategy,
            bossModIpc.TryClearTransientStrategy,
            bossModIpc.PresetHasModule);
    }

    public bool CanHandleFight(CombatController.CombatData combatData)
    {
        if (_configuration.General.CombatModule != Configuration.ECombatModule.BossMod)
        {
            return false;
        }

        return _bossModIpc.IsSupported();
    }

    public bool Start(CombatController.CombatData combatData)
    {
        // BossModIpc logs the underlying IPC error itself and reports failure via the return
        // value, so that a missing/incompatible BossMod degrades gracefully instead of
        // aborting the whole task queue. Returning false here keeps the honest signal that
        // combat is *not* being handled.
        if (_bossModIpc.SetPreset(BossModIpc.EPreset.Overworld))
        {
            _presetSet = true;
            HoldAutoFarmTargeting(BossModIpc.GetPresetName(BossModIpc.EPreset.Overworld));
            return true;
        }

        _logger.LogWarning("Could not start combat");
        return false;
    }

    /// <summary>任務戰鬥的目標由 <see cref="CombatController"/> 決定；BMR 的 AutoFarm 選目標會每幀改回去。</summary>
    private void HoldAutoFarmTargeting(string preset)
    {
        EAutoFarmHoldOutcome outcome = _autoFarmHold.Hold(preset);
        if (outcome == _lastLoggedOutcome)
        {
            return;
        }

        _lastLoggedOutcome = outcome;
        switch (outcome)
        {
            case EAutoFarmHoldOutcome.Suspended:
                _logger.LogInformation(
                    "{Tag} 任務戰鬥：目標由 Questionable 決定，BMR 自動選目標已暫停（預設集「{Preset}」的 AutoFarm 暫時設成不動作，戰鬥結束恢復）",
                    OwnerLogTag, preset);
                break;
            case EAutoFarmHoldOutcome.NotInPreset:
                _logger.LogInformation(
                    "{Tag} 任務戰鬥：目標由 Questionable 決定；BMR 預設集「{Preset}」沒有 AutoFarm 模組，不必暫停",
                    OwnerLogTag, preset);
                break;
            default:
                _logger.LogInformation(
                    "{Tag} 任務戰鬥：無法暫停 BMR 自動選目標（BMR 沒回應、版本沒有暫存策略端點，或讀不到預設集「{Preset}」），BMR 可能會跟 Questionable 搶目標",
                    OwnerLogTag, preset);
                break;
        }
    }

    public bool Stop()
    {
        if (_autoFarmHold.Release())
        {
            _lastLoggedOutcome = null;
            _logger.LogInformation("{Tag} 任務戰鬥結束：BMR 自動選目標已恢復", OwnerLogTag);
        }

        _presetSet = false;
        if (_bossModIpc.ClearPreset())
        {
            return true;
        }

        _logger.LogWarning("Could not turn off combat");
        return false;
    }

    public void Update(IGameObject gameObject)
    {
    }

    public bool CanAttack(IBattleNpc target)
    {
        return true;
    }

    public void Dispose()
    {
        if (_presetSet || _autoFarmHold.HeldPreset != null)
        {
            Stop();
        }
    }
}
