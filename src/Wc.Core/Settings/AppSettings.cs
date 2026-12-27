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
    public bool BackgroundChecksEnabled { get; set; }
    public int BackgroundCheckIntervalHours { get; set; } = 24;
    public int LowDiskWarningPercent { get; set; } = 10;
    public DateTime? LastBackgroundCheckUtc { get; set; }

    /// <summary>W0 (plan v2): explicit opt-in switches for riskier capabilities. Safe defaults:
    /// the widget and CLI are on, anything that writes Windows Update / wipes / DISM features
    /// is off until the user enables it.</summary>
    public FeatureFlagsSettings FeatureFlags { get; set; } = new();

    /// <summary>W1: OptiBox Pulse widget preferences.</summary>
    public WidgetSettings Widget { get; set; } = new();

    /// <summary>W6: scheduled maintenance preferences (opt-in).</summary>
    public bool ScheduledMaintenanceEnabled { get; set; }
    public int ScheduledMaintenanceHour { get; set; } = 12;
    /// <summary>W6: run every N days (1 = daily, max 7).</summary>
    public int ScheduledMaintenanceDays { get; set; } = 1;
    public string ScheduledMaintenancePreset { get; set; } = "safe";
    /// <summary>W6: last scheduled-run result the user was already notified about.</summary>
    public DateTime? LastNotifiedMaintenanceUtc { get; set; }
    public bool NotifyLowDisk { get; set; } = true;
    public bool NotifyUpdates { get; set; } = true;
    /// <summary>F13: Smart Clean cache threshold notification in MB (0 = disabled, notification only).</summary>
    public int CacheAlertThresholdMb { get; set; }
    public DateTime? LastCacheAlertUtc { get; set; }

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
        BackgroundChecksEnabled = BackgroundChecksEnabled,
        BackgroundCheckIntervalHours = Math.Clamp(BackgroundCheckIntervalHours, 1, 168),
        LowDiskWarningPercent = Math.Clamp(LowDiskWarningPercent, 1, 50),
        LastBackgroundCheckUtc = LastBackgroundCheckUtc,
        FeatureFlags = (FeatureFlags ?? new FeatureFlagsSettings()).Normalized(),
        Widget = (Widget ?? new WidgetSettings()).Normalized(),
        ScheduledMaintenanceEnabled = ScheduledMaintenanceEnabled && FeatureFlags?.EnableCli != false,
        ScheduledMaintenanceHour = Math.Clamp(ScheduledMaintenanceHour, 0, 23),
        ScheduledMaintenanceDays = Math.Clamp(ScheduledMaintenanceDays, 1, 7),
        ScheduledMaintenancePreset = "safe",
        LastNotifiedMaintenanceUtc = LastNotifiedMaintenanceUtc,
        NotifyLowDisk = NotifyLowDisk,
        NotifyUpdates = NotifyUpdates,
        CacheAlertThresholdMb = Math.Clamp(CacheAlertThresholdMb, 0, 100_000),
        LastCacheAlertUtc = LastCacheAlertUtc,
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

/// <summary>W0: feature flags. Riskier capabilities stay off until the user enables them
/// explicitly from the UI; reading them is always safe.</summary>
public sealed class FeatureFlagsSettings
{
    public bool EnableWidget { get; set; } = true;
    public bool EnableCli { get; set; } = true;
    public bool EnableWindowsUpdateWrites { get; set; }
    public bool EnableSecureWipe { get; set; }
    public bool EnableOptionalFeatures { get; set; }
    /// <summary>W14: sysprep is a disposable-VM-only action; off by default.</summary>
    public bool EnableSysprep { get; set; }
    /// <summary>Plan v3 S6: Focus Session (power plan + task pause + gentle close). Off by default.</summary>
    public bool EnableFocusSession { get; set; }
    /// <summary>Plan v3 S7: Install Snapshot Diff tracking. Off by default.</summary>
    public bool EnableInstallSnapshot { get; set; }

    public FeatureFlagsSettings Normalized() => new()
    {
        EnableWidget = EnableWidget,
        EnableCli = EnableCli,
        EnableWindowsUpdateWrites = EnableWindowsUpdateWrites,
        EnableSecureWipe = EnableSecureWipe,
        EnableOptionalFeatures = EnableOptionalFeatures,
        EnableSysprep = EnableSysprep,
        EnableFocusSession = EnableFocusSession,
        EnableInstallSnapshot = EnableInstallSnapshot,
    };
}

/// <summary>W1: OptiBox Pulse widget. Position is stored as a screen-relative offset so a
/// monitor change does not put the widget off-screen (the widget clamps it on show).</summary>
public sealed class WidgetSettings
{
    public bool Enabled { get; set; }
    /// <summary>mini | compact | expanded</summary>
    public string Mode { get; set; } = "compact";
    public int Opacity { get; set; } = 92;
    public bool TopMost { get; set; } = true;
    public int X { get; set; } = -1;
    public int Y { get; set; } = -1;
    /// <summary>W1: widget hotkey text from the closed list (WidgetHotkeys.Choices).</summary>
    public string Hotkey { get; set; } = Status.WidgetHotkeys.Default;
    /// <summary>W1: hide the widget while a full-screen app is in front.</summary>
    public bool HideFullscreen { get; set; } = true;

    /// <summary>Plan v3 S2: "bar" (two-segment bar) or "donut" (ring + summary).</summary>
    public string RamStyle { get; set; } = "bar";
    public bool ShowCommitBar { get; set; } = true;
    /// <summary>60 or 600 seconds; sampling is 1 Hz so history is capped at 600 points.</summary>
    public int HistoryWindowSeconds { get; set; } = 60;
    /// <summary>Opt-in balloon notification for sustained high RAM/commit (off by default).</summary>
    public bool NotifyHighMemory { get; set; }
    public int HighRamNotifyPercent { get; set; } = 90;
    public int HighCommitNotifyPercent { get; set; } = 92;
    /// <summary>Process image names (no paths) allowed to stay on top in fullscreen.</summary>
    public string[] HideFullscreenWhitelist { get; set; } = [];

    public WidgetSettings Normalized() => new()
    {
        Enabled = Enabled,
        Mode = Mode is "mini" or "compact" or "expanded" ? Mode : "compact",
        Opacity = Math.Clamp(Opacity, 40, 100),
        TopMost = TopMost,
        X = X < -1 ? -1 : X,
        Y = Y < -1 ? -1 : Y,
        Hotkey = Status.WidgetHotkeys.Normalize(Hotkey),
        HideFullscreen = HideFullscreen,
        RamStyle = RamStyle == "donut" ? "donut" : "bar",
        ShowCommitBar = ShowCommitBar,
        HistoryWindowSeconds = HistoryWindowSeconds == 600 ? 600 : 60,
        NotifyHighMemory = NotifyHighMemory,
        HighRamNotifyPercent = Math.Clamp(HighRamNotifyPercent, 80, 95),
        HighCommitNotifyPercent = Math.Clamp(HighCommitNotifyPercent, 80, 98),
        HideFullscreenWhitelist = NormalizeWhitelist(HideFullscreenWhitelist),
    };

    /// <summary>Image names only (1..64 chars, ASCII letters/digits/_-., optional .exe suffix,
    /// non-empty stem). Rejects paths, spaces, wildcards and non-ASCII lookalikes; deduplicates
    /// case-insensitively and caps the list at 32 entries.</summary>
    public static string[] NormalizeWhitelist(IEnumerable<string>? items)
    {
        if (items is null) return [];
        var result = new List<string>();
        foreach (var raw in items)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var s = raw.Trim();
            if (s.Length is < 1 or > 64) continue;
            var stem = s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? s[..^4] : s;
            if (stem.Length == 0 || !IsAsciiAlnum(stem[0])) continue;
            if (!s.All(c => IsAsciiAlnum(c) || c is '_' or '-' or '.')) continue;
            if (result.Contains(s, StringComparer.OrdinalIgnoreCase)) continue;
            result.Add(s);
            if (result.Count >= 32) break;
        }
        return result.ToArray();
    }

    private static bool IsAsciiAlnum(char c) =>
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9');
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

    private const long MaxSettingsBytes = 1024 * 1024;

    public static AppSettings Load(string? root = null)
    {
        var path = FilePath(root);
        try
        {
            if (!File.Exists(path)) return new AppSettings();
            var json = Platform.SafeFileOps.ReadAllTextNoFollowLimited(path, MaxSettingsBytes);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            return (loaded ?? new AppSettings()).Normalized();
        }
        catch
        {
            try
            {
                if (File.Exists(path) && !Platform.SafeFileOps.IsReparsePoint(path) && !Platform.SafeFileOps.IsReparsePoint(path + ".broken"))
                    File.Copy(path, path + ".broken", overwrite: true);
            }
            catch { /* best effort */ }
            return new AppSettings();
        }
    }

    public static void Save(AppSettings settings, string? root = null)
    {
        var path = FilePath(root);
        Platform.SafeFileOps.WriteAllTextNoFollow(path, JsonSerializer.Serialize(settings.Normalized(), JsonOptions));
    }
}
