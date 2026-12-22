using Wc.Core.Apply;
using Wc.Core.Changes;
using Wc.Core.Status;
using Xunit;

namespace Wc.Tests;

/// <summary>Audit M-2 + M-11: the dashboard and the apply report must tell the truth.
/// M-2: the Guard card is ВКЛЮЧЁН only when the policy value is 1 for ALL THREE browsers
/// (Chrome, Edge, Brave) - a merely existing 0-value policy is OFF, not "on".
/// M-11: a Defender-off entry reports the EFFECT: with Tamper Protection the policy is
/// written but ignored, which must not be reported as green Applied.</summary>
public sealed class StatusHonestyTests
{
    // ---------------- M-2: Guard card ----------------

    [Fact]
    public void GuardActive_AllThreeWithOne_IsOn()
    {
        Assert.True(SystemStatusService.GuardActive(
        [
            (true, 1), (true, 1), (true, 1),
        ]));
    }

    [Fact]
    public void GuardActive_ExistingButZero_IsOff()
    {
        // the exact M-2 lie: value present, equals 0 -> policy set but disabled
        Assert.False(SystemStatusService.GuardActive(
        [
            (true, 0), (true, 1), (true, 1),
        ]));
    }

    [Fact]
    public void GuardActive_MissingBrave_IsOff()
    {
        // the exact M-2 gap: Brave was never checked at all
        Assert.False(SystemStatusService.GuardActive(
        [
            (true, 1), (true, 1), (false, null),
        ]));
    }

    [Fact]
    public void GuardActive_UnexpectedValue_IsOff()
    {
        Assert.False(SystemStatusService.GuardActive(
        [
            (true, 2), (true, 1), (true, 1),
        ]));
    }

    // ---------------- M-11: Defender effect honesty ----------------

    private static List<ApplyEngine.PlannedStep> Steps() =>
    [
        new("registry", @"HKLM:\SOFTWARE\Policies\Microsoft\Windows Defender\Real-Time Protection\DisableRealtimeMonitoring",
            ChangeKind.Change, "was absent -> 1"),
        new("registry", @"HKCU:\SOFTWARE\SomeOther\Flag", ChangeKind.Change, "was absent -> 1"),
    ];

    [Fact]
    public void ReflectDefenderEffect_TamperStillOn_MarksIrreversibleNotApplied()
    {
        var steps = Steps();
        ApplyEngine.ReflectDefenderEffect(steps, expectOff: true, actualRealtimeBit: 1);

        var defender = steps[0];
        Assert.Equal(ChangeKind.Irreversible, defender.Kind);
        Assert.True(defender.IsError);
        Assert.Contains("Tamper Protection", defender.Reason, StringComparison.Ordinal);
        Assert.Contains("НЕ выключена", defender.Reason, StringComparison.Ordinal);

        // unrelated steps stay Applied
        Assert.Equal(ChangeKind.Change, steps[1].Kind);
        Assert.False(steps[1].IsError);
    }

    [Fact]
    public void ReflectDefenderEffect_ProtectionActuallyOff_KeepsApplied()
    {
        var steps = Steps();
        ApplyEngine.ReflectDefenderEffect(steps, expectOff: true, actualRealtimeBit: 0);
        Assert.All(steps, s => Assert.Equal(ChangeKind.Change, s.Kind));
    }

    [Fact]
    public void ReflectDefenderEffect_RestoreDidNotTakeEffect_IsReported()
    {
        var steps = Steps();
        ApplyEngine.ReflectDefenderEffect(steps, expectOff: false, actualRealtimeBit: 0);

        Assert.Equal(ChangeKind.Irreversible, steps[0].Kind);
        Assert.True(steps[0].IsError);
        Assert.Contains("не вернулась", steps[0].Reason, StringComparison.Ordinal);
        Assert.Equal(ChangeKind.Change, steps[1].Kind);
    }

    [Fact]
    public void ReflectDefenderEffect_UnknownProbe_LeavesReportUntouched()
    {
        var steps = Steps();
        ApplyEngine.ReflectDefenderEffect(steps, expectOff: true, actualRealtimeBit: -1);
        Assert.All(steps, s => Assert.Equal(ChangeKind.Change, s.Kind));
    }
}
