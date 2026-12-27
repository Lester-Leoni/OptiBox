using System.Drawing;
using System.Windows.Forms;
using Wc.App;
using Wc.Core.Localization;
using Xunit;

namespace Wc.Tests;

public class ObsidianRedesignTests
{
    private static T OnSta<T>(Func<T> work)
    {
        T result = default!;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { result = work(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new InvalidOperationException("STA worker failed", failure);
        return result;
    }

    [Theory]
    [InlineData("Segmented360", 0, null)]
    [InlineData("Segmented360", 52, 61.0)]
    [InlineData("Segmented360", 100, 100.0)]
    [InlineData("Segmented360", double.NaN, double.PositiveInfinity)]
    [InlineData("Arc240", 0, null)]
    [InlineData("Arc240", 64, null)]
    [InlineData("Arc240", 150, null)]
    public void RingGauge_RendersAllStylesAndEdgeValues(string styleName, double percent, double? inner)
    {
        var style = Enum.Parse<WcRingStyle>(styleName);
        var ok = OnSta(() =>
        {
            using var gauge = new WcRingGauge
            {
                Size = new Size(140, 140),
                RingStyle = style,
                Animate = false,
                BackColor = UiTheme.Panel,
            };
            gauge.SetValue(percent, "52%", "Commit 61%", inner);
            using var bmp = new Bitmap(140, 140);
            gauge.DrawToBitmap(bmp, new Rectangle(0, 0, 140, 140));
            return bmp.Width == 140 && bmp.Height == 140;
        });

        Assert.True(ok);
    }

    [Fact]
    public void CommandPalette_FiltersByTitleAndSubtitle_CaseInsensitive()
    {
        var items = new[]
        {
            new CommandPaletteItem("Очистка", "Раздел", WcIconKind.Clean, "Enter", () => { }),
            new CommandPaletteItem("Приватность", "Раздел", WcIconKind.Privacy, "Enter", () => { }),
            new CommandPaletteItem("Открыть виджет OptiBox Pulse", "Команда · только чтение", WcIconKind.Diagnostics, "Ctrl+Alt+O", () => { }),
        };

        Assert.Equal(3, CommandPaletteDialog.FilterItems(items, "").Count);
        Assert.Equal(3, CommandPaletteDialog.FilterItems(items, "   ").Count);

        var byTitle = CommandPaletteDialog.FilterItems(items, "очист");
        Assert.Single(byTitle);
        Assert.Equal("Очистка", byTitle[0].Title);

        var bySub = CommandPaletteDialog.FilterItems(items, "чтение");
        Assert.Single(bySub);
        Assert.Contains("Pulse", bySub[0].Title);

        Assert.Empty(CommandPaletteDialog.FilterItems(items, "несуществующая_команда"));
    }

    [Fact]
    public void RedesignTheme_HasUniqueNonEmptyRadiiAndValidPairs()
    {
        Assert.True(UiTheme.RadiusChip < UiTheme.RadiusControl);
        Assert.True(UiTheme.RadiusControl < UiTheme.RadiusCard);
        Assert.True(UiTheme.RadiusCard < UiTheme.RadiusHero);
        Assert.True(UiTheme.RadiusHero < UiTheme.RadiusWidget);
        Assert.Empty(EnStrings.Duplicates);
        Assert.True(EnStrings.Map.ContainsKey("Командная палитра"));
        Assert.True(EnStrings.Map.ContainsKey("МОНИТОР"));
    }

    [Fact]
    public void InkText_NeverRemapsToDark_WhenSwitchingThemes()
    {
        var originalDark = UiTheme.IsDark;
        using var form = new Form { BackColor = UiTheme.Bg, ForeColor = UiTheme.Text };
        var heroLabel = new Label { ForeColor = UiTheme.InkText, BackColor = UiTheme.Ink };
        form.Controls.Add(heroLabel);
        try
        {
            UiTheme.Apply(form, dark: false);
            UiTheme.Apply(form, dark: true);
            Assert.Equal(UiTheme.InkText, heroLabel.ForeColor);
            Assert.Equal(UiTheme.InkText, UiTheme.CurrentColor(UiTheme.InkText));
            Assert.Equal(UiTheme.InkMuted, UiTheme.CurrentColor(UiTheme.InkMuted));
        }
        finally
        {
            UiTheme.Apply(form, dark: originalDark);
        }
    }
}
