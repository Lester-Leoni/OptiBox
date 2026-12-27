using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Wc.Core.Platform;

namespace Wc.Core.Systems;

// ---------------- F5: Disk Insight v2 (file-type breakdown + top-100 largest files) ----------------

public sealed record DiskCategoryTotal(string Category, int Files, long Bytes);

public sealed record LargeFileRow(string Path, long Bytes, DateTime LastWriteUtc, string Category);

public sealed record DiskInsightResult(
    IReadOnlyList<DiskCategoryTotal> Categories,
    IReadOnlyList<LargeFileRow> LargestFiles,
    int FilesVisited,
    long TotalBytes,
    bool Truncated)
{
    public int Unreadable { get; init; }
}

/// <summary>F5: single-pass, recall-free, reparse-safe disk breakdown by file type and top-100
/// largest files with optional age filter. Never opens file streams (metadata only).</summary>
public static class DiskInsightService
{
    public const int MaxFiles = 300_000;
    public const int TopLimit = 100;

    private static readonly Dictionary<string, string> ExtToCategory = new(StringComparer.OrdinalIgnoreCase)
    {
        [".mp4"] = "Видео", [".mkv"] = "Видео", [".avi"] = "Видео", [".mov"] = "Видео", [".wmv"] = "Видео", [".webm"] = "Видео",
        [".zip"] = "Архивы", [".7z"] = "Архивы", [".rar"] = "Архивы", [".tar"] = "Архивы", [".gz"] = "Архивы", [".xz"] = "Архивы",
        [".iso"] = "Образы", [".vhdx"] = "Образы", [".vhd"] = "Образы", [".img"] = "Образы", [".wim"] = "Образы", [".esd"] = "Образы",
        [".exe"] = "Установщики и ПО", [".msi"] = "Установщики и ПО", [".msix"] = "Установщики и ПО", [".appx"] = "Установщики и ПО", [".dll"] = "Установщики и ПО",
        [".jpg"] = "Изображения", [".jpeg"] = "Изображения", [".png"] = "Изображения", [".webp"] = "Изображения", [".bmp"] = "Изображения", [".raw"] = "Изображения", [".psd"] = "Изображения",
        [".mp3"] = "Аудио", [".flac"] = "Аудио", [".wav"] = "Аудио", [".ogg"] = "Аудио", [".m4a"] = "Аудио",
        [".pdf"] = "Документы", [".docx"] = "Документы", [".xlsx"] = "Документы", [".pptx"] = "Документы", [".txt"] = "Документы", [".md"] = "Документы",
        [".log"] = "Логи и дампы", [".etl"] = "Логи и дампы", [".dmp"] = "Логи и дампы", [".evtx"] = "Логи и дампы",
        [".cs"] = "Код", [".ts"] = "Код", [".js"] = "Код", [".py"] = "Код", [".cpp"] = "Код", [".rs"] = "Код", [".go"] = "Код", [".json"] = "Код", [".xml"] = "Код",
    };

    public static string CategorizeExtension(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return "Прочее";
        var ext = Path.GetExtension(fileName);
        return !string.IsNullOrEmpty(ext) && ExtToCategory.TryGetValue(ext, out var cat) ? cat : "Прочее";
    }

    public static DiskInsightResult Scan(string rootPath, int minAgeDays = 0, CancellationToken ct = default) =>
        ScanCore(rootPath, minAgeDays, ct, MaxFiles);

    internal static DiskInsightResult ScanCore(string rootPath, int minAgeDays, CancellationToken ct, int limit)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || !Path.IsPathFullyQualified(rootPath)
            || !Directory.Exists(rootPath) || SafeFileOps.IsReparsePoint(rootPath))
            return new([], [], 0, 0, false) { Unreadable = 1 };

        var cutoffUtc = minAgeDays > 0 ? DateTime.UtcNow.AddDays(-minAgeDays) : (DateTime?)null;
        var categories = new Dictionary<string, (int Files, long Bytes)>(StringComparer.Ordinal);
        var top = new List<LargeFileRow>(TopLimit + 1);
        var visited = 0;
        long totalBytes = 0;
        var truncated = false;
        var unreadable = 0;

        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint | SafeFileOps.RemoteContentAttributes,
            ReturnSpecialDirectories = false,
        };

        var stack = new Stack<string>();
        stack.Push(Path.GetFullPath(rootPath));
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            try
            {
                foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", opts))
                {
                    if ((visited & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
                    if ((entry.Attributes & (FileAttributes.ReparsePoint | SafeFileOps.RemoteContentAttributes)) != 0) continue;
                    if (entry is DirectoryInfo d)
                    {
                        if (d.Name.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase)
                            || d.Name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase)) continue;
                        stack.Push(d.FullName);
                        continue;
                    }
                    if (entry is not FileInfo fi) continue;
                    if (visited >= limit) { truncated = true; break; }
                    long len;
                    DateTime mtime;
                    try { len = fi.Length; mtime = fi.LastWriteTimeUtc; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { unreadable++; continue; }
                    visited++;
                    if (cutoffUtc is { } c && mtime > c) continue;

                    var cat = CategorizeExtension(fi.Name);
                    totalBytes += len;
                    if (categories.TryGetValue(cat, out var cur)) categories[cat] = (cur.Files + 1, cur.Bytes + len);
                    else categories[cat] = (1, len);

                    if (len > 0 && (top.Count < TopLimit || len > top[^1].Bytes))
                    {
                        var row = new LargeFileRow(fi.FullName, len, mtime, cat);
                        var pos = 0;
                        while (pos < top.Count && top[pos].Bytes >= len) pos++;
                        top.Insert(pos, row);
                        if (top.Count > TopLimit) top.RemoveAt(top.Count - 1);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { unreadable++; }
            if (truncated) break;
        }

        var catList = categories
            .Select(kv => new DiskCategoryTotal(Loc.Tr(kv.Key), kv.Value.Files, kv.Value.Bytes))
            .OrderByDescending(x => x.Bytes)
            .ToArray();
        return new DiskInsightResult(catList, top.ToArray(), visited, totalBytes, truncated) { Unreadable = unreadable };
    }
}

// ---------------- F8: Boot performance diagnostics (Event ID 100 & 101-110) ----------------

public sealed record BootSlowItem(int EventId, string Name, int DegradationTimeMs);

public sealed record BootPerformanceSnapshot(
    DateTime? LastBootUtc,
    int? BootTimeMs,
    int? MainPathBootTimeMs,
    int? BootPostBootTimeMs,
    IReadOnlyList<BootSlowItem> SlowItems,
    string? Error);

/// <summary>F8: reads Windows boot duration metrics from Diagnostics-Performance/Operational
/// (Event ID 100 + degradation events 101-110) to measure real before/after startup impact.</summary>
public static class BootPerformanceService
{
    private const string Script = """
        $err = $null
        $boot = $null
        $slow = @()
        try {
          $ev100 = Get-WinEvent -FilterHashtable @{ LogName = 'Microsoft-Windows-Diagnostics-Performance/Operational'; Id = 100 } -MaxEvents 1 -ErrorAction Stop
          if ($null -ne $ev100) {
            [xml]$x = $ev100.ToXml()
            $data = @{}
            foreach ($d in $x.Event.EventData.Data) { $data[$d.Name] = $d.'#text' }
            $boot = [pscustomobject]@{
              TimeUtc = $ev100.TimeCreated.ToUniversalTime().ToString('o')
              BootTime = $data['BootTime']
              MainPathBootTime = $data['MainPathBootTime']
              BootPostBootTime = $data['BootPostBootTime']
            }
          }
          $degs = @(Get-WinEvent -FilterHashtable @{ LogName = 'Microsoft-Windows-Diagnostics-Performance/Operational'; Id = 101..110 } -MaxEvents 15 -ErrorAction SilentlyContinue)
          foreach ($ev in $degs) {
            [xml]$dx = $ev.ToXml()
            $dd = @{}
            foreach ($d in $dx.Event.EventData.Data) { $dd[$d.Name] = $d.'#text' }
            $nm = if ($dd['FriendlyName']) { $dd['FriendlyName'] } elseif ($dd['Name']) { $dd['Name'] } else { '' }
            $slow += [pscustomobject]@{ Id = [int]$ev.Id; Name = [string]$nm; TimeMs = $dd['TotalTime'] }
          }
        } catch { $err = $_.Exception.Message }
        ConvertTo-Json -InputObject ([pscustomobject]@{ Boot = $boot; Slow = @($slow); Error = $err }) -Compress -Depth 4
        """;

    public static BootPerformanceSnapshot Read() =>
        ParseJson(PowerShellProbe.RunJson(Script, 20_000));

    public static BootPerformanceSnapshot ParseJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new(null, null, null, null, [], Loc.Tr("Журнал Diagnostics-Performance недоступен."));
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
            string? err = root.TryGetProperty("Error", out var eEl) && eEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(eEl.GetString())
                ? eEl.GetString() : null;
            DateTime? bootUtc = null;
            int? bootMs = null, mainMs = null, postMs = null;
            if (root.TryGetProperty("Boot", out var bEl) && bEl.ValueKind == JsonValueKind.Object)
            {
                if (bEl.TryGetProperty("TimeUtc", out var tEl) && tEl.ValueKind == JsonValueKind.String
                    && DateTime.TryParse(tEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt))
                    bootUtc = dt;
                bootMs = ReadNullableInt(bEl, "BootTime");
                mainMs = ReadNullableInt(bEl, "MainPathBootTime");
                postMs = ReadNullableInt(bEl, "BootPostBootTime");
            }
            var slow = new List<BootSlowItem>();
            if (root.TryGetProperty("Slow", out var sEl) && sEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in sEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var id = ReadNullableInt(item, "Id") ?? 0;
                    var name = item.TryGetProperty("Name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() ?? "" : "";
                    var ms = ReadNullableInt(item, "TimeMs") ?? 0;
                    if (!string.IsNullOrWhiteSpace(name) && ms > 0) slow.Add(new BootSlowItem(id, name, ms));
                }
            }
            if (bootMs is null && err is null) err = Loc.Tr("Не удалось разобрать метрики загрузки Windows.");
            return new(bootUtc, bootMs, mainMs, postMs,
                slow.OrderByDescending(x => x.DegradationTimeMs).Take(10).ToArray(), err);
        }
        catch (JsonException)
        {
            return new(null, null, null, null, [], Loc.Tr("Не удалось разобрать метрики загрузки Windows."));
        }
    }

    private static int? ReadNullableInt(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var p)) return null;
        if (p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var n)) return n;
        if (p.ValueKind == JsonValueKind.String && int.TryParse(p.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)) return s;
        return null;
    }
}

// ---------------- F13: Smart Clean cache threshold alert evaluator ----------------

public static class CacheThresholdEvaluator
{
    public static readonly TimeSpan DefaultCooldown = TimeSpan.FromHours(12);

    /// <summary>Pure notification-only evaluator (never deletes files). Returns true when cache
    /// exceeds the configured threshold (MB) and the cooldown period has elapsed.</summary>
    public static bool ShouldNotify(long cacheBytes, int thresholdMb, DateTime? lastNotifiedUtc, DateTime nowUtc,
        TimeSpan? cooldown = null)
    {
        if (thresholdMb <= 0 || cacheBytes <= 0) return false;
        var limitBytes = thresholdMb * 1024L * 1024L;
        if (cacheBytes < limitBytes) return false;
        var cd = cooldown ?? DefaultCooldown;
        return lastNotifiedUtc is null || nowUtc - lastNotifiedUtc.Value >= cd;
    }
}

// ---------------- F15: Safe OneDrive detection & pre-removal check ----------------

public sealed record OneDriveStatus(
    bool Installed,
    bool Running,
    string? ExePath,
    int RegisteredSyncRoots,
    bool HasCloudItemsWarning,
    string Detail);

/// <summary>F15: read-only OneDrive status check using CloudFootprintAnalyzer so the user is
/// explicitly warned about local/cloud-only files before uninstalling OneDrive via Windows Settings.</summary>
public static class OneDriveStatusService
{
    public static OneDriveStatus Read()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var candidates = new[]
        {
            Path.Combine(local, @"Microsoft\OneDrive\OneDrive.exe"),
            Path.Combine(pf, @"Microsoft OneDrive\OneDrive.exe"),
        };
        var exe = candidates.FirstOrDefault(p => File.Exists(p) && !SafeFileOps.IsReparsePoint(p));
        var procs = Process.GetProcessesByName("OneDrive");
        bool running;
        try { running = procs.Length > 0; }
        finally { foreach (var p in procs) p.Dispose(); }

        var roots = CloudFootprintAnalyzer.ReadRegisteredSyncRoots()
            .Where(r => r.Path.Contains("OneDrive", StringComparison.OrdinalIgnoreCase)
                || r.ProviderId.Contains("OneDrive", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var samples = roots.Select(r => CloudFootprintAnalyzer.SampleCloudAttributes(r.Path, 2000)).ToArray();
        var hasWarning = samples.Contains(CloudFootprintAnalyzer.CloudSample.Found);
        var detail = exe is null && !running && roots.Length == 0
            ? Loc.Tr("OneDrive не обнаружен.")
            : hasWarning
                ? Loc.Tr("Обнаружены облачные файлы. Перед удалением OneDrive проверьте синхронизацию и локальные копии.")
                : samples.Length == 0 || samples.Contains(CloudFootprintAnalyzer.CloudSample.Incomplete)
                    ? Loc.Tr("Проверка папок OneDrive неполная. Проверьте синхронизацию вручную.")
                    : Loc.Tr("В выборке нет признаков облачных файлов. Перед удалением проверьте синхронизацию.");
        return new OneDriveStatus(exe is not null || running || roots.Length > 0, running, exe, roots.Length, hasWarning, detail);
    }
}
