using Island.Modules.Agents;
using Xunit;

namespace Island.Tests;

public class AgentsTests
{
    private static readonly DateTime T0 = new(2026, 12, 27, 22, 0, 0);

    private static AgentSession S(int pid, bool busy, int minute = 0, string name = "對話", string? host = null) =>
        new(pid, 0, name, busy, T0.AddMinutes(minute), host);

    [Fact]
    public void Parses_a_desktop_session_file()
    {
        const string json = """
        {"pid":27004,"sessionId":"8cc23a92","cwd":"C:\\Users\\User\\動態島","procStart":"134428550953780036",
         "kind":"interactive","entrypoint":"claude-desktop","hostSessionId":"local_8acbc56c-f1c9-4153-b738-79f1802ca370",
         "name":"Windows 動態島第 1 階段","status":"busy","statusUpdatedAt":1798381842807,"promptedAt":1798381842802}
        """;
        var s = AgentSession.Parse(json)!;
        Assert.Equal(27004, s.Pid);
        Assert.Equal(134428550953780036, s.ProcStart);
        Assert.Equal("Windows 動態島第 1 階段", s.Name);
        Assert.True(s.Busy);
        Assert.Equal("local_8acbc56c-f1c9-4153-b738-79f1802ca370", s.HostSessionId);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1798381842807).LocalDateTime, s.Since);
    }

    [Fact]
    public void Falls_back_to_folder_name_and_drops_odd_host_ids()
    {
        var s = AgentSession.Parse("""{"pid":5,"cwd":"C:\\work\\my-office\\","status":"idle","hostSessionId":"local_../../x"}""")!;
        Assert.Equal("my-office", s.Name);
        Assert.False(s.Busy);
        Assert.Null(s.HostSessionId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"status":"busy"}""")]
    [InlineData("""{"pid":3}""")]
    [InlineData("[]")]
    public void Rejects_broken_files(string json) => Assert.Null(AgentSession.Parse(json));

    [Fact]
    public void Busy_to_idle_moves_to_recent_done_and_back_when_it_runs_again()
    {
        var board = new AgentBoard();
        Assert.True(board.Update([S(1, true, 0, "A"), S(2, true, 2, "B")], T0.AddMinutes(3)));
        Assert.Equal(["A", "B"], board.Running.Select(r => r.Name));

        Assert.True(board.Update([S(1, false, 5, "A"), S(2, true, 2, "B")], T0.AddMinutes(5)));
        Assert.Equal(["B"], board.Running.Select(r => r.Name));
        var done = Assert.Single(board.RecentDone(T0.AddMinutes(6)));
        Assert.Equal("A", done.Name);
        Assert.Equal(T0.AddMinutes(5), done.At);

        board.Update([S(1, true, 7, "A"), S(2, true, 2, "B")], T0.AddMinutes(7));
        Assert.Empty(board.RecentDone(T0.AddMinutes(7)));
    }

    [Fact]
    public void Closed_while_running_counts_as_done_but_idle_from_the_start_does_not()
    {
        var board = new AgentBoard();
        board.Update([S(1, true, 0, "A"), S(2, false, 0, "B")], T0);
        Assert.False(board.Update([S(1, true, 0, "A")], T0.AddMinutes(1)));   // B 本來就閒置:不算做完
        Assert.Empty(board.RecentDone(T0.AddMinutes(1)));
        Assert.True(board.Update([], T0.AddMinutes(2)));
        Assert.Equal("A", Assert.Single(board.RecentDone(T0.AddMinutes(2))).Name);
    }

    [Fact]
    public void Recent_done_expires_and_keeps_at_most_three()
    {
        var board = new AgentBoard();
        board.Update(Enumerable.Range(1, 5).Select(i => S(i, true)), T0);
        board.Update(Enumerable.Range(1, 5).Select(i => S(i, false, i, $"N{i}")), T0.AddMinutes(6));
        Assert.Equal(["N5", "N4", "N3"], board.RecentDone(T0.AddMinutes(6)).Select(d => d.Name));
        Assert.Empty(board.RecentDone(T0.AddMinutes(6) + AgentBoard.DoneKeep));
    }

    [Fact]
    public void Formats_durations()
    {
        Assert.Equal("剛開始", AgentBoard.FormatDuration(TimeSpan.FromSeconds(40)));
        Assert.Equal("4 分鐘", AgentBoard.FormatDuration(TimeSpan.FromMinutes(4.7)));
        Assert.Equal("1 小時 5 分", AgentBoard.FormatDuration(TimeSpan.FromMinutes(65)));
        Assert.Equal("2 小時", AgentBoard.FormatDuration(TimeSpan.FromHours(2)));
        Assert.Equal("10 分鐘前", AgentBoard.FormatAgo(TimeSpan.FromMinutes(10)));
    }
}
