using System.Globalization;
using Microsoft.Win32;

namespace QuotaBar;

/// <summary>App preferences in HKCU\Software\QuotaBar. (Not a folder in %LOCALAPPDATA%: Windows
/// paths ignore case, so "QuotaBar" there would be the CLI's state folder, which
/// <c>quotabar purge</c> deletes.)</summary>
public sealed class Settings
{
    private const string KeyPath = @"Software\QuotaBar";

    public event Action? Changed;

    public bool WidgetEnabled
    {
        get => ReadString("DesktopWidget") == "1";
        set { Write("DesktopWidget", value ? "1" : "0"); }
    }

    public bool WidgetDetailed
    {
        get => ReadString("WidgetLayout") == "detailed";
        set { Write("WidgetLayout", value ? "detailed" : "compact"); }
    }

    /// <summary>Saved top-left corner of the desktop widget in device-independent pixels.</summary>
    public (double Left, double Top)? WidgetPosition
    {
        get
        {
            if (double.TryParse(ReadString("WidgetLeft"), NumberStyles.Float, CultureInfo.InvariantCulture, out var l)
                && double.TryParse(ReadString("WidgetTop"), NumberStyles.Float, CultureInfo.InvariantCulture, out var t))
                return (l, t);
            return null;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
            if (value is { } p)
            {
                key.SetValue("WidgetLeft", p.Left.ToString("R", CultureInfo.InvariantCulture));
                key.SetValue("WidgetTop", p.Top.ToString("R", CultureInfo.InvariantCulture));
            }
            else
            {
                key.DeleteValue("WidgetLeft", false);
                key.DeleteValue("WidgetTop", false);
            }
        }
    }

    private static string? ReadString(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
        return key?.GetValue(name) as string;
    }

    private void Write(string name, string value)
    {
        if (ReadString(name) == value) return;
        using (var key = Registry.CurrentUser.CreateSubKey(KeyPath))
            key.SetValue(name, value);
        Changed?.Invoke();
    }
}

/// <summary>"Start with Windows": a value under HKCU\...\Run, the per-user startup list that
/// Task Manager's Startup apps page also shows and can turn off.</summary>
public static class StartWithWindows
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "QuotaBar";

    private static string Command => $"\"{Environment.ProcessPath}\"";

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string s && s.Length > 0;
        }
    }

    public static void Set(bool on)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) key.SetValue(ValueName, Command);
        else key.DeleteValue(ValueName, false);
    }

    /// <summary>Point an existing entry at this copy of the app (after a reinstall elsewhere).</summary>
    public static void RefreshPath()
    {
        if (IsEnabled) Set(true);
    }
}
