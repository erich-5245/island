using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace Island.Core;

/// <summary>
/// 模組用的全域快捷鍵(RegisterHotKey,不用鍵盤掛勾、不耗資源)。
/// 字串格式:「Ctrl+Alt+M」、「Win+Shift+K」;空字串 = 停用。至少要一個修飾鍵。
/// 要在 UI 執行緒建立;按下時在 UI 執行緒呼叫 pressed。
/// </summary>
/// <example>
/// <code>
/// _hotkey = new IslandHotkey(ToggleMute);
/// if (!_hotkey.Set("Ctrl+Alt+M")) Host.Log("快捷鍵被其他程式佔用");
/// </code>
/// </example>
public sealed class IslandHotkey : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const int Id = 1;
    private const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_WIN = 0x8, MOD_NOREPEAT = 0x4000;

    private readonly Action _pressed;
    private HwndSource? _window;

    public IslandHotkey(Action pressed) => _pressed = pressed;

    /// <summary>目前註冊成功的組合(沒有 = null)。</summary>
    public string? Current { get; private set; }

    /// <summary>換成 text;空字串 / null = 停用(回傳 true)。字串無效或被其他程式佔用回傳 false(原本的組合也會取消)。</summary>
    public bool Set(string? text)
    {
        EnsureWindow();
        UnregisterHotKey(_window!.Handle, Id);
        Current = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (!TryParse(text, out var mods, out var vk)) return false;
        if (!RegisterHotKey(_window.Handle, Id, mods | MOD_NOREPEAT, vk)) return false;
        Current = text;
        return true;
    }

    private void EnsureWindow()
    {
        if (_window is not null) return;
        // 只收訊息的隱形視窗(HWND_MESSAGE)
        var p = new HwndSourceParameters("Island.Hotkey") { ParentWindow = new IntPtr(-3), Width = 0, Height = 0, WindowStyle = 0 };
        _window = new HwndSource(p);
        _window.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (msg == WM_HOTKEY && wParam.ToInt32() == Id)
            {
                handled = true;
                try { _pressed(); } catch { }
            }
            return IntPtr.Zero;
        });
    }

    public void Dispose()
    {
        if (_window is null) return;
        UnregisterHotKey(_window.Handle, Id);
        _window.Dispose();
        _window = null;
    }

    /// <summary>解析「Ctrl+Alt+M」。</summary>
    public static bool TryParse(string? text, out uint modifiers, out uint vk)
    {
        modifiers = 0;
        vk = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        Key? key = null;
        foreach (var raw in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl": case "control": modifiers |= MOD_CONTROL; break;
                case "alt": modifiers |= MOD_ALT; break;
                case "shift": modifiers |= MOD_SHIFT; break;
                case "win": case "windows": modifiers |= MOD_WIN; break;
                default:
                    if (Enum.TryParse<Key>(raw, ignoreCase: true, out var k)) key = k;
                    else return false;
                    break;
            }
        }
        if (key is null || modifiers == 0) return false;   // 至少要一個修飾鍵,避免搶走一般按鍵
        vk = (uint)KeyInterop.VirtualKeyFromKey(key.Value);
        return vk != 0;
    }

    /// <summary>把按下的組合轉成字串(錄製快捷鍵用);只有修飾鍵時回傳 null。</summary>
    public static string? Format(ModifierKeys modifiers, Key key)
    {
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift
            or Key.LWin or Key.RWin or Key.System or Key.None) return null;
        var parts = new List<string>();
        if (modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        if (parts.Count == 0) return null;
        parts.Add(key.ToString());
        return string.Join("+", parts);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
