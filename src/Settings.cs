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
}
