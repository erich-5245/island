using System.Diagnostics;
using System.IO;
using Island.Modules.Media.Shared;

namespace Island.Modules.Media;

/// <summary>找視窗時用的資料(方便測試)。</summary>
public sealed record SourceCandidate(string Title, string ExeName, string? PackagedId);

/// <summary>
/// 「切到正在播放的程式」:點播放分頁裡的來源名稱(Spotify / Chrome…)時,把那個程式的視窗切到前景。
/// 只在點擊時做一次,平常不做任何事。
/// 視窗切換沿用捷徑模組的 WindowFinder(連結同一份原始碼),它處理了 Windows 的前景鎖定。
/// </summary>
internal static class SourceWindow
{
    /// <summary>
    /// 切過去;瀏覽器的話先把播放中的分頁選起來;找不到視窗時試著啟動那個程式(單一執行個體的程式會自己跳出來)。
    /// 找視窗 / 分頁在背景執行緒(讀分頁列約 150 ms),切前景回到呼叫的 UI 執行緒做。回傳是否有找到 / 啟動。
    /// </summary>
    public static async Task<bool> ActivateAsync(string appId, string title, Action<string> log)
    {
        if (string.IsNullOrEmpty(appId)) return false;
        var target = await Task.Run(() => Find(appId, title, log));
        if (target is { } hwnd)
        {
            if (!WindowFinder.Activate(hwnd)) log("媒體:切換視窗失敗");
            return true;
        }
        return Launch(appId, log);
    }

    private static IntPtr? Find(string appId, string title, Action<string> log)
    {
        var windows = WindowFinder.List(includeFolders: false);
        bool packaged = SourceMatch.IsPackaged(appId);
        var candidates = windows.Select(w => new SourceCandidate(
            w.Title,
            Path.GetFileNameWithoutExtension(w.ExePath),
            packaged ? WindowFinder.PackagedAppId(w.Handle) : null)).ToList();

        int pick = SourceMatch.Pick(appId, title, candidates);
        if (pick < 0) return null;

        // 瀏覽器、而且選到的視窗標題沒有歌名(播 YouTube 的分頁在背景):到分頁列找那個分頁並選起來
        var picked = candidates[pick];
        if (SourceMatch.IsBrowser(picked.ExeName) && !SourceMatch.TitleHasSong(picked.Title, title))
        {
            for (int i = 0; i < windows.Count; i++)
            {
                if (!string.Equals(candidates[i].ExeName, picked.ExeName, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    if (BrowserTabs.Select(windows[i].Handle, title)) return windows[i].Handle;
                }
                catch (Exception ex) { log($"媒體:讀不到分頁 {ex.GetType().Name}"); break; }
            }
        }
        return windows[pick].Handle;
    }

    /// <summary>沒有看得到的視窗(例如 Spotify 關到系統匣):再執行一次那個程式,它會把自己的視窗叫出來。</summary>
    private static bool Launch(string appId, Action<string> log)
    {
        try
        {
            if (SourceMatch.IsPackaged(appId))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{appId}") { UseShellExecute = true });
                return true;
            }
            var key = SourceMatch.ExeKey(appId);
            if (key is null) return false;
            foreach (var p in Process.GetProcessesByName(key))
            {
                using (p)
                {
                    string? path = null;
                    try { path = p.MainModule?.FileName; } catch { }
                    if (path is null) continue;
                    Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                    return true;
                }
            }
            log($"媒體:找不到 {appId} 的視窗");
        }
        catch (Exception ex) { log($"媒體:打不開 {appId} {ex.GetType().Name}"); }
        return false;
    }
}

/// <summary>從系統媒體控制的來源代號(AUMID)找出對應視窗(純函式,方便測試)。</summary>
public static class SourceMatch
{
    /// <summary>Microsoft Store 程式的代號長這樣:「SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify」。</summary>
    public static bool IsPackaged(string appId) => appId.Contains('!');

    /// <summary>一般程式的代號 → 執行檔名稱(不含 .exe):「Spotify.exe」→ spotify、「Chrome」→ chrome、「MSEdge」→ msedge。看不出來回傳 null。</summary>
    public static string? ExeKey(string appId)
    {
        if (string.IsNullOrWhiteSpace(appId) || IsPackaged(appId)) return null;
        var name = Path.GetFileName(appId.Trim());
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        // Chrome 有時是「Chrome.ABCDEF…」(使用者層級安裝),取第一段
        int dot = name.IndexOf('.');
        if (dot > 0) name = name[..dot];
        return name.Length == 0 ? null : name.ToLowerInvariant();
    }

    /// <summary>
    /// 挑一個視窗(清單依 Z 順序,前面 = 最近用過),回傳索引,找不到回傳 -1:
    /// 1. 同一個程式、標題含歌名(YouTube 正在那個分頁時,標題是「歌名 - YouTube - Google Chrome」)
    /// 2. 同一個程式最近用過的視窗
    /// 3. 任何標題含歌名的視窗(例如 Firefox 的代號是一串亂碼,對不到程式時)
    /// </summary>
    public static int Pick(string appId, string title, IReadOnlyList<SourceCandidate> windows)
    {
        var song = title.Trim();
        bool Same(SourceCandidate w) => SameApp(appId, w);
        bool HasSong(SourceCandidate w) => TitleHasSong(w.Title, song);

        for (int i = 0; i < windows.Count; i++) if (Same(windows[i]) && HasSong(windows[i])) return i;
        for (int i = 0; i < windows.Count; i++) if (Same(windows[i])) return i;
        for (int i = 0; i < windows.Count; i++) if (HasSong(windows[i])) return i;
        return -1;
    }

    /// <summary>會有分頁、而且分頁列可以用 UI Automation 讀的瀏覽器。</summary>
    public static bool IsBrowser(string exeName) =>
        exeName.ToLowerInvariant() is "chrome" or "msedge" or "brave" or "vivaldi" or "opera" or "firefox" or "chromium" or "arc";

    /// <summary>視窗 / 分頁標題含歌名嗎(歌名太短不算,避免亂配)。</summary>
    public static bool TitleHasSong(string windowTitle, string song)
    {
        song = song.Trim();
        return song.Length >= 2 && windowTitle.Contains(song, StringComparison.OrdinalIgnoreCase);
    }

    private static bool SameApp(string appId, SourceCandidate w)
    {
        if (IsPackaged(appId))
            return w.PackagedId is { } id && (string.Equals(id, appId, StringComparison.OrdinalIgnoreCase)
                                              || string.Equals(Family(id), Family(appId), StringComparison.OrdinalIgnoreCase));
        return ExeKey(appId) is { } key && string.Equals(w.ExeName, key, StringComparison.OrdinalIgnoreCase);
    }

    private static string Family(string aumid) => aumid.Split('!')[0];
}
