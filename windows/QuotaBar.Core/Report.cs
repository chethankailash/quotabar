using System.Text.Json;
using System.Text.Json.Serialization;

namespace QuotaBar.Core;

/// <summary>The <c>quotabar status --json</c> report (see src/status.rs). Keys are snake_case.</summary>
public sealed record StatusReport(int Version, long GeneratedAt, IReadOnlyList<ProviderReport> Providers)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    public static StatusReport Decode(string json) =>
        JsonSerializer.Deserialize<StatusReport>(json, Options)
        ?? throw new JsonException("empty report");

    /// <summary>Replace the providers present in <paramref name="partial"/>, keep the others
    /// (the result of a <c>--provider</c> read).</summary>
    public StatusReport Merging(StatusReport partial)
    {
        var byId = new Dictionary<string, ProviderReport>();
        foreach (var p in Providers) byId[p.Provider] = p;
        foreach (var p in partial.Providers) byId[p.Provider] = p;
        var ordered = ProviderInfo.Order.Where(byId.ContainsKey).Select(id => byId[id]);
        var extra = byId.Values
            .Where(p => !ProviderInfo.Order.Contains(p.Provider))
            .OrderBy(p => p.Provider, StringComparer.Ordinal);
        return new StatusReport(partial.Version, partial.GeneratedAt, ordered.Concat(extra).ToList());
    }
}

public sealed record ProviderReport(
    string Provider,
    // fresh, stale, waiting, unsupported, unauthorized, not_installed, error
    string State,
    IReadOnlyList<WindowReport> Windows,
    long? ObservedAt = null,
    long? AgeSecs = null,
    string? Source = null,
    string? ClientVersion = null,
    string? Plan = null,
    string? Message = null);

public sealed record WindowReport(
    string Id,
    string Label,
    string ShortLabel,
    double UsedPercent,
    double RemainingPercent,
    long? ResetsAt,
    long? ResetsInSecs = null,
    bool ResetPending = false);
