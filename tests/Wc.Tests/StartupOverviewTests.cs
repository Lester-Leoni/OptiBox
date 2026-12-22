using System.Runtime.ExceptionServices;
using System.Windows.Forms;
using System.Xml;
using Wc.App;
using Wc.Core.Localization;
using Wc.Core.Startup;
using Xunit;

namespace Wc.Tests;

// Only pure metadata and inert controls. No actual registry/folder inspection,
// Windows service queries, scheduled task calls, broker, shell or MainForm creation.
public sealed class StartupOverviewTests
{
    private const string Schedule = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private const string PathInPlan = @"\Demo\Backup";
    private static string Xml(string body) => $"<Task xmlns='{Schedule}'>{body}</Task>";
    private static StartupItem App(string name) => new(StartupOrigin.UserRun, name, "HKCU", null,
        StartupWhen.Logon, StartupReach.User, StartupSetting.Registered);

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("app.exe --password secret", "app.exe")]
    [InlineData("\"C:\\Program Files\\Demo\\Update.exe\" /pass:secret", "C:\\Program Files\\Demo\\Update.exe")]
    [InlineData("C:\\Program Files\\Demo\\Update.exe /pass:secret", null)]
    [InlineData("not a path.exe", null)]
    [InlineData("\"demo.exe\"--mismatch", null)]
    [InlineData("https://private:secret@demo/a.exe", null)]
    [InlineData("%windir%\\Demo.EXE\t--token demo", "%windir%\\Demo.EXE")]
    [InlineData("\u202espell.exe", null)]
    public void NoCommandArgumentsAreReturned(string? command, string? image)
        => Assert.Equal(image, StartupInventory.ImageOnly(command));

    [Fact]
    public void NoApprovalMeansRegisteredNotRunningOrEnabled()
    {
        Assert.Equal(StartupSetting.Registered, StartupInventory.Approval(null));
        Assert.Equal(StartupSetting.Unknown, StartupInventory.Approval("unknown"));
        Assert.Equal(StartupSetting.Unknown, StartupInventory.Approval(new byte[] { 2 }));
        Assert.Equal(StartupObserved.Unknown, App("Demo").Observed);
    }

    [Theory]
    [InlineData(2, StartupSetting.Enabled)]
    [InlineData(3, StartupSetting.Disabled)]
    [InlineData(0, StartupSetting.Unknown)]
    [InlineData(7, StartupSetting.Unknown)]
    public void OnlyKnownApprovalFormatsAreInterpreted(int state, StartupSetting expected)
    {
        var data = new byte[12];
        data[0] = (byte)state;
        Assert.Equal(expected, StartupInventory.Approval(data));
        data[2] = 1;
        Assert.Equal(StartupSetting.Unknown, StartupInventory.Approval(data));
    }

    [Theory]
    [InlineData(@"\\host\share\Startup")]
    [InlineData(@"\\?\C:\Demo\Startup")]
    [InlineData(@"D:\Demo\..\Startup")]
    [InlineData(@"C:\.")]
    [InlineData("")]
    public void UnsafeFolderNamesAreRejectedBeforeInspection(string path)
    {
        Assert.False(StartupInventory.AllowedFolder(path, _ => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException()));
    }

    [Fact]
    public void RedirectedFolderParentsAreNotTraversed()
    {
        var reads = new List<string>();
        const string path = @"C:\Demo\Startup";
        Assert.False(StartupInventory.AllowedFolder(path, _ => false, _ => throw new InvalidOperationException()));
        Assert.False(StartupInventory.AllowedFolder(path, _ => true, p =>
        {
            reads.Add(p);
            return FileAttributes.Directory | FileAttributes.ReparsePoint;
        }));
        Assert.Equal(@"C:\Demo", Assert.Single(reads));
        Assert.True(StartupInventory.AllowedFolder(path, _ => true, _ => FileAttributes.Directory));
    }

    [Fact]
    public void InspectImageHealth_ClassifiesMissingUnsignedSignedAndInvalidPaths()
    {
        Assert.Equal(StartupImageStatus.Unknown, StartupInventory.InspectImageHealth(null));
        Assert.Equal(StartupImageStatus.Unknown, StartupInventory.InspectImageHealth(""));
        Assert.Equal(StartupImageStatus.Unknown, StartupInventory.InspectImageHealth(@"\\server\share\app.exe"));
        Assert.Equal(StartupImageStatus.Unknown, StartupInventory.InspectImageHealth(@"C:\Demo\script.ps1"));
        Assert.Equal(StartupImageStatus.Missing,
            StartupInventory.InspectImageHealth(Path.Combine(Path.GetTempPath(), $"optibox-missing-{Guid.NewGuid():N}.exe")));

        var fakeExe = Path.Combine(Path.GetTempPath(), $"optibox-unsigned-{Guid.NewGuid():N}.exe");
        File.WriteAllBytes(fakeExe, [0x4D, 0x5A, 0x90, 0x00]);
        try
        {
            Assert.Equal(StartupImageStatus.Unsigned, StartupInventory.InspectImageHealth(fakeExe));
        }
        finally
        {
            try { File.Delete(fakeExe); } catch { }
        }

        var cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        if (File.Exists(cmdExe))
            Assert.Equal(StartupImageStatus.Signed, StartupInventory.InspectImageHealth(cmdExe));
    }

    [Fact]
    public void RowsAreKeptWhenAnotherSourceFailsAndReasonIsNotLogged()
    {
        var found = StartupInventory.Collect([
            new(StartupOrigin.UserRun, r => { r.Add(App("first")); throw new UnauthorizedAccessException("secret"); }),
            new(StartupOrigin.Scheduler, r => throw new IOException("secret")),
            new(StartupOrigin.UserFolder, r => { })
        ], default);
        Assert.Equal("first", Assert.Single(found.Items).Name);
        Assert.Equal(new[] { StartupCoverage.Partial, StartupCoverage.Unavailable, StartupCoverage.Read },
            found.Reports.Select(x => x.Coverage));
        Assert.DoesNotContain("secret", string.Join(" ", found.Reports));
    }

    [Fact]
    public void OneBadEntryDoesNotHideFollowingEntries()
    {
        var found = StartupInventory.Collect([new(StartupOrigin.UserRun, r =>
        {
            r.TryRead(() => throw new UnauthorizedAccessException());
            r.TryRead(() => r.Add(App("Demo\n\u202eNew")));
        })], default);
        Assert.Equal("Demo  New", Assert.Single(found.Items).Name);
        Assert.Equal(StartupCoverage.Partial, Assert.Single(found.Reports).Coverage);
    }

    [Fact]
    public void LimitsAndDuplicateTitlesDoNotTurnIntoCompleteInventory()
    {
        var result = StartupInventory.Collect([new(StartupOrigin.UserRun, r =>
        {
            r.Add(App("Demo")); r.Add(App("Demo") with { Location = "HKCU 32" });
            r.TryRead(() => r.Add(App("Extra")));
        })], default, limit: 2);
        Assert.Equal(2, result.Items.Count);
        Assert.Equal(2, result.Items.Select(x => x.Location).Distinct().Count());
        Assert.Equal(StartupCoverage.Partial, result.Reports.Single().Coverage);
    }

    [Fact]
    public void CancelStopsAndNeverPresentsAnEmptySuccess()
    {
        using var stop = new CancellationTokenSource();
        var nextSource = false;
        Assert.Throws<OperationCanceledException>(() => StartupInventory.Collect([
            new(StartupOrigin.UserRun, r => { stop.Cancel(); r.TryRead(() => r.Add(App("Demo"))); }),
            new(StartupOrigin.MachineRun, r => nextSource = true)
        ], stop.Token));
        Assert.False(nextSource);
        Assert.Throws<OperationCanceledException>(() => StartupInventory.Collect([], stop.Token));
    }

    [Fact]
    public void TriggerAndTaskAreDifferentThings()
    {
        string xml = Xml("""
          <Triggers>
            <BootTrigger><Enabled>false</Enabled></BootTrigger>
            <TimeTrigger/>
            <LogonTrigger><UserId>other-account</UserId></LogonTrigger>
          </Triggers>
          <Settings><Hidden>true</Hidden></Settings>
          <Actions><Exec><Command>C:\Demo.exe</Command><Arguments>private-token</Arguments></Exec></Actions>
          """);
        var rows = StartupTasks.Parse(PathInPlan, xml, 4).ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal(StartupWhen.Boot, rows[0].When);
        Assert.Equal(StartupSetting.Disabled, rows[0].Setting);
        Assert.Equal(StartupReach.SpecificAccount, rows[1].Scope);
        Assert.Equal(StartupSetting.Enabled, rows[1].Setting);
        Assert.All(rows, item =>
        {
            Assert.True(item.Hidden);
            Assert.Equal(StartupObserved.Running, item.Observed);
            Assert.Equal("Backup", item.Name);
            Assert.Equal(PathInPlan, item.Location);
            Assert.Equal(@"C:\Demo.exe", item.Image);
            Assert.DoesNotContain("private-token", item.ToString());
            Assert.DoesNotContain("other-account", item.ToString());
        });
    }

    [Theory]
    [InlineData(0, StartupObserved.Unknown)]
    [InlineData(1, StartupObserved.Unknown)]
    [InlineData(2, StartupObserved.Queued)]
    [InlineData(3, StartupObserved.Ready)]
    [InlineData(4, StartupObserved.Running)]
    [InlineData(5, StartupObserved.Unknown)]
    public void NonStartupTriggersAreExcludedAndStatesAreNotGuessed(int state, StartupObserved observed)
    {
        Assert.Empty(StartupTasks.Parse(PathInPlan, Xml("<Triggers><CalendarTrigger/></Triggers>"), state));
        var row = Assert.Single(StartupTasks.Parse(PathInPlan,
            Xml("<Triggers><LogonTrigger/></Triggers><Settings><Enabled>false</Enabled></Settings>"), state));
        Assert.Equal(StartupReach.Unspecified, row.Scope);
        Assert.Equal(StartupSetting.Disabled, row.Setting);
        Assert.Equal(observed, row.Observed);
    }

    [Fact]
    public void TaskChangeAndCompoundActionsAreNotGuessed()
    {
        var item = Assert.Single(StartupTasks.Parse(PathInPlan, Xml("""
          <Triggers><LogonTrigger/></Triggers>
          <Actions><Exec><Command>app.exe</Command></Exec><ComHandler/></Actions>
          """), 1));
        Assert.Null(item.Image);
        Assert.Equal(StartupSetting.Unknown, item.Setting);
    }

    [Fact]
    public void InvalidTaskDataAndDtdAreRejected()
    {
        Assert.Throws<XmlException>(() => StartupTasks.Parse(PathInPlan, "<!DOCTYPE Task><Task/>", 0).ToArray());
        Assert.Throws<InvalidDataException>(() => StartupTasks.Parse(PathInPlan, "<Task/>", 0).ToArray());
        Assert.Throws<InvalidDataException>(() => StartupTasks.Parse(PathInPlan, new string('x', 530000), 0).ToArray());
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 2)]
    [InlineData(16, 4)]
    [InlineData(32, 3)]
    [InlineData(32, 1)]
    public void NoDriversOrNonAutomaticServices(int type, int start)
        => Assert.Null(StartupServices.Build("id", null, (uint)type, (uint)start, 4, null));

    [Theory]
    [InlineData(1, StartupObserved.Stopped)]
    [InlineData(2, StartupObserved.Unknown)]
    [InlineData(4, StartupObserved.Running)]
    public void ServiceConfigurationIsNotItsCurrentState(int state, StartupObserved observed)
    {
        var item = StartupServices.Build("svc", "Updater", 0x20, 2, (uint)state, "host.exe --hidden token")!;
        Assert.Equal(StartupSetting.Automatic, item.Setting);
        Assert.Equal("svc", item.Location);
        Assert.Equal("host.exe", item.Image);
        Assert.Equal(observed, item.Observed);
    }

    private static IEnumerable<Control> Descendants(Control root)
    {
        foreach (Control child in root.Controls)
        {
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    [Theory]
    [InlineData(UiLanguage.Russian, false)]
    [InlineData(UiLanguage.English, true)]
    public void PassivePageShowsIncompleteSourcesSearchAndNoChangeCommands(UiLanguage language, bool dark)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var original = Loc.Language;
            var palette = UiTheme.IsDark;
            using var host = new Form();
            try
            {
                Loc.SetLanguage(language);
                UiTheme.Apply(host, dark);
                bool called = false;
                using var page = new MainForm.StartupOverview(_ => { called = true; throw new InvalidOperationException(); })
                {
                    Size = new System.Drawing.Size(986, 585)
                };
                page.CreateControl();
                page.PerformLayout();
                var nodes = Descendants(page).ToArray();
                var grid = Assert.Single(nodes.OfType<DataGridView>());
                Assert.True(grid.ReadOnly);
                Assert.False(grid.AllowUserToAddRows);
                Assert.False(grid.AllowUserToDeleteRows);
                Assert.Empty(nodes.OfType<WcCheckList>());
                Assert.Empty(nodes.OfType<CheckBox>());
                var buttons = nodes.OfType<Button>().ToArray();
                Assert.Equal(5, buttons.Length);
                var search = Assert.Single(nodes.OfType<WcSearchBox>());
                var kind = Assert.Single(nodes.OfType<WcComboBox>());
                var details = Assert.Single(nodes.OfType<TextBox>(), x => x.Multiline);
                Assert.True(details.ReadOnly);
                var issue = new StartupReport(StartupOrigin.Scheduler, StartupCoverage.Unavailable, 0);
                page.Bind(new([], [issue]));
                Assert.Contains(nodes.OfType<Label>(), x => x.Visible && x.Text.Contains(Loc.Tr("Неполный обзор: ")));
                Assert.Contains(nodes.OfType<Label>(), x => x.Text == Loc.Tr("Записи не получены. Часть источников недоступна."));
                var demo = StartupServices.Build("sample-id", "Updater", 0x10, 2, 1, "host.exe --private")!;
                Assert.Null(MainForm.StartupOverview.ToggleTarget(demo));
                var toggleable = new StartupItem(StartupOrigin.UserRun, "MyApp",
                    @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "app.exe",
                    StartupWhen.Logon, StartupReach.User, StartupSetting.Enabled);
                Assert.NotNull(MainForm.StartupOverview.ToggleTarget(toggleable));
                page.Bind(new([App("Sample"), demo], [issue]));
                // Default filter shows startup apps only, hiding services/scheduler until opted in.
                Assert.Equal(1, grid.RowCount);
                kind.SelectedIndex = 5; // Все источники
                Assert.Equal(2, grid.RowCount);
                search.SearchText = "SAMPLE-id";
                Assert.Equal(1, grid.RowCount);
                Assert.Contains("Updater", details.Text);
                Assert.DoesNotContain("--private", details.Text);
                Assert.Contains(Loc.Tr("Остановлена"), details.Text);
                kind.SelectedIndex = 1;
                Assert.Equal(0, grid.RowCount);
                Assert.DoesNotContain("Updater", details.Text);
                search.SearchText = "";
                Assert.Equal(1, grid.RowCount);
                Assert.Contains("Sample", details.Text);
                Assert.False(called);
                Assert.Contains(nodes.OfType<Label>(), x => x.Visible && x.Text.Contains(Loc.Tr("Неполный обзор: ")));
                Assert.Equal(language == UiLanguage.English ? "Show entries" : "Показать записи",
                    buttons[0].Text);
            }
            catch (Exception error) { failure = error; }
            finally { Loc.SetLanguage(original); UiTheme.Apply(host, palette); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
