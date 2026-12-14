using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace QuotaBar.Providers;

/// <summary>
/// OpenAI Codex (ChatGPT plan) limits.
/// Uses the sign-in Codex keeps in ~/.codex/auth.json (or $CODEX_HOME) to read live usage from ChatGPT.
/// If that fails it falls back to the most recent rate-limit snapshot Codex wrote to its session logs.
/// The token is only sent to chatgpt.com and is never stored, logged or refreshed by QuotaBar.
/// </summary>
public sealed class CodexProvider : IProvider
{
    public string Name => "Codex";
    const string UsageUrl = "https://chatgpt.com/backend-api/wham/usage";

    static string CodexHome
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("CODEX_HOME");
            return string.IsNullOrWhiteSpace(env) ? Path.Combine(Util.Home, ".codex") : env;
        }
    }

    public async Task<ProviderResult> FetchAsync(CancellationToken ct)
    {
        var home = CodexHome;
        if (!Directory.Exists(home))
            return ProviderResult.Fail(Name, "Codex not found — sign in to Codex first");

        string? liveError;
        try
        {
            var live = await FetchLiveAsync(Path.Combine(home, "auth.json"), ct);
            if (live.Error == null) return live;
            liveError = live.Error;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            liveError = "Couldn't reach ChatGPT";
        }

        var local = ReadLatestSessionSnapshot(Path.Combine(home, "sessions"));
        if (local != null)
        {
            local.Note = "from last Codex session (" + liveError + ")";
            return local;
        }
        return ProviderResult.Fail(Name, liveError ?? "No usage data yet");
    }

    async Task<ProviderResult> FetchLiveAsync(string authPath, CancellationToken ct)
    {
        if (!File.Exists(authPath)) return ProviderResult.Fail(Name, "Not signed in to Codex");
        string? token, account;
        using (var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(authPath, ct)))
        {
            var tokens = doc.RootElement.Prop("tokens");
            token = tokens?.Str("access_token");
            account = tokens?.Str("account_id");
        }
        if (token == null) return ProviderResult.Fail(Name, "Codex uses an API key, not a ChatGPT plan");

        using var req = new HttpRequestMessage(HttpMethod.Get, UsageUrl);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (account != null) req.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", account);
        req.Headers.TryAddWithoutValidation("User-Agent", Util.UserAgent);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var res = await Util.Web.SendAsync(req, ct);
        if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return ProviderResult.Fail(Name, "Sign-in expired — open Codex once to refresh it");
        if (!res.IsSuccessStatusCode)
            return ProviderResult.Fail(Name, $"Usage API returned HTTP {(int)res.StatusCode}");

        using var body = JsonDocument.Parse(await res.Content.ReadAsByteArrayAsync(ct));
        return ParseLive(body.RootElement);
    }

    public static ProviderResult ParseLive(JsonElement root)
    {
        var r = new ProviderResult { Name = "Codex", Plan = PlanName(root.Str("plan_type")) };
        AddLimit(r, root.Prop("rate_limit"), null);
        AddLimit(r, root.Prop("code_review_rate_limit"), "Code review");
        if (root.Prop("additional_rate_limits") is { ValueKind: JsonValueKind.Array } extra)
            foreach (var item in extra.EnumerateArray())
            {
                var name = item.Str("limit_name") ?? item.Str("metered_feature") ?? "Extra";
                AddLimit(r, item.Prop("rate_limit") ?? item, Util.Humanize(name));
            }
        if (r.Windows.Count == 0) r.Error = "No limits reported for this account";
        return r;
    }

    static void AddLimit(ProviderResult r, JsonElement? limit, string? prefix)
    {
        if (limit is not { } l) return;
        foreach (var key in new[] { "primary_window", "secondary_window" })
        {
            if (l.Prop(key) is not { } w || w.Num("used_percent") is not { } used) continue;
            var secs = w.Num("limit_window_seconds") ?? 0;
            var label = secs > 0 ? Util.WindowLabel(secs) : (key == "primary_window" ? "Primary" : "Secondary");
            var reset = w.Time("reset_at");
            if (reset == null && w.Num("reset_after_seconds") is { } after)
                reset = DateTimeOffset.Now.AddSeconds(after);
            r.Windows.Add(new QuotaWindow(prefix == null ? label : $"{prefix} · {label}", Math.Clamp(used, 0, 100), reset));
        }
    }

    /// <summary>Codex logs "token_count" events that include a rate_limits snapshot. Use the newest one.</summary>
    internal static ProviderResult? ReadLatestSessionSnapshot(string sessionsDir)
    {
        try
        {
            if (!Directory.Exists(sessionsDir)) return null;
            var newest = new DirectoryInfo(sessionsDir)
                .EnumerateFiles("*.jsonl", SearchOption.AllDirectories)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(3);
            foreach (var file in newest)
            {
                var line = LastLineContaining(file.FullName, "\"rate_limits\"");
                if (line == null) continue;
                using var doc = JsonDocument.Parse(line);
                if (FindProperty(doc.RootElement, "rate_limits", 0) is not { } rl) continue;
                var r = new ProviderResult { Name = "Codex", Plan = PlanName(rl.Str("plan_type")), FetchedAt = file.LastWriteTime };
                foreach (var key in new[] { "primary", "secondary" })
                {
                    if (rl.Prop(key) is not { } w || w.Num("used_percent") is not { } used) continue;
                    var reset = w.Time("resets_at");
                    // If the window already reset since the log was written, usage is back to 0.
                    if (reset is { } at && at < DateTimeOffset.Now) { used = 0; reset = null; }
                    var mins = w.Num("window_minutes") ?? 0;
                    r.Windows.Add(new QuotaWindow(mins > 0 ? Util.WindowLabel(mins * 60) : Util.Humanize(key), Math.Clamp(used, 0, 100), reset));
                }
                if (r.Windows.Count > 0) return r;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return null;
    }

    static JsonElement? FindProperty(JsonElement e, string name, int depth)
    {
        if (depth > 6) return null;
        if (e.ValueKind == JsonValueKind.Object)
            foreach (var p in e.EnumerateObject())
            {
                if (p.Name == name && p.Value.ValueKind == JsonValueKind.Object) return p.Value;
                if (FindProperty(p.Value, name, depth + 1) is { } found) return found;
            }
        return null;
    }

    /// <summary>Reads only the tail of a (possibly large) log file.</summary>
    static string? LastLineContaining(string path, string needle)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var len = Math.Min(fs.Length, 512 * 1024);
        fs.Seek(-len, SeekOrigin.End);
        var buf = new byte[len];
        fs.ReadExactly(buf);
        var text = Encoding.UTF8.GetString(buf);
        var lines = text.Split('\n');
        for (var i = lines.Length - 1; i >= 1; i--) // index 0 may be a partial line
            if (lines[i].Contains(needle, StringComparison.Ordinal)) return lines[i];
        return null;
    }

    static string? PlanName(string? plan) => plan switch
    {
        null or "" => null,
        "plus" => "Plus",
        "pro" => "Pro",
        "prolite" => "Pro Lite",
        "team" => "Team",
        "business" => "Business",
        "enterprise" => "Enterprise",
        "edu" => "Edu",
        "free" => "Free",
        _ => Util.Humanize(plan),
    };
}
