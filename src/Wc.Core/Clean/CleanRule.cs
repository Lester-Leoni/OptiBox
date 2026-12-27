using System.Text.Json;
using Wc.Core.Catalog;

namespace Wc.Core.Clean;

public sealed class CleanRuleDocument
{
    [System.Text.Json.Serialization.JsonPropertyName("$schemaVersion")]
    public int SchemaVersion { get; set; }

    public string Category { get; set; } = "";

    public List<CleanRule> Entries { get; set; } = [];
}

public sealed class CleanRule
{
    public string Id { get; set; } = "";
    public string Category { get; set; } = "";
    public string Group { get; set; } = "";
    public string Title { get; set; } = "";
    public string Risk { get; set; } = "";
    public bool DefaultSelected { get; set; }
    public bool RequiresAdmin { get; set; }
    public bool RequiresReboot { get; set; }
    public CatalogVerification Verification { get; set; } = new();
    public List<CleanPath> Paths { get; set; } = [];

    /// <summary>Process image names (e.g. "chrome.exe"). While any of them runs, the
    /// whole rule is skipped: a live browser rewrites its cache and deleting under it
    /// only produces locked files or a corrupted cache index.</summary>
    public List<string> SkipIfRunning { get; set; } = [];

    /// <summary>System servicing folders must not be cleaned while Windows has a pending or
    /// active update/reboot marker.</summary>
    public bool SkipIfPendingReboot { get; set; }
}

public sealed class CleanPath
{
    public string Path { get; set; } = "";
    public int MinAgeDays { get; set; }
}

/// <summary>Strict loader for cleaning.json (same deny-unknown rules as privacy catalogs).</summary>
public static class CleanRuleStore
{
    public static CleanRuleDocument Load(string path) => Parse(File.ReadAllText(path), path);

    public static CleanRuleDocument LoadEmbedded() =>
        Parse(EmbeddedCatalog.ReadText(EmbeddedCatalog.Cleaning), "embedded:" + EmbeddedCatalog.Cleaning);

    public static CleanRuleDocument Parse(string json, string source)
    {
        var doc = JsonSerializer.Deserialize<CleanRuleDocument>(json, CatalogJson.Strict)
                  ?? throw new InvalidOperationException($"Catalog file is empty: {source}");
        if (doc.SchemaVersion != 1)
            throw new InvalidOperationException($"Unsupported catalog schema version {doc.SchemaVersion} in {source}");
        return doc;
    }
}
