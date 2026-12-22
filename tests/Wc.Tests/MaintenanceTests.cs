using Microsoft.Win32;
using Wc.Core.Settings;
using Xunit;

namespace Wc.Tests;

/// <summary>P1-7: tray + "start with Windows" + maintenance reminder. The reminder is a
/// pure decision (no clock, no registry, no UI) because the alternative - silent cleaning
/// on a timer as administrator - is a decision this app refuses to make.</summary>
public sealed class MaintenanceTests
{
    private static readonly DateTime Now = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Evaluate_NoMaintenanceYet_UsesTheInstallDay_AndDoesNotNagOnDayOne()
    {
        var reminder = MaintenanceReminder.Evaluate(null, Now.AddHours(-2), Now, 7);

        Assert.False(reminder.ShouldRemind);
        Assert.Equal(0, reminder.DaysSince);
        Assert.Contains("ещё не запускалось", reminder.Text);
    }

    [Fact]
    public void Evaluate_NoMaintenanceYet_RemindsAfterTheGracePeriod()
    {
        var reminder = MaintenanceReminder.Evaluate(null, Now.AddDays(-9), Now, 7);

        Assert.True(reminder.ShouldRemind);
        Assert.Equal(9, reminder.DaysSince);
        Assert.Contains("ни разу", reminder.Text);
        Assert.Contains("9", reminder.Text);
    }

    [Fact]
    public void Evaluate_RecentMaintenance_IsQuiet_AndSaysWhenTheNextNudgeComes()
    {
        var reminder = MaintenanceReminder.Evaluate(Now.AddDays(-2), Now.AddDays(-30), Now, 7);

        Assert.False(reminder.ShouldRemind);
        Assert.Equal(2, reminder.DaysSince);
        Assert.Contains("через 5 дн.", reminder.Text);
    }

    [Fact]
    public void Evaluate_OverdueMaintenance_Reminds_WithTheRealGap()
    {
        var reminder = MaintenanceReminder.Evaluate(Now.AddDays(-21), Now.AddDays(-300), Now, 7);

        Assert.True(reminder.ShouldRemind);
        Assert.Equal(21, reminder.DaysSince);
        Assert.Contains("21 дн.", reminder.Text);
        Assert.Contains("очистку", reminder.Text);
    }

    [Fact]
    public void Evaluate_ZeroDays_TurnsRemindersOff_EvenIfOverdue()
    {
        var reminder = MaintenanceReminder.Evaluate(Now.AddDays(-100), Now.AddDays(-300), Now, 0);

        Assert.False(reminder.ShouldRemind);
        Assert.Contains("отключены", reminder.Text);
    }

    [Fact]
    public void Evaluate_FutureTimestamp_IsZero_NotNegative()
    {
        var reminder = MaintenanceReminder.Evaluate(Now.AddDays(5), Now, Now, 3);

        Assert.Equal(0, reminder.DaysSince);
        Assert.False(reminder.ShouldRemind);
    }

    [Theory]
    [InlineData(-5, 0)]
    [InlineData(0, 0)]
    [InlineData(3, 3)]
    [InlineData(500, MaintenanceReminder.MaxDays)]
    public void NormalizeDays_Clamps(int input, int expected) =>
        Assert.Equal(expected, MaintenanceReminder.NormalizeDays(input));

    [Fact]
    public void AutoStart_CommandIsAQuotedPathWithTheTrayArgument()
    {
        var command = AutoStart.CommandFor(@"C:\Program Files\OptiBox\OptiBox.exe");

        Assert.Equal("\"C:\\Program Files\\OptiBox\\OptiBox.exe\" --tray", command);
        Assert.True(AutoStart.IsSetFor(command, @"C:\Program Files\OptiBox\OptiBox.exe"));
    }

    [Fact]
    public void AutoStart_IsSetFor_RejectsAnotherCopy_AndAnEmptyValue()
    {
        var exe = @"C:\Tools\OptiBox.exe";
        Assert.True(AutoStart.IsSetFor(AutoStart.CommandFor(exe), exe));
        Assert.True(AutoStart.IsSetFor("C:\\Tools\\OptiBox.exe --tray", exe)); // unquoted variant
        Assert.False(AutoStart.IsSetFor(AutoStart.CommandFor(@"D:\Old\OptiBox.exe"), exe));
        Assert.False(AutoStart.IsSetFor("", exe));
        Assert.False(AutoStart.IsSetFor(null, exe));
    }

    [Fact]
    public void AutoStart_SetReadClear_RoundTrips_InATestKey()
    {
        const string runKey = @"Software\OptiBox\Tests\RunP17";
        var exe = Path.Combine(Path.GetTempPath(), "OptiBox.exe");
        AutoStart.Clear(runKey);
        try
        {
            Assert.Null(AutoStart.Read(runKey));
            AutoStart.Set(exe, runKey);
            Assert.True(AutoStart.IsSetFor(AutoStart.Read(runKey), exe));
            AutoStart.Clear(runKey);
            Assert.Null(AutoStart.Read(runKey));
        }
        finally
        {
            AutoStart.Clear(runKey);
            try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\OptiBox\Tests", throwOnMissingSubKey: false); } catch { }
        }
    }

    [Fact]
    public void Settings_TrayFields_SurviveARoundTrip()
    {
        var root = Path.Combine(Path.GetTempPath(), "wc-p17-" + Guid.NewGuid().ToString("N"));
        try
        {
            var saved = new AppSettings
            {
                MinimizeToTray = false,
                StartWithWindows = true,
                ReminderDays = 14,
                InstalledUtc = Now,
                LastMaintenanceUtc = Now.AddDays(-1),
            };
            SettingsStore.Save(saved, root);

            var loaded = SettingsStore.Load(root);

            Assert.False(loaded.MinimizeToTray);
            Assert.True(loaded.StartWithWindows);
            Assert.Equal(14, loaded.ReminderDays);
            Assert.Equal(Now, loaded.InstalledUtc!.Value);
            Assert.Equal(Now.AddDays(-1), loaded.LastMaintenanceUtc!.Value);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Settings_HandEditedReminderDays_AreClamped()
    {
        var root = Path.Combine(Path.GetTempPath(), "wc-p17-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, SettingsStore.FileName),
                "{\"reminderDays\": 100000, \"minimizeToTray\": true}");
            Assert.Equal(MaintenanceReminder.MaxDays, SettingsStore.Load(root).ReminderDays);

            File.WriteAllText(Path.Combine(root, SettingsStore.FileName), "{\"reminderDays\": -3}");
            Assert.Equal(0, SettingsStore.Load(root).ReminderDays);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
