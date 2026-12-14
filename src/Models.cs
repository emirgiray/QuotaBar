namespace QuotaBar;

/// <summary>One rate-limit window, e.g. "5-hour" or "Weekly".</summary>
public sealed record QuotaWindow(string Label, double UsedPercent, DateTimeOffset? ResetsAt)
{
    public double RemainingPercent => Math.Clamp(100 - UsedPercent, 0, 100);
}

public sealed class ProviderResult
{
    public required string Name { get; init; }
    public string? Plan { get; set; }
    public List<QuotaWindow> Windows { get; set; } = new();
    /// <summary>Human-readable problem (not signed in, app not running, ...). Never contains secrets.</summary>
    public string? Error { get; set; }
    /// <summary>Extra info such as "from last session log".</summary>
    public string? Note { get; set; }
    public DateTimeOffset FetchedAt { get; set; } = DateTimeOffset.Now;
    /// <summary>True when windows are from an earlier successful fetch.</summary>
    public bool Stale { get; set; }

    public static ProviderResult Fail(string name, string error) => new() { Name = name, Error = error };
}

public interface IProvider
{
    string Name { get; }
    Task<ProviderResult> FetchAsync(CancellationToken ct);
}
