using Wc.Core.Localization;
using Wc.Core.Status;
using Xunit;

namespace Wc.Tests;

public sealed class DefenderControlTests
{
    [Theory]
    [InlineData("STATE:1:0", true, false, true)]
    [InlineData("STATE:0:0", false, false, true)]
    [InlineData("STATE:1:1", true, true, false)]
    [InlineData("STATE:0:1", false, true, false)]
    [InlineData("STATE:2:0", null, null, false)]
    [InlineData("STATE:0:0\nSTATE:1:1", null, null, false)]
    [InlineData(null, null, null, false)]
    public void ParseUsesOnlyObservedState(string? value, bool? realtime, bool? tamper, bool allowed)
    {
        var state = DefenderControl.Parse(value);
        Assert.Equal(realtime, state.Realtime);
        Assert.Equal(tamper, state.TamperProtected);
        Assert.Equal(allowed, state.CanSwitch);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StateChangeUsesProviderOnceAndRequiresReadBack(bool target)
    {
        var calls = 0;
        var realtime = !target;
        var result = DefenderControl.Change(target, () => new(realtime, false), desired =>
        {
            calls++;
            realtime = desired;
            return true;
        }, () => false);
        Assert.Equal(1, calls);
        Assert.Equal(DefenderSwitchResult.Verified, result);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, null)]
    [InlineData(null, null)]
    public void ProtectedOrUnknownDoesNotCallMutation(bool? realtime, bool? tamper)
    {
        var result = DefenderControl.Change(false, () => new(realtime, tamper), _ =>
            throw new InvalidOperationException("Must not call provider"), () => false);
        Assert.Equal(DefenderSwitchResult.OpenWindowsSecurity, result);
    }

    [Fact]
    public void CancellationDoesNotCallMutation()
    {
        var result = DefenderControl.Change(false, () => new(true, false), _ =>
            throw new InvalidOperationException("Must not call provider"), () => true);
        Assert.Equal(DefenderSwitchResult.NotVerified, result);
    }

    [Fact]
    public void AlreadyAtTargetDoesNotCallMutation()
    {
        var result = DefenderControl.Change(true, () => new(true, true), _ =>
            throw new InvalidOperationException("Must not call provider"), () => false);
        Assert.Equal(DefenderSwitchResult.Verified, result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CommandExitAloneNeverReportsSuccess(bool accepted)
    {
        var result = DefenderControl.Change(false, () => new(true, false), _ => accepted, () => false);
        Assert.Equal(DefenderSwitchResult.OpenWindowsSecurity, result);
    }

    [Fact]
    public void LostProbeDoesNotReportSuccess()
    {
        var probes = 0;
        var result = DefenderControl.Change(false, () => ++probes == 1 ? new(true, false) : default,
            _ => true, () => false);
        Assert.Equal(DefenderSwitchResult.NotVerified, result);
    }

    [Theory]
    [InlineData("privacy.defender.realtime-on", true)]
    [InlineData("privacy.defender.realtime-off", true)]
    [InlineData("privacy.telemetry.required-only", false)]
    public void LegacyRulesDetected(string id, bool legacy) =>
        Assert.Equal(legacy, DefenderControl.IsLegacyEntry(id));

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    [InlineData(null, -1)]
    public void DashboardRepresentsUnknownWithoutSayingOff(bool? state, int bit) =>
        Assert.Equal(bit, SystemStatusService.ToBit(state));

    [Fact]
    public void AdvancedUiTextDistinguishesUnknownFromOff()
    {
        var old = Loc.Language;
        try
        {
            Loc.SetLanguage(UiLanguage.English);
            Assert.Contains("unknown", Wc.App.MainForm.DefenderStatusText(default));
            Assert.Contains("is off", Wc.App.MainForm.DefenderStatusText(new(false, false)));
            Assert.Contains("Tamper protection", Wc.App.MainForm.DefenderStatusText(new(true, true)));
        }
        finally { Loc.SetLanguage(old); }
    }
}
