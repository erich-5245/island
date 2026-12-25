using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Island.Modules.Media;

/// <summary>
/// 從專輯封面取出「代表色」:把畫面縮到 24×24,依色相分 24 格,
/// 每個像素以「飽和度 × 不太暗也不太亮」加權投票,取得分最高那格的平均色。
/// 黑白或灰階封面回傳 null(外殼會使用中性色)。只在換歌時算一次,成本很低。
/// <see cref="Palette"/> 另外取出最多 3 個彼此色相不同的顏色,給播放分頁的流動光影用。
/// </summary>
internal static class AlbumColor
{
    private const int Sample = 24;
    private const int Buckets = 24;

    public static Color? Extract(BitmapSource? image) => Palette(image) is [var first, ..] ? first : null;

    /// <summary>得分最高的幾個色相(第一個就是代表色);黑白封面回傳空清單。</summary>
    public static IReadOnlyList<Color> Palette(BitmapSource? image, int count = 3)
    {
        if (image is null) return [];
        try
        {
            var scaled = new TransformedBitmap(image,
                new ScaleTransform((double)Sample / image.PixelWidth, (double)Sample / image.PixelHeight));
            var bgra = new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
            int w = bgra.PixelWidth, h = bgra.PixelHeight;
            var pixels = new byte[w * h * 4];
            bgra.CopyPixels(pixels, w * 4, 0);

            var score = new double[Buckets];
            var sumR = new double[Buckets];
            var sumG = new double[Buckets];
            var sumB = new double[Buckets];

            for (int i = 0; i < pixels.Length; i += 4)
            {
                double b = pixels[i] / 255.0, g = pixels[i + 1] / 255.0, r = pixels[i + 2] / 255.0;
                double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
                double l = (max + min) / 2, d = max - min;
                if (d < 0.08 || l < 0.12 || l > 0.92) continue;       // 灰、太暗、太亮的不投票
                double s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
                double hue = max == r ? (g - b) / d + (g < b ? 6 : 0)
                           : max == g ? (b - r) / d + 2
                           : (r - g) / d + 4;
                int bucket = (int)(hue / 6 * Buckets) % Buckets;
                double weight = s * (1 - Math.Abs(l - 0.5) * 1.4);
                if (weight <= 0) continue;
                score[bucket] += weight;
                sumR[bucket] += r * weight;
                sumG[bucket] += g * weight;
                sumB[bucket] += b * weight;
            }

            var order = Enumerable.Range(0, Buckets).OrderByDescending(i => score[i]).ToArray();
            int best = order[0];
            // 有顏色的像素太少(例如黑白封面加一點點彩色字)→ 視為中性
            if (score[best] < w * h * 0.04) return [];

            var picked = new List<int> { best };
            foreach (int i in order.Skip(1))
            {
                if (picked.Count >= count || score[i] < score[best] * 0.12) break;
                // 和已選的色相至少差 2 格(30°),不然看起來是同一個顏色
                if (picked.Any(p => Math.Min(Math.Abs(p - i), Buckets - Math.Abs(p - i)) < 2)) continue;
                picked.Add(i);
            }
            return picked.Select(i =>
            {
                double k = 255 / score[i];
                return Color.FromRgb((byte)Math.Min(255, sumR[i] * k), (byte)Math.Min(255, sumG[i] * k), (byte)Math.Min(255, sumB[i] * k));
            }).ToList();
        }
        catch
        {
            return [];
        }
    }

    // ── 流動光影用的封面配色 ─────────────────────────────

    private const int Clusters = 6;

    /// <summary>
    /// 封面的主要顏色(最多 count 個,佔畫面多、看得出來的排前面),給流動光影用。
    /// 跟代表色不同:不只挑鮮豔的色相,而是把整張封面分成幾群顏色(k-means),
    /// 所以粉彩、復古褐色、帶藍的灰、黑白封面都會留下自己的樣子。沒有封面回傳空清單。
    /// </summary>
    public static IReadOnlyList<Color> GlowPalette(BitmapSource? image, int count = 4)
    {
        if (image is null) return [];
        try
        {
            var scaled = new TransformedBitmap(image,
                new ScaleTransform((double)Sample / image.PixelWidth, (double)Sample / image.PixelHeight));
            var bgra = new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
            int w = bgra.PixelWidth, h = bgra.PixelHeight;
            var bytes = new byte[w * h * 4];
            bgra.CopyPixels(bytes, w * 4, 0);
            var pixels = new (double R, double G, double B)[w * h];
            for (int i = 0; i < pixels.Length; i++)
                pixels[i] = (bytes[i * 4 + 2] / 255.0, bytes[i * 4 + 1] / 255.0, bytes[i * 4] / 255.0);
            return GlowPalette(pixels, count);
        }
        catch
        {
            return [];
        }
    }

    /// <summary>純計算(方便測試):像素(0~1 的 RGB)→ 主要顏色。</summary>
    internal static IReadOnlyList<Color> GlowPalette(IReadOnlyList<(double R, double G, double B)> pixels, int count = 4)
    {
        if (pixels.Count == 0) return [];

        // 起點:最遠點法(固定從平均色最遠的像素開始),每次結果都一樣
        var centers = new List<(double R, double G, double B)>();
        var mean = (pixels.Average(p => p.R), pixels.Average(p => p.G), pixels.Average(p => p.B));
        centers.Add(pixels.MaxBy(p => Dist(p, mean)));
        while (centers.Count < Clusters)
        {
            var far = pixels.MaxBy(p => centers.Min(c => Dist(p, c)));
            if (centers.Min(c => Dist(far, c)) < 0.0004) break;   // 剩下的都跟已有的一樣(單色封面)
            centers.Add(far);
        }

        var assign = new int[pixels.Count];
        for (int iter = 0; iter < 10; iter++)
        {
            for (int i = 0; i < pixels.Count; i++)
            {
                int best = 0;
                for (int c = 1; c < centers.Count; c++)
                    if (Dist(pixels[i], centers[c]) < Dist(pixels[i], centers[best])) best = c;
                assign[i] = best;
            }
            for (int c = 0; c < centers.Count; c++)
            {
                double r = 0, g = 0, b = 0; int n = 0;
                for (int i = 0; i < pixels.Count; i++)
                    if (assign[i] == c) { r += pixels[i].R; g += pixels[i].G; b += pixels[i].B; n++; }
                if (n > 0) centers[c] = (r / n, g / n, b / n);
            }
        }

        // 每群的分數:佔多少畫面 × 放在黑底上看不看得到(有顏色、不是全黑)
        var groups = Enumerable.Range(0, centers.Count).Select(c =>
        {
            double share = assign.Count(a => a == c) / (double)pixels.Count;
            var (hh, s, l) = Hsl(centers[c]);
            double visible = 0.35 + s * 0.9 + Math.Min(l, 0.6);
            if (l < 0.1) visible *= 0.25;                    // 幾乎全黑:光在黑底上看不到
            return (Color: centers[c], Share: share, Score: share * visible);
        })
        .Where(g => g.Share >= 0.03)                          // 太小塊的(一點點字)不算
        .OrderByDescending(g => g.Score)
        .ToList();

        var picked = new List<(double R, double G, double B)>();
        foreach (var g in groups)
        {
            if (picked.Count >= count) break;
            if (picked.Any(p => Dist(p, g.Color) < 0.012)) continue;   // 跟已選的幾乎一樣
            picked.Add(g.Color);
        }
        return picked.Select(p => Color.FromRgb(ToByte(p.R), ToByte(p.G), ToByte(p.B))).ToList();
    }

    private static double Dist((double R, double G, double B) a, (double R, double G, double B) b)
    {
        // 加權的 RGB 距離(人眼對綠色最敏感),夠用又便宜
        double dr = a.R - b.R, dg = a.G - b.G, db = a.B - b.B;
        return 0.3 * dr * dr + 0.59 * dg * dg + 0.11 * db * db;
    }

    internal static (double H, double S, double L) Hsl((double R, double G, double B) c)
    {
        double max = Math.Max(c.R, Math.Max(c.G, c.B)), min = Math.Min(c.R, Math.Min(c.G, c.B)), d = max - min;
        double l = (max + min) / 2;
        if (d < 1e-6) return (0, 0, l);
        double s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
        double h = max == c.R ? (c.G - c.B) / d + (c.G < c.B ? 6 : 0) : max == c.G ? (c.B - c.R) / d + 2 : (c.R - c.G) / d + 4;
        return (h * 60, s, l);
    }

    private static byte ToByte(double v) => (byte)Math.Round(Math.Clamp(v, 0, 1) * 255);
}
