using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace QuotaBar.Providers;

/// <summary>
/// Claude (Pro / Max) subscription limits.
/// Reads the OAuth token that Claude Code keeps in ~/.claude/.credentials.json (or $CLAUDE_CONFIG_DIR)
/// and asks Anthropic's usage endpoint for the 5-hour and weekly windows. The token is only ever sent
/// to api.anthropic.com and is never stored, logged or refreshed by QuotaBar.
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

    public async Task<ProviderResult> FetchAsync(CancellationToken ct)
    {
        string? token = null, plan = null;
        long expiresAt = 0;
        foreach (var path in CredentialPaths())
        {
            if (!File.Exists(path)) continue;
            using var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(path, ct));
            if (doc.RootElement.Prop("claudeAiOauth") is not { } oauth) continue;
            token = oauth.Str("accessToken");
            expiresAt = (long)(oauth.Num("expiresAt") ?? 0);
            plan = PlanName(oauth.Str("rateLimitTier"), oauth.Str("subscriptionType"));
            if (token != null) break;
        }
        if (token == null)
            return ProviderResult.Fail(Name, "Not signed in — log in to Claude Code once");

        using var req = new HttpRequestMessage(HttpMethod.Get, UsageUrl);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.TryAddWithoutValidation("anthropic-beta", "oauth-2025-04-20");
        req.Headers.TryAddWithoutValidation("User-Agent", Util.UserAgent);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var res = await Util.Web.SendAsync(req, ct);
        if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            var expired = expiresAt > 0 && DateTimeOffset.FromUnixTimeMilliseconds(expiresAt) < DateTimeOffset.UtcNow;
            return ProviderResult.Fail(Name, expired
                ? "Sign-in expired — open Claude Code once to refresh it"
                : "Claude rejected the token — log in to Claude Code again");
        }
        if (!res.IsSuccessStatusCode)
            return ProviderResult.Fail(Name, $"Usage API returned HTTP {(int)res.StatusCode}");

        using var body = JsonDocument.Parse(await res.Content.ReadAsByteArrayAsync(ct));
        var result = Parse(body.RootElement);
        result.Plan ??= plan;
        return result;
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
