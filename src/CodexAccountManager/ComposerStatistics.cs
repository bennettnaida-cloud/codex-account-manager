using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace CodexAccountManager;

internal readonly record struct ComposerAccount(DateTimeOffset Since, double? FiveHour, bool IsApi);

internal readonly record struct ComposerStatistics(double? TokensPerSecond, double? CachePercent,
    double? ContextPercent, double? FiveHourPercent = null)
{
    internal DateTimeOffset? ObservedReset { get; init; }
    internal bool ObservedLimits { get; init; }

    internal ComposerStatistics ForAccount(ComposerAccount account, DateTimeOffset now) =>
        this with
        {
            FiveHourPercent = account.IsApi ? null :
            ObservedLimits && ObservedReset > now ? FiveHourPercent :
            ObservedLimits && ObservedReset == null ? null : account.FiveHour
        };

    internal static double? FiveHour(AccountUsageSummary? usage, bool compatibleApi, DateTimeOffset now)
    {
        if (compatibleApi || usage?.GetQuotaWindow(AccountQuotaWindowKind.FiveHour) is not
            { UsedPercent: >= 0 and <= 100, WindowMinutes: 300 } quota || quota.ResetAtUtc <= now)
            return null;
        return quota.RemainingPercent;
    }
}

// Only read the selected local thread. An unknown route must never fall back to
// the newest file: another pane, the CLI or a background task may be writing it.
internal sealed class ComposerStatisticsReader(string home, SpeedHistory? shared = null)
{
    private const int MaxBytes = 8 * 1024 * 1024;
    private Guid? _thread;
    private string? _path;
    private long _length = -1;
    private long _modified;
    private DateTimeOffset _cutoff;
    private long _offset;
    private long _created;
    private SampleAccumulator _samples = new();
    internal Guid? ThreadId => _thread;
    internal ComposerSpeedSample[] FrameHistory { get; private set; } = [];
    internal ComposerSpeedSample[] Recent(DateTimeOffset now)
    {
        var local = _samples.Recent(now);
        if (_thread is not { } id || shared?.Recent(id) is not { Length: > 0 } saved) return local;
        var since = _cutoff.ToUnixTimeMilliseconds();
        return local.Concat(saved.Where(s => s.At <= now && now - s.At <= ComposerSpeedSample.Period &&
                                             s.At.ToUnixTimeMilliseconds() - s.Milliseconds >= since))
            .DistinctBy(s => (s.At, s.OutputTokens)).OrderBy(s => s.At).ToArray();
    }

    internal ComposerStatistics Read(DateTimeOffset cutoff)
    {
        var started = Environment.TickCount64;
        var selected = SelectedThread();
        var switching = selected != _thread || cutoff != _cutoff;
        var stats = ReadSelected(selected, cutoff);
        // Recheck the owner after a cold read. SQLite and a large rollout can
        // finish after the user has moved on to a different conversation.
        if (switching || Environment.TickCount64 - started > 150)
        {
            var current = SelectedThread();
            if (selected != current) stats = ReadSelected(current, cutoff);
        }
        FrameHistory = Recent(DateTimeOffset.UtcNow);
        return FrameHistory.Length == 0 ? stats : stats with { TokensPerSecond = FrameHistory[^1].Speed };
    }

    private ComposerStatistics ReadSelected(Guid? selected, DateTimeOffset cutoff)
    {
        if (selected != _thread || _cutoff != cutoff)
        {
            _thread = selected;
            _cutoff = cutoff;
            _path = null;
            _length = -1;
            _samples = new();
        }
        if (selected == null) return default;
        _path ??= RolloutPath(selected.Value);
        if (_path == null) return default;
        var file = new FileInfo(_path);
        if (!file.Exists)
        {
            _path = null;
            _length = -1;
            _samples = new();
            return default;
        }
        var now = DateTimeOffset.UtcNow;
        using var requests = new RequestTimings(this, selected.Value);
        _samples.RetryTiming(now, cutoff, requests.Start);
        if (file.Length == _length && file.LastWriteTimeUtc.Ticks == _modified &&
            file.CreationTimeUtc.Ticks == _created) return _samples.Stats;
        using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
        var end = stream.Length;
        // Read only new complete lines after a bounded first read. A partial last
        // line is retried on the next append. Never retain the raw conversation.
        var reset = _length == -1 || end <= _length || file.CreationTimeUtc.Ticks != _created ||
                    end - _offset > MaxBytes;
        var from = reset ? Math.Max(0, end - MaxBytes) : _offset;
        var count = (int)(end - from);
        var bytes = System.Buffers.ArrayPool<byte>.Shared.Rent(count);
        try
        {
            stream.Position = from;
            stream.ReadExactly(bytes, 0, count);
            var data = bytes.AsSpan(0, count);
            var complete = data.LastIndexOf((byte)'\n') + 1;
            data = data[..complete];
            if (reset && from > 0)
            {
                var boundary = data.IndexOf((byte)'\n');
                data = boundary < 0 ? [] : data[(boundary + 1)..];
            }
            if (reset) _samples = new();
            _samples.Feed(data, cutoff, now, requests.Start,
                reset ? shared?.RestoreDurations(selected.Value, now) : null);
            _created = file.CreationTimeUtc.Ticks;
            _offset = from + complete;
            _modified = file.LastWriteTimeUtc.Ticks;
            _length = end;
            return _samples.Stats;
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(bytes, clearArray: true); }
    }

    private SqliteConnection OpenReadOnly(string file)
    {
        CodexCliService.EnsureSqliteProvider();
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(home, file),
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 1
        }.ToString());
        try { db.Open(); return db; }
        catch { db.Dispose(); throw; }
    }

    private Guid? SelectedThread()
    {
        using var db = OpenReadOnly(".codex-global-state.sqlite");
        return SelectedThread(db);
    }

    internal static Guid? SelectedThread(SqliteConnection db)
    {
        using var command = db.CreateCommand();
        // The desktop can retain a different last route for every signed-in account.
        // One SQLite statement keeps the active owner and its route in the same snapshot.
        command.CommandText = """
            SELECT value FROM settings WHERE key='desktop-last-route-v1' AND scope=COALESCE((
                SELECT 'electron-owner-atoms:' || json_extract(value, '$')
                  FROM settings WHERE scope='global' AND key='electron-renderer-content-owner'
            ), 'electron-owner-atoms:signed-out')
            """;
        if (command.ExecuteScalar() is not string text) return null;
        using var json = JsonDocument.Parse(text);
        var route = json.RootElement.TryGetProperty("route", out var r) ? r.GetString() : null;
        const string prefix = "/local/";
        if (route?.StartsWith(prefix, StringComparison.Ordinal) != true) return null;
        var part = route.AsSpan(prefix.Length);
        var suffix = part.IndexOfAny('?', '#');
        if (suffix >= 0) part = part[..suffix];
        return Guid.TryParseExact(part.TrimEnd('/'), "D", out var id) ? id : null;
    }

    private string? RolloutPath(Guid id)
    {
        using var db = OpenReadOnly("state_5.sqlite");
        using var command = db.CreateCommand();
        command.CommandText = "SELECT rollout_path FROM threads WHERE id=$id AND archived=0";
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        if (command.ExecuteScalar() is not string file || !Path.IsPathFullyQualified(file)) return null;
        static string Full(string name) => Path.GetFullPath(name.StartsWith(@"\\?\", StringComparison.Ordinal)
            && name.Length > 6 && name[5] == ':' ? name[4..] : name);
        var path = Full(file);
        var realHome = new DirectoryInfo(home).ResolveLinkTarget(true)?.FullName ?? home;
        bool UnderSessions(string root) => path.StartsWith(
            Path.Combine(Full(root), "sessions") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        return (UnderSessions(home) || UnderSessions(realHome)) &&
            Path.GetFileName(path).StartsWith("rollout-", StringComparison.OrdinalIgnoreCase) &&
            path.EndsWith($"-{id:D}.jsonl", StringComparison.OrdinalIgnoreCase) ? path : null;
    }

    // Item timestamps begin after the model has already been running. Pair each
    // usage record with the model request on this thread, including first-token
    // latency. A post-sampling boundary prevents reusing the previous request.
    internal sealed class RequestTimings(ComposerStatisticsReader owner, Guid thread) : IDisposable
    {
        private SqliteConnection? _logs;
        private bool _unavailable;

        internal long? Start(long endMs)
        {
            if (_unavailable) return null;
            try
            {
                _logs ??= owner.OpenReadOnly("logs_2.sqlite");
                return FindRequestStart(_logs, thread, endMs);
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                _unavailable = true;
                return null;
            }
        }

        public void Dispose() => _logs?.Dispose();
    }

    internal static long? FindRequestStart(SqliteConnection db, Guid id, long endMs)
    {
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT ts * 1000 + ts_nanos / 1000000, target='feedback_tags'
              FROM logs WHERE thread_id=$thread AND ts BETWEEN $start AND $end
                AND ts * 1000 + ts_nanos / 1000000 < $ms
                AND ((target='feedback_tags' AND instr(feedback_log_body, '}: model=')>0
                      AND instr(feedback_log_body, ' approval_policy=')>0)
                  OR (target='codex_core::session::turn'
                      AND instr(feedback_log_body, 'post sampling token usage')>0))
              ORDER BY ts DESC, ts_nanos DESC, id DESC LIMIT 1
            """;
        command.Parameters.AddWithValue("$thread", id.ToString("D"));
        command.Parameters.AddWithValue("$start", endMs / 1000 - 3600);
        command.Parameters.AddWithValue("$end", endMs / 1000);
        command.Parameters.AddWithValue("$ms", endMs);
        using var rows = command.ExecuteReader();
        return rows.Read() && rows.GetBoolean(1) ? rows.GetInt64(0) : null;
    }

    internal static ComposerStatistics Parse(ReadOnlySpan<byte> data, DateTimeOffset cutoff)
    {
        var samples = new SampleAccumulator();
        samples.Feed(data, cutoff, DateTimeOffset.MinValue, null);
        return samples.Stats;
    }

    internal sealed class SampleAccumulator(Action<ComposerSpeedSample, string?>? onSample = null)
    {
        private readonly List<ComposerSpeedSample> _history = [];
        private ComposerStatistics stats;
        private long? taskStart, firstItem, toolEnd, previousEnd, previousTotal, window, lastOutput;
        private string? responseId;
        private (DateTimeOffset At, long End, long Floor, long First)? pendingRequest;
        internal bool AwaitingTiming => pendingRequest != null;
        private int modelCalls;
        private bool toolCall, callInSample, observedLimits, timed, awaitingCount;
        private double? fiveHour;
        private DateTimeOffset? reset;
        internal ComposerStatistics Stats => stats with
        { FiveHourPercent = fiveHour, ObservedReset = reset, ObservedLimits = observedLimits };

        internal ComposerSpeedSample[] Recent(DateTimeOffset now) =>
            _history.Where(s => s.At <= now && now - s.At <= ComposerSpeedSample.Period).ToArray();

        internal void RetryTiming(DateTimeOffset now, DateTimeOffset cutoff, Func<long, long?> requestStart)
        {
            if (pendingRequest is not { } pending || now - pending.At < TimeSpan.FromMilliseconds(450)) return;
            pendingRequest = null;
            if (now - pending.At > TimeSpan.FromSeconds(15)) return;
            var start = requestStart(pending.End);
            if (start >= Math.Max(cutoff.ToUnixTimeMilliseconds(), pending.Floor) && start <= pending.First)
                Record(pending.At, pending.End - start);
            else pendingRequest = pending;
        }

        private void Record(DateTimeOffset at, long? duration)
        {
            var speed = Rate(lastOutput, duration);
            timed = speed != null;
            if (!timed) return;
            stats = stats with { TokensPerSecond = speed };
            var sample = new ComposerSpeedSample(at, lastOutput!.Value, duration!.Value);
            if (onSample != null)
            {
                onSample(sample, responseId);
                return;
            }
            _history.Add(sample);
            if (_history.Count > 4096) _history.RemoveRange(0, 512);
        }

        internal void Feed(ReadOnlySpan<byte> data, DateTimeOffset cutoff, DateTimeOffset now,
            Func<long, long?>? requestStart, Func<DateTimeOffset, long, string?, long?>? savedDuration = null)
        {
            _history.RemoveAll(s => now - s.At > ComposerSpeedSample.Period);
            while (data.IndexOf((byte)'\n') is var n && n >= 0)
            {
                var line = data[..n];
                data = data[(n + 1)..];
                var header = line[..Math.Min(240, line.Length)];
                if (header.IndexOf("\"token_usage_record\""u8) < 0 && header.IndexOf("\"compacted\""u8) < 0 &&
                    header.IndexOf("\"token_count\""u8) < 0 && header.IndexOf("\"item_completed\""u8) < 0 &&
                    header.IndexOf("\"task_started\""u8) < 0 && header.IndexOf("\"task_complete\""u8) < 0 &&
                    header.IndexOf("\"function_call\""u8) < 0 && header.IndexOf("\"custom_tool_call\""u8) < 0 &&
                    header.IndexOf("\"local_shell_call\""u8) < 0) continue;
                try
                {
                    var reader = new Utf8JsonReader(line);
                    using var record = JsonDocument.ParseValue(ref reader);
                    var root = record.RootElement;
                    if (!root.TryGetProperty("timestamp", out var stamp) ||
                        !stamp.TryGetDateTimeOffset(out var at) || at < cutoff ||
                        !root.TryGetProperty("payload", out var p)) continue;
                    var kind = Text(root, "type");
                    if (kind == "compacted")
                    {
                        pendingRequest = null;
                        stats = default;
                        taskStart = firstItem = toolEnd = previousEnd = previousTotal = lastOutput = null;
                        awaitingCount = callInSample = toolCall = false;
                        modelCalls = 0;
                        continue;
                    }
                    var type = Text(p, "type");
                    if (kind == "response_item")
                    {
                        if (type is "function_call" or "custom_tool_call" or "local_shell_call")
                        {
                            firstItem ??= at.ToUnixTimeMilliseconds();
                            toolEnd = at.ToUnixTimeMilliseconds();
                            toolCall = callInSample = true;
                        }
                        continue;
                    }
                    if (kind == "token_usage_record" && p.TryGetProperty("usage", out var early) &&
                        early.ValueKind == JsonValueKind.Object)
                    {
                        var runningTotal = p.TryGetProperty("thread_token_usage", out var running)
                            ? Number(running, "total_tokens") : null;
                        if (runningTotal.HasValue && runningTotal == previousTotal) continue;
                        Consume(early, at, runningTotal, cutoff, now, requestStart, false, savedDuration, Text(p, "response_id"));
                        awaitingCount = true;
                        continue;
                    }
                    if (kind != "event_msg") continue;
                    if (type == "token_count" && p.TryGetProperty("rate_limits", out var limits) &&
                        limits.ValueKind == JsonValueKind.Object && Text(limits, "limit_id") is null or "codex")
                    {
                        foreach (var slot in new[] { "primary", "secondary" })
                        {
                            if (!limits.TryGetProperty(slot, out var limit) ||
                                Number(limit, "window_minutes") is not { } minutes) continue;
                            observedLimits = true;
                            if (minutes != 300 || !limit.TryGetProperty("used_percent", out var usedPercent) ||
                                usedPercent.ValueKind != JsonValueKind.Number || !usedPercent.TryGetDouble(out var percent) ||
                                percent is < 0 or > 100 || Number(limit, "resets_at") is not (> 0 and <= 253402300799)) continue;
                            reset = DateTimeOffset.FromUnixTimeSeconds(Number(limit, "resets_at")!.Value);
                            fiveHour = 100 - percent;
                        }
                    }
                    switch (type)
                    {
                        case "task_started":
                            pendingRequest = null;
                            window = Number(p, "model_context_window");
                            modelCalls = 0;
                            taskStart = at.ToUnixTimeMilliseconds();
                            firstItem = toolEnd = lastOutput = null;
                            awaitingCount = toolCall = callInSample = false;
                            break;
                        case "item_completed" when p.TryGetProperty("item", out var item) &&
                            Text(item, "type") is "Reasoning" or "AgentMessage":
                            if (Number(p, "started_at_ms") is { } first &&
                                Number(p, "completed_at_ms") is { } last && last >= first &&
                                first >= cutoff.ToUnixTimeMilliseconds())
                            {
                                firstItem ??= first;
                            }
                            break;
                        case "token_count" when p.TryGetProperty("info", out var info) &&
                            info.ValueKind == JsonValueKind.Object &&
                            info.TryGetProperty("last_token_usage", out var usage) && usage.ValueKind == JsonValueKind.Object:
                            var total = info.TryGetProperty("total_token_usage", out var cumulative)
                                ? Number(cumulative, "total_tokens") : null;
                            window = Number(info, "model_context_window") ?? window;
                            if ((awaitingCount && firstItem == null && !callInSample) ||
                                (total.HasValue && total == previousTotal))
                            {
                                // The later token_count adds context/limits to the same response.
                                // It must neither record a second sample nor wipe the measured rate.
                                awaitingCount = false;
                                previousTotal = total ?? previousTotal;
                                UpdateUsage(usage);
                                break;
                            }
                            awaitingCount = false;
                            Consume(usage, at, total, cutoff, now, requestStart, true, savedDuration);
                            break;
                        case "task_complete":
                            // A complete single-call turn is the only safe fallback
                            // when the desktop has already rotated the request log.
                            if (taskStart.HasValue && modelCalls == 1 && !toolCall && !timed &&
                                Number(p, "duration_ms") is { } duration && duration > 0)
                            {
                                pendingRequest = null;
                                Record(at, duration);
                            }
                            taskStart = null;
                            modelCalls = 0;
                            break;
                    }
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
                { /* Skip malformed, incomplete or unknown records. */ }
            }
        }

        private void Consume(JsonElement usage, DateTimeOffset at, long? total,
            DateTimeOffset cutoff, DateTimeOffset now, Func<long, long?>? requestStart, bool lateCount,
            Func<DateTimeOffset, long, string?, long?>? savedDuration, string? id = null)
        {
            responseId = id;
            previousTotal = total;
            lastOutput = Number(usage, "output_tokens");
            UpdateUsage(usage);
            // Older clients may report token_count after a tool has executed.
            // Only the early usage record reliably marks the end of the stream.
            var end = lateCount && toolEnd is { } tool ? tool : at.ToUnixTimeMilliseconds();
            var first = firstItem ?? end;
            var floor = Math.Max(cutoff.ToUnixTimeMilliseconds(), Math.Max(
                taskStart ?? long.MinValue, previousEnd ?? long.MinValue));
            var saved = lastOutput is > 0 ? savedDuration?.Invoke(at, lastOutput.Value, id) : null;
            var start = saved is >= 250 and <= 3_600_000 ? end - saved :
                lastOutput > 0 && end > floor ? requestStart?.Invoke(end) : null;
            var valid = start >= floor && start <= first && end > start;
            Record(at, valid ? end - start : null);
            pendingRequest = !timed && lastOutput > 0 && now - at <= TimeSpan.FromSeconds(15)
                ? (at, end, floor, first) : null;
            previousEnd = end;
            modelCalls++;
            callInSample = false;
            firstItem = toolEnd = null;
        }

        private void UpdateUsage(JsonElement usage)
        {
            var input = Number(usage, "input_tokens");
            var cached = Number(usage, "cached_input_tokens");
            if (usage.TryGetProperty("input_tokens_details", out var details))
                cached ??= Number(details, "cached_tokens");
            var used = Number(usage, "total_tokens") ?? (input + Number(usage, "output_tokens"));
            stats = stats with
            {
                CachePercent = input > 0 && cached <= input ? 100d * cached / input : null,
                ContextPercent = window > 0 && used > 0 ? Math.Min(100, 100d * used.Value / window.Value) : null
            };
        }
    }

    private static double? Rate(long? output, long? duration) =>
        output > 0 && duration is >= 250 and <= 3_600_000 ? 1000d * output / duration : null;

    private static string? Text(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var prop) &&
        prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static long? Number(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var prop) &&
        prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var value) && value >= 0 ? value : null;
}

internal readonly record struct ComposerSpeedSample(DateTimeOffset At, long OutputTokens, long Milliseconds)
{
    internal static readonly TimeSpan Period = TimeSpan.FromMinutes(15);
    internal double Speed => 1000d * OutputTokens / Milliseconds;
    internal static double Average(ComposerSpeedSample[] data) =>
        data.Length == 0 ? 0 : 1000d * data.Sum(s => (double)s.OutputTokens) / data.Sum(s => (double)s.Milliseconds);
}
