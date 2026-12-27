using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Island.Core;

namespace Island.Modules.Bluetooth;

/// <summary>
/// 藍牙耳機:耳機 / 喇叭連上時,島上顯示「名稱 已連線 · 電量」;斷開時短暫提示。
/// 電量低於門檻(預設 20%)時提示一次,並在島上放一個小圓。
/// 連線狀態是事件驅動(系統的 DeviceWatcher);電量只在連上後 4 秒、20 秒讀,之後每 10 分鐘讀一次,沒有裝置連著時完全不讀。
/// 電量要裝置本身有回報給 Windows(大部分藍牙耳機有,喇叭不一定)。
/// </summary>
public sealed class BluetoothModule : IslandModuleBase, IIslandActivity, IIslandCompact, IIslandSettingsPage, IIslandSettingsPreview
{
    private static readonly TimeSpan AnnounceFor = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan[] FirstReads = [TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(20)];
    private static readonly TimeSpan ReadEvery = TimeSpan.FromMinutes(10);
    private const int LowBattery = 20;

    private BluetoothOptions _options = new();
    private string _file = "";
    private BluetoothDevices? _devices;
    private DispatcherTimer? _announceEnd, _poll;
    private bool _announcing;
    private BtRow? _row;
    private BtCircle? _circle;
    private StackPanel? _list;

    public override string Id => "bluetooth";
    public override string Title => "藍牙";

    /// <summary>提示中的文字、圖示、是否為警告。</summary>
    internal (string Text, string Glyph, bool Warn) Message { get; private set; } = ("", BtGlyphs.Headphones, false);

    public event EventHandler? ActivityChanged;
    public bool IsActivityActive => _announcing;
    public bool IsCompactRelevant => _options.LowBatteryCircle && LowDevice is not null;
    public bool ShowWithoutActivity => true;
    public string? CompactActionLabel => "藍牙設定";
    public void RunCompactAction(int index) => OpenSystemSettings();

    /// <summary>連著且電量低的裝置。</summary>
    internal BtDevice? LowDevice => Connected().Where(d => d.Battery <= LowBattery).OrderBy(d => d.Battery).FirstOrDefault();

    internal List<BtDevice> Connected() =>
        _devices?.Snapshot().Where(d => d.Connected && BluetoothLogic.Interesting(d, _options.AllDevices)).OrderBy(d => d.Name).ToList() ?? [];

    protected override void OnInitialize()
    {
        _file = Path.Combine(Host.GetModuleDataDirectory(Id), "options.json");
        _options = IslandJson.Load<BluetoothOptions>(_file);

        _announceEnd = new DispatcherTimer(DispatcherPriority.Background, Host.Dispatcher) { Interval = AnnounceFor + TimeSpan.FromMilliseconds(300) };
        _announceEnd.Tick += (_, _) => { _announceEnd.Stop(); SetAnnouncing(false); };
        _poll = new DispatcherTimer(DispatcherPriority.Background, Host.Dispatcher) { Interval = ReadEvery };
        _poll.Tick += (_, _) => _ = RefreshBatteries(announceLow: true);

        _devices = new BluetoothDevices();
        _devices.Ready += () => Host.Dispatcher.BeginInvoke(OnReady);
        _devices.ConnectionChanged += (d, connected) => Host.Dispatcher.BeginInvoke(() => OnConnectionChanged(d, connected));
        _devices.Stopped += status => Host.Log($"藍牙:裝置監看停止({status})");
        if (_devices.Start() is { } error) Host.Log($"藍牙:無法監看裝置 {error}");
    }

    private async void OnReady()
    {
        var connected = Connected();
        int paired = _devices!.Snapshot().Count(d => BluetoothLogic.Interesting(d, _options.AllDevices));
        Host.Log($"藍牙:已配對 {paired} 個{(_options.AllDevices ? "裝置" : "耳機 / 喇叭")};{(connected.Count == 0 ? "目前沒有連著的" : "連著 " + string.Join("、", connected.Select(d => d.Name)))}");
        await RefreshBatteries(announceLow: false);
        UpdatePolling();
    }

    private async void OnConnectionChanged(BtDevice d, bool connected)
    {
        if (!BluetoothLogic.Interesting(d, _options.AllDevices)) return;
        Host.Log($"藍牙:{BluetoothLogic.Describe(d.Name, connected, null)}");
        UpdatePolling();
        if (!connected)
        {
            if (_options.ConnectionAlerts) Show(BluetoothLogic.Describe(d.Name, false, null), BtGlyphs.Headphones, warn: false);
            Changed();
            return;
        }

        // 電量通常連上幾秒後才有;先等一下再一起提示
        await Task.Delay(FirstReads[0]);
        if (!d.Connected) return;
        if (d.Container is { } c) d.Battery = await BluetoothDevices.ReadBatteryAsync(c);
        if (_options.ConnectionAlerts) Show(BluetoothLogic.Describe(d.Name, true, d.Battery), BtGlyphs.Headphones, warn: false);
        Changed();

        await Task.Delay(FirstReads[1] - FirstReads[0]);
        if (d.Connected && d.Battery is null && d.Container is { } c2)
        {
            d.Battery = await BluetoothDevices.ReadBatteryAsync(c2);
            Changed();
        }
    }

    /// <summary>重新讀所有連著的裝置的電量;announceLow = 剛變低時提示。</summary>
    private async Task RefreshBatteries(bool announceLow)
    {
        foreach (var d in Connected())
        {
            if (d.Container is not { } c) continue;
            var before = d.Battery;
            var now = await BluetoothDevices.ReadBatteryAsync(c);
            if (now is null) continue;
            d.Battery = now;
            if (announceLow && _options.LowBatteryAlerts && BluetoothLogic.CrossedLow(before, now, LowBattery))
            {
                Host.Log($"藍牙:{d.Name} 電量低 {now}%");
                Show($"{d.Name} 電量低 · {now}%", BtGlyphs.BatteryLow, warn: true);
            }
        }
        Changed();
    }

    /// <summary>有裝置連著才每 10 分鐘讀電量。</summary>
    private void UpdatePolling()
    {
        if (Connected().Count > 0) { if (!_poll!.IsEnabled) _poll.Start(); }
        else _poll!.Stop();
    }

    private bool _lastRelevant;

    private void Changed()
    {
        _row?.Update();
        _circle?.Update();
        RefreshList();
        bool relevant = IsCompactRelevant;
        if (relevant != _lastRelevant)
        {
            _lastRelevant = relevant;
            ActivityChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void Show(string text, string glyph, bool warn)
    {
        Message = (text, glyph, warn);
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

    private static void OpenSystemSettings()
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true }); } catch { }
    }

    public FrameworkElement CreateActivityView() => _row ??= new BtRow(this);
    public FrameworkElement CreateCompactView() => _circle ??= new BtCircle(this);

    // ── 設定頁 ──
    public string SettingsTitle => "藍牙";

    public FrameworkElement CreateSettingsView()
    {
        var p = new StackPanel();
        _list = new StackPanel();
        var open = IslandSettingsUI.Button("開啟 Windows 藍牙設定", OpenSystemSettings);
        open.HorizontalAlignment = HorizontalAlignment.Left;
        open.Margin = new Thickness(0, 10, 0, 0);
        p.Children.Add(IslandSettingsUI.Card("目前連著的裝置", null, new StackPanel { Children = { _list, open } }, stacked: true));
        RefreshList();

        p.Children.Add(IslandSettingsUI.ToggleCard("連線 / 中斷提示", "耳機連上時顯示名稱和電量,斷開時也提示一下。", _options.ConnectionAlerts, on => Save(() => _options.ConnectionAlerts = on)));
        p.Children.Add(IslandSettingsUI.Advanced("bluetooth",
            IslandSettingsUI.ToggleCard("低電量提示", $"電量降到 {LowBattery}% 以下時提示一次。", _options.LowBatteryAlerts, on => Save(() => _options.LowBatteryAlerts = on)),
            IslandSettingsUI.ToggleCard("低電量時顯示小圓", "電量低的期間島上一直有一個電池小圓。", _options.LowBatteryCircle, on => Save(() => _options.LowBatteryCircle = on)),
            IslandSettingsUI.ToggleCard("包含其他藍牙裝置", "預設只管耳機和喇叭;打開後滑鼠、鍵盤、手把等也會提示。", _options.AllDevices, on => Save(() =>
            {
                _options.AllDevices = on;
                UpdatePolling();
                _ = RefreshBatteries(announceLow: false);
            })),
            IslandSettingsUI.Caption("電量要裝置本身有回報給 Windows 才看得到(大部分藍牙耳機有,喇叭和部分裝置沒有)。")));
        return p;
    }

    private void Save(Action change)
    {
        change();
        IslandJson.Save(_file, _options);
        Changed();
        IslandPreview.Invalidate(this);
    }

    public IReadOnlyList<PreviewStage> CreatePreviewStages()
    {
        var stages = new List<PreviewStage>
        {
            new() { Shape = PreviewShape.Capsule, Center = () => IslandPreview.Text("14:30", 13, bold: true), Seconds = 1.4 },
        };
        if (_options.ConnectionAlerts)
            stages.Add(new()
            {
                Shape = PreviewShape.Peek,
                Center = () => IslandPreview.Line(BtGlyphs.Headphones, "耳機 已連線", "電量 80%"),
                Caption = "耳機連上時,島上顯示名稱和電量",
            });
        if (_options.LowBatteryAlerts)
            stages.Add(new()
            {
                Shape = PreviewShape.Peek,
                Center = () => IslandPreview.Row(8, IslandPreview.Glyph(BtGlyphs.BatteryLow, 14, Color.FromRgb(0xFF, 0x9F, 0x0A)), IslandPreview.Text("耳機 電量低", 13), IslandPreview.Text("15%", 12, dim: true)),
                Caption = $"電量降到 {LowBattery}% 以下時提示一次",
            });
        bool any = stages.Count > 1 || _options.LowBatteryCircle;
        stages.Add(new()
        {
            Shape = PreviewShape.Capsule,
            Center = () => IslandPreview.Text("14:30", 13, bold: true),
            Right = _options.LowBatteryCircle ? () => IslandPreview.Glyph(BtGlyphs.BatteryLow, 13, Color.FromRgb(0xFF, 0x9F, 0x0A)) : null,
            Caption = !any ? "藍牙提示都關掉了,耳機連上或沒電時島不會出聲"
                : _options.LowBatteryCircle ? "電量低的期間,旁邊一直有一個電池小圓" : "提示完就收回去,不留小圓",
        });
        return stages;
    }

    private void RefreshList()
    {
        if (_list is null) return;
        _list.Children.Clear();
        var connected = Connected();
        if (connected.Count == 0)
        {
            _list.Children.Add(IslandSettingsUI.Caption(_devices?.IsReady == true || _devices?.Snapshot().Count > 0 ? "目前沒有連著的藍牙耳機或喇叭。" : "讀取中…"));
            return;
        }
        foreach (var d in connected)
            _list.Children.Add(IslandSettingsUI.Caption($"{d.Name}{(d.Battery is { } b ? $" · 電量 {b}%" : " · 電量不明")}"));
    }

    public override void Dispose()
    {
        _announceEnd?.Stop();
        _poll?.Stop();
        _devices?.Dispose();
        base.Dispose();
    }
}

internal sealed class BluetoothOptions
{
    public bool ConnectionAlerts { get; set; } = true;
    public bool LowBatteryAlerts { get; set; } = true;
    public bool LowBatteryCircle { get; set; } = true;
    public bool AllDevices { get; set; }
}

internal static class BtGlyphs
{
    public static readonly FontFamily Font = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    public const string Headphones = "";
    public const string BatteryLow = "";
    public static readonly Brush Orange = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0x9F, 0x0A)));

    private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }
}

/// <summary>提示的一排:[耳機] WH-1000XM4 已連線 · 80%</summary>
internal sealed class BtRow : StackPanel
{
    private readonly BluetoothModule _module;
    private readonly TextBlock _icon = new() { FontFamily = BtGlyphs.Font, FontSize = 14, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 9, 0) };
    private readonly TextBlock _text = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 320 };

    public BtRow(BluetoothModule module)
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
        var (text, glyph, warn) = _module.Message;
        _icon.Text = glyph;
        if (warn) _icon.Foreground = BtGlyphs.Orange;
        else _icon.SetResourceReference(TextBlock.ForegroundProperty, IslandTheme.Accent);
        _text.Text = text;
    }
}

/// <summary>小圓:低電量的耳機,顯示百分比。</summary>
internal sealed class BtCircle : Grid
{
    private readonly BluetoothModule _module;
    private readonly TextBlock _text = new() { FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = BtGlyphs.Orange, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

    public BtCircle(BluetoothModule module)
    {
        _module = module;
        Width = 30;
        Height = 30;
        Children.Add(_text);
        Update();
    }

    public void Update()
    {
        var d = _module.LowDevice;
        _text.Text = d?.Battery is { } b ? $"{b}%" : "";
        ToolTip = d is null ? null : $"{d.Name} 電量低";
    }
}
