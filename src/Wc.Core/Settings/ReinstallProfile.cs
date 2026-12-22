using System.Security.Principal;
using Microsoft.Win32;
using Windows.Management.Deployment;
using Wc.Core.Catalog;
using Wc.Core.Platform;
using Wc.Core.Primitives;
using Wc.Core.Startup;

namespace Wc.Core.Settings;

// A preference is an invitation to REVIEW a topic, not a mutable operation or
// a catalog command. No machine-specific state is part of the portable format.
public sealed record ReinstallChoices(bool Startup = false, bool Diagnostics = false, bool Apps = false)
{
    public bool Any => Startup || Diagnostics || Apps;
}

public enum ReinstallEdition { Unrecognized, HomeOrPro, EnterpriseOrEducation }
public enum ReinstallPolicy { Unreadable, Unconfigured, Zero, Required, Optional, Other }
public sealed record ReinstallDevice(int Build, bool Client, bool Is64Bit, ReinstallEdition Edition)
{
    public bool Supported => Client && Is64Bit && Build >= 19041;
}

public sealed record ReinstallPolicyPair(ReinstallPolicy Device, ReinstallPolicy User);
public sealed record ReinstallCount(int Count, bool Partial);
public sealed record ReinstallPlan(ReinstallChoices Requested, ReinstallDevice Device,
    ReinstallCount? Startup, ReinstallPolicyPair? Diagnostics, ReinstallCount? Apps);

public static class ReinstallProfile
{
    private const string PolicyPath = @"Software\Policies\Microsoft\Windows\DataCollection";

    internal sealed record Readers(Func<ReinstallDevice> Device, Func<CancellationToken, ReinstallCount?> Startup,
        Func<ReinstallPolicyPair> Diagnostics, Func<CancellationToken, ReinstallCount> Apps);

    public static ReinstallPlan Inspect(ReinstallChoices requested, CancellationToken token)
    {
        CheckContext();
        return Inspect(requested, token, new(ReadDevice, ct => Summarize(StartupInventory.Read(ct)),
            () => new(ReadPolicy(RegistryHive.LocalMachine), ReadPolicy(RegistryHive.CurrentUser)), CountPackages));
    }

    internal static void CheckContext()
    {
        using var impersonated = WindowsIdentity.GetCurrent(ifImpersonating: true);
        if (impersonated is not null || UserContext.IsRedirected || NativeProcess.IsElevated() || !Environment.UserInteractive)
            throw new UnauthorizedAccessException();
    }

    // Never turn missing access or a cancelled scan into a count of zero. An
    // unrequested or unsupported topic has no evidence and is never probed.
    internal static ReinstallPlan Inspect(ReinstallChoices requested, CancellationToken token, Readers probes)
    {
        token.ThrowIfCancellationRequested();
        if (!requested.Any) throw new ArgumentException(nameof(requested));
        var os = probes.Device();
        token.ThrowIfCancellationRequested();
        if (!os.Supported) return new(requested, os, null, null, null);
        T? Observe<T>(bool selected, Func<T?> read) where T : class
        {
            token.ThrowIfCancellationRequested();
            if (!selected) return null;
            try { return read(); }
            catch (Exception ex) when (Recoverable(ex)) { return null; }
            finally { token.ThrowIfCancellationRequested(); }
        }

        return new(requested, os,
            Observe(requested.Startup, () => probes.Startup(token)),
            Observe(requested.Diagnostics, probes.Diagnostics),
            Observe(requested.Apps, () => probes.Apps(token)));
    }

    private static bool Recoverable(Exception ex) =>
        ex is not (OperationCanceledException or OutOfMemoryException or AccessViolationException);

    internal static ReinstallCount? Summarize(StartupSnapshot snapshot)
    {
        if (snapshot.Reports.Count == 0 || snapshot.Reports.All(s => s.Coverage == StartupCoverage.Unavailable))
            return null;
        return new(snapshot.Items.Count, snapshot.Reports.Any(s => s.Coverage != StartupCoverage.Read) ||
            Enum.GetValues<StartupOrigin>().Except(snapshot.Reports.Select(s => s.Origin)).Any());
    }

    private static ReinstallDevice ReadDevice()
    {
        using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var cv = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", writable: false);
        object? Read(string name) => cv?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        return new(OsBuild.Current(), Read("InstallationType") is "Client",
            Environment.Is64BitOperatingSystem, ClassifyEdition(Read("EditionID") as string));
    }

    // Treat only well-known IDs as hints. Even for known editions neither of
    // these two GPO registry values attests the effective policy or MDM state.
    internal static ReinstallEdition ClassifyEdition(string? edition) => edition switch
    {
        "Core" or "CoreN" or "CoreSingleLanguage" or "Professional" or "ProfessionalN"
            => ReinstallEdition.HomeOrPro,
        "Enterprise" or "EnterpriseN" or "EnterpriseS" or "EnterpriseSN" or "Education" or "EducationN"
            => ReinstallEdition.EnterpriseOrEducation,
        _ => ReinstallEdition.Unrecognized
    };

    private static ReinstallPolicy ReadPolicy(RegistryHive hive)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var policy = root.OpenSubKey(PolicyPath, writable: false);
            if (policy is null) return ReinstallPolicy.Unconfigured;
            const string name = "AllowTelemetry";
            if (!policy.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase))
                return ReinstallPolicy.Unconfigured;
            if (policy.GetValueKind(name) != RegistryValueKind.DWord) return ReinstallPolicy.Other;
            return DecodePolicy(policy.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames));
        }
        catch (Exception error) when (Recoverable(error)) { return ReinstallPolicy.Unreadable; }
    }

    internal static ReinstallPolicy DecodePolicy(object? raw) => raw switch
    {
        null => ReinstallPolicy.Unreadable,
        0 => ReinstallPolicy.Zero,
        1 => ReinstallPolicy.Required,
        3 => ReinstallPolicy.Optional,
        _ => ReinstallPolicy.Other
    };

    // Aggregate only, never expose account, package, executable or location in
    // the portable file. A name match is NOT evidence of safe uninstallability.
    private static ReinstallCount CountPackages(CancellationToken token)
    {
        var supported = CatalogStore.Applicable(CatalogStore.LoadEmbedded(EmbeddedCatalog.Apps))
            .SelectMany(row => row.Payload).Where(op => op.Op == "appx")
            .Select(op => op.Package).OfType<string>().Where(name => !AppxService.IsProtected(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (supported.Count == 0) return new(0, false);
        var distinct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool partial = false;
        foreach (var package in new PackageManager().FindPackagesForUser(""))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (package.IsFramework || package.IsResourcePackage) continue;
                if (package.Id?.Name is not { Length: > 0 } name) { partial = true; continue; }
                if (supported.Contains(name)) distinct.Add(name);
            }
            catch (Exception error) when (Recoverable(error)) { partial = true; }
        }
        return new(distinct.Count, partial);
    }
}
