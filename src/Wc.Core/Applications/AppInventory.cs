using System.Globalization;
using System.Security.Principal;
using Microsoft.Win32;
using Wc.Core.Catalog;
using Wc.Core.Platform;
using Wc.Core.Primitives;
using Windows.ApplicationModel;
using Windows.Management.Deployment;

namespace Wc.Core.Applications;

public enum AppOrigin { User, Machine, Machine32, Package }
public enum AppType { Desktop, Msi, Store }
public enum AppRoute { Protected, WindowsSettings, StoreRemoval }
public sealed record AppImage(string File, int Index);
public sealed record AppRecord(AppOrigin Origin, AppType Type, string Id, string Title, string Publisher,
    string Version, AppRoute Route, string Package = "", string Family = "", string? Location = null,
    AppImage? Image = null, long? EstimatedBytes = null)
{
    public bool Desktop => Origin != AppOrigin.Package;
    public bool Markable => Route is AppRoute.StoreRemoval or AppRoute.WindowsSettings;
    public bool Matches(string term) => Title.Contains(term, StringComparison.CurrentCultureIgnoreCase) ||
        Publisher.Contains(term, StringComparison.CurrentCultureIgnoreCase) || Id.Contains(term, StringComparison.OrdinalIgnoreCase);
}

public sealed record AppSnapshot(string Sid, AppRecord[] Items, AppOrigin[] Incomplete);

/// <summary>Only registered apps for this interactive profile and machine. Never reads
/// UninstallString or runs an installed program. A display name is not an identity.</summary>
public static class AppInventory
{
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    internal static bool Recoverable(Exception e) => e is not
        (OperationCanceledException or OutOfMemoryException or AccessViolationException or StackOverflowException);
    internal static string Clean(string? value, int max = 240) =>
        new string((value ?? "").Take(max).Select(c => char.IsControl(c) ||
            char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or
            UnicodeCategory.ParagraphSeparator ? ' ' : c).ToArray()).Trim();

    public static AppSnapshot Read(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var impersonating = WindowsIdentity.GetCurrent(ifImpersonating: true);
        string sid = UserContext.CurrentProcessSid();
        if (sid.Length == 0 || impersonating != null || UserContext.IsRedirected ||
            NativeProcess.IsElevated() || !Environment.UserInteractive) throw new UnauthorizedAccessException();
        var probes = new Dictionary<AppOrigin, Func<IEnumerable<AppRecord?>>>
        {
            [AppOrigin.User] = () => ReadDesktop(AppOrigin.User, token),
            [AppOrigin.Machine] = () => ReadDesktop(AppOrigin.Machine, token),
            [AppOrigin.Package] = () => ReadPackages(token)
        };
        if (Environment.Is64BitOperatingSystem)
            probes.Add(AppOrigin.Machine32, () => ReadDesktop(AppOrigin.Machine32, token));
        return Collect(sid, probes, token);
    }

    internal static AppSnapshot Collect(string sid, IReadOnlyDictionary<AppOrigin, Func<IEnumerable<AppRecord?>>> probes,
        CancellationToken token, int limit = 4096)
    {
        List<AppRecord> apps = [];
        HashSet<AppOrigin> incomplete = [];
        foreach (var (source, probe) in probes)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                int count = 0;
                var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in probe())
                {
                    token.ThrowIfCancellationRequested();
                    if (++count > limit) { incomplete.Add(source); break; }
                    if (item == null || item.Origin != source || !ids.Add(item.Id)) { incomplete.Add(source); continue; }
                    apps.Add(item);
                }
            }
            catch (Exception e) when (Recoverable(e)) { incomplete.Add(source); }
        }
        token.ThrowIfCancellationRequested();
        // Never pick one of multiple package versions or a partial package list for removal.
        var duplicate = apps.Where(a => !a.Desktop).GroupBy(a => a.Package, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows = apps.Select(a => !a.Desktop && (incomplete.Contains(AppOrigin.Package) || duplicate.Contains(a.Package))
            ? a with { Route = AppRoute.Protected } : a)
            .OrderBy(a => a.Title, StringComparer.CurrentCultureIgnoreCase).ThenBy(a => a.Origin)
            .ThenBy(a => a.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        return new(sid, rows, incomplete.ToArray());
    }

    private static IEnumerable<AppRecord?> ReadDesktop(AppOrigin origin, CancellationToken token)
    {
        var hive = origin == AppOrigin.User ? RegistryHive.CurrentUser : RegistryHive.LocalMachine;
        var view = origin == AppOrigin.Machine32 ? RegistryView.Registry32 : RegistryView.Registry64;
        using var root = RegistryKey.OpenBaseKey(hive, view);
        using var key = root.OpenSubKey(Uninstall, writable: false);
        if (key == null) yield break;
        foreach (string id in key.GetSubKeyNames())
        {
            token.ThrowIfCancellationRequested();
            AppRecord? item = null;
            try
            {
                using var app = key.OpenSubKey(id, writable: false);
                if (app != null)
                {
                    object? Field(string prop) => app.GetValue(prop, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    string? name = Field("DisplayName") as string;
                    if (string.IsNullOrWhiteSpace(name)) continue; // not an ARP application
                    item = DesktopRecord(origin, id, name, Field("Publisher") as string,
                        Field("DisplayVersion") as string, Field("WindowsInstaller") is 1,
                        Field("SystemComponent") is 1 || Field("NoRemove") is 1 || Field("ParentKeyName") != null,
                        Field("InstallLocation") as string, Field("DisplayIcon") as string,
                        Field("EstimatedSize") is int kb && kb > 0 ? kb * 1024L : null);
                }
            }
            catch (Exception e) when (Recoverable(e)) { }
            yield return item;
        }
    }

    internal static AppRecord? DesktopRecord(AppOrigin origin, string id, string name, string? publisher,
        string? version, bool installer, bool component, string? folder, string? icon, long? size)
    {
        if (origin == AppOrigin.Package || id.Length == 0 || Clean(id, 256) != id || id.Contains('\\') ||
            Clean(name).Length == 0) return null;
        var title = Clean(name);
        bool msi = installer && Guid.TryParseExact(id, "B", out _);
        bool readOnly = component || (installer && !msi) || Sensitive(name) || Sensitive(id);
        return new(origin, msi ? AppType.Msi : AppType.Desktop, id, title, Clean(publisher), Clean(version),
            readOnly ? AppRoute.Protected : AppRoute.WindowsSettings,
            Location: folder == null ? null : Path.TrimEndingDirectorySeparator(folder.Trim()),
            Image: AppFiles.ParseIcon(icon), EstimatedBytes: size);
    }

    internal static bool Sensitive(string name)
    {
        var key = new string(name.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        return key.Contains("microsoftedge") || key.Contains("msedge") || key.Contains("webview") ||
            key.Contains("onedrive") || key.Contains("windowsdefender") || key.Contains("microsoftdefender") ||
            key.Contains("windowssecurity") || key.Contains("windowsupdate") || key.Contains("windowsstore") ||
            key.Contains("appinstaller") || key.StartsWith("microsoftwindowsclient", StringComparison.Ordinal) ||
            key.Contains("visualc") && key.Contains("redistributable") || key.Contains("dotnetruntime");
    }

    internal static HashSet<string> AllowedPackages() => CatalogStore.Applicable(CatalogStore.LoadEmbedded(EmbeddedCatalog.Apps))
        .SelectMany(entry => entry.Payload).Where(op => op.Op == "appx" && !string.IsNullOrWhiteSpace(op.Package))
        .Select(op => op.Package!).ToHashSet(StringComparer.OrdinalIgnoreCase);

    // These conditions are checked again on live OS objects in the broker, never trusted from the view.
    internal static bool Eligible(string name, HashSet<string> allowed, bool signedByStore, bool component) =>
        !component && signedByStore && allowed.Contains(name) && !AppxService.IsProtected(name) && !Sensitive(name);

    internal static bool EligibleUserPackage(string name, bool signedByStore, bool component) =>
        !component && signedByStore && !AppxService.IsProtected(name) && !Sensitive(name);

    internal static bool EligibleUserPackage(Package pkg) =>
        EligibleUserPackage(pkg.Id.Name, pkg.SignatureKind == PackageSignatureKind.Store,
            pkg.IsFramework || pkg.IsResourcePackage || pkg.IsBundle || pkg.IsOptional || pkg.IsDevelopmentMode);

    internal static bool Eligible(Package pkg, HashSet<string> allowed) =>
        Eligible(pkg.Id.Name, allowed, pkg.SignatureKind == PackageSignatureKind.Store,
            pkg.IsFramework || pkg.IsResourcePackage || pkg.IsBundle || pkg.IsOptional || pkg.IsDevelopmentMode);

    private static IEnumerable<AppRecord?> ReadPackages(CancellationToken token)
    {
        var pm = new PackageManager();
        foreach (var pkg in pm.FindPackagesForUser(""))
        {
            token.ThrowIfCancellationRequested();
            AppRecord? item = null;
            try
            {
                if (pkg.IsFramework || pkg.IsResourcePackage || pkg.IsBundle) continue;
                var id = pkg.Id;
                var ver = id.Version;
                string title = Optional(() => pkg.DisplayName);
                string publisher = Optional(() => pkg.PublisherDisplayName);
                var logo = Optional(() => pkg.Logo is { IsFile: true, IsUnc: false } uri && uri.Host.Length == 0
                    ? uri.LocalPath : "");
                bool allowedRemoval = EligibleUserPackage(pkg);
                item = new(AppOrigin.Package, AppType.Store, id.FullName, title.Length != 0 ? title : id.Name,
                    publisher.Length != 0 ? publisher : Clean(id.Publisher),
                    $"{ver.Major}.{ver.Minor}.{ver.Build}.{ver.Revision}",
                    allowedRemoval ? AppRoute.StoreRemoval : AppRoute.Protected,
                    id.Name, id.FamilyName, Image: AppFiles.ParseIcon(logo, package: true));
            }
            catch (Exception e) when (Recoverable(e)) { }
            yield return item;
        }
    }

    private static string Optional(Func<string> read)
    {
        try { return Clean(read(), 259); }
        catch (Exception e) when (Recoverable(e)) { return ""; }
    }
}
