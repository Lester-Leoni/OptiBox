using Microsoft.Win32;
using System.Text.Json;

namespace Wc.Core.Settings;

/// <summary>P1-7: may the user be reminded that maintenance is overdue?
///
/// The app deliberately does NOT clean silently on a timer: deleting files and registry
/// values as administrator without a human in front of the screen is exactly the behaviour
/// this project refuses (every destructive path is confirmed and journaled). The honest
/// equivalent of a "scheduler" is a reminder that opens the cleaning page - the user stays
/// the one who presses the button. This type is the whole decision, so it can be tested
/// without a clock, a tray or a registry.</summary>
public sealed record MaintenanceReminder(bool ShouldRemind, int DaysSince, string Text)
{
    public const int DefaultDays = 7;
    public const int MaxDays = 90;

    /// <summary>days == 0 turns reminders off; anything above <see cref="MaxDays"/> is
    /// clamped so a hand-edited settings.json cannot nag every day forever.</summary>
    public static int NormalizeDays(int days) => days <= 0 ? 0 : Math.Min(days, MaxDays);

    /// <summary>The baseline is the last maintenance, or - if the app has never run one -
    /// the day the settings were first created: a fresh install must not nag on day one.</summary>
    public static MaintenanceReminder Evaluate(DateTime? lastMaintenanceUtc, DateTime installedUtc,
        DateTime nowUtc, int reminderDays)
    {
        var days = NormalizeDays(reminderDays);
        var baseline = lastMaintenanceUtc ?? installedUtc;
        var since = (int)Math.Floor((nowUtc - baseline).TotalDays);
        if (since < 0) since = 0; // a clock change or a file copied from the future

        if (days == 0)
            return new MaintenanceReminder(false, since, Loc.Tr("напоминания об обслуживании отключены"));

        if (since < days)
            return new MaintenanceReminder(false, since,
                Loc.Tr($"обслуживание {(lastMaintenanceUtc is null ? Loc.Tr("ещё не запускалось") : Loc.Tr($"было {since} дн. назад"))}, напоминание через {days - since} дн."));

        var text = lastMaintenanceUtc is null
            ? Loc.Tr($"прошло {since} дн. с установки, а обслуживание ещё ни разу не запускалось")
            : Loc.Tr($"прошло {since} дн. с последнего обслуживания");
        return new MaintenanceReminder(true, since, text + Loc.Tr(" — нажмите, чтобы открыть очистку"));
    }
}

/// <summary>P1-7: "start with Windows" writes ONE value in the user's own Run key and
/// nothing else (HKCU, no elevation, no scheduled task). The value is a plain, quoted
/// command line plus <c>--tray</c>. The UI only honors the tray request after explicit opt-in.
/// It is not journaled: this is the app's own switch (undone by the same checkbox), not one
/// of the user's startup entries the journal is there to protect.</summary>
public static class AutoStart
{
    public const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "OptiBox";
    public const string TrayArgument = "--tray";

    public static string CommandFor(string exePath) => $"\"{exePath}\" {TrayArgument}";

    /// <summary>The recorded command starts THIS executable (not the old path it was
    /// installed under, not a different copy): only then is the checkbox honest.</summary>
    public static bool IsSetFor(string? recordedCommand, string exePath)
    {
        if (string.IsNullOrWhiteSpace(recordedCommand)) return false;
        return string.Equals(Normalize(recordedCommand), Normalize(CommandFor(exePath)),
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Quotes around the path are optional when comparing: the user (or another
    /// installer) may have written the same command without them.</summary>
    public static string Normalize(string command) =>
        command.Replace("\"", "", StringComparison.Ordinal)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Aggregate("", (acc, part) => acc.Length == 0 ? part : acc + " " + part);

    public static string? Read(string runKeyPath = RunKeyPath, string valueName = ValueName)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(runKeyPath);
            return key?.GetValue(valueName) as string;
        }
        catch
        {
            return null;
        }
    }

    public static bool IsEnabled(string exePath) => IsSetFor(Read(), exePath);

    /// <summary>Subkey/value are parameters so tests never touch the real Run list.</summary>
    public static void Set(string exePath, string runKeyPath = RunKeyPath, string valueName = ValueName)
    {
        using var key = Registry.CurrentUser.CreateSubKey(runKeyPath, writable: true)
                        ?? throw new InvalidOperationException(Loc.Tr("не удалось открыть ключ автозапуска HKCU"));
        key.SetValue(valueName, CommandFor(exePath), RegistryValueKind.String);
    }

    public static void Clear(string runKeyPath = RunKeyPath, string valueName = ValueName)
    {
        using var key = Registry.CurrentUser.OpenSubKey(runKeyPath, writable: true);
        key?.DeleteValue(valueName, throwOnMissingValue: false);
    }
}
