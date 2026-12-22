using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using Wc.App;
using Wc.Core.Localization;
using Wc.Core.Settings;
using Wc.Core.Startup;
using Xunit;

namespace Wc.Tests;

// Synthetic evidence only. No host profile, Windows policy, package or startup
// reads, no file pickers, no commands or activation of the main window.
public sealed class ReinstallProfileTests
{
    private static readonly ReinstallDevice Device = new(22631, true, true, ReinstallEdition.HomeOrPro);
    private static readonly ReinstallChoices All = new(true, true, true);
    private static readonly ReinstallPolicyPair Policies = new(ReinstallPolicy.Zero, ReinstallPolicy.Unconfigured);
    private static ReinstallPlan Plan(ReinstallChoices choices, ReinstallProfile.Readers readers,
        CancellationToken ct = default) => ReinstallProfile.Inspect(choices, ct, readers);

    [Fact]
    public void DefaultIsEmptyAndCannotInvokeAProbe()
    {
        Assert.False(new ReinstallChoices().Any);
        int calls = 0;
        Assert.Throws<ArgumentException>(() => Plan(new(), new(
            () => { calls++; return Device; }, _ => throw new Exception(),
            () => throw new Exception(), _ => throw new Exception())));
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public void ExportContainsOnlyThreeBooleansAndIsPortable(int mask)
    {
        var choices = new ReinstallChoices((mask & 1) != 0, (mask & 2) != 0, (mask & 4) != 0);
        byte[] bytes = ReinstallFile.Encode(choices);
        using var json = JsonDocument.Parse(bytes);
        var fields = json.RootElement.EnumerateObject().ToArray();
        Assert.Equal(new[] { "reviewStartup", "limitOptionalDiagnostics", "reviewInstalledApps" }, fields.Select(x => x.Name));
        Assert.All(fields, item => Assert.True(item.Value.ValueKind is JsonValueKind.True or JsonValueKind.False));
        Assert.Equal(choices, ReinstallFile.Decode(bytes));
        Assert.Equal(bytes, ReinstallFile.Encode(ReinstallFile.Decode(bytes)));
    }

    private const string Valid = """{"reviewInstalledApps":false,"limitOptionalDiagnostics":true,"reviewStartup":false}""";

    [Fact]
    public void OrderingDoesNotChangeTheMeaningOfPreferences() =>
        Assert.Equal(new(false, true, false), ReinstallFile.Decode(Encoding.UTF8.GetBytes(Valid)));

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"reviewStartup":true,"reviewInstalledApps":false}""")]
    [InlineData("""{"reviewInstalledApps":false,"limitOptionalDiagnostics":true,"reviewStartup":true,"reviewStartup":false}""")]
    [InlineData("""{"reviewInstalledApps":false,"limitOptionalDiagnostics":true,"reviewStartup":true,"extra":false}""")]
    [InlineData("""{"reviewInstalledApps":false,"limitOptionalDiagnostics":true,"reviewStartup":true,"path":"C:\\data"}""")]
    [InlineData("""{"reviewInstalledApps":false,"limitOptionalDiagnostics":true,"ReviewStartup":true}""")]
    [InlineData("""{"reviewInstalledApps":false,"limitOptionalDiagnostics":true,"review\u0053tartup":true}""")]
    [InlineData("""{"reviewInstalledApps":null,"limitOptionalDiagnostics":true,"reviewStartup":true}""")]
    [InlineData("""{"reviewInstalledApps":1,"limitOptionalDiagnostics":true,"reviewStartup":true}""")]
    [InlineData("""{"reviewInstalledApps":"true","limitOptionalDiagnostics":true,"reviewStartup":true}""")]
    [InlineData("""{"reviewInstalledApps":{},"limitOptionalDiagnostics":true,"reviewStartup":true}""")]
    [InlineData("""{"reviewInstalledApps":false,"limitOptionalDiagnostics":true,"reviewStartup":true,}""")]
    [InlineData(Valid + "{}")]
    [InlineData(Valid + " /* comment */")]
    public void InvalidProfilesRejectedInFull(string value)
    {
        var ex = Record.Exception(() => ReinstallFile.Decode(Encoding.UTF8.GetBytes(value)));
        Assert.True(ex is InvalidDataException or JsonException);
    }

    [Fact]
    public void SizeBoundIncludesWhitespaceAndRejectsCorruptInput()
    {
        Assert.Throws<InvalidDataException>(() =>
            ReinstallFile.Decode(Encoding.UTF8.GetBytes(Valid.PadRight(ReinstallFile.MaxBytes + 1))));
        var ex = Record.Exception(() => ReinstallFile.Decode(new byte[] { 0xff, 0x02, 0xfe }));
        Assert.True(ex is InvalidDataException or JsonException);
    }

    [Theory]
    [InlineData(@"D:\Docs\Family.wcprofile.json", true)]
    [InlineData(@"F:\Семья.WCPROFILE.JSON", true)]
    [InlineData(@"F:\.wcprofile.json", false)]
    [InlineData(@"F:\file.json", false)]
    [InlineData(@"F:\folder\..\file.wcprofile.json", false)]
    [InlineData(@"F:\folder.\file.wcprofile.json", false)]
    [InlineData(@"F:\CON.wcprofile.json", false)]
    [InlineData(@"F:\NUL .wcprofile.json", false)]
    [InlineData(@"F:\file:other.wcprofile.json", false)]
    [InlineData(@"C:\temp\aux\file.wcprofile.json", false)]
    [InlineData(@"C:\temp\COM1.wcprofile.json", false)]
    [InlineData(@"C:\temp\file.wcprofile.json.lnk", false)]
    [InlineData(@"\\?\C:\file.wcprofile.json", false)]
    [InlineData(@"\\server\share\file.wcprofile.json", false)]
    [InlineData("relative.wcprofile.json", false)]
    public void OnlyOrdinaryLocalNamesAllowed(string path, bool allowed) =>
        Assert.Equal(allowed, ReinstallFile.IsLocalName(path));

    [Theory]
    [InlineData("Professional", ReinstallEdition.HomeOrPro)]
    [InlineData("Core", ReinstallEdition.HomeOrPro)]
    [InlineData("Enterprise", ReinstallEdition.EnterpriseOrEducation)]
    [InlineData("EducationN", ReinstallEdition.EnterpriseOrEducation)]
    [InlineData("FutureEdition", ReinstallEdition.Unrecognized)]
    [InlineData(null, ReinstallEdition.Unrecognized)]
    public void UnknownEditionsAreNotClassedAsEnterprise(string? name, ReinstallEdition expected) =>
        Assert.Equal(expected, ReinstallProfile.ClassifyEdition(name));

    [Theory]
    [InlineData(0, ReinstallPolicy.Zero)]
    [InlineData(1, ReinstallPolicy.Required)]
    [InlineData(2, ReinstallPolicy.Other)]
    [InlineData(3, ReinstallPolicy.Optional)]
    [InlineData(8, ReinstallPolicy.Other)]
    [InlineData("1", ReinstallPolicy.Other)]
    [InlineData(null, ReinstallPolicy.Unreadable)]
    public void RegistryHintsAreNotAnEffectivePolicy(object? value, ReinstallPolicy expected) =>
        Assert.Equal(expected, ReinstallProfile.DecodePolicy(value));

    [Theory]
    [InlineData(19040, true, true)]
    [InlineData(22000, false, true)]
    [InlineData(22631, true, false)]
    public void ImportedTopicsRequireCompatibleCurrentHost(int build, bool client, bool x64)
    {
        int calls = 0;
        var plan = Plan(ReinstallFile.Decode(ReinstallFile.Encode(All)), new(
            () => new(build, client, x64, ReinstallEdition.Unrecognized),
            _ => { calls++; return new(1, false); },
            () => { calls++; return Policies; }, _ => { calls++; return new(0, false); }));
        Assert.False(plan.Device.Supported);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void SameFileReevaluatesEachTimeAndDoesNotReadUnrequestedSources()
    {
        var incoming = ReinstallFile.Decode(Encoding.UTF8.GetBytes(Valid));
        int otherCalls = 0, policyChecks = 0;
        var probes = new ReinstallProfile.Readers(() => Device, _ => { otherCalls++; return new(0, false); },
            () => ++policyChecks == 1 ? Policies : new(ReinstallPolicy.Optional, ReinstallPolicy.Required),
            _ => { otherCalls++; return new(1, false); });
        var a = Plan(incoming, probes);
        var b = Plan(incoming, probes);
        Assert.Equal(0, otherCalls);
        Assert.Equal(2, policyChecks);
        Assert.NotEqual(a.Diagnostics, b.Diagnostics);
        Assert.Null(a.Apps);
        Assert.Null(a.Startup);
    }

    [Fact]
    public void FailedProvidersAreNotSuccessfulEmptyAndDoNotHideOtherResults()
    {
        var plan = Plan(All, new(() => Device, _ => throw new UnauthorizedAccessException(),
            () => Policies, _ => throw new IOException("do not show this path")));
        Assert.Null(plan.Startup);
        Assert.Null(plan.Apps);
        Assert.Equal(Policies, plan.Diagnostics);
        Assert.DoesNotContain("path", plan.ToString());
    }

    [Fact]
    public void CancellationReturnsNoStalePlanAndStopsLaterReads()
    {
        using var cts = new CancellationTokenSource();
        int next = 0;
        Assert.Throws<OperationCanceledException>(() => Plan(All, new(
            () => Device, _ => { cts.Cancel(); return new(3, false); },
            () => { next++; return Policies; }, _ => { next++; return new(1, false); }), cts.Token));
        Assert.Equal(0, next);
    }

    [Fact]
    public void DistinguishPartialCoverageAndNoAccessFromAnEmptyList()
    {
        Assert.Null(ReinstallProfile.Summarize(new([], [])));
        Assert.Null(ReinstallProfile.Summarize(new([], [new(StartupOrigin.Service, StartupCoverage.Unavailable, 0)])));
        Assert.Equal(new ReinstallCount(0, true), ReinstallProfile.Summarize(
            new([], [new(StartupOrigin.Service, StartupCoverage.Read, 0)])));
        Assert.Equal(new ReinstallCount(0, false), ReinstallProfile.Summarize(
            new([], Enum.GetValues<StartupOrigin>().Select(s => new StartupReport(s, StartupCoverage.Read, 0)).ToArray())));
    }

    private static IEnumerable<Control> Children(Control parent)
    {
        foreach (Control child in parent.Controls)
        {
            yield return child;
            foreach (var item in Children(child)) yield return item;
        }
    }

    [Theory]
    [InlineData(UiLanguage.Russian, false)]
    [InlineData(UiLanguage.English, true)]
    public void InertPageHasNoPreselectionNoApplyAndInvalidatesOldResults(UiLanguage language, bool dark)
    {
        Exception? failure = null;
        var worker = new Thread(() =>
        {
            var previous = Loc.Language;
            var palette = UiTheme.IsDark;
            using var dummy = new Form();
            try
            {
                Loc.SetLanguage(language);
                UiTheme.Apply(dummy, dark);
                bool probed = false;
                MainForm.ReviewSection? visited = null;
                using var page = new MainForm.ReinstallOverview(
                    (_, _) => { probed = true; throw new InvalidOperationException(); }, section => visited = section)
                    { Size = new(982, 555) };
                page.CreateControl();
                page.PerformLayout();
                var nodes = Children(page).ToArray();
                var boxes = nodes.OfType<CheckBox>().ToArray();
                var buttons = nodes.OfType<Button>().ToArray();
                Assert.Equal(3, boxes.Length);
                Assert.All(boxes, c => Assert.False(c.Checked));
                Assert.Equal(7, buttons.Length);
                var start = Assert.Single(buttons, b => b.Text == Loc.Tr("Собрать план"));
                var jump = Assert.Single(buttons, b => b.Text == Loc.Tr("К автозапуску"));
                var save = Assert.Single(buttons, b => b.Text == Loc.Tr("Экспорт профиля…"));
                Assert.False(start.Enabled);
                Assert.False(jump.Enabled);
                Assert.False(save.Enabled);
                var log = Assert.Single(nodes.OfType<TextBox>());
                Assert.True(log.ReadOnly);
                page.ReplaceChoices(All);
                Assert.True(save.Enabled);
                Assert.False(jump.Enabled);
                page.Present(new(All, Device, new(4, false), Policies, new(3, true)));
                Assert.True(jump.Enabled);
                Assert.Contains("Home/Pro", log.Text);
                Assert.Contains(Loc.Tr("Доступна только часть записей."), log.Text);
                if (language == UiLanguage.English)
                    Assert.DoesNotMatch(@"[\u0400-\u04ff]", log.Text + MainForm.ReinstallOverview.DescribeImport(All));
                jump.PerformClick();
                Assert.Equal(MainForm.ReviewSection.Startup, visited);
                page.ReplaceChoices(new(true, false, false));
                Assert.False(jump.Enabled);
                Assert.DoesNotContain("Home/Pro", log.Text);
                page.Present(new(page.Choices, Device with { Client = false }, null, null, null));
                Assert.False(jump.Enabled);
                Assert.Contains(Loc.Tr("Нужна 64-разрядная клиентская Windows 10/11, сборка 19041 или новее."), log.Text);
                Assert.False(probed);
            }
            catch (Exception ex) { failure = ex; }
            finally { Loc.SetLanguage(previous); UiTheme.Apply(dummy, palette); }
        });
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        worker.Join();
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
