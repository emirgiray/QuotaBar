using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace QuotaBar.Providers;

/// <summary>
/// Reads the OAuth sign-in that the Claude desktop app stores locally, so the Claude card works
/// without a separate Claude Code CLI login.
///
/// The app keeps tokens in %LOCALAPPDATA%\Claude-Data\claude_*\config.json, encrypted with AES-GCM
/// under a master key that is itself protected by Windows DPAPI — so it only ever unlocks for the
/// signed-in Windows user, on this machine. (This is the same scheme Chromium/Electron apps use.)
/// Nothing is written or sent anywhere here: the token is returned in memory for one usage call.
/// </summary>
internal static partial class ClaudeDesktop
{
    internal readonly record struct Account(string Token, long ExpiresAtMs, string? Tier, string? Subscription, double ProfileReadAt);

    /// <summary>Returns the most recently used, preferably unexpired account, or null if none can be read.</summary>
    public static Account? TryReadActiveAccount()
    {
        try
        {
            var dir = FindDataDir();
            if (dir == null) return null;
            var key = ReadMasterKey(dir);
            if (key == null) return null;
            var cacheB64 = ConfigValue(Path.Combine(dir, "config.json"), "oauth:tokenCacheV2")
                        ?? ConfigValue(Path.Combine(dir, "config.json"), "oauth:tokenCache");
            if (cacheB64 == null) return null;
            var json = DecryptV10(Convert.FromBase64String(cacheB64), key);
            if (json == null) return null;

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            Account? best = null;
            // Top-level keys look like "acct:<uuid>" -> { token, expiresAt, rateLimitTier, subscriptionType, profileReadAt, ... }
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (!p.Name.StartsWith("acct:", StringComparison.Ordinal) || p.Value.ValueKind != JsonValueKind.Object) continue;
                if (p.Value.Str("token") is not { } tok) continue;
                var acct = new Account(tok, (long)(p.Value.Num("expiresAt") ?? 0),
                    p.Value.Str("rateLimitTier"), p.Value.Str("subscriptionType"), p.Value.Num("profileReadAt") ?? 0);
                if (best is not { } b || Better(acct, b)) best = acct;
            }
            return best;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or FormatException or CryptographicException)
        {
            return null;
        }
    }

    static bool Better(Account a, Account b)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        bool aLive = a.ExpiresAtMs > now, bLive = b.ExpiresAtMs > now;
        if (aLive != bLive) return aLive;                 // a live token beats an expired one
        return a.ProfileReadAt > b.ProfileReadAt;         // otherwise the most recently used account
    }

    static string? FindDataDir()
    {
        var baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Claude-Data");
        if (!Directory.Exists(baseDir)) return null;
        foreach (var dir in Directory.EnumerateDirectories(baseDir, "claude_*"))
            if (File.Exists(Path.Combine(dir, "Local State")) && File.Exists(Path.Combine(dir, "config.json")))
                return dir;
        return null;
    }

    static byte[]? ReadMasterKey(string dir)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir, "Local State")));
        if (doc.RootElement.Prop("os_crypt")?.Str("encrypted_key") is not { } b64) return null;
        var blob = Convert.FromBase64String(b64);
        if (blob.Length <= 5) return null;                // strip the "DPAPI" prefix
        return Unprotect(blob.AsSpan(5).ToArray());
    }

    static string? ConfigValue(string path, string key)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        return doc.RootElement.Str(key);
    }

    /// <summary>Decrypts a Chromium-style "v10" AES-GCM blob: "v10" | 12-byte nonce | ciphertext | 16-byte tag.</summary>
    static string? DecryptV10(byte[] blob, byte[] key)
    {
        const int prefix = 3, nonceLen = 12, tagLen = 16;
        if (blob.Length < prefix + nonceLen + tagLen || blob[0] != (byte)'v') return null;
        var nonce = blob.AsSpan(prefix, nonceLen);
        var ct = blob.AsSpan(prefix + nonceLen, blob.Length - prefix - nonceLen - tagLen);
        var tag = blob.AsSpan(blob.Length - tagLen, tagLen);
        var pt = new byte[ct.Length];
        using var aes = new AesGcm(key, tagLen);
        aes.Decrypt(nonce, ct, tag, pt);
        return Encoding.UTF8.GetString(pt);
    }

    // ---- Windows DPAPI (user scope) ----

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB { public int cbData; public nint pbData; }

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(in DATA_BLOB pDataIn, nint descr, nint entropy, nint reserved, nint prompt, int flags, out DATA_BLOB pDataOut);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint h);

    static byte[]? Unprotect(byte[] data)
    {
        var inPtr = Marshal.AllocHGlobal(data.Length);
        try
        {
            Marshal.Copy(data, 0, inPtr, data.Length);
            var input = new DATA_BLOB { cbData = data.Length, pbData = inPtr };
            if (!CryptUnprotectData(in input, 0, 0, 0, 0, 0, out var output)) return null;
            try
            {
                var result = new byte[output.cbData];
                Marshal.Copy(output.pbData, result, 0, output.cbData);
                return result;
            }
            finally { LocalFree(output.pbData); }
        }
        finally { Marshal.FreeHGlobal(inPtr); }
    }
}
