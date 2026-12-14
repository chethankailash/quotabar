using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using QuotaBar.Core;

namespace QuotaBar;

// Desktop widget: the Windows counterpart of gnome-extension/.../desktopWidget.js and the macOS
// DesktopWidget.swift. A borderless window kept below every app window, hidden from the
// taskbar and Alt+Tab. Drag with the left button (position saved, kept on screen);
// right-click for layout, refresh, reset position and hide.

/// <summary>Shows and hides the widget window as the setting changes.</summary>
public sealed class DesktopWidgetController : IDisposable
{
    private readonly Model model;
    private readonly Settings settings;
    private DesktopWidgetWindow? window;

    public DesktopWidgetController(Model model, Settings settings)
    {
        this.model = model;
        this.settings = settings;
        settings.Changed += Sync;
        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        Sync();
    }

    private void OnDisplayChanged(object? sender, EventArgs e) =>
        window?.Dispatcher.InvokeAsync(() => window?.Place());

    private void Sync()
    {
        if (settings.WidgetEnabled && window is null)
        {
            window = new DesktopWidgetWindow(model, settings);
            window.Show();
            model.StartTicking("widget");
        }
        else if (!settings.WidgetEnabled && window is not null)
        {
            model.StopTicking("widget");
            window.Close();
            window = null;
        }
        else
        {
            window?.Render();
        }
    }

    public void Dispose()
    {
        settings.Changed -= Sync;
        SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
        window?.Close();
    }
}

public sealed class DesktopWidgetWindow : Window
{
    private const double EdgeMargin = 40;

    private readonly Model model;
    private readonly Settings settings;
    private readonly Border root;
    private readonly Theme.Palette pal = new(Dark: true);
    private bool placing;

    public DesktopWidgetWindow(Model model, Settings settings)
    {
        this.model = model;
        this.settings = settings;

        Title = "QuotaBar desktop widget";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        UseLayoutRounding = true;
        ThemeMode = ThemeMode.Dark;
        Foreground = pal.Text;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -32000; // placed once the size is known

        root = new Border
        {
            CornerRadius = new CornerRadius(20),
            Padding = new Thickness(16),
            Background = Theme.Solid("#1C1C1E", 0.86),
            BorderBrush = Theme.Solid("#FFFFFF", 0.1),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.SizeAll,
        };
        Content = root;

        model.Changed += OnModelChanged;
        SourceInitialized += (_, _) => MakeDesktopWindow();
        Loaded += (_, _) =>
        {
            Place();
            SendToBack();
        };
        SizeChanged += (_, _) => Place();
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            DragMove(); // returns when the button is released
            UserMoved();
            SendToBack();
        };
        MouseRightButtonUp += (_, e) =>
        {
            ShowMenu();
            e.Handled = true;
        };
        Closed += (_, _) => model.Changed -= OnModelChanged;
        Render();
    }

    private void OnModelChanged() => Render();

    public void Render()
    {
        var providers = model.Providers;
        if (providers.Count == 0)
        {
            var t = Views.Text(model.Error ?? "QuotaBar · waiting for data", 12, pal.Secondary, wrap: true);
            t.MaxWidth = 260;
            t.Margin = new Thickness(0, 6, 0, 6);
            root.Child = t;
        }
        else if (settings.WidgetDetailed)
        {
            var stack = Views.VStack(12, [.. providers.Select(p => Views.DetailedBlock(p, model.Now, pal))]);
            stack.Width = 340;
            root.Child = stack;
        }
        else
        {
            root.Child = Views.HStack(22, [.. providers.Select(p => Views.CompactBlock(p, model.Now, pal))]);
        }
    }

    // Placement

    /// <summary>Move to the saved corner (or the default one), kept inside the screens.</summary>
    public void Place()
    {
        if (ActualWidth <= 0) return;
        var work = SystemParameters.WorkArea; // primary screen, in DIPs
        var wanted = settings.WidgetPosition
            ?? (work.Right - ActualWidth - EdgeMargin, work.Top + EdgeMargin);
        var (left, top) = Clamp(wanted);
        placing = true;
        Left = left;
        Top = top;
        placing = false;
    }

    private void UserMoved()
    {
        if (placing) return;
        var (left, top) = Clamp((Left, Top));
        settings.WidgetPosition = (left, top);
        if (left != Left || top != Top)
        {
            Left = left;
            Top = top;
        }
    }

    /// <summary>Keep the whole widget on the virtual desktop (all monitors).</summary>
    private (double, double) Clamp((double Left, double Top) p)
    {
        var minX = SystemParameters.VirtualScreenLeft;
        var minY = SystemParameters.VirtualScreenTop;
        var maxX = Math.Max(minX, minX + SystemParameters.VirtualScreenWidth - ActualWidth);
        var maxY = Math.Max(minY, minY + SystemParameters.VirtualScreenHeight - ActualHeight);
        return (Math.Clamp(p.Left, minX, maxX), Math.Clamp(p.Top, minY, maxY));
    }

    // Menu

    private void ShowMenu()
    {
        var menu = new ContextMenu();
        menu.Items.Add(Item("Compact layout", !settings.WidgetDetailed, () => settings.WidgetDetailed = false));
        menu.Items.Add(Item("Detailed layout", settings.WidgetDetailed, () => settings.WidgetDetailed = true));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Refresh now", false, () => model.Fetch(refresh: true)));
        menu.Items.Add(Item("Reset position", false, () =>
        {
            settings.WidgetPosition = null;
            Place();
        }));
        menu.Items.Add(Item("Hide desktop widget", false, () => settings.WidgetEnabled = false));
        menu.PlacementTarget = this;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    private static MenuItem Item(string header, bool isChecked, Action action)
    {
        var item = new MenuItem { Header = header, IsCheckable = false, IsChecked = isChecked };
        item.Click += (_, _) => action();
        return item;
    }

    // Win32: stay on the desktop, below other windows, out of Alt+Tab

    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x00000080;
    private const long WS_EX_NOACTIVATE = 0x08000000;
    private const int WM_WINDOWPOSCHANGING = 0x0046;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private static readonly IntPtr HWND_BOTTOM = new(1);

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x, y, cx, cy;
        public uint flags;
    }

    private void MakeDesktopWindow()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE));
        HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
    }

    /// <summary>Whenever Windows reorders this window, put it at the bottom instead.</summary>
    private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_WINDOWPOSCHANGING)
        {
            var pos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
            if ((pos.flags & SWP_NOZORDER) == 0)
            {
                pos.hwndInsertAfter = HWND_BOTTOM;
                Marshal.StructureToPtr(pos, lParam, false);
            }
        }
        return IntPtr.Zero;
    }

    private void SendToBack() =>
        SetWindowPos(new WindowInteropHelper(this).Handle, HWND_BOTTOM, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy,
        uint flags);
}
