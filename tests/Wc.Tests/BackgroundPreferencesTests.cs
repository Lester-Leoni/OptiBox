using Wc.Core.Settings;
using Xunit;

namespace Wc.Tests;

public sealed class BackgroundPreferencesTests
{
    [Fact]
    public void FreshSettingsStartQuietAndCloseNormally()
    {
        var settings = new AppSettings();
        Assert.False(settings.MinimizeToTray);
        Assert.False(settings.StartWithWindows);
        Assert.Equal(0, settings.ReminderDays);
        Assert.False(settings.ShouldStartInTray(true));
        Assert.False(settings.ShouldHideOnClose(userClosing: true, exitingFromTray: false));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void ArgumentOnlyHidesWindowIfTrayWasChosen(bool optIn, bool requested, bool expected) =>
        Assert.Equal(expected, new AppSettings { MinimizeToTray = optIn }.ShouldStartInTray(requested));

    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(false, true, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, true, false)]
    public void OnlyOrdinaryCloseCanHideAndOnlyWithOptIn(bool optedIn, bool userClose, bool trayExit, bool expected) =>
        Assert.Equal(expected, new AppSettings { MinimizeToTray = optedIn }.ShouldHideOnClose(userClose, trayExit));

    [Fact]
    public void PriorImplicitTrayDefaultIsNotCarriedIntoOptIn()
    {
        var root = Path.Combine(Path.GetTempPath(), "optibox-bg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var file = SettingsStore.FilePath(root);
        try
        {
            File.WriteAllText(file, """{"minimizeToTray":true,"startWithWindows":false,"language":"en","darkTheme":true}""");
            var upgraded = SettingsStore.Load(root);
            Assert.False(upgraded.MinimizeToTray);
            Assert.False(upgraded.StartWithWindows);
            Assert.Equal("en", upgraded.Language);
            Assert.True(upgraded.DarkTheme);

            upgraded.MinimizeToTray = true;
            SettingsStore.Save(upgraded, root);
            Assert.True(SettingsStore.Load(root).MinimizeToTray);
        }
        finally
        {
            File.Delete(file);
            Directory.Delete(root);
        }
    }
}
