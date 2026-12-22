using System.Text;

namespace Wc.Core.Journal;

/// <summary>The machine key as the ELEVATED agent sees it.</summary>
public sealed record JournalKeyInfo(bool Exists, bool Readable, bool Tampered)
{
    public bool Usable => Readable && !Tampered;

    /// <summary>Read-only probe: nothing is created and no ACL is re-asserted. A key that
    /// any non-admin principal can read (or that cannot be read at all) is reported as it
    /// is - healing a planted key is exactly what <see cref="JournalRepair"/> must never do.</summary>
    public static JournalKeyInfo Probe(string keyPath)
    {
        var (key, tampered, exists) = JournalMac.ReadAndHardenKey(keyPath, strictOwner: true, harden: false);
        if (tampered) return new JournalKeyInfo(exists, false, true);
        return new JournalKeyInfo(exists, key is not null, false);
    }
}

/// <summary>Read-only verdict the diagnostics page shows. <see cref="State"/> is a stable
/// token (including sessions-unverified for unreadable or unchecked files) so the UI never
/// has to parse Russian prose.</summary>
public sealed record JournalIntegrity(string State, bool NeedsRepair, string Detail, int Sessions,
    string[] QuarantineFolders);

/// <summary>What a repair did (or why it was not needed).</summary>
public sealed record JournalRepairOutcome(bool Repaired, JournalIntegrity Integrity, string Detail,
    string? QuarantineFolder, int MovedSessions);

/// <summary>
/// P1-6: the way OUT of a broken journal integrity state.
///
/// The provider (see <see cref="JournalMac"/>) deliberately never heals a planted or
/// unreadable key: from then on every destructive operation is refused, which is correct
/// but leaves a user who is NOT under attack (data folder copied to another machine, an
/// unlucky ACL edit, an old key from a previous epoch) unable to do anything forever.
///
/// The repair is therefore not a "fix the signature" (that would mean forging it). It
/// QUARANTINES the untrusted key, the old session index and the sessions those signatures
/// belonged to - nothing is deleted, everything stays readable as evidence - and lets the
/// next elevated run create a fresh key and a fresh epoch. Sessions in quarantine can no
/// longer be reverted by the app, and the quarantine README says so plainly.
/// </summary>
public static class JournalRepair
{
    public const string QuarantinePrefix = "quarantine-";
    public const string ReadmeName = "ПРОЧТИ_МЕНЯ.txt"; // file name on disk: never translated
    private const string SessionPattern = "session-*.wcj";

    /// <summary>Read-only: may the journal be trusted, and would a repair help?</summary>
    public static JournalIntegrity Inspect(string keyPath, string journalDir)
    {
        // One read-only key probe; never create, rewrite or "heal" a key while inspecting.
        var (bytes, tampered, exists) = JournalMac.ReadAndHardenKey(keyPath, strictOwner: true, harden: false);
        var key = new JournalKeyInfo(exists, bytes is not null && !tampered, tampered);
        try
        {
            return Inspect(key, journalDir, key.Usable && bytes is not null ? JournalMac.ForKey(bytes) : null);
        }
        finally
        {
            if (bytes is not null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <summary>Key metadata without verification material cannot establish the health of session files.</summary>
    public static JournalIntegrity Inspect(JournalKeyInfo key, string journalDir) => Inspect(key, journalDir, null);

    internal static JournalIntegrity Inspect(JournalKeyInfo key, string journalDir, JournalMac? verifier)
    {
        var quarantines = QuarantineFolders(journalDir);
        var suffix = quarantines.Length == 0 ? "" : Loc.Tr($" Карантинов в папке журнала: {quarantines.Length}.");
        int sessions;
        try { sessions = RevertJournal.EnumerateSessionFiles(journalDir).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new JournalIntegrity("sessions-unverified", false,
                Loc.Tr("не удалось прочитать каталог сессий. Целостность и возможность отката не подтверждены.") + suffix,
                -1, quarantines);
        }

        if (key.Tampered)
            return new JournalIntegrity("key-tampered", true,
                Loc.Tr("ключ целостности журнала подменён: файл есть, но у него чужой DACL/владелец или он испорчен. ") +
                Loc.Tr("Пока ключ не разобран, применение и откат отказывают. Починка перенесёт ключ, индекс и старые ") +
                Loc.Tr("сессии в карантин и создаст новый ключ - ничего не удаляется.") + suffix,
                sessions, quarantines);

        if (key.Exists && !key.Readable)
            return new JournalIntegrity("key-unreadable", true,
                Loc.Tr("ключ целостности журнала существует, но не читается (чужой ACL или повреждение). ") +
                Loc.Tr("Перезаписать его нельзя - только вынести в карантин и начать новую эпоху.") + suffix,
                sessions, quarantines);

        if (!key.Exists && sessions > 0)
        {
            var (signed, legacy) = CountByFormat(journalDir);
            if (signed == 0)
                return new JournalIntegrity("legacy-unsigned", true,
                    Loc.Tr($"ключа ещё нет, а найдено {legacy} неподписанных сессий — доверять им без ключа нельзя. ") +
                    Loc.Tr("Починка перенесёт их в карантин, и приложение начнёт новую эпоху.") + suffix,
                    sessions, quarantines);

            return new JournalIntegrity("sessions-without-key", true,
                Loc.Tr($"ключа нет, а подписанных сессий {signed} - проверить их подписи нечем (похоже, папку данных ") +
                Loc.Tr("переносили с другого компьютера или ключ удалён). Починка перенесёт сессии в карантин, ") +
                Loc.Tr("приложение начнёт новую эпоху.") + suffix,
                sessions, quarantines);
        }

        if (!key.Exists)
            return new JournalIntegrity("empty", false,
                Loc.Tr("журнал пуст, ключ ещё не создан - починка не требуется (ключ создастся при первой операции).") + suffix,
                sessions, quarantines);

        if (sessions == 0)
            return new JournalIntegrity("ok", false, Loc.Tr("ключ проверен; файлов сессий нет, откатывать нечего.") + suffix,
                0, quarantines);
        if (verifier is not { CanVerify: true })
            return new JournalIntegrity("sessions-unverified", false,
                Loc.Tr("ключ читается, но подписи и расшифровка сессий не проверены. Откат не подтверждён.") + suffix,
                sessions, quarantines);
        try
        {
            var check = new RevertJournal(journalDir, verifier, indexPath: null, createDirectory: false)
                .ListSessionsForVerification();
            var total = check.Sessions.Count + check.UnreadableFiles;
            if (total != sessions || check.UnreadableFiles > 0)
                return new JournalIntegrity("sessions-unverified", false,
                    Loc.Tr($"не все файлы сессий подтверждены: проверено {check.Sessions.Count}, нечитаемых или неподписанных {check.UnreadableFiles}. Не заменяйте исправный ключ из-за одного файла.") + suffix,
                    total, quarantines);
            return new JournalIntegrity("ok", false,
                Loc.Tr($"подписи и расшифровка проверены для всех найденных сессий: {total}. Состояние настроек на момент отката проверяется отдельно.") + suffix,
                total, quarantines);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new JournalIntegrity("sessions-unverified", false,
                Loc.Tr("не удалось прочитать каталог сессий. Целостность и возможность отката не подтверждены.") + suffix,
                sessions, quarantines);
        }
    }

    /// <summary>Moves an untrusted key/index and the sessions it signed into a new
    /// quarantine folder. Never creates the new key (the caller's provider does) and never
    /// deletes a single file.</summary>
    public static JournalRepairOutcome Repair(string keyPath, string journalDir, string indexPath, DateTime utc) =>
        RepairCore(keyPath, journalDir, indexPath, utc,
            string.Equals(keyPath, JournalMac.MachineKeyPath, StringComparison.OrdinalIgnoreCase));

    internal static JournalRepairOutcome RepairCore(string keyPath, string journalDir, string indexPath, DateTime utc,
        bool machineStore)
    {
        var before = Inspect(keyPath, journalDir);
        if (!before.NeedsRepair)
            return new JournalRepairOutcome(false, before, Loc.Tr("починка не требуется: ") + before.Detail, null, 0);

        var failed = 0;
        string? folder = null;
        var movedSessions = 0;
        string? machineQuarantine = null;
        try
        {
            var store = Path.GetDirectoryName(keyPath)!;
            var unsafeMachineStore = machineStore
                && Directory.Exists(store) && !Platform.SafeFileOps.IsAdminOwnedDirectorySafe(store);
            if (unsafeMachineStore && Platform.SafeFileOps.IsReparsePoint(store))
                return new JournalRepairOutcome(false, before,
                    Loc.Tr("Папка журнала перенаправлена. Автоматическое восстановление остановлено."), null, 0);
            if (Platform.SafeFileOps.IsReparsePoint(journalDir))
                return new JournalRepairOutcome(false, before,
                    Loc.Tr("Папка журнала перенаправлена. Автоматическое восстановление остановлено."), null, 0);
            Platform.SafeFileOps.EnsureSafeDirectory(journalDir);
            folder = UniqueFolder(journalDir, utc);
            Platform.SafeFileOps.EnsureSafeDirectory(folder);

            foreach (var file in Directory.EnumerateFiles(journalDir, SessionPattern).ToArray())
            {
                if (Platform.SafeFileOps.IsReparsePoint(file)) { failed++; continue; }
                if (TryMove(file, Path.Combine(folder, Path.GetFileName(file)))) movedSessions++;
                else failed++;
            }
            if (failed > 0)
                return new JournalRepairOutcome(false, before,
                    Loc.Tr("Не все сессии удалось перенести. Ключ и индекс оставлены на месте."), folder, movedSessions);

            var keyMoved = false;
            var indexMoved = false;
            if (unsafeMachineStore)
            {
                // Move the directory as an opaque item. Its owner/contents remain untrusted.
                var candidate = store + ".quarantine-" + Guid.NewGuid().ToString("N");
                Directory.Move(store, candidate);
                machineQuarantine = candidate;
                keyMoved = indexMoved = true;
            }
            else if (!unsafeMachineStore && File.Exists(keyPath))
            {
                keyMoved = !Platform.SafeFileOps.IsReparsePoint(keyPath)
                    && TryMove(keyPath, Path.Combine(folder, "journal.key.untrusted"));
                if (!keyMoved) failed++;
            }

            if (!unsafeMachineStore && File.Exists(indexPath))
            {
                indexMoved = !Platform.SafeFileOps.IsReparsePoint(indexPath)
                    && TryMove(indexPath, Path.Combine(folder, "journal.index.untrusted"));
                if (!indexMoved) failed++;
            }

            WriteReadme(folder, keyPath, journalDir, indexPath, before, utc, movedSessions, keyMoved, indexMoved, machineQuarantine);
        }
        catch (Exception ex)
        {
            // a quarantine that cannot be created must not look like a success
            return new JournalRepairOutcome(false, before,
                Loc.Tr("починка не выполнена: ") + ex.Message
                + (machineQuarantine is null ? "" : Loc.Tr($" Машинная папка сохранена в {machineQuarantine}.")),
                folder, movedSessions);
        }

        var after = Inspect(keyPath, journalDir);
        var detail = Loc.Tr($"ключ и {movedSessions} сессий перенесены в карантин: {folder}. ") +
                     Loc.Tr("Старые сессии приложением больше не откатываются (их подписи доверять нельзя), ") +
                     Loc.Tr("файлы сохранены как доказательство. Новый ключ создастся при следующей операции.");
        if (failed > 0)
            detail += Loc.Tr($" ВНИМАНИЕ: {failed} файл(ов) перенести не удалось - они остались на месте.");
        if (machineQuarantine is not null)
            detail += Loc.Tr($" Машинная папка сохранена в {machineQuarantine}.");
        return new JournalRepairOutcome(failed == 0, after, detail, folder, movedSessions);
    }

    /// <summary>Session files currently in the journal folder (same pattern the journal
    /// itself writes).</summary>
    public static int CountSessions(string journalDir)
    {
        try
        {
            return Directory.Exists(journalDir)
                ? Directory.EnumerateFiles(journalDir, SessionPattern).Count()
                : 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>Splits session files into signed (WCJ2) and legacy (unsigned) ones. Legacy
    /// files are the pre-H-4 format the provider migrates once, so they are NOT a reason to
    /// quarantine anything.</summary>
    private static (int Signed, int Legacy) CountByFormat(string journalDir)
    {
        var signed = 0;
        var legacy = 0;
        try
        {
            if (!Directory.Exists(journalDir)) return (0, 0);
            foreach (var file in Directory.EnumerateFiles(journalDir, SessionPattern))
            {
                try
                {
                    // only the header matters: 4-byte magic + 32-byte MAC
                    var head = new byte[4 + JournalMac.MacLength + 1];
                    using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    var read = fs.Read(head, 0, head.Length);
                    if (read == head.Length && JournalMac.IsSignedFile(head)) signed++;
                    else legacy++;
                }
                catch
                {
                    legacy++;
                }
            }
        }
        catch
        {
            // unreadable folder: report what we have, never fail the verdict
        }
        return (signed, legacy);
    }

    private static string[] QuarantineFolders(string journalDir)
    {
        try
        {
            if (!Directory.Exists(journalDir)) return [];
            return Directory.EnumerateDirectories(journalDir, QuarantinePrefix + "*")
                .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch
        {
            return [];
        }
    }

    private static string UniqueFolder(string journalDir, DateTime utc)
    {
        var baseName = QuarantinePrefix + utc.ToString("yyyyMMdd-HHmmss");
        var candidate = Path.Combine(journalDir, baseName);
        for (var i = 2; Directory.Exists(candidate); i++)
            candidate = Path.Combine(journalDir, $"{baseName}-{i}");
        return candidate;
    }

    private static bool TryMove(string from, string to)
    {
        try
        {
            if (Platform.SafeFileOps.IsReparsePoint(from)) return false;
            File.Move(from, to, overwrite: false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteReadme(string folder, string keyPath, string journalDir, string indexPath,
        JournalIntegrity before, DateTime utc, int movedSessions, bool keyMoved, bool indexMoved, string? machineQuarantine)
    {
        var sb = new StringBuilder();
        sb.AppendLine(Loc.Tr("OptiBox - карантин журнала отката"));
        sb.AppendLine(Loc.Tr($"время (UTC): {utc:yyyy-MM-dd HH:mm:ss}"));
        sb.AppendLine(Loc.Tr($"папка данных: {journalDir}"));
        sb.AppendLine(Loc.Tr($"ключ: {keyPath} (перенесён: {(keyMoved ? Loc.Tr("да") : Loc.Tr("нет"))})"));
        sb.AppendLine(Loc.Tr($"индекс сессий: {indexPath} (перенесён: {(indexMoved ? Loc.Tr("да") : Loc.Tr("нет"))})"));
        sb.AppendLine(Loc.Tr($"сессий перенесено: {movedSessions}"));
        if (machineQuarantine is not null)
            sb.AppendLine(Loc.Tr($" Машинная папка сохранена в {machineQuarantine}."));
        sb.AppendLine();
        sb.AppendLine(Loc.Tr("ПРИЧИНА"));
        sb.AppendLine("  " + before.Detail);
        sb.AppendLine();
        sb.AppendLine(Loc.Tr("ЧТО ЭТО ЗНАЧИТ"));
        sb.AppendLine(Loc.Tr("  Приложение больше не считает старые сессии доверенными: подписи проверены быть не могут,"));
        sb.AppendLine(Loc.Tr("  поэтому откат этих сессий недоступен - ни кнопкой, ни автоматически. Файлы не удалены."));
        sb.AppendLine();
        sb.AppendLine(Loc.Tr("ПОЧЕМУ НЕЛЬЗЯ ПРОСТО ВЕРНУТЬ ФАЙЛЫ ОБРАТНО"));
        sb.AppendLine(Loc.Tr("  Ключ, который оказался подменённым или нечитаемым, приложение считает скомпрометированным:"));
        sb.AppendLine(Loc.Tr("  вернуть его - значит снова получить отказ. Новая эпоха журнала начинается с чистого ключа."));
        sb.AppendLine();
        sb.AppendLine(Loc.Tr("ЧТО МОЖНО СДЕЛАТЬ ВРУЧНУЮ"));
        sb.AppendLine(Loc.Tr("  1) Сессии - это DPAPI-шифрованные файлы текущего пользователя; их можно открыть для истории"));
        sb.AppendLine(Loc.Tr("     (поля BeforeJson/AfterJson), но откатить приложением уже нельзя."));
        sb.AppendLine(Loc.Tr("  2) Если вы точно знаете, что ключ не подменял злоумышленник (например, папку данных переносили"));
        sb.AppendLine(Loc.Tr("     с другого компьютера), этот карантин можно просто удалить - он больше не нужен."));
        Platform.SafeFileOps.WriteAllTextNoFollow(Path.Combine(folder, ReadmeName), sb.ToString(), new UTF8Encoding(false));
    }
}
