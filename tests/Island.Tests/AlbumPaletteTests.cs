using System.Windows.Media;
using System.Windows.Media.Imaging;
using Island.Modules.Media;
using Xunit;

namespace Island.Tests;

public class AlbumPaletteTests
{
    private static BitmapSource Image(params Color[] stripes)
    {
        const int size = 48;
        var pixels = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                var c = stripes[x * stripes.Length / size];
                int i = (y * size + x) * 4;
                pixels[i] = c.B; pixels[i + 1] = c.G; pixels[i + 2] = c.R; pixels[i + 3] = 255;
            }
        var bmp = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, pixels, size * 4);
        bmp.Freeze();
        return bmp;
    }

    [Fact]
    public void Grayscale_cover_has_no_colors()
    {
        Assert.Empty(AlbumColor.Palette(Image(Colors.Black, Colors.Gray, Colors.White)));
        Assert.Null(AlbumColor.Extract(Image(Colors.Black, Colors.Gray)));
    }

    [Fact]
    public void Picks_distinct_hues_strongest_first()
    {
        var red = Color.FromRgb(200, 40, 40);
        var blue = Color.FromRgb(40, 70, 200);
        var palette = AlbumColor.Palette(Image(red, red, blue));
        Assert.Equal(2, palette.Count);
        Assert.True(palette[0].R > palette[0].B);   // 紅色面積大,排第一
        Assert.True(palette[1].B > palette[1].R);
        Assert.Equal(palette[0], AlbumColor.Extract(Image(red, red, blue)));
    }

    [Fact]
    public void Glow_colors_keep_the_cover_look_but_show_on_black()
    {
        var brown = Color.FromRgb(0x63, 0x3A, 0x1D);   // 太暗的咖啡色:要亮到看得到,但還是暖色
        var glow = FlowingLight.Glow(brown, 0);
        Assert.True(Math.Max(glow.R, Math.Max(glow.G, glow.B)) > 0x90);
        Assert.True(glow.R > glow.B);
        Assert.NotEqual(glow, FlowingLight.Glow(brown, 1));   // 同色重複使用時深淺錯開
        Assert.NotEqual(FlowingLight.Glow(brown, 1), FlowingLight.Glow(brown, 2));

        var gray = FlowingLight.Glow(Color.FromRgb(0x50, 0x50, 0x50), 0);   // 灰色不會被加上顏色
        Assert.True(Math.Abs(gray.R - gray.B) < 6 && Math.Abs(gray.R - gray.G) < 6);

        var pastel = FlowingLight.Glow(Color.FromRgb(0xF0, 0xC8, 0xD2), 0);  // 粉彩不會被調成鮮豔的紅
        Assert.True(Math.Min(pastel.R, Math.Min(pastel.G, pastel.B)) > 0x70);
    }

    [Fact]
    public void Gray_glow_is_fainter_than_colored_glow() =>
        Assert.True(FlowingLight.GlowAlpha(Color.FromRgb(0xC0, 0xC0, 0xC0)) < FlowingLight.GlowAlpha(Color.FromRgb(0xE0, 0x40, 0x60)));

    private static (double, double, double)[] Pixels(params (Color Color, int Count)[] parts) =>
        parts.SelectMany(p => Enumerable.Repeat((p.Color.R / 255.0, p.Color.G / 255.0, p.Color.B / 255.0), p.Count)).ToArray();

    [Fact]
    public void Glow_palette_finds_the_main_colors_biggest_first()
    {
        var navy = Color.FromRgb(0x1C, 0x2A, 0x55);
        var gold = Color.FromRgb(0xD8, 0xB0, 0x48);
        var cream = Color.FromRgb(0xF2, 0xE8, 0xD8);
        var palette = AlbumColor.GlowPalette(Pixels((navy, 300), (gold, 180), (cream, 96)));
        Assert.Equal(3, palette.Count);
        Assert.Contains(palette, c => c.B > c.R && c.B > 0x40);              // 深藍
        Assert.Contains(palette, c => c.R > 0xC0 && c.B < 0x70);             // 金色
        Assert.Contains(palette, c => c.R > 0xE0 && c.B > 0xC0);             // 米白
    }

    [Fact]
    public void Glow_palette_keeps_grayscale_and_tinted_covers()
    {
        // 黑白封面:幾種灰,不再是固定的一組
        var bw = AlbumColor.GlowPalette(Pixels((Colors.Black, 300), (Color.FromRgb(0x80, 0x80, 0x80), 150), (Colors.White, 126)));
        Assert.NotEmpty(bw);
        Assert.All(bw, c => Assert.True(Math.Abs(c.R - c.B) < 4));

        // 帶藍的灰(冷色調照片):留下藍灰,不會被當成黑白
        var steel = AlbumColor.GlowPalette(Pixels((Color.FromRgb(0x5A, 0x6A, 0x80), 400), (Color.FromRgb(0x20, 0x24, 0x2C), 176)));
        Assert.True(steel[0].B > steel[0].R + 0x10);
    }

    [Fact]
    public void Glow_palette_ignores_tiny_specks_and_handles_single_color()
    {
        var red = Color.FromRgb(0xC0, 0x20, 0x30);
        var palette = AlbumColor.GlowPalette(Pixels((red, 570), (Colors.Lime, 4)));   // 不到 1% 的綠色小點
        Assert.Single(palette);
        Assert.Empty(AlbumColor.GlowPalette(Array.Empty<(double, double, double)>()));
    }

    [Fact]
    public void Glow_palette_keeps_bright_accents_on_gray_covers()
    {
        // 大片灰白(像黑白照片)上有一小塊鮮紅的字:紅色要留下來,不能被灰色擠掉
        var palette = AlbumColor.GlowPalette(Pixels(
            (Color.FromRgb(0x50, 0x50, 0x50), 250), (Color.FromRgb(0xA0, 0xA0, 0xA0), 200),
            (Color.FromRgb(0xE0, 0xE0, 0xE0), 120), (Color.FromRgb(0xC8, 0x30, 0x30), 12)));
        Assert.Contains(palette, c => c.R > 0xA0 && c.G < 0x60 && c.B < 0x60);
    }

    [Fact]
    public void Glow_palette_keeps_several_hues_on_colorful_covers()
    {
        // 黑底上的彩虹方塊:各種顏色分開取,不會被平均成灰色,也不會取到黑色
        var palette = AlbumColor.GlowPalette(Pixels(
            (Color.FromRgb(0x08, 0x08, 0x08), 400),
            (Color.FromRgb(0xE0, 0x30, 0x30), 40), (Color.FromRgb(0x30, 0xB0, 0x40), 40),
            (Color.FromRgb(0x30, 0x60, 0xE0), 40), (Color.FromRgb(0xF0, 0xC0, 0x20), 40)));
        Assert.Equal(4, palette.Count);
        Assert.All(palette, c => Assert.True(Math.Max(c.R, Math.Max(c.G, c.B)) > 0x90));
    }

    [Fact]
    public void Pale_covers_give_soft_glow_not_strong_color()
    {
        // 幾乎全白的淡粉、米白封面:光要是淡淡的粉、米色,不能變成濃桃紅、金黃
        foreach (var pale in new[] { Color.FromRgb(0xFC, 0xDE, 0xE1), Color.FromRgb(0xFD, 0xF8, 0xE6) })
        {
            var g = FlowingLight.Glow(pale, 0);
            int spread = Math.Max(g.R, Math.Max(g.G, g.B)) - Math.Min(g.R, Math.Min(g.G, g.B));
            Assert.InRange(spread, 8, 0x50);
        }
    }

    [Fact]
    public void White_border_does_not_take_the_main_glow()
    {
        // 大白框 + 中間紫色照片:紫色排第一(拿到最大團的光),白色還是留著
        var palette = AlbumColor.GlowPalette(Pixels(
            (Color.FromRgb(0xFF, 0xFE, 0xFF), 330), (Color.FromRgb(0x91, 0x64, 0x8E), 150),
            (Color.FromRgb(0xCB, 0xAD, 0xCD), 60)));
        Assert.True(palette[0].R < 0xD0);
        Assert.Contains(palette, c => c.R > 0xF0 && c.G > 0xF0);
    }

    private static double Hue(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
        if (d == 0) return 0;
        double h = max == r ? (g - b) / d % 6 : max == g ? (b - r) / d + 2 : (r - g) / d + 4;
        return (h * 60 + 360) % 360;
    }

    [Fact]
    public void Glow_palette_keeps_two_close_hues_apart_when_a_few_pixels_sit_between_them()
    {
        // 紅(0°)和橘(約 37°)中間夾一個過渡像素(約 20°):不能被合成一個紅橘色
        var palette = AlbumColor.GlowPalette(Pixels(
            (Color.FromRgb(220, 40, 40), 150), (Color.FromRgb(220, 150, 40), 150),
            (Color.FromRgb(220, 100, 40), 1), (Color.FromRgb(0x80, 0x80, 0x80), 275)));
        Assert.Contains(palette, c => Hue(c) < 8 || Hue(c) > 352);
        Assert.Contains(palette, c => Hue(c) is > 30 and < 45);
    }

    [Fact]
    public void Glow_palette_respects_small_counts_and_empty_covers()
    {
        var gray = Color.FromRgb(0x80, 0x80, 0x80);
        var one = AlbumColor.GlowPalette(Pixels((gray, 400), (Colors.Red, 40), (Colors.Blue, 40)), count: 1);
        Assert.Single(one);
        Assert.Empty(AlbumColor.GlowPalette(Pixels((Colors.Black, 576))));   // 全黑
        Assert.Empty(AlbumColor.GlowPalette((BitmapSource?)null));
    }

    [Fact]
    public void Glow_palette_reads_real_images_in_the_right_channel_order()
    {
        var red = Color.FromRgb(200, 40, 40);
        var blue = Color.FromRgb(40, 70, 200);
        var palette = AlbumColor.GlowPalette(Image(red, blue));
        Assert.Contains(palette, c => c.R > c.B + 80);
        Assert.Contains(palette, c => c.B > c.R + 80);
    }

    [Fact]
    public void Glow_palette_skips_muddy_dark_colors_when_others_exist()
    {
        var palette = AlbumColor.GlowPalette(Pixels(
            (Color.FromRgb(0x30, 0x2A, 0x26), 400), (Color.FromRgb(0xD0, 0x90, 0x30), 100)));
        Assert.Single(palette);
        // 只有深色時還是要給(調亮後用)
        Assert.NotEmpty(AlbumColor.GlowPalette(Pixels((Color.FromRgb(0x30, 0x2A, 0x26), 400))));
    }

    [Theory]
    [InlineData(1, new[] { 0, 0, 0, 0 })]
    [InlineData(2, new[] { 0, 1, 0, 1 })]
    [InlineData(3, new[] { 0, 1, 2, 0 })]
    [InlineData(4, new[] { 0, 1, 2, 3 })]
    public void Biggest_blobs_get_the_main_color(int colors, int[] expected) =>
        Assert.Equal(expected, Enumerable.Range(0, 4).Select(b => FlowingLight.Slot(b, colors)));

    [Theory]
    [InlineData(0, 0, 230, 0)]
    [InlineData(230, 0, 230, 1)]
    [InlineData(115, 0, 230, 0.5)]
    [InlineData(1, 1, 1.35, 0)]
    [InlineData(-50, 0, 230, 0)]
    public void Glow_phase_matches_the_sine_ease(double now, double from, double to, double expected) =>
        Assert.Equal(expected, FlowingLight.Phase(now, from, to), 3);

    [Fact]
    public void Glow_phase_round_trips_through_the_ease()
    {
        // 值 = (1 - cos(πt)) / 2:從相位算回來的位置要跟原本一樣,繼續流動才不會跳
        foreach (double t in new[] { 0.1, 0.3, 0.7, 0.9 })
        {
            double value = 0 + 230 * (1 - Math.Cos(Math.PI * t)) / 2;
            Assert.Equal(t, FlowingLight.Phase(value, 0, 230), 6);
        }
    }
}
