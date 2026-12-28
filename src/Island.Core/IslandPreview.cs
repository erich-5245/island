using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Island.Core;

/// <summary>迷你島在一段預覽裡的形狀。</summary>
public enum PreviewShape
{
    /// <summary>藏在螢幕上緣外(有開小瀏海時留一小段)。</summary>
    Hidden,
    /// <summary>平常的小膠囊。</summary>
    Capsule,
    /// <summary>滑鼠移過去時變長的一排。</summary>
    Peek,
    /// <summary>展開的面板。</summary>
    Expanded,
}

/// <summary>
/// 預覽的一段:島是什麼形狀、裡面放什麼、旁邊有沒有小圓、下面的說明。
/// 內容用函式產生,每次播放都建新的元件(播完就丟,不常駐)。
/// </summary>
public sealed class PreviewStage
{
    public PreviewShape Shape { get; init; } = PreviewShape.Peek;
    /// <summary>膠囊 / 面板裡的內容;null = 空的。</summary>
    public Func<FrameworkElement?>? Center { get; init; }
    /// <summary>左邊的小圓(只在平常和一排時顯示)。</summary>
    public Func<FrameworkElement?>? Left { get; init; }
    /// <summary>右邊的小圓(只在平常和一排時顯示)。</summary>
    public Func<FrameworkElement?>? Right { get; init; }
    /// <summary>預覽下面的一句話說明。</summary>
    public string? Caption { get; init; }
    /// <summary>這一段停多久(秒)。</summary>
    public double Seconds { get; init; } = 2.2;
}

/// <summary>
/// 選用介面:模組在設定頁上方(或「排列與模組」的「預覽」)顯示的迷你島預覽。
/// 內容一律用假資料,不要讀使用者真的歌名、通知、行程。
/// </summary>
public interface IIslandSettingsPreview
{
    /// <summary>依序播放的幾段;最後一段是「開了之後」的樣子,播完停在這裡。設定改了會重新呼叫。</summary>
    IReadOnlyList<PreviewStage> CreatePreviewStages();
}

/// <summary>預覽用的島尺寸(外殼提供,跟著「外觀」的設定)。</summary>
public sealed record IslandPreviewMetrics(
    double CollapsedWidth, double CollapsedHeight, double PeekWidth,
    double ExpandedWidth, double ExpandedHeight, double Roundness, bool ShowNotch,
    bool ShowBorder = true, double TopOffset = 8, string? FontFamily = null);

/// <summary>
/// 設定頁的「預覽」區:一個縮小的假螢幕上緣,島用和真的島一樣的筆刷和尺寸畫,依序演出幾段後停住。
/// 只在看得到時播放;離開這頁(Unloaded)就停掉計時器和動畫,不在背景耗資源。
/// Windows 關掉動畫效果時直接顯示最後一段。
/// </summary>
public sealed class IslandPreview : Border
{
    /// <summary>外殼設定:目前島的尺寸和外型。沒設定時用預設值。</summary>
    public static Func<IslandPreviewMetrics>? Metrics { get; set; }

    private static readonly IslandPreviewMetrics DefaultMetrics = new(200, 36, 320, 380, 170, 1, false);
    private static readonly List<WeakReference<IslandPreview>> Live = [];
    private const double ScreenWidth = 640;
    private const double CircleGap = 6;

    private readonly Func<IReadOnlyList<PreviewStage>> _source;
    private readonly object? _owner;
    private readonly Grid _screen = new() { Width = ScreenWidth, ClipToBounds = true };
    private readonly Border _island = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, BorderThickness = new Thickness(1) };
    private readonly ContentControl _content = new() { Focusable = false, IsTabStop = false };
    private readonly Border _left = Circle();
    private readonly Border _right = Circle();
    private readonly Border _notch = new() { Width = 64, Height = 5, CornerRadius = new CornerRadius(0, 0, 3, 3), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Opacity = 0 };
    private readonly TranslateTransform _slide = new();
    private readonly TextBlock _caption;
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background);
    private IReadOnlyList<PreviewStage> _stages = [];
    private int _index;
    private bool _playing;
    private PreviewStage? _shown;
    private int _swapGen;   // 每換一次內容 +1;舊的淡出動畫結束時發現被取代了就不動

    /// <param name="stages">產生要播的幾段(每次播放重新呼叫)。</param>
    /// <param name="owner">設定改了時用 <see cref="Invalidate"/>(owner) 讓這個預覽重播;通常傳模組本身。</param>
    /// <param name="title">卡片標題;null = 不顯示標題列(例如「預覽」裡)。</param>
    public IslandPreview(Func<IReadOnlyList<PreviewStage>> stages, object? owner = null, string? title = "預覽")
    {
        _source = stages;
        _owner = owner;
        SetResourceReference(StyleProperty, IslandTheme.SettingsCard);

        _island.SetResourceReference(BackgroundProperty, "CapsuleBrush");
        _island.SetResourceReference(BorderBrushProperty, IslandTheme.CapsuleBorder);
        _island.RenderTransform = _slide;
        _island.Child = _content;
        // 內容依島的圓角裁切(例如播放頁的光影不會超出四角)
        _content.SizeChanged += (_, _) => ClipContent();
                _notch.SetResourceReference(BackgroundProperty, "CapsuleBrush");
        _left.SetResourceReference(BackgroundProperty, "CapsuleBrush");
        _left.SetResourceReference(BorderBrushProperty, IslandTheme.CapsuleBorder);
        _right.SetResourceReference(BackgroundProperty, "CapsuleBrush");
        _right.SetResourceReference(BorderBrushProperty, IslandTheme.CapsuleBorder);

        // 假的螢幕:上緣一條淡淡的邊,島貼在上面
        _screen.Background = new LinearGradientBrush(Color.FromRgb(0x30, 0x33, 0x3A), Color.FromRgb(0x1E, 0x20, 0x25), 90);
        _screen.Children.Add(new Border { Height = 1, VerticalAlignment = VerticalAlignment.Top, Background = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)) });
        _screen.Children.Add(_left);
        _screen.Children.Add(_right);
        _screen.Children.Add(_island);
        _screen.Children.Add(_notch);

        var frame = new Border
        {
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            Margin = new Thickness(0, title is null ? 0 : 10, 0, 0),
            Child = new Viewbox { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, Child = _screen },
        };

        _caption = IslandSettingsUI.Caption("");
        _caption.Margin = new Thickness(2, 8, 0, 0);

        var body = new StackPanel();
        if (title is not null)
        {
            var head = new DockPanel();
            var replayIcon = new TextBlock { Text = "\uE72C", FontFamily = Icons, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, 5, 0) };
            var replayText = new TextBlock { Text = "重播", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            var replay = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Cursor = Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center,
                Background = Brushes.Transparent,
                ToolTip = "再播一次",
                Children = { replayIcon, replayText },
            };
            replayIcon.SetResourceReference(TextBlock.ForegroundProperty, IslandTheme.AccentSoft);
            replayText.SetResourceReference(TextBlock.ForegroundProperty, IslandTheme.AccentSoft);
            replay.MouseLeftButtonUp += (_, e) => { e.Handled = true; Replay(); };
            replay.MouseLeftButtonDown += (_, e) => e.Handled = true;
            DockPanel.SetDock(replay, Dock.Right);
            head.Children.Add(replay);
            head.Children.Add(IslandSettingsUI.Title(title));
            body.Children.Add(head);
        }
        body.Children.Add(frame);
        body.Children.Add(_caption);
        Child = body;

        // 預覽區裡按滑鼠不要變成拖曳排序
        MouseLeftButtonDown += (_, e) => e.Handled = true;
        // 滑鼠移到假螢幕上才重播(不包含標題列,要去按「重播」時不會先自己播一次)
        frame.MouseEnter += (_, _) => { if (!_playing && IsLoaded) Replay(); };

        // 先算好高度,頁面一建好就是最後的大小(跳到某一段時位置才準)
        LoadStages();
        ApplyMetrics();

        _timer.Tick += (_, _) => Next();
        Loaded += (_, _) =>
        {
            Register(this);
            Replay();
        };
        Unloaded += (_, _) =>
        {
            Stop();
            StopAnimations();
            Unregister(this);
            // 放掉假內容(收起「預覽」、換頁、關掉設定視窗後不留著)
            _content.Content = null;
            _left.Child = null;
            _right.Child = null;
            _shown = null;
        };
    }

    /// <summary>設定改了:有用這個 owner 的預覽(看得到的)全部重播。</summary>
    public static void Invalidate(object owner)
    {
        foreach (var p in Targets(owner)) p.Replay();
    }

    /// <summary>
    /// 尺寸或外型改了(例如拖滑桿):不重播,直接以新的尺寸顯示最後一段。拖動時會連續呼叫,所以不做動畫。
    /// </summary>
    public static void Refresh(object owner)
    {
        foreach (var p in Targets(owner)) p.ShowFinal();
    }

    /// <summary>鎖裡只挑出目標(順便清掉已回收的);播放在鎖外做,不在鎖裡跑模組的程式。只處理這個執行緒的。</summary>
    private static List<IslandPreview> Targets(object owner)
    {
        var list = new List<IslandPreview>();
        lock (Live)
        {
            Live.RemoveAll(w => !w.TryGetTarget(out _));
            foreach (var weak in Live)
                if (weak.TryGetTarget(out var p) && ReferenceEquals(p._owner, owner)) list.Add(p);
        }
        return list.Where(p => p.Dispatcher.CheckAccess() && p.IsLoaded).ToList();
    }

    private void LoadStages()
    {
        try { _stages = _source() ?? []; }
        catch { _stages = []; }
    }

    private void ShowFinal()
    {
        LoadStages();
        Stop();
        if (_stages.Count == 0) return;
        ApplyMetrics();
        _index = _stages.Count - 1;
        Show(_stages[^1], animate: false);
    }

    /// <summary>從第一段重新播放。</summary>
    public void Replay()
    {
        LoadStages();
        Stop();
        if (_stages.Count == 0) return;
        ApplyMetrics();
        if (!SystemParameters.ClientAreaAnimation)
        {
            Show(_stages[^1], animate: false);
            return;
        }
        _index = 0;
        _playing = true;
        Show(_stages[0], animate: _shown is not null);
        _timer.Interval = TimeSpan.FromSeconds(Math.Max(0.4, _stages[0].Seconds));
        if (_stages.Count > 1) _timer.Start();
        else _playing = false;
    }

    private void Stop()
    {
        _timer.Stop();
        _playing = false;
    }

    /// <summary>停掉所有進行中的動畫,停在目前的值(離開頁面時)。</summary>
    private void StopAnimations()
    {
        _swapGen++;
        Freeze(_island, WidthProperty);
        Freeze(_island, HeightProperty);
        Freeze(_slide, TranslateTransform.YProperty);
        Freeze(_notch, OpacityProperty);
        Freeze(_content, OpacityProperty);
        foreach (var c in new[] { _left, _right })
        {
            Freeze(c, OpacityProperty);
            if (c.RenderTransform is TranslateTransform t) Freeze(t, TranslateTransform.XProperty);
        }

        static void Freeze(IAnimatable target, DependencyProperty property)
        {
            var d = (DependencyObject)target;
            var now = d.GetValue(property);
            target.BeginAnimation(property, null);
            d.SetValue(property, now);
        }
    }

    private void Next()
    {
        _index++;
        if (_index >= _stages.Count) { Stop(); return; }
        Show(_stages[_index], animate: true);
        if (_index == _stages.Count - 1) { Stop(); return; }   // 停在最後一段
        _timer.Interval = TimeSpan.FromSeconds(Math.Max(0.4, _stages[_index].Seconds));
    }

    private IslandPreviewMetrics M
    {
        get
        {
            try { return Metrics?.Invoke() ?? DefaultMetrics; }
            catch { return DefaultMetrics; }
        }
    }

    private void ApplyMetrics()
    {
        var m = M;
        // 有展開的段落才需要那麼高;只有膠囊和一排時矮一點,不留一大片空白
        bool expands = _stages.Any(st => st.Shape == PreviewShape.Expanded);
        double top = Top(m);
        _screen.Height = (expands ? m.ExpandedHeight : m.CollapsedHeight) + top + 16;
        var border = new Thickness(m.ShowBorder ? 1 : 0);
        _island.BorderThickness = _left.BorderThickness = _right.BorderThickness = border;
        // 字型跟著主題(沒指定就用 Island 預設字型);假內容的文字都從這裡繼承
        if (!string.IsNullOrWhiteSpace(m.FontFamily))
        {
            try { TextElement.SetFontFamily(_screen, new FontFamily(m.FontFamily)); }
            catch { _screen.SetResourceReference(TextElement.FontFamilyProperty, "IslandFont"); }
        }
        else _screen.SetResourceReference(TextElement.FontFamilyProperty, "IslandFont");
        _left.Width = _left.Height = _right.Width = _right.Height = m.CollapsedHeight;
        _left.CornerRadius = _right.CornerRadius = new CornerRadius(m.CollapsedHeight / 2);
        _notch.Visibility = m.ShowNotch ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ClipContent()
    {
        double w = _content.ActualWidth, h = _content.ActualHeight;
        if (w <= 0 || h <= 0) return;
        double r = Math.Max(0, _island.CornerRadius.TopLeft - _island.BorderThickness.Left);
        _content.Clip = new RectangleGeometry(new Rect(0, 0, w, h), r, r);
    }

    private static double Top(IslandPreviewMetrics m) => Math.Clamp(m.TopOffset, 0, 40);

    private void Show(PreviewStage stage, bool animate)
    {
        _shown = stage;
        var m = M;
        double top = Top(m);
        double h = stage.Shape == PreviewShape.Expanded ? m.ExpandedHeight : m.CollapsedHeight;
        double w = stage.Shape switch
        {
            PreviewShape.Expanded => m.ExpandedWidth,
            PreviewShape.Peek => m.PeekWidth,
            _ => m.CollapsedWidth,
        };
        w = Math.Min(w, ScreenWidth - 2 * (m.CollapsedHeight + CircleGap) - 8);
        double radius = stage.Shape == PreviewShape.Expanded ? 8 + 16 * m.Roundness : 6 + (h / 2 - 6) * m.Roundness;
        _island.CornerRadius = new CornerRadius(radius);
        ClipContent();
        _island.Margin = new Thickness(0, top, 0, 0);

        var duration = TimeSpan.FromMilliseconds(animate ? 320 : 0);
        Animate(_island, WidthProperty, w, duration);
        Animate(_island, HeightProperty, h, duration);
        double slideTo = stage.Shape == PreviewShape.Hidden ? -(h + top + 4) : 0;
        Animate(_slide, TranslateTransform.YProperty, slideTo, duration);
        Animate(_notch, OpacityProperty, stage.Shape == PreviewShape.Hidden ? 1 : 0, duration);

        // 內容:淡出 → 換 → 淡入
        FrameworkElement? next = null;
        try { next = stage.Center?.Invoke(); } catch { }
        if (next is not null)
        {
            next.HorizontalAlignment = stage.Shape == PreviewShape.Expanded ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
            next.VerticalAlignment = stage.Shape == PreviewShape.Expanded ? VerticalAlignment.Stretch : VerticalAlignment.Center;
            if (next.Margin == default) next.Margin = stage.Shape == PreviewShape.Expanded ? new Thickness(14, 10, 14, 10) : new Thickness(14, 0, 14, 0);
        }
        Swap(_content, next, animate);

        // 小圓:只在平常和一排時
        bool circles = stage.Shape is PreviewShape.Capsule or PreviewShape.Peek;
        PlaceCircle(_left, circles ? Make(stage.Left) : null, -1, w, m, top, animate);
        PlaceCircle(_right, circles ? Make(stage.Right) : null, 1, w, m, top, animate);

        _caption.Text = stage.Caption ?? "";
        _caption.Visibility = string.IsNullOrEmpty(stage.Caption) ? Visibility.Collapsed : Visibility.Visible;

        static FrameworkElement? Make(Func<FrameworkElement?>? f)
        {
            try { return f?.Invoke(); } catch { return null; }
        }
    }

    private void PlaceCircle(Border circle, FrameworkElement? content, int side, double islandWidth, IslandPreviewMetrics m, double top, bool animate)
    {
        circle.HorizontalAlignment = HorizontalAlignment.Center;
        circle.VerticalAlignment = VerticalAlignment.Top;
        double offset = side * (islandWidth / 2 + CircleGap + m.CollapsedHeight / 2);
        var duration = TimeSpan.FromMilliseconds(animate ? 320 : 0);
        if (circle.RenderTransform is not TranslateTransform t) circle.RenderTransform = t = new TranslateTransform();
        circle.Margin = new Thickness(0, top, 0, 0);
        Animate(t, TranslateTransform.XProperty, offset, duration);
        if (content is not null)
        {
            content.HorizontalAlignment = HorizontalAlignment.Center;
            content.VerticalAlignment = VerticalAlignment.Center;
            circle.Child = content;
        }
        else if (!animate) circle.Child = null;
        Animate(circle, OpacityProperty, content is null ? 0 : 1, duration);
    }

    private void Swap(ContentControl host, FrameworkElement? next, bool animate)
    {
        int gen = ++_swapGen;
        if (!animate)
        {
            host.BeginAnimation(OpacityProperty, null);
            host.Opacity = 1;
            host.Content = next;
            return;
        }
        var fadeOut = new DoubleAnimation(0, TimeSpan.FromMilliseconds(120));
        Timeline.SetDesiredFrameRate(fadeOut, 30);
        fadeOut.Completed += (_, _) =>
        {
            if (gen != _swapGen || !IsLoaded) return;   // 已經換成別的內容,或離開這頁了
            host.Content = next;
            var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { BeginTime = TimeSpan.FromMilliseconds(80) };
            Timeline.SetDesiredFrameRate(fadeIn, 30);
            host.BeginAnimation(OpacityProperty, fadeIn);
        };
        host.BeginAnimation(OpacityProperty, fadeOut);
    }

    private static void Animate(IAnimatable target, DependencyProperty property, double to, TimeSpan duration)
    {
        if (duration == TimeSpan.Zero)
        {
            target.BeginAnimation(property, null);
            ((DependencyObject)target).SetValue(property, to);
            return;
        }
        var a = new DoubleAnimation(to, duration) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut } };
        Timeline.SetDesiredFrameRate(a, 30);
        target.BeginAnimation(property, a);
    }

    private static Border Circle() => new() { BorderThickness = new Thickness(1), Opacity = 0 };

    private static void Register(IslandPreview p)
    {
        lock (Live)
        {
            Live.RemoveAll(w => !w.TryGetTarget(out var x) || ReferenceEquals(x, p));
            Live.Add(new WeakReference<IslandPreview>(p));
        }
    }

    private static void Unregister(IslandPreview p)
    {
        lock (Live) Live.RemoveAll(w => !w.TryGetTarget(out var x) || ReferenceEquals(x, p));
    }

    // ── 做假內容用的小元件(和島上的字級、顏色一致) ──

    private static readonly FontFamily Icons = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    /// <summary>文字;dim = 灰色次要文字。</summary>
    public static TextBlock Text(string text, double size = 13, bool dim = false, bool bold = false)
    {
        var t = new TextBlock
        {
            Text = text,
            FontSize = size,
            Foreground = dim ? new SolidColorBrush(Color.FromRgb(0xA0, 0xA0, 0xA5)) : Brushes.White,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        return t;   // 字型從預覽繼承(跟著主題的字型)
    }

    /// <summary>強調色的文字。</summary>
    public static TextBlock AccentText(string text, double size = 13)
    {
        var t = Text(text, size);
        t.SetResourceReference(TextBlock.ForegroundProperty, IslandTheme.AccentSoft);
        return t;
    }

    /// <summary>圖示(Segoe Fluent Icons 的字碼);color = null 時用白色,accent = true 用強調色。</summary>
    public static TextBlock Glyph(string glyph, double size = 14, Color? color = null, bool accent = false)
    {
        var t = new TextBlock { Text = glyph, FontFamily = Icons, FontSize = size, VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.White };
        if (color is { } c) t.Foreground = new SolidColorBrush(c);
        else if (accent) t.SetResourceReference(TextBlock.ForegroundProperty, IslandTheme.AccentSoft);
        return t;
    }

    /// <summary>橫的一排,元件之間留 gap。</summary>
    public static StackPanel Row(double gap, params FrameworkElement[] items)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        for (int i = 0; i < items.Length; i++)
        {
            if (i > 0) items[i].Margin = new Thickness(gap, items[i].Margin.Top, items[i].Margin.Right, items[i].Margin.Bottom);
            p.Children.Add(items[i]);
        }
        return p;
    }

    /// <summary>直的一疊。</summary>
    public static StackPanel Column(double gap, params FrameworkElement[] items)
    {
        var p = new StackPanel();
        for (int i = 0; i < items.Length; i++)
        {
            if (i > 0) items[i].Margin = new Thickness(items[i].Margin.Left, gap, items[i].Margin.Right, items[i].Margin.Bottom);
            p.Children.Add(items[i]);
        }
        return p;
    }

    /// <summary>假封面:圓角方塊 + 漸層(不用真的專輯封面)。</summary>
    public static Border Art(double size, Color a, Color b) => new()
    {
        Width = size,
        Height = size,
        CornerRadius = new CornerRadius(size / 5),
        Background = new LinearGradientBrush(a, b, 45),
        VerticalAlignment = VerticalAlignment.Center,
    };

    /// <summary>強調色的進度條。</summary>
    public static Grid Progress(double fraction, double width = 160, double height = 4)
    {
        var track = new Border { Height = height, CornerRadius = new CornerRadius(height / 2) };
        track.SetResourceReference(Border.BackgroundProperty, IslandTheme.AccentTrack);
        var fill = new Border { Height = height, CornerRadius = new CornerRadius(height / 2), Width = width * Math.Clamp(fraction, 0, 1), HorizontalAlignment = HorizontalAlignment.Left };
        fill.SetResourceReference(Border.BackgroundProperty, IslandTheme.Accent);
        return new Grid { Width = width, VerticalAlignment = VerticalAlignment.Center, Children = { track, fill } };
    }

    /// <summary>音樂律動的 4 根小柱子(靜態高度)。</summary>
    public static StackPanel Bars()
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Height = 14 };
        foreach (var h in new[] { 6.0, 12, 8, 10 })
        {
            var b = new Border { Width = 3, Height = h, CornerRadius = new CornerRadius(1.5), Margin = new Thickness(1, 0, 1, 0), VerticalAlignment = VerticalAlignment.Bottom };
            b.SetResourceReference(Border.BackgroundProperty, IslandTheme.AccentSoft);
            p.Children.Add(b);
        }
        return p;
    }

    /// <summary>展開面板上方的假分頁列,current = 選中的那個。</summary>
    public static StackPanel Tabs(string current, params string[] tabs)
    {
        // 和島上展開時的分頁列一樣:24 高、圓角 12、左右 10 的內距,沒選到的是灰字
        var p = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        foreach (var t in tabs)
        {
            var label = Text(t, 11.5);
            label.VerticalAlignment = VerticalAlignment.Center;
            var b = new Border { CornerRadius = new CornerRadius(12), Height = 24, Padding = new Thickness(10, 0, 10, 0), Child = label };
            if (t == current)
            {
                b.SetResourceReference(Border.BackgroundProperty, IslandTheme.AccentDim);
                label.SetResourceReference(TextBlock.ForegroundProperty, IslandTheme.AccentSoft);
            }
            else label.Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A));
            p.Children.Add(b);
        }
        return p;
    }

    /// <summary>展開面板:上面分頁列,下面內容。</summary>
    public static DockPanel Panel(string tab, FrameworkElement body, params string[] tabs)
    {
        // 版面照島上的展開畫面:分頁列(右邊有設定齒輪)外距 10,8,10,0;內容外距 12,6,12,10
        var d = new DockPanel { LastChildFill = true, Margin = new Thickness(0.01, 0, 0, 0) };
        var row = new Grid { Height = 24, Margin = new Thickness(10, 8, 10, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        var strip = Tabs(tab, tabs.Length == 0 ? [tab] : tabs);
        Grid.SetColumn(strip, 1);
        row.Children.Add(strip);
        var gear = Glyph("\uE713", 12);
        gear.Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x8A, 0x8A));
        gear.HorizontalAlignment = HorizontalAlignment.Center;
        Grid.SetColumn(gear, 2);
        row.Children.Add(gear);
        DockPanel.SetDock(row, Dock.Top);
        d.Children.Add(row);
        body.Margin = new Thickness(12, 6, 12, 10);
        d.Children.Add(body);
        return d;
    }

    /// <summary>一排的標準樣子:左圖示 + 標題 + 灰色副標。</summary>
    public static StackPanel Line(string glyph, string title, string? sub = null, bool accentGlyph = true)
    {
        var items = new List<FrameworkElement> { Glyph(glyph, 14, accent: accentGlyph), Text(title, 13) };
        if (!string.IsNullOrEmpty(sub)) items.Add(Text(sub, 12, dim: true));
        return Row(8, [.. items]);
    }
}
