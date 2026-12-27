using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Wc.Core.Changes;
using Wc.Core.Journal;
using Wc.Core.Platform;
using Wc.Core.Primitives;

namespace Wc.Core.Systems;

public sealed record AppAssociation(string Extension, string ProgId, string FriendlyName);

/// <summary>W12: default-app associations. Reading is done through the documented
/// AssocQueryString API; writing UserChoice hashes is NOT done (Windows protects them and
/// hash hacks are unsupported). Import is a handoff to Windows Settings / DISM provisioning.</summary>
public static class DefaultAppsService
{
    public static readonly IReadOnlyList<string> TrackedExtensions =
        [".txt", ".pdf", ".html", ".jpg", ".png", ".mp3", ".mp4", ".zip", ".docx", ".xlsx"];

    public static IReadOnlyList<AppAssociation> ReadAssociations()
    {
        var rows = new List<AppAssociation>();
        foreach (var ext in TrackedExtensions)
        {
            var progId = Query(ext, AssocStr.ProgId);
            var friendly = Query(ext, AssocStr.FriendlyAppName);
            if (progId.Length == 0 && friendly.Length == 0) continue;
            rows.Add(new AppAssociation(ext, progId, friendly));
        }
        return rows;
    }

    public static (bool Ok, string Detail) Export(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return (false, Loc.Tr("Выберите локальный файл .json для экспорта ассоциаций."));
        try
        {
            var payload = new
            {
                schema = 1,
                exportedUtc = DateTime.UtcNow,
                note = "read-only snapshot of default app associations",
                associations = ReadAssociations(),
            };
            SafeFileOps.WriteAllTextNoFollow(path, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
            return (true, Loc.Tr($"Ассоциации экспортированы: {path}"));
        }
        catch (Exception ex)
        {
            return (false, Loc.Tr($"Не удалось экспортировать ассоциации: {ex.Message}"));
        }
    }

    /// <summary>Honest handoff: Windows does not expose a supported per-user API to set default
    /// apps programmatically; the user confirms them in Settings (or an administrator applies an
    /// XML via DISM provisioning). No UserChoice hash is touched.</summary>
    public static string ImportHandoff() =>
        Loc.Tr("Назначить приложения по умолчанию может только сам пользователь в «Параметрах → Приложения → Приложения по умолчанию» (Windows защищает выбор UserChoice). Экспортированный список помогает сверить текущие ассоциации.");

    private enum AssocStr
    {
        ProgId = 20,
        FriendlyAppName = 4,
    }

    private static string Query(string extension, AssocStr kind)
    {
        try
        {
            var length = 512u;
            var buffer = new StringBuilder((int)length);
            var hr = AssocQueryStringW(0, (int)kind, extension, null, buffer, ref length);
            return hr == 0 ? buffer.ToString() : "";
        }
        catch
        {
            return "";
        }
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int AssocQueryStringW(int flags, int str, string pszAssoc, string? pszExtra,
        StringBuilder pszOut, ref uint pcchOut);
}

public sealed record KnownFolderInfo(string Id, string Title, string CurrentPath);

/// <summary>W12: relocation of user shell folders through SHSetKnownFolderPath (documented
/// per-user API). Persist the entire file plan before redirecting the shell folder.</summary>
public static class FolderRelocationService
{
    public static readonly IReadOnlyList<(string Id, string Title, Guid Guid)> Folders =
    [
        ("desktop", "Рабочий стол", new Guid("B4BFCC3A-DB2C-424C-B029-7FE99A87C641")),
        ("documents", "Документы", new Guid("FDD39AD0-238F-46AF-ADB4-6C85480369C7")),
        ("downloads", "Загрузки", new Guid("374DE290-123F-4565-9164-39C4925E467B")),
        ("pictures", "Изображения", new Guid("33E28130-4E1E-4676-835A-98395C3BC3BB")),
        ("music", "Музыка", new Guid("4BD8D571-6D19-48D3-BE97-422220080E43")),
        ("videos", "Видео", new Guid("18989B1D-99B5-455B-841C-AB7C74E4DDFC")),
    ];

    public static IReadOnlyList<KnownFolderInfo> ReadCurrent()
    {
        var rows = new List<KnownFolderInfo>();
        foreach (var (id, title, guid) in Folders)
            rows.Add(new KnownFolderInfo(id, Loc.Tr(title), ReadPath(guid) ?? ""));
        return rows;
    }

    public static string? ReadPath(Guid guid)
    {
        try
        {
            var hr = SHGetKnownFolderPath(ref guid, 0, IntPtr.Zero, out var ptr);
            if (hr != 0 || ptr == IntPtr.Zero) return null;
            try { return Marshal.PtrToStringUni(ptr); }
            finally { Marshal.FreeCoTaskMem(ptr); }
        }
        catch
        {
            return null;
        }
    }

    public static bool IsAllowedTarget(string target, out string reason)
    {
        reason = "";
        if (string.IsNullOrWhiteSpace(target) || !Path.IsPathFullyQualified(target))
        {
            reason = Loc.Tr("Укажите полный локальный путь.");
            return false;
        }
        var full = Path.GetFullPath(target).TrimEnd('\\');
        var root = (Path.GetPathRoot(full) ?? "").TrimEnd('\\');
        if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
        {
            reason = Loc.Tr("Корень диска не может быть папкой пользователя.");
            return false;
        }
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (win.Length > 0 && (full.Equals(win, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(win + "\\", StringComparison.OrdinalIgnoreCase)))
        {
            reason = Loc.Tr("Папка внутри Windows запрещена.");
            return false;
        }
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
        {
            reason = Loc.Tr("Сетевые пути не поддерживаются.");
            return false;
        }
        if (SafeFileOps.IsReparsePoint(full) || HasReparseAncestor(full))
        {
            reason = Loc.Tr("Целевая папка или её родитель является ссылкой (reparse point).");
            return false;
        }
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length > 0 && full.Equals(Path.TrimEndingDirectorySeparator(profile), StringComparison.OrdinalIgnoreCase))
        {
            reason = Loc.Tr("Корень профиля не может быть папкой пользователя.");
            return false;
        }
        return true;
    }

    private static bool HasReparseAncestor(string fullPath)
    {
        var current = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(fullPath));
        while (!string.IsNullOrEmpty(current))
        {
            if (Directory.Exists(current) && SafeFileOps.IsReparsePoint(current)) return true;
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase)) break;
            current = parent;
        }
        return false;
    }

    public static Change Relocate(IJournalSink? journal, string folderId, string target, bool moveFiles = false) =>
        RelocateCore(journal, folderId, target, moveFiles,
            guid => ReadPath(guid),
            (guid, path) => { var g = guid; return SHSetKnownFolderPath(ref g, 0, IntPtr.Zero, path); });

    internal static Change RelocateCore(IJournalSink? journal, string folderId, string target, bool moveFiles,
        Func<Guid, string?> readPath, Func<Guid, string, int> setPath)
    {
        if (Platform.UserContext.IsRedirected)
            return new Change(ChangeKind.Refused, "knownfolder:" + folderId,
                Loc.Tr("Перенос системной папки недоступен при повышении прав под другой учётной записью администратора."),
                null, isError: true);
        var def = Folders.FirstOrDefault(f => string.Equals(f.Id, folderId, StringComparison.OrdinalIgnoreCase));
        if (def.Guid == Guid.Empty)
            throw new InvalidOperationException(Loc.Tr($"Неизвестная папка пользователя: {folderId}"));
        if (!IsAllowedTarget(target, out var reason))
            throw new InvalidOperationException(reason);
        var fullTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        var before = readPath(def.Guid);
        if (before is null)
            throw new InvalidOperationException(Loc.Tr("Не удалось прочитать текущий путь папки."));
        var fullBefore = Path.TrimEndingDirectorySeparator(Path.GetFullPath(before));
        if (string.Equals(fullBefore, fullTarget, StringComparison.OrdinalIgnoreCase))
            return new Change(ChangeKind.Skip, $"knownfolder:{def.Id}", Loc.Tr("Папка уже расположена по этому пути."), null);
        if (IsNestedPath(fullBefore, fullTarget))
            return new Change(ChangeKind.Refused, $"knownfolder:{def.Id}",
                Loc.Tr("Целевая папка не может быть вложена в исходную папку (или содержать её)."), null, isError: true);

        var plan = new List<KnownFolderMovedEntry>();
        var skipped = 0;
        if (moveFiles)
        {
            if (journal is null || !Directory.Exists(fullBefore) || SafeFileOps.IsReparsePoint(fullBefore))
                throw new InvalidOperationException(Loc.Tr("Перенос файлов требует доступной исходной папки и журнала."));
            skipped = PlanMoves(fullBefore, fullTarget, plan);
        }
        var beforeData = new KnownFolderData(def.Id, before);
        var afterData = new KnownFolderData(def.Id, fullTarget, moveFiles ? plan.ToArray() : null)
            { MoveRequested = moveFiles };
        var intended = JsonSerializer.Serialize(afterData);
        var entryId = journal?.RecordPending("knownfolder", $"knownfolder:{def.Id}",
            JsonSerializer.Serialize(beforeData), $"move to {fullTarget}", intended);
        try { SafeFileOps.EnsureSafeDirectory(fullTarget); }
        catch (Exception ex)
        {
            if (entryId is not null) journal?.Complete(entryId, null, "Refused");
            throw new InvalidOperationException(Loc.Tr($"Не удалось подготовить целевую папку: {ex.Message}"));
        }
        var hr = setPath(def.Guid, fullTarget);
        var live = readPath(def.Guid);
        if (hr != 0 || !string.Equals(live, fullTarget, StringComparison.OrdinalIgnoreCase))
        {
            if (live is not null && !string.Equals(live, before, StringComparison.OrdinalIgnoreCase))
                setPath(def.Guid, before);
            live = readPath(def.Guid);
            if (live is not null && !string.Equals(live, before, StringComparison.OrdinalIgnoreCase))
            {
                afterData = afterData with { Path = live, Moved = null, MoveRequested = false };
                if (entryId is not null) journal?.Complete(entryId, JsonSerializer.Serialize(afterData), "Applied");
                return new Change(ChangeKind.Change, $"knownfolder:{def.Id}",
                    Loc.Tr($"Перенос папки применён частично (код 0x{hr:X8}); путь восстанавливается через откат."),
                    new KnownFolderRevertStep(beforeData, afterData), isError: true);
            }
            if (entryId is not null && live is not null) journal?.Complete(entryId, null, "Refused");
            return new Change(ChangeKind.Refused, $"knownfolder:{def.Id}",
                Loc.Tr($"Windows отклонила перенос папки (код 0x{hr:X8})."), null, isError: true);
        }

        var moved = 0;
        var failed = 0;
        foreach (var item in plan)
        {
            try
            {
                SafeFileOps.EnsureSafeDirectory(Path.GetDirectoryName(item.NewPath)!);
                if (!Matches(item, item.OriginalPath)) { failed++; continue; }
                File.Move(item.OriginalPath, item.NewPath);
                moved++;
            }
            catch (Exception ex) when (IsMoveFailure(ex)) { failed++; }
        }
        // Keep the original plan even after a partial move. On retry both locations are reconciled.
        if (entryId is not null) journal?.Complete(entryId, intended, "Applied");
        var note = !moveFiles
            ? Loc.Tr(" Файлы не переносились (изменён только путь).")
            : Loc.Tr($" Перенесено файлов: {moved}, не перенесено: {failed + skipped}");
        return new Change(ChangeKind.Change, $"knownfolder:{def.Id}",
            Loc.Tr($"Папка «{Loc.Tr(def.Title)}» теперь: {fullTarget}.") + note,
            new KnownFolderRevertStep(beforeData, afterData), isError: failed + skipped > 0);
    }

    internal static bool IsNestedPath(string pathA, string pathB)
    {
        var a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(pathA));
        var b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(pathB));
        return b.StartsWith(a + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || a.StartsWith(b + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    internal const int MaxTrackedMovedFiles = 50_000;

    internal const int MaxPlanBytes = 48 * 1024 * 1024;

    private static bool IsMoveFailure(Exception e) =>
        e is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException;

    private static string Fingerprint(string path)
    {
        using var fs = SafeFileOps.OpenLocalRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs));
    }

    private static bool Matches(KnownFolderMovedEntry item, string path) =>
        !HasReparseAncestor(path) && !SafeFileOps.IsReparsePoint(path)
        && (item.ContentHash is null || item.ContentHash == Fingerprint(path));

    internal static int PlanMoves(string source, string target, List<KnownFolderMovedEntry> plan,
        int budget = MaxPlanBytes)
    {
        var pending = new Stack<(string From, string To)>();
        pending.Push((source, target));
        int skipped = 0;
        while (pending.TryPop(out var pair))
        {
            foreach (var file in Directory.EnumerateFileSystemEntries(pair.From))
            {
                var dest = Path.Combine(pair.To, Path.GetFileName(file));
                if (SafeFileOps.IsReparsePoint(file) || SafeFileOps.IsReparsePoint(dest)
                    || (File.GetAttributes(file) & SafeFileOps.RemoteContentAttributes) != 0)
                { skipped++; continue; }
                if (Directory.Exists(file))
                {
                    if (File.Exists(dest)) skipped++;
                    else pending.Push((file, dest));
                    continue;
                }
                if (File.Exists(dest) || Directory.Exists(dest)) { skipped++; continue; }
                KnownFolderMovedEntry item;
                try { item = new(file, dest) { ContentHash = Fingerprint(file) }; }
                catch (Exception ex) when (IsMoveFailure(ex)) { skipped++; continue; }
                // AfterJson is itself a string in the journal. Count both layers of escaping.
                budget -= JsonSerializer.SerializeToUtf8Bytes(JsonSerializer.Serialize(item)).Length + 1;
                if (budget < 0 || plan.Count >= MaxTrackedMovedFiles)
                    throw new InvalidOperationException(Loc.Tr("План переноса превышает лимит журнала. Перенесите файлы меньшими группами."));
                plan.Add(item);
            }
        }
        return skipped;
    }

    internal static RevertOutcome RestoreMovedFiles(IEnumerable<KnownFolderMovedEntry> moved, out string? problem)
    {
        problem = null;
        foreach (var item in moved)
        {
            problem = item.OriginalPath;
            try
            {
                bool oldExists = File.Exists(item.OriginalPath), newExists = File.Exists(item.NewPath);
                if (oldExists == newExists || Directory.Exists(item.OriginalPath) || Directory.Exists(item.NewPath))
                    return RevertOutcome.Conflict;
                if (oldExists)
                {
                    if (item.ContentHash is null || !Matches(item, item.OriginalPath)) return RevertOutcome.Conflict;
                    continue;
                }
                if (!Matches(item, item.NewPath)) return RevertOutcome.Conflict;
                SafeFileOps.EnsureSafeDirectory(Path.GetDirectoryName(item.OriginalPath)!);
                File.Move(item.NewPath, item.OriginalPath);
                if (!Matches(item, item.OriginalPath)) return RevertOutcome.Failed;
            }
            catch (Exception ex) when (IsMoveFailure(ex)) { return RevertOutcome.Failed; }
        }
        problem = null;
        return RevertOutcome.Restored;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(ref Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHSetKnownFolderPath(ref Guid rfid, uint dwFlags, IntPtr hToken, string pszPath);
}

public sealed record KnownFolderMovedEntry(string OriginalPath, string NewPath)
{
    public string? ContentHash { get; init; }
}

public sealed record KnownFolderData(string Id, string Path, KnownFolderMovedEntry[]? Moved = null)
{
    public bool? MoveRequested { get; init; }
}

public sealed class KnownFolderRevertStep : IRevertStep
{
    private readonly string _id;
    private readonly string _before;
    private readonly string _after;
    private readonly KnownFolderMovedEntry[] _moved;
    private readonly bool _unknownPlan;
    private string? _problem;
    private readonly Guid _guid;

    private readonly Func<Guid, string?> _read;
    private readonly Func<Guid, string, int> _write;

    public KnownFolderRevertStep(KnownFolderData beforeData, KnownFolderData afterData,
        Func<Guid, string?>? read = null, Func<Guid, string, int>? write = null)
    {
        _id = beforeData.Id;
        _before = beforeData.Path;
        _after = afterData.Path;
        _moved = afterData.Moved ?? [];
        _unknownPlan = afterData.MoveRequested != false && afterData.Moved is null;
        _guid = FolderRelocationService.Folders.FirstOrDefault(f => f.Id == _id).Guid;
        _read = read ?? (g => FolderRelocationService.ReadPath(g));
        _write = write ?? ((g, p) => { var local = g; return SHSetKnownFolderPath(ref local, 0, IntPtr.Zero, p); });
    }

    public string Description => _unknownPlan ? Loc.Tr("Нет плана переноса. Сверьте обе папки вручную.")
        : $"known folder {_id}: {_problem ?? _before}";

    public RevertOutcome Revert()
    {
        if (_guid == Guid.Empty) return RevertOutcome.Failed;
        var live = _read(_guid);
        if (live is null) return RevertOutcome.Failed;
        if (_unknownPlan) return RevertOutcome.Conflict;
        var already = string.Equals(Path.TrimEndingDirectorySeparator(live), Path.TrimEndingDirectorySeparator(_before), StringComparison.OrdinalIgnoreCase);
        if (!already && !string.Equals(Path.TrimEndingDirectorySeparator(live), Path.TrimEndingDirectorySeparator(_after), StringComparison.OrdinalIgnoreCase))
            return RevertOutcome.Conflict;
        var result = FolderRelocationService.RestoreMovedFiles(_moved, out _problem);
        if (result != RevertOutcome.Restored) return result;
        if (already) return RevertOutcome.AlreadyRestored;
        var hr = _write(_guid, _before);
        if (hr != 0) return RevertOutcome.Failed;
        var verify = _read(_guid);
        return verify is not null && string.Equals(Path.TrimEndingDirectorySeparator(verify), Path.TrimEndingDirectorySeparator(_before), StringComparison.OrdinalIgnoreCase)
            ? RevertOutcome.Restored : RevertOutcome.Failed;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHSetKnownFolderPath(ref Guid rfid, uint dwFlags, IntPtr hToken, string pszPath);
}

public sealed record OptionalFeatureRow(string Name, string State);

/// <summary>W12: optional Windows features from a CLOSED allowlist only. State is read with
/// DISM/PowerShell; changing a feature is an explicit, confirmed, restore-point-gated action
/// (irreversible from OptiBox's point of view - Windows may need a reboot).</summary>
public static class OptionalFeaturesService
{
    public static readonly IReadOnlyList<(string Name, string Title)> Allowlist =
    [
        ("Microsoft-Windows-Subsystem-Linux", "Подсистема Windows для Linux (WSL)"),
        ("VirtualMachinePlatform", "Платформа виртуальных машин"),
        ("HypervisorPlatform", "Платформа гипервизора Windows"),
        ("Containers-DisposableClientVM", "Windows Sandbox"),
        ("NetFx3", ".NET Framework 3.5"),
    ];

    public static bool IsAllowed(string? name) =>
        Allowlist.Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<OptionalFeatureRow> Read()
    {
        var names = string.Join(",", Allowlist.Select(f => "'" + f.Name + "'"));
        var script = $"Get-WindowsOptionalFeature -Online -FeatureName {names} | Select-Object FeatureName,State | ConvertTo-Json -Compress";
        var json = PowerShellProbe.RunJson(script, 40_000);
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            var rows = new List<OptionalFeatureRow>();
            void Add(JsonElement e)
            {
                var name = e.TryGetProperty("FeatureName", out var n) ? n.GetString() ?? "" : "";
                var state = e.TryGetProperty("State", out var s) ? s.ToString() : "";
                if (name.Length > 0) rows.Add(new OptionalFeatureRow(name, state));
            }
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
                foreach (var item in doc.RootElement.EnumerateArray()) Add(item);
            else if (doc.RootElement.ValueKind == JsonValueKind.Object) Add(doc.RootElement);
            return rows;
        }
        catch (JsonException) { return []; }
    }

    public static (bool Ok, bool RebootRequired, string Detail) Set(string feature, bool enable)
    {
        if (!IsAllowed(feature))
            return (false, false, Loc.Tr("Компонент не входит в разрешённый список."));
        var dism = Path.Combine(Environment.SystemDirectory, "dism.exe");
        if (!File.Exists(dism)) return (false, false, Loc.Tr("dism.exe не найден."));
        var args = enable
            ? new[] { "/Online", "/Enable-Feature", $"/FeatureName:{feature}", "/All", "/NoRestart" }
            : new[] { "/Online", "/Disable-Feature", $"/FeatureName:{feature}", "/NoRestart" };
        var result = ProcessProbe.RunWithExit(dism, args, 600_000);
        if (result is null) return (false, false, Loc.Tr("DISM не завершился за отведённое время."));
        var output = result.Value.Output;
        var reboot = output.Contains("3010", StringComparison.Ordinal)
            || output.Contains("reboot", StringComparison.OrdinalIgnoreCase)
            || output.Contains("перезагруз", StringComparison.OrdinalIgnoreCase);
        var ok = result.Value.ExitCode is 0 or 3010;
        var detail = ok
            ? Loc.Tr($"Компонент {feature}: {(enable ? Loc.Tr("включён") : Loc.Tr("отключён"))}.") + (reboot ? " " + Loc.Tr("Требуется перезагрузка.") : "")
            : Loc.Tr($"DISM вернул код {result.Value.ExitCode} для {feature}.");
        return (ok, reboot, detail);
    }
}

/// <summary>W13: own Explorer context-menu verbs under HKCU only (no system CLSIDs, no HKLM).
/// Journaled through RegistryService so the revert restores the exact prior values.</summary>
public static class ContextMenuService
{
    public sealed record VerbDef(string Id, string KeyPath, string Title, string Command);

    public static IReadOnlyList<VerbDef> Verbs(string exePath) =>
    [
        new("optibox.open-directory", @"HKCU:\Software\Classes\Directory\shell\OptiBox",
            "Открыть в OptiBox", $"\"{exePath}\" \"%V\""),
        new("optibox.open-directory-background", @"HKCU:\Software\Classes\Directory\Background\shell\OptiBox",
            "Открыть в OptiBox", $"\"{exePath}\" \"%V\""),
        new("optibox.open-file", @"HKCU:\Software\Classes\*\shell\OptiBox",
            "Открыть в OptiBox", $"\"{exePath}\" \"%1\""),
    ];

    public static VerbDef? Find(string id, string exePath) =>
        Verbs(exePath).FirstOrDefault(v => string.Equals(v.Id, id, StringComparison.OrdinalIgnoreCase));

    public static Change SetVerb(IJournalSink? journal, string exePath, string verbId, bool enable)
    {
        var verb = Find(verbId, exePath) ?? throw new InvalidOperationException(Loc.Tr($"Неизвестный пункт меню: {verbId}"));
        if (string.IsNullOrWhiteSpace(exePath) || !Path.IsPathFullyQualified(exePath))
            throw new InvalidOperationException(Loc.Tr("Путь к OptiBox.exe некорректен."));
        var cs = new ChangeSet();
        var reg = new RegistryService(journal);
        var changes = new List<Change>
        {
            reg.Write(cs, verb.KeyPath, "", RegistryValueKind.String, enable ? Loc.Tr(verb.Title) : "", remove: !enable),
            reg.Write(cs, verb.KeyPath + @"\command", "", RegistryValueKind.String, enable ? verb.Command : "", remove: !enable),
        };
        var ok = changes.All(c => c.Kind is ChangeKind.Change or ChangeKind.Skip or ChangeKind.NotApplicable);
        return new Change(ok ? ChangeKind.Change : ChangeKind.Refused, verb.KeyPath,
            ok ? Loc.Tr($"Пункт меню «{Loc.Tr(verb.Title)}» {(enable ? Loc.Tr("добавлен") : Loc.Tr("удалён"))}.")
               : Loc.Tr("Не удалось изменить пункт меню."),
            ok ? new ChangeSetRevertStep(cs) : null, isError: !ok);
    }
}

public sealed record WallpaperData(string Path);

/// <summary>W13: desktop wallpaper through SystemParametersInfo (SPI_GET/SETDESKWALLPAPER),
/// journal-first with a revert step that restores the previous image. Only local JPG/PNG/BMP
/// files up to 50 MB are accepted.</summary>
public static class WallpaperService
{
    private const uint SpiGetDeskWallpaper = 0x0073;
    private const uint SpiSetDeskWallpaper = 0x0014;
    private const uint SpifUpdateIniFile = 0x01;
    private const uint SpifSendChange = 0x02;

    public static string? ReadCurrent()
    {
        try
        {
            var sb = new StringBuilder(1024);
            return SystemParametersInfoGet(SpiGetDeskWallpaper, (uint)sb.Capacity, sb, 0) ? sb.ToString() : null;
        }
        catch
        {
            return null;
        }
    }

    public static bool IsAllowedImage(string path, out string reason)
    {
        reason = "";
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) { reason = Loc.Tr("Укажите полный путь к файлу изображения."); return false; }
        var full = Path.GetFullPath(path);
        if (!File.Exists(full)) { reason = Loc.Tr("Файл изображения не найден."); return false; }
        var ext = Path.GetExtension(full).ToLowerInvariant();
        if (ext is not (".jpg" or ".jpeg" or ".png" or ".bmp")) { reason = Loc.Tr("Поддерживаются только JPG, PNG и BMP."); return false; }
        if (SafeFileOps.IsReparsePoint(full)) { reason = Loc.Tr("Файл является ссылкой — отклонено."); return false; }
        try
        {
            if (new FileInfo(full).Length > 50L * 1024 * 1024) { reason = Loc.Tr("Файл больше 50 МБ."); return false; }
        }
        catch { reason = Loc.Tr("Файл недоступен."); return false; }
        return true;
    }

    public static Change Set(IJournalSink? journal, string imagePath) =>
        SetCore(journal, imagePath, ReadCurrent, SystemParametersInfoSetNative);

    private static bool SystemParametersInfoSetNative(string path) =>
        SystemParametersInfoSet(SpiSetDeskWallpaper, 0, path, SpifUpdateIniFile | SpifSendChange);

    internal static Change SetCore(IJournalSink? journal, string imagePath,
        Func<string?> readCurrent, Func<string, bool> applyImage)
    {
        if (Platform.UserContext.IsRedirected)
            return new Change(ChangeKind.Refused, "wallpaper",
                Loc.Tr("Смена обоев недоступна при повышении прав под другой учётной записью администратора."),
                null, isError: true);
        if (!IsAllowedImage(imagePath, out var why))
            throw new InvalidOperationException(why);
        var full = Path.GetFullPath(imagePath);
        var before = readCurrent() ?? "";
        if (string.Equals(before, full, StringComparison.OrdinalIgnoreCase))
            return new Change(ChangeKind.Skip, "wallpaper", Loc.Tr("Обои уже установлены."), null);
        var beforeData = new WallpaperData(before);
        var afterData = new WallpaperData(full);
        var entryId = journal?.RecordPending("wallpaper", "wallpaper", JsonSerializer.Serialize(beforeData),
            $"wallpaper {Path.GetFileName(full)}", JsonSerializer.Serialize(afterData));
        var applied = applyImage(full);
        var live = readCurrent() ?? "";
        if (!applied || !string.Equals(live, full, StringComparison.OrdinalIgnoreCase))
        {
            if (!string.Equals(live, before, StringComparison.OrdinalIgnoreCase))
            {
                afterData = afterData with { Path = live };
                if (entryId is not null) journal?.Complete(entryId, JsonSerializer.Serialize(afterData), "Applied");
                return new Change(ChangeKind.Change, "wallpaper",
                    Loc.Tr("Смена обоев подтверждена частично — доступен откат через журнал."),
                    new WallpaperRevertStep(beforeData, afterData), isError: true);
            }
            if (entryId is not null) journal?.Complete(entryId, null, "Refused");
            return new Change(ChangeKind.Refused, "wallpaper",
                Loc.Tr("Windows не приняла файл обоев (поддерживаются JPG/PNG/BMP)."), null, isError: true);
        }
        if (entryId is not null) journal?.Complete(entryId, JsonSerializer.Serialize(afterData), "Applied");
        return new Change(ChangeKind.Change, "wallpaper",
            Loc.Tr($"Обои рабочего стола изменены: {Path.GetFileName(full)}."),
            new WallpaperRevertStep(beforeData, afterData));
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoGet(uint uiAction, uint uiParam, StringBuilder pvParam, uint fWinIni);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoSet(uint uiAction, uint uiParam, string pvParam, uint fWinIni);
}

public sealed class WallpaperRevertStep : IRevertStep
{
    private readonly string _before;
    private readonly string _after;
    private readonly Func<string?> _read;
    private readonly Func<string, bool> _write;
    public WallpaperRevertStep(WallpaperData before, WallpaperData after,
        Func<string?>? read = null, Func<string, bool>? write = null)
    {
        _before = before.Path; _after = after.Path;
        _read = read ?? WallpaperService.ReadCurrent;
        _write = write ?? (p => SystemParametersInfoSet(0x0014, 0, p, 0x01 | 0x02));
    }

    public string Description => $"wallpaper: {_before}";

    public RevertOutcome Revert()
    {
        var live = _read() ?? "";
        if (string.Equals(live, _before, StringComparison.OrdinalIgnoreCase)) return RevertOutcome.AlreadyRestored;
        if (!string.Equals(live, _after, StringComparison.OrdinalIgnoreCase)) return RevertOutcome.Conflict;
        if (string.IsNullOrWhiteSpace(_before) || !File.Exists(_before)) return RevertOutcome.Failed;
        if (!_write(_before)) return RevertOutcome.Failed;
        var verify = _read() ?? "";
        return string.Equals(verify, _before, StringComparison.OrdinalIgnoreCase) ? RevertOutcome.Restored : RevertOutcome.Failed;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoSet(uint uiAction, uint uiParam, string pvParam, uint fWinIni);
}

/// <summary>W13: UAC state is READ-ONLY. OptiBox never changes EnableLUA / ConsentPromptBehaviorAdmin
/// (a wrong value can lock the owner out); the UI shows the current values and opens Windows settings.</summary>
public sealed record UacState(int EnableLua, int ConsentPromptBehaviorAdmin, int PromptOnSecureDesktop);

public static class UacInfoService
{
    private const string Policies = @"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";

    public static UacState Read()
    {
        static int Get(string name, int fallback) =>
            RegistryService.ReadValue(Policies, name) is { Existed: true, Raw: int v } ? v : fallback;
        return new UacState(Get("EnableLUA", 1), Get("ConsentPromptBehaviorAdmin", 5), Get("PromptOnSecureDesktop", 1));
    }
}

/// <summary>W13: per-user PATH only (HKCU\Environment). Validated entries, journaled, revertable.
/// System PATH and machine variables are never touched.</summary>
public static class UserPathService
{
    public const string EnvironmentKey = @"HKCU:\Environment";

    public static string[] Read()
    {
        var value = RegistryService.ReadValue(EnvironmentKey, "Path");
        if (value is not { Existed: true, Raw: string raw } || string.IsNullOrWhiteSpace(raw)) return [];
        return raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public static bool IsValidEntry(string entry, out string reason)
    {
        reason = "";
        var e = entry.Trim();
        if (e.Length == 0 || e.Length > 260) { reason = Loc.Tr("пустая или слишком длинная запись"); return false; }
        if (e.Any(c => char.IsControl(c) || c is '"' or '*' or '?' or '<' or '>' or '|')) { reason = Loc.Tr("недопустимые символы"); return false; }
        if (e.Contains("..", StringComparison.Ordinal)) { reason = Loc.Tr("сегмент '..' запрещён"); return false; }
        var hasVar = e.StartsWith('%') && e.IndexOf('%', 1) > 1;
        if (!hasVar && !Path.IsPathFullyQualified(e)) { reason = Loc.Tr("нужен полный путь или %ПЕРЕМЕННАЯ%"); return false; }
        if (e.StartsWith(@"\\", StringComparison.Ordinal)) { reason = Loc.Tr("сетевые пути не поддерживаются"); return false; }
        return true;
    }

    public static Change Write(IJournalSink? journal, IReadOnlyList<string> entries)
    {
        var cleaned = new List<string>();
        foreach (var raw in entries)
        {
            var e = (raw ?? "").Trim().TrimEnd('\\');
            if (e.Length == 0) continue;
            if (!IsValidEntry(e, out var why))
                return new Change(ChangeKind.Refused, EnvironmentKey + "\\Path", Loc.Tr($"Запись PATH отклонена ({why}): {raw}"), null, isError: true);
            if (!cleaned.Contains(e, StringComparer.OrdinalIgnoreCase)) cleaned.Add(e);
        }
        if (cleaned.Count > 60)
            return new Change(ChangeKind.Refused, EnvironmentKey + "\\Path", Loc.Tr("Слишком много записей PATH (максимум 60)."), null, isError: true);
        var joined = string.Join(';', cleaned);
        if (joined.Length > 4000)
            return new Change(ChangeKind.Refused, EnvironmentKey + "\\Path", Loc.Tr("PATH длиннее 4000 символов."), null, isError: true);

        var cs = new ChangeSet();
        var change = new RegistryService(journal).Write(cs, EnvironmentKey, "Path", RegistryValueKind.ExpandString, joined);
        if (change.Kind is ChangeKind.Refused or ChangeKind.NotApplicable || change.IsError)
            return new Change(ChangeKind.Refused, EnvironmentKey + "\\Path", change.Detail, null, isError: true);
        if (change.Kind == ChangeKind.Skip)
            return new Change(ChangeKind.Skip, EnvironmentKey + "\\Path", change.Detail, null);
        return new Change(ChangeKind.Change, EnvironmentKey + "\\Path",
            Loc.Tr($"Пользовательский PATH сохранён ({cleaned.Count} записей)."),
            new ChangeSetRevertStep(cs));
    }
}
