using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Island.Core;

// 必填:這個外掛是用哪一版模組 API 寫的。Island 用它判斷能不能載入。
[assembly: IslandModuleApi(IslandApi.Version)]

namespace Island.Modules.Countdown;

/// <summary>
/// 範例外掛:倒數日。示範一個模組常用的幾件事:
/// - 展開後的分頁畫面(<see cref="CreateExpandedView"/>)
/// - 收合時右側的小提示(<see cref="IslandModuleBase.SetBadge"/>)
/// - 在島上短暫跳出提示(<see cref="IIslandActivity"/> + <see cref="IIslandHost.Announce"/>)
/// - 設定視窗裡自己的一頁(<see cref="IIslandSettingsPage"/>)
/// - 把設定存在自己的資料夾(<see cref="IIslandHost.GetModuleDataDirectory"/>)
/// 不輪詢:只在跨日時用一個計時器更新一次。
/// </summary>
public sealed class CountdownModule : IslandModuleBase, IIslandActivity, IIslandSettingsPage
{
    private static readonly TimeSpan AnnounceFor = TimeSpan.FromSeconds(3);

    private DispatcherTimer? _midnight;
    private DispatcherTimer? _announceEnd;
    private CountdownView? _expanded;
    private CountdownRow? _row;
    private bool _announcing;
    private string _file = "";

    /// <summary>穩定的識別字:會寫進 settings.json,發佈後不要再改。不要和內建模組重複。</summary>
    public override string Id => "countdown";
    public override string Title => "倒數日";

    public CountdownData Data { get; private set; } = new();

    /// <summary>距離目標還有幾天(今天 = 0,已經過了 = 負數)。</summary>
    public int DaysLeft => Data.Date.DayNumber - DateOnly.FromDateTime(DateTime.Today).DayNumber;

    public string Summary => DaysLeft switch
    {
        > 0 => $"{Data.Title} · 還有 {DaysLeft} 天",
        0 => $"{Data.Title} · 就是今天",
        _ => $"{Data.Title} · 已經過了 {-DaysLeft} 天",
    };

    /// <summary>設定變了(或跨日了)時通知畫面更新。</summary>
    public event EventHandler? Changed;

    protected override void OnInitialize()
    {
        _file = Path.Combine(Host.GetModuleDataDirectory(Id), "countdown.json");
        Data = Load();

        _announceEnd = new DispatcherTimer(DispatcherPriority.Background, Host.Dispatcher) { Interval = AnnounceFor + TimeSpan.FromMilliseconds(300) };
        _announceEnd.Tick += (_, _) => { _announceEnd.Stop(); SetAnnouncing(false); };

        _midnight = new DispatcherTimer(DispatcherPriority.Background, Host.Dispatcher);
        _midnight.Tick += (_, _) => { ScheduleMidnight(); Refresh(); if (DaysLeft == 0) Announce(); };
        ScheduleMidnight();

        Refresh();
        Host.Log($"倒數日:{Summary}");
    }

    // ── 展開後的分頁 ──
    public override FrameworkElement CreateExpandedView() => _expanded ??= new CountdownView(this);

    // ── 跳出提示 ──
    public bool IsActivityActive => _announcing;
    public event EventHandler? ActivityChanged;
    public FrameworkElement CreateActivityView() => _row ??= new CountdownRow(this);

    /// <summary>在島上顯示 3 秒(島已經展開或滑鼠在島上時,外殼會忽略)。</summary>
    public void Announce()
    {
        SetAnnouncing(true);
        Host.Announce(Id, AnnounceFor);
        _announceEnd!.Stop();
        _announceEnd.Start();
    }

    private void SetAnnouncing(bool on)
    {
        if (_announcing == on) return;
        _announcing = on;
        ActivityChanged?.Invoke(this, EventArgs.Empty);
    }

    // ── 設定頁 ──
    public string SettingsTitle => "倒數日";
    public FrameworkElement CreateSettingsView() => new CountdownSettingsView(this);

    public void Update(string title, DateOnly date)
    {
        Data = new CountdownData { Title = string.IsNullOrWhiteSpace(title) ? "倒數" : title.Trim(), Date = date };
        Save();
        Refresh();
    }

    private void Refresh()
    {
        // 最後一週在收合的膠囊右側顯示天數
        SetBadge(DaysLeft is >= 0 and <= 7 ? new IslandBadge(DaysLeft == 0 ? "今天" : $"{DaysLeft} 天", "") : null);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void ScheduleMidnight()
    {
        _midnight!.Stop();
        _midnight.Interval = DateTime.Today.AddDays(1).AddSeconds(1) - DateTime.Now;
        _midnight.Start();
    }

    private CountdownData Load()
    {
        try
        {
            if (File.Exists(_file)) return JsonSerializer.Deserialize<CountdownData>(File.ReadAllText(_file)) ?? new();
        }
        catch (Exception ex)
        {
            Host.Log($"倒數日:讀取設定失敗 {ex.Message}");
        }
        return new();
    }

    private void Save()
    {
        try { File.WriteAllText(_file, JsonSerializer.Serialize(Data)); }
        catch (Exception ex) { Host.Log($"倒數日:存檔失敗 {ex.Message}"); }
    }

    public override void Dispose()
    {
        _midnight?.Stop();
        _announceEnd?.Stop();
        base.Dispose();
    }
}

public sealed class CountdownData
{
    public string Title { get; set; } = "新年";
    public DateOnly Date { get; set; } = new(DateTime.Today.Year + 1, 1, 1);
}
