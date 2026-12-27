using System.Drawing;
using System.Runtime.ExceptionServices;
using System.Windows.Forms;
using Wc.App;
using Wc.Core.Localization;
using Xunit;

namespace Wc.Tests;

// These tests assemble only passive production controls: no MainForm constructor,
// settings, tray, catalog probes, network, shells, update providers or broker.
public sealed class WeeklyDashboardTests
{
    private static void OnSta(Action body)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            var old = Loc.Language;
            var dark = UiTheme.IsDark;
            using var scope = new Form();
            try { body(); }
            catch (Exception ex) { error = ex; }
            finally { Loc.SetLanguage(old); UiTheme.Apply(scope, dark); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
    }

    private static IEnumerable<Control> Children(Control root)
    {
        foreach (Control child in root.Controls)
        {
            yield return child;
            foreach (var control in Children(child)) yield return control;
        }
    }

    [Theory]
    [InlineData(96)]
    [InlineData(120)]
    [InlineData(144)]
    [InlineData(192)]
    public void WidthThresholdTracksLogicalPixels(int dpi)
    {
        int threshold = 644 * dpi / 96;
        Assert.True(MainForm.StackWeeklyCards(threshold - 1, dpi));
        Assert.False(MainForm.StackWeeklyCards(threshold, dpi));
        Assert.False(MainForm.ShowQuickIllustration(780 * dpi / 96 - 1, dpi));
        Assert.True(MainForm.ShowQuickIllustration(780 * dpi / 96, dpi));
        Assert.Equal(dpi > 120, MainForm.StackWeeklyCards(1366 - 320 * dpi / 96, dpi));
    }

    [Fact]
    public void NativeScrollbarsFollowPaletteAndRespectHighContrast()
    {
        Assert.Equal("Explorer", UiTheme.ScrollbarTheme(false, false));
        Assert.Equal("DarkMode_Explorer", UiTheme.ScrollbarTheme(true, false));
        Assert.Null(UiTheme.ScrollbarTheme(false, true));
        Assert.Null(UiTheme.ScrollbarTheme(true, true));
    }

    [Theory]
    [InlineData(UiLanguage.Russian)]
    [InlineData(UiLanguage.English)]
    public void ReviewDistinguishesOptionalCachesAndRecyclingFromFreeSpace(UiLanguage language) => OnSta(() =>
    {
        Loc.SetLanguage(language);
        var normal = MainForm.ConfirmQuickText(17, 2048, false);
        var plus = MainForm.ConfirmQuickText(17, 2048, true);
        var permanent = MainForm.ConfirmQuickText(17, 2048, false, permanent: true);
        string cache = language == UiLanguage.Russian ? "браузеров" : "browsers";
        Assert.DoesNotContain(cache, normal);
        Assert.Contains(cache, plus);
        Assert.Contains("17", normal);
        Assert.Contains(language == UiLanguage.Russian ? "занимают место" : "take up space", normal);
        Assert.Contains(language == UiLanguage.Russian ? "безвозвратно" : "permanently", permanent);
        Assert.DoesNotContain(language == UiLanguage.Russian ? "занимают место" : "take up space", permanent);
        Assert.NotEqual(0, UiTheme.AppBigIcon.Width);
        Assert.NotEqual(0, UiTheme.AppSmallIcon.Width);
        Assert.NotEqual(MainForm.CheckedUpdatesSummary(-1, DateTime.UnixEpoch),
            MainForm.CheckedUpdatesSummary(0, DateTime.UnixEpoch));
        Assert.Contains("23", MainForm.CheckedUpdatesSummary(23, DateTime.UnixEpoch));
    });

    [Theory]
    [InlineData(UiLanguage.Russian)]
    [InlineData(UiLanguage.English)]
    public void UpdateHelpersClassifyRuntimeErrorsAndManualDriverConfirmation(UiLanguage language)
    {
        var previous = Loc.Language;
        Loc.SetLanguage(language);
        try
        {
            var app = new PackageOffer("Pandoc", "JohnMacFarlane.Pandoc", "JohnMacFarlane.Pandoc", "3.13", "3.15", "winget", "");
            var runtime = new PackageOffer("Microsoft Windows Desktop Runtime 10", "Microsoft.DotNet.DesktopRuntime.10", "Microsoft.DotNet.DesktopRuntime.10", "10.0.15", "10.0.16", "winget", "");
            var otherRuntime = new PackageOffer("Microsoft Windows Desktop Runtime 8", "Microsoft.DotNet.DesktopRuntime.8", "Microsoft.DotNet.DesktopRuntime.8", "8.0.10", "8.0.11", "winget", "");

            Assert.True(PackageUpdates.IsOwnRuntimePackage(runtime));
            Assert.False(PackageUpdates.IsOwnRuntimePackage(otherRuntime));
            Assert.False(PackageUpdates.IsOwnRuntimePackage(app));

            var ordered = PackageUpdates.SortForUpgrade([runtime, app, otherRuntime]);
            Assert.Equal(runtime.Id, ordered[^1].Id);

            var wslErr = PackageUpdates.FormatWinGetError(Microsoft.Management.Deployment.InstallResultStatus.InstallError, unchecked((int)0x80073D28));
            var pandocErr = PackageUpdates.FormatWinGetError(Microsoft.Management.Deployment.InstallResultStatus.InstallError, unchecked((int)0x8A150030));
            var unknownErr = PackageUpdates.FormatWinGetError(Microsoft.Management.Deployment.InstallResultStatus.InstallError, 0x1234);
            Assert.Contains("0x80073D28", wslErr);
            Assert.Contains(language == UiLanguage.Russian ? "права администратора" : "administrator privileges", wslErr);
            Assert.Contains("0x8A150030", pandocErr);
            Assert.Contains(language == UiLanguage.Russian ? "удалить старую версию" : "uninstall the previous version", pandocErr);
            Assert.Contains("0x00001234", unknownErr);

            var manual = new UpdateReport([new("HP", false, Loc.Tr("Windows требует отдельного подтверждения."))], false, false);
            var mixed = new UpdateReport([
                new("HP", false, Loc.Tr("Windows требует отдельного подтверждения.")),
                new("GPU", false, "Error")
            ], false, false);
            var cancelled = new UpdateReport([new("HP", false, Loc.Tr("Windows требует отдельного подтверждения."))], false, true);
            Assert.True(MainForm.AllRequireManualWindowsUpdate(manual));
            Assert.False(MainForm.AllRequireManualWindowsUpdate(mixed));
            Assert.False(MainForm.AllRequireManualWindowsUpdate(cancelled));
        }
        finally
        {
            Loc.SetLanguage(previous);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CurrentSectionIsAlsoAnnouncedWithoutColor(bool advanced) => OnSta(() =>
    {
        using var button = MainForm.CreateNavigationItem("Example", WcIconKind.Journal);
        Assert.True(button.TabStop);
        Assert.Equal("Example", button.AccessibleName);
        Assert.False(button.AccessibilityObject.State.HasFlag(AccessibleStates.Selected));
        button.Active = true;
        Assert.True(button.AccessibilityObject.State.HasFlag(AccessibleStates.Selected));
        Assert.False(string.IsNullOrEmpty(button.AccessibleDescription));
        button.Active = false;
        Assert.Null(button.AccessibleDescription);
        Assert.False(button.AccessibilityObject.State.HasFlag(AccessibleStates.Selected));
        using var current = new Label();
        using var toggle = new Button();
        MainForm.SetModeCaptions(current, toggle, advanced);
        Assert.Equal(advanced ? Loc.Tr("Расширенный режим") : Loc.Tr("Простой режим"), current.Text);
        Assert.Equal(advanced ? Loc.Tr("В простой режим") : Loc.Tr("В расширенный режим"), toggle.Text);
        Assert.Equal(current.Text, toggle.AccessibleDescription);
    });

    [Theory]
    [InlineData(UiLanguage.Russian, false, "Инструменты для Windows")]
    [InlineData(UiLanguage.Russian, true, "Инструменты для Windows")]
    [InlineData(UiLanguage.English, false, "Tools for Windows")]
    [InlineData(UiLanguage.English, true, "Tools for Windows")]
    public void SidebarBrandUsesLocalizedOptiBoxCaption(UiLanguage language, bool dark, string subtitle) => OnSta(() =>
    {
        Loc.SetLanguage(language);
        using var scope = new Form();
        UiTheme.Apply(scope, dark);
        using var status = new Label();
        var (panel, _, _) = MainForm.BuildSidebar(status);
        using var sidebar = panel;
        sidebar.Size = new Size(244, 550);
        sidebar.CreateControl();
        sidebar.PerformLayout();

        var brand = Assert.Single(sidebar.Controls.Cast<Control>(),
            c => c.AccessibleName == $"OptiBox — {subtitle}");
        using var bitmap = new Bitmap(brand.Width, brand.Height);
        brand.DrawToBitmap(bitmap, brand.ClientRectangle);
        Assert.Equal(UiTheme.Ink.ToArgb(), bitmap.GetPixel(brand.Width / 2, (brand.Height - 54) / 2 + 2).ToArgb());
        Assert.StartsWith("OptiBox ", Wc.Core.AppInfo.Title);
        Assert.Equal("OptiBox", typeof(MainForm).Assembly.GetName().Name);
    });

    [Theory]
    [InlineData(UiLanguage.Russian, false)]
    [InlineData(UiLanguage.Russian, true)]
    [InlineData(UiLanguage.English, false)]
    [InlineData(UiLanguage.English, true)]
    public void WeeklyBoardKeepsOnePrimaryActionAndAllSecondaryTasks(UiLanguage language, bool dark) => OnSta(() =>
    {
        Loc.SetLanguage(language);
        using var scope = new Form();
        UiTheme.Apply(scope, dark);
        using var frame = new Panel { BackColor = UiTheme.Bg, Font = UiTheme.Body, Size = new Size(1366, 688) };
        var calls = new List<MainForm.HomeTask>();
        var board = MainForm.CreateWeeklyView(calls.Add, false);
        var (sidebar, stack, current) = MainForm.BuildSidebar(UiTheme.StyleStatus(new Label()));
        var (bar, mode, _) = MainForm.CreateThemeBar(dark);
        MainForm.SetModeCaptions(current, mode, false);
        stack.Controls.Add(MainForm.CreateNavigationItem(Loc.Tr("Обслуживание"), WcIconKind.Maintenance));
        stack.Controls.Add(MainForm.CreateNavigationItem(Loc.Tr("Обновления"), WcIconKind.Refresh));
        stack.Controls.Add(MainForm.CreateNavigationItem(Loc.Tr("Настройки"), WcIconKind.Settings));
        ((WcNavButton)stack.Controls[0]).Active = true;
        var pages = new Panel { Dock = DockStyle.Fill, Padding = new Padding(24, 4, 24, 12) };
        pages.Controls.Add(board.Page);
        var workspace = new Panel { Dock = DockStyle.Fill };
        workspace.Controls.Add(pages);
        workspace.Controls.Add(bar);
        frame.Controls.Add(workspace);
        frame.Controls.Add(sidebar);
        frame.CreateControl();
        frame.PerformLayout();

        var controls = Children(board.Page).ToArray();
        var buttons = controls.OfType<WcActionButton>().Where(b => b.Visible).ToArray();
        Assert.Empty(calls);
        Assert.Equal(6, controls.OfType<WcSurfaceCard>().Count());
        Assert.Equal(8, buttons.Length);
        Assert.Single(buttons, b => b.Name == "HomeIcons");
        Assert.Single(buttons, b => b.Name == "HomeBlankIcon");
        Assert.Equal("HomeBrowserCaches", board.BrowserCaches.Name);
        Assert.False(board.BrowserCaches.Checked);
        Assert.True(board.BrowserCaches.Visible);
        using var picker = MainForm.CreateIconPicker();
        Assert.False(picker.DereferenceLinks || picker.Multiselect || picker.AddToRecent || picker.AddExtension);
        Assert.True(picker.CheckFileExists && picker.CheckPathExists && picker.RestoreDirectory);
        Assert.Contains(language == UiLanguage.Russian ? "ярлык" : "shortcut", picker.Title);
        Assert.Equal("HomeStandard", Assert.Single(buttons, b => b.Accent).Name);
        Assert.False(board.QuickSlot.Visible);
        Assert.All(buttons, b => Assert.True(b.TabStop && !string.IsNullOrWhiteSpace(b.Text)));
        var programs = Assert.Single(buttons, b => b.Name == "HomePrograms");
        var drivers = Assert.Single(buttons, b => b.Name == "HomeDrivers");
        Assert.StartsWith(language == UiLanguage.Russian ? "Проверить" : "Check", programs.Text);
        Assert.StartsWith(language == UiLanguage.Russian ? "Проверить" : "Check", drivers.Text);
        if (language == UiLanguage.English)
            Assert.All(Children(frame).Where(c => c.Visible), c => Assert.DoesNotMatch("[А-Яа-яЁё]", c.Text));

        foreach (var width in new[] { 1366, 1920, 684, 910, 1366 })
        {
            frame.Width = width;
            frame.PerformLayout();
            var first = (WcSurfaceCard)programs.Parent!.Parent!.Parent!;
            var second = (WcSurfaceCard)drivers.Parent!.Parent!.Parent!;
            bool stacked = MainForm.StackWeeklyCards(first.Parent!.ClientSize.Width, first.Parent.DeviceDpi);
            Assert.Equal(stacked, second.Top > first.Top);
            Assert.False(first.Bounds.IntersectsWith(second.Bounds));
            Assert.All(buttons, b => Assert.True(b.Right <= b.Parent!.ClientSize.Width && b.Bottom <= b.Parent.ClientSize.Height,
                $"{width}: {b.Name} {b.Bounds} outside {b.Parent!.ClientSize}"));
        }
        foreach (var b in buttons) b.PerformClick();
        Assert.Equal(8, calls.Distinct().Count());
        Assert.Contains(MainForm.HomeTask.BlankIcon, calls);
        Assert.Contains(MainForm.HomeTask.Icons, calls);
        Assert.DoesNotContain(MainForm.HomeTask.Back, calls);
        var before = board.PrivacyButton.Text;
        MainForm.SetPrivacyCaptions(board.PrivacyButton, board.PrivacySummary, true);
        Assert.NotEqual(before, board.PrivacyButton.Text);
        MainForm.SetPrivacyCaptions(board.PrivacyButton, board.PrivacySummary, false);
        Assert.Equal(before, board.PrivacyButton.Text);
        Assert.True(MainForm.IsNavPageVisible(isHome: true, isSettings: false, advanced: false));
        Assert.True(MainForm.IsNavPageVisible(isHome: false, isSettings: true, advanced: false));
        Assert.False(MainForm.IsNavPageVisible(isHome: false, isSettings: false, advanced: false));
        Assert.False(MainForm.IsNavPageVisible(isHome: true, isSettings: false, advanced: true));
        Assert.True(MainForm.IsNavPageVisible(isHome: false, isSettings: false, advanced: true));
        Assert.True(MainForm.IsNavPageVisible(isHome: false, isSettings: true, advanced: true));
    });

    [Fact]
    public void SimpleMode_ContainsNoIrreversibleActions_AndRecycleConfirmMentionsRestorePoint() => OnSta(() =>
    {
        var taskNames = Enum.GetNames<MainForm.HomeTask>();
        Assert.DoesNotContain("Deep", taskNames);
        Assert.DoesNotContain("Components", taskNames);
        Assert.DoesNotContain("EmptyBin", taskNames);

        var board = MainForm.CreateWeeklyView(_ => { }, false);
        var controls = Children(board.Page).ToArray();
        var buttonNames = controls.OfType<WcActionButton>().Select(b => b.Name).ToArray();
        Assert.DoesNotContain("HomeDeep", buttonNames);
        Assert.DoesNotContain("HomeComponents", buttonNames);
        Assert.DoesNotContain("HomeEmptyBin", buttonNames);
        Assert.DoesNotContain(controls.OfType<Label>(), l =>
            l.Text.Contains("Дополнительная очистка", StringComparison.OrdinalIgnoreCase) ||
            l.Text.Contains("необратимы", StringComparison.OrdinalIgnoreCase));

        var withStats = MainForm.FormatEmptyRecycleBinConfirm(true, 12, 4096);
        Assert.Contains("12", withStats);
        Assert.Contains("Точка восстановления эти файлы не вернёт", withStats);

        var noStats = MainForm.FormatEmptyRecycleBinConfirm(false, 0, 0);
        Assert.Contains("недоступен", noStats);
        Assert.Contains("Точка восстановления эти файлы не вернёт", noStats);
    });

    [Fact]
    public void CleanProfileDefaultsAndQuickCleanupIsolationHoldAgainstAdvancedSettings()
    {
        var clean = new Wc.Core.Settings.AppSettings().Normalized();
        Assert.False(clean.AdvancedMode);
        Assert.False(clean.MinimizeToTray);
        Assert.False(clean.StartWithWindows);
        Assert.False(clean.DarkTheme);
        Assert.False(clean.PermanentDeleteByDefault);
        Assert.Equal(0, clean.ReminderDays);

        var allRules = Wc.Core.Clean.CleanRuleStore.LoadEmbedded().Entries;
        var defaultQuick = MainForm.SelectQuickCleanupRules(allRules, includeBrowsers: false);
        Assert.Single(defaultQuick);
        Assert.Equal("clean.system.user-temp", defaultQuick[0].Id);

        var withBrowsers = MainForm.SelectQuickCleanupRules(allRules, includeBrowsers: true);
        Assert.All(withBrowsers, r =>
        {
            Assert.False(r.RequiresAdmin);
            Assert.Equal("low", r.Risk);
            Assert.True(r.Id == "clean.system.user-temp" || r.Id.StartsWith("clean.browser.", StringComparison.Ordinal));
        });
        Assert.DoesNotContain(withBrowsers, r => r.Id is "clean.system.win-temp" or "clean.system.windows-update" or "clean.app.telegram");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SimpleModeKeyboardAndScaledLayoutsWorkInBothThemes(bool dark) => OnSta(() =>
    {
        using var scope = new Form();
        UiTheme.Apply(scope, dark);
        var calls = new List<MainForm.HomeTask>();
        var board = MainForm.CreateWeeklyView(calls.Add, false);
        var (sidebar, stack, _) = MainForm.BuildSidebar(UiTheme.StyleStatus(new Label()));
        var navBtn = MainForm.CreateNavigationItem(Loc.Tr("Обслуживание"), WcIconKind.Maintenance);
        var navClicked = 0;
        navBtn.Click += (_, _) => navClicked++;
        stack.Controls.Add(navBtn);

        using var frame = new Panel
        {
            BackColor = UiTheme.Bg,
            Font = UiTheme.Body,
            Size = new Size(1040, 680),
        };
        frame.Controls.Add(board.Page);
        frame.Controls.Add(sidebar);
        frame.CreateControl();
        frame.PerformLayout();

        // Keyboard: WcNavButton responds to Enter and Space; every visible action button is TabStop and responds to PerformClick.
        var enter = new KeyEventArgs(Keys.Enter);
        typeof(WcNavButton).GetMethod("OnKeyDown", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(navBtn, [enter]);
        var space = new KeyEventArgs(Keys.Space);
        typeof(WcNavButton).GetMethod("OnKeyDown", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(navBtn, [space]);
        Assert.Equal(2, navClicked);

        // Simulated logical viewports matching 125% (1093px on 1366), 150% (910px on 1366), and 200% (683px on 1366).
        foreach (var width in new[] { 1093, 910, 683 })
        {
            frame.Width = width;
            frame.PerformLayout();
            var buttons = Children(board.Page).OfType<WcActionButton>().Where(b => b.Visible).ToArray();
            Assert.Equal(8, buttons.Length);
            Assert.All(buttons, b =>
            {
                Assert.True(b.TabStop);
                Assert.True(b.Right <= b.Parent!.ClientSize.Width, $"{width}px: {b.Name} clipped horizontally");
                Assert.True(b.Bottom <= b.Parent.ClientSize.Height, $"{width}px: {b.Name} clipped vertically");
            });
        }
    });
}
