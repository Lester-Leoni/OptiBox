using System.Runtime.InteropServices;

namespace Wc.Core.Clean;

/// <summary>Recycle only, never retry as a permanent delete. Use one STA operation
/// per chunk. A missing callback, a missing destination or a non-success HRESULT
/// can never become a receipt, even if the old pathname has disappeared.</summary>
internal static class WindowsRecycler
{
    internal const uint RecycleOnDelete = 0x00080000; // FOFX_RECYCLEONDELETE
    internal const uint RecycleTransfer = 0x80;       // TSF_DELETE_RECYCLE_IF_POSSIBLE
    // COPYENGINE_S_DONT_PROCESS_CHILDREN: Shell returns this success HRESULT on PostDeleteItem
    // after moving an item into $Recycle.Bin; it is non-zero (bit 31 = 0) and signals no recursion.
    internal const int CopyEngineDontProcessChildren = 0x00270008;
    private const uint NoConnectedElements = 0x2000;
    private const uint NoCopyHooks = 0x00800000;
    private const uint EarlyFailure = 0x00100000;
    private const uint NoErrorUi = 0x0400;
    private const uint Silent = 0x0004;
    private const uint WarnPermanent = 0x4000;
    internal const uint Flags = RecycleOnDelete | NoConnectedElements | NoCopyHooks |
        EarlyFailure | NoErrorUi | Silent | WarnPermanent;
    private static readonly Guid OperationClass = new("3AD05575-8857-4850-9277-11B85BDB8E09");

    internal static bool IsRecycle(uint flags) => (flags & RecycleTransfer) != 0;
    internal static bool Confirmed(bool authorised, int status, nint destination) =>
        authorised && destination != 0 && (status == 0 || status == CopyEngineDontProcessChildren);

    private static readonly Lazy<System.Collections.Concurrent.BlockingCollection<Action>> StaWorkQueue =
        new(() => new System.Collections.Concurrent.BlockingCollection<Action>());

    static WindowsRecycler()
    {
        _ = StaWorkQueue.Value;
        var worker = new Thread(() =>
        {
            foreach (var work in StaWorkQueue.Value.GetConsumingEnumerable())
            {
                try { work(); } catch { /* item callbacks own receipts */ }
            }
        }) { IsBackground = true, Name = "OptiBox recycle STA worker" };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
    }

    internal static IReadOnlyDictionary<string, DeleteOutcome> Recycle(
        IReadOnlyList<CleanItem> files, nint owner, Func<bool>? cancelled,
        Func<string, bool>? isRuleBlocked = null)
    {
        var receipts = new Dictionary<string, DeleteOutcome>(StringComparer.OrdinalIgnoreCase);
        if (files.Count == 0 || Platform.UserContext.IsRedirected) return receipts;
        void Work()
        {
            try { Run(files, owner, cancelled, isRuleBlocked, receipts); }
            catch (Exception) { /* preserve only positive, per-item receipts already observed */ }
        }
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA) Work();
        else
        {
            // Reuse one long-lived STA shell worker for all background chunks instead of
            // creating and joining a fresh thread per 200 files.
            using var done = new ManualResetEventSlim(false);
            StaWorkQueue.Value.Add(() =>
            {
                try { Work(); }
                finally { done.Set(); }
            });
            done.Wait();
        }
        return receipts;
    }

    private static void Run(IReadOnlyList<CleanItem> files, nint owner, Func<bool>? cancelled,
        Func<string, bool>? isRuleBlocked, Dictionary<string, DeleteOutcome> receipts)
    {
        var type = Type.GetTypeFromCLSID(OperationClass, throwOnError: true)!;
        var operation = (IFileOperation)Activator.CreateInstance(type)!;
        var queued = new List<(IRecycleShellItem Shell, RecycleProgress Sink)>();
        var performStarted = false;
        try
        {
            if (operation.SetOperationFlags(Flags) != 0 ||
                (owner != 0 && operation.SetOwnerWindow(owner) != 0)) return;
            var iid = typeof(IRecycleShellItem).GUID;
            foreach (var item in files)
            {
                if (cancelled?.Invoke() == true) break;
                if (isRuleBlocked?.Invoke(item.RuleId) == true)
                {
                    receipts[item.Path] = DeleteOutcome.Running;
                    continue;
                }
                if (SHCreateItemFromParsingName(item.Path, 0, in iid, out var shell) != 0 || shell is null)
                    continue;
                var sink = new RecycleProgress(item, cancelled, isRuleBlocked);
                queued.Add((shell, sink)); // keep the RCW and progress sink alive until completion
                if (operation.DeleteItem(shell, sink) != 0) return;
            }
            if (queued.Count == 0 || cancelled?.Invoke() == true) return;
            performStarted = true;
            var result = operation.PerformOperations();
            // Some operations can succeed before a later item aborts. No aggregate
            // result is evidence of the fate of a particular file.
            if (operation.GetAnyOperationsAborted(out var aborted) != 0 || result != 0 || aborted)
                return;
        }
        finally
        {
            var itemsState = queued
                .Select(q => (q.Sink.Path, q.Sink.Outcome, q.Sink.WasPreDeleteCalled))
                .ToArray();
            FinalizeReceipts(files, itemsState, performStarted, cancelled?.Invoke() == true, receipts);
            Marshal.ReleaseComObject(operation);
            foreach (var (shell, _) in queued) Marshal.ReleaseComObject(shell);
        }
    }

    internal static void FinalizeReceipts(
        IReadOnlyList<CleanItem> files,
        IReadOnlyList<(string Path, DeleteOutcome Outcome, bool Attempted)> queued,
        bool performStarted,
        bool isCancelled,
        Dictionary<string, DeleteOutcome> receipts)
    {
        foreach (var (path, outcome, attempted) in queued)
        {
            if (attempted)
            {
                // Preserve confirmed deletions and actual per-item outcomes observed during callbacks.
                receipts[path] = outcome;
            }
            else if (isCancelled)
            {
                // Never reached PreDeleteItem before/during cancellation: report Cancelled, not Failed.
                receipts[path] = DeleteOutcome.Cancelled;
            }
            else
            {
                receipts[path] = performStarted ? DeleteOutcome.Failed : DeleteOutcome.Failed;
            }
        }
        if (isCancelled)
        {
            foreach (var file in files)
                receipts.TryAdd(file.Path, DeleteOutcome.Cancelled);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(string path, nint bindContext,
        in Guid iid, [MarshalAs(UnmanagedType.Interface)] out IRecycleShellItem? item);

    // Preserve the Windows SDK vtable order, including the methods we never invoke.
    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        [PreserveSig] int Advise(nint sink, out uint cookie);
        [PreserveSig] int Unadvise(uint cookie);
        [PreserveSig] int SetOperationFlags(uint flags);
        [PreserveSig] int SetProgressMessage(nint message);
        [PreserveSig] int SetProgressDialog(nint dialog);
        [PreserveSig] int SetProperties(nint changes);
        [PreserveSig] int SetOwnerWindow(nint owner);
        [PreserveSig] int ApplyPropertiesToItem(nint item);
        [PreserveSig] int ApplyPropertiesToItems(nint items);
        [PreserveSig] int RenameItem(nint item, nint name, nint sink);
        [PreserveSig] int RenameItems(nint items, nint name);
        [PreserveSig] int MoveItem(nint item, nint parent, nint name, nint sink);
        [PreserveSig] int MoveItems(nint items, nint parent);
        [PreserveSig] int CopyItem(nint item, nint parent, nint name, nint sink);
        [PreserveSig] int CopyItems(nint items, nint parent);
        [PreserveSig] int DeleteItem([MarshalAs(UnmanagedType.Interface)] IRecycleShellItem item,
            [MarshalAs(UnmanagedType.Interface)] IRecycleProgressSink sink);
        [PreserveSig] int DeleteItems(nint items);
        [PreserveSig] int NewItem(nint parent, uint attributes, nint name, nint template, nint sink);
        [PreserveSig] int PerformOperations();
        [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }
}

[ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IRecycleShellItem
{
    [PreserveSig] int BindToHandler(nint context, in Guid handler, in Guid iid, out nint result);
    [PreserveSig] int GetParent(out nint parent);
    [PreserveSig] int GetDisplayName(uint mode, [MarshalAs(UnmanagedType.LPWStr)] out string name);
}

[ComVisible(true), Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IRecycleProgressSink
{
    [PreserveSig] int StartOperations();
    [PreserveSig] int FinishOperations(int status);
    [PreserveSig] int PreRenameItem(uint flags, nint item, nint name);
    [PreserveSig] int PostRenameItem(uint flags, nint item, nint name, int status, nint result);
    [PreserveSig] int PreMoveItem(uint flags, nint item, nint folder, nint name);
    [PreserveSig] int PostMoveItem(uint flags, nint item, nint folder, nint name, int status, nint result);
    [PreserveSig] int PreCopyItem(uint flags, nint item, nint folder, nint name);
    [PreserveSig] int PostCopyItem(uint flags, nint item, nint folder, nint name, int status, nint result);
    [PreserveSig] int PreDeleteItem(uint flags, [MarshalAs(UnmanagedType.Interface)] IRecycleShellItem item);
    [PreserveSig] int PostDeleteItem(uint flags, nint item, int status, nint result);
    [PreserveSig] int PreNewItem(uint flags, nint folder, nint name);
    [PreserveSig] int PostNewItem(uint flags, nint folder, nint name, nint template, uint attributes, int status, nint result);
    [PreserveSig] int UpdateProgress(uint total, uint done);
    [PreserveSig] int ResetTimer();
    [PreserveSig] int PauseTimer();
    [PreserveSig] int ResumeTimer();
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed class RecycleProgress : IRecycleProgressSink
{
    private const int Abort = unchecked((int)0x80004004);
    private const uint FileSystemPath = 0x80058000; // SIGDN_FILESYSPATH
    private readonly CleanItem _file;
    private readonly Func<bool>? _cancelled;
    private readonly Func<string, bool>? _isRuleBlocked;
    private bool _authorised;
    internal string Path => _file.Path;
    internal bool WasPreDeleteCalled { get; private set; }
    internal DeleteOutcome Outcome { get; private set; } = DeleteOutcome.Cancelled;

    internal RecycleProgress(CleanItem item, Func<bool>? cancelled, Func<string, bool>? isRuleBlocked = null) =>
        (_file, _cancelled, _isRuleBlocked) = (item, cancelled, isRuleBlocked);

    public int PreDeleteItem(uint flags, IRecycleShellItem item)
    {
        WasPreDeleteCalled = true;
        _authorised = false;
        Outcome = DeleteOutcome.Unsafe;
        try
        {
            if (_cancelled?.Invoke() == true) { Outcome = DeleteOutcome.Cancelled; return Abort; }
            if (_isRuleBlocked?.Invoke(_file.RuleId) == true) { Outcome = DeleteOutcome.Running; return Abort; }
            if (!WindowsRecycler.IsRecycle(flags) || item.GetDisplayName(FileSystemPath, out var name) != 0 ||
                !string.Equals(name, Path, StringComparison.OrdinalIgnoreCase)) return Abort;
            // Re-open and compare volume/file ID, size and UTC time immediately before the move.
            var check = SafeDeleter.VerifyForRecycle(_file);
            if (check != DeleteOutcome.Verified) { Outcome = check; return Abort; }
            Outcome = DeleteOutcome.Failed;
            _authorised = true;
            return 0;
        }
        catch { return Abort; }
    }

    public int PostDeleteItem(uint flags, nint item, int status, nint result)
    {
        if (WindowsRecycler.Confirmed(_authorised, status, result)) Outcome = DeleteOutcome.DeletedRecycled;
        _authorised = false;
        return Outcome == DeleteOutcome.DeletedRecycled ? 0 : Abort;
    }

    public int StartOperations() => 0;
    public int FinishOperations(int status) => 0;
    public int PreRenameItem(uint flags, nint item, nint name) => Abort;
    public int PostRenameItem(uint flags, nint item, nint name, int status, nint result) => Abort;
    public int PreMoveItem(uint flags, nint item, nint folder, nint name) => Abort;
    public int PostMoveItem(uint flags, nint item, nint folder, nint name, int status, nint result) => Abort;
    public int PreCopyItem(uint flags, nint item, nint folder, nint name) => Abort;
    public int PostCopyItem(uint flags, nint item, nint folder, nint name, int status, nint result) => Abort;
    public int PreNewItem(uint flags, nint folder, nint name) => Abort;
    public int PostNewItem(uint flags, nint folder, nint name, nint template, uint attributes, int status, nint result) => Abort;
    public int UpdateProgress(uint total, uint done) => 0;
    public int ResetTimer() => 0;
    public int PauseTimer() => 0;
    public int ResumeTimer() => 0;
}
