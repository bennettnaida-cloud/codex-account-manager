namespace CodexAccountManager;

// The normal manager owns the strip while open. The optional, per-user startup
// companion resumes it when Codex is opened from its own Windows shortcuts.
internal static class ComposerStatisticsMonitor
{
    private const string ManagerName = @"Local\CodexAccountManager.ComposerManager";
    private const string InstanceName = @"Local\CodexAccountManager.ComposerMonitor";

    internal static EventWaitHandle RegisterManager() =>
        new(true, EventResetMode.ManualReset, ManagerName);

    internal static int Run()
    {
        using var instance = new EventWaitHandle(false, EventResetMode.AutoReset, InstanceName, out var created);
        if (!created) return 0;
        using var loop = new ApplicationContext();
        using var menu = new ContextMenuStrip();
        using var icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
        using var tray = new NotifyIcon
        {
            Icon = icon, Text = "Codex 输入框统计", ContextMenuStrip = menu, Visible = true
        };
        menu.Items.Add("退出独立统计", null, (_, _) => loop.ExitThread());
        using var timer = new System.Windows.Forms.Timer { Interval = 600 };
        ComposerStatisticsWindow? display = null;
        SpeedHistory? history = null;
        var store = new AccountStore();
        var usage = new UsageTracker(store.RootPath);
        var settingsPath = Path.Combine(store.RootPath, "appsettings.json");
        long nextRead = 0;
        DateTime modified = DateTime.MinValue;
        DateTimeOffset since = DateTimeOffset.MinValue;
        AccountUsageSummary? summary = null;
        var api = false;

        ComposerAccount? Current()
        {
            if (Environment.TickCount64 >= nextRead)
            {
                nextRead = Environment.TickCount64 + 3000;
                var stamp = File.GetLastWriteTimeUtc(settingsPath);
                if (stamp != modified)
                {
                    summary = null;
                    var name = new ThemeService(store.RootPath).LoadSettings().CurrentAccountName;
                    var accounts = store.LoadAccounts();
                    var current = accounts.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                    since = usage.GetLatestAccountSwitchAtUtc() ?? DateTimeOffset.MinValue;
                    api = current?.IsCompatibleApi == true;
                    if (current != null && !api)
                    {
                        var key = QuotaAccountIdentity.CreateKey(current);
                        summary = usage.TryBuildCachedReport(accounts)?.Accounts.FirstOrDefault(a => a.AccountKey == key);
                    }
                    modified = stamp;
                }
            }
            return new(since, ComposerStatistics.FiveHour(summary, api, DateTimeOffset.UtcNow), api);
        }

        timer.Tick += (_, _) =>
        {
            if (EventWaitHandle.TryOpenExisting(ManagerName, out var manager))
            {
                manager.Dispose();
                display?.Dispose();
                display = null;
                history?.Dispose();
                history = null;
                modified = DateTime.MinValue;
                nextRead = 0;
            }
            else
            {
                history ??= SpeedHistory.Start(store.RootPath);
                display ??= new ComposerStatisticsWindow(Current, history);
            }
        };
        timer.Start();
        try { Application.Run(loop); }
        finally
        {
            timer.Stop();
            display?.Dispose();
            history?.Dispose();
            tray.Visible = false;
        }
        return 0;
    }
}
