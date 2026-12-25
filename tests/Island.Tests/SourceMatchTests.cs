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

    [Fact]
    public void Searches_tabs_of_the_same_browser_when_its_title_lacks_the_song()
    {
        SourceCandidate[] windows =
        [
            new("Gmail - Google Chrome", "chrome", null),
            new("Island - Visual Studio Code", "Code", null),
            new("Docs - Google Chrome", "chrome", null),
        ];
        Assert.Equal([0, 2], SourceMatch.TabSearchOrder(0, "august", windows));
    }

    [Fact]
    public void No_tab_search_when_the_window_already_shows_the_song_or_is_not_a_browser()
    {
        SourceCandidate[] windows =
        [
            new("august - YouTube - Google Chrome", "chrome", null),
            new("Spotify Premium", "Spotify", null),
        ];
        Assert.Empty(SourceMatch.TabSearchOrder(0, "august", windows));
        Assert.Empty(SourceMatch.TabSearchOrder(1, "august", windows));
        Assert.Empty(SourceMatch.TabSearchOrder(0, "a", windows));
    }

    [Fact]
    public void Unknown_source_searches_every_browser_window()
    {
        SourceCandidate[] windows =
        [
            new("Mozilla Firefox", "firefox", null),
            new("Island - Visual Studio Code", "Code", null),
            new("Gmail - Google Chrome", "chrome", null),
        ];
        Assert.Equal([0, 2], SourceMatch.TabSearchOrder(-1, "august", windows));
    }

    [Theory]
    [InlineData("spotify", true)]
    [InlineData("Spotify", true)]
    [InlineData("chrome", false)]
    [InlineData("vlc", false)]
    public void Only_single_instance_players_are_relaunched(string exe, bool expected) =>
        Assert.Equal(expected, SourceMatch.RelaunchShowsWindow(exe));
}
