using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace VirtualDesktopNumberIndicator;

/// <summary>
/// Renders a desktop number into a tray <see cref="Icon"/>: large white digits with a
/// black outline (subtitle style) so they stay readable on any taskbar color/theme.
/// Caches icons per number and manages native HICON lifetime.
/// </summary>
public sealed class IconRenderer : IDisposable
{
    private readonly Dictionary<int, Icon> _cache = new();
    private readonly List<IntPtr> _hIcons = new();

    public Icon GetIcon(int number)
    {
        if (_cache.TryGetValue(number, out var cached))
            return cached;

        var icon = Render(number);
        _cache[number] = icon;
        return icon;
    }

    private Icon Render(int number)
    {
        // Draw at the DPI-scaled small icon size so Windows doesn't rescale (which blurs).
        int size = Math.Max(SystemInformation.SmallIconSize.Width, 16);
        string text = number.ToString();

        using var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.Clear(Color.Transparent);

            // Outline thickness scales with icon size.
            float outline = Math.Max(1.5f, size / 12f);

            using var path = new GraphicsPath();
            float emSize = FitFontSize(g, text, size, outline);
            using var family = new FontFamily("Segoe UI");

            // Build the glyph path, then measure & center it to fill the icon edge-to-edge.
            path.AddString(text, family, (int)FontStyle.Bold, emSize,
                new PointF(0, 0), StringFormat.GenericTypographic);

            RectangleF bounds = path.GetBounds();
            float pad = outline;
            float scale = Math.Min(
                (size - pad * 2) / bounds.Width,
                (size - pad * 2) / bounds.Height);

            using var m = new Matrix();
            m.Translate(size / 2f, size / 2f);
            m.Scale(scale, scale);
            m.Translate(-(bounds.X + bounds.Width / 2f), -(bounds.Y + bounds.Height / 2f));
            path.Transform(m);

            using var pen = new Pen(Color.Black, outline)
            {
                LineJoin = LineJoin.Round,
                MiterLimit = 2f,
            };
            g.DrawPath(pen, path);
            g.FillPath(Brushes.White, path);
        }

        IntPtr hIcon = bmp.GetHicon();
        _hIcons.Add(hIcon);
        // Clone into a managed Icon so we own a stable copy; the HICON is destroyed on dispose.
        using var tmp = Icon.FromHandle(hIcon);
        return (Icon)tmp.Clone();
    }

    /// <summary>Finds a font em-size roughly matching the icon; final fit is done by path scaling.</summary>
    private static float FitFontSize(Graphics g, string text, int size, float outline)
    {
        // A generous starting point; the path transform below performs the exact fit.
        return text.Length >= 2 ? size * 0.7f : size * 0.9f;
    }

    public void Dispose()
    {
        foreach (var icon in _cache.Values)
            icon.Dispose();
        _cache.Clear();

        foreach (var h in _hIcons)
            DestroyIcon(h);
        _hIcons.Clear();
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);
}
