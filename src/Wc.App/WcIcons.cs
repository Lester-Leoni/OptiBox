using System.Collections.Concurrent;
using System.Drawing.Drawing2D;

namespace Wc.App;

public enum WcIconKind
{
    None,
    BrandShield,
    Dashboard,
    Maintenance,
    Privacy,
    Clean,
    DeepClean,
    Apps,
    Startup,
    Journal,
    Restore,
    Diagnostics,
    Settings,
    Disk,
    NetworkDns,
    Browser,
    WinSxS,
    RecycleBin,
    Search,
    Play,
    Refresh,
    Warning,
    Check,
    Guard,
    Sun,
    Moon,
    BrandToolbox,
}

/// <summary>
/// Crisp DPI-scaled vector glyphs drawn directly via GDI+ (normalized 24x24 viewport).
/// Replaces mismatched legacy .ico sprites and crude 3-line placeholders with one
/// cohesive, rounded 1.7px stroke iconography across sidebar, cards, and action rows.
/// </summary>
public static class WcIcons
{
    private static readonly ConcurrentDictionary<(WcIconKind Kind, int Argb, int Size), Bitmap> Cache = new();

    /// <summary>Returns a cached DPI-sized rasterized bitmap for standard WinForms Button.Image slots.</summary>
    public static Bitmap GetBitmap(WcIconKind kind, Color color, int sizePx = 16) =>
        Cache.GetOrAdd((kind, color.ToArgb(), Math.Max(12, sizePx)), static key =>
        {
            var bmp = new Bitmap(key.Size, key.Size);
            using var g = Graphics.FromImage(bmp);
            g.Clear(Color.Transparent);
            Draw(g, key.Kind, new Rectangle(0, 0, key.Size, key.Size), Color.FromArgb(key.Argb));
            return bmp;
        });

    public static void Draw(Graphics g, WcIconKind kind, Rectangle bounds, Color color, float strokeScale = 1f)
    {
        if (kind == WcIconKind.None || bounds.Width <= 2 || bounds.Height <= 2) return;

        var oldSmooth = g.SmoothingMode;
        var oldOffset = g.PixelOffsetMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        var size = Math.Min(bounds.Width, bounds.Height);
        var ox = bounds.X + (bounds.Width - size) / 2f;
        var oy = bounds.Y + (bounds.Height - size) / 2f;
        var s = size / 24f;
        var stroke = Math.Max(1.35f, 1.75f * s * strokeScale);

        PointF P(float x, float y) => new(ox + x * s, oy + y * s);
        RectangleF R(float x, float y, float w, float h) => new(ox + x * s, oy + y * s, w * s, h * s);

        using var pen = new Pen(color, stroke)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round,
        };
        using var thinPen = new Pen(color, Math.Max(1.1f, stroke * 0.78f))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round,
        };
        using var fill = new SolidBrush(color);
        using var softFill = new SolidBrush(Color.FromArgb(46, color));

        switch (kind)
        {
            case WcIconKind.BrandToolbox:
            {
                using var box = RoundedPath(R(3f, 7.5f, 18f, 12.5f), 2.2f * s);
                g.FillPath(softFill, box);
                g.DrawPath(pen, box);
                g.DrawLines(pen, [P(9f, 7.5f), P(9f, 4.8f), P(15f, 4.8f), P(15f, 7.5f)]);
                g.DrawLine(pen, P(3.5f, 12.5f), P(20.5f, 12.5f));
                g.DrawLine(pen, P(12f, 12.5f), P(12f, 15.2f));
                break;
            }
            case WcIconKind.BrandShield:
            {
                using var path = ShieldPath(ox, oy, s, 4f, 2.5f, 20f, 19f);
                g.FillPath(softFill, path);
                g.DrawPath(pen, path);
                g.DrawLines(pen, [P(8.5f, 12.2f), P(11.1f, 14.8f), P(15.8f, 9.5f)]);
                break;
            }
            case WcIconKind.Dashboard:
            {
                FillAndDrawRounded(g, softFill, pen, R(3.5f, 3.5f, 7.5f, 7.5f), 2f * s);
                DrawRounded(g, pen, R(13f, 3.5f, 7.5f, 5.5f), 2f * s);
                DrawRounded(g, pen, R(13f, 11f, 7.5f, 9.5f), 2f * s);
                DrawRounded(g, pen, R(3.5f, 13f, 7.5f, 7.5f), 2f * s);
                break;
            }
            case WcIconKind.Maintenance:
            {
                // Precision wrench + bolt accent
                g.DrawEllipse(pen, R(5f, 5f, 14f, 14f));
                g.FillEllipse(softFill, R(7.5f, 7.5f, 9f, 9f));
                g.DrawLines(pen, [P(12.8f, 7.5f), P(9.8f, 12.2f), P(12.6f, 12.2f), P(11.2f, 16.5f), P(14.5f, 11.6f), P(11.7f, 11.6f)]);
                break;
            }
            case WcIconKind.Privacy:
            case WcIconKind.Guard:
            {
                using var path = ShieldPath(ox, oy, s, 4.5f, 3f, 19.5f, 18.5f);
                g.FillPath(softFill, path);
                g.DrawPath(pen, path);
                // Eye / keyhole cue inside shield
                g.DrawEllipse(thinPen, R(9.8f, 9.5f, 4.4f, 4.4f));
                g.DrawLine(thinPen, P(12f, 13.9f), P(12f, 16.3f));
                break;
            }
            case WcIconKind.Clean:
            {
                // Spark + sweep brush bar
                g.DrawLine(pen, P(14f, 4f), P(10f, 11f));
                DrawRounded(g, pen, R(5.5f, 11f, 13f, 3.5f), 1.5f * s);
                g.DrawLines(pen, [P(6.5f, 14.5f), P(5f, 20f), P(17.5f, 20f), P(17.5f, 14.5f)]);
                g.DrawLine(thinPen, P(9.5f, 15.5f), P(9f, 19.2f));
                g.DrawLine(thinPen, P(13.5f, 15.5f), P(13.5f, 19.2f));
                break;
            }
            case WcIconKind.DeepClean:
            {
                // Layered vortex / crystal clean
                g.FillEllipse(softFill, R(4.5f, 4.5f, 15f, 15f));
                g.DrawEllipse(pen, R(4.5f, 4.5f, 15f, 15f));
                g.DrawArc(pen, R(7.5f, 7.5f, 9f, 9f), 20, 220);
                // 4-point star sparkle top-right
                g.DrawLine(thinPen, P(19f, 3.5f), P(19f, 7.5f));
                g.DrawLine(thinPen, P(17f, 5.5f), P(21f, 5.5f));
                break;
            }
            case WcIconKind.Apps:
            {
                DrawRounded(g, pen, R(4f, 4f, 6.8f, 6.8f), 1.6f * s);
                DrawRounded(g, pen, R(13.2f, 4f, 6.8f, 6.8f), 1.6f * s);
                DrawRounded(g, pen, R(4f, 13.2f, 6.8f, 6.8f), 1.6f * s);
                // 4th tile rotated / highlighted
                FillAndDrawRounded(g, softFill, pen, R(13.2f, 13.2f, 6.8f, 6.8f), 1.6f * s);
                break;
            }
            case WcIconKind.Startup:
            {
                // Power / launch circle + vertical stem
                g.DrawArc(pen, R(5f, 5.5f, 14f, 14f), -50, 280);
                g.DrawLine(pen, P(12f, 3.5f), P(12f, 11.5f));
                break;
            }
            case WcIconKind.Journal:
            {
                DrawRounded(g, pen, R(5f, 3.5f, 14f, 17f), 2f * s);
                g.DrawLine(thinPen, P(8.5f, 8.2f), P(15.5f, 8.2f));
                g.DrawLine(thinPen, P(8.5f, 12f), P(15.5f, 12f));
                g.DrawLine(thinPen, P(8.5f, 15.8f), P(13f, 15.8f));
                break;
            }
            case WcIconKind.Restore:
            {
                // Counter-clockwise history arrow + clock hands
                g.DrawArc(pen, R(4.5f, 4.5f, 15f, 15f), 205, 295);
                g.DrawLines(pen, [P(3.8f, 7.2f), P(4.8f, 11.2f), P(8.8f, 10.2f)]);
                g.DrawLines(thinPen, [P(12f, 8.2f), P(12f, 12.2f), P(14.8f, 13.8f)]);
                break;
            }
            case WcIconKind.Diagnostics:
            {
                DrawRounded(g, pen, R(3.5f, 4.5f, 17f, 15f), 2.2f * s);
                g.DrawLines(pen,
                [
                    P(5.8f, 12.5f),
                    P(8.6f, 12.5f),
                    P(10.3f, 8.2f),
                    P(12.8f, 16f),
                    P(14.8f, 11f),
                    P(16.2f, 12.5f),
                    P(18.2f, 12.5f),
                ]);
                break;
            }
            case WcIconKind.Settings:
            {
                g.DrawEllipse(pen, R(8.5f, 8.5f, 7f, 7f));
                for (var i = 0; i < 8; i++)
                {
                    var ang = i * Math.PI / 4.0;
                    var x1 = 12f + (float)Math.Cos(ang) * 6.2f;
                    var y1 = 12f + (float)Math.Sin(ang) * 6.2f;
                    var x2 = 12f + (float)Math.Cos(ang) * 8.6f;
                    var y2 = 12f + (float)Math.Sin(ang) * 8.6f;
                    g.DrawLine(pen, P(x1, y1), P(x2, y2));
                }
                break;
            }
            case WcIconKind.Disk:
            {
                DrawRounded(g, pen, R(4f, 5.5f, 16f, 13f), 2.2f * s);
                g.DrawLine(thinPen, P(4.5f, 13.5f), P(19.5f, 13.5f));
                g.FillEllipse(fill, R(15.2f, 15.3f, 2f, 2f));
                g.DrawLine(thinPen, P(7f, 16.2f), P(11f, 16.2f));
                break;
            }
            case WcIconKind.NetworkDns:
            {
                g.DrawEllipse(pen, R(4f, 4f, 16f, 16f));
                g.DrawEllipse(thinPen, R(8.5f, 4f, 7f, 16f));
                g.DrawLine(thinPen, P(4.5f, 12f), P(19.5f, 12f));
                break;
            }
            case WcIconKind.Browser:
            {
                DrawRounded(g, pen, R(3.5f, 4.5f, 17f, 15f), 2.2f * s);
                g.DrawLine(thinPen, P(3.8f, 9f), P(20.2f, 9f));
                g.FillEllipse(fill, R(5.8f, 6.2f, 1.5f, 1.5f));
                g.FillEllipse(fill, R(8.4f, 6.2f, 1.5f, 1.5f));
                break;
            }
            case WcIconKind.WinSxS:
            {
                // Compressed package layers
                DrawRounded(g, pen, R(4.5f, 4.5f, 15f, 5f), 1.4f * s);
                DrawRounded(g, pen, R(4.5f, 14.5f, 15f, 5f), 1.4f * s);
                g.DrawLine(thinPen, P(12f, 10.2f), P(12f, 13.8f));
                g.DrawLine(thinPen, P(8f, 12f), P(16f, 12f));
                break;
            }
            case WcIconKind.RecycleBin:
            {
                g.DrawLine(pen, P(5.5f, 7f), P(18.5f, 7f));
                g.DrawLine(pen, P(9.5f, 4.5f), P(14.5f, 4.5f));
                g.DrawLines(pen, [P(7f, 7f), P(8f, 19.2f), P(16f, 19.2f), P(17f, 7f)]);
                g.DrawLine(thinPen, P(10.3f, 10.5f), P(10.6f, 16f));
                g.DrawLine(thinPen, P(13.7f, 10.5f), P(13.4f, 16f));
                break;
            }
            case WcIconKind.Search:
            {
                g.DrawEllipse(pen, R(4.5f, 4.5f, 11.5f, 11.5f));
                g.DrawLine(pen, P(14.6f, 14.6f), P(19.5f, 19.5f));
                break;
            }
            case WcIconKind.Play:
            {
                g.FillPolygon(softFill, [P(7.5f, 5.5f), P(18.5f, 12f), P(7.5f, 18.5f)]);
                g.DrawPolygon(pen, [P(7.5f, 5.5f), P(18.5f, 12f), P(7.5f, 18.5f)]);
                break;
            }
            case WcIconKind.Refresh:
            {
                g.DrawArc(pen, R(4.8f, 4.8f, 14.4f, 14.4f), -30, 290);
                g.DrawLines(pen, [P(15.2f, 4.5f), P(19f, 5.5f), P(18f, 9.2f)]);
                break;
            }
            case WcIconKind.Warning:
            {
                g.DrawLines(pen, [P(12f, 4f), P(20.2f, 18.8f), P(3.8f, 18.8f), P(12f, 4f)]);
                g.DrawLine(pen, P(12f, 9.8f), P(12f, 14f));
                g.FillEllipse(fill, R(11.1f, 15.6f, 1.8f, 1.8f));
                break;
            }
            case WcIconKind.Check:
            {
                g.DrawLines(pen, [P(5.5f, 12.5f), P(10f, 17f), P(18.5f, 7.5f)]);
                break;
            }
            case WcIconKind.Sun:
            {
                g.DrawEllipse(pen, R(8f, 8f, 8f, 8f));
                for (var i = 0; i < 8; i++)
                {
                    var angle = i * MathF.PI / 4;
                    var x = MathF.Cos(angle);
                    var y = MathF.Sin(angle);
                    g.DrawLine(pen, P(12 + 7 * x, 12 + 7 * y), P(12 + 9 * x, 12 + 9 * y));
                }
                break;
            }
            case WcIconKind.Moon:
            {
                using var moon = new GraphicsPath();
                moon.AddBezier(P(19.7f, 15.1f), P(15.2f, 16.5f), P(7.5f, 10.9f), P(11.5f, 4.2f));
                moon.AddBezier(P(11.5f, 4.2f), P(0.8f, 5f), P(3.7f, 25.9f), P(17.1f, 18.3f));
                moon.AddBezier(P(17.1f, 18.3f), P(18.2f, 17.7f), P(19f, 16.6f), P(19.7f, 15.1f));
                moon.CloseFigure();
                g.FillPath(softFill, moon);
                g.DrawPath(pen, moon);
                break;
            }
        }

        g.SmoothingMode = oldSmooth;
        g.PixelOffsetMode = oldOffset;
    }

    private static GraphicsPath ShieldPath(float ox, float oy, float s, float l, float t, float r, float b)
    {
        var cx = (l + r) / 2f;
        var midY = t + (b - t) * 0.56f;
        var p = new GraphicsPath();
        p.AddLines(
        [
            new PointF(ox + cx * s, oy + t * s),
            new PointF(ox + r * s, oy + (t + 2.3f) * s),
            new PointF(ox + r * s, oy + midY * s),
            new PointF(ox + cx * s, oy + b * s),
            new PointF(ox + l * s, oy + midY * s),
            new PointF(ox + l * s, oy + (t + 2.3f) * s),
        ]);
        p.CloseFigure();
        return p;
    }

    private static void DrawRounded(Graphics g, Pen pen, RectangleF rect, float radius)
    {
        using var path = RoundedPath(rect, radius);
        g.DrawPath(pen, path);
    }

    private static void FillAndDrawRounded(Graphics g, Brush brush, Pen pen, RectangleF rect, float radius)
    {
        using var path = RoundedPath(rect, radius);
        g.FillPath(brush, path);
        g.DrawPath(pen, path);
    }

    private static GraphicsPath RoundedPath(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        var d = Math.Min(Math.Min(rect.Width, rect.Height), radius * 2f);
        if (d <= 0.5f) { path.AddRectangle(rect); return path; }
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
