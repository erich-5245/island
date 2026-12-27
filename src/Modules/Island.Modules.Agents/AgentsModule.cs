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
/// AI 代理狀態:顯示哪些 Claude / Antigravity 對話正在跑、跑了多久。
/// 資料來源:Claude 自己寫的 ~/.claude/sessions/&lt;pid&gt;.json;Antigravity 對話資料庫的修改時間
/// (見 <see cref="AntigravityActivity"/>)。都用 FileSystemWatcher 監看,閒置時不輪詢。
/// 「做完了」交給 Claude 桌面版本來就會發的通知,這裡不再跳出,只在分頁裡用灰色列出最近做完的。
/// 隱私:log 只記數量,不記對話名稱;從不讀對話內容。
/// </summary>
public sealed class AgentsModule : IslandModuleBase, IIslandCompact, IIslandExpandAware, IIslandSettingsPreview
{
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan RunningTick = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan AntigravityTick = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RetrySetup = TimeSpan.FromMinutes(5);

    /// <summary>監看的資料夾:Claude 的狀態檔,和 Antigravity 桌面版 / 命令列的對話資料庫。</summary>
    private sealed record Source(string Dir, string Filter, string? AntigravityLabel)
    {
        public FileSystemWatcher? Watcher;
    }

    private readonly AgentBoard _board = new();
    private readonly Dictionary<string, DateTime> _antigravityStarts = new();
    private readonly List<Source> _sources = new();
    private DispatcherTimer? _debounce;
    private DispatcherTimer? _tick;
    private int _scanVersion;
    private bool _wasRelevant;
    private AgentCompact? _compact;
    private AgentsView? _view;

    public override string Id => "agents";
    public override string Title => "代理";

    public IReadOnlyList<PreviewStage> CreatePreviewStages() =>
    [
        new()
        {
            Shape = PreviewShape.Capsule,
            Center = () => IslandPreview.Text("14:30", 13, bold: true),
            Right = () => IslandPreview.Row(4, IslandPreview.Glyph("\uE895", 11, accent: true), IslandPreview.AccentText("2", 12)),
            Caption = "Claude 或 Antigravity 有對話在跑時,旁邊的小圓會轉圈、顯示幾個",
            Seconds = 2.6,
        },
        new()
        {
            Shape = PreviewShape.Expanded,
            Center = () => IslandPreview.Panel("代理", IslandPreview.Column(8,
                IslandPreview.Text("2 個執行中", 12, dim: true),
                IslandPreview.Line("\uE895", "整理報告", "3 分鐘"),
                IslandPreview.Line("\uE895", "Antigravity · 命令列", "剛開始")), "時間", "代理"),
            Caption = "點小圓打開「代理」分頁,點一列跳回那個對話(不讀對話內容)",
        },
    ];

    public IReadOnlyList<AgentSession> Running => _board.Running;
    public IReadOnlyList<AgentDone> RecentDone => _board.RecentDone(DateTime.Now);

    public bool IsCompactRelevant => _board.Running.Count > 0;

    /// <summary>
    /// 不當成「活動」(那會把中間的日期 / 時間換掉,而 Claude 幾乎一直在跑),
    /// 只在旁邊放一個小圓;中間沒有活動時也顯示。
    /// </summary>
    public bool ShowWithoutActivity => true;

    protected override void OnInitialize()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _sources.Add(new Source(System.IO.Path.Combine(home, ".claude", "sessions"), "*.json", null));
        _sources.Add(new Source(System.IO.Path.Combine(home, ".gemini", "antigravity", "conversations"), "*", "桌面版"));
        _sources.Add(new Source(System.IO.Path.Combine(home, ".gemini", "antigravity-cli", "conversations"), "*", "命令列"));

        _debounce = new DispatcherTimer(DispatcherPriority.Background, Host.Dispatcher) { Interval = Debounce };
        _debounce.Tick += (_, _) => { _debounce.Stop(); Scan(); };
        // 有對話在跑時才定時看(更新「跑了幾分鐘」、抓到當掉的對話、Antigravity 停止寫入就算跑完);
        // 有資料夾還不存在時,每 5 分鐘再找一次
        _tick = new DispatcherTimer(DispatcherPriority.Background, Host.Dispatcher) { Interval = RunningTick };
        _tick.Tick += (_, _) => { TryWatch(); Scan(); };
        TryWatch();
        Scan();
    }

    private void TryWatch()
    {
        foreach (var src in _sources)
        {
            if (src.Watcher is not null || !Directory.Exists(src.Dir)) continue;
            try
            {
                var w = new FileSystemWatcher(src.Dir, src.Filter)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
                    InternalBufferSize = 8192,
                };
                FileSystemEventHandler on = (_, _) => Kick();
                w.Created += on;
                w.Changed += on;
                w.Deleted += on;
                w.Renamed += (_, _) => Kick();
                w.Error += (_, _) => Kick();
                w.EnableRaisingEvents = true;
                src.Watcher = w;
                Host.Log($"代理:監看 {(src.AntigravityLabel is { } l ? $"Antigravity {l}" : "Claude")}");
            }
            catch (Exception ex)
            {
                Host.Log($"代理:無法監看資料夾:{ex.Message}");
            }
        }
    }

    /// <summary>
    /// 檔案變了:300 毫秒後讀一次。計時中就不重新計時,所以一直在寫的資料庫也會每 300 毫秒更新一次,
    /// 不會因為一直有事件而永遠等不到。可從任何執行緒呼叫。
    /// </summary>
    private void Kick() => Host.Dispatcher.BeginInvoke(() => { if (!_debounce!.IsEnabled) _debounce.Start(); });

    private async void Scan()
    {
        int version = ++_scanVersion;
        var sources = _sources.Select(s => (s.Dir, s.AntigravityLabel)).ToList();
        var starts = new Dictionary<string, DateTime>(_antigravityStarts);
        List<AgentSession> sessions;
        try { sessions = await Task.Run(() => ReadAll(sources, starts, DateTime.Now)); }
        catch (Exception ex) { Host.Log($"代理:讀取失敗:{ex.Message}"); return; }
        if (version != _scanVersion) return;
        _antigravityStarts.Clear();
        foreach (var (k, v) in starts) _antigravityStarts[k] = v;

        int before = _board.Running.Count;
        bool changed = _board.Update(sessions, DateTime.Now);
        if (before != _board.Running.Count) Host.Log($"代理:執行中 {_board.Running.Count} 個");

        bool missing = _sources.Any(s => s.Watcher is null);
        TimeSpan? next =
            _board.Running.Any(r => r.Agent == "Antigravity") ? AntigravityTick :
            _board.Running.Count > 0 ? RunningTick :
            missing ? RetrySetup : null;
        if (next is { } interval)
        {
            if (_tick!.Interval != interval) _tick.Interval = interval;
            if (!_tick.IsEnabled) _tick.Start();
        }
        else _tick!.Stop();

        if (changed || _wasRelevant != IsCompactRelevant) Refresh();
    }

    private static List<AgentSession> ReadAll(List<(string Dir, string? AntigravityLabel)> sources, Dictionary<string, DateTime> starts, DateTime now)
    {
        var all = new List<AgentSession>();
        foreach (var (dir, label) in sources)
        {
            if (label is null) all.AddRange(ReadClaude(dir));
            else all.AddRange(AntigravityActivity.Classify(label, ListWrites(dir, now), now, starts));
        }
        return all;
    }

    /// <summary>資料夾裡的檔案和修改時間(只取最近改過的,省得一直讀很舊的)。</summary>
    private static IEnumerable<(string, DateTime)> ListWrites(string dir, DateTime now)
    {
        if (!Directory.Exists(dir)) yield break;
        IEnumerable<FileInfo> files;
        try { files = new DirectoryInfo(dir).EnumerateFiles().ToList(); }
        catch (IOException) { yield break; }
        catch (UnauthorizedAccessException) { yield break; }
        foreach (var f in files)
        {
            DateTime t;
            try { t = f.LastWriteTime; } catch { continue; }
            if (now - t <= AntigravityActivity.Remember) yield return (f.Name, t);
        }
    }

    /// <summary>讀 Claude 的狀態檔,只留下程序還活著的。</summary>
    internal static List<AgentSession> ReadClaude(string dir)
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
        _compact?.Update();
        _view?.Refresh();
        int n = _board.Running.Count;
        SetBadge(n > 0 ? new IslandBadge(n.ToString(), "\uE99A") : null);   // 機器人
        _wasRelevant = IsCompactRelevant;   // 外殼收到 BadgeChanged 會重排小圓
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

    public FrameworkElement CreateCompactView() => _compact ??= new AgentCompact(this);
    public override FrameworkElement CreateExpandedView() => _view ??= new AgentsView(this);

    public void OnExpanded() => Scan();
    public void OnCollapsed() { }

    public override void Dispose()
    {
        _debounce?.Stop();
        _tick?.Stop();
        foreach (var src in _sources) src.Watcher?.Dispose();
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
        _header.Text = running.Count > 0 ? $"{running.Count} 個執行中" : "沒有在跑的對話";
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
            empty.Text = "Claude 或 Antigravity 有對話在跑時,會列在這裡";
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
