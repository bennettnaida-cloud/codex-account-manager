using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CodexAccountManager;

public sealed partial class CodexCliService
{
    private const string ManagedModelCatalogMarker = " # codex-account-manager-model-catalog";
    private const string ManagedCompatibleModelCatalogFileName =
        ".codex-account-manager-compatible-models.json";
    private const string ManagedAccessTokenModelCatalogFileName =
        ".codex-account-manager-access-token-models.json";
    private const long ManagedCompatibleModelCatalogMaxBytes = 16 * 1024 * 1024;
    private const long ManagedAccessTokenModelCatalogMaxBytes = 32 * 1024 * 1024;
    private static readonly object CompatibleModelCatalogLock = new();
    private static readonly object AccessTokenModelCatalogLock = new();

    private sealed class ModelCatalogProjectionLease : IDisposable
    {
        private readonly Mutex _mutex = new(false, WindowsClientSwitchMutexName);
        internal bool Acquired { get; }
        internal ModelCatalogProjectionLease()
        {
            try { Acquired = _mutex.WaitOne(TimeSpan.Zero); }
            catch (AbandonedMutexException) { Acquired = true; }
        }
        public void Dispose() { if (Acquired) _mutex.ReleaseMutex(); _mutex.Dispose(); }
    }

    private static bool ModelCatalogUpdatedSince(string path, long? processStartTicks)
    {
        if (processStartTicks is not > 0) return false;
        try { return File.Exists(path) && File.GetLastWriteTimeUtc(path).Ticks > processStartTicks.Value; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool RunningDesktopHasOlderAccountCatalog(AccountRecord account)
    {
        var config = Path.Combine(GetDefaultCodexHome(), ConfigFileName);
        try
        {
            if (File.Exists(config) && HasTopLevelModelCatalog(RemoveManagedModelCatalog(File.ReadAllText(config))))
                return false; // A user-authored override is not changed by our discovery.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        var owner = FindExistingOfficialWindow();
        if (owner == null) return false;
        var path = !account.IsCompatibleApi ? ManagedAccessTokenModelCatalogPath(account)
            : ManagedCompatibleModelCatalogPath(account.CodexHome);
        return ModelCatalogUpdatedSince(path, owner.StartTimeUtcTicks);
    }

    internal async Task<int> RefreshCompatibleModelCatalogAsync(
        string accountName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountName);
        var matches = new AccountStore().LoadAccounts()
            .Where(account => account.IsCompatibleApi &&
                              account.Name.Equals(accountName.Trim(), StringComparison.Ordinal))
            .Take(2)
            .ToList();
        if (matches.Count != 1)
        {
            throw new InvalidOperationException(
                "Compatible API account name is missing or ambiguous.");
        }

        var account = matches[0];
        await RefreshOfficialCompatibleModelTemplatesAsync(cancellationToken);
        await EnsureCompatibleApiLaunchPreflightAsync(account, cancellationToken,
            validateConfiguredModel: false, requireRemoteCatalog: true);
        SyncCompatibleModelCatalogs();
        return GetCompatibleApiAllowedModels(account).Count;
    }

    internal async Task RefreshAllCompatibleModelCatalogsAsync(CancellationToken cancellationToken)
    {
        var accounts = new AccountStore().LoadAccounts().Where(a => a.IsCompatibleApi).ToArray();
        var failed = 0;
        if (accounts.Length > 0) await RefreshOfficialCompatibleModelTemplatesAsync(cancellationToken);
        foreach (var account in accounts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await EnsureCompatibleApiLaunchPreflightAsync(
                    account, cancellationToken, validateConfiguredModel: false, requireRemoteCatalog: true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                failed++;
                // One offline account cannot prevent other providers from receiving new models.
                // Never log credentials, provider response bodies or account names.
                ManagerLifecycleDiagnostics.WriteException("compatible-model-auto-refresh-failed", ex);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        var updated = SyncCompatibleModelCatalogs();
        ManagerLifecycleDiagnostics.Write("compatible-model-auto-refresh-completed",
            $"accounts={accounts.Length}; failed={failed}; configs_updated={updated}");
        if (failed > 0)
            throw new InvalidOperationException($"兼容 API 模型刷新：{failed} 个失败，失败账号保留旧目录。");
    }

    internal int SyncCompatibleModelCatalogs()
    {
        using var lease = new ModelCatalogProjectionLease();
        if (!lease.Acquired) return 0; // Never race a credential/profile switch.
        var updated = 0;
        foreach (var account in new AccountStore().LoadAccounts().Where(a => a.IsCompatibleApi))
        {
            var catalog = ManagedCompatibleModelCatalogPath(account);
            if (catalog == null) continue;
            var homes = new List<string> { account.CodexHome };
            if (IsSharedActiveAccount(account)) homes.Add(GetDefaultCodexHome());
            foreach (var home in homes.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var path = Path.Combine(home, ConfigFileName);
                var backupsRoot = Path.Combine(home, "backups");
                PruneManagedConfigBackups(backupsRoot, "model-catalog-", keepNewest: 10);
                if (!File.Exists(path)) continue;
                var original = AtomicFilePersistence.ReadAllTextWithRetry(path);
                var newline = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
                var cleaned = RemoveManagedModelCatalog(original);
                if (HasTopLevelModelCatalog(cleaned)) continue;
                var projected = "model_catalog_json = " + TomlString(catalog) + ManagedModelCatalogMarker + newline + cleaned;
                if (ConfigTextSemanticallyEqual(projected, original)) continue;
                var backup = Path.Combine(backupsRoot, "model-catalog-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(backup);
                BackupFileIfPresent(path, backup);
                WriteTextAtomically(path, projected);
                PruneManagedConfigBackups(backupsRoot, "model-catalog-", keepNewest: 10);
                updated++;
            }
        }
        return updated;
    }

    /// <summary>
    /// Refreshes the Codex model catalog for an Access Token account. The official
    /// remote models response is authoritative for that credential and is copied to
    /// a manager-owned catalog file so the Windows client can discover every model
    /// the account currently exposes (including models added after this build).
    /// </summary>
    internal async Task<int> RefreshAccessTokenModelCatalogAsync(
        string accountName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountName);
        var matches = new AccountStore().LoadAccounts()
            .Where(account => account.IsAccessToken &&
                              account.Name.Equals(accountName.Trim(), StringComparison.Ordinal))
            .Take(2)
            .ToList();
        if (matches.Count != 1)
        {
            throw new InvalidOperationException(
                "Access Token account name is missing or ambiguous.");
        }

        var account = matches[0];
        await RefreshAccessTokenModelCatalogAsync(
            account,
            cancellationToken,
            requireConfiguredModel: false,
            forceRemoteRefresh: true);
        SyncAccessTokenModelCatalogs();
        return TryReadAccessTokenModelCatalog(
            ManagedAccessTokenModelCatalogPath(account), out var models)
            ? models.Count
            : 0;
    }

    internal async Task RefreshAllAccessTokenModelCatalogsAsync(CancellationToken cancellationToken)
    {
        var accounts = new AccountStore().LoadAccounts().Where(a => a.IsAccessToken).ToArray();
        var succeeded = 0;
        var failed = 0;
        foreach (var account in accounts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await RefreshAccessTokenModelCatalogAsync(
                    account,
                    cancellationToken,
                    requireConfiguredModel: false,
                    forceRemoteRefresh: true);
                succeeded++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // One expired/offline PAT must not prevent other accounts from refreshing.
                failed++;
                ManagerLifecycleDiagnostics.WriteException("access-token-model-auto-refresh-failed", ex);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var updated = SyncAccessTokenModelCatalogs();
        ManagerLifecycleDiagnostics.Write(
            "access-token-model-auto-refresh-completed",
            $"accounts={accounts.Length}; succeeded={succeeded}; failed={failed}; configs_updated={updated}");
        if (failed > 0)
            throw new InvalidOperationException($"AT 模型目录刷新：成功 {succeeded} 个，失败 {failed} 个。失败账号保留旧目录，未改动默认模型。");
    }

    internal int SyncAccessTokenModelCatalogs()
    {
        using var lease = new ModelCatalogProjectionLease();
        if (!lease.Acquired) return 0;
        var updated = 0;
        foreach (var account in new AccountStore().LoadAccounts().Where(a => a.IsAccessToken))
        {
            var catalog = ManagedAccessTokenModelCatalogPath(account);
            if (!TryReadAccessTokenModelCatalog(catalog, out _)) continue;
            // Never project a previous credential's catalog after an account is
            // re-authenticated. Legacy files remain on disk until online refresh.
            try
            {
                var identity = Convert.ToHexString(BuildCanonicalJsonSha256(Path.Combine(account.CodexHome, AuthFileName)));
                if (ReadVerifiedAccessTokenCatalog(catalog, identity, out _) == null) continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            { continue; }

            var homes = new List<string> { account.CodexHome };
            if (IsSharedActiveAccount(account)) homes.Add(GetDefaultCodexHome());
            foreach (var home in homes.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var path = Path.Combine(home, ConfigFileName);
                var backupsRoot = Path.Combine(home, "backups");
                PruneManagedConfigBackups(backupsRoot, "model-catalog-", keepNewest: 10);
                if (!File.Exists(path)) continue;
                var original = AtomicFilePersistence.ReadAllTextWithRetry(path);
                var newline = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
                var cleaned = RemoveManagedModelCatalog(original);
                // A user-authored catalog always wins over manager projection.
                if (HasTopLevelModelCatalog(cleaned)) continue;
                var projected = "model_catalog_json = " + TomlString(catalog) +
                                ManagedModelCatalogMarker + newline + cleaned;
                if (ConfigTextSemanticallyEqual(projected, original)) continue;
                var backup = Path.Combine(backupsRoot, "model-catalog-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(backup);
                BackupFileIfPresent(path, backup);
                WriteTextAtomically(path, projected);
                PruneManagedConfigBackups(backupsRoot, "model-catalog-", keepNewest: 10);
                updated++;
            }
        }
        return updated;
    }

    private static string ManagedAccessTokenModelCatalogPath(AccountRecord account) =>
        Path.Combine(account.CodexHome, ManagedAccessTokenModelCatalogFileName);

    private static bool WriteAccessTokenModelCatalog(string path, JsonArray models)
    {
        if (models.Count == 0) return false;
        // Preserve the complete upstream metadata, including future fields.
        var serializedModels = models.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        var output = "{\"models\":" + serializedModels + "}" + Environment.NewLine;
        lock (AccessTokenModelCatalogLock)
        {
            try
            {
                if (File.Exists(path) &&
                    AtomicFilePersistence.ReadAllTextWithRetry(path).Equals(
                        output, StringComparison.Ordinal))
                {
                    return false;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

            AtomicFilePersistence.WriteAllText(path, output);
            ManagerLifecycleDiagnostics.Write(
                "access-token-model-catalog-updated", $"models={models.Count}");
            return true;
        }
    }

    private static bool TryReadAccessTokenModelCatalog(string path, out IReadOnlyList<string> models)
    {
        models = Array.Empty<string>();
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length is <= 0 or > ManagedAccessTokenModelCatalogMaxBytes)
                return false;
            return TryReadAccessTokenModelSource(
                AtomicFilePersistence.ReadAllTextWithRetry(path), out models);
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or FormatException)
        {
            return false;
        }
    }

    private static bool TryReadAccessTokenModelSource(string source, out IReadOnlyList<string> models) =>
        TryReadAccessTokenModelSource(source, out models, out _);

    private static bool TryReadAccessTokenModelSource(
        string source,
        out IReadOnlyList<string> modelIds,
        out JsonArray modelEntries)
    {
        modelIds = Array.Empty<string>();
        modelEntries = new JsonArray();
        try
        {
            using var document = JsonDocument.Parse(source, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 256
            });
            var root = document.RootElement;
            var models = root.ValueKind == JsonValueKind.Array
                ? root
                : root.TryGetProperty("models", out var property) &&
                  property.ValueKind == JsonValueKind.Array
                    ? property
                    : default;
            if (models.ValueKind != JsonValueKind.Array) return false;

            var ids = new List<string>();
            foreach (var entry in models.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object ||
                    !entry.TryGetProperty("slug", out var slugNode) ||
                    slugNode.ValueKind != JsonValueKind.String)
                    continue;
                var slug = slugNode.GetString()?.Trim();
                if (string.IsNullOrWhiteSpace(slug) ||
                    !IsSafeAccessTokenModelId(slug) ||
                    ids.Contains(slug, StringComparer.Ordinal))
                    continue;
                ids.Add(slug);
                var parsedEntry = JsonNode.Parse(entry.GetRawText());
                if (parsedEntry is JsonObject parsedObject)
                {
                    modelEntries.Add(parsedObject);
                }
            }

            if (ids.Count == 0) return false;
            modelIds = ids;
            return true;
        }
        catch (Exception ex) when (
            ex is JsonException or InvalidOperationException or FormatException)
        {
            return false;
        }
    }

    private static bool IsSafeAccessTokenModelId(string model) =>
        Regex.IsMatch(model, @"^[A-Za-z0-9][A-Za-z0-9._:-]{0,99}$");

    private static bool CatalogSupportsAccessTokenDefaults(
        JsonArray models,
        string? model,
        string? reasoningEffort)
    {
        var expectedModel = string.IsNullOrWhiteSpace(model) ? AccessTokenModel : model.Trim();
        var expectedEffort = string.IsNullOrWhiteSpace(reasoningEffort)
            ? AccessTokenReasoningEffort
            : reasoningEffort.Trim();
        foreach (var modelEntry in models.OfType<JsonObject>())
        {
            if (!string.Equals(
                    modelEntry["slug"]?.GetValue<string>(),
                    expectedModel,
                    StringComparison.Ordinal))
            {
                continue;
            }

            if (modelEntry["supported_reasoning_levels"] is not JsonArray levels)
                return true;
            return levels.OfType<JsonObject>().Any(level =>
                string.Equals(
                    level["effort"]?.GetValue<string>(),
                    expectedEffort,
                    StringComparison.Ordinal));
        }
        return false;
    }

    private static string? ManagedCompatibleModelCatalogPath(AccountRecord account)
    {
        if (string.IsNullOrWhiteSpace(account.CodexHome))
        {
            return PackagedCompatibleModelCatalogPath(account.ApiModel);
        }

        var cachedPath = ManagedCompatibleModelCatalogPath(account.CodexHome);
        if (TryReadManagedCompatibleModelIds(cachedPath, out var cachedModels) &&
            cachedModels.Count > 0 &&
            (!account.UseBundledCompatibleApiModelCatalog ||
             IsCompleteBundledCompatibleModelCatalog(cachedModels)))
        {
            return cachedPath;
        }

        if (account.UseBundledCompatibleApiModelCatalog)
        {
            try
            {
                RefreshManagedCompatibleModelCatalog(account, cachedModels);
                if (TryReadManagedCompatibleModelIds(cachedPath, out cachedModels) &&
                    cachedModels.Count > 0 &&
                    IsCompleteBundledCompatibleModelCatalog(cachedModels))
                {
                    return cachedPath;
                }
            }
            catch (Exception ex) when (
                ex is IOException or UnauthorizedAccessException or JsonException or
                InvalidOperationException or ArgumentException or NotSupportedException)
            {
                // A read-only account home can still use the packaged single-model fallback.
            }
        }

        return PackagedCompatibleModelCatalogPath(account.ApiModel);
    }

    private static string ManagedCompatibleModelCatalogPath(string codexHome) =>
        Path.Combine(codexHome, ManagedCompatibleModelCatalogFileName);

    internal static IReadOnlySet<string> GetCompatibleApiAllowedModels(AccountRecord account)
    {
        var path = string.IsNullOrWhiteSpace(account.CodexHome)
            ? null
            : ManagedCompatibleModelCatalogPath(account.CodexHome);
        if (path != null &&
            TryReadManagedCompatibleModelIds(path, out var models) &&
            models.Count > 0)
        {
            if (!account.UseBundledCompatibleApiModelCatalog ||
                IsCompleteBundledCompatibleModelCatalog(models))
            {
                return new HashSet<string>(models, StringComparer.Ordinal);
            }
        }

        var resolvedPath = ManagedCompatibleModelCatalogPath(account);
        if (resolvedPath != null &&
            TryReadManagedCompatibleModelIds(resolvedPath, out models) &&
            models.Count > 0)
        {
            return new HashSet<string>(models, StringComparer.Ordinal);
        }

        var fallback = account.ApiModel?.Trim() ?? string.Empty;
        return GetCompatibleApiModelIdValidationError(fallback) == null
            ? new HashSet<string>(new[] { fallback }, StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
    }

    private static string? PackagedCompatibleModelCatalogPath(string? model)
    {
        var normalized = model?.Trim() ?? string.Empty;
        if (!Regex.IsMatch(normalized, "^[a-z0-9.-]+$")) return null;
        var path = Path.Combine(
            AppContext.BaseDirectory,
            "assets",
            "codex-models",
            normalized + ".json");
        return File.Exists(path) ? path : null;
    }

    private sealed record CompatibleCatalogReceipt(
        string CatalogIdentity,
        string CatalogHash,
        DateTimeOffset FetchedAtUtc);

    private static bool RefreshManagedCompatibleModelCatalog(
        AccountRecord account,
        IEnumerable<string> upstreamModelIds,
        Func<bool>? isCurrent = null,
        string? verifiedCatalogIdentity = null)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(upstreamModelIds);

        var defaultModel = account.ApiModel?.Trim() ?? string.Empty;
        var packagedModels = GetBundledCompatibleModelIds();
        var upstreamModels = upstreamModelIds.Where(IsSafeCompatibleApiModelId)
            .Where(IsUserSelectableCompatibleApiModelId).ToArray();
        if (upstreamModels.Length == 0 && TryReadManagedCompatibleModelIds(
                ManagedCompatibleModelCatalogPath(account.CodexHome), out var existingModels) &&
            existingModels.Count > 0 && (!account.UseBundledCompatibleApiModelCatalog ||
                                       IsCompleteBundledCompatibleModelCatalog(existingModels)))
            return false;
        var requestedModels = (account.UseBundledCompatibleApiModelCatalog
                ? upstreamModels.Concat(packagedModels)
                : upstreamModels)
            .Where(IsSafeCompatibleApiModelId)
            .Where(IsUserSelectableCompatibleApiModelId)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(model => model.Equals(defaultModel, StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(model => model, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var officialTemplates = ReadOfficialCompatibleModelTemplates();
        var models = new JsonArray();
        foreach (var model in requestedModels)
        {
            var source = officialTemplates.GetValueOrDefault(model) ??
                         ReadPackagedCompatibleModelTemplate(model) ??
                         ReadPackagedCompatibleModelTemplate("fallback");
            if (source == null) continue;
            var selectable = source.DeepClone().AsObject();
            var isFallback = selectable["slug"]?.GetValue<string>() == "fallback";
            selectable["slug"] = model;
            if (isFallback) selectable["display_name"] = model;
            selectable["visibility"] = "list";
            models.Add(selectable);
        }

        // Empty/unsupported provider responses must not erase the last usable catalog.
        if (models.Count == 0) return false;

        var output = new JsonObject { ["models"] = models }
            .ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine;
        var path = ManagedCompatibleModelCatalogPath(account.CodexHome);
        lock (CompatibleModelCatalogLock)
        {
            // The account/key may have changed while /models or official metadata was
            // in flight. Never publish that old response into the new account settings.
            if (isCurrent != null && !isCurrent()) return false;
            try
            {
                if (File.Exists(path) &&
                    AtomicFilePersistence.ReadAllTextWithRetry(path).Equals(
                        output,
                        StringComparison.Ordinal))
                {
                    if (!string.IsNullOrWhiteSpace(verifiedCatalogIdentity))
                    {
                        WriteCompatibleModelCatalogReceipt(path, verifiedCatalogIdentity);
                    }
                    return false;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Atomic replacement below repairs an unreadable generated catalog.
            }

            AtomicFilePersistence.WriteAllText(path, output);
            if (!string.IsNullOrWhiteSpace(verifiedCatalogIdentity))
            {
                WriteCompatibleModelCatalogReceipt(path, verifiedCatalogIdentity);
            }
            ManagerLifecycleDiagnostics.Write("compatible-model-catalog-updated", $"models={models.Count}");
            return true;
        }
    }

    private static void WriteCompatibleModelCatalogReceipt(string catalogPath, string catalogIdentity)
    {
        try
        {
            var receipt = new CompatibleCatalogReceipt(
                catalogIdentity,
                CatalogFileHash(catalogPath),
                DateTimeOffset.UtcNow);
            AtomicFilePersistence.WriteAllText(
                catalogPath + ".refresh.json",
                JsonSerializer.Serialize(receipt));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Cache receipt is an optional launch-speed optimization; never fail catalog writes.
        }
    }

    private static bool HasFreshVerifiedCompatibleModelCatalog(
        AccountRecord account,
        string catalogIdentity,
        TimeSpan maxAge)
    {
        if (account.DiscoverDefaultModelOnLaunch || string.IsNullOrWhiteSpace(account.CodexHome))
        {
            return false;
        }

        var path = ManagedCompatibleModelCatalogPath(account.CodexHome);
        var receiptPath = path + ".refresh.json";
        try
        {
            if (!File.Exists(path) || !File.Exists(receiptPath))
            {
                return false;
            }

            var receipt = JsonSerializer.Deserialize<CompatibleCatalogReceipt>(
                AtomicFilePersistence.ReadAllTextWithRetry(receiptPath));
            if (receipt == null ||
                !string.Equals(receipt.CatalogIdentity, catalogIdentity, StringComparison.Ordinal) ||
                DateTimeOffset.UtcNow - receipt.FetchedAtUtc >= maxAge ||
                receipt.FetchedAtUtc > DateTimeOffset.UtcNow.AddMinutes(5))
            {
                return false;
            }

            if (!string.Equals(receipt.CatalogHash, CatalogFileHash(path), StringComparison.Ordinal))
            {
                return false;
            }

            if (!TryReadManagedCompatibleModelIds(path, out var models) || models.Count == 0)
            {
                return false;
            }

            if (account.UseBundledCompatibleApiModelCatalog &&
                !IsCompleteBundledCompatibleModelCatalog(models))
            {
                return false;
            }

            var configuredModel = account.ApiModel?.Trim() ?? string.Empty;
            return !string.IsNullOrWhiteSpace(configuredModel) &&
                   models.Contains(configuredModel, StringComparer.Ordinal);
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or FormatException)
        {
            return false;
        }
    }

    private static string CompatibleModelCatalogIdentity(AccountRecord account, string credential) =>
        BuildVerifiedCompatibleApiModelFingerprint(account.ApiBaseUrl, account.ApiWireApi,
            account.ApiModel + ":" + account.UseBundledCompatibleApiModelCatalog, credential);

    private static bool IsCompatibleModelCatalogIdentityCurrent(AccountRecord account, string identity)
    {
        var current = new AccountStore().LoadAccounts().FirstOrDefault(candidate =>
            candidate.IsCompatibleApi && candidate.CodexHome.Equals(account.CodexHome, StringComparison.OrdinalIgnoreCase));
        return current != null && CompatibleModelCatalogIdentity(current,
            ReadAccessTokenCredential(Path.Combine(current.CodexHome, AuthFileName))) == identity;
    }

    private static bool IsUserSelectableCompatibleApiModelId(string model) =>
        // Require a filename-safe coding/reasoning family. /models can also advertise
        // image, speech, realtime and internal models that cannot run a Codex session.
        Regex.IsMatch(model, @"^gpt-(?:[5-9]|[1-9][0-9]+)(?:\.[0-9]+)*(?:-[a-z0-9]+)*$") &&
        !Regex.IsMatch(model, @"-(?:image|audio|realtime|transcribe|tts|embedding|search|chat|moderation)(?:-|$)");

    private static IReadOnlyList<string> GetBundledCompatibleModelIds()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "assets", "codex-models");
        if (!Directory.Exists(directory)) return Array.Empty<string>();
        return Directory.EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly)
            .Select(path => Path.GetFileNameWithoutExtension(path) ?? string.Empty)
            .Where(IsSafeCompatibleApiModelId)
            .Where(IsUserSelectableCompatibleApiModelId)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(model => model, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool IsCompleteBundledCompatibleModelCatalog(
        IReadOnlyList<string> cachedModels)
    {
        var bundledModels = GetBundledCompatibleModelIds();
        return bundledModels.Count > 0 &&
               new HashSet<string>(cachedModels, StringComparer.Ordinal)
                   .IsSupersetOf(bundledModels);
    }

    private static bool TryReadManagedCompatibleModelIds(
        string path,
        out IReadOnlyList<string> models)
    {
        models = Array.Empty<string>();
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length is <= 0 or > ManagedCompatibleModelCatalogMaxBytes)
                return false;

            using var document = JsonDocument.Parse(
                AtomicFilePersistence.ReadAllTextWithRetry(path),
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow,
                    MaxDepth = 256
                });
            if (!document.RootElement.TryGetProperty("models", out var catalogModels) ||
                catalogModels.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var parsed = new List<string>();
            foreach (var item in catalogModels.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("slug", out var slugNode) ||
                    slugNode.ValueKind != JsonValueKind.String)
                {
                    return false;
                }
                var slug = slugNode.GetString();
                if (slug == null ||
                    !IsSafeCompatibleApiModelId(slug) ||
                    parsed.Contains(slug, StringComparer.Ordinal))
                {
                    return false;
                }
                parsed.Add(slug);
            }
            models = parsed;
            return true;
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or FormatException)
        {
            return false;
        }
    }

    // Only remove our generated override; a user's custom catalog remains their choice.
    private static string RemoveManagedModelCatalog(string config) =>
        Regex.Replace(config, @"(?m)^[ \t]*model_catalog_json[ \t]*=[^\r\n]* # codex-account-manager-model-catalog[ \t]*\r?\n?", "");

    private static bool HasTopLevelModelCatalog(string config) => config.Replace("\r", "").Split('\n')
        .TakeWhile(line => !line.TrimStart().StartsWith('['))
        .Any(line => Regex.IsMatch(line, @"^\s*model_catalog_json\s*="));

    private static void ValidateCompatibleModelCatalogProjection()
    {
        var fixtureHome = Path.Combine(Path.GetTempPath(), "cam-model-catalog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtureHome);
        try
        {
            var account = new AccountRecord
            {
                AuthKind = AccountAuthKind.CompatibleApi,
                ApiModel = "gpt-5.6-sol",
                ApiBaseUrl = "https://example.test",
                CodexHome = fixtureHome,
                UseBundledCompatibleApiModelCatalog = true
            };
            var sixModels = new[]
            {
                "gpt-5.4", "gpt-5.4-mini", "gpt-5.5", "gpt-5.6-luna",
                "gpt-5.6-sol", "gpt-5.6-terra", "unknown-upstream-model"
            };
            var expectedModels = new[]
            {
                "gpt-5.6-sol", "gpt-5.2", "gpt-5.4", "gpt-5.4-mini",
                "gpt-5.5", "gpt-5.6-luna", "gpt-5.6-terra", "gpt-6-astra", "gpt-6-luna", "gpt-6-sol", "gpt-6.1-sol", "gpt-6.2-astra"
            };
            var firstWrite = RefreshManagedCompatibleModelCatalog(account, sixModels);
            var repeatedWrite = RefreshManagedCompatibleModelCatalog(account, sixModels);
            var sixRead = TryReadManagedCompatibleModelIds(
                ManagedCompatibleModelCatalogPath(account.CodexHome),
                out var initialModels);
            var catalogPath = ManagedCompatibleModelCatalogPath(account);
            var projected = ProjectCompatibleApiConfigText(
                ProjectCompatibleApiConfigText("", account), account);
            var reducedWrite = RefreshManagedCompatibleModelCatalog(
                account,
                new[] { "gpt-5.6-sol", "gpt-5.6-terra" });
            var reducedRead = TryReadManagedCompatibleModelIds(
                ManagedCompatibleModelCatalogPath(account.CodexHome),
                out var reducedModels);
            var providerHome = Path.Combine(fixtureHome, "provider-catalog");
            Directory.CreateDirectory(providerHome);
            var providerAccount = new AccountRecord
            {
                AuthKind = AccountAuthKind.CompatibleApi,
                ApiModel = "gpt-5.6-sol",
                ApiBaseUrl = "https://provider.example.test",
                CodexHome = providerHome
            };
            var providerWrite = RefreshManagedCompatibleModelCatalog(
                providerAccount,
                new[] { "gpt-5.6-sol", "gpt-5.6-terra", "gpt-6-sol", "unknown-upstream-model" });
            var providerRead = TryReadManagedCompatibleModelIds(
                ManagedCompatibleModelCatalogPath(providerAccount.CodexHome),
                out var providerModels);
            providerAccount.UseBundledCompatibleApiModelCatalog = true;
            var upgradedProviderPath = ManagedCompatibleModelCatalogPath(providerAccount);
            IReadOnlyList<string> upgradedProviderModels = Array.Empty<string>();
            var upgradedProviderRead = upgradedProviderPath != null &&
                TryReadManagedCompatibleModelIds(upgradedProviderPath, out upgradedProviderModels);
            providerAccount.UseBundledCompatibleApiModelCatalog = false;
            var downgradedProviderWrite = RefreshManagedCompatibleModelCatalog(
                providerAccount,
                new[] { "gpt-5.6-sol", "gpt-5.6-terra" });
            var downgradedProviderRead = TryReadManagedCompatibleModelIds(
                ManagedCompatibleModelCatalogPath(providerAccount.CodexHome),
                out var downgradedProviderModels);
            if (!firstWrite || repeatedWrite || !sixRead ||
                !initialModels.SequenceEqual(expectedModels, StringComparer.Ordinal) ||
                initialModels.Contains("unknown-upstream-model", StringComparer.Ordinal) ||
                catalogPath == null ||
                !projected.Contains("model_catalog_json = ", StringComparison.Ordinal) ||
                projected != ProjectCompatibleApiConfigText(projected, account) ||
                reducedWrite || !reducedRead ||
                !reducedModels.SequenceEqual(expectedModels, StringComparer.Ordinal) ||
                !providerWrite || !providerRead ||
                !providerModels.SequenceEqual(
                    new[] { "gpt-5.6-sol", "gpt-5.6-terra", "gpt-6-sol" },
                    StringComparer.Ordinal) ||
                !upgradedProviderRead ||
                !upgradedProviderModels.SequenceEqual(expectedModels, StringComparer.Ordinal) ||
                !downgradedProviderWrite || !downgradedProviderRead ||
                !downgradedProviderModels.SequenceEqual(
                    new[] { "gpt-5.6-sol", "gpt-5.6-terra" },
                    StringComparer.Ordinal) ||
                ProjectOfficialOAuthConfigText(projected).Contains("model_catalog_json", StringComparison.Ordinal) ||
                ProjectWindowsClientConfigText(projected).Contains("model_catalog_json", StringComparison.Ordinal) ||
                !ProjectCompatibleApiConfigText("model_catalog_json = \"C:/custom.json\"\n", account)
                    .Contains("model_catalog_json = \"C:/custom.json\"", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "Account-scoped model catalog projection regression.");
            }

            // A future upstream model must be usable without rebuilding this application.
            var future = "gpt-99.123-sol";
            RefreshManagedCompatibleModelCatalog(providerAccount, new[]
            {
                "gpt-5.6-sol", future, future, "gpt-99-audio", "gpt-image-1", "gpt-99/../../secret"
            });
            var futurePath = ManagedCompatibleModelCatalogPath(providerAccount.CodexHome);
            var lastGood = File.ReadAllText(futurePath);
            var futureNode = JsonNode.Parse(lastGood)?["models"]?.AsArray()
                .OfType<JsonObject>().Single(m => m["slug"]?.GetValue<string>() == future);
            if (!GetCompatibleApiAllowedModels(providerAccount).SetEquals(new[] { "gpt-5.6-sol", future }) ||
                futureNode?["context_window"]?.GetValue<int>() != 32768 ||
                futureNode["supported_reasoning_levels"]?.AsArray().Count != 0 ||
                futureNode["service_tiers"]?.AsArray().Count != 0 ||
                futureNode["input_modalities"]?.ToJsonString() != "[\"text\"]" ||
                RefreshManagedCompatibleModelCatalog(providerAccount, Array.Empty<string>()) ||
                RefreshManagedCompatibleModelCatalog(providerAccount, new[] { "gpt-image-1" }) ||
                RefreshManagedCompatibleModelCatalog(providerAccount, new[] { "gpt-6-sol" }, () => false) ||
                File.ReadAllText(futurePath) != lastGood)
                throw new InvalidOperationException("Future model fallback/last-good/stale refresh regression.");

            providerAccount.UseBundledCompatibleApiModelCatalog = true;
            _ = ManagedCompatibleModelCatalogPath(providerAccount);
            if (!GetCompatibleApiAllowedModels(providerAccount).Contains(future))
                throw new InvalidOperationException("Bundled catalog repair discarded a newly discovered model.");
            _ = ManagedCompatibleModelCatalogPath(providerAccount);
            if (!GetCompatibleApiAllowedModels(providerAccount).Contains(future))
                throw new InvalidOperationException("Bundled catalog completeness discarded an upstream model.");
        }
        finally
        {
            try
            {
                Directory.Delete(fixtureHome, recursive: true);
            }
            catch
            {
                // A self-test cleanup failure must not hide the catalog assertions.
            }
        }
    }

    private static void ValidateAccessTokenModelCatalogProjection()
    {
        var fixtureHome = Path.Combine(
            Path.GetTempPath(), "cam-access-token-model-catalog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtureHome);
        try
        {
            var account = new AccountRecord
            {
                AuthKind = AccountAuthKind.AccessToken,
                AccessTokenModel = "gpt-6-astra",
                CodexHome = fixtureHome
            };
            const string source = """
                {
                  "models": [
                    {"slug":"gpt-6-astra","supported_reasoning_levels":[{"effort":"medium"}]},
                    {"slug":"gpt-99.1-sol","supported_reasoning_levels":[]},
                    {"slug":"gpt-reserve","supported_reasoning_levels":[]},
                    {"slug":"bad model","supported_reasoning_levels":[]}
                  ]
                }
                """;
            if (!TryReadAccessTokenModelSource(source, out var ids, out var entries) ||
                !ids.SequenceEqual(
                    new[] { "gpt-6-astra", "gpt-99.1-sol", "gpt-reserve" },
                    StringComparer.Ordinal) ||
                !CatalogSupportsAccessTokenDefaults(
                    entries, "gpt-6-astra", "medium") ||
                !WriteAccessTokenModelCatalog(
                    ManagedAccessTokenModelCatalogPath(account), entries) ||
                !TryReadAccessTokenModelCatalog(
                    ManagedAccessTokenModelCatalogPath(account), out var written) ||
                !written.SequenceEqual(ids, StringComparer.Ordinal))
            {
                throw new InvalidOperationException(
                    "Access Token model catalog parsing or persistence regression.");
            }

            const string baseConfig =
                "model = \"stale\"\n" +
                "[features]\n" +
                "js_repl = false\n";
            var projected = ProjectWindowsClientConfigText(
                baseConfig,
                requiresOpenAiAuth: true,
                modelOverride: GetAccessTokenModel(account),
                modelCatalogPath: ManagedAccessTokenModelCatalogPath(account));
            if (!projected.Contains(
                    "model_catalog_json = " +
                    TomlString(ManagedAccessTokenModelCatalogPath(account)) +
                    ManagedModelCatalogMarker,
                    StringComparison.Ordinal) ||
                !string.Equals(
                    projected,
                    ProjectWindowsClientConfigText(
                        projected,
                        requiresOpenAiAuth: true,
                        modelOverride: GetAccessTokenModel(account),
                        modelCatalogPath: ManagedAccessTokenModelCatalogPath(account)),
                    StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "Access Token model catalog projection is not idempotent.");
            }

            var custom = ProjectWindowsClientConfigText(
                "model_catalog_json = \"C:/custom-models.json\"\n",
                requiresOpenAiAuth: true,
                modelCatalogPath: ManagedAccessTokenModelCatalogPath(account));
            if (!custom.Contains(
                    "model_catalog_json = \"C:/custom-models.json\"",
                    StringComparison.Ordinal) ||
                custom.Contains(ManagedModelCatalogMarker, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "User-authored model catalog was overwritten by Access Token projection.");
            }
        }
        finally
        {
            try { Directory.Delete(fixtureHome, recursive: true); }
            catch { }
        }
    }
}
