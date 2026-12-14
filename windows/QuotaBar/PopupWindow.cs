using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using QuotaBar.Core;
using Forms = System.Windows.Forms;

namespace QuotaBar;

/// <summary>The window that opens from the tray icon, the counterpart of the macOS popover.
/// It sits in the corner of the screen nearest the tray and hides when it loses focus.</summary>
public sealed class PopupWindow : Window
{
    private const double PopupWidth = 360;
    private const double ScreenMargin = 12;

    private readonly Model model;
    private readonly Settings settings;
    private readonly Action quit;
    private readonly Border root;
    private string? startupError;
    private System.Drawing.Point anchor;

    /// <summary>When the popup last hid itself, so a click on the tray icon that took focus
    /// away from it does not immediately open it again.</summary>
    public DateTime LastHidden { get; private set; } = DateTime.MinValue;

    public PopupWindow(Model model, Settings settings, Action quit)
    {
        this.model = model;
        this.settings = settings;
        this.quit = quit;

        Title = "QuotaBar";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        SizeToContent = SizeToContent.Height;
        Width = PopupWidth + 2 * ScreenMargin;
        UseLayoutRounding = true;

        root = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16),
            Margin = new Thickness(ScreenMargin), // room for the shadow
            Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Opacity = 0.28, Direction = 270 },
        };
        Content = root;

        Deactivated += (_, _) => HidePopup();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) HidePopup();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) model.PopupClosed();
        };
        SizeChanged += (_, _) => Reposition();
        model.Changed += () =>
        {
            if (IsVisible) Render();
        };
        settings.Changed += () =>
        {
            if (IsVisible) Render();
        };
    }

    public void Toggle()
    {
        if (IsVisible)
        {
            HidePopup();
            return;
        }
        if ((DateTime.UtcNow - LastHidden).TotalMilliseconds < 300) return;
        anchor = Forms.Cursor.Position;
        Render();
        Show();
        Reposition();
        Activate();
        // A tray click lets this process take the foreground; make sure it does, so that
        // clicking anywhere else deactivates (and hides) the popup.
        SetForegroundWindow(new WindowInteropHelper(this).Handle);
        model.PopupOpened();
    }

    private void HidePopup()
    {
        if (!IsVisible) return;
        LastHidden = DateTime.UtcNow;
        Hide();
    }

    /// <summary>Into the corner of the work area nearest to where the tray icon was clicked.</summary>
    private void Reposition()
    {
        if (!IsVisible || PresentationSource.FromVisual(this) is not { CompositionTarget: { } target }) return;
        var screen = Forms.Screen.FromPoint(anchor);
        var toDip = target.TransformFromDevice;
        var wa = screen.WorkingArea;
        var topLeft = toDip.Transform(new Point(wa.Left, wa.Top));
        var bottomRight = toDip.Transform(new Point(wa.Right, wa.Bottom));
        var cursor = toDip.Transform(new Point(anchor.X, anchor.Y));
        var midX = (topLeft.X + bottomRight.X) / 2;
        var midY = (topLeft.Y + bottomRight.Y) / 2;
        // The window's own margin already keeps the card off the screen edge.
        Left = cursor.X >= midX ? bottomRight.X - ActualWidth : topLeft.X;
        Top = cursor.Y >= midY ? bottomRight.Y - ActualHeight : topLeft.Y;
    }

    private void Render()
    {
        var pal = new Theme.Palette(Theme.AppsDark);
        root.Background = pal.Surface;
        root.BorderBrush = pal.Stroke;
        Foreground = pal.Text;

        var items = new List<UIElement?> { Header(pal) };
        var providers = model.Providers;
        if (providers.Count == 0)
        {
            var text = model.Error
                ?? (model.Fetching ? "Reading usage…" : "No supported tools found. Install Claude Code or Codex.");
            items.Add(Views.Text(text, 12, pal.Secondary, wrap: true));
        }
        foreach (var p in providers) items.Add(Views.ProviderCard(p, model.Now, pal));
        items.Add(new Separator { Margin = new Thickness(0, 2, 0, 0), Background = pal.Stroke });
        items.Add(ToggleRow("Show on desktop", settings.WidgetEnabled, on => settings.WidgetEnabled = on, pal));
        if (settings.WidgetEnabled)
            items.Add(ToggleRow("Detailed desktop layout", settings.WidgetDetailed, on => settings.WidgetDetailed = on, pal));
        items.Add(ToggleRow("Start with Windows", StartWithWindows.IsEnabled, SetStartWithWindows, pal));
        if (startupError is not null) items.Add(Views.Text(startupError, 11, Theme.Solid(pal.Bad), wrap: true));

        var quitButton = new Button
        {
            Content = "Quit QuotaBar",
            HorizontalAlignment = HorizontalAlignment.Right,
            Padding = new Thickness(12, 4, 12, 5),
        };
        quitButton.Click += (_, _) => quit();
        items.Add(quitButton);

        root.Child = Views.VStack(12, [.. items]);
    }

    private FrameworkElement Header(Theme.Palette pal)
    {
        var refresh = new Button
        {
            Content = model.Fetching
                ? Views.Text("…", 14, pal.Text)
                : Views.Text("", 14, pal.Text, font: Theme.IconFont), // Refresh glyph
            Width = 32,
            Height = 32,
            Padding = new Thickness(0),
            IsEnabled = !model.Fetching,
            ToolTip = "Refresh now",
            VerticalAlignment = VerticalAlignment.Center,
        };
        System.Windows.Automation.AutomationProperties.SetName(refresh, "Refresh");
        refresh.Click += (_, _) => model.Fetch(refresh: true);
        DockPanel.SetDock(refresh, Dock.Right);

        var dock = new DockPanel();
        dock.Children.Add(refresh);
        dock.Children.Add(Views.VStack(2,
            Views.Text("Usage limits", 15, pal.Text, FontWeights.SemiBold),
            Views.Text(Subtitle(), 11, pal.Secondary, wrap: true)));
        return dock;
    }

    private string Subtitle()
    {
        if (model.Error is { } e && model.Report is not null) return e;
        if (model.Fetching && model.LastSuccess is null) return "Checking…";
        if (model.LastSuccess is not { } t) return "Not checked yet";
        var age = Math.Max(0, model.Now - t);
        return age < 5 ? "Checked just now" : $"Checked {Derive.FormatDuration(age)} ago";
    }

    private static FrameworkElement ToggleRow(string label, bool on, Action<bool> set, Theme.Palette pal)
    {
        var box = new CheckBox
        {
            Content = Views.Text(label, 13, pal.Text),
            IsChecked = on,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        box.Click += (_, _) => set(box.IsChecked == true);
        return box;
    }

    private void SetStartWithWindows(bool on)
    {
        try
        {
            StartWithWindows.Set(on);
            startupError = null;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            startupError = "Could not change the startup setting: " + e.Message;
        }
        Render();
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
