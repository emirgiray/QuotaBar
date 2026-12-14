using System.Globalization;
using System.Net;
using System.Text.Json;

namespace QuotaBar;

internal static class Util
{
    public const string UserAgent = "QuotaBar/0.1";

    /// <summary>Client for remote APIs (honours the system proxy).</summary>
    public static readonly HttpClient Web = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
        AutomaticDecompression = DecompressionMethods.All,
    })
    { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>Client for 127.0.0.1 services (never goes through a proxy).</summary>
    public static readonly HttpClient Local = new(new SocketsHttpHandler
    {
        UseProxy = false,
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(10),
    })
    { Timeout = TimeSpan.FromSeconds(5) };

    public static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static JsonElement? Prop(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    public static string? Str(this JsonElement e, string name) =>
        e.Prop(name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    public static double? Num(this JsonElement e, string name)
    {
        if (e.Prop(name) is not { } v) return null;
        if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
        if (v.ValueKind == JsonValueKind.String &&
            double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return null;
    }

    public static DateTimeOffset? Time(this JsonElement e, string name)
    {
        if (e.Prop(name) is not { } v) return null;
        if (v.ValueKind == JsonValueKind.Number)
        {
            var n = v.GetDouble();
            if (n <= 0) return null;
            return n > 1e11 ? DateTimeOffset.FromUnixTimeMilliseconds((long)n) : DateTimeOffset.FromUnixTimeSeconds((long)n);
        }
        if (v.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(v.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)) return t;
        return null;
    }

    /// <summary>Turns "seven_day_opus" into "Seven day opus".</summary>
    public static string Humanize(string key)
    {
        var s = key.Replace('_', ' ').Replace('-', ' ').Trim();
        return s.Length == 0 ? key : char.ToUpperInvariant(s[0]) + s[1..];
    }

    public static string WindowLabel(double seconds) => seconds switch
    {
        >= 17000 and <= 19000 => "5-hour",
        >= 86000 and <= 87000 => "Daily",
        >= 600000 and <= 610000 => "Weekly",
        >= 2_500_000 and <= 2_700_000 => "Monthly",
        >= 86400 => $"{Math.Round(seconds / 86400)}-day",
        >= 3600 => $"{Math.Round(seconds / 3600)}-hour",
        _ => $"{Math.Round(seconds / 60)}-min",
    };

    public static string Duration(TimeSpan d)
    {
        if (d.TotalDays >= 1) return $"{(int)d.TotalDays}d {d.Hours}h";
        if (d.TotalHours >= 1) return $"{(int)d.TotalHours}h {d.Minutes}m";
        return $"{Math.Max(1, (int)Math.Ceiling(d.TotalMinutes))}m";
    }

    public static string ResetText(QuotaWindow w)
    {
        var used = $"{Math.Round(w.UsedPercent)}% used";
        if (w.ResetsAt is not { } at) return w.UsedPercent <= 0 ? "Not used yet" : used;
        var d = at - DateTimeOffset.Now;
        if (d <= TimeSpan.Zero) return used + " · reset due";
        var local = at.ToLocalTime();
        var when = local.Date == DateTime.Today ? local.ToString("HH:mm", CultureInfo.InvariantCulture)
                                                : local.ToString("ddd HH:mm", CultureInfo.InvariantCulture);
        return $"{used} · resets in {Duration(d)} ({when})";
    }
}
