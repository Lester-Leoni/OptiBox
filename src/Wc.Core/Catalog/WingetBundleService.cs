using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wc.Core.Platform;

namespace Wc.Core.Catalog;

/// <summary>F7: strict export/import for WinGet-compatible software bundles (no arbitrary scripts or
/// installer URLs — only validated PackageIdentifier strings).</summary>
public static class WingetBundleService
{
    public const int MaxPackages = 200;
    public const long MaxBundleBytes = 512 * 1024;
    private static readonly Regex IdPattern =
        new(@"^[A-Za-z0-9][A-Za-z0-9._\-+]{1,127}$", RegexOptions.CultureInvariant);

    public static string BuildExportJson(IEnumerable<string> wingetIds, string source = "winget")
    {
        if (!string.Equals(source, "winget", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only the winget community source is supported.", nameof(source));
        var ids = (wingetIds ?? [])
            .Select(x => (x ?? "").Trim())
            .Where(x => IdPattern.IsMatch(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .Take(MaxPackages)
            .ToArray();
        var doc = new Dictionary<string, object>
        {
            ["$schema"] = "https://aka.ms/winget-packages.schema.2.0.json",
            ["CreationDate"] = DateTime.UtcNow.ToString("O"),
            ["Sources"] = new[]
            {
                new
                {
                    SourceDetails = new
                    {
                        Name = "winget", Identifier = "Microsoft.Winget.Source_8wekyb3d8bbwe",
                        Argument = "https://cdn.winget.microsoft.com/cache", Type = "Microsoft.PreIndexed.Package",
                    },
                    Packages = ids.Select(id => new { PackageIdentifier = id }).ToArray(),
                },
            },
        };
        return JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true });
    }

    public static (bool Ok, string[] PackageIds, string Detail) ParseBundleJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return (false, [], Loc.Tr("Файл бандла WinGet пуст."));
        if (Encoding.UTF8.GetByteCount(json) > MaxBundleBytes)
            return (false, [], Loc.Tr("Файл бандла WinGet превышает допустимый размер."));
        try
        {
            using var doc = JsonDocument.Parse(json);
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("Sources", out var sources)
                || sources.ValueKind != JsonValueKind.Array)
                return (false, [], Loc.Tr("Неверный формат бандла WinGet (ожидается раздел Sources)."));

            foreach (var src in sources.EnumerateArray())
            {
                if (src.ValueKind != JsonValueKind.Object
                    || !src.TryGetProperty("Packages", out var pkgs)
                    || pkgs.ValueKind != JsonValueKind.Array) continue;
                foreach (var pkg in pkgs.EnumerateArray())
                {
                    if (pkg.ValueKind != JsonValueKind.Object
                        || !pkg.TryGetProperty("PackageIdentifier", out var idEl)
                        || idEl.ValueKind != JsonValueKind.String) continue;
                    var id = (idEl.GetString() ?? "").Trim();
                    if (!IdPattern.IsMatch(id)) continue;
                    ids.Add(id);
                    if (ids.Count >= MaxPackages) break;
                }
                if (ids.Count >= MaxPackages) break;
            }
            var arr = ids.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
            return arr.Length > 0
                ? (true, arr, Loc.Tr($"Найдено пакетов WinGet в бандле: {arr.Length}."))
                : (false, [], Loc.Tr("В бандле не найдено корректных идентификаторов WinGet."));
        }
        catch (JsonException)
        {
            return (false, [], Loc.Tr("Файл бандла WinGet содержит некорректный JSON."));
        }
    }

    public static (bool Ok, string Detail) ExportToFile(string path, IEnumerable<string> wingetIds)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)
            || !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return (false, Loc.Tr("Укажите полный путь к файлу .json."));
        try
        {
            SafeFileOps.WriteAllTextNoFollow(path, BuildExportJson(wingetIds));
            return (true, Loc.Tr($"Бандл WinGet сохранён: {path}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, ex.Message);
        }
    }

    public static (bool Ok, string[] PackageIds, string Detail) ImportFromFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path))
            return (false, [], Loc.Tr("Файл бандла WinGet не найден."));
        try
        {
            var json = SafeFileOps.ReadAllTextNoFollowLimited(path, MaxBundleBytes, Encoding.UTF8);
            return ParseBundleJson(json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, [], ex.Message);
        }
    }
}
