using System.Runtime;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Island.App.Infrastructure;

/// <summary>
/// 大畫面(設定視窗、展開的島)收起來後,把用不到的記憶體還給系統。
/// 這些畫面第一次建立時會多用十幾 MB,關掉後 .NET 不會主動縮小(實測:開過一次設定後一直停在約 78 MB,
/// 加上這個之後回到約 57 MB)。做法:等畫面確實拆掉後做一次壓縮式回收,再請 Windows 把閒置的分頁移出工作集。
/// 效能:回收一次只要幾毫秒(Island 的 .NET 物件只有幾 MB);展開收合造成的回收最多 5 分鐘一次。
/// </summary>
internal static class MemoryTrim
{
    private static readonly TimeSpan MinGap = TimeSpan.FromMinutes(5);
    private static DispatcherTimer? _timer;
    private static DateTime _lastTrimUtc;
    private static bool _forcePending;

    /// <summary>delay 後回收一次。force = 不管距離上次多久都做(關掉設定視窗時用)。</summary>
    public static void Schedule(Dispatcher dispatcher, TimeSpan delay, bool force = false)
    {
        if (!force && !_forcePending && DateTime.UtcNow - _lastTrimUtc < MinGap) return;
        _forcePending |= force;
        _timer ??= CreateTimer(dispatcher);
        _timer.Stop();
        _timer.Interval = delay;
        _timer.Start();
    }

    private static DispatcherTimer CreateTimer(Dispatcher dispatcher)
    {
        var timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle, dispatcher);
        timer.Tick += (_, _) => { timer.Stop(); Trim(); };
        return timer;
    }

    private static void Trim()
    {
        _forcePending = false;
        _lastTrimUtc = DateTime.UtcNow;
        try
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            SetProcessWorkingSetSizeEx(GetCurrentProcess(), -1, -1, 0);
        }
        catch (Exception ex) { Log.Write($"釋放記憶體失敗:{ex.Message}"); }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSizeEx(IntPtr process, nint min, nint max, uint flags);
}
