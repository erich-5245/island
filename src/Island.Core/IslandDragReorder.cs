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
/// 卡片要在同一個 Panel 裡、由上往下連續排列。卡片上的按鈕 / 下拉選單 / 開關自己會處理點擊,不會開始拖曳。
/// 拖到清單上下緣時,外層的 ScrollViewer 會跟著捲動。只在拖曳期間有計時器,平常不做任何事。
/// 沒有底色的列(例如卡片裡的一行)拖起來時會暫時加上卡片底色,浮在其他列上面才看得清楚。
/// 外掛的設定頁也可以用:<c>new IslandDragReorder(panel, rows, (from, to) =&gt; …)</c>,每列放一個 <see cref="Handle"/> 提示可以拖。
/// 清單重建時,整批卡片換新的就好(舊的跟著卡片一起回收);只換掉部分卡片時,先對舊的呼叫 <see cref="Dispose"/>。
/// 拖曳途中卡片被移出 Panel(例如清單被重建)會直接取消,不會改順序。
/// </summary>
public sealed class IslandDragReorder : IDisposable
{
    private const double StartDistance = 4;     // 移動超過幾 px 才算開始拖(避免點一下就動)
    private const double EdgeZone = 40;         // 離捲動區上下緣多近時自動捲動
    private const double MaxScrollStep = 18;    // 每格最多捲幾 px(拖到視窗外很遠也不會捲飛)
    private static readonly Duration SlideDuration = new(TimeSpan.FromMilliseconds(140));
    private static readonly DropShadowEffect Shadow = Frozen(new DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Opacity = 0.45, Color = Colors.Black });
    private static readonly Brush FallbackCard = Frozen(new SolidColorBrush(Color.FromRgb(0x25, 0x25, 0x27)));

    private readonly Panel _panel;
    private readonly List<FrameworkElement> _items;
    private readonly Action<int, int> _moved;
    private readonly Dictionary<FrameworkElement, TranslateTransform> _offsets = [];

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
    private Effect? _savedEffect;
    private int _savedZIndex;
    private Brush? _savedBackground;
    private bool _restoreBackground;

    /// <param name="panel">放卡片的 Panel(StackPanel 之類,由上往下排)。</param>
    /// <param name="items">要能拖的卡片,依畫面順序;都要已經在 <paramref name="panel"/> 裡。少於兩張時什麼都不做。</param>
    /// <param name="moved">放開後呼叫(原本位置, 新位置),位置是在 <paramref name="items"/> 裡的索引;卡片已經在 Panel 裡移好了。</param>
    public IslandDragReorder(Panel panel, IEnumerable<FrameworkElement> items, Action<int, int> moved)
    {
        ArgumentNullException.ThrowIfNull(panel);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(moved);
        _panel = panel;
        _items = items.Where(i => i is not null).ToList();
        _moved = moved;
        if (_items.Count < 2) return;   // 一張以下沒有東西可以排
        foreach (var item in _items)
        {
            // 自己的位移:列原本就有 RenderTransform(例如滑過放大)時一起保留
            var offset = new TranslateTransform();
            _offsets[item] = offset;
            item.RenderTransform = item.RenderTransform is { } existing && existing != Transform.Identity
                ? new TransformGroup { Children = { existing, offset } }
                : offset;
            if (item is Border { Background: null } b) b.Background = Brushes.Transparent;   // 空白處也要能按住
            else if (item is Panel { Background: null } pnl) pnl.Background = Brushes.Transparent;
            item.MouseLeftButtonDown += OnDown;
            item.MouseMove += OnMove;
            item.MouseLeftButtonUp += OnUp;
            item.LostMouseCapture += OnLostCapture;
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

    /// <summary>不再讓這些卡片拖曳(拖到一半會取消)。</summary>
    public void Dispose()
    {
        Finish(apply: false);
        foreach (var item in _items)
        {
            item.MouseLeftButtonDown -= OnDown;
            item.MouseMove -= OnMove;
            item.MouseLeftButtonUp -= OnUp;
            item.LostMouseCapture -= OnLostCapture;
        }
        _offsets.Clear();
        _items.Clear();
    }

    private void OnDown(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled || sender is not FrameworkElement item || _pressed is not null) return;   // 按鈕、開關等已經處理了
        if (!_panel.Children.Contains(item)) return;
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
            if (!Begin()) { Finish(apply: false); return; }
        }
        Update();
    }

    private void OnUp(object sender, MouseButtonEventArgs e) => Finish(apply: true);

    // 失去滑鼠(切到別的視窗、卡片被移出畫面):卡片還在原處就照放開處理,被移走了就取消
    private void OnLostCapture(object sender, MouseEventArgs e) => Finish(apply: true);

    private bool StillInPanel() => _items.All(i => _panel.Children.Contains(i));

    private bool Begin()
    {
        if (_pressed is null || !StillInPanel()) return false;
        _dragging = true;
        _from = _target = _items.IndexOf(_pressed);
        try
        {
            _tops = _items.Select(i => i.TransformToAncestor(_panel).Transform(new Point(0, 0)).Y - _offsets[i].Y).ToArray();
        }
        catch (InvalidOperationException)
        {
            _dragging = false;   // 卡片不在 Panel 的視覺樹裡
            return false;
        }
        _heights = _items.Select(i => i.ActualHeight).ToArray();
        _slot = _heights[_from] + _pressed.Margin.Top + _pressed.Margin.Bottom;
        _savedZIndex = Panel.GetZIndex(_pressed);
        Panel.SetZIndex(_pressed, 10000);
        Lift(_pressed, true);
        _savedEffect = _pressed.Effect;
        _pressed.Effect = Shadow;

        _scroller = FindScroller(_panel);
        if (_scroller is not null)
        {
            _scrollTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
            _scrollTimer.Tick += (_, _) => AutoScroll();
            _scrollTimer.Start();
        }
        return true;
    }

    private void Update()
    {
        if (!_dragging || _pressed is null) return;
        double dy = Mouse.GetPosition(_panel).Y - _pressPoint.Y;
        int last = _items.Count - 1;
        dy = Math.Clamp(dy, _tops[0] - _tops[_from], _tops[last] + _heights[last] - (_tops[_from] + _heights[_from]));
        _offsets[_pressed].Y = dy;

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
        if (_shifts.TryGetValue(item, out var current) ? Math.Abs(current - to) < 0.5 : Math.Abs(to) < 0.5) return;   // 已經在往那裡滑
        _shifts[item] = to;
        _offsets[item].BeginAnimation(TranslateTransform.YProperty,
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
        double before = _scroller.VerticalOffset;
        _scroller.ScrollToVerticalOffset(Math.Clamp(before + Math.Clamp(step, -MaxScrollStep, MaxScrollStep), 0, _scroller.ScrollableHeight));
        if (Math.Abs(_scroller.VerticalOffset - before) < 0.1 && (step < 0 ? before <= 0 : before >= _scroller.ScrollableHeight)) return;   // 已經到頂 / 到底
        Update();
    }

    private void Finish(bool apply)
    {
        var item = _pressed;
        if (item is null) return;
        _pressed = null;
        if (item.IsMouseCaptured) item.ReleaseMouseCapture();
        if (!_dragging) return;
        _dragging = false;
        _scrollTimer?.Stop();
        _scrollTimer = null;
        _scroller = null;

        // 拿掉位移,還原外觀
        foreach (var t in _offsets.Values)
        {
            t.BeginAnimation(TranslateTransform.YProperty, null);
            t.Y = 0;
        }
        _shifts.Clear();
        Panel.SetZIndex(item, _savedZIndex);
        Lift(item, false);
        item.Effect = _savedEffect;
        _savedEffect = null;

        if (!apply || _target == _from || !StillInPanel()) return;   // 期間清單被換掉了:不動
        int first = _items.Min(i => _panel.Children.IndexOf(i));
        _panel.Children.Remove(item);
        _panel.Children.Insert(Math.Clamp(first + _target, 0, _panel.Children.Count), item);
        _items.RemoveAt(_from);
        _items.Insert(_target, item);
        _moved(_from, _target);
    }

    /// <summary>透明的列拖起來時暫時換成卡片底色(放開還原)。</summary>
    private void Lift(FrameworkElement item, bool on)
    {
        var property = item switch
        {
            Border => Border.BackgroundProperty,
            Panel => Panel.BackgroundProperty,
            Control => Control.BackgroundProperty,
            _ => null,
        };
        if (property is null) return;
        if (on)
        {
            _restoreBackground = false;
            if (item.GetValue(property) is SolidColorBrush { Color.A: > 0 }) return;   // 本來就有底色
            _savedBackground = item.ReadLocalValue(property) as Brush;
            _restoreBackground = true;
            if (item.TryFindResource(IslandTheme.SettingsCardBackground) is Brush) item.SetResourceReference(property, IslandTheme.SettingsCardBackground);
            else item.SetValue(property, FallbackCard);
        }
        else if (_restoreBackground)
        {
            if (_savedBackground is null) item.ClearValue(property);
            else item.SetValue(property, _savedBackground);
            _savedBackground = null;
            _restoreBackground = false;
        }
    }

    private static ScrollViewer? FindScroller(DependencyObject start)
    {
        for (var d = VisualTreeHelper.GetParent(start); d is not null; d = VisualTreeHelper.GetParent(d))
            if (d is ScrollViewer s) return s;
        return null;
    }

    private static T Frozen<T>(T f) where T : Freezable { f.Freeze(); return f; }
}
