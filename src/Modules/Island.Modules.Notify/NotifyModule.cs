using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Island.Core;
using Windows.UI.Notifications.Management;

namespace Island.Modules.Notify;

/// <summary>
/// 通知轉到島上(原型):其他程式的 Windows 通知(LINE、Discord、Outlook…)彈出時,島上同時顯示
/// 「[圖示] 程式名稱 · 標題 / 內容第一行」約 6 秒,點一下打開那個程式。
/// 可以關掉特定程式、或只顯示程式名稱(不顯示內容)。通知內容只留在記憶體,不寫檔、不寫 log。
/// 效能:只在 Windows 彈出通知的那一刻讀一次清單(見 <see cref="NotificationSource"/>),閒置時不做任何事。
/// </summary>
public sealed class NotifyModule : IslandModuleBase, IIslandActivity, IIslandSettingsPage
{
    private static readonly TimeSpan ShowFor = TimeSpan.FromSeconds(6);
    private const int MaxQueue = 5;

    private NotifyOptions _options = new();
    private string _file = "";
    private NotificationSource? _source;
    private readonly Queue<IslandNotification> _queue = new();
    private DispatcherTimer? _next;
    private bool _announcing;
    private NotifyRow? _row;
    private TextBlock? _status;
    private StackPanel? _apps;

    public override string Id => "notify";
    public override string Title => "通知";
    public override bool EnabledByDefault => false;   // 會讀到所有程式的通知內容,讓使用者自己打開

    internal IslandNotification? Current { get; private set; }
    internal int Waiting => _queue.Count;
    internal bool ShowContent => _options.ShowContent;

    public event EventHandler? ActivityChanged;
    public bool IsActivityActive => _announcing;

    protected override void OnInitialize()
    {
        _file = Path.Combine(Host.GetModuleDataDirectory(Id), "options.json");
        _options = IslandJson.Load<NotifyOptions>(_file);

        _next = new DispatcherTimer(DispatcherPriority.Background, Host.Dispatcher) { Interval = ShowFor };
        _next.Tick += (_, _) => ShowNext();

        _source = new NotificationSource(Host.Dispatcher) { Log = Host.Log };
        _source.Arrived += OnArrived;
        Host.Dispatcher.BeginInvoke(async () =>
        {
            await _source.StartAsync();
            SetStatus();
        });
    }

    private void OnArrived(IReadOnlyList<IslandNotification> items)
    {
        foreach (var n in items)
        {
            Remember(n.App);
            if (NotifyLogic.IsMuted(_options.Muted, n.App)) continue;
            Host.Log($"通知:{n.App}");   // 只記程式名稱,不記內容
            _queue.Enqueue(n);
            while (_queue.Count > MaxQueue) _queue.Dequeue();   // 一次來太多只留最新幾則
        }
        if (!_announcing) ShowNext();
        else _row?.Update();
    }

    /// <summary>顯示佇列裡的下一則;沒有了就收起來。</summary>
    private void ShowNext()
    {
        _next!.Stop();
        if (_queue.Count == 0)
        {
            Current = null;
            SetAnnouncing(false);
            return;
        }
        Current = _queue.Dequeue();
        _row?.Update();
        SetAnnouncing(true);
        Host.Announce(Id, ShowFor);
        _next.Start();
    }

    private void SetAnnouncing(bool on)
    {
        if (_announcing == on) return;
        _announcing = on;
        ActivityChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>點提示:打開發出通知的程式,並收起提示。</summary>
    internal void OpenCurrent()
    {
        var n = Current;
        _queue.Clear();
        ShowNext();
        if (n?.Aumid is not { Length: > 0 } aumid) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{aumid}") { UseShellExecute = true }); }
        catch (Exception ex) { Host.Log($"通知:打不開 {n.App} {ex.GetType().Name}"); }
    }

    /// <summary>記住出現過的程式(設定頁列出來讓使用者關掉)。</summary>
    private void Remember(string app)
    {
        if (_options.SeenApps.Any(a => string.Equals(a, app, StringComparison.OrdinalIgnoreCase))) return;
        _options.SeenApps.Add(app);
        IslandJson.Save(_file, _options);
        RefreshApps();
    }

    public FrameworkElement CreateActivityView() => _row ??= new NotifyRow(this);

    // ── 設定頁 ──
    public string SettingsTitle => "通知";

    public FrameworkElement CreateSettingsView()
    {
        var p = new StackPanel();
        _status = IslandSettingsUI.Caption("");
        var open = IslandSettingsUI.Button("開啟 Windows 通知設定", () => OpenUri("ms-settings:notifications"));
        open.HorizontalAlignment = HorizontalAlignment.Left;
        open.Margin = new Thickness(0, 10, 0, 0);
        p.Children.Add(IslandSettingsUI.Card("狀態", null, new StackPanel { Children = { _status, open } }, stacked: true));
        SetStatus();

        p.Children.Add(IslandSettingsUI.ToggleCard("顯示通知內容", "關掉後島上只顯示「LINE · 新通知」這樣的程式名稱,不顯示標題和內容(旁邊有人時比較安心)。",
            _options.ShowContent, on => { _options.ShowContent = on; IslandJson.Save(_file, _options); _row?.Update(); }));

        _apps = new StackPanel();
        p.Children.Add(IslandSettingsUI.Card("要顯示哪些程式", "收到過通知的程式會列在這裡,關掉的就不會出現在島上(Windows 原本的通知不受影響)。", _apps, stacked: true));
        RefreshApps();

        p.Children.Add(IslandSettingsUI.Caption("Windows「勿擾」開著時通知不會彈出,島上也不會顯示。通知內容只留在記憶體,不會存檔或上傳。這是原型功能,之後可能會調整。"));
        return p;
    }

    private void SetStatus()
    {
        if (_status is null || _source is null) return;
        _status.Text = _source.Access == UserNotificationListenerAccessStatus.Denied
            ? "Windows 沒有允許 Island 讀取通知:到「設定 → 隱私權與安全性 → 通知」打開「允許應用程式存取您的通知」。"
            : _source.Status;
    }

    private void RefreshApps()
    {
        if (_apps is null) return;
        _apps.Children.Clear();
        if (_options.SeenApps.Count == 0)
        {
            _apps.Children.Add(IslandSettingsUI.Caption("還沒有收到過通知。"));
            return;
        }
        foreach (var app in _options.SeenApps.OrderBy(a => a, StringComparer.CurrentCulture))
        {
            var box = new CheckBox
            {
                Content = app,
                IsChecked = !NotifyLogic.IsMuted(_options.Muted, app),
                Foreground = Brushes.White,
                Margin = new Thickness(0, 3, 0, 3),
            };
            box.Checked += (_, _) => { _options.Muted.RemoveAll(m => string.Equals(m, app, StringComparison.OrdinalIgnoreCase)); IslandJson.Save(_file, _options); };
            box.Unchecked += (_, _) => { if (!NotifyLogic.IsMuted(_options.Muted, app)) _options.Muted.Add(app); IslandJson.Save(_file, _options); };
            _apps.Children.Add(box);
        }
    }

    private static void OpenUri(string uri)
    {
        try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); } catch { }
    }

    public override void Dispose()
    {
        _next?.Stop();
        _source?.Dispose();
        base.Dispose();
    }
}

internal sealed class NotifyOptions
{
    public bool ShowContent { get; set; } = true;
    /// <summary>不要顯示的程式名稱。</summary>
    public List<string> Muted { get; set; } = [];
    /// <summary>收到過通知的程式名稱(設定頁列表用)。</summary>
    public List<string> SeenApps { get; set; } = [];
}

/// <summary>提示的一排:[圖示] LINE · 小明:晚上要吃什麼?</summary>
internal sealed class NotifyRow : StackPanel
{
    private static readonly Brush Gray = Freeze(new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A)));
    private readonly NotifyModule _module;
    private readonly Image _logo = new() { Width = 18, Height = 18, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _glyph = new() { Text = "", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 14, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _app = new() { FontSize = 12, Foreground = Gray, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
    private readonly TextBlock _text = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 340 };
    private readonly TextBlock _more = new() { FontSize = 11, Foreground = Gray, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };

    public NotifyRow(NotifyModule module)
    {
        _module = module;
        Orientation = Orientation.Horizontal;
        HorizontalAlignment = HorizontalAlignment.Center;
        Background = Brushes.Transparent;   // 整排都能點
        Cursor = Cursors.Hand;
        _glyph.SetResourceReference(TextBlock.ForegroundProperty, IslandTheme.Accent);
        Children.Add(_logo);
        Children.Add(_glyph);
        Children.Add(_app);
        Children.Add(_text);
        Children.Add(_more);
        MouseLeftButtonUp += (_, e) => { e.Handled = true; _module.OpenCurrent(); };
        Update();
    }

    public void Update()
    {
        var n = _module.Current;
        if (n is null) return;
        _logo.Source = n.Logo;
        _logo.Visibility = n.Logo is null ? Visibility.Collapsed : Visibility.Visible;
        _glyph.Visibility = n.Logo is null ? Visibility.Visible : Visibility.Collapsed;
        _app.Text = n.App;
        if (!_module.ShowContent) _text.Text = "新通知";
        else _text.Text = n.Body.Length == 0 ? n.Title : $"{n.Title}:{n.Body}";
        ToolTip = _module.ShowContent && n.Body.Length > 0 ? $"{n.Title}\n{n.Body}" : null;
        _more.Text = _module.Waiting > 0 ? $"+{_module.Waiting}" : "";
    }

    private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }
}
