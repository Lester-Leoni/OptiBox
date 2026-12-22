using System.Windows.Forms;
using Wc.App;
using Xunit;

namespace Wc.Tests;

/// <summary>
/// alpha14/alpha15 (Wave B + DPI acceptance): the dark controls are drawn by hand, so
/// their *geometry* is a correctness property, not taste. Two bugs are locked here:
///  (a) measuring the text with TextFormatFlags.NoPadding and drawing it without
///      NoPadding clipped the last characters ("Мимо корзи...");
///  (b) the glyph was a fixed 14 px while the label follows the monitor DPI, so on a
///      150% monitor a 14 px box sat next to 19 px text (pinched) — and the whole
///      layout is pixel-based (the form is built in code), so the glyph must scale
///      while the boxes stay as designed.
/// </summary>
public class UiControlsTests
{
    // WinForms controls want an STA thread; xUnit hands out MTA by default.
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

    private static int DrawnTextWidth(CheckBox box)
    {
        var m = ((WcCheckBox)box).GlyphMetrics;
        return box.PreferredSize.Width - m.Box - m.Gap - (m.Pad * 2);
    }

    private static int MeasuredTextWidth(string text) =>
        TextRenderer.MeasureText(
            text,
            UiTheme.Body,
            new Size(int.MaxValue, int.MaxValue),
            TextFormatFlags.SingleLine | TextFormatFlags.NoPadding).Width;

    [Fact]
    public void CheckBoxPreferredWidthLeavesRoomForTheWholeLabel()
    {
        var text = "Мимо корзины";
        var width = OnSta(() =>
        {
            using var box = new WcCheckBox { Font = UiTheme.Body, Text = text, AutoSize = true };
            return DrawnTextWidth(box);
        });

        // the drawn rectangle must be at least as wide as the text it has to fit
        Assert.True(width >= MeasuredTextWidth(text), $"drawn {width}px < measured {MeasuredTextWidth(text)}px");
    }

    [Fact]
    public void CheckBoxPreferredWidthGrowsWithTheLabel()
    {
        var (shortWidth, longWidth) = OnSta(() =>
        {
            using var a = new WcCheckBox { Font = UiTheme.Body, Text = "Да", AutoSize = true };
            using var b = new WcCheckBox
            {
                Font = UiTheme.Body,
                Text = "По умолчанию удалять мимо корзины (галочка «Мимо корзины» на странице очистки)",
                AutoSize = true,
            };
            return (a.PreferredSize.Width, b.PreferredSize.Width);
        });

        Assert.True(longWidth > shortWidth + 100, $"short {shortWidth}px, long {longWidth}px");
    }

    [Theory]
    [InlineData(96, 14, 8, 2, 2f)]
    [InlineData(120, 18, 10, 3, 2.5f)]
    [InlineData(144, 21, 12, 3, 3f)]
    [InlineData(192, 28, 16, 4, 4f)]
    public void CheckGlyphScalesWithTheMonitorDpi(int dpi, int box, int gap, int pad, float stroke)
    {
        var m = WcCheckBox.GlyphFor(dpi);
        Assert.Equal(box, m.Box);
        Assert.Equal(gap, m.Gap);
        Assert.Equal(pad, m.Pad);
        Assert.Equal(stroke, m.Stroke);
    }

    [Fact]
    public void CheckGlyphSurvivesNonsenseDpi()
    {
        var m = WcCheckBox.GlyphFor(0);
        Assert.Equal(14, m.Box);
        Assert.Equal(8, m.Gap);
        Assert.Equal(2, m.Pad);
    }

    [Fact]
    public void ComboIsOwnerDrawnListOnly()
    {
        var (style, mode, height) = OnSta(() =>
        {
            using var combo = new WcComboBox();
            return (combo.DropDownStyle, combo.DrawMode, combo.ItemHeight);
        });

        Assert.Equal(ComboBoxStyle.DropDownList, style);
        Assert.Equal(DrawMode.OwnerDrawFixed, mode);
        Assert.Equal(20, height);
    }

    [Fact]
    public void PaletteMeetsWcagContrast() => AssertPaletteContrast();

    private static void AssertPaletteContrast()
    {
        // 4.5:1 for text (1.4.3), 3:1 for the outline of an input control (1.4.11)
        Assert.True(Contrast(UiTheme.Text, UiTheme.Bg) >= 4.5, "text on bg");
        Assert.True(Contrast(UiTheme.Muted, UiTheme.Bg) >= 4.5, "muted on bg");
        Assert.True(Contrast(UiTheme.Muted, UiTheme.Panel) >= 4.5, "muted on panel");
        Assert.True(Contrast(UiTheme.AccentText, UiTheme.Accent) >= 4.5, "accent text on accent");
        Assert.True(Contrast(UiTheme.Warning, UiTheme.Bg) >= 4.5, "warning on bg");
        Assert.True(Contrast(UiTheme.Success, UiTheme.Bg) >= 4.5, "success on bg");
        Assert.True(Contrast(UiTheme.Success, UiTheme.Panel) >= 4.5, "success on panel");
        Assert.True(Contrast(UiTheme.Danger, UiTheme.Bg) >= 4.5, "danger on bg");
        Assert.True(Contrast(UiTheme.Border, UiTheme.Bg) >= 3.0, "border on bg");
        Assert.True(Contrast(UiTheme.Border, UiTheme.Panel) >= 3.0, "border on panel");
    }

    [Fact]
    public void DarkPaletteRecolorsAnExistingFormAndPreservesControlState()
    {
        OnSta(() =>
        {
            using var form = new Form { BackColor = UiTheme.Bg, ForeColor = UiTheme.Text };
            var filter = new TextBox { BackColor = UiTheme.Surface, ForeColor = UiTheme.Text, Text = "sample" };
            form.Controls.Add(filter);
            var lightSurface = filter.BackColor;
            try
            {
                UiTheme.Apply(form, dark: true);
                Assert.Equal(UiTheme.Surface, filter.BackColor);
                Assert.NotEqual(lightSurface, filter.BackColor);
                Assert.Equal(UiTheme.Text, filter.ForeColor);
                Assert.Equal("sample", filter.Text);
                AssertPaletteContrast();
                Assert.True(Contrast(UiTheme.PastelText, UiTheme.Lavender) >= 4.5);
            }
            finally
            {
                UiTheme.Apply(form, dark: false);
            }
            Assert.Equal(lightSurface, filter.BackColor);
            return true;
        });
    }

    [Fact]
    public void VectorIcons_RenderAllKindsCleanly()
    {
        foreach (WcIconKind kind in Enum.GetValues<WcIconKind>())
        {
            var bmp = WcIcons.GetBitmap(kind, UiTheme.Accent, 20);
            Assert.Equal(20, bmp.Width);
            Assert.Equal(20, bmp.Height);
        }
    }

    [Fact]
    public void CheckList_TogglesAndFiresItemCheck()
    {
        var (count, before, after, eventCount) = OnSta(() =>
        {
            using var list = new WcCheckList();
            var events = 0;
            list.ItemCheck += (_, _) => events++;
            list.AddItem(new WcCheckListItem("Rule A", "LOW", UiTheme.Accent), false);
            var b = list.GetItemChecked(0);
            list.ToggleItem(0);
            var a = list.GetItemChecked(0);
            return (list.ItemCount, b, a, events);
        });

        Assert.Equal(1, count);
        Assert.False(before);
        Assert.True(after);
        Assert.Equal(1, eventCount);
    }

    [Fact]
    public void ProgressBar_ClampsValues()
    {
        var (low, high) = OnSta(() =>
        {
            using var bar = new WcProgressBar();
            bar.Style = ProgressBarStyle.Continuous;
            bar.Value = -50;
            var l = bar.Value;
            bar.Value = 250;
            var h = bar.Value;
            return (l, h);
        });

        Assert.Equal(0, low);
        Assert.Equal(100, high);
    }

    private static double Contrast(Color a, Color b)
    {
        var la = Luminance(a);
        var lb = Luminance(b);
        var hi = Math.Max(la, lb);
        var lo = Math.Min(la, lb);
        return (hi + 0.05) / (lo + 0.05);
    }

    private static double Luminance(Color c) =>
        (0.2126 * Channel(c.R)) + (0.7152 * Channel(c.G)) + (0.0722 * Channel(c.B));

    private static double Channel(byte value)
    {
        var s = value / 255.0;
        return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }
}
