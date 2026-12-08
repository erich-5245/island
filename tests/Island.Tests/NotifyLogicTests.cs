using Island.Modules.Notify;
using Xunit;

namespace Island.Tests;

public class NotifyLogicTests
{
    [Fact]
    public void First_text_is_title_rest_joined_on_one_line()
    {
        var (title, body) = NotifyLogic.Split(["小明", "晚上要\n吃什麼?", "  ", "附件 1 張"]);
        Assert.Equal("小明", title);
        Assert.Equal("晚上要 吃什麼? · 附件 1 張", body);
    }

    [Fact]
    public void Empty_or_blank_texts_give_empty_parts()
    {
        Assert.Equal(("", ""), NotifyLogic.Split([]));
        Assert.Equal(("", ""), NotifyLogic.Split([null, " ", "\r\n"]));
        Assert.Equal(("只有標題", ""), NotifyLogic.Split(["只有標題"]));
    }

    [Theory]
    [InlineData("  a \r\n\t b  ", "a b")]
    [InlineData(null, "")]
    [InlineData("", "")]
    public void One_line_collapses_whitespace(string? input, string expected) =>
        Assert.Equal(expected, NotifyLogic.OneLine(input));

    [Fact]
    public void Muted_match_ignores_case()
    {
        Assert.True(NotifyLogic.IsMuted(["Discord"], "discord"));
        Assert.False(NotifyLogic.IsMuted(["Discord"], "LINE"));
    }

    [Fact]
    public void Line_hides_content_when_asked()
    {
        Assert.Equal("小明:晚上吃什麼", NotifyLogic.Line("小明", "晚上吃什麼", true));
        Assert.Equal("只有標題", NotifyLogic.Line("只有標題", "", true));
        Assert.Equal("只有內容", NotifyLogic.Line("", "只有內容", true));
        Assert.Equal("新通知", NotifyLogic.Line("小明", "晚上吃什麼", false));
    }

    [Fact]
    public void When_is_relative_today_and_dated_before()
    {
        var now = new DateTimeOffset(2026, 12, 8, 14, 30, 0, TimeSpan.FromHours(8));
        Assert.Equal("剛剛", NotifyLogic.When(now.AddSeconds(-20), now));
        Assert.Equal("5 分鐘前", NotifyLogic.When(now.AddMinutes(-5), now));
        Assert.Equal(now.AddHours(-3).ToLocalTime().ToString("HH:mm"), NotifyLogic.When(now.AddHours(-3), now));
        Assert.StartsWith("昨天 ", NotifyLogic.When(now.AddDays(-1), now));
        Assert.Contains("/", NotifyLogic.When(now.AddDays(-5), now));
    }
}
