using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Island.Core;

namespace Island.Modules.Update;

/// <summary>一個版本的紀錄:版本號、日期、分段(新功能 / 優化 / 修正…)。</summary>
public sealed record ChangelogRelease(string Version, string? Date, IReadOnlyList<ChangelogSection> Sections);

public sealed record ChangelogSection(string Title, IReadOnlyList<string> Items);

/// <summary>
/// 版本紀錄:repo 根目錄的 CHANGELOG.md 編進 dll(不用連網路)。
/// 格式:「## 0.3.1 — 2026-12-08」一個版本,「### 修正」一段,「- 內容」一項;其他行忽略。
/// </summary>
public static class Changelog
{
    private static IReadOnlyList<ChangelogRelease>? _cached;

    /// <summary>編進 dll 的版本紀錄(新的在前);讀不到回傳空的。</summary>
    public static IReadOnlyList<ChangelogRelease> Load()
    {
        if (_cached is not null) return _cached;
        try
        {
            using var stream = typeof(Changelog).Assembly.GetManifestResourceStream("CHANGELOG.md");
            if (stream is null) return _cached = [];
            using var reader = new StreamReader(stream);
            return _cached = Parse(reader.ReadToEnd());
        }
        catch { return _cached = []; }
    }

    public static IReadOnlyList<ChangelogRelease> Parse(string markdown)
    {
        var releases = new List<ChangelogRelease>();
        string? version = null, date = null;
        List<ChangelogSection> sections = [];
        string? sectionTitle = null;
        List<string> items = [];

        void FlushSection()
        {
            if (items.Count > 0) sections.Add(new ChangelogSection(sectionTitle ?? "", items));
            items = [];
        }
        void FlushRelease()
        {
            FlushSection();
            if (version is not null) releases.Add(new ChangelogRelease(version, date, sections));
            sections = [];
            sectionTitle = null;
        }

        foreach (var raw in markdown.Split('\n'))
        {
            var line = raw.TrimEnd('\r').TrimEnd();
            if (line.StartsWith("## "))
            {
                FlushRelease();
                var head = line[3..].Trim();
                int dash = head.IndexOfAny(['—', '–']);
                if (dash < 0) dash = head.IndexOf(" - ", StringComparison.Ordinal);
                version = (dash < 0 ? head : head[..dash]).Trim();
                date = dash < 0 ? null : head[(dash + 1)..].Trim(' ', '-', '—', '–');
                if (date is { Length: 0 }) date = null;
            }
            else if (version is null) continue;
            else if (line.StartsWith("### "))
            {
                FlushSection();
                sectionTitle = line[4..].Trim();
            }
            else if (line.StartsWith("- ") || line.StartsWith("* "))
            {
                items.Add(Plain(line[2..].Trim()));
            }
            else if (line.StartsWith("  ") && items.Count > 0 && line.Trim().Length > 0)
            {
                items[^1] += " " + Plain(line.Trim());   // 一項寫成好幾行
            }
        }
        FlushRelease();
        return releases;
    }

    /// <summary>去掉 Markdown 的粗體 / 程式碼標記。</summary>
    private static string Plain(string text) => text.Replace("**", "").Replace("`", "");
}

/// <summary>設定 →「更新」→「版本紀錄」的內容。</summary>
internal static class ChangelogView
{
    public static FrameworkElement Build(Version current)
    {
        var p = new StackPanel();
        var releases = Changelog.Load();
        if (releases.Count == 0)
        {
            p.Children.Add(IslandSettingsUI.Caption("讀不到版本紀錄。"));
            return p;
        }

        foreach (var r in releases)
        {
            bool isCurrent = UpdateLogic.ParseVersion(r.Version) is { } v && v == new Version(current.Major, current.Minor, Math.Max(0, current.Build));
            var body = new StackPanel();
            foreach (var s in r.Sections)
            {
                if (s.Title.Length > 0)
                {
                    var head = new TextBlock { Text = s.Title, FontSize = 12.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, body.Children.Count == 0 ? 0 : 10, 0, 4) };
                    head.SetResourceReference(TextBlock.ForegroundProperty, IslandTheme.AccentSoft);
                    body.Children.Add(head);
                }
                foreach (var item in s.Items) body.Children.Add(Bullet(item));
            }

            var caption = isCurrent ? (r.Date is null ? "目前版本" : $"{r.Date} · 目前版本") : r.Date;
            p.Children.Add(IslandSettingsUI.Card($"Island {r.Version}", caption, body, stacked: true));
        }
        return p;
    }

    private static FrameworkElement Bullet(string text)
    {
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var dot = new TextBlock { Text = "•", FontSize = 13, Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A)) };
        var body = new TextBlock { Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(0xE6, 0xE6, 0xE6)), LineHeight = 20 };
        Grid.SetColumn(body, 1);
        grid.Children.Add(dot);
        grid.Children.Add(body);
        return grid;
    }
}
