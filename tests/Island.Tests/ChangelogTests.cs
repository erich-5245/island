using Island.Modules.Update;
using Xunit;

namespace Island.Tests;

public class ChangelogTests
{
    [Fact]
    public void Parses_versions_dates_sections_and_items()
    {
        var md = """
            # 版本紀錄

            說明文字會被忽略。

            ## 0.3.1 — 2026-12-08

            ### 修正
            - **設定**選單可以捲動
            - 按 `Ctrl+Alt+M`
              接續的一行

            ## 0.1.0
            - 沒有分段的項目
            """;
        var r = Changelog.Parse(md);

        Assert.Equal(2, r.Count);
        Assert.Equal("0.3.1", r[0].Version);
        Assert.Equal("2026-12-08", r[0].Date);
        var s = Assert.Single(r[0].Sections);
        Assert.Equal("修正", s.Title);
        Assert.Equal(["設定選單可以捲動", "按 Ctrl+Alt+M 接續的一行"], s.Items);

        Assert.Equal("0.1.0", r[1].Version);
        Assert.Null(r[1].Date);
        Assert.Equal("", r[1].Sections[0].Title);
    }

    [Fact]
    public void Embedded_changelog_loads_newest_first()
    {
        var r = Changelog.Load();
        Assert.True(r.Count >= 5);
        var versions = r.Select(x => UpdateLogic.ParseVersion(x.Version)).ToList();
        Assert.All(versions, v => Assert.NotNull(v));
        Assert.Equal(versions.OrderByDescending(v => v).ToList(), versions);
        Assert.All(r, x => Assert.NotEmpty(x.Sections));
        Assert.Contains(r, x => x.Version == "0.1.0");
    }
}
