using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Island.Core;

namespace Island.Modules.Update;

/// <summary>
/// 檢查更新:每天向 GitHub 查一次最新版(api.github.com/repos/erich-5245/island/releases/latest),
/// 有新版時島上跳出一次「Island 0.3.0 可以更新了」,收合膠囊右側留一個「可更新」,
/// 設定 →「更新」可以看版本、立即檢查、下載新版。
/// 只送出一般的 HTTP 請求(不帶任何使用者資料);可以在設定裡關掉自動檢查。
/// 效能:啟動 1 分鐘後檢查一次(距離上次檢查不到 20 小時就略過),之後每 24 小時一次。
/// </summary>
public sealed class UpdateModule : IslandModuleBase, IIslandActivity, IIslandSettingsPage, IIslandSettingsPreview
{
    private const string Repo = "erich-5245/island";
    private static readonly TimeSpan CheckEvery = TimeSpan.FromHours(24);
    private static readonly TimeSpan MinGap = TimeSpan.FromHours(20);
    private static readonly TimeSpan AnnounceFor = TimeSpan.FromSeconds(8);

    private static readonly HttpClient Http = CreateHttp();

    private UpdateOptions _options = new();
    private string _file = "";
    private DispatcherTimer? _timer, _announceEnd;
    private bool _announcing, _checking;
    private UpdateRow? _row;
    private TextBlock? _status;
    private StackPanel? _actions;

    public override string Id => "update";
    public override string Title => "更新";

    /// <summary>這版 Island 的版本(Directory.Build.props 的 Version)。</summary>
    public static Version Current { get; } = ReadCurrentVersion();

    public ReleaseInfo? Latest => _options.Latest;
    public bool UpdateAvailable => _options.Latest is { } l && UpdateLogic.IsNewer(l.Tag, Current);

    public event EventHandler? ActivityChanged;
    public bool IsActivityActive => _announcing;

    protected override void OnInitialize()
    {
        _file = Path.Combine(Host.GetModuleDataDirectory(Id), "options.json");
        _options = IslandJson.Load<UpdateOptions>(_file);

        _announceEnd = new DispatcherTimer(DispatcherPriority.Background, Host.Dispatcher) { Interval = AnnounceFor + TimeSpan.FromMilliseconds(300) };
        _announceEnd.Tick += (_, _) => { _announceEnd.Stop(); SetAnnouncing(false); };
        _timer = new DispatcherTimer(DispatcherPriority.Background, Host.Dispatcher);
        _timer.Tick += (_, _) => { _timer.Interval = CheckEvery; _ = CheckAsync(manual: false); };

        UpdateBadge();
        Schedule();
        Host.Log($"更新:目前 {Current}{(UpdateAvailable ? $",可更新到 {_options.Latest!.Tag}" : "")}");
    }

    private void Schedule()
    {
        _timer!.Stop();
        if (!_options.AutoCheck) return;
        var since = DateTime.UtcNow - _options.LastCheckUtc;
        var wait = since >= MinGap ? TimeSpan.FromMinutes(1) : MinGap - since;   // 開機後先讓其他東西載入完
        _timer.Interval = wait < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : wait;
        _timer.Start();
    }

    /// <summary>查 GitHub 最新版。manual = 使用者按「立即檢查」(結果寫在設定頁)。</summary>
    public async Task CheckAsync(bool manual)
    {
        if (_checking) return;
        _checking = true;
        SetStatus("檢查中…");
        try
        {
            using var response = await Http.GetAsync($"https://api.github.com/repos/{Repo}/releases/latest");
            response.EnsureSuccessStatusCode();
            var info = UpdateLogic.ParseRelease(await response.Content.ReadAsStringAsync());
            _options.LastCheckUtc = DateTime.UtcNow;
            if (info is not null) _options.Latest = info;
            IslandJson.Save(_file, _options);

            if (UpdateAvailable)
            {
                Host.Log($"更新:有新版 {_options.Latest!.Tag}");
                if (_options.AnnouncedTag != _options.Latest.Tag && !manual)
                {
                    _options.AnnouncedTag = _options.Latest.Tag;
                    IslandJson.Save(_file, _options);
                    Announce();
                }
            }
            SetStatus(StatusText());
        }
        catch (Exception ex)
        {
            var reason = ex is HttpRequestException h && h.StatusCode is { } code ? $"HTTP {(int)code}" : ex is TaskCanceledException ? "逾時" : ex.GetType().Name;
            Host.Log($"更新:檢查失敗 {reason}");
            SetStatus($"檢查失敗({reason}),稍後會再試");
        }
        finally
        {
            _checking = false;
            UpdateBadge();
            RefreshActions();
        }
    }

    private void Announce()
    {
        _row?.Update();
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

    private void UpdateBadge() => SetBadge(UpdateAvailable ? new IslandBadge("可更新", "") : null);

    public FrameworkElement CreateActivityView() => _row ??= new UpdateRow(this);

    /// <summary>打開新版的下載頁(GitHub Release)。</summary>
    public void OpenDownload()
    {
        var url = _options.Latest?.Url ?? $"https://github.com/{Repo}/releases/latest";
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { Host.Log($"更新:打不開下載頁 {ex.Message}"); }
    }

    private string StatusText()
    {
        var checkedAt = _options.LastCheckUtc == default ? "還沒檢查過" : $"上次檢查:{_options.LastCheckUtc.ToLocalTime():yyyy/MM/dd HH:mm}";
        if (UpdateAvailable) return $"有新版 {UpdateLogic.Display(_options.Latest!.Tag)} 可以下載 · {checkedAt}";
        return $"已經是最新版 · {checkedAt}";
    }

    private void SetStatus(string text)
    {
        if (_status is not null) _status.Text = text;
    }

    // ── 設定頁 ──
    public string SettingsTitle => "更新";

    public IReadOnlyList<PreviewStage> CreatePreviewStages() =>
    [
        new() { Shape = PreviewShape.Capsule, Center = () => IslandPreview.Text("14:30", 13, bold: true), Seconds = 1.4 },
        new()
        {
            Shape = PreviewShape.Peek,
            Center = () => IslandPreview.Line("\uE896", "Island 有新版", "點一下看看"),
            Caption = "有新版時,島上提示一次,不會一直跳",
        },
    ];

    public FrameworkElement CreateSettingsView()
    {
        var p = new StackPanel();
        FillMain(p);
        return p;
    }

    /// <summary>「更新」頁本身;按「版本紀錄」換成版本紀錄,按「← 返回」再換回來。</summary>
    private void FillMain(StackPanel p)
    {
        p.Children.Clear();
        _status = IslandSettingsUI.Caption(StatusText());
        _actions = new StackPanel { Orientation = Orientation.Horizontal };
        RefreshActions();
        var info = new StackPanel { Children = { _status, _actions } };
        p.Children.Add(IslandSettingsUI.Card($"Island {UpdateLogic.Display(Current)}", null, info, stacked: true));

        p.Children.Add(IslandSettingsUI.ToggleCard("自動檢查更新", "每天向 GitHub 查一次有沒有新版,有的話在島上提示一次。只會連到 api.github.com,不送出任何個人資料。",
            _options.AutoCheck, on =>
            {
                _options.AutoCheck = on;
                IslandJson.Save(_file, _options);
                Schedule();
            }));
        p.Children.Add(IslandSettingsUI.Card("版本紀錄", "每一版新增和改善了什麼。",
            IslandSettingsUI.Button("查看 →", () => FillChangelog(p))));
        p.Children.Add(IslandSettingsUI.Caption("更新方式:下載新版安裝程式直接執行,會自動關掉舊版、保留設定。"));
    }

    private void FillChangelog(StackPanel p)
    {
        p.Children.Clear();
        var back = IslandSettingsUI.Button("← 返回", () => FillMain(p));
        back.HorizontalAlignment = HorizontalAlignment.Left;
        back.Margin = new Thickness(0, 0, 0, 12);
        p.Children.Add(back);
        p.Children.Add(ChangelogView.Build(Current));
        back.Dispatcher.BeginInvoke(() => back.BringIntoView(), DispatcherPriority.Loaded);   // 捲回最上面
    }

    private void RefreshActions()
    {
        if (_actions is null) return;
        _actions.Children.Clear();
        _actions.Margin = new Thickness(0, 10, 0, 0);
        if (UpdateAvailable)
        {
            var dl = IslandSettingsUI.Button($"下載 {UpdateLogic.Display(_options.Latest!.Tag)}", OpenDownload, accent: true);
            dl.Margin = new Thickness(0, 0, 8, 0);
            _actions.Children.Add(dl);
        }
        _actions.Children.Add(IslandSettingsUI.Button("立即檢查", () => _ = CheckAsync(manual: true)));
    }

    private static Version ReadCurrentVersion()
    {
        var info = typeof(UpdateModule).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return UpdateLogic.ParseVersion(info) ?? new Version(0, 0, 0);
    }

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Island", ReadCurrentVersion().ToString(3)));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return http;
    }

    public override void Dispose()
    {
        _timer?.Stop();
        _announceEnd?.Stop();
        base.Dispose();
    }
}

/// <summary>GitHub Release 的重點資訊。</summary>
public sealed class ReleaseInfo
{
    public string Tag { get; set; } = "";
    public string? Url { get; set; }
    public DateTime? PublishedUtc { get; set; }
}

internal sealed class UpdateOptions
{
    public bool AutoCheck { get; set; } = true;
    public DateTime LastCheckUtc { get; set; }
    public ReleaseInfo? Latest { get; set; }
    /// <summary>已經在島上提示過的版本(每個版本只提示一次)。</summary>
    public string? AnnouncedTag { get; set; }
}

/// <summary>版本比較與 GitHub 回應解析(純函式,方便測試)。</summary>
public static class UpdateLogic
{
    /// <summary>"v0.2.0"、"0.2.0+abc123"、"0.2" → Version;看不懂回傳 null。</summary>
    public static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var s = text.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        int cut = s.IndexOfAny(['+', '-', ' ']);
        if (cut >= 0) s = s[..cut];
        if (!Version.TryParse(s.Contains('.') ? s : s + ".0", out var v)) return null;
        return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
    }

    /// <summary>tag 的版本比目前新嗎(預發行版 "-beta" 的部分忽略)。</summary>
    public static bool IsNewer(string tag, Version current) =>
        ParseVersion(tag) is { } v && v > new Version(current.Major, current.Minor, Math.Max(0, current.Build));

    /// <summary>顯示用:"v0.2.0" → "0.2.0"。</summary>
    public static string Display(string tag) => ParseVersion(tag)?.ToString(3) ?? tag;
    public static string Display(Version v) => new Version(v.Major, v.Minor, Math.Max(0, v.Build)).ToString(3);

    /// <summary>解析 /releases/latest 的 JSON;草稿或預發行版回傳 null。</summary>
    public static ReleaseInfo? ParseRelease(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        if (r.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) return null;
        if (r.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True) return null;
        if (!r.TryGetProperty("tag_name", out var tag) || tag.GetString() is not { Length: > 0 } t) return null;
        return new ReleaseInfo
        {
            Tag = t,
            Url = r.TryGetProperty("html_url", out var u) ? u.GetString() : null,
            PublishedUtc = r.TryGetProperty("published_at", out var pub) && pub.TryGetDateTime(out var dt) ? dt.ToUniversalTime() : null,
        };
    }
}

/// <summary>提示的一排:「⬆ Island 0.3.0 可以更新了 · 設定 → 更新」。</summary>
internal sealed class UpdateRow : StackPanel
{
    private readonly UpdateModule _module;
    private readonly TextBlock _text = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center };

    public UpdateRow(UpdateModule module)
    {
        _module = module;
        Orientation = Orientation.Horizontal;
        HorizontalAlignment = HorizontalAlignment.Center;
        var icon = new TextBlock { Text = "", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        icon.SetResourceReference(TextBlock.ForegroundProperty, IslandTheme.Accent);
        Children.Add(icon);
        Children.Add(_text);
        Children.Add(new TextBlock { Text = " · 設定 →「更新」", FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A)), VerticalAlignment = VerticalAlignment.Center });
        Update();
    }

    public void Update() =>
        _text.Text = _module.Latest is { } l ? $"Island {UpdateLogic.Display(l.Tag)} 可以更新了" : "Island 有新版";
}
