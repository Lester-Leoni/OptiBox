using Wc.Core.Platform;

namespace Wc.Core.Settings;

public sealed record LocalTraceItem(
    string Title,
    string Description,
    string Location,
    long Bytes,
    int Files,
    bool Deletable);

public sealed record ClearTracesResult(int DeletedFiles, long FreedBytes, int FailedFiles);

/// <summary>P2-1d: inventory and safe cleanup of OptiBox's own local traces.
/// Never deletes settings, revert journal, .reg backups, or unknown files; never follows reparse points.</summary>
public static class LocalTracesService
{
    public static IReadOnlyList<LocalTraceItem> Inspect(string? dataRoot = null, string? agentLogDir = null)
    {
        var root = dataRoot ?? WcPaths.DefaultRoot;
        var agentLogs = agentLogDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OptiBox", "Logs");

        var scanStats = MeasureKnownFiles(WcPaths.CleanScansDir(root), IsScanFile);
        var auditStats = MeasureKnownFiles(WcPaths.AuditDir(root), IsAuditFile);
        var uiLogStats = MeasureKnownFiles(WcPaths.LogDir(root), IsUiLogFile);
        var agentLogStats = MeasureKnownFiles(agentLogs, IsAgentLogFile);

        var journalStats = MeasureDirFiles(WcPaths.JournalDir(root));
        var backupStats = MeasureDirFiles(WcPaths.BackupsDir(root));
        var settingsPath = Path.Combine(root, SettingsStore.FileName);
        var settingsBytes = SafeFileLength(settingsPath);

        return
        [
            new LocalTraceItem(
                Loc.Tr("Планы сканирования"),
                Loc.Tr("Зашифрованные временные планы очистки (CleanScans/*.scan.json, живут 30 минут)"),
                WcPaths.CleanScansDir(root), scanStats.Bytes, scanStats.Files, Deletable: true),
            new LocalTraceItem(
                Loc.Tr("Аудит удалений"),
                Loc.Tr("Журнал удалённых файлов (Audit/deletion-audit.jsonl*)"),
                WcPaths.AuditDir(root), auditStats.Bytes, auditStats.Files, Deletable: true),
            new LocalTraceItem(
                Loc.Tr("Диагностические логи"),
                Loc.Tr("Логи UI и агента (Logs/app.log*, ui-broker.log*, agent.log*)"),
                WcPaths.LogDir(root), uiLogStats.Bytes + agentLogStats.Bytes, uiLogStats.Files + agentLogStats.Files, Deletable: true),
            new LocalTraceItem(
                Loc.Tr("Журнал отката (не удаляется)"),
                Loc.Tr("Зашифрованные сессии DPAPI+HMAC для отката изменений"),
                WcPaths.JournalDir(root), journalStats.Bytes, journalStats.Files, Deletable: false),
            new LocalTraceItem(
                Loc.Tr("Резервные копии реестра .reg (не удаляются)"),
                Loc.Tr("Снимки веток реестра для восстановления"),
                WcPaths.BackupsDir(root), backupStats.Bytes, backupStats.Files, Deletable: false),
            new LocalTraceItem(
                Loc.Tr("Настройки OptiBox (не удаляются)"),
                Loc.Tr("Конфигурация и исключения (settings.json)"),
                settingsPath, settingsBytes, settingsBytes > 0 ? 1 : 0, Deletable: false),
        ];
    }

    public static ClearTracesResult ClearDeletableTraces(string? dataRoot = null, string? agentLogDir = null)
    {
        var root = dataRoot ?? WcPaths.DefaultRoot;
        var agentLogs = agentLogDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OptiBox", "Logs");

        int deleted = 0, failed = 0;
        long freed = 0;

        DeleteKnownFiles(WcPaths.CleanScansDir(root), IsScanFile, ref deleted, ref freed, ref failed);
        DeleteKnownFiles(WcPaths.AuditDir(root), IsAuditFile, ref deleted, ref freed, ref failed);
        DeleteKnownFiles(WcPaths.LogDir(root), IsUiLogFile, ref deleted, ref freed, ref failed);
        DeleteKnownFiles(agentLogs, IsAgentLogFile, ref deleted, ref freed, ref failed);

        return new ClearTracesResult(deleted, freed, failed);
    }

    private static bool IsScanFile(string name) =>
        name.EndsWith(".scan.json", StringComparison.OrdinalIgnoreCase);

    private static bool IsAuditFile(string name) =>
        name.Equals("deletion-audit.jsonl", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("deletion-audit.jsonl.", StringComparison.OrdinalIgnoreCase);

    private static bool IsUiLogFile(string name) =>
        name.Equals("app.log", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("app.log.", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("ui-broker.log", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("ui-broker.log.", StringComparison.OrdinalIgnoreCase);

    private static bool IsAgentLogFile(string name) =>
        name.Equals("agent.log", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("agent.log.", StringComparison.OrdinalIgnoreCase);

    private static (int Files, long Bytes) MeasureKnownFiles(string dir, Func<string, bool> match)
    {
        if (!Directory.Exists(dir) || SafeFileOps.IsReparsePoint(dir)) return (0, 0);
        int count = 0;
        long bytes = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                if (SafeFileOps.IsReparsePoint(file)) continue;
                if (!match(Path.GetFileName(file))) continue;
                count++;
                bytes += SafeFileLength(file);
            }
        }
        catch { /* best effort */ }
        return (count, bytes);
    }

    private static (int Files, long Bytes) MeasureDirFiles(string dir)
    {
        if (!Directory.Exists(dir) || SafeFileOps.IsReparsePoint(dir)) return (0, 0);
        int count = 0;
        long bytes = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                if (SafeFileOps.IsReparsePoint(file)) continue;
                count++;
                bytes += SafeFileLength(file);
            }
        }
        catch { /* best effort */ }
        return (count, bytes);
    }

    private static long SafeFileLength(string path)
    {
        try
        {
            if (!File.Exists(path) || SafeFileOps.IsReparsePoint(path)) return 0;
            return new FileInfo(path).Length;
        }
        catch { return 0; }
    }

    private static void DeleteKnownFiles(string dir, Func<string, bool> match,
        ref int deleted, ref long freed, ref int failed)
    {
        if (!Directory.Exists(dir) || SafeFileOps.IsReparsePoint(dir)) return;
        string[] files;
        try { files = Directory.GetFiles(dir); }
        catch { return; }

        foreach (var file in files)
        {
            if (SafeFileOps.IsReparsePoint(file)) continue;
            if (!match(Path.GetFileName(file))) continue;
            try
            {
                var len = new FileInfo(file).Length;
                File.Delete(file);
                deleted++;
                freed += len;
            }
            catch
            {
                failed++;
            }
        }
    }
}
