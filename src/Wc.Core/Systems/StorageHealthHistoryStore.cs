using System.Text.Json;
using Wc.Core.Platform;

namespace Wc.Core.Systems;

public sealed record StorageHealthHistoryPoint(DateTime Utc, string DiskKey, double? Wear, double? TempC);

/// <summary>Plan v3 S4: daily local wear/temperature history. One point per disk per 20 hours,
/// JSONL via SafeFileOps (reparse/hardlink checks + size rotation). Reads only the last 512 KB tail
/// and skips partially written/corrupt lines. All testable time is passed explicitly.</summary>
public sealed class StorageHealthHistoryStore
{
    public const int MaxDepthTailBytes = 512 * 1024;
    public static readonly TimeSpan MinInterval = TimeSpan.FromHours(20);

    private readonly string _path;
    private readonly long _maxBytes;

    public StorageHealthHistoryStore(string? pathOverride = null, long maxFileBytes = 1_000_000)
    {
        _path = pathOverride ?? Path.Combine(WcPaths.LogDir(), "storage-health-history.jsonl");
        _maxBytes = Math.Max(2048, maxFileBytes);
    }

    public string FilePath => _path;

    public static string BuildDiskKey(StorageHealthRow row)
    {
        var serial = (row.SerialNumber ?? "").Trim();
        var validSerial = serial.Length >= 4 && serial.Any(c => c != '0') && serial != "?";
        return validSerial
            ? "SN:" + serial
            : $"NAME:{row.PhysicalDiskName}|SIZE:{row.SizeBytes}";
    }

    public int Append(IEnumerable<StorageHealthHistoryPoint>? points, DateTime utcNow)
    {
        if (points is null) return 0;
        var latestByKey = new Dictionary<string, StorageHealthHistoryPoint>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in points)
        {
            if (p is null || string.IsNullOrWhiteSpace(p.DiskKey)) continue;
            if (p.Wear is null && p.TempC is null) continue;
            var clean = p with { Utc = p.Utc == default ? utcNow : p.Utc.ToUniversalTime() };
            if (!latestByKey.TryGetValue(clean.DiskKey, out var prev) || clean.Utc >= prev.Utc)
                latestByKey[clean.DiskKey] = clean;
        }
        if (latestByKey.Count == 0) return 0;

        var existingTail = ReadAllTail();
        var lastByKey = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in existingTail)
            if (!lastByKey.TryGetValue(e.DiskKey, out var cur) || e.Utc > cur)
                lastByKey[e.DiskKey] = e.Utc;

        var toWrite = new List<StorageHealthHistoryPoint>();
        foreach (var (key, p) in latestByKey)
        {
            if (lastByKey.TryGetValue(key, out var last) && p.Utc >= last && p.Utc - last < MinInterval)
                continue; // anti-spam: not more than one point per 20 hours per disk
            toWrite.Add(p);
        }

        var written = 0;
        foreach (var p in toWrite)
        {
            SafeFileOps.AppendLineRotated(_path, JsonSerializer.Serialize(p), maxBytes: _maxBytes, keepRotated: 2);
            written++;
        }
        return written;
    }

    public IReadOnlyList<StorageHealthHistoryPoint> Read(string diskKey, int maxPoints = 60)
    {
        if (string.IsNullOrWhiteSpace(diskKey)) return [];
        var take = Math.Clamp(maxPoints, 1, 500);
        return ReadAllTail()
            .Where(p => string.Equals(p.DiskKey, diskKey, StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p.Utc)
            .TakeLast(take)
            .ToArray();
    }

    private List<StorageHealthHistoryPoint> ReadAllTail()
    {
        var result = new List<StorageHealthHistoryPoint>();
        try
        {
            if (!File.Exists(_path) || SafeFileOps.IsReparsePoint(_path)) return result;
            using var fs = SafeFileOps.OpenLocalRead(_path);
            var offset = Math.Max(0L, fs.Length - MaxDepthTailBytes);
            if (offset > 0)
            {
                fs.Seek(offset, SeekOrigin.Begin);
                // Discard the first (potentially partial) line after a mid-file seek.
                int b;
                while ((b = fs.ReadByte()) != -1 && b != '\n') { }
            }
            using var reader = new StreamReader(fs, System.Text.Encoding.UTF8, true, 4096, leaveOpen: true);
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var p = JsonSerializer.Deserialize<StorageHealthHistoryPoint>(line,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (p is not null && !string.IsNullOrWhiteSpace(p.DiskKey)) result.Add(p);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        return result;
    }
}
