using System.Globalization;
using QuotaBar.Core;

namespace QuotaBar.Core.Tests;

public class ReportTests
{
    // Shape of `quotabar status --json` (src/status.rs).
    private const string Json = """
        {
          "version": 1,
          "generated_at": 1765400000,
          "providers": [
            {
              "provider": "claude",
              "state": "fresh",
              "observed_at": 1765399990,
              "age_secs": 10,
              "source": "claude-code-statusline",
              "client_version": "2.1.0",
              "plan": null,
              "windows": [
                {"id": "five_hour", "label": "5-hour", "short_label": "5h", "used_percent": 25.0,
                 "remaining_percent": 75.0, "resets_at": 1765406800, "resets_in_secs": 6800,
                 "reset_pending": false},
                {"id": "seven_day", "label": "7-day", "short_label": "7d", "used_percent": 14.0,
                 "remaining_percent": 86.0, "resets_at": null, "resets_in_secs": null,
                 "reset_pending": false}
              ],
              "message": null
            },
            {"provider": "codex", "state": "not_installed", "observed_at": null, "age_secs": null,
             "source": null, "client_version": null, "plan": null, "windows": [], "message": null}
          ]
        }
        """;

    [Fact]
    public void DecodesSnakeCaseReport()
    {
        var r = StatusReport.Decode(Json);
        Assert.Equal(1765400000, r.GeneratedAt);
        Assert.Equal(2, r.Providers.Count);
        var c = r.Providers[0];
        Assert.Equal("claude", c.Provider);
        Assert.Equal("2.1.0", c.ClientVersion);
        Assert.Equal("5h", c.Windows[0].ShortLabel);
        Assert.Equal(1765406800, c.Windows[0].ResetsAt);
        Assert.Null(c.Windows[1].ResetsAt);
    }

    [Fact]
    public void MergingReplacesOnlyPartialProviders()
    {
        var full = StatusReport.Decode(Json);
        var partial = new StatusReport(1, 1765400100,
            [new ProviderReport("claude", "stale", [], ObservedAt: 1)]);
        var merged = full.Merging(partial);
        Assert.Equal(new[] { "claude", "codex" }, merged.Providers.Select(p => p.Provider));
        Assert.Equal("stale", merged.Providers[0].State);
        Assert.Equal("not_installed", merged.Providers[1].State);
        Assert.Equal(1765400100, merged.GeneratedAt);
    }

    [Fact]
    public void VisibleProvidersSkipsNotInstalled()
    {
        var visible = Derive.VisibleProviders(StatusReport.Decode(Json), 1765400000);
        Assert.Equal(new[] { "claude" }, visible.Select(p => p.Provider));
    }
}

public class DeriveTests
{
    private static WindowReport W(string id, double used, long? resetsAt) =>
        new(id, id, id, used, 100 - used, resetsAt);

    [Fact]
    public void FreshTurnsStaleAfterFiveMinutes()
    {
        var p = new ProviderReport("claude", "fresh", [W("a", 10, null)], ObservedAt: 1000);
        Assert.Equal("fresh", Derive.DeriveProvider(p, 1300).State);
        Assert.Equal("stale", Derive.DeriveProvider(p, 1301).State);
    }

    [Fact]
    public void ResetPendingOnlyAfterObservation()
    {
        var p = new ProviderReport("claude", "fresh", [W("a", 10, 1500), W("b", 10, 900)], ObservedAt: 1000);
        var d = Derive.DeriveProvider(p, 1600);
        Assert.True(d.Windows[0].Pending);
        Assert.False(d.Windows[1].Pending); // reset before the observation: already reflected
        Assert.Equal(0, d.Windows[0].ResetsIn);
    }

    [Fact]
    public void RemainingIsClamped()
    {
        var p = new ProviderReport("codex", "fresh", [W("a", 120, null), W("b", -5, null)], ObservedAt: 0);
        var d = Derive.DeriveProvider(p, 0);
        Assert.Equal(0, d.Windows[0].Remaining);
        Assert.Equal(100, d.Windows[1].Remaining);
        Assert.Equal("a", d.Tightest!.Id);
    }

    [Theory]
    [InlineData(0, "0s")]
    [InlineData(59, "59s")]
    [InlineData(60, "1m")]
    [InlineData(3660, "1h 1m")]
    [InlineData(90000, "1d 1h")]
    [InlineData(-5, "0s")]
    public void FormatsDurations(long secs, string expected) =>
        Assert.Equal(expected, Derive.FormatDuration(secs));

    [Theory]
    [InlineData(0, "0%")]
    [InlineData(0.4, "<1%")]
    [InlineData(75.9, "75%")]
    [InlineData(100, "100%")]
    public void FormatsPercent(double p, string expected) =>
        Assert.Equal(expected, Derive.FormatPercent(p));

    [Theory]
    [InlineData(5, Level.Crit)]
    [InlineData(10, Level.Warn)]
    [InlineData(19.9, Level.Warn)]
    [InlineData(20, Level.Ok)]
    public void Levels(double remaining, Level expected) =>
        Assert.Equal(expected, Derive.LevelFor(remaining));

    [Fact]
    public void ClockShowsDayOnlyForOtherDays()
    {
        var culture = CultureInfo.GetCultureInfo("en-GB");
        var utc = TimeZoneInfo.Utc;
        var now = new DateTimeOffset(2025, 12, 10, 12, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        Assert.Equal("14:50", Derive.FormatClock(now + 2 * 3600 + 50 * 60, now, culture, utc));
        Assert.Equal("Fri 12 Dec, 14:00", Derive.FormatClock(now + 2 * 86400 + 2 * 3600, now, culture, utc));
    }

    [Fact]
    public void WidgetTexts()
    {
        var p = Derive.DeriveProvider(
            new ProviderReport("claude", "fresh", [W("five_hour", 25, 2000), W("seven_day", 14, null)],
                ObservedAt: 1000), 1000);
        var tight = p.Tightest!;
        Assert.Equal("Resets in 16m", Derive.CompactResetText(tight, 1000));
        Assert.Equal("seven_day 86%", Derive.OtherWindowsSummary(p));
        Assert.Equal(("reset unknown", ""), Derive.DetailedResetText(p.Windows[1], 1000));
        Assert.Equal(("#F0A285", "#D97757"), Derive.RingGradient(tight, p.Info!));
    }

    [Fact]
    public void TrayPicksTightestProviderAndTooltipFits()
    {
        var claude = Derive.DeriveProvider(
            new ProviderReport("claude", "fresh", [W("5h", 25, null)], ObservedAt: 0), 0);
        var codex = Derive.DeriveProvider(
            new ProviderReport("codex", "fresh", [W("5h", 57, null)], ObservedAt: 0), 0);
        Assert.Equal("codex", Derive.TrayProvider([claude, codex])!.Provider);
        var tip = Derive.TrayTooltip([claude, codex], null);
        Assert.Equal("QuotaBar\nClaude 75% left (5h)\nCodex 43% left (5h)", tip);
        Assert.True(Derive.TrayTooltip([claude, codex], new string('x', 300)).Length <= 127);
        Assert.True(Derive.TrayTooltip([], new string('x', 300)).Length <= 127);
    }

    [Fact]
    public void GuiMessages()
    {
        var p = Derive.DeriveProvider(new ProviderReport("codex", "unauthorized", []), 0);
        Assert.Contains("codex login", Derive.GuiMessage(p));
        Assert.Equal(("Signed out", PillKind.Bad), Derive.StatusPill(p));
    }
}

public class CliTests
{
    private static readonly string Sep = Path.PathSeparator.ToString();
    private static string Abs(params string[] parts) =>
        Path.Combine([OperatingSystem.IsWindows() ? @"C:\" : "/", .. parts]);

    [Fact]
    public void AugmentedPathPrependsUserBinsWithoutDuplicates()
    {
        var home = Abs("home", "u");
        var cargo = Path.Combine(home, ".cargo", "bin");
        var path = QuotaBarCli.AugmentedPath(cargo + Sep + Abs("usr", "bin"), home);
        var parts = path.Split(Path.PathSeparator);
        Assert.Equal(Path.Combine(home, ".local", "bin"), parts[0]);
        Assert.Single(parts, p => p == cargo);
        Assert.Contains(Abs("usr", "bin"), parts);
    }

    [Fact]
    public void FindPrefersExplicitThenPath()
    {
        var home = Abs("home", "u");
        var exe = OperatingSystem.IsWindows() ? "quotabar.exe" : "quotabar";
        var inCargo = Path.Combine(home, ".cargo", "bin", exe);
        var env = new Dictionary<string, string?>
        {
            ["HOME"] = home, ["USERPROFILE"] = home, ["PATH"] = Abs("usr", "bin"),
        };
        Assert.Equal(inCargo, QuotaBarCli.Find(env, exists: p => p == inCargo));
        Assert.Null(QuotaBarCli.Find(env, exists: _ => false));
        env["QUOTABAR_CLI"] = Abs("x", exe);
        Assert.Equal(Abs("x", exe), QuotaBarCli.Find(env, exists: _ => true));
    }

    [Fact]
    public void StateDirFollowsTheCli()
    {
        Assert.Equal("/s", QuotaBarCli.StateDir(new Dictionary<string, string?> { ["QUOTABAR_STATE_DIR"] = "/s" }));
        Assert.Equal(Path.Combine("/x", "quotabar"),
            QuotaBarCli.StateDir(new Dictionary<string, string?> { ["XDG_STATE_HOME"] = "/x" }));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(@"C:\L\quotabar",
                QuotaBarCli.StateDir(new Dictionary<string, string?> { ["LOCALAPPDATA"] = @"C:\L" }));
        }
        else
        {
            Assert.Equal("/h/.local/state/quotabar",
                QuotaBarCli.StateDir(new Dictionary<string, string?> { ["HOME"] = "/h" }));
        }
    }
}
