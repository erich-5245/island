using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace Island.Modules.Media;

/// <summary>
/// 播放分頁背後的流動光影:四團用專輯顏色畫的柔光(放射狀漸層的橢圓),慢慢漂移、放大縮小。
/// 效能:
/// - 不用 BlurEffect(WPF 的即時模糊很貴),柔邊靠漸層本身;邊緣用一張橢圓遮罩淡出,不會有切邊或露出圓角外。
/// - 動畫限制每秒 20 格(漂移很慢,20 格看不出差別),半圈 4.5~8 秒;只有「展開 + 停在播放分頁 + 正在播放」時跑(由媒體模組控制),
///   其他時候暫停在原地或整層隱藏,不佔 CPU。
/// </summary>
internal sealed class FlowingLight : Grid
{
    private const int FrameRate = 20;
    private static readonly Duration ColorFade = new(TimeSpan.FromMilliseconds(700));

    /// <summary>每團光:左上角位置、大小,漂移距離與週期(秒)。數值依播放分頁約 380×135 的範圍調整。</summary>
    private static readonly (double X, double Y, double W, double H, double Dx, double Dy, double Tx, double Ty, double Ts)[] Specs =
    [
        (-60, -50, 200, 160, 230, 45, 6, 4.5, 5),
        (210, -40, 190, 150, -240, 55, 7, 5.5, 6),
        (40, 25, 210, 150, 170, -65, 5, 7, 4.5),
        (250, 35, 170, 130, -170, -55, 8, 6, 5.5),
    ];

    private readonly GradientStop[] _inner = new GradientStop[Specs.Length];
    private readonly GradientStop[] _middle = new GradientStop[Specs.Length];
    private readonly GradientStop[] _outer = new GradientStop[Specs.Length];
    /// <summary>要動的屬性:對象、屬性、起點、往哪個值、半圈秒數。</summary>
    private readonly List<(DependencyObject Target, DependencyProperty Property, double From, double To, double Seconds)> _moves = [];
    private bool _running;
    private IReadOnlyList<Color>? _palette;

    public FlowingLight()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        Opacity = 0;

        // 邊緣淡出:中間全亮,往外到邊上完全透明(也蓋掉面板圓角外面)。
        // 用實際大小(Absolute)算:預設的相對座標是以「內容範圍」為準,光團超出框時遮罩會被撐大而對不齊邊緣。
        // 中心稍微往下,上緣(靠分頁列那邊)淡得比較快,不會有一條橫線。
        SizeChanged += (_, e) => OpacityMask = Mask(e.NewSize);

        var canvas = new Canvas();
        Children.Add(canvas);

        for (int i = 0; i < Specs.Length; i++)
        {
            var s = Specs[i];
            _inner[i] = new GradientStop(Colors.Transparent, 0);
            _middle[i] = new GradientStop(Colors.Transparent, 0.45);
            _outer[i] = new GradientStop(Colors.Transparent, 1);
            var brush = new RadialGradientBrush { GradientStops = { _inner[i], _middle[i], _outer[i] } };

            var scale = new ScaleTransform(1, 1, s.W / 2, s.H / 2);
            var move = new TranslateTransform();
            var ellipse = new Ellipse
            {
                Width = s.W,
                Height = s.H,
                Fill = brush,
                RenderTransform = new TransformGroup { Children = { scale, move } },
            };
            Canvas.SetLeft(ellipse, s.X);
            Canvas.SetTop(ellipse, s.Y);
            canvas.Children.Add(ellipse);

            _moves.Add((move, TranslateTransform.XProperty, 0, s.Dx, s.Tx));
            _moves.Add((move, TranslateTransform.YProperty, 0, s.Dy, s.Ty));
            _moves.Add((scale, ScaleTransform.ScaleXProperty, 1, 1.35, s.Ts));
            _moves.Add((scale, ScaleTransform.ScaleYProperty, 1, 0.8, s.Ts * 1.3));
        }
    }

    private static Brush Mask(Size size)
    {
        var center = new Point(size.Width / 2, size.Height * 0.58);
        var mask = new RadialGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            Center = center,
            GradientOrigin = center,
            RadiusX = size.Width * 0.6,
            RadiusY = size.Height * 0.6,
        };
        mask.GradientStops.Add(new GradientStop(Colors.White, 0));
        mask.GradientStops.Add(new GradientStop(Colors.White, 0.4));
        mask.GradientStops.Add(new GradientStop(Colors.Transparent, 1));
        mask.Freeze();
        return mask;
    }

    /// <summary>
    /// 換顏色(animate = 漸變;看不到的時候直接換,不跑動畫)。palette = 封面的主要顏色(最多 4 個,重要的在前),
    /// 第 1 個給最大的兩團光;顏色不夠時同一個顏色深淺錯開再用一次。空清單(沒有封面)= 淡淡的灰白光。
    /// </summary>
    public void SetPalette(IReadOnlyList<Color> palette, bool animate = true)
    {
        if (_palette is not null && _palette.SequenceEqual(palette)) return;
        _palette = palette;
        int version = ++_paletteVersion;
        for (int i = 0; i < Specs.Length; i++)
        {
            var c = palette.Count == 0 ? Gray(i) : Glow(palette[Slot(i, palette.Count)], i / palette.Count);
            byte inner = palette.Count == 0 ? GrayAlpha(i) : GlowAlpha(c);
            Fade(_inner[i], Color.FromArgb(inner, c.R, c.G, c.B), version, animate);
            Fade(_middle[i], Color.FromArgb((byte)(inner * 0.5), c.R, c.G, c.B), version, animate);
            Fade(_outer[i], Color.FromArgb(0, c.R, c.G, c.B), version, animate);
        }
    }

    /// <summary>
    /// 開始 / 繼續流動:永遠在完整的起點↔終點之間來回,從暫停時的位置接著走(不會跳)。
    /// 只設 To 的話,WPF 會拿目前的值當起點,每暫停一次來回的範圍就縮一些,幾次之後光就不動了。
    /// </summary>
    public void Run()
    {
        FadeOpacity(1.0);
        if (_running) return;
        _running = true;
        // 直接對每個變形物件啟動動畫(Storyboard 以 SetTarget 指向變形物件時不會動,也不報錯)
        foreach (var (target, property, from, to, seconds) in _moves)
        {
            double now = (double)target.GetValue(property);
            var anim = new DoubleAnimation
            {
                From = from,
                To = to,
                Duration = new Duration(TimeSpan.FromSeconds(seconds)),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
                BeginTime = TimeSpan.FromSeconds(-Phase(now, from, to) * seconds),   // 從目前的位置開始
            };
            Timeline.SetDesiredFrameRate(anim, FrameRate);
            ((Animatable)target).BeginAnimation(property, anim);
        }
    }

    /// <summary>
    /// 停在目前的樣子(暫停播放時光影變淡、不動)。
    /// 把動畫整個拿掉、把當下的值留下來:WPF 的動畫就算暫停,時鐘還是會一直跑(實測約 0.17% CPU),拿掉才是真的 0。
    /// </summary>
    public void Pause(bool animate = true)
    {
        FadeOpacity(0.45, animate);
        if (!_running) return;
        _running = false;
        var now = _moves.Select(m => (double)m.Target.GetValue(m.Property)).ToArray();
        for (int i = 0; i < _moves.Count; i++)
        {
            ((Animatable)_moves[i].Target).BeginAnimation(_moves[i].Property, null);
            _moves[i].Target.SetValue(_moves[i].Property, now[i]);
        }
    }

    public bool IsRunning => _running;

    private double _targetOpacity;

    private void FadeOpacity(double to, bool animate = true)
    {
        if (Math.Abs(_targetOpacity - to) < 0.01) return;   // 同一個目標不要重跑(媒體狀態常常更新)
        _targetOpacity = to;
        if (!animate)
        {
            BeginAnimation(OpacityProperty, null);
            Opacity = to;
            return;
        }
        var anim = new DoubleAnimation(to, ColorFade);
        Timeline.SetDesiredFrameRate(anim, FrameRate);
        // 跑完就把動畫拿掉、直接留下數值:停在終點(HoldEnd)的動畫時鐘還會繼續跑,暫停時就不是 0 CPU
        anim.Completed += (_, _) =>
        {
            if (Math.Abs(_targetOpacity - to) > 0.01) return;   // 期間又換了目標
            BeginAnimation(OpacityProperty, null);
            Opacity = to;
        };
        BeginAnimation(OpacityProperty, anim);
    }

    private int _paletteVersion;

    /// <summary>
    /// 目前的值落在起點→終點的哪個時間點(0~1),反推 SineEase(EaseInOut):值 = (1 - cos(πt)) / 2。
    /// </summary>
    internal static double Phase(double now, double from, double to)
    {
        if (Math.Abs(to - from) < 1e-9) return 0;
        double f = Math.Clamp((now - from) / (to - from), 0, 1);
        return Math.Acos(1 - 2 * f) / Math.PI;
    }

    private void Fade(GradientStop stop, Color to, int version, bool animate)
    {
        if (!animate)
        {
            stop.BeginAnimation(GradientStop.ColorProperty, null);
            stop.Color = to;
            return;
        }
        var anim = new ColorAnimation(to, ColorFade);
        Timeline.SetDesiredFrameRate(anim, FrameRate);
        anim.Completed += (_, _) =>
        {
            if (version != _paletteVersion) return;   // 期間又換了顏色,交給新的動畫(不能比顏色:漸變終點會有一點誤差)
            stop.BeginAnimation(GradientStop.ColorProperty, null);
            stop.Color = to;
        };
        stop.BeginAnimation(GradientStop.ColorProperty, anim);
    }

    /// <summary>第 i 團光用哪個顏色:最重要的顏色用兩團(兩色時 0、2,三色時 0、3),其他依序。</summary>
    internal static int Slot(int blob, int colors) => colors switch
    {
        1 => 0,
        2 => blob is 0 or 2 ? 0 : 1,
        3 => blob switch { 0 => 0, 1 => 1, 2 => 2, _ => 0 },
        _ => blob switch { 0 => 0, 1 => 1, 2 => 2, _ => 3 } % colors,
    };

    /// <summary>
    /// 把封面顏色調成適合當光的樣子:色相、鮮豔程度照封面(粉彩還是粉彩、灰還是灰),
    /// 只把亮度拉到黑底上看得到的範圍,稍微提一點飽和度補回發光時變淡的感覺。
    /// variant = 同一個顏色第幾次使用(顏色不夠時),深淺錯開、色相微調,才看得出是好幾團在流動。
    /// </summary>
    internal static Color Glow(Color c, int variant)
    {
        var (h, s, l) = ToHsl(c);
        bool pale = l > 0.72;
        // 色彩的「濃度」看 chroma(最亮和最暗通道的差),不看 HSL 飽和度:
        // 接近白色的淡粉、米白,HSL 飽和度會很高,直接拿去調暗會變成很濃的桃紅、金黃
        double chroma = s * (1 - Math.Abs(2 * l - 1));
        bool gray = s < 0.08 || chroma < 0.035;
        if (!gray) s = Math.Min(1, s * 1.15 + 0.05);
        // 灰白色的光要亮一點才看得出來(暗灰在黑底上幾乎看不到);有顏色的只拉到看得到的範圍
        l = gray ? Math.Clamp(l, 0.55, 0.8) : Math.Clamp(l, 0.38, 0.72);
        l += variant switch { 1 => 0.12, 2 => -0.1, 3 => 0.06, _ => 0 };
        l = Math.Clamp(l, 0.3, 0.82);
        if (gray) s = Math.Min(s, 0.06);
        else if (pale)
        {
            // 淡色調暗時保持差不多的濃度(稍微加強一點才看得出色調),粉彩還是粉彩
            double room = 1 - Math.Abs(2 * l - 1);
            if (room > 0) s = Math.Min(s, chroma * 1.7 / room);
        }
        if (s >= 0.15) h = (h + variant switch { 1 => 10, 2 => -10, 3 => 5, _ => 0 } + 360) % 360;
        return FromHsl(h, s, l);
    }

    /// <summary>光的濃度:有顏色的濃一點;灰白色太濃會像一片白霧,淡一點。</summary>
    internal static byte GlowAlpha(Color glow)
    {
        var (_, s, l) = ToHsl(glow);
        double a = 0x64 + Math.Min(1, s / 0.25) * 0x3C;
        if (l > 0.7) a *= 0.85;
        return (byte)Math.Round(a);
    }

    /// <summary>黑白封面:銀白、冷灰、暖灰交錯,亮度也不同,才看得出好幾團在流動。</summary>
    private static Color Gray(int i) => i switch
    {
        0 => Color.FromRgb(0xE8, 0xE8, 0xEC),
        1 => Color.FromRgb(0x8C, 0x96, 0xA8),
        2 => Color.FromRgb(0xB0, 0xA8, 0x9C),
        _ => Color.FromRgb(0xFF, 0xFF, 0xFF),
    };

    private static byte GrayAlpha(int i) => i switch { 0 => 0x4C, 1 => 0x70, 2 => 0x48, _ => 0x30 };

    private static (double H, double S, double L) ToHsl(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
        double l = (max + min) / 2;
        if (d < 1e-6) return (0, 0, l);
        double s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
        double h = max == r ? (g - b) / d + (g < b ? 6 : 0) : max == g ? (b - r) / d + 2 : (r - g) / d + 4;
        return (h * 60, s, l);
    }

    private static Color FromHsl(double h, double s, double l)
    {
        double c = (1 - Math.Abs(2 * l - 1)) * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = l - c / 2;
        var (r, g, b) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };
        static byte B(double v) => (byte)Math.Round(Math.Clamp(v, 0, 1) * 255);
        return Color.FromRgb(B(r + m), B(g + m), B(b + m));
    }
}
