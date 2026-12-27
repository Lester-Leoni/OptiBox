using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Wc.Core.Platform;

namespace Wc.Core.Journal;

public static class PathRedactor
{
    private static readonly Regex SidRegex = new(@"\bS-1-5-21-\d+-\d+-\d+-\d+\b", RegexOptions.CultureInvariant);

    /// <summary>Masks the user's profile prefix as &lt;USER&gt; (only at a path boundary, so
    /// C:\Users\Ivan never matches C:\Users\Ivan2), \Users\&lt;name&gt;\ segments and SIDs.</summary>
    public static string Redact(string? text, bool redactPaths = true, string? userProfile = null, string? userName = null)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        if (!redactPaths) return text;

        var profile = userProfile ?? Platform.UserContext.UserProfile;
        if (!string.IsNullOrWhiteSpace(profile))
        {
            var segments = profile.TrimEnd('\\', '/').Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length > 0)
            {
                var pattern = string.Join(@"[\\/]", segments.Select(Regex.Escape)) + @"(?![A-Za-z0-9_])";
                text = Regex.Replace(text, pattern, "<USER>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            }
        }

        var name = string.IsNullOrWhiteSpace(userName) ? Environment.UserName : userName;
        if (!string.IsNullOrWhiteSpace(name))
        {
            text = Regex.Replace(text, @"(?<=[\\/])Users[\\/]" + Regex.Escape(name) + @"(?![A-Za-z0-9_])",
                "<USER>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        return SidRegex.Replace(text, "<SID>");
    }

    public static string Clip(string? text, int maxLength = 2048)
    {
        var s = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        if (maxLength < 8) maxLength = 8;
        return s.Length <= maxLength ? s : s[..(maxLength - 1)] + "…";
    }
}

public sealed class ProofIntegritySection
{
    public string KeyState { get; set; } = "Display";
    public bool OverallNeedsRepair { get; set; }
    public bool CheckedByAgent { get; set; }
    public string SummaryDetail { get; set; } = "";
}

public sealed class ProofSession
{
    public Guid SessionId { get; set; }
    public DateTime StartedUtc { get; set; }
    public DateTime LastWriteUtc { get; set; }
    public string Source { get; set; } = "";
    public string Status { get; set; } = "";
    public bool? MacAuthenticated { get; set; }
    public string VerificationStatus { get; set; } = "display-only-unverified";
    public int ChangeCount { get; set; }
    public int SkipCount { get; set; }
    public int RefusedCount { get; set; }
    public int FailedCount { get; set; }
    public int NotApplicableCount { get; set; }
    public bool HasRevertSteps { get; set; }
    public int? RestorePointSequence { get; set; }
}

public sealed class ProofItem
{
    public Guid SessionId { get; set; }
    public string Kind { get; set; } = "";
    public string Target { get; set; } = "";
    public string StatusText { get; set; } = "";
    public string Detail { get; set; } = "";
    public string BeforeSummary { get; set; } = "";
    public string AfterSummary { get; set; } = "";
}

public sealed class ProofReportDocument
{
    public int SchemaVersion { get; set; } = 1;
    public string ReportKind { get; set; } = "OptiBox.ProofReport";
    public DateTime CreatedUtc { get; set; }
    public string OptiBoxVersion { get; set; } = "";
    public string WindowsBuild { get; set; } = "";
    public string Redaction { get; set; } = "paths-masked";
    public ProofIntegritySection JournalIntegrity { get; set; } = new();
    public List<ProofSession> Sessions { get; set; } = [];
    public List<ProofItem> Items { get; set; } = [];
}

public sealed record ProofSourceSession(Guid SessionId, DateTime StartedUtc, DateTime LastWriteUtc,
    string Source, string Status, bool? MacAuthenticated, IReadOnlyList<JournalEntry> Entries,
    int? RestorePointSequence = null);

public static class ProofJson
{
    public static readonly JsonSerializerOptions Write = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static readonly JsonSerializerOptions StrictRead = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
}

public static class ProofReportBuilder
{
    public const int MaxFieldChars = 2048;

    public static ProofReportDocument Build(IEnumerable<ProofSourceSession>? sourceSessions,
        ProofIntegritySection integrity, string optiBoxVersion, string windowsBuild,
        bool redactPaths = true, string? userProfile = null, string? userName = null)
    {
        var doc = new ProofReportDocument
        {
            CreatedUtc = DateTime.UtcNow,
            OptiBoxVersion = optiBoxVersion ?? "",
            WindowsBuild = windowsBuild ?? "",
            Redaction = redactPaths ? "paths-masked" : "full-paths-explicit",
            JournalIntegrity = integrity ?? new ProofIntegritySection(),
        };

        foreach (var s in sourceSessions ?? [])
        {
            var entries = s.Entries ?? [];
            var ps = new ProofSession
            {
                SessionId = s.SessionId,
                StartedUtc = s.StartedUtc,
                LastWriteUtc = s.LastWriteUtc,
                Source = PathRedactor.Redact(s.Source, redactPaths, userProfile, userName),
                Status = PathRedactor.Redact(s.Status, redactPaths, userProfile, userName),
                MacAuthenticated = s.MacAuthenticated,
                VerificationStatus = s.MacAuthenticated switch
                {
                    true => "authenticated-hmac",
                    false => "not-authenticated",
                    null => "display-only-unverified",
                },
                HasRevertSteps = entries.Any(e => !string.IsNullOrWhiteSpace(e.BeforeJson)),
                RestorePointSequence = s.RestorePointSequence,
            };
            foreach (var e in entries)
            {
                switch (e.Status.Trim().ToLowerInvariant())
                {
                    case "applied" or "verified" or "reverted":
                        ps.ChangeCount++; break;
                    case "skipped" or "skip" or "pending":
                        ps.SkipCount++; break;
                    case "refused" or "cancelled":
                        ps.RefusedCount++; break;
                    case "failed" or "revertfailed" or "conflict":
                        ps.FailedCount++; break;
                    default:
                        ps.NotApplicableCount++; break;
                }

                doc.Items.Add(new ProofItem
                {
                    SessionId = s.SessionId,
                    Kind = ClipRedact(e.OpType, redactPaths, userProfile, userName),
                    Target = ClipRedact(e.Target, redactPaths, userProfile, userName),
                    StatusText = ClipRedact(e.Status, redactPaths, userProfile, userName),
                    Detail = ClipRedact(string.IsNullOrWhiteSpace(e.Intent) ? e.CatalogEntryId : e.Intent, redactPaths, userProfile, userName),
                    BeforeSummary = ClipRedact(e.BeforeJson, redactPaths, userProfile, userName),
                    AfterSummary = ClipRedact(e.AfterJson, redactPaths, userProfile, userName),
                });
            }
            doc.Sessions.Add(ps);
        }
        return doc;
    }

    private static string ClipRedact(string? text, bool redact, string? profile, string? userName) =>
        PathRedactor.Clip(PathRedactor.Redact(text, redact, profile, userName), MaxFieldChars);
}

public sealed record ProofExportPaths(string JsonPath, string HtmlPath, string Sha256SidecarPath, string Sha256Hex);

public static class ProofReportExporter
{
    public static ProofExportPaths Export(string requestedJsonPath, ProofReportDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (string.IsNullOrWhiteSpace(requestedJsonPath) || !Path.IsPathFullyQualified(requestedJsonPath))
            throw new ArgumentException("Proof report path must be an absolute path.", nameof(requestedJsonPath));
        var fullRequested = Path.GetFullPath(requestedJsonPath);
        if (!fullRequested.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Proof report path must end with .json.", nameof(requestedJsonPath));

        var dir = Path.GetDirectoryName(fullRequested)!;
        SafeFileOps.EnsureSafeDirectory(dir);

        var fileName = Path.GetFileName(fullRequested);
        var stem = fileName.EndsWith(".proof.json", StringComparison.OrdinalIgnoreCase)
            ? fileName[..^11]
            : Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrWhiteSpace(stem)) stem = "proof";

        var jsonPath = Path.Combine(dir, stem + ".proof.json");
        var htmlPath = Path.Combine(dir, stem + ".proof.html");
        var shaPath = Path.Combine(dir, stem + ".sha256.txt");

        var jsonText = JsonSerializer.Serialize(doc, ProofJson.Write);
        var jsonBytes = new UTF8Encoding(false).GetBytes(jsonText);
        var shaHex = Convert.ToHexString(SHA256.HashData(jsonBytes));

        var html = RenderHtml(doc, shaHex);
        var shaText = shaHex + "  " + Path.GetFileName(jsonPath) + "\n";

        SafeFileOps.WriteAllBytesNoFollow(jsonPath, jsonBytes);
        SafeFileOps.WriteAllBytesNoFollow(htmlPath, new UTF8Encoding(false).GetBytes(html));
        SafeFileOps.WriteAllBytesNoFollow(shaPath, new UTF8Encoding(false).GetBytes(shaText));

        return new ProofExportPaths(jsonPath, htmlPath, shaPath, shaHex);
    }

    private static string E(string? s) => WebUtility.HtmlEncode(s ?? "");

    /// <summary>Script-free, network-free HTML render. Every dynamic value is HtmlEncode'd.</summary>
    public static string RenderHtml(ProofReportDocument doc, string sha256Hex)
    {
        var sb = new StringBuilder(64_000);
        sb.Append("<!DOCTYPE html>\n<html lang=\"ru\"><head>\n<meta charset=\"utf-8\">\n");
        sb.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n");
        sb.Append("<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'; img-src 'self' data:;\">\n");
        sb.Append("<meta name=\"optibox-proof-sha256\" content=\"").Append(E(sha256Hex)).Append("\">\n");
        sb.Append("<title>OptiBox — Доказательный чек</title>\n<style>\n")
          .Append(":root{color-scheme:light dark;font-family:system-ui,'Segoe UI',sans-serif;line-height:1.45}\n")
          .Append("body{margin:0;padding:24px;max-width:1280px;margin-inline:auto;background:Canvas;color:CanvasText}\n")
          .Append("h1,h2{color:CanvasText}table{border-collapse:collapse;width:100%;margin:10px 0 20px;font-size:13px}\n")
          .Append("th,td{border:1px solid #8884;padding:6px 8px;vertical-align:top;text-align:left;word-break:break-word}\n")
          .Append("th{font-weight:600}.card{border:1px solid #8886;border-radius:8px;padding:12px 16px;margin-bottom:16px}\n")
          .Append(".ok{color:#1a7f37;font-weight:600}.warn{color:#9a6700;font-weight:600}.bad{color:#cf222e;font-weight:700}\n")
          .Append(".muted{opacity:.8}code{font-family:ui-monospace,Consolas,monospace;word-break:break-all}\ndetails{margin:12px 0}summary{cursor:pointer;font-weight:600;padding:6px 0}\n")
          .Append("</style>\n</head>\n<body>\n<h1>OptiBox — Доказательный чек</h1>\n");

        sb.Append("<div class=\"card\"><p><strong>Создан (UTC):</strong> ").Append(E(doc.CreatedUtc.ToUniversalTime().ToString("O"))).Append("</p>")
          .Append("<p><strong>Версия OptiBox:</strong> ").Append(E(doc.OptiBoxVersion)).Append(" · <strong>Windows build:</strong> ").Append(E(doc.WindowsBuild)).Append("</p>")
          .Append("<p><strong>Приватность путей:</strong> ").Append(E(doc.Redaction)).Append("</p>")
          .Append("<p><strong>SHA-256 файла .proof.json:</strong> <code>").Append(E(sha256Hex)).Append("</code></p></div>\n");

        var ji = doc.JournalIntegrity ?? new ProofIntegritySection();
        sb.Append("<section class=\"card\"><h2>Целостность журнала</h2><p>Ключ (MacState): <strong>").Append(E(ji.KeyState)).Append("</strong>")
          .Append(" · Требуется разбор: ").Append(ji.OverallNeedsRepair ? "да" : "нет")
          .Append(" · Проверка агентом выполнялась: ").Append(ji.CheckedByAgent ? "да" : "нет").Append("</p><p>")
          .Append(E(ji.SummaryDetail)).Append("</p>");
        if (!ji.CheckedByAgent)
            sb.Append("<p class=\"warn\">Внимание: подписи сессий при создании этого отчёта проверяющим агентом НЕ подтверждены (display-only-unverified).</p>");
        sb.Append("</section>\n");

        sb.Append("<section><h2>Сессии (").Append(doc.Sessions.Count).Append(")</h2><table><thead><tr>")
          .Append("<th>Сессия</th><th>Начало (UTC)</th><th>Источник</th><th>Статус</th><th>HMAC</th><th>Исходы (Chg/Skip/Ref/Fail/N/A)</th><th>Revert</th>")
          .Append("</tr></thead><tbody>\n");
        foreach (var s in doc.Sessions)
        {
            sb.Append("<tr><td><code>").Append(E(s.SessionId.ToString())).Append("</code></td><td>")
              .Append(E(s.StartedUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss"))).Append("</td><td>")
              .Append(E(s.Source)).Append("</td><td>").Append(E(s.Status)).Append("</td><td>");
            if (s.MacAuthenticated == true && ji.CheckedByAgent)
                sb.Append("<span class=\"ok\">macAuthenticated: true</span>");
            else
                sb.Append("<span class=\"warn\">").Append(E(s.MacAuthenticated == false ? "HMAC не подтверждён" : "display-only-unverified")).Append("</span>");
            sb.Append("</td><td>").Append(s.ChangeCount).Append('/').Append(s.SkipCount).Append('/').Append(s.RefusedCount)
              .Append('/').Append(s.FailedCount).Append('/').Append(s.NotApplicableCount)
              .Append("</td><td>").Append(s.HasRevertSteps ? "да" : "нет").Append("</td></tr>\n");
        }
        sb.Append("</tbody></table></section>\n");

        sb.Append("<section><h2>Изменения (").Append(doc.Items.Count).Append(")</h2>\n");
        foreach (var session in doc.Sessions)
        {
            var items = doc.Items.Where(i => i.SessionId == session.SessionId).ToArray();
            sb.Append("<details><summary>Сессия ").Append(E(session.SessionId.ToString()[..8])).Append(" — записей: ")
              .Append(items.Length).Append("</summary><table><thead><tr><th>Тип</th><th>Цель</th><th>Статус</th><th>Детали</th><th>До</th><th>После</th></tr></thead><tbody>\n");
            foreach (var item in items)
            {
                sb.Append("<tr><td>").Append(E(item.Kind)).Append("</td><td>").Append(E(item.Target))
                  .Append("</td><td>").Append(E(item.StatusText)).Append("</td><td>").Append(E(item.Detail))
                  .Append("</td><td>").Append(E(item.BeforeSummary)).Append("</td><td>").Append(E(item.AfterSummary)).Append("</td></tr>\n");
            }
            sb.Append("</tbody></table></details>\n");
        }
        sb.Append("</section>\n");

        sb.Append("<footer class=\"card\"><h2>Что доказывает этот файл</h2>")
          .Append("<p>SHA-256 дайджест подтверждает целостность самого файла чека относительно приложенного файла <code>.sha256.txt</code> (или хеша, полученного по независимому каналу). ")
          .Append("Любой редактор JSON может пересчитать этот дайджет после правки файла, поэтому один лишь SHA-256 не является подписью и не доказывает авторство содержимого.</p>")
          .Append("<p>Подлинность записей журнала доказывается только <strong>HMAC подписи сессии журнала</strong>, проверенной повышающим привилегии агентом OptiBox на исходной машине с доступом к машинному ключу <code>journal.key</code> (отметка <code>macAuthenticated</code> = true и <code>checkedByAgent</code>). ")
          .Append("Отметка <code>display-only-unverified</code> означает, что такая проверка при экспорте не была выполнена. Настоящий отчёт не обещает автоматический откат: для отката всегда перепроверяется живое состояние системы.</p></footer>\n")
          .Append("</body></html>\n");
        return sb.ToString();
    }
}

public sealed record ProofVerificationResult(bool StructureValid, bool HashMatches, string Sha256Hex,
    int SessionCount, int ItemCount, string[] Errors)
{
    public bool Ok => StructureValid && HashMatches;
}

public static class ProofReportVerifier
{
    public const long MaxReportBytes = 10L * 1024 * 1024;

    public static ProofVerificationResult VerifyLocal(string jsonPath, string? expectedSha256Hex = null,
        string? sidecarSha256Path = null) =>
        VerifyLocalCore(jsonPath, expectedSha256Hex, sidecarSha256Path, MaxReportBytes);

    internal static ProofVerificationResult VerifyLocalCore(string? jsonPath, string? expectedSha256Hex,
        string? sidecarSha256Path, long maxBytes)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(jsonPath) || !Path.IsPathFullyQualified(jsonPath))
            return new(false, false, "", 0, 0, [Loc.Tr("Путь к файлу чека должен быть абсолютным.")]);

        var full = Path.GetFullPath(jsonPath);
        if (!full.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            errors.Add(Loc.Tr("Файл чека должен иметь расширение .json."));
        if (!File.Exists(full))
            return new(false, false, "", 0, 0, [Loc.Tr("Файл чека не найден.")]);
        if (SafeFileOps.IsReparsePoint(full))
            return new(false, false, "", 0, 0, [Loc.Tr("Файл чека является ссылкой (reparse point) — отклонён.")]);

        try
        {
            var info = new FileInfo(full);
            if (info.Length <= 0 || info.Length > maxBytes)
                return new(false, false, "", 0, 0, [Loc.Tr($"Размер файла чека превышает допустимый лимит ({maxBytes} байт) или равен нулю.")]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(false, false, "", 0, 0, [Loc.Tr("Не удалось прочитать размер файла чека.")]);
        }

        byte[] bytes;
        try
        {
            using var fs = SafeFileOps.OpenLocalRead(full);
            using var ms = new MemoryStream();
            fs.CopyTo(ms);
            bytes = ms.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(false, false, "", 0, 0, [Loc.Tr("Файл чека не удалось безопасно прочитать.")]);
        }

        var shaHex = Convert.ToHexString(SHA256.HashData(bytes));
        ProofReportDocument? doc;
        try
        {
            doc = JsonSerializer.Deserialize<ProofReportDocument>(bytes, ProofJson.StrictRead);
        }
        catch (JsonException)
        {
            return new(false, false, shaHex, 0, 0, [Loc.Tr("JSON чека повреждён или содержит неизвестные/неверные поля по строгой схеме.")]);
        }

        var structureValid = ValidateStructure(doc, errors, out var sessionCount, out var itemCount);
        var expectedHex = expectedSha256Hex;
        string? hashMismatchError = null;

        if (expectedHex is null)
        {
            var sidecar = sidecarSha256Path ?? AutoSidecarPath(full);
            if (!string.IsNullOrWhiteSpace(sidecar) && File.Exists(sidecar))
            {
                if (SafeFileOps.IsReparsePoint(sidecar))
                {
                    hashMismatchError = Loc.Tr("Sidecar .sha256.txt является ссылкой — хеш не доверяется.");
                    expectedHex = "";
                }
                else
                {
                    try
                    {
                        using var sfs = SafeFileOps.OpenLocalRead(sidecar);
                        using var sr = new StreamReader(sfs, Encoding.UTF8, true, 256, true);
                        var line = sr.ReadLine() ?? "";
                        expectedHex = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        hashMismatchError = Loc.Tr("Не удалось прочитать приложенный .sha256.txt.");
                    }
                }
            }
        }

        bool hashMatches;
        if (hashMismatchError is not null)
        {
            hashMatches = false;
            errors.Add(hashMismatchError);
        }
        else if (string.IsNullOrWhiteSpace(expectedHex))
        {
            hashMatches = false;
            errors.Add(Loc.Tr("Не передан ожидаемый SHA-256 и рядом не найден приложенный .sha256.txt — целостность файла подтвердить нечем."));
        }
        else if (!IsHex64(expectedHex.Trim()))
        {
            hashMatches = false;
            errors.Add(Loc.Tr("Строка ожидаемого SHA-256 должна состоять ровно из 64 hex-символов."));
        }
        else
        {
            var actual = Convert.FromHexString(shaHex);
            var expected = Convert.FromHexString(expectedHex.Trim());
            hashMatches = CryptographicOperations.FixedTimeEquals(actual, expected);
            if (!hashMatches) errors.Add(Loc.Tr("SHA-256 файла чека не совпадает с ожидаемым хешем — файл изменён или подменён."));
        }

        return new ProofVerificationResult(structureValid, hashMatches, shaHex, sessionCount, itemCount, errors.ToArray());
    }

    private static string AutoSidecarPath(string jsonFullPath)
    {
        var dir = Path.GetDirectoryName(jsonFullPath)!;
        var name = Path.GetFileName(jsonFullPath);
        var stem = name.EndsWith(".proof.json", StringComparison.OrdinalIgnoreCase)
            ? name[..^11]
            : Path.GetFileNameWithoutExtension(name);
        return Path.Combine(dir, stem + ".sha256.txt");
    }

    public static bool IsHex64(string? s) =>
        s is { Length: 64 } && s.All(c => c is >= '0' and <= '9' || c is >= 'a' and <= 'f' || c is >= 'A' and <= 'F');

    private static bool ValidateStructure(ProofReportDocument? doc, List<string> errors, out int sessionCount, out int itemCount)
    {
        sessionCount = doc?.Sessions?.Count ?? 0;
        itemCount = doc?.Items?.Count ?? 0;
        if (doc is null) { errors.Add("document-null"); return false; }

        var ok = true;
        void Fail(string msg) { ok = false; errors.Add(msg); }

        if (doc.SchemaVersion != 1) Fail(Loc.Tr("Неподдерживаемая SchemaVersion чека (ожидается 1)."));
        if (!string.Equals(doc.ReportKind, "OptiBox.ProofReport", StringComparison.Ordinal)) Fail(Loc.Tr("Неверное значение ReportKind."));
        if (doc.CreatedUtc == default || doc.CreatedUtc > DateTime.UtcNow.AddDays(1)) Fail(Loc.Tr("Дата создания чека отсутствует или находится далеко в будущем."));
        if (doc.JournalIntegrity is null) Fail(Loc.Tr("В чеке отсутствует раздел journalIntegrity."));
        if (doc.Sessions is null || doc.Items is null) { Fail(Loc.Tr("Разделы sessions/items отсутствуют.")); return false; }
        if (itemCount > 200_000 || sessionCount > 64_000) Fail(Loc.Tr("Слишком большое число сессий или записей в чеке."));

        var ids = new HashSet<Guid>();
        foreach (var s in doc.Sessions)
        {
            if (s is null || s.SessionId == Guid.Empty || !ids.Add(s.SessionId))
            { Fail(Loc.Tr("Найден пустой или повторяющийся SessionId сессии.")); continue; }
            if (s.StartedUtc > DateTime.UtcNow.AddDays(1) || s.LastWriteUtc > DateTime.UtcNow.AddDays(1))
                Fail(Loc.Tr("Дата сессии находится далеко в будущем."));
        }
        foreach (var item in doc.Items)
        {
            if (item is null || !ids.Contains(item.SessionId))
            { Fail(Loc.Tr("В items есть запись-сирота с SessionId, которого нет в sessions.")); break; }
        }
        return ok;
    }
}
