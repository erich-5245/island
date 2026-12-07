using System.IO;

namespace Island.App.Infrastructure;

/// <summary>
/// Island 已經在執行時又被啟動(從開始功能表、捷徑再點一次):新的行程通知舊的打開設定視窗後結束。
/// 用一個具名事件傳「叫一下」,要打開的頁面寫在資料夾裡的小檔案。
/// 等待用 <see cref="ThreadPool.RegisterWaitForSingleObject"/>,平常不佔執行緒、不耗 CPU。
/// </summary>
internal static class SecondLaunch
{
    private const string EventName = @"Local\Island.OpenSettings";
    private static string PageFile => Path.Combine(AppPaths.DataDirectory, "open-settings.txt");

    private static EventWaitHandle? _event;
    private static RegisteredWaitHandle? _wait;

    /// <summary>第二個行程:請正在執行的 Island 打開設定(page = null 或 "" 打開預設頁)。</summary>
    public static void Signal(string? page)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDirectory);
            File.WriteAllText(PageFile, page ?? "");
            AllowSetForegroundWindow(-1);   // 讓正在執行的 Island 可以把設定視窗叫到最前面(使用者剛點了捷徑,前景權在這個行程)
            if (EventWaitHandle.TryOpenExisting(EventName, out var e))
            {
                using (e) e.Set();
            }
        }
        catch (Exception ex)
        {
            Log.Write($"通知正在執行的 Island 失敗:{ex.Message}");
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    /// <summary>第一個行程:收到通知時呼叫 open(在執行緒池上,要自己切回 UI 執行緒)。</summary>
    public static void Listen(Action<string> open)
    {
        try
        {
            _event = new EventWaitHandle(false, EventResetMode.AutoReset, EventName);
            _wait = ThreadPool.RegisterWaitForSingleObject(_event, (_, _) =>
            {
                string page = "";
                try
                {
                    if (File.Exists(PageFile))
                    {
                        page = File.ReadAllText(PageFile).Trim();
                        File.Delete(PageFile);
                    }
                }
                catch { }
                Log.Write($"又被啟動了一次:打開設定{(page.Length > 0 ? $"({page})" : "")}");
                open(page);
            }, null, Timeout.Infinite, executeOnlyOnce: false);
        }
        catch (Exception ex)
        {
            Log.Write($"無法接收「再啟動一次」的通知:{ex.Message}");
        }
    }
}
