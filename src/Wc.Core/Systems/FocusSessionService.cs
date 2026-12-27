using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Wc.Core.Platform;
using Wc.Core.Primitives;

namespace Wc.Core.Systems;

public sealed record ClosedAppInfo(string Name, string ImagePath, string? CommandLineSafe = null);

public sealed class FocusSessionManifest
{
    public int SchemaVersion { get; set; } = 1;
    public Guid SessionId { get; set; }
    public Guid? OptiBoxJournalSessionId { get; set; }
    public DateTime StartedUtc { get; set; }
    public DateTime? PlannedEndUtc { get; set; }
    public bool IsActive { get; set; }
    public string PreviousPowerPlanGuid { get; set; } = "";
    public string AppliedPowerPlanGuid { get; set; } = "";
    public List<string> DisabledTaskPaths { get; set; } = [];
    public List<string> SkippedAlreadyDisabledTaskPaths { get; set; } = [];
    public List<ClosedAppInfo> ClosedApps { get; set; } = [];
    public List<string> UnclosedAppNotes { get; set; } = [];

    public bool Validate(out string reason)
    {
        reason = "";
        if (SchemaVersion != 1) { reason = "SchemaVersion != 1"; return false; }
        if (SessionId == Guid.Empty) { reason = "пустой SessionId манифеста"; return false; }
        if (!Guid.TryParse(PreviousPowerPlanGuid, out _) || !Guid.TryParse(AppliedPowerPlanGuid, out _))
        { reason = "некорректный GUID плана питания"; return false; }
        if (DisabledTaskPaths is null || DisabledTaskPaths.Count > 10 || SkippedAlreadyDisabledTaskPaths is null || SkippedAlreadyDisabledTaskPaths.Count > 10)
        { reason = "слишком много задач в манифесте (лимит 10)"; return false; }
        foreach (var p in DisabledTaskPaths.Concat(SkippedAlreadyDisabledTaskPaths))
        {
            if (string.IsNullOrWhiteSpace(p) || p.Length > 512 || !p.StartsWith('\\') || p.Contains("..", StringComparison.Ordinal))
            { reason = "некорректный путь задачи планировщика"; return false; }
            if (p.EndsWith('\\')) { reason = "путь задачи не должен заканчиваться слэшем"; return false; }
            if (TaskManager.IsProtectedStartupTaskPath(p)) { reason = "защищённая задача планировщика в манифесте"; return false; }
        }
        if (ClosedApps is null || ClosedApps.Count > 15)
        { reason = "слишком много закрытых приложений (лимит 15)"; return false; }
        foreach (var a in ClosedApps)
        {
            if (a is null || string.IsNullOrWhiteSpace(a.Name) || a.Name.Length > 200 || !IsAllowedAppImage(a.ImagePath, out reason))
                return false;
            if (!string.IsNullOrEmpty(a.CommandLineSafe))
            { reason = "перезапуск приложений с аргументами командной строки запрещён"; return false; }
        }
        if (UnclosedAppNotes is null || UnclosedAppNotes.Count > 100)
        { reason = "слишком большой список незакрытых приложений"; return false; }
        return true;
    }

    internal static readonly HashSet<string> ForbiddenImageNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd.exe", "powershell.exe", "pwsh.exe", "wscript.exe", "cscript.exe", "mshta.exe", "rundll32.exe",
        "regsvr32.exe", "wmic.exe", "certutil.exe", "bitsadmin.exe", "forfiles.exe",
    };

    public static bool IsAllowedAppImage(string? imagePath, out string reason)
    {
        reason = "";
        if (string.IsNullOrWhiteSpace(imagePath) || !Path.IsPathFullyQualified(imagePath) || !imagePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        { reason = "путь приложения должен быть абсолютным путём к .exe"; return false; }
        if (imagePath.StartsWith(@"\\", StringComparison.Ordinal))
        { reason = "сетевые пути UNC запрещены"; return false; }
        var leaf = Path.GetFileName(imagePath);
        if (ForbiddenImageNames.Contains(leaf) || leaf.Length <= 4)
        { reason = $"перезапуск интерпретатора/системного исполнителя «{leaf}» запрещён"; return false; }
        return true;
    }
}

public sealed record FocusTaskPlanResult(IReadOnlyList<string> ToDisable,
    IReadOnlyList<string> AlreadyDisabled, IReadOnlyList<string> RejectedProtected);

public static class FocusSessionPlanner
{
    public const int MaxTasks = 10;
    public const int MaxProcesses = 15;

    public static string FullTaskPath(string? taskPath, string? taskName)
    {
        var folder = (taskPath ?? "").Trim();
        if (!folder.StartsWith('\\')) folder = "\\" + folder;
        folder = folder.TrimEnd('\\');
        return folder + "\\" + (taskName ?? "").Trim();
    }

    public static FocusTaskPlanResult BuildPlan(IEnumerable<string>? currentlyEnabledTasks,
        IEnumerable<string>? requestedTaskPaths, int maxTasks = MaxTasks)
    {
        maxTasks = Math.Max(1, maxTasks);
        var enabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in currentlyEnabledTasks ?? [])
            if (!string.IsNullOrWhiteSpace(t)) enabled.Add(t.Trim());

        var toDisable = new List<string>();
        var already = new List<string>();
        var rejected = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in requestedTaskPaths ?? [])
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var p = raw.Trim();
            if (!seen.Add(p)) continue;
            if (TaskManager.IsProtectedStartupTaskPath(p) || p.Contains(@"\Microsoft\", StringComparison.OrdinalIgnoreCase))
            {
                rejected.Add(p);
                continue;
            }
            if (enabled.Contains(p)) toDisable.Add(p);
            else already.Add(p); // already disabled before the session -> NEVER re-enable on restore
        }

        if (toDisable.Count > maxTasks)
            throw new ArgumentException($"Focus session task limit is {maxTasks} (got {toDisable.Count}).", nameof(requestedTaskPaths));

        return new FocusTaskPlanResult(toDisable, already, rejected);
    }
}

public sealed record PowerRestoreDecision(bool NeedsChange, string TargetPowerGuid, bool PowerChangedManually);

public static class FocusRestorePlanner
{
    public static PowerRestoreDecision BuildPowerRestore(string previousPowerPlanGuid,
        string appliedPowerPlanGuid, string currentPowerPlanGuid)
    {
        var prev = NormGuid(previousPowerPlanGuid);
        var applied = NormGuid(appliedPowerPlanGuid);
        var current = NormGuid(currentPowerPlanGuid);
        if (prev.Length == 0) return new PowerRestoreDecision(false, "", true);
        if (current.Length == 0) return new PowerRestoreDecision(false, prev, true); // unknown live plan: do not overwrite

        if (current == applied)
        {
            var need = current != prev;
            return new PowerRestoreDecision(need, prev, false);
        }
        if (current == prev) return new PowerRestoreDecision(false, prev, false);

        // User changed the power plan to a third value while the session was running: keep theirs.
        return new PowerRestoreDecision(false, current, true);
    }

    private static string NormGuid(string? s) =>
        Guid.TryParse(s, out var g) ? g.ToString("D") : "";
}

/// <summary>Strict, reparse-safe manifest persistence in %LOCALAPPDATA%\OptiBox\focus-session.json.
/// Unknown JSON fields are rejected; unknown/damaged files never produce an active session.</summary>
public sealed class FocusSessionStore
{
    public const long MaxManifestBytes = 256 * 1024;

    private readonly string _path;
    private readonly Func<string, bool> _isReparse;
    private readonly long _maxBytes;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public FocusSessionStore(string? pathOverride = null, Func<string, bool>? isReparsePoint = null,
        long maxBytes = MaxManifestBytes)
    {
        _path = pathOverride ?? Path.Combine(WcPaths.DefaultRoot, "focus-session.json");
        _isReparse = isReparsePoint ?? SafeFileOps.IsReparsePoint;
        _maxBytes = Math.Max(256, maxBytes);
    }

    public string FilePath => _path;

    public void Save(FocusSessionManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (!manifest.Validate(out var reason))
            throw new ArgumentException("Invalid focus session manifest: " + reason, nameof(manifest));
        SafeFileOps.WriteAllTextNoFollow(_path, JsonSerializer.Serialize(manifest, JsonOptions), new UTF8Encoding(false));
    }

    public bool TryRead(out FocusSessionManifest? manifest, out string? reason)
    {
        manifest = null;
        reason = null;
        try
        {
            if (!File.Exists(_path)) return false;
            if (_isReparse(_path)) { reason = "манифест является ссылкой (reparse point)"; return false; }
            var info = new FileInfo(_path);
            if (info.Length <= 0 || info.Length > _maxBytes) { reason = "манифест пуст или превышает лимит 256 КБ"; return false; }

            var bytes = SafeFileOps.ReadAllBytesNoFollowLimited(_path, _maxBytes);
            var loaded = JsonSerializer.Deserialize<FocusSessionManifest>(bytes, JsonOptions);
            if (loaded is null || !loaded.Validate(out reason)) { reason ??= "манифест не прошёл проверку"; return false; }
            manifest = loaded;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            reason = ex.Message;
            return false;
        }
    }
}

public static class FocusAppRelauncher
{
    public static (bool Ok, ProcessStartInfo? Psi, string Reason) BuildStartInfo(string? imagePath,
        Func<string, bool>? fileExists = null, Func<string, bool>? isReparsePoint = null)
    {
        if (!FocusSessionManifest.IsAllowedAppImage(imagePath, out var reason)) return (false, null, reason);
        var full = Path.GetFullPath(imagePath!);
        var existsCheck = fileExists ?? File.Exists;
        var reparseCheck = isReparsePoint ?? SafeFileOps.IsReparsePoint;
        try
        {
            if (!existsCheck(full)) return (false, null, "исходный файл приложения больше не существует");
            if (reparseCheck(full)) return (false, null, "файл приложения является ссылкой (reparse point)");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, null, "не удалось проверить файл приложения");
        }
        var psi = new ProcessStartInfo(full)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(full)!,
        };
        return (true, psi, "");
    }
}
