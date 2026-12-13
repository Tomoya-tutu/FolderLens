using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace FolderHintOverlay;

public sealed record HotkeyStatusReport(
    bool ToggleOk,
    bool RefreshOk,
    bool DashboardOk,
    string Summary);

public sealed class GlobalHotkeyManager : IDisposable
{
    public const int IdToggleOverlay = 9001;
    public const int IdForceRefresh = 9002;
    public const int IdOpenDashboard = 9003;

    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_WIN = 0x0008;
    private const uint MOD_NOREPEAT = 0x4000;

    private IntPtr _hwnd;
    private HwndSource? _source;
    private readonly List<int> _registeredIds = [];

    public event Action? ToggleOverlayPressed;
    public event Action? ForceRefreshPressed;
    public event Action? OpenDashboardPressed;

    public HotkeyStatusReport LastReport { get; private set; } = new(false, false, false, "未初始化");

    public void Attach(IntPtr windowHwnd)
    {
        if (_hwnd != IntPtr.Zero) return;
        _hwnd = windowHwnd;
        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);
    }

    public HotkeyStatusReport ApplySettings(AppSettings settings)
    {
        UnregisterAll();

        if (_hwnd == IntPtr.Zero)
        {
            LastReport = new(false, false, false, "窗口尚未就绪");
            return LastReport;
        }

        if (!settings.HotkeysEnabled)
        {
            LastReport = new(true, true, true, "全局快捷键已关闭");
            return LastReport;
        }

        bool ok1 = TryRegisterOne(IdToggleOverlay, settings.HotkeyToggleOverlay);
        bool ok2 = TryRegisterOne(IdForceRefresh, settings.HotkeyForceRefresh);
        bool ok3 = TryRegisterOne(IdOpenDashboard, settings.HotkeyOpenDashboard);

        var failed = new List<string>();
        if (!ok1 && !string.IsNullOrWhiteSpace(settings.HotkeyToggleOverlay)) failed.Add($"开关({settings.HotkeyToggleOverlay})");
        if (!ok2 && !string.IsNullOrWhiteSpace(settings.HotkeyForceRefresh)) failed.Add($"刷新({settings.HotkeyForceRefresh})");
        if (!ok3 && !string.IsNullOrWhiteSpace(settings.HotkeyOpenDashboard)) failed.Add($"面板({settings.HotkeyOpenDashboard})");

        string msg = failed.Count == 0
            ? "✓ 全部快捷键注册成功，全局实时生效"
            : $"⚠ 以下快捷键注册失败（可能被其他软件占用）：{string.Join("、", failed)}";

        LastReport = new(ok1, ok2, ok3, msg);
        return LastReport;
    }

    private bool TryRegisterOne(int id, string? shortcut)
    {
        if (string.IsNullOrWhiteSpace(shortcut))
            return true; // Intentionally unbound

        if (!TryParseShortcut(shortcut, out uint mods, out uint vk))
            return false;

        if (RegisterHotKey(_hwnd, id, mods | MOD_NOREPEAT, vk))
        {
            _registeredIds.Add(id);
            return true;
        }
        return false;
    }

    public void UnregisterAll()
    {
        if (_hwnd == IntPtr.Zero) return;
        foreach (int id in _registeredIds)
            UnregisterHotKey(_hwnd, id);
        _registeredIds.Clear();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == IdToggleOverlay)
            {
                ToggleOverlayPressed?.Invoke();
                handled = true;
            }
            else if (id == IdForceRefresh)
            {
                ForceRefreshPressed?.Invoke();
                handled = true;
            }
            else if (id == IdOpenDashboard)
            {
                OpenDashboardPressed?.Invoke();
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    public static bool TryParseShortcut(string text, out uint modifiers, out uint virtualKey)
    {
        modifiers = 0;
        virtualKey = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return false;

        Key mainKey = Key.None;
        foreach (var raw in parts)
        {
            string p = raw.Trim();
            if (p.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) || p.Equals("Control", StringComparison.OrdinalIgnoreCase))
                modifiers |= MOD_CONTROL;
            else if (p.Equals("Alt", StringComparison.OrdinalIgnoreCase))
                modifiers |= MOD_ALT;
            else if (p.Equals("Shift", StringComparison.OrdinalIgnoreCase))
                modifiers |= MOD_SHIFT;
            else if (p.Equals("Win", StringComparison.OrdinalIgnoreCase))
                modifiers |= MOD_WIN;
            else
            {
                mainKey = ParseKeyToken(p);
            }
        }

        if (mainKey == Key.None) return false;
        virtualKey = (uint)KeyInterop.VirtualKeyFromKey(mainKey);
        return virtualKey != 0;
    }

    public static string FormatShortcut(ModifierKeys mods, Key key)
    {
        if (key == Key.System) return "";
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.None)
            return "";

        var parts = new List<string>();
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (mods.HasFlag(ModifierKeys.Windows)) parts.Add("Win");

        // Require at least one modifier unless it's a Function key (F1-F12)
        bool isFunctionKey = key is >= Key.F1 and <= Key.F12;
        if (parts.Count == 0 && !isFunctionKey)
            return "";

        parts.Add(FormatKeyToken(key));
        return string.Join("+", parts);
    }

    private static Key ParseKeyToken(string token)
    {
        if (token.Length == 1 && token[0] >= '0' && token[0] <= '9')
            return (Key)((int)Key.D0 + (token[0] - '0'));
        if (token == "`" || token == "~") return Key.Oem3;
        if (token.Equals("Space", StringComparison.OrdinalIgnoreCase)) return Key.Space;
        if (Enum.TryParse<Key>(token, true, out var k)) return k;
        return Key.None;
    }

    private static string FormatKeyToken(Key key)
    {
        if (key is >= Key.D0 and <= Key.D9)
            return ((char)('0' + (key - Key.D0))).ToString();
        if (key == Key.Oem3) return "`";
        return key.ToString();
    }

    public void Dispose()
    {
        UnregisterAll();
        _source?.RemoveHook(WndProc);
        _source = null;
        _hwnd = IntPtr.Zero;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
