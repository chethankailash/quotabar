using System.Globalization;

namespace QuotaBar.Core;

// Port of the pure helpers in gnome-extension/quotabar@quotabar.local/common.js and
// macos/QuotaBarMenu/Sources/QuotaBarCore/Derive.swift. Keep the three in step.

public sealed record ProviderInfo(
    string Id,
    string Name,
    string Icon,
    string Via,
    // Light and dark end of the bar gradient, as hex.
    (string Light, string Dark) Gradient,
    string UsageUrl,
    string? IdleHint)
{
    public static readonly IReadOnlyList<string> Order = ["claude", "codex"];

    public static readonly IReadOnlyDictionary<string, ProviderInfo> All = new Dictionary<string, ProviderInfo>
    {
        ["claude"] = new("claude", "Claude", "claude", "via Claude Code", ("#F0A285", "#D97757"),
            "https://claude.ai/settings/usage", "Updates while you use Claude Code."),
        ["codex"] = new("codex", "Codex", "codex", "via Codex", ("#ABA1FF", "#4F5BFF"),
            "https://chatgpt.com/codex/settings/usage", null),
    };
}

public enum Level { Ok, Warn, Crit }

public enum PillKind { Live, Idle, Bad }

public sealed record DerivedWindow(
    string Id,
    string Label,
    string ShortLabel,
    double Remaining,
    long? ResetsAt,
    long? ResetsIn,
    // The forecast reset passed, but no newer observation confirms it.
    bool Pending);

public sealed record DerivedProvider(
    string Provider,
    string State,
    long? Age,
    string? Plan,
    string? Message,
    IReadOnlyList<DerivedWindow> Windows)
{
    public ProviderInfo? Info => ProviderInfo.All.GetValueOrDefault(Provider);
    public DerivedWindow? Tightest => Derive.TightestWindow(Windows);
}

public static class Derive
{
    public const long StaleAfterSeconds = 300;

    public static Level LevelFor(double remaining) =>
        remaining < 10 ? Level.Crit : remaining < 20 ? Level.Warn : Level.Ok;

    /// <summary>Bar gradient override for low allowance; null keeps the provider's colors.</summary>
    public static (string, string)? LevelGradient(Level level) => level switch
    {
        Level.Warn => ("#FFD27A", "#F5A524"),
        Level.Crit => ("#FF8A80", "#E5484D"),
        _ => null,
    };

    /// <summary>Recompute everything time-dependent from the raw report, so the view stays
    /// honest between CLI runs: staleness, remaining time and pending resets.</summary>
    public static DerivedProvider DeriveProvider(ProviderReport p, long now)
    {
        var state = p.State;
        long? age = p.ObservedAt is { } o ? Math.Max(0, now - o) : null;
        if (state == "fresh" && age > StaleAfterSeconds) state = "stale";
        var windows = p.Windows.Select(w =>
        {
            var remaining = Math.Clamp(100 - w.UsedPercent, 0, 100);
            var pending = w.ResetsAt is { } r && p.ObservedAt is { } obs && r <= now && r > obs;
            return new DerivedWindow(w.Id, w.Label, w.ShortLabel, remaining, w.ResetsAt,
                w.ResetsAt is { } r2 ? Math.Max(0, r2 - now) : null, pending);
        }).ToList();
        return new DerivedProvider(p.Provider, state, age, p.Plan, p.Message, windows);
    }

    /// <summary>Providers worth showing: known ones that are installed, in display order.</summary>
    public static IReadOnlyList<DerivedProvider> VisibleProviders(StatusReport? report, long now) =>
        (report?.Providers ?? [])
            .Where(p => ProviderInfo.All.ContainsKey(p.Provider) && p.State != "not_installed")
            .Select(p => DeriveProvider(p, now))
            .ToList();

    /// <summary>The binding constraint: the window with the least allowance left.</summary>
    public static DerivedWindow? TightestWindow(IEnumerable<DerivedWindow> windows)
    {
        DerivedWindow? best = null;
        foreach (var w in windows)
            if (best is null || w.Remaining < best.Remaining) best = w;
        return best;
    }

    public static string FormatDuration(long secs)
    {
        var s = Math.Max(0, secs);
        var d = s / 86400;
        var h = s % 86400 / 3600;
        var m = s % 3600 / 60;
        if (d > 0) return $"{d}d {h}h";
        if (h > 0) return $"{h}h {m}m";
        if (m > 0) return $"{m}m";
        return $"{s}s";
    }

    public static string FormatPercent(double p)
    {
        if (p > 0 && p < 1) return "<1%";
        return $"{(long)Math.Floor(p)}%";
    }

    /// <summary>True when the provider's values should be drawn muted (not current).</summary>
    public static bool IsQuiet(DerivedProvider p) =>
        p.State is "stale" or "unauthorized" or "error" || (p.Tightest?.Pending ?? false);

    /// <summary>The CLI's messages are written for a terminal; the GUI uses its own wording.</summary>
    public static string? GuiMessage(DerivedProvider p)
    {
        var name = p.Info?.Name ?? p.Provider;
        return p.State switch
        {
            "unauthorized" => p.Provider == "codex"
                ? "Signed out of Codex. Run `codex login` in a terminal, then refresh."
                : $"Signed out of {name}.",
            "waiting" => p.Provider == "claude"
                ? "No data yet. Run `quotabar setup claude`, then send a message in Claude Code."
                : "Waiting for the first reading.",
            "unsupported" => $"{name} does not report usage limits for this account.",
            "error" => p.Windows.Count == 0
                ? $"Could not read {name} usage."
                : $"Could not refresh {name}; showing the last known values.",
            _ => p.Message,
        };
    }

    /// <summary>Status pill text and style.</summary>
    public static (string Text, PillKind Kind) StatusPill(DerivedProvider p) => p.State switch
    {
        "fresh" => ("● Live", PillKind.Live),
        "stale" => ($"Idle · {FormatDuration(p.Age ?? 0)}", PillKind.Idle),
        "waiting" => ("Waiting", PillKind.Idle),
        "unauthorized" => ("Signed out", PillKind.Bad),
        "error" => ("Error", PillKind.Bad),
        "unsupported" => ("Unavailable", PillKind.Idle),
        _ => (p.State, PillKind.Idle),
    };

    /// <summary>"14:50" today, "Fri 11 Dec, 14:00" on other days, in the user's culture.</summary>
    public static string FormatClock(long ts, long now, CultureInfo? culture = null, TimeZoneInfo? zone = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        zone ??= TimeZoneInfo.Local;
        var date = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(ts), zone);
        var today = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(now), zone);
        var time = date.ToString(culture.DateTimeFormat.ShortTimePattern, culture);
        if (date.Date == today.Date) return time;
        var day = date.ToString("ddd d MMM", culture);
        return $"{day}, {time}";
    }

    // Desktop widget helpers (port of desktopWidget.js).

    /// <summary>Ring colors: warning/critical override the provider's own gradient.</summary>
    public static (string, string) RingGradient(DerivedWindow w, ProviderInfo info) =>
        LevelGradient(LevelFor(w.Remaining)) ?? info.Gradient;

    /// <summary>Rings are drawn faded when the value is not current.</summary>
    public static bool IsDimmed(DerivedProvider p, DerivedWindow w) =>
        w.Pending || p.State is "unauthorized" or "error";

    /// <summary>Compact layout line under the big number.</summary>
    public static string CompactResetText(DerivedWindow w, long now)
    {
        if (w.ResetsAt is not { } r) return "Reset time unavailable";
        if (r <= now) return "Reset pending";
        return $"Resets in {FormatDuration(r - now)}";
    }

    /// <summary>Detailed layout: countdown and clock time under each ring.</summary>
    public static (string When, string At) DetailedResetText(DerivedWindow w, long now)
    {
        if (w.ResetsAt is not { } r) return ("reset unknown", "");
        if (r <= now) return ("reset pending", "");
        return ($"in {FormatDuration(r - now)}", FormatClock(r, now));
    }

    /// <summary>Compact layout: the windows other than the tightest, e.g. "7d 86%".</summary>
    public static string? OtherWindowsSummary(DerivedProvider p)
    {
        if (p.Tightest is not { } tight) return null;
        var others = p.Windows.Where(w => w.Id != tight.Id)
            .Select(w => $"{w.ShortLabel} {FormatPercent(w.Remaining)}").ToList();
        return others.Count == 0 ? null : string.Join("  ·  ", others);
    }

    /// <summary>Tray tooltip: one short line per provider (NotifyIcon allows 127 characters).</summary>
    public static string TrayTooltip(IReadOnlyList<DerivedProvider> providers, string? error)
    {
        if (providers.Count == 0) return Fit(error is null ? "QuotaBar" : "QuotaBar: " + error);
        var lines = providers.Select(p =>
        {
            var name = p.Info?.Name ?? p.Provider;
            if (p.Tightest is not { } t) return $"{name}: {StatusPill(p).Text}";
            var line = $"{name} {FormatPercent(t.Remaining)} left ({t.ShortLabel})";
            return IsQuiet(p) ? line + " · not current" : line;
        });
        return Fit("QuotaBar\n" + string.Join("\n", lines));
    }

    private static string Fit(string text) => text.Length <= 127 ? text : text[..126] + "…";

    /// <summary>The provider shown in the tray icon: the one with the least allowance left.</summary>
    public static DerivedProvider? TrayProvider(IReadOnlyList<DerivedProvider> providers)
    {
        DerivedProvider? best = null;
        foreach (var p in providers.Where(p => p.Tightest is not null))
            if (best is null || p.Tightest!.Remaining < best.Tightest!.Remaining) best = p;
        return best ?? providers.FirstOrDefault();
    }
}
