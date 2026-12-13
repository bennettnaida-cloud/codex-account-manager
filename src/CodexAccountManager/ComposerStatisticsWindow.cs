using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CodexAccountManager;

// Per-pixel alpha, no taskbar entry and no activation. Only the speed readout
// and its open chart receive clicks. No changes to the official desktop client.
internal sealed class ComposerStatisticsWindow : NativeWindow, IDisposable
{
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 125 };
    private readonly Func<ComposerAccount?> _account;
    private readonly ComposerStatisticsReader _reader;
    private readonly Mutex _instance = new(false, @"Local\CodexAccountManager.ComposerStatistics");
    private bool _owned, _busy, _disposed, _visible;
    private long _next, _nextLocate, _lastOk, _chartUpdated;
    private readonly ComposerClickWindow _speed;
    private readonly ComposerClickWindow _chart;
    private ComposerSpeedSample[] _history = [];
    private Guid? _thread;
    private DateTimeOffset _cutoff;
    private IntPtr _lastForeground;
    private (ComposerAnchor Anchor, ComposerStatistics Stats, bool Dark)? _previous;
    internal int Samples { get; private set; }
    internal string? LastFailure { get; private set; }

    internal ComposerStatisticsWindow(Func<ComposerAccount?> account, SpeedHistory? history = null)
    {
        _account = account;
        _reader = new ComposerStatisticsReader(CodexCliService.GetDefaultCodexHome(), history);
        _speed = new ComposerClickWindow(ToggleChart);
        _chart = new ComposerClickWindow(CloseChart);
        _timer.Tick += Tick;
        _timer.Start();
    }

    internal bool Visible => _visible;

    private async void Tick(object? sender, EventArgs args)
    {
        if (_disposed) return;
        try
        {
            if (!_owned)
            {
                try { _owned = _instance.WaitOne(0); }
                catch (AbandonedMutexException) { _owned = true; }
                if (!_owned) return;
            }
            var now = Environment.TickCount64;
            var window = ComposerAnchor.GetForegroundWindow();
            if (_previous is { } previous && (!previous.Anchor.IsCurrent || now - _lastOk > 3800))
                Hide();
            if (_busy || window == IntPtr.Zero || (window == _lastForeground && now < _next)) return;
            var locate = _previous == null || window != _lastForeground || now >= _nextLocate;
            _lastForeground = window;
            _next = now + (_previous == null ? 950 : 250);
            if (locate) _nextLocate = now + 950;
            var account = _account();
            if (account == null) { Hide(); return; }
            if (_cutoff != account.Value.Since) { Hide(); _cutoff = account.Value.Since; }
            _busy = true;
            try
            {
                var previousAnchor = _previous?.Anchor;
                var result = await Task.Run(() =>
                {
                    var anchor = locate || previousAnchor == null
                        ? ComposerAnchor.Locate(window, previous: previousAnchor) : previousAnchor;
                    if (anchor == null) return default;
                    try { return (Anchor: anchor, Stats: (ComposerStatistics?)_reader.Read(account.Value.Since)); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                        Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException or InvalidOperationException)
                    {
                        // A locked snapshot is not a new empty thread. Wait for a verified frame.
                        return (Anchor: anchor, Stats: (ComposerStatistics?)null);
                    }
                });
                if (_disposed || result.Anchor is not { } anchor || !anchor.IsCurrent ||
                    _account() is not { } live || live.Since != account.Value.Since)
                {
                    Hide();
                    return;
                }
                if (result.Stats is not { } snapshot)
                {
                    if (_thread != _reader.ThreadId || _previous?.Anchor.Window != window ||
                        Environment.TickCount64 - _lastOk > 850) Hide();
                    _next = Environment.TickCount64 + 100;
                    return;
                }
                var stats = snapshot.ForAccount(live, DateTimeOffset.UtcNow);
                if (_thread != _reader.ThreadId) CloseChart();
                _thread = _reader.ThreadId;
                var dark = !locate && _previous is { } cached ? cached.Dark : DarkSurface(anchor.Gap);
                var history = _reader.FrameHistory;
                var newSample = history.Length != _history.Length ||
                    (history.Length != 0 && history[^1] != _history[^1]);
                _history = history;
                _lastOk = Environment.TickCount64;
                Samples++;
                var redraw = _previous is not { } last || last != (anchor, stats, dark);
                if (redraw)
                {
                    using var image = ComposerStatisticsRenderer.Render(stats, anchor.Gap.Size, dark, out var hit);
                    if (image == null) { Hide(); return; }
                    var point = new Point(anchor.Gap.Left + (anchor.Gap.Width - image.Width) / 2, anchor.Gap.Top);
                    Present(image, point);
                    hit.Offset(point);
                    _speed.Show(hit);
                    _previous = (anchor, stats, dark);
                    _next = now + 250;
                }
                if (!_chart.Area.IsEmpty && (redraw || newSample || now - _chartUpdated >= 2000)) ShowChart();
            }
            finally { _busy = false; }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            LastFailure = ex.GetType().Name;
            Hide();
            _next = Environment.TickCount64 + 1800;
        }
    }

    private void ToggleChart()
    {
        if (!_chart.Area.IsEmpty) { CloseChart(); return; }
        _next = 0;
        try { ShowChart(); }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            LastFailure = ex.GetType().Name;
            CloseChart();
        }
    }

    private void CloseChart() => _chart.Hide();

    private void ShowChart()
    {
        if (_disposed || _previous is not { } current || !current.Anchor.IsCurrent ||
            _speed.Area.IsEmpty || _account()?.Since != _cutoff) { CloseChart(); return; }
        var area = _speed.Area;
        var work = Screen.FromRectangle(area).WorkingArea;
        var scale = Math.Min(Math.Clamp(current.Anchor.Gap.Height / 28f, 1, 3),
            Math.Min(work.Width / (float)ComposerSpeedChart.Width, work.Height / (float)ComposerSpeedChart.Height));
        using var image = ComposerSpeedChart.Render(_history, DateTimeOffset.UtcNow, scale, current.Dark);
        var x = Math.Clamp(area.Left + (area.Width - image.Width) / 2, work.Left, work.Right - image.Width);
        var y = area.Top - image.Height;
        if (y < work.Top) y = Math.Min(area.Bottom, work.Bottom - image.Height);
        _chart.Show(new Rectangle(x, y, image.Width, image.Height), image);
        _chartUpdated = Environment.TickCount64;
    }

    internal static int SmokeTest(int pid)
    {
        using var target = Process.GetProcessById(pid);
        var window = target.MainWindowHandle;
        if (window == IntPtr.Zero || ComposerAnchor.GetForegroundWindow() != window) return 2;
        using var display = new ComposerStatisticsWindow(() =>
            ComposerAnchor.GetForegroundWindow() == window ? new ComposerAccount(DateTimeOffset.MinValue, null, false) : null);
        using var timer = new System.Windows.Forms.Timer { Interval = 300 };
        var started = Stopwatch.StartNew();
        using var loop = new ApplicationContext();
        var ok = false;
        timer.Tick += (_, _) =>
        {
            var active = ComposerAnchor.GetForegroundWindow() == window;
            var present = display.Visible && IsWindowVisible(display.Handle);
            if ((!active || !present || display.Samples < 3) && started.Elapsed < TimeSpan.FromSeconds(16)) return;
            timer.Stop();
            var above = false;
            var cursor = window;
            for (var i = 0; i < 1024 && cursor != IntPtr.Zero; i++)
            {
                cursor = GetWindow(cursor, 3); // GW_HWNDPREV
                if (cursor != IntPtr.Zero && cursor == display.Handle) { above = true; break; }
            }
            var transparent = false;
            var hitTarget = false;
            var chartOpened = false;
            var chartClosed = false;
            if (display._previous is { } observed)
            {
                var area = observed.Anchor.Gap;
                var hit = WindowFromPoint(new Point(area.Left + 1, area.Top + 1));
                transparent = hit != display.Handle && GetAncestor(hit, 2) == window;
                var speed = display._speed.Area;
                hitTarget = WindowFromPoint(new Point(speed.Left + speed.Width / 2,
                    speed.Top + speed.Height / 2)) == display._speed.Handle;
                if (hitTarget && active)
                {
                    display._speed.TestClick();
                    chartOpened = !display._chart.Area.IsEmpty && IsWindowVisible(display._chart.Handle) &&
                        ComposerAnchor.GetForegroundWindow() == window;
                    if (chartOpened) display._chart.TestClick();
                    chartClosed = display._chart.Area.IsEmpty && ComposerAnchor.GetForegroundWindow() == window;
                }
            }
            Console.WriteLine($"visible={present} aboveClient={above} focusPreserved={active} clickThrough={transparent} " +
                $"speedTarget={hitTarget} chartOpened={chartOpened} chartClosed={chartClosed} " +
                $"samples={display.Samples} error={display.LastFailure ?? "none"}");
            ok = present && above && active && transparent && hitTarget && chartOpened && chartClosed && display.Samples >= 2;
            loop.ExitThread();
        };
        timer.Start();
        Application.Run(loop);
        return ok ? 0 : 1;
    }

    private static bool DarkSurface(Rectangle gap)
    {
        var dc = GetDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) return false;
        try
        {
            var color = GetPixel(dc, gap.Left + 1, gap.Top + 2);
            return color != uint.MaxValue && ((color & 255) * 3 + ((color >> 8) & 255) * 6 + ((color >> 16) & 255)) < 1300;
        }
        finally { ReleaseDC(IntPtr.Zero, dc); }
    }

    private void Present(Bitmap image, Point destination)
    {
        if (Handle == IntPtr.Zero)
        {
            CreateHandle(new CreateParams
            {
                Caption = "Codex Account Manager · TPS",
                Style = unchecked((int)0x80000000), // WS_POPUP
                ExStyle = 0x08000000 | 0x00080000 | 0x00000020 | 0x00000080
            });
        }
        DrawLayer(Handle, image, destination);
        if (!_visible)
        {
            if (!SetWindowPos(Handle, (IntPtr)(-1), 0, 0, 0, 0, 0x0053))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            _visible = true;
        }
    }

    internal static void DrawLayer(IntPtr handle, Bitmap image, Point destination)
    {
        var dc = CreateCompatibleDC(IntPtr.Zero);
        var bitmap = image.GetHbitmap(Color.FromArgb(0));
        var old = SelectObject(dc, bitmap);
        try
        {
            var size = image.Size;
            var source = Point.Empty;
            var blend = new Blend { Alpha = 255, Format = 1 };
            if (!UpdateLayeredWindow(handle, IntPtr.Zero, ref destination, ref size, dc,
                    ref source, 0, ref blend, 2))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            SelectObject(dc, old);
            DeleteObject(bitmap);
            DeleteDC(dc);
        }
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x84) { message.Result = (IntPtr)(-1); return; } // HTTRANSPARENT
        base.WndProc(ref message);
    }

    private void Hide()
    {
        _speed.Hide();
        CloseChart();
        _history = [];
        if (_visible && Handle != IntPtr.Zero) ShowWindow(Handle, 0);
        _visible = false;
        _previous = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        _timer.Dispose();
        Hide();
        _chart.Dispose();
        _speed.Dispose();
        if (Handle != IntPtr.Zero) DestroyHandle();
        if (_owned) _instance.ReleaseMutex();
        _instance.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct Blend { public byte Op, Flags, Alpha, Format; }
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UpdateLayeredWindow(IntPtr h,
        IntPtr screen, ref Point dst, ref Size size, IntPtr dc, ref Point src, uint color, ref Blend blend, uint flags);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr h, IntPtr after,
        int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int n);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point p);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr h, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern uint GetPixel(IntPtr dc, int x, int y);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
}
