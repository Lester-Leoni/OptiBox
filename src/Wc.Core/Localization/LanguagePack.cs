using System.Text.RegularExpressions;

namespace Wc.Core.Localization;

/// <summary>W16: one versioned language pack (code, display name, version, template map).
/// Russian stays the source language; English is the built-in pack. Future languages (DE/FR)
/// are added by registering a new pack - untranslated templates fall back to Russian and are
/// recorded in <see cref="Loc.Missing"/>, so a partial pack never shows empty labels.</summary>
public sealed class LanguagePack
{
    public string Code { get; }
    public string DisplayName { get; }
    public int Version { get; }
    public IReadOnlyDictionary<string, string> Map { get; }

    public LanguagePack(string code, string displayName, int version, IReadOnlyDictionary<string, string> map)
    {
        if (string.IsNullOrWhiteSpace(code)) throw new ArgumentException("language code is required", nameof(code));
        Code = code.Trim().ToLowerInvariant();
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? Code : displayName;
        Version = version;
        Map = map ?? new Dictionary<string, string>(StringComparer.Ordinal);
    }
}

/// <summary>W16: registry of language packs + a validator that checks placeholder slots and
/// rejects Cyrillic text in non-Russian packs (the same invariants the tests enforce).</summary>
public static class LanguagePacks
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, LanguagePack> Registry = new(StringComparer.OrdinalIgnoreCase);
    private static bool _builtInRegistered;

    private static readonly Regex Slot = new(@"\{(\d+)(?:,-?\d+)?(?::([^}]*))?\}", RegexOptions.CultureInvariant);
    private static readonly Regex Cyrillic = new("[А-Яа-яЁё]", RegexOptions.CultureInvariant);

    /// <summary>Registers the built-in English pack (from EnStrings) once.</summary>
    public static void EnsureBuiltIn()
    {
        lock (Gate)
        {
            if (_builtInRegistered) return;
            _builtInRegistered = true;
            Registry["en"] = new LanguagePack("en", "English", 1, EnStrings.Map);
        }
    }

    public static void Register(LanguagePack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        EnsureBuiltIn(); // lazy built-in registration must exist before protecting code "en"
        var issues = Validate(pack, value =>
            value.Contains(Wc.Core.Journal.JournalRepair.ReadmeName, StringComparison.Ordinal));
        if (issues.Count > 0)
            throw new ArgumentException("Invalid language pack: " + string.Join("; ", issues.Take(5)), nameof(pack));
        lock (Gate)
        {
            if (string.Equals(pack.Code, "en", StringComparison.OrdinalIgnoreCase) && Registry.ContainsKey("en"))
                throw new InvalidOperationException("The built-in English language pack cannot be replaced.");
            Registry[pack.Code] = pack;
        }
    }

    public static void Unregister(string code)
    {
        lock (Gate)
        {
            if (string.Equals(code, "en", StringComparison.OrdinalIgnoreCase)) return; // built-in stays
            Registry.Remove(code);
        }
    }

    public static bool TryGet(string? code, out LanguagePack pack)
    {
        EnsureBuiltIn();
        lock (Gate)
        {
            if (!string.IsNullOrWhiteSpace(code) && Registry.TryGetValue(code.Trim(), out var found))
            {
                pack = found;
                return true;
            }
        }
        pack = null!;
        return false;
    }

    public static IReadOnlyList<LanguagePack> All
    {
        get
        {
            EnsureBuiltIn();
            lock (Gate) return Registry.Values.OrderBy(p => p.Code, StringComparer.Ordinal).ToArray();
        }
    }

    public const long MaxPackFileBytes = 2L * 1024 * 1024; // 2 MB

    private static readonly System.Text.Json.JsonSerializerOptions TemplateWrite = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
    };

    private static readonly System.Text.Json.JsonSerializerOptions TemplateRead = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
    };

    private static readonly Regex SafePackId = new(@"^[a-z0-9][a-z0-9-]{0,19}$", RegexOptions.CultureInvariant);

    /// <summary>Plan v3 S10: exports a versioned template in the exact LanguagePack JSON schema
    /// (code, displayName, version, map) with keys = source RU templates and values = current
    /// English source translations, ready for a human translator. Default id "zz" passes schema.</summary>
    public static string BuildTranslationTemplate(string sourceLang = "en", string templateId = "zz")
    {
        EnsureBuiltIn();
        var id = (templateId ?? "zz").Trim().ToLowerInvariant();
        if (!SafePackId.IsMatch(id)) id = "zz";
        IReadOnlyDictionary<string, string> sourceMap = EnStrings.Map;
        if (!string.Equals(sourceLang, "en", StringComparison.OrdinalIgnoreCase)
            && TryGet(sourceLang, out var srcPack) && srcPack.Map.Count > 0)
            sourceMap = srcPack.Map;
        var pack = new LanguagePack(id, $"Template ({id})", 1, new Dictionary<string, string>(sourceMap, StringComparer.Ordinal));
        return System.Text.Json.JsonSerializer.Serialize(pack, TemplateWrite);
    }

    /// <summary>Pure parser + validator using the exact LanguagePacks.Validate rules (including
    /// the quarantine README Cyrillic exception used by Register). Does NOT mutate global Registry.</summary>
    public static bool TryParsePackJson(string? json, out LanguagePack? pack, out IReadOnlyList<string> issues)
    {
        pack = null;
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(json))
        { issues = ["пустой JSON языкового пакета"]; return false; }
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxPackFileBytes)
        { issues = [$"размер пакета превышает лимит {MaxPackFileBytes} байт (2 МБ)"]; return false; }

        LanguagePack? parsed;
        try
        {
            parsed = System.Text.Json.JsonSerializer.Deserialize<LanguagePack>(json, TemplateRead);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or ArgumentException)
        {
            issues = ["JSON не соответствует строгой схеме LanguagePack: " + ex.Message];
            return false;
        }
        if (parsed is null) { issues = ["пустой объект пакета"]; return false; }

        pack = parsed;
        if (!SafePackId.IsMatch(pack.Code))
            list.Add("код языка должен состоять из 1–20 символов [a-z0-9-] и начинаться с буквы/цифры");
        var allowed = Wc.Core.Journal.JournalRepair.ReadmeName;
        list.AddRange(Validate(pack, value => value.Contains(allowed, StringComparison.Ordinal)));
        issues = list.Take(200).ToArray();
        return issues.Count == 0;
    }

    /// <summary>Additional pure install rules (built-in "en" cannot be replaced; code syntax) —
    /// usable in tests without calling the mutating Register method.</summary>
    public static IReadOnlyList<string> ValidatePackForInstall(LanguagePack pack)
    {
        var issues = new List<string>();
        if (!SafePackId.IsMatch(pack.Code)) issues.Add("некорректный код языка");
        if (string.Equals(pack.Code, "en", StringComparison.OrdinalIgnoreCase))
            issues.Add("встроенный английский пакет ('en') нельзя заменить пользовательским файлом");
        issues.AddRange(Validate(pack, value => value.Contains(Wc.Core.Journal.JournalRepair.ReadmeName, StringComparison.Ordinal)));
        return issues;
    }

    public static bool TryLoadPackFile(string path, out LanguagePack? pack, out IReadOnlyList<string> issues)
    {
        pack = null;
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
        { issues = ["укажите абсолютный путь к файлу языкового пакета"]; return false; }
        try
        {
            if (!File.Exists(path)) { issues = ["файл языкового пакета не найден"]; return false; }
            if (Platform.SafeFileOps.IsReparsePoint(path)) { issues = ["файл языкового пакета является ссылкой (reparse point)"]; return false; }
            var len = new FileInfo(path).Length;
            if (len <= 0 || len > MaxPackFileBytes)
            { issues = [$"размер файла пакета должен быть от 1 байта до {MaxPackFileBytes} байт (2 МБ)"]; return false; }

            string json;
            using (var fs = Platform.SafeFileOps.OpenLocalRead(path))
            using (var ms = new System.IO.MemoryStream())
            {
                fs.CopyTo(ms);
                if (ms.Length > MaxPackFileBytes) { issues = ["файл языкового пакета превышает 2 МБ"]; return false; }
                json = System.Text.Encoding.UTF8.GetString(ms.ToArray());
            }
            if (!TryParsePackJson(json, out var parsed, out var parseIssues)) { issues = parseIssues; return false; }
            var installIssues = ValidatePackForInstall(parsed!);
            pack = parsed;
            if (installIssues.Count > 0) { issues = installIssues; return false; }
            issues = [];
            return true;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException)
        {
            issues = ["не удалось прочитать файл языкового пакета: " + ex.Message];
            return false;
        }
    }

    /// <summary>Coverage preview: how many of the current built-in source strings have a non-empty
    /// translation in this pack. Pure — never switches Loc.Language.</summary>
    public static (int CoveredKeys, int TotalSourceKeys, int MissingKeyCount) CoverageOf(LanguagePack pack)
    {
        var total = 0;
        var covered = 0;
        foreach (var key in EnStrings.Map.Keys)
        {
            total++;
            if (pack.Map.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)) covered++;
        }
        return (covered, total, total - covered);
    }

    /// <summary>Validates every pair of a pack: non-empty value, identical placeholder slots
    /// (index + format), and no Cyrillic in a non-Russian pack unless explicitly allowed.</summary>
    public static IReadOnlyList<string> Validate(LanguagePack pack, Func<string, bool>? allowCyrillic = null)
    {
        ArgumentNullException.ThrowIfNull(pack);
        var issues = new List<string>();
        foreach (var (key, value) in pack.Map)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                issues.Add($"{pack.Code}: empty value for '{key}'");
                continue;
            }
            var src = Slots(key);
            var dst = Slots(value);
            if (!src.SequenceEqual(dst))
                issues.Add($"{pack.Code}: placeholder mismatch for '{key}'");
            if (!string.Equals(pack.Code, "ru", StringComparison.OrdinalIgnoreCase)
                && Cyrillic.IsMatch(value) && (allowCyrillic is null || !allowCyrillic(value)))
                issues.Add($"{pack.Code}: Cyrillic text in '{key}'");
        }
        return issues;
    }

    /// <summary>Multiset of placeholder index + format slots (word order may legitimately
    /// differ between languages, multiplicity and format specifiers may not).</summary>
    private static List<string> Slots(string template)
    {
        var slots = Slot.Matches(template)
            .Select(m => m.Groups[1].Value.PadLeft(10, '0') + (m.Groups[2].Success ? ":" + m.Groups[2].Value : ""))
            .ToList();
        slots.Sort(StringComparer.Ordinal);
        return slots;
    }
}
