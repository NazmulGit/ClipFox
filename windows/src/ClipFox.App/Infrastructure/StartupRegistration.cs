using Microsoft.Win32;

namespace ClipFox.App.Infrastructure;

/// <summary>Start with Windows via HKCU\Software\Microsoft\Windows\CurrentVersion\Run "ClipFox".</summary>
internal static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "ClipFox";

    public static string Command => $"\"{Paths.ExePath}\" --background";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
            return key?.GetValue(ValueName) is string s && s.Length > 0;
        }
        catch { return false; }
    }

    public static bool Set(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            if (key is null) return false;
            if (enabled) key.SetValue(ValueName, Command, RegistryValueKind.String);
            else if (key.GetValue(ValueName) is not null) key.DeleteValue(ValueName, throwOnMissingValue: false);
            Log.Info($"Start with Windows {(enabled ? "enabled" : "disabled")}");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Could not update the Run key", ex);
            return false;
        }
    }

    /// <summary>
    /// Keeps an existing entry pointing at the current exe (after an update moved it). Never re-creates an entry the
    /// user removed: the setting is only applied at first run and when toggled in Settings.
    /// </summary>
    public static void RefreshPathIfPresent()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key?.GetValue(ValueName) is string s && s.Length > 0 && !string.Equals(s, Command, StringComparison.OrdinalIgnoreCase))
                key.SetValue(ValueName, Command, RegistryValueKind.String);
        }
        catch { }
    }
}
