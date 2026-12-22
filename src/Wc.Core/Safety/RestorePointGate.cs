namespace Wc.Core.Safety;

/// <summary>Require a verified restore point before OS changes gated by this provider.
/// OptiBox never changes the Windows creation-frequency policy and never prunes VSS.</summary>
public static class RestorePointGate
{
    public sealed record GateOutcome(string Result, string Note);

    public static GateOutcome Check(IRestorePointProvider provider, string label, string consequence)
    {
        var point = provider.Create($"OptiBox: before {label}");
        if (point.Result == RestorePointService.PointResult.Created)
            return new GateOutcome("created (verified)", Loc.Tr("точка создана"));

        if (point.Result is RestorePointService.PointResult.Refused or RestorePointService.PointResult.CreatedUnverified)
        {
            var now = DateTime.UtcNow;
            var newest = provider.GetNewestPointUtc();
            if (newest is { } fresh && fresh <= now && now - fresh < TimeSpan.FromHours(24))
                return new GateOutcome("fresh (existing)",
                    Loc.Tr($"новая точка не подтверждена, но прочитана свежая точка от {fresh.ToLocalTime():HH:mm}"));
        }

        throw new SafetyGateException(
            Loc.Tr($"пакет остановлен: наличие свежей точки восстановления не подтверждено ({point.Detail}). {consequence}"));
    }

    /// <summary>Ask Windows for a point without changing policy or deleting older points.</summary>
    public static RestorePointService.Outcome CreateManual(IRestorePointProvider provider, string description) =>
        provider.Create(description);

    internal const string OwnDescriptionPrefix = RestorePointOwnership.DescriptionPrefix;
}

