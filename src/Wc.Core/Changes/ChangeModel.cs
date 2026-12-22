namespace Wc.Core.Changes;

/// <summary>Kinds of an operation outcome (pattern from optimizerDuck ChangeSet, verified).</summary>
public enum ChangeKind
{
    /// <summary>The operation wrote something; it MUST carry a revert step.</summary>
    Change,
    /// <summary>Nothing to do - the live state already equals the target state.</summary>
    Skip,
    /// <summary>The target resource does not exist on this machine (honest "vacuously false" guard).</summary>
    NotApplicable,
    /// <summary>Access denied or Windows refused - reported, never a silent no-op.</summary>
    Refused,
    /// <summary>The operation cannot be undone (nothing was changed that we know how to revert).</summary>
    Irreversible,
}

public enum RevertOutcome
{
    /// <summary>Live state was re-read, matched what we wrote, and was rolled back to "before" (read-back verified).</summary>
    Restored,
    /// <summary>Item 27: an AppX step in a mixed revert session - the removal is
    /// irreversible by design and is reported honestly, never as a false failure.</summary>
    IrreversibleByDesign,
    /// <summary>Live state already equals "before" - nothing to do.</summary>
    AlreadyRestored,
    /// <summary>Live state matches NEITHER "before" nor "after": someone changed it after us.
    /// The newer value is preserved and never overwritten (Kudu conflict rule).</summary>
    Conflict,
    /// <summary>The revert attempt failed; the reason is reported.</summary>
    Failed,
}

/// <summary>A single compensable undo action. Implementations re-read live state before
/// touching anything and classify the outcome (Restored/AlreadyRestored/Conflict/Failed).</summary>
public interface IRevertStep
{
    string Description { get; }
    RevertOutcome Revert();
}

/// <summary>One recorded operation outcome.</summary>
public sealed class Change
{
    public ChangeKind Kind { get; }
    public string Target { get; }
    public string Detail { get; }
    public IRevertStep? Revert { get; }
    public DateTime TimestampUtc { get; } = DateTime.UtcNow;

    /// <summary>Item 14: true when the op PARTIALLY applied (e.g. service start type
    /// changed but the DelayedAutoStart flag write failed) - the report shows it as
    /// "applied but not fully confirmed", never as a green Applied.</summary>
    public bool IsError { get; }

    /// <summary>Item 22 + audit 29.11 §6: an AppX removal succeeded but the opt-in
    /// deprovision failed. Structured, so counting never depends on matching a localized
    /// substring of <see cref="Detail"/> (the S13 lesson).</summary>
    public bool DeprovisionFailed { get; }

    public bool IsApplied => Kind == ChangeKind.Change;

    public Change(ChangeKind kind, string target, string detail, IRevertStep? revert, bool isError = false,
        bool deprovisionFailed = false)
    {
        Kind = kind;
        Target = target;
        Detail = detail;
        Revert = revert;
        IsError = isError;
        DeprovisionFailed = deprovisionFailed;
    }
}
