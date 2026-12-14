#:project ../QuotaBar.csproj
#:property TargetFramework=net10.0-windows
#:property PublishAot=false
// Quick parser checks with sample payloads (no network, no credentials):  dotnet run tests/ParserTests.cs
using System.Text.Json;
using QuotaBar.Providers;

var failures = 0;
void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) failures++; }

var claude = ClaudeProvider.Parse(JsonDocument.Parse("""
{"five_hour":{"utilization":42.0,"resets_at":"2030-01-01T10:00:00+00:00"},
 "seven_day":{"utilization":13.5,"resets_at":"2030-01-05T10:00:00+00:00"},
 "seven_day_opus":{"utilization":0.0,"resets_at":null},
 "seven_day_oauth_apps":null,
 "extra_usage":{"is_enabled":false,"monthly_limit":null,"used_credits":null,"utilization":null}}
""").RootElement);
Check(claude.Error == null, "claude: no error");
Check(claude.Windows.Count == 3, $"claude: 3 windows (got {claude.Windows.Count})");
Check(claude.Windows[0] is { Label: "5-hour", UsedPercent: 42 } && claude.Windows[0].ResetsAt != null, "claude: 5-hour window");
Check(claude.Windows[1] is { Label: "Weekly", UsedPercent: 13.5 }, "claude: weekly window");
Check(claude.Windows[2] is { Label: "Weekly · Opus", ResetsAt: null }, "claude: opus window");

var codex = CodexProvider.ParseLive(JsonDocument.Parse("""
{"plan_type":"plus","rate_limit":{"primary_window":{"used_percent":20,"limit_window_seconds":18000,"reset_at":1893456000},
 "secondary_window":{"used_percent":55,"limit_window_seconds":604800,"reset_after_seconds":3600}}}
""").RootElement);
Check(codex.Plan == "Plus", "codex: plan");
Check(codex.Windows.Count == 2 && codex.Windows[0].Label == "5-hour" && codex.Windows[1].Label == "Weekly", "codex: 5-hour + weekly");
Check(codex.Windows[1].RemainingPercent == 45 && codex.Windows[1].ResetsAt != null, "codex: weekly remaining + reset");

var ag = AntigravityProvider.Parse(JsonDocument.Parse("""
{"userStatus":{"userTier":{"name":"Google AI Pro"},"cascadeModelConfigData":{"clientModelConfigs":[
 {"label":"Model A (High)","quotaInfo":{"remainingFraction":0.4,"resetTime":"2030-01-01T10:00:00Z"}},
 {"label":"Model A (Low)","quotaInfo":{"remainingFraction":0.9,"resetTime":"2030-01-01T10:00:00Z"}},
 {"label":"Model B","quotaInfo":{"remainingFraction":1,"resetTime":"2030-01-01T10:00:00Z"}},
 {"label":"Model C","quotaInfo":{"resetTime":"2030-01-01T10:00:00Z"}}]}}}
""").RootElement);
Check(ag.Plan == "Google AI Pro", "antigravity: plan");
Check(ag.Windows.Count == 3 && ag.Windows[0].Label == "Model A" && Math.Abs(ag.Windows[0].UsedPercent - 60) < 0.01, "antigravity: grouped by family, worst variant");
Check(ag.Windows[1].ResetsAt == null, "antigravity: untouched quota has no countdown");
Check(ag.Windows[2].UsedPercent == 100, "antigravity: missing fraction = exhausted");

return failures == 0 ? 0 : 1;
