using Windows.Management.Deployment;
using Wc.Core.Changes;

namespace Wc.Core.Primitives;

/// <summary>
/// AppX bloatware removal (Debloat Manager parity). The hard whitelist lives here AND
/// in the catalog validator - the server-side check cannot be bypassed by a caller.
/// Removal is for the CURRENT user (Store-reinstallable) and is honestly reported as
/// ChangeKind.Irreversible: there is no journal rollback for uninstalled packages.
/// </summary>
public sealed class AppxService
{
    public static readonly IReadOnlyList<string> ProtectedPackages =
    [
        "Microsoft.WindowsStore", "Microsoft.StorePurchaseApp", "Microsoft.DesktopAppInstaller",
        "Microsoft.Windows.ShellExperienceHost", "Microsoft.Windows.StartMenuExperienceHost",
        "Microsoft.SecHealthUI", "Microsoft.SecHealth", "Microsoft.WindowsCalculator",
        "Microsoft.WindowsNotepad", "Microsoft.Paint", "Microsoft.ScreenSketch",
        "Microsoft.Windows.Photos", "Microsoft.HEIFImageExtension", "Microsoft.VP9VideoExtensions",
        "Microsoft.WebMediaExtensions", "Microsoft.WebpImageExtension", "Microsoft.RawImageExtension",
        "Microsoft.UI.Xaml.2.8", "Microsoft.NET.Native.Framework.2.2", "Microsoft.NET.Native.Runtime.2.2",
        "Microsoft.VCLibs.140.00", "Microsoft.VCLibs.140.00.UWPDesktop", "Microsoft.WindowsTerminal",
        "Microsoft.LanguageExperiencePackru-RU", "Microsoft.LanguageExperiencePacken-US",
        "Microsoft.Windows.Search", "MicrosoftWindows.Client.CBS", "MicrosoftWindows.Client.Core",
        "MicrosoftWindows.Client.WebExperience", "Microsoft.LockApp", "Microsoft.AccountsControl",
        "Microsoft.AAD.BrokerPlugin", "Microsoft.BioEnrollment", "Microsoft.CredDialogHost",
        "Microsoft.Windows.CloudExperienceHost", "Microsoft.Windows.Apprep.ChxApp",
        "Microsoft.Win32WebViewHost", "Microsoft.ECApp", "Microsoft.WebView2Runtime",
        "Microsoft.MicrosoftEdge.Stable",
    ];

    public static bool IsProtected(string packageName)
    {
        foreach (var p in ProtectedPackages)
        {
            if (string.Equals(packageName, p, StringComparison.OrdinalIgnoreCase)) return true;
            if (packageName.StartsWith(p + ".", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public sealed record InstalledApp(string Name, string FullName);

    private static readonly Lazy<PackageManager> Manager = new(() => new PackageManager());
    private static PackageManager PackageManager => Manager.Value;

    /// <summary>Finds packages for the CURRENT user whose exact registered name matches.</summary>
    public List<InstalledApp> FindInstalled(IEnumerable<string> packageNames)
    {
        var wanted = new HashSet<string>(packageNames, StringComparer.OrdinalIgnoreCase);
        var result = new List<InstalledApp>();
        foreach (var pkg in PackageManager.FindPackagesForUser(Platform.UserContext.TargetSid ?? ""))
        {
            var name = pkg.Id?.Name;
            if (name is not null && wanted.Contains(name))
                result.Add(new InstalledApp(name, pkg.Id?.FullName ?? ""));
        }
        return result;
    }

    private static readonly string[] NoisePrefixes =
    [
        "Microsoft.NET.Native", "Microsoft.VCLibs", "Microsoft.UI.Xaml",
        "Microsoft.Services.Store", "Microsoft.Advertising", "Microsoft.XamlIsland",
        "Microsoft.Win32",
    ];

    private static bool IsNoise(string name)
    {
        foreach (var p in NoisePrefixes)
            if (name.StartsWith(p, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// ALL AppX packages installed for the CURRENT user (the real app manager view):
    /// frameworks/resource/runtime-noise filtered out, hard whitelist filtered out.
    /// Sorted alphabetically.
    /// </summary>
    public List<InstalledApp> ListUserApps()
    {
        var result = new List<InstalledApp>();
        foreach (var pkg in PackageManager.FindPackagesForUser(Platform.UserContext.TargetSid ?? ""))
        {
            try
            {
                if (pkg.IsFramework || pkg.IsResourcePackage) continue;
                var name = pkg.Id?.Name;
                var fullName = pkg.Id?.FullName;
                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(fullName)) continue;
                if (IsProtected(name) || IsNoise(name)) continue;
                result.Add(new InstalledApp(name, fullName));
            }
            catch { /* single broken package must not kill enumeration */ }
        }
        result.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        // dedupe by display name (same app can appear with several full names)
        return result.GroupBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                     .Select(g => g.First()).ToList();
    }

    /// <summary>P1-3: folder size of every requested package (bytes on disk). Shared
    /// framework files are counted per package, so sizes can add up to more than the disk
    /// usage - the UI says so instead of pretending to be exact.</summary>
    public Dictionary<string, long> MeasureSizes(IEnumerable<string> names)
    {
        var wanted = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0) return result;
        foreach (var pkg in PackageManager.FindPackagesForUser(Platform.UserContext.TargetSid ?? ""))
        {
            try
            {
                var name = pkg.Id?.Name;
                if (name is null || !wanted.Contains(name) || result.ContainsKey(name)) continue;
                var location = pkg.InstalledLocation?.Path;
                if (string.IsNullOrEmpty(location)) continue;
                result[name] = DirectorySize(location);
            }
            catch { /* one broken package must not kill the measurement */ }
        }
        return result;
    }

    /// <summary>Sum of file lengths below a folder; unreadable entries and reparse points are skipped.</summary>
    public static long DirectorySize(string path)
    {
        long total = 0;
        try
        {
            var root = new DirectoryInfo(path);
            if (!root.Exists || root.Attributes.HasFlag(FileAttributes.ReparsePoint)) return 0;
            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = false,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                ReturnSpecialDirectories = false,
            };
            var stack = new Stack<DirectoryInfo>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var dir = stack.Pop();
                try
                {
                    foreach (var entry in dir.EnumerateFileSystemInfos("*", opts))
                    {
                        if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                        if (entry is DirectoryInfo sub) stack.Push(sub);
                        else if (entry is FileInfo f) total += f.Length;
                    }
                }
                catch { /* folder path unreadable */ }
            }
        }
        catch { /* folder path unreadable */ }
        return total;
    }

    /// <summary>Removes for the current user; deprovision (new users never get it) is opt-in.</summary>
    public Change Remove(ChangeSet cs, string packageName, bool deprovision = false, string? expectedFullName = null)
    {
        var target = $"appx {packageName}";
        if (IsProtected(packageName))
        {
            var refused = new Change(ChangeKind.Refused, target, Loc.Tr("ЗАЩИТА: пакет в белом списке системных пакетов"), null);
            cs.Add(refused);
            return refused;
        }

        if (Platform.UserContext.IsRedirected)
        {
            // PackageManager removes for the CALLING account only; the agent runs as the
            // administrator whose password was typed into UAC. Refuse honestly instead of
            // removing the app from the wrong account.
            var other = new Change(ChangeKind.Refused, target,
                Loc.Tr("агент запущен под другой учётной записью администратора: приложение удаляется только для неё. Войдите в Windows под этим пользователем с правами администратора"), null);
            cs.Add(other);
            return other;
        }

        InstalledApp? installed;
        if (expectedFullName != null)
        {
            // Selection from the Applications page: never substitute a newer build, a
            // different publisher, or a same-name package, including after UAC.
            var matches = PackageManager.FindPackagesForUser("")
                .Where(p => string.Equals(p.Id.Name, packageName, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (deprovision || matches.Length != 1 || matches[0].Id.FullName != expectedFullName ||
                !Applications.AppInventory.Eligible(matches[0], Applications.AppInventory.AllowedPackages()))
            {
                var refused = new Change(ChangeKind.Refused, target,
                    Loc.Tr("Цель удаления не подтверждена. Обновите список приложений."), null);
                cs.Add(refused);
                return refused;
            }
            installed = new(packageName, expectedFullName);
        }
        else installed = FindInstalled([packageName]).FirstOrDefault();
        if (installed is null)
        {
            var na = new Change(ChangeKind.NotApplicable, target, Loc.Tr("пакет не установлен для текущего пользователя"), null);
            cs.Add(na);
            return na;
        }

        try
        {
            var removal = PackageManager.RemovePackageAsync(installed.FullName);
            removal.AsTask().Wait(TimeSpan.FromMinutes(5));
            if (removal.Status != Windows.Foundation.AsyncStatus.Completed)
                throw new InvalidOperationException($"RemovePackageAsync failed: {removal.ErrorCode?.Message ?? removal.Status.ToString()}");

            string deprovisionNote = "";
            var deprovisionFailed = false;
            // audit 29.11 §6: every failing branch goes through Fail so the structured
            // Change flag - not the note text - decides the DeprovisionFailed count
            string Fail(string note)
            {
                deprovisionFailed = true;
                return note;
            }
            if (deprovision)
            {
                // PackageManager has no provisioned-removal API; use the proven
                // child-process pattern (2.1.3 parity) for the provisioning store.
                try
                {
                    var script = """
                        $ErrorActionPreference = 'Stop'
                        $target = $env:WC_PKG
                        if ([string]::IsNullOrWhiteSpace($target)) { 'ERR missing target'; exit 1 }
                        $pkgs = @(Get-AppxProvisionedPackage -Online | Where-Object { $_.DisplayName -eq $target })
                        if ($pkgs.Count -eq 0) { 'NONE'; exit 0 }
                        try {
                            $pkgs | Remove-AppxProvisionedPackage -Online -ErrorAction Stop | Out-Null
                        } catch {
                            'ERR ' + $_.Exception.Message
                            exit 1
                        }
                        $left = @(Get-AppxProvisionedPackage -Online | Where-Object { $_.DisplayName -eq $target }).Count
                        'REMOVED=' + $pkgs.Count + ';LEFT=' + $left
                        """;
                    var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
                    var psExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                    var run = Platform.ProcessProbe.RunWithExit(psExe,
                        ["-NoProfile", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden", "-EncodedCommand", encoded],
                        300_000,
                        new Dictionary<string, string> { ["WC_PKG"] = packageName });
                    var output = run?.Output;
                    var lastLine = output?.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
                    deprovisionNote = run is null
                        ? Fail(Loc.Tr("; deprovision не удался: powershell не завершился за 300 с"))
                        : lastLine switch
                        {
                            _ when lastLine is not null && lastLine.StartsWith("REMOVED=", StringComparison.Ordinal)
                                   && lastLine.EndsWith(";LEFT=0", StringComparison.Ordinal)
                                => Loc.Tr("; deprovision выполнен (проверено)"),
                            "NONE"
                                => Loc.Tr("; deprovision не требуется: пакет не был провижинирован"),
                            _ when lastLine is not null && lastLine.Contains(";LEFT=", StringComparison.Ordinal)
                                => Fail(Loc.Tr("; deprovision не удался: пакет остался в хранилище провижининга")),
                            _ => Fail(Loc.Tr("; deprovision не удался: ") + Shorten(output ?? ""))
                        };
                }
                catch (Exception dex)
                {
                    deprovisionNote = Fail(Loc.Tr($"; deprovision не удался: {dex.Message}"));
                }
            }

            // read-back verify
            if (FindInstalled([packageName]).Count > 0)
                throw new InvalidOperationException($"AppX removal not verified: {packageName}");

            var change = new Change(ChangeKind.Irreversible, target,
                Loc.Tr($"удалён для текущего пользователя{deprovisionNote}. Отката нет - возврат из Microsoft Store."), null,
                deprovisionFailed: deprovisionFailed);
            cs.Add(change);
            return change;
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            var refused = new Change(ChangeKind.Refused, target, Loc.Tr($"удаление не удалось: {ex.Message}"), null);
            cs.Add(refused);
            return refused;
        }
    }

    /// <summary>One-line, bounded excerpt of a child's output for the change detail.</summary>
    private static string Shorten(string text)
    {
        var flat = string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return flat.Length <= 200 ? flat : flat[..200] + "…";
    }
}
