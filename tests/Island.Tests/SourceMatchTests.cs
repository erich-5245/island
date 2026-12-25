using Island.Modules.Media;
using Xunit;

namespace Island.Tests;

public class SourceMatchTests
{
    [Theory]
    [InlineData("Spotify.exe", "spotify")]
    [InlineData("Chrome", "chrome")]
    [InlineData("Chrome.ABCDEF123", "chrome")]
    [InlineData("MSEdge", "msedge")]
    [InlineData(@"C:\Program Files\VideoLAN\VLC\vlc.exe", "vlc")]
    public void Exe_key_from_app_id(string appId, string expected) =>
        Assert.Equal(expected, SourceMatch.ExeKey(appId));

    [Fact]
    public void Packaged_ids_have_no_exe_key()
    {
        Assert.True(SourceMatch.IsPackaged("SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify"));
        Assert.Null(SourceMatch.ExeKey("SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify"));
    }

    [Fact]
    public void Prefers_browser_window_showing_the_song()
    {
        SourceCandidate[] windows =
        [
            new("Gmail - Google Chrome", "chrome", null),
            new("Island - Visual Studio Code", "Code", null),
            new("august - YouTube - Google Chrome", "chrome", null),
        ];
        Assert.Equal(2, SourceMatch.Pick("Chrome", "august", windows));
    }

    [Fact]
    public void Falls_back_to_most_recent_window_of_the_app()
    {
        SourceCandidate[] windows =
        [
            new("Notes", "notepad", null),
            new("Gmail - Google Chrome", "chrome", null),
            new("Docs - Google Chrome", "chrome", null),
        ];
        Assert.Equal(1, SourceMatch.Pick("Chrome", "august", windows));
    }

    [Fact]
    public void Matches_spotify_desktop_and_store_versions()
    {
        SourceCandidate[] desktop = [new("Chrome", "chrome", null), new("Taylor Swift - august", "Spotify", null)];
        Assert.Equal(1, SourceMatch.Pick("Spotify.exe", "august", desktop));

        SourceCandidate[] store = [new("Spotify Premium", "Spotify", "SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify")];
        Assert.Equal(0, SourceMatch.Pick("SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify", "august", store));
    }

    [Fact]
    public void Unknown_app_id_uses_window_title_then_gives_up()
    {
        SourceCandidate[] windows = [new("Inbox", "outlook", null), new("august - YouTube — Mozilla Firefox", "firefox", null)];
        Assert.Equal(1, SourceMatch.Pick("308046B0AF4A39CB", "august", windows));
        Assert.Equal(-1, SourceMatch.Pick("308046B0AF4A39CB", "cardigan", windows));
    }

    [Theory]
    [InlineData("chrome", true)]
    [InlineData("MSEdge", true)]
    [InlineData("firefox", true)]
    [InlineData("Spotify", false)]
    public void Knows_browsers(string exe, bool expected) => Assert.Equal(expected, SourceMatch.IsBrowser(exe));

    [Fact]
    public void Title_must_contain_a_real_song_name()
    {
        Assert.True(SourceMatch.TitleHasSong("august - YouTube", "August"));
        Assert.False(SourceMatch.TitleHasSong("august - YouTube", "a"));
        Assert.False(SourceMatch.TitleHasSong("Gmail", "august"));
    }
}
