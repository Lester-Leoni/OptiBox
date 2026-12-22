using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wc.Core.Catalog;

/// <summary>Catalog = data (schema v1). Strict deserialization: an unknown field is an
/// error at load time, never silent (MangoDisk build-time validation pattern).</summary>
public static class CatalogJson
{
    public static readonly JsonSerializerOptions Strict = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
    };
}

public sealed class CatalogDocument
{
    [JsonPropertyName("$schemaVersion")]
    public int SchemaVersion { get; set; }

    public string Category { get; set; } = "";

    /// <summary>Mirror of AppxService.ProtectedPackages - the primitive's list is what
    /// actually executes; this catalog copy exists for review transparency, and an
    /// equality test fails the build if the two drift apart (audit M-13).</summary>
    public List<string> ProtectedPackages { get; set; } = [];

    public List<CatalogEntry> Entries { get; set; } = [];
}

public sealed class CatalogEntry
{
    public string Id { get; set; } = "";
    public string Category { get; set; } = "";
    public string? Group { get; set; }
    public string Title { get; set; } = "";
    public string Risk { get; set; } = "";
    public bool DefaultSelected { get; set; }
    public bool RequiresAdmin { get; set; }
    public bool RequiresReboot { get; set; }
    public CatalogApplicability? Applicability { get; set; }
    public CatalogVerification Verification { get; set; } = new();
    public List<CatalogOp> Payload { get; set; } = [];
}

public sealed class CatalogApplicability
{
    public int? MinBuild { get; set; }
    public int? MaxBuild { get; set; }

    public bool Covers(int currentBuild) =>
        (!MinBuild.HasValue || currentBuild >= MinBuild.Value)
        && (!MaxBuild.HasValue || currentBuild <= MaxBuild.Value);
}

public sealed class CatalogVerification
{
    public string Evidence { get; set; } = "";
    public string VerifiedAt { get; set; } = "";
    public List<string> References { get; set; } = [];
}

public sealed class CatalogOp
{
    public string Op { get; set; } = "";

    // registry payload
    public string? Path { get; set; }
    public string? Name { get; set; }
    public string? Type { get; set; }
    public string? Value { get; set; }
    public bool Remove { get; set; }

    // service payload
    public string? Startup { get; set; }

    // task payload
    public string? State { get; set; }

    // service payload: start-now variant (runtime start, not startup type)
    public bool? StartNow { get; set; }

    // appx payload
    public string? Package { get; set; }
    public bool Deprovision { get; set; }
}
