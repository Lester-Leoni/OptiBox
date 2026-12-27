using System.Runtime.InteropServices;
using Wc.Core.Safety;

namespace Wc.Core.Updates;

public sealed record DriverSelection(Guid Id, int Revision);
public sealed record DriverOffer(DriverSelection Selection, string Title, string Manufacturer, string DeviceClass,
    DateTime Date, bool Recommended, string DeviceModel = "", bool Optional = false);
public sealed record DriverScan(DriverOffer[] Offers, int Skipped);
public sealed record DriverOutcome(DriverSelection Selection, string Title, bool Installed, string Detail,
    bool RestartRequired = false, bool Cancelled = false, bool Stop = false);
public sealed record DriverReceipt(DriverOutcome[] Outcomes, bool RestartRequired, bool Cancelled);

public static class DriverUpdates
{
    private const string Criteria = "IsInstalled=0 AND IsHidden=0 AND Type='Driver' AND DeploymentAction='Installation'";
    private const int Succeeded = 2, Aborted = 5;
    private static readonly Guid UpdateSessionClass = new("4CB43D7F-7EEE-4906-8698-60DA1C38F2FE");
    private static readonly Guid UpdateCollectionClass = new("13639463-00DB-4646-803D-528026140D88");
    public const int MaxSelection = 20;

    public static DriverOffer[] Search(bool online = true) => Scan(online).Offers;

    public static DriverScan Scan(bool online = true)
    {
        var session = Open(UpdateSessionClass);
        try
        {
            var all = ReadOffers(session, Criteria, online, out var skipped);
            try
            {
                if (all.Length == 0) return new([], skipped);
                var assigned = ReadSelectionSet(session, Criteria + " AND IsAssigned=1 AND BrowseOnly=0");
                var optional = ReadSelectionSet(session, Criteria + " AND BrowseOnly=1");
                return new(all.Select(x => MarkSelection(x.Offer, assigned.Contains(x.Offer.Selection),
                    optional.Contains(x.Offer.Selection))).OrderByDescending(x => x.Recommended).ThenBy(x => x.Title, StringComparer.CurrentCultureIgnoreCase).ToArray(), skipped);
            }
            finally { ReleaseCandidates(all); }
        }
        finally { ReleaseCom(session); }
    }

    private static HashSet<DriverSelection> ReadSelectionSet(object session, string criteria)
    {
        var rows = ReadOffers(session, criteria, online: false, out _);
        try { return rows.Select(x => x.Offer.Selection).ToHashSet(); }
        finally { ReleaseCandidates(rows); }
    }

    private static void ReleaseCandidates(IEnumerable<Candidate>? rows)
    {
        if (rows is null) return;
        foreach (var r in rows) ReleaseCom(r.Update);
    }

    private static void ReleaseCom(object? value)
    {
        if (value is null) return;
        try
        {
            if (Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
        }
        catch { /* best-effort COM lifetime */ }
    }

    // Not assigned for Automatic Updates does not necessarily mean BrowseOnly.
    internal static DriverOffer MarkSelection(DriverOffer offer, bool assigned, bool optional) =>
        offer with { Recommended = assigned && !optional, Optional = optional };

    internal static DriverReceipt Install(DriverSelection[] selected, IRestorePointProvider restorePoints,
        Func<bool> cancelled, Action<string, int, int> progress)
    {
        ValidateSelection(selected);
        if (cancelled()) return NotStarted(selected, Loc.Tr("Операция отменена."), cancelled: true);
        dynamic session = Open(UpdateSessionClass);
        object? installerObject = null;
        try
        {
            dynamic installer = session.CreateUpdateInstaller();
            installerObject = (object)installer;
            if ((bool)installer.RebootRequiredBeforeInstallation)
                return NotStarted(selected, Loc.Tr("Сначала перезагрузите компьютер."), reboot: true);
            CheckBusy((object)installer);
            progress(Loc.Tr("Проверяем доступность драйверов…"), 0, selected.Length);
            // Same WUA policy as search. Re-resolve the exact approved ID + revision on this PC;
            // no file name, URL or command is accepted by the elevated installer.
            var initialRows = ReadOffers((object)session, Criteria, online: true, out _);
            HashSet<DriverSelection> liveKeys;
            try { liveKeys = initialRows.Select(x => x.Offer.Selection).ToHashSet(); }
            finally { ReleaseCandidates(initialRows); }
            if (cancelled()) return NotStarted(selected, Loc.Tr("Операция отменена."), cancelled: true);
            if (selected.Any(liveKeys.Contains))
            {
                progress(Loc.Tr("Создаём точку восстановления…"), 0, selected.Length);
                RestorePointGate.Check(restorePoints, "driver updates", Loc.Tr("Установка драйверов остановлена."));
            }

            return RunQueue(selected, cancelled, (key, index) =>
            {
                // A preceding installation can make a second driver inapplicable.
                if (!liveKeys.Contains(key))
                    return new(key, "", false, Loc.Tr("Обновление больше не предлагается."));
                var current = ReadOffers((object)session, Criteria, online: false, out _);
                try
                {
                    var candidate = current.SingleOrDefault(x => x.Offer.Selection == key);
                    if (candidate is null)
                        return new(key, "", false, Loc.Tr("Обновление больше не предлагается."));
                    progress(candidate.Offer.Title, index * 2, selected.Length * 2);
                    return InstallOne((object)session, (object)installer, candidate, index, selected.Length, cancelled, progress);
                }
                finally { ReleaseCandidates(current); }
            });
        }
        finally
        {
            ReleaseCom(installerObject);
            ReleaseCom((object)session);
        }
    }

    private static DriverOutcome InstallOne(object sessionObject, object installerObject, Candidate candidate,
        int index, int totalCount, Func<bool> cancelled, Action<string, int, int> progress)
    {
        var key = candidate.Offer.Selection;
        string title = candidate.Offer.Title;
        object? collectionObject = null, downloaderObject = null, batchObject = null;
        object? downloadObject = null, installResultObject = null, installObject = null;
        try
        {
            dynamic session = sessionObject, installer = installerObject, update = candidate.Update;
            if ((bool)installer.RebootRequiredBeforeInstallation)
                return new(key, title, false, Loc.Tr("Сначала перезагрузите компьютер."), RestartRequired: true);
            CheckBusy(installerObject);
            if (!(bool)update.EulaAccepted || (bool)update.InstallationBehavior.CanRequestUserInput)
                return new(key, title, false, Loc.Tr("Windows требует отдельного подтверждения."));
            if (cancelled()) return new(key, title, false, Loc.Tr("Операция отменена."), Cancelled: true);
            dynamic collection = Open(UpdateCollectionClass);
            collectionObject = (object)collection;
            collection.Add(update);
            if (!(bool)update.IsDownloaded)
            {
                progress(Loc.Tr($"Скачивание: {title}"), index * 2, totalCount * 2);
                dynamic downloader = session.CreateUpdateDownloader();
                downloaderObject = (object)downloader;
                downloader.Updates = collection;
                dynamic batch = downloader.Download();
                batchObject = (object)batch;
                dynamic download = batch.GetUpdateResult(0);
                downloadObject = (object)download;
                if ((int)batch.ResultCode != Succeeded || (int)download.ResultCode != Succeeded)
                    return Classify(key, title, (int)batch.ResultCode, (int)download.ResultCode, (int)download.HResult, false);
            }
            if (cancelled()) return new(key, title, false, Loc.Tr("Операция отменена."), Cancelled: true);
            if ((bool)installer.RebootRequiredBeforeInstallation)
                return new(key, title, false, Loc.Tr("Сначала перезагрузите компьютер."), RestartRequired: true);
            progress(Loc.Tr($"Установка: {title}"), index * 2 + 1, totalCount * 2);
            installer.Updates = collection;
            dynamic installationResult = installer.Install();
            installResultObject = (object)installationResult;
            bool reboot = (bool)installationResult.RebootRequired;
            try
            {
                dynamic installation = installationResult.GetUpdateResult(0);
                installObject = (object)installation;
                reboot |= (bool)installation.RebootRequired;
                return Classify(key, title, (int)installationResult.ResultCode, (int)installation.ResultCode,
                    (int)installation.HResult, reboot);
            }
            catch (Exception)
            {
                return new(key, title, false, Loc.Tr("Результат не подтверждён. Проверьте обновления заново."), reboot, Stop: true);
            }
        }
        finally
        {
            ReleaseCom(installObject);
            ReleaseCom(installResultObject);
            ReleaseCom(downloadObject);
            ReleaseCom(batchObject);
            ReleaseCom(downloaderObject);
            ReleaseCom(collectionObject);
        }
    }

    // WUA result codes: a partial success is not a clean install. Preserve the reboot
    // requirement on error and cancellation as well as on success.
    internal static DriverOutcome Classify(DriverSelection key, string title,
        int batchCode, int itemCode, int hresult, bool reboot)
    {
        if (batchCode == Aborted || itemCode == Aborted)
            return new(key, title, false, Loc.Tr("Операция отменена."), reboot, Cancelled: true);
        if (batchCode == Succeeded && itemCode == Succeeded && hresult >= 0)
            return new(key, title, true, Loc.Tr("Установлено"), reboot);
        return new(key, title, false, hresult != 0 ? ErrorCode(hresult)
            : Loc.Tr("Результат не подтверждён. Проверьте обновления заново."), reboot, Stop: true);
    }

    private static DriverReceipt NotStarted(DriverSelection[] keys, string reason, bool reboot = false, bool cancelled = false) =>
        new(keys.Select(k => new DriverOutcome(k, "", false, reason)).ToArray(), reboot, cancelled);

    // Every selected item has one outcome, even if a previous item stops the queue.
    internal static DriverReceipt RunQueue(DriverSelection[] selected, Func<bool> cancelled,
        Func<DriverSelection, int, DriverOutcome> install)
    {
        ValidateSelection(selected);
        var outcomes = new List<DriverOutcome>();
        bool reboot = false, interrupted = false, stopped = false;
        foreach (var key in selected)
        {
            if (!stopped && !reboot && !interrupted) interrupted = cancelled();
            if (interrupted || reboot || stopped)
            {
                var reason = reboot ? Loc.Tr("Пропущено до перезагрузки.")
                    : interrupted ? Loc.Tr("Пропущено после отмены.")
                    : Loc.Tr("Пропущено после ошибки.");
                outcomes.Add(new(key, "", false, reason));
                continue;
            }
            DriverOutcome outcome;
            try
            {
                outcome = install(key, outcomes.Count);
                if (outcome.Selection != key) throw new InvalidOperationException();
            }
            catch (OperationCanceledException)
            {
                outcome = new(key, "", false, Loc.Tr("Операция отменена."), Cancelled: true);
            }
            catch (Exception ex)
            {
                outcome = new(key, "", false, ex is COMException ? ErrorCode(ex.HResult)
                    : Loc.Tr("Результат не подтверждён. Проверьте обновления заново."), Stop: true);
            }
            outcomes.Add(outcome);
            reboot |= outcome.RestartRequired;
            interrupted |= outcome.Cancelled;
            stopped |= outcome.Stop;
        }
        return new(outcomes.ToArray(), reboot, interrupted);
    }

    internal static void ValidateSelection(DriverSelection[]? selected)
    {
        if (selected is not { Length: > 0 and <= MaxSelection }
            || selected.Any(x => x is null || x.Id == Guid.Empty || x.Revision <= 0)
            || selected.Select(x => x.Id).Distinct().Count() != selected.Length)
            throw new ArgumentException(Loc.Tr("Некорректный список драйверов."));
    }

    private static void CheckBusy(object installer)
    {
        if ((bool)((dynamic)installer).IsBusy)
            throw new InvalidOperationException(Loc.Tr("Windows уже устанавливает обновления. Повторите позже."));
    }

    private sealed record Candidate(DriverOffer Offer, object Update);

    internal static bool Eligible(string? deviceClass, string? hardwareId, string? title, Guid id, int revision) =>
        !string.IsNullOrWhiteSpace(deviceClass) && !deviceClass.Trim().Equals("Firmware", StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(hardwareId) && !string.IsNullOrWhiteSpace(title)
        && id != Guid.Empty && revision > 0;

    private static Candidate[] ReadOffers(object sessionObject, string criteria, bool online, out int skipped)
    {
        object? searcherObject = null, resultObject = null, updatesObject = null;
        try
        {
            dynamic session = sessionObject;
            dynamic searcher = session.CreateUpdateSearcher();
            searcherObject = (object)searcher;
            searcher.Online = online;
            dynamic result = searcher.Search(criteria);
            resultObject = (object)result;
            if ((int)result.ResultCode != Succeeded)
                throw new InvalidOperationException(Loc.Tr("Windows Update не завершил поиск драйверов."));
            var offers = new List<Candidate>();
            dynamic updates = result.Updates;
            updatesObject = (object)updates;
            skipped = 0;
            for (var index = 0; index < (int)updates.Count; index++)
            {
                object? updateRc = null, identityRc = null;
                var keepUpdate = false;
                try
                {
                    dynamic update = updates.Item(index);
                    updateRc = (object)update;
                    dynamic identity = update.Identity;
                    identityRc = (object)identity;
                    var deviceClass = (string?)update.DriverClass;
                    var title = (string?)update.Title;
                    var revision = (int)identity.RevisionNumber;
                    if (!Guid.TryParse((string?)identity.UpdateID, out var id)
                        || !Eligible(deviceClass, (string?)update.DriverHardwareID, title, id, revision))
                    {
                        skipped++;
                        continue;
                    }
                    offers.Add(new Candidate(new DriverOffer(new(id, revision), title!,
                        (string?)update.DriverManufacturer ?? "", deviceClass!, (DateTime)update.DriverVerDate, false,
                        (string?)update.DriverModel ?? ""), updateRc));
                    keepUpdate = true; // released via ReleaseCandidates by the caller
                }
                finally
                {
                    ReleaseCom(identityRc);
                    if (!keepUpdate) ReleaseCom(updateRc);
                }
            }
            var unique = offers.GroupBy(x => x.Offer.Selection.Id).Where(group => group.Count() == 1)
                .Select(group => group.Single()).ToArray();
            skipped += offers.Count - unique.Length;
            return unique;
        }
        finally
        {
            ReleaseCom(updatesObject);
            ReleaseCom(resultObject);
            ReleaseCom(searcherObject);
        }
    }

    private static object Open(Guid clsid) => Activator.CreateInstance(Type.GetTypeFromCLSID(clsid, throwOnError: true)!)!;

    private static string ErrorCode(int hresult) => Loc.Tr($"Ошибка Windows Update (0x{hresult:X8}).");
}
