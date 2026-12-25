using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace Island.Core;

/// <summary>
/// 拖曳排序(像 iPhone 的編輯清單):按住一張卡片上下拖,其他卡片滑開讓位,放開就排好。
/// 卡片要在同一個 Panel 裡、連續排列。卡片上的按鈕 / 下拉選單 / 開關自己會處理點擊,不會開始拖曳。
/// 拖到清單上下緣時,外層的 ScrollViewer 會跟著捲動。只在拖曳期間有計時器,平常不做任何事。
/// 沒有底色的列(例如卡片裡的一行)拖起來時會暫時加上卡片底色,浮在其他列上面才看得清楚。
/// 外掛的設定頁也可以用:<c>new IslandDragReorder(panel, rows, (from, to) =&gt; …)</c>,每列放一個 <see cref="Handle"/> 提示可以拖。
/// </summary>
public sealed class IslandDragReorder
{
    private const double StartDistance = 4;     // 移動超過幾 px 才算開始拖(避免點一下就動)
    private const double EdgeZone = 40;         // 離捲動區上下緣多近時自動捲動
    private static readonly Duration SlideDuration = new(TimeSpan.FromMilliseconds(140));

    private readonly Panel _panel;
    private readonly List<FrameworkElement> _items;
    private readonly Action<int, int> _moved;

    private FrameworkElement? _pressed;
    private Point _pressPoint;
    private bool _dragging;
    private int _from;
    private int _target;
    private double[] _tops = [];
    private double[] _heights = [];
    private double _slot;
    private ScrollViewer? _scroller;
    private DispatcherTimer? _scrollTimer;
    private readonly Dictionary<FrameworkElement, double> _shifts = [];

    /// <param name="moved">放開後呼叫(原本位置, 新位置);卡片已經在 Panel 裡移好了。</param>
    public IslandDragReorder(Panel panel, IEnumerable<FrameworkElement> items, Action<int, int> moved)
    {
        _panel = panel;
        _items = items.ToList();
        _moved = moved;
        foreach (var item in _items)
        {
            item.RenderTransform = new TranslateTransform();
            if (item is Border { Background: null } b) b.Background = Brushes.Transparent;   // 空白處也要能按住
            else if (item is Panel { Background: null } pnl) pnl.Background = Brushes.Transparent;
            item.MouseLeftButtonDown += OnDown;
            item.MouseMove += OnMove;
            item.MouseLeftButtonUp += (_, _) => Finish();
            item.LostMouseCapture += (_, _) => Finish();
        }
    }

    /// <summary>拖曳把手(右側的三條線),提示可以拖。</summary>
    public static FrameworkElement Handle() => new TextBlock
    {
        Text = "\uE76F",
        FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
        FontSize = 14,
        Opacity = 0.55,
        Margin = new Thickness(16, 0, 0, 0),
        Padding = new Thickness(4, 6, 0, 6),
        VerticalAlignment = VerticalAlignment.Center,
        Background = Brushes.Transparent,
        Cursor = Cursors.SizeNS,
        ToolTip = "拖曳調整順序",
    };

    private void OnDown(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled || sender is not FrameworkElement item) return;   // 按鈕、開關等已經處理了
        _pressed = item;
        _pressPoint = e.GetPosition(_panel);
        item.CaptureMouse();
        e.Handled = true;
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        if (_pressed is null) return;
        if (!_dragging)
        {
            if (Math.Abs(e.GetPosition(_panel).Y - _pressPoint.Y) < StartDistance) return;
            Begin();
        }
        Update();
    }

    private void Begin()
    {
        _dragging = true;
        _from = _target = _items.IndexOf(_pressed!);
        _tops = _items.Select(i => i.TransformToAncestor(_panel).Transform(new Point(0, 0)).Y).ToArray();
        _heights = _items.Select(i => i.ActualHeight).ToArray();
        _slot = _heights[_from] + _pressed!.Margin.Top + _pressed.Margin.Bottom;
        Panel.SetZIndex(_pressed, 10);
        Lift(_pressed, true);
        _pressed.Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Opacity = 0.45, Color = Colors.Black };

        _scroller = FindScroller(_panel);
        if (_scroller is not null)
        {
            _scrollTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
            _scrollTimer.Tick += (_, _) => AutoScroll();
            _scrollTimer.Start();
        }
    }

    private void Update()
    {
        if (!_dragging || _pressed is null) return;
        double dy = Mouse.GetPosition(_panel).Y - _pressPoint.Y;
        int last = _items.Count - 1;
        dy = Math.Clamp(dy, _tops[0] - _tops[_from], _tops[last] + _heights[last] - (_tops[_from] + _heights[_from]));
        ((TranslateTransform)_pressed.RenderTransform).Y = dy;

        // 拖著的卡片中心經過哪些卡片的中心,那些卡片就往反方向滑開一格
        double center = _tops[_from] + _heights[_from] / 2 + dy;
        int target = _from;
        for (int j = 0; j < _items.Count; j++)
        {
            if (j == _from) continue;
            double other = _tops[j] + _heights[j] / 2;
            double shift = 0;
            if (j > _from && other < center) { shift = -_slot; target++; }
            else if (j < _from && other > center) { shift = _slot; target--; }
            Slide(_items[j], shift);
        }
        _target = target;
    }

    private void Slide(FrameworkElement item, double to)
    {
        var t = (TranslateTransform)item.RenderTransform;
        if (_shifts.TryGetValue(item, out var current) ? Math.Abs(current - to) < 0.5 : Math.Abs(to) < 0.5) return;   // 已經在往那裡滑
        _shifts[item] = to;
        t.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(to, SlideDuration) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    private void AutoScroll()
    {
        if (_scroller is null) return;
        double y = Mouse.GetPosition(_scroller).Y;
        double step = y < EdgeZone ? -(EdgeZone - y) / 3
                    : y > _scroller.ViewportHeight - EdgeZone ? (y - (_scroller.ViewportHeight - EdgeZone)) / 3
                    : 0;
        if (Math.Abs(step) < 0.5) return;
        _scroller.ScrollToVerticalOffset(_scroller.VerticalOffset + step);
        Update();
    }

    private void Finish()
    {
        var item = _pressed;
        if (item is null) return;
        _pressed = null;
        if (item.IsMouseCaptured) item.ReleaseMouseCapture();
        if (!_dragging) return;
        _dragging = false;
        _scrollTimer?.Stop();
        _scrollTimer = null;

        // 拿掉位移,把卡片真的搬到新位置
        foreach (var i in _items)
        {
            var t = (TranslateTransform)i.RenderTransform;
            t.BeginAnimation(TranslateTransform.YProperty, null);
            t.Y = 0;
        }
        _shifts.Clear();
        Panel.SetZIndex(item, 0);
        Lift(item, false);
        item.Effect = null;

        if (_target == _from) return;
        int first = _panel.Children.IndexOf(_items[0]);
        _panel.Children.Remove(item);
        _panel.Children.Insert(first + _target, item);
        _items.RemoveAt(_from);
        _items.Insert(_target, item);
        _moved(_from, _target);
    }

    private Brush? _savedBackground;

    /// <summary>透明的列拖起來時暫時換成卡片底色(放開還原)。</summary>
    private void Lift(FrameworkElement item, bool on)
    {
        if (item is not Border border) return;
        if (on)
        {
            if (border.Background is SolidColorBrush { Color.A: > 0 }) { _savedBackground = null; return; }
            _savedBackground = border.Background;
            border.SetResourceReference(Border.BackgroundProperty, "Settings.CardBg");
        }
        else if (_savedBackground is not null)
        {
            border.Background = _savedBackground;
            _savedBackground = null;
        }
    }

    private static ScrollViewer? FindScroller(DependencyObject start)
    {
        for (var d = VisualTreeHelper.GetParent(start); d is not null; d = VisualTreeHelper.GetParent(d))
            if (d is ScrollViewer s) return s;
        return null;
    }
}
