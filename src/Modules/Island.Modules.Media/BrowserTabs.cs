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

    /// <summary>找到並選起來回傳 true。</summary>
    public static bool Select(IntPtr window, string song)
    {
        var root = AutomationElement.FromHandle(window);
        foreach (var tab in Tabs(root))
        {
            string name;
            try { name = tab.Current.Name; } catch { continue; }
            if (!SourceMatch.TitleHasSong(name, song)) continue;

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
        return false;
    }

    private static List<AutomationElement> Tabs(AutomationElement root)
    {
        var result = new List<AutomationElement>();
        var walker = TreeWalker.ControlViewWalker;
        var stack = new Stack<(AutomationElement Element, int Depth)>();
        stack.Push((root, 0));
        int visited = 0;
        while (stack.Count > 0 && visited++ < MaxNodes)
        {
            var (e, depth) = stack.Pop();
            ControlType type;
            try { type = e.Current.ControlType; } catch { continue; }
            if (type == ControlType.Document) continue;            // 網頁內容:不碰
            if (type == ControlType.TabItem) { result.Add(e); continue; }
            if (depth >= MaxDepth) continue;
            var child = walker.GetFirstChild(e);
            while (child is not null)
            {
                stack.Push((child, depth + 1));
                child = walker.GetNextSibling(child);
            }
        }
        return result;
    }
}
