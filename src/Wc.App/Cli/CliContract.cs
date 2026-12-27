namespace Wc.App.Cli;

public sealed record CliVerbContract(string Verb, string PositionalUsage, string[] AllowedFlags,
    string Description, string DefaultPreset, bool RequiresYesForMutation, bool RequiresElevation,
    string[] ExitCodes);

/// <summary>Plan v3 S8: self-describing CLI verb table. AllowedFlags always comes from
/// CliRunner.VerbOptionKeys (one source of truth — verified by unit test).</summary>
internal static class CliContract
{
    public static IReadOnlyList<CliVerbContract> GetVerbs()
    {
        var list = new List<CliVerbContract>();
        foreach (var (verb, flags) in CliRunner.VerbOptionKeys.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            list.Add(Describe(verb, flags.OrderBy(f => f, StringComparer.Ordinal).ToArray()));
        }
        return list.ToArray();
    }

    private static CliVerbContract Describe(string verb, string[] flags) => verb switch
    {
        "status" => new(verb, "(none)", flags, "System load, drives and runtime summary (JSON).", "safe", false, false, ["0", "3"]),
        "scan" => new(verb, "(none)", flags, "Dry preview of cleaning rules with byte totals (never deletes).", "safe", false, false, ["0", "2", "3"]),
        "clean" => new(verb, "(none)", flags, "Analyze and clean rules; default mode moves to Recycle Bin. Requires --yes or a GUI one-time token unless --what-if.", "safe", true, false, ["0", "1", "2", "3"]),
        "maintenance" => new(verb, "run", flags, "Scheduled preset action; preset restricted to safe in scheduler. Use 'maintenance run'.", "safe", true, false, ["0", "1", "2", "3"]),
        "updates" => new(verb, "check", flags, "Check Windows Update and WinGet offers without installing.", "safe", false, false, ["0", "3"]),
        "drivers" => new(verb, "inventory | export --out <dir>", flags, "Read installed drivers inventory or export a manifest-backed driver backup outside Windows (export uses UAC and requires --yes).", "safe", true, false, ["0", "1", "2", "3"]),
        "config" => new(verb, "export --out <file> | import <file>", flags, "Export or preview/import an OptiBox configuration profile.", "safe", true, false, ["0", "1", "2", "3"]),
        "journal" => new(verb, "verify --in <file.proof.json> [--expect-sha256 <64hex>] | list [--limit N]", flags, "Verify a proof report locally by schema and SHA-256, or list recent journal sessions (display metadata only).", "safe", false, false, ["0", "1", "2", "3"]),
        "contract" => new(verb, "(none)", flags, "Emit the self-describing contract of CLI verbs and all WcCapability broker contracts. No side effects, never starts agent.", "safe", false, false, ["0", "3"]),
        "repair" => new(verb, "status", flags, "Read-only dirty-bit, disk and minidump diagnostic status (never runs SFC/DISM/CHKDSK).", "safe", false, false, ["0", "1", "2", "3"]),
        _ => new(verb, "", flags, "OptiBox CLI command.", "safe", false, false, ["0", "1", "2", "3"]),
    };
}
