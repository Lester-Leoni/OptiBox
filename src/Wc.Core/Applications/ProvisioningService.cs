using System.Text.RegularExpressions;
using Wc.Core.Catalog;
using Wc.Core.Platform;

namespace Wc.Core.Applications;

/// <summary>W14: OEM / all-users AppX removal. Closed allowlist = apps-oem.json (our own list)
/// plus the protected-package deny list of AppxService. Runs only in the elevated agent;
/// PowerShell receives a validated package name, never arbitrary text.</summary>
public static class ProvisioningService
{
    private static readonly Regex SafePackage = new(@"^[A-Za-z0-9][A-Za-z0-9._\-]{1,127}$", RegexOptions.CultureInvariant);

    public static bool IsAllowedPackage(string? package)
    {
        if (string.IsNullOrWhiteSpace(package) || !SafePackage.IsMatch(package)) return false;
        if (Primitives.AppxService.IsProtected(package)) return false;
        return OemCatalogStore.LoadEmbedded().Entries.Any(e => string.Equals(e.Package, package, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Removes the package for every user account (Get-AppxPackage -AllUsers |
    /// Remove-AppxPackage -AllUsers). Irreversible; the caller must have passed the restore-point
    /// gate and the allowlist check.</summary>
    public static (bool Ok, string Detail) RemoveAllUsers(string package)
    {
        if (!IsAllowedPackage(package))
            return (false, Loc.Tr("Пакет не входит в разрешённый список OEM-приложений."));
        // W14: only Store-signed packages may be removed for every user
        var script =
            $"$p = Get-AppxPackage -AllUsers -Name '{package}' -ErrorAction SilentlyContinue; " +
            "if (-not $p) { 'notfound'; return }; " +
            "$kind = @($p | Select-Object -First 1 -ExpandProperty SignatureKind); " +
            "if ($kind -ne 'Store') { 'notstore'; return }; " +
            $"$p | Remove-AppxPackage -AllUsers -ErrorAction SilentlyContinue; " +
            $"$left = Get-AppxPackage -AllUsers -Name '{package}' -ErrorAction SilentlyContinue; " +
            "if ($left) { 'partial' } else { 'removed' }";
        var result = Systems.PowerShellProbe.RunJson(script, 120_000);
        return result switch
        {
            "removed" => (true, Loc.Tr($"Приложение {package} удалено для всех пользователей.")),
            "notfound" => (false, Loc.Tr($"Приложение {package} не установлено ни у одного пользователя.")),
            "notstore" => (false, Loc.Tr($"Приложение {package} не подписано Microsoft Store — удаление для всех пользователей отклонено.")),
            "partial" => (false, Loc.Tr($"Приложение {package} удалено не для всех пользователей.")),
            _ => (false, Loc.Tr($"Не удалось удалить {package} для всех пользователей.")),
        };
    }

    /// <summary>W14: which OEM catalog packages are installed for the current user.</summary>
    public static IReadOnlyList<string> InstalledOemPackages()
    {
        try
        {
            var names = OemCatalogStore.LoadEmbedded().Entries.Select(e => e.Package).ToArray();
            return new Primitives.AppxService().FindInstalled(names).Select(a => a.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch
        {
            return [];
        }
    }

    // ---------------- W14: Sysprep (VM-only, explicit, never automatic) ----------------

    /// <summary>Detects a hypervisor guest from the SystemInformation registry values (no WMI,
    /// readable without elevation). Unknown hardware is treated as a physical machine.</summary>
    public static bool IsVirtualMachine()
    {
        try
        {
            using var root = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
            using var key = root.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\SystemInformation", writable: false);
            if (key is null) return false;
            var vendor = (key.GetValue("SystemManufacturer") as string ?? "") + " " + (key.GetValue("SystemProductName") as string ?? "");
            string[] markers = ["VMware", "VirtualBox", "Virtual Machine", "Hyper-V", "KVM", "QEMU", "Xen", "Parallels", "Bochs", "Google Compute"];
            return markers.Any(m => vendor.Contains(m, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>W14: sysprep /audit /reboot. Refuses outside a VM - this is a disposable-VM-only
    /// action that generalizes the Windows installation and reboots the machine.</summary>
    public static (bool Ok, string Detail) RunSysprepAudit()
    {
        if (!IsVirtualMachine())
            return (false, Loc.Tr("Sysprep разрешён только на виртуальной машине (обнаружено физическое оборудование)."));
        var sysprep = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32", "Sysprep", "sysprep.exe");
        if (!File.Exists(sysprep))
            return (false, Loc.Tr("sysprep.exe не найден в System32\\Sysprep."));
        var result = ProcessProbe.RunWithExit(sysprep, ["/audit", "/reboot"], 120_000);
        if (result is null)
            return (true, Loc.Tr("Sysprep запущен; система перезагружается в режим аудита (подтверждение невозможно — машина уходит в перезагрузку)."));
        return result.Value.ExitCode is 0 or 3010
            ? (true, Loc.Tr($"Sysprep запущен (код {result.Value.ExitCode}); система перезагрузится в режим аудита."))
            : (false, Loc.Tr($"Sysprep завершился с кодом {result.Value.ExitCode}."));
    }

    /// <summary>Removes the provisioned package so new user profiles do not get it.</summary>
    public static (bool Ok, string Detail) RemoveProvisioned(string package)
    {
        if (!IsAllowedPackage(package))
            return (false, Loc.Tr("Пакет не входит в разрешённый список OEM-приложений."));
        var script =
            "$p = Get-AppxProvisionedPackage -Online -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -eq '" + package + "' }; " +
            "if (-not $p) { 'notfound'; return }; " +
            "$p | Remove-AppxProvisionedPackage -Online -ErrorAction SilentlyContinue | Out-Null; " +
            "$left = Get-AppxProvisionedPackage -Online -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -eq '" + package + "' }; " +
            "if ($left) { 'failed' } else { 'removed' }";
        var result = Systems.PowerShellProbe.RunJson(script, 120_000);
        return result switch
        {
            "removed" => (true, Loc.Tr($"Provisioned-пакет {package} удалён.")),
            "notfound" => (false, Loc.Tr($"Provisioned-пакет {package} не найден.")),
            _ => (false, Loc.Tr($"Не удалось удалить provisioned-пакет {package}.")),
        };
    }
}
