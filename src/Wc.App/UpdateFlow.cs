using System.Text.Json;
using Wc.Core.Elevation;
using Wc.Core.Updates;

namespace Wc.App;

internal sealed record UpdateLine(string Title, bool Installed, string Detail, bool Reboot = false)
{
    public override string ToString() =>
        $"{UpdateFlow.SingleLine(Title)} · {UpdateFlow.SingleLine(Detail)}" +
        (Reboot ? " " + Loc.Tr("Нужна перезагрузка.") : "");
}

internal sealed record UpdateReport(UpdateLine[] Lines, bool RestartRequired, bool Cancelled)
{
    public string Summary => Loc.Tr($"Установлено: {Lines.Count(y => y.Installed)} из {Lines.Length}.")
        + (Cancelled ? " " + Loc.Tr("Очередь остановлена.") : "")
        + (RestartRequired ? " " + Loc.Tr("Нужна перезагрузка.") : "");
}

// Independent of form controls and Windows COM: exercised with synthetic offers and a fake provider.
internal static class UpdateFlow
{
    internal static string SingleLine(string text) =>
        new(text.Select(c => char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c).ToArray());

    internal static bool SelectForBatch(bool excluded, bool recommended) => !excluded && recommended;

    internal static bool Allowed(bool drivers, bool excluded, bool marked, bool hasPackage, bool hasDriver) =>
        marked && !excluded && (drivers ? hasDriver && !hasPackage : hasPackage && !hasDriver);

    internal static UpdateReport Drivers(DriverOffer[] selected, BrokerResult? broker)
    {
        DriverReceipt? receipt = null;
        if (broker?.ResultJson is { } json && (broker.Ok || broker.Cancelled))
        {
            try { receipt = JsonSerializer.Deserialize<DriverReceipt>(json); }
            catch (JsonException) { /* Missing or malformed receipt is not a success. */ }
        }
        var expected = selected.Select(d => d.Selection).ToHashSet();
        if (receipt?.Outcomes is not { } items || items.Length != selected.Length
            || items.Any(x => x is null || !expected.Contains(x.Selection) || string.IsNullOrWhiteSpace(x.Detail)
                || (x.Installed && x.Cancelled))
            || items.Select(x => x.Selection).Distinct().Count() != selected.Length)
        {
            var reason = broker is { Cancelled: true, ChildPid: 0 } ? Loc.Tr("Запрос прав отклонён. Установка не началась.")
                : Loc.Tr("Результат не подтверждён. Проверьте обновления заново.") +
                    (string.IsNullOrWhiteSpace(broker?.Error) ? "" : " " + broker.Error);
            return new(selected.Select(d => new UpdateLine(d.Title, false, reason)).ToArray(),
                receipt?.RestartRequired == true, broker?.Cancelled == true);
        }
        var byKey = items.ToDictionary(x => x.Selection);
        var lines = selected.Select(d =>
        {
            var x = byKey[d.Selection];
            return new UpdateLine(d.Title, x.Installed, x.Detail, x.RestartRequired);
        }).ToArray();
        return new(lines, receipt.RestartRequired || items.Any(x => x.RestartRequired),
            receipt.Cancelled || broker?.Cancelled == true || items.Any(x => x.Cancelled));
    }

    internal static Task<UpdateReport> ProgramsAsync(PackageOffer[] selected, Func<bool> cancelled,
        Func<PackageOffer, string[]?, Task<PackageResult>> install, Func<PackageOffer, Task<string[]>> readTerms,
        Func<PackageOffer, string[], bool> confirmTerms, Action<int, string> progress) =>
        ProgramsAsync(selected, cancelled, (offer, terms, _) => install(offer, terms), readTerms, confirmTerms,
            (pct, pos, name, detail) => progress(pos, string.IsNullOrEmpty(detail) ? name : $"{name} · {detail}"));

    internal static async Task<UpdateReport> ProgramsAsync(PackageOffer[] selected, Func<bool> cancelled,
        Func<PackageOffer, string[]?, Action<PackageProgress>, Task<PackageResult>> install,
        Func<PackageOffer, Task<string[]>> readTerms,
        Func<PackageOffer, string[], bool> confirmTerms,
        Action<int, int, string, string> detailedProgress)
    {
        var lines = new List<UpdateLine>();
        bool reboot = false, interrupted = false, stopped = false;
        int total = Math.Max(1, selected.Length);
        int OverallPercent(int completedIndex, int itemPercent) =>
            Math.Clamp((completedIndex * 100 + Math.Clamp(itemPercent, 0, 100)) / total, 0, 100);

        foreach (var offer in selected)
        {
            var title = $"{offer.Name} ({offer.Id}) · {offer.InstalledVersion} → {offer.Version}";
            if (!reboot && !interrupted && !stopped) interrupted = cancelled();
            if (reboot || interrupted || stopped)
            {
                lines.Add(new(title, false, reboot ? Loc.Tr("Пропущено до перезагрузки.")
                    : interrupted ? Loc.Tr("Пропущено после отмены.") : Loc.Tr("Пропущено после ошибки.")));
                continue;
            }
            int itemIndex = lines.Count;
            void ReportItem(PackageProgress p)
            {
                var info = string.IsNullOrWhiteSpace(p.Detail) ? p.Stage : $"{p.Stage} · {p.Detail}";
                detailedProgress(OverallPercent(itemIndex, p.Percent), itemIndex + 1, offer.Name, info);
            }
            try
            {
                detailedProgress(OverallPercent(itemIndex, 0), itemIndex + 1, offer.Name, Loc.Tr("подготовка"));
                var result = await install(offer, null, ReportItem);
                if (result.NeedsAgreements && !result.RestartRequired && !result.Cancelled)
                {
                    var terms = cancelled() ? [] : await readTerms(offer);
                    if (cancelled()) result = PackageUpdates.Cancelled();
                    else if (terms.Length == 0 || !confirmTerms(offer, terms))
                        result = new(false, false, Loc.Tr("Пропущено. Условия не приняты."));
                    else result = cancelled() ? PackageUpdates.Cancelled() : await install(offer, terms, ReportItem);
                }
                reboot |= result.RestartRequired;
                interrupted |= result.Cancelled;
                lines.Add(new(title, result.Installed, result.Detail, result.RestartRequired));
                detailedProgress(OverallPercent(itemIndex + 1, 0), itemIndex + 1, offer.Name, result.Detail);
            }
            catch (OperationCanceledException)
            {
                interrupted = true;
                lines.Add(new(title, false, Loc.Tr("Операция отменена.")));
            }
            catch (Exception ex)
            {
                stopped = true;
                lines.Add(new(title, false, Loc.Tr("Результат не подтверждён. Проверьте обновления заново.")
                    + $" (0x{ex.HResult:X8})"));
            }
        }
        return new(lines.ToArray(), reboot, interrupted);
    }
}
