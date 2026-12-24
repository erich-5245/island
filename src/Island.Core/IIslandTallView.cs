namespace Island.Core;

/// <summary>
/// 選用介面:展開畫面的內容可能比面板高(例如通知清單)時實作。
/// 滑鼠停在展開的面板上一小段時間,外殼會把面板往下延伸到放得下內容(有上限);滑鼠移開就縮回原本高度。
/// </summary>
public interface IIslandTallView
{
    /// <summary>展開畫面放得下全部內容需要的高度(DIP,不含分頁列與邊距);0 = 不需要延伸。只在 UI 執行緒讀取。</summary>
    double WantedHeight { get; }

    /// <summary><see cref="WantedHeight"/> 改變時觸發(在 UI 執行緒上)。</summary>
    event EventHandler? WantedHeightChanged;
}
