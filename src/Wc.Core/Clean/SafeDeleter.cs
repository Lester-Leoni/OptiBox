using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using Wc.Core.Journal;
using Wc.Core.Platform;

namespace Wc.Core.Clean;

public enum DeleteMode { Recycle, Permanent }
public enum DeleteOutcome { DeletedRecycled, DeletedPermanent, Locked, NotFound, Denied, Unsafe, Failed, Verified, Changed, Cancelled, Running, AuditUnavailable }

/// <summary>Win32 FILE_ID_INFO plus creation time to detect replacement, including reuse.</summary>
public readonly record struct CleanFileIdentity(ulong Volume, ulong Low, ulong High, long CreationTime);

/// <summary>Only the explicit permanent route may request disposition by handle.
/// Recycling has its own narrow interface and requires an individual positive receipt.</summary>
public sealed class SafeDeleter
{
    private const int AuditRotateBytes = 4 * 1024 * 1024;
    private const int AuditKeepRotated = 7;
    private readonly string _auditDir;
    private int _auditWriteFailures;
    internal delegate IReadOnlyDictionary<string, DeleteOutcome> RecycleBatch(
        IReadOnlyList<CleanItem> files, nint owner, Func<bool>? cancelled);
    internal delegate IReadOnlyDictionary<string, DeleteOutcome> RecycleBatchEx(
        IReadOnlyList<CleanItem> files, nint owner, Func<bool>? cancelled, Func<string, bool>? isRuleBlocked);
    private readonly RecycleBatchEx _recycle;

    public bool IncludeFullPathsInAudit { get; set; }
    private readonly object _auditKeyGate = new();
    private Func<byte[]?>? _auditKeyProvider;
    private bool _auditKeyResolved;
    private byte[]? _auditKeyValue;
    internal Func<byte[]?> AuditKeyProvider
    {
        get => _auditKeyProvider ??= DefaultAuditKey;
        set
        {
            lock (_auditKeyGate)
            {
                _auditKeyProvider = value;
                _auditKeyResolved = false;
                _auditKeyValue = null;
            }
        }
    }
    internal Action<string>? AuditLineWriter { get; set; }
    public int AuditWriteFailures => _auditWriteFailures;
    public void ResetAuditFailures() => _auditWriteFailures = 0;

    public SafeDeleter(string? auditDir = null) : this(auditDir, WindowsRecycler.Recycle) { }

    internal SafeDeleter(string? auditDir, RecycleBatch recycle)
        : this(auditDir, (files, owner, cancelled, _) => recycle(files, owner, cancelled)) { }

    internal SafeDeleter(string? auditDir, RecycleBatchEx recycle)
    {
        _auditDir = auditDir ?? WcPaths.AuditDir();
        _recycle = recycle;
        Platform.SafeFileOps.EnsureSafeDirectory(_auditDir);
    }

    // Capture from a handle, never from the path string or file length alone.
    internal static CleanFileIdentity? CaptureIdentity(string path, long bytes, DateTime lastWriteUtc)
    {
        try
        {
            using var handle = OpenPinned(path, forDelete: false, out _);
            if (handle.IsInvalid || !TrySnapshot(handle, out var identity, out var length, out var stamp))
                return null;
            return length == bytes && stamp == lastWriteUtc.ToFileTimeUtc() ? identity : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    internal static bool MatchesSnapshot(CleanItem item, CleanFileIdentity current, long length, long lastWrite) =>
        item.Identity is { } expected && (current.Low | current.High) != 0 &&
        expected == current && item.Bytes == length && item.LastWriteUtc.ToFileTimeUtc() == lastWrite;

    private static bool TrySnapshot(SafeFileHandle h, out CleanFileIdentity identity,
        out long bytes, out long stamp)
    {
        identity = default;
        bytes = stamp = 0;
        const int fileIdInfo = 18;
        if (!GetFileInformationByHandle(h, out var info) ||
            !GetFileInformationByHandleEx(h, fileIdInfo, out var id, (uint)Marshal.SizeOf<FILE_ID_INFO>()) ||
            (id.Low | id.High) == 0 || info.nNumberOfLinks != 1 ||
            ((FileAttributes)info.dwFileAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                SafeFileOps.RemoteContentAttributes)) != 0)
            return false;
        static long Ticks(System.Runtime.InteropServices.ComTypes.FILETIME time) =>
            ((long)time.dwHighDateTime << 32) | (uint)time.dwLowDateTime;
        identity = new(id.Volume, id.Low, id.High, Ticks(info.ftCreationTime));
        bytes = ((long)info.nFileSizeHigh << 32) | info.nFileSizeLow;
        stamp = Ticks(info.ftLastWriteTime);
        return true;
    }

    private static DeleteOutcome CheckPinned(CleanItem item, SafeFileHandle handle, int openError)
    {
        if (handle.IsInvalid)
            return openError switch
            {
                ErrorFileNotFound or ErrorPathNotFound => DeleteOutcome.NotFound,
                ErrorAccessDenied => DeleteOutcome.Denied,
                _ => DeleteOutcome.Locked,
            };
        var final = SafeFileOps.FinalPathOf(handle);
        if (final is null || !string.Equals(final, SafeFileOps.ExpectedFinalPath(item.Path), StringComparison.OrdinalIgnoreCase)
            || !DeletionPathPolicy.IsAllowedFile(final, out _)
            || !TrySnapshot(handle, out var live, out var size, out var stamp))
            return DeleteOutcome.Unsafe;
        return MatchesSnapshot(item, live, size, stamp) ? DeleteOutcome.Verified : DeleteOutcome.Changed;
    }

    internal (DeleteOutcome Outcome, long Bytes) DeletePermanent(CleanItem item, Guid sessionId)
    {
        try
        {
            using (var h = OpenPinned(item.Path, forDelete: true, out var error))
            {
                var outcome = CheckPinned(item, h, error);
                if (outcome != DeleteOutcome.Verified) return (outcome, 0);
                // P2-2: write-ahead audit — permanent deletion MUST NOT proceed without an intent record.
                if (!TryAppendAudit(item.Path, item.Bytes, DeleteMode.Permanent, item.RuleId, sessionId, stage: "intent"))
                    return (DeleteOutcome.AuditUnavailable, 0);
                if (!DeleteByHandle(h))
                {
                    TryAppendAudit(item.Path, item.Bytes, DeleteMode.Permanent, item.RuleId, sessionId, stage: "outcome", outcome: "Failed");
                    return (DeleteOutcome.Failed, 0);
                }
            }
            if (File.Exists(item.Path))
            {
                TryAppendAudit(item.Path, item.Bytes, DeleteMode.Permanent, item.RuleId, sessionId, stage: "outcome", outcome: "Failed");
                return (DeleteOutcome.Failed, 0);
            }
            TryAppendAudit(item.Path, item.Bytes, DeleteMode.Permanent, item.RuleId, sessionId, stage: "outcome", outcome: "DeletedPermanent");
            return (DeleteOutcome.DeletedPermanent, item.Bytes);
        }
        catch (Exception ex)
        {
            AppendAuditError(item.Path, ex, sessionId);
            return (DeleteOutcome.Failed, 0);
        }
    }

    // Compatibility for the low-level audit test. Production uses only scan-bound items.
    internal (DeleteOutcome Outcome, long Bytes) Delete(string path, DeleteMode mode, string ruleId, Guid sessionId)
    {
        if (mode != DeleteMode.Permanent) return (DeleteOutcome.Unsafe, 0);
        var f = new FileInfo(path);
        if (!f.Exists) return (DeleteOutcome.NotFound, 0);
        var item = new CleanItem(CleanEngine.ItemId(path), ruleId, "", path, f.Length, f.LastWriteTimeUtc)
            { Identity = CaptureIdentity(path, f.Length, f.LastWriteTimeUtc) };
        return DeletePermanent(item, sessionId);
    }

    internal static DeleteOutcome VerifyForRecycle(CleanItem item)
    {
        try
        {
            // One probe WITH DELETE access requested: Windows sharing rules then reject a file
            // held without ShareDelete (sharing violation -> Locked). Merely requesting DELETE
            // on a handle never deletes it (disposition is only set in DeletePermanent).
            using var h = OpenPinned(item.Path, forDelete: true, out var err);
            return CheckPinned(item, h, err);
        }
        catch { return DeleteOutcome.Failed; }
    }

    internal List<(string Path, DeleteOutcome Outcome, long Bytes)> DeleteBatchRecycled(
        IReadOnlyList<CleanItem> verified, Guid sessionId,
        Action<int, int>? progress = null, Func<bool>? cancelled = null, nint recycleWarningOwner = default,
        Func<string, bool>? isRuleBlocked = null, Action? onChunkBoundary = null)
    {
        var results = new List<(string, DeleteOutcome, long)>(verified.Count);
        const int chunkSize = 200;
        for (var offset = 0; offset < verified.Count; offset += chunkSize)
        {
            if (cancelled?.Invoke() == true) break;
            if (offset > 0) onChunkBoundary?.Invoke();
            var chunk = verified.Skip(offset).Take(chunkSize).ToArray();
            var handles = new List<SafeFileHandle>(chunk.Length);
            var ready = new List<CleanItem>(chunk.Length);
            try
            {
                foreach (var item in chunk)
                {
                    if (isRuleBlocked?.Invoke(item.RuleId) == true)
                    {
                        results.Add((item.Path, DeleteOutcome.Running, 0));
                        continue;
                    }
                    try
                    {
                        var h = OpenPinned(item.Path, forDelete: false, out var err);
                        handles.Add(h);
                        var result = CheckPinned(item, h, err);
                        if (result != DeleteOutcome.Verified)
                            results.Add((item.Path, result, 0));
                        else
                            ready.Add(item);
                    }
                    catch (Exception ex)
                    {
                        AppendAuditError(item.Path, ex, sessionId);
                        results.Add((item.Path, DeleteOutcome.Failed, 0));
                    }
                }

                if (ready.Count != 0)
                {
                    if (cancelled?.Invoke() == true) break;
                    IReadOnlyDictionary<string, DeleteOutcome>? receipts = null;
                    try { receipts = _recycle(ready, recycleWarningOwner, cancelled, isRuleBlocked); }
                    catch (Exception ex) { AppendAuditError(ready[0].Path, ex, sessionId); }
                    var wasCancelled = cancelled?.Invoke() == true;
                    foreach (var item in ready)
                    {
                        // No fallback and no inference from a missing or unreadable path.
                        DeleteOutcome outcome;
                        if (receipts is not null && receipts.TryGetValue(item.Path, out var result)
                            && result is DeleteOutcome.DeletedRecycled or DeleteOutcome.Cancelled or DeleteOutcome.Changed
                                or DeleteOutcome.Unsafe or DeleteOutcome.Locked or DeleteOutcome.Denied
                                or DeleteOutcome.NotFound or DeleteOutcome.Running)
                        {
                            outcome = result;
                        }
                        else
                        {
                            outcome = wasCancelled ? DeleteOutcome.Cancelled : DeleteOutcome.Failed;
                        }
                        long bytes = 0;
                        if (outcome == DeleteOutcome.DeletedRecycled)
                        {
                            bytes = item.Bytes;
                            TryAppendAudit(item.Path, bytes, DeleteMode.Recycle, item.RuleId, sessionId, stage: "outcome", outcome: "DeletedRecycled");
                        }
                        results.Add((item.Path, outcome, bytes));
                    }
                }
            }
            finally
            {
                foreach (var h in handles) h.Dispose();
            }
            progress?.Invoke(Math.Min(offset + chunkSize, verified.Count), verified.Count);
        }
        return results;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_ID_INFO
    {
        public ulong Volume;
        public ulong Low;
        public ulong High;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out FILE_ID_INFO info, uint length);

    // ---------------- handle-based primitives ----------------

    private const uint AccessDelete = 0x00010000;
    private const uint FileReadAttributes = 0x0080;
    private const uint Synchronize = 0x00100000;
    private const uint ShareRead = 0x1;
    private const uint ShareDelete = 0x4;
    private const uint OpenExisting = 3;
    private const uint FlagOpenReparsePoint = 0x00200000;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;

    /// <summary>Opens the file itself (never a symlink target). Attributes-only for the
    /// recycle path (no sharing conflict with the shell's move), DELETE for permanent.</summary>
    internal static Microsoft.Win32.SafeHandles.SafeFileHandle OpenPinned(string path, bool forDelete, out int error)
    {
        var access = FileReadAttributes | Synchronize | (forDelete ? AccessDelete : 0);
        var h = CreateFileW(path, access, forDelete ? ShareRead : ShareRead | ShareDelete, IntPtr.Zero, OpenExisting, FlagOpenReparsePoint, IntPtr.Zero);
        error = h.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        return h;
    }

    private static bool DeleteByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        // FileDispositionInfoEx: DELETE | POSIX_SEMANTICS | IGNORE_READONLY_ATTRIBUTE (Win10 1709+).
        var ex = 0x1u | 0x2u | 0x10u;
        if (SetFileInformationByHandle(handle, 21, ref ex, sizeof(uint))) return true;
        // Fallback: classic FileDispositionInfo (delete on close).
        uint classic = 1;
        return SetFileInformationByHandle(handle, 4, ref classic, 1);
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess,
        uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle hFile,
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

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle hFile,
        out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    /// <summary>Queries the current user's Recycle Bin across all drives (items count and total bytes).</summary>
    public static (bool Ok, long Items, long Bytes) QueryRecycleBin()
    {
        if (UserContext.IsRedirected) return (false, 0, 0);
        var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
        var hr = SHQueryRecycleBinW(null, ref info);
        return hr == 0 ? (true, info.i64NumItems, info.i64Size) : (false, 0, 0);
    }

    /// <summary>Empties the Recycle Bin for all drives (no confirmation, no UI).</summary>
    public static bool EmptyRecycleBin()
    {
        if (UserContext.IsRedirected) return false;
        const uint SherbNoConfirmation = 0x1;
        const uint SherbNoProgressUi = 0x2;
        const uint SherbNoSound = 0x4;
        var result = SHEmptyRecycleBinW(IntPtr.Zero, null, SherbNoConfirmation | SherbNoProgressUi | SherbNoSound);
        // Do not convert E_UNEXPECTED into a successful receipt.
        return result == 0 || result == 1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string? pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBinW(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    // ---------------- audit log ----------------

    public string AuditFile => Path.Combine(_auditDir, "deletion-audit.jsonl");

    private static byte[]? DefaultAuditKey() =>
        JournalMac.Machine().DeriveSubkey("optibox/audit-path/v1"u8, 32);

    private byte[]? ResolveAuditKey()
    {
        lock (_auditKeyGate)
        {
            if (_auditKeyResolved) return _auditKeyValue;
            _auditKeyValue = AuditKeyProvider();
            _auditKeyResolved = true;
            return _auditKeyValue;
        }
    }

    internal string ComputePathHash(string path)
    {
        // Derive once per deleter/batch: JournalMac.Machine() re-reads the key and re-asserts
        // ACLs on key/dir/index, which is far too expensive to repeat for every audit line.
        var key = ResolveAuditKey();
        if (key is null || key.Length == 0) return "unavailable";
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).ToUpperInvariant();
        var mac = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(normalized));
        return "hmac:" + Convert.ToHexString(mac);
    }

    private void WriteAuditLine(string line, bool durable = false)
    {
        if (AuditLineWriter is { } custom)
            custom(line);
        else
            SafeFileOps.AppendLineRotated(AuditFile, line, AuditRotateBytes, AuditKeepRotated, flushToDisk: durable);
    }

    private bool TryAppendAudit(string path, long bytes, DeleteMode mode, string ruleId, Guid sessionId,
        string? stage = null, string? outcome = null)
    {
        try
        {
            var record = new AuditRecord(
                DateTime.UtcNow,
                IncludeFullPathsInAudit ? path : null,
                ComputePathHash(path),
                bytes,
                mode.ToString(),
                ruleId,
                sessionId,
                stage,
                outcome);
            var line = JsonSerializer.Serialize(record);
            WriteAuditLine(line, durable: stage == "intent");
            return true;
        }
        catch
        {
            _auditWriteFailures++;
            return false;
        }
    }

    private void AppendAuditError(string path, Exception ex, Guid sessionId)
    {
        try
        {
            var errorText = IncludeFullPathsInAudit ? ex.Message : ex.GetType().Name;
            var line = JsonSerializer.Serialize(new AuditErrorRecord(
                DateTime.UtcNow,
                IncludeFullPathsInAudit ? path : null,
                ComputePathHash(path),
                sessionId,
                errorText));
            WriteAuditLine(line);
        }
        catch
        {
            _auditWriteFailures++;
        }
    }

    private sealed record AuditRecord(
        DateTime TsUtc,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Path,
        string PathHash,
        long Bytes,
        string Mode,
        string RuleId,
        Guid SessionId,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Stage = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Outcome = null);

    private sealed record AuditErrorRecord(
        DateTime TsUtc,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Path,
        string PathHash,
        Guid SessionId,
        string Error);
}
