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
/// 通知轉到島上:其他程式的 Windows 通知(LINE、Discord、Outlook…)彈出時,島上同時顯示
/// 「[圖示] 程式名稱  標題:內容」約 6 秒,太長就像跑馬燈捲完;點一下展開「通知」分頁。
/// 「通知」分頁就是 Windows 通知中心的內容(Island 只讀取,不另外存),上次看過之後來的算未讀,
/// 收合時膠囊右側顯示未讀數量。分頁裡點一則打開那個程式並移除(跟 Windows 一樣),✕ 只移除。
/// 分頁內容多時,滑鼠停留會往下延伸(<see cref="IIslandTallView"/>)。
/// 可以關掉特定程式、或讓預覽只顯示程式名稱(不顯示內容)。通知內容只留在記憶體,不寫檔、不寫 log。
/// 建議搭配 Windows「勿擾」:右下角安靜,只由島來顯示,不會兩邊一起跳。
/// 效能:有新通知時才讀一次清單(見 <see cref="NotificationSource"/>),以及分頁打開時讀一次;
/// 閒置時只有每 2 秒讀一次 48 bytes 的檔頭(可以關掉)。
/// </summary>
public sealed class NotifyModule : IslandModuleBase, IIslandActivity, IIslandSettingsPage, IIslandSettingsPreview, IIslandExpandAware, IIslandTallView
{
    private static readonly TimeSpan ShowFor = TimeSpan.FromSeconds(6);
    private const int MaxQueue = 5;

    private NotifyOptions _options = new();
    private string _file = "";
    private NotificationSource? _source;
    private readonly Queue<IslandNotification> _queue = new();
    private DispatcherTimer? _next;
    private bool _announcing, _tabVisible;
    private NotifyRow? _row;
    private NotifyCenterView? _view;
    private TextBlock? _status;
    private StackPanel? _apps;

    public override string Id => "notify";
    public override string Title => "通知";
    public override bool EnabledByDefault => false;   // 會讀到所有程式的通知內容,讓使用者自己打開

    internal IslandNotification? Current { get; private set; }
    internal int Waiting => _queue.Count;
    /// <summary>「通知」分頁顯示標題和內容。</summary>
    internal bool ShowContent => _options.ShowContent;
    /// <summary>跳出來的預覽顯示完整訊息;關掉只顯示哪個程式有通知。</summary>
    internal bool PreviewContent => _options.PreviewContent;

    public double WantedHeight => _view?.WantedHeight ?? 0;
    public event EventHandler? WantedHeightChanged;

    /// <summary>通知中心目前的通知(新的在前,已排除關掉的程式)。</summary>
    internal IReadOnlyList<IslandNotification> Center { get; private set; } = [];
    /// <summary>這次打開分頁前最後一次看過的時間(比它新的標成未讀)。</summary>
    internal DateTimeOffset ViewedBefore { get; private set; }
    internal int Unread => Center.Count(n => n.Time > _options.LastViewed);
    internal bool Ready => _source?.Access == UserNotificationListenerAccessStatus.Allowed;

    public event EventHandler? ActivityChanged;
    public bool IsActivityActive => _announcing;

    protected override void OnInitialize()
    {
        _file = Path.Combine(Host.GetModuleDataDirectory(Id), "options.json");
        _options = IslandJson.Load<NotifyOptions>(_file);
        if (_options.LastViewed == default)
        {
            _options.LastViewed = DateTimeOffset.Now;   // 第一次啟用:原本就在通知中心的不算未讀
            IslandJson.Save(_file, _options);
        }
        ViewedBefore = _options.LastViewed;

        _next = new DispatcherTimer(DispatcherPriority.Background, Host.Dispatcher) { Interval = ShowFor };
        _next.Tick += (_, _) => ShowNext();

        _source = new NotificationSource(Host.Dispatcher) { Log = Host.Log, WatchStore = _options.ShowInDnd };
        _source.Arrived += OnArrived;
        Host.Dispatcher.BeginInvoke(async () =>
        {
            await _source.StartAsync();
            SetStatus();
            await RefreshCenterAsync();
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
        _ = RefreshCenterAsync();
    }

    /// <summary>重新讀通知中心,更新分頁和未讀數。</summary>
    internal async Task RefreshCenterAsync()
    {
        if (_source is null || await _source.SnapshotAsync() is not { } all) return;
        Center = all.Where(n => !NotifyLogic.IsMuted(_options.Muted, n.App)).ToList();
        if (_tabVisible) MarkViewed();
        UpdateBadge();
        _view?.Refresh();
    }

    private void UpdateBadge()
    {
        int unread = Unread;
        SetBadge(unread > 0 ? new IslandBadge(unread > 99 ? "99+" : unread.ToString(), NotifyGlyphs.Bell) : null);
    }

    private void MarkViewed()
    {
        var newest = Center.Count > 0 ? Center.Max(n => n.Time) : DateTimeOffset.Now;
        var at = newest > DateTimeOffset.Now ? newest : DateTimeOffset.Now;
        if (at <= _options.LastViewed) return;
        _options.LastViewed = at;
        IslandJson.Save(_file, _options);
        UpdateBadge();
    }

    // 分頁顯示 / 隱藏
    public void OnExpanded()
    {
        _tabVisible = true;
        ViewedBefore = _options.LastViewed;   // 這次打開時,比這個新的顯示未讀小點
        _view?.Refresh();
        _ = RefreshCenterAsync();
        MarkViewed();
    }

    public void OnCollapsed() => _tabVisible = false;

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
        _row ??= new NotifyRow(this);
        // 太長要捲的,顯示時間跟著變長:停一下 + 捲完 + 再停一下
        var scroll = _row.Play();
        var total = MarqueeBox.Lead + scroll + MarqueeBox.Lead;
        var show = scroll > TimeSpan.Zero && total > ShowFor ? total : ShowFor;
        SetAnnouncing(true);
        Host.Announce(Id, show);
        _next.Interval = show;
        _next.Start();
    }

    private void SetAnnouncing(bool on)
    {
        if (_announcing == on) return;
        _announcing = on;
        ActivityChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>點分頁裡的一則:打開那個程式,並從通知中心移除(跟在 Windows 點通知一樣)。</summary>
    internal void Open(IslandNotification n)
    {
        if (n.Aumid is { Length: > 0 } aumid)
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{aumid}") { UseShellExecute = true }); }
            catch (Exception ex) { Host.Log($"通知:打不開 {n.App} {ex.GetType().Name}"); }
        }
        else Host.Log($"通知:{n.App} 沒有可以打開的程式代號");
        Remove(n);
        Host.Collapse();
    }

    /// <summary>移除一則(Windows 通知中心也一起移除)。</summary>
    internal void Remove(IslandNotification n)
    {
        _source?.Remove(n.Id);
        Center = Center.Where(x => x.Id != n.Id).ToList();
        UpdateBadge();
        _view?.Refresh();
    }

    /// <summary>全部清除(只清分頁裡列出的,也就是沒被關掉的程式)。</summary>
    internal void ClearAll()
    {
        foreach (var n in Center) _source?.Remove(n.Id);
        Center = [];
        UpdateBadge();
        _view?.Refresh();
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
    public override FrameworkElement CreateExpandedView()
    {
        if (_view is not null) return _view;
        _view = new NotifyCenterView(this);
        _view.WantedHeightChanged += (_, _) => WantedHeightChanged?.Invoke(this, EventArgs.Empty);
        return _view;
    }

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

        p.Children.Add(IslandSettingsUI.ToggleCard("勿擾時也顯示在島上", "打開 Windows「勿擾」,右下角就不會跳通知,只由島來顯示。想連島都安靜時把這個關掉。",
            _options.ShowInDnd, on => { _options.ShowInDnd = on; IslandJson.Save(_file, _options); if (_source is not null) _source.WatchStore = on; }));

        _apps = new StackPanel();
        p.Children.Add(IslandSettingsUI.Card("要顯示哪些程式", "收到過通知的程式會列在這裡,關掉的就不會出現在島上和「通知」分頁(Windows 原本的通知不受影響)。", _apps, stacked: true));
        RefreshApps();

        p.Children.Add(IslandSettingsUI.Advanced("notify",
            IslandSettingsUI.ToggleCard("預覽時完整顯示訊息", "通知跳出來時顯示完整訊息,太長會像跑馬燈一樣捲過去。關掉後只顯示是哪個程式有通知,例如「LINE 新通知」(旁邊有人時比較安心)。",
                _options.PreviewContent, on => { _options.PreviewContent = on; IslandJson.Save(_file, _options); _row?.Update(); IslandPreview.Invalidate(this); }),
            IslandSettingsUI.ToggleCard("「通知」分頁顯示內容", "關掉後點開的「通知」分頁也只列出程式名稱,不顯示標題和內容。",
                _options.ShowContent, on => { _options.ShowContent = on; IslandJson.Save(_file, _options); _view?.Refresh(); IslandPreview.Invalidate(this); })));

        p.Children.Add(IslandSettingsUI.Caption("「通知」分頁顯示的就是 Windows 通知中心裡的通知;在分頁裡移除或清除,Windows 通知中心也會一起移除。通知內容只留在記憶體,不會存檔或上傳。"));
        return p;
    }

    public IReadOnlyList<PreviewStage> CreatePreviewStages()
    {
        bool full = _options.PreviewContent, content = _options.ShowContent;
        return
        [
            new() { Shape = PreviewShape.Capsule, Center = () => IslandPreview.Text("14:30", 13, bold: true), Seconds = 1.4 },
            new()
            {
                Shape = PreviewShape.Peek,
                Center = () => full
                    ? IslandPreview.Line("\uE8BD", "訊息", "晚點一起吃飯嗎?")
                    : IslandPreview.Line("\uE8BD", "訊息 新通知"),
                Caption = full ? "其他程式的通知顯示在島上,太長會像跑馬燈一樣捲過去" : "只顯示是哪個程式有通知,不露出內容",
                Seconds = 2.6,
            },
            new()
            {
                Shape = PreviewShape.Expanded,
                Center = () => IslandPreview.Panel("通知", IslandPreview.Column(8,
                    content ? IslandPreview.Line("\uE8BD", "訊息", "晚點一起吃飯嗎?") : IslandPreview.Line("\uE8BD", "訊息"),
                    content ? IslandPreview.Line("\uE715", "郵件", "本週會議紀錄") : IslandPreview.Line("\uE715", "郵件")), "時間", "通知", "播放"),
                Caption = content ? "點開「通知」分頁看全部,移除後 Windows 通知中心也一起清掉" : "「通知」分頁只列出程式名稱",
            },
        ];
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
            box.Checked += (_, _) => { _options.Muted.RemoveAll(m => string.Equals(m, app, StringComparison.OrdinalIgnoreCase)); SaveMuted(); };
            box.Unchecked += (_, _) => { if (!NotifyLogic.IsMuted(_options.Muted, app)) _options.Muted.Add(app); SaveMuted(); };
            _apps.Children.Add(box);
        }
    }

    private void SaveMuted()
    {
        IslandJson.Save(_file, _options);
        _ = RefreshCenterAsync();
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
    /// <summary>預覽(跳出來的那一排)顯示完整訊息;false = 只顯示程式名稱。</summary>
    public bool PreviewContent { get; set; } = true;
    /// <summary>「通知」分頁顯示標題和內容。</summary>
    public bool ShowContent { get; set; } = true;
    /// <summary>Windows「勿擾」開著時,島上還是顯示。</summary>
    public bool ShowInDnd { get; set; } = true;
    /// <summary>不要顯示的程式名稱。</summary>
    public List<string> Muted { get; set; } = [];
    /// <summary>收到過通知的程式名稱(設定頁列表用)。</summary>
    public List<string> SeenApps { get; set; } = [];
    /// <summary>最後一次打開「通知」分頁的時間;比它新的算未讀。</summary>
    public DateTimeOffset LastViewed { get; set; }
}

internal static class NotifyGlyphs
{
    public static readonly FontFamily Font = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    public const string Bell = "";
    public const string Close = "";
    public static readonly Brush Gray = Freeze(new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A)));
    public static readonly Brush Hover = Freeze(new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)));

    private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }
}

/// <summary>提示的一排:[圖示] LINE  小明:晚上要吃什麼?  +2。訊息太長時捲動(見 <see cref="MarqueeBox"/>)。點一下由外殼展開到「通知」分頁。</summary>
internal sealed class NotifyRow : Grid
{
    /// <summary>估計捲動時間用的寬度(預設一排 320 扣掉內距);實際更寬時只是捲慢一點。</summary>
    private const double AssumedWidth = 292;

    private readonly NotifyModule _module;
    private readonly MarqueeBox _marquee = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Image _logo = new() { Width = 18, Height = 18, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _glyph = new() { Text = NotifyGlyphs.Bell, FontFamily = NotifyGlyphs.Font, FontSize = 14, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _app = new() { FontSize = 12, Foreground = NotifyGlyphs.Gray, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
    private readonly TextBlock _text = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _more = new() { FontSize = 11, Foreground = NotifyGlyphs.Gray, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };

    public NotifyRow(NotifyModule module)
    {
        _module = module;
        HorizontalAlignment = HorizontalAlignment.Center;
        // [圖示] [程式] [訊息:剩下的寬度,放不下就捲] [+N]
        foreach (var w in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto })
            ColumnDefinitions.Add(new ColumnDefinition { Width = w });
        _marquee.Child = _text;
        SetColumn(_app, 1);
        SetColumn(_marquee, 2);
        SetColumn(_more, 3);
        Cursor = Cursors.Hand;
        _glyph.SetResourceReference(TextBlock.ForegroundProperty, IslandTheme.Accent);
        Children.Add(_logo);
        Children.Add(_glyph);
        Children.Add(_app);
        Children.Add(_marquee);
        Children.Add(_more);
        Update();
    }

    /// <summary>換成目前這則並從頭播放;回傳捲動需要的時間(放得下 = 0)。</summary>
    public TimeSpan Play()
    {
        Update();
        Measure(new Size(AssumedWidth, 34));
        var run = NotifyLogic.ScrollTime(_marquee.OverflowAt(_marquee.DesiredSize.Width));
        _marquee.Restart(run);
        return run;
    }

    public void Update()
    {
        var n = _module.Current;
        if (n is null) return;
        _logo.Source = n.Logo;
        _logo.Visibility = n.Logo is null ? Visibility.Collapsed : Visibility.Visible;
        _glyph.Visibility = n.Logo is null ? Visibility.Visible : Visibility.Collapsed;
        _app.Text = n.App;
        _text.Text = NotifyLogic.Clip(NotifyLogic.Line(n.Title, n.Body, _module.PreviewContent));
        _more.Text = _module.Waiting > 0 ? $"+{_module.Waiting}" : "";
    }
}

/// <summary>「通知」分頁:通知中心的清單,新的在前;未讀的有小點。</summary>
internal sealed class NotifyCenterView : Grid
{
    private readonly NotifyModule _module;
    private readonly StackPanel _items = new();
    private readonly TextBlock _count = new() { FontSize = 12, Foreground = NotifyGlyphs.Gray, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
    private readonly Button _clear;
    private readonly TextBlock _empty;
    private readonly ScrollViewer _scroll;
    private readonly DockPanel _header;

    /// <summary>不用捲動就能看到全部通知需要的高度;沒有通知 = 0。</summary>
    public double WantedHeight => _items.Children.Count == 0 ? 0 : _header.DesiredSize.Height + _items.DesiredSize.Height;
    public event EventHandler? WantedHeightChanged;

    public NotifyCenterView(NotifyModule module)
    {
        _module = module;
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var header = _header = new DockPanel { Margin = new Thickness(0, 0, 0, 4), LastChildFill = false };
        _clear = TextButton("全部清除");
        _clear.Click += (_, _) => _module.ClearAll();
        DockPanel.SetDock(_clear, Dock.Right);
        header.Children.Add(_clear);
        header.Children.Add(_count);
        Children.Add(header);

        _items.SizeChanged += (_, e) => { if (e.HeightChanged) WantedHeightChanged?.Invoke(this, EventArgs.Empty); };
        _scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, Content = _items, Focusable = false };
        SetRow(_scroll, 1);
        Children.Add(_scroll);

        _empty = new TextBlock { FontSize = 12, Foreground = NotifyGlyphs.Gray, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center };
        SetRow(_empty, 1);
        Children.Add(_empty);
        Refresh();
    }

    public void Refresh()
    {
        _items.Children.Clear();
        var list = _module.Center;
        foreach (var n in list) _items.Children.Add(Row(n, unread: n.Time > _module.ViewedBefore));
        _count.Text = list.Count == 0 ? "" : $"{list.Count} 則通知";
        _clear.Visibility = list.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        _empty.Text = _module.Ready ? "沒有通知" : "Windows 沒有允許 Island 讀取通知\n設定 →「通知」看怎麼打開";
        _empty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private FrameworkElement Row(IslandNotification n, bool unread)
    {
        var row = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(6, 5, 4, 5), Background = Brushes.Transparent, Cursor = Cursors.Hand };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        FrameworkElement icon = n.Logo is { } logo
            ? new Image { Source = logo, Width = 20, Height = 20, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) }
            : new TextBlock { Text = NotifyGlyphs.Bell, FontFamily = NotifyGlyphs.Font, FontSize = 15, Foreground = NotifyGlyphs.Gray, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(2, 3, 0, 0) };
        grid.Children.Add(icon);

        var text = new StackPanel();
        var meta = new StackPanel { Orientation = Orientation.Horizontal };
        if (unread)
        {
            var dot = new System.Windows.Shapes.Ellipse { Width = 6, Height = 6, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, IslandTheme.Accent);
            meta.Children.Add(dot);
        }
        meta.Children.Add(new TextBlock { Text = $"{n.App} · {NotifyLogic.When(n.Time, DateTimeOffset.Now)}", FontSize = 11, Foreground = NotifyGlyphs.Gray });
        text.Children.Add(meta);

        if (_module.ShowContent)
        {
            if (n.Title.Length > 0)
                text.Children.Add(new TextBlock { Text = n.Title, FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 1, 0, 0) });
            if (n.Body.Length > 0)
                text.Children.Add(new TextBlock { Text = n.Body, FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(0xC8, 0xC8, 0xC8)), TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 34, LineHeight = 17 });
        }
        else text.Children.Add(new TextBlock { Text = "新通知", FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, Margin = new Thickness(0, 1, 0, 0) });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var close = TextButton(NotifyGlyphs.Close, 9);
        close.FontFamily = NotifyGlyphs.Font;
        close.ToolTip = "移除";
        close.Padding = new Thickness(6, 3, 6, 3);
        close.VerticalAlignment = VerticalAlignment.Top;
        close.Visibility = Visibility.Hidden;
        close.Click += (_, e) => { e.Handled = true; _module.Remove(n); };
        Grid.SetColumn(close, 2);
        grid.Children.Add(close);

        row.Child = grid;
        row.MouseEnter += (_, _) => { row.Background = NotifyGlyphs.Hover; close.Visibility = Visibility.Visible; };
        row.MouseLeave += (_, _) => { row.Background = Brushes.Transparent; close.Visibility = Visibility.Hidden; };
        row.MouseLeftButtonUp += (_, e) =>
        {
            if (e.Handled) return;
            e.Handled = true;
            _module.Open(n);
        };
        return row;
    }

    private static Button TextButton(string text, double size = 11.5)
    {
        var t = new ControlTemplate(typeof(Button));
        var bg = new FrameworkElementFactory(typeof(Border), "Bg");
        bg.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        bg.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        bg.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        bg.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
        t.VisualTree = bg;
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, NotifyGlyphs.Hover, "Bg"));
        hover.Setters.Add(new Setter(Control.ForegroundProperty, Brushes.White));
        t.Triggers.Add(hover);
        return new Button
        {
            Content = text,
            Template = t,
            FontSize = size,
            Foreground = NotifyGlyphs.Gray,
            Padding = new Thickness(8, 3, 8, 3),
            Cursor = Cursors.Hand,
            Focusable = false,
        };
    }
}
