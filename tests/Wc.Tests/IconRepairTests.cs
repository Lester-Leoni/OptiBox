using System.Text;
using Wc.App;
using Wc.Core.Changes;
using Wc.Core.Localization;
using Wc.Core.Primitives;
using Xunit;

namespace Wc.Tests;

// Never construct the live adapter. Even "success" is a recording fake, not a shell action.
public sealed class IconRepairTests
{
    private const string Selected = @"C:\Icons\Budget.lnk";
    private const string Target = @"D:\Reports\Budget.pdf";
    private const string Image = @"D:\Images\Budget.ico";

    private sealed class Shell : IIconShell
    {
        public ShellSession? Session = new("same-user", 2, 15);
        public bool Managed { get; set; }
        public bool Hidden { get; set; }
        public bool FailRequest, FailInspect;
        public int Inspections, Shows;
        public string? Requested;
        public ChangeKind ShowResult = ChangeKind.Change;
        public IconObservation Observation = new(new(Selected, "v1", Target, Image));
        public ShellSession? Current() => Session;
        public IconObservation Inspect(string path)
        {
            Inspections++;
            if (FailInspect) throw new UnauthorizedAccessException();
            return Observation;
        }
        public ChangeKind Show() { Shows++; return ShowResult; }
        public void RequestRefresh(string path)
        {
            if (FailRequest) throw new IOException();
            Requested = path;
        }
    }

    [Fact]
    public async Task RefreshOnlyRequestsTheApprovedFileAfterTwoMatchingObservations()
    {
        var shell = new Shell();
        IconPreview? preview = null;
        var result = await new IconRepair(shell).RunAsync(IconIntent.RefreshOne, () => Selected,
            p => { preview = p; return shell.Requested == null && shell.Inspections == 1; });
        Assert.Equal(new IconPreview(IconIntent.RefreshOne, Selected, Target, Image), preview);
        Assert.Equal(IconOutcome.RefreshRequested, result);
        Assert.Equal(2, shell.Inspections);
        Assert.Equal(Selected, shell.Requested);
        Assert.Equal(0, shell.Shows);
    }

    [Theory]
    [InlineData("cancel-picker", IconOutcome.Cancelled)]
    [InlineData("cancel-review", IconOutcome.Cancelled)]
    [InlineData("no-shell", IconOutcome.NoLocalShell)]
    [InlineData("managed", IconOutcome.Managed)]
    [InlineData("hidden", IconOutcome.Hidden)]
    [InlineData("replaced", IconOutcome.Changed)]
    [InlineData("session", IconOutcome.Changed)]
    [InlineData("policy", IconOutcome.Changed)]
    [InlineData("inaccessible", IconOutcome.Unknown)]
    [InlineData("notify-failed", IconOutcome.RequestFailed)]
    public async Task RefusalsDoNotShowOrRefresh(string scenario, IconOutcome expected)
    {
        var shell = new Shell
        {
            Managed = scenario == "managed", Hidden = scenario == "hidden",
            FailRequest = scenario == "notify-failed", FailInspect = scenario == "inaccessible"
        };
        if (scenario == "no-shell") shell.Session = null;
        var result = await new IconRepair(shell).RunAsync(IconIntent.RefreshOne,
            () => scenario == "cancel-picker" ? null : Selected,
            _ =>
            {
                if (scenario == "session") shell.Session = new("other", 2, 17);
                if (scenario == "policy") shell.Managed = true;
                if (scenario == "replaced") shell.Observation = new(new(Selected, "v2", Target, Image));
                return scenario != "cancel-review";
            });
        Assert.Equal(expected, result);
        Assert.Null(shell.Requested);
        Assert.Equal(0, shell.Shows);
    }

    [Theory]
    [InlineData(IconOutcome.MissingFile)]
    [InlineData(IconOutcome.MissingTarget)]
    [InlineData(IconOutcome.MissingIcon)]
    [InlineData(IconOutcome.Unknown)]
    [InlineData(IconOutcome.Unsupported)]
    public async Task UnverifiedShortcutDoesNotAskToRepair(IconOutcome reason)
    {
        var shell = new Shell { Observation = new(null, reason) };
        bool asked = false;
        var result = await new IconRepair(shell).RunAsync(IconIntent.RefreshOne, () => Selected, _ => asked = true);
        Assert.Equal(reason, result);
        Assert.False(asked);
        Assert.Null(shell.Requested);
    }

    [Theory]
    [InlineData(false, true, ChangeKind.Change, IconOutcome.AlreadyVisible, 0)]
    [InlineData(true, false, ChangeKind.Change, IconOutcome.Cancelled, 0)]
    [InlineData(true, true, ChangeKind.Change, IconOutcome.Shown, 1)]
    [InlineData(true, true, ChangeKind.Skip, IconOutcome.AlreadyVisible, 1)]
    [InlineData(true, true, ChangeKind.Refused, IconOutcome.VisibilityNotConfirmed, 1)]
    public async Task VisibilityNeverRefreshesACache(bool hidden, bool consent, ChangeKind show, IconOutcome expected, int count)
    {
        var shell = new Shell { Hidden = hidden, ShowResult = show };
        var result = await new IconRepair(shell).RunAsync(IconIntent.ShowHidden,
            () => throw new InvalidOperationException(), p => p.Intent == IconIntent.ShowHidden && consent);
        Assert.Equal(expected, result);
        Assert.Equal(count, shell.Shows);
        Assert.Equal(0, shell.Inspections);
        Assert.Null(shell.Requested);
    }

    [Theory]
    [InlineData(@"\\server\share\item.txt")]
    [InlineData(@"\\?\C:\temp\icon.lnk")]
    [InlineData(@"C:icon.lnk")]
    [InlineData(@"C:\Data\..\x.lnk")]
    [InlineData(@"C:\Temp\icon.lnk:stream")]
    [InlineData(@"C:\Docs\NUL.txt")]
    [InlineData(@"C:\Docs\LPT1")]
    [InlineData(@"C:\Temp\icon. ")]
    [InlineData("C:\\Temp\\fake\u202Etxt.exe")]
    [InlineData("https://example.invalid/sample")]
    public async Task UnsupportedPathsAreRejectedBeforeInspection(string path)
    {
        var shell = new Shell();
        var result = await new IconRepair(shell).RunAsync(IconIntent.RefreshOne, () => path, _ => true);
        Assert.Equal(IconOutcome.Unsupported, result);
        Assert.Equal(0, shell.Inspections);
        Assert.Null(shell.Requested);
    }

    [Fact]
    public void LongAndNonLocalPathsAreNotSilentlyTruncated()
    {
        Assert.True(LocalIconFile.IsPlainPath(@"C:\Документы\Семья & Фото.jpg"));
        Assert.False(LocalIconFile.IsPlainPath(@"C:\" + new string('a', 257)));
    }

    [Theory]
    [InlineData(UiLanguage.Russian)]
    [InlineData(UiLanguage.English)]
    public void ConsentAndOutcomesAreLocalAndDoNotClaimTheIconIsFixed(UiLanguage language)
    {
        var old = Loc.Language;
        Loc.SetLanguage(language);
        try
        {
            var preview = MainForm.IconPreviewText(new(IconIntent.RefreshOne, Selected, Target, Image));
            Assert.Contains(Selected, preview); Assert.Contains(Target, preview); Assert.Contains(Image, preview);
            bool en = language == UiLanguage.English;
            Assert.Contains(en ? "will not delete" : "не удалит", preview);
            Assert.Contains(en ? "restarting File Explorer" : "перезапустить Проводник", MainForm.IconHelpText());
            Assert.Contains(en ? "requested" : "запрос", MainForm.IconOutcomeText(IconOutcome.RefreshRequested));
            Assert.DoesNotContain(Selected, MainForm.IconPreviewText(new(IconIntent.ShowHidden)));
            var messages = Enum.GetValues<IconOutcome>().Select(MainForm.IconOutcomeText).ToList();
            Assert.Equal(messages.Count, messages.Distinct().Count());
            if (en) Assert.All(messages.Append(preview).Append(MainForm.IconHelpText()), text =>
                Assert.DoesNotMatch("[А-Яа-яЁё]", text));
        }
        finally { Loc.SetLanguage(old); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void StandardLocalLinkIsReadWithoutResolvingOrLaunching(bool wide, bool custom)
    {
        var bytes = Fixture(wide, custom);
        var item = LocalShortcut.TryRead(bytes);
        Assert.NotNull(item);
        Assert.Equal(wide ? @"C:\Папка\Фото.jpg" : Target, item.Target);
        Assert.Equal(custom ? Image : null, item.Icon);
    }

    [Fact]
    public void UntrustedOrTruncatedLinkDataNeverTriggersAFallback()
    {
        var bytes = Fixture(true, true);
        for (int i = 0; i < bytes.Length; i++)
            Assert.Null(LocalShortcut.TryRead(bytes.AsSpan(0, i)));
        var network = Fixture(false, false); network[76 + 8] = 3;
        Assert.Null(LocalShortcut.TryRead(network));
        var advertised = Fixture(false, false); advertised[21] |= 0x10;
        Assert.Null(LocalShortcut.TryRead(advertised));
        var malformed = Fixture(true, false);
        BitConverter.GetBytes(uint.MaxValue).CopyTo(malformed, 76 + 28);
        Assert.Null(LocalShortcut.TryRead(malformed));
        Assert.Null(LocalShortcut.TryRead(new byte[262145]));
    }

    // In-memory, synthetic LinkInfo fragments; never saved or handed to Windows.
    private static byte[] Fixture(bool wide, bool custom)
    {
        int header = wide ? 36 : 28, name = header + 17;
        byte[] local = Encoding.ASCII.GetBytes(Target + "\0");
        byte[] unicode = wide ? Encoding.Unicode.GetBytes("C:\\Папка\\Фото.jpg\0\0") : [];
        int unicodePos = name + local.Length + 1;
        int infoSize = unicodePos + unicode.Length;
        using var contents = new MemoryStream();
        using var w = new BinaryWriter(contents);
        w.Write(76);
        w.Write(new Guid("00021401-0000-0000-C000-000000000046").ToByteArray());
        w.Write(2 | (wide ? 0x80 : 0) | (custom ? 0x40 : 0));
        w.Write(new byte[52]);
        w.Write(infoSize); w.Write(header); w.Write(1); w.Write(header);
        w.Write(name); w.Write(0); w.Write(name + local.Length);
        if (wide) { w.Write(unicodePos); w.Write(infoSize - 2); }
        w.Write(17); w.Write(3); w.Write(0); w.Write(16); w.Write((byte)0);
        w.Write(local); w.Write((byte)0); w.Write(unicode);
        if (custom) { w.Write((ushort)Image.Length); w.Write(Encoding.Unicode.GetBytes(Image)); }
        w.Flush();
        return contents.ToArray();
    }
}
