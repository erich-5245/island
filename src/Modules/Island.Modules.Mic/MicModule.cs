using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Island.Core;

namespace Island.Modules.Mic;

/// <summary>
/// 麥克風一鍵靜音:按快捷鍵(預設 Ctrl+Alt+M)或點島上的小圓,把預設的錄音裝置靜音 / 取消靜音。
/// 靜音期間島上一直有一個紅色的麥克風小圓(滑鼠移過去就看得到,不會忘記自己關了麥克風);
/// 切換時膠囊出現約 1.5 秒「麥克風已靜音」。
/// 在其他地方(Windows 設定、會議軟體)改了靜音,島也會跟著更新。
/// 靜音的是 Windows 的錄音裝置本身,所有程式都聽不到;「預設」和「預設通訊」裝置不同時兩個一起切換。
/// 完全事件驅動:音量變更通知 + 預設裝置變更通知,不輪詢。
/// </summary>
public sealed class MicModule : IslandModuleBase, IIslandActivity, IIslandCompact, IIslandSettingsPage, IIslandSettingsPreview
{
    private static readonly TimeSpan AnnounceFor = TimeSpan.FromMilliseconds(1500);

    private MicOptions _options = new();
    private string _file = "";
    private MicEndpoints? _endpoints;
    private IslandHotkey? _hotkey;
    private DispatcherTimer? _announceEnd;
    private bool _announcing;
    private MicRow? _row;
    private MicCircle? _circle;
    private TextBlock? _status;

    public override string Id => "mic";
    public override string Title => "麥克風";

    /// <summary>目前是否靜音;沒有錄音裝置時是 null。</summary>
    public bool? Muted { get; private set; }

    public event EventHandler? ActivityChanged;
    public bool IsActivityActive => _announcing;
    public bool IsCompactRelevant => Muted == true && _options.ShowCircle;
    public bool ShowWithoutActivity => true;

    public string? CompactActionLabel => "靜音 / 取消靜音";
    public bool CompactActionByDefault => true;
    public void RunCompactAction(int index) => Toggle();

    protected override void OnInitialize()
    {
        _file = Path.Combine(Host.GetModuleDataDirectory(Id), "options.json");
        _options = IslandJson.Load<MicOptions>(_file);

        _announceEnd = new DispatcherTimer(DispatcherPriority.Background, Host.Dispatcher) { Interval = AnnounceFor + TimeSpan.FromMilliseconds(300) };
        _announceEnd.Tick += (_, _) => { _announceEnd.Stop(); SetAnnouncing(false); };

        _endpoints = new MicEndpoints();
        _endpoints.Changed += () => Host.Dispatcher.BeginInvoke(Refresh);
        if (_endpoints.Start() is { } error) Host.Log($"麥克風:無法存取錄音裝置 {error}");
        Muted = _endpoints.Muted;

        _hotkey = new IslandHotkey(Toggle);
        if (!_hotkey.Set(_options.Hotkey)) Host.Log($"麥克風:快捷鍵 {_options.Hotkey} 無法註冊(可能被其他程式使用)");
        Host.Log($"麥克風:{(Muted is null ? "沒有錄音裝置" : Muted.Value ? "靜音中" : "開啟")};快捷鍵 {_hotkey.Current ?? "無"}");
    }

    /// <summary>切換靜音。</summary>
    public void Toggle()
    {
        if (_endpoints is null) return;
        if (Muted is null)
        {
            Host.Log("麥克風:沒有錄音裝置,無法切換");
            return;
        }
        _endpoints.SetMute(!Muted.Value);
        Refresh();
    }

    /// <summary>重新讀取狀態;有變化就提示。</summary>
    private void Refresh()
    {
        var now = _endpoints?.Muted;
        if (now == Muted) return;
        bool wasRelevant = IsCompactRelevant;
        Muted = now;
        Host.Log($"麥克風:{(now is null ? "沒有錄音裝置" : now.Value ? "已靜音" : "已開啟")}");
        _row?.Update();
        _circle?.Update();
        if (_status is not null) _status.Text = StatusText();
        if (now is not null)
        {
            SetAnnouncing(true);
            Host.Announce(Id, AnnounceFor);
            _announceEnd!.Stop();
            _announceEnd.Start();
        }
        if (wasRelevant != IsCompactRelevant) ActivityChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SetAnnouncing(bool on)
    {
        if (_announcing == on) return;
        _announcing = on;
        ActivityChanged?.Invoke(this, EventArgs.Empty);
    }

    public FrameworkElement CreateActivityView() => _row ??= new MicRow(this);
    public FrameworkElement CreateCompactView() => _circle ??= new MicCircle(this);

    // ── 設定頁 ──
    public string SettingsTitle => "麥克風";

    private string StatusText() => Muted switch
    {
        null => "找不到錄音裝置(麥克風)。",
        true => $"目前:已靜音 · {_endpoints?.DeviceName}",
        false => $"目前:開啟 · {_endpoints?.DeviceName}",
    };

    public FrameworkElement CreateSettingsView()
    {
        var p = new StackPanel();
        _status = IslandSettingsUI.Caption(StatusText());
        var toggle = IslandSettingsUI.Button("切換靜音", Toggle, accent: true);
        toggle.HorizontalAlignment = HorizontalAlignment.Left;
        p.Children.Add(IslandSettingsUI.Card("麥克風", null, new StackPanel { Children = { _status, toggle } }, stacked: true));
        toggle.Margin = new Thickness(0, 10, 0, 0);

        p.Children.Add(IslandSettingsUI.HotkeyCard("快捷鍵", "在任何地方按下就切換麥克風靜音。點輸入框後直接按下想要的組合。", _hotkey?.Current ?? _options.Hotkey, text =>
        {
            if (_hotkey is null || !_hotkey.Set(text)) return false;
            _options.Hotkey = text;
            IslandJson.Save(_file, _options);
            IslandPreview.Invalidate(this);
            return true;
        }));
        p.Children.Add(IslandSettingsUI.ToggleCard("靜音時顯示小圓", "靜音期間島上一直有紅色的麥克風小圓,點它取消靜音。",
            _options.ShowCircle, on =>
            {
                bool was = IsCompactRelevant;
                _options.ShowCircle = on;
                IslandJson.Save(_file, _options);
                if (was != IsCompactRelevant) ActivityChanged?.Invoke(this, EventArgs.Empty);
                IslandPreview.Invalidate(this);
            }));
        p.Children.Add(IslandSettingsUI.Caption("靜音的是 Windows 的錄音裝置,所有程式(會議、語音、錄音)都聽不到你;會議軟體裡的靜音按鈕不一定會跟著變。"));
        return p;
    }

    public IReadOnlyList<PreviewStage> CreatePreviewStages()
    {
        var key = string.IsNullOrEmpty(_options.Hotkey) ? "快捷鍵" : _options.Hotkey;
        var red = Color.FromRgb(0xFF, 0x45, 0x3A);
        return
        [
            new() { Shape = PreviewShape.Capsule, Center = () => IslandPreview.Text("14:30", 13, bold: true), Seconds = 1.4 },
            new()
            {
                Shape = PreviewShape.Peek,
                Center = () => IslandPreview.Row(8, IslandPreview.Glyph("\uEC54", 14, red), IslandPreview.Text("麥克風已靜音", 13)),
                Caption = $"按 {key},所有程式都聽不到你",
            },
            new()
            {
                Shape = PreviewShape.Capsule,
                Center = () => IslandPreview.Text("14:30", 13, bold: true),
                Right = _options.ShowCircle ? () => IslandPreview.Glyph("\uEC54", 13, red) : null,
                Caption = _options.ShowCircle ? "靜音期間旁邊一直有紅色小圓,點它取消靜音" : "靜音時不留小圓(只有切換當下提示)",
            },
        ];
    }

    public override void Dispose()
    {
        _announceEnd?.Stop();
        _hotkey?.Dispose();
        _endpoints?.Dispose();
        base.Dispose();
    }
}

internal sealed class MicOptions
{
    public string Hotkey { get; set; } = "Ctrl+Alt+M";
    public bool ShowCircle { get; set; } = true;
}

internal static class MicGlyphs
{
    public static readonly FontFamily Font = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    public const string Mic = "";
    public const string MicOff = "";
    public static readonly Brush Red = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A)));

    private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }
}

/// <summary>提示的一排:[麥克風] 麥克風已靜音</summary>
internal sealed class MicRow : StackPanel
{
    private readonly MicModule _module;
    private readonly TextBlock _icon = new() { FontFamily = MicGlyphs.Font, FontSize = 14, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 9, 0) };
    private readonly TextBlock _text = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center };

    public MicRow(MicModule module)
    {
        _module = module;
        Orientation = Orientation.Horizontal;
        HorizontalAlignment = HorizontalAlignment.Center;
        Children.Add(_icon);
        Children.Add(_text);
        Update();
    }

    public void Update()
    {
        bool muted = _module.Muted == true;
        _icon.Text = muted ? MicGlyphs.MicOff : MicGlyphs.Mic;
        if (muted) _icon.Foreground = MicGlyphs.Red;
        else _icon.SetResourceReference(TextBlock.ForegroundProperty, IslandTheme.Accent);
        _text.Text = muted ? "麥克風已靜音" : "麥克風已開啟";
    }
}

/// <summary>小圓:紅色的麥克風斜線。</summary>
internal sealed class MicCircle : Grid
{
    private readonly MicModule _module;
    private readonly TextBlock _icon = new() { FontFamily = MicGlyphs.Font, FontSize = 13, Foreground = MicGlyphs.Red, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

    public MicCircle(MicModule module)
    {
        _module = module;
        Width = 30;
        Height = 30;
        Children.Add(_icon);
        Update();
    }

    public void Update() => _icon.Text = _module.Muted == true ? MicGlyphs.MicOff : MicGlyphs.Mic;
}
