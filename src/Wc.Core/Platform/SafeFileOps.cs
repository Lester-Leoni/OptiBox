using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Wc.Core.Platform;

/// <summary>
/// Reparse-point, hardlink, and directory-ownership helpers for elevated writes in
/// user-writable locations (%TEMP%, %LOCALAPPDATA%, %ProgramData%).
/// </summary>
public static class SafeFileOps
{
    private const uint GenericWrite = 0x40000000;
    private const uint GenericRead = 0x80000000;
    private const uint DeleteAccess = 0x00010000;
    private const uint FileGenericWrite = GenericWrite | DeleteAccess | FileReadAttributes | Synchronize;
    private const uint FileReadAttributes = 0x0080;
    private const uint Synchronize = 0x00100000;
    private const uint ShareNone = 0;
    private const uint ShareAll = 0x1 | 0x2 | 0x4;
    private const uint CreateNew = 1;
    private const uint OpenExisting = 3;
    private const uint FileAttributeNormal = 0x00000080;
    private const uint FlagOpenReparsePoint = 0x00200000;
    private const uint FlagOpenNoRecall = 0x00100000;
    private const uint FlagSequentialScan = 0x08000000;
    private const uint FlagWriteThrough = 0x80000000;
    internal const FileAttributes RemoteContentAttributes = FileAttributes.Offline | (FileAttributes)0x00440000;

    /// <summary>Metadata-only open (ShareAll) verifying regular non-reparse file with a single link.</summary>
    public static bool IsSingleLinkFile(string path)
    {
        try
        {
            using var handle = CreateFileW(path, FileReadAttributes | Synchronize, ShareAll, IntPtr.Zero,
                OpenExisting, FlagOpenReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info)) return false;
            var attrs = (FileAttributes)info.dwFileAttributes;
            return !attrs.HasFlag(FileAttributes.ReparsePoint) && !attrs.HasFlag(FileAttributes.Directory)
                && info.nNumberOfLinks == 1;
        }
        catch { return false; }
    }

    public static bool IsReparsePoint(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            return attrs.HasFlag(FileAttributes.ReparsePoint);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch
        {
            // Fail closed on unexpected I/O or access errors so callers refuse the path.
            return true;
        }
    }

    public static void EnsureSafeDirectory(string dir)
    {
        var full = Path.GetFullPath(dir);
        VerifyExistingAncestorsNotReparse(full);
        Directory.CreateDirectory(full);
        if (IsReparsePoint(full))
            throw new UnauthorizedAccessException($"Refusing reparse-point directory: {full}");
    }

    private static void VerifyExistingAncestorsNotReparse(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root)) return;
        var current = Path.TrimEndingDirectorySeparator(fullPath);
        var rootTrimmed = Path.TrimEndingDirectorySeparator(root);
        while (!string.IsNullOrEmpty(current) && !string.Equals(current, rootTrimmed, StringComparison.OrdinalIgnoreCase))
        {
            if (Directory.Exists(current) && IsReparsePoint(current))
                throw new UnauthorizedAccessException($"Refusing reparse-point ancestor directory: {current}");
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;
            current = Path.TrimEndingDirectorySeparator(parent);
        }
    }

    /// <summary>
    /// Atomically writes bytes to <paramref name="targetPath"/> without following symlinks,
    /// directory junctions, or overwriting a pre-planted hardlink target.
    /// </summary>
    public static void WriteAllBytesNoFollow(string targetPath, byte[] bytes)
    {
        var fullTarget = Path.GetFullPath(targetPath);
        var dir = Path.GetDirectoryName(fullTarget)
            ?? throw new InvalidOperationException($"Invalid target path: {targetPath}");
        EnsureSafeDirectory(dir);

        // If target already exists, verify it is not a reparse point or multi-link hardlink
        // before replacing its directory entry.
        if (File.Exists(fullTarget))
            VerifyExistingTargetSafe(fullTarget);

        var tmpPath = Path.Combine(dir, $"{Path.GetFileName(fullTarget)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var handle = CreateNewNoFollow(tmpPath))
            using (var fs = new FileStream(handle, FileAccess.Write, bufferSize: 4096, isAsync: false))
            {
                fs.Write(bytes, 0, bytes.Length);
                // journal-first durability: the bytes must reach the disk before the rename and
                // before any OS mutation that relies on this record for rollback.
                fs.Flush(flushToDisk: true);
            }

            // Re-verify directory and target immediately before atomic rename/replace.
            if (IsReparsePoint(dir))
                throw new UnauthorizedAccessException($"Refusing reparse-point directory: {dir}");
            if (File.Exists(fullTarget))
                VerifyExistingTargetSafe(fullTarget);

            File.Move(tmpPath, fullTarget, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { /* best-effort cleanup */ }
            throw;
        }
    }

    public static void WriteAllTextNoFollow(string targetPath, string content, Encoding? encoding = null) =>
        WriteAllBytesNoFollow(targetPath, (encoding ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)).GetBytes(content));

    /// <summary>
    /// Appends a line safely to a log file, refusing reparse points and hardlinks (nNumberOfLinks > 1),
    /// with size-based rotation.
    /// </summary>
    public static void AppendLineRotated(string path, string line, long maxBytes = 2_000_000, int keepRotated = 3,
        bool flushToDisk = false)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) EnsureSafeDirectory(dir);

        if (File.Exists(full))
        {
            VerifyExistingTargetSafe(full);
            var info = new FileInfo(full);
            if (info.Length >= maxBytes)
            {
                for (var i = keepRotated - 1; i >= 1; i--)
                {
                    var src = $"{full}.{i}";
                    var dst = $"{full}.{i + 1}";
                    if (!File.Exists(src)) continue;
                    VerifyExistingTargetSafe(src);
                    if (File.Exists(dst)) VerifyExistingTargetSafe(dst);
                    File.Move(src, dst, overwrite: true);
                }
                if (keepRotated > 0)
                {
                    var first = $"{full}.1";
                    if (File.Exists(first)) VerifyExistingTargetSafe(first);
                    File.Move(full, first, overwrite: true);
                }
                else
                {
                    File.Delete(full);
                }
            }
        }

        AppendLineNoFollowCore(full, line, flushToDisk);
    }

    /// <summary>
    /// Appends a single UTF-8 line without rotation, refusing reparse points and hardlinks
    /// (nNumberOfLinks > 1). Use for append-only integrity files such as journal.index.
    /// </summary>
    public static void AppendLineNoFollow(string path, string line, bool flushToDisk = false)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) EnsureSafeDirectory(dir);
        AppendLineNoFollowCore(full, line, flushToDisk);
    }

    private static void AppendLineNoFollowCore(string full, string line, bool flushToDisk)
    {
        var bytes = Encoding.UTF8.GetBytes(line + Environment.NewLine);
        var durableFlags = flushToDisk ? FlagWriteThrough : 0;
        var create = CreateFileW(full, GenericWrite | FileReadAttributes | Synchronize, ShareAll, IntPtr.Zero,
            CreateNew, FileAttributeNormal | FlagOpenReparsePoint | durableFlags, IntPtr.Zero);
        if (!create.IsInvalid)
        {
            using (create)
            {
                VerifyHandleSafe(create, full);
                using var fsNew = new FileStream(create, FileAccess.Write);
                fsNew.Write(bytes, 0, bytes.Length);
                fsNew.Flush(flushToDisk);
            }
            return;
        }
        var createErr = Marshal.GetLastWin32Error();
        create.Dispose();
        if (createErr is not (ErrorFileExists or ErrorAlreadyExists))
            throw new IOException($"Cannot create file for append: {full}", createErr);

        using var h = CreateFileW(full, FileAppendData | FileReadAttributes | Synchronize, ShareAll, IntPtr.Zero,
            OpenExisting, FlagOpenReparsePoint | durableFlags, IntPtr.Zero);
        if (h.IsInvalid)
            throw new IOException($"Cannot open file for append: {full}", Marshal.GetLastWin32Error());
        VerifyHandleSafe(h, full);
        using var fs = new FileStream(h, FileAccess.Write);
        fs.Write(bytes, 0, bytes.Length);
        fs.Flush(flushToDisk);
    }

    private const uint FileAppendData = 0x0004;
    private const int ErrorFileExists = 80;
    private const int ErrorAlreadyExists = 183;

    private static SafeFileHandle CreateNewNoFollow(string tmpPath)
    {
        var h = CreateFileW(tmpPath, GenericWrite | Synchronize, ShareNone, IntPtr.Zero,
            CreateNew, FileAttributeNormal | FlagOpenReparsePoint | FlagWriteThrough, IntPtr.Zero);
        if (h.IsInvalid)
        {
            var err = Marshal.GetLastWin32Error();
            throw new IOException($"CreateNewNoFollow failed for '{tmpPath}' (Win32 {err})");
        }
        return h;
    }

    internal static void VerifyExistingTargetSafe(string path)
    {
        using var h = CreateFileW(path, FileReadAttributes | Synchronize, ShareAll, IntPtr.Zero,
            OpenExisting, FlagOpenReparsePoint, IntPtr.Zero);
        if (h.IsInvalid)
        {
            var err = Marshal.GetLastWin32Error();
            if (err is 2 or 3) return; // vanished between Exists and Open
            throw new IOException($"Cannot inspect target '{path}' (Win32 {err})");
        }
        VerifyHandleSafe(h, path);
    }

    internal static void VerifyHandleSafe(SafeFileHandle handle, string expectedPath)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw new IOException($"GetFileInformationByHandle failed for '{expectedPath}'");
        var attrs = (FileAttributes)info.dwFileAttributes;
        if (attrs.HasFlag(FileAttributes.ReparsePoint) || attrs.HasFlag(FileAttributes.Directory))
            throw new UnauthorizedAccessException($"Refusing reparse point or directory at '{expectedPath}'");
        if (info.nNumberOfLinks > 1)
            throw new UnauthorizedAccessException($"Refusing multi-link hardlink target at '{expectedPath}' (links={info.nNumberOfLinks})");
    }

    /// <summary>Opens an existing regular file for exclusive, non-following write. The returned
    /// handle is pinned (FileShare.None) and verified for links/reparse/final path by the caller's
    /// policy before any byte is written; use <see cref="TryDeleteByHandle"/> to remove it safely.</summary>
    public static SafeFileHandle OpenWriteNoFollowPinned(string path)
    {
        var full = Path.GetFullPath(path);
        var handle = CreateFileW(full, FileGenericWrite, ShareNone, IntPtr.Zero, OpenExisting,
            FileAttributeNormal | FlagOpenReparsePoint | FlagWriteThrough, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid)
                throw new IOException($"Cannot open file for pinned write '{full}' (Win32 {Marshal.GetLastWin32Error()})");
            VerifyHandleSafe(handle, full);
            var final = FinalPathOf(handle)
                ?? throw new UnauthorizedAccessException($"Cannot verify final path for '{full}'");
            if (!string.Equals(final, ExpectedFinalPath(full), StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException($"Final path mismatch for '{full}': '{final}'");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Marks an already-verified open handle for deletion on close (POSIX semantics when
    /// supported, classic disposition fallback). No path re-resolution takes place.</summary>
    public static bool TryDeleteByHandle(SafeFileHandle handle)
    {
        var flags = 0x1u | 0x2u; // FILE_DISPOSITION_FLAG_DELETE | POSIX_SEMANTICS
        if (SetFileInformationByHandle(handle, 21, ref flags, sizeof(uint))) return true;
        uint classic = 1;
        return SetFileInformationByHandle(handle, 4, ref classic, 1);
    }

    internal static FileStream OpenLocalRead(string path)
    {
        var handle = CreateFileW(path, GenericRead, (uint)FileShare.Read, IntPtr.Zero, OpenExisting,
            FlagOpenReparsePoint | FlagOpenNoRecall | FlagSequentialScan, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info))
                throw new IOException("Cannot inspect file.");
            var blocked = FileAttributes.ReparsePoint | FileAttributes.Directory | RemoteContentAttributes;
            if (((FileAttributes)info.dwFileAttributes & blocked) != 0 || info.nNumberOfLinks > 1
                || !string.Equals(FinalPathOf(handle), ExpectedFinalPath(path), StringComparison.OrdinalIgnoreCase))
                throw new IOException("File is offline, linked, or no longer at the scanned path.");
            return new FileStream(handle, FileAccess.Read);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Reads a regular, non-reparse, single-link local file enforcing <paramref name="maxBytes"/>
    /// both before and during stream reading so a growing file cannot exhaust memory.</summary>
    public static byte[] ReadAllBytesNoFollowLimited(string path, long maxBytes)
    {
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        using var fs = OpenLocalRead(path);
        if (fs.Length > maxBytes)
            throw new IOException($"File exceeds maximum allowed size ({maxBytes} bytes).");
        using var ms = new MemoryStream(capacity: (int)Math.Min(Math.Max(fs.Length, 0), Math.Min(maxBytes, 64 * 1024)));
        var buffer = new byte[16 * 1024];
        long total = 0;
        int read;
        while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new IOException($"File grew past maximum allowed size ({maxBytes} bytes).");
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    public static string ReadAllTextNoFollowLimited(string path, long maxBytes, Encoding? encoding = null) =>
        (encoding ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)).GetString(ReadAllBytesNoFollowLimited(path, maxBytes));

    // Expand short 8.3 names to the spelling returned by GetFinalPathNameByHandle.
    internal static string ExpectedFinalPath(string path)
    {
        var full = Path.GetFullPath(path);
        var buffer = new StringBuilder(1024);
        var length = GetLongPathNameW(full, buffer, (uint)buffer.Capacity);
        if (length > buffer.Capacity)
        {
            buffer = new StringBuilder((int)length + 1);
            length = GetLongPathNameW(full, buffer, (uint)buffer.Capacity);
        }
        return length == 0 ? full : buffer.ToString();
    }

    internal static string? FinalPathOf(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(1024);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        if (length > buffer.Capacity)
        {
            buffer = new StringBuilder((int)length + 1);
            length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        }
        if (length == 0) return null;
        var path = buffer.ToString();
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return null;
        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    /// <summary>Verifies an existing directory has only SYSTEM/Administrators ACLs and owner.</summary>
    public static bool IsAdminOwnedDirectorySafe(string dir)
    {
        if (IsReparsePoint(dir)) return false;
        var sec = new DirectoryInfo(dir).GetAccessControl();
        if (!sec.AreAccessRulesProtected) return false;
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var owner = sec.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (owner is null || (!owner.Equals(system) && !owner.Equals(admins))) return false;

        foreach (FileSystemAccessRule rule in sec.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow) continue;
            if (rule.IdentityReference is not SecurityIdentifier sid || (!sid.Equals(system) && !sid.Equals(admins)))
                return false;
        }
        return true;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess,
        uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition,
        uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile,
        StringBuilder path, uint capacity, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetLongPathNameW(string shortPath, StringBuilder longPath, uint capacity);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle hFile,
        out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle hFile,
        int fileInformationClass, ref uint lpFileInformation, uint dwBufferSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint dwFileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
        public uint dwVolumeSerialNumber;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint nNumberOfLinks;
        public uint nFileIndexHigh;
        public uint nFileIndexLow;
    }
}
