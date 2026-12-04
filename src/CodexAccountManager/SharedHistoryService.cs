using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text.Json;

namespace CodexAccountManager;

public sealed record UnifiedThreadRecord(
    string Id,
    string Title,
    string Preview,
    string WorkingDirectory,
    string Model,
    string Provider,
    DateTimeOffset UpdatedAt,
    bool Archived,
    bool HasUserEvent,
    string SectionId = "",
    string SectionName = "");

public sealed class SharedHistoryService
{
    private const string DeletedThreadsFileName = "account-manager-deleted-threads.json";
    private static readonly object DeletedThreadsLock = new();

    public IReadOnlyList<UnifiedThreadRecord> Load(string codexHome, int limit = 5000)
    {
        var databasePath = Path.Combine(Path.GetFullPath(codexHome), "state_5.sqlite");
        if (!File.Exists(databasePath))
        {
            return [];
        }

        var deletedThreadIds = LoadDeletedThreadIds(codexHome);

        CodexCliService.EnsureSqliteProvider();
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 10
        };

        using var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        if (!TableExists(connection, "threads"))
        {
            return [];
        }

        var columns = ReadColumns(connection, "threads");
        if (!columns.Contains("id"))
        {
            return [];
        }

        var updatedMilliseconds = BuildUpdatedMillisecondsExpression(columns);
        var visibleThreadFilter = BuildVisibleThreadFilter(columns);
        var sectionNameExpression = columns.Contains("thread_section_id") &&
                                    TableExists(connection, "thread_sections")
            ? "COALESCE((SELECT name FROM thread_sections WHERE id = threads.thread_section_id), '')"
            : "''";
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT
                {TextColumn(columns, "id")} AS id,
                {TextColumn(columns, "title")} AS title,
                {TextColumn(columns, "preview")} AS preview,
                {TextColumn(columns, "first_user_message")} AS first_user_message,
                {TextColumn(columns, "cwd")} AS cwd,
                {TextColumn(columns, "model")} AS model,
                {TextColumn(columns, "model_provider")} AS model_provider,
                {TextColumn(columns, "source")} AS source,
                {TextColumn(columns, "agent_path")} AS agent_path,
                {IntegerColumn(columns, "archived")} AS archived,
                {IntegerColumn(columns, "has_user_event")} AS has_user_event,
                {updatedMilliseconds} AS updated_ms,
                {TextColumn(columns, "thread_section_id")} AS thread_section_id,
                {sectionNameExpression} AS thread_section_name
            FROM threads
            WHERE {visibleThreadFilter}
            ORDER BY updated_ms DESC, id DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 10000));

        var result = new List<UnifiedThreadRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var id = ReadText(reader, 0);
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }
            if (deletedThreadIds.Contains(id))
            {
                continue;
            }

            var source = ReadText(reader, 7);
            var agentPath = ReadText(reader, 8);
            if (!string.IsNullOrWhiteSpace(agentPath) ||
                source.Contains("\"subagent\"", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var title = NormalizeLine(ReadText(reader, 1));
            var preview = NormalizeLine(ReadText(reader, 2));
            var firstUserMessage = NormalizeLine(ReadText(reader, 3));
            var hasUserEvent = !reader.IsDBNull(10) && reader.GetInt64(10) != 0;
            if (!hasUserEvent &&
                string.IsNullOrWhiteSpace(title) &&
                string.IsNullOrWhiteSpace(preview) &&
                string.IsNullOrWhiteSpace(firstUserMessage))
            {
                continue;
            }
            if (string.IsNullOrWhiteSpace(title))
            {
                title = FirstNonEmpty(firstUserMessage, preview, "未命名任务");
            }
            if (string.IsNullOrWhiteSpace(preview))
            {
                preview = firstUserMessage;
            }

            var updatedMillisecondsValue = reader.IsDBNull(11) ? 0 : reader.GetInt64(11);
            result.Add(new UnifiedThreadRecord(
                id,
                title,
                preview,
                NormalizePathForDisplay(ReadText(reader, 4)),
                ReadText(reader, 5),
                ReadText(reader, 6),
                FromUnixMilliseconds(updatedMillisecondsValue),
                !reader.IsDBNull(9) && reader.GetInt64(9) != 0,
                hasUserEvent,
                ReadText(reader, 12),
                ReadText(reader, 13)));
        }

        return result;
    }

    internal IReadOnlyList<CodexThreadSection> LoadThreadSections(string codexHome)
    {
        return LoadThreadSections(codexHome, out _);
    }

    internal IReadOnlyList<CodexThreadSection> LoadThreadSections(string codexHome, out bool available)
    {
        available = false;
        var databasePath = Path.Combine(Path.GetFullPath(codexHome), "state_5.sqlite");
        if (!File.Exists(databasePath))
        {
            return [];
        }

        CodexCliService.EnsureSqliteProvider();
        using var connection = OpenDatabase(databasePath, SqliteOpenMode.ReadOnly);
        if (!TableExists(connection, "thread_sections"))
        {
            return [];
        }

        var columns = ReadColumns(connection, "thread_sections");
        if (!columns.Contains("id") || !columns.Contains("name"))
        {
            return [];
        }

        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT
                {TextColumn(columns, "id")} AS id,
                {TextColumn(columns, "name")} AS name,
                {TextColumn(columns, "appearance")} AS appearance
            FROM thread_sections
            ORDER BY rowid ASC;
            """;
        var result = new List<CodexThreadSection>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var id = ReadText(reader, 0);
            var name = NormalizeLine(ReadText(reader, 1));
            if (!Guid.TryParse(id, out _) || string.IsNullOrWhiteSpace(name))
            {
                continue;
            }
            result.Add(new CodexThreadSection(id, name, ReadText(reader, 2)));
        }
        available = true;
        return result;
    }

    internal IReadOnlyDictionary<string, List<string>> LoadThreadSectionOrder(string codexHome)
    {
        var databasePath = Path.Combine(Path.GetFullPath(codexHome), "state_5.sqlite");
        if (!File.Exists(databasePath))
        {
            return new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        }

        CodexCliService.EnsureSqliteProvider();
        using var connection = OpenDatabase(databasePath, SqliteOpenMode.ReadOnly);
        if (!TableExists(connection, "threads"))
        {
            return new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        }

        var columns = ReadColumns(connection, "threads");
        if (!columns.Contains("id") ||
            !columns.Contains("thread_section_id") ||
            !columns.Contains("section_position"))
        {
            return new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        }

        var archivedFilter = columns.Contains("archived")
            ? "COALESCE(archived, 0) = 0"
            : "1 = 1";
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT id, thread_section_id
            FROM threads
            WHERE {archivedFilter}
              AND COALESCE(thread_section_id, '') <> ''
            ORDER BY thread_section_id COLLATE NOCASE,
                     CASE WHEN section_position IS NULL THEN 1 ELSE 0 END,
                     section_position ASC,
                     rowid ASC;
            """;

        var deletedThreadIds = LoadDeletedThreadIds(codexHome);
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var threadId = ReadText(reader, 0);
            var sectionId = ReadText(reader, 1);
            if (!Guid.TryParse(threadId, out _) ||
                !Guid.TryParse(sectionId, out _) ||
                deletedThreadIds.Contains(threadId))
            {
                continue;
            }

            if (!result.TryGetValue(sectionId, out var threadIds))
            {
                threadIds = [];
                result[sectionId] = threadIds;
            }
            threadIds.Add(threadId);
        }
        return result;
    }

    public string CreateThreadSectionSafetyBackup(string codexHome)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(codexHome));
        var databasePath = Path.Combine(root, "state_5.sqlite");
        if (!File.Exists(databasePath))
        {
            throw new FileNotFoundException("找不到 Codex 聊天数据库，无法安全修改目录。", databasePath);
        }

        VerifyThreadSectionDatabaseIntegrity(databasePath);
        var backupDirectory = Path.Combine(
            root,
            "recovery-backups",
            "thread-sections-" + DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(backupDirectory);
        var backupPath = Path.Combine(backupDirectory, "state_5.sqlite");

        CodexCliService.EnsureSqliteProvider();
        using (var source = OpenDatabase(databasePath, SqliteOpenMode.ReadOnly))
        using (var destination = OpenDatabase(backupPath, SqliteOpenMode.ReadWriteCreate))
        {
            source.BackupDatabase(destination);
        }
        VerifyThreadSectionDatabaseIntegrity(backupPath);
        return backupPath;
    }

    public void EnsureThreadSectionEmpty(string codexHome, string sectionId)
    {
        if (!Guid.TryParse(sectionId, out _))
        {
            throw new ArgumentException("Codex 聊天目录 ID 无效。", nameof(sectionId));
        }

        var databasePath = Path.Combine(Path.GetFullPath(codexHome), "state_5.sqlite");
        if (!File.Exists(databasePath))
        {
            throw new FileNotFoundException("找不到 Codex 聊天数据库，无法确认目录是否为空。", databasePath);
        }

        CodexCliService.EnsureSqliteProvider();
        using var connection = OpenDatabase(databasePath, SqliteOpenMode.ReadOnly);
        if (!TableExists(connection, "threads") ||
            !ReadColumns(connection, "threads").Contains("thread_section_id"))
        {
            // Fail closed: deleting without an authoritative membership check could silently
            // remove the classification from active and archived conversations.
            throw new InvalidDataException(
                "Codex 聊天数据库缺少目录成员字段，已拒绝删除目录以保护聊天分类。");
        }

        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT 1
            FROM threads
            WHERE thread_section_id = $sectionId
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$sectionId", sectionId);
        if (command.ExecuteScalar() != null)
        {
            throw new InvalidOperationException(
                "该目录仍包含聊天（包括可能已归档的聊天）。请先移出全部聊天，再删除目录。");
        }
    }

    public void VerifyThreadSectionDatabaseIntegrity(string codexHomeOrDatabasePath)
    {
        var path = codexHomeOrDatabasePath.EndsWith(
            ".sqlite",
            StringComparison.OrdinalIgnoreCase)
            ? Path.GetFullPath(codexHomeOrDatabasePath)
            : Path.Combine(Path.GetFullPath(codexHomeOrDatabasePath), "state_5.sqlite");
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("找不到 Codex 聊天数据库。", path);
        }

        CodexCliService.EnsureSqliteProvider();
        using var connection = OpenDatabase(path, SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA integrity_check;";
        var result = Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Codex 聊天数据库完整性检查失败：" + (result ?? "无结果"));
        }
    }

    internal IReadOnlyList<UnifiedThreadRecord> ReconcileWithCodex(
        string codexHome,
        IReadOnlyList<UnifiedThreadRecord> indexedThreads,
        IReadOnlyList<CodexThreadSummary> codexThreads,
        bool preserveIndexedMissingThreads = true)
    {
        var deletedThreadIds = LoadDeletedThreadIds(codexHome);
        var indexedById = indexedThreads.ToDictionary(
            thread => thread.Id,
            StringComparer.OrdinalIgnoreCase);
        var reconciledThreadIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<UnifiedThreadRecord>(codexThreads.Count + indexedThreads.Count);
        foreach (var codexThread in codexThreads)
        {
            if (deletedThreadIds.Contains(codexThread.Id))
            {
                continue;
            }

            indexedById.TryGetValue(codexThread.Id, out var indexed);
            reconciledThreadIds.Add(codexThread.Id);
            result.Add(new UnifiedThreadRecord(
                codexThread.Id,
                FirstNonEmpty(
                    codexThread.Name,
                    indexed?.Title ?? string.Empty,
                    codexThread.Preview,
                    "未命名任务"),
                FirstNonEmptyOrEmpty(codexThread.Preview, indexed?.Preview ?? string.Empty),
                FirstNonEmptyOrEmpty(
                    codexThread.WorkingDirectory,
                    indexed?.WorkingDirectory ?? string.Empty),
                indexed?.Model ?? string.Empty,
                FirstNonEmptyOrEmpty(
                    codexThread.ModelProvider,
                    indexed?.Provider ?? string.Empty),
                codexThread.UpdatedAt != DateTimeOffset.MinValue
                    ? codexThread.UpdatedAt
                    : indexed?.UpdatedAt ?? DateTimeOffset.MinValue,
                codexThread.Archived,
                indexed?.HasUserEvent ?? true,
                FirstNonEmptyOrEmpty(codexThread.SectionId, indexed?.SectionId ?? string.Empty),
                FirstNonEmptyOrEmpty(codexThread.SectionName, indexed?.SectionName ?? string.Empty)));
        }

        // The live Codex list can be temporarily incomplete. Keep normal records
        // already read from the local index unless they were explicitly deleted.
        // Authoritative app-server callers disable this compatibility merge so a
        // deleted record cannot be resurrected from stale SQLite metadata.
        if (preserveIndexedMissingThreads)
        {
            result.AddRange(indexedThreads.Where(thread =>
                !reconciledThreadIds.Contains(thread.Id) &&
                !deletedThreadIds.Contains(thread.Id)));
        }

        return result
            .OrderByDescending(thread => thread.UpdatedAt)
            .ThenByDescending(thread => thread.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public bool ContainsThread(string codexHome, string threadId)
    {
        if (!Guid.TryParse(threadId, out _))
        {
            return false;
        }

        var databasePath = Path.Combine(Path.GetFullPath(codexHome), "state_5.sqlite");
        if (!File.Exists(databasePath))
        {
            return false;
        }

        CodexCliService.EnsureSqliteProvider();
        using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Private,
                Pooling = false,
                DefaultTimeout = 10
            }.ToString());
        connection.Open();
        if (!TableExists(connection, "threads"))
        {
            return false;
        }

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM threads WHERE id = $id LIMIT 1;";
        command.Parameters.AddWithValue("$id", threadId);
        return command.ExecuteScalar() != null;
    }

    public bool TryDeleteThreadArtifacts(string codexHome, string threadId)
    {
        if (!Guid.TryParse(threadId, out _))
        {
            return false;
        }

        try
        {
            var home = Path.TrimEndingDirectorySeparator(Path.GetFullPath(codexHome));
            var databasePath = Path.Combine(home, "state_5.sqlite");
            var threadIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { threadId };
            var rolloutPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (File.Exists(databasePath))
            {
                CodexCliService.EnsureSqliteProvider();
                using var readConnection = OpenDatabase(databasePath, SqliteOpenMode.ReadOnly);
                DiscoverSpawnedThreadIds(readConnection, threadIds);
                ReadRolloutPaths(readConnection, threadIds, rolloutPaths);
            }

            var historyRoots = new[] { "sessions", "archived_sessions", "account-switcher-conflicts" }
                .Select(name => Path.Combine(home, name))
                .ToArray();
            foreach (var id in threadIds)
            {
                foreach (var historyRoot in historyRoots.Where(Directory.Exists))
                {
                    foreach (var candidate in Directory.EnumerateFiles(
                                 historyRoot,
                                 "*" + id + "*.jsonl",
                                 SearchOption.AllDirectories))
                    {
                        rolloutPaths.Add(candidate);
                    }
                }
            }

            var validatedPaths = new List<string>(rolloutPaths.Count);
            foreach (var rolloutPath in rolloutPaths)
            {
                var candidate = Path.IsPathRooted(rolloutPath)
                    ? NormalizeFileSystemPath(rolloutPath)
                    : Path.GetFullPath(Path.Combine(home, rolloutPath));
                if (!candidate.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) ||
                    !historyRoots.Any(root => IsPathInside(candidate, root)))
                {
                    return false;
                }

                validatedPaths.Add(candidate);
            }

            foreach (var candidate in validatedPaths)
            {
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                }
            }

            if (!File.Exists(databasePath))
            {
                return true;
            }

            using var writeConnection = OpenDatabase(databasePath, SqliteOpenMode.ReadWrite);
            var hasDynamicTools = TableExists(writeConnection, "thread_dynamic_tools");
            var hasSpawnEdges = TableExists(writeConnection, "thread_spawn_edges");
            var hasThreads = TableExists(writeConnection, "threads");
            using var transaction = writeConnection.BeginTransaction();
            foreach (var id in threadIds)
            {
                DeleteThreadMetadata(
                    writeConnection,
                    transaction,
                    id,
                    hasDynamicTools,
                    hasSpawnEdges,
                    hasThreads);
            }
            transaction.Commit();
            return true;
        }
        catch (Exception ex) when (
            ex is IOException or
            UnauthorizedAccessException or
            SqliteException or
            InvalidOperationException or
            NotSupportedException or
            ArgumentException)
        {
            return false;
        }
    }

    public void RecordDeletedThread(string codexHome, string threadId)
    {
        if (!Guid.TryParse(threadId, out _))
        {
            throw new ArgumentException("Codex 任务 ID 无效。", nameof(threadId));
        }

        lock (DeletedThreadsLock)
        {
            var deleted = LoadDeletedThreadIds(codexHome);
            if (!deleted.Add(threadId))
            {
                return;
            }

            var path = Path.Combine(Path.GetFullPath(codexHome), DeletedThreadsFileName);
            var tempPath = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(
                    tempPath,
                    JsonSerializer.Serialize(deleted.OrderBy(id => id), new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tempPath, path, true);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
        }
    }

    internal static HashSet<string> LoadDeletedThreadIds(string codexHome)
    {
        var path = Path.Combine(Path.GetFullPath(codexHome), DeletedThreadsFileName);
        if (!File.Exists(path))
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            var ids = JsonSerializer.Deserialize<List<string>>(
                          AtomicFilePersistence.ReadAllTextWithRetry(path)) ?? [];
            return ids
                .Where(id => Guid.TryParse(id, out _))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    internal static void ValidateReader()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "codex-shared-history-reader-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            CodexCliService.EnsureSqliteProvider();
            var databasePath = Path.Combine(root, "state_5.sqlite");
            var service = new SharedHistoryService();
            if (service.LoadThreadSections(root, out var available).Count != 0 || available ||
                File.Exists(databasePath))
            {
                throw new InvalidOperationException("Missing section database must be unavailable and must not be created.");
            }
            using (var connection = OpenDatabase(databasePath, SqliteOpenMode.ReadWriteCreate))
            {
                if (service.LoadThreadSections(root, out available).Count != 0 || available)
                {
                    throw new InvalidOperationException("Missing section table must be unavailable.");
                }

                using var schema = connection.CreateCommand();
                foreach (var column in new[] { "name", "id" })
                {
                    schema.CommandText = $"CREATE TABLE thread_sections ({column} TEXT);";
                    schema.ExecuteNonQuery();
                    if (service.LoadThreadSections(root, out available).Count != 0 || available)
                    {
                        throw new InvalidOperationException("Section table missing required columns must be unavailable: " + column);
                    }
                    schema.CommandText = "DROP TABLE thread_sections;";
                    schema.ExecuteNonQuery();
                }

                // Appearance is optional; an empty table with both required columns is authoritative.
                schema.CommandText = "CREATE TABLE thread_sections (id TEXT PRIMARY KEY, name TEXT NOT NULL);";
                schema.ExecuteNonQuery();
                if (service.LoadThreadSections(root, out available).Count != 0 || !available ||
                    service.LoadThreadSections(root).Count != 0)
                {
                    throw new InvalidOperationException("Valid empty section table must be available.");
                }
                schema.CommandText = "DROP TABLE thread_sections;";
                schema.ExecuteNonQuery();
            }
            using (var connection = new SqliteConnection(
                       new SqliteConnectionStringBuilder
                       {
                           DataSource = databasePath,
                           Pooling = false
                       }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE threads (
                        id TEXT PRIMARY KEY,
                        title TEXT,
                        preview TEXT,
                        first_user_message TEXT,
                        cwd TEXT,
                        model TEXT,
                        model_provider TEXT,
                        source TEXT,
                        agent_path TEXT,
                        archived INTEGER,
                        has_user_event INTEGER,
                        updated_at_ms INTEGER,
                        thread_section_id TEXT,
                        section_position INTEGER
                    );
                    CREATE TABLE thread_sections (
                        id TEXT PRIMARY KEY,
                        name TEXT NOT NULL,
                        appearance TEXT
                    );
                    INSERT INTO thread_sections VALUES (
                        '01a02005-6112-7c52-a91e-3a8d5e3b8339',
                        'Test section',
                        NULL
                    );
                    INSERT INTO threads VALUES (
                        '019f4be7-aa6e-72b2-84bf-4e35b9c5f25f',
                        'Visible task',
                        'Preview',
                        'Prompt',
                        'C:\work',
                        'model',
                        'provider',
                        'vscode',
                        NULL,
                        0,
                        1,
                        1783684901000,
                        '01a02005-6112-7c52-a91e-3a8d5e3b8339',
                        1000000
                    );
                    INSERT INTO threads VALUES (
                        '019f4be7-aa6e-72b2-84bf-4e35b9c5f260',
                        'Subagent task',
                        '',
                        '',
                        'C:\work',
                        'model',
                        'provider',
                        '{"subagent":{}}',
                        '/root/worker',
                        0,
                        0,
                        1783684902000,
                        NULL,
                        NULL
                    );
                    """;
                command.ExecuteNonQuery();
            }

            var records = new SharedHistoryService().Load(root);
            if (records.Count != 1 ||
                records[0].Title != "Visible task" ||
                records[0].WorkingDirectory != @"C:\work" ||
                records[0].SectionId != "01a02005-6112-7c52-a91e-3a8d5e3b8339" ||
                records[0].SectionName != "Test section")
            {
                throw new InvalidOperationException("Unified shared history reader validation failed.");
            }

            var sections = service.LoadThreadSections(root, out available);
            if (!available ||
                sections is not [{ Id: "01a02005-6112-7c52-a91e-3a8d5e3b8339", Name: "Test section" }] ||
                !service.LoadThreadSections(root).SequenceEqual(sections))
            {
                throw new InvalidOperationException("Unified shared history section reader validation failed.");
            }
            var sectionOrder = service.LoadThreadSectionOrder(root);
            if (!sectionOrder.TryGetValue(sections[0].Id, out var orderedThreadIds) ||
                orderedThreadIds is not ["019f4be7-aa6e-72b2-84bf-4e35b9c5f25f"])
            {
                throw new InvalidOperationException("Unified shared history section order reader validation failed.");
            }

            var activeMemberRejected = false;
            try
            {
                service.EnsureThreadSectionEmpty(root, sections[0].Id);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("仍包含聊天", StringComparison.Ordinal))
            {
                activeMemberRejected = true;
            }
            if (!activeMemberRejected)
            {
                throw new InvalidOperationException("Active thread-section membership was not protected.");
            }

            using (var connection = OpenDatabase(databasePath, SqliteOpenMode.ReadWrite))
            {
                using var archive = connection.CreateCommand();
                archive.CommandText = "UPDATE threads SET archived = 1;";
                archive.ExecuteNonQuery();
            }
            var archivedMemberRejected = false;
            try
            {
                service.EnsureThreadSectionEmpty(root, sections[0].Id);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("仍包含聊天", StringComparison.Ordinal))
            {
                archivedMemberRejected = true;
            }
            if (!archivedMemberRejected)
            {
                throw new InvalidOperationException("Archived thread-section membership was not protected.");
            }

            using (var connection = OpenDatabase(databasePath, SqliteOpenMode.ReadWrite))
            {
                using var clearSection = connection.CreateCommand();
                clearSection.CommandText = "UPDATE threads SET thread_section_id = NULL;";
                clearSection.ExecuteNonQuery();
            }
            service.EnsureThreadSectionEmpty(root, sections[0].Id);

            var backupPath = service.CreateThreadSectionSafetyBackup(root);
            if (!File.Exists(backupPath) ||
                !service.LoadThreadSections(Path.GetDirectoryName(backupPath)!)
                    .Any(section => section.Id == sections[0].Id))
            {
                throw new InvalidOperationException("Thread section safety backup validation failed.");
            }
            service.VerifyThreadSectionDatabaseIntegrity(root);
            service.VerifyThreadSectionDatabaseIntegrity(backupPath);

            var retainedThread = new UnifiedThreadRecord(
                "019f4be7-aa6e-72b2-84bf-4e35b9c5f261",
                "Locally indexed task",
                "Local preview",
                @"C:\local",
                "local-model",
                "local-provider",
                DateTimeOffset.FromUnixTimeSeconds(1783685001),
                false,
                true);
            var deletedThread = new UnifiedThreadRecord(
                "019f4be7-aa6e-72b2-84bf-4e35b9c5f262",
                "Deleted task",
                "Deleted preview",
                @"C:\deleted",
                "deleted-model",
                "deleted-provider",
                DateTimeOffset.FromUnixTimeSeconds(1783685101),
                false,
                true);
            service.RecordDeletedThread(root, deletedThread.Id);
            var reconciled = service.ReconcileWithCodex(
                root,
                [records[0], retainedThread, deletedThread],
                [
                    new CodexThreadSummary(
                        records[0].Id,
                        "Codex display name",
                        "Current preview",
                        @"C:\current",
                        "current-provider",
                        DateTimeOffset.FromUnixTimeSeconds(1783685901),
                        false)
                ]);
            var authoritative = reconciled.SingleOrDefault(thread => thread.Id == records[0].Id);
            var retained = reconciled.SingleOrDefault(thread => thread.Id == retainedThread.Id);
            if (reconciled.Count != 2 ||
                authoritative?.Title != "Codex display name" ||
                authoritative.Preview != "Current preview" ||
                authoritative.WorkingDirectory != @"C:\current" ||
                authoritative.Model != "model" ||
                authoritative.Provider != "current-provider" ||
                retained != retainedThread ||
                reconciled.Any(thread => thread.Id == deletedThread.Id))
            {
                throw new InvalidOperationException("Codex authoritative history reconciliation failed.");
            }

            var authoritativeOnly = service.ReconcileWithCodex(
                root,
                [records[0], retainedThread, deletedThread],
                [new CodexThreadSummary(
                    records[0].Id,
                    "Codex display name",
                    "Current preview",
                    @"C:\current",
                    "current-provider",
                    DateTimeOffset.FromUnixTimeSeconds(1783685901),
                    false)],
                preserveIndexedMissingThreads: false);
            if (authoritativeOnly.Count != 1 || authoritativeOnly[0].Id != records[0].Id)
            {
                throw new InvalidOperationException(
                    "Authoritative Codex history must not resurrect missing indexed threads.");
            }

            ValidateThreadArtifactDeletion(root);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void ValidateThreadArtifactDeletion(string root)
    {
        const string parentId = "019f4be7-aa6e-72b2-84bf-4e35b9c5f270";
        const string childId = "019f4be7-aa6e-72b2-84bf-4e35b9c5f271";
        var parentPath = Path.Combine(root, "sessions", "2026", "08", "08", "rollout-" + parentId + ".jsonl");
        var childPath = Path.Combine(root, "archived_sessions", "rollout-" + childId + ".jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(parentPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(childPath)!);
        File.WriteAllText(parentPath, "parent\n");
        File.WriteAllText(childPath, "child\n");

        var databasePath = Path.Combine(root, "state_5.sqlite");
        using (var connection = OpenDatabase(databasePath, SqliteOpenMode.ReadWrite))
        {
            if (!ReadColumns(connection, "threads").Contains("rollout_path"))
            {
                using var alter = connection.CreateCommand();
                alter.CommandText = "ALTER TABLE threads ADD COLUMN rollout_path TEXT;";
                alter.ExecuteNonQuery();
            }

            using var command = connection.CreateCommand();
            command.CommandText = """
                DELETE FROM threads;
                CREATE TABLE IF NOT EXISTS thread_dynamic_tools (
                    thread_id TEXT NOT NULL,
                    position INTEGER NOT NULL);
                CREATE TABLE IF NOT EXISTS thread_spawn_edges (
                    parent_thread_id TEXT NOT NULL,
                    child_thread_id TEXT NOT NULL,
                    status TEXT);
                DELETE FROM thread_dynamic_tools;
                DELETE FROM thread_spawn_edges;
                INSERT INTO threads (id, rollout_path) VALUES ($parent, $parentPath);
                INSERT INTO threads (id, rollout_path) VALUES ($child, $childPath);
                INSERT INTO thread_dynamic_tools (thread_id, position) VALUES ($child, 0);
                INSERT INTO thread_spawn_edges (parent_thread_id, child_thread_id, status)
                VALUES ($parent, $child, 'completed');
                """;
            command.Parameters.AddWithValue("$parent", parentId);
            command.Parameters.AddWithValue("$parentPath", parentPath);
            command.Parameters.AddWithValue("$child", childId);
            command.Parameters.AddWithValue("$childPath", childPath);
            command.ExecuteNonQuery();
        }

        var service = new SharedHistoryService();
        if (!service.TryDeleteThreadArtifacts(root, parentId) ||
            File.Exists(parentPath) ||
            File.Exists(childPath))
        {
            throw new InvalidOperationException("Local thread artifact deletion validation failed.");
        }

        using var verify = OpenDatabase(databasePath, SqliteOpenMode.ReadOnly);
        foreach (var table in new[] { "threads", "thread_dynamic_tools", "thread_spawn_edges" })
        {
            using var count = verify.CreateCommand();
            count.CommandText = $"SELECT COUNT(*) FROM {table};";
            if (Convert.ToInt64(count.ExecuteScalar()) != 0)
            {
                throw new InvalidOperationException("Deleted thread metadata remained in " + table + ".");
            }
        }
    }

    private static SqliteConnection OpenDatabase(string databasePath, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = mode,
                Cache = SqliteCacheMode.Private,
                Pooling = false,
                DefaultTimeout = 5
            }.ToString());
        connection.Open();
        using var timeout = connection.CreateCommand();
        timeout.CommandText = "PRAGMA busy_timeout = 5000;";
        timeout.ExecuteNonQuery();
        return connection;
    }

    private static void DiscoverSpawnedThreadIds(
        SqliteConnection connection,
        HashSet<string> threadIds)
    {
        if (!TableExists(connection, "thread_spawn_edges"))
        {
            return;
        }

        var pending = new Queue<string>(threadIds);
        while (pending.Count > 0)
        {
            using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT child_thread_id FROM thread_spawn_edges WHERE parent_thread_id = $id;";
            command.Parameters.AddWithValue("$id", pending.Dequeue());
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var childId = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                if (Guid.TryParse(childId, out _) && threadIds.Add(childId))
                {
                    pending.Enqueue(childId);
                }
            }
        }
    }

    private static void ReadRolloutPaths(
        SqliteConnection connection,
        IReadOnlySet<string> threadIds,
        HashSet<string> rolloutPaths)
    {
        if (!TableExists(connection, "threads") ||
            !ReadColumns(connection, "threads").Contains("rollout_path"))
        {
            return;
        }

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT rollout_path FROM threads WHERE id = $id LIMIT 1;";
        var idParameter = command.Parameters.Add("$id", SqliteType.Text);
        foreach (var id in threadIds)
        {
            idParameter.Value = id;
            var path = Convert.ToString(command.ExecuteScalar());
            if (!string.IsNullOrWhiteSpace(path))
            {
                rolloutPaths.Add(path);
            }
        }
    }

    private static void DeleteThreadMetadata(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string threadId,
        bool hasDynamicTools,
        bool hasSpawnEdges,
        bool hasThreads)
    {
        if (hasDynamicTools)
        {
            ExecuteDelete(
                connection,
                transaction,
                "DELETE FROM thread_dynamic_tools WHERE thread_id = $id;",
                threadId);
        }
        if (hasSpawnEdges)
        {
            ExecuteDelete(
                connection,
                transaction,
                "DELETE FROM thread_spawn_edges WHERE parent_thread_id = $id OR child_thread_id = $id;",
                threadId);
        }
        if (hasThreads)
        {
            ExecuteDelete(connection, transaction, "DELETE FROM threads WHERE id = $id;", threadId);
        }
    }

    private static void ExecuteDelete(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        string threadId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", threadId);
        command.ExecuteNonQuery();
    }

    private static string NormalizeFileSystemPath(string path)
    {
        var normalized = path.StartsWith(@"\\?\", StringComparison.Ordinal)
            ? path[4..]
            : path;
        return Path.GetFullPath(normalized);
    }

    private static bool IsPathInside(string path, string root)
    {
        var fullPath = NormalizeFileSystemPath(path);
        var fullRoot = Path.TrimEndingDirectorySeparator(NormalizeFileSystemPath(root));
        var relative = Path.GetRelativePath(fullRoot, fullPath);
        return !Path.IsPathRooted(relative) &&
               !relative.Equals("..", StringComparison.Ordinal) &&
               !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static string BuildUpdatedMillisecondsExpression(HashSet<string> columns)
    {
        var candidates = new List<string>();
        if (columns.Contains("recency_at_ms"))
        {
            candidates.Add("NULLIF(\"recency_at_ms\", 0)");
        }
        if (columns.Contains("updated_at_ms"))
        {
            candidates.Add("NULLIF(\"updated_at_ms\", 0)");
        }
        if (columns.Contains("recency_at"))
        {
            candidates.Add("NULLIF(\"recency_at\", 0) * 1000");
        }
        if (columns.Contains("updated_at"))
        {
            candidates.Add("NULLIF(\"updated_at\", 0) * 1000");
        }
        if (columns.Contains("created_at_ms"))
        {
            candidates.Add("NULLIF(\"created_at_ms\", 0)");
        }
        if (columns.Contains("created_at"))
        {
            candidates.Add("NULLIF(\"created_at\", 0) * 1000");
        }

        if (candidates.Count == 0)
        {
            return "0";
        }

        var normalizedCandidates = candidates.Select(candidate => $"COALESCE({candidate}, 0)");
        if (candidates.Count == 1)
        {
            return normalizedCandidates.Single();
        }

        return $"MAX({string.Join(", ", normalizedCandidates)})";
    }

    private static string BuildVisibleThreadFilter(HashSet<string> columns)
    {
        var filters = new List<string>();
        if (columns.Contains("agent_path"))
        {
            filters.Add("COALESCE(\"agent_path\", '') = ''");
        }
        if (columns.Contains("source"))
        {
            filters.Add("COALESCE(\"source\", '') NOT LIKE '%subagent%'");
        }

        return filters.Count == 0 ? "1 = 1" : string.Join(" AND ", filters);
    }

    private static string TextColumn(HashSet<string> columns, string name)
    {
        return columns.Contains(name) ? $"COALESCE(\"{name}\", '')" : "''";
    }

    private static string IntegerColumn(HashSet<string> columns, string name)
    {
        return columns.Contains(name) ? $"COALESCE(\"{name}\", 0)" : "0";
    }

    private static HashSet<string> ReadColumns(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info(\"{table}\");";
        using var reader = command.ExecuteReader();
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            columns.Add(reader.GetString(1));
        }
        return columns;
    }

    private static bool TableExists(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1;";
        command.Parameters.AddWithValue("$name", table);
        return command.ExecuteScalar() != null;
    }

    private static string ReadText(SqliteDataReader reader, int ordinal)
    {
        return reader.IsDBNull(ordinal) ? "" : Convert.ToString(reader.GetValue(ordinal)) ?? "";
    }

    private static string NormalizeLine(string value)
    {
        return string.Join(" ", value
                .Replace('\r', ' ')
                .Replace('\n', ' ')
                .Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Trim();
    }

    private static string NormalizePathForDisplay(string path)
    {
        const string extendedPrefix = @"\\?\";
        return path.StartsWith(extendedPrefix, StringComparison.OrdinalIgnoreCase)
            ? path[extendedPrefix.Length..]
            : path;
    }

    private static DateTimeOffset FromUnixMilliseconds(long value)
    {
        if (value <= 0)
        {
            return DateTimeOffset.MinValue;
        }

        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(value).ToLocalTime();
        }
        catch (ArgumentOutOfRangeException)
        {
            return DateTimeOffset.MinValue;
        }
    }

    private static string FirstNonEmpty(params string[] values)
    {
        return values.First(value => !string.IsNullOrWhiteSpace(value));
    }

    private static string FirstNonEmptyOrEmpty(params string[] values)
    {
        return values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;
    }

}
