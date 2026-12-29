using Microsoft.Win32;

namespace CommandCenter.Core;

/// <summary>Start with Windows via HKCU\...\Run. No admin rights needed.</summary>
public static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "CommandCenter";
    public const string TrayArgument = "--tray";

    public static void Apply(bool enabled)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true)
                        ?? Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled)
            key.SetValue(ValueName, $"\"{Environment.ProcessPath}\" {TrayArgument}");
        else if (key.GetValue(ValueName) != null)
            key.DeleteValue(ValueName);
    }
}
