using Microsoft.Win32;

namespace GameShelf.App.Services;

/// <summary>
/// Manages per-user Windows auto-start via HKCU\Software\Microsoft\Windows\CurrentVersion\Run.
/// Never requires administrator elevation.
/// </summary>
public static class StartupRegistryHelper
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "GameShelf";

    public static bool IsStartWithWindowsEnabled()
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

    public static bool SetStartWithWindows(bool enabled, string? overrideExecutablePath = null)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null) return false;

            if (enabled)
            {
                var exePath = overrideExecutablePath ?? Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath)) return false;

                key.SetValue(ValueName, $"\"{exePath}\" --minimized", RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }
}
