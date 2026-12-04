namespace CodexAccountManager;

public partial class Form1
{
    internal static void ValidateAccountRotationRowLayout()
    {
        var root = Path.Combine(Path.GetTempPath(), "cam-rotation-layout-" + Guid.NewGuid().ToString("N"));
        var previousRoot = Environment.GetEnvironmentVariable("CODEX_ACCOUNT_MANAGER_HOME");
        var previousHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        Directory.CreateDirectory(root);
        try
        {
            Environment.SetEnvironmentVariable("CODEX_ACCOUNT_MANAGER_HOME", root);
            Environment.SetEnvironmentVariable("CODEX_HOME", Path.Combine(root, ".codex"));
            ValidateAccountRotationRowLayoutCore();
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEX_ACCOUNT_MANAGER_HOME", previousRoot);
            Environment.SetEnvironmentVariable("CODEX_HOME", previousHome);
            Directory.Delete(root, recursive: true);
        }
    }

    private static void ValidateAccountRotationRowLayoutCore()
    {
        // Run with an isolated manager root; never show the form or launch clients.
        using var form = new Form1(preserveExistingPatGatewayOnStartup: true);
        ValidateRotationSwitchLayout(form);
        using var enabledAction = new Button { Enabled = true };
        using var disabledAction = new Button { Enabled = false };
        form.Controls.AddRange([enabledAction, disabledAction]);
        form.SetButtonsEnabled(false);
        form.SetButtonsEnabled(false);
        form.SetButtonsEnabled(true);
        if (enabledAction.Enabled) throw new InvalidOperationException("Nested launch enabled actions too early.");
        form.SetButtonsEnabled(true);
        if (!enabledAction.Enabled || disabledAction.Enabled)
            throw new InvalidOperationException("Launch changed the original action availability.");
        var account = new AccountRecord { Name = "rotation-layout@example.invalid", AuthKind = AccountAuthKind.OfficialOAuth, CodexHome = Path.Combine(form._store.RootPath, "layout-fixture") };
        var usage = new AccountUsageSummary
        {
            AccountName = account.Name,
            RateLimitUsedPercent = 90,
            RateLimitWindowMinutes = 300,
            RateLimitResetAtUtc = DateTimeOffset.Now.AddHours(4),
            SecondaryRateLimitUsedPercent = 52,
            SecondaryRateLimitWindowMinutes = 10080,
            SecondaryRateLimitResetAtUtc = DateTimeOffset.Now.AddDays(5)
        };
        foreach (var width in new[] { 640, 970, 1450 })
        foreach (var scale in new[] { 1F, 1.5F, 2F })
        {
            using var row = form.CreateAccountRotationRow(account, AccountRotationPool.Primary, 0, 2, width, usage);
            var detail = row.Controls.OfType<Label>().Single(label => label.Text.Contains("周重置", StringComparison.Ordinal));
            using var font = new Font(detail.Font.FontFamily, detail.Font.Size * scale);
            detail.Font = font;
            Check();
            // In-place refresh must resize too, without rebuilding the list.
            detail.Text += "  ·  下次周额度重置时间待服务端更新";
            Check();
            using var bitmap = new Bitmap(row.Width, row.Height);
            row.DrawToBitmap(bitmap, row.ClientRectangle);
            if (Environment.GetEnvironmentVariable("CAM_ROTATION_LAYOUT_PREVIEW") is { Length: > 0 } path && width == 1450 && scale == 2F)
                bitmap.Save(path);
            void Check()
            {
                if (detail.Height < detail.GetPreferredSize(new Size(detail.Width, 0)).Height || detail.Bottom + 8 > row.Height ||
                    row.Controls.OfType<Button>().Any(button => button.Bounds.IntersectsWith(detail.Bounds) || button.Bottom > row.Height))
                    throw new InvalidOperationException($"Rotation quota/reset text clipped or overlapped at width={width}, scale={scale}.");
            }
        }
    }

    private static void ValidateRotationSwitchLayout(Form1 form)
    {
        foreach (var scale in new[] { 1F, 1.25F, 1.5F, 1.75F, 2F, 3F })
        foreach (var size in new[] { new Size(56, 34), new Size(220, 34),
                     new Size((int)(56 * scale), (int)(34 * scale)) })
        foreach (var hasText in new[] { false, true })
        {
            var off = ModernToggleSwitch.CalculateGeometry(size, scale, hasText, false);
            var on = ModernToggleSwitch.CalculateGeometry(size, scale, hasText, true);
            var bounds = new RectangleF(PointF.Empty, size);
            if (!bounds.Contains(off.Track) || !off.Track.Contains(off.Knob) || !on.Track.Contains(on.Knob) ||
                off.Knob.Width <= 0 || off.Knob.Left >= on.Knob.Left)
                throw new InvalidOperationException($"Rotation toggle track/knob clipped at DPI={scale}, size={size}.");
        }
        foreach (var scale in new[] { 1F, 1.5F, 1.75F, 2F })
        foreach (var width in new[] { 360, 640, 1450 })
        foreach (var enabled in new[] { false, true })
        foreach (var capacityRelay in new[] { false, true })
        foreach (var strategy in new[] { "fill-first", "failover" })
        {
            form._appSettings.AccountRotationEnabled = enabled;
            form._appSettings.PatAutoRotationEnabled = enabled;
            form._appSettings.CapacityRelayEnabled = capacityRelay;
            form._appSettings.AccountRotationStrategy = strategy;
            using var panel = form.CreateAccountRotationSummary(width, scale);
            foreach (var toggle in panel.Controls.OfType<ModernToggleSwitch>())
            {
                if (!panel.ClientRectangle.Contains(toggle.Bounds) ||
                    panel.Controls.OfType<Label>().Any(label => label.Bounds.IntersectsWith(toggle.Bounds)))
                    throw new InvalidOperationException($"Rotation switch overlaps text at width={width}, scale={scale}, capacityRelay={capacityRelay}.");
            }
            using var bitmap = new Bitmap(panel.Width, panel.Height);
            panel.DrawToBitmap(bitmap, panel.ClientRectangle);
            if (Environment.GetEnvironmentVariable("CAM_ROTATION_SUMMARY_PREVIEW") is { Length: > 0 } directory &&
                width == 1450 && scale == 1.75F && strategy == "fill-first" && capacityRelay == enabled)
            {
                Directory.CreateDirectory(directory);
                bitmap.Save(Path.Combine(directory, enabled ? "rotation-on.png" : "rotation-off.png"));
            }
        }
        var weekly = new AccountUsageSummary
        {
            RateLimitUsedPercent = 98, RateLimitWindowMinutes = 10080,
            RateLimitResetAtUtc = DateTimeOffset.UtcNow.AddDays(2)
        };
        var detail = form.BuildAccountRotationAccountDetail(new AccountRecord { AuthKind = AccountAuthKind.OfficialOAuth }, weekly);
        if (!detail.Contains("周剩余 2%") || !detail.Contains("周重置") || detail.Contains("已达保留线"))
            throw new InvalidOperationException("Weekly quota display retained the removed reserve pause.");
    }
}
