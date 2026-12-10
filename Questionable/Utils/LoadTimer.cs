using System;
using System.Diagnostics;
using System.Runtime;

namespace Questionable.Utils;

/// <summary>
/// 載入期一次性計時：呼叫端執行緒上的耗時、JIT 編譯時間與配置量。
/// 只給載入與重新載入用，不放進每幀路徑。
/// </summary>
internal readonly struct LoadTimer
{
    private readonly long _startTicks;
    private readonly TimeSpan _startJit;
    private readonly long _startBytes;

    private LoadTimer(long startTicks, TimeSpan startJit, long startBytes)
    {
        _startTicks = startTicks;
        _startJit = startJit;
        _startBytes = startBytes;
    }

    public static LoadTimer Start() => new(Stopwatch.GetTimestamp(), JitInfo.GetCompilationTime(currentThread: true),
        GC.GetAllocatedBytesForCurrentThread());

    /// <summary>從開始到現在，格式「12.3 ms（JIT 4.5）／6.7 MB」；JIT 與配置量只算呼叫這個方法的執行緒。</summary>
    public override string ToString()
    {
        double ms = Stopwatch.GetElapsedTime(_startTicks).TotalMilliseconds;
        double jitMs = (JitInfo.GetCompilationTime(currentThread: true) - _startJit).TotalMilliseconds;
        double mb = (GC.GetAllocatedBytesForCurrentThread() - _startBytes) / 1048576.0;
        return $"{ms:F1} ms（JIT {jitMs:F1}）／{mb:F1} MB";
    }
}
