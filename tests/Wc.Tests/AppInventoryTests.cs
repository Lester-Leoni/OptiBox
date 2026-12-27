using System.Runtime.ExceptionServices;
using System.Windows.Forms;
using Wc.App;
using Wc.Core.Applications;
using Wc.Core.Elevation;
using Wc.Core.Localization;
using Xunit;

namespace Wc.Tests;

// No Windows inventory, service, real files, package manager, Settings or broker.
// All metadata and operation receipts below are synthetic.
public sealed class AppInventoryTests
{
    private const string Sid = "user-a";
    private static AppRecord App(string name = "Demo") => new(AppOrigin.Package, AppType.Store,
        name + "_1.2.3.4_x64__publisher", "Test App", "Demo Publisher", "1.2.3.4",
        AppRoute.StoreRemoval, name, name + "_publisher");
    private static AppRecord Pc(string id = "DesktopDemo") => new(AppOrigin.Machine, AppType.Desktop,
        id, "Test App", "Desktop Publisher", "1.0", AppRoute.WindowsSettings, Location: @"C:\Program Files\Vendor\App");
    private static AppSnapshot Snapshot(params AppRecord[] items) => new(Sid, items, []);

    [Fact]
    public void ScopeAndKeysNotDisplayNameControlIdentity()
    {
        var a = Pc();
        var b = a with { Origin = AppOrigin.User };
        var list = AppInventory.Collect(Sid, new Dictionary<AppOrigin, Func<IEnumerable<AppRecord?>>>
        {
            [AppOrigin.Machine] = () => [a, Pc("Other")], [AppOrigin.User] = () => [b],
            [AppOrigin.Package] = () => [App()]
        }, default);
        Assert.Equal(4, list.Items.Length);
        Assert.Empty(list.Incomplete);
        Assert.True(b.Matches("publisher"));
        Assert.False(b.Matches("UNKNOWN"));
        Assert.Equal(AppCheck.Missing, AppFiles.Reconcile(a, Sid, Snapshot(b)));
    }

    [Fact]
    public void DeniedAndBrokenSourcesAndBoundsAreNotEmptySuccess()
    {
        var list = AppInventory.Collect(Sid, new Dictionary<AppOrigin, Func<IEnumerable<AppRecord?>>>
        {
            [AppOrigin.User] = () => throw new UnauthorizedAccessException(),
            [AppOrigin.Machine] = () => [Pc(), Pc("Other"), Pc("Third")],
            [AppOrigin.Package] = () => [null, App()]
        }, default, 2);
        Assert.Equal(3, list.Incomplete.Length);
        Assert.Equal(3, list.Items.Length);
        Assert.Equal(AppRoute.Protected, Assert.Single(list.Items, i => !i.Desktop).Route);
        Assert.Equal(AppCheck.Unknown, AppFiles.Reconcile(Pc("Third"), Sid, list));
    }

    [Fact]
    public void Win32DesktopRemovalAlwaysUsesWindowsSettings()
    {
        var win32 = Pc();
        Assert.True(MainForm.ApplicationsPage.DesktopNeedsWindowsSettings(win32));
        var msi = win32 with { Type = AppType.Msi, Id = "{12345678-1234-1234-1234-123456789012}" };
        Assert.False(MainForm.ApplicationsPage.DesktopNeedsWindowsSettings(msi));
        Assert.True(MainForm.ApplicationsPage.DesktopNeedsWindowsSettings(msi with { Id = "not-a-guid" }));
        Assert.False(MainForm.ApplicationsPage.DesktopNeedsWindowsSettings(App()));
    }

    [Fact]
    public void MultipleVersionsDoNotBecomeOneAction()
    {
        var list = AppInventory.Collect(Sid, new Dictionary<AppOrigin, Func<IEnumerable<AppRecord?>>>
        {
            [AppOrigin.Package] = () => [App(), App() with { Id = "Demo_2" }]
        }, default);
        Assert.Equal(2, list.Items.Length);
        Assert.All(list.Items, x => Assert.Equal(AppRoute.Protected, x.Route));
    }

    [Fact]
    public void CancelDoesNotPublishPartialInventory()
    {
        using var cts = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => AppInventory.Collect(Sid,
            new Dictionary<AppOrigin, Func<IEnumerable<AppRecord?>>>
            { [AppOrigin.Package] = () => { cts.Cancel(); return [App()]; } }, cts.Token));
    }

    [Theory]
    [InlineData("Microsoft Edge")]
    [InlineData("Microsoft Edge WebView2 Runtime")]
    [InlineData("Microsoft OneDrive")]
    [InlineData("Windows Defender")]
    [InlineData("Microsoft Visual C++ Redistributable")]
    [InlineData("Windows Update")]
    public void ComponentsAreVisibleButUnavailable(string name)
    {
        var item = AppInventory.DesktopRecord(AppOrigin.User, "safe", name, null, null, false, false, null, null, null);
        Assert.Equal(AppRoute.Protected, item!.Route);
    }

    [Fact]
    public void ClassificationIsConservative()
    {
        static AppRecord? Build(string key, bool msi, bool component) =>
            AppInventory.DesktopRecord(AppOrigin.User, key, "A\r\nB\u202e", "Publisher", "1", msi, component, null, null, 1024);
        var record = Build("{12345678-1234-1234-1234-123456789012}", true, false)!;
        Assert.Equal(AppType.Msi, record.Type);
        Assert.Equal("A  B", record.Title);
        Assert.Equal(AppRoute.WindowsSettings, record.Route);
        Assert.Null(Build("invalid\nID", false, false));
        Assert.Null(Build(@"fake\entry", false, false));
        Assert.Equal(AppRoute.Protected, Build("key", true, false)!.Route);
        Assert.Equal(AppRoute.Protected, Build("key", false, true)!.Route);
        Assert.Equal(AppType.Desktop, Build("key", false, false)!.Type);
    }

    [Theory]
    [InlineData(@"\\remote\share\icon.ico")]
    [InlineData(@"\\?\C:\App\icon.ico")]
    [InlineData(@"C:\Program Files\Vendor\app.exe /test")]
    [InlineData(@"C:\Program Files\Vendor\..\app.exe")]
    [InlineData(@"C:\Program Files\Vendor\app.exe:sub.exe")]
    [InlineData(@"C:\Program Files\Vendor\app.exe,9999999")]
    [InlineData(@"C:\Program Files\Vendor\app.url")]
    [InlineData(@"C:\Program Files\Vendor\app.lnk")]
    [InlineData(@"C:\Program Files\Vendor\app.png")]
    [InlineData(@"%ProgramFiles%\Vendor\image.ico")]
    [InlineData(@"https://example.org/favicon.ico")]
    public void AmbiguousOrIndirectIconsAreNotUsed(string raw) => Assert.Null(AppFiles.ParseIcon(raw));

    [Fact]
    public void IconParserAcceptsOnlyExpectedMetadata()
    {
        const string path = @"C:\Program Files\App\App.exe";
        Assert.Equal(new AppImage(path, -12), AppFiles.ParseIcon("\"" + path + "\",-12"));
        Assert.NotNull(AppFiles.ParseIcon(@"C:\Program Files\WindowsApps\Demo\Logo.png", true));
        Assert.Null(AppFiles.ParseIcon(path, true));
        Assert.False(AppFiles.BelowProgramRoot(@"C:\Program Files.untrusted\demo.ico", [@"C:\Program Files"]));
        Assert.True(AppFiles.BelowProgramRoot(path, [@"C:\Program Files"]));
        var png = new byte[] { 137,80,78,71,13,10,26,10,0,0,0,13,73,72,68,82,0,0,0,32,0,0,0,32 };
        Assert.True(InventoryIcon.SmallPng(png));
        png[16] = 255;
        Assert.False(InventoryIcon.SmallPng(png));
        Assert.False(InventoryIcon.SmallPng([1,2,3]));
    }

    [Theory]
    [InlineData("Demo", true, false, true)]
    [InlineData("Demo", false, false, false)]
    [InlineData("Demo", true, true, false)]
    [InlineData("NotListed", true, false, false)]
    [InlineData("Microsoft.WindowsStore", true, false, false)]
    [InlineData("Microsoft.WindowsStore.Extra", true, false, false)]
    [InlineData("Microsoft.MicrosoftEdge", true, false, false)]
    public void AllowListAndStoreSignatureAndProtectionAllRequired(string name, bool trust, bool component, bool expected)
        => Assert.Equal(expected, AppInventory.Eligible(name,
            ["Demo", "Microsoft.WindowsStore", "Microsoft.WindowsStore.Extra", "Microsoft.MicrosoftEdge"], trust, component));

    [Theory]
    [InlineData("NotListed", true, false, true)]
    [InlineData("NotListed", false, false, false)]
    [InlineData("NotListed", true, true, false)]
    [InlineData("Microsoft.WindowsStore", true, false, false)]
    [InlineData("Microsoft.MicrosoftEdge", true, false, false)]
    public void UserPackageEligibilityAllowsUnlistedStoreAppsButBlocksProtected(string name, bool trust, bool component, bool expected)
        => Assert.Equal(expected, AppInventory.EligibleUserPackage(name, trust, component));

    [Theory]
    [InlineData(1, 900, 96, 1)]
    [InlineData(2, 900, 96, 2)]
    [InlineData(2, 700, 96, 2)]
    [InlineData(2, 600, 96, 1)]
    [InlineData(2, 900, 144, 1)]
    [InlineData(3, 900, 96, 2)]
    public void StorageVolumeGridPairsDisksWhenSpaceAllows(int count, int width, int dpi, int expected)
        => Assert.Equal(expected, MainForm.VolumeColumnsFor(count, width, dpi));

    [Fact]
    public void ExplicitSelectionOnlyWithExactBrokerContext()
    {
        var a = App(); var b = App("Other"); var pc = Pc();
        var snapshot = Snapshot(a, b, pc);
        Assert.Null(AppRemoval.Prepare(snapshot, []));
        Assert.Null(AppRemoval.Prepare(snapshot, [pc]));
        Assert.Null(AppRemoval.Prepare(snapshot, [a, a]));
        Assert.Null(AppRemoval.Prepare(snapshot, [a with { Id = "Demo_newVersion" }]));
        Assert.Null(AppRemoval.Prepare(snapshot with { Incomplete = [AppOrigin.Package] }, [a]));
        var wire = AppRemoval.Prepare(snapshot, [b, a])!;
        Assert.Equal(new[] { b.Id, a.Id }, wire.ExpectedFullNames);
        Assert.True(AppRemoval.Bound(wire, Sid, false));
        Assert.False(AppRemoval.Bound(wire, "other", false));
        Assert.False(AppRemoval.Bound(wire, Sid, true));
        Assert.False(AppRemoval.Bound(wire with { Deprovision = true }, Sid, false));
        Assert.False(AppRemoval.Bound(wire with { EntryIds = ["catalog-bypass"] }, Sid, false));
        Assert.False(AppRemoval.Bound(wire with { ExpectedFullNames = [a.Id, b.Id] }, Sid, false));
        Assert.False(AppRemoval.Bound(wire with { ExpectedFullNames = null }, Sid, false));
        Assert.False(AppRemoval.Bound(wire with { ExpectedFullNames = [a.Id] }, Sid, false));
        var many = Enumerable.Range(1, AppRemoval.MaxBatch + 1).Select(i => App($"Demo{i}")).ToArray();
        Assert.Null(AppRemoval.Prepare(Snapshot(many), many));
    }

    [Fact]
    public void ErrorOrDifferentTargetCannotBecomeSuccess()
    {
        var app = App();
        var step = new BrokerJobs.PlanStepDto("appx", "appx Demo", "Irreversible", "demo");
        var dto = new BrokerJobs.RemoveBloatwareResultDto(1, 0, 0, 0, [step]);
        Assert.True(AppRemoval.Confirmed(dto, 0, app));
        Assert.False(AppRemoval.Confirmed(null, 0, app));
        Assert.False(AppRemoval.Confirmed(dto, 1, app));
        Assert.False(AppRemoval.Confirmed(dto, 0, App("other")));
        Assert.False(AppRemoval.Confirmed(dto with { Steps = [step with { IsError = true }] }, 0, app));
        Assert.False(AppRemoval.Confirmed(dto with { Steps = [step with { Kind = "Refused" }] }, 0, app));
        Assert.False(AppRemoval.Confirmed(dto, 0, Pc()));
    }

    [Fact]
    public void MissingIsNotRemovalOrRebootAndUpdatedRegistrationIsNotMissing()
    {
        var app = App();
        Assert.Equal(AppCheck.Unknown, AppFiles.Reconcile(app, "other", Snapshot()));
        Assert.Equal(AppCheck.Changed, AppFiles.Reconcile(app, Sid, Snapshot(app with { Id = "Demo_new" })));
        Assert.Equal(AppCheck.Present, AppFiles.Reconcile(app, Sid, Snapshot(app)));
        Assert.Equal(AppCheck.Missing, AppFiles.Reconcile(app, Sid, Snapshot()));
        Assert.Equal(AppCheck.Changed, AppFiles.Reconcile(Pc(), Sid, Snapshot(Pc() with { Version = "2" })));
        Assert.Equal(AppCheck.Unknown, AppFiles.Reconcile(Pc(), Sid, new(Sid, [], [AppOrigin.Machine])));
        Assert.NotEqual(MainForm.ApplicationsPage.Report(new(AppCheck.Missing), false),
            MainForm.ApplicationsPage.Report(new(AppCheck.Missing), true));
    }

    [Theory]
    [InlineData(@"C:\Program Files")]
    [InlineData(@"C:\Windows")]
    [InlineData(@"D:\Data")]
    [InlineData(@"C:\Users\demo\Documents")]
    [InlineData(@"\\server\share\app")]
    [InlineData(@"C:\Program Files\App\..\Different")]
    public void TraceCheckNeverTargetsRootsDocumentsOrGuessedPaths(string path) =>
        Assert.Null(AppFiles.Folder(Pc() with { Location = path }, @"C:\Local", [@"C:\Program Files"]));

    [Fact]
    public void OnlyAssociatedFoldersCanBeChecked()
    {
        Assert.Equal(@"C:\Local\Packages\Demo_publisher", AppFiles.Folder(App(), @"C:\Local", []));
        Assert.Equal(Pc().Location, AppFiles.Folder(Pc(), @"C:\Local", [@"C:\Program Files"]));
        Assert.Null(AppFiles.Folder(App() with { Family = @"Demo_..\Other" }, @"C:\Local", []));
        Assert.Null(AppFiles.Folder(App() with { Family = "Other_publisher" }, @"C:\Local", []));
    }

    private static IEnumerable<Control> Children(Control root)
    {
        foreach (Control child in root.Controls)
        {
            yield return child;
            foreach (var c in Children(child)) yield return c;
        }
    }

    [Theory]
    [InlineData(UiLanguage.Russian, false)]
    [InlineData(UiLanguage.English, true)]
    public void PassivePageNoActionsUntilSelectedAndConfirmed(UiLanguage language, bool dark)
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
                string preview = "";
                using var page = new MainForm.ApplicationsPage(
                    _ => { called = true; throw new InvalidOperationException(); },
                    (s, action) => { preview = s; }, // decline; the action must never run
                    _ => { called = true; throw new InvalidOperationException(); },
                    () => { called = true; return Task.FromResult(false); }) { Size = new System.Drawing.Size(980, 594) };
                page.CreateControl();
                page.PerformLayout();
                var nodes = Children(page).ToArray();
                var grid = Assert.Single(nodes.OfType<DataGridView>());
                var search = Assert.Single(nodes.OfType<WcSearchBox>());
                var filter = Assert.Single(nodes.OfType<WcComboBox>());
                var showSystem = Assert.Single(nodes.OfType<WcCheckBox>());
                var details = Assert.Single(nodes.OfType<TextBox>(), x => x.Multiline);
                Button Button(string label) => Assert.Single(nodes.OfType<Button>(), x => x.Text == Loc.Tr(label));
                Assert.True(grid.ReadOnly && !grid.AllowUserToAddRows && !grid.AllowUserToDeleteRows && details.ReadOnly);
                Assert.False(Button("Удалить отмеченные…").Enabled);
                Assert.False(showSystem.Checked);
                page.Bind(new(Sid, [App(), Pc(), App("Other") with { Route = AppRoute.Protected }], [AppOrigin.User]));
                // Protected components are hidden by default until user opts in.
                Assert.Equal(2, grid.RowCount);
                Assert.Empty(grid.SelectedRows);
                Assert.Contains(nodes.OfType<Label>(), x => x.Text.Contains(Loc.Tr("Неполный список: ")));
                showSystem.Checked = true;
                Assert.Equal(3, grid.RowCount);
                grid.CurrentCell = grid.Rows[2].Cells[1];
                Assert.False(Button("Отметить пакет").Enabled);
                Assert.False(Button("Перейти в параметры…").Enabled);
                Assert.True(Button("Удалить системное…").Enabled);
                grid.CurrentCell = grid.Rows[1].Cells[1];
                Assert.True(Button("Перейти в параметры…").Enabled);
                Assert.True(Button("Отметить пакет").Enabled);
                Assert.False(Button("Удалить системное…").Enabled);
                grid.CurrentCell = grid.Rows[0].Cells[1];
                Button("Отметить пакет").PerformClick();
                Assert.True(Button("Удалить отмеченные…").Enabled);
                Button("Удалить отмеченные…").PerformClick();
                Assert.Contains(App().Id, preview);
                Assert.DoesNotContain(App("Other").Id, preview);
                search.SearchText = "desktop";
                Assert.Single(grid.Rows.Cast<DataGridViewRow>());
                Assert.False(Button("Удалить отмеченные…").Enabled);
                filter.SelectedIndex = 3;
                Assert.Equal(0, grid.RowCount);
                Assert.False(called);
                Assert.Equal(language == UiLanguage.English ? "Show apps" : "Показать приложения",
                    Button("Показать приложения").Text);
            }
            catch (Exception e) { failure = e; }
            finally { Loc.SetLanguage(original); UiTheme.Apply(host, palette); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
