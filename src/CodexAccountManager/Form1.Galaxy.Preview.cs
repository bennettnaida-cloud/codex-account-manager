using System.Drawing.Imaging;

namespace CodexAccountManager;

public partial class Form1
{
    internal static void RenderSpeedPreview(string preview)
    {
        var root = Directory.CreateTempSubdirectory("cam-speed-ui-");
        const string variable = "CODEX_ACCOUNT_MANAGER_HOME";
        const string shared = "CODEX_ACCOUNT_MANAGER_SHARED_CODEX_HOME";
        var previous = Environment.GetEnvironmentVariable(variable);
        var oldShared = Environment.GetEnvironmentVariable(shared);
        Environment.SetEnvironmentVariable(variable, root.FullName);
        Environment.SetEnvironmentVariable(shared, Path.Combine(root.FullName, "shared"));
        try
        {
            using var form = new Form1(true, renderSample: true) { ShowInTaskbar = false, Opacity = 0 };
            var demo = new AccountRecord
            {
                Name = "Preview", CodexHome = Path.Combine(root.FullName, "demo"), AuthKind = AccountAuthKind.CompatibleApi
            };
            form._accounts = [demo];
            var key = QuotaAccountIdentity.CreateKey(demo);
            var end = new DateTimeOffset(2026, 12, 12, 9, 30, 0, TimeSpan.Zero);
            var samples = Enumerable.Range(0, 90).Where(i => i < 22 || i > 30).Select(i =>
                new ComposerSpeedSample(end.AddSeconds(-895 + 10 * i),
                    (int)(138 + 31 * Math.Sin(i * .52) + 12 * Math.Cos(i * 1.64) + i % 13), 1900)).ToArray();
            foreach (var (width, mode, scope, suffix) in new[]
            {
                (1358, ThemeMode.Galaxy, QuotaTrendScope.Speed, ".manager.png"),
                (900, ThemeMode.PureWhite, QuotaTrendScope.Speed, ".compact.png"),
                (1358, ThemeMode.Galaxy, QuotaTrendScope.Realtime, ".toolbar.png")
            })
            {
                form._palette = form._themeService.GetPalette(mode);
                form._quotaTrendScopes[key] = scope;
                using var card = form.CreateQuotaUsageDetailCard(demo,
                    new AccountUsageSummary { AccountName = demo.Name, AccountKey = key }, width + 44);
                var binding = (QuotaUsageDetailBinding)card.Tag!;
                var toolbar = binding.ExportButton.Parent!;
                var buttons = toolbar.Controls.OfType<Button>().ToArray();
                var speed = buttons.Single(b => b.Text == "tok/s");
                var monitoring = buttons.Single(b => b.Text == "本轮监测");
                if (speed.Left != monitoring.Right + 8 || speed.Top != monitoring.Top ||
                    buttons.Any(b => !toolbar.ClientRectangle.Contains(b.Bounds) ||
                    buttons.Any(other => other != b && b.Bounds.IntersectsWith(other.Bounds))))
                    throw new InvalidOperationException("Speed toolbar geometry");
                var chart = binding.Chart as SpeedTrendChart;
                if (scope == QuotaTrendScope.Speed && (chart == null || buttons.Length != 9 || binding.ExportButton.Tag != chart))
                    throw new InvalidOperationException("Speed chart, five time ranges and export binding");
                using var image = new Bitmap(width, toolbar.Height + (chart == null ? 0 : 8 + chart.Height));
                using (var g = Graphics.FromImage(image)) g.Clear(form._palette.CardColor);
                toolbar.DrawToBitmap(image, new Rectangle(Point.Empty, toolbar.Size));
                if (chart != null)
                {
                    chart.SetSamples(samples, end);
                    chart.DrawToBitmap(image, new Rectangle(0, toolbar.Height + 8, width, chart.Height));
                }
                image.Save(Path.ChangeExtension(preview, suffix), ImageFormat.Png);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
            Environment.SetEnvironmentVariable(shared, oldShared);
            root.Delete(recursive: true);
        }
    }

    // Exercise the production controls in a throwaway profile without running
    // login, client activation, automatic updates, or the normal startup tasks.
    internal static void RenderUiPreview(string directory, bool captureMotion)
    {
        Directory.CreateDirectory(directory);
        var root = Directory.CreateTempSubdirectory("cam-ui-");
        Environment.SetEnvironmentVariable("CODEX_ACCOUNT_MANAGER_HOME", root.FullName);
        Environment.SetEnvironmentVariable("CODEX_ACCOUNT_MANAGER_SHARED_CODEX_HOME", Path.Combine(root.FullName, "shared"));
        try
        {
            using var form = new Form1(true, renderSample: true)
            {
                FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false, Opacity = 0
            };
            AccountRecord Demo(string name, string kind = AccountAuthKind.CompatibleApi) => new()
            {
                Name = name, AuthKind = kind, CodexHome = Path.Combine(root.FullName, name),
                QuotaLimitType = AccountQuotaLimitType.WeeklyOnly
            };
            form._accounts = [
                Demo("主力工作区"), Demo("Studio API"), Demo("项目测试"),
                Demo("design@example.com", AccountAuthKind.OfficialOAuth),
                Demo("team@example.com", AccountAuthKind.OfficialOAuth),
                Demo("个人账号", AccountAuthKind.AccessToken)
            ];
            form._currentAccountName = form._accounts[0].Name;
            form.Show();
            form._accountSwitchNavButton.Focus();
            static void SaveView(Control target, string path, int width, int height)
            {
                using var original = new Bitmap(target.Width, target.Height);
                target.DrawToBitmap(original, new Rectangle(Point.Empty, target.Size));
                SaveFrame(original, path, width, height);
            }
            static void SaveFrame(Bitmap original, string path, int width, int height)
            {
                using var scaled = new Bitmap(width, height);
                using (var g = Graphics.FromImage(scaled))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                    g.Clear(Color.FromArgb(16, 13, 33));
                    using var attributes = new ImageAttributes();
                    attributes.SetWrapMode(System.Drawing.Drawing2D.WrapMode.TileFlipXY);
                    g.DrawImage(original, new Rectangle(0,0,width,height), 0, 0,
                        original.Width, original.Height, GraphicsUnit.Pixel, attributes);
                }
                scaled.Save(path, ImageFormat.Png);
            }
            void Pump(System.Diagnostics.Stopwatch watch, long until)
            {
                while (watch.ElapsedMilliseconds < until)
                {
                    Application.DoEvents();
                    Thread.Sleep(4);
                }
                Application.DoEvents();
            }
            void Capture(int width, int height, string name)
            {
                form.ClientSize = new Size(form.ScaleUi(width), form.ScaleUi(height));
                form.PerformLayout();
                form._layoutRefreshTimer.Stop();
                form.UpdateSidebarFooterLayout();
                form.UpdateStatusBarLayout();
                form.RenderCards();
                form.PerformLayout();
                Application.DoEvents();
                // WM_PRINT draws sibling controls in reverse Z order. Keep the native empty
                // editor from covering its visible hint during the offscreen render.
                if (form._emptySearchHint.Visible) form._searchBox.Visible = false;
                SaveView(form, Path.Combine(directory, name + ".png"), width, height);
                var header = form._headerPanel!;
                int Logical(int value) => (int)Math.Round(value * 96D / form.DeviceDpi);
                Console.WriteLine($"{name} DPI={form.DeviceDpi} width={form.Width} header={Logical(header.Width)}x{Logical(header.Height)} hint={form._emptySearchHint.Visible}");
                if (captureMotion && name == "Galaxy")
                {
                    var frames = Directory.CreateDirectory(Path.Combine(directory,"frames"));
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    for (var i = 1; i < 90; ++i)
                    {
                        Pump(watch, i * 1000 / 15);
                        SaveView(header, Path.Combine(frames.FullName, $"{i:D3}.png"),
                            Logical(header.Width), Logical(header.Height));
                    }
                    Console.WriteLine($"Motion capture {watch.ElapsedMilliseconds} ms");
                }
                form._searchBox.Visible = true;
            }
            Capture(1140, 744, "Galaxy");
            void CheckRestore()
            {
                var panel = form._contentPanel!;
                Pump(System.Diagnostics.Stopwatch.StartNew(), 220);
                var initial = panel.Size;
                var scroll = form._cardsPanel.AutoScrollPosition;
                var row = form._cardsPanel.Controls[1];
                var resized = 0;
                var paints = 0;
                void CountResize(object? _, EventArgs e) => resized++;
                void CountPaint(object? _, PaintEventArgs e) => paints++;
                panel.SizeChanged += CountResize;
                row.Paint += CountPaint;
                form.WindowState = FormWindowState.Minimized;
                Pump(System.Diagnostics.Stopwatch.StartNew(), 80);
                if (form.WindowState != FormWindowState.Minimized)
                    throw new InvalidOperationException("Failed to minimize the test window");
                var minimized = panel.Size;
                var watch = System.Diagnostics.Stopwatch.StartNew();
                paints = 0;
                ShowWindow(form.Handle, 9);
                var synchronousPaint = paints;
                var elapsed = watch.ElapsedMilliseconds;
                Pump(watch, elapsed + 250);
                Console.WriteLine($"{form._appearance} restore={initial} -> {minimized} -> {panel.Size} resizes={resized} first={elapsed}ms paint={synchronousPaint}/{paints} disposed={row.IsDisposed} state={form.WindowState}");
                panel.SizeChanged -= CountResize;
                row.Paint -= CountPaint;
                if (resized != 0 || minimized != initial || panel.Size != initial ||
                    form.WindowState != FormWindowState.Normal || row.IsDisposed ||
                    form._cardsPanel.AutoScrollPosition != scroll || synchronousPaint == 0)
                    throw new InvalidOperationException("Restore lost geometry, scroll position or synchronous painting");
            }
            CheckRestore();
            Capture(800, 600, "Galaxy-small");
            if (form.IsGalaxy)
            {
                // Exercise the real wheel/glide path, measuring both header paint
                // events and changes in the central sky while the list is moving.
                void CheckWheelAnimation(int delta)
                {
                    var header = form._headerPanel!;
                    var list = form._cardsPanel;
                    var frames = new HashSet<string>();
                    var paints = 0;
                    void CountPaint(object? _, PaintEventArgs e)
                    {
                        if (list.IsScrollInProgress) paints++;
                    }
                    header.Paint += CountPaint;
                    using var capture = new Bitmap(header.Width, header.Height, PixelFormat.Format32bppPArgb);
                    var sample = new Rectangle(header.Width / 3, 0, header.Width / 3, header.Height);
                    try
                    {
                        for (var i = 0; i < 8; i++)
                        {
                            if (i % 2 == 0)
                                list.ScrollByMouseWheelDelta(delta * SystemInformation.MouseWheelScrollDelta / 4);
                            Pump(System.Diagnostics.Stopwatch.StartNew(), 60);
                            if (!list.IsScrollInProgress) continue;
                            // Read the actual sky buffer without forcing another paint.
                            using (var g = Graphics.FromImage(capture))
                                if (!form._contentPanel!.TryPaintBackdropSlice(g, header, sample))
                                    throw new InvalidOperationException("Header backdrop unavailable");
                            using var sky = capture.Clone(sample, capture.PixelFormat);
                            using var pixels = new MemoryStream();
                            sky.Save(pixels, ImageFormat.Bmp);
                            pixels.Position = 0;
                            frames.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pixels)));
                        }
                    }
                    finally { header.Paint -= CountPaint; }
                    Console.WriteLine($"Wheel {delta}: {paints} header paints, {frames.Count} distinct sky frames while scrolling");
                    if (frames.Count < 3 || paints < 3)
                        throw new InvalidOperationException("Galaxy animation paused during list scrolling");
                }
                CheckWheelAnimation(-1);
                CheckWheelAnimation(1);
                Pump(System.Diagnostics.Stopwatch.StartNew(), 550);
                form._cardsPanel.ResetScrollPositionFast();
                if (captureMotion)
                {
                    // WM_PRINT reverses sibling z-order. Capture the live glide
                    // overlay last so the underlying stationary rows stay hidden.
                    var frames = Directory.CreateDirectory(Path.Combine(directory, "wheel"));
                    using var frame = new Bitmap(form.Width, form.Height);
                    if (form._emptySearchHint.Visible) form._searchBox.Visible = false;
                    form.DrawToBitmap(frame, form.ClientRectangle);
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    var overlayFrames = 0;
                    for (var i = 0; i < 36; i++)
                    {
                        if (i % 3 == 0)
                            form._cardsPanel.ScrollByMouseWheelDelta((i < 18 ? -1 : 1) * SystemInformation.MouseWheelScrollDelta / 4);
                        Pump(clock, (i+1)*1000/15);
                        if (form._cardsPanel.GlideOverlayControl is { Visible: true } overlay)
                        {
                            foreach (var target in new Control[] { form._headerPanel!, overlay })
                            {
                                var location = form.PointToClient(target.PointToScreen(Point.Empty));
                                target.DrawToBitmap(frame, new Rectangle(location, target.Size));
                            }
                            overlayFrames++;
                        }
                        else form.DrawToBitmap(frame, form.ClientRectangle);
                        SaveFrame(frame, Path.Combine(frames.FullName, $"{i:D3}.png"), 800, 600);
                    }
                    Console.WriteLine($"Scroll recording: {overlayFrames} glide frames in {clock.ElapsedMilliseconds} ms");
                    form._searchBox.Visible = true;
                    Pump(System.Diagnostics.Stopwatch.StartNew(), 550);
                    form._cardsPanel.ResetScrollPositionFast();
                }
                var message = new Message();
                if (!form.ProcessCmdKey(ref message, Keys.Control | Keys.K) || !form._searchBox.Focused)
                    throw new InvalidOperationException("Search shortcut failed");
                form._searchBox.Text = "Studio";
                Pump(System.Diagnostics.Stopwatch.StartNew(), 250);
                var rows = form._cardsPanel.Controls.Cast<Control>()
                    .Where(c => form._accounts.Any(a => c.AccessibleName?.StartsWith(a.Name + "，") == true))
                    .ToArray();
                if (rows.Length != 1 || rows[0].AccessibleName != "Studio API，未启用")
                    throw new InvalidOperationException("Account filtering failed");
                var toggle = form._cardsPanel.Controls.Cast<Control>()
                    .SelectMany(c => c.Controls.OfType<Button>()).First(b => b.AccessibleName == "收起分组");
                toggle.PerformClick();
                if (rows[0].Visible) throw new InvalidOperationException("Collapse failed");
                toggle.PerformClick();
                if (!rows[0].Visible) throw new InvalidOperationException("Expand failed");
                form._searchBox.Clear();
                form._accountSwitchNavButton.Focus();
                var sidebar = form._sidebarFooter!.Parent!;
                var expectedWidth = sidebar.Width;
                var rowAdds = 0;
                form._cardsPanel.ControlAdded += (_, _) => rowAdds++;
                for (var i = 1; i <= ThemeOptions.Length * 2; ++i)
                {
                    var index = i % ThemeOptions.Length;
                    rowAdds = 0;
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    form._themeModePicker.SelectedIndex = index;
                    var change = clock.ElapsedMilliseconds;
                    Application.DoEvents();
                    var paint = clock.ElapsedMilliseconds;
                    Pump(clock, paint + 200);
                    Console.WriteLine($"Theme {form._appearance} set={change}ms paint={paint}ms rows={rowAdds} width={sidebar.Width}");
                    if (sidebar.Width != expectedWidth || form._cardsPanel.HorizontalScroll.Visible ||
                        form._sidebarFooter.Bottom > sidebar.ClientSize.Height ||
                        form._proxyManagementNavButton.Bottom > form._sidebarFooter.Top ||
                        sidebar.Controls.OfType<Button>().Any(b => b.Visible && (b.Left < 0 || b.Right > sidebar.Width)))
                        throw new InvalidOperationException("Sidebar or account viewport overflowed on theme change");
                    if (rowAdds != form._cardsPanel.Controls.Count)
                        throw new InvalidOperationException("Account list rebuilt more than once for one theme selection");
                    if (i <= ThemeOptions.Length)
                    {
                        if (form._emptySearchHint.Visible) form._searchBox.Visible = false;
                        SaveView(form, Path.Combine(directory, "Switch-" + form._appearance + ".png"), 800, 600);
                        form._searchBox.Visible = true;
                    }
                    if (form._appearance != ThemeOptions[index].Mode)
                        throw new InvalidOperationException("Theme selection failed");
                    if (i <= ThemeOptions.Length && (form._appearance is ThemeMode.AmethystDark or ThemeMode.Galaxy))
                    {
                        form._cardsPanel.AutoScrollPosition = new Point(0, form.ScaleUi(30));
                        CheckRestore();
                        CheckRestore();
                    }
                }
                Console.WriteLine("Search, filtering, collapse, expand and theme switching passed.");
            }
        }
        finally { root.Delete(recursive: true); }
    }
}
