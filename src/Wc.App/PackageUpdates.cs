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

    private static CatalogPackage[] Installed(PackageManager manager)
    {
        var options = new CreateCompositePackageCatalogOptions { CompositeSearchBehavior = CompositeSearchBehavior.LocalCatalogs };
        options.Catalogs.Add(manager.GetPredefinedPackageCatalog(PredefinedPackageCatalog.OpenWindowsCatalog));
        var connection = manager.CreateCompositePackageCatalog(options).Connect();
        if (connection.Status != ConnectResultStatus.Ok)
            throw new InvalidOperationException(Loc.Tr($"Каталог WinGet недоступен ({connection.Status})."));
        var found = connection.PackageCatalog.FindPackages(new FindPackagesOptions());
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

    internal static PackageScan Search()
    {
        var manager = new PackageManager();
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
    }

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
        Resolve(new PackageManager(), offer) is { } candidate ? Terms(candidate) : [];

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
        var manager = new PackageManager();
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
        var asyncOp = manager.UpgradePackageAsync(candidate.Package, options);
        if (onProgress is not null)
        {
            asyncOp.Progress = (_, p) =>
            {
                var (stage, pct, detail) = FormatProgress(p);
                onProgress(new PackageProgress(stage, pct, detail));
            };
        }
        var result = await asyncOp;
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
            var after = Unique(Installed(new PackageManager()), p => p.Id, offer.Id)?.InstalledVersion;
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

    internal static async Task<PackageResult?> TryUninstallAsync(string title, string version)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        try
        {
            var manager = new PackageManager();
            var candidates = Installed(manager)
                .Where(p => string.Equals(p.Name?.Trim(), title.Trim(), StringComparison.CurrentCultureIgnoreCase))
                .ToArray();
            if (candidates.Length > 1 && !string.IsNullOrWhiteSpace(version))
            {
                candidates = candidates
                    .Where(p => string.Equals(p.InstalledVersion?.Version?.Trim(), version.Trim(), StringComparison.OrdinalIgnoreCase))
                    .ToArray();
            }
            if (candidates.Length != 1) return null;
            var target = candidates[0];
            var options = new UninstallOptions
            {
                PackageUninstallMode = PackageUninstallMode.Interactive,
            };
            var result = await manager.UninstallPackageAsync(target, options);
            bool reboot = result.RebootRequired;
            if (result.Status == UninstallResultStatus.Ok)
                return new(true, reboot, Loc.Tr("Удалено через WinGet."));
            if (result.ExtendedErrorCode?.HResult is unchecked((int)0x800704C7) or unchecked((int)0x80004004))
                return Cancelled() with { RestartRequired = reboot };
            return new(false, reboot, Loc.Tr($"WinGet: {result.Status}, код 0x{result.ExtendedErrorCode?.HResult ?? 0:X8}."));
        }
        catch (Exception e) when (e is not (OutOfMemoryException or AccessViolationException or StackOverflowException))
        {
            return null;
        }
    }
}
