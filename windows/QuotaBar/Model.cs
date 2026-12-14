using System.IO;
using System.Windows.Threading;
using QuotaBar.Core;

namespace QuotaBar;

/// <summary>Same refresh scheme as the GNOME extension and the macOS app:
/// <list type="bullet">
/// <item>Claude: a watcher on the state folder picks up each sample the Claude Code hook
/// writes, then reads only Claude (cheap, no Codex start).</item>
/// <item>Codex: full status every 120 s and when the popup opens (the CLI caches and backs
/// off by itself, so this never hammers Codex).</item>
/// </list></summary>
public sealed class Model : IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(120);
    private const long PopupMinGap = 15;

    public StatusReport? Report { get; private set; }
    public string? Error { get; private set; }
    public bool Fetching { get; private set; }
    public long? LastSuccess { get; private set; }
    /// <summary>Ticks every second while the popup or the desktop widget is visible.</summary>
    public long Now { get; private set; } = Clock();

    /// <summary>Raised on the UI thread after every change.</summary>
    public event Action? Changed;

    private readonly string? binary;
    private readonly string appDir = AppContext.BaseDirectory;
    private readonly string stateDir = QuotaBarCli.StateDir();
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer pollTimer;
    private readonly DispatcherTimer labelTimer;
    private readonly DispatcherTimer tickTimer;
    private readonly DispatcherTimer claudeDebounce;
    private readonly HashSet<string> tickReasons = [];
    private FileSystemWatcher? watcher;
    private long lastFullFetch;

    public static long Clock() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public Model()
    {
        binary = QuotaBarCli.Find(appDir: appDir);
        pollTimer = new DispatcherTimer { Interval = PollInterval };
        pollTimer.Tick += (_, _) =>
        {
            WatchStateDir(); // the folder may appear after the first launch
            Fetch();
        };
        // Re-evaluate staleness in the tray icon without running anything.
        labelTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        labelTimer.Tick += (_, _) => Touch();
        tickTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        tickTimer.Tick += (_, _) => Touch();
        // The hook replaces claude.json atomically and appends history, so several events
        // arrive per sample: read once they settle.
        claudeDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        claudeDebounce.Tick += (_, _) =>
        {
            claudeDebounce.Stop();
            Fetch("claude");
        };
    }

    public IReadOnlyList<DerivedProvider> Providers => Derive.VisibleProviders(Report, Now);

    public void Start()
    {
        Fetch();
        WatchStateDir();
        pollTimer.Start();
        labelTimer.Start();
    }

    public void PopupOpened()
    {
        StartTicking("popup");
        if (Clock() - lastFullFetch >= PopupMinGap) Fetch();
    }

    public void PopupClosed() => StopTicking("popup");

    /// <summary>Countdowns tick every second while anything that shows them is visible.</summary>
    public void StartTicking(string reason)
    {
        tickReasons.Add(reason);
        Touch();
        tickTimer.Start();
    }

    public void StopTicking(string reason)
    {
        tickReasons.Remove(reason);
        if (tickReasons.Count == 0) tickTimer.Stop();
    }

    private void Touch()
    {
        Now = Clock();
        Changed?.Invoke();
    }

    public async void Fetch(string? provider = null, bool refresh = false)
    {
        if (binary is null)
        {
            Error = "QuotaBar CLI not found. Put quotabar.exe in %USERPROFILE%\\.local\\bin.";
            Touch();
            return;
        }
        var partial = provider is not null;
        if (!partial)
        {
            if (Fetching) return;
            Fetching = true;
            lastFullFetch = Clock();
            Touch();
        }
        StatusReport? result = null;
        try
        {
            var bin = binary;
            var dir = appDir;
            result = await Task.Run(() => QuotaBarCli.Status(bin, provider, refresh, dir));
        }
        catch (Exception)
        {
            // Reported below; the CLI's own output is never shown raw.
        }
        if (!partial) Fetching = false;
        if (result is not null)
        {
            Report = partial && Report is not null ? Report.Merging(result) : result;
            Error = null;
            LastSuccess = Clock();
        }
        else
        {
            Error = "Could not read QuotaBar status.";
        }
        Touch();
    }

    private void WatchStateDir()
    {
        if (watcher is not null)
        {
            if (Directory.Exists(stateDir)) return;
            // Folder removed (e.g. `quotabar purge`): watch again once it is back.
            watcher.Dispose();
            watcher = null;
        }
        if (!Directory.Exists(stateDir)) return;
        try
        {
            var w = new FileSystemWatcher(stateDir, "claude.json")
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                IncludeSubdirectories = false,
            };
            w.Changed += (_, _) => ClaudeChanged();
            w.Created += (_, _) => ClaudeChanged();
            w.Renamed += (_, _) => ClaudeChanged();
            w.Error += (_, _) => dispatcher.InvokeAsync(() =>
            {
                watcher?.Dispose();
                watcher = null;
            });
            w.EnableRaisingEvents = true;
            watcher = w;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            // The poll retries.
        }
    }

    private void ClaudeChanged() => dispatcher.InvokeAsync(() =>
    {
        claudeDebounce.Stop();
        claudeDebounce.Start();
    });

    public void Dispose()
    {
        pollTimer.Stop();
        labelTimer.Stop();
        tickTimer.Stop();
        claudeDebounce.Stop();
        watcher?.Dispose();
    }
}
