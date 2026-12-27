using Wc.Core.Clean;

namespace Wc.App.Cli;

/// <summary>W5: closed list of CLI presets. safe = low-risk rules only (temp/caches, recycle
/// bin moves), standard = low + medium, advanced = every catalog rule. Unknown preset names
/// are rejected by the parser before anything runs.</summary>
internal static class CliPresets
{
    public static readonly IReadOnlyList<string> Names = ["safe", "standard", "advanced"];

    public static bool IsValid(string? preset) =>
        Names.Contains(preset ?? "", StringComparer.Ordinal);

    public static CleanRule[] SelectRules(IEnumerable<CleanRule> all, string preset) => preset switch
    {
        "safe" => all.Where(r => string.Equals(r.Risk, "low", StringComparison.OrdinalIgnoreCase)).ToArray(),
        "standard" => all.Where(r => string.Equals(r.Risk, "low", StringComparison.OrdinalIgnoreCase)
            || string.Equals(r.Risk, "medium", StringComparison.OrdinalIgnoreCase)).ToArray(),
        "advanced" => all.ToArray(),
        _ => throw new InvalidOperationException($"unknown preset: {preset}"),
    };
}
