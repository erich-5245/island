using System.IO;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Island.Core;
using Microsoft.Win32;
using WinRtNet = Windows.Networking.Connectivity;

namespace Island.Modules.Network;

/// <summary>
/// 網路狀態:斷線、恢復連線、換了 Wi-Fi、連上但沒有網際網路、VPN 連上 / 中斷時,島上短暫提示。
/// 斷線期間滑鼠移過去會看到「網路已中斷」,也會佔一個小圓。
/// 完全事件驅動(Windows 的網路狀態變更通知 + 網路介面位址變更),不輪詢。
/// 為了不要一閃一閃:變更後等 2 秒再判斷;斷線要持續 5 秒才算數;電腦睡醒後 30 秒內只記錄不提示。
/// </summary>
public sealed class NetworkModule : IslandModuleBase, IIslandActivity, IIslandCompact, IIslandSettingsPage, IIslandSettingsPreview
{
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ConfirmOffline = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan QuietAfterResume = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AnnounceFor = TimeSpan.FromSeconds(3);

    private NetworkOptions _options = new();
    private string _file = "";
    private DispatcherTimer? _settle, _confirm, _announceEnd;
    private DateTime _quietUntil;
    private bool _announcing;
    private NetworkRow? _row;
    private NetworkCircle? _circle;
    private TextBlock? _status;

    public override string Id => "network";
    public override string Title => "網路";

    /// <summary>目前認定的狀態(斷線要確認過才會更新到這裡)。</summary>
    public NetSnapshot Current { get; private set; } = NetSnapshot.Unknown;

    /// <summary>提示中的文字與圖示。</summary>
    public NetMessage? Message { get; private set; }

    public event EventHandler? ActivityChanged;
    public bool IsActivityActive => _announcing || Current.State == NetState.Offline;
    public bool IsCompactRelevant => Current.State == NetState.Offline;

    protected override void OnInitialize()
    {
        _file = Path.Combine(Host.GetModuleDataDirectory(Id), "options.json");
        _options = IslandJson.Load<NetworkOptions>(_file);

        _settle = new DispatcherTimer(DispatcherPriority.Background, Host.Dispatcher) { Interval = Settle };
        _settle.Tick += (_, _) => { _settle.Stop(); Evaluate(confirmed: false); };
        _confirm = new DispatcherTimer(DispatcherPriority.Background, Host.Dispatcher) { Interval = ConfirmOffline };
        _confirm.Tick += (_, _) => { _confirm.Stop(); Evaluate(confirmed: true); };
        _announceEnd = new DispatcherTimer(DispatcherPriority.Background, Host.Dispatcher) { Interval = AnnounceFor + TimeSpan.FromMilliseconds(300) };
        _announceEnd.Tick += (_, _) => { _announceEnd.Stop(); SetAnnouncing(false); };

        Current = NetProbe.Read();
        try { WinRtNet.NetworkInformation.NetworkStatusChanged += OnNetworkChanged; }
        catch (Exception ex) { Host.Log($"網路:無法訂閱網路狀態變更 {ex.Message}"); }
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        Host.Log($"網路:{Current}");
    }

    private void OnNetworkChanged(object? sender) => Host.Dispatcher.BeginInvoke(Kick);
    private void OnAddressChanged(object? sender, EventArgs e) => Host.Dispatcher.BeginInvoke(Kick);

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) Host.Dispatcher.BeginInvoke(() => _quietUntil = DateTime.Now + QuietAfterResume);
    }

    private void Kick()
    {
        _settle!.Stop();
        _settle.Start();
    }

    /// <summary>讀現在的狀態,和上次比較,決定要不要提示。</summary>
    private void Evaluate(bool confirmed)
    {
        var now = NetProbe.Read();
        if (now.State == NetState.Offline && Current.State != NetState.Offline && !confirmed)
        {
            // 剛斷:可能只是換網路或睡醒的一瞬間,5 秒後還是斷的才算
            _confirm!.Stop();
            _confirm.Start();
            return;
        }
        if (now.State != NetState.Offline) _confirm!.Stop();

        var previous = Current;
        var message = NetworkLogic.Describe(previous, now, _options);
        bool wasActive = IsActivityActive;
        Current = now;
        if (!previous.Equals(now)) Host.Log($"網路:{now}");

        bool quiet = DateTime.Now < _quietUntil;
        if (message is not null && !quiet)
        {
            Message = message;
            _row?.Update();
            SetAnnouncing(true);
            Host.Announce(Id, AnnounceFor);
            _announceEnd!.Stop();
            _announceEnd.Start();
        }
        else if (Current.State == NetState.Offline)
        {
            Message = NetworkLogic.OfflineMessage;
            _row?.Update();
        }
        _circle?.Update();
        if (_status is not null) _status.Text = Describe(Current);
        if (wasActive != IsActivityActive) ActivityChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SetAnnouncing(bool on)
    {
        if (_announcing == on) return;
        bool wasActive = IsActivityActive;
        _announcing = on;
        if (!on && Current.State == NetState.Offline) { Message = NetworkLogic.OfflineMessage; _row?.Update(); }
        if (wasActive != IsActivityActive) ActivityChanged?.Invoke(this, EventArgs.Empty);
    }

    public FrameworkElement CreateActivityView() => _row ??= new NetworkRow(this);
    public FrameworkElement CreateCompactView() => _circle ??= new NetworkCircle();

    public string? CompactActionLabel => "打開網路設定";
    public void RunCompactAction(int index)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:network") { UseShellExecute = true }); }
        catch (Exception ex) { Host.Log($"網路:打不開網路設定 {ex.Message}"); }
    }

    // ── 設定頁 ──
    public string SettingsTitle => "網路";

    public FrameworkElement CreateSettingsView()
    {
        var p = new StackPanel();
        _status = IslandSettingsUI.Caption(Describe(Current));
        p.Children.Add(IslandSettingsUI.Card("目前的網路", null, _status, stacked: true));
        p.Children.Add(IslandSettingsUI.ToggleCard("斷線與恢復連線", "網路中斷(持續 5 秒以上)、恢復連線、連上但沒有網際網路時提示。",
            _options.ConnectionAlerts, on => { _options.ConnectionAlerts = on; SaveOptions(); }));
        p.Children.Add(IslandSettingsUI.Advanced("network",
            IslandSettingsUI.ToggleCard("切換網路", "換到另一個 Wi-Fi 或改用有線網路時提示。",
                _options.SwitchAlerts, on => { _options.SwitchAlerts = on; SaveOptions(); }),
            IslandSettingsUI.ToggleCard("VPN", "VPN 連上或中斷時提示(依網路介面的名稱判斷,常見的 VPN 都認得)。",
                _options.VpnAlerts, on => { _options.VpnAlerts = on; SaveOptions(); }),
            IslandSettingsUI.Caption("電腦剛睡醒的 30 秒內不會提示,避免網路重新連線時一直跳出來。")));
        return p;
    }

    private void SaveOptions()
    {
        IslandJson.Save(_file, _options);
        IslandPreview.Invalidate(this);
    }

    public IReadOnlyList<PreviewStage> CreatePreviewStages()
    {
        var stages = new List<PreviewStage> { new() { Shape = PreviewShape.Capsule, Center = () => IslandPreview.Text("14:30", 13, bold: true), Seconds = 1.4 } };
        if (_options.ConnectionAlerts)
        {
            stages.Add(new()
            {
                Shape = PreviewShape.Peek, Seconds = 1.8,
                Center = () => IslandPreview.Row(8, IslandPreview.Glyph(NetGlyphs.For(NetIcon.Offline), 14, Color.FromRgb(0xFF, 0x45, 0x3A)), IslandPreview.Text("網路已中斷", 13)),
                Caption = "網路斷線超過 5 秒,島上會提示",
            });
            stages.Add(new()
            {
                Shape = PreviewShape.Peek, Seconds = 1.8,
                Center = () => IslandPreview.Line(NetGlyphs.For(NetIcon.Wifi), "已恢復連線", "Home Wi-Fi"),
                Caption = "恢復連線時也說一聲",
            });
        }
        if (_options.SwitchAlerts)
            stages.Add(new() { Shape = PreviewShape.Peek, Seconds = 1.8, Center = () => IslandPreview.Line(NetGlyphs.For(NetIcon.Wifi), "已切換到", "Cafe Wi-Fi"), Caption = "換到另一個 Wi-Fi 或有線網路時提示" });
        if (_options.VpnAlerts)
            stages.Add(new() { Shape = PreviewShape.Peek, Seconds = 1.8, Center = () => IslandPreview.Line(NetGlyphs.For(NetIcon.Wifi), "VPN 已連線", "Work VPN"), Caption = "VPN 連上或中斷時提示" });
        if (stages.Count == 1)
            stages.Add(new() { Shape = PreviewShape.Capsule, Center = () => IslandPreview.Text("14:30", 13, bold: true), Caption = "提示都關掉了,網路有變化時島不會出聲" });
        else
            stages.Add(new() { Shape = PreviewShape.Capsule, Center = () => IslandPreview.Text("14:30", 13, bold: true), Caption = "提示約 3 秒後自動收回" });
        return stages;
    }

    private static string Describe(NetSnapshot s)
    {
        var text = s.State switch
        {
            NetState.Online => $"已連上 {NetworkLogic.Label(s)}",
            NetState.NoInternet => $"{NetworkLogic.Label(s)}:沒有網際網路",
            _ => "沒有網路連線",
        };
        if (s.Vpns.Count > 0) text += $" · VPN:{string.Join("、", s.Vpns)}";
        return text;
    }

    public override void Dispose()
    {
        try { WinRtNet.NetworkInformation.NetworkStatusChanged -= OnNetworkChanged; } catch { }
        NetworkChange.NetworkAddressChanged -= OnAddressChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _settle?.Stop();
        _confirm?.Stop();
        _announceEnd?.Stop();
        base.Dispose();
    }
}

public enum NetState { Offline, NoInternet, Online }

/// <summary>某個時間點的網路狀態。Name = Wi-Fi 名稱或網路名稱;Vpns = 連著的 VPN 介面。</summary>
public sealed record NetSnapshot(NetState State, string? Name, bool Wifi, IReadOnlyList<string> Vpns)
{
    public static readonly NetSnapshot Unknown = new(NetState.Online, null, false, []);

    public bool Equals(NetSnapshot? other) =>
        other is not null && State == other.State && Name == other.Name && Wifi == other.Wifi && Vpns.SequenceEqual(other.Vpns);

    public override int GetHashCode() => HashCode.Combine(State, Name, Wifi, Vpns.Count);

    public override string ToString() =>
        $"{State} {(Wifi ? "Wi-Fi" : "有線")} {Name ?? "-"}{(Vpns.Count > 0 ? " VPN:" + string.Join(",", Vpns) : "")}";
}

public enum NetIcon { Wifi, Wired, Offline, Warning, Vpn }

public sealed record NetMessage(NetIcon Icon, string Text, string? Detail = null, bool Bad = false);

internal sealed class NetworkOptions
{
    public bool ConnectionAlerts { get; set; } = true;
    public bool SwitchAlerts { get; set; } = true;
    public bool VpnAlerts { get; set; } = true;
}

/// <summary>比較兩次狀態,決定提示什麼(純函式,方便測試)。</summary>
internal static class NetworkLogic
{
    public static readonly NetMessage OfflineMessage = new(NetIcon.Offline, "網路已中斷", null, Bad: true);

    public static string Label(NetSnapshot s) => s.Wifi ? (s.Name ?? "Wi-Fi") : "有線網路";

    public static NetMessage? Describe(NetSnapshot before, NetSnapshot after, NetworkOptions o)
    {
        var icon = after.Wifi ? NetIcon.Wifi : NetIcon.Wired;

        if (before.State != after.State)
        {
            if (!o.ConnectionAlerts) return VpnChange(before, after, o);
            return after.State switch
            {
                NetState.Offline => OfflineMessage,
                NetState.NoInternet => new(NetIcon.Warning, "沒有網際網路", Label(after), Bad: true),
                _ => before.State == NetState.Offline || before.Name != after.Name || before.Wifi != after.Wifi
                    ? new(icon, "已連上", Label(after))
                    : new(icon, "網際網路已恢復", Label(after)),
            };
        }

        if (after.State != NetState.Offline && (before.Name != after.Name || before.Wifi != after.Wifi) && o.SwitchAlerts)
            return new(icon, "已切換到", Label(after));

        return VpnChange(before, after, o);
    }

    private static NetMessage? VpnChange(NetSnapshot before, NetSnapshot after, NetworkOptions o)
    {
        if (!o.VpnAlerts) return null;
        var added = after.Vpns.Except(before.Vpns).ToList();
        if (added.Count > 0) return new(NetIcon.Vpn, "VPN 已連線", string.Join("、", added));
        var removed = before.Vpns.Except(after.Vpns).ToList();
        if (removed.Count > 0) return new(NetIcon.Vpn, "VPN 已中斷", string.Join("、", removed), Bad: true);
        return null;
    }

    private static readonly string[] VpnWords =
    [
        "vpn", "wireguard", "openvpn", "tap-windows", "wintun", "tailscale", "zerotier", "fortinet", "forticlient",
        "anyconnect", "globalprotect", "pangp", "nordlynx", "protonvpn", "expressvpn", "surfshark", "pulse secure",
        "softether", "cloudflare warp", "mullvad", "hamachi", "sonicwall", "checkpoint", "f5 ",
    ];

    /// <summary>
    /// 網路卡上掛的過濾驅動程式(例如「乙太網路 3-Fortinet NDIS 6.0 LightWeight Filter-0000」、
    /// 「…-WFP Native MAC Layer LightWeight Filter-0000」),Windows 會把它們也列成網路介面,不是真的連線。
    /// </summary>
    public static bool IsFilterEntry(string name) =>
        name.Contains("Filter-0", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Packet Scheduler", StringComparison.OrdinalIgnoreCase)
        || name.Contains("LightWeight Filter", StringComparison.OrdinalIgnoreCase);

    /// <summary>這個網路介面看起來是 VPN 嗎(PPP,或名稱 / 描述裡有常見 VPN 的字)。</summary>
    public static bool LooksLikeVpn(string name, string description, bool isPpp)
    {
        if (isPpp) return true;
        var text = (name + " " + description).ToLowerInvariant();
        return VpnWords.Any(text.Contains);
    }
}

/// <summary>讀取目前的網路狀態。</summary>
internal static class NetProbe
{
    public static NetSnapshot Read()
    {
        var state = NetState.Offline;
        string? name = null;
        bool wifi = false;
        try
        {
            var profile = WinRtNet.NetworkInformation.GetInternetConnectionProfile();
            if (profile is not null)
            {
                state = profile.GetNetworkConnectivityLevel() switch
                {
                    WinRtNet.NetworkConnectivityLevel.InternetAccess => NetState.Online,
                    WinRtNet.NetworkConnectivityLevel.ConstrainedInternetAccess or WinRtNet.NetworkConnectivityLevel.LocalAccess => NetState.NoInternet,
                    _ => NetState.Offline,
                };
                wifi = profile.IsWlanConnectionProfile;
                if (wifi)
                {
                    try { name = profile.WlanConnectionProfileDetails?.GetConnectedSsid(); } catch { }
                }
                if (string.IsNullOrWhiteSpace(name)) name = profile.ProfileName;
            }
        }
        catch { }

        var vpns = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                if (NetworkLogic.IsFilterEntry(nic.Name)) continue;
                if (!NetworkLogic.LooksLikeVpn(nic.Name, nic.Description, nic.NetworkInterfaceType == NetworkInterfaceType.Ppp)) continue;
                // 真的連著的 VPN 一定有自己的 IP(沒連線的虛擬網卡、過濾驅動程式沒有)
                if (!HasAddress(nic)) continue;
                vpns.Add(nic.Name);
            }
        }
        catch { }
        vpns.Sort(StringComparer.OrdinalIgnoreCase);

        // VPN 本身可能變成「網際網路連線」的那個設定檔:名稱以實體網路為準就好,VPN 另外列
        if (name is not null && vpns.Contains(name)) name = null;
        return new NetSnapshot(state, string.IsNullOrWhiteSpace(name) ? null : name, wifi, vpns);
    }

    private static bool HasAddress(NetworkInterface nic)
    {
        try
        {
            return nic.GetIPProperties().UnicastAddresses.Any(a =>
                a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                    ? !a.Address.ToString().StartsWith("169.254.")
                    : !a.Address.IsIPv6LinkLocal);
        }
        catch { return false; }
    }
}

internal static class NetGlyphs
{
    public static readonly FontFamily Font = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    public static readonly Brush Red = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x5F)));
    public static readonly Brush Gray = Freeze(new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A)));

    public static string For(NetIcon icon) => icon switch
    {
        NetIcon.Wifi => "",
        NetIcon.Wired => "",
        NetIcon.Offline => "",
        NetIcon.Warning => "",
        _ => "",
    };

    private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }
}

/// <summary>提示的一排:[圖示] 已連上 · 家裡的Wi-Fi</summary>
internal sealed class NetworkRow : StackPanel
{
    private readonly NetworkModule _module;
    private readonly TextBlock _icon = new() { FontFamily = NetGlyphs.Font, FontSize = 14, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 9, 0) };
    private readonly TextBlock _text = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _detail = new() { FontSize = 12.5, Foreground = NetGlyphs.Gray, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 200, VerticalAlignment = VerticalAlignment.Center };

    public NetworkRow(NetworkModule module)
    {
        _module = module;
        Orientation = Orientation.Horizontal;
        HorizontalAlignment = HorizontalAlignment.Center;
        Children.Add(_icon);
        Children.Add(_text);
        Children.Add(_detail);
        Update();
    }

    public void Update()
    {
        var m = _module.Message ?? NetworkLogic.OfflineMessage;
        _icon.Text = NetGlyphs.For(m.Icon);
        if (m.Bad) _icon.Foreground = NetGlyphs.Red;
        else _icon.SetResourceReference(TextBlock.ForegroundProperty, IslandTheme.Accent);
        _text.Text = m.Text;
        _detail.Text = m.Detail is null ? "" : $" · {m.Detail}";
    }
}

/// <summary>小圓:斷線時的紅色圖示。</summary>
internal sealed class NetworkCircle : Grid
{
    public NetworkCircle()
    {
        Width = 30;
        Height = 30;
        Children.Add(new TextBlock
        {
            Text = NetGlyphs.For(NetIcon.Offline),
            FontFamily = NetGlyphs.Font,
            FontSize = 13,
            Foreground = NetGlyphs.Red,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        });
    }

    public void Update() { }
}
