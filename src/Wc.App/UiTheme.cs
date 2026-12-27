using System.Drawing.Drawing2D;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Wc.App;

/// <summary>
/// Shared palette, typography, and drawing helpers for the WinForms interface.
/// </summary>
public static class UiTheme
{
    private static readonly Dictionary<int, ThemeColor> ThemeColors = new();

    internal static bool IsDark { get; private set; }

    private sealed class ThemeColor
    {
        private readonly int _light;
        private readonly int _dark;

        public ThemeColor(int light, int dark)
        {
            _light = light;
            _dark = dark;
            ThemeColors.Add(light, this);
            ThemeColors.Add(dark, this);
        }

        public Color Value => WithAlpha(255);
        public Color WithAlpha(int alpha) => Color.FromArgb((alpha << 24) | (IsDark ? _dark : _light));
    }

    internal static Color CurrentColor(Color color) =>
        !color.IsEmpty && color.A != 0 && ThemeColors.TryGetValue(color.ToArgb() & 0xffffff, out var token)
            ? token.WithAlpha(color.A) : color;

    internal static void Apply(Form form, bool dark)
    {
        if (IsDark == dark) return;
        IsDark = dark;
        ApplyControlColors(form);
        UpdateTitleBar(form);
    }

    private static void ApplyControlColors(Control control)
    {
        var back = CurrentColor(control.BackColor);
        var fore = CurrentColor(control.ForeColor);
        if (back != control.BackColor) control.BackColor = back;
        if (fore != control.ForeColor) control.ForeColor = fore;
        if (control is Button button && ButtonStates.TryGetValue(button, out var state))
        {
            SyncButtonAppearance(button, state.OnlyWhenInactive, CurrentColor(state.Normal), CurrentColor(state.Hover));
            if (state.IsAccent) button.ForeColor = AccentText;
        }
        // Changing the palette must also update handles created before the switch.
        if (Scrollbars.TryGetValue(control, out _)) RefreshScrollbars(control);
        foreach (Control child in control.Controls) ApplyControlColors(child);
        control.Invalidate();
    }

    // ---- Obsidian Telemetry (Dark) / Daylight Precision (Light) palette ----
    // Every ThemeColor light/dark pair MUST be distinct (ThemeColors dictionary keys).
    private static readonly ThemeColor BgColor = new(0xF4F6FA, 0x0B0D12);
    public static Color Bg => BgColor.Value;
    private static readonly ThemeColor PanelColor = new(0xFFFFFF, 0x12161F);
    public static Color Panel => PanelColor.Value;
    private static readonly ThemeColor SurfaceColor = new(0xF7F9FC, 0x0F131B);
    public static Color Surface => SurfaceColor.Value;
    private static readonly ThemeColor SurfaceHoverColor = new(0xECEFF5, 0x1A202E);
    public static Color SurfaceHover => SurfaceHoverColor.Value;
    private static readonly ThemeColor AlternateRowColor = new(0xF3F6FA, 0x10141D);
    public static Color AlternateRow => AlternateRowColor.Value;
    private static readonly ThemeColor ButtonColor = new(0xE8EDF4, 0x181E2B);
    public static Color Button => ButtonColor.Value;
    private static readonly ThemeColor ButtonHoverColor = new(0xDCE4EF, 0x232B3D);
    public static Color ButtonHover => ButtonHoverColor.Value;
    private static readonly ThemeColor ActiveSectionColor = new(0xE0F2FE, 0x132638);
    public static Color ActiveSection => ActiveSectionColor.Value;
    private static readonly ThemeColor AccentColor = new(0x0369A1, 0x38BDF8);
    public static Color Accent => AccentColor.Value;
    private static readonly ThemeColor AccentHoverColor = new(0x0284C7, 0x60CFFF);
    public static Color AccentHover => AccentHoverColor.Value;
    public static Color AccentText => IsDark ? PastelText : InkText;
    private static readonly ThemeColor TextColor = new(0x0F172A, 0xF1F5F9);
    public static Color Text => TextColor.Value;
    private static readonly ThemeColor MutedColor = new(0x475569, 0x94A3B8);
    public static Color Muted => MutedColor.Value;
    private static readonly ThemeColor SuccessColor = new(0x047857, 0x34D399);
    public static Color Success => SuccessColor.Value;
    private static readonly ThemeColor WarningColor = new(0xB45309, 0xF59E0B);
    public static Color Warning => WarningColor.Value;
    private static readonly ThemeColor DangerColor = new(0xBE123C, 0xFB7185);
    public static Color Danger => DangerColor.Value;
    private static readonly ThemeColor BorderColor = new(0x64748B, 0x6B7A90);
    public static Color Border => BorderColor.Value;
    private static readonly ThemeColor SubtleBorderColor = new(0xDCE3EC, 0x252C3B);
    public static Color SubtleBorder => SubtleBorderColor.Value;
    private static readonly ThemeColor SidebarColor = new(0xEDF0F6, 0x0F1219);
    public static Color Sidebar => SidebarColor.Value;
    private static readonly ThemeColor InkColor = new(0x111827, 0x161B26);
    public static Color Ink => InkColor.Value;
    public static readonly Color InkHover = Color.FromArgb(30, 41, 59);
    public static readonly Color InkMuted = Color.FromArgb(203, 213, 225);
    public static readonly Color InkTrack = Color.FromArgb(44, 55, 74);
    public static readonly Color Fold = Color.FromArgb(38, 49, 66);
    // Semantic soft pills (kept under legacy names for broad caller/test compatibility)
    public static readonly Color Lavender = Color.FromArgb(125, 211, 252);   // soft cyan pill (#7DD3FC)
    public static readonly Color LavenderHover = Color.FromArgb(186, 230, 253);
    public static readonly Color Mint = Color.FromArgb(167, 243, 208);       // soft emerald (#A7F3D0)
    public static readonly Color Peach = Color.FromArgb(253, 230, 138);      // soft amber (#FDE68A)
    public static readonly Color Rose = Color.FromArgb(254, 205, 211);       // soft rose (#FECDD3)
    public static readonly Color Butter = Color.FromArgb(253, 224, 71);      // amber tint (#FDE047)
    private static readonly ThemeColor DisabledTextColor = new(0x7A889A, 0x5B6678);
    public static Color DisabledText => DisabledTextColor.Value;
    public static readonly Color PastelText = Color.FromArgb(11, 18, 32);
    public static readonly Color InkText = Color.FromArgb(248, 250, 252);
    public static readonly Color CheckMark = Color.FromArgb(6, 19, 30);

    // ---- unified radii (logical 96-DPI pixels) ----
    public const int RadiusChip = 8;
    public const int RadiusControl = 10;
    public const int RadiusCard = 14;
    public const int RadiusHero = 16;
    public const int RadiusWidget = 18;

    /// <summary>Subtle 1px edge-lit highlight border for elevated dark/light cards.</summary>
    public static Color EdgeHighlight => IsDark ? Color.FromArgb(24, 255, 255, 255) : Color.FromArgb(20, 15, 23, 42);

    // ---- cached fonts (never recreate per OnPaint) ----
    private static readonly string UiTextFamily = ResolveFont("Segoe UI Variable Text", "Segoe UI");
    private static readonly string UiDisplayFamily = ResolveFont("Segoe UI Variable Display", UiTextFamily);
    private static readonly string UiMonoFamily = ResolveFont("Cascadia Mono", "Consolas");

    private static string ResolveFont(string preferred, string fallback)
    {
        try
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || preferred == "Cascadia Mono")
            {
                using var families = new System.Drawing.Text.InstalledFontCollection();
                foreach (var f in families.Families)
                    if (string.Equals(f.Name, preferred, StringComparison.OrdinalIgnoreCase))
                        return preferred;
            }
        }
        catch { /* fallback below */ }
        return fallback;
    }

    public static Font Body { get; } = new(UiTextFamily, 9.5f);
    public static Font BodyBold { get; } = new(UiTextFamily, 9.5f, FontStyle.Bold);
    public static Font ButtonFont { get; } = new(UiTextFamily, 9.25f);
    public static Font ButtonAccentFont { get; } = new(UiTextFamily, 9.25f, FontStyle.Bold);
    public static Font Heading { get; } = new(UiDisplayFamily, 20f, FontStyle.Bold);
    public static Font Brand { get; } = new(UiDisplayFamily, 15.5f, FontStyle.Bold);
    public static Font SectionHeading { get; } = new(UiDisplayFamily, 10.5f, FontStyle.Bold);
    public static Font Title { get; } = new(UiDisplayFamily, 13f, FontStyle.Bold);
    public static Font Small { get; } = new(UiTextFamily, 8.25f);
    public static Font Badge { get; } = new(UiTextFamily, 7.5f, FontStyle.Bold);
    public static Font Mono { get; } = new(UiMonoFamily, 8.75f);
    public static Font MonoBold { get; } = new(UiMonoFamily, 9f, FontStyle.Bold);
    public static Font CardValue { get; } = new(UiDisplayFamily, 14.5f, FontStyle.Bold);
    public static Font Display { get; } = new(UiDisplayFamily, 26f, FontStyle.Bold);
    public static Font GaugeValue { get; } = new(UiDisplayFamily, 22f, FontStyle.Bold);

    // ---- control helpers ----

    public static Label StyleHeading(Label l)
    {
        l.ForeColor = Text;
        l.Font = Heading;
        return l;
    }

    public static Label StyleTitle(Label l)
    {
        l.ForeColor = Text;
        l.Font = Title;
        return l;
    }

    public static Label StyleMuted(Label l, int w, int h)
    {
        l.ForeColor = Muted;
        l.Font = Body;
        if (w > 0 || h > 0) l.Size = new Size(w, h);
        return l;
    }

    public static Label StyleStatus(Label l)
    {
        l.ForeColor = Muted;
        l.Font = Small;
        return l;
    }

    public static Button StyleAction(Button b, bool accent)
    {
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderSize = 1;
        b.BackColor = accent ? Accent : Button;
        b.ForeColor = accent ? AccentText : Text;
        b.Font = accent ? ButtonAccentFont : ButtonFont;
        b.Cursor = Cursors.Hand;
        b.UseVisualStyleBackColor = false;
        if (b is WcActionButton pill)
        {
            pill.Accent = accent;
            return b;
        }
        SyncButtonAppearance(b, accent, accent ? Accent : Button, accent ? AccentHover : ButtonHover);
        return b;
    }

    public static Button StyleSide(Button b, bool active)
    {
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderSize = 1;
        b.BackColor = active ? ActiveSection : Panel;
        b.ForeColor = active ? Accent : Text;
        b.Font = active ? BodyBold : Body;
        b.TextAlign = ContentAlignment.MiddleLeft;
        b.Padding = new Padding(10, 0, 8, 0);
        b.Cursor = Cursors.Hand;
        b.UseVisualStyleBackColor = false;
        SyncButtonAppearance(b, onlyWhenInactive: true,
            active ? ActiveSection : Panel,
            ButtonHover);
        return b;
    }

    public static CheckedListBox StyleList(CheckedListBox l)
    {
        l.BackColor = Surface;
        l.ForeColor = Text;
        l.Font = Body;
        l.CheckOnClick = true;
        l.IntegralHeight = false;
        l.BorderStyle = BorderStyle.FixedSingle;
        ApplyDarkScrollbars(l);
        return l;
    }

    public static ListBox StylePlainList(ListBox l)
    {
        l.BackColor = Surface;
        l.ForeColor = Text;
        l.BorderStyle = BorderStyle.FixedSingle;
        l.IntegralHeight = false;
        l.Font = Mono;
        ApplyDarkScrollbars(l);
        return l;
    }

    public static TextBox StyleLog(TextBox t)
    {
        t.Multiline = true;
        t.ReadOnly = true;
        t.ScrollBars = ScrollBars.Vertical;
        t.BackColor = Surface;
        t.ForeColor = Text;
        t.BorderStyle = BorderStyle.FixedSingle;
        t.Font = Mono;
        ApplyDarkScrollbars(t);
        return t;
    }

    public static CheckBox StyleCheck(CheckBox c)
    {
        c.ForeColor = Muted;
        c.Font = Body;
        return c;
    }

    internal static void StyleListViewHeader(ListView list)
    {
        list.OwnerDraw = true;
        list.DrawColumnHeader += (_, e) =>
        {
            using var fill = new SolidBrush(Panel);
            e.Graphics.FillRectangle(fill, e.Bounds);
            using var line = new Pen(SubtleBorder);
            e.Graphics.DrawLine(line, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
            TextRenderer.DrawText(e.Graphics, e.Header?.Text ?? string.Empty, BodyBold,
                Rectangle.Inflate(e.Bounds, -6, 0), Text,
                TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        };
        list.DrawItem += (_, e) => e.DrawDefault = true;
        list.DrawSubItem += (_, e) => e.DrawDefault = true;
    }

    // ---- single-subscription hover/focus tracking ----

    private sealed class ButtonHoverState
    {
        public Color Normal;
        public Color Hover;
        public bool OnlyWhenInactive;
        public bool IsAccent;
    }

    private static readonly ConditionalWeakTable<Button, ButtonHoverState> ButtonStates = new();

    private static void SyncButtonAppearance(Button b, bool onlyWhenInactive, Color normal, Color hover)
    {
        b.FlatAppearance.MouseOverBackColor = hover;
        b.FlatAppearance.MouseDownBackColor = normal;
        b.FlatAppearance.BorderColor = b.Focused ? Accent : (normal == Accent ? Accent : SubtleBorder);

        if (ButtonStates.TryGetValue(b, out var existing))
        {
            existing.Normal = normal;
            existing.Hover = hover;
            existing.OnlyWhenInactive = onlyWhenInactive;
            existing.IsAccent = normal == Accent;
            return;
        }

        var state = new ButtonHoverState
        {
            Normal = normal,
            Hover = hover,
            OnlyWhenInactive = onlyWhenInactive,
            IsAccent = normal == Accent,
        };
        ButtonStates.Add(b, state);

        b.MouseEnter += (_, _) =>
        {
            if (state.OnlyWhenInactive && b.Tag is true) return;
            b.BackColor = state.Hover;
            b.FlatAppearance.BorderColor = b.Focused ? Accent : (state.IsAccent ? state.Hover : Border);
        };
        b.MouseLeave += (_, _) =>
        {
            if (state.OnlyWhenInactive && b.Tag is true) return;
            b.BackColor = state.Normal;
            b.FlatAppearance.BorderColor = b.Focused ? Accent : (state.IsAccent ? state.Normal : SubtleBorder);
        };
        b.GotFocus += (_, _) => b.FlatAppearance.BorderColor = Accent;
        b.LostFocus += (_, _) => b.FlatAppearance.BorderColor = state.IsAccent ? state.Normal : SubtleBorder;
    }

    // ---- graphics helpers ----

    public static GraphicsPath RoundedRectPath(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        var w = Math.Max(1, r.Width);
        var h = Math.Max(1, r.Height);
        var d = Math.Min(Math.Min(w, h), Math.Max(2, radius * 2));
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static void FillRoundedRect(Graphics g, Rectangle r, int radius, Color fill, Color? border = null, float borderWidth = 1f)
    {
        var drawBounds = new Rectangle(r.X, r.Y, Math.Max(1, r.Width - 1), Math.Max(1, r.Height - 1));
        using var path = RoundedRectPath(drawBounds, radius);
        using (var br = new SolidBrush(fill))
            g.FillPath(br, path);
        if (border is { } bc)
        {
            using var pen = new Pen(bc, borderWidth);
            g.DrawPath(pen, path);
        }
    }

    // ---- dark Win32 chrome & scrollbars (Win10 1903+ / Win11) ----

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;
    private const int WmSetIcon = 0x0080;
    private const int IconSmall = 0;
    private const int IconBig = 1;
    private const int GclpHicon = -14;
    private const int GclpHiconSm = -34;

    private static readonly Lazy<Icon> LazyBigIcon = new(() => LoadAppIcon(SystemInformation.IconSize));
    private static readonly Lazy<Icon> LazySmallIcon = new(() => LoadAppIcon(SystemInformation.SmallIconSize));

    internal static Icon AppBigIcon => LazyBigIcon.Value;
    internal static Icon AppSmallIcon => LazySmallIcon.Value;

    private static Icon LoadAppIcon(Size targetSize)
    {
        try
        {
            using var stream = typeof(UiTheme).Assembly.GetManifestResourceStream("assets.OptiBox.ico");
            if (stream is not null)
                return new Icon(stream, targetSize);
        }
        catch { /* fallback below */ }
        try
        {
            return Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
        }
        catch
        {
            return SystemIcons.Application;
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? pszSubAppName, string? pszSubIdList);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageW(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "SetClassLongPtrW")]
    private static extern IntPtr SetClassLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetClassLongW")]
    private static extern uint SetClassLong32(IntPtr hWnd, int nIndex, uint dwNewLong);

    private static void SetClassIcon(IntPtr hwnd, int index, IntPtr handle)
    {
        if (IntPtr.Size == 8) SetClassLongPtr64(hwnd, index, handle);
        else SetClassLong32(hwnd, index, (uint)handle.ToInt32());
    }

    private static readonly ConditionalWeakTable<Form, object> WindowIcons = new();

    public static void ApplyWindowIcon(Form f)
    {
        if (f.IsDisposed || f.Disposing) return;
        f.Icon = AppBigIcon;
        if (WindowIcons.TryGetValue(f, out _)) return;
        WindowIcons.Add(f, new object());
        void ApplyHandles()
        {
            if (f.IsDisposed || f.Disposing || !f.IsHandleCreated) return;
            try
            {
                var big = AppBigIcon.Handle;
                var small = AppSmallIcon.Handle;
                SetClassIcon(f.Handle, GclpHicon, big);
                SetClassIcon(f.Handle, GclpHiconSm, small);
                SendMessageW(f.Handle, WmSetIcon, (IntPtr)IconBig, big);
                SendMessageW(f.Handle, WmSetIcon, (IntPtr)IconSmall, small);
            }
            catch { /* non-fatal on headless/custom hosts */ }
        }
        if (f.IsHandleCreated) ApplyHandles();
        f.HandleCreated += (_, _) => ApplyHandles();
    }

    private static readonly ConditionalWeakTable<Form, object> TitleBars = new();

    public static void ApplyTitleBar(Form f)
    {
        ApplyWindowIcon(f);
        if (f.IsHandleCreated) UpdateTitleBar(f);
        if (TitleBars.TryGetValue(f, out _)) return;
        TitleBars.Add(f, new object());
        f.HandleCreated += (_, _) => UpdateTitleBar(f);
    }

    private static void UpdateTitleBar(Form f)
    {
        if (!f.IsHandleCreated) return;
        try
        {
            var dark = IsDark ? 1 : 0;
            var caption = ColorTranslator.ToWin32(Sidebar);
            var text = ColorTranslator.ToWin32(Text);
            DwmSetWindowAttribute(f.Handle, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
            DwmSetWindowAttribute(f.Handle, DwmwaCaptionColor, ref caption, sizeof(int));
            DwmSetWindowAttribute(f.Handle, DwmwaTextColor, ref text, sizeof(int));
            WindowBackdrop.ApplyRoundedCorners(f);
            if (f.FormBorderStyle != FormBorderStyle.None)
                WindowBackdrop.ApplyMica(f, enable: true);
        }
        catch { /* older Windows */ }
    }

    // Lists can be styled twice. Register once and never create a handle just for styling.
    private static readonly ConditionalWeakTable<Control, object> Scrollbars = new();

    internal static string? ScrollbarTheme(bool dark, bool highContrast) =>
        highContrast ? null : dark ? "DarkMode_Explorer" : "Explorer";

    public static void ApplyDarkScrollbars(Control c)
    {
        if (Scrollbars.TryGetValue(c, out _)) return;
        Scrollbars.Add(c, new object());
        c.HandleCreated += static (sender, _) => RefreshScrollbars((Control)sender!);
        RefreshScrollbars(c);
    }

    private static void RefreshScrollbars(Control c)
    {
        if (!c.IsHandleCreated || c.IsDisposed || c.Disposing) return;
        try { SetWindowTheme(c.Handle, ScrollbarTheme(IsDark, SystemInformation.HighContrast), null); }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }
}
