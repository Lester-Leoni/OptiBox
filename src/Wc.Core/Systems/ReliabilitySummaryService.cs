using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Wc.Core.Systems;

public sealed record ReliabilityEventRow(DateTime TimeCreatedUtc, int Id, string ProviderName, int Level, string Message);

public sealed record ReliabilitySummary(int EventCount, int CriticalCount, int BugCheckCount,
    IReadOnlyList<ReliabilityEventRow> TopEvents, string[] BugCheckCodes,
    int? RecentMinidumpCount, long? RecentMinidumpBytes, bool MinidumpFolderAccessible,
    bool Truncated, string? QueryError);

public enum ReliabilityCategory
{
    General,
    BugCheck,
    HardwareSuspect,
    UnexpectedShutdown,
    StorageSuspect,
}

public sealed record ReliabilityEventGroup(string ProviderName, int Id, ReliabilityCategory Category,
    string BugCheckCode, int Count, DateTime LastSeenUtc, string Explanation);

/// <summary>Plan v3 S9: our own neutral triage classifier for System log errors. It never claims
/// certainty about root cause and never downloads symbols or analyzes kernel dumps.</summary>
public static class ReliabilityClassifier
{
    private static readonly Regex HexCodeRegex = new(@"\b0x[0-9A-Fa-f]{1,8}\b", RegexOptions.CultureInvariant);

    public static string[] ExtractBugCheckCodes(string? message, int maxCodes = 2)
    {
        if (string.IsNullOrEmpty(message)) return [];
        var list = new List<string>();
        foreach (Match m in HexCodeRegex.Matches(message))
        {
            var hex = m.Value.Length > 2 ? "0x" + m.Value[2..].ToUpperInvariant() : m.Value;
            if (!list.Contains(hex, StringComparer.OrdinalIgnoreCase)) list.Add(hex);
            if (list.Count >= maxCodes) break;
        }
        return list.ToArray();
    }

    public static ReliabilityCategory Classify(string? providerName, int eventId, string? message)
    {
        var p = providerName ?? "";
        if (p.Contains("BugCheck", StringComparison.OrdinalIgnoreCase) || eventId == 1001)
            return ReliabilityCategory.BugCheck;
        if (p.Contains("WHEA", StringComparison.OrdinalIgnoreCase)) return ReliabilityCategory.HardwareSuspect;
        if (p.Contains("Kernel-Power", StringComparison.OrdinalIgnoreCase) && eventId == 41)
            return ReliabilityCategory.UnexpectedShutdown;
        if (p.Contains("disk", StringComparison.OrdinalIgnoreCase) || p.Contains("Ntfs", StringComparison.OrdinalIgnoreCase)
            || p.Contains("storahci", StringComparison.OrdinalIgnoreCase) || p.Contains("stornvme", StringComparison.OrdinalIgnoreCase))
            return ReliabilityCategory.StorageSuspect;
        return ReliabilityCategory.General;
    }

    public static string Explain(ReliabilityCategory category) => category switch
    {
        ReliabilityCategory.BugCheck => Loc.Tr("Синий экран / BugCheck (по коду ошибки можно уточнить причину специалисту)."),
        ReliabilityCategory.HardwareSuspect => Loc.Tr("Аппаратные сбои WHEA (частый признак — разгон, память, ЦП или охлаждение)."),
        ReliabilityCategory.UnexpectedShutdown => Loc.Tr("Некорректное завершение питания (питание/БП/кнопка или последствие BSOD — не всегда виновата ОС)."),
        ReliabilityCategory.StorageSuspect => Loc.Tr("Сбои ввода-вывода диска (частый признак для проверки SMART/кабеля в паспорте накопителей)."),
        _ => Loc.Tr("Системное событие уровня ошибки/критическое — см. исходник и текст в Просмотре событий."),
    };

    public static IReadOnlyList<ReliabilityEventGroup> GroupTopEvents(IEnumerable<ReliabilityEventRow>? events)
    {
        var groups = new Dictionary<string, ReliabilityEventGroup>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in events ?? [])
        {
            if (e is null) continue;
            var cat = Classify(e.ProviderName, e.Id, e.Message);
            var code = cat == ReliabilityCategory.BugCheck ? string.Join(",", ExtractBugCheckCodes(e.Message)) : "";
            var key = $"{e.ProviderName}|{e.Id}|{(int)cat}|{code}";
            if (groups.TryGetValue(key, out var g))
            {
                groups[key] = g with
                {
                    Count = g.Count + 1,
                    LastSeenUtc = e.TimeCreatedUtc > g.LastSeenUtc ? e.TimeCreatedUtc : g.LastSeenUtc,
                };
            }
            else
            {
                groups[key] = new ReliabilityEventGroup(e.ProviderName, e.Id, cat, code, 1, e.TimeCreatedUtc, Explain(cat));
            }
        }
        return groups.Values.OrderByDescending(g => g.Count).ThenByDescending(g => g.LastSeenUtc).ToArray();
    }
}

public static class ReliabilitySummaryService
{
    private const string Script = """
        $evErr = $null
        $events = @()
        try {
          $raw = @(Get-WinEvent -FilterHashtable @{ LogName = 'System'; StartTime = (Get-Date).AddDays(-7); Level = 1,2 } -MaxEvents 201 -ErrorAction SilentlyContinue)
          foreach ($e in $raw) {
            $msg = ''
            if ($null -ne $e.Message) { $msg = ($e.Message -replace '\s+', ' '); if ($msg.Length -gt 240) { $msg = $msg.Substring(0, 240) } }
            $tc = $null
            try { $tc = $e.TimeCreated.ToUniversalTime().ToString('o') } catch { $tc = '' }
            $events += [pscustomobject]@{ TimeCreated = $tc; Id = [int]$e.Id; ProviderName = [string]$e.ProviderName; Level = [int]$e.Level; Message = $msg }
          }
        } catch { $evErr = $_.Exception.Message }

        $dumpDir = Join-Path $env:SystemRoot 'Minidump'
        $dumpAccessible = $false
        $dumpCount = $null
        $dumpBytes = $null
        $lastDump = $null
        try {
          if (Test-Path -LiteralPath $dumpDir -PathType Container -ErrorAction Stop) {
            $items = @(Get-ChildItem -LiteralPath $dumpDir -Filter *.dmp -File -ErrorAction Stop | Where-Object { $_.LastWriteTime -ge (Get-Date).AddDays(-7) })
            $dumpAccessible = $true
            $dumpCount = $items.Count
            $sum = ($items | Measure-Object Length -Sum).Sum
            $dumpBytes = if ($null -eq $sum) { 0 } else { [long]$sum }
            $top = $items | Sort-Object LastWriteTime -Descending | Select-Object -First 1
            if ($null -ne $top) { $lastDump = $top.LastWriteTime.ToUniversalTime().ToString('o') }
          } else {
            # On a healthy system without prior BSODs the Minidump folder simply does not exist.
            $dumpAccessible = $true
            $dumpCount = 0
            $dumpBytes = 0
          }
        } catch { $dumpAccessible = $false; $dumpCount = $null; $dumpBytes = $null; $lastDump = $null }

        ConvertTo-Json -InputObject ([pscustomobject]@{ Events = @($events); DumpCount = $dumpCount; DumpBytes = $dumpBytes; DumpFolderAccessible = $dumpAccessible; LastDumpUtc = $lastDump; EventQueryNote = $evErr }) -Compress -Depth 4
        """;

    public static ReliabilitySummary Read() =>
        ParseReliabilityJson(PowerShellProbe.RunJson(Script, 30_000));

    public static string MinidumpFolderPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Minidump");

    public static ReliabilitySummary ParseReliabilityJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Empty(Loc.Tr("Провайдер журнала событий не вернул данные (таймаут или ошибка PS)."));
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var rawEvents = new List<JsonElement>();
            var dumpAccessible = false;
            long? dumpCount = null;
            long? dumpBytes = null;
            string? queryError = null;

            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("Events", out var evEl))
                {
                    if (evEl.ValueKind == JsonValueKind.Array) { foreach (var item in evEl.EnumerateArray()) rawEvents.Add(item); }
                    else if (evEl.ValueKind == JsonValueKind.Object) rawEvents.Add(evEl);
                }
                if (root.TryGetProperty("DumpFolderAccessible", out var da) && da.ValueKind == JsonValueKind.True) dumpAccessible = true;
                if (TryReadLong(root, out var dc, "DumpCount")) dumpCount = dc;
                if (TryReadLong(root, out var db, "DumpBytes")) dumpBytes = db;
                if (root.TryGetProperty("EventQueryNote", out var eq) && eq.ValueKind == JsonValueKind.String)
                    queryError = string.IsNullOrWhiteSpace(eq.GetString()) ? null : eq.GetString();
            }
            else if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in root.EnumerateArray()) rawEvents.Add(item);
            }

            var rows = new List<ReliabilityEventRow>();
            foreach (var el in rawEvents)
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var id = ReadIntOr(el, "Id", 0);
                var lvl = ReadIntOr(el, "Level", 2);
                DateTime tc = DateTime.MinValue;
                if (el.TryGetProperty("TimeCreated", out var tce) && tce.ValueKind == JsonValueKind.String)
                    DateTime.TryParse(tce.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out tc);
                var provider = ReadStr(el, "ProviderName");
                var msg = ReadStr(el, "Message");
                rows.Add(new ReliabilityEventRow(tc, id, provider, lvl, msg));
            }
            // Dedup guard for local variables used in out-ternary above

            var truncated = rows.Count > 200;
            var capped = rows.OrderByDescending(r => r.TimeCreatedUtc).Take(200).ToArray();
            var critical = capped.Count(r => r.Level == 1);
            var bugChecks = capped.Count(r => ReliabilityClassifier.Classify(r.ProviderName, r.Id, r.Message) == ReliabilityCategory.BugCheck);
            var codes = capped.Where(r => ReliabilityClassifier.Classify(r.ProviderName, r.Id, r.Message) == ReliabilityCategory.BugCheck)
                .SelectMany(r => ReliabilityClassifier.ExtractBugCheckCodes(r.Message))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToArray();

            int? outDumpCount = dumpAccessible ? (dumpCount.HasValue ? (int)Math.Clamp(dumpCount.Value, 0, int.MaxValue) : 0) : null;
            long? outDumpBytes = dumpAccessible ? (dumpBytes ?? 0) : null;

            return new ReliabilitySummary(capped.Length, critical, bugChecks, capped, codes,
                outDumpCount, outDumpBytes, dumpAccessible, truncated, queryError);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return Empty(Loc.Tr("Не удалось разобрать ответ журнала событий (некорректный JSON)."));
        }
    }

    private static int ReadIntOr(JsonElement e, string name, int fallback)
    {
        if (!e.TryGetProperty(name, out var p)) return fallback;
        if (p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var n)) return n;
        if (p.ValueKind == JsonValueKind.String && int.TryParse(p.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)) return s;
        return fallback;
    }

    private static bool TryReadLong(JsonElement e, out long value, string name)
    {
        value = 0;
        if (!e.TryGetProperty(name, out var p)) return false;
        if (p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out value)) return true;
        if (p.ValueKind == JsonValueKind.String && long.TryParse(p.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return true;
        value = 0;
        return false;
    }

    private static string ReadStr(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var p)) return "";
        return p.ValueKind == JsonValueKind.String ? (p.GetString() ?? "") : p.GetRawText();
    }

    private static ReliabilitySummary Empty(string err) =>
        new(0, 0, 0, [], [], null, null, false, false, err);
}
