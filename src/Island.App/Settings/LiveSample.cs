using System.Windows;
using System.Windows.Media;
using Island.Core;

namespace Island.App.Settings;

/// <summary>
/// 「排列與模組」預覽用的假內容:每個模組在小圓、中間長條大概長怎樣。只用假資料。
/// </summary>
internal static class LiveSample
{
    private static readonly Color Cover1 = Color.FromRgb(0x6A, 0x5A, 0xCD);
    private static readonly Color Cover2 = Color.FromRgb(0xE0, 0x7A, 0x9A);

    /// <summary>小圓裡的樣子。</summary>
    public static FrameworkElement Circle(string id) => id.ToLowerInvariant() switch
    {
        "media" => IslandPreview.Art(20, Cover1, Cover2),
        "timer" => IslandPreview.AccentText("24", 12),
        "reminder" => IslandPreview.Glyph("\uE787", 13, accent: true),
        "calendar" => IslandPreview.Glyph("\uE787", 13, accent: true),
        "notify" => IslandPreview.Glyph("\uEA8F", 13, accent: true),
        "privacy" => IslandPreview.Glyph("\uE720", 13, Color.FromRgb(0xFF, 0x9F, 0x0A)),
        "mic" => IslandPreview.Glyph("\uEC54", 13, Color.FromRgb(0xFF, 0x45, 0x3A)),
        "network" => IslandPreview.Glyph("\uE701", 13, accent: true),
        "downloads" => IslandPreview.Glyph("\uE896", 13, accent: true),
        "battery" => IslandPreview.Glyph("\uE850", 13, Color.FromRgb(0xFF, 0x9F, 0x0A)),
        "bluetooth" => IslandPreview.Glyph("\uE702", 13, accent: true),
        "weather" => IslandPreview.Glyph("\uE706", 13, Color.FromRgb(0xFF, 0xCC, 0x4D)),
        "shelf" => IslandPreview.Glyph("\uE7B8", 13, accent: true),
        "todo" => IslandPreview.AccentText("3", 12),
        "links" => IslandPreview.Glyph("\uE71B", 13, accent: true),
        "sysmon" => IslandPreview.Glyph("\uE9D9", 13, accent: true),
        "agents" => IslandPreview.AccentText("2", 12),
        "clipboard" => IslandPreview.Glyph("\uE77F", 13, accent: true),
        _ => IslandPreview.Glyph("\uE946", 13, accent: true),
    };

    /// <summary>放在中間長條時的樣子。</summary>
    public static FrameworkElement Activity(string id, string title) => id.ToLowerInvariant() switch
    {
        "media" => IslandPreview.Row(8, IslandPreview.Art(20, Cover1, Cover2), IslandPreview.Text("Sample Song", 13), IslandPreview.Bars()),
        "timer" => IslandPreview.Row(8, IslandPreview.Glyph("\uE916", 14, accent: true), IslandPreview.Text("專注", 13), IslandPreview.AccentText("24:12", 13)),
        "reminder" => IslandPreview.Line("\uE787", "拿衣服", "還有 5 分鐘"),
        "calendar" => IslandPreview.Line("\uE787", "10:00 小組會議", "10 分鐘後"),
        "notify" => IslandPreview.Line("\uEA8F", "訊息", "晚點一起吃飯嗎?"),
        "downloads" => IslandPreview.Line("\uE896", "下載中", "62%"),
        _ => IslandPreview.Line("\uE946", title),
    };
}
