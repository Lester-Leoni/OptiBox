using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Wc.Core.Elevation;

internal static class PipeNative
{
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);
}

internal static class PipeProtocol
{
    public const string PipePrefix = "pipe:";
    public static readonly Encoding WireEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public sealed record Frame(
        string Type,
        string? ParentSecret = null,
        string? JobsJson = null,
        ProgressState? Progress = null,
        string? ResultJson = null);

    public static string Serialize(Frame frame) => JsonSerializer.Serialize(frame, BrokerJson.Options);

    public static Frame? Deserialize(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        return JsonSerializer.Deserialize<Frame>(line, BrokerJson.Options);
    }

    public static PipeSecurity BuildPipeSecurity()
    {
        var ps = new PipeSecurity();
        var user = WindowsIdentity.GetCurrent().User;
        if (user is not null)
            ps.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        ps.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        ps.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        return ps;
    }

    public static NamedPipeServerStream CreateServer(string pipeName) =>
        NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 65536,
            outBufferSize: 65536,
            pipeSecurity: BuildPipeSecurity());
}

/// <summary>
/// In-memory progress and cancel state for active Named Pipe broker sessions.
/// Keeps UI polling and ОТМЕНА identical without writing files to %TEMP%.
/// </summary>
internal sealed class BrokerLiveSession
{
    private static readonly ConcurrentDictionary<string, BrokerLiveSession> Active = new(StringComparer.Ordinal);

    private readonly object _gate = new();
    private ProgressState? _progress;
    private bool _cancelRequested;
    private Action? _onCancel;

    private static string NormalizeId(string sessionId) =>
        sessionId.StartsWith(PipeProtocol.PipePrefix, StringComparison.Ordinal)
            ? sessionId[PipeProtocol.PipePrefix.Length..]
            : sessionId;

    public static BrokerLiveSession Register(string sessionId)
    {
        var s = new BrokerLiveSession();
        Active[NormalizeId(sessionId)] = s;
        return s;
    }

    public static void Unregister(string sessionId) => Active.TryRemove(NormalizeId(sessionId), out _);

    public static bool TryGet(string sessionId, out BrokerLiveSession session) =>
        Active.TryGetValue(NormalizeId(sessionId), out session!);

    public ProgressState? Progress
    {
        get { lock (_gate) return _progress; }
    }

    public bool CancelRequested
    {
        get { lock (_gate) return _cancelRequested; }
    }

    public void UpdateProgress(ProgressState state)
    {
        lock (_gate) _progress = state;
    }

    private bool _dispatched;

    internal bool DispatchUnlessCancelled(Action send)
    {
        lock (_gate)
        {
            if (_cancelRequested) return false;
            _dispatched = true;
            send();
            return true;
        }
    }

    public bool Dispatched
    {
        get { lock (_gate) return _dispatched; }
    }

    public void AttachCancelHandler(Action handler)
    {
        bool alreadyCancelled;
        lock (_gate)
        {
            _onCancel = handler;
            alreadyCancelled = _cancelRequested;
        }
        if (alreadyCancelled) handler();
    }

    public bool RequestCancel()
    {
        Action? cb;
        lock (_gate)
        {
            _cancelRequested = true;
            cb = _onCancel;
        }
        try { cb?.Invoke(); } catch { /* best-effort */ }
        return true;
    }

    public void ClearCancel()
    {
        lock (_gate) _cancelRequested = false;
    }
}
