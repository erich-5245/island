using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace Island.Modules.Notify;

/// <summary>一則通知的重點(只留在記憶體,不寫檔、不寫 log)。</summary>
internal sealed record IslandNotification(uint Id, string App, string? Aumid, string Title, string Body, DateTimeOffset Time, ImageSource? Logo);

/// <summary>
/// 讀 Windows 通知(UserNotificationListener)。
/// 未封裝的桌面程式收不到 NotificationChanged 事件(COMException),也不想每秒輪詢(讀一次約 5 ms CPU),
/// 所以改看通知彈出的那一刻:Windows 跳出通知時,ShellExperienceHost 的通知視窗標題會變成「新通知」,
/// 掛「名稱改變」的 WinEvent,回呼裡先比對視窗屬於 ShellExperienceHost 才處理,事件來了才讀一次清單、找出新的 Id。
/// (SetWinEventHook 指定 ShellExperienceHost 的 pid 時收不到這個事件,實測過,所以掛全部行程再自己過濾;
/// 回呼只做一次 GetWindowThreadProcessId,其他程式改標題時幾乎不花時間。)
/// 「勿擾」開著(或那個程式關掉橫幅)時 Windows 不會彈出通知,連續幾則時第二則也不會再觸發名稱改變,
/// 所以 <see cref="WatchStore"/> 開著時每 2 秒看一次通知資料庫的 WAL 索引檔頭(48 bytes,約 0.1 ms CPU),變了才讀清單。
/// (FileSystemWatcher 對這些檔案不會觸發,實測過。)
/// </summary>
internal sealed class NotificationSource : IDisposable
{
    private const uint EVENT_OBJECT_NAMECHANGE = 0x800C, WINEVENT_OUTOFCONTEXT = 0, WINEVENT_SKIPOWNPROCESS = 2;
    private const string HostProcess = "ShellExperienceHost";
    /// <summary>只讀 WAL 索引檔頭;120 之後是 SQLite 的鎖定區,不要碰。</summary>
    private const int StoreHeadBytes = 48;
    private static readonly string StoreFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\Windows\Notifications\wpndatabase.db-shm");

    private readonly Dispatcher _dispatcher;
    private readonly WinEventProc _proc;
    private readonly List<IntPtr> _hooks = [];
    private readonly HashSet<uint> _seen = [];
    private readonly Dictionary<uint, IslandNotification?> _cache = [];   // 已轉換過的(圖示只載一次)
    private readonly DispatcherTimer _debounce, _retry, _store;
    private readonly byte[] _storeHead = new byte[StoreHeadBytes], _storeNow = new byte[StoreHeadBytes];
    private UserNotificationListener? _listener;
    private Process? _host;
    private uint _hostPid;
    private bool _reading, _again, _disposed;

    /// <summary>新通知(在 UI 執行緒上觸發,舊的在前)。</summary>
    public event Action<IReadOnlyList<IslandNotification>>? Arrived;

    public UserNotificationListenerAccessStatus Access { get; private set; } = UserNotificationListenerAccessStatus.Unspecified;
    public string Status { get; private set; } = "啟動中";
    public Action<string>? Log;

    public NotificationSource(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _proc = OnWinEvent;
        // 通知彈出時標題會連續變幾次,等 400 ms 再讀(這時清單裡一定已經有了)
        _debounce = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(400) };
        _debounce.Tick += (_, _) => { _debounce.Stop(); _ = ReadAsync(); };
        // ShellExperienceHost 還沒起來或重新啟動時,每 30 秒再找一次
        _retry = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromSeconds(30) };
        _retry.Tick += (_, _) => Hook();
        _store = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromSeconds(2) };
        _store.Tick += (_, _) => { if (StoreChanged()) _ = ReadAsync(); };
    }

    /// <summary>Windows 沒有彈出的通知(勿擾、關掉橫幅)也要抓。</summary>
    public bool WatchStore
    {
        get => _watchStore;
        set { _watchStore = value; UpdateStoreTimer(); }
    }
    private bool _watchStore, _started;

    private void UpdateStoreTimer()
    {
        if (_disposed || !_started || !_watchStore) { _store.Stop(); return; }
        StoreChanged();   // 從現在開始比
        _store.Start();
    }

    /// <summary>通知資料庫從上次看之後有沒有寫入。讀不到就當作沒變。</summary>
    private bool StoreChanged()
    {
        try
        {
            using var f = new FileStream(StoreFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
            if (f.ReadAtLeast(_storeNow, StoreHeadBytes, throwOnEndOfStream: false) < StoreHeadBytes) return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        if (_storeNow.AsSpan().SequenceEqual(_storeHead)) return false;
        _storeNow.CopyTo(_storeHead, 0);
        return true;
    }

    public async Task StartAsync()
    {
        try
        {
            _listener = UserNotificationListener.Current;
            Access = await _listener.RequestAccessAsync();
        }
        catch (Exception ex)
        {
            Access = UserNotificationListenerAccessStatus.Denied;
            Status = $"無法讀取通知({ex.GetType().Name})";
            Log?.Invoke($"通知:{Status}");
            return;
        }
        if (Access != UserNotificationListenerAccessStatus.Allowed)
        {
            Status = "Windows 沒有允許讀取通知";
            Log?.Invoke($"通知:存取權 {Access}");
            return;
        }

        // 已經在通知中心的舊通知當作看過,只顯示之後的
        foreach (var n in await ListAsync() ?? []) _seen.Add(n.Id);
        Hook();
        _started = true;
        UpdateStoreTimer();
    }

    private void Hook()
    {
        if (_disposed) return;
        Unhook();
        _host = Process.GetProcessesByName(HostProcess).FirstOrDefault();
        if (_host is null)
        {
            Status = "找不到 Windows 通知元件,稍後再試";
            _retry.Start();
            return;
        }
        _retry.Stop();
        _hostPid = (uint)_host.Id;
        _hooks.Add(SetWinEventHook(EVENT_OBJECT_NAMECHANGE, EVENT_OBJECT_NAMECHANGE, IntPtr.Zero, _proc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS));
        try
        {
            _host.EnableRaisingEvents = true;
            _host.Exited += (_, _) => _dispatcher.BeginInvoke(() => { Status = "Windows 通知元件重新啟動中"; _retry.Start(); });
        }
        catch { /* 拿不到結束通知就靠下一次事件 */ }
        Status = "監看中";
        Log?.Invoke($"通知:開始監看(已有 {_seen.Count} 則舊通知)");
    }

    private void Unhook()
    {
        foreach (var h in _hooks) if (h != IntPtr.Zero) UnhookWinEvent(h);
        _hooks.Clear();
        _host?.Dispose();
        _host = null;
    }

    private void OnWinEvent(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (idObject != 0 || hwnd == IntPtr.Zero) return;   // 只要視窗本身
        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid != _hostPid) return;                        // 只要 Windows 通知元件的視窗
        _debounce.Stop();
        _debounce.Start();
    }

    /// <summary>讀清單、找出沒看過的。讀的期間又有事件就再讀一次。</summary>
    private async Task ReadAsync()
    {
        if (_reading) { _again = true; return; }
        _reading = true;
        try
        {
            do
            {
                _again = false;
                if (await ListAsync() is not { } list) return;   // 讀失敗:這次先不動 _seen,免得舊通知被當成新的
                var fresh = list.Where(n => !_seen.Contains(n.Id)).OrderBy(n => n.CreationTime).ToList();
                // 通知中心清掉的就從 _seen 移除,避免一直長大
                _seen.IntersectWith(list.Select(n => n.Id));
                if (fresh.Count == 0) continue;
                var items = new List<IslandNotification>();
                foreach (var n in fresh)
                {
                    _seen.Add(n.Id);
                    if (await CachedAsync(n) is { } item) items.Add(item);
                }
                if (items.Count > 0) Arrived?.Invoke(items);
            } while (_again);
        }
        catch (Exception ex) { Log?.Invoke($"通知:讀取失敗 {ex.GetType().Name}"); }
        finally { _reading = false; }
    }

    /// <summary>Windows 通知中心目前所有的通知(新的在前);讀不到回傳 null。</summary>
    public async Task<IReadOnlyList<IslandNotification>?> SnapshotAsync()
    {
        if (await ListAsync() is not { } list) return null;
        var ids = list.Select(n => n.Id).ToHashSet();
        foreach (var gone in _cache.Keys.Where(id => !ids.Contains(id)).ToList()) _cache.Remove(gone);
        var result = new List<IslandNotification>();
        foreach (var n in list.OrderByDescending(n => n.CreationTime))
            if (await CachedAsync(n) is { } item) result.Add(item);
        return result;
    }

    /// <summary>從 Windows 通知中心移除(跟在 Windows 裡按 ✕ 一樣)。</summary>
    public void Remove(uint id)
    {
        _cache.Remove(id);
        try { _listener?.RemoveNotification(id); } catch (Exception ex) { Log?.Invoke($"通知:移除失敗 {ex.GetType().Name}"); }
    }

    private async Task<IslandNotification?> CachedAsync(UserNotification n)
    {
        if (_cache.TryGetValue(n.Id, out var hit)) return hit;
        var item = await ConvertAsync(n);
        _cache[n.Id] = item;
        return item;
    }

    private async Task<IReadOnlyList<UserNotification>?> ListAsync()
    {
        if (_listener is null) return null;
        try { return await _listener.GetNotificationsAsync(NotificationKinds.Toast); }
        catch { return null; }
    }

    private static async Task<IslandNotification?> ConvertAsync(UserNotification n)
    {
        string app = "通知";
        string? aumid = null;
        ImageSource? logo = null;
        try
        {
            app = n.AppInfo.DisplayInfo.DisplayName;
            aumid = n.AppInfo.AppUserModelId;
            logo = await LoadLogoAsync(n.AppInfo);
        }
        catch { /* 有些程式拿不到 AppInfo */ }

        var texts = new List<string>();
        try
        {
            var binding = n.Notification.Visual.GetBinding(KnownNotificationBindings.ToastGeneric);
            if (binding is not null) texts.AddRange(binding.GetTextElements().Select(t => t.Text));
        }
        catch { }
        var (title, body) = NotifyLogic.Split(texts);
        if (title.Length == 0 && body.Length == 0) return null;
        return new IslandNotification(n.Id, app, aumid, title, body, n.CreationTime, logo);
    }

    private static async Task<ImageSource?> LoadLogoAsync(Windows.ApplicationModel.AppInfo info)
    {
        try
        {
            var stream = await info.DisplayInfo.GetLogo(new Windows.Foundation.Size(32, 32)).OpenReadAsync();
            using var s = stream.AsStreamForRead();
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 32;
            bmp.StreamSource = s;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    public void Dispose()
    {
        _disposed = true;
        _debounce.Stop();
        _retry.Stop();
        _store.Stop();
        Unhook();
    }

    private delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmod, WinEventProc proc, uint idProcess, uint idThread, uint flags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
}

/// <summary>純函式(方便測試)。</summary>
public static class NotifyLogic
{
    /// <summary>通知的文字元素 → (標題, 內容):第一段是標題,其餘接成一行。</summary>
    public static (string Title, string Body) Split(IEnumerable<string?> texts)
    {
        var parts = texts.Select(OneLine).Where(t => t.Length > 0).ToList();
        if (parts.Count == 0) return ("", "");
        return (parts[0], string.Join(" · ", parts.Skip(1)));
    }

    /// <summary>換行、多餘空白收成一行。</summary>
    public static string OneLine(string? text) =>
        string.IsNullOrWhiteSpace(text) ? "" : string.Join(' ', text.Split((char[])['\r', '\n', '\t', ' '], StringSplitOptions.RemoveEmptyEntries));

    /// <summary>島上一排的文字:不顯示內容時只有「新通知」。</summary>
    public static string Line(string title, string body, bool showContent) =>
        !showContent ? "新通知" : body.Length == 0 ? title : title.Length == 0 ? body : $"{title}:{body}";

    /// <summary>預覽最多顯示幾個字;再長就截斷(完整內容打開那個程式看)。</summary>
    public const int PreviewChars = 160;

    /// <summary>太長的文字截斷並加上「…」。</summary>
    public static string Clip(string text, int max = PreviewChars) =>
        text.Length <= max ? text : text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)] + "…";

    /// <summary>跑馬燈捲完 overflow(DIP)需要多久;放得下就是 0。每秒約 80 DIP(6 個中文字)。</summary>
    public static TimeSpan ScrollTime(double overflow) =>
        overflow < 1 ? TimeSpan.Zero : TimeSpan.FromSeconds(overflow / 80);

    /// <summary>清單上的時間:「剛剛」「5 分鐘前」「14:05」「昨天 14:05」「12/3 14:05」。</summary>
    public static string When(DateTimeOffset time, DateTimeOffset now)
    {
        var t = time.ToLocalTime();
        var n = now.ToLocalTime();
        var ago = n - t;
        if (ago < TimeSpan.FromMinutes(1)) return "剛剛";
        if (ago < TimeSpan.FromHours(1)) return $"{(int)ago.TotalMinutes} 分鐘前";
        if (t.Date == n.Date) return t.ToString("HH:mm");
        if (t.Date == n.Date.AddDays(-1)) return $"昨天 {t:HH:mm}";
        return t.Year == n.Year ? $"{t.Month}/{t.Day} {t:HH:mm}" : $"{t.Year}/{t.Month}/{t.Day}";
    }

    /// <summary>這個程式被使用者關掉了嗎(用名稱比對,不分大小寫)。</summary>
    public static bool IsMuted(IEnumerable<string> muted, string app) =>
        muted.Any(m => string.Equals(m, app, StringComparison.OrdinalIgnoreCase));
}
