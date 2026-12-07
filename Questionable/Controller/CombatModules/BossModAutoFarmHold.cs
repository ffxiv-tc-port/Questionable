using System;
namespace Questionable.Controller.CombatModules;

internal enum EAutoFarmHoldOutcome
{
    /// <summary>BMR 接受了暫存策略：這場戰鬥 AutoFarm 不選目標、不拉怪。</summary>
    Suspended,

    /// <summary>預設集裡沒有 AutoFarm 模組，本來就不會搶目標。</summary>
    NotInPreset,

    /// <summary>BMR 沒回應、端點不存在或拒絕，而且讀不出預設集內容：可能照舊搶目標。</summary>
    Failed,
}

/// <summary>
/// 任務戰鬥期間把 Questionable 套的 BMR 預設集裡的 AutoFarm「General」軌暫時設成 Passive，
/// 讓目標只由 <see cref="CombatController"/> 決定；BMR 照舊出招、閃避、移動。
/// </summary>
/// <remarks>
/// 只用 BMR 的暫存策略（TransientSettings：不存檔、不改預設集本身），只撤自己設過的那一條軌。
/// 不變式：<see cref="HeldPreset"/> 非 null ⇔ 那個預設集上有本類別設的暫存策略、還沒撤。
/// </remarks>
internal sealed class BossModAutoFarmHold(
    Func<string, string, string, string, bool> addTransient,
    Func<string, string, string, bool> clearTransient,
    Func<string, string, bool?> presetHasModule)
{
    internal const string ModuleType = "BossMod.Autorotation.MiscAI.AutoFarm";
    internal const string GeneralTrack = "General";
    internal const string PassiveOption = "Passive";

    public string? HeldPreset { get; private set; }

    public EAutoFarmHoldOutcome Hold(string preset)
    {
        if (HeldPreset != null && !string.Equals(HeldPreset, preset, StringComparison.OrdinalIgnoreCase))
        {
            Release();
        }

        if (addTransient(preset, ModuleType, GeneralTrack, PassiveOption))
        {
            HeldPreset = preset;
            return EAutoFarmHoldOutcome.Suspended;
        }

        return presetHasModule(preset, ModuleType) == false
            ? EAutoFarmHoldOutcome.NotInPreset
            : EAutoFarmHoldOutcome.Failed;
    }

    /// <summary>撤掉自己設的暫存策略；沒設過就什麼都不做。回是否真的撤了。</summary>
    public bool Release()
    {
        if (HeldPreset is not { } preset)
        {
            return false;
        }

        HeldPreset = null;
        clearTransient(preset, ModuleType, GeneralTrack);
        return true;
    }
}
