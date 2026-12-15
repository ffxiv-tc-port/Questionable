using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Microsoft.Extensions.Logging;
using System;
namespace Questionable.External;

internal sealed class AutomatonIpc
{
    private readonly ICallGateSubscriber<string, bool> _isTweakEnabled;
    private readonly ILogger<AutomatonIpc> _logger;
    private bool _loggedIpcError;

    public AutomatonIpc(IDalamudPluginInterface pluginInterface, ILogger<AutomatonIpc> logger)
    {
        _logger = logger;
        _isTweakEnabled = pluginInterface.GetIpcSubscriber<string, bool>("Automaton.IsTweakEnabled");
        logger.LogInformation("Automaton auto-snipe enabled: {IsTweakEnabled}", IsAutoSnipeEnabled);
    }

    public bool IsAutoSnipeEnabled
    {
        get
        {
            // 設定視窗「Dependencies」分頁每幀讀一次；沒有提供端時 InvokeFunc 必擲 IpcNotReadyError，先判省掉例外，回傳值相同。
            if (!_isTweakEnabled.HasFunction)
            {
                return false;
            }

            try
            {
                return _isTweakEnabled.InvokeFunc("AutoSnipeQuests");
            }
            // 建構子也讀這裡：Automaton 自己擲的例外（不是 IpcError）漏出去＝插件載入失敗。
            catch(Exception e) when (IpcInvoke.IsSafeIpcFailure(e))
            {
                if (!_loggedIpcError)
                {
                    _loggedIpcError = true;
                    _logger.LogWarning(e, "Could not query automaton for tweak status, probably not installed");
                }
                return false;
            }
        }
    }
}
