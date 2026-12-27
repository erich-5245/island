using System.IO;
using System.Text.Json;

namespace Island.Modules.Agents;

/// <summary>
/// Claude 的一個對話(Claude Code 終端機或 Claude 桌面版的 Code 分頁),讀自 ~/.claude/sessions/&lt;pid&gt;.json。
/// 只用到名稱、狀態和時間,不碰對話內容。
/// </summary>
/// <param name="Pid">跑這個對話的程序。</param>
/// <param name="ProcStart">程序啟動時間(FILETIME,UTC);用來分辨 pid 被重複使用。0 = 不知道。</param>
/// <param name="Name">對話名稱;沒有名稱時用工作資料夾名稱。</param>
/// <param name="Busy">true = 正在跑;false = 閒置(做完或等你)。</param>
/// <param name="Since">目前狀態從什麼時候開始。</param>
/// <param name="HostSessionId">桌面版的對話代號(local_…),可以用來跳回去;終端機的對話沒有。</param>
public sealed record AgentSession(int Pid, long ProcStart, string Name, bool Busy, DateTime Since, string? HostSessionId)
{
    /// <summary>解析一個狀態檔;格式不對回傳 null。</summary>
    public static AgentSession? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            if (!r.TryGetProperty("pid", out var pidEl) || !pidEl.TryGetInt32(out int pid) || pid <= 0) return null;

            string? status = Str(r, "status");
            if (status is null) return null;
            bool busy = status.Equals("busy", StringComparison.OrdinalIgnoreCase);

            long procStart = 0;
            if (r.TryGetProperty("procStart", out var ps))
            {
                if (ps.ValueKind == JsonValueKind.String) long.TryParse(ps.GetString(), out procStart);
                else if (ps.ValueKind == JsonValueKind.Number) ps.TryGetInt64(out procStart);
            }

            long ms = Num(r, "statusUpdatedAt") ?? Num(r, "updatedAt") ?? Num(r, "startedAt") ?? 0;
            var since = ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime : DateTime.Now;

            string? name = Str(r, "name");
            if (string.IsNullOrWhiteSpace(name))
            {
                var cwd = Str(r, "cwd");
                name = string.IsNullOrWhiteSpace(cwd) ? null : Path.GetFileName(cwd.TrimEnd('\\', '/'));
            }
            if (string.IsNullOrWhiteSpace(name)) name = "Claude 對話";

            string? host = Str(r, "hostSessionId");
            if (host is not null && !IsValidHostId(host)) host = null;

            return new AgentSession(pid, procStart, name.Trim(), busy, since, host);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>桌面版只接受 local_ 加英數字和連字號(和它自己的檢查一樣),其他的不拿來組連結。</summary>
    public static bool IsValidHostId(string id) =>
        id.Length is > 6 and <= 70 && id.StartsWith("local_", StringComparison.Ordinal) &&
        id.AsSpan(6).IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-") < 0;

    private static string? Str(JsonElement r, string key) =>
        r.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? Num(JsonElement r, string key) =>
        r.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long n) ? n : null;
}

/// <summary>剛做完的對話(灰色顯示一段時間)。</summary>
public sealed record AgentDone(int Pid, string Name, DateTime At, string? HostSessionId);

/// <summary>
/// 把每次讀到的對話清單整理成「執行中」和「最近做完」。
/// 做完 = 上次看到是執行中,這次變成閒置,或狀態檔不見了(對話關掉)。
/// 純邏輯,不碰檔案,方便測試。
/// </summary>
public sealed class AgentBoard
{
    public static readonly TimeSpan DoneKeep = TimeSpan.FromMinutes(30);
    public const int DoneMax = 3;

    private readonly Dictionary<int, AgentSession> _last = new();
    private readonly List<AgentDone> _done = new();

    /// <summary>執行中的對話,先開始的在前面。</summary>
    public IReadOnlyList<AgentSession> Running { get; private set; } = [];

    /// <summary>最近做完的(最新的在前面,最多 <see cref="DoneMax"/> 個,<see cref="DoneKeep"/> 內)。</summary>
    public IReadOnlyList<AgentDone> RecentDone(DateTime now) =>
        _done.Where(d => now - d.At < DoneKeep).OrderByDescending(d => d.At).Take(DoneMax).ToList();

    /// <summary>用新讀到的清單更新;回傳執行中的清單有沒有變。</summary>
    public bool Update(IEnumerable<AgentSession> sessions, DateTime now)
    {
        var current = new Dictionary<int, AgentSession>();
        foreach (var s in sessions) current[s.Pid] = s;

        foreach (var (pid, before) in _last)
        {
            if (!before.Busy) continue;
            current.TryGetValue(pid, out var after);
            if (after is null || !after.Busy)
                AddDone(new AgentDone(pid, after?.Name ?? before.Name, after?.Since ?? now, after?.HostSessionId ?? before.HostSessionId));
        }
        // 又開始跑的,從「做完」拿掉
        foreach (var s in current.Values.Where(s => s.Busy)) _done.RemoveAll(d => d.Pid == s.Pid);
        _done.RemoveAll(d => now - d.At >= DoneKeep);

        var running = current.Values.Where(s => s.Busy).OrderBy(s => s.Since).ToList();
        bool changed = running.Count != Running.Count || running.Where((s, i) => s != Running[i]).Any();
        Running = running;
        _last.Clear();
        foreach (var (k, v) in current) _last[k] = v;
        return changed;
    }

    private void AddDone(AgentDone d)
    {
        _done.RemoveAll(x => x.Pid == d.Pid);
        _done.Add(d);
        if (_done.Count > DoneMax * 2) _done.RemoveRange(0, _done.Count - DoneMax * 2);
    }

    /// <summary>「4 分鐘」「1 小時 5 分」;不到一分鐘顯示「剛開始」。</summary>
    public static string FormatDuration(TimeSpan t)
    {
        if (t < TimeSpan.FromMinutes(1)) return "剛開始";
        if (t < TimeSpan.FromHours(1)) return $"{(int)t.TotalMinutes} 分鐘";
        return t.Minutes == 0 ? $"{(int)t.TotalHours} 小時" : $"{(int)t.TotalHours} 小時 {t.Minutes} 分";
    }

    /// <summary>「剛剛」「10 分鐘前」。</summary>
    public static string FormatAgo(TimeSpan t) =>
        t < TimeSpan.FromMinutes(1) ? "剛剛" : t < TimeSpan.FromHours(1) ? $"{(int)t.TotalMinutes} 分鐘前" : $"{(int)t.TotalHours} 小時前";
}
