using System.Globalization;
using System.Text.Json;

namespace Wc.Core.Systems;

public sealed record StorageHealthRow(
    string PhysicalDiskName,
    string FriendlyName,
    string MediaType,
    string HealthStatus,
    string OperationalStatus,
    long SizeBytes,
    string SerialNumber,
    int? DeviceId,
    double? WearPercent,
    double? TemperatureCelsius,
    double? TemperatureMaxCelsius,
    long? PowerOnHours,
    long? ReadErrorsUncorrected,
    long? WriteErrorsUncorrected,
    string UnavailableNote);

public enum StorageHealthLevel
{
    Normal,
    Warning,
    Critical,
}

public sealed record StorageHealthSummaryResult(StorageHealthLevel Level, string[] BannerTexts);

/// <summary>Plan v3 S4: read-only SSD/NVMe health passport from the built-in Windows
/// Storage PowerShell API (Get-PhysicalDisk | Get-StorageReliabilityCounter). No third-party
/// DLLs, no drivers, no silent elevation. Counters are nullable — missing data is never 0% wear.</summary>
public static class StorageHealthService
{
    private const string Script = """
        $globalErr = $null
        $pd = @(Get-PhysicalDisk -ErrorAction SilentlyContinue)
        if ($pd.Count -eq 0) { $globalErr = "Get-PhysicalDisk returned no physical disks" }
        $rows = @()
        foreach ($disk in $pd) {
          $rc = $null
          $err = $null
          try { $rc = $disk | Get-StorageReliabilityCounter -ErrorAction Stop } catch { $err = $_.Exception.Message }
          $rows += [pscustomobject]@{
            PhysicalDiskName = [string]$disk.Name
            FriendlyName = [string]$disk.FriendlyName
            MediaType = [string]$disk.MediaType
            HealthStatus = [string]$disk.HealthStatus
            OperationalStatus = ($disk.OperationalStatus -join ', ')
            SizeBytes = $disk.Size
            SerialNumber = [string]$disk.SerialNumber
            DeviceId = $disk.DeviceId
            HasReliabilityCounter = ($null -ne $rc)
            Wear = if ($null -ne $rc) { $rc.Wear } else { $null }
            Temperature = if ($null -ne $rc) { $rc.Temperature } else { $null }
            TemperatureMax = if ($null -ne $rc) { $rc.TemperatureMax } else { $null }
            PowerOnHours = if ($null -ne $rc) { $rc.PowerOnHours } else { $null }
            ReadErrorsUncorrected = if ($null -ne $rc) { $rc.ReadErrorsUncorrected } else { $null }
            WriteErrorsUncorrected = if ($null -ne $rc) { $rc.WriteErrorsUncorrected } else { $null }
            Error = $err
          }
        }
        ConvertTo-Json -InputObject ([pscustomobject]@{ Disks = @($rows); Error = $globalErr }) -Compress -Depth 4
        """;

    public static IReadOnlyList<StorageHealthRow> Read() =>
        ParseStorageHealthJson(PowerShellProbe.RunJson(Script, 35_000));

    internal static IReadOnlyList<StorageHealthRow> ParseStorageHealthJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var result = new List<StorageHealthRow>();
            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in root.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.Object) TryAddRow(el, result);
                }
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("Disks", out var disksEl))
                {
                    if (disksEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in disksEl.EnumerateArray())
                        {
                            if (el.ValueKind == JsonValueKind.Object) TryAddRow(el, result);
                        }
                    }
                    else if (disksEl.ValueKind == JsonValueKind.Object)
                    {
                        TryAddRow(disksEl, result);
                    }
                }
                else
                {
                    TryAddRow(root, result);
                }
            }
            return result;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return [];
        }
    }

    private static void TryAddRow(JsonElement el, List<StorageHealthRow> list)
    {
        try { list.Add(ParseRow(el)); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException) { }
    }

    private static StorageHealthRow ParseRow(JsonElement e)
    {
        // Support both flat script rows and a nested { rc: {...} } wrapper used by callers/tests.
        var hasRc = true;
        JsonElement counterSource = e;
        if (e.TryGetProperty("HasReliabilityCounter", out var hrc))
            hasRc = hrc.ValueKind == JsonValueKind.True;
        if (TryProp(e, out var rcProp, "rc", "Rc") && rcProp.ValueKind is JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined)
        {
            hasRc = rcProp.ValueKind == JsonValueKind.Object;
            if (hasRc) counterSource = rcProp;
        }

        var wear = hasRc && TryReadDouble(counterSource, out var w, "Wear", "WearPercent") && w is >= 0 and <= 100 ? w : (double?)null;
        var temp = hasRc && TryReadDouble(counterSource, out var t, "Temperature", "TemperatureCelsius") && IsPlausibleTemp(t) ? t : (double?)null;
        var tempMax = hasRc && TryReadDouble(counterSource, out var tm, "TemperatureMax", "TemperatureMaxCelsius") && IsPlausibleTemp(tm) ? tm : (double?)null;
        var hours = hasRc && TryReadLong(counterSource, out var h, "PowerOnHours") && h >= 0 ? h : (long?)null;
        var rErr = hasRc && TryReadLong(counterSource, out var re, "ReadErrorsUncorrected") && re >= 0 ? re : (long?)null;
        var wErr = hasRc && TryReadLong(counterSource, out var we, "WriteErrorsUncorrected") && we >= 0 ? we : (long?)null;

        var size = TryReadLong(e, out var sz, "SizeBytes", "Size") && sz > 0 ? sz : 0L;
        int? deviceId = TryReadLong(e, out var did, "DeviceId") && did is >= 0 and <= int.MaxValue ? (int)did : null;
        var note = ReadText(e, "UnavailableNote");
        var err = ReadText(e, "Error");
        if (!hasRc)
        {
            note = string.IsNullOrWhiteSpace(note)
                ? Loc.Tr("Провайдер Storage Reliability не вернул счётчики для этого накопителя (возможно, USB/RAID или политика ОС)")
                : note;
            if (!string.IsNullOrWhiteSpace(err)) note += " " + err;
        }
        else if (string.IsNullOrWhiteSpace(note) && wear is null && temp is null && tempMax is null && hours is null && rErr is null && wErr is null)
        {
            note = Loc.Tr("Счётчики здоровья недоступны через провайдер Windows (поля не вернули значений).");
        }

        return new StorageHealthRow(
            ReadText(e, "PhysicalDiskName"),
            ReadText(e, "FriendlyName"),
            ReadText(e, "MediaType"),
            ReadText(e, "HealthStatus"),
            ReadText(e, "OperationalStatus"),
            size,
            ReadText(e, "SerialNumber"),
            deviceId,
            wear,
            temp,
            tempMax,
            hours,
            rErr,
            wErr,
            note ?? "");
    }

    private static bool IsPlausibleTemp(double t) =>
        double.IsFinite(t) && t > 0 && t <= 120;

    private static bool TryProp(JsonElement e, out JsonElement value, params string[] names)
    {
        foreach (var n in names)
            if (e.TryGetProperty(n, out value)) return true;
        value = default;
        return false;
    }

    internal static bool TryReadDouble(JsonElement e, out double value, params string[] names)
    {
        value = 0;
        if (!TryProp(e, out var p, names)) return false;
        if (p.ValueKind == JsonValueKind.Number)
        {
            if (!p.TryGetDouble(out value) || !double.IsFinite(value)) { value = 0; return false; }
            return true;
        }
        if (p.ValueKind == JsonValueKind.String)
        {
            var s = p.GetString();
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value))
                return true;
        }
        value = 0;
        return false;
    }

    internal static bool TryReadLong(JsonElement e, out long value, params string[] names)
    {
        value = 0;
        if (!TryProp(e, out var p, names)) return false;
        if (p.ValueKind == JsonValueKind.Number)
        {
            if (p.TryGetInt64(out value)) return true;
            if (p.TryGetDouble(out var d) && double.IsFinite(d) && d >= long.MinValue && d < 9223372036854775808.0)
            { value = (long)d; return true; }
        }
        if (p.ValueKind == JsonValueKind.String)
        {
            var s = p.GetString();
            if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return true;
        }
        value = 0;
        return false;
    }

    private static string ReadText(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var p)) return "";
        return p.ValueKind switch
        {
            JsonValueKind.String => p.GetString() ?? "",
            JsonValueKind.Number => p.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => "",
        };
    }
}

/// <summary>Pure threshold evaluation for the storage passport (unit-testable without hardware).</summary>
public static class StorageHealthSummary
{
    public const double WearWarnPercent = 80;
    public const double WearCriticalPercent = 95;
    public const double TempWarnCelsius = 70;

    public static StorageHealthSummaryResult Evaluate(IReadOnlyList<StorageHealthRow>? rows, bool? smartPredictFailure)
    {
        var list = rows ?? [];
        var banners = new List<string>();
        var level = StorageHealthLevel.Normal;

        void Raise(StorageHealthLevel target)
        {
            if (target > level) level = target;
        }

        if (smartPredictFailure == true)
        {
            Raise(StorageHealthLevel.Critical);
            banners.Add(Loc.Tr("SMART PredictFailure: провайдер предупреждает о возможном скором отказе — срочно сделайте резервную копию данных."));
        }

        foreach (var r in list)
        {
            var name = string.IsNullOrWhiteSpace(r.FriendlyName) ? r.PhysicalDiskName : r.FriendlyName;
            if (string.Equals(r.HealthStatus, "Unhealthy", StringComparison.OrdinalIgnoreCase))
            {
                Raise(StorageHealthLevel.Critical);
                banners.Add(Loc.Tr($"Накопитель «{name}»: статус здоровья Unhealthy — срочно сделайте резервную копию."));
            }
            else if (string.Equals(r.HealthStatus, "Warning", StringComparison.OrdinalIgnoreCase))
            {
                Raise(StorageHealthLevel.Warning);
            }

            if (r.WearPercent is { } w)
            {
                if (w >= WearCriticalPercent)
                {
                    Raise(StorageHealthLevel.Critical);
                    banners.Add(Loc.Tr($"Накопитель «{name}»: израсходованный ресурс {w:F0}% (критический порог {WearCriticalPercent}%) — проверьте резервную копию."));
                }
                else if (w >= WearWarnPercent)
                {
                    Raise(StorageHealthLevel.Warning);
                    banners.Add(Loc.Tr($"Накопитель «{name}»: износ ресурса {w:F0}% (порог {WearWarnPercent}%) — следите за состоянием."));
                }
            }

            if (r.TemperatureCelsius is { } t && t >= TempWarnCelsius)
            {
                Raise(StorageHealthLevel.Warning);
                banners.Add(Loc.Tr($"Высокая температура накопителя «{name}»: {t:F0} °C — проверьте охлаждение."));
            }

            if ((r.ReadErrorsUncorrected ?? 0) > 0 || (r.WriteErrorsUncorrected ?? 0) > 0)
            {
                Raise(StorageHealthLevel.Warning);
                banners.Add(Loc.Tr($"Накопитель «{name}»: обнаружены неисправимые ошибки чтения/записи ({r.ReadErrorsUncorrected ?? 0}/{r.WriteErrorsUncorrected ?? 0}) — проверьте резервную копию."));
            }
        }

        if (list.Count == 0 && banners.Count == 0)
            banners.Add(Loc.Tr("Список физических накопителей через Get-PhysicalDisk получить не удалось."));

        return new StorageHealthSummaryResult(level, banners.ToArray());
    }

    public static string FormatMediaType(string? mediaType) => mediaType?.Trim() switch
    {
        "3" or "HDD" => "HDD",
        "4" or "SSD" => "SSD",
        "5" or "SCM" => "SCM",
        _ => string.IsNullOrWhiteSpace(mediaType) ? Loc.Tr("н/д") : mediaType.Trim(),
    };
}
