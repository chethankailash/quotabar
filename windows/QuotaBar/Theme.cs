using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace QuotaBar;

/// <summary>Colors, fonts and logos shared by the popup and the desktop widget.</summary>
public static class Theme
{
    private const string Personalize = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    public static readonly FontFamily Font = new("Segoe UI Variable Text, Segoe UI");
    public static readonly FontFamily DisplayFont = new("Segoe UI Variable Display, Segoe UI");
    public static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    private static bool ReadLight(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(Personalize);
        return key?.GetValue(name) is not int v || v != 0;
    }

    /// <summary>Apps use the dark theme (Settings > Personalization > Colors).</summary>
    public static bool AppsDark => !ReadLight("AppsUseLightTheme");

    /// <summary>The taskbar (and so the tray) uses the dark theme.</summary>
    public static bool TaskbarDark => !ReadLight("SystemUsesLightTheme");

    public static Color Hex(string hex, double opacity = 1)
    {
        var n = Convert.ToUInt32(hex.TrimStart('#'), 16);
        return Color.FromArgb((byte)Math.Round(255 * Math.Clamp(opacity, 0, 1)),
            (byte)(n >> 16 & 255), (byte)(n >> 8 & 255), (byte)(n & 255));
    }

    public static SolidColorBrush Solid(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public static SolidColorBrush Solid(string hex, double opacity = 1) => Solid(Hex(hex, opacity));

    public static LinearGradientBrush Gradient((string, string) colors, double angle = 0)
    {
        var b = new LinearGradientBrush(Hex(colors.Item1), Hex(colors.Item2), angle);
        b.Freeze();
        return b;
    }

    /// <summary>Text and surface colors for one appearance.</summary>
    public sealed record Palette(bool Dark)
    {
        public Brush Text => Solid(Dark ? Colors.White : Hex("#1B1B1B"));
        public Brush Secondary => Solid(Dark ? Color.FromArgb(0xA6, 255, 255, 255) : Hex("#1B1B1B", 0.62));
        public Brush Surface => Solid(Dark ? Hex("#2B2B2B") : Hex("#F9F9F9"));
        public Brush Stroke => Solid(Dark ? Color.FromArgb(0x24, 255, 255, 255) : Color.FromArgb(0x1F, 0, 0, 0));
        public Brush Track => Solid(Dark ? Color.FromArgb(0x1F, 255, 255, 255) : Color.FromArgb(0x1F, 0, 0, 0));
        public Brush Chip => Solid(Dark ? Color.FromArgb(0x1F, 255, 255, 255) : Color.FromArgb(0x1A, 0, 0, 0));
        public Color Live => Dark ? Hex("#6CCB5F") : Hex("#0F7B0F");
        public Color Bad => Dark ? Hex("#FF99A4") : Hex("#C42B1C");
        public Color Idle => Dark ? Color.FromArgb(0xA6, 255, 255, 255) : Hex("#1B1B1B", 0.62);
    }

    private static readonly Dictionary<string, ImageSource?> Logos = [];

    /// <summary>Provider logo bundled into the app (shared with the macOS app's Resources).</summary>
    public static ImageSource? Logo(string name)
    {
        if (Logos.TryGetValue(name, out var cached)) return cached;
        ImageSource? img = null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri($"pack://application:,,,/Assets/{name}.png", UriKind.Absolute);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();
            img = bmp;
        }
        catch (Exception e) when (e is IOException or UriFormatException or NotSupportedException)
        {
            // Fall back to the provider's initial.
        }
        Logos[name] = img;
        return img;
    }
}
