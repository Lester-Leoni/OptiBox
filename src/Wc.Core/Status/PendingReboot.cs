using Microsoft.Win32;

namespace Wc.Core.Status;

/// <summary>One concrete reason Windows reports a reboot as due.</summary>
public sealed record RebootReason(string Code, string Text);

/// <summary>P1-1: read-only verdict "does Windows want a reboot", with the reasons
/// named so the UI and the diagnostics report explain WHY instead of a bare yes.
/// A reboot is normal after Windows Update / servicing; it is not an error, but it does
/// mean some of the user's changes are not in effect yet (and a cleaner must say so).</summary>
public sealed record RebootStatus(bool Pending, IReadOnlyList<RebootReason> Reasons)
{
    public static readonly RebootStatus None = new(false, []);

    public string ShortText => Pending ? Loc.Tr("ДА") : Loc.Tr("НЕТ");

    /// <summary>Human text: "требуется: обновления Windows" or "не требуется"."</summary>
    public string Explanation => Pending
        ? Loc.Tr("требуется: ") + string.Join("; ", Reasons.Select(r => r.Text))
        : Loc.Tr("не требуется");
}

/// <summary>Registry-only reboot detection (no admin, no child process, never throws).
/// The probes are the documented Windows markers; a missing/unreadable key is treated as
/// "no reason", so the answer is conservative: better to miss a stale marker than to
/// claim a reboot that nobody asked for.</summary>
public static class PendingReboot
{
    public static readonly RebootReason FileRename = new("file-rename", Loc.Tr("отложенные переименования файлов (установка/обновление)"));
    public static readonly RebootReason Servicing = new("servicing", Loc.Tr("обслуживание компонентов Windows (CBS)"));
    public static readonly RebootReason ServicingInProgress = new("servicing-in-progress", Loc.Tr("обслуживание компонентов Windows ещё идёт"));
    public static readonly RebootReason WindowsUpdate = new("windows-update", Loc.Tr("обновления Windows установлены, ждут перезагрузки"));
    public static readonly RebootReason UpdateServices = new("update-services", Loc.Tr("службы обновления ждут перезагрузки"));

    private const string SessionManager = @"SYSTEM\CurrentControlSet\Control\Session Manager";
    private const string CbsRoot = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing";
    private const string WuRoot = @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate";

    public static RebootStatus Read() => Decide(new[]
    {
        (HasPendingRename(), FileRename),
        (KeyExists(CbsRoot + @"\RebootPending"), Servicing),
        (KeyExists(CbsRoot + @"\RebootInProgress"), ServicingInProgress),
        (KeyExists(WuRoot + @"\Auto Update\RebootRequired"), WindowsUpdate),
        (KeyExists(WuRoot + @"\Services\Pending"), UpdateServices),
    });

    /// <summary>Pure decision (unit-testable): pending = at least one marker set.</summary>
    internal static RebootStatus Decide(IEnumerable<(bool Flag, RebootReason Reason)> probes)
    {
        var hits = probes.Where(p => p.Flag).Select(p => p.Reason).ToList();
        return new RebootStatus(hits.Count > 0, hits);
    }

    private static bool KeyExists(string path)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(path);
            return key is not null;
        }
        catch { return false; }
    }

    private static bool HasPendingRename()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(SessionManager);
            if (key is null) return false;
            foreach (var name in new[] { "PendingFileRenameOperations", "PendingFileRenameOperations2" })
            {
                if (key.GetValue(name) is string[] { Length: > 0 }) return true;
                if (key.GetValue(name) is string s && s.Length > 0) return true;
            }
            return false;
        }
        catch { return false; }
    }
}