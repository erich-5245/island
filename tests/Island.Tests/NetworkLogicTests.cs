using Island.Modules.Network;

namespace Island.Tests;

public class NetworkLogicTests
{
    private static readonly NetworkOptions All = new();
    private static NetSnapshot Wifi(string name, NetState state = NetState.Online, params string[] vpns) => new(state, name, true, vpns);
    private static NetSnapshot Wired(NetState state = NetState.Online) => new(state, "網路", false, []);
    private static readonly NetSnapshot Offline = new(NetState.Offline, null, false, []);

    [Fact]
    public void Nothing_changed_says_nothing() => Assert.Null(NetworkLogic.Describe(Wifi("Home"), Wifi("Home"), All));

    [Fact]
    public void Going_offline()
    {
        var m = NetworkLogic.Describe(Wifi("Home"), Offline, All);
        Assert.Equal("網路已中斷", m!.Text);
        Assert.True(m.Bad);
    }

    [Fact]
    public void Coming_back_names_the_network()
    {
        var m = NetworkLogic.Describe(Offline, Wifi("Home"), All);
        Assert.Equal("已連上", m!.Text);
        Assert.Equal("Home", m.Detail);
    }

    [Fact]
    public void Internet_back_on_same_network() =>
        Assert.Equal("網際網路已恢復", NetworkLogic.Describe(Wifi("Home", NetState.NoInternet), Wifi("Home"), All)!.Text);

    [Fact]
    public void Connected_without_internet() =>
        Assert.Equal("沒有網際網路", NetworkLogic.Describe(Wifi("Cafe"), Wifi("Cafe", NetState.NoInternet), All)!.Text);

    [Fact]
    public void Switching_wifi()
    {
        var m = NetworkLogic.Describe(Wifi("Home"), Wifi("Office"), All);
        Assert.Equal("已切換到", m!.Text);
        Assert.Equal("Office", m.Detail);
    }

    [Fact]
    public void Wifi_to_cable_is_a_switch() =>
        Assert.Equal("有線網路", NetworkLogic.Describe(Wifi("Home"), Wired(), All)!.Detail);

    [Fact]
    public void Vpn_connects_and_disconnects()
    {
        Assert.Equal("VPN 已連線", NetworkLogic.Describe(Wifi("Home"), Wifi("Home", NetState.Online, "WireGuard"), All)!.Text);
        Assert.Equal("VPN 已中斷", NetworkLogic.Describe(Wifi("Home", NetState.Online, "WireGuard"), Wifi("Home"), All)!.Text);
    }

    [Fact]
    public void Switched_off_alerts_are_silent()
    {
        var none = new NetworkOptions { ConnectionAlerts = false, SwitchAlerts = false, VpnAlerts = false };
        Assert.Null(NetworkLogic.Describe(Wifi("Home"), Offline, none));
        Assert.Null(NetworkLogic.Describe(Wifi("Home"), Wifi("Office"), none));
        Assert.Null(NetworkLogic.Describe(Wifi("Home"), Wifi("Home", NetState.Online, "vpn"), none));
    }

    [Theory]
    [InlineData("WireGuard Tunnel", "WireGuard Tunnel", false, true)]
    [InlineData("Tailscale", "Tailscale Tunnel", false, true)]
    [InlineData("乙太網路 2", "TAP-Windows Adapter V9", false, true)]
    [InlineData("公司 VPN", "WAN Miniport (IKEv2)", true, true)]
    [InlineData("Wi-Fi", "Intel(R) Wi-Fi 6 AX201 160MHz", false, false)]
    [InlineData("vEthernet (Default Switch)", "Hyper-V Virtual Ethernet Adapter", false, false)]
    public void Recognises_vpn_adapters(string name, string description, bool ppp, bool vpn) =>
        Assert.Equal(vpn, NetworkLogic.LooksLikeVpn(name, description, ppp));

    [Theory]
    [InlineData("乙太網路 3-Fortinet NDIS 6.0 LightWeight Filter-0000", true)]
    [InlineData("Wi-Fi-WFP Native MAC Layer LightWeight Filter-0000", true)]
    [InlineData("乙太網路-QoS Packet Scheduler-0000", true)]
    [InlineData("Fortinet SSL VPN", false)]
    [InlineData("Wi-Fi", false)]
    public void Skips_filter_driver_entries(string name, bool filter) => Assert.Equal(filter, NetworkLogic.IsFilterEntry(name));

}
