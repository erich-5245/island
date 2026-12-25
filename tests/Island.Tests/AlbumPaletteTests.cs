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
    public void Glow_colors_are_bright_enough_and_shifted_when_missing()
    {
        var brown = Color.FromRgb(0x63, 0x3A, 0x1D);   // 太暗的咖啡色
        var glow = FlowingLight.Glow(brown, 0);
        Assert.True(Math.Max(glow.R, Math.Max(glow.G, glow.B)) > 0xB0);
        Assert.NotEqual(glow, FlowingLight.Glow(brown, 1));
        Assert.NotEqual(FlowingLight.Glow(brown, 1), FlowingLight.Glow(brown, 2));
    }
}
