using System.Diagnostics;
using System.Windows.Automation;

namespace Island.Modules.Media;

/// <summary>
/// 瀏覽器分頁:用 UI Automation 讀視窗上方的分頁列,把標題含歌名的分頁選起來(例如「august - YouTube」)。
/// 只走瀏覽器的外框,遇到網頁內容(Document)就跳過:去讀網頁內容會讓 Chrome 開啟完整的無障礙模式、變得比較耗資源。
/// 實測 Chrome 一個視窗約走 80 個節點、150 ms;只在使用者點來源名稱時做,要在背景執行緒呼叫。
/// </summary>
internal static class BrowserTabs
{
    private const int MaxDepth = 14;
    private const int MaxNodes = 600;   // 保險:外框異常大時不要一直走下去

    /// <summary>
    /// 找到並選起來回傳 true。依畫面順序一層一層走(分頁列在上方,會比書籤列、工具列先走到),找到第一個就停。
    /// 走訪中分頁被關掉、視窗沒回應等錯誤都當作「這個節點略過」;超過 deadline 就放棄。
    /// </summary>
    public static bool Select(IntPtr window, string song, Stopwatch clock, TimeSpan deadline)
    {
        AutomationElement root;
        try { root = AutomationElement.FromHandle(window); }
        catch { return false; }

        var walker = TreeWalker.ControlViewWalker;
        var queue = new Queue<(AutomationElement Element, int Depth)>();
        queue.Enqueue((root, 0));
        int visited = 0;
        while (queue.Count > 0 && visited++ < MaxNodes)
        {
            if (clock.Elapsed > deadline) return false;
            var (e, depth) = queue.Dequeue();
            ControlType type;
            try { type = e.Current.ControlType; } catch { continue; }
            if (type == ControlType.Document) continue;            // 網頁內容:不碰
            if (type == ControlType.TabItem)
            {
                if (TrySelect(e, song)) return true;
                continue;
            }
            if (depth >= MaxDepth) continue;
            try
            {
                var child = walker.GetFirstChild(e);
                while (child is not null)
                {
                    queue.Enqueue((child, depth + 1));
                    child = walker.GetNextSibling(child);
                }
            }
            catch { /* 這一層讀到一半就變了:用已經拿到的 */ }
        }
        return false;
    }

    private static bool TrySelect(AutomationElement tab, string song)
    {
        try
        {
            if (!SourceMatch.TitleHasSong(tab.Current.Name, song)) return false;
            if (tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var sel))
            {
                ((SelectionItemPattern)sel).Select();
                return true;
            }
            if (tab.TryGetCurrentPattern(InvokePattern.Pattern, out var inv))
            {
                ((InvokePattern)inv).Invoke();
                return true;
            }
        }
        catch { /* 分頁剛被關掉之類 */ }
        return false;
    }
}
