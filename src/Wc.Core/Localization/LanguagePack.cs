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
