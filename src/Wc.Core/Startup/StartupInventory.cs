using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;
using Wc.Core.Platform;
using Wc.Core.Primitives;

namespace Wc.Core.Startup;

// The overview deliberately exposes no operation, approval key, command arguments
// or write capability. A registration is not evidence of a running process.
public enum StartupOrigin { UserRun, MachineRun, UserFolder, CommonFolder, Scheduler, Service }
public enum StartupWhen { Logon, Once, AdminOnce, Boot, ServiceStart }
public enum StartupSetting { Registered, Enabled, Disabled, Automatic, Unknown }
public enum StartupObserved { Unknown, Running, Stopped, Ready, Queued }
public enum StartupReach { User, Machine, Everyone, SpecificAccount, Unspecified }
public enum StartupCoverage { Read, Partial, Unavailable }
public enum StartupImageStatus { Unknown, Missing, Signed, Unsigned }

public sealed record StartupItem(
    StartupOrigin Origin, string Name, string Location, string? Image, StartupWhen When,
    StartupReach Scope, StartupSetting Setting, StartupObserved Observed = StartupObserved.Unknown,
    bool Hidden = false);
public sealed record StartupReport(StartupOrigin Origin, StartupCoverage Coverage, int Rows);
public sealed record StartupSnapshot(IReadOnlyList<StartupItem> Items, IReadOnlyList<StartupReport> Reports);

public static class StartupInventory
{
    internal sealed record Probe(StartupOrigin Origin, Action<Reader> Collect);

    // Per-source limits: a large or unreadable provider must not hide other sources.
    internal sealed class Reader(StartupOrigin source, CancellationToken token, int limit)
    {
        internal List<StartupItem> Items { get; } = [];
        internal bool Incomplete { get; private set; }
        internal void Skip() => Incomplete = true;
        internal void Check() => token.ThrowIfCancellationRequested();
        internal void Add(StartupItem item)
        {
            Check();
            if (item.Origin != source) throw new ArgumentException(nameof(item));
            if (Items.Count >= limit) throw new LimitException();
            Items.Add(item with { Name = Clean(item.Name), Location = Clean(item.Location),
                Image = item.Image is null ? null : Clean(item.Image) });
        }
        internal void TryRead(Action action)
        {
            Check();
            try { action(); }
            catch (Exception ex) when (CanSkip(ex)) { Skip(); }
        }
    }

    private sealed class LimitException : Exception;
    private static bool CanSkip(Exception e) => e is not (OperationCanceledException or LimitException or OutOfMemoryException or AccessViolationException);

    internal static string Clean(string input) => new(input.Take(1024).Select(c =>
        char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Format or
            UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ? ' ' : c).ToArray());

    public static StartupSnapshot Read(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var other = WindowsIdentity.GetCurrent(ifImpersonating: true);
        if (other is not null || UserContext.IsRedirected || NativeProcess.IsElevated() || !Environment.UserInteractive)
            throw new UnauthorizedAccessException();
        return Collect([
            new(StartupOrigin.UserRun, r => ReadRun(r, true)),
            new(StartupOrigin.MachineRun, r => ReadRun(r, false)),
            new(StartupOrigin.UserFolder, r => ReadFolder(r, true)),
            new(StartupOrigin.CommonFolder, r => ReadFolder(r, false)),
            new(StartupOrigin.Scheduler, StartupTasks.Read),
            new(StartupOrigin.Service, StartupServices.Read)
        ], token);
    }

    internal static StartupSnapshot Collect(IEnumerable<Probe> probes, CancellationToken token, int limit = 2048)
    {
        token.ThrowIfCancellationRequested();
        var items = new List<StartupItem>();
        var reports = new List<StartupReport>();
        foreach (var probe in probes)
        {
            token.ThrowIfCancellationRequested();
            var reader = new Reader(probe.Origin, token, limit);
            try { probe.Collect(reader); }
            catch (LimitException) { reader.Skip(); }
            catch (Exception ex) when (CanSkip(ex)) { reader.Skip(); }
            token.ThrowIfCancellationRequested();
            items.AddRange(reader.Items);
            reports.Add(new(probe.Origin, !reader.Incomplete ? StartupCoverage.Read
                : reader.Items.Count == 0 ? StartupCoverage.Unavailable : StartupCoverage.Partial, reader.Items.Count));
        }
        return new(items.ToArray(), reports.ToArray());
    }

    // Not a command-line parser. Hide ambiguous images, switches and unquoted
    // paths with spaces rather than presenting guessed paths or exposing arguments.
    internal static string? ImageOnly(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string value = raw.Trim();
        if (value[0] == '"')
        {
            int end = value.IndexOf('"', 1);
            if (end < 2 || (end + 1 < value.Length && !char.IsWhiteSpace(value[end + 1]))) return null;
            value = value[1..end];
        }
        else
        {
            int split = value.IndexOfAny([' ', '\t', '\r', '\n']);
            if (split >= 0) value = value[..split];
        }
        if (value.Length > 512 || !value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || value.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format)
            || value.IndexOfAny(['"', '/', '=', '?', '&', '|', '<', '>']) >= 0) return null;
        return value;
    }

    // StartupApproved isn't a public contract. Treat only the familiar flags as hints.
    internal static StartupSetting Approval(object? raw) => raw switch
    {
        null => StartupSetting.Registered,
        byte[] { Length: 12 } b when b[1] == 0 && b[2] == 0 && b[3] == 0 => b[0] switch
        {
            2 => StartupSetting.Enabled,
            3 => StartupSetting.Disabled,
            _ => StartupSetting.Unknown
        },
        _ => StartupSetting.Unknown
    };

    private static StartupSetting ReadApproval(RegistryKey root, string key, string name, Reader reader)
    {
        StartupSetting state = StartupSetting.Unknown;
        reader.TryRead(() =>
        {
            using var approval = root.OpenSubKey(key, writable: false);
            state = Approval(approval?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames));
        });
        return state;
    }

    private static void ReadRun(Reader reader, bool user)
    {
        var origin = user ? StartupOrigin.UserRun : StartupOrigin.MachineRun;
        using var root = RegistryKey.OpenBaseKey(user ? RegistryHive.CurrentUser : RegistryHive.LocalMachine, RegistryView.Registry64);
        foreach (bool wow in new[] { false, true })
        foreach (bool once in new[] { false, true })
        {
            if (wow && !Environment.Is64BitOperatingSystem) continue;
            string path = (wow ? StartupService.RunSubKeyWow64 : StartupService.RunSubKey) + (once ? "Once" : "");
            string location = (user ? @"HKCU\" : @"HKLM\") + path;
            reader.TryRead(() =>
            {
                using var run = root.OpenSubKey(path, writable: false);
                if (run is null) return;
                foreach (var name in run.GetValueNames())
                    reader.TryRead(() =>
                    {
                        var data = run.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                        var setting = data is not string text || string.IsNullOrWhiteSpace(text) ? StartupSetting.Unknown
                            : once ? StartupSetting.Registered : ReadApproval(root,
                                wow ? StartupService.ApprovedSubKey32 : StartupService.ApprovedSubKey, name, reader);
                        reader.Add(new(origin, name, location, ImageOnly(data as string),
                            !once ? StartupWhen.Logon : user ? StartupWhen.Once : StartupWhen.AdminOnce,
                            user ? StartupReach.User : StartupReach.Machine, setting));
                    });
            });
        }
    }

    internal static bool AllowedFolder(string path, Func<string, bool> fixedDrive, Func<string, FileAttributes> attributes)
    {
        if (!LocalIconFile.IsPlainPath(path) || !fixedDrive(path[..3])) return false;
        var part = path[..3];
        foreach (var segment in path[3..].Split('\\'))
        {
            part = Path.Combine(part, segment);
            var flags = attributes(part);
            if (!flags.HasFlag(FileAttributes.Directory) ||
                (flags & (FileAttributes.ReparsePoint | FileAttributes.Device | SafeFileOps.RemoteContentAttributes)) != 0) return false;
        }
        return true;
    }

    private static void ReadFolder(Reader reader, bool user)
    {
        var path = Environment.GetFolderPath(user ? Environment.SpecialFolder.Startup : Environment.SpecialFolder.CommonStartup,
            Environment.SpecialFolderOption.DoNotVerify);
        if (!AllowedFolder(path, root => new DriveInfo(root).DriveType == DriveType.Fixed, File.GetAttributes))
        { reader.Skip(); return; }
        using var root = RegistryKey.OpenBaseKey(user ? RegistryHive.CurrentUser : RegistryHive.LocalMachine, RegistryView.Registry64);
        // Enumerate only directory metadata. Do not open or resolve shortcuts.
        foreach (var file in new DirectoryInfo(path).EnumerateFiles())
        {
            reader.Check();
            if (file.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
            reader.TryRead(() =>
            {
                var flags = file.Attributes;
                if ((flags & (FileAttributes.ReparsePoint | FileAttributes.Device | SafeFileOps.RemoteContentAttributes)) != 0)
                { reader.Skip(); return; }
                reader.Add(new(user ? StartupOrigin.UserFolder : StartupOrigin.CommonFolder, file.Name, file.FullName, null,
                    StartupWhen.Logon, user ? StartupReach.User : StartupReach.Everyone,
                    ReadApproval(root, StartupService.ApprovedFolderSubKey, file.Name, reader),
                    Hidden: flags.HasFlag(FileAttributes.Hidden)));
            });
        }
    }

    /// <summary>
    /// Read-only, offline health check for a startup executable path:
    /// detects orphaned/missing binaries and verifies Authenticode signature without network access.
    /// </summary>
    public static StartupImageStatus InspectImageHealth(string? image)
    {
        if (string.IsNullOrWhiteSpace(image)) return StartupImageStatus.Unknown;
        string expanded;
        try { expanded = Environment.ExpandEnvironmentVariables(image.Trim()); }
        catch { return StartupImageStatus.Unknown; }
        if (!Path.IsPathFullyQualified(expanded) || !expanded.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return StartupImageStatus.Unknown;
        if (expanded.StartsWith(@"\\", StringComparison.Ordinal))
            return StartupImageStatus.Unknown;

        FileAttributes attrs;
        try { attrs = File.GetAttributes(expanded); }
        catch (FileNotFoundException) { return StartupImageStatus.Missing; }
        catch (DirectoryNotFoundException) { return StartupImageStatus.Missing; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return StartupImageStatus.Unknown;
        }

        if ((attrs & FileAttributes.Directory) != 0)
            return StartupImageStatus.Unknown;
        // Avoid recalling cloud placeholders (OneDrive) or failing on AppExecLink reparse stubs.
        if ((attrs & (FileAttributes.ReparsePoint | Platform.SafeFileOps.RemoteContentAttributes)) != 0)
            return StartupImageStatus.Unknown;

        return VerifyAuthenticodeOffline(expanded) || VerifyCatalogSignatureOffline(expanded)
            ? StartupImageStatus.Signed
            : StartupImageStatus.Unsigned;
    }

    private static bool VerifyCatalogSignatureOffline(string filePath)
    {
        var admin = IntPtr.Zero;
        var catInfo = IntPtr.Zero;
        try
        {
            if (!CryptCATAdminAcquireContext2(out admin, IntPtr.Zero, "SHA256", IntPtr.Zero, 0))
            {
                if (!CryptCATAdminAcquireContext(out admin, IntPtr.Zero, 0))
                    return false;
            }

            byte[] hash;
            using (var fs = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                uint hashSize = 0;
                CryptCATAdminCalcHashFromFileHandle2(admin, fs.SafeFileHandle, ref hashSize, null, 0);
                if (hashSize == 0)
                    CryptCATAdminCalcHashFromFileHandle(fs.SafeFileHandle, ref hashSize, null, 0);
                if (hashSize == 0) return false;
                hash = new byte[hashSize];
                if (!CryptCATAdminCalcHashFromFileHandle2(admin, fs.SafeFileHandle, ref hashSize, hash, 0)
                    && !CryptCATAdminCalcHashFromFileHandle(fs.SafeFileHandle, ref hashSize, hash, 0))
                    return false;
                if (hashSize != hash.Length) Array.Resize(ref hash, (int)hashSize);
            }

            IntPtr prev = IntPtr.Zero;
            for (var attempts = 0; attempts < 8; attempts++)
            {
                var next = CryptCATAdminEnumCatalogFromHash(admin, hash, (uint)hash.Length, 0, ref prev);
                if (next == IntPtr.Zero) break;
                // Enumeration has advanced past the previous context; release it before moving on.
                if (catInfo != IntPtr.Zero) CryptCATAdminReleaseCatalogContext(admin, catInfo, 0);
                catInfo = next;
                prev = catInfo;
                var info = new CATALOG_INFO { cbStruct = (uint)Marshal.SizeOf<CATALOG_INFO>() };
                if (CryptCATCatalogInfoFromContext(catInfo, ref info, 0)
                    && !string.IsNullOrEmpty(info.wszCatalogFile)
                    && VerifyAuthenticodeOffline(info.wszCatalogFile))
                {
                    return true; // finally releases the current (last) catalog context
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (catInfo != IntPtr.Zero && admin != IntPtr.Zero)
                CryptCATAdminReleaseCatalogContext(admin, catInfo, 0);
            if (admin != IntPtr.Zero)
                CryptCATAdminReleaseContext(admin, 0);
        }
    }

    private static bool VerifyAuthenticodeOffline(string filePath)
    {
        var actionId = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
        using var fs = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var fileInfo = new WINTRUST_FILE_INFO
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
            pcwszFilePath = filePath,
            hFile = fs.SafeFileHandle.DangerousGetHandle(),
        };
        var filePtr = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(fileInfo, filePtr, fDeleteOld: false);
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = 2,          // WTD_UI_NONE
                fdwRevocationChecks = 1, // WTD_REVOKE_WHOLECHAIN (cache-only via dwProvFlags)
                dwUnionChoice = 1,       // WTD_CHOICE_FILE
                pFile = filePtr,
                dwStateAction = 1,       // WTD_STATEACTION_VERIFY
                dwProvFlags = 0x1000,    // WTD_CACHE_ONLY_URL_RETRIEVAL
            };
            var status = WinVerifyTrust(IntPtr.Zero, ref actionId, ref data);
            data.dwStateAction = 2;      // WTD_STATEACTION_CLOSE
            WinVerifyTrust(IntPtr.Zero, ref actionId, ref data);
            return status == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            Marshal.DestroyStructure<WINTRUST_FILE_INFO>(filePtr);
            Marshal.FreeHGlobal(filePtr);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.LPWStr)] public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WINTRUST_DATA pWVTData);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CATALOG_INFO
    {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string wszCatalogFile;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminAcquireContext(out IntPtr phCatAdmin, IntPtr pgSubsystem, uint dwFlags);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminAcquireContext2(
        out IntPtr phCatAdmin, IntPtr pgSubsystem, string pwszHashAlgorithm, IntPtr pStrongHashPolicy, uint dwFlags);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminCalcHashFromFileHandle(
        Microsoft.Win32.SafeHandles.SafeFileHandle hFile, ref uint pcbHash, byte[]? pbHash, uint dwFlags);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminCalcHashFromFileHandle2(
        IntPtr hCatAdmin, Microsoft.Win32.SafeHandles.SafeFileHandle hFile, ref uint pcbHash, byte[]? pbHash, uint dwFlags);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr CryptCATAdminEnumCatalogFromHash(
        IntPtr hCatAdmin, byte[] pbHash, uint cbHash, uint dwFlags, ref IntPtr phPrevCatInfo);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATCatalogInfoFromContext(
        IntPtr hCatInfo, ref CATALOG_INFO psCatInfo, uint dwFlags);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminReleaseCatalogContext(IntPtr hCatAdmin, IntPtr hCatInfo, uint dwFlags);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminReleaseContext(IntPtr hCatAdmin, uint dwFlags);
}
