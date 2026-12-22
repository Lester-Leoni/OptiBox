using System.Text.Json;
using Wc.Core.Platform;

namespace Wc.Core.Catalog;

/// <summary>Catalogs compiled into Wc.Core (see Wc.Core.csproj). The elevated agent
/// reads ONLY these - never a JSON file from disk next to the exe.</summary>
public static class EmbeddedCatalog
{
    public const string Privacy = "privacy.json";
    public const string Cleaning = "cleaning.json";
    public const string Apps = "apps.json";

    /// <summary>P2-1: the English display overlay lives in the same embedded catalog area.</summary>
    public const string EnglishOverlay = "i18n/en.json";

    public static string ReadText(string fileName)
    {
        var asm = typeof(EmbeddedCatalog).Assembly;
        // "i18n/en.json" -> "catalog.i18n.en.json" (resource names cannot contain a slash)
        var logical = "catalog." + fileName.Replace('/', '.').Replace('\\', '.');
        using var stream = asm.GetManifestResourceStream(logical)
                           ?? throw new FileNotFoundException($"embedded catalog not found: {fileName}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

/// <summary>Loads catalog files strictly and filters entries by build applicability.</summary>
public static class CatalogStore
{
    public static CatalogDocument Load(string path) => Parse(File.ReadAllText(path), path);

    public static CatalogDocument LoadEmbedded(string fileName) =>
        Parse(EmbeddedCatalog.ReadText(fileName), "embedded:" + fileName);

    public static CatalogDocument Parse(string json, string source)
    {
        var doc = JsonSerializer.Deserialize<CatalogDocument>(json, CatalogJson.Strict)
                  ?? throw new InvalidOperationException($"Catalog file is empty: {source}");
        if (doc.SchemaVersion != 1)
            throw new InvalidOperationException($"Unsupported catalog schema version {doc.SchemaVersion} in {source}");

        // item 24: the SCHEMA.md promises (unique ids, risk enum) are enforced at RUNTIME
        // too - a hand-edited or corrupted catalog dies loudly instead of drifting
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in doc.Entries)
        {
            if (string.IsNullOrEmpty(e.Id))
                throw new InvalidOperationException($"Catalog {source}: an entry has an empty id");
            if (!seen.Add(e.Id))
                throw new InvalidOperationException($"Catalog {source}: duplicate entry id '{e.Id}'");
            if (e.Risk is not null && e.Risk is not ("low" or "medium" or "high"))
                throw new InvalidOperationException(
                    $"Catalog {source}: entry '{e.Id}' has invalid risk '{e.Risk}' (low/medium/high)");
        }
        return doc;
    }

    public static List<CatalogEntry> Applicable(CatalogDocument doc, int? currentBuild = null)
    {
        var build = currentBuild ?? OsBuild.Current();
        return doc.Entries
            .Where(e => e.Applicability is null || e.Applicability.Covers(build))
            .ToList();
    }
}
