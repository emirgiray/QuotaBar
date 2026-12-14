using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace QuotaBar.Providers;

/// <summary>
/// Claude (Pro / Max) subscription limits.
/// Finds an OAuth token two ways — first the one Claude Code keeps in ~/.claude/.credentials.json
/// (or $CLAUDE_CONFIG_DIR), then the one the Claude desktop app stores locally (see <see cref="ClaudeDesktop"/>) —
/// and asks Anthropic's usage endpoint for the 5-hour and weekly windows. Tokens are only ever sent
/// to api.anthropic.com and are never stored, logged or refreshed by QuotaBar.
/// </summary>
public sealed class ClaudeProvider : IProvider
{
    public string Name => "Claude";
    const string UsageUrl = "https://api.anthropic.com/api/oauth/usage";

    static readonly (string Key, string Label)[] Known =
    [
        ("five_hour", "5-hour"),
        ("seven_day", "Weekly"),
        ("seven_day_opus", "Weekly · Opus"),
        ("seven_day_sonnet", "Weekly · Sonnet"),
        ("seven_day_oauth_apps", "Weekly · Apps"),
    ];

    static IEnumerable<string> CredentialPaths()
    {
        var custom = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (!string.IsNullOrWhiteSpace(custom))
            foreach (var dir in custom.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                yield return Path.Combine(dir, ".credentials.json");
        yield return Path.Combine(Util.Home, ".claude", ".credentials.json");
    }

    readonly record struct Candidate(string Token, long ExpiresAtMs, string? Plan);

    public async Task<ProviderResult> FetchAsync(CancellationToken ct)
    {
        var candidates = new List<Candidate>();

        // 1. Claude Code CLI credentials.
        foreach (var path in CredentialPaths())
        {
            if (!File.Exists(path)) continue;
            try
            {
                using var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(path, ct));
                if (doc.RootElement.Prop("claudeAiOauth") is { } oauth && oauth.Str("accessToken") is { } tok)
                    candidates.Add(new Candidate(tok, (long)(oauth.Num("expiresAt") ?? 0),
                        PlanName(oauth.Str("rateLimitTier"), oauth.Str("subscriptionType"))));
            }
            catch (JsonException) { }
        }

        // 2. Claude desktop app's locally-stored sign-in.
        if (ClaudeDesktop.TryReadActiveAccount() is { } acct)
            candidates.Add(new Candidate(acct.Token, acct.ExpiresAtMs, PlanName(acct.Tier, acct.Subscription)));

        if (candidates.Count == 0)
            return ProviderResult.Fail(Name, "Not signed in — open the Claude app, or log in to Claude Code");

        var anyExpired = false;
        foreach (var c in candidates)
        {
            var (status, result) = await QueryAsync(c.Token, ct);
            if (result != null) { result.Plan ??= c.Plan; return result; }
            if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                if (c.ExpiresAtMs > 0 && DateTimeOffset.FromUnixTimeMilliseconds(c.ExpiresAtMs) < DateTimeOffset.UtcNow) anyExpired = true;
                continue; // a different sign-in might still work
            }
            return ProviderResult.Fail(Name, $"Usage API returned HTTP {(int)status}");
        }
        return ProviderResult.Fail(Name, anyExpired
            ? "Sign-in expired — open the Claude app or Claude Code to refresh it"
            : "Claude rejected the sign-in — open the Claude app, or log in again");
    }

    static async Task<(HttpStatusCode Status, ProviderResult? Result)> QueryAsync(string token, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, UsageUrl);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.TryAddWithoutValidation("anthropic-beta", "oauth-2025-04-20");
        req.Headers.TryAddWithoutValidation("User-Agent", Util.UserAgent);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var res = await Util.Web.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) return (res.StatusCode, null);
        using var body = JsonDocument.Parse(await res.Content.ReadAsByteArrayAsync(ct));
        return (res.StatusCode, Parse(body.RootElement));
    }

    public static ProviderResult Parse(JsonElement root)
    {
        var r = new ProviderResult { Name = "Claude" };
        var seen = new HashSet<string>();
        foreach (var (key, label) in Known)
        {
            seen.Add(key);
            if (root.Prop(key) is { } w && ToWindow(w, label) is { } q) r.Windows.Add(q);
        }
        if (root.ValueKind == JsonValueKind.Object)
            foreach (var p in root.EnumerateObject())
            {
                if (seen.Contains(p.Name) || p.Name == "extra_usage") continue;
                if (ToWindow(p.Value, Util.Humanize(p.Name)) is { } q) r.Windows.Add(q);
            }
        if (root.Prop("extra_usage") is { } extra && extra.Prop("is_enabled") is { ValueKind: JsonValueKind.True }
            && extra.Num("utilization") is { } util)
            r.Windows.Add(new QuotaWindow("Extra usage (monthly)", Math.Clamp(util, 0, 100), null));
        if (r.Windows.Count == 0) r.Error = "No limits reported for this account";
        return r;
    }

    static QuotaWindow? ToWindow(JsonElement w, string label)
    {
        if (w.ValueKind != JsonValueKind.Object || w.Num("utilization") is not { } used) return null;
        return new QuotaWindow(label, Math.Clamp(used, 0, 100), w.Time("resets_at"));
    }

    static string? PlanName(string? tier, string? subscription)
    {
        // e.g. "default_claude_max_5x" -> "Max 5x"
        if (tier != null)
        {
            var t = tier.ToLowerInvariant();
            if (t.Contains("max_20x")) return "Max 20x";
            if (t.Contains("max_5x")) return "Max 5x";
            if (t.Contains("max")) return "Max";
        }
        return subscription switch
        {
            null or "" => null,
            "pro" => "Pro",
            "max" => "Max",
            "team" => "Team",
            "enterprise" => "Enterprise",
            _ => Util.Humanize(subscription),
        };
    }
}
