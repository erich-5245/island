using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Island.Modules.Media;

using RGB = (double R, double G, double B);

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

    private const int MutedClusters = 4;
    private const int GlowSample = 48;   // 比代表色細:縮太小時花俏的封面會先被混成灰色
    private const int HueBuckets = 24;   // 每格 15°

    /// <summary>
    /// 封面的主要顏色(最多 count 個,重要的排前面),給流動光影用。沒有封面回傳空清單。
    /// 跟代表色不同,不只挑鮮豔的色相:
    /// - 鮮豔的像素依色相分組再平均(不同色相不會被平均成灰色,彩虹封面還是彩虹),小面積但很鮮豔的點綴也留下來;
    /// - 不鮮豔的像素(粉彩、褐色、帶藍的灰、黑白)用 k-means 分成幾群,保留封面原本的樣子;
    /// - 接近全黑的不用:光在黑底上看不到,只會浪費一團光。
    /// </summary>
    public static IReadOnlyList<Color> GlowPalette(BitmapSource? image, int count = 4)
    {
        if (image is null) return [];
        try
        {
            var scaled = new TransformedBitmap(image,
                new ScaleTransform((double)GlowSample / image.PixelWidth, (double)GlowSample / image.PixelHeight));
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
        int n = pixels.Count;
        if (n == 0) return [];
        var candidates = new List<(RGB Color, double Score, bool Vivid, double Hue)>();
        // 很暗的顏色(例如深色背景)調亮後會變成髒髒的灰,只有封面沒有別的顏色時才用

        // 1. 鮮豔的:依色相分組
        var sum = new (double R, double G, double B, int N)[HueBuckets];
        var muted = new List<RGB>();
        foreach (var p in pixels)
        {
            var (hue, sat, light) = Hsl(p);
            if (light < 0.12) continue;                                   // 接近全黑
            if (sat >= 0.35 && light >= 0.18 && light <= 0.88)
            {
                int b = (int)(hue / 360 * HueBuckets) % HueBuckets;
                sum[b] = (sum[b].R + p.R, sum[b].G + p.G, sum[b].B + p.B, sum[b].N + 1);
            }
            else muted.Add(p);
        }
        // 每格連同左右各一格一起算(45°):同一種紅散在相鄰幾格時,合起來才看得出它其實很多
        int vividCount = 0;
        for (int b = 0; b < HueBuckets; b++) vividCount += sum[b].N;
        for (int b = 0; b < HueBuckets; b++)
        {
            if (sum[b].N == 0) continue;
            var a = sum[(b + HueBuckets - 1) % HueBuckets];
            var z = sum[(b + 1) % HueBuckets];
            // 只從比左右都多的格子出發:夾在兩個顏色中間、只有幾個過渡像素的格子,加上兩邊會比兩邊都大,把真正的顏色吞掉
            if (sum[b].N < a.N || sum[b].N < z.N) continue;
            int wn = a.N + sum[b].N + z.N;
            double share = wn / (double)n;
            var c = ((a.R + sum[b].R + z.R) / wn, (a.G + sum[b].G + z.G) / wn, (a.B + sum[b].B + z.B) / wn);
            var (hue, sat, light) = Hsl(c);
            // 面積夠大,或面積小但很鮮豔(例如彩色的小方塊、字)
            if (share < 0.03 && !(share >= 0.01 && sat >= 0.5)) continue;
            candidates.Add((c, share * (1.2 + sat), true, hue));
        }

        // 2. 不鮮豔的:k-means。封面本身很繽紛(鮮豔的佔兩成以上)時,灰色的部分降低份量,光以封面的顏色為主
        double mutedWeight = vividCount / (double)n >= 0.2 ? 0.5 : 1;
        foreach (var (c, count2) in KMeans(muted, MutedClusters))
        {
            double share = count2 / (double)n;
            if (share < 0.03) continue;
            var (hue, sat, light) = Hsl(c);
            candidates.Add((c, share * (0.5 + Math.Min(light, 0.7)) * mutedWeight, false, hue));
        }

        // 3. 依分數挑,太像的不要重複
        var picked = new List<(RGB Color, bool Vivid, double Hue)>();
        // 「髒暗色」= 暗又不鮮豔(例如黑褐色背景);深藍、深紅這種暗但有顏色的照用(調亮後很好看)
        bool IsDark(RGB c) { var (_, sat, light) = Hsl(c); return light < 0.25 && sat < 0.3; }
        // 接近純白(像封面的白框、白底)排在其他顏色後面:還是會用,但讓中間的顏色拿到大團的光
        bool IsWhite(RGB c) { var (_, sat, light) = Hsl(c); return light > 0.9 && sat * (1 - Math.Abs(2 * light - 1)) < 0.05; }
        int Tier(RGB c) => IsDark(c) ? 2 : IsWhite(c) ? 1 : 0;
        var ordered = candidates.OrderBy(c => Tier(c.Color)).ThenByDescending(c => c.Score).ToList();
        foreach (var c in ordered)
        {
            if (picked.Count >= count) break;
            if (IsDark(c.Color) && picked.Count > 0) break;   // 已經有亮一點的顏色就不用暗的(不夠的由同色深淺補)
            if (picked.Any(p => Dist(p.Color, c.Color) < 0.012)) continue;
            if (c.Vivid && picked.Any(p => p.Vivid && HueGap(p.Hue, c.Hue) < 30)) continue;   // 相鄰色相合成一個
            picked.Add((c.Color, c.Vivid, c.Hue));
        }

        // 封面上有鮮豔的顏色,就至少留兩個位置給它(不然大片的灰會把彩色的點綴擠掉)
        var vivid = ordered.Where(c => c.Vivid && !IsDark(c.Color)).ToList();
        int want = Math.Min(Math.Min(2, count), vivid.Count);
        foreach (var v in vivid)
        {
            if (picked.Count(p => p.Vivid) >= want) break;
            if (picked.Any(p => Dist(p.Color, v.Color) < 0.012 || (p.Vivid && HueGap(p.Hue, v.Hue) < 30))) continue;
            int last = picked.FindLastIndex(p => !p.Vivid);
            if (picked.Count >= count && last >= 0) picked.RemoveAt(last);   // 換掉最不重要的不鮮豔顏色
            if (picked.Count < count) picked.Add((v.Color, v.Vivid, v.Hue));
        }
        return picked.Select(p => Color.FromRgb(ToByte(p.Color.R), ToByte(p.Color.G), ToByte(p.Color.B))).ToList();
    }

    private static double HueGap(double a, double b) => Math.Min(Math.Abs(a - b), 360 - Math.Abs(a - b));

    /// <summary>簡單的 k-means(最遠點起始,結果固定)。回傳每群的平均色和像素數。</summary>
    private static List<(RGB Color, int Count)> KMeans(List<RGB> pixels, int k)
    {
        if (pixels.Count == 0) return [];
        var centers = new List<RGB>();
        var mean = (pixels.Average(p => p.R), pixels.Average(p => p.G), pixels.Average(p => p.B));
        centers.Add(pixels.MaxBy(p => Dist(p, mean)));
        while (centers.Count < k)
        {
            var far = pixels.MaxBy(p => centers.Min(c => Dist(p, c)));
            if (centers.Min(c => Dist(far, c)) < 0.0004) break;   // 剩下的都跟已有的一樣
            centers.Add(far);
        }
        var assign = new int[pixels.Count];
        int k2 = centers.Count;
        var sums = new (double R, double G, double B, int N)[k2];
        for (int iter = 0; iter < 10; iter++)
        {
            bool changed = false;
            Array.Clear(sums);
            for (int i = 0; i < pixels.Count; i++)
            {
                var p = pixels[i];
                int best = 0;
                double bestDist = Dist(p, centers[0]);
                for (int c = 1; c < k2; c++)
                {
                    double d = Dist(p, centers[c]);
                    if (d < bestDist) { bestDist = d; best = c; }
                }
                if (iter == 0 || assign[i] != best) changed = true;
                assign[i] = best;
                sums[best] = (sums[best].R + p.R, sums[best].G + p.G, sums[best].B + p.B, sums[best].N + 1);
            }
            if (!changed) break;   // 分群沒變:已經收斂
            for (int c = 0; c < k2; c++)
                if (sums[c].N > 0) centers[c] = (sums[c].R / sums[c].N, sums[c].G / sums[c].N, sums[c].B / sums[c].N);
        }
        return Enumerable.Range(0, centers.Count).Select(c => (centers[c], assign.Count(a => a == c))).ToList();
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
