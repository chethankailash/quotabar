using System.Diagnostics;

namespace QuotaBar.Core;

/// <summary>Locating and running the <c>quotabar</c> CLI from the tray app.</summary>
public static class QuotaBarCli
{
    public sealed class Failure(string message) : Exception(message);

    private static string ExeName => OperatingSystem.IsWindows() ? "quotabar.exe" : "quotabar";

    /// <summary>Apps started at login get the PATH that was current when Explorer started,
    /// so a fresh install of Codex or Rust may be missing. Prepend the usual locations.</summary>
    public static string AugmentedPath(string? current, string home, string? appDir = null)
    {
        var extra = new List<string>
        {
            Path.Combine(home, ".local", "bin"),
            Path.Combine(home, ".cargo", "bin"),
        };
        if (OperatingSystem.IsWindows())
        {
            // npm's global bin (codex.cmd) unless npm was configured elsewhere.
            var appData = Environment.GetEnvironmentVariable("APPDATA");
            if (!string.IsNullOrEmpty(appData)) extra.Add(Path.Combine(appData, "npm"));
        }
        if (appDir is not null) extra.Add(appDir);
        var existing = (current ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return string.Join(Path.PathSeparator, extra.Concat(existing).Where(seen.Add));
    }

    private static string Home(IReadOnlyDictionary<string, string?> env) =>
        env.GetValueOrDefault(OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME")
        ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static IReadOnlyDictionary<string, string?> CurrentEnvironment()
    {
        var d = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            d[(string)e.Key] = (string?)e.Value;
        return d;
    }

    /// <summary>Absolute path of <c>quotabar</c>: <c>QUOTABAR_CLI</c>, then the augmented PATH,
    /// then next to the app.</summary>
    public static string? Find(
        IReadOnlyDictionary<string, string?>? environment = null,
        string? appDir = null,
        Func<string, bool>? exists = null)
    {
        var env = environment ?? CurrentEnvironment();
        exists ??= File.Exists;
        if (env.GetValueOrDefault("QUOTABAR_CLI") is { Length: > 0 } explicitPath && exists(explicitPath))
            return explicitPath;
        var path = AugmentedPath(env.GetValueOrDefault("PATH"), Home(env), appDir);
        return path.Split(Path.PathSeparator)
            .Where(Path.IsPathFullyQualified)
            .Select(dir => Path.Combine(dir, ExeName))
            .FirstOrDefault(exists);
    }

    /// <summary>Same rules as <c>store::state_dir</c> in src/store.rs.</summary>
    public static string StateDir(IReadOnlyDictionary<string, string?>? environment = null)
    {
        var env = environment ?? CurrentEnvironment();
        if (env.GetValueOrDefault("QUOTABAR_STATE_DIR") is { Length: > 0 } d) return d;
        if (env.GetValueOrDefault("XDG_STATE_HOME") is { Length: > 0 } x) return Path.Combine(x, "quotabar");
        if (OperatingSystem.IsWindows())
        {
            var local = env.GetValueOrDefault("LOCALAPPDATA") is { Length: > 0 } l
                ? l
                : Path.Combine(Home(env), "AppData", "Local");
            return Path.Combine(local, "quotabar");
        }
        return Path.Combine(Home(env), ".local", "state", "quotabar");
    }

    /// <summary>Run <c>quotabar status --json</c> and parse it. Blocking: call off the UI thread.
    /// Exit codes 0/1/2 all print a report, so the output decides, not the exit code.</summary>
    public static StatusReport Status(string binary, string? provider = null, bool refresh = false,
        string? appDir = null)
    {
        var psi = new ProcessStartInfo(binary)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        psi.ArgumentList.Add("status");
        psi.ArgumentList.Add("--json");
        if (provider is not null)
        {
            psi.ArgumentList.Add("--provider");
            psi.ArgumentList.Add(provider);
        }
        if (refresh) psi.ArgumentList.Add("--refresh");
        var env = CurrentEnvironment();
        psi.Environment["PATH"] = AugmentedPath(env.GetValueOrDefault("PATH"), Home(env), appDir);

        Process proc;
        try
        {
            proc = Process.Start(psi) ?? throw new Failure("could not start quotabar");
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new Failure($"could not start quotabar: {e.Message}");
        }
        using (proc)
        {
            proc.StandardInput.Close();
            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync(); // drained, never shown
            // The CLI gives Codex 10 s; leave room for start-up and the Claude read.
            if (!proc.WaitForExit(TimeSpan.FromSeconds(30)))
            {
                try { proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                throw new Failure("quotabar did not finish in time");
            }
            Task.WaitAll(stdout, stderr);
            try
            {
                return StatusReport.Decode(stdout.Result);
            }
            catch (System.Text.Json.JsonException)
            {
                throw new Failure("quotabar printed something unexpected");
            }
        }
    }
}
