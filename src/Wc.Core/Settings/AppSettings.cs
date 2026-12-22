using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wc.Core.Settings;

/// <summary>User preferences (audit P0-1). Plain JSON in the data folder: nothing secret
/// lives here - the keep-list only NARROWS what the UI may ask the agent to delete, and
/// the agent re-validates every path against the catalog anyway. The elevated side never
/// reads this file: the UI sends the list with each request.</summary>
public sealed class AppSettings
{
    /// <summary>Absolute paths/prefixes the cleaning engine must never touch.</summary>
    public string[] Exclusions { get; set; } = [];

    /// <summary>Preselect "мимо корзины" on the cleaning page.</summary>
    public bool PermanentDeleteByDefault { get; set; }

    /// <summary>Cleaning rules that were checked last time (ids, not display indexes).</summary>
    public string[] RememberedCleanRules { get; set; } = [];

    /// <summary>P1-7: closing the window hides it to the tray instead of exiting.</summary>
    // Earlier builds saved true even if the user never opted in. Do not inherit that flag.
    [JsonPropertyName("minimizeToTrayOptIn")]
    public bool MinimizeToTray { get; set; }

    public bool ShouldStartInTray(bool requestedByCommandLine) =>
        requestedByCommandLine && MinimizeToTray;

    public bool ShouldHideOnClose(bool userClosing, bool exitingFromTray) =>
        userClosing && !exitingFromTray && MinimizeToTray;

    /// <summary>P1-7: HKCU Run entry (own switch, see <see cref="AutoStart"/>).</summary>
    public bool StartWithWindows { get; set; }

    /// <summary>P1-7: remind about overdue maintenance every N days; 0 = never.</summary>
    public int ReminderDays { get; set; }

    /// <summary>P1-8: interface language, "ru" (source language) or "en".</summary>
    public string Language { get; set; } = "ru";

    public bool DarkTheme { get; set; }

    public bool AdvancedMode { get; set; }
    /// <summary>P2-1c: write plaintext full paths into deletion-audit.jsonl (off by default).</summary>
    public bool IncludeFullPathsInAudit { get; set; }
    public Guid? PrivacyProfileSession { get; set; }
    public string[] ExcludedPackageUpdates { get; set; } = [];

    /// <summary>First time the settings file was created: the reminder baseline before
    /// the user has ever run a maintenance action.</summary>
    public DateTime? InstalledUtc { get; set; }

    /// <summary>Last successful maintenance (clean/recycle/DNS/catalog batch).</summary>
    public DateTime? LastMaintenanceUtc { get; set; }

    public AppSettings Normalized() => new()
    {
        Exclusions = CleanPaths(Exclusions),
        PermanentDeleteByDefault = PermanentDeleteByDefault,
        RememberedCleanRules = CleanIds(RememberedCleanRules),
        MinimizeToTray = MinimizeToTray,
        StartWithWindows = StartWithWindows,
        ReminderDays = MaintenanceReminder.NormalizeDays(ReminderDays),
        Language = Localization.Loc.Code(Localization.Loc.Parse(Language)),
        DarkTheme = DarkTheme,
        AdvancedMode = AdvancedMode,
        IncludeFullPathsInAudit = IncludeFullPathsInAudit,
        PrivacyProfileSession = PrivacyProfileSession is { } id && id != Guid.Empty ? id : null,
        ExcludedPackageUpdates = CleanIds(ExcludedPackageUpdates),
        InstalledUtc = InstalledUtc,
        LastMaintenanceUtc = LastMaintenanceUtc,
    };

    private static string[] CleanPaths(string[]? items) =>
        (items ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Select(s => s.Length > 3 ? Path.TrimEndingDirectorySeparator(s) : s)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(200)
            .ToArray();

    private static string[] CleanIds(string[]? items) =>
        (items ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s) && s.Length <= 200)
            .Select(s => s.Trim())
            .Distinct(StringComparer.Ordinal)
            .Take(1000)
            .ToArray();
}

/// <summary>Load/save of <see cref="AppSettings"/>. Corrupt file never blocks the app:
/// defaults are used and the broken copy is kept next to it for inspection.</summary>
public static class SettingsStore
{
    public const string FileName = "settings.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static string FilePath(string? root = null) =>
        Path.Combine(root ?? WcPaths.DefaultRoot, FileName);

    public static AppSettings Load(string? root = null)
    {
        var path = FilePath(root);
        try
        {
            if (!File.Exists(path)) return new AppSettings();
            var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOptions);
            return (loaded ?? new AppSettings()).Normalized();
        }
        catch
        {
            try { File.Copy(path, path + ".broken", overwrite: true); } catch { /* best effort */ }
            return new AppSettings();
        }
    }

    public static void Save(AppSettings settings, string? root = null)
    {
        var path = FilePath(root);
        Platform.SafeFileOps.WriteAllTextNoFollow(path, JsonSerializer.Serialize(settings.Normalized(), JsonOptions));
    }
}
