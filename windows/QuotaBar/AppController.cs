using System.Windows;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace QuotaBar;

/// <summary>Owns the model, the tray icon, the popup and the desktop widget.</summary>
public sealed class AppController : IDisposable
{
    private readonly Application app;
    private readonly Model model = new();
    private readonly Settings settings = new();
    private readonly PopupWindow popup;
    private readonly TrayIcon tray;
    private readonly DesktopWidgetController widget;
    private readonly Forms.ToolStripMenuItem widgetItem;
    private readonly Forms.ToolStripMenuItem detailedItem;
    private readonly Forms.ToolStripMenuItem startupItem;

    public AppController(Application app)
    {
        this.app = app;
        popup = new PopupWindow(model, settings, Quit);

        var menu = new Forms.ContextMenuStrip();
        var open = new Forms.ToolStripMenuItem("Open QuotaBar", null, (_, _) => popup.Toggle());
        open.Font = new System.Drawing.Font(open.Font, System.Drawing.FontStyle.Bold);
        widgetItem = new Forms.ToolStripMenuItem("Show on desktop", null,
            (_, _) => settings.WidgetEnabled = !settings.WidgetEnabled);
        detailedItem = new Forms.ToolStripMenuItem("Detailed desktop layout", null,
            (_, _) => settings.WidgetDetailed = !settings.WidgetDetailed);
        startupItem = new Forms.ToolStripMenuItem("Start with Windows", null, (_, _) => ToggleStartup());
        menu.Items.AddRange(new Forms.ToolStripItem[]
        {
            open,
            new Forms.ToolStripMenuItem("Refresh now", null, (_, _) => model.Fetch(refresh: true)),
            new Forms.ToolStripSeparator(),
            widgetItem,
            detailedItem,
            startupItem,
            new Forms.ToolStripSeparator(),
            new Forms.ToolStripMenuItem("Quit QuotaBar", null, (_, _) => Quit()),
        });
        menu.Opening += (_, _) =>
        {
            widgetItem.Checked = settings.WidgetEnabled;
            detailedItem.Checked = settings.WidgetDetailed;
            detailedItem.Enabled = settings.WidgetEnabled;
            startupItem.Checked = StartWithWindows.IsEnabled;
        };

        tray = new TrayIcon(popup.Toggle, menu);
        model.Changed += RenderTray;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        RenderTray();
        tray.Show();

        try
        {
            StartWithWindows.RefreshPath();
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Leave the entry as it is.
        }

        model.Start();
        widget = new DesktopWidgetController(model, settings);
    }

    private void RenderTray() => tray.Update(model.Providers, model.Error);

    /// <summary>The taskbar may switch between light and dark.</summary>
    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e) =>
        app.Dispatcher.InvokeAsync(RenderTray);

    private static void ToggleStartup()
    {
        try
        {
            StartWithWindows.Set(!StartWithWindows.IsEnabled);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException)
        {
            Forms.MessageBox.Show("Could not change the startup setting: " + e.Message, "QuotaBar");
        }
    }

    private void Quit() => app.Shutdown();

    public void Dispose()
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        model.Changed -= RenderTray;
        widget.Dispose();
        tray.Dispose();
        model.Dispose();
    }
}
