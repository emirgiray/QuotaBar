using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace QuotaBar.Providers;

/// <summary>
/// Google Antigravity model quotas.
/// While Antigravity is running, its local language server writes ~/.gemini/antigravity/daemon/hub_PORT.json
/// with the local port and a per-session CSRF token. QuotaBar asks that server (on 127.0.0.1 only) for the
/// user status, which includes remaining quota and reset time per model. Nothing leaves your machine.
/// </summary>
public sealed class AntigravityProvider : IProvider
{
    public string Name => "Antigravity";
    const string Endpoint = "/exa.language_server_pb.LanguageServerService/GetUserStatus";

    static string DaemonDir => Path.Combine(Util.Home, ".gemini", "antigravity", "daemon");

    public async Task<ProviderResult> FetchAsync(CancellationToken ct)
    {
        if (!Directory.Exists(DaemonDir))
            return ProviderResult.Fail(Name, "Antigravity not found");

        var candidates = new DirectoryInfo(DaemonDir).GetFiles("hub_*.json")
            .OrderByDescending(f => f.LastWriteTimeUtc);
        foreach (var file in candidates)
        {
            int pid, port; string? csrf;
            try
            {
                using var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(file.FullName, ct));
                var root = doc.RootElement;
                pid = (int)(root.Num("pid") ?? 0);
                port = (int)(root.Num("httpPort") ?? 0);
                csrf = root.Str("csrfToken");
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { continue; }
            if (port <= 0 || csrf == null || !IsAlive(pid)) continue;

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}{Endpoint}")
                {
                    Content = new StringContent("{\"metadata\":{\"ideName\":\"antigravity\",\"extensionName\":\"antigravity\",\"locale\":\"en\"}}",
                                                Encoding.UTF8, "application/json"),
                };
                req.Headers.TryAddWithoutValidation("X-Codeium-Csrf-Token", csrf);
                req.Headers.TryAddWithoutValidation("Connect-Protocol-Version", "1");
                using var res = await Util.Local.SendAsync(req, ct);
                if (!res.IsSuccessStatusCode) continue;
                using var body = JsonDocument.Parse(await res.Content.ReadAsByteArrayAsync(ct));
                return Parse(body.RootElement);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException) { }
        }
        return ProviderResult.Fail(Name, "Antigravity isn't running — open it to see quotas");
    }

    static bool IsAlive(int pid)
    {
        if (pid <= 0) return false;
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch { return false; }
    }

    public static ProviderResult Parse(JsonElement root)
    {
        var status = root.Prop("userStatus") ?? root;
        var r = new ProviderResult
        {
            Name = "Antigravity",
            Plan = status.Prop("userTier")?.Str("name") ?? status.Prop("planStatus")?.Prop("planInfo")?.Str("planName"),
        };

        // Group "Gemini 4 Neon (High)", "Gemini 4 Neon (Low)", ... into one "Gemini 4 Neon" row,
        // keeping the most-used variant and its reset time.
        var order = new List<string>();
        var groups = new Dictionary<string, (double used, DateTimeOffset? reset)>();
        if (status.Prop("cascadeModelConfigData")?.Prop("clientModelConfigs") is { ValueKind: JsonValueKind.Array } models)
            foreach (var m in models.EnumerateArray())
            {
                if (m.Prop("quotaInfo") is not { } q) continue;
                var label = m.Str("label") ?? m.Str("modelId") ?? "Model";
                var family = Family(label);
                var used = (1 - Math.Clamp(q.Num("remainingFraction") ?? 0, 0, 1)) * 100; // missing fraction = exhausted
                // An untouched quota reports "now + window" as its reset time; that countdown is meaningless.
                var reset = used <= 0 ? null : q.Time("resetTime");
                if (!groups.TryGetValue(family, out var g)) { order.Add(family); groups[family] = (used, reset); continue; }
                if (used > g.used || (used == g.used && reset < g.reset)) groups[family] = (used, reset ?? g.reset);
            }
        foreach (var f in order) r.Windows.Add(new QuotaWindow(f, groups[f].used, groups[f].reset));
        if (r.Windows.Count == 0) r.Error = "No model quotas reported";
        return r;
    }

    static string Family(string label)
    {
        var i = label.LastIndexOf(" (", StringComparison.Ordinal);
        return i > 0 && label.EndsWith(')') ? label[..i] : label;
    }
}
