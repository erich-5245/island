using System.Runtime.InteropServices;

namespace Island.Modules.Mic;

/// <summary>
/// 預設錄音裝置(Core Audio)。同時開「預設裝置」(eConsole)和「預設通訊裝置」(eCommunications),
/// 兩個是同一支麥克風時只開一次。靜音狀態以預設裝置為準,切換時兩個一起設。
/// 音量 / 靜音變更通知和預設裝置變更通知都來自系統的背景執行緒,<see cref="Changed"/> 也是。
/// </summary>
internal sealed class MicEndpoints : IDisposable
{
    private readonly object _gate = new();
    private IMMDeviceEnumerator? _enumerator;
    private DeviceClient? _deviceClient;
    private readonly List<(IAudioEndpointVolume Volume, VolumeCallback Callback)> _open = [];
    private bool _disposed;

    /// <summary>靜音狀態或裝置變了(背景執行緒)。</summary>
    public event Action? Changed;

    /// <summary>預設錄音裝置的名稱(例如「麥克風 (Realtek Audio)」)。</summary>
    public string? DeviceName { get; private set; }

    /// <summary>開始;失敗回傳原因,成功回傳 null。</summary>
    public string? Start()
    {
        try
        {
            _enumerator = NewEnumerator();
            _deviceClient = new DeviceClient(this);
            _enumerator.RegisterEndpointNotificationCallback(_deviceClient);
            Open();
            return null;
        }
        catch (Exception ex)
        {
            Dispose();   // 已經拿到的放掉
            _disposed = false;
            return ex.Message;
        }
    }

    /// <summary>
    /// 把 COM 指標包成「只屬於這裡」的 .NET 物件,並放掉原本的參考。
    /// 系統會把同一個音訊物件交給 Island 裡的每個模組;用一般方式包裝時 .NET 會共用同一個包裝,
    /// 別的模組在其他執行緒建立的包裝在這裡轉型會失敗(InvalidCastException 0x80004002,0.3.4 音量條消失就是這樣)。
    /// </summary>
    private static object Unique(IntPtr p)
    {
        try { return Marshal.GetUniqueObjectForIUnknown(p); }
        finally { Marshal.Release(p); }
    }

    private static IMMDeviceEnumerator NewEnumerator()
    {
        var clsid = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
        var iid = typeof(IMMDeviceEnumerator).GUID;
        Marshal.ThrowExceptionForHR(CoCreateInstance(ref clsid, IntPtr.Zero, 1 /* CLSCTX_INPROC_SERVER */, ref iid, out var p));
        return (IMMDeviceEnumerator)Unique(p);
    }

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, int clsCtx, ref Guid iid, out IntPtr obj);

    /// <summary>是否靜音;沒有錄音裝置時 null。</summary>
    public bool? Muted
    {
        get
        {
            lock (_gate)
            {
                if (_open.Count == 0) return null;
                return _open[0].Volume.GetMute(out var m) == 0 ? m : null;
            }
        }
    }

    public void SetMute(bool mute)
    {
        lock (_gate)
        {
            var ctx = Guid.Empty;
            foreach (var (volume, _) in _open)
            {
                try { volume.SetMute(mute, ref ctx); } catch { }
            }
        }
    }

    private void Open()
    {
        lock (_gate)
        {
            if (_disposed || _enumerator is null) return;
            Close();
            var seen = new HashSet<string>();
            foreach (var role in new[] { 0 /* eConsole */, 2 /* eCommunications */ })
            {
                try
                {
                    if (_enumerator.GetDefaultAudioEndpoint(1 /* eCapture */, role, out var devicePtr) != 0) continue;
                    var device = (IMMDevice)Unique(devicePtr);
                    try
                    {
                        if (device.GetId(out var idPtr) == 0)
                        {
                            var id = Marshal.PtrToStringUni(idPtr) ?? "";
                            Marshal.FreeCoTaskMem(idPtr);
                            if (!seen.Add(id)) continue;
                        }
                        if (role == 0) DeviceName = ReadName(device);
                        var iid = typeof(IAudioEndpointVolume).GUID;
                        if (device.Activate(ref iid, 0x17, IntPtr.Zero, out var obj) != 0) continue;
                        var volume = (IAudioEndpointVolume)Unique(obj);
                        var callback = new VolumeCallback(this);
                        volume.RegisterControlChangeNotify(callback);
                        _open.Add((volume, callback));
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(device);
                    }
                }
                catch { }
            }
            if (_open.Count == 0) DeviceName = null;
        }
    }

    private static string? ReadName(IMMDevice device)
    {
        try
        {
            if (device.OpenPropertyStore(0 /* STGM_READ */, out var store) != 0) return null;
            try
            {
                var key = new PropertyKey { FormatId = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), PropertyId = 14 };   // PKEY_Device_FriendlyName
                if (store.GetValue(ref key, out var value) != 0) return null;
                try { return value.Type == 31 /* VT_LPWSTR */ ? Marshal.PtrToStringUni(value.Pointer) : null; }
                finally { PropVariantClear(ref value); }
            }
            finally { Marshal.ReleaseComObject(store); }
        }
        catch { return null; }
    }

    private void Close()
    {
        foreach (var (volume, callback) in _open)
        {
            try { volume.UnregisterControlChangeNotify(callback); } catch { }
            try { Marshal.ReleaseComObject(volume); } catch { }
        }
        _open.Clear();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            Close();
            if (_enumerator is not null)
            {
                try { if (_deviceClient is not null) _enumerator.UnregisterEndpointNotificationCallback(_deviceClient); } catch { }
                Marshal.ReleaseComObject(_enumerator);
                _enumerator = null;
            }
        }
    }

    private sealed class VolumeCallback(MicEndpoints owner) : IAudioEndpointVolumeCallback
    {
        public int OnNotify(IntPtr data)
        {
            try { owner.Changed?.Invoke(); } catch { }
            return 0;
        }
    }

    private sealed class DeviceClient(MicEndpoints owner) : IMMNotificationClient
    {
        public int OnDefaultDeviceChanged(int flow, int role, string? deviceId)
        {
            if (flow != 1) return 0;   // 只管錄音裝置
            // 不要在系統的通知執行緒裡做 COM 呼叫,丟到執行緒池
            ThreadPool.QueueUserWorkItem(_ => { owner.Open(); owner.Changed?.Invoke(); });
            return 0;
        }
        public int OnDeviceStateChanged(string? deviceId, int newState) => 0;
        public int OnDeviceAdded(string? deviceId) => 0;
        public int OnDeviceRemoved(string? deviceId) => 0;
        public int OnPropertyValueChanged(string? deviceId, PropertyKey key) => 0;
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Type;
        public ushort Reserved1, Reserved2, Reserved3;
        public IntPtr Pointer;
        public IntPtr Extra;
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IntPtr endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IMMNotificationClient client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IMMNotificationClient client);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, out IntPtr anInterface);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
        [PreserveSig] int GetId(out IntPtr id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IAudioEndpointVolumeCallback notify);
        [PreserveSig] int UnregisterControlChangeNotify(IAudioEndpointVolumeCallback notify);
        [PreserveSig] int GetChannelCount(out uint count);
        [PreserveSig] int SetMasterVolumeLevel(float levelDb, ref Guid eventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid eventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float levelDb);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float levelDb, ref Guid eventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid eventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float levelDb);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }
}

[StructLayout(LayoutKind.Sequential)]
public struct PropertyKey
{
    public Guid FormatId;
    public int PropertyId;
}

/// <summary>音量 / 靜音變更通知。必須是 public:COM 只能對公開介面做 QueryInterface。</summary>
[ComImport, Guid("657804FA-D6AD-4496-8A60-352752AF4F89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioEndpointVolumeCallback
{
    [PreserveSig] int OnNotify(IntPtr notifyData);
}

/// <summary>音訊裝置變更通知。必須是 public。</summary>
[ComImport, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMMNotificationClient
{
    [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string? deviceId, int newState);
    [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string? deviceId);
    [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string? deviceId);
    [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string? deviceId);
    [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string? deviceId, PropertyKey key);
}
