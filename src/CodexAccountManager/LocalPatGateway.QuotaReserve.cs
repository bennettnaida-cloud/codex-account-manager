namespace CodexAccountManager;

internal sealed partial class LocalPatGatewayHost
{
    private static void ReleaseObsoleteWeeklyReserveMarkers(AppSettings settings,
        IReadOnlyDictionary<string, PersistedQuotaSnapshot> snapshots,
        Func<string, PatGatewayQuotaSignal?> readConfirmedExhaustion, DateTimeOffset now)
    {
        foreach (var key in settings.AccountRotationResetAtUtc.Keys.ToArray())
        {
            if (!snapshots.TryGetValue(key, out var snapshot) ||
                new[] { snapshot.Primary, snapshot.Secondary }.Any(window =>
                    AccountQuotaLimitType.ClassifyWindow(window?.WindowMinutes) == AccountQuotaWindowKind.FiveHour) ||
                AccountQuotaLimitType.ClassifyWindow(PatAutoRotationPolicy.SelectRotationWindow(
                    snapshot.Primary, snapshot.Secondary)?.WindowMinutes) != AccountQuotaWindowKind.Weekly)
                continue;
            if (PatAutoRotationPolicy.HasLocallyAvailableRotationQuota(snapshot, readConfirmedExhaustion(key), now))
                settings.AccountRotationResetAtUtc.Remove(key);
        }
    }

    internal static void ValidateFiveHourOnlyReserve()
    {
        var now = DateTimeOffset.UtcNow;
        var accounts = new List<AccountRecord>();
        var snapshots = new Dictionary<string, PersistedQuotaSnapshot>();
        var expectedPaused = new HashSet<string>();
        foreach (var authKind in new[] { AccountAuthKind.AccessToken, AccountAuthKind.OfficialOAuth })
        foreach (var (minutes, used) in new[] { (10080, 97), (10080, 98), (10080, 99), (10080, 100), (300, 89), (300, 90) })
        {
            var account = new AccountRecord { Name = $"reserve-{authKind}-{minutes}-{used}", AuthKind = authKind,
                CodexHome = Path.Combine(Path.GetTempPath(), "synthetic-reserve", $"{authKind}-{minutes}-{used}") };
            var key = QuotaAccountIdentity.CreateKey(account);
            accounts.Add(account);
            snapshots[key] = new PersistedQuotaSnapshot(key, now, null, null, null,
                new UsageRateLimitWindow(used, minutes, now.AddDays(1)), null, null, null, null);
            if (used == 100 || minutes == 300 && used >= 90) expectedPaused.Add(key);
        }
        if (!GetQuotaReservePausedAccountKeys(accounts, snapshots, now).SetEquals(expectedPaused))
            throw new InvalidOperationException("Gateway admission still reserves weekly quota or lost the five-hour reserve.");
        var settings = new AppSettings();
        foreach (var key in snapshots.Keys) settings.AccountRotationResetAtUtc[key] = now.AddDays(1);
        var availableWeek = snapshots.First(pair => pair.Value.Primary is { WindowMinutes: 10080, UsedPercent: 98 }).Key;
        var confirmed = new PatGatewayQuotaSignal(1, availableWeek, now.AddSeconds(1), now.AddDays(1));
        ReleaseObsoleteWeeklyReserveMarkers(settings, snapshots, key => key == availableWeek ? confirmed : null, now);
        foreach (var pair in snapshots)
        {
            var window = pair.Value.Primary!;
            var shouldRetain = pair.Key == availableWeek || window.WindowMinutes == 300 || window.UsedPercent == 100;
            if (settings.AccountRotationResetAtUtc.ContainsKey(pair.Key) != shouldRetain)
                throw new InvalidOperationException("Legacy weekly reserve migration removed exhaustion or retained an obsolete pause.");
        }
        snapshots[availableWeek] = snapshots[availableWeek] with { ObservedAtUtc = now.AddSeconds(2) };
        ReleaseObsoleteWeeklyReserveMarkers(settings, snapshots, _ => confirmed, now.AddSeconds(3));
        if (settings.AccountRotationResetAtUtc.ContainsKey(availableWeek))
            throw new InvalidOperationException("A newer usable official snapshot did not release the old weekly pause.");
        Console.WriteLine("Gateway reserve policy: weekly 3/2/1% allowed, weekly exhausted paused, five-hour 10% paused.");
    }

    private static HashSet<string> GetQuotaReservePausedAccountKeys(
        IReadOnlyCollection<AccountRecord> accounts,
        IReadOnlyDictionary<string, PersistedQuotaSnapshot> snapshots,
        DateTimeOffset nowUtc)
    {
        return accounts.Where(account => !account.IsCompatibleApi)
            .Select(QuotaAccountIdentity.CreateKey)
            .Where(key => snapshots.TryGetValue(key, out var snapshot) &&
                          PatAutoRotationPolicy.IsReservePaused(snapshot, nowUtc))
            .ToHashSet(StringComparer.Ordinal);
    }

    private HashSet<string> GetQuotaReservePausedAccountKeys(
        IReadOnlyCollection<AccountRecord> accounts, DateTimeOffset nowUtc)
    {
        var snapshots = new QuotaSnapshotStore(_accountStore.RootPath).LoadForAccounts(accounts);
        return GetQuotaReservePausedAccountKeys(accounts, snapshots, nowUtc);
    }

    private bool IsQuotaReservePausedForRotation(GatewayCredential credential)
    {
        if (credential.IsCompatibleApi || string.IsNullOrWhiteSpace(credential.AccountKey))
            return false;
        var settings = _themeService.LoadSettings();
        var accounts = _accountStore.LoadAccounts();
        _ = AccountRotationConfiguration.Normalize(settings, accounts);
        return AccountRotationConfiguration.IsEnabled(settings) &&
               accounts.Any(account => QuotaAccountIdentity.CreateKey(account) == credential.AccountKey &&
                   AccountRotationConfiguration.GetPool(settings, account) != AccountRotationPool.None) &&
               GetQuotaReservePausedAccountKeys(accounts, DateTimeOffset.UtcNow).Contains(credential.AccountKey);
    }
}
