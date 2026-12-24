using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Island.Modules.Notify;

/// <summary>
/// 跑馬燈:內容放得下就照平常顯示;放不下時先停一下讓人讀開頭,再往左等速捲到結尾。
/// 只在播放的那幾秒有動畫,平常不耗資源。
/// </summary>
internal sealed class MarqueeBox : Decorator
{
    /// <summary>開始捲之前先停多久。</summary>
    public static readonly TimeSpan Lead = TimeSpan.FromSeconds(1.2);

    /// <summary>左右淡出的寬度;捲到結尾時多捲這麼多,最後一個字才不會落在淡出區。</summary>
    private const double Edge = 8;

    private readonly TranslateTransform _shift = new();
    private readonly DispatcherTimer _lead;
    private TimeSpan _run;
    private double _full;

    public MarqueeBox()
    {
        ClipToBounds = true;
        _lead = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = Lead };
        _lead.Tick += (_, _) => { _lead.Stop(); Scroll(); };
    }

    /// <summary>在 width 這麼寬的地方,會有多少內容放不下。</summary>
    public double OverflowAt(double width) => Math.Max(0, _full - width);

    /// <summary>回到開頭;run &gt; 0 時停一下之後用 run 的時間捲到結尾。</summary>
    public void Restart(TimeSpan run)
    {
        _lead.Stop();
        _shift.BeginAnimation(TranslateTransform.XProperty, null);
        _shift.X = 0;
        OpacityMask = null;
        _run = run;
        if (run > TimeSpan.Zero) _lead.Start();
    }

    private void Scroll()
    {
        // 捲動距離用當下真正的寬度算;時間固定,所以提示結束前一定捲得完
        double over = OverflowAt(ActualWidth);
        if (over < 1 || !IsVisible) return;
        OpacityMask = EdgeFade(ActualWidth);
        _shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, -over - Edge, new Duration(_run)));
    }

    /// <summary>左右邊緣淡出,字不會被硬切一半。</summary>
    private static LinearGradientBrush EdgeFade(double width)
    {
        double edge = Math.Min(0.1, Edge / Math.Max(1, width));
        // 用絕對座標:相對座標會以整段文字(比看得到的寬)為準,淡出的位置就不對
        var b = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute, StartPoint = new Point(0, 0), EndPoint = new Point(width, 0) };
        b.GradientStops.Add(new GradientStop(Colors.Transparent, 0));
        b.GradientStops.Add(new GradientStop(Colors.Black, edge));
        b.GradientStops.Add(new GradientStop(Colors.Black, 1 - edge));
        b.GradientStops.Add(new GradientStop(Colors.Transparent, 1));
        b.Freeze();
        return b;
    }

    protected override Size MeasureOverride(Size available)
    {
        if (Child is null) return default;
        Child.RenderTransform = _shift;
        Child.Measure(new Size(double.PositiveInfinity, available.Height));
        _full = Child.DesiredSize.Width;
        return new Size(Math.Min(_full, available.Width), Child.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        Child?.Arrange(new Rect(0, 0, Math.Max(_full, final.Width), final.Height));
        return final;
    }
}
