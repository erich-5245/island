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

    [Fact]
    public void Antigravity_counts_recent_db_or_wal_writes_as_running()
    {
        var starts = new Dictionary<string, DateTime>();
        var now = T0;
        var files = new[]
        {
            ("a.db", now.AddMinutes(-5)), ("a.db-wal", now.AddSeconds(-10)),   // 正在寫 wal
            ("b.db", now.AddMinutes(-3)), ("b.db-shm", now.AddSeconds(-1)),    // shm 讀取時也會變,不算
            ("c.db", now.AddHours(-2)),                                         // 太久沒動,不列
            ("notes.txt", now),
        };
        var list = AntigravityActivity.Classify("桌面版", files, now, starts);
        Assert.Equal(2, list.Count);
        var a = list.Single(s => s.Key.EndsWith(":a"));
        Assert.True(a.Busy);
        Assert.Equal("Antigravity", a.Agent);
        Assert.Equal("Antigravity · 桌面版", a.Name);
        Assert.Null(a.HostSessionId);
        var b = list.Single(s => s.Key.EndsWith(":b"));
        Assert.False(b.Busy);
        Assert.Equal(now.AddMinutes(-3), b.Since);
    }

    [Fact]
    public void Antigravity_keeps_its_start_while_writing_and_finishes_when_quiet()
    {
        var starts = new Dictionary<string, DateTime>();
        var board = new AgentBoard();
        AgentSession At(DateTime now, DateTime write) =>
            Assert.Single(AntigravityActivity.Classify("命令列", [("x.db", write)], now, starts));

        var first = At(T0, T0);
        board.Update([first], T0);
        Assert.Equal(T0, first.Since);
        var later = At(T0.AddMinutes(3), T0.AddMinutes(3).AddSeconds(-5));
        Assert.Equal(T0, later.Since);                      // 一直在寫:開始時間不變
        board.Update([later], T0.AddMinutes(3));

        var quiet = At(T0.AddMinutes(4), T0.AddMinutes(3).AddSeconds(-5));
        Assert.False(quiet.Busy);
        board.Update([quiet], T0.AddMinutes(4));
        Assert.Empty(board.Running);
        var done = Assert.Single(board.RecentDone(T0.AddMinutes(4)));
        Assert.Equal("Antigravity", done.Agent);
        Assert.Equal(T0.AddMinutes(3).AddSeconds(-5), done.At);   // 用最後一次寫入當作跑完的時間
    }

    [Fact]
    public void Claude_and_antigravity_with_the_same_number_do_not_clash()
    {
        var board = new AgentBoard();
        var claude = S(0, true);
        var ag = new AgentSession(0, 0, "Antigravity · 命令列", true, T0, null) { Key = "antigravity:命令列:0", Agent = "Antigravity" };
        board.Update([claude, ag], T0);
        Assert.Equal(2, board.Running.Count);
    }
}
