using Wc.Core.Safety;

namespace Wc.Tests;

/// <summary>Test doubles for the H-3 safety gates: no real restore points and no real
/// reg.exe children inside unit tests.</summary>
internal sealed class FakeRestorePoint : IRestorePointProvider
{
    public RestorePointService.Outcome Outcome { get; private set; } =
        new(RestorePointService.PointResult.Created, "ok");
    public DateTime? NewestUtc { get; private set; }
    public int CreateCalls;
    public List<Wc.Core.Safety.RestorePointInfo> Points { get; } = [];
    public List<string> DeletedShadows { get; } = [];
    public int? Frequency { get; set; }
    public int FrequencyWrites { get; private set; }
    private int _nextSeq = 100;

    public RestorePointService.Outcome Create(string description)
    {
        CreateCalls++;
        if (Outcome.Result == RestorePointService.PointResult.Created)
            Points.Add(new Wc.Core.Safety.RestorePointInfo(++_nextSeq, DateTime.UtcNow,
                Guid.NewGuid().ToString(), "OptiBox: " + description));
        return Outcome;
    }

    public DateTime? GetNewestPointUtc() => NewestUtc ?? Points.OrderByDescending(p => p.CreatedUtc)
        .Select(p => (DateTime?)p.CreatedUtc).FirstOrDefault();

    public IReadOnlyList<Wc.Core.Safety.RestorePointInfo> ListPoints() =>
        Points.OrderByDescending(p => p.CreatedUtc).ToList();

    public void DeleteShadow(string shadowId)
    {
        DeletedShadows.Add(shadowId);
        Points.RemoveAll(p => p.ShadowId == shadowId);
    }

    public int? ReadCreationFrequency() => Frequency;
    public void WriteCreationFrequency(int? minutes) { FrequencyWrites++; Frequency = minutes; }

    /// <summary>Seeds points created by this app (rotation may delete them).</summary>
    public void Seed(params (int Seq, int AgeHours)[] points) => SeedWith("OptiBox: seeded", points);

    /// <summary>Seeds foreign points: Windows Update / the user's own - never rotated away.</summary>
    public void SeedForeign(params (int Seq, int AgeHours)[] points) => SeedWith("Windows Update: automatic", points);

    private void SeedWith(string description, params (int Seq, int AgeHours)[] points)
    {
        foreach (var (seq, age) in points)
            Points.Add(new Wc.Core.Safety.RestorePointInfo(seq,
                DateTime.UtcNow.AddHours(-age), Guid.NewGuid().ToString(), description));
    }

    public static FakeRestorePoint Created() => new();

    public static FakeRestorePoint Refused(DateTime? newest = null) => new()
    {
        Outcome = new(RestorePointService.PointResult.Refused, "refused"),
        NewestUtc = newest,
    };

    public static FakeRestorePoint Error() => new()
    {
        Outcome = new(RestorePointService.PointResult.Error, "boom"),
    };
}

internal sealed class FakeBackup : IRegistryBackupProvider
{
    public RegistryBackupService.BackupOutcome Outcome { get; private set; } = new(null, 0, 0);
    public List<string>? LastKeys { get; private set; }

    public RegistryBackupService.BackupOutcome Export(IEnumerable<string> catalogPaths, string sessionName)
    {
        LastKeys = catalogPaths.ToList();
        return Outcome;
    }

    /// <summary>Batch only creates new keys: nothing to export, gate must pass.</summary>
    public static FakeBackup NothingToBackUp() => new();

    /// <summary>Keys exist but reg.exe failed: the gate must stop the batch.</summary>
    public static FakeBackup Failed(int existingKeys = 3) => new()
    {
        Outcome = new RegistryBackupService.BackupOutcome(null, existingKeys, 0),
    };
}
