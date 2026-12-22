using System.Security.AccessControl;
using System.Security.Principal;

namespace Wc.Core.Platform;

/// <summary>
/// Evaluates binary location and filesystem DACL protection for OptiBox.exe.
/// A binary living outside Program Files or writable by a non-admin user can be
/// replaced between launches or used with a same-user tampering attack; stationary
/// installation via install.ps1 places it in Program Files with admin-only write ACLs.
/// </summary>
public static class BinarySecurity
{
    public sealed record BinarySecurityInfo(
        bool Exists,
        bool InstalledInProgramFiles,
        bool AdminOnlyWriteAcl,
        string Summary);

    private static readonly SecurityIdentifier SystemSid =
        new(WellKnownSidType.LocalSystemSid, null);

    private static readonly SecurityIdentifier AdminsSid =
        new(WellKnownSidType.BuiltinAdministratorsSid, null);

    // NT SERVICE\TrustedInstaller (owner and writer on Windows-protected Program Files assets).
    private static readonly SecurityIdentifier TrustedInstallerSid =
        new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

    private static readonly FileSystemRights WriteOrControlRights =
        FileSystemRights.WriteData |
        FileSystemRights.AppendData |
        FileSystemRights.WriteExtendedAttributes |
        FileSystemRights.WriteAttributes |
        FileSystemRights.DeleteSubdirectoriesAndFiles |
        FileSystemRights.Delete |
        FileSystemRights.ChangePermissions |
        FileSystemRights.TakeOwnership;

    public static bool IsInstalledInProgramFiles(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return false;
        try
        {
            var fullExe = Path.GetFullPath(exePath);
            foreach (var pf in new[]
                     {
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                     })
            {
                if (string.IsNullOrWhiteSpace(pf)) continue;
                var fullPf = Path.GetFullPath(pf).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (fullExe.StartsWith(fullPf + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Returns true when <paramref name="path"/> exists, is not a reparse point, is owned
    /// by SYSTEM / Administrators / TrustedInstaller, and grants write/delete/permission-change
    /// rights ONLY to SYSTEM / Administrators / TrustedInstaller (plus CreatorOwner only on
    /// inherited container templates). Any non-admin write/modify/take-ownership ACE returns false.
    /// </summary>
    public static bool HasAdminOnlyWriteAcl(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var isFile = File.Exists(path);
            var isDir = !isFile && Directory.Exists(path);
            if (!isFile && !isDir) return false;
            if (SafeFileOps.IsReparsePoint(path)) return false;

            FileSystemSecurity sec = isFile
                ? new FileInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access)
                : new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);

            var owner = sec.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (owner is null || !IsTrustedAdminSid(owner))
                return false;

            var rules = sec.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
            var seenTrustedAllow = false;
            foreach (FileSystemAccessRule rule in rules)
            {
                if (rule.AccessControlType != AccessControlType.Allow) continue;
                if (rule.IdentityReference is not SecurityIdentifier sid) return false;

                var rights = rule.FileSystemRights;
                var raw = (uint)rights;
                // GenericAll (0x10000000) or GenericWrite (0x40000000) or any concrete write/control bit.
                var grantsWrite = (rights & WriteOrControlRights) != 0 || (raw & 0x50000000u) != 0;

                if (IsTrustedAdminSid(sid))
                {
                    if ((rights & FileSystemRights.ReadAndExecute) != 0 || (raw & 0x90000000u) != 0)
                        seenTrustedAllow = true;
                    continue;
                }

                // On directories, CREATOR OWNER (S-1-3-0) inherit-only templates grant rights to future
                // files; reject them if write bits exist so a non-admin cannot abuse creator privileges.
                if (grantsWrite)
                    return false;
            }
            return seenTrustedAllow;
        }
        catch
        {
            return false;
        }
    }

    public static BinarySecurityInfo DescribeBinarySecurity(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return new BinarySecurityInfo(false, false, false, Loc.Tr("путь исполняемого файла неизвестен"));

        var inPf = IsInstalledInProgramFiles(exePath);
        var exeAdminAcl = HasAdminOnlyWriteAcl(exePath);
        var dir = Path.GetDirectoryName(exePath);
        var dirAdminAcl = dir is not null && HasAdminOnlyWriteAcl(dir);
        var aclProtected = exeAdminAcl && dirAdminAcl;

        var summary = (inPf, aclProtected) switch
        {
            (true, true) => Loc.Tr("установлено в Program Files (ACL только для администраторов)"),
            (true, false) => Loc.Tr("установлено в Program Files, но ACL допускает запись не-администратором"),
            (false, true) => Loc.Tr("портативный запуск (ACL только для администраторов)"),
            (false, false) => Loc.Tr("портативный запуск (папка доступна пользователю; для защиты используйте install.ps1)"),
        };
        return new BinarySecurityInfo(true, inPf, aclProtected, summary);
    }

    private static bool IsTrustedAdminSid(SecurityIdentifier sid) =>
        sid.Equals(SystemSid) || sid.Equals(AdminsSid) || sid.Equals(TrustedInstallerSid);
}
