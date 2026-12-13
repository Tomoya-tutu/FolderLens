using Microsoft.Win32;

namespace FolderHintOverlay;

public static class StartupManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "FolderLens";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var val = key?.GetValue(ValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static (bool Success, string Message) SetEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);

            if (key == null)
                return (false, "无法访问当前用户启动项注册表。");

            if (enabled)
            {
                string? exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath))
                    return (false, "无法获取当前可执行文件路径。");

                key.SetValue(ValueName, $"\"{exePath}\" --minimized", RegistryValueKind.String);
                return (true, "已开启开机自启（开机后静默最小化到托盘运行）。");
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                return (true, "已关闭开机自启。");
            }
        }
        catch (Exception ex)
        {
            return (false, $"设置开机自启失败：{ex.Message}");
        }
    }

    /// <summary>
    /// If auto-start is already enabled and the user moved the portable exe to a new location,
    /// silently refresh the registered path so startup never breaks.
    /// </summary>
    public static void RefreshPathIfEnabled()
    {
        if (IsEnabled())
            SetEnabled(true);
    }
}
