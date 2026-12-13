using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;

namespace CodexAccountManager;

internal static class ComposerSpeedChart
{
    internal const int Width = 358;
    internal const int Height = 226;

    internal static Bitmap Render(ComposerSpeedSample[] data, DateTimeOffset now, float scale, bool dark)
    {
        var image = new Bitmap((int)Math.Ceiling(Width * scale), (int)Math.Ceiling(Height * scale),
            PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(image);
        g.ScaleTransform(scale, scale);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        var ink = dark ? Color.FromArgb(239, 240, 248) : Color.FromArgb(32, 41, 61);
        var muted = dark ? Color.FromArgb(172, 176, 196) : Color.FromArgb(102, 113, 136);
        var violet = dark ? Color.FromArgb(183, 155, 255) : Color.FromArgb(110, 67, 222);
        var bg = dark ? Color.FromArgb(36, 36, 44) : Color.White;
        using var outline = new GraphicsPath();
        outline.AddRoundedRectangle(new Rectangle(5, 4, Width - 10, Height - 12), new Size(14, 14));
        for (int i = 1; i <= 4; i++)
        {
            using var shade = new Pen(Color.FromArgb(12, 36, 19, 67), 2 * i);
            g.DrawPath(shade, outline);
        }
        using var surface = new SolidBrush(bg);
        using var border = new Pen(Color.FromArgb(50, muted), .85f);
        g.FillPath(surface, outline);
        g.DrawPath(border, outline);
        using var caption = new Font("Microsoft YaHei UI", 11, FontStyle.Regular, GraphicsUnit.Pixel);
        using var title = new Font("Microsoft YaHei UI", 13, FontStyle.Bold, GraphicsUnit.Pixel);
        using var number = new Font("Segoe UI", 21, FontStyle.Bold, GraphicsUnit.Pixel);
        using var format = new StringFormat(StringFormat.GenericTypographic)
            { LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
        void Label(string value, float x, float y, Font font, Color color, bool alignRight = false)
        {
            using var brush = new SolidBrush(color);
            format.Alignment = alignRight ? StringAlignment.Far : StringAlignment.Near;
            g.DrawString(value, font, brush, new PointF(x, y), format);
        }
        Label("tok/s", 23, 25, title, ink);
        Label("含首字等待", 68, 26, caption, muted);
        Label($"近 15 分钟  ·  {data.Length} 次响应", Width - 23, 25, caption, muted, true);
        g.DrawLine(border, 23, 43, Width - 23, 43);
        if (data.Length == 0)
        {
            Label("还没有可计时的响应", 23, 92, title, ink);
            Label("当前对话有新的速度记录后，曲线会自动更新。", 23, 119, caption, muted);
        }
        else
        {
            var peak = data.Max(s => s.Speed);
            void Metric(string name, double value, int x, Color c)
            {
                Label(name, x, 61, caption, muted);
                Label(value.ToString("0.0", CultureInfo.InvariantCulture), x, 82, number, c);
            }
            Metric("最近一次", data[^1].Speed, 23, violet);
            Metric("平均", ComposerSpeedSample.Average(data), 137, ink);
            Metric("峰值", peak, 250, ink);

            const float left = 26, right = Width - 26, top = 109, bottom = 167;
            using var grid = new Pen(Color.FromArgb(52, muted), .8f) { DashPattern = [3, 4] };
            for (var i = 0; i <= 2; i++)
            {
                var y = top + i * (bottom - top) / 2;
                g.DrawLine(grid, left, y, right, y);
            }
            using var line = new Pen(violet, 1.7f)
                { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
            using var fill = new LinearGradientBrush(new PointF(0, top), new PointF(0, bottom),
                Color.FromArgb(55, violet), Color.FromArgb(4, violet));
            using var dot = new SolidBrush(violet);
            using var halo = new SolidBrush(Color.FromArgb(45, violet));
            PointF? last = null;
            DateTimeOffset? previousAt = null;
            foreach (var sample in data)
            {
                var fraction = Math.Clamp((now - sample.At) / ComposerSpeedSample.Period, 0d, 1d);
                var point = new PointF(right - (float)fraction * (right - left),
                    bottom - (float)(sample.Speed / peak) * (bottom - top));
                if (last is { } p && sample.At - previousAt <= TimeSpan.FromMinutes(2))
                {
                    g.FillPolygon(fill, new PointF[] { p, point, new(point.X, bottom), new(p.X, bottom) });
                    g.DrawLine(line, p, point);
                }
                g.FillEllipse(dot, point.X - 1.9f, point.Y - 1.9f, 3.8f, 3.8f);
                last = point;
                previousAt = sample.At;
            }
            if (last is { } latest)
            {
                g.FillEllipse(halo, latest.X - 5, latest.Y - 5, 10, 10);
                g.FillEllipse(dot, latest.X - 3, latest.Y - 3, 6, 6);
            }
            Label("15 分钟前", 23, 180, caption, muted);
            Label("现在", Width - 23, 180, caption, muted, true);
        }
        Label("仅当前对话 · 按实际生成时间估算", 23, 201, caption, muted);
        Label("点击收起", Width - 23, 201, caption, violet, true);
        return image;
    }
}
