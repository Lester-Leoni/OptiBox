using Microsoft.Win32;

namespace Wc.Core.Status;

/// <summary>
/// Read-only snapshot of key OS security features and large system disk items.
/// Every property is nullable / zero when unavailable so the caller never guesses.
/// Never elevates, never writes, never touches the network, and never throws.
/// </summary>
public sealed record SystemSecuritySnapshot(
    bool? SecureBootEnabled,
    bool? MemoryIntegrityEnabled,
    bool? TamperProtectionEnabled,
    bool? TrimEnabled,
    long? HiberfilBytes,
    bool? WindowsOldPresent);

public static class SystemSecurityProbe
{
    public static SystemSecuritySnapshot Read(string? systemDriveRoot = null)
    {
        var secureBoot = ParseDwordFlag(ReadHklmDword(
            @"SYSTEM\CurrentControlSet\Control\SecureBoot\State", "UEFISecureBootEnabled"));
        var hvci = ParseDwordFlag(ReadHklmDword(
            @"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity", "Enabled"));
        var tamper = ParseTamperProtection(ReadHklmDword(
            @"SOFTWARE\Microsoft\Windows Defender\Features", "TamperProtection"));
        var trim = ParseTrimEnabled(ReadHklmDword(
            @"SYSTEM\CurrentControlSet\Control\FileSystem", "NtfsDisableDeleteNotify"));

        var root = string.IsNullOrWhiteSpace(systemDriveRoot)
            ? (Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\")
            : systemDriveRoot;

        return new SystemSecuritySnapshot(
            secureBoot,
            hvci,
            tamper,
            trim,
            ReadFileSizeSafe(Path.Combine(root, "hiberfil.sys")),
            DirectoryExistsSafe(Path.Combine(root, "Windows.old")));
    }

    internal static bool? ParseDwordFlag(int? value) => value switch
    {
        1 => true,
        0 => false,
        _ => null,
    };

    // Windows Defender stores TamperProtection as 5 (on) or 4 (off) on current builds; 1/0 are accepted defensively.
    internal static bool? ParseTamperProtection(int? value) => value switch
    {
        5 or 1 => true,
        4 or 0 => false,
        _ => null,
    };

    // NtfsDisableDeleteNotify: 0 means TRIM is enabled; 1 means disabled.
    internal static bool? ParseTrimEnabled(int? value) => value switch
    {
        0 => true,
        1 => false,
        _ => null,
    };

    private static int? ReadHklmDword(string subKey, string valueName)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(subKey, writable: false);
            var raw = key?.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            return raw is int i ? i : null;
        }
        catch
        {
            return null;
        }
    }

    private static long? ReadFileSizeSafe(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0;
        }
        catch
        {
            return null;
        }
    }

    private static bool? DirectoryExistsSafe(string path)
    {
        try
        {
            if (Directory.Exists(path)) return true;
            var root = Path.GetDirectoryName(path);
            return root is not null && Directory.Exists(root) ? false : null;
        }
        catch
        {
            return null;
        }
    }
}
