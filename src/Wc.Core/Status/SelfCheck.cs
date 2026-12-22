using System.Security.Principal;
using System.Text;
using Wc.Core.Catalog;
using Wc.Core.Clean;
using Wc.Core.Journal;
using Wc.Core.Platform;
using Wc.Core.Safety;
using Wc.Core.Settings;

namespace Wc.Core.Status;

/// <summary>Health of the revert journal as the CURRENT process can see it. The gap
/// check (sessions deleted behind the app's back) needs the admin-only index, so a
/// non-elevated UI reports Gap=null with a note instead of pretending "all fine".</summary>
public sealed record JournalHealth(int Sessions, int Entries, int PendingEntries, int UnreadableFiles,
    bool? Gap, DateTime? GapUtc, string[] Notes);

public sealed record RestorePointHealth(int Count, string Newest, string? Error);

/// <summary>One plain-text self-check report (audit P0-2): version, build, data folder,
/// catalogs, journal and restore points - everything a user must be able to paste into a
/// bug report. Read-only, never elevates, and never throws.</summary>
public sealed record SelfCheckReport(
    string Version,
    string Runtime,
    int WindowsBuild,
    bool Elevated,
    string DataRoot,
    string SettingsPath,
    int PrivacyEntries,
    int CleaningRules,
    int AppEntries,
    string[] Notes,
    JournalHealth Journal,
    RestorePointHealth RestorePoints,
    string Reboot,
    string[] LogTail,
    DateTime CollectedUtc,
    string BinaryStatus = "",
    IReadOnlyList<string>? HardwareLines = null,
    SystemSecuritySnapshot? Security = null)
{
    public string ToPlainText()
    {
        var sb = new StringBuilder();
        sb.AppendLine(Loc.Tr($"{AppInfo.Title} - самодиагностика ({CollectedUtc:yyyy-MM-dd HH:mm:ss})"));
        sb.AppendLine(Loc.Tr($"версия: {Version}"));
        sb.AppendLine(Loc.Tr($"среда: {Runtime}"));
        sb.AppendLine(Loc.Tr($"Windows: сборка {WindowsBuild}"));
        sb.AppendLine(Loc.Tr($"права: {(Elevated ? Loc.Tr("администратор") : Loc.Tr("без администратора (нормально)"))}"));
        if (!string.IsNullOrWhiteSpace(BinaryStatus))
            sb.AppendLine(Loc.Tr($"установка: {BinaryStatus}"));
        if (HardwareLines is { Count: > 0 })
        {
            foreach (var hwLine in HardwareLines) sb.AppendLine(hwLine);
        }
        sb.AppendLine(Loc.Tr($"данные: {DataRoot}"));
        sb.AppendLine(Loc.Tr($"настройки: {SettingsPath}"));
        sb.AppendLine(Loc.Tr($"каталоги: приватность {PrivacyEntries}, очистка {CleaningRules}, приложения {AppEntries}"));
        // P2-1: an unreadable translation overlay degrades to Russian names, but the diagnostics
        // page says so instead of quietly looking fine.
        sb.AppendLine(CatalogText.LoadError is null
            ? Loc.Tr($"  переводы каталога: {CatalogText.TitleCount} названий, {CatalogText.GroupCount} групп")
            : Loc.Tr($"  переводы каталога: НЕ ЗАГРУЖЕНЫ ({CatalogText.LoadError})"));
        sb.AppendLine(Loc.Tr($"журнал: сессий {Journal.Sessions}, записей {Journal.Entries}, незавершённых {Journal.PendingEntries}, нечитаемых файлов {Journal.UnreadableFiles}"));
        sb.AppendLine(Loc.Tr("  целостность ключа: проверяется агентом («ЦЕЛОСТНОСТЬ ЖУРНАЛА» в диагностике)"));
        sb.AppendLine(Loc.Tr("  пропуски сессий: ") + (Journal.Gap is null
            ? Loc.Tr("н/д (индекс сессий доступен только с правами администратора)")
            : Journal.Gap == true ? Loc.Tr($"ЕСТЬ, новее всех читаемых: {Journal.GapUtc:yyyy-MM-dd HH:mm:ss}") : Loc.Tr("нет")));
        sb.AppendLine(Loc.Tr($"точки восстановления: {RestorePoints.Count}, последняя: {RestorePoints.Newest}"));
        sb.AppendLine(Loc.Tr($"перезагрузка Windows: {Reboot}"));
        if (Security is { } sec)
        {
            static string Flag(bool? value) => value switch
            {
                true => Loc.Tr("включено"),
                false => Loc.Tr("выключено"),
                _ => Loc.Tr("н/д"),
            };
            sb.AppendLine(Loc.Tr($"защита ОС: Secure Boot {Flag(sec.SecureBootEnabled)}, HVCI {Flag(sec.MemoryIntegrityEnabled)}, Tamper Protection {Flag(sec.TamperProtectionEnabled)}, TRIM {Flag(sec.TrimEnabled)}"));
            var hiber = sec.HiberfilBytes switch
            {
                null => Loc.Tr("н/д"),
                > 0 => ByteSize.Format(sec.HiberfilBytes.Value),
                _ => Loc.Tr("отсутствует"),
            };
            var winOld = sec.WindowsOldPresent switch
            {
                true => Loc.Tr("есть"),
                false => Loc.Tr("нет"),
                _ => Loc.Tr("н/д"),
            };
            sb.AppendLine(Loc.Tr($"системный диск: hiberfil.sys — {hiber}, Windows.old — {winOld}"));
        }
        if (RestorePoints.Error is { Length: > 0 } rpError)
            sb.AppendLine(Loc.Tr($"  точки: {rpError}"));
        foreach (var note in Notes) sb.AppendLine(Loc.Tr($"[ВНИМАНИЕ] {note}"));
        foreach (var note in Journal.Notes) sb.AppendLine(Loc.Tr($"[ЖУРНАЛ] {note}"));
        if (LogTail.Length > 0)
        {
            sb.AppendLine(Loc.Tr("--- хвост журнала приложения ---"));
            foreach (var line in LogTail) sb.AppendLine(line);
        }
        else sb.AppendLine(Loc.Tr("--- журнал приложения пуст ---"));
        return sb.ToString();
    }
}

public static class SelfCheck
{
    /// <summary>Collects the report. <paramref name="dataRoot"/> points the journal/logs/
    /// settings elsewhere (tests); null = the real per-user folder.</summary>
    /// <param name="journalMac">Integrity provider for the journal read; null = the machine
    /// key (unreadable for a standard user, which only weakens verification, not display).</param>
    public static SelfCheckReport Collect(string? dataRoot = null, bool includeRestorePoints = true,
        int logLines = 20, JournalMac? journalMac = null)
    {
        var root = dataRoot ?? WcPaths.DefaultRoot;
        var notes = new List<string>();

        var privacy = 0;
        var cleaning = 0;
        var apps = 0;
        try { privacy = CatalogStore.Applicable(CatalogStore.LoadEmbedded(EmbeddedCatalog.Privacy)).Count; }
        catch (Exception ex) { notes.Add(Loc.Tr("каталог приватности не читается: ") + ex.Message); }
        try { cleaning = CleanRuleStore.LoadEmbedded().Entries.Count; }
        catch (Exception ex) { notes.Add(Loc.Tr("каталог очистки не читается: ") + ex.Message); }
        try { apps = CatalogStore.Applicable(CatalogStore.LoadEmbedded(EmbeddedCatalog.Apps)).Count; }
        catch (Exception ex) { notes.Add(Loc.Tr("каталог приложений не читается: ") + ex.Message); }

        var journal = ReadJournal(WcPaths.JournalDir(root), notes, journalMac);
        var restore = includeRestorePoints ? ReadRestorePoints() : new RestorePointHealth(-1, Loc.Tr("не проверялось"), null);
        var reboot = PendingReboot.Read();
        var tail = ReadLogTail(WcPaths.LogDir(root), logLines, notes);
        var binary = BinarySecurity.DescribeBinarySecurity(Environment.ProcessPath);
        IReadOnlyList<string> hwLines = [];
        try { hwLines = HardwareInfo.ToSummaryLines(HardwareInfo.Read()); }
        catch (Exception ex) { notes.Add(Loc.Tr("сведения об оборудовании недоступны: ") + ex.Message); }
        SystemSecuritySnapshot? security = null;
        try { security = SystemSecurityProbe.Read(); }
        catch (Exception ex) { notes.Add(Loc.Tr("сведения о защите ОС недоступны: ") + ex.Message); }

        return new SelfCheckReport(
            AppInfo.Version, AppInfo.Runtime, OsBuild.Current(), IsElevated(), root,
            SettingsStore.FilePath(root), privacy, cleaning, apps, notes.ToArray(), journal, restore,
            reboot.Explanation, tail, DateTime.UtcNow, binary.Summary, hwLines, security);
    }

    public static bool IsElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    private static JournalHealth ReadJournal(string dir, List<string> notes, JournalMac? mac)
    {
        var problems = new List<string>();
        try
        {
            var journal = mac is null ? new RevertJournal(dir) : new RevertJournal(dir, mac);
            var listing = journal.ListSessionsDetailed();
            var sessions = listing.Sessions;
            var entries = 0;
            var pending = 0;
            // files that failed even the display load are counted by the listing; the loop
            // below can only add a file that changed between listing and load
            var unreadable = listing.UnreadableFiles;
            foreach (var s in sessions.Take(50))
            {
                if (!journal.TryLoadSessionForDisplay(s.SessionId, out var items, out _))
                {
                    unreadable++;
                    continue;
                }
                entries += items.Count;
                pending += items.Count(e => e.Status is "Pending");
            }
            if (sessions.Count > 50) notes.Add(Loc.Tr("журнал: проверены первые 50 сессий из ") + sessions.Count);
            if (unreadable > 0)
                problems.Add(Loc.Tr($"{unreadable} файлов сессий не читаются (повреждены или подделаны) - откат этих сессий будет отказан"));
            if (pending > 0)
                problems.Add(Loc.Tr($"{pending} записей остались незавершёнными: прошлое применение прервалось - проверьте журнал и при необходимости откатите сессию"));
            bool? gap = null;
            DateTime? gapUtc = null;
            if (journal.Mac.CanSign)
            {
                try
                {
                    gap = journal.HasNewestGap(out var at);
                    if (gap == true) { gapUtc = at; problems.Add(Loc.Tr($"пропал файл самой новой сессии (запущена {at:yyyy-MM-dd HH:mm:ss}) - откат последней сессии заблокирован")); }
                }
                catch (Exception ex) { notes.Add(Loc.Tr("проверка пропусков журнала: ") + ex.Message); }
            }
            else
            {
                notes.Add(Loc.Tr("проверка пропусков журнала недоступна без прав администратора (выполняется агентом при откате)"));
            }
            return new JournalHealth(sessions.Count, entries, pending, unreadable, gap, gapUtc, problems.ToArray());
        }
        catch (Exception ex)
        {
            notes.Add(Loc.Tr("журнал не читается: ") + ex.Message);
            return new JournalHealth(-1, 0, 0, 0, null, null, problems.ToArray());
        }
    }

    private static RestorePointHealth ReadRestorePoints()
    {
        try
        {
            var points = new RestorePointService().ListPoints();
            if (points.Count == 0)
                return new RestorePointHealth(0, Loc.Tr("нет (защита системы выключена или точки ещё не создавались)"), null);
            var newest = points[0];
            var label = $"{newest.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm}" +
                        (string.IsNullOrWhiteSpace(newest.Description) ? "" : " - " + newest.Description);
            return new RestorePointHealth(points.Count, label, null);
        }
        catch (Exception ex)
        {
            return new RestorePointHealth(-1, Loc.Tr("н/д"), ex.Message);
        }
    }

    private static string[] ReadLogTail(string logDir, int lines, List<string> notes)
    {
        if (lines <= 0) return [];
        var result = new List<string>();
        foreach (var name in new[] { "app.log", "ui-broker.log" })
        {
            var path = Path.Combine(logDir, name);
            try
            {
                if (!File.Exists(path)) continue;
                result.Add($"[{name}]");
                result.AddRange(Tail(path, lines));
            }
            catch (Exception ex) { notes.Add(Loc.Tr($"лог {name} не читается: {ex.Message}")); }
        }
        return result.ToArray();
    }

    private static IEnumerable<string> Tail(string path, int lines)
    {
        const int maxBytes = 16 * 1024;
        if (Platform.SafeFileOps.IsReparsePoint(path)) return [];
        using var fs = Platform.SafeFileOps.OpenLocalRead(path);
        var start = Math.Max(0, fs.Length - maxBytes);
        fs.Seek(start, SeekOrigin.Begin);
        using var reader = new StreamReader(fs, Encoding.UTF8);
        var text = reader.ReadToEnd();
        if (start > 0)
        {
            var firstNewline = text.IndexOf('\n');
            if (firstNewline >= 0) text = text[(firstNewline + 1)..];
        }
        var split = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return split.Skip(Math.Max(0, split.Length - lines)).Select(l => l.TrimEnd('\r'));
    }
}
