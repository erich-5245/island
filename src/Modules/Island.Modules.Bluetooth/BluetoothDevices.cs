using Windows.Devices.Enumeration;

namespace Island.Modules.Bluetooth;

/// <summary>一個配對過的藍牙裝置。</summary>
public sealed class BtDevice
{
    public required string Id { get; init; }
    public string Name { get; set; } = "";
    public bool Connected { get; set; }
    public bool Classic { get; init; }
    public int? Major { get; set; }
    public Guid? Container { get; set; }
    public int? Battery { get; set; }
}

/// <summary>
/// 看著配對過的藍牙裝置(傳統藍牙 + 低功耗藍牙)的「已連線」屬性。
/// 系統的 DeviceWatcher 只在有變化時通知,不輪詢;事件來自背景執行緒。
/// </summary>
internal sealed class BluetoothDevices : IDisposable
{
    public const string ClassicProtocol = "{e0cbf06c-cd8b-4647-bb8a-263b43f0f974}";
    public const string LeProtocol = "{bb7bb05e-5972-42b5-94fc-76eaa7084d49}";
    private const string IsConnected = "System.Devices.Aep.IsConnected";
    private const string CodMajor = "System.Devices.Aep.Bluetooth.Cod.Major";
    private const string ContainerId = "System.Devices.Aep.ContainerId";
    private const string ProtocolId = "System.Devices.Aep.ProtocolId";
    /// <summary>藍牙耳機回報的電量(%),放在同一個實體裝置底下的 PnP 裝置上。</summary>
    private const string BatteryKey = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";

    private readonly object _gate = new();
    private readonly Dictionary<string, BtDevice> _devices = [];
    private DeviceWatcher? _watcher;

    /// <summary>裝置連上 / 斷開(背景執行緒)。第一次列出裝置時的狀態不算。</summary>
    public event Action<BtDevice, bool>? ConnectionChanged;
    /// <summary>第一次列舉完成(背景執行緒;系統可能要二、三十秒)。</summary>
    public event Action? Ready;
    public bool IsReady { get; private set; }
    /// <summary>系統停止了監看(例如被中止),參數是狀態(背景執行緒)。</summary>
    public event Action<string>? Stopped;
    public string Status => _watcher?.Status.ToString() ?? "none";

    public string? Start()
    {
        try
        {
            var aqs = $"(System.Devices.Aep.ProtocolId:=\"{ClassicProtocol}\" OR System.Devices.Aep.ProtocolId:=\"{LeProtocol}\") AND System.Devices.Aep.IsPaired:=System.StructuredQueryType.Boolean#True";
            _watcher = DeviceInformation.CreateWatcher(aqs, [IsConnected, CodMajor, ContainerId, ProtocolId], DeviceInformationKind.AssociationEndpoint);
            _watcher.Added += (_, info) => Upsert(info.Id, info.Name, info.Properties, added: true);
            _watcher.Updated += (_, u) => Upsert(u.Id, null, u.Properties, added: false);
            _watcher.Removed += (_, u) => { lock (_gate) _devices.Remove(u.Id); };
            _watcher.EnumerationCompleted += (_, _) => { IsReady = true; Ready?.Invoke(); };
            _watcher.Stopped += (w, _) => Stopped?.Invoke(w.Status.ToString());
            _watcher.Start();
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    public List<BtDevice> Snapshot()
    {
        lock (_gate) return [.. _devices.Values];
    }

    private void Upsert(string id, string? name, IReadOnlyDictionary<string, object> props, bool added)
    {
        BtDevice? changed = null;
        bool nowConnected = false;
        lock (_gate)
        {
            if (!_devices.TryGetValue(id, out var d))
            {
                if (!added) return;
                bool classic = props.TryGetValue(ProtocolId, out var p) && p is Guid g ? g == Guid.Parse(ClassicProtocol) : true;
                d = new BtDevice { Id = id, Classic = classic };
                _devices[id] = d;
            }
            if (!string.IsNullOrEmpty(name)) d.Name = name;
            if (props.TryGetValue(CodMajor, out var major) && major is not null) d.Major = Convert.ToInt32(major);
            if (props.TryGetValue(ContainerId, out var c) && c is Guid cg) d.Container = cg;
            if (props.TryGetValue(IsConnected, out var v) && v is bool connected && connected != d.Connected)
            {
                d.Connected = connected;
                if (!connected) d.Battery = null;
                // 第一次出現(Added)的狀態只是起點;之後的 Updated 才是真的連上 / 斷開
                if (!added) { changed = d; nowConnected = connected; }
            }
        }
        if (changed is not null) ConnectionChanged?.Invoke(changed, nowConnected);
    }

    /// <summary>讀電量(%);裝置不回報時 null。</summary>
    public static async Task<int?> ReadBatteryAsync(Guid container)
    {
        try
        {
            var aqs = $"System.Devices.ContainerId:=\"{{{container}}}\"";
            var list = await DeviceInformation.FindAllAsync(aqs, [BatteryKey], DeviceInformationKind.Device);
            int? best = null;
            foreach (var dev in list)
                if (dev.Properties.TryGetValue(BatteryKey, out var v) && BluetoothLogic.Battery(v) is { } b)
                    best = Math.Max(best ?? 0, b);
            return best;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        try
        {
            if (_watcher is { Status: DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted }) _watcher.Stop();
        }
        catch { }
        _watcher = null;
    }
}

public static class BluetoothLogic
{
    /// <summary>藍牙裝置類別的「主要類別」4 = 音訊 / 視訊(耳機、喇叭)。</summary>
    public const int AudioMajor = 4;

    /// <summary>要不要管這個裝置:預設只管耳機 / 喇叭,打開「所有裝置」就全部。</summary>
    public static bool Interesting(BtDevice d, bool all) => all || (d.Classic && d.Major == AudioMajor);

    /// <summary>電量屬性的值(byte / int)→ 0~100,其他 null。</summary>
    public static int? Battery(object? value)
    {
        int? n = value switch
        {
            byte b => b,
            sbyte sb => sb,
            int i => i,
            uint ui => (int)ui,
            short s => s,
            ushort us => us,
            _ => null,
        };
        return n is >= 0 and <= 100 ? n : null;
    }

    /// <summary>「WH-1000XM4 已連線 · 80%」</summary>
    public static string Describe(string name, bool connected, int? battery)
    {
        var n = string.IsNullOrWhiteSpace(name) ? "藍牙裝置" : name.Trim();
        if (!connected) return $"{n} 已中斷連線";
        return battery is { } b ? $"{n} 已連線 · {b}%" : $"{n} 已連線";
    }

    /// <summary>剛跨過低電量門檻(上一次還高於門檻)。</summary>
    public static bool CrossedLow(int? before, int? now, int threshold) => now is { } n && n <= threshold && (before is null || before > threshold);
}
