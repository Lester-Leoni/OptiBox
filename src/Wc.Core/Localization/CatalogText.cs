using System.Text.Json;
using System.Text.Json.Serialization;
using Wc.Core.Catalog;
using Wc.Core.Clean;

namespace Wc.Core.Localization;

/// <summary>P2-1: catalog data as the user reads it. The catalogs stay Russian (they are the
/// source of truth, validated by build.ps1, signed into the exe), and id stays the only
/// identity: history, plans and the journal refer to ids, so switching the interface language
/// never rewrites what actually executes.</summary>
public sealed class CatalogI18nDocument
{
    [JsonPropertyName("$schemaVersion")]
    public int SchemaVersion { get; set; }

    /// <summary>The language the catalogs are written in ("ru"). Documentation, not a switch:</
    /// the overlay is always keyed by the Russian source strings / entry ids.</summary>
    public string SourceLanguage { get; set; } = "";

    public Dictionary<string, string> Groups { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Titles { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>Display names for catalog entries and cleaning groups (catalog/i18n/en.json).
/// Missing id or group falls back to the catalog string, so an untranslated entry shows
/// Russian rather than nothing - the same rule as Loc.Tr for UI strings.</summary>
public static class CatalogText
{
    /// <summary>The cleaning group the maintenance action covers. Code compares this DATA key,
    /// never the displayed name: otherwise the action would break in a translated interface.</summary>
    public const string MaintenanceGroup = "Системное обслуживание";

    private static readonly object Gate = new();
    private static CatalogI18nDocument? _doc;
    private static bool _loaded;

    /// <summary>Why the overlay could not be read, if it could not. Empty overlay = Russian
    /// names only, never a crash: a broken translation file must not stop a cleaning run.</summary>
    public static string? LoadError { get; private set; }

    public static CatalogI18nDocument? Document { get { EnsureLoaded(); return _doc; } }

    public static int TitleCount => Document?.Titles.Count ?? 0;
    public static int GroupCount => Document?.Groups.Count ?? 0;

    public static string Title(CatalogEntry entry) => Title(entry.Id, entry.Title);

    public static string Title(CleanRule rule) => Title(rule.Id, rule.Title);

    public static string Title(string id, string fallback)
    {
        if (Loc.Language != UiLanguage.English) return fallback;
        var doc = Document;
        return doc is not null && doc.Titles.TryGetValue(id, out var en) && !string.IsNullOrWhiteSpace(en)
            ? en
            : fallback;
    }

    public static string Group(string? group)
    {
        if (string.IsNullOrEmpty(group)) return "";
        if (Loc.Language != UiLanguage.English) return group;
        var doc = Document;
        return doc is not null && doc.Groups.TryGetValue(group, out var en) && !string.IsNullOrWhiteSpace(en)
            ? en
            : group;
    }

    public static bool IsMaintenanceGroup(string? group) =>
        string.Equals(group, MaintenanceGroup, StringComparison.Ordinal);

    /// <summary>Strict parse (same deny-unknown rules as the catalogs) plus what the catalogs
    /// cannot catch: duplicate keys. A duplicated key would silently win/lose a translation,
    /// so it is an error here and a failing test at build time.</summary>
    public static CatalogI18nDocument? Parse(string json, out string? error)
    {
        error = null;
        try
        {
            using var raw = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Disallow });
            var root = raw.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { error = "overlay root is not an object"; return null; }
            var rootSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in root.EnumerateObject())
            {
                if (!rootSeen.Add(prop.Name)) { error = $"duplicate top-level key '{prop.Name}'"; return null; }
                if (prop.Name is "groups" or "titles")
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object) { error = $"'{prop.Name}' is not an object"; return null; }
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var item in prop.Value.EnumerateObject())
                    {
                        if (!seen.Add(item.Name)) { error = $"duplicate key '{item.Name}' in '{prop.Name}'"; return null; }
                        if (item.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.Value.GetString()))
                        { error = $"empty value for '{item.Name}' in '{prop.Name}'"; return null; }
                    }
                }
            }

            var doc = JsonSerializer.Deserialize<CatalogI18nDocument>(json, CatalogJson.Strict);
            if (doc is null) { error = "overlay is empty"; return null; }
            if (doc.SchemaVersion != 1) { error = $"unsupported overlay schema version {doc.SchemaVersion}"; return null; }
            return doc;
        }
        catch (JsonException ex)
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>Re-reads the embedded overlay (tests, diagnostics).</summary>
    public static void Reload()
    {
        lock (Gate) { _doc = null; _loaded = false; LoadError = null; }
        EnsureLoaded();
    }

    private static void EnsureLoaded()
    {
        lock (Gate)
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                _doc = Parse(EmbeddedCatalog.ReadText(EmbeddedCatalog.EnglishOverlay), out var error);
                LoadError = error;
            }
            catch (Exception ex)
            {
                _doc = null;
                LoadError = ex.Message;
            }
        }
    }
}
