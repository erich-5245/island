using Island.Modules.Update;

namespace Island.Tests;

public class UpdateLogicTests
{
    [Theory]
    [InlineData("v0.2.0", "0.2.0")]
    [InlineData("0.2.0+2b07ec8287c896a5", "0.2.0")]
    [InlineData("V1.10", "1.10.0")]
    [InlineData("v0.3.0-beta.1", "0.3.0")]
    public void Parses_versions(string text, string expected) =>
        Assert.Equal(Version.Parse(expected), UpdateLogic.ParseVersion(text));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("latest")]
    public void Unreadable_versions_are_null(string? text) => Assert.Null(UpdateLogic.ParseVersion(text));

    [Theory]
    [InlineData("v0.3.0", "0.2.0", true)]
    [InlineData("v0.2.1", "0.2.0", true)]
    [InlineData("v0.2.0", "0.2.0", false)]
    [InlineData("v0.1.0", "0.2.0", false)]
    [InlineData("v0.10.0", "0.9.0", true)]
    [InlineData("nonsense", "0.2.0", false)]
    public void Compares_versions(string tag, string current, bool newer) =>
        Assert.Equal(newer, UpdateLogic.IsNewer(tag, Version.Parse(current)));

    [Fact]
    public void Parses_release_json()
    {
        var r = UpdateLogic.ParseRelease("""{"tag_name":"v0.3.0","html_url":"https://github.com/x/y/releases/tag/v0.3.0","draft":false,"prerelease":false,"published_at":"2026-12-08T02:00:00Z"}""");
        Assert.NotNull(r);
        Assert.Equal("v0.3.0", r!.Tag);
        Assert.Equal("https://github.com/x/y/releases/tag/v0.3.0", r.Url);
        Assert.Equal(new DateTime(2026, 12, 8, 2, 0, 0, DateTimeKind.Utc), r.PublishedUtc);
    }

    [Fact]
    public void Prereleases_are_ignored() =>
        Assert.Null(UpdateLogic.ParseRelease("""{"tag_name":"v0.3.0-beta","prerelease":true}"""));
}
