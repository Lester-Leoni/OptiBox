using System.Text;

namespace Wc.Core.Clean;

/// <summary>
/// Resolves ${VAR} templates from cleaning rules. The allowlist is enforced twice:
/// once by the build-time validator and once here (defense in depth, MangoDisk lesson).
/// </summary>
public static class PathResolver
{
    public static readonly IReadOnlyList<string> AllowedVars =
    [
        "HOME", "LOCALAPPDATA", "APPDATA", "WINDIR", "PROGRAMDATA",
        "PROGRAMFILES", "PROGRAMFILES_X86", "SYSTEMDRIVE", "TMPDIR",
    ];

    public static string Resolve(string template)
    {
        var sb = new StringBuilder(template.Length + 32);
        var i = 0;
        while (i < template.Length)
        {
            if (i < template.Length - 1 && template[i] == '$' && template[i + 1] == '{')
            {
                var end = template.IndexOf('}', i + 2);
                if (end < 0) throw new ArgumentException($"Unclosed ${{VAR}} in path template: {template}");
                var varName = template[(i + 2)..end];
                if (!AllowedVars.Contains(varName, StringComparer.Ordinal))
                    throw new ArgumentException($"Variable '${{{varName}}}' is not in the allowlist: {template}");
                sb.Append(ValueOf(varName));
                i = end + 1;
            }
            else
            {
                sb.Append(template[i]);
                i++;
            }
        }
        var resolved = sb.ToString().Replace('/', '\\');
        while (true)
        {
            var collapsed = resolved.Replace(@"\\", @"\");
            if (collapsed == resolved) break;
            resolved = collapsed;
        }
        return resolved;
    }

    public const int MaxExpansions = 512;

    /// <summary>
    /// Resolves variables, then expands "*" path segments into the EXISTING
    /// subdirectories at that level (browser profiles: "User Data\*\Cache").
    /// Rules: "*" must be a whole segment (no "Profile*"), reparse points are never
    /// entered, the folder above the first "*" must itself pass DeletionPathPolicy, and
    /// the result is capped. Paths without "*" are returned as-is (existence not checked).
    /// </summary>
    public static IReadOnlyList<string> Expand(string template)
    {
        var resolved = Resolve(template);
        if (!resolved.Contains('*')) return [resolved];

        var segments = resolved.Split('\\');
        if (segments.Any(s => s.Contains('*') && s != "*"))
            throw new ArgumentException($"'*' must be a whole path segment: {template}");
        var first = Array.IndexOf(segments, "*");
        var prefix = string.Join('\\', segments[..first]);
        if (!DeletionPathPolicy.IsAllowed(prefix, out var why))
            throw new ArgumentException($"wildcard parent is not allowed ({why}): {template}");

        var current = new List<string> { prefix };
        foreach (var seg in segments[first..])
        {
            var next = new List<string>();
            foreach (var basePath in current)
            {
                if (seg != "*")
                {
                    next.Add(basePath + "\\" + seg);
                    continue;
                }
                if (!Directory.Exists(basePath) || Platform.SafeFileOps.IsReparsePoint(basePath)) continue;
                try
                {
                    foreach (var d in new DirectoryInfo(basePath).EnumerateDirectories("*", WildcardOptions))
                    {
                        next.Add(d.FullName);
                        if (next.Count >= MaxExpansions) break;
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { /* unreadable level: nothing to expand */ }
            }
            current = next;
        }
        return current;
    }

    private static readonly EnumerationOptions WildcardOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    private static string ValueOf(string varName)
    {
        var raw = varName switch
        {
            // Profile variables follow the TARGET user (standard user + admin credentials).
            "HOME" => Platform.UserContext.UserProfile,
            "LOCALAPPDATA" => Platform.UserContext.LocalAppData,
            "APPDATA" => Platform.UserContext.RoamingAppData,
            "WINDIR" => Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "PROGRAMDATA" => Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "PROGRAMFILES" => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "PROGRAMFILES_X86" => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            "SYSTEMDRIVE" => Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\",
            "TMPDIR" => Platform.UserContext.TempDir,
            _ => throw new ArgumentException($"Unknown variable: {varName}"),
        };
        // Expand 8.3 short segments (e.g. %TEMP% = C:\Users\ADMINI~1\...) so DeletionPathPolicy
        // does not reject legitimate profile/temp roots on long Windows usernames.
        return Platform.SafeFileOps.ExpectedFinalPath(raw);
    }
}
