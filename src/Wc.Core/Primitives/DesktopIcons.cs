using System.Runtime.InteropServices;
using Wc.Core.Changes;

namespace Wc.Core.Primitives;

public static class DesktopIcons
{
    private const uint HideIconsMask = 0x00004000; // SSF_HIDEICONS
    private const uint HideIconsBit = 1 << 12; // SHELLSTATE.fHideIcons
    private const string ExplorerPolicy = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer";

    public static bool IsHidden()
    {
        ShellState state = default;
        SHGetSetSettings(ref state, HideIconsMask, false);
        return (state.Options & HideIconsBit) != 0;
    }

    public static bool IsManaged => IsNoDesktop(@"HKCU:\" + ExplorerPolicy) || IsNoDesktop(@"HKLM:\" + ExplorerPolicy);

    public static Change Show(ChangeSet changes)
    {
        const string target = "Shell.ShowDesktopIcons";
        Change change;
        if (IsManaged)
            change = new Change(ChangeKind.Refused, target, "NoDesktop policy", null);
        else if (!IsHidden())
            change = new Change(ChangeKind.Skip, target, "already visible", null);
        else if (!SetHidden(false))
            change = new Change(ChangeKind.Refused, target, "Shell did not confirm the preference", null);
        else
            change = new Change(ChangeKind.Change, target, "shown", new RestoreHiddenIcons());
        changes.Add(change);
        return change;
    }

    private static bool IsNoDesktop(string path) => RegistryService.ReadValue(path, "NoDesktop")?.Raw is int value && value != 0;

    private static bool SetHidden(bool hidden)
    {
        var state = new ShellState { Options = hidden ? HideIconsBit : 0 };
        SHGetSetSettings(ref state, HideIconsMask, true);
        return IsHidden() == hidden;
    }

    private sealed class RestoreHiddenIcons : IRevertStep
    {
        public string Description => "Restore the previous visibility of desktop icons";
        public RevertOutcome Revert() => IsManaged ? RevertOutcome.Conflict
            : IsHidden() ? RevertOutcome.AlreadyRestored
            : SetHidden(true) ? RevertOutcome.Restored : RevertOutcome.Failed;
    }

    // SHELLSTATEW contains two DWORD bitfields and six 32-bit fields between them.
    [StructLayout(LayoutKind.Sequential)]
    private struct ShellState
    {
        public uint Options;
        public uint Win95Value;
        public uint Win95Unused;
        public int SortColumn;
        public int SortDirection;
        public uint Version;
        public uint Unused;
        public uint MoreOptions;
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern void SHGetSetSettings(ref ShellState state, uint mask, [MarshalAs(UnmanagedType.Bool)] bool set);
}
