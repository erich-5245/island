using System.Runtime.InteropServices;

namespace Island.Modules.Osd;

/// <summary>
/// 監看系統主音量(預設播放裝置)。完全事件驅動:
/// IAudioEndpointVolume 的變更通知(按音量鍵、在任何地方調音量、靜音)+
/// IMMNotificationClient 的「預設裝置改變」(插拔耳機)時重新掛到新的裝置。
/// 通知來自系統的背景執行緒。
/// </summary>
internal sealed class AudioWatcher : IDisposable
{
    /// <summary>
    /// 把 COM 指標包成「只屬於這裡」的 .NET 物件,並放掉原本的參考。
    /// 系統會把同一個音訊裝置 / 音量物件交給 Island 裡的每個模組;用一般方式包裝時 .NET 會共用同一個包裝,
    /// 別的模組在其他執行緒建立的包裝在這裡轉型會失敗(InvalidCastException 0x80004002)。
    /// </summary>
    private static object Unique(IntPtr p)
    {
        try { return Marshal.GetUniqueObjectForIUnknown(p); }
        finally { Marshal.Release(p); }
    }

    /// <summary>建立自己專用的 MMDeviceEnumerator(系統在同一個程式裡只給一個,別的模組可能已經在其他執行緒包裝過)。</summary>
    private static IMMDeviceEnumerator NewEnumerator()
    {
        var clsid = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
        var iid = typeof(IMMDeviceEnumerator).GUID;
        Marshal.ThrowExceptionForHR(CoCreateInstance(ref clsid, IntPtr.Zero, 1 /* CLSCTX_INPROC_SERVER */, ref iid, out var p));
        return (IMMDeviceEnumerator)Unique(p);
    }

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, int clsCtx, ref Guid iid, out IntPtr obj);

    private readonly object _gate = new();
    private IMMDeviceEnumerator? _enumerator;
    private DeviceClient? _deviceClient;
    private IAudioEndpointVolume? _endpoint;
    private VolumeCallback? _callback;
    private bool _disposed;

    /// <summary>音量 0~1、是否靜音。</summary>
    public event Action<float, bool>? Changed;

    public bool Start()
    {
        try
        {
            _enumerator = NewEnumerator();
            _deviceClient = new DeviceClient(this);
            _enumerator.RegisterEndpointNotificationCallback(_deviceClient);
            OpenDefault();
            return true;
        }
        catch
        {
            // 註冊失敗:把已經拿到的放掉
            if (_enumerator is not null) { try { Marshal.ReleaseComObject(_enumerator); } catch { } _enumerator = null; }
            _deviceClient = null;
            return false;
        }
    }

    private void OpenDefault()
    {
        lock (_gate)
        {
            if (_disposed || _enumerator is null) return;
            CloseEndpoint();
            try
            {
                if (_enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 1 /* eMultimedia */, out var devicePtr) != 0) return;
                var device = (IMMDevice)Unique(devicePtr);
                try
                {
                    var iid = typeof(IAudioEndpointVolume).GUID;
                    if (device.Activate(ref iid, 0x17, IntPtr.Zero, out var obj) == 0)
                    {
                        _endpoint = (IAudioEndpointVolume)Unique(obj);
                        _callback = new VolumeCallback(this);
                        _endpoint.RegisterControlChangeNotify(_callback);
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(device);   // 插拔耳機時可能失敗,也要放掉
                }
            }
            catch
            {
                CloseEndpoint();
            }
        }
    }

    private void CloseEndpoint()
    {
        var endpoint = _endpoint;
        if (endpoint is null) return;
        _endpoint = null;
        try { if (_callback is not null) endpoint.UnregisterControlChangeNotify(_callback); } catch { }
        try { Marshal.ReleaseComObject(endpoint); } catch { }
        _callback = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            CloseEndpoint();
            if (_enumerator is not null)
            {
                try { if (_deviceClient is not null) _enumerator.UnregisterEndpointNotificationCallback(_deviceClient); } catch { }
                Marshal.ReleaseComObject(_enumerator);
                _enumerator = null;
            }
        }
    }

    private sealed class VolumeCallback(AudioWatcher owner) : IAudioEndpointVolumeCallback
    {
        public int OnNotify(IntPtr data)
        {
            try
            {
                // AUDIO_VOLUME_NOTIFICATION_DATA:GUID guidEventContext; BOOL bMuted; float fMasterVolume; ...
                bool muted = Marshal.ReadInt32(data, 16) != 0;
                float level = BitConverter.Int32BitsToSingle(Marshal.ReadInt32(data, 20));
                owner.Changed?.Invoke(level, muted);
            }
            catch { }
            return 0;
        }
    }

    private sealed class DeviceClient(AudioWatcher owner) : IMMNotificationClient
    {
        public int OnDefaultDeviceChanged(int flow, int role, string? deviceId)
        {
            // 不要在系統的通知執行緒裡做 COM 呼叫,丟到執行緒池
            if (flow == 0 && role == 1) ThreadPool.QueueUserWorkItem(_ => owner.OpenDefault());
            return 0;
        }
        public int OnDeviceStateChanged(string? deviceId, int newState) => 0;
        public int OnDeviceAdded(string? deviceId) => 0;
        public int OnDeviceRemoved(string? deviceId) => 0;
        public int OnPropertyValueChanged(string? deviceId, PropertyKey key) => 0;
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
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams,
            out IntPtr anInterface);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IAudioEndpointVolumeCallback notify);
        [PreserveSig] int UnregisterControlChangeNotify(IAudioEndpointVolumeCallback notify);
    }
}

[StructLayout(LayoutKind.Sequential)]
public struct PropertyKey
{
    public Guid FormatId;
    public int PropertyId;
}

/// <summary>音量變更通知。必須是 public:COM 只能對公開介面做 QueryInterface。</summary>
[ComImport, Guid("657804FA-D6AD-4496-8A60-352752AF4F89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioEndpointVolumeCallback
{
    [PreserveSig] int OnNotify(IntPtr notifyData);
}

/// <summary>音訊裝置變更通知(預設裝置切換)。必須是 public。</summary>
[ComImport, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMMNotificationClient
{
    [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string? deviceId, int newState);
    [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string? deviceId);
    [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string? deviceId);
    [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string? deviceId);
    [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string? deviceId, PropertyKey key);
}
