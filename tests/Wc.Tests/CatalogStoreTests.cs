using System.Text.Json;
using Wc.Core.Catalog;
using Xunit;

namespace Wc.Tests;

public sealed class CatalogStoreTests
{
    private static string CatalogPath
    {
        get
        {
            // Walk up from the test output folder until the repo root with catalog\ is found.
            var dir = AppContext.BaseDirectory;
            for (var i = 0; i < 8 && dir is not null; i++)
            {
                var candidate = Path.Combine(dir, "catalog", "privacy.json");
                if (File.Exists(candidate)) return candidate;
                dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar));
            }
            return Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "catalog", "privacy.json");
        }
    }

    [Fact]
    public void RealPrivacyCatalog_LoadsStrictly()
    {
        var path = Path.GetFullPath(CatalogPath);
        Assert.True(File.Exists(path), $"catalog file missing: {path}");

        var doc = CatalogStore.Load(path);
        Assert.Equal(1, doc.SchemaVersion);
        Assert.Equal("privacy", doc.Category);
        Assert.True(doc.Entries.Count >= 20, $"expected >= 20 entries, got {doc.Entries.Count}");
        Assert.All(doc.Entries, e =>
        {
            Assert.False(string.IsNullOrWhiteSpace(e.Id));
            Assert.False(string.IsNullOrWhiteSpace(e.Title));
            Assert.Contains(e.Risk, new[] { "low", "medium", "high" });
            Assert.False(e.DefaultSelected, "risk policy: nothing preselected");
            Assert.NotEmpty(e.Payload);
            Assert.NotEmpty(e.Verification.VerifiedAt);
        });
        Assert.Equal(doc.Entries.Count, doc.Entries.Select(e => e.Id).Distinct().Count());
    }

    [Fact]
    public void UnknownField_FailsLoad()
    {
        var json = """
            {
              "$schemaVersion": 1,
              "category": "privacy",
              "entries": [
                {
                  "id": "privacy.x.y",
                  "category": "privacy",
                  "title": "t",
                  "risk": "low",
                  "defaultSelected": false,
                  "requiresAdmin": true,
                  "verification": { "evidence": "e", "verifiedAt": "2026-11-21", "references": [] },
                  "oopsUnknown": 1,
                  "payload": [ { "op": "registry", "path": "HKCU:\\A", "name": "N", "type": "dword", "value": "0" } ]
                }
              ]
            }
            """;
        var tmp = Path.Combine(Path.GetTempPath(), $"wc-cat-{Guid.NewGuid():N}.json");
        File.WriteAllText(tmp, json);
        try
        {
            Assert.ThrowsAny<JsonException>(() => CatalogStore.Load(tmp));
        }
        finally
        {
            File.Delete(tmp);
        }
    }

    [Fact]
    public void Applicability_FiltersByBuild()
    {
        var doc = CatalogStore.Load(Path.GetFullPath(CatalogPath));
        var onOldBuild = CatalogStore.Applicable(doc, currentBuild: 14393);
        var onWin11 = CatalogStore.Applicable(doc, currentBuild: 26100);

        Assert.DoesNotContain(onOldBuild, e => e.Id == "privacy.ai.recall");
        Assert.Contains(onWin11, e => e.Id == "privacy.ai.recall");
        Assert.All(onOldBuild, e => Assert.False(string.IsNullOrWhiteSpace(e.Id)));
    }
}
