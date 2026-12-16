using System;
using System.Reflection;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;
using Dalamud.Plugin.Services;
using Microsoft.Extensions.Logging;
namespace Questionable.External;

internal static class IpcInvoke
{
    public static T SafeFunc<T>(Func<T> func, T fallback)
    {
        try
        {
            return func();
        }
        catch (Exception e) when (IsSafeIpcFailure(e))
        {
            return fallback;
        }
    }

    public static T SafeFunc<T>(Func<T> func, T fallback, ILogger logger, string message, params object?[] args)
    {
        try
        {
            return func();
        }
        catch (IpcNotReadyError)
        {
            return fallback;
        }
        catch (Exception e) when (IsSafeIpcFailure(e))
        {
            logger.LogWarning(e, message, args);
            return fallback;
        }
    }

    public static void SafeAction(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e) when (IsSafeIpcFailure(e))
        {
        }
    }

    public static void SafeAction(Action action, ILogger logger, string message, params object?[] args)
    {
        try
        {
            action();
        }
        catch (IpcNotReadyError)
        {
        }
        catch (Exception e) when (IsSafeIpcFailure(e))
        {
            logger.LogWarning(e, message, args);
        }
    }

    /// <summary>
    /// Reads a bool endpoint; on <see cref="IpcError"/> returns false and logs <paramref name="message"/> as a Warning
    /// only the first time (<paramref name="failureLogged"/> stays set afterwards).
    /// </summary>
    public static bool InvokeOrFalse(ICallGateSubscriber<bool> gate, ref bool failureLogged, ILogger logger, string message)
    {
        try
        {
            return gate.InvokeFunc();
        }
        catch(IpcError e)
        {
            if (!failureLogged)
            {
                failureLogged = true;
                logger.LogWarning(e, message);
            }

            return false;
        }
    }

    /// <summary>Runs <paramref name="action"/> on the framework thread, or inline if already on it.</summary>
    public static void TryOnFrameworkThread(IFramework framework, Action action, ILogger? logger = null)
    {
        try
        {
            if (framework.IsInFrameworkUpdateThread)
            {
                action();
                return;
            }

            if (framework.IsFrameworkUnloading)
                return;

            framework.RunOnFrameworkThread(action).GetAwaiter().GetResult();
        }
        catch (Exception e)
        {
            logger?.LogDebug(e, "Game-thread call failed");
        }
    }

    // Subscriber exceptions come back as TargetInvocationException, not IpcError.
    public static bool IsSafeIpcFailure(Exception e) =>
        e is IpcError or TargetInvocationException;
}
