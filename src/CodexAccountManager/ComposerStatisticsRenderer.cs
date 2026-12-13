using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;

namespace CodexAccountManager;

internal static class ComposerStatisticsRenderer
{
    internal static Bitmap? Render(ComposerStatistics stats, Size available, bool dark) =>
        Render(stats, available, dark, out _);

    internal static Bitmap? Render(ComposerStatistics stats, Size available, bool dark, out Rectangle speedArea)
    {
        speedArea = Rectangle.Empty;
        if (available.Height < 16 || available.Width <= 0) return null;
        float em = Math.Clamp(available.Height * 0.405f, 10, 42);
        using var normal = new Font("Segoe UI", em, FontStyle.Regular, GraphicsUnit.Pixel);
        using var bold = new Font("Segoe UI", em, FontStyle.Bold, GraphicsUnit.Pixel);
        using var chinese = new Font("Microsoft YaHei UI", em * .91f, FontStyle.Regular, GraphicsUnit.Pixel);
        using var muted = new SolidBrush(dark ? Color.FromArgb(176, 184, 199) : Color.FromArgb(108, 119, 139));
        using var main = new SolidBrush(dark ? Color.FromArgb(236, 239, 246) : Color.FromArgb(33, 43, 62));
        using var dot = new SolidBrush(dark ? Color.FromArgb(98, 105, 123) : Color.FromArgb(187, 196, 211));
        using var type = new StringFormat(StringFormat.GenericTypographic)
        {
            FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces,
            LineAlignment = StringAlignment.Center
        };
        using var canvas = new Bitmap(1, 1);
        using var measure = Graphics.FromImage(canvas);
        measure.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        var parts = new List<(string Text, Font Face, Brush Ink, float X)>();
        float x = 0;
        float ringX = -1;
        var dots = new List<float>();
        void Label(string text, Font font, Brush brush)
        {
            parts.Add((text, font, brush, x));
            x += measure.MeasureString(text, font, PointF.Empty, type).Width;
        }
        void Separator()
        {
            x += em * .84f;
            dots.Add(x);
            x += em * .84f;
        }
        static string Number(double value, string format) => value.ToString(format, CultureInfo.InvariantCulture);
        for (int mode = 0; mode <= 4; mode++)
        {
            x = em * .12f;
            parts.Clear();
            dots.Clear();
            ringX = -1;
            if (stats.FiveHourPercent is double remaining && mode < 3)
            {
                Label("5h ", normal, muted);
                Label(Number(remaining, "0") + "%", bold, main);
                Separator();
            }
            var start = x;
            Label(stats.TokensPerSecond is double speed ? Number(speed, "0.0") : "—", bold, main);
            Label(mode < 4 ? " tok/s" : " t/s", normal, muted);
            speedArea = Rectangle.FromLTRB((int)Math.Floor(start), available.Height / 8,
                (int)Math.Ceiling(x), available.Height - available.Height / 8);
            if (mode == 0 && stats.CachePercent is double cached)
            {
                Separator();
                Label("缓存", chinese, muted);
                x += em * .29f;
                Label(Number(cached, "0.0") + "%", bold, main);
            }
            if (mode < 2 && stats.ContextPercent is double percent)
            {
                Separator();
                ringX = x;
                x += em * 1.31f;
                Label(Number(percent, "0") + "%", bold, main);
            }
            x += em * .12f;
            if (Math.Ceiling(x) <= available.Width) break;
        }
        if (Math.Ceiling(x) > available.Width) return null;
        var image = new Bitmap((int)Math.Ceiling(x), available.Height, PixelFormat.Format32bppPArgb);
        using var graphics = Graphics.FromImage(image);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        var center = available.Height / 2f;
        foreach (var part in parts)
            graphics.DrawString(part.Text, part.Face, part.Ink, new PointF(part.X, center), type);
        var radius = Math.Max(1, em * .067f);
        foreach (var pos in dots)
            graphics.FillEllipse(dot, pos - radius, center - radius, 2 * radius, 2 * radius);
        if (ringX >= 0 && stats.ContextPercent is { } p)
        {
            var width = em * .17f;
            var d = em - width;
            using var track = new Pen(dark ? Color.FromArgb(91, 96, 112) : Color.FromArgb(199, 205, 214), width);
            using var arc = new Pen(dark ? Color.FromArgb(176, 143, 255) : Color.FromArgb(120, 62, 244), width);
            var circle = new RectangleF(ringX + width * .5f, center - d / 2, d, d);
            graphics.DrawEllipse(track, circle);
            if (p > 0) graphics.DrawArc(arc, circle, -90f, (float)Math.Clamp(p * 3.6, 0, 360));
        }
        return image;
    }
}
