using Microsoft.Management.Deployment;
using Wc.Core.Platform;

namespace Wc.App;

// No COM/WinRT object or installer command crosses the UI boundary.
// The local ARP identity can differ from the community catalog ID.
internal sealed record PackageOffer(string Name, string Id, string InstalledId,
    string InstalledVersion, string Version, string CatalogId, string Channel);
internal sealed record PackageScan(PackageOffer[] Offers, int UnknownVersions, int Ambiguous);
internal sealed record PackageProgress(string Stage, int Percent, string Detail);
internal sealed record PackageResult(bool Installed, bool RestartRequired, string Detail,
    bool NeedsAgreements = false, bool Cancelled = false);

internal static class PackageUpdates
{
    private sealed record Candidate(PackageOffer Offer, CatalogPackage Package, PackageVersionId Version);

    // AUD-10: one long-lived manager avoids creating a new WinRT/COM object graph per scan.
    private static readonly Lazy<PackageManager> SharedManager = new(static () => new PackageManager());
    private static PackageManager Manager => SharedManager.Value;

    // CsWinRT projections do not implement IDisposable: their underlying WinRT references are
    // owned by the projection/GC. Calling Marshal.ReleaseComObject on them can invalidate
    // interfaces still cached by the projection (or break later use of returned CatalogPackage
    // objects), so we never manually release WinRT projections. SharedManager + single-flight
    // operation gate keep object graph creation bounded in a long UI session.
    private static readonly SemaphoreSlim OperationGate = new(1, 1);

    private static T RunExclusive<T>(Func<T> action)
    {
        OperationGate.Wait();
        try { return action(); }
        finally { OperationGate.Release(); }
    }

    private static CatalogPackage[] Installed(PackageManager manager)
    {
        var options = new CreateCompositePackageCatalogOptions { CompositeSearchBehavior = CompositeSearchBehavior.LocalCatalogs };
        options.Catalogs.Add(manager.GetPredefinedPackageCatalog(PredefinedPackageCatalog.OpenWindowsCatalog));
        var connect = manager.CreateCompositePackageCatalog(options).Connect();
        var catalog = connect.PackageCatalog;
        if (connect.Status != ConnectResultStatus.Ok)
            throw new InvalidOperationException(Loc.Tr($"Каталог WinGet недоступен ({connect.Status})."));
        var found = catalog.FindPackages(new FindPackagesOptions());
        if (found.Status != FindPackagesResultStatus.Ok)
            throw new InvalidOperationException(Loc.Tr($"WinGet не завершил поиск ({found.Status})."));
        if (found.WasLimitExceeded)
            throw new InvalidOperationException(Loc.Tr("WinGet вернул неполный список. Повторите проверку."));
        return found.Matches.Select(m => m.CatalogPackage).ToArray();
    }

    internal static bool Known(string? value) => !string.IsNullOrWhiteSpace(value)
        && value == value.Trim() && !value.Any(char.IsControl)
        && !value.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
        && !value.Equals("Latest", StringComparison.OrdinalIgnoreCase);

    internal static bool Exact(PackageOffer offer, string targetId, int matchingKeys, bool newer) =>
        newer && matchingKeys == 1 && Known(offer.Id) && Known(offer.InstalledId) && Known(offer.CatalogId)
        && Known(offer.Version) && Known(offer.InstalledVersion) && offer.Version != offer.InstalledVersion
        && offer.Id == targetId && !string.IsNullOrWhiteSpace(offer.Name)
        && !offer.Name.Any(char.IsControl) && !offer.Channel.Any(char.IsControl);

    private static Candidate? Read(CatalogPackage package)
    {
        if (package.InstalledVersion is not { } local || !package.IsUpdateAvailable
            || package.DefaultInstallVersion is not { } target) return null;
        var offer = new PackageOffer(package.Name, package.Id, local.Id, local.Version,
            target.Version, target.PackageCatalog.Info.Id, target.Channel);
        // The order of AvailableVersions is unspecified; never pick the first of several channels.
        var keys = package.AvailableVersions.Where(k => k.Version == offer.Version
            && k.PackageCatalogId == offer.CatalogId && k.Channel == offer.Channel).Take(2).ToArray();
        if (!Exact(offer, target.Id, keys.Length, target.CompareToVersion(local.Version) == CompareResult.Greater))
            return null;
        return new Candidate(offer, package, keys[0]);
    }

    internal static PackageScan Search() => RunExclusive(() =>
    {
        var manager = Manager;
        var offers = new List<PackageOffer>();
        int unknown = 0, ambiguous = 0;
        foreach (var group in Installed(manager).GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase))
        {
            // Two registrations for one ID are never silently collapsed.
            if (group.Count() != 1) { ambiguous++; continue; }
            var package = group.Single();
            if (package.InstalledVersion is not { } local) continue;
            if (!Known(local.Version)) { unknown++; continue; }
            if (!package.IsUpdateAvailable) continue;
            if (Read(package) is { } candidate) offers.Add(candidate.Offer);
            else ambiguous++;
        }
        return new PackageScan(offers.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToArray(),
            unknown, ambiguous);
    });

    internal static T? Unique<T>(IEnumerable<T> rows, Func<T, string> id, string expected) where T : class
    {
        var matches = rows.Where(p => string.Equals(id(p), expected, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 && id(matches[0]) == expected ? matches[0] : null;
    }

    // A CatalogPackage caches its InstalledVersion. Always consult a new local catalog,
    // including after a terms prompt; an old object cannot authorize a replacement version.
    private static Candidate? Resolve(PackageManager manager, PackageOffer approved)
    {
        var package = Unique(Installed(manager), p => p.Id, approved.Id);
        var fresh = package is null ? null : Read(package);
        return fresh?.Offer == approved ? fresh : null;
    }

    private static string[] Terms(Candidate candidate)
    {
        var metadata = candidate.Package.GetPackageVersionInfo(candidate.Version)?.GetCatalogPackageMetadata();
        return metadata?.Agreements.Select(agreement => string.Join(Environment.NewLine,
            new[] { agreement.Label, agreement.Text, agreement.Url }.Where(text => !string.IsNullOrWhiteSpace(text))))
            .Where(text => text.Length > 0).ToArray() ?? [];
    }

    internal static string[] ReadAgreements(PackageOffer offer) =>
        RunExclusive(() => Resolve(Manager, offer) is { } candidate ? Terms(candidate) : []);

    internal static bool SameAgreements(string[] approved, string[] current) =>
        approved.Length > 0 && approved.All(s => !string.IsNullOrWhiteSpace(s))
        && approved.SequenceEqual(current, StringComparer.Ordinal);

    internal static bool IsOwnRuntimePackage(PackageOffer offer) =>
        offer.Id.StartsWith("Microsoft.DotNet.", StringComparison.OrdinalIgnoreCase)
        && offer.Id.EndsWith(".10", StringComparison.OrdinalIgnoreCase);

    internal static PackageOffer[] SortForUpgrade(IReadOnlyList<PackageOffer> offers) =>
        offers.OrderBy(IsOwnRuntimePackage).ToArray();

    internal static string FormatWinGetError(InstallResultStatus status, int hresult) => hresult switch
    {
        unchecked((int)0x80073D28) => Loc.Tr($"WinGet: {status}, код 0x{hresult:X8} — требуются права администратора (пакетная служба)."),
        unchecked((int)0x8A150030) => Loc.Tr($"WinGet: {status}, код 0x{hresult:X8} — не удалось удалить старую версию (часто требуются права администратора)."),
        unchecked((int)0x80070005) => Loc.Tr($"WinGet: {status}, код 0x{hresult:X8} — отказано в доступе, требуются права администратора."),
        unchecked((int)0x80070652) => Loc.Tr($"WinGet: {status}, код 0x{hresult:X8} — другая установка уже выполняется."),
        unchecked((int)0x80070643) => Loc.Tr($"WinGet: {status}, код 0x{hresult:X8} — ошибка установщика Windows."),
        _ => Loc.Tr($"WinGet: {status}, код 0x{hresult:X8}."),
    };

    internal static async Task<PackageResult> InstallAsync(PackageOffer offer, Func<bool> cancelled,
        string[]? acceptedTerms = null, Action<PackageProgress>? onProgress = null)
    {
        if (cancelled()) return Cancelled();
        var manager = Manager;
        var candidate = Resolve(manager, offer);
        if (candidate is null || (acceptedTerms is not null && !SameAgreements(acceptedTerms, Terms(candidate))))
            return new(false, false, Loc.Tr("Пропущено: пакет, версия или условия изменились. Проверьте заново."));
        var options = new InstallOptions
        {
            PackageVersionId = candidate.Version,
            PackageInstallMode = PackageInstallMode.Silent,
            AcceptPackageAgreements = acceptedTerms is not null,
            AllowUpgradeToUnknownVersion = false,
            SkipDependencies = true,
        };
        if (cancelled()) return Cancelled();
        onProgress?.Invoke(new PackageProgress(Loc.Tr("подготовка"), 0, ""));
        await OperationGate.WaitAsync().ConfigureAwait(false);
        InstallResult result;
        try
        {
            var asyncOp = manager.UpgradePackageAsync(candidate.Package, options);
            if (onProgress is not null)
            {
                asyncOp.Progress = (_, p) =>
                {
                    var (stage, pct, detail) = FormatProgress(p);
                    onProgress(new PackageProgress(stage, pct, detail));
                };
            }
            result = await asyncOp;
        }
        finally { OperationGate.Release(); }
        bool reboot = result.RebootRequired;
        if (result.Status != InstallResultStatus.Ok)
        {
            if (result.ExtendedErrorCode?.HResult is unchecked((int)0x800704C7) or unchecked((int)0x80004004))
                return Cancelled() with { RestartRequired = reboot };
            return new(false, reboot, FormatWinGetError(result.Status, result.ExtendedErrorCode?.HResult ?? 0),
                NeedsAgreements: result.Status == InstallResultStatus.PackageAgreementsNotAccepted);
        }

        // An installer exit code alone does not prove what the installed catalog now reports.
        try
        {
            var after = Unique(Installed(Manager), p => p.Id, offer.Id)?.InstalledVersion;
            if (after is not null && after.Version == offer.Version && Known(after.Id))
                return new(true, reboot, Loc.Tr("Установлено"));
        }
        catch (Exception) { /* No second install attempt if read-back failed. */ }
        return new(false, reboot, Loc.Tr("WinGet сообщил об успехе, но новая версия ещё не подтверждена."));
    }

    internal static (string Stage, int Percent, string Detail) FormatProgress(InstallProgress p)
    {
        return p.State switch
        {
            PackageInstallProgressState.Queued => (Loc.Tr("в очереди"), 2, ""),
            PackageInstallProgressState.Downloading => (
                Loc.Tr("скачивание"),
                (int)Math.Round(Math.Clamp(p.DownloadProgress, 0, 1) * 50),
                p.BytesRequired > 0
                    ? $"{ByteSize.Format((long)p.BytesDownloaded)} / {ByteSize.Format((long)p.BytesRequired)}"
                    : ""),
            PackageInstallProgressState.Installing => (
                Loc.Tr("установка"),
                50 + (int)Math.Round(Math.Clamp(p.InstallationProgress, 0, 1) * 45),
                ""),
            PackageInstallProgressState.PostInstall => (Loc.Tr("завершение"), 96, ""),
            PackageInstallProgressState.Finished => (Loc.Tr("проверка"), 99, ""),
            _ => (Loc.Tr("обновление"), 0, ""),
        };
    }

    internal static PackageResult Cancelled() => new(false, false, Loc.Tr("Операция отменена."), Cancelled: true);

    internal sealed record RollbackCandidate(PackageOffer Offer, string TargetVersion);

    /// <summary>W11: installed packages that have exactly ONE known older version in the catalog.
    /// Ambiguous (several older versions) or unknown versions are skipped - never guessed.</summary>
    internal static IReadOnlyList<RollbackCandidate> RollbackCandidates() => RunExclusive(() =>
    {
        var manager = Manager;
        var list = new List<RollbackCandidate>();
        foreach (var group in Installed(manager).GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Count() != 1) continue;
            var package = group.Single();
            if (package.InstalledVersion is not { } local || !Known(local.Version)) continue;
            PackageVersionId[] older;
            try
            {
                // CompareResult exposes Greater; "not greater and not the installed version" is
                // the older version. Unknown/unparsable comparisons are skipped.
                older = package.AvailableVersions
                    .Where(k => Known(k.Version) && k.Version != local.Version)
                    .Where(k =>
                    {
                        try
                        {
                            var info = package.GetPackageVersionInfo(k);
                            return info is not null && info.CompareToVersion(local.Version) != CompareResult.Greater;
                        }
                        catch { return false; }
                    })
                    .Take(2).ToArray();
            }
            catch { continue; }
            if (older.Length != 1) continue;
            var target = older[0];
            var offer = new PackageOffer(package.Name, package.Id, local.Id, local.Version, target.Version, target.PackageCatalogId, target.Channel);
            list.Add(new RollbackCandidate(offer, target.Version));
        }
        return list.OrderBy(c => c.Offer.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    });

    /// <summary>W11: rolls an installed package back to the single known older version.
    /// Re-resolves the installed package and the target version before installing; refuses
    /// when the state changed since the candidate list was shown.</summary>
    internal static async Task<PackageResult> RollbackAsync(RollbackCandidate candidate, Func<bool> cancelled,
        Action<PackageProgress>? onProgress = null)
    {
        if (cancelled()) return Cancelled();
        var manager = Manager;
        var offer = candidate.Offer;
        var package = Unique(Installed(manager), p => p.Id, offer.Id);
        var local = package?.InstalledVersion;
        if (package is null || local is null || local.Version != offer.InstalledVersion || !Known(local.Version))
            return new(false, false, Loc.Tr("Пропущено: установленная версия изменилась. Обновите список."));
        PackageVersionId[] matches;
        try
        {
            matches = package.AvailableVersions
                .Where(k => Known(k.Version) && k.Version == candidate.TargetVersion)
                .Where(k =>
                {
                    try
                    {
                        var info = package.GetPackageVersionInfo(k);
                        return info is not null && info.CompareToVersion(local.Version) != CompareResult.Greater;
                    }
                    catch { return false; }
                })
                .Take(2).ToArray();
        }
        catch { matches = []; }
        if (matches.Length != 1)
            return new(false, false, Loc.Tr("Предыдущая версия больше не доступна в каталоге WinGet."));
        var options = new InstallOptions
        {
            PackageVersionId = matches[0],
            PackageInstallMode = PackageInstallMode.Silent,
            AcceptPackageAgreements = false,
            SkipDependencies = false,
            AllowUpgradeToUnknownVersion = false,
        };
        if (cancelled()) return Cancelled();
        onProgress?.Invoke(new PackageProgress(Loc.Tr("подготовка"), 0, ""));
        await OperationGate.WaitAsync().ConfigureAwait(false);
        InstallResult result;
        try
        {
            var asyncOp = manager.InstallPackageAsync(package, options);
            if (onProgress is not null)
            {
                asyncOp.Progress = (_, p) =>
                {
                    var (stage, pct, detail) = FormatProgress(p);
                    onProgress(new PackageProgress(stage, pct, detail));
                };
            }
            result = await asyncOp;
        }
        finally { OperationGate.Release(); }
        var reboot = result.RebootRequired;
        if (result.Status != InstallResultStatus.Ok)
        {
            if (result.ExtendedErrorCode?.HResult is unchecked((int)0x800704C7) or unchecked((int)0x80004004))
                return Cancelled() with { RestartRequired = reboot };
            return new(false, reboot, FormatWinGetError(result.Status, result.ExtendedErrorCode?.HResult ?? 0),
                NeedsAgreements: result.Status == InstallResultStatus.PackageAgreementsNotAccepted);
        }
        try
        {
            var after = Unique(Installed(Manager), p => p.Id, offer.Id)?.InstalledVersion;
            if (after is not null && after.Version == candidate.TargetVersion)
                return new(true, reboot, Loc.Tr($"Откат выполнен: {offer.InstalledVersion} → {candidate.TargetVersion}."));
        }
        catch { /* read-back is best-effort */ }
        return new(false, reboot, Loc.Tr("WinGet сообщил об успехе, но откат ещё не подтверждён."));
    }

    /// <summary>W11: install a package from OUR install catalog by its exact WinGet ID.
    /// Dependencies are allowed (SkipDependencies=false) for a fresh install; agreements are
    /// never auto-accepted. Returns a result only after WinGet reports success.</summary>
    internal static async Task<PackageResult> InstallByIdAsync(string wingetId, Func<bool> cancelled,
        Action<PackageProgress>? onProgress = null)
    {
        if (!Known(wingetId)) return new(false, false, Loc.Tr("Некорректный идентификатор WinGet."));
        if (cancelled()) return Cancelled();
        var manager = Manager;
        PackageCatalogReference? reference = null;
        ConnectResult? connect = null;
        try
        {
            // The community WinGet catalog is exposed by name; "winget" is the only catalog
            // name we accept, and the match is re-checked against the exact ID below.
            reference = manager.GetPackageCatalogByName("winget");
            connect = reference.Connect();
            if (connect.Status != ConnectResultStatus.Ok)
                return new(false, false, Loc.Tr($"Каталог WinGet недоступен ({connect.Status})."));
            var connected = connect.PackageCatalog;
            var filter = new PackageMatchFilter
            {
                Field = PackageMatchField.Id,
                Option = PackageFieldMatchOption.Equals,
                Value = wingetId,
            };
            var findOptions = new FindPackagesOptions();
            findOptions.Filters.Add(filter);
            var found = connected.FindPackages(findOptions);
            if (found.Status != FindPackagesResultStatus.Ok)
                return new(false, false, Loc.Tr($"WinGet не завершил поиск ({found.Status})."));
            if (found.WasLimitExceeded)
                return new(false, false, Loc.Tr("WinGet вернул неполный список. Повторите попытку."));
            var matches = found.Matches;
            if (matches is null || matches.Count == 0)
                return new(false, false, Loc.Tr("Пакет не найден в каталоге WinGet."));
            CatalogPackage? package = null;
            foreach (var m in matches)
            {
                var p = m.CatalogPackage;
                if (p is not null && string.Equals(p.Id, wingetId, StringComparison.OrdinalIgnoreCase)) { package = p; break; }
            }
            if (package is null) return new(false, false, Loc.Tr("Точное совпадение ID в каталоге WinGet не найдено."));
            if (package.InstalledVersion is not null) return new(true, false, Loc.Tr("Пакет уже установлен."));
            var defaultInfo = package.DefaultInstallVersion;
            if (defaultInfo is null) return new(false, false, Loc.Tr("У пакета нет доступной версии для установки."));
            var versionId = package.AvailableVersions.FirstOrDefault(k => k.Version == defaultInfo.Version
                && k.Channel == defaultInfo.Channel && k.PackageCatalogId == defaultInfo.PackageCatalog.Info.Id);
            if (versionId is null) return new(false, false, Loc.Tr("Версия пакета не найдена в каталоге WinGet."));
            var options = new InstallOptions
            {
                PackageVersionId = versionId,
                PackageInstallMode = PackageInstallMode.Silent,
                AcceptPackageAgreements = false,
                SkipDependencies = false,
            };
            if (cancelled()) return Cancelled();
            onProgress?.Invoke(new PackageProgress(Loc.Tr("подготовка"), 0, ""));
            await OperationGate.WaitAsync().ConfigureAwait(false);
            InstallResult result;
            try
            {
                var asyncOp = manager.InstallPackageAsync(package, options);
                if (onProgress is not null)
                {
                    asyncOp.Progress = (_, p) =>
                    {
                        var (stage, pct, detail) = FormatProgress(p);
                        onProgress(new PackageProgress(stage, pct, detail));
                    };
                }
                result = await asyncOp;
            }
            finally { OperationGate.Release(); }
            var reboot = result.RebootRequired;
            if (result.Status != InstallResultStatus.Ok)
            {
                if (result.ExtendedErrorCode?.HResult is unchecked((int)0x800704C7) or unchecked((int)0x80004004))
                    return Cancelled() with { RestartRequired = reboot };
                return new(false, reboot, FormatWinGetError(result.Status, result.ExtendedErrorCode?.HResult ?? 0),
                    NeedsAgreements: result.Status == InstallResultStatus.PackageAgreementsNotAccepted);
            }
            try
            {
                var after = Unique(Installed(Manager), p => p.Id, wingetId)?.InstalledVersion;
                if (after is not null) return new(true, reboot, Loc.Tr("Установлено"));
            }
            catch { /* read-back is best-effort */ }
            return new(false, reboot, Loc.Tr("WinGet сообщил об успехе, но установка ещё не подтверждена."));
        }
        catch (Exception ex)
        {
            return new(false, false, Loc.Tr($"Ошибка WinGet: {ex.Message}"));
        }
        finally
        {
            // WinRT projection lifetime is managed by GC/CsWinRT (see note above).
        }
    }
}
