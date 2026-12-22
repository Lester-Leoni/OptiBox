using Wc.App;
using Wc.Core.Elevation;
using Xunit;

namespace Wc.Tests;

public sealed class AuditMaintenancePlanTests
{
    [Fact]
    public void DeepPackageFlagDoesNotSelectBasicSystemRules()
    {
        var rules = MainForm.MaintenanceRuleIds(false, true, ["clean.test.browser", "clean.test.browser"]);
        Assert.Contains("clean.system.wu-cache", rules);
        Assert.Single(rules, r => r == "clean.test.browser");
        Assert.DoesNotContain("clean.system.user-temp", rules);
        Assert.DoesNotContain("clean.system.crashdumps", rules);
    }

    [Fact]
    public void BasicPackageDoesNotSelectBrowsersOrUpdateCaches()
    {
        var rules = MainForm.MaintenanceRuleIds(true, false, ["clean.test.browser"]);
        Assert.Contains("clean.system.user-temp", rules);
        Assert.DoesNotContain("clean.system.wu-cache", rules);
        Assert.DoesNotContain("clean.test.browser", rules);
    }

    [Theory]
    [InlineData(0, 0, 0, false)]
    [InlineData(1, 1, 0, false)]
    [InlineData(1, 0, 1, false)]
    [InlineData(1, 0, 0, true)]
    public void MaintenanceReminderRequiresConfirmedWork(int deleted, int failed, int cancelled, bool expected)
    {
        var receipt = new BrokerJobs.CleanExecuteResultDto(0, deleted, 0, failed, [], Cancelled: cancelled);
        Assert.Equal(expected, MainForm.CleanReceiptCompleted(receipt));
    }
}

