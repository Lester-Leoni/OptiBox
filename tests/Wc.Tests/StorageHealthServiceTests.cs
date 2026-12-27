using Wc.Core.Localization;
using Wc.Core.Platform;
using Wc.Core.Systems;
using Xunit;

namespace Wc.Tests;

public sealed class StorageHealthServiceTests
{
    private const string TwoDisksJson = """
        {
          "Disks": [
            { "PhysicalDiskName": "\\\\.\\PhysicalDrive0", "FriendlyName": "NVMe A", "MediaType": "SSD",
              "HealthStatus": "Healthy", "OperationalStatus": "OK", "SizeBytes": 1000000000000, "SerialNumber": "SN1234",
              "DeviceId": 0, "HasReliabilityCounter": true, "Wear": 12, "Temperature": 41.5, "TemperatureMax": 78,
              "PowerOnHours": 4320, "ReadErrorsUncorrected": 0, "WriteErrorsUncorrected": 0 },
            { "PhysicalDiskName": "\\\\.\\PhysicalDrive1", "FriendlyName": "USB Stick", "MediaType": "HDD",
              "HealthStatus": "Healthy", "OperationalStatus": "OK", "SizeBytes": 64000000000, "SerialNumber": "USB1",
              "DeviceId": 1, "HasReliabilityCounter": false, "Wear": 99, "Temperature": 45, "PowerOnHours": 99,
              "Error": "not supported" }
          ],
          "Error": null
        }
        """;

    private static StorageHealthRow Row(double? wear = null, double? temp = null, string health = "Healthy") =>
        new("pd0", "Model", "SSD", health, "OK", 1000, "SN1", 0, wear, temp, null, null, null, null, "");

    [Fact]
    public void ParseStorageHealthJson_ParsesTwoDiskWrapperArray_AndMissingCounterHonesty()
    {
        var rows = StorageHealthService.ParseStorageHealthJson(TwoDisksJson);
        Assert.Equal(2, rows.Count);
        var nvme = rows[0];
        Assert.Equal("NVMe A", nvme.FriendlyName);
        Assert.Equal(12.0, nvme.WearPercent);
        Assert.Equal(41.5, nvme.TemperatureCelsius);
        Assert.Equal(78.0, nvme.TemperatureMaxCelsius);
        Assert.Equal(4320L, nvme.PowerOnHours);
        Assert.Equal(0L, nvme.ReadErrorsUncorrected); // real 0 is preserved, not null!

        var usb = rows[1];
        Assert.Equal("Healthy", usb.HealthStatus);
        Assert.Equal(64000000000L, usb.SizeBytes);
        Assert.Null(usb.WearPercent); // NOT 0% and NOT bogus 99
        Assert.Null(usb.TemperatureCelsius);
        Assert.Null(usb.PowerOnHours);
        Assert.False(string.IsNullOrWhiteSpace(usb.UnavailableNote));
    }

    [Fact]
    public void ParseStorageHealthJson_SupportsSingleObjectRootArrayAndSingleDisksObject()
    {
        const string single = """{"FriendlyName":"Single","HealthStatus":"Healthy","SizeBytes":"500","Wear":"12.5"}""";
        var one = Assert.Single(StorageHealthService.ParseStorageHealthJson(single));
        Assert.Equal("Single", one.FriendlyName);
        Assert.Equal(500L, one.SizeBytes);
        Assert.Equal(12.5, one.WearPercent);

        var arr = StorageHealthService.ParseStorageHealthJson("[" + single + "]");
        Assert.Single(arr);

        var wrapSingleObj = StorageHealthService.ParseStorageHealthJson("""{"Disks":{"FriendlyName":"Wrapped","Wear":0}}""");
        var w = Assert.Single(wrapSingleObj);
        Assert.Equal(0.0, w.WearPercent); // 0% wear is valid data
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-json{")]
    [InlineData("[]")]
    [InlineData("""{"Disks":[]}""")]
    [InlineData("""{"Disks":null}""")]
    [InlineData("""123""")]
    public void ParseStorageHealthJson_InvalidOrEmptyInputsReturnEmpty(string? json) =>
        Assert.Empty(StorageHealthService.ParseStorageHealthJson(json));

    [Fact]
    public void ParseStorageHealthJson_NestedNullRc_NullsAllCounters()
    {
        const string json = """{"Disks":[{"FriendlyName":"D","HealthStatus":"Warning","SizeBytes":2000,"rc":null}]}""";
        var row = Assert.Single(StorageHealthService.ParseStorageHealthJson(json));
        Assert.Equal("Warning", row.HealthStatus);
        Assert.Null(row.WearPercent);
        Assert.Null(row.PowerOnHours);
        Assert.False(string.IsNullOrWhiteSpace(row.UnavailableNote));
    }

    [Theory]
    [InlineData(-5, null)]
    [InlineData(140, null)]
    [InlineData(0, 0.0)]
    [InlineData(100, 100.0)]
    [InlineData(12.5, 12.5)]
    public void ParseStorageHealthJson_WearSanityFilter(double wear, double? expected)
    {
        var json = $$"""{"Wear":{{wear.ToString(System.Globalization.CultureInfo.InvariantCulture)}},"HasReliabilityCounter":true}""";
        var row = Assert.Single(StorageHealthService.ParseStorageHealthJson(json));
        Assert.Equal(expected, row.WearPercent);
    }

    [Theory]
    [InlineData(-40, null)]
    [InlineData(0, null)]
    [InlineData(999, null)]
    [InlineData(120, 120.0)]
    [InlineData(38.5, 38.5)]
    public void ParseStorageHealthJson_TemperatureSanityFilter(double temp, double? expected)
    {
        var json = $$"""{"Temperature":"{{temp.ToString(System.Globalization.CultureInfo.InvariantCulture)}}"}""";
        var row = Assert.Single(StorageHealthService.ParseStorageHealthJson(json));
        Assert.Equal(expected, row.TemperatureCelsius);
    }

    [Fact]
    public void ParseStorageHealthJson_RejectsNaNStringAndNegativeCounters()
    {
        var row = Assert.Single(StorageHealthService.ParseStorageHealthJson(
            """{"Wear":"NaN","Temperature":"Infinity","PowerOnHours":-3,"ReadErrorsUncorrected":-1,"WriteErrorsUncorrected":-10}"""));
        Assert.Null(row.WearPercent);
        Assert.Null(row.TemperatureCelsius);
        Assert.Null(row.PowerOnHours);
        Assert.Null(row.ReadErrorsUncorrected);
        Assert.Null(row.WriteErrorsUncorrected);
    }

    [Theory]
    [InlineData(79.9, StorageHealthLevel.Normal)]
    [InlineData(80.0, StorageHealthLevel.Warning)]
    [InlineData(94.9, StorageHealthLevel.Warning)]
    [InlineData(95.0, StorageHealthLevel.Critical)]
    public void Summary_WearThresholdBoundaries(double wear, StorageHealthLevel expected)
    {
        var r = StorageHealthSummary.Evaluate([Row(wear: wear)], false);
        Assert.Equal(expected, r.Level);
    }

    [Theory]
    [InlineData(69.9, StorageHealthLevel.Normal)]
    [InlineData(70.0, StorageHealthLevel.Warning)]
    public void Summary_TemperatureThresholdBoundaries(double temp, StorageHealthLevel expected) =>
        Assert.Equal(expected, StorageHealthSummary.Evaluate([Row(temp: temp)], false).Level);

    [Fact]
    public void Summary_SmartPredictFailure_OverridesEverythingAsCritical()
    {
        var r = StorageHealthSummary.Evaluate([Row(wear: 0, temp: 30, health: "Healthy")], true);
        Assert.Equal(StorageHealthLevel.Critical, r.Level);
        Assert.NotEmpty(r.BannerTexts);
        Assert.Equal("SSD", StorageHealthSummary.FormatMediaType("4"));
        Assert.Equal("SSD", StorageHealthSummary.FormatMediaType("SSD"));
    }

    [Fact]
    public void HistoryStore_BuildDiskKey_PrefersSerialAndAvoidsZeroSerial()
    {
        var baseRow = new StorageHealthRow("PhysicalDrive3", "M", "SSD", "Healthy", "OK", 500, "0123ABC", 3, 1, 30, null, null, null, null, "");
        Assert.StartsWith("SN:0123ABC", StorageHealthHistoryStore.BuildDiskKey(baseRow));
        var zeroSerial = baseRow with { SerialNumber = "000000000000" };
        Assert.Equal("NAME:PhysicalDrive3|SIZE:500", StorageHealthHistoryStore.BuildDiskKey(zeroSerial));
    }

    [Fact]
    public void HistoryStore_AntiSpam20Hours_RespectsUtcNowAndReadsAscending()
    {
        var dir = TempDir();
        try
        {
            var store = new StorageHealthHistoryStore(Path.Combine(dir, "h.jsonl"));
            var t0 = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
            Assert.Equal(1, store.Append([new StorageHealthHistoryPoint(t0, "K", 10, 35)], t0));
            Assert.Equal(0, store.Append([new StorageHealthHistoryPoint(t0.AddHours(2), "K", 11, 36)], t0.AddHours(2)));
            Assert.Equal(0, store.Append([new StorageHealthHistoryPoint(t0.AddHours(19.9), "K", 12, 37)], t0.AddHours(19.9)));
            Assert.Equal(1, store.Append([new StorageHealthHistoryPoint(t0.AddHours(25), "K", 13, 38)], t0.AddHours(25)));

            var read = store.Read("K");
            Assert.Equal(2, read.Count);
            Assert.True(read[0].Utc < read[1].Utc);
            Assert.Equal(13, read[1].Wear);

            // Different DiskKey is not throttled by K.
            Assert.Equal(1, store.Append([new StorageHealthHistoryPoint(t0.AddHours(25).AddMinutes(1), "K2", 20, 40)], t0.AddHours(25).AddMinutes(1)));
            Assert.Single(store.Read("K2"));
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void HistoryStore_RotatesBySize_AndSurvivesCorruptLines()
    {
        var dir = TempDir();
        try
        {
            var path = Path.Combine(dir, "h.jsonl");
            var store = new StorageHealthHistoryStore(path, maxFileBytes: 2048);
            var now = DateTime.UtcNow;
            for (var i = 0; i < 80; i++)
            {
                Assert.Equal(1, store.Append([new StorageHealthHistoryPoint(now.AddMinutes(i), $"Disk-{i:D3}", i % 100, 30 + i % 20)], now.AddMinutes(i)));
            }
            var files = Directory.GetFiles(dir, "h.jsonl*");
            Assert.True(files.Length >= 2); // rotated .1 / .2 exist
            Assert.True(files.Sum(f => new FileInfo(f).Length) < 30_000);

            // Append a corrupt line and an empty line directly to the current file via SafeFileOps.
            SafeFileOps.AppendLineRotated(path, "{not-valid-json", maxBytes: 1_000_000, keepRotated: 1);
            SafeFileOps.AppendLineRotated(path, "   ", maxBytes: 1_000_000, keepRotated: 1);
            var current = store.Read("Disk-079");
            Assert.Single(current);
            Assert.Equal(79.0, current[0].Wear);

            // Missing file read is empty, never throws.
            Assert.Empty(new StorageHealthHistoryStore(Path.Combine(dir, "missing.jsonl")).Read("K"));
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void StorageHealthStrings_HaveEnglishPairs()
    {
        Assert.Equal("Storage passport", Loc.TranslateFor(UiLanguage.English, "Паспорт накопителей"));
        Assert.Empty(EnStrings.Duplicates);
    }

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wc-s4-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }
}
