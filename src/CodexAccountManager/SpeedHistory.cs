using Microsoft.Data.Sqlite;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace CodexAccountManager;

// A single timeline for local Codex sessions. Nothing from the chat, account or
// filesystem path goes into the database. Checkpoints and dedup keys are opaque.
internal sealed class SpeedHistory(string root, string home) : IDisposable
{
    private static readonly TimeSpan Retention = TimeSpan.FromDays(32);
    private const int Chunk = 2 * 1024 * 1024;
    private readonly CancellationTokenSource _stop = new();
    private readonly ComposerStatisticsReader _timing = new(home);
    private readonly ConcurrentDictionary<string, byte> _dirty = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Cursor> _active = new(StringComparer.OrdinalIgnoreCase);
    // Share only recent measurements. The aggregate database has no thread IDs.
    private readonly ConcurrentDictionary<Guid, ComposerSpeedSample[]> _recent = new();
    private string Sessions => Path.Combine(home, "sessions");
    private DateTimeOffset _nextScan, _nextPrune;
    private Task? _worker;

    private sealed class Cursor(Guid thread, long created)
    {
        internal readonly List<(byte[] Key, ComposerSpeedSample Sample)> Batch = [];
        internal readonly long Created = created;
        internal readonly byte[] Key = Digest(thread.ToString("D"));
        internal long Offset, Modified, Saved, Length = -1;
        internal DateTimeOffset Touched;
        internal ComposerStatisticsReader.SampleAccumulator Parser = null!;
    }

    private static byte[] Digest(string key) => SHA256.HashData(Encoding.UTF8.GetBytes(key))[..16];

    private static byte[] SampleKey(Guid thread, DateTimeOffset at, long output, string? id) =>
        Digest(string.IsNullOrEmpty(id)
            ? FormattableString.Invariant($"{thread:D}/{at.UtcTicks}/{output}")
            : "response/" + id);

    internal ComposerSpeedSample[] Recent(Guid thread) =>
        _recent.TryGetValue(thread, out var samples) ? samples : [];

    // On a cold switch the desktop may have evicted the short-lived request
    // trace. Recover a duration only for an exact response in this rollout,
    // never for another conversation merely because its timestamp is close.
    internal Func<DateTimeOffset, long, string?, long?> RestoreDurations(Guid thread, DateTimeOffset now)
    {
        Dictionary<(long, long, string), long>? index = null;
        return (at, tokens, id) =>
        {
            if (at > now || now - at > ComposerSpeedSample.Period) return null;
            if (index == null)
            {
                index = [];
                try
                {
                    if (!File.Exists(Database(root))) return null;
                    using var db = Open(root, write: false);
                    using var query = db.CreateCommand();
                    query.CommandText = "SELECT at_ms,tokens,hex(k),duration_ms FROM samples WHERE at_ms BETWEEN $start AND $end";
                    query.Parameters.AddWithValue("$start", (now - ComposerSpeedSample.Period).ToUnixTimeMilliseconds());
                    query.Parameters.AddWithValue("$end", now.ToUnixTimeMilliseconds());
                    using var rows = query.ExecuteReader();
                    while (rows.Read())
                        index[(rows.GetInt64(0), rows.GetInt64(1), rows.GetString(2))] = rows.GetInt64(3);
                }
                catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
                { return null; }
            }
            var key = (at.ToUnixTimeMilliseconds(), tokens, Convert.ToHexString(SampleKey(thread, at, tokens, id)));
            return index.TryGetValue(key, out var ms) ? ms : null;
        };
    }

    internal static SpeedHistory Start(string root)
    {
        var history = new SpeedHistory(root, CodexCliService.GetDefaultCodexHome());
        history._worker = Task.Run(history.Collect);
        return history;
    }

    public void Dispose()
    {
        _stop.Cancel();
        if (_worker == null) _stop.Dispose();
        else _ = _worker.ContinueWith(_ => _stop.Dispose(), TaskScheduler.Default);
    }

    private async Task Collect()
    {
        FileSystemWatcher? watcher = null;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    if (watcher == null && Directory.Exists(Sessions))
                    {
                        try
                        {
                            watcher = new FileSystemWatcher(Sessions, "rollout-*.jsonl")
                            {
                                IncludeSubdirectories = true,
                                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
                            };
                            watcher.Changed += (_, e) => _dirty[e.FullPath] = 0;
                            watcher.Created += (_, e) => _dirty[e.FullPath] = 0;
                            watcher.Renamed += (_, e) => _dirty[e.FullPath] = 0;
                            watcher.EnableRaisingEvents = true;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                        {
                            watcher?.Dispose();
                            watcher = null;
                        }
                    }
                    var now = DateTimeOffset.UtcNow;
                    Scan(now, force: false);
                    if (watcher == null && _nextScan > now.AddSeconds(2)) _nextScan = now.AddSeconds(2);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Keep file/database errors away from the manager and retry from disk.
                    _active.Clear();
                    _nextScan = default;
                    await Task.Delay(5000, _stop.Token).ConfigureAwait(false);
                }
                await Task.Delay(500, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        finally { watcher?.Dispose(); }
    }

    internal void Scan(DateTimeOffset now, bool force = true)
    {
        // Backfill only the visible windows. Older measurements already stored
        // locally survive restarts without rescanning months of chat logs.
        var cutoff = now.AddHours(-26);
        if (force || now >= _nextScan)
        {
            if (Directory.Exists(Sessions))
            {
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true, IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                };
                foreach (var file in new DirectoryInfo(Sessions).EnumerateFiles("rollout-*.jsonl", options))
                {
                    if (_stop.IsCancellationRequested) return;
                    if (file.LastWriteTimeUtc >= cutoff.UtcDateTime) _dirty[file.FullName] = 0;
                }
            }
            _nextScan = now.AddSeconds(60);
            foreach (var pair in _recent)
                if (pair.Value.Length == 0 || now - pair.Value[^1].At > ComposerSpeedSample.Period)
                    _recent.TryRemove(pair.Key, out _);
        }
        foreach (var (path, cursor) in _active.ToArray())
        {
            if (now - cursor.Touched > TimeSpan.FromMinutes(3)) _active.Remove(path);
            else if (cursor.Parser.AwaitingTiming || now - cursor.Touched < TimeSpan.FromSeconds(2))
                _dirty[path] = 0;
        }
        if (_dirty.IsEmpty && now < _nextPrune) return;
        using var db = Open(root, write: true);
        if (now >= _nextPrune)
        {
            using var clean = db.CreateCommand();
            clean.CommandText = """
                CREATE TABLE IF NOT EXISTS samples (k BLOB PRIMARY KEY, at_ms INTEGER, tokens INTEGER, duration_ms INTEGER) WITHOUT ROWID;
                CREATE INDEX IF NOT EXISTS by_time ON samples(at_ms);
                CREATE TABLE IF NOT EXISTS positions (k BLOB PRIMARY KEY, created INTEGER, pos INTEGER, modified INTEGER) WITHOUT ROWID;
                DELETE FROM samples WHERE at_ms < $cutoff;
                DELETE FROM positions WHERE modified < $ticks;
                """;
            clean.Parameters.AddWithValue("$cutoff", (now - Retention).ToUnixTimeMilliseconds());
            clean.Parameters.AddWithValue("$ticks", (now - Retention).UtcTicks);
            clean.ExecuteNonQuery();
            _nextPrune = now.AddHours(3);
        }
        foreach (var path in _dirty.Keys)
        {
            if (_stop.IsCancellationRequested) return;
            _dirty.TryRemove(path, out _);
            try { ReadSession(db, new FileInfo(path), cutoff, now); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
            {
                _active.Remove(path);
                _dirty[path] = 0;
            }
        }
    }

    private void ReadSession(SqliteConnection db, FileInfo file, DateTimeOffset cutoff, DateTimeOffset now)
    {
        var name = Path.GetFileNameWithoutExtension(file.Name);
        if (!file.Exists || file.LastWriteTimeUtc < cutoff.UtcDateTime ||
            (file.Attributes & FileAttributes.ReparsePoint) != 0 || name.Length < 36 ||
            !Guid.TryParseExact(name.AsSpan()[^36..], "D", out var thread)) return;
        var created = file.CreationTimeUtc.Ticks;
        var modified = file.LastWriteTimeUtc.Ticks;
        using var requests = new ComposerStatisticsReader.RequestTimings(_timing, thread);

        if (!_active.TryGetValue(file.FullName, out var cursor) || cursor.Created != created ||
            file.Length < cursor.Length || (file.Length == cursor.Length && modified != cursor.Modified))
        {
            if (cursor != null) _recent.TryRemove(thread, out _);
            cursor = new Cursor(thread, created);
            cursor.Parser = new((sample, id) =>
            {
                cursor.Batch.Add((SampleKey(thread, sample.At, sample.OutputTokens, id), sample));
            });
            using var find = db.CreateCommand();
            find.CommandText = "SELECT pos,modified FROM positions WHERE k=$k AND created=$created";
            find.Parameters.AddWithValue("$k", cursor.Key);
            find.Parameters.AddWithValue("$created", created);
            using var previous = find.ExecuteReader();
            if (previous.Read())
            {
                var pos = previous.GetInt64(0);
                if (pos == file.Length && previous.GetInt64(1) == modified) return;
                // Replay a little context after a restart so a response spanning
                // the hand-off can still be timed. Replayed samples are idempotent.
                if (pos >= 0 && pos < file.Length)
                {
                    cursor.Saved = pos;
                    cursor.Offset = Math.Max(0, pos - 256 * 1024);
                }
            }
            _active[file.FullName] = cursor;
        }
        cursor.Parser.RetryTiming(now, cutoff, requests.Start);
        if (file.Length == cursor.Length && modified == cursor.Modified && cursor.Batch.Count == 0) return;
        cursor.Touched = now;
        cursor.Length = file.Length;
        cursor.Modified = modified;
        using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = System.Buffers.ArrayPool<byte>.Shared.Rent(Chunk);
        try
        {
            while (cursor.Offset < cursor.Length)
            {
                if (_stop.IsCancellationRequested) return;
                stream.Position = cursor.Offset;
                var count = (int)Math.Min(Chunk, cursor.Length - cursor.Offset);
                stream.ReadExactly(bytes, 0, count);
                var data = bytes.AsSpan(0, count);
                var complete = data.LastIndexOf((byte)'\n') + 1;
                if (complete == 0)
                {
                    if (count < Chunk) break; // Finish a split JSON record on the next write.
                    cursor.Offset += count; // Skip an oversized payload, never buffer chat attachments.
                    continue;
                }
                cursor.Parser.Feed(data[..complete], cutoff, now, requests.Start);
                cursor.Offset += complete;
            }
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(bytes, clearArray: true); }
        if (cursor.Batch.Count == 0 && cursor.Offset - cursor.Saved < Chunk) return;
        using var tx = db.BeginTransaction();
        using var insert = db.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = "INSERT OR IGNORE INTO samples VALUES ($k,$at,$out,$ms)";
        var key = insert.Parameters.Add("$k", SqliteType.Blob);
        var at = insert.Parameters.Add("$at", SqliteType.Integer);
        var tokens = insert.Parameters.Add("$out", SqliteType.Integer);
        var duration = insert.Parameters.Add("$ms", SqliteType.Integer);
        foreach (var (hash, sample) in cursor.Batch)
        {
            if (sample.At < cutoff || sample.At > now.AddMinutes(1)) continue;
            key.Value = hash;
            at.Value = sample.At.ToUnixTimeMilliseconds();
            tokens.Value = sample.OutputTokens;
            duration.Value = sample.Milliseconds;
            insert.ExecuteNonQuery();
        }
        using var save = db.CreateCommand();
        save.Transaction = tx;
        save.CommandText = "INSERT OR REPLACE INTO positions VALUES ($k,$created,$pos,$modified)";
        save.Parameters.AddWithValue("$k", cursor.Key);
        save.Parameters.AddWithValue("$created", created);
        save.Parameters.AddWithValue("$pos", cursor.Offset);
        save.Parameters.AddWithValue("$modified", modified);
        save.ExecuteNonQuery();
        tx.Commit();
        if (cursor.Batch.Count != 0)
        {
            var recent = Recent(thread).Concat(cursor.Batch.Select(s => s.Sample))
                .Where(s => s.At <= now.AddSeconds(1) && now - s.At <= ComposerSpeedSample.Period)
                .DistinctBy(s => (s.At, s.OutputTokens)).OrderBy(s => s.At).TakeLast(4096).ToArray();
            if (recent.Length > 0) _recent[thread] = recent;
        }
        cursor.Saved = cursor.Offset;
        cursor.Batch.Clear();
    }

    // Pre-2.4.39 previews timed individual output items. Keep their rows and
    // checkpoints isolated so the new clock can replay the original logs.
    private static string Database(string directory) => Path.Combine(directory, "request-speed.sqlite");

    private static SqliteConnection Open(string directory, bool write)
    {
        CodexCliService.EnsureSqliteProvider();
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Database(directory), Pooling = false, DefaultTimeout = 1,
            Mode = write ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadOnly
        }.ToString());
        try { db.Open(); return db; }
        catch { db.Dispose(); throw; }
    }

    internal static ComposerSpeedSample[] Read(string directory, DateTimeOffset from, DateTimeOffset through)
    {
        if (!File.Exists(Database(directory))) return [];
        using var db = Open(directory, write: false);
        using var query = db.CreateCommand();
        query.CommandText = """
            SELECT at_ms,tokens,duration_ms FROM samples
            WHERE at_ms BETWEEN $from AND $through AND tokens>0 AND duration_ms BETWEEN 250 AND 3600000
            ORDER BY at_ms
            """;
        query.Parameters.AddWithValue("$from", from.ToUnixTimeMilliseconds());
        query.Parameters.AddWithValue("$through", through.ToUnixTimeMilliseconds());
        using var rows = query.ExecuteReader();
        var samples = new List<ComposerSpeedSample>();
        while (rows.Read())
            samples.Add(new(DateTimeOffset.FromUnixTimeMilliseconds(rows.GetInt64(0)), rows.GetInt64(1), rows.GetInt64(2)));
        return samples.ToArray();
    }
}
