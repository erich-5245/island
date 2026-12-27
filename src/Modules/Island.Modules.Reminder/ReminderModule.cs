using System.IO;
using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Island.Core;
using Microsoft.Win32;

namespace Island.Modules.Reminder;

/// <summary>
/// 快速提醒:用一句話設定,例如「20 分鐘後 拿衣服」「15:30 開會」「明天 9:00 繳費」。
/// 時間到:叮一聲、膠囊顯示提醒,之後島上一直有鈴鐺小圓,按「知道了」或 10 分鐘後自動收掉。
/// 60 分鐘內有提醒時,小圓顯示還剩幾分鐘。Island 關著時錯過的提醒,下次開啟時補提醒。
/// 只有一個計時器,設在下一個要處理的時間點(最長 6 小時再重算),平常不耗資源。
/// </summary>
public sealed class ReminderModule : IslandModuleBase, IIslandActivity, IIslandCompact, IIslandSettingsPage, IIslandSettingsPreview
{
    internal const int MaxReminders = 50;
    private static readonly TimeSpan AnnounceFor = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan AutoDismiss = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SoonWindow = TimeSpan.FromMinutes(60);
    private static readonly TimeSpan MaxWait = TimeSpan.FromHours(6);

    private List<ReminderItem> _items = [];
    private ReminderOptions _options = new();
    private string _file = "", _optionsFile = "";
    private DispatcherTimer? _timer;
    private ReminderView? _view;
    private ReminderRow? _row;
    private ReminderCircle? _circle;
    private bool _lastRelevant, _lastActive;

    public override string Id => "reminder";
    public override string Title => "提醒";

    internal IReadOnlyList<ReminderItem> Items => _items;

    /// <summary>已經響了、還沒按「知道了」的提醒(最新的在前)。</summary>
    internal ReminderItem? Ringing => _items.Where(i => i.Fired).OrderByDescending(i => i.FiredAt).FirstOrDefault();

    /// <summary>下一個還沒響的提醒。</summary>
    internal ReminderItem? Next => _items.Where(i => !i.Fired).OrderBy(i => i.Due).FirstOrDefault();

    protected override void OnInitialize()
    {
        var dir = Host.GetModuleDataDirectory(Id);
        _file = Path.Combine(dir, "reminders.json");
        _optionsFile = Path.Combine(dir, "options.json");
        _items = IslandJson.Load<List<ReminderItem>>(_file);
        _options = IslandJson.Load<ReminderOptions>(_optionsFile);

        _timer = new DispatcherTimer(DispatcherPriority.Normal, Host.Dispatcher);
        _timer.Tick += (_, _) => Evaluate();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.TimeChanged += OnTimeChanged;

        Host.Log($"提醒:{_items.Count(i => !i.Fired)} 個待響");
        // 開機後稍等一下再處理錯過的提醒,讓島先準備好
        Host.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, Evaluate);
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) Host.Dispatcher.BeginInvoke(Evaluate);
    }

    private void OnTimeChanged(object? sender, EventArgs e) => Host.Dispatcher.BeginInvoke(Evaluate);

    // ── 新增 / 刪除 ──

    public void PromptAdd()
    {
        if (_items.Count(i => !i.Fired) >= MaxReminders)
        {
            Host.Log($"提醒:已經有 {MaxReminders} 個,先刪掉一些");
            return;
        }
        string helper = "例如:20 分鐘後 拿衣服 · 15:30 開會 · 明天 9:00 繳費 · 半小時後 關火";
        while (true)
        {
            var text = IslandInput.Ask("新增提醒,例如「20 分鐘後 拿衣服」", 80, helper);
            if (text is null) return;
            if (ReminderParser.Parse(text, DateTime.Now) is { } r)
            {
                Add(r.Title, r.Due);
                return;
            }
            helper = $"看不懂「{text}」的時間。試試:10 分鐘後 喝水 · 下午 3 點 開會 · 明天 9:00 繳費";
        }
    }

    internal void Add(string title, DateTime due)
    {
        _items.Add(new ReminderItem { Id = Guid.NewGuid().ToString("N"), Title = title, Due = due });
        Host.Log($"提醒:新增 {due:MM/dd HH:mm:ss} {title}");
        Changed();
    }

    public void Remove(ReminderItem item)
    {
        if (_items.Remove(item)) Changed();
    }

    /// <summary>「知道了」:收掉正在響的提醒。</summary>
    public void Dismiss(ReminderItem? item = null)
    {
        item ??= Ringing;
        if (item is not null && _items.Remove(item)) Changed();
    }

    private void Changed()
    {
        IslandJson.Save(_file, _items);
        Evaluate();
    }

    // ── 計時 ──

    /// <summary>響該響的、收掉太久的、更新外觀,再把計時器設到下一個時間點。</summary>
    private void Evaluate()
    {
        if (_timer is null) return;
        var now = DateTime.Now;
        bool dirty = false;

        // 響太久沒理的自動收掉
        dirty |= _items.RemoveAll(i => i.Fired && now - i.FiredAt >= AutoDismiss) > 0;

        // 時間到的
        var due = _items.Where(i => !i.Fired && i.Due <= now).OrderBy(i => i.Due).ToList();
        foreach (var item in due)
        {
            item.Fired = true;
            item.FiredAt = now;
            item.Missed = now - item.Due > TimeSpan.FromMinutes(2);   // Island 關著或電腦睡著時錯過的
            Host.Log($"提醒:時間到 {item.Title}{(item.Missed ? "(錯過了)" : "")}");
            dirty = true;
        }
        if (dirty) IslandJson.Save(_file, _items);

        if (due.Count > 0)
        {
            if (_options.Sound) SystemSounds.Asterisk.Play();
            Host.Announce(Id, AnnounceFor);
        }

        // 外觀
        _row?.Update();
        _circle?.Update();
        _view?.Refresh();
        UpdateBadge();
        bool active = IsActivityActive, relevant = IsCompactRelevant;
        if (active != _lastActive || relevant != _lastRelevant || due.Count > 0)
        {
            _lastActive = active;
            _lastRelevant = relevant;
            ActivityChanged?.Invoke(this, EventArgs.Empty);
        }

        // 下一個時間點:下一個提醒、進入「60 分鐘內」的那一刻、正在響的自動收掉的時間
        var wakes = new List<DateTime>();
        foreach (var i in _items)
        {
            if (i.Fired) wakes.Add(i.FiredAt + AutoDismiss);
            else
            {
                wakes.Add(i.Due);
                if (i.Due - SoonWindow > now) wakes.Add(i.Due - SoonWindow);
            }
        }
        _timer.Stop();
        if (wakes.Count == 0) return;
        var wait = wakes.Min() - now;
        if (wait < TimeSpan.FromMilliseconds(200)) wait = TimeSpan.FromMilliseconds(200);
        if (wait > MaxWait) wait = MaxWait;
        _timer.Interval = wait + TimeSpan.FromMilliseconds(50);
        _timer.Start();
    }

    private void UpdateBadge()
    {
        if (Ringing is { } r) SetBadge(new IslandBadge($"提醒 · {r.Title}"));
        else if (Next is { } n) SetBadge(new IslandBadge($"提醒 {ReminderFormat.When(n.Due, DateTime.Now)}"));
        else SetBadge(null);
    }

    // ── 島 ──

    public event EventHandler? ActivityChanged;
    public bool IsActivityActive => Ringing is not null;
    public FrameworkElement CreateActivityView() => _row ??= new ReminderRow(this);

    public bool IsCompactRelevant => Ringing is not null || (Next is { } n && n.Due - DateTime.Now <= SoonWindow);
    public bool ShowWithoutActivity => true;
    public FrameworkElement CreateCompactView() => _circle ??= new ReminderCircle(this);
    public string? CompactActionLabel => Ringing is not null ? "知道了" : "新增提醒";
    public bool CompactActionByDefault => Ringing is not null;
    public void RunCompactAction(int index)
    {
        if (Ringing is not null) Dismiss();
        else PromptAdd();
    }

    public override FrameworkElement CreateExpandedView() => _view ??= new ReminderView(this);

    // ── 設定頁 ──
    public string SettingsTitle => "提醒";

    public IReadOnlyList<PreviewStage> CreatePreviewStages() =>
    [
        new()
        {
            Shape = PreviewShape.Expanded,
            Center = () => IslandPreview.Panel("提醒", IslandPreview.Column(8,
                IslandPreview.Text("20 分鐘後 拿衣服", 14),
                IslandPreview.Text("用一句話設定,例如「下午 3 點半 開會」", 11.5, dim: true)), "時間", "提醒", "播放"),
            Caption = "在「提醒」分頁打一句話就設好",
            Seconds = 2.4,
        },
        new()
        {
            Shape = PreviewShape.Capsule,
            Center = () => IslandPreview.Text("14:30", 13, bold: true),
            Right = () => IslandPreview.Glyph("\uE787", 13, accent: true),
            Caption = "等待中,旁邊有一個提醒小圓",
            Seconds = 2,
        },
        new()
        {
            Shape = PreviewShape.Peek,
            Center = () => IslandPreview.Row(8, IslandPreview.Glyph("\uEA8F", 14, accent: true), IslandPreview.Text("拿衣服", 13, bold: true), IslandPreview.Text("時間到了", 12, dim: true)),
            Caption = "時間到,島跳出來提醒你",
        },
    ];

    public FrameworkElement CreateSettingsView()
    {
        var p = new StackPanel();
        var add = IslandSettingsUI.Button("新增提醒", PromptAdd, accent: true);
        add.HorizontalAlignment = HorizontalAlignment.Left;
        p.Children.Add(IslandSettingsUI.Card("快速提醒", "用一句話設定:「20 分鐘後 拿衣服」「下午 3 點半 開會」「明天 9:00 繳費」「半小時後 關火」。也可以在島上展開「提醒」分頁新增。", add, stacked: true));
        p.Children.Add(IslandSettingsUI.ToggleCard("提醒時播放音效", "時間到時叮一聲(Windows 的「星號」音效)。", _options.Sound, on =>
        {
            _options.Sound = on;
            IslandJson.Save(_optionsFile, _options);
        }));
        p.Children.Add(IslandSettingsUI.Caption("提醒只在 Island 開著時才會響;電腦關機或 Island 沒開時錯過的提醒,下次開啟時會補提醒。"));
        return p;
    }

    public override void Dispose()
    {
        _timer?.Stop();
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.TimeChanged -= OnTimeChanged;
        base.Dispose();
    }
}

public sealed class ReminderItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public DateTime Due { get; set; }
    public bool Fired { get; set; }
    public DateTime FiredAt { get; set; }
    public bool Missed { get; set; }
}

internal sealed class ReminderOptions
{
    public bool Sound { get; set; } = true;
}

public static class ReminderFormat
{
    /// <summary>「15:30」「明天 09:00」「12/10 09:00」。</summary>
    public static string When(DateTime due, DateTime now)
    {
        var days = (due.Date - now.Date).Days;
        return days switch
        {
            0 => due.ToString("HH:mm"),
            1 => $"明天 {due:HH:mm}",
            2 => $"後天 {due:HH:mm}",
            _ => due.ToString("M/d HH:mm"),
        };
    }

    /// <summary>還剩多久:「45 秒」「12 分鐘」「1 小時 5 分」。</summary>
    public static string Left(DateTime due, DateTime now)
    {
        var span = due - now;
        if (span < TimeSpan.Zero) return "現在";
        if (span < TimeSpan.FromMinutes(1)) return $"{Math.Max(1, (int)Math.Ceiling(span.TotalSeconds))} 秒";
        int minutes = (int)Math.Ceiling(span.TotalMinutes);
        if (minutes < 60) return $"{minutes} 分鐘";
        int h = minutes / 60, m = minutes % 60;
        return m == 0 ? $"{h} 小時" : $"{h} 小時 {m} 分";
    }
}

internal static class ReminderGlyphs
{
    public static readonly FontFamily Font = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    public const string Bell = "";
    public static readonly Brush Gray = Freeze(new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A)));
    public static readonly Brush Hover = Freeze(new SolidColorBrush(Color.FromRgb(0x1F, 0x1F, 0x1F)));
    public static readonly Brush ButtonHover = Freeze(new SolidColorBrush(Color.FromRgb(0x26, 0x26, 0x26)));

    private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }

    /// <summary>透明按鈕,滑鼠移過去有淡淡的底色、文字變白。</summary>
    public static Button TextButton(string text, double size = 11.5)
    {
        var t = new ControlTemplate(typeof(Button));
        var bg = new FrameworkElementFactory(typeof(Border), "Bg");
        bg.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        bg.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        bg.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        bg.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
        t.VisualTree = bg;
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, ButtonHover, "Bg"));
        hover.Setters.Add(new Setter(Control.ForegroundProperty, Brushes.White));
        t.Triggers.Add(hover);
        return new Button
        {
            Content = text,
            FontSize = size,
            Focusable = false,
            Cursor = Cursors.Hand,
            Foreground = Gray,
            Padding = new Thickness(8, 2, 8, 2),
            Template = t,
        };
    }
}

/// <summary>膠囊裡的一排:[鈴鐺] 拿衣服 · 知道了</summary>
internal sealed class ReminderRow : StackPanel
{
    private readonly ReminderModule _module;
    private readonly TextBlock _icon = new() { Text = ReminderGlyphs.Bell, FontFamily = ReminderGlyphs.Font, FontSize = 14, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 9, 0) };
    private readonly TextBlock _text = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 260 };
    private readonly TextBlock _note = new() { FontSize = 11.5, Foreground = ReminderGlyphs.Gray, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };

    public ReminderRow(ReminderModule module)
    {
        _module = module;
        Orientation = Orientation.Horizontal;
        HorizontalAlignment = HorizontalAlignment.Center;
        _icon.SetResourceReference(TextBlock.ForegroundProperty, IslandTheme.Accent);
        var ok = ReminderGlyphs.TextButton("知道了");
        ok.Margin = new Thickness(8, 0, 0, 0);
        ok.VerticalAlignment = VerticalAlignment.Center;
        ok.Click += (_, e) => { e.Handled = true; _module.Dismiss(); };
        Children.Add(_icon);
        Children.Add(_text);
        Children.Add(_note);
        Children.Add(ok);
        Update();
    }

    public void Update()
    {
        var r = _module.Ringing;
        _text.Text = r?.Title ?? "";
        int more = _module.Items.Count(i => i.Fired) - 1;
        _note.Text = r is null ? "" : r.Missed ? $"錯過了 · {ReminderFormat.When(r.Due, DateTime.Now)}" : more > 0 ? $"還有 {more} 個" : "";
        _note.Visibility = _note.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
}

/// <summary>小圓:正在響 = 鈴鐺;60 分鐘內有提醒 = 剩幾分鐘。看得到時每 30 秒更新一次。</summary>
internal sealed class ReminderCircle : Grid
{
    private readonly ReminderModule _module;
    private readonly TextBlock _icon = new() { Text = ReminderGlyphs.Bell, FontFamily = ReminderGlyphs.Font, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _minutes = new() { FontSize = 10, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly DispatcherTimer _tick;

    public ReminderCircle(ReminderModule module)
    {
        _module = module;
        Width = 30;
        Height = 30;
        _icon.SetResourceReference(TextBlock.ForegroundProperty, IslandTheme.Accent);
        _minutes.SetResourceReference(TextBlock.ForegroundProperty, IslandTheme.Accent);
        Children.Add(_icon);
        Children.Add(_minutes);
        _tick = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(30) };
        _tick.Tick += (_, _) => Update();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) { Update(); _tick.Start(); }
            else _tick.Stop();
        };
        Update();
    }

    public void Update()
    {
        bool ringing = _module.Ringing is not null;
        _icon.Visibility = ringing ? Visibility.Visible : Visibility.Collapsed;
        _minutes.Visibility = ringing ? Visibility.Collapsed : Visibility.Visible;
        if (!ringing && _module.Next is { } n)
        {
            var left = n.Due - DateTime.Now;
            _minutes.Text = left < TimeSpan.FromMinutes(1) ? "<1′" : $"{(int)Math.Ceiling(left.TotalMinutes)}′";
            ToolTip = $"{n.Title} · {ReminderFormat.When(n.Due, DateTime.Now)}";
        }
        else ToolTip = _module.Ringing?.Title;
    }
}

/// <summary>「提醒」分頁:新增 + 清單(時間、內容、剩多久;響過的有「知道了」)。</summary>
internal sealed class ReminderView : Grid
{
    private readonly ReminderModule _module;
    private readonly StackPanel _items = new();
    private readonly TextBlock _empty;
    private readonly DispatcherTimer _tick;

    public ReminderView(ReminderModule module)
    {
        _module = module;
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 4), LastChildFill = false };
        var add = ReminderGlyphs.TextButton("＋ 新增提醒");
        add.Click += (_, _) => _module.PromptAdd();
        header.Children.Add(add);
        Children.Add(header);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, Content = _items, Focusable = false };
        SetRow(scroll, 1);
        Children.Add(scroll);

        _empty = new TextBlock
        {
            Text = "沒有提醒。按「＋ 新增提醒」,例如「20 分鐘後 拿衣服」",
            FontSize = 12,
            Foreground = ReminderGlyphs.Gray,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        SetRow(_empty, 1);
        Children.Add(_empty);

        // 分頁看得到時每 30 秒更新「還剩多久」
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
        _items.Children.Clear();
        var now = DateTime.Now;
        foreach (var item in _module.Items.OrderBy(i => i.Fired ? 0 : 1).ThenBy(i => i.Due))
            _items.Children.Add(Row(item, now));
        _empty.Visibility = _module.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private FrameworkElement Row(ReminderItem item, DateTime now)
    {
        var row = new Border { CornerRadius = new CornerRadius(7), Padding = new Thickness(6, 3, 4, 3), Background = Brushes.Transparent };
        var dock = new DockPanel();

        var time = new TextBlock
        {
            Text = ReminderFormat.When(item.Due, now),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            MinWidth = 44,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
        };
        time.SetResourceReference(TextBlock.ForegroundProperty, IslandTheme.Accent);
        DockPanel.SetDock(time, Dock.Left);
        dock.Children.Add(time);

        var del = ReminderGlyphs.TextButton("", 9);
        del.FontFamily = ReminderGlyphs.Font;
        del.ToolTip = "刪除";
        del.Padding = new Thickness(6, 2, 6, 2);
        del.Visibility = Visibility.Hidden;
        del.Click += (_, _) => _module.Remove(item);
        DockPanel.SetDock(del, Dock.Right);
        dock.Children.Add(del);

        if (item.Fired)
        {
            var ok = ReminderGlyphs.TextButton("知道了");
            ok.Foreground = Brushes.White;
            ok.Click += (_, _) => _module.Dismiss(item);
            DockPanel.SetDock(ok, Dock.Right);
            dock.Children.Add(ok);
        }
        else
        {
            var left = new TextBlock { Text = ReminderFormat.Left(item.Due, now), FontSize = 11.5, Foreground = ReminderGlyphs.Gray, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 2, 0) };
            DockPanel.SetDock(left, Dock.Right);
            dock.Children.Add(left);
        }

        dock.Children.Add(new TextBlock
        {
            Text = item.Fired ? $"{item.Title}{(item.Missed ? "(錯過了)" : "")}" : item.Title,
            FontSize = 12.5,
            FontWeight = item.Fired ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = item.Title.Length > 24 ? item.Title : null,
        });

        row.Child = dock;
        row.MouseEnter += (_, _) => { row.Background = ReminderGlyphs.Hover; del.Visibility = Visibility.Visible; };
        row.MouseLeave += (_, _) => { row.Background = Brushes.Transparent; del.Visibility = Visibility.Hidden; };
        return row;
    }
}
