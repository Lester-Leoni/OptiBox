using Wc.Core.Catalog;

namespace Wc.App;

/// <summary>alpha16: headless catalog validation. The rules live in
/// Wc.Core.Catalog.CatalogValidator (the same code the xUnit tests cover), so build.ps1 and
/// a user editing catalog\*.json get identical answers. Runs before WinForms, the instance
/// mutex and settings: validation must not touch the user's data folder.</summary>
internal static class CatalogCheck
{
    public const string Switch = "--validate-catalogs";

    public static bool IsInvocation(string[] args) =>
        args.Any(a => string.Equals(a, Switch, StringComparison.OrdinalIgnoreCase)
                      || a.StartsWith(Switch + "=", StringComparison.OrdinalIgnoreCase));

    /// <summary>0 = all good, 1 = validation errors, 2 = bad arguments. No directory given
    /// means the catalogs compiled into THIS exe - what the agent will really apply.</summary>
    public static int Run(string[] args)
    {
        try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { /* no console */ }

        var target = Target(args);
        CatalogReport report;
        if (target is null)
        {
            Console.WriteLine("Validating embedded catalogs");
            report = CatalogValidator.ValidateEmbedded();
        }
        else
        {
            if (!Directory.Exists(target))
            {
                Console.WriteLine($"[FAIL] not a directory: {target}");
                return 2;
            }

            Console.WriteLine($"Validating {Path.GetFullPath(target)}");
            report = CatalogValidator.ValidateDirectory(target);
        }

        foreach (var issue in report.Issues)
            Console.WriteLine($"  {(issue.IsError ? "[FAIL]" : "[WARN]")} {issue.Message}");

        Console.WriteLine($"RESULT: {report.Summary}");
        return report.Ok ? 0 : 1;
    }

    private static string? Target(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith(Switch + "=", StringComparison.OrdinalIgnoreCase))
            {
                var inline = args[i][(Switch.Length + 1)..].Trim('"');
                return inline.Length == 0 ? null : inline;
            }

            if (!string.Equals(args[i], Switch, StringComparison.OrdinalIgnoreCase)) continue;
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                return args[i + 1];
            return null;
        }

        return null;
    }
}
