using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace CodexAccountManager;

internal readonly record struct ChatSectionSyncResult(
    int OAuthAccounts,
    int UpdatedProfiles,
    int AddedSections,
    int AddedItems,
    bool Changed,
    string? TemplateAccountId,
    string? BackupPath)
{
    // Other identity buckets can be synchronized without invalidating the visible client.
    public bool ActiveProfileChanged { get; init; }
    public static ChatSectionSyncResult Empty(int accountCount = 0) =>
        new(accountCount, 0, 0, 0, false, null, null);
}

/// <summary>
/// Keeps Codex's local custom chat directories consistent between official OAuth
/// identities.  Codex persists the sidebar cache in one global JSON file, but
/// nests it below the ChatGPT account id.  The server-side thread sections remain
/// shared; this service only synchronizes the per-identity presentation cache.
/// </summary>
internal static class ChatSectionSynchronizationService
{
    private const string GlobalStateFileName = ".codex-global-state.json";
    private const string GlobalStateSqliteFileName = ".codex-global-state.sqlite";
    private const string PersistedStateName = "electron-persisted-atom-state";
    private const string AtomScopeName = "atom";
    private const string OwnerStatePrefix = "electron-owner-atoms:";
    private const string SignedOutOwnerScopeName = "electron-owner-atoms:signed-out";
    private const string ProfilesStateName = "sidebar-custom-sections-v3";
    // Codex uses this literal profile key while auth_mode=apikey. PAT and compatible
    // API launches therefore never select their whoami GUID bucket in the renderer.
    private const string LocalProfileAccountId = "__local__";
    private const string SectionsStateName = "sections";
    private const string SectionOrderStateName = "sectionOrder";
    private const string CollapsedSectionIdsStateName = "collapsedSectionIds";
    private const string ItemKeysStateName = "itemKeys";
    private const string HostSectionIdsStateName = "hostSectionIds";
    private const string LocalHostName = "local";
    private const string LocalThreadKeyPrefix = "codex:thread:local:";
    private const string SyncMutexName = "Local\\CodexAccountManager.ChatSectionSync";
    private static readonly Mutex SyncMutex = new(false, SyncMutexName);
    private static readonly JsonSerializerOptions CompactJson = new() { WriteIndented = false };

    internal static ChatSectionSyncResult Synchronize(
        IReadOnlyList<AccountRecord> accounts,
        string codexHome,
        string? preferredAccountName = null,
        string? managerRoot = null)
    {
        var identityStore = new PatGatewayAccountIdentityStore(
            managerRoot ?? new AccountStore().RootPath);
        var profileAccounts = accounts
            .Where(account => account.IsOfficialOAuth)
            .Select(account => TryReadIdentity(account, out var identity)
                ? identity
                : null)
            .Where(identity => identity != null)
            .Select(identity => identity!)
            .GroupBy(identity => identity.AccountId, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();

        // PAT accounts do not own an auth.json ChatGPT identity, but a successful
        // whoami response gives us the same stable account id. Merge those cached
        // identities into the exact same sidebar buckets without persisting the PAT.
        var cachedPatIdentities = identityStore.Load();
        foreach (var account in accounts.Where(candidate =>
                     candidate.IsAccessToken && !candidate.IsCompatibleApi))
        {
            var accountKey = QuotaAccountIdentity.CreateKey(account);
            if (cachedPatIdentities.TryGetValue(accountKey, out var accountId) &&
                Guid.TryParse(accountId, out _))
            {
                profileAccounts.Add(new OAuthIdentity(accountId, account.Name));
            }
        }
        // The desktop renderer selects __local__ for every API-key authenticated
        // session. Keep that shared presentation bucket synchronized as well; otherwise
        // the GUID buckets are correct on disk while PAT/API users still see only Recent.
        var localAccount = accounts.FirstOrDefault(account =>
                               !account.IsOfficialOAuth &&
                               !string.IsNullOrWhiteSpace(preferredAccountName) &&
                               account.Name.Equals(
                                   preferredAccountName,
                                   StringComparison.OrdinalIgnoreCase)) ??
                           accounts.FirstOrDefault(account => !account.IsOfficialOAuth);
        if (localAccount != null)
        {
            profileAccounts.Add(new OAuthIdentity(LocalProfileAccountId, localAccount.Name));
        }

        profileAccounts = profileAccounts
            .GroupBy(identity => identity.AccountId, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();

        if (profileAccounts.Count == 0)
        {
            return ChatSectionSyncResult.Empty();
        }

        var normalizedCodexHome = Path.GetFullPath(codexHome);
        var globalStatePath = Path.Combine(normalizedCodexHome, GlobalStateFileName);
        var globalStateSqlitePath = Path.Combine(normalizedCodexHome, GlobalStateSqliteFileName);
        var jsonExists = File.Exists(globalStatePath);
        var sqliteExists = File.Exists(globalStateSqlitePath);
        if (!jsonExists && !sqliteExists)
        {
            // A newly created profile has no sidebar state yet.  Once Codex writes
            // the file, the next LoadAccounts call will initialize the new bucket.
            return ChatSectionSyncResult.Empty(profileAccounts.Count);
        }

        var mutexAcquired = false;
        try
        {
            try
            {
                mutexAcquired = SyncMutex.WaitOne(TimeSpan.FromSeconds(5));
            }
            catch (AbandonedMutexException)
            {
                mutexAcquired = true;
            }

            if (!mutexAcquired)
            {
                return ChatSectionSyncResult.Empty(profileAccounts.Count);
            }

            var deletedThreadIds = SharedHistoryService.LoadDeletedThreadIds(normalizedCodexHome);
            var officialSnapshot = LoadOfficialSectionSnapshot(normalizedCodexHome);
            var availableThreadKeys = TryLoadLocalThreadKeys(normalizedCodexHome, out var localThreadKeys)
                ? localThreadKeys
                : null;
            var activeId = TryReadIdentity(new AccountRecord { CodexHome = normalizedCodexHome }, out var activeIdentity)
                ? activeIdentity.AccountId
                : LocalProfileAccountId;

            Dictionary<string, TemplateProfile>? jsonDiscoveredProfiles = null;
            var jsonResult = ChatSectionSyncResult.Empty(profileAccounts.Count);
            if (jsonExists)
            {
                jsonResult = SynchronizeJsonGlobalState(
                    globalStatePath,
                    profileAccounts,
                    preferredAccountName,
                    activeId,
                    deletedThreadIds,
                    officialSnapshot,
                    availableThreadKeys,
                    out jsonDiscoveredProfiles);
            }

            var sqliteResult = ChatSectionSyncResult.Empty(profileAccounts.Count);
            if (sqliteExists)
            {
                sqliteResult = SynchronizeSqliteGlobalState(
                    globalStateSqlitePath,
                    profileAccounts,
                    preferredAccountName,
                    activeId,
                    deletedThreadIds,
                    officialSnapshot,
                    availableThreadKeys,
                    jsonDiscoveredProfiles);
            }

            if (!jsonResult.Changed && !sqliteResult.Changed)
            {
                return new ChatSectionSyncResult(
                    profileAccounts.Count,
                    0,
                    0,
                    0,
                    false,
                    sqliteResult.TemplateAccountId ?? jsonResult.TemplateAccountId,
                    null);
            }

            return new ChatSectionSyncResult(
                profileAccounts.Count,
                jsonResult.UpdatedProfiles + sqliteResult.UpdatedProfiles,
                jsonResult.AddedSections + sqliteResult.AddedSections,
                jsonResult.AddedItems + sqliteResult.AddedItems,
                true,
                sqliteResult.TemplateAccountId ?? jsonResult.TemplateAccountId,
                sqliteResult.BackupPath ?? jsonResult.BackupPath)
            {
                ActiveProfileChanged = jsonResult.ActiveProfileChanged || sqliteResult.ActiveProfileChanged
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or SqliteException)
        {
            // Sidebar synchronization is best-effort.  A locked or partially-written
            // Codex state file must never stop account loading or gateway startup.
            ManagerLifecycleDiagnostics.WriteException(
                "chat-section-sync-failed",
                ex,
                $"accounts={profileAccounts.Count}");
            return ChatSectionSyncResult.Empty(profileAccounts.Count);
        }
        finally
        {
            if (mutexAcquired)
            {
                try
                {
                    SyncMutex.ReleaseMutex();
                }
                catch (ApplicationException)
                {
                    // The mutex can be abandoned while the manager is shutting down.
                }
            }
        }
    }

    private sealed record ProfileContainer(string Key, JsonObject Profiles, bool OwnerScoped);

    private static ChatSectionSyncResult SynchronizeJsonGlobalState(
        string globalStatePath,
        IReadOnlyList<OAuthIdentity> profileAccounts,
        string? preferredAccountName,
        string activeId,
        IReadOnlySet<string> deletedThreadIds,
        OfficialSectionSnapshot officialSnapshot,
        IReadOnlySet<string>? availableThreadKeys,
        out Dictionary<string, TemplateProfile>? discoveredProfiles)
    {
        discoveredProfiles = null;
        var (originalText, root) = ReadGlobalStateJsonWithRetry(globalStatePath);
        var containers = GetCompatibleProfileContainers(root);
        if (containers.Count == 0)
        {
            WriteUnsupportedSchemaDiagnosticOnce(globalStatePath);
            return ChatSectionSyncResult.Empty(profileAccounts.Count);
        }

        var originalRoot = root.DeepClone();
        var originalSignedOutLocalProfile = root[SignedOutOwnerScopeName] is JsonObject existingSignedOut &&
                                            existingSignedOut[ProfilesStateName] is JsonObject existingSignedOutProfiles
            ? existingSignedOutProfiles[LocalProfileAccountId]?.DeepClone()
            : null;
        var originalActiveProfiles = containers.Select(container =>
            container.Profiles[activeId]?.DeepClone()).ToList();

        var normalizedProfiles = new HashSet<JsonObject>();
        foreach (var container in containers)
        foreach (var target in profileAccounts)
        {
            if (container.Profiles[target.AccountId] is JsonObject existing &&
                MergeDuplicateLocalSections(existing))
            {
                normalizedProfiles.Add(existing);
            }
        }

        var profileByAccountId = containers
            .SelectMany(container => ReadProfiles(container.Profiles).Values)
            .GroupBy(profile => profile.AccountId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group
                    .OrderByDescending(profile => profile.Sections.Sum(section => section.ItemKeys.Count))
                    .ThenByDescending(profile => profile.Sections.Count)
                    .First(),
                StringComparer.OrdinalIgnoreCase);
        discoveredProfiles = profileByAccountId;

        var template = SelectTemplate(profileAccounts, profileByAccountId, preferredAccountName);
        if ((template == null || template.Sections.Count == 0) &&
            (!officialSnapshot.Available || officialSnapshot.Sections.Count == 0) &&
            normalizedProfiles.Count == 0)
        {
            return ChatSectionSyncResult.Empty(profileAccounts.Count);
        }

        // API-key and compatible-relay sessions authenticate with null ChatGPT owner in
        // Codex 26.1201+, which resolves to "electron-owner-atoms:signed-out" + "__local__".
        // Materialize that exact bucket when owner-scoped state is in use so a newly installed
        // relay user immediately sees all folders previously created under an official account.
        var hasLocalTarget = profileAccounts.Any(target =>
            target.AccountId.Equals(LocalProfileAccountId, StringComparison.OrdinalIgnoreCase));
        if (hasLocalTarget &&
            containers.Any(container => container.OwnerScoped) &&
            containers.All(container => !container.Key.Equals(SignedOutOwnerScopeName, StringComparison.Ordinal)))
        {
            if (root[SignedOutOwnerScopeName] is null)
            {
                var signedOutProfiles = new JsonObject();
                root[SignedOutOwnerScopeName] = new JsonObject
                {
                    [ProfilesStateName] = signedOutProfiles
                };
                containers.Add(new ProfileContainer(SignedOutOwnerScopeName, signedOutProfiles, OwnerScoped: true));
            }
            else if (root[SignedOutOwnerScopeName] is JsonObject signedOutObj &&
                     !signedOutObj.Any(pair =>
                         pair.Key.StartsWith("sidebar-custom-sections-v", StringComparison.Ordinal) &&
                         pair.Key != ProfilesStateName) &&
                     signedOutObj[ProfilesStateName] is null)
            {
                var signedOutProfiles = new JsonObject();
                signedOutObj[ProfilesStateName] = signedOutProfiles;
                containers.Add(new ProfileContainer(SignedOutOwnerScopeName, signedOutProfiles, OwnerScoped: true));
            }
        }

        var updatedProfiles = 0;
        var addedSections = 0;
        var addedItems = 0;
        foreach (var container in containers)
        foreach (var target in profileAccounts)
        {
            var canMaterializeMissingBucket =
                !container.OwnerScoped ||
                (container.Key.Equals(SignedOutOwnerScopeName, StringComparison.Ordinal) &&
                 target.AccountId.Equals(LocalProfileAccountId, StringComparison.OrdinalIgnoreCase));
            if (!canMaterializeMissingBucket && container.Profiles[target.AccountId] is not JsonObject)
            {
                continue;
            }

            var targetProfile = GetOrCreateProfile(container.Profiles, target.AccountId);
            var changed = normalizedProfiles.Contains(targetProfile);
            if (template != null && template.Sections.Count > 0)
            {
                changed |= MergeProfile(
                    targetProfile,
                    template,
                    deletedThreadIds,
                    availableThreadKeys,
                    ref addedSections,
                    ref addedItems);
            }
            if (officialSnapshot.Available)
            {
                changed |= ReconcileOfficialProfile(
                    targetProfile,
                    officialSnapshot,
                    deletedThreadIds,
                    ref addedSections,
                    ref addedItems);
            }
            if (changed)
            {
                updatedProfiles++;
            }
        }

        var projected = root.ToJsonString(CompactJson);
        if (JsonNode.DeepEquals(originalRoot, root))
        {
            return new ChatSectionSyncResult(
                profileAccounts.Count,
                0,
                0,
                0,
                false,
                template?.AccountId,
                null);
        }

        // Codex does not take our mutex. Avoid replacing a newer official write observed
        // while the projection was being computed. A later watcher pass can rebase it.
        if (!string.Equals(
                AtomicFilePersistence.ReadAllTextWithRetry(globalStatePath, Encoding.UTF8),
                originalText,
                StringComparison.Ordinal))
        {
            return ChatSectionSyncResult.Empty(profileAccounts.Count);
        }

        var backupPath = CreateBackup(globalStatePath);
        WriteTextAtomically(globalStatePath, projected);
        var currentSignedOutLocalProfile = root[SignedOutOwnerScopeName] is JsonObject updatedSignedOut &&
                                           updatedSignedOut[ProfilesStateName] is JsonObject updatedSignedOutProfiles
            ? updatedSignedOutProfiles[LocalProfileAccountId]
            : null;
        var activeProfileChanged = containers
            .Take(originalActiveProfiles.Count)
            .Where((container, index) =>
                !JsonNode.DeepEquals(originalActiveProfiles[index], container.Profiles[activeId]))
            .Any() ||
            (activeId.Equals(LocalProfileAccountId, StringComparison.OrdinalIgnoreCase) &&
             !JsonNode.DeepEquals(originalSignedOutLocalProfile, currentSignedOutLocalProfile));
        return new ChatSectionSyncResult(
            profileAccounts.Count,
            updatedProfiles,
            addedSections,
            addedItems,
            true,
            template?.AccountId,
            backupPath)
        {
            ActiveProfileChanged = activeProfileChanged
        };
    }

    private static ChatSectionSyncResult SynchronizeSqliteGlobalState(
        string sqlitePath,
        IReadOnlyList<OAuthIdentity> profileAccounts,
        string? preferredAccountName,
        string activeId,
        IReadOnlySet<string> deletedThreadIds,
        OfficialSectionSnapshot officialSnapshot,
        IReadOnlySet<string>? availableThreadKeys,
        Dictionary<string, TemplateProfile>? fallbackProfiles)
    {
        try
        {
            CodexCliService.EnsureSqliteProvider();
            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = sqlitePath,
                Mode = SqliteOpenMode.ReadWrite,
                Cache = SqliteCacheMode.Private,
                Pooling = false,
                DefaultTimeout = 2
            };
            using var connection = new SqliteConnection(builder.ToString());
            connection.Open();
            using (var busy = connection.CreateCommand())
            {
                busy.CommandText = "PRAGMA busy_timeout = 2000;";
                busy.ExecuteNonQuery();
            }

            if (!SqliteSettingsTableIsCompatible(connection))
            {
                return ChatSectionSyncResult.Empty(profileAccounts.Count);
            }

            var unsupportedScopes = new HashSet<string>(StringComparer.Ordinal);
            using (var checkUnsupported = connection.CreateCommand())
            {
                checkUnsupported.CommandText = """
                    SELECT DISTINCT scope
                    FROM settings
                    WHERE key LIKE 'sidebar-custom-sections-v%'
                      AND key <> $expectedKey;
                    """;
                checkUnsupported.Parameters.AddWithValue("$expectedKey", ProfilesStateName);
                using var reader = checkUnsupported.ExecuteReader();
                while (reader.Read())
                {
                    if (!reader.IsDBNull(0))
                    {
                        unsupportedScopes.Add(reader.GetString(0));
                    }
                }
            }

            var hasAnyOwnerScopeInDb = false;
            using (var checkOwners = connection.CreateCommand())
            {
                checkOwners.CommandText = "SELECT 1 FROM settings WHERE scope LIKE 'electron-owner-atoms:%' LIMIT 1;";
                hasAnyOwnerScopeInDb = checkOwners.ExecuteScalar() != null;
            }

            var containers = new List<ProfileContainer>();
            var originalByScope = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT scope, value
                    FROM settings
                    WHERE key = $key
                      AND (scope = $atomScope OR scope LIKE 'electron-owner-atoms:%');
                    """;
                cmd.Parameters.AddWithValue("$key", ProfilesStateName);
                cmd.Parameters.AddWithValue("$atomScope", AtomScopeName);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var scope = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                    var rawValue = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                    if (string.IsNullOrWhiteSpace(scope) || unsupportedScopes.Contains(scope))
                    {
                        continue;
                    }

                    JsonObject? parsedProfiles;
                    try
                    {
                        parsedProfiles = JsonNode.Parse(string.IsNullOrWhiteSpace(rawValue) ? "{}" : rawValue) as JsonObject;
                    }
                    catch (JsonException)
                    {
                        continue;
                    }

                    if (parsedProfiles == null || !IsValidProfilesMap(parsedProfiles))
                    {
                        continue;
                    }

                    originalByScope[scope] = parsedProfiles.DeepClone();
                    containers.Add(new ProfileContainer(
                        scope,
                        parsedProfiles,
                        OwnerScoped: !scope.Equals(AtomScopeName, StringComparison.Ordinal)));
                }
            }

            if (containers.Count == 0 && (fallbackProfiles == null || fallbackProfiles.Count == 0) &&
                (!officialSnapshot.Available || officialSnapshot.Sections.Count == 0))
            {
                return ChatSectionSyncResult.Empty(profileAccounts.Count);
            }

            var normalizedProfiles = new HashSet<JsonObject>();
            foreach (var container in containers)
            foreach (var target in profileAccounts)
            {
                if (container.Profiles[target.AccountId] is JsonObject existing &&
                    MergeDuplicateLocalSections(existing))
                {
                    normalizedProfiles.Add(existing);
                }
            }

            var allCandidateProfiles = containers
                .SelectMany(container => ReadProfiles(container.Profiles).Values)
                .ToList();
            if (fallbackProfiles != null)
            {
                allCandidateProfiles.AddRange(fallbackProfiles.Values);
            }

            var profileByAccountId = allCandidateProfiles
                .GroupBy(profile => profile.AccountId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    group => group.Key,
                    group => group
                        .OrderByDescending(profile => profile.Sections.Sum(section => section.ItemKeys.Count))
                        .ThenByDescending(profile => profile.Sections.Count)
                        .First(),
                    StringComparer.OrdinalIgnoreCase);

            var template = SelectTemplate(profileAccounts, profileByAccountId, preferredAccountName);
            if ((template == null || template.Sections.Count == 0) &&
                (!officialSnapshot.Available || officialSnapshot.Sections.Count == 0) &&
                normalizedProfiles.Count == 0)
            {
                return ChatSectionSyncResult.Empty(profileAccounts.Count);
            }

            var hasLocalTarget = profileAccounts.Any(target =>
                target.AccountId.Equals(LocalProfileAccountId, StringComparison.OrdinalIgnoreCase));
            if (hasLocalTarget &&
                (hasAnyOwnerScopeInDb || containers.Count == 0) &&
                !unsupportedScopes.Contains(SignedOutOwnerScopeName) &&
                containers.All(container => !container.Key.Equals(SignedOutOwnerScopeName, StringComparison.Ordinal)))
            {
                var signedOutProfiles = new JsonObject();
                originalByScope[SignedOutOwnerScopeName] = null;
                containers.Add(new ProfileContainer(SignedOutOwnerScopeName, signedOutProfiles, OwnerScoped: true));
            }

            var updatedProfiles = 0;
            var addedSections = 0;
            var addedItems = 0;
            foreach (var container in containers)
            foreach (var target in profileAccounts)
            {
                var canMaterializeMissingBucket =
                    !container.OwnerScoped ||
                    (container.Key.Equals(SignedOutOwnerScopeName, StringComparison.Ordinal) &&
                     target.AccountId.Equals(LocalProfileAccountId, StringComparison.OrdinalIgnoreCase));
                if (!canMaterializeMissingBucket && container.Profiles[target.AccountId] is not JsonObject)
                {
                    continue;
                }

                var targetProfile = GetOrCreateProfile(container.Profiles, target.AccountId);
                var changed = normalizedProfiles.Contains(targetProfile);
                if (template != null && template.Sections.Count > 0)
                {
                    changed |= MergeProfile(
                        targetProfile,
                        template,
                        deletedThreadIds,
                        availableThreadKeys,
                        ref addedSections,
                        ref addedItems);
                }
                if (officialSnapshot.Available)
                {
                    changed |= ReconcileOfficialProfile(
                        targetProfile,
                        officialSnapshot,
                        deletedThreadIds,
                        ref addedSections,
                        ref addedItems);
                }
                if (changed)
                {
                    updatedProfiles++;
                }
            }

            var changedScopes = containers
                .Where(container =>
                    !originalByScope.TryGetValue(container.Key, out var originalNode) ||
                    originalNode == null ||
                    !JsonNode.DeepEquals(originalNode, container.Profiles))
                .ToList();
            if (changedScopes.Count == 0)
            {
                return new ChatSectionSyncResult(
                    profileAccounts.Count,
                    0,
                    0,
                    0,
                    false,
                    template?.AccountId,
                    null);
            }

            var backupPath = CreateSqliteBackup(connection, sqlitePath);
            using (var transaction = connection.BeginTransaction())
            {
                using var upsert = connection.CreateCommand();
                upsert.Transaction = transaction;
                upsert.CommandText = """
                    INSERT INTO settings (scope, key, value)
                    VALUES ($scope, $key, $value)
                    ON CONFLICT(scope, key) DO UPDATE SET value = excluded.value;
                    """;
                var scopeParam = upsert.Parameters.Add("$scope", SqliteType.Text);
                upsert.Parameters.AddWithValue("$key", ProfilesStateName);
                var valueParam = upsert.Parameters.Add("$value", SqliteType.Text);
                foreach (var changedScope in changedScopes)
                {
                    scopeParam.Value = changedScope.Key;
                    valueParam.Value = changedScope.Profiles.ToJsonString(CompactJson);
                    upsert.ExecuteNonQuery();
                }
                transaction.Commit();
            }

            var activeProfileChanged = changedScopes.Any(container =>
            {
                var beforeActive = originalByScope.GetValueOrDefault(container.Key) is JsonObject beforeObj
                    ? beforeObj[activeId]
                    : null;
                return !JsonNode.DeepEquals(beforeActive, container.Profiles[activeId]);
            });
            return new ChatSectionSyncResult(
                profileAccounts.Count,
                updatedProfiles,
                addedSections,
                addedItems,
                true,
                template?.AccountId,
                backupPath)
            {
                ActiveProfileChanged = activeProfileChanged
            };
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            ManagerLifecycleDiagnostics.WriteException("chat-section-sqlite-sync-skipped", ex);
            return ChatSectionSyncResult.Empty(profileAccounts.Count);
        }
    }

    private static bool SqliteSettingsTableIsCompatible(SqliteConnection connection)
    {
        using var check = connection.CreateCommand();
        check.CommandText = "PRAGMA table_info(settings);";
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var reader = check.ExecuteReader();
        while (reader.Read())
        {
            if (!reader.IsDBNull(1))
            {
                cols.Add(reader.GetString(1));
            }
        }
        return cols.Contains("scope") && cols.Contains("key") && cols.Contains("value");
    }

    private static string CreateSqliteBackup(SqliteConnection source, string sqlitePath)
    {
        var suffix = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + "-" + Guid.NewGuid().ToString("N")[..6];
        var backupPath = sqlitePath + ".sidebar-sync-" + suffix + ".bak";
        var destBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = backupPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        };
        using (var destination = new SqliteConnection(destBuilder.ToString()))
        {
            destination.Open();
            source.BackupDatabase(destination);
        }
        PruneOldBackups(sqlitePath, MaxSidebarSyncBackups);
        return backupPath;
    }

    private static List<ProfileContainer> GetCompatibleProfileContainers(JsonObject root)
    {
        var result = new List<ProfileContainer>();
        foreach (var pair in root)
        {
            var ownerScoped = pair.Key.StartsWith(OwnerStatePrefix, StringComparison.Ordinal) &&
                              pair.Key.Length > OwnerStatePrefix.Length;
            if ((pair.Key == PersistedStateName || ownerScoped) &&
                pair.Value is JsonObject container &&
                TryGetCompatibleProfiles(container, out var profiles))
                result.Add(new ProfileContainer(pair.Key, profiles, ownerScoped));
        }
        return result;
    }

    private static bool TryGetCompatibleProfiles(JsonObject persisted, out JsonObject profiles)
    {
        profiles = null!;
        if (persisted.Any(pair => pair.Key.StartsWith("sidebar-custom-sections-v", StringComparison.Ordinal) &&
                                  pair.Key != ProfilesStateName) ||
            persisted[ProfilesStateName] is not JsonObject candidates ||
            !IsValidProfilesMap(candidates))
        {
            return false;
        }

        profiles = candidates;
        return true;
    }

    private static bool IsValidProfilesMap(JsonObject candidates)
    {
        foreach (var pair in candidates)
        {
            if (pair.Value is not JsonObject profile) return false;
            foreach (var name in new[] { SectionsStateName, SectionOrderStateName, CollapsedSectionIdsStateName })
                if (profile[name] != null && profile[name] is not JsonArray) return false;
            if (profile[SectionsStateName] is JsonArray sections && sections.Any(section =>
                    section is not JsonObject obj ||
                    obj[ItemKeysStateName] != null && obj[ItemKeysStateName] is not JsonArray ||
                    obj[HostSectionIdsStateName] != null && obj[HostSectionIdsStateName] is not JsonObject))
                return false;
        }
        return true;
    }

    private static bool MergeProfile(
        JsonObject targetProfile,
        TemplateProfile template,
        IReadOnlySet<string> deletedThreadIds,
        IReadOnlySet<string>? availableThreadKeys,
        ref int addedSections,
        ref int addedItems)
    {
        var targetSections = GetOrCreateArray(targetProfile, SectionsStateName);
        var targetByName = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in targetSections.OfType<JsonObject>())
        {
            var name = ReadString(node, "name");
            if (!string.IsNullOrWhiteSpace(name) && !targetByName.ContainsKey(name))
            {
                EnsureSectionId(node);
                targetByName[name] = node;
            }
        }

        var targetIds = new HashSet<string>(
            targetByName.Values.Select(section => ReadString(section, "id")),
            StringComparer.OrdinalIgnoreCase);
        var changed = false;
        foreach (var sourceSection in template.Sections)
        {
            var name = sourceSection.Name;
            if (!targetByName.TryGetValue(name, out var targetSection))
            {
                targetSection = sourceSection.Node.DeepClone()?.AsObject()
                                ?? new JsonObject();
                var id = NewSectionId(targetIds);
                targetSection["id"] = id;
                ReplaceItemKeys(targetSection, FilterItemKeys(
                    sourceSection.ItemKeys,
                    deletedThreadIds,
                    availableThreadKeys),
                    out var copiedItems);
                addedItems += copiedItems;
                targetSections.Add(targetSection);
                targetByName[name] = targetSection;
                targetIds.Add(id);
                addedSections++;
                changed = true;
            }
            else
            {
                EnsureSectionId(targetSection);
                var targetItems = GetOrCreateArray(targetSection, ItemKeysStateName);
                var before = targetItems.Count;
                var seen = new HashSet<string>(
                    targetItems.OfType<JsonValue>()
                        .Select(value => value.TryGetValue<string>(out var text) ? text : "")
                        .Where(text => !string.IsNullOrWhiteSpace(text)),
                    StringComparer.OrdinalIgnoreCase);
                foreach (var itemKey in FilterItemKeys(
                             sourceSection.ItemKeys,
                             deletedThreadIds,
                             availableThreadKeys))
                {
                    if (seen.Add(itemKey))
                    {
                        targetItems.Add(itemKey);
                    }
                }
                var copiedItems = targetItems.Count - before;
                if (copiedItems > 0)
                {
                    addedItems += copiedItems;
                    changed = true;
                }
            }

        }

        changed |= RewriteSectionOrder(
            targetProfile,
            template,
            targetByName);
        changed |= RewriteCollapsedSections(
            targetProfile,
            template,
            targetByName);

        var migratedHosts = GetOrCreateArray(targetProfile, "appServerMigratedHostIds");
        if (!migratedHosts.OfType<JsonValue>().Any(value =>
                value.TryGetValue<string>(out var host) &&
                host.Equals(LocalHostName, StringComparison.OrdinalIgnoreCase)))
        {
            migratedHosts.Add(LocalHostName);
            changed = true;
        }

        return changed;
    }

    private static OfficialSectionSnapshot LoadOfficialSectionSnapshot(string codexHome)
    {
        try
        {
            var history = new SharedHistoryService();
            var sectionSnapshot = history.LoadThreadSections(codexHome, out var available);
            if (!available) return OfficialSectionSnapshot.Unavailable;
            var sections = sectionSnapshot
                .Where(section => !section.IsPinned)
                .ToList();
            var threads = history.Load(codexHome, 10000)
                .Where(thread => Guid.TryParse(thread.Id, out _))
                .ToList();
            var assignmentByThreadId = threads
                .GroupBy(thread => thread.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    group => group.Key,
                    group =>
                    {
                        var thread = group.First();
                        return thread.Archived ? string.Empty : thread.SectionId;
                    },
                    StringComparer.OrdinalIgnoreCase);
            var orderBySection = history.LoadThreadSectionOrder(codexHome);
            var officialSections = new List<OfficialSection>(sections.Count);
            foreach (var section in sections)
            {
                var orderedThreadIds = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (orderBySection.TryGetValue(section.Id, out var storedOrder))
                {
                    foreach (var threadId in storedOrder)
                    {
                        if (assignmentByThreadId.TryGetValue(threadId, out var assignedSectionId) &&
                            assignedSectionId.Equals(section.Id, StringComparison.OrdinalIgnoreCase) &&
                            seen.Add(threadId))
                        {
                            orderedThreadIds.Add(threadId);
                        }
                    }
                }

                foreach (var thread in threads
                             .Where(thread => !thread.Archived &&
                                              thread.SectionId.Equals(
                                                  section.Id,
                                                  StringComparison.OrdinalIgnoreCase))
                             .OrderByDescending(thread => thread.UpdatedAt)
                             .ThenByDescending(thread => thread.Id, StringComparer.OrdinalIgnoreCase))
                {
                    if (seen.Add(thread.Id))
                    {
                        orderedThreadIds.Add(thread.Id);
                    }
                }

                officialSections.Add(new OfficialSection(
                    section.Id,
                    section.Name,
                    section.Appearance,
                    orderedThreadIds.Select(ToLocalThreadKey).ToList()));
            }

            return new OfficialSectionSnapshot(
                true,
                officialSections,
                assignmentByThreadId);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            // Directory-cache sharing must remain available even while Codex is replacing or
            // locking state_5.sqlite.  A later watcher pass will retry the authoritative merge.
            ManagerLifecycleDiagnostics.WriteException(
                "chat-section-official-snapshot-unavailable",
                ex);
            return OfficialSectionSnapshot.Unavailable;
        }
    }

    private static bool ReconcileOfficialProfile(
        JsonObject targetProfile,
        OfficialSectionSnapshot snapshot,
        IReadOnlySet<string> deletedThreadIds,
        ref int addedSections,
        ref int addedItems)
    {
        var targetSections = GetOrCreateArray(targetProfile, SectionsStateName);
        var targetIds = targetSections
            .OfType<JsonObject>()
            .Select(section => ReadString(section, "id"))
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var officialById = snapshot.Sections.ToDictionary(
            section => section.Id,
            StringComparer.OrdinalIgnoreCase);
        var targetByOfficialId = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        var targetByName = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var section in targetSections.OfType<JsonObject>())
        {
            EnsureSectionId(section);
            var name = ReadString(section, "name");
            if (!string.IsNullOrWhiteSpace(name) && !targetByName.ContainsKey(name))
            {
                targetByName[name] = section;
            }
            var officialId = ReadHostSectionId(section);
            if (!string.IsNullOrWhiteSpace(officialId) &&
                !targetByOfficialId.ContainsKey(officialId))
            {
                targetByOfficialId[officialId] = section;
            }
        }

        var changed = false;
        foreach (var official in snapshot.Sections)
        {
            if (!targetByOfficialId.TryGetValue(official.Id, out var targetSection) &&
                !targetByName.TryGetValue(official.Name, out targetSection))
            {
                var profileSectionId = NewSectionId(targetIds);
                targetSection = new JsonObject
                {
                    ["id"] = profileSectionId,
                    ["name"] = official.Name,
                    [HostSectionIdsStateName] = new JsonObject
                    {
                        [LocalHostName] = official.Id
                    },
                    [ItemKeysStateName] = new JsonArray(),
                    ["appearance"] = string.IsNullOrWhiteSpace(official.Appearance)
                        ? null
                        : official.Appearance
                };
                targetSections.Add(targetSection);
                targetByOfficialId[official.Id] = targetSection;
                targetByName[official.Name] = targetSection;
                addedSections++;
                changed = true;
            }

            changed |= SetString(targetSection, "name", official.Name);
            var hostSectionIds = GetOrCreateObject(targetSection, HostSectionIdsStateName);
            changed |= SetString(hostSectionIds, LocalHostName, official.Id);
            if (!string.IsNullOrWhiteSpace(official.Appearance))
            {
                changed |= SetString(targetSection, "appearance", official.Appearance);
            }
        }

        // A section removed through the official app-server must also disappear from every
        // OAuth presentation bucket.  Only mapped local sections are removed; account-specific
        // or future non-local sections are preserved.
        for (var index = targetSections.Count - 1; index >= 0; index--)
        {
            if (targetSections[index] is not JsonObject section)
            {
                continue;
            }
            var officialId = ReadHostSectionId(section);
            if (string.IsNullOrWhiteSpace(officialId) ||
                officialId.Equals(CodexAppServerClient.PinnedSectionId, StringComparison.OrdinalIgnoreCase) ||
                officialById.ContainsKey(officialId))
            {
                continue;
            }
            targetSections.RemoveAt(index);
            changed = true;
        }

        foreach (var targetSection in targetSections.OfType<JsonObject>())
        {
            var officialId = ReadHostSectionId(targetSection);
            if (string.IsNullOrWhiteSpace(officialId))
            {
                var name = ReadString(targetSection, "name");
                var match = snapshot.Sections.FirstOrDefault(section =>
                    section.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (match != null)
                {
                    officialId = match.Id;
                    changed |= SetString(
                        GetOrCreateObject(targetSection, HostSectionIdsStateName),
                        LocalHostName,
                        officialId);
                }
            }

            var desiredItems = !string.IsNullOrWhiteSpace(officialId) &&
                               officialById.TryGetValue(officialId, out var official)
                ? official.ItemKeys
                : [];
            changed |= ReconcileOfficialItemKeys(
                targetSection,
                officialId,
                desiredItems,
                snapshot.AssignmentByThreadId,
                deletedThreadIds,
                ref addedItems);
        }

        changed |= MergeDuplicateLocalSections(targetProfile);
        changed |= RemoveMissingSectionReferences(targetProfile, targetSections);
        changed |= EnsureEverySectionIsOrdered(targetProfile, targetSections);
        return changed;
    }

    // The renderer assigns a local task to just one section. Two presentation IDs
    // mapped to the same official section therefore render as one full and one empty
    // folder. Merge by the authoritative host/section ID, never by display name alone.
    private static bool MergeDuplicateLocalSections(JsonObject profile)
    {
        var sections = GetOrCreateArray(profile, SectionsStateName);
        var canonical = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var section in sections.OfType<JsonObject>().ToArray())
        {
            var officialId = ReadHostSectionId(section);
            if (string.IsNullOrWhiteSpace(officialId)) continue;
            if (!canonical.TryGetValue(officialId, out var kept))
            {
                canonical[officialId] = section;
                continue;
            }
            var hosts = GetOrCreateObject(section, HostSectionIdsStateName);
            var keptHosts = GetOrCreateObject(kept, HostSectionIdsStateName);
            // Distinct remote section mappings can carry different user intent.
            if (hosts.Any(pair => keptHosts.TryGetPropertyValue(pair.Key, out var existing) &&
                                  !JsonNode.DeepEquals(existing, pair.Value))) continue;
            foreach (var pair in hosts)
            {
                if (!keptHosts.ContainsKey(pair.Key)) keptHosts[pair.Key] = pair.Value?.DeepClone();
            }
            var keptItems = GetOrCreateArray(kept, ItemKeysStateName);
            foreach (var item in GetOrCreateArray(section, ItemKeysStateName))
            {
                if (!keptItems.Any(existing => JsonNode.DeepEquals(existing, item)))
                    keptItems.Add(item?.DeepClone());
            }
            aliases[ReadString(section, "id")] = ReadString(kept, "id");
            sections.Remove(section);
        }
        if (aliases.Count == 0) return false;
        foreach (var (key, prefix) in new[]
                 { (SectionOrderStateName, "custom:"), (CollapsedSectionIdsStateName, "") })
        {
            var values = GetOrCreateArray(profile, key);
            var replacement = new JsonArray();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in values)
            {
                if (node is not JsonValue value || !value.TryGetValue<string>(out var text))
                {
                    replacement.Add(node?.DeepClone());
                    continue;
                }
                if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    aliases.TryGetValue(text[prefix.Length..], out var id)) text = prefix + id;
                if (seen.Add(text)) replacement.Add(text);
            }
            profile[key] = replacement;
        }
        return true;
    }

    private static bool ReconcileOfficialItemKeys(
        JsonObject targetSection,
        string officialSectionId,
        IReadOnlyList<string> desiredOfficialItems,
        IReadOnlyDictionary<string, string> assignmentByThreadId,
        IReadOnlySet<string> deletedThreadIds,
        ref int addedItems)
    {
        var currentArray = GetOrCreateArray(targetSection, ItemKeysStateName);
        var current = currentArray
            .OfType<JsonValue>()
            .Select(value => value.TryGetValue<string>(out var key) ? key : string.Empty)
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .ToList();
        var desired = new List<string>(current.Count + desiredOfficialItems.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var itemKey in current)
        {
            if (deletedThreadIds.Any(id => itemKey.Contains(id, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            if (TryReadLocalThreadId(itemKey, out var threadId) &&
                assignmentByThreadId.ContainsKey(threadId))
            {
                // Every known local thread is re-added below only to its authoritative section.
                continue;
            }
            if (seen.Add(itemKey))
            {
                desired.Add(itemKey);
            }
        }

        foreach (var itemKey in desiredOfficialItems)
        {
            if (!TryReadLocalThreadId(itemKey, out var threadId) ||
                !assignmentByThreadId.TryGetValue(threadId, out var assignedSectionId) ||
                !assignedSectionId.Equals(officialSectionId, StringComparison.OrdinalIgnoreCase) ||
                !seen.Add(itemKey))
            {
                continue;
            }
            desired.Add(itemKey);
        }

        if (current.SequenceEqual(desired, StringComparer.Ordinal))
        {
            return false;
        }

        var currentSet = current.ToHashSet(StringComparer.OrdinalIgnoreCase);
        addedItems += desired.Count(item => !currentSet.Contains(item));
        currentArray.Clear();
        foreach (var itemKey in desired)
        {
            currentArray.Add(itemKey);
        }
        return true;
    }

    private static bool RemoveMissingSectionReferences(
        JsonObject targetProfile,
        JsonArray targetSections)
    {
        var validIds = targetSections
            .OfType<JsonObject>()
            .Select(section => ReadString(section, "id"))
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var changed = false;
        var collapsed = GetOrCreateArray(targetProfile, CollapsedSectionIdsStateName);
        for (var index = collapsed.Count - 1; index >= 0; index--)
        {
            if (collapsed[index] is JsonValue value &&
                value.TryGetValue<string>(out var id) &&
                !validIds.Contains(id))
            {
                collapsed.RemoveAt(index);
                changed = true;
            }
        }

        var order = GetOrCreateArray(targetProfile, SectionOrderStateName);
        for (var index = order.Count - 1; index >= 0; index--)
        {
            if (order[index] is not JsonValue value ||
                !value.TryGetValue<string>(out var key) ||
                !key.StartsWith("custom:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (!validIds.Contains(key["custom:".Length..]))
            {
                order.RemoveAt(index);
                changed = true;
            }
        }
        return changed;
    }

    private static bool EnsureEverySectionIsOrdered(
        JsonObject targetProfile,
        JsonArray targetSections)
    {
        var order = GetOrCreateArray(targetProfile, SectionOrderStateName);
        var seen = order
            .OfType<JsonValue>()
            .Select(value => value.TryGetValue<string>(out var key) ? key : string.Empty)
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var changed = false;
        foreach (var section in targetSections.OfType<JsonObject>())
        {
            var id = ReadString(section, "id");
            var key = "custom:" + id;
            if (!string.IsNullOrWhiteSpace(id) && seen.Add(key))
            {
                order.Add(key);
                changed = true;
            }
        }
        return changed;
    }

    private static string ReadHostSectionId(JsonObject section)
    {
        return section[HostSectionIdsStateName] is JsonObject hostSectionIds
            ? ReadString(hostSectionIds, LocalHostName)
            : string.Empty;
    }

    private static bool SetString(JsonObject target, string propertyName, string value)
    {
        if (ReadString(target, propertyName).Equals(value, StringComparison.Ordinal))
        {
            return false;
        }
        target[propertyName] = value;
        return true;
    }

    private static string ToLocalThreadKey(string threadId) => LocalThreadKeyPrefix + threadId;

    private static bool TryReadLocalThreadId(string itemKey, out string threadId)
    {
        threadId = string.Empty;
        if (!itemKey.StartsWith(LocalThreadKeyPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var candidate = itemKey[LocalThreadKeyPrefix.Length..];
        if (!Guid.TryParse(candidate, out var parsed))
        {
            return false;
        }
        threadId = parsed.ToString("D");
        return true;
    }

    private static bool RewriteSectionOrder(
        JsonObject targetProfile,
        TemplateProfile template,
        IReadOnlyDictionary<string, JsonObject> targetByName)
    {
        var existingOrder = GetOrCreateArray(targetProfile, SectionOrderStateName);
        var desired = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sourceKey in template.Order)
        {
            var sourceId = sourceKey.StartsWith("custom:", StringComparison.OrdinalIgnoreCase)
                ? sourceKey["custom:".Length..]
                : sourceKey;
            if (!template.NameById.TryGetValue(sourceId, out var name) ||
                !targetByName.TryGetValue(name, out var targetSection))
            {
                continue;
            }
            var targetId = ReadString(targetSection, "id");
            var targetKey = "custom:" + targetId;
            if (!string.IsNullOrWhiteSpace(targetId) && seen.Add(targetKey))
            {
                desired.Add(targetKey);
            }
        }

        foreach (var sourceSection in template.Sections)
        {
            if (!targetByName.TryGetValue(sourceSection.Name, out var targetSection))
            {
                continue;
            }
            var targetId = ReadString(targetSection, "id");
            var targetKey = "custom:" + targetId;
            if (!string.IsNullOrWhiteSpace(targetId) && seen.Add(targetKey))
            {
                desired.Add(targetKey);
            }
        }

        foreach (var node in existingOrder)
        {
            if (node is JsonValue value && value.TryGetValue<string>(out var key) &&
                !string.IsNullOrWhiteSpace(key) && seen.Add(key))
            {
                desired.Add(key);
            }
        }

        var current = existingOrder
            .OfType<JsonValue>()
            .Select(value => value.TryGetValue<string>(out var key) ? key : "")
            .ToList();
        if (current.SequenceEqual(desired, StringComparer.Ordinal))
        {
            return false;
        }
        existingOrder.Clear();
        foreach (var key in desired)
        {
            existingOrder.Add(key);
        }
        return true;
    }

    private static bool RewriteCollapsedSections(
        JsonObject targetProfile,
        TemplateProfile template,
        IReadOnlyDictionary<string, JsonObject> targetByName)
    {
        var collapsed = GetOrCreateArray(targetProfile, CollapsedSectionIdsStateName);
        var sourceCollapsed = template.CollapsedIds;
        var desired = new List<string>();
        var desiredSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sourceSection in template.Sections)
        {
            if (!sourceCollapsed.Contains(sourceSection.Id) ||
                !targetByName.TryGetValue(sourceSection.Name, out var targetSection))
            {
                continue;
            }
            var targetId = ReadString(targetSection, "id");
            if (!string.IsNullOrWhiteSpace(targetId) && desiredSet.Add(targetId))
            {
                desired.Add(targetId);
            }
        }

        var targetNames = new HashSet<string>(template.Sections.Select(section => section.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var node in collapsed)
        {
            if (node is not JsonValue value || !value.TryGetValue<string>(out var id))
            {
                continue;
            }
            var targetSection = targetByName.Values.FirstOrDefault(section =>
                ReadString(section, "id").Equals(id, StringComparison.OrdinalIgnoreCase));
            if (targetSection != null &&
                !targetNames.Contains(ReadString(targetSection, "name")) &&
                desiredSet.Add(id))
            {
                desired.Add(id);
            }
        }

        var current = collapsed
            .OfType<JsonValue>()
            .Select(value => value.TryGetValue<string>(out var id) ? id : "")
            .ToList();
        if (current.SequenceEqual(desired, StringComparer.Ordinal))
        {
            return false;
        }
        collapsed.Clear();
        foreach (var id in desired)
        {
            collapsed.Add(id);
        }
        return true;
    }

    private static List<string> FilterItemKeys(
        IEnumerable<string> itemKeys,
        IReadOnlySet<string> deletedThreadIds,
        IReadOnlySet<string>? availableThreadKeys = null)
    {
        return itemKeys
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Where(key => key.StartsWith("codex:thread:local:", StringComparison.OrdinalIgnoreCase))
            .Where(key => availableThreadKeys == null || availableThreadKeys.Contains(key))
            .Where(key => !deletedThreadIds.Any(id =>
                key.Contains(id, StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void ReplaceItemKeys(
        JsonObject section,
        IReadOnlyList<string> itemKeys,
        out int copiedItems)
    {
        var array = new JsonArray();
        foreach (var itemKey in itemKeys)
        {
            array.Add(itemKey);
        }
        section[ItemKeysStateName] = array;
        copiedItems = itemKeys.Count;
    }

    private static string NewSectionId(ISet<string> existingIds)
    {
        string id;
        do
        {
            id = Guid.NewGuid().ToString("D");
        }
        while (!existingIds.Add(id));
        return id;
    }

    private static void EnsureSectionId(JsonObject section)
    {
        if (!Guid.TryParse(ReadString(section, "id"), out _))
        {
            section["id"] = Guid.NewGuid().ToString("D");
        }
    }

    private static TemplateProfile? SelectTemplate(
        IReadOnlyList<OAuthIdentity> oauthAccounts,
        IReadOnlyDictionary<string, TemplateProfile> profiles,
        string? preferredAccountName)
    {
        var preferred = oauthAccounts.FirstOrDefault(account =>
            !string.IsNullOrWhiteSpace(preferredAccountName) &&
            account.Name.Equals(preferredAccountName, StringComparison.OrdinalIgnoreCase));
        if (preferred != null && profiles.TryGetValue(preferred.AccountId, out var preferredProfile) &&
            preferredProfile.Sections.Count > 0)
        {
            return preferredProfile;
        }

        return profiles.Values
            .Where(profile => profile.Sections.Any())
            // Prefer the populated profile, not merely the one with the most
            // headings.  Older accounts can retain one-off test folders while
            // the active template contains the real classified conversations.
            .OrderByDescending(profile => profile.Sections.Sum(section => section.ItemKeys.Count))
            .ThenByDescending(profile => profile.Sections.Count)
            .ThenBy(profile => profile.AccountId, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    private static Dictionary<string, TemplateProfile> ReadProfiles(JsonObject profiles)
    {
        var result = new Dictionary<string, TemplateProfile>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in profiles)
        {
            if (property.Value is not JsonObject profileState ||
                !Guid.TryParse(property.Key, out _) &&
                !property.Key.Equals(LocalProfileAccountId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var sections = new List<TemplateSection>();
            if (profileState[SectionsStateName] is JsonArray sectionArray)
            {
                foreach (var node in sectionArray.OfType<JsonObject>())
                {
                    var id = ReadString(node, "id");
                    var name = ReadString(node, "name");
                    if (!Guid.TryParse(id, out _) || string.IsNullOrWhiteSpace(name))
                    {
                        continue;
                    }
                    var items = node[ItemKeysStateName] is JsonArray itemArray
                        ? itemArray.OfType<JsonValue>()
                            .Select(value => value.TryGetValue<string>(out var item) ? item : "")
                            .Where(item => !string.IsNullOrWhiteSpace(item))
                            .ToList()
                        : [];
                    sections.Add(new TemplateSection(id, name, node, items));
                }
            }

            var collapsed = profileState[CollapsedSectionIdsStateName] is JsonArray collapsedArray
                ? collapsedArray.OfType<JsonValue>()
                    .Select(value => value.TryGetValue<string>(out var id) ? id : "")
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var order = profileState[SectionOrderStateName] is JsonArray orderArray
                ? orderArray.OfType<JsonValue>()
                    .Select(value => value.TryGetValue<string>(out var key) ? key : "")
                    .Where(key => !string.IsNullOrWhiteSpace(key))
                    .ToList()
                : [];
            var nameById = sections.ToDictionary(section => section.Id, section => section.Name, StringComparer.OrdinalIgnoreCase);
            result[property.Key] = new TemplateProfile(property.Key, sections, collapsed, order, nameById);
        }
        return result;
    }

    private static JsonObject GetOrCreateProfile(JsonObject profiles, string accountId)
    {
        if (profiles[accountId] is JsonObject existing)
        {
            return existing;
        }

        var profile = new JsonObject
        {
            [SectionsStateName] = new JsonArray(),
            [CollapsedSectionIdsStateName] = new JsonArray(),
            [SectionOrderStateName] = new JsonArray(),
            ["appServerLegacySectionIds"] = new JsonArray(),
            ["appServerMigratedHostIds"] = new JsonArray(LocalHostName)
        };
        profiles[accountId] = profile;
        return profile;
    }

    private static JsonObject GetOrCreateObject(JsonObject parent, string name)
    {
        if (parent[name] is JsonObject existing)
        {
            return existing;
        }
        var created = new JsonObject();
        parent[name] = created;
        return created;
    }

    private static JsonArray GetOrCreateArray(JsonObject parent, string name)
    {
        if (parent[name] is JsonArray existing)
        {
            return existing;
        }
        var created = new JsonArray();
        parent[name] = created;
        return created;
    }

    private static string ReadString(JsonObject obj, string propertyName)
    {
        return obj[propertyName] is JsonValue value &&
               value.TryGetValue<string>(out var text)
            ? text ?? ""
            : "";
    }

    private static bool TryReadIdentity(AccountRecord account, out OAuthIdentity identity)
    {
        identity = default!;
        var path = Path.Combine(Path.GetFullPath(account.CodexHome), "auth.json");
        if (!File.Exists(path))
        {
            return false;
        }
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(input);
            if (!document.RootElement.TryGetProperty("tokens", out var tokens) ||
                tokens.ValueKind != JsonValueKind.Object ||
                !tokens.TryGetProperty("account_id", out var accountIdNode) ||
                accountIdNode.ValueKind != JsonValueKind.String ||
                !Guid.TryParse(accountIdNode.GetString(), out var accountId))
            {
                return false;
            }
            identity = new OAuthIdentity(accountId.ToString("D"), account.Name);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private const int MaxSidebarSyncBackups = 10;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Length, DateTime LastWriteUtc)>
        ReportedUnsupportedSchemaStamps = new(StringComparer.OrdinalIgnoreCase);

    private static void WriteUnsupportedSchemaDiagnosticOnce(string globalStatePath)
    {
        try
        {
            var info = new FileInfo(globalStatePath);
            var stamp = (info.Length, info.LastWriteTimeUtc);
            if (ReportedUnsupportedSchemaStamps.TryGetValue(globalStatePath, out var last) &&
                last == stamp)
            {
                return;
            }
            // Only log when the file size changes materially or on first observation, avoiding
            // tens of thousands of duplicate entries when no custom sidebar sections exist.
            var firstForPath = !ReportedUnsupportedSchemaStamps.ContainsKey(globalStatePath);
            ReportedUnsupportedSchemaStamps[globalStatePath] = stamp;
            if (!firstForPath)
            {
                return;
            }
        }
        catch
        {
        }

        ManagerLifecycleDiagnostics.Write(
            "chat-section-sync-unsupported-schema",
            "Official sidebar schema is absent or changed; no state was overwritten.");
    }

    private static (string OriginalText, JsonObject Root) ReadGlobalStateJsonWithRetry(string path)
    {
        Exception? lastError = null;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var raw = AtomicFilePersistence.ReadAllTextWithRetry(path, Encoding.UTF8);
            if (raw.Length > 0 && raw[0] == '\0')
            {
                lastError = new InvalidOperationException("Codex 全局状态正在写入中。");
                if (attempt < 3)
                {
                    Thread.Sleep(45 * (attempt + 1));
                    continue;
                }
                throw lastError;
            }

            try
            {
                var parsed = JsonNode.Parse(string.IsNullOrWhiteSpace(raw) ? "{}" : raw) as JsonObject
                             ?? throw new InvalidOperationException("Codex 全局状态 JSON 格式无效。");
                return (raw, parsed);
            }
            catch (JsonException ex) when (attempt < 3)
            {
                // Electron non-atomic truncation/write in flight; wait briefly and re-read.
                lastError = ex;
                Thread.Sleep(45 * (attempt + 1));
            }
        }

        throw lastError ?? new InvalidOperationException("Codex 全局状态 JSON 格式无效。");
    }

    private static string CreateBackup(string path)
    {
        var suffix = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + "-" + Guid.NewGuid().ToString("N")[..6];
        var backupPath = path + ".sidebar-sync-" + suffix + ".bak";
        File.Copy(path, backupPath, overwrite: true);
        PruneOldBackups(path, MaxSidebarSyncBackups);
        return backupPath;
    }

    private static void PruneOldBackups(string path, int keepNewest)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            {
                return;
            }
            var pattern = Path.GetFileName(path) + ".sidebar-sync-*.bak";
            var oldBackups = new DirectoryInfo(directory)
                .GetFiles(pattern)
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ThenByDescending(file => file.Name, StringComparer.Ordinal)
                .Skip(Math.Max(1, keepNewest));
            foreach (var stale in oldBackups)
            {
                try { stale.Delete(); } catch { }
            }
        }
        catch
        {
            // Best-effort cleanup must never block sidebar synchronization.
        }
    }

    private static void WriteTextAtomically(string path, string text)
    {
        AtomicFilePersistence.WriteAllText(path, text);
    }

    private static bool TryLoadLocalThreadKeys(
        string codexHome,
        out IReadOnlySet<string> keys)
    {
        keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(Path.Combine(codexHome, "state_5.sqlite"))) return false;
            var history = new SharedHistoryService();
            foreach (var thread in history.Load(codexHome, 10000))
            {
                if (!string.IsNullOrWhiteSpace(thread.Id))
                {
                    ((HashSet<string>)keys).Add(ToLocalThreadKey(thread.Id));
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                   JsonException or InvalidOperationException)
        {
            ManagerLifecycleDiagnostics.WriteException(
                "chat-section-local-thread-snapshot-unavailable",
                ex,
                "existing_categories_preserved=true");
            keys = null!;
            return false;
        }
    }

    internal static void Validate()
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-section-sync-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var templateId = Guid.NewGuid();
            var targetId = Guid.NewGuid();
            var patTargetId = Guid.NewGuid();
            var templateHome = Path.Combine(root, "template");
            var targetHome = Path.Combine(root, "target");
            var patTargetHome = Path.Combine(root, "pat-target");
            Directory.CreateDirectory(templateHome);
            Directory.CreateDirectory(targetHome);
            Directory.CreateDirectory(patTargetHome);
            WriteOAuthAuth(templateHome, templateId);
            WriteOAuthAuth(targetHome, targetId);
            var globalState = new JsonObject
            {
                [PersistedStateName] = new JsonObject
                {
                    [ProfilesStateName] = new JsonObject
                    {
                        [templateId.ToString("D")] = new JsonObject
                        {
                            [SectionsStateName] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["id"] = Guid.NewGuid().ToString("D"),
                                    ["name"] = "Codex Account Manager",
                                    [ItemKeysStateName] = new JsonArray("codex:thread:local:" + Guid.NewGuid().ToString("D"))
                                }
                            },
                            [CollapsedSectionIdsStateName] = new JsonArray(),
                            [SectionOrderStateName] = new JsonArray()
                        }
                    }
                }
            };
            var globalPath = Path.Combine(root, GlobalStateFileName);
            File.WriteAllText(globalPath, globalState.ToJsonString(CompactJson), Encoding.UTF8);
            var accounts = new List<AccountRecord>
            {
                new() { Name = "template", CodexHome = templateHome, AuthKind = AccountAuthKind.OfficialOAuth },
                new() { Name = "target", CodexHome = targetHome, AuthKind = AccountAuthKind.OfficialOAuth },
                new() { Name = "pat-target", CodexHome = patTargetHome, AuthKind = AccountAuthKind.AccessToken }
            };
            var patAccountKey = QuotaAccountIdentity.CreateKey(accounts[2]);
            var identityStore = new PatGatewayAccountIdentityStore(root);
            if (!identityStore.Record(patAccountKey, patTargetId.ToString("D")) ||
                !new PatGatewayAccountIdentityStore(root).Load().TryGetValue(
                    patAccountKey,
                    out var persistedPatId) ||
                !persistedPatId.Equals(patTargetId.ToString("D"), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "PAT whoami identity cache did not survive a Manager/gateway restart.");
            }
            var result = Synchronize(accounts, root, "template", root);
            if (!result.Changed || result.UpdatedProfiles < 3 || result.AddedSections < 3 ||
                !File.Exists(result.BackupPath ?? ""))
            {
                throw new InvalidOperationException("聊天目录同步自测未写入目标 OAuth 桶。");
            }
            var verify = JsonNode.Parse(File.ReadAllText(globalPath))!.AsObject();
            var target = verify[PersistedStateName]![ProfilesStateName]![targetId.ToString("D")]!.AsObject();
            var patTarget = verify[PersistedStateName]![ProfilesStateName]![patTargetId.ToString("D")]!.AsObject();
            var localTarget = verify[PersistedStateName]![ProfilesStateName]![LocalProfileAccountId]!.AsObject();
            if (target[SectionsStateName]!.AsArray().Count != 1 ||
                target[SectionsStateName]!.AsArray()[0]! ["name"]!.GetValue<string>() != "Codex Account Manager" ||
                patTarget[SectionsStateName]!.AsArray().Count != 1 ||
                patTarget[SectionsStateName]!.AsArray()[0]! ["name"]!.GetValue<string>() != "Codex Account Manager" ||
                localTarget[SectionsStateName]!.AsArray().Count != 1 ||
                localTarget[SectionsStateName]!.AsArray()[0]! ["name"]!.GetValue<string>() != "Codex Account Manager")
            {
                throw new InvalidOperationException("OAuth/PAT/API 本地聊天目录同步自测的目标目录缺失。");
            }
            var second = Synchronize(accounts, root, "template", root);
            if (second.Changed)
            {
                throw new InvalidOperationException("聊天目录同步自测不是幂等的。");
            }

            // Pretty printing and unknown official fields must not create a restart loop.
            var pretty = JsonNode.Parse(File.ReadAllText(globalPath))!.AsObject();
            pretty["future-official-field"] = new JsonObject { ["preserved"] = true };
            var prettyText = pretty.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(globalPath, prettyText);
            if (Synchronize(accounts, root, "template", root).Changed || File.ReadAllText(globalPath) != prettyText)
                throw new InvalidOperationException("Sidebar formatting/unknown fields triggered a rewrite.");

            var future = (JsonObject)pretty.DeepClone();
            future[PersistedStateName]!["sidebar-custom-sections-v4"] = new JsonObject();
            var futureText = future.ToJsonString();
            File.WriteAllText(globalPath, futureText);
            if (Synchronize(accounts, root, "template", root).Changed || File.ReadAllText(globalPath) != futureText)
                throw new InvalidOperationException("Unknown sidebar schema was overwritten.");
            var invalid = (JsonObject)pretty.DeepClone();
            invalid[PersistedStateName]![ProfilesStateName]![templateId.ToString("D")]![SectionsStateName] = new JsonObject();
            var invalidText = invalid.ToJsonString();
            File.WriteAllText(globalPath, invalidText);
            if (Synchronize(accounts, root, "template", root).Changed || File.ReadAllText(globalPath) != invalidText)
                throw new InvalidOperationException("Changed official section shape was overwritten.");

            ValidateOwnerContainers(root, accounts, templateId.ToString("D"), targetId.ToString("D"));
            ValidateSqliteGlobalStateForRelayInstall(root, templateId.ToString("D"));
            ValidateOfficialMembershipProjection();
            ValidateDuplicateLocalSections();
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // Best-effort cleanup for the temporary self-test directory.
            }
        }
    }

    private static void ValidateSqliteGlobalStateForRelayInstall(string root, string existingOfficialGuid)
    {
        var sqliteHome = Path.Combine(root, "sqlite-relay-install");
        var relayHome = Path.Combine(root, "relay-only-account");
        Directory.CreateDirectory(sqliteHome);
        Directory.CreateDirectory(relayHome);

        var sqlitePath = Path.Combine(sqliteHome, GlobalStateSqliteFileName);
        var sectionId = Guid.NewGuid().ToString("D");
        var threadKey = ToLocalThreadKey(Guid.NewGuid().ToString("D"));
        var ownerScope = OwnerStatePrefix + "ee0a8e487dbb61c680469f8f1bc10901d1393145fef4dbe93212c899f6c99ba9";
        var preExistingProfiles = new JsonObject
        {
            [existingOfficialGuid] = new JsonObject
            {
                [SectionsStateName] = new JsonArray(new JsonObject
                {
                    ["id"] = sectionId,
                    ["name"] = "原有项目分类",
                    [ItemKeysStateName] = new JsonArray(threadKey)
                }),
                [SectionOrderStateName] = new JsonArray("custom:" + sectionId),
                [CollapsedSectionIdsStateName] = new JsonArray()
            }
        };

        CodexCliService.EnsureSqliteProvider();
        using (var db = new SqliteConnection("Data Source=" + sqlitePath))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE settings (
                    scope TEXT NOT NULL,
                    key TEXT NOT NULL,
                    value TEXT NOT NULL,
                    PRIMARY KEY (scope, key)
                ) WITHOUT ROWID;
                INSERT INTO settings (scope, key, value) VALUES ($ownerScope, $profilesKey, $profilesJson);
                INSERT INTO settings (scope, key, value) VALUES ('electron-owner-atoms:signed-out', 'flat-project-sidebar-preferences-v1', '{"mode":"project"}');
                """;
            cmd.Parameters.AddWithValue("$ownerScope", ownerScope);
            cmd.Parameters.AddWithValue("$profilesKey", ProfilesStateName);
            cmd.Parameters.AddWithValue("$profilesJson", preExistingProfiles.ToJsonString(CompactJson));
            cmd.ExecuteNonQuery();
        }

        // Simulate a brand-new CAM user who has ONLY added a compatible API relay account
        // (zero OfficialOAuth accounts registered in CAM).
        var relayOnlyAccounts = new List<AccountRecord>
        {
            new()
            {
                Name = "中转站账号",
                CodexHome = relayHome,
                AuthKind = AccountAuthKind.CompatibleApi,
                ApiBaseUrl = "https://relay.example.invalid/v1",
                ApiModel = "gpt-5.4"
            }
        };

        var first = Synchronize(relayOnlyAccounts, sqliteHome, "中转站账号", sqliteHome);
        if (!first.Changed || !first.ActiveProfileChanged || first.AddedSections < 1 || first.AddedItems < 1)
        {
            throw new InvalidOperationException("Relay-only install did not synchronize SQLite custom chat sections into signed-out/__local__.");
        }

        using (var verifyDb = new SqliteConnection("Data Source=" + sqlitePath))
        {
            verifyDb.Open();
            using var readSignedOut = verifyDb.CreateCommand();
            readSignedOut.CommandText = "SELECT value FROM settings WHERE scope = $scope AND key = $key;";
            readSignedOut.Parameters.AddWithValue("$scope", SignedOutOwnerScopeName);
            readSignedOut.Parameters.AddWithValue("$key", ProfilesStateName);
            var signedOutJson = Convert.ToString(readSignedOut.ExecuteScalar()) ?? "";
            var signedOutProfiles = JsonNode.Parse(signedOutJson)?.AsObject()
                ?? throw new InvalidOperationException("Signed-out SQLite profile map missing.");
            var localProfile = signedOutProfiles[LocalProfileAccountId]?.AsObject()
                ?? throw new InvalidOperationException("Signed-out __local__ profile missing in SQLite global state.");
            var sections = localProfile[SectionsStateName]?.AsArray();
            if (sections == null || sections.Count != 1 ||
                sections[0]?["name"]?.GetValue<string>() != "原有项目分类" ||
                sections[0]?[ItemKeysStateName]?.AsArray().SingleOrDefault()?.GetValue<string>() != threadKey)
            {
                throw new InvalidOperationException("Signed-out __local__ SQLite profile lost pre-install official folder or thread item.");
            }

            using var readOriginalOwner = verifyDb.CreateCommand();
            readOriginalOwner.CommandText = "SELECT value FROM settings WHERE scope = $scope AND key = $key;";
            readOriginalOwner.Parameters.AddWithValue("$scope", ownerScope);
            readOriginalOwner.Parameters.AddWithValue("$key", ProfilesStateName);
            var originalOwnerProfiles = JsonNode.Parse(Convert.ToString(readOriginalOwner.ExecuteScalar())!)!.AsObject();
            if (originalOwnerProfiles.ContainsKey(LocalProfileAccountId))
            {
                throw new InvalidOperationException("Original OAuth owner SQLite bucket was polluted with __local__.");
            }
        }

        if (Synchronize(relayOnlyAccounts, sqliteHome, "中转站账号", sqliteHome).Changed)
        {
            throw new InvalidOperationException("SQLite relay-only chat section sync is not idempotent.");
        }
    }

    private static void ValidateOwnerContainers(
        string home, IReadOnlyList<AccountRecord> accounts, string templateId, string targetId)
    {
        var sectionId = Guid.NewGuid().ToString("D");
        var itemKey = ToLocalThreadKey(Guid.NewGuid().ToString("D"));
        var source = new JsonObject
        {
            [SectionsStateName] = new JsonArray(new JsonObject
            {
                ["id"] = sectionId, ["name"] = "Restored",
                [HostSectionIdsStateName] = new JsonObject { [LocalHostName] = Guid.NewGuid().ToString("D") },
                [ItemKeysStateName] = new JsonArray(itemKey)
            }),
            [SectionOrderStateName] = new JsonArray("custom:" + sectionId),
            [CollapsedSectionIdsStateName] = new JsonArray(sectionId),
            ["identity"] = "source-only"
        };
        var state = new JsonObject
        {
            [OwnerStatePrefix + "aaa"] = new JsonObject
            {
                ["identity"] = "owner-a", ["settings"] = "dark",
                [ProfilesStateName] = new JsonObject { [templateId] = source }
            },
            [OwnerStatePrefix + "bbb"] = new JsonObject
            {
                ["identity"] = "owner-b", ["settings"] = "light",
                [ProfilesStateName] = new JsonObject
                {
                    [targetId] = new JsonObject { ["identity"] = "target-only" },
                    [LocalProfileAccountId] = new JsonObject()
                }
            },
            [OwnerStatePrefix + "empty"] = new JsonObject { ["identity"] = "no-sidebar" },
            [OwnerStatePrefix + "future"] = new JsonObject
            {
                [ProfilesStateName] = new JsonObject { [targetId] = new JsonObject() },
                ["sidebar-custom-sections-v4"] = new JsonObject()
            },
            [OwnerStatePrefix + "invalid"] = new JsonObject
            {
                [ProfilesStateName] = new JsonObject { [targetId] = new JsonObject { [SectionsStateName] = 42 } }
            }
        };
        var path = Path.Combine(home, GlobalStateFileName);
        foreach (var mixed in new[] { false, true })
        {
            var input = (JsonObject)state.DeepClone();
            if (mixed)
                input[PersistedStateName] = new JsonObject { [ProfilesStateName] = new JsonObject() };
            File.WriteAllText(path, input.ToJsonString());
            var result = Synchronize(accounts, home, "template", home);
            var output = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            if (!result.Changed || !result.ActiveProfileChanged || !File.Exists(result.BackupPath) ||
                result.TemplateAccountId != templateId)
                throw new InvalidOperationException("Owner sidebar synchronization did not report its changes.");
            foreach (var pair in input.Where(pair => pair.Key.StartsWith(OwnerStatePrefix, StringComparison.Ordinal)))
            {
                var before = pair.Value!.AsObject();
                var after = output[pair.Key]!.AsObject();
                if (pair.Key.EndsWith("aaa") || pair.Key.EndsWith("bbb"))
                {
                    var beforeProfiles = before[ProfilesStateName]!.AsObject();
                    var afterProfiles = after[ProfilesStateName]!.AsObject();
                    if (!beforeProfiles.Select(p => p.Key).SequenceEqual(afterProfiles.Select(p => p.Key)))
                        throw new InvalidOperationException("A wrong-owner profile bucket was created.");
                    foreach (var profileId in beforeProfiles.Select(p => p.Key))
                    {
                        var profile = afterProfiles[profileId]!.AsObject();
                        var section = profile[SectionsStateName]!.AsArray().Single()!;
                        if (section["name"]!.GetValue<string>() != "Restored" ||
                            section[ItemKeysStateName]!.AsArray().Single()!.GetValue<string>() != itemKey ||
                            !JsonNode.DeepEquals(beforeProfiles[profileId]!["identity"], profile["identity"]))
                            throw new InvalidOperationException("Restored category/membership lost or profile identity copied.");
                    }
                    var settings = (JsonObject)after.DeepClone();
                    settings[ProfilesStateName] = beforeProfiles.DeepClone();
                    if (!JsonNode.DeepEquals(before, settings))
                        throw new InvalidOperationException("Unrelated owner settings were modified.");
                }
                else if (!JsonNode.DeepEquals(before, after))
                    throw new InvalidOperationException("Unsupported owner container was modified.");
            }
            if (mixed && output[PersistedStateName]![ProfilesStateName]![targetId] is not JsonObject ||
                !mixed && output.ContainsKey(PersistedStateName))
                throw new InvalidOperationException("Legacy coexistence behavior changed.");
            var text = File.ReadAllText(path);
            if (Synchronize(accounts, home, "template", home).Changed || File.ReadAllText(path) != text)
                throw new InvalidOperationException("Owner sidebar synchronization is not idempotent.");
        }
    }

    private static void ValidateDuplicateLocalSections()
    {
        var profile = JsonNode.Parse("""
            {"sections":[
              {"id":"original","name":"学习","hostSectionIds":{"local":"official"},"itemKeys":["local-a"]},
              {"id":"duplicate","name":"学习","hostSectionIds":{"local":"official","remote":"remote-section"},"itemKeys":["local-a","remote-b"]},
              {"id":"different","name":"学习","hostSectionIds":{"local":"other"},"itemKeys":["local-c"]}],
             "sectionOrder":["chats","custom:duplicate","custom:original","custom:different"],
             "collapsedSectionIds":["duplicate","original"]}
            """)!.AsObject();
        if (!MergeDuplicateLocalSections(profile) ||
            profile[SectionsStateName]!.AsArray().Count != 2 ||
            profile[SectionsStateName]![0]![ItemKeysStateName]!.AsArray().Count != 2 ||
            profile[SectionsStateName]![0]![HostSectionIdsStateName]!["remote"]!.GetValue<string>() != "remote-section" ||
            profile[SectionOrderStateName]!.ToJsonString() != "[\"chats\",\"custom:original\",\"custom:different\"]" ||
            profile[CollapsedSectionIdsStateName]!.ToJsonString() != "[\"original\"]" ||
            MergeDuplicateLocalSections(profile))
            throw new InvalidOperationException("Duplicate local sections lost membership/order or were not idempotent.");
    }

    private static void WriteOAuthAuth(string home, Guid accountId)
    {
        var tokens = new JsonObject
        {
            ["id_token"] = "test-id-token",
            ["access_token"] = "test-access-token",
            ["refresh_token"] = "test-refresh-token",
            ["account_id"] = accountId.ToString("D")
        };
        File.WriteAllText(
            Path.Combine(home, "auth.json"),
            new JsonObject { ["tokens"] = tokens }.ToJsonString(CompactJson),
            Encoding.UTF8);
    }

    private static void ValidateOfficialMembershipProjection()
    {
        var learningSectionId = Guid.NewGuid().ToString("D");
        var mailSectionId = Guid.NewGuid().ToString("D");
        var learningProfileId = Guid.NewGuid().ToString("D");
        var mailProfileId = Guid.NewGuid().ToString("D");
        var threadId = Guid.NewGuid().ToString("D");
        var itemKey = ToLocalThreadKey(threadId);
        var profile = new JsonObject
        {
            [SectionsStateName] = new JsonArray
            {
                new JsonObject
                {
                    ["id"] = learningProfileId,
                    ["name"] = "学习",
                    [HostSectionIdsStateName] = new JsonObject { [LocalHostName] = learningSectionId },
                    [ItemKeysStateName] = new JsonArray()
                },
                new JsonObject
                {
                    ["id"] = mailProfileId,
                    ["name"] = "邮件",
                    [HostSectionIdsStateName] = new JsonObject { [LocalHostName] = mailSectionId },
                    [ItemKeysStateName] = new JsonArray(itemKey)
                }
            },
            [CollapsedSectionIdsStateName] = new JsonArray(),
            [SectionOrderStateName] = new JsonArray(
                "custom:" + learningProfileId,
                "custom:" + mailProfileId)
        };
        var snapshot = new OfficialSectionSnapshot(
            true,
            [
                new OfficialSection(learningSectionId, "学习", string.Empty, [itemKey]),
                new OfficialSection(mailSectionId, "邮件", string.Empty, [])
            ],
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [threadId] = learningSectionId
            });
        var addedSections = 0;
        var addedItems = 0;
        var changed = ReconcileOfficialProfile(
            profile,
            snapshot,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            ref addedSections,
            ref addedItems);
        var sections = profile[SectionsStateName]!.AsArray();
        var learning = sections.OfType<JsonObject>().Single(section =>
            ReadString(section, "name") == "学习");
        var mail = sections.OfType<JsonObject>().Single(section =>
            ReadString(section, "name") == "邮件");
        if (!changed || addedSections != 0 || addedItems != 1 ||
            learning[ItemKeysStateName]!.AsArray().Count != 1 ||
            mail[ItemKeysStateName]!.AsArray().Count != 0)
        {
            throw new InvalidOperationException("官方目录归属没有覆盖 OAuth 侧栏缓存。");
        }

        addedItems = 0;
        if (ReconcileOfficialProfile(
                profile,
                snapshot,
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                ref addedSections,
                ref addedItems))
        {
            throw new InvalidOperationException("官方目录归属同步不是幂等的。");
        }
        // Confirmed empty snapshots propagate real deletions; unavailable ones do not.
        var emptySnapshot = new OfficialSectionSnapshot(true, [],
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        if (!ReconcileOfficialProfile(profile, emptySnapshot,
                new HashSet<string>(StringComparer.OrdinalIgnoreCase), ref addedSections, ref addedItems) ||
            profile[SectionsStateName]!.AsArray().Count != 0 ||
            profile[SectionOrderStateName]!.AsArray().Count != 0)
            throw new InvalidOperationException("Confirmed empty snapshot did not remove deleted categories.");
    }

    private sealed record OAuthIdentity(string AccountId, string Name);

    private sealed record TemplateProfile(
        string AccountId,
        IReadOnlyList<TemplateSection> Sections,
        IReadOnlySet<string> CollapsedIds,
        IReadOnlyList<string> Order,
        IReadOnlyDictionary<string, string> NameById);

    private sealed record TemplateSection(
        string Id,
        string Name,
        JsonObject Node,
        IReadOnlyList<string> ItemKeys);

    private sealed record OfficialSection(
        string Id,
        string Name,
        string Appearance,
        IReadOnlyList<string> ItemKeys);

    private sealed record OfficialSectionSnapshot(
        bool Available,
        IReadOnlyList<OfficialSection> Sections,
        IReadOnlyDictionary<string, string> AssignmentByThreadId)
    {
        internal static OfficialSectionSnapshot Unavailable { get; } = new(
            false,
            [],
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
    }
}
