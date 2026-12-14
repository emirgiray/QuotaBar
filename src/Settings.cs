using Microsoft.Win32;

namespace QuotaBar;

/// <summary>Tiny settings store in HKCU\Software\QuotaBar. Holds no credentials.</summary>
internal static class Settings
{
    const string Key = @"Software\QuotaBar";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool IsHidden(string provider) =>
        Registry.CurrentUser.OpenSubKey(Key)?.GetValue("Hide" + provider) is int v && v != 0;

    public static void SetHidden(string provider, bool hidden)
    {
        using var k = Registry.CurrentUser.CreateSubKey(Key);
        k.SetValue("Hide" + provider, hidden ? 1 : 0, RegistryValueKind.DWord);
    }

    public static int RefreshMinutes
    {
        get => Registry.CurrentUser.OpenSubKey(Key)?.GetValue("RefreshMinutes") is int v && v is >= 1 and <= 60 ? v : 2;
        set { using var k = Registry.CurrentUser.CreateSubKey(Key); k.SetValue("RefreshMinutes", value, RegistryValueKind.DWord); }
    }

    public static bool StartWithWindows
    {
        get => Registry.CurrentUser.OpenSubKey(RunKey)?.GetValue("QuotaBar") is string;
        set
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value && Environment.ProcessPath is { } exe) k.SetValue("QuotaBar", $"\"{exe}\"");
            else k.DeleteValue("QuotaBar", false);
        }
    }

    /// <summary>Hide any window that is at 100% left / not yet used.</summary>
    public static bool HideFull
    {
        get => Registry.CurrentUser.OpenSubKey(Key)?.GetValue("HideFull") is int v && v != 0;
        set { using var k = Registry.CurrentUser.CreateSubKey(Key); k.SetValue("HideFull", value ? 1 : 0, RegistryValueKind.DWord); }
    }

    // --- Per-window (per-model) visibility, stored as a newline-separated list of "provider\u0001label" keys. ---

    const char Sep = '\u0001';

    static string WindowKey(string provider, string label) => provider + Sep + label;

    static HashSet<string> HiddenWindowSet()
    {
        var raw = Registry.CurrentUser.OpenSubKey(Key)?.GetValue("HiddenWindows") as string ?? "";
        return new HashSet<string>(raw.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    public static bool IsWindowHidden(string provider, string label) =>
        HiddenWindowSet().Contains(WindowKey(provider, label));

    public static void SetWindowHidden(string provider, string label, bool hidden)
    {
        var set = HiddenWindowSet();
        if (hidden) set.Add(WindowKey(provider, label));
        else set.Remove(WindowKey(provider, label));
        using var k = Registry.CurrentUser.CreateSubKey(Key);
        k.SetValue("HiddenWindows", string.Join('\n', set), RegistryValueKind.String);
    }
}
