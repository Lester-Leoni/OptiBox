using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wc.Core.Localization;

namespace Wc.Core.Catalog;

public enum IssueSeverity
{
    Error,
    Warning,
}

/// <summary>One finding of the catalog validator. <c>Code</c> is a stable machine tag
/// ("risk", "id-format", "clean-sensitive"...), <c>Message</c> is what the build prints.</summary>
public sealed record CatalogIssue(IssueSeverity Severity, string Code, string Message)
{
    public bool IsError => Severity == IssueSeverity.Error;
}

/// <summary>Result of validating a set of catalogs (and overlays). Errors block the build;
/// warnings never do (a stale verification date must not stop a release).</summary>
public sealed class CatalogReport
{
    private readonly List<CatalogIssue> _issues = [];
    private readonly List<string> _ids = [];
    private readonly List<string> _groups = [];

    public IReadOnlyList<CatalogIssue> Issues => _issues;

    /// <summary>Every entry id seen, in file order (overlay coverage needs the union).</summary>
    public IReadOnlyList<string> EntryIds => _ids;

    /// <summary>Every cleaning group seen, in file order.</summary>
    public IReadOnlyList<string> CleaningGroups => _groups;

    public int FilesChecked { get; internal set; }
    public int EntriesChecked { get; internal set; }
    public int Errors => _issues.Count(i => i.IsError);
    public int Warnings => _issues.Count - Errors;
    public bool Ok => Errors == 0;

    internal void Add(IssueSeverity severity, string code, string message) =>
        _issues.Add(new CatalogIssue(severity, code, message));

    public void Error(string code, string message) => Add(IssueSeverity.Error, code, message);

    public void Warn(string code, string message) => Add(IssueSeverity.Warning, code, message);

    internal void AddId(string id) => _ids.Add(id);

    internal void AddGroup(string group)
    {
        if (!_groups.Contains(group, StringComparer.Ordinal)) _groups.Add(group);
    }

    public string Summary =>
        $"{FilesChecked} file(s), {EntriesChecked} entries, errors {Errors}, warnings {Warnings}";
}

/// <summary>Build-time catalog validator, ported from the PowerShell scripts that used to
/// live in catalog\ (alpha16). The rules are C# so that the SAME code validates at build
/// time (build.ps1 -> OptiBox.exe --validate-catalogs) and is covered by xUnit tests;
/// the schema itself stays declarative in SCHEMA.md.
///
/// Why it is not just the strict deserializer: cleaning.json uses a DIFFERENT shape
/// (paths[] instead of payload[]), and the rules go beyond the type system - path
/// allowlists, path traversal, 8.3 names, dangerous leaf names, ID ranges for dword.
/// Everything here is a build error except the verification-age warning.</summary>
public static class CatalogValidator
{
    public const int WarnMaxAgeMonths = 12;
    private const double DaysPerMonth = 30.4;

    private static readonly string[] Categories = ["privacy", "cleaning", "apps", "startup", "system"];
    private static readonly string[] Risks = ["low", "medium", "high"];
    private static readonly string[] RegTypes = ["dword", "qword", "string", "expandstring", "multistring", "binary"];
    private static readonly string[] TaskStates = ["Enabled", "Disabled"];
    private static readonly string[] Startups = ["Disabled", "Manual", "Automatic"];
    private static readonly string[] Roots = ["HKLM:\\", "HKCU:\\", "HKEY_USERS\\"];
    private static readonly string[] Vars =
    [
        "HOME", "LOCALAPPDATA", "APPDATA", "WINDIR", "PROGRAMDATA",
        "PROGRAMFILES", "PROGRAMFILES_X86", "SYSTEMDRIVE", "TMPDIR",
    ];

    private static readonly string[] FileFields =
        ["$schemaVersion", "category", "protectedPackages", "entries"];

    private static readonly string[] EntryFields =
    [
        "id", "category", "group", "title", "risk", "defaultSelected", "requiresAdmin",
        "requiresReboot", "applicability", "verification", "payload", "paths", "skipIfRunning",
        "skipIfPendingReboot",
    ];

    private static readonly string[] ApplicabilityFields = ["minBuild", "maxBuild"];
    private static readonly string[] VerificationFields = ["evidence", "verifiedAt", "references"];

    private static readonly string[] PayloadFields =
    [
        "op", "path", "name", "type", "value", "remove", "startup", "state", "package",
        "deprovision", "startNow", "_note",
    ];

    private static readonly string[] OpTypes = ["registry", "service", "task", "appx"];
    private static readonly string[] CleanPathFields = ["path", "minAgeDays"];

    private static readonly Regex IdPattern = new(@"^\w+(\.\w[\w-]*){2,}$", RegexOptions.CultureInvariant);
    private static readonly Regex VarPattern = new(@"\$\{(\w+)\}", RegexOptions.CultureInvariant);
    private static readonly Regex TraversalSegment =
        new(@"(^|[\\/])\.{1,2}([\\/]|$)", RegexOptions.CultureInvariant);
    private static readonly Regex BadPathChar = new(@"[\x00-\x1f?:""<>|]", RegexOptions.CultureInvariant);
    private static readonly Regex SegmentEndsBad = new(@"[.\s]$", RegexOptions.CultureInvariant);

    /// <summary>A cleaning rule may never point at these names, whatever the folder above is.
    /// Cookies, sessions, logins, histories and the user's documents are not "cache".</summary>
    private static readonly Regex SensitiveName = new(
        @"^(cookies?|login data|history|local storage|indexeddb|service worker|sessions?|web data|bookmarks|favicons|places\.sqlite|cookies\.sqlite|logins\.json|key4\.db|key3\.db|formhistory(\.sqlite)?|desktop|documents|downloads|pictures|music|videos|wallet|tokens?|credentials?|passwords?|tdata|\.ssh|\.gnupg|\.aws|\.kube|saved games)$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex CleaningArea = new(
        @"(cache|temp|tmp|logs?|dump|storage|store|data|daemon|src|checkouts|host|vm|emoji|recent|download)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>W7: the only cleaning targets directly under the system drive root. They are
    /// allowlisted by EXACT template (no wildcards, no subpaths) because their leaf names do not
    /// match the generic cleaning-area vocabulary and $Windows.~WS contains a '~'. Windows.old is
    /// deliberately NOT here: it is only measured and handed off to cleanmgr.</summary>
    private static readonly string[] SystemRootTargetTemplates =
    [
        "${SYSTEMDRIVE}/$WinREAgent",
        "${SYSTEMDRIVE}/$SysReset",
        "${SYSTEMDRIVE}/$Windows.~WS",
        "${SYSTEMDRIVE}/$GetCurrent",
        "${SYSTEMDRIVE}/ESD",
        "${SYSTEMDRIVE}/PerfLogs",
    ];

    internal static bool IsSystemRootTargetTemplate(string template)
    {
        var normalized = template.Replace('\\', '/').TrimEnd('/');
        return SystemRootTargetTemplates.Any(t => string.Equals(t, normalized, StringComparison.OrdinalIgnoreCase));
    }

    private static readonly Regex ProcessImage = new(@"^[\w.\- ]{1,64}\.exe$", RegexOptions.CultureInvariant);
    private static readonly Regex Cyrillic = new("[А-Яа-яЁё]", RegexOptions.CultureInvariant);

    private static readonly string[] ConfirmedOneShotCacheSuffixes =
    [
        "/Cache/Cache_Data",
        "/Code Cache",
        "/GPUCache",
        "/DawnWebGPUCache",
        "/DawnGraphiteCache",
        "/Shared Dictionary/cache",
        "/ShaderCache",
        "/GrShaderCache",
        "/GraphiteDawnCache",
        "/GPUPersistentCache",
        "/cache2",
        "/startupCache",
    ];

    // ----------------------------------------------------------------- public entry points

    /// <summary>Validates the three catalog files and every overlay in &lt;dir&gt;\i18n.</summary>
    public static CatalogReport ValidateDirectory(string directory, DateTime? today = null)
    {
        var report = new CatalogReport();
        var dir = Path.GetFullPath(directory);
        var at = (today ?? DateTime.Now).Date;

        var catalogs = new List<KeyValuePair<string, string>>();
        foreach (var name in new[] { "cleaning.json", "privacy.json", "apps.json" })
        {
            var path = Path.Combine(dir, name);
            if (File.Exists(path)) catalogs.Add(new(name, File.ReadAllText(path)));
            else report.Error("file-missing", $"{name}: file not found in {dir}");
        }

        var overlays = new List<KeyValuePair<string, string>>();
        var i18n = Path.Combine(dir, "i18n");
        if (Directory.Exists(i18n))
        {
            foreach (var path in Directory.GetFiles(i18n, "*.json").OrderBy(p => p, StringComparer.Ordinal))
                overlays.Add(new(Path.GetFileName(path), File.ReadAllText(path)));
        }

        string? installJson = null, oemJson = null;
        var installPath = Path.Combine(dir, "apps-install.json");
        var oemPath = Path.Combine(dir, "apps-oem.json");
        if (File.Exists(installPath)) installJson = File.ReadAllText(installPath);
        else report.Error("file-missing", $"apps-install.json: file not found in {dir}");
        if (File.Exists(oemPath)) oemJson = File.ReadAllText(oemPath);
        else report.Error("file-missing", $"apps-oem.json: file not found in {dir}");

        ValidateCore(catalogs, overlays, report, at);
        ValidatePlanV2Catalogs(installJson, oemJson, report);
        return report;
    }

    /// <summary>Validates the copies compiled into this assembly - what the agent will
    /// actually apply. Catches a catalog that is referenced but not embedded.</summary>
    public static CatalogReport ValidateEmbedded(DateTime? today = null)
    {
        var report = new CatalogReport();
        var at = (today ?? DateTime.Now).Date;
        var catalogs = new List<KeyValuePair<string, string>>();
        foreach (var name in new[] { EmbeddedCatalog.Cleaning, EmbeddedCatalog.Privacy, EmbeddedCatalog.Apps })
        {
            try { catalogs.Add(new(Path.GetFileName(name), EmbeddedCatalog.ReadText(name))); }
            catch (Exception ex) { report.Error("embedded", $"{name}: {ex.Message}"); }
        }

        var overlays = new List<KeyValuePair<string, string>>();
        try
        {
            overlays.Add(new("en.json", EmbeddedCatalog.ReadText(EmbeddedCatalog.EnglishOverlay)));
        }
        catch (Exception ex)
        {
            report.Error("embedded", $"{EmbeddedCatalog.EnglishOverlay}: {ex.Message}");
        }

        string? installJson = null, oemJson = null;
        try { installJson = EmbeddedCatalog.ReadText("apps-install.json"); }
        catch (Exception ex) { report.Error("embedded", $"apps-install.json: {ex.Message}"); }
        try { oemJson = EmbeddedCatalog.ReadText("apps-oem.json"); }
        catch (Exception ex) { report.Error("embedded", $"apps-oem.json: {ex.Message}"); }

        ValidateCore(catalogs, overlays, report, at);
        ValidatePlanV2Catalogs(installJson, oemJson, report);
        return report;
    }

    /// <summary>Curated install (W11) and OEM (W14) closed lists: strict store parsers plus
    /// cross-file ID uniqueness against the three core catalogs and install/OEM duplicates.</summary>
    private static void ValidatePlanV2Catalogs(string? installJson, string? oemJson, CatalogReport report)
    {
        var allIds = new HashSet<string>(report.EntryIds, StringComparer.OrdinalIgnoreCase);
        InstallCatalogDocument? install = null;
        OemCatalogDocument? oem = null;
        if (installJson is not null)
        {
            try { install = InstallCatalogStore.Parse(installJson); report.FilesChecked++; report.EntriesChecked += install.Entries.Count; }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
            { report.Error("install-catalog", $"apps-install.json: {ex.Message}"); }
        }
        if (oemJson is not null)
        {
            try { oem = OemCatalogStore.Parse(oemJson); report.FilesChecked++; report.EntriesChecked += oem.Entries.Count; }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
            { report.Error("oem-catalog", $"apps-oem.json: {ex.Message}"); }
        }
        if (install is not null)
            foreach (var e in install.Entries)
                if (!allIds.Add(e.Id)) report.Error("duplicate-id", $"duplicate entry id across catalogs: {e.Id}");
        if (oem is not null)
            foreach (var e in oem.Entries)
                if (!allIds.Add(e.Id)) report.Error("duplicate-id", $"duplicate entry id across catalogs: {e.Id}");
    }

    /// <summary>Single catalog text (tests, one-off checks).</summary>
    public static CatalogReport ValidateCatalogText(string json, string name, DateTime? today = null)
    {
        var report = new CatalogReport();
        ValidateCatalogCore(json, name, report, (today ?? DateTime.Now).Date);
        return report;
    }

    /// <summary>Single overlay text against the ids/groups it must cover (tests).</summary>
    public static CatalogReport ValidateOverlayText(
        string json, string name, IEnumerable<string> entryIds, IEnumerable<string> groupNames)
    {
        var report = new CatalogReport();
        ValidateOverlayCore(name, json, report, [.. entryIds], [.. groupNames]);
        return report;
    }

    private static void ValidateCore(
        IEnumerable<KeyValuePair<string, string>> catalogs,
        IEnumerable<KeyValuePair<string, string>> overlays,
        CatalogReport report,
        DateTime today)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, json) in catalogs) ValidateCatalogCore(json, name, report, today, seen);
        foreach (var (name, json) in overlays)
            ValidateOverlayCore(name, json, report, report.EntryIds, report.CleaningGroups);
    }

    // ----------------------------------------------------------------- catalog

    private static void ValidateCatalogCore(
        string json, string name, CatalogReport r, DateTime today, HashSet<string>? seen = null)
    {
        seen ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        r.FilesChecked++;
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false,
            });
        }
        catch (JsonException ex)
        {
            r.Error("json", $"{name}: JSON parse error: {ex.Message}");
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                r.Error("json", $"{name}: root is not an object");
                return;
            }

            foreach (var prop in root.EnumerateObject())
                if (!FileFields.Contains(prop.Name, StringComparer.Ordinal))
                    r.Error("unknown-field", $"{name}: unknown field '{prop.Name}'");

            if (!TryInt(root, "$schemaVersion", out var schema))
                r.Error("schema", $"{name}: $schemaVersion must be the integer 1");
            else if (schema != 1)
                r.Error("schema", $"{name}: $schemaVersion must be 1 (found {schema})");

            if (TryString(root, "category", out var fileCategory) && !Categories.Contains(fileCategory))
                r.Error("category", $"{name}: bad catalog category '{fileCategory}'");

            if (root.TryGetProperty("protectedPackages", out var protEl))
            {
                if (protEl.ValueKind != JsonValueKind.Array)
                {
                    r.Error("protected-packages", $"{name}: protectedPackages must be an array of strings");
                }
                else
                {
                    var protSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var p in protEl.EnumerateArray())
                    {
                        if (p.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(p.GetString()))
                            r.Error("protected-packages", $"{name}: protectedPackages entry must be a non-empty string");
                        else
                            protSet.Add(p.GetString()!);
                    }
                }
            }

            if (!root.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
            {
                r.Error("entries", $"{name}: no 'entries' array");
                return;
            }

            var index = 0;
            foreach (var entry in entries.EnumerateArray())
            {
                r.EntriesChecked++;
                ValidateEntry(entry, name, index, r, today, seen);
                index++;
            }
        }
    }

    private static void ValidateEntry(
        JsonElement e, string file, int index, CatalogReport r, DateTime today, HashSet<string> seen)
    {
        if (e.ValueKind != JsonValueKind.Object)
        {
            r.Error("entry-kind", $"entry[{index}]: entry is not an object");
            return;
        }

        var id = Str(e, "id");
        var label = string.IsNullOrEmpty(id) ? $"entry[{index}]" : $"entry[{index}] ({id})";

        foreach (var prop in e.EnumerateObject())
            if (!EntryFields.Contains(prop.Name, StringComparer.Ordinal))
                r.Error("unknown-field", $"{label}: unknown field '{prop.Name}'");

        foreach (var field in new[] { "id", "category", "title", "risk", "group" })
            RequireString(e, field, label, r);

        var hasPaths = Has(e, "paths");
        var hasPayload = Has(e, "payload");
        if (hasPaths && hasPayload)
        {
            r.Error("both-kinds", $"{label}: entry must have either paths or payload, not both");
            return;
        }

        if (!hasPaths && !hasPayload)
        {
            r.Error("payload-empty", $"{label}: payload must contain >= 1 operation (or paths[] for cleaning)");
            return;
        }

        var required = new List<string>
            { "id", "category", "title", "risk", "defaultSelected", "requiresAdmin", "verification" };
        required.Add(hasPaths ? "paths" : "payload");
        foreach (var field in required)
            if (!Has(e, field)) r.Error("missing-field", $"{label}: missing required field '{field}'");

        if (string.IsNullOrEmpty(id)) return;

        // Every kind of entry gets the same identity/risk policy: the old script checked
        // risk and defaultSelected only on payload entries, so a cleaning rule could slip
        // through with risk "banana" (audit finding, fixed here).
        if (!seen.Add(id)) r.Error("duplicate-id", $"duplicate id: {id}");
        r.AddId(id);

        var category = Str(e, "category") ?? "";
        if (!Categories.Contains(category)) r.Error("category", $"{label}: bad category '{category}'");
        if (hasPaths && category != "cleaning")
            r.Error("category", $"{label}: paths-entry must be category 'cleaning'");

        var risk = Str(e, "risk") ?? "";
        if (!Risks.Contains(risk)) r.Error("risk", $"{label}: bad risk '{risk}'");

        if (!IdPattern.IsMatch(id))
            r.Error("id-format", $"{label}: id does not match ^\\w+(\\.\\w[\\w-]*){{2,}}$ (3+ dot-separated segments)");

        if (ReadBool(e, "defaultSelected", label, r) == true)
            r.Error("default-selected", $"{label}: defaultSelected must be false in our catalog (risk policy)");

        var title = Str(e, "title") ?? "";
        if (title.Length is < 1 or > 120) r.Error("title-length", $"{label}: title length out of 1..120");

        ValidateApplicability(e, label, r);
        ValidateVerification(e, label, r, today);

        if (Str(e, "group") is { Length: > 0 } group) r.AddGroup(group);

        if (hasPaths)
        {
            ValidateCleaningEntry(e, label, r);
        }
        else
        {
            if (Has(e, "skipIfRunning"))
                r.Warn("skip-if-running", $"{label}: skipIfRunning only applies to cleaning (paths) entries");
            ValidatePayload(e, label, r);
        }
    }

    private static void ValidateApplicability(JsonElement e, string label, CatalogReport r)
    {
        if (!e.TryGetProperty("applicability", out var app) || app.ValueKind == JsonValueKind.Null) return;
        if (app.ValueKind != JsonValueKind.Object)
        {
            r.Error("applicability", $"{label}: applicability must be an object");
            return;
        }

        foreach (var prop in app.EnumerateObject())
            if (!ApplicabilityFields.Contains(prop.Name, StringComparer.Ordinal))
                r.Error("applicability", $"{label}: unknown applicability field '{prop.Name}'");

        var hasMin = TryInt(app, "minBuild", out var min);
        var hasMax = TryInt(app, "maxBuild", out var max);
        if (app.TryGetProperty("minBuild", out var minEl) && minEl.ValueKind != JsonValueKind.Null && !hasMin)
            r.Error("applicability", $"{label}: minBuild must be an integer build number");
        if (app.TryGetProperty("maxBuild", out var maxEl) && maxEl.ValueKind != JsonValueKind.Null && !hasMax)
            r.Error("applicability", $"{label}: maxBuild must be an integer build number");

        if (hasMin && min < 10240) r.Error("applicability", $"{label}: minBuild below 10240 (NT 10.0)");
        if (hasMin && hasMax && min > max) r.Error("applicability", $"{label}: minBuild > maxBuild");
    }

    private static void ValidateVerification(JsonElement e, string label, CatalogReport r, DateTime today)
    {
        if (!e.TryGetProperty("verification", out var ver) || ver.ValueKind == JsonValueKind.Null) return;
        if (ver.ValueKind != JsonValueKind.Object)
        {
            r.Error("verification", $"{label}: verification must be an object");
            return;
        }

        foreach (var prop in ver.EnumerateObject())
            if (!VerificationFields.Contains(prop.Name, StringComparer.Ordinal))
                r.Error("verification", $"{label}: unknown verification field '{prop.Name}'");

        if (!TryString(ver, "verifiedAt", out var verifiedAt) || verifiedAt.Length == 0)
        {
            r.Warn("verification", $"{label}: no verifiedAt - treat as unverified");
            return;
        }

        if (!DateTime.TryParse(verifiedAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
        {
            r.Error("verification", $"{label}: verifiedAt is not an ISO date: '{verifiedAt}'");
            return;
        }

        if ((today - at).TotalDays > WarnMaxAgeMonths * DaysPerMonth)
            r.Warn("verification", $"{label}: verification older than {WarnMaxAgeMonths} months");
    }

    // ----------------------------------------------------------------- paths (cleaning)

    private static void ValidateCleaningEntry(JsonElement e, string label, CatalogReport r)
    {
        if (!e.TryGetProperty("paths", out var paths) || paths.ValueKind != JsonValueKind.Array
            || paths.GetArrayLength() < 1)
        {
            r.Error("paths-empty", $"{label}: paths must contain >= 1 template");
            return;
        }

        var i = 0;
        var hasSkipIfRunning = e.TryGetProperty("skipIfRunning", out var skipCheck)
            && skipCheck.ValueKind == JsonValueKind.Array
            && skipCheck.GetArrayLength() > 0;
        var evidence = e.TryGetProperty("verification", out var verEl) ? Str(verEl, "evidence") ?? "" : "";
        var risk = Str(e, "risk") ?? "";
        var requiresAdmin = ReadBool(e, "requiresAdmin", label, r) == true;

        foreach (var p in paths.EnumerateArray())
        {
            i++;
            var pl = $"{label} paths#{i}";
            if (p.ValueKind != JsonValueKind.Object)
            {
                r.Error("clean-path", $"{pl}: path entry is not an object");
                continue;
            }

            foreach (var prop in p.EnumerateObject())
                if (!CleanPathFields.Contains(prop.Name, StringComparer.Ordinal))
                    r.Error("clean-path", $"{pl}: unknown field '{prop.Name}'");

            if (!TryString(p, "path", out var tpl) || tpl.Length == 0)
            {
                r.Error("clean-path", $"{pl}: empty path template");
                continue;
            }

            ValidatePathTemplate(tpl, pl, r);

            if (!p.TryGetProperty("minAgeDays", out _))
                r.Error("min-age", $"{pl}: missing minAgeDays (fresh files must be protected)");
            else if (!TryInt(p, "minAgeDays", out var age))
                r.Error("min-age", $"{pl}: minAgeDays must be an integer");
            else if (age is < 0 or > 3650)
                r.Error("min-age", $"{pl}: minAgeDays out of 0..3650");
            else if (age == 0)
                ValidateMinAgeZero(pl, tpl, risk, requiresAdmin, hasSkipIfRunning, evidence, r);
        }

        if (Has(e, "skipIfPendingReboot"))
        {
            var pending = e.GetProperty("skipIfPendingReboot");
            if (pending.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                r.Error("skip-if-pending-reboot", $"{label}: skipIfPendingReboot must be a boolean");
        }

        if (!e.TryGetProperty("skipIfRunning", out var skip) || skip.ValueKind == JsonValueKind.Null) return;
        if (skip.ValueKind != JsonValueKind.Array)
        {
            r.Error("skip-if-running", $"{label}: skipIfRunning must be an array of process names");
            return;
        }

        foreach (var image in skip.EnumerateArray())
        {
            var name = image.ValueKind == JsonValueKind.String ? image.GetString() ?? "" : "";
            if (!ProcessImage.IsMatch(name))
                r.Error("skip-if-running",
                    $"{label}: skipIfRunning item must be a process image name like 'chrome.exe': '{name}'");
        }
    }

    private static void ValidateMinAgeZero(
        string pathLabel,
        string template,
        string risk,
        bool requiresAdmin,
        bool hasSkipIfRunning,
        string evidence,
        CatalogReport r)
    {
        var normalized = template.Replace('\\', '/');
        var isConfirmedCache = ConfirmedOneShotCacheSuffixes.Any(s =>
            normalized.EndsWith(s, StringComparison.OrdinalIgnoreCase));
        var hasEvidence = evidence.Contains("minAgeDays=0", StringComparison.OrdinalIgnoreCase)
            && (evidence.Contains("одноразов", StringComparison.OrdinalIgnoreCase)
                || evidence.Contains("one-shot", StringComparison.OrdinalIgnoreCase))
            && evidence.Contains("skipIfRunning", StringComparison.OrdinalIgnoreCase);

        if (risk != "low" || requiresAdmin || !hasSkipIfRunning || !hasEvidence || !isConfirmedCache)
        {
            r.Warn("min-age-zero",
                $"{pathLabel}: minAgeDays=0 requires risk=low, requiresAdmin=false, skipIfRunning guard, explicit evidence justification, and a confirmed one-shot cache leaf: {template}");
        }
    }

    private static void ValidatePathTemplate(string tpl, string label, CatalogReport r)
    {
        if (TraversalSegment.IsMatch(tpl))
            r.Error("clean-path", $"{label}: '.' / '..' segments are forbidden (path traversal): {tpl}");
        if (BadPathChar.IsMatch(tpl))
            r.Error("clean-path", $"{label}: invalid character in path template: {tpl}");

        var systemRootTarget = IsSystemRootTargetTemplate(tpl);
        if (tpl.Replace('\\', '/').TrimEnd('/').EndsWith("/Windows.old", StringComparison.OrdinalIgnoreCase))
            r.Error("clean-windows-old", $"{label}: Windows.old must not be a cleaning target (use Disk Cleanup handoff): {tpl}");

        // M-8: Win32 strips a trailing dot/space ("C:\\Windows." opens C:\\Windows) and
        // expands 8.3 short names ("WINDOW~1" = Windows), so both forms are forbidden.
        foreach (var seg in tpl.Split(['\\', '/']))
        {
            if (systemRootTarget) break; // exact allowlisted root target (may legitimately contain '~')
            if (seg.Length > 0 && (seg.Contains('~') || SegmentEndsBad.IsMatch(seg)))
            {
                r.Error("clean-path",
                    $"{label}: path segment ends with dot/space or uses an 8.3 short name: {tpl}");
                break;
            }
        }

        var segments = tpl.Split(['\\', '/']);
        if (tpl.Contains('*'))
        {
            // '*' means "every existing subfolder" (browser profiles). Whole segment only,
            // and at least two literal folders below the variable root, so a rule can never
            // fan out over e.g. all of %LOCALAPPDATA%.
            if (segments.Any(s => s.Contains('*') && s != "*"))
                r.Error("clean-star", $"{label}: '*' must be a whole path segment: {tpl}");
            var firstStar = Array.IndexOf(segments, "*");
            if (firstStar >= 0 && firstStar < 3)
                r.Error("clean-star", $"{label}: '*' needs >= 2 literal folders after the variable root: {tpl}");
        }

        var vars = VarPattern.Matches(tpl);
        if (vars.Count == 0)
            r.Error("clean-path-var", $"{label}: path template must use at least one ${{VAR}} variable: {tpl}");
        foreach (Match m in vars)
            if (!Vars.Contains(m.Groups[1].Value, StringComparer.Ordinal))
                r.Error("clean-path-var", $"{label}: variable '${{{m.Groups[1].Value}}}' not in allowlist");

        // M-9: the FINAL segment must land in an allowed cleaning area, and sensitive names
        // are denied outright - a hand-edited rule cannot redirect cleanup at cookies,
        // sessions or user documents.
        var parts = tpl.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return;
        var last = parts[^1];

        if (SensitiveName.IsMatch(last))
        {
            r.Error("clean-sensitive", $"{label}: cleaning rule must never point at sensitive data: {tpl}");
            return;
        }

        if (parts.Length >= 2 && !CleaningArea.IsMatch(last) && !systemRootTarget)
            r.Error("clean-area",
                $"{label}: path template must end in a cleaning area (cache/temp/logs/...): {tpl}");
    }

    // ----------------------------------------------------------------- payload

    private static void ValidatePayload(JsonElement e, string label, CatalogReport r)
    {
        if (!e.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Array
            || payload.GetArrayLength() < 1)
        {
            r.Error("payload-empty", $"{label}: payload must contain >= 1 operation");
            return;
        }

        var i = 0;
        foreach (var op in payload.EnumerateArray())
        {
            i++;
            var opl = $"{label} payload#{i}";
            if (op.ValueKind != JsonValueKind.Object)
            {
                r.Error("op-unknown", $"{opl}: operation is not an object");
                continue;
            }

            foreach (var prop in op.EnumerateObject())
                if (!PayloadFields.Contains(prop.Name, StringComparer.Ordinal))
                    r.Error("op-field", $"{opl}: unknown field '{prop.Name}'");

            var type = Str(op, "op") ?? "";
            switch (type)
            {
                case "registry": ValidateRegistryOp(op, opl, r); break;
                case "service": ValidateServiceOp(op, opl, r); break;
                case "task": ValidateTaskOp(op, opl, r); break;
                case "appx": ValidateAppxOp(op, opl, r); break;
                default:
                    r.Error("op-unknown", $"{opl}: unknown op '{type}'");
                    break;
            }
        }
    }

    private static void ValidateRegistryOp(JsonElement op, string opl, CatalogReport r)
    {
        var path = Str(op, "path") ?? "";
        if (path.Length == 0)
        {
            r.Error("registry-path", $"{opl}: registry op without path");
            return;
        }

        var vars = VarPattern.Matches(path);
        if (vars.Count > 0)
            r.Error("registry-path", $"{opl}: registry path does not expand ${{VAR}} variables: {path}");
        else if (!Roots.Any(root => path.StartsWith(root, StringComparison.OrdinalIgnoreCase)))
        {
            r.Error("registry-path", $"{opl}: path root not in allowlist: {path}");
        }

        var regType = Str(op, "type") ?? "";
        if (!RegTypes.Contains(regType))
        {
            r.Error("registry-type", $"{opl}: bad registry type '{regType}'");
            return;
        }

        var name = Str(op, "name") ?? "";
        if (name.Length == 0) r.Error("registry-name", $"{opl}: registry op without value name");

        var hasValue = op.TryGetProperty("value", out var valueEl) && valueEl.ValueKind != JsonValueKind.Null;
        var remove = ReadBool(op, "remove", opl, r) == true;
        var text = hasValue ? ScalarText(valueEl) : null;

        if (!remove && !hasValue)
            r.Error("registry-value", $"{opl}: registry op without value and without remove:true");

        // A7: the value ranges mirror the primitive (int.Parse for dword, long.Parse for
        // qword) - an out-of-range catalog value must die at build time, not at apply.
        if (text is not null && (regType is "dword" or "qword"))
        {
            if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
                r.Error("registry-range", $"{opl}: {regType} value is not an integer: '{text}'");
            else if (regType == "dword" && number is < int.MinValue or > int.MaxValue)
                r.Error("registry-range", $"{opl}: dword value out of range: '{text}'");
        }
    }

    private static void ValidateServiceOp(JsonElement op, string opl, CatalogReport r)
    {
        var name = Str(op, "name") ?? "";
        if (name.Length == 0) r.Error("service-name", $"{opl}: service op without name");

        var startNow = ReadBool(op, "startNow", opl, r) == true;
        var startup = Str(op, "startup") ?? "";
        if (startNow && startup.Length == 0) return;

        if (!Startups.Contains(startup, StringComparer.Ordinal))
            r.Error("service-startup", $"{opl}: bad service startup '{startup}'");
    }

    private static void ValidateTaskOp(JsonElement op, string opl, CatalogReport r)
    {
        var path = Str(op, "path") ?? "";
        if (path.Length == 0) r.Error("task-path", $"{opl}: task op without path");
        else if (!path.StartsWith("\\Microsoft\\Windows\\", StringComparison.OrdinalIgnoreCase))
            r.Error("task-path", $"{opl}: task path outside \\Microsoft\\Windows\\ is not allowed: {path}");
        else if (TraversalSegment.IsMatch(path))
            r.Error("task-path", $"{opl}: task path must not contain traversal segments: {path}");

        var state = Str(op, "state") ?? "";
        if (!TaskStates.Contains(state, StringComparer.Ordinal))
            r.Error("task-state", $"{opl}: bad task state '{state}'");
    }

    private static void ValidateAppxOp(JsonElement op, string opl, CatalogReport r)
    {
        var package = Str(op, "package") ?? "";
        if (package.Length == 0) r.Error("appx-package", $"{opl}: appx op without package name");
        else if (Primitives.AppxService.IsProtected(package))
            r.Error("appx-protected", $"{opl}: package '{package}' is in AppxService.ProtectedPackages");
        if (op.TryGetProperty("deprovision", out var dep) && dep.ValueKind != JsonValueKind.Null
            && dep.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            r.Error("appx-package", $"{opl}: deprovision must be boolean");
    }

    // ----------------------------------------------------------------- overlay

    private static void ValidateOverlayCore(
        string name, string json, CatalogReport r, IReadOnlyList<string> ids, IReadOnlyList<string> groups)
    {
        r.FilesChecked++;

        if (string.Equals(Path.GetFileNameWithoutExtension(name), "ru", StringComparison.OrdinalIgnoreCase))
            r.Error("overlay-source", $"{name}: ru is the source language and needs no overlay");

        if (!OverlayShape(json, name, r)) return;

        var doc = CatalogText.Parse(json, out var error);
        if (doc is null)
        {
            r.Error("overlay-json", $"{name}: {error}");
            return;
        }

        if (doc.SourceLanguage != "ru")
            r.Error("overlay-source",
                $"{name}: sourceLanguage must be ru (the catalogs are Russian), found '{doc.SourceLanguage}'");

        var idSet = new HashSet<string>(ids, StringComparer.Ordinal);
        foreach (var id in idSet)
            if (!doc.Titles.ContainsKey(id))
                r.Error("overlay-coverage", $"{name}: no translation for catalog entry '{id}'");
        foreach (var key in doc.Titles.Keys)
            if (!idSet.Contains(key))
                r.Error("overlay-coverage",
                    $"{name}: translation for unknown entry '{key}' (no such id in any catalog)");

        var groupSet = new HashSet<string>(groups, StringComparer.Ordinal);
        foreach (var group in groupSet)
            if (!doc.Groups.ContainsKey(group))
                r.Error("overlay-coverage", $"{name}: no translation for catalog group '{group}'");
        foreach (var key in doc.Groups.Keys)
            if (!groupSet.Contains(key))
                r.Error("overlay-coverage", $"{name}: group '{key}' is not used by any catalog entry");

        foreach (var (key, value) in doc.Titles.Concat(doc.Groups))
        {
            if (value != value.Trim())
                r.Error("overlay-value", $"{name}: value for '{key}' has leading/trailing spaces");
            if (Cyrillic.IsMatch(value))
                r.Error("overlay-value", $"{name}: value for '{key}' still contains Cyrillic: {value}");
        }
    }

    /// <summary>groups/titles must be objects and present: the deserializer would happily
    /// produce empty dictionaries for a file that forgot a section.</summary>
    private static bool OverlayShape(string json, string name, CatalogReport r)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                r.Error("overlay-json", $"{name}: overlay root is not an object");
                return false;
            }

            var ok = true;
            foreach (var section in new[] { "groups", "titles" })
            {
                if (!root.TryGetProperty(section, out var el) || el.ValueKind != JsonValueKind.Object)
                {
                    r.Error("overlay-json", $"{name}: missing '{section}' object");
                    ok = false;
                }
            }

            return ok;
        }
        catch (JsonException ex)
        {
            r.Error("overlay-json", $"{name}: JSON parse error: {ex.Message}");
            return false;
        }
    }

    // ----------------------------------------------------------------- helpers

    private static bool Has(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out _);

    private static string? Str(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var el)
        && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? ""
            : null;

    private static bool TryString(JsonElement obj, string name, out string value)
    {
        value = Str(obj, name) ?? "";
        return Str(obj, name) is not null;
    }

    private static bool TryInt(JsonElement obj, string name, out int value)
    {
        value = 0;
        return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var el)
               && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value);
    }

    /// <summary>true/false when the field is a JSON boolean; null when absent or not boolean
    /// (a wrong type is reported here, so the caller does not need to check twice).</summary>
    private static bool? ReadBool(JsonElement obj, string name, string label, CatalogReport r)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var el)
            || el.ValueKind == JsonValueKind.Null)
            return null;
        if (el.ValueKind is JsonValueKind.True or JsonValueKind.False) return el.GetBoolean();
        r.Error("field-type", $"{label}: field '{name}' must be a boolean");
        return null;
    }

    private static void RequireString(JsonElement obj, string name, string label, CatalogReport r)
    {
        if (obj.TryGetProperty(name, out var el)
            && el.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            r.Error("field-type", $"{label}: field '{name}' must be a string");
    }

    private static string ScalarText(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString() ?? "",
        JsonValueKind.Number => el.GetRawText(),
        JsonValueKind.True => "1",
        JsonValueKind.False => "0",
        _ => el.GetRawText(),
    };
}
