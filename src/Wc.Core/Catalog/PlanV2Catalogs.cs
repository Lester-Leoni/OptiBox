using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wc.Core.Catalog;

/// <summary>W11: our own curated install catalog (WinGet IDs). Not copied from other projects:
/// a short list of well-known packages with exact WinGet identifiers, validated strictly.</summary>
public sealed class InstallCatalogEntry
{
    public string Id { get; set; } = "";
    public string WingetId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Group { get; set; } = "";
    public string Note { get; set; } = "";
}

public sealed class InstallCatalogDocument
{
    [JsonPropertyName("$schemaVersion")]
    public int SchemaVersion { get; set; }
    public string Category { get; set; } = "";
    public List<InstallCatalogEntry> Entries { get; set; } = [];
}

public static class InstallCatalogStore
{
    public const string FileName = "apps-install.json";
    private static readonly System.Text.RegularExpressions.Regex WingetIdPattern =
        new(@"^[A-Za-z0-9][A-Za-z0-9._\-+]{1,127}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static InstallCatalogDocument LoadEmbedded() => Parse(EmbeddedCatalog.ReadText(FileName));

    public static InstallCatalogDocument Parse(string json)
    {
        var doc = JsonSerializer.Deserialize<InstallCatalogDocument>(json, CatalogJson.Strict)
                  ?? throw new InvalidOperationException("install catalog is empty");
        if (doc.SchemaVersion != 1) throw new InvalidOperationException($"unsupported install catalog schema {doc.SchemaVersion}");
        if (!string.Equals(doc.Category, "install", StringComparison.Ordinal)) throw new InvalidOperationException("install catalog category must be 'install'");
        if (doc.Entries is null) throw new InvalidOperationException("install catalog entries must be an array");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var wingetIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in doc.Entries)
        {
            if (string.IsNullOrWhiteSpace(e.Id) || !e.Id.StartsWith("install.", StringComparison.Ordinal))
                throw new InvalidOperationException($"bad install entry id: '{e.Id}'");
            if (!ids.Add(e.Id)) throw new InvalidOperationException($"duplicate install entry id: {e.Id}");
            if (!WingetIdPattern.IsMatch(e.WingetId))
                throw new InvalidOperationException($"bad winget id for {e.Id}: '{e.WingetId}'");
            if (!wingetIds.Add(e.WingetId)) throw new InvalidOperationException($"duplicate winget id: {e.WingetId}");
            if (string.IsNullOrWhiteSpace(e.Title) || e.Title.Length > 120)
                throw new InvalidOperationException($"bad title for {e.Id}");
        }
        return doc;
    }

    public static InstallCatalogEntry? Find(string id) =>
        LoadEmbedded().Entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
}

/// <summary>W14: our own curated OEM/preinstalled AppX list for all-users removal. Closed
/// allowlist enforced by the agent: only packages named here can be removed in AllUsers mode.</summary>
public sealed class OemCatalogEntry
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Package { get; set; } = "";
    public string Group { get; set; } = "";
}

public sealed class OemCatalogDocument
{
    [JsonPropertyName("$schemaVersion")]
    public int SchemaVersion { get; set; }
    public string Category { get; set; } = "";
    public List<OemCatalogEntry> Entries { get; set; } = [];
}

public static class OemCatalogStore
{
    public const string FileName = "apps-oem.json";
    private static readonly System.Text.RegularExpressions.Regex PackagePattern =
        new(@"^[A-Za-z0-9][A-Za-z0-9._\-]{1,127}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static OemCatalogDocument LoadEmbedded() => Parse(EmbeddedCatalog.ReadText(FileName));

    public static OemCatalogDocument Parse(string json)
    {
        var doc = JsonSerializer.Deserialize<OemCatalogDocument>(json, CatalogJson.Strict)
                  ?? throw new InvalidOperationException("OEM catalog is empty");
        if (doc.SchemaVersion != 1) throw new InvalidOperationException($"unsupported OEM catalog schema {doc.SchemaVersion}");
        if (!string.Equals(doc.Category, "oem", StringComparison.Ordinal)) throw new InvalidOperationException("OEM catalog category must be 'oem'");
        if (doc.Entries is null) throw new InvalidOperationException("OEM catalog entries must be an array");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var packages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in doc.Entries)
        {
            if (!packages.Add(e.Package ?? "")) throw new InvalidOperationException($"duplicate OEM package: {e.Package}");
            if (string.IsNullOrWhiteSpace(e.Id) || !e.Id.StartsWith("oem.", StringComparison.Ordinal))
                throw new InvalidOperationException($"bad OEM entry id: '{e.Id}'");
            if (!ids.Add(e.Id)) throw new InvalidOperationException($"duplicate OEM entry id: {e.Id}");
            if (!PackagePattern.IsMatch(e.Package ?? ""))
                throw new InvalidOperationException($"bad package for {e.Id}: '{e.Package}'");
            if (Primitives.AppxService.IsProtected(e.Package ?? ""))
                throw new InvalidOperationException($"OEM catalog must not list a protected package: {e.Package}");
            if (string.IsNullOrWhiteSpace(e.Title) || e.Title.Length > 120)
                throw new InvalidOperationException($"bad title for {e.Id}");
        }
        return doc;
    }

    public static OemCatalogEntry? Find(string id) =>
        LoadEmbedded().Entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
}
