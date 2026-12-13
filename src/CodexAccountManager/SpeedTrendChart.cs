using System.Drawing.Drawing2D;
using System.Globalization;

namespace CodexAccountManager;

internal sealed class SpeedTrendChart : Control
{
    internal static readonly (string Label, TimeSpan Range)[] Ranges =
    [
        ("5 分钟", TimeSpan.FromMinutes(5)), ("15 分钟", TimeSpan.FromMinutes(15)),
        ("1h", TimeSpan.FromHours(1)), ("5h", TimeSpan.FromHours(5)), ("今天", TimeSpan.FromDays(1))
    ];

    internal readonly record struct Bucket(DateTimeOffset At, int Count, double Tokens, long Duration)
    {
        public double Speed => Tokens * 1000 / Duration;
    }

    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 2500 };
    private readonly ThemePalette _theme;
    private readonly string _root;
    private readonly TimeSpan _range, _step;
    private DateTimeOffset _from, _through;
    private Bucket[] _buckets = [];
    private double _average, _peak, _total;
    private string _empty = "正在读取本机速度记录…";
    private bool _reading;
    private int _hover = -1;
    private RectangleF _plot;
    internal ComposerSpeedSample[] Records { get; private set; } = [];

    internal SpeedTrendChart(string root, ThemePalette theme, TimeSpan range)
    {
        _theme = theme;
        _root = root;
        _range = range;
        _step = TimeSpan.FromSeconds(range.TotalMinutes switch
        {
            <= 5 => 5, <= 15 => 15, <= 60 => 30, <= 300 => 120, _ => 300
        });
        DoubleBuffered = true;
        ResizeRedraw = true;
        Cursor = Cursors.Cross;
        BackColor = theme.SurfaceAltColor;
        AccessibleName = "整体输出速度，全部账号和对话";
        _timer.Tick += (_, _) => RefreshHistory();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (Visible) RefreshHistory();
        _timer.Start();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }

    private async void RefreshHistory()
    {
        if (_reading || IsDisposed || !Visible || !IsHandleCreated ||
            FindForm()?.WindowState == FormWindowState.Minimized) return;
        _reading = true;
        try
        {
            var end = DateTimeOffset.UtcNow;
            var from = Form1.GetQuotaTrendStartUtc(_range, end);
            var samples = await Task.Run(() => SpeedHistory.Read(_root, from, end));
            if (!IsDisposed) SetSamples(samples, end);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (IsDisposed) return;
            _empty = "暂时无法读取速度记录，正在重试…";
            Invalidate();
        }
        finally { _reading = false; }
    }

    internal static Bucket[] Group(ComposerSpeedSample[] data, TimeSpan step) =>
        data.GroupBy(s => s.At.UtcTicks / step.Ticks)
            .Select(group => new Bucket(new DateTimeOffset(group.Key * step.Ticks, TimeSpan.Zero),
                group.Count(), group.Sum(s => (double)s.OutputTokens), group.Sum(s => s.Milliseconds)))
            .OrderBy(b => b.At).ToArray();

    internal void SetSamples(ComposerSpeedSample[] samples, DateTimeOffset end)
    {
        Records = samples;
        _through = end;
        _from = Form1.GetQuotaTrendStartUtc(_range, end);
        _average = ComposerSpeedSample.Average(samples);
        _peak = samples.Length == 0 ? 0 : samples.Max(s => s.Speed);
        _total = samples.Sum(s => (double)s.OutputTokens);
        _buckets = Group(samples, _step);
        _empty = "这段时间还没有可计时的输出，收到有效用量记录后会自动更新。";
        AccessibleDescription = samples.Length == 0 ? _empty :
            $"平均 {_average:0.0} tok/s，最近一次 {samples[^1].Speed:0.0} tok/s，峰值 {_peak:0.0} tok/s，共 {samples.Length} 条记录。";
        if (_hover >= 0) SelectAt(PointToClient(MousePosition));
        Invalidate();
    }

    internal static IEnumerable<string> Csv(IEnumerable<ComposerSpeedSample> samples)
    {
        yield return "本机时间,输出 Token,生成时长 (ms),tok/s";
        foreach (var s in samples)
            yield return FormattableString.Invariant($"{s.At.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff zzz},{s.OutputTokens},{s.Milliseconds},{s.Speed:0.000}");
    }

    private float X(Bucket bucket)
    {
        var start = Math.Max(bucket.At.UtcTicks, _from.UtcTicks);
        var end = Math.Min((bucket.At + _step).UtcTicks, _through.UtcTicks);
        return _plot.Left + _plot.Width * (float)(((start - _from.UtcTicks) + (end - start) / 2d)
            / Math.Max(1, (_through - _from).Ticks));
    }

    private void SelectAt(Point pt)
    {
        var next = -1;
        if (_plot.Contains(pt) && _buckets.Length > 0)
            next = Enumerable.Range(0, _buckets.Length).MinBy(i => Math.Abs(X(_buckets[i]) - pt.X));
        if (next == _hover) return;
        _hover = next;
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        SelectAt(e.Location);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        SelectAt(new Point(-1, -1));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        var scale = Math.Max(1f, DeviceDpi / 96f);
        var w = Width / scale;
        var h = Height / scale;
        if (w < 240 || h < 180) return;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var accent = _theme.AccentColor;
        var secondary = _theme.MutedTextColor;
        var text = _theme.TextColor;
        const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix |
            TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter;
        void Label(string value, float x, float y, float width, float height, float size, Color color,
            bool bold = false, TextFormatFlags align = TextFormatFlags.Left)
        {
            var font = UiFontCache.Get("Microsoft YaHei UI", size * scale,
                bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
            var bounds = Rectangle.Round(new RectangleF(x * scale, y * scale, width * scale, height * scale));
            TextRenderer.DrawText(g, value, font, bounds, color, flags | align);
        }
        var shortStep = _step.TotalSeconds < 60 ? $"{_step.TotalSeconds:0} 秒" : $"{_step.TotalMinutes:0} 分钟";
        var narrow = w < 510;
        var empty = Records.Length == 0;
        var title = narrow ? "全部账号 · 全部对话" : "整体输出速度   ·   全部账号 · 全部对话";
        Label(title, 16, 9, w - (narrow ? 110 : 215), 22, 12, secondary);
        Label(narrow ? $"{Records.Length:N0} 条" : $"{Records.Length:N0} 条记录   ·   每 {shortStep} 汇总",
            w - (narrow ? 100 : 208), 9, narrow ? 84 : 192, 22, 11, secondary, false, TextFormatFlags.Right);
        var columns = narrow ? 3 : 4;
        var col = (w - 32) / columns;
        void Metric(int index, string name, string value, Color ink)
        {
            Label(name, 16 + index * col, 38, col - 5, 17, 11, secondary);
            Label(empty ? "—" : value, 16 + index * col, 55, col - 5, 31,
                narrow ? 17 : (index == 0 ? 22 : 19), ink, true);
        }
        Metric(0, "平均 tok/s", $"{_average:N1}", accent);
        Metric(1, "最近一次", empty ? "" : $"{Records[^1].Speed:N1}", text);
        Metric(2, "单次峰值", $"{_peak:N1}", text);
        if (!narrow) Metric(3, "输出 Token", $"{_total:N0}", text);

        var left = 49f;
        var plot = new RectangleF(left, 111, w - left - 24, h - 180);
        _plot = new(plot.Left * scale, plot.Top * scale, plot.Width * scale, plot.Height * scale);
        if (empty)
        {
            Label(_empty, 16, plot.Top, w - 32, plot.Height, 13, secondary, false, TextFormatFlags.HorizontalCenter);
            return;
        }

        var max = _buckets.Max(b => b.Speed);
        var unit = Math.Pow(10, Math.Floor(Math.Log10(max / 4)));
        var top = Math.Max(1, Math.Ceiling(max * 1.04 / 4 / unit) * 4 * unit);
        using var grid = new Pen(Color.FromArgb(70, secondary), scale) { DashStyle = DashStyle.Dash };
        for (int i = 0; i <= 4; i++)
        {
            var y = plot.Bottom - plot.Height * i / 4;
            Label((top * i / 4).ToString("0.#", CultureInfo.CurrentCulture), 3, y - 9, left - 11, 18, 10,
                secondary, false, TextFormatFlags.Right);
            g.DrawLine(grid, _plot.Left, y * scale, _plot.Right, y * scale);
        }
        var span = _through - _from;
        var labels = Math.Clamp((int)(plot.Width / 80), 2, 9);
        ReadOnlySpan<int> intervals = [1, 2, 5, 10, 15, 30, 60, 120, 180, 300, 600, 900, 1800,
            3600, 7200, 10800, 14400, 21600, 43200, 86400];
        var tick = TimeSpan.FromSeconds(1);
        foreach (var interval in intervals)
        {
            tick = TimeSpan.FromSeconds(interval);
            if (tick.TotalSeconds * labels >= span.TotalSeconds) break;
        }
        var startLocal = _from.ToLocalTime();
        var firstTick = startLocal.AddTicks((tick.Ticks - startLocal.Ticks % tick.Ticks) % tick.Ticks);
        for (var t = firstTick; t <= _through; t += tick)
        {
            var x = plot.Left + plot.Width * (float)((t - _from).TotalSeconds / Math.Max(.001, span.TotalSeconds));
            var pos = Math.Clamp(x - 34, 4, w - 72);
            Label(t.ToLocalTime().ToString(_range.TotalMinutes <= 15 ? "HH:mm:ss" : "HH:mm"), pos, plot.Bottom + 4, 68, 20, 10,
                secondary, false, TextFormatFlags.HorizontalCenter);
        }

        var dots = _buckets.Select(b => new PointF(X(b),
            _plot.Bottom - (float)(b.Speed / top) * _plot.Height)).ToArray();
        using var stroke = new Pen(accent, 2.1f * scale) { LineJoin = LineJoin.Round };
        using var fill = new LinearGradientBrush(_plot, Color.FromArgb(70, accent),
            Color.FromArgb(5, accent), LinearGradientMode.Vertical);
        using var dot = new SolidBrush(accent);
        void Mark(PointF point, float radius, Brush brush)
        {
            var r = radius * scale;
            g.FillEllipse(brush, point.X - r, point.Y - r, r * 2, r * 2);
        }
        // Gaps have no measured rate. Never join separate bursts through idle time.
        for (int first = 0; first < dots.Length;)
        {
            var end = first + 1;
            while (end < dots.Length && _buckets[end].At - _buckets[end - 1].At == _step) end++;
            if (end > first + 1)
            {
                var line = dots[first..end];
                PointF[] area = [new(line[0].X, _plot.Bottom), .. line, new(line[^1].X, _plot.Bottom)];
                g.FillPolygon(fill, area);
                g.DrawLines(stroke, line);
            }
            if (end == first + 1 || dots.Length < 65)
                for (int i = first; i < end; i++) Mark(dots[i], 2.4f, dot);
            first = end;
        }

        var selected = _hover >= 0 && _hover < dots.Length ? _hover : dots.Length - 1;
        var point = dots[selected];
        using var glow = new SolidBrush(Color.FromArgb(54, _theme.SuccessColor));
        using var marker = new SolidBrush(_theme.SuccessColor);
        if (_hover >= 0) g.DrawLine(grid, point.X, _plot.Top, point.X, _plot.Bottom);
        Mark(point, 8, glow);
        Mark(point, 4, marker);
        var bucket = _buckets[selected];
        var startAt = bucket.At < _from ? _from : bucket.At;
        var endAt = bucket.At + _step > _through ? _through : bucket.At + _step;
        var details = $"{startAt.ToLocalTime():HH:mm:ss} – {endAt.ToLocalTime():HH:mm:ss}    {bucket.Speed:N1} tok/s    ·    {bucket.Count} 条";
        if (!narrow) details += $"    ·    {bucket.Tokens:N0} Token    ·    {bucket.Duration / 1000d:N2} 秒";
        Mark(new PointF(20 * scale, (h - 21) * scale), 3.5f, marker);
        Label(details, 32, h - 33, w - 44, 24, 11, text);
    }
}
