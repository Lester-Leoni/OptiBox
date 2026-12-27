using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Wc.Core.Catalog;
using Wc.Core.Platform;

namespace Wc.Core.Clean;

public sealed record UserCleanerImportResult(IReadOnlyList<CleanRule> Rules, string[] Exclusions,
    string[] Warnings, string[] Rejected);

/// <summary>W8: parser for user-supplied cleaner definitions in an INI-like format
/// (sections with FileKey/ExcludeKey lines). Rules are NEVER shipped with the program: the user
/// imports a file explicitly, sees a preview, and the result is converted into our own
/// <see cref="CleanRule"/> with risk=high and defaultSelected=false. Only whole-directory
/// keys are accepted (file masks other than * / *.* are rejected: our engine deletes whole
/// rule roots and must not delete more than the user asked for).</summary>
public static class UserCleanerImportService
{
    public const int MaxBytes = 256 * 1024;
    public const int MaxSections = 200;
    public const int MaxKeysPerSection = 50;

    private static readonly Dictionary<string, string> EnvMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["LOCALAPPDATA"] = "LOCALAPPDATA",
        ["APPDATA"] = "APPDATA",
        ["TEMP"] = "TMPDIR",
        ["TMP"] = "TMPDIR",
        ["WINDIR"] = "WINDIR",
        ["SYSTEMROOT"] = "WINDIR",
        ["PROGRAMDATA"] = "PROGRAMDATA",
        ["ALLUSERSPROFILE"] = "PROGRAMDATA",
        ["USERPROFILE"] = "HOME",
        ["SYSTEMDRIVE"] = "SYSTEMDRIVE",
        ["PROGRAMFILES"] = "PROGRAMFILES",
        ["PROGRAMFILES(X86)"] = "PROGRAMFILES_X86",
    };

    private static readonly Regex VarToken = new(@"%([^%]+)%", RegexOptions.CultureInvariant);

    public static UserCleanerImportResult Parse(string text, string? sourceName = null)
    {
        var warnings = new List<string>();
        var rejected = new List<string>();
        var rules = new List<CleanRule>();
        var exclusions = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
            return new UserCleanerImportResult([], [], [Loc.Tr("Файл пуст.")], []);
        if (Encoding.UTF8.GetByteCount(text) > MaxBytes)
            return new UserCleanerImportResult([], [], [], [Loc.Tr($"Файл больше {MaxBytes / 1024} КБ — импорт отклонён.")]);

        var sections = new List<(string Name, List<(string Key, string Value)> Pairs)>();
        List<(string Key, string Value)>? current = null;
        var lineNo = 0;
        foreach (var raw in text.Split(['\r', '\n'], StringSplitOptions.None))
        {
            lineNo++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#')) continue;
            if (line.StartsWith('[') && line.EndsWith(']') && line.Length > 2)
            {
                var name = line[1..^1].Trim().TrimEnd('*').Trim();
                if (name.Length == 0) { current = null; continue; }
                if (sections.Count >= MaxSections)
                {
                    rejected.Add(Loc.Tr($"Секция «{name}» (строка {lineNo}): превышен лимит секций ({MaxSections})."));
                    current = null;
                    continue;
                }
                current = [];
                sections.Add((name, current));
                continue;
            }
            var eq = line.IndexOf('=');
            if (eq <= 0 || current is null) continue;
            if (current.Count >= MaxKeysPerSection)
            {
                warnings.Add(Loc.Tr($"Секция «{sections[^1].Name}»: лишние ключи сверх {MaxKeysPerSection} проигнорированы."));
                continue;
            }
            current.Add((line[..eq].Trim(), line[(eq + 1)..].Trim()));
        }

        foreach (var (name, pairs) in sections)
        {
            // DetectOS: conservative - a section that names an older Windows only is skipped.
            var detectOs = pairs.FirstOrDefault(p => string.Equals(p.Key, "DetectOS", StringComparison.OrdinalIgnoreCase)).Value;
            if (!string.IsNullOrWhiteSpace(detectOs) && !IsSupportedOs(detectOs))
            {
                warnings.Add(Loc.Tr($"«{name}»: секция пропущена (DetectOS={detectOs})."));
                continue;
            }
            var paths = new List<CleanPath>();
            var sectionExclusions = new List<string>();
            var hasUnsupportedMask = false;
            var keys = pairs.Where(p => p.Key.StartsWith("FileKey", StringComparison.OrdinalIgnoreCase)
                || p.Key.StartsWith("ExcludeKey", StringComparison.OrdinalIgnoreCase)).ToArray();
            foreach (var (key, value) in keys)
            {
                var isExclude = key.StartsWith("ExcludeKey", StringComparison.OrdinalIgnoreCase);
                string? parsed;
                if (isExclude)
                {
                    parsed = ParseExclude(value);
                }
                else
                {
                    parsed = ParseFileKey(value, out var maskOk);
                    if (!maskOk) { hasUnsupportedMask = true; continue; }
                }
                if (parsed is null) continue;
                var template = ConvertTemplate(parsed);
                if (template is null)
                {
                    rejected.Add(Loc.Tr($"«{name}» / {key}: путь отклонён (нужен поддерживаемый %ПЕРЕМЕННАЯ% в начале, без '..', UNC и масок в папках): {value}"));
                    continue;
                }
                if (!IsSafeTemplate(template, out var why))
                {
                    rejected.Add(Loc.Tr($"«{name}» / {key}: путь отклонён политикой ({why}): {value}"));
                    continue;
                }
                if (isExclude) { if (!sectionExclusions.Contains(template, StringComparer.OrdinalIgnoreCase)) sectionExclusions.Add(template); }
                else if (!paths.Any(p => string.Equals(p.Path, template, StringComparison.OrdinalIgnoreCase)))
                    paths.Add(new CleanPath { Path = template, MinAgeDays = 1 });
            }
            if (hasUnsupportedMask)
                warnings.Add(Loc.Tr($"«{name}»: ключи с масками файлов (кроме * и *.*) пропущены — движок очищает папку целиком."));
            if (paths.Count == 0) continue;

            var slug = Slug(name);
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..8].ToLowerInvariant();
            var rule = new CleanRule
            {
                Id = $"user.clean.{slug}-{hash}",
                Category = "cleaning",
                Group = Loc.Tr("Пользовательские правила"),
                Title = name,
                Risk = "high",
                DefaultSelected = false,
                RequiresAdmin = false,
                RequiresReboot = false,
                Verification = new CatalogVerification
                {
                    Evidence = "Импортировано пользователем через собственный парсер OptiBox; правила не поставляются с программой",
                    VerifiedAt = DateTime.UtcNow.ToString("yyyy-MM-dd"),
                    References = ["user import"],
                },
                Paths = paths,
            };
            rules.Add(rule);
            exclusions.AddRange(sectionExclusions);
        }

        if (rules.Count == 0 && rejected.Count == 0)
            warnings.Add(Loc.Tr("Подходящих секций с FileKey не найдено."));
        return new UserCleanerImportResult(rules, exclusions.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            warnings.ToArray(), rejected.ToArray());
    }

    /// <summary>Re-validates a rule in the elevated agent: UI-provided rules are never trusted.
    /// Returns null when the rule must be dropped.</summary>
    public static CleanRule? SanitizeRule(CleanRule? rule, out string? reason)
    {
        reason = null;
        if (rule is null || string.IsNullOrWhiteSpace(rule.Id) || !rule.Id.StartsWith("user.clean.", StringComparison.Ordinal))
        { reason = "not a user rule"; return null; }
        if (rule.Id.Length > 80 || rule.Paths is not { Count: > 0 } || rule.Paths.Count > 200)
        { reason = "bad shape"; return null; }

        // Plan v3 S7: narrowly-scoped literal-path branch for verified NEW install-leftover folders.
        // Only this exact prefix may use a literal absolute path and keep MinAgeDays = 0; every
        // path is re-checked against DeletionPathPolicy and excluded from the entire Windows subtree.
        if (rule.Id.StartsWith(InstallLeftoverPrefix, StringComparison.Ordinal))
            return SanitizeInstallLeftoverRule(rule, out reason);
        var paths = new List<CleanPath>();
        foreach (var p in rule.Paths)
        {
            if (p is null || string.IsNullOrWhiteSpace(p.Path)) continue;
            if (!p.Path.StartsWith("${", StringComparison.Ordinal))
            { reason = "template must start with a variable"; return null; }
            if (!IsSafeTemplate(p.Path, out var why))
            { reason = why; return null; }
            paths.Add(new CleanPath { Path = p.Path, MinAgeDays = Math.Max(1, p.MinAgeDays) });
        }
        if (paths.Count == 0) { reason = "no valid paths"; return null; }
        return new CleanRule
        {
            Id = rule.Id,
            Category = "cleaning",
            Group = rule.Group,
            Title = rule.Title,
            Risk = "high",
            DefaultSelected = false,
            RequiresAdmin = false,
            RequiresReboot = false,
            Verification = rule.Verification ?? new CatalogVerification(),
            Paths = paths,
        };
    }

    public const string InstallLeftoverPrefix = "user.clean.installleftover.";

    private static CleanRule? SanitizeInstallLeftoverRule(CleanRule rule, out string? reason)
    {
        reason = null;
        if (rule.Paths.Count != 1) { reason = "install leftover rule must have exactly one path"; return null; }
        var raw = rule.Paths[0]?.Path ?? "";
        if (string.IsNullOrWhiteSpace(raw) || raw.StartsWith("${", StringComparison.Ordinal)
            || raw.Contains('%') || raw.Contains('*') || raw.Contains('?') || raw.StartsWith(@"\\", StringComparison.Ordinal))
        { reason = "install leftover path must be a literal local folder"; return null; }
        if (!Path.IsPathFullyQualified(raw)) { reason = "install leftover path is not absolute"; return null; }
        var segments = raw.Replace('/', '\\').Split('\\');
        if (segments.Any(s => s is "." or "..")) { reason = "relative segment in install leftover path"; return null; }

        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw)); }
        catch { reason = "invalid install leftover path"; return null; }

        var windir = Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        if (windir.Length > 0 && (string.Equals(full, windir, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(windir + @"\", StringComparison.OrdinalIgnoreCase)))
        { reason = "install leftover path is inside Windows directory — refused"; return null; }

        var root = Path.TrimEndingDirectorySeparator(Path.GetPathRoot(full) ?? "");
        if (root.Length == 0 || string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
        { reason = "volume root cannot be an install leftover"; return null; }

        if (!DeletionPathPolicy.IsAllowed(full, out var policyWhy))
        { reason = policyWhy; return null; }

        return new CleanRule
        {
            Id = rule.Id,
            Category = "cleaning",
            Group = rule.Group,
            Title = rule.Title,
            Risk = "high",
            DefaultSelected = false,
            RequiresAdmin = false,
            RequiresReboot = false,
            Verification = rule.Verification ?? new CatalogVerification(),
            Paths = [new CleanPath { Path = full, MinAgeDays = 0 }],
        };
    }

    public static IReadOnlyList<CleanRule> SanitizeRules(IEnumerable<CleanRule>? rules, out string[] rejected)
    {
        var list = new List<CleanRule>();
        var bad = new List<string>();
        if (rules is null) { rejected = []; return list; }
        foreach (var rule in rules.Take(MaxSections))
        {
            var ok = SanitizeRule(rule, out var why);
            if (ok is not null) list.Add(ok);
            else bad.Add($"{rule?.Id}: {why}");
        }
        rejected = bad.ToArray();
        return list;
    }

    private static string? ParseFileKey(string value, out bool maskOk)
    {
        maskOk = true;
        var parts = value.Split('|');
        if (parts.Length < 2) { maskOk = false; return null; }
        var masks = parts[1].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (masks.Length == 0) return null;
        if (masks.Any(m => m is not ("*" or "*.*"))) { maskOk = false; return null; }
        return parts[0].Trim();
    }

    private static string? ParseExclude(string value)
    {
        var parts = value.Split('|');
        if (parts.Length < 3) return null;
        if (!string.Equals(parts[0].Trim(), "FILE", StringComparison.OrdinalIgnoreCase)) return null;
        if (string.IsNullOrWhiteSpace(parts[1])) return null;
        var masks = parts[2].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (masks.Length > 0 && masks.Any(m => m is not ("*" or "*.*"))) return null;
        return parts[1].Trim();
    }

    private static string? ConvertTemplate(string raw)
    {
        var p = raw.Trim().Replace('/', '\\');
        if (p.Length == 0 || !p.StartsWith('%')) return null;
        var firstEnd = p.IndexOf('%', 1);
        if (firstEnd < 2) return null;
        var name = p[1..firstEnd];
        if (!EnvMap.TryGetValue(name, out var mapped)) return null;
        var rest = p[(firstEnd + 1)..];
        if (rest.Length == 0) return null;
        if (rest.Contains('*') || rest.Contains('?') || rest.Contains('"') || rest.Contains('<') || rest.Contains('>') || rest.Contains('|') || rest.Contains(':'))
            return null;
        var segments = rest.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2) return null; // never a top-level folder under a variable root
        if (segments.Any(s => s is "." or ".." || s.Contains('~') || s.EndsWith('.') || s.EndsWith(' ')))
            return null;
        // a second %VAR% in the middle is not expanded by our resolver
        if (rest.Contains('%')) return null;
        return "${" + mapped + "}\\" + string.Join('\\', segments);
    }

    private static bool IsSafeTemplate(string template, out string reason)
    {
        reason = "";
        if (template.Contains('*')) { reason = "wildcards are not supported in user rules"; return false; }
        if (template.Contains("..", StringComparison.Ordinal)) { reason = "traversal"; return false; }
        string resolved;
        try { resolved = PathResolver.Resolve(template); }
        catch (Exception ex) { reason = ex.Message; return false; }
        if (!DeletionPathPolicy.IsAllowed(resolved, out var why)) { reason = why; return false; }
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (win.Length > 0 && resolved.StartsWith(win + "\\", StringComparison.OrdinalIgnoreCase))
        {
            var known = DeletionPathPolicy.WindowsInternalTargets(win)
                .Any(t => resolved.Equals(t, StringComparison.OrdinalIgnoreCase) || resolved.StartsWith(t + "\\", StringComparison.OrdinalIgnoreCase));
            if (!known) { reason = "inside Windows directory"; return false; }
        }
        return true;
    }

    private static bool IsSupportedOs(string value)
    {
        var v = value.Trim();
        if (v.Length == 0) return true;
        if (v.Contains("10", StringComparison.Ordinal) || v.Contains("11", StringComparison.Ordinal)) return true;
        return v.Equals("Windows", StringComparison.OrdinalIgnoreCase);
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch)) sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
            if (sb.Length >= 32) break;
        }
        var slug = sb.ToString().Trim('-');
        return slug.Length == 0 ? "rule" : slug;
    }
}

/// <summary>W8: local storage of user-imported cleaner files (original INI-like text). Rules are
/// re-parsed on every load; nothing is executed until the user previews and confirms.</summary>
public static class UserCleanerStore
{
    internal static string? DirectoryOverride { get; set; }
    public static string Directory => DirectoryOverride ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OptiBox", "UserCleaners");

    public static (bool Ok, string Detail) Save(string fileName, string text)
    {
        var parsed = UserCleanerImportService.Parse(text, fileName);
        if (parsed.Rules.Count == 0)
            return (false, parsed.Warnings.FirstOrDefault() ?? parsed.Rejected.FirstOrDefault() ?? Loc.Tr("В файле нет подходящих правил."));
        var safeName = SafeFileName(fileName);
        try
        {
            SafeFileOps.EnsureSafeDirectory(Directory);
            SafeFileOps.WriteAllTextNoFollow(Path.Combine(Directory, safeName), text);
            return (true, Loc.Tr($"Сохранено правил: {parsed.Rules.Count} (файл {safeName})."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, Loc.Tr($"Не удалось сохранить правила: {ex.Message}"));
        }
    }

    /// <summary>W8: file names (not paths) of the imported rule files.</summary>
    public static IReadOnlyList<string> ListFiles()
    {
        try
        {
            if (!System.IO.Directory.Exists(Directory)) return [];
            return System.IO.Directory.EnumerateFiles(Directory, "*.ini")
                .Where(f => !SafeFileOps.IsReparsePoint(f))
                .Select(Path.GetFileName)
                .Where(n => !string.IsNullOrEmpty(n))
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToArray()!;
        }
        catch { return []; }
    }

    /// <summary>W8: removes every imported rule file (only *.ini inside our own folder).</summary>
    public static int RemoveAll()
    {
        var removed = 0;
        try
        {
            if (!System.IO.Directory.Exists(Directory)) return 0;
            foreach (var file in System.IO.Directory.EnumerateFiles(Directory, "*.ini").ToArray())
            {
                if (SafeFileOps.IsReparsePoint(file)) continue;
                try { File.Delete(file); removed++; } catch { /* locked file: report count honestly */ }
            }
        }
        catch { /* best-effort */ }
        return removed;
    }

    public static IReadOnlyList<CleanRule> LoadRules()
    {
        var rules = new List<CleanRule>();
        try
        {
            if (!System.IO.Directory.Exists(Directory)) return rules;
            foreach (var file in System.IO.Directory.EnumerateFiles(Directory, "*.ini").Take(50))
            {
                if (SafeFileOps.IsReparsePoint(file)) continue;
                try
                {
                    if (new FileInfo(file).Length > UserCleanerImportService.MaxBytes) continue;
                    using var fs = SafeFileOps.OpenLocalRead(file);
                    using var ms = new MemoryStream();
                    var buffer = new byte[8192];
                    int read;
                    var tooBig = false;
                    while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        if (ms.Length + read > UserCleanerImportService.MaxBytes) { tooBig = true; break; }
                        ms.Write(buffer, 0, read);
                    }
                    if (tooBig || ms.Length == 0) continue;
                    var text = Encoding.UTF8.GetString(ms.ToArray());
                    var parsed = UserCleanerImportService.Parse(text, Path.GetFileName(file));
                    rules.AddRange(parsed.Rules);
                }
                catch { /* a broken file is skipped, others still load */ }
            }
        }
        catch { /* best-effort */ }
        return rules.GroupBy(r => r.Id, StringComparer.Ordinal).Select(g => g.First()).ToArray();
    }

    private static string SafeFileName(string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name ?? "");
        var sb = new StringBuilder();
        foreach (var ch in stem)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_') sb.Append(ch);
            if (sb.Length >= 40) break;
        }
        if (sb.Length == 0) sb.Append("rules");
        return sb + ".ini";
    }
}
