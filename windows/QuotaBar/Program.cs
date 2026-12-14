using System.Windows;

namespace QuotaBar;

public static class Program
{
    [STAThread]
    public static int Main()
    {
        // One tray icon per user session.
        using var mutex = new Mutex(true, @"Local\QuotaBar.TrayApp", out var first);
        if (!first) return 0;

        var app = new Application
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown,
            ThemeMode = ThemeMode.System,
        };
        AppController? controller = null;
        app.Startup += (_, _) => controller = new AppController(app);
        app.Exit += (_, _) => controller?.Dispose();
        return app.Run();
    }
}
