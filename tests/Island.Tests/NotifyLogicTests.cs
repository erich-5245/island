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
}
