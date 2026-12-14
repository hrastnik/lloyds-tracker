using Microsoft.Win32;

namespace LloydsTracker;

/// <summary>Launch-at-login via the per-user Run registry key — the Windows
/// counterpart to macOS SMAppService. No admin rights required.</summary>
internal static class LaunchAtLogin
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    /// <summary>Where Windows keeps the on/off switch from Task Manager → Startup apps and
    /// Settings → Apps → Startup. A missing value means enabled.</summary>
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ValueName = "LloydsTracker";
    /// <summary>Marks a launch from the Run key (see TrayApplicationContext — tray icon at login).</summary>
    public const string AutostartArg = "--autostart";

    /// <summary>Path to the running executable (the single-file host on a published build).</summary>
    private static string ExecutablePath
        => Environment.ProcessPath ?? System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName ?? "";

    private static string Command(string exe) => $"\"{exe}\" {AutostartArg}";

    private static string? RegisteredCommand()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
        return key?.GetValue(ValueName) as string;
    }

    public static bool IsEnabled() => !string.IsNullOrEmpty(RegisteredCommand());

    /// <summary>Applies the desired state. Returns null on success, or a Croatian
    /// error message for the settings UI (mirrors launchAtLoginStatus). Turning it on also
    /// clears a "Disabled" from Task Manager — the user just asked for it here.</summary>
    public static string? Apply(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(RunKey);
            if (key is null) return "Greška: ne mogu otvoriti registry ključ za pokretanje.";

            if (enabled)
            {
                string exe = ExecutablePath;
                if (string.IsNullOrEmpty(exe))
                    return "Greška: ne mogu odrediti putanju aplikacije.";
                key.SetValue(ValueName, Command(exe));
                using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey, writable: true);
                approved?.DeleteValue(ValueName, throwOnMissingValue: false);
            }
            else
            {
                if (key.GetValue(ValueName) is not null) key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
            return null;
        }
        catch (Exception ex)
        {
            return $"Greška: {ex.Message}";
        }
    }

    /// <summary>At every launch: the Run value holds the exe's path from the moment the option was
    /// turned on — after the .exe is moved or a new version is downloaded elsewhere (e.g.
    /// "LloydsTracker (1).exe") it points at the old file, and Windows silently starts nothing.
    /// So the value is rewritten to this exe whenever it differs (and removed if the setting is
    /// off). A switch turned off in Task Manager is the user's choice — it's only reported.</summary>
    public static string? Sync(bool enabled)
    {
        try
        {
            if (enabled)
            {
                string exe = ExecutablePath;
                if (!string.IsNullOrEmpty(exe)
                    && !string.Equals(RegisteredCommand(), Command(exe), StringComparison.OrdinalIgnoreCase))
                {
                    using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true)
                                    ?? Registry.CurrentUser.CreateSubKey(RunKey);
                    key?.SetValue(ValueName, Command(exe));
                }
                return IsDisabledBySystem()
                    ? "Windows je isključio pokretanje ove aplikacije (Upravitelj zadataka → Aplikacije pri pokretanju). Isključi i ponovno uključi ovu opciju da ga vratiš."
                    : null;
            }
            return IsEnabled() ? Apply(false) : null;
        }
        catch (Exception ex)
        {
            return $"Greška: {ex.Message}";
        }
    }

    /// <summary>StartupApproved value: 12 bytes, the first one even = enabled, odd = disabled.</summary>
    private static bool IsDisabledBySystem()
    {
        using var key = Registry.CurrentUser.OpenSubKey(ApprovedKey, writable: false);
        return key?.GetValue(ValueName) is byte[] { Length: > 0 } data && (data[0] & 1) == 1;
    }
}
