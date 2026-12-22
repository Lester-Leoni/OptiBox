using Wc.Core.Changes;

namespace Wc.Core.Primitives;

// No attempt is made to infer a cache fault from a white icon. A shell notification
// has no return value, so "requested" and verified icon visibility are not equivalent.
public enum IconIntent { ShowHidden, RefreshOne }
public enum IconOutcome
{
    Cancelled, NoLocalShell, Managed, Hidden, AlreadyVisible, MissingFile, MissingTarget, MissingIcon,
    Unsupported, Unknown, Changed, VisibilityNotConfirmed, Shown, RefreshRequested, RequestFailed
}
public sealed record IconPreview(IconIntent Intent, string? Path = null, string? Target = null, string? Icon = null);

internal sealed record ShellSession(string Sid, int SessionId, int ShellPid);
internal sealed record IconItem(string Path, string Version, string? Target = null, string? Icon = null);
internal sealed record IconObservation(IconItem? Item, IconOutcome? Problem = null);

internal interface IIconShell
{
    ShellSession? Current();
    bool Managed { get; }
    bool Hidden { get; }
    IconObservation Inspect(string path);
    ChangeKind Show();
    void RequestRefresh(string path);
}

public sealed class IconRepair
{
    private readonly IIconShell _shell;
    public IconRepair() : this(new CurrentIconShell()) { }
    internal IconRepair(IIconShell shell) => _shell = shell;

    // The picker, consent, preference read-back and Shell notification run on the UI
    // thread. Only the bounded local metadata probe goes off-thread. No broker or UAC.
    public async Task<IconOutcome> RunAsync(IconIntent intent, Func<string?> choose, Func<IconPreview, bool> approve)
    {
        bool requested = false;
        try
        {
            var actor = _shell.Current();
            if (actor is null) return IconOutcome.NoLocalShell;
            if (_shell.Managed) return IconOutcome.Managed;
            bool hidden = _shell.Hidden;
            if (intent == IconIntent.ShowHidden)
            {
                if (!hidden) return IconOutcome.AlreadyVisible;
                if (!approve(new(intent))) return IconOutcome.Cancelled;
                if (_shell.Current() != actor) return IconOutcome.Changed;
                if (_shell.Managed) return IconOutcome.Managed;
                if (!_shell.Hidden) return IconOutcome.AlreadyVisible;
                requested = true;
                return _shell.Show() switch
                {
                    ChangeKind.Change => IconOutcome.Shown,
                    ChangeKind.Skip => IconOutcome.AlreadyVisible,
                    _ => IconOutcome.VisibilityNotConfirmed
                };
            }
            if (intent != IconIntent.RefreshOne) return IconOutcome.Unsupported;
            if (hidden) return IconOutcome.Hidden;
            string? path = choose();
            if (string.IsNullOrEmpty(path)) return IconOutcome.Cancelled;
            if (!LocalIconFile.IsPlainPath(path)) return IconOutcome.Unsupported;
            if (_shell.Current() != actor) return IconOutcome.Changed;
            var first = await Task.Run(() => _shell.Inspect(path));
            if (first.Problem is { } problem) return problem;
            if (first.Item is not { } item || item.Path != path) return IconOutcome.Unknown;
            if (!approve(new(intent, item.Path, item.Target, item.Icon))) return IconOutcome.Cancelled;
            if (_shell.Current() != actor) return IconOutcome.Changed;
            var again = await Task.Run(() => _shell.Inspect(path));
            if (again != first || _shell.Current() != actor || _shell.Managed || _shell.Hidden)
                return IconOutcome.Changed;
            requested = true;
            _shell.RequestRefresh(path);
            return IconOutcome.RefreshRequested;
        }
        catch (OperationCanceledException) when (!requested) { return IconOutcome.Cancelled; }
        catch (Exception) { return requested ? IconOutcome.RequestFailed : IconOutcome.Unknown; }
    }
}
