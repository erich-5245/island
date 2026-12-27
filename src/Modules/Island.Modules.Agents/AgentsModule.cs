using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Island.Core;

namespace Island.Modules.Agents;

/// <summary>
/// AI 代理狀態:顯示哪些 Claude 對話正在跑、跑了多久。
/// 資料來源是 Claude 自己寫的 ~/.claude/sessions/&lt;pid&gt;.json(用 FileSystemWatcher 監看,閒置時不輪詢)。
/// 「做完了」交給 Claude 桌面版本來就會發的通知,這裡不再跳出,只在分頁裡用灰色列出最近做完的。
/// 隱私:log 只記數量,不記對話名稱;從不讀對話內容。
/// </summary>
public sealed class AgentsModule : IslandModuleBase, IIslandActivity, IIslandCompact, IIslandExpandAware
{
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan RunningTick = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RetrySetup = TimeSpan.FromMinutes(5);

    private readonly AgentBoard _board = new();
    private FileSystemWatcher? _watcher;
    private DispatcherTimer? _debounce;
    private DispatcherTimer? _tick;
    private string _dir = "";
    private int _scanVersion;
    private bool _wasActive;
    private AgentActivityRow? _row;
    private AgentCompact? _compact;
    private AgentsView? _view;

    public override string Id => "agents";
    public override string Title => "代理";

    public IReadOnlyList<AgentSession> Running => _board.Running;
    public IReadOnlyList<AgentDone> RecentDone => _board.RecentDone(DateTime.Now);

    public event EventHandler? ActivityChanged;
    public bool IsActivityActive => _board.Running.Count > 0;
    public bool IsCompactRelevant => _board.Running.Count > 0;

    protected override void OnInitialize()
    {
        _dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "sessions");
        _debounce = new DispatcherTimer(DispatcherPriority.Background, Host.Dispatcher) { Interval = Debounce };
        _debounce.Tick += (_, _) => { _debounce.Stop(); Scan(); };
        // 有對話在跑時才每分鐘看一次(更新「跑了幾分鐘」,也抓到當掉沒清掉狀態檔的對話);沒找到資料夾時改成每 5 分鐘找一次
        _tick = new DispatcherTimer(DispatcherPriority.Background, Host.Dispatcher) { Interval = RunningTick };
        _tick.Tick += (_, _) => { if (_watcher is null) TryWatch(); Scan(); };
        TryWatch();
        Scan();
    }

    private void TryWatch()
    {
        if (_watcher is not null || !Directory.Exists(_dir)) return;
        try
        {
            _watcher = new FileSystemWatcher(_dir, "*.json")
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
                InternalBufferSize = 8192,
            };
            FileSystemEventHandler on = (_, _) => Kick();
            _watcher.Created += on;
            _watcher.Changed += on;
            _watcher.Deleted += on;
            _watcher.Renamed += (_, _) => Kick();
            _watcher.Error += (_, _) => Kick();
            _watcher.EnableRaisingEvents = true;
            Host.Log("代理:監看 Claude 狀態檔");
        }
        catch (Exception ex)
        {
            _watcher?.Dispose();
            _watcher = null;
            Host.Log($"代理:無法監看狀態檔:{ex.Message}");
        }
    }

    /// <summary>檔案變了:等一下再讀(Claude 一次會連寫好幾下)。可從任何執行緒呼叫。</summary>
    private void Kick() => Host.Dispatcher.BeginInvoke(() => { _debounce!.Stop(); _debounce.Start(); });

    private async void Scan()
    {
        int version = ++_scanVersion;
        var dir = _dir;
        List<AgentSession> sessions;
        try { sessions = await Task.Run(() => ReadAll(dir)); }
        catch (Exception ex) { Host.Log($"代理:讀取失敗:{ex.Message}"); return; }
        if (version != _scanVersion) return;

        int before = _board.Running.Count;
        bool changed = _board.Update(sessions, DateTime.Now);
        if (before != _board.Running.Count) Host.Log($"代理:執行中 {_board.Running.Count} 個");

        if (_board.Running.Count > 0 || _watcher is null)
        {
            _tick!.Interval = _watcher is null ? RetrySetup : RunningTick;
            if (!_tick.IsEnabled) _tick.Start();
        }
        else _tick!.Stop();

        if (changed || _wasActive != IsActivityActive) Refresh();
    }

    /// <summary>讀所有狀態檔,只留下程序還活著的。</summary>
    internal static List<AgentSession> ReadAll(string dir)
    {
        var list = new List<AgentSession>();
        if (!Directory.Exists(dir)) return list;
        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            string json;
            try
            {
                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (fs.Length > 64 * 1024) continue;
                using var sr = new StreamReader(fs);
                json = sr.ReadToEnd();
            }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            if (AgentSession.Parse(json) is { } s && IsAlive(s)) list.Add(s);
        }
        return list;
    }

    private static bool IsAlive(AgentSession s)
    {
        Process p;
        try { p = Process.GetProcessById(s.Pid); }
        catch (ArgumentException) { return false; }   // 程序已經不在
        using (p)
        {
            try
            {
                if (p.HasExited) return false;
                if (s.ProcStart <= 0) return true;
                // pid 被別的程式重複使用:啟動時間對不上(容許 5 秒誤差)
                return Math.Abs(p.StartTime.ToFileTimeUtc() - s.ProcStart) < 50_000_000;
            }
            catch { return true; }   // 讀不到啟動時間就當作還活著
        }
    }

    private void Refresh()
    {
        _row?.Update();
        _compact?.Update();
        _view?.Refresh();
        int n = _board.Running.Count;
        SetBadge(n > 0 ? new IslandBadge(n.ToString(), "\uE99A") : null);   // 機器人
        if (_wasActive != IsActivityActive)
        {
            _wasActive = IsActivityActive;
            ActivityChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>跳回那個對話(只有 Claude 桌面版的對話有代號)。</summary>
    public void Open(string? hostSessionId)
    {
        if (hostSessionId is null || !AgentSession.IsValidHostId(hostSessionId)) return;
        try
        {
            Process.Start(new ProcessStartInfo($"claude://code/continue?session={hostSessionId}") { UseShellExecute = true });
            Host.Collapse();
        }
        catch (Exception ex) { Host.Log($"代理:打不開對話:{ex.Message}"); }
    }

    public FrameworkElement CreateActivityView() => _row ??= new AgentActivityRow(this);
    public FrameworkElement CreateCompactView() => _compact ??= new AgentCompact(this);
    public override FrameworkElement CreateExpandedView() => _view ??= new AgentsView(this);

    public void OnExpanded() => Scan();
    public void OnCollapsed() { }

    public override void Dispose()
    {
        _debounce?.Stop();
        _tick?.Stop();
        _watcher?.Dispose();
        base.Dispose();
    }
}

internal static class AgentUi
{
    public static readonly Brush Gray = Freeze(new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A)));
    public static readonly Brush Line = Freeze(new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)));
    public static readonly Brush Hover = Freeze(new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF)));

    private static Brush Freeze(Brush b) { b.Freeze(); return b; }

    public static TextBlock Text(double size, Brush fg, bool bold = false) => new()
    {
        FontSize = size,
        Foreground = fg,
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };
}

/// <summary>小轉圈。只有看得到時才轉,而且限制每秒 24 格,避免一直重畫。</summary>
internal sealed class AgentSpinner : Grid
{
    private readonly RotateTransform _rotate = new();
    private readonly DoubleAnimation _spin;

    public AgentSpinner(double size)
    {
        Width = Height = size;
        VerticalAlignment = VerticalAlignment.Center;
        double r = size / 2 - 1.25;
        var track = new Ellipse { Stroke = new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF)), StrokeThickness = 2 };
        var arc = new System.Windows.Shapes.Path
        {
            StrokeThickness = 2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Data = new PathGeometry([new PathFigure(new Point(size / 2, size / 2 - r),
                [new ArcSegment(new Point(size / 2 + r, size / 2), new Size(r, r), 0, false, SweepDirection.Clockwise, true)], false)]),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = _rotate,
        };
        arc.SetResourceReference(Shape.StrokeProperty, IslandTheme.Accent);
        Children.Add(track);
        Children.Add(arc);

        _spin = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.1)) { RepeatBehavior = RepeatBehavior.Forever };
        Timeline.SetDesiredFrameRate(_spin, 24);
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) _rotate.BeginAnimation(RotateTransform.AngleProperty, _spin);
            else _rotate.BeginAnimation(RotateTransform.AngleProperty, null);
        };
    }
}

/// <summary>預覽的一排:[轉圈] 名稱(等 N 個) ........ 4 分鐘。</summary>
internal sealed class AgentActivityRow : Grid
{
    private readonly AgentsModule _module;
    private readonly TextBlock _name = AgentUi.Text(13, Brushes.White, bold: true);
    private readonly TextBlock _time = AgentUi.Text(12, AgentUi.Gray);

    public AgentActivityRow(AgentsModule module)
    {
        _module = module;
        VerticalAlignment = VerticalAlignment.Center;
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var spin = new AgentSpinner(13) { Margin = new Thickness(3, 0, 10, 0) };
        Children.Add(spin);
        SetColumn(_name, 1); Children.Add(_name);
        _time.Margin = new Thickness(10, 0, 2, 0);
        Typography.SetNumeralAlignment(_time, FontNumeralAlignment.Tabular);
        SetColumn(_time, 2); Children.Add(_time);
        IsVisibleChanged += (_, _) => { if (IsVisible) Update(); };
        Update();
    }

    public void Update()
    {
        var running = _module.Running;
        if (running.Count == 0) { _name.Text = ""; _time.Text = ""; return; }
        var first = running[0];
        _name.Text = running.Count == 1 ? first.Name : $"{first.Name} 等 {running.Count} 個";
        _time.Text = AgentBoard.FormatDuration(DateTime.Now - first.Since);
    }
}

/// <summary>小圓:轉圈 + 執行中的數量。</summary>
internal sealed class AgentCompact : Grid
{
    private readonly AgentsModule _module;
    private readonly TextBlock _count = new() { FontSize = 9.5, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

    public AgentCompact(AgentsModule module)
    {
        _module = module;
        Children.Add(new AgentSpinner(22) { HorizontalAlignment = HorizontalAlignment.Center });
        Children.Add(_count);
        Update();
    }

    public void Update() => _count.Text = _module.Running.Count.ToString();
}

/// <summary>展開的「代理」分頁:執行中的對話,加上灰色的最近做完。點一列跳回那個對話。</summary>
internal sealed class AgentsView : Grid
{
    private readonly AgentsModule _module;
    private readonly TextBlock _header = AgentUi.Text(12, AgentUi.Gray);
    private readonly StackPanel _rows = new();
    private readonly DispatcherTimer _tick;

    public AgentsView(AgentsModule module)
    {
        _module = module;
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _header.Margin = new Thickness(2, 0, 0, 4);
        Children.Add(_header);
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, Content = _rows, Focusable = false };
        SetRow(scroll, 1);
        Children.Add(scroll);

        // 分頁看得到時每 30 秒更新「跑了幾分鐘」
        _tick = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(30) };
        _tick.Tick += (_, _) => Refresh();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) { Refresh(); _tick.Start(); }
            else _tick.Stop();
        };
        Refresh();
    }

    public void Refresh()
    {
        if (!IsVisible && _rows.Children.Count > 0) return;   // 看不到時不重建,下次顯示再更新
        var now = DateTime.Now;
        var running = _module.Running;
        var done = _module.RecentDone;
        _header.Text = running.Count > 0 ? $"Claude · {running.Count} 個執行中" : "Claude · 沒有在跑的對話";
        _rows.Children.Clear();
        bool first = true;
        foreach (var s in running)
        {
            _rows.Children.Add(Row(new AgentSpinner(13), s.Name, Brushes.White, AgentBoard.FormatDuration(now - s.Since), s.HostSessionId, first));
            first = false;
        }
        foreach (var d in done)
        {
            var check = new TextBlock { Text = "\uE73E", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 12, Foreground = AgentUi.Gray, Width = 13, VerticalAlignment = VerticalAlignment.Center };
            _rows.Children.Add(Row(check, d.Name, AgentUi.Gray, AgentBoard.FormatAgo(now - d.At), d.HostSessionId, first));
            first = false;
        }
        if (first)
        {
            var empty = AgentUi.Text(12, AgentUi.Gray);
            empty.Text = "Claude Code 或桌面版有對話在跑時,會列在這裡";
            empty.Margin = new Thickness(2, 10, 0, 0);
            _rows.Children.Add(empty);
        }
    }

    private Border Row(FrameworkElement icon, string name, Brush fg, string right, string? host, bool first)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        icon.Margin = new Thickness(0, 0, 10, 0);
        grid.Children.Add(icon);
        var title = AgentUi.Text(13, fg);
        title.Text = name;
        Grid.SetColumn(title, 1);
        grid.Children.Add(title);
        var time = AgentUi.Text(12, AgentUi.Gray);
        time.Text = right;
        time.Margin = new Thickness(10, 0, 0, 0);
        Grid.SetColumn(time, 2);
        grid.Children.Add(time);

        var row = new Border
        {
            Child = grid,
            Padding = new Thickness(4, 8, 4, 8),
            BorderBrush = AgentUi.Line,
            BorderThickness = new Thickness(0, first ? 0 : 0.5, 0, 0),
            Background = Brushes.Transparent,
            CornerRadius = new CornerRadius(6),
        };
        if (host is not null)
        {
            row.Cursor = Cursors.Hand;
            row.ToolTip = "跳到這個對話";
            row.MouseEnter += (_, _) => row.Background = AgentUi.Hover;
            row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
            row.MouseLeftButtonUp += (_, e) => { e.Handled = true; _module.Open(host); };
        }
        return row;
    }
}
