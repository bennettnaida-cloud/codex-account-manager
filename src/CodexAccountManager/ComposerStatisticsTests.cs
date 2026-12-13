using System.Drawing.Imaging;
using System.Text;

namespace CodexAccountManager;

internal static class ComposerStatisticsTests
{
    internal static void Validate(string? preview = null)
    {
        static void Check(bool passes, string name)
        {
            if (!passes) throw new InvalidOperationException("Composer statistics: " + name);
        }
        var zero = new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
        CodexCliService.EnsureSqliteProvider();
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                CREATE TABLE settings(scope TEXT, key TEXT, value TEXT, PRIMARY KEY(scope,key));
                INSERT INTO settings VALUES ('global','electron-renderer-content-owner','"second"'),
                    ('electron-owner-atoms:first','desktop-last-route-v1','{"route":"/local/00000000-0000-0000-0000-000000000001"}'),
                    ('electron-owner-atoms:second','desktop-last-route-v1','{"route":"/local/00000000-0000-0000-0000-000000000002"}');
                """;
            command.ExecuteNonQuery();
            Check(ComposerStatisticsReader.SelectedThread(db) == Guid.Parse("00000000-0000-0000-0000-000000000002"),
                "wrong login owner's route");
            command.CommandText = """UPDATE settings SET value='"missing"' WHERE scope='global'""";
            command.ExecuteNonQuery();
            Check(ComposerStatisticsReader.SelectedThread(db) == null, "unrelated route after logout");
        }
        var usage = new AccountUsageSummary { AccountName = "test", RateLimitWindowMinutes = 10080, RateLimitUsedPercent = 30 };
        Check(ComposerStatistics.FiveHour(usage, false, zero) == null, "weekly quota leaked");
        usage.SecondaryRateLimitWindowMinutes = 300;
        usage.SecondaryRateLimitUsedPercent = 16;
        Check(ComposerStatistics.FiveHour(usage, false, zero) == 84, "secondary 5h lost");
        Check(ComposerStatistics.FiveHour(usage, true, zero) == null, "API must not show feature identity quota");
        usage.SecondaryRateLimitResetAtUtc = zero;
        Check(ComposerStatistics.FiveHour(usage, false, zero) == null, "expired quota");
        usage.RateLimitWindowMinutes = 300;
        usage.RateLimitUsedPercent = 100;
        Check(ComposerStatistics.FiveHour(usage, false, zero) == 0, "zero remaining is still a real window");

        string Record(int ms, string json, string kind = "event_msg") =>
            $"{{\"timestamp\":\"{zero.AddMilliseconds(ms):O}\",\"type\":\"{kind}\",\"payload\":{json}}}\n";
        string Output(int ms) => Record(ms,
            $$"""{"type":"item_completed","item":{"type":"Reasoning"},"started_at_ms":{{zero.AddMilliseconds(ms - 1000).ToUnixTimeMilliseconds()}},"completed_at_ms":{{zero.AddMilliseconds(ms).ToUnixTimeMilliseconds()}}}""");
        const string count = """{"type":"token_count","info":{"model_context_window":1000,"last_token_usage":{"input_tokens":360,"cached_input_tokens":270,"output_tokens":80,"total_tokens":440},"total_token_usage":{"total_tokens":30000}}}""";
        var start = Record(0, """{"type":"task_started"}""");
        var sample = start + Output(2500) + Record(3500, """{"type":"custom_tool_call"}""", "response_item") +
            Record(24000, count) + Record(24010, count) + Record(24015, """{"type":"token_count","info":null}""");
        static ComposerStatistics Read(string data, DateTimeOffset since = default) =>
            ComposerStatisticsReader.Parse(Encoding.UTF8.GetBytes(data), since);
        Check(Read(sample) == new ComposerStatistics(null, 75, 44), "partial output timing cannot stand in for the request");
        var legacy = new ComposerStatisticsReader.SampleAccumulator();
        legacy.Feed(Encoding.UTF8.GetBytes(sample), zero, zero.AddMinutes(1), _ => zero.AddMilliseconds(300).ToUnixTimeMilliseconds());
        Check(legacy.Stats.TokensPerSecond == 25 && legacy.Recent(zero.AddMinutes(1)).Length == 1,
            "late counts must not add tool execution time");
        Check(Read(sample, zero.AddSeconds(30)) == default, "prior account sample");
        Check(Read(sample + Record(25000, "{}", "compacted")) == default, "compaction must reset");
        Check(Read(start + Record(24000, count) + Record(25000,
            """{"type":"task_complete","duration_ms":3500,"time_to_first_token_ms":1500}""")).TokensPerSecond == 80000d / 3500,
            "single-call fallback must include first-token latency");
        Check(Read(start + Output(1500) + Record(2000, count) + Output(3000) +
            Record(3100, count.Replace("30000", "30440")) + Record(4000,
            """{"type":"task_complete","duration_ms":4000}""")).TokensPerSecond == null,
            "the last output count cannot be divided by the duration of several requests");
        Check(Read(Record(24000, count)).TokensPerSecond == null, "missing timing cannot give a speed");
        const string early = """{"usage":{"input_tokens":360,"cached_input_tokens":270,"output_tokens":80,"total_tokens":440},"thread_token_usage":{"total_tokens":30000}}""";
        var accumulator = new ComposerStatisticsReader.SampleAccumulator();
        var now = zero.AddMinutes(1);
        var toolOnly = start + Record(3500, """{"type":"custom_tool_call"}""", "response_item") +
            Record(3600, early, "token_usage_record");
        accumulator.Feed(Encoding.UTF8.GetBytes(toolOnly), zero, now, end => end - 2000);
        Check(accumulator.Stats.TokensPerSecond == 40 && accumulator.Recent(now).Length == 1,
            "tool-only response must appear before tool execution completes");
        var late = new ComposerStatisticsReader.SampleAccumulator();
        late.Feed(Encoding.UTF8.GetBytes(toolOnly), zero, zero.AddSeconds(4), _ => null);
        Check(late.Stats.TokensPerSecond == null, "missing event timestamp must not create a sample");
        late.RetryTiming(zero.AddSeconds(5), zero, _ => null);
        late.RetryTiming(zero.AddSeconds(14), zero, end => end - 2000);
        late.RetryTiming(zero.AddSeconds(15), zero, _ => throw new InvalidOperationException("retried twice"));
        Check(late.Stats.TokensPerSecond == 40 && late.Recent(now).Length == 1,
            "timing from a delayed SQLite write was lost");
        accumulator.Feed(Encoding.UTF8.GetBytes(Record(3650, early, "token_usage_record") +
            Record(24000, count) + Record(24100, count)), zero, now, null);
        Check(accumulator.Recent(now).Length == 1 && accumulator.Stats == new ComposerStatistics(40, 75, 44),
            "duplicate and delayed token_count must enrich only one speed sample");
        accumulator.Feed(Encoding.UTF8.GetBytes(Record(24500, count.Replace("30000", "30440"))), zero, now, null);
        Check(accumulator.Recent(now).Length == 1 && accumulator.Stats.TokensPerSecond == 40,
            "a missing start must not blank the last valid measurement");
        accumulator.Feed(Encoding.UTF8.GetBytes(Output(27000) + Record(27100, count.Replace("30000", "30880"))),
            zero, now, end => end - 2000);
        Check(accumulator.Recent(now).Length == 2 && accumulator.Stats.TokensPerSecond == 40 &&
              Math.Abs(ComposerSpeedSample.Average(accumulator.Recent(now)) - 40d) < .001 &&
              accumulator.Recent(zero.AddMinutes(16)).Length == 0, "weighted rate, latest and history expiry");
        using (var logs = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:"))
        {
            logs.Open();
            using var command = logs.CreateCommand();
            command.CommandText = """
                CREATE TABLE logs(id INTEGER PRIMARY KEY, thread_id TEXT, ts INTEGER, ts_nanos INTEGER,
                    target TEXT, feedback_log_body TEXT);
                INSERT INTO logs VALUES (1,$id,101,200000000,'feedback_tags','}: model="model" approval_policy=default'),
                    (2,'foreign',102,50000000,'feedback_tags','}: model="other" approval_policy=default'),
                    (3,$id,103,0,'codex_core::stream_events_utils','}: Output item item_type="custom_tool_call"'),
                    (4,$id,103,300000000,'codex_core::session::turn','}: post sampling token usage turn_id=test'),
                    (5,$id,104,100000000,'feedback_tags','}: model="model" approval_policy=default');
                """;
            command.Parameters.AddWithValue("$id", Guid.Empty.ToString("D"));
            command.ExecuteNonQuery();
            Check(ComposerStatisticsReader.FindRequestStart(logs, Guid.Empty, 103200) == 101200 &&
                ComposerStatisticsReader.FindRequestStart(logs, Guid.Empty, 104000) == null &&
                ComposerStatisticsReader.FindRequestStart(logs, Guid.Empty, 105000) == 104100 &&
                ComposerStatisticsReader.FindRequestStart(logs, Guid.NewGuid(), 103200) == null,
                "local timing lookup must require the same thread and matching end time");
        }
        Check(Read(Record(24000, count).TrimEnd()) == default, "unterminated data");
        ValidateIncrementalRead(zero, start + Output(2500), Record(2600, early, "token_usage_record"),
            Record(2900, count), Check);
        ValidateSpeedHistory(zero, start + Output(2500), Record(2600, early, "token_usage_record"),
            Record(2900, count), sample, Check);
        var observed = Read(Record(24000,
            """{"type":"token_count","rate_limits":{"primary":{"window_minutes":300,"used_percent":16,"resets_at":1900000000}}}"""));
        Check(observed.ForAccount(new(zero, null, false), zero).FiveHourPercent == 84 &&
              observed.ForAccount(new(zero, null, true), zero).FiveHourPercent == null &&
              observed.ForAccount(new(zero, null, false), DateTimeOffset.FromUnixTimeSeconds(1900000001)).FiveHourPercent == null,
            "live 5h quota, API suppression and expiration");
        var weekly = Read(Record(24000,
            """{"type":"token_count","rate_limits":{"primary":{"window_minutes":10080,"used_percent":16,"resets_at":1900000000}}}"""));
        Check(weekly.ForAccount(new(zero, 63, false), zero).FiveHourPercent == null,
            "weekly-only snapshot cannot retain an old 5h reading");
        Check(Read(start + Output(1500) + Record(2000, count.Replace("270", "371"))).CachePercent == null,
            "invalid cache numerator");
        var frame = new Rectangle(0, 0, 2880, 1704);
        var gap = ComposerAnchor.LocateGap(frame,
            [("更改权限", new(728, 1600, 133, 56)), ("GPT-6.3 Astra", new(1681, 1600, 288, 56))]);
        Check(gap == new Rectangle(875, 1600, 792, 56), "position and margins");
        Check(ComposerAnchor.LocateGap(frame, [("GPT-6", new(400, 300, 150, 32))]).IsEmpty,
            "model text alone cannot establish composer identity");
        Check(ComposerAnchor.LocateGap(frame, [("Full access", new(10, 600, 90, 32)),
            ("GPT-6", new(500, 400, 180, 32))]).IsEmpty, "unrelated rows");
        var values = new ComposerStatistics(74.9, 93.9, 44, 84);
        using var full = ComposerStatisticsRenderer.Render(values, gap.Size, false, out var hit);
        using var noQuota = ComposerStatisticsRenderer.Render(values with { FiveHourPercent = null }, gap.Size, true);
        using var narrow = ComposerStatisticsRenderer.Render(values, new Size(260, 56), false);
        using var tiny = ComposerStatisticsRenderer.Render(values, new Size(34, 56), false);
        Check(full != null && noQuota != null && full.Width > noQuota.Width &&
            narrow?.Width <= 260 && tiny == null && hit.Left > 75 && hit.Right < full.Width - 150,
            "adaptive fitting and only the speed is a click target");
        var chartData = Enumerable.Range(0, 38).Select(i =>
            new ComposerSpeedSample(now.AddSeconds(-850 + i * 23), 120 + (int)(45 * Math.Sin(i * .9) + i), 2000)).ToArray();
        using var chart = ComposerSpeedChart.Render(chartData, now, 2, false);
        using var empty = ComposerSpeedChart.Render([], now, 1, true);
        Check(chart.Width == ComposerSpeedChart.Width * 2 && empty.Height == ComposerSpeedChart.Height, "chart scaling");
        if (preview == null) return;
        Form1.RenderSpeedPreview(preview);
        // Exercise the same Win32 messages on isolated no-activate windows outside
        // the visible desktop. Never click or send input to the user's editor.
        var offscreen = new Point(SystemInformation.VirtualScreen.Left - 1100, SystemInformation.VirtualScreen.Top - 600);
        using (var layer = new ComposerClickWindow(() => { }))
        {
            var toggle = false;
            using var button = new ComposerClickWindow(() =>
            {
                toggle = !toggle;
                if (toggle) layer.Show(new Rectangle(offscreen, chart.Size), chart);
                else layer.Hide();
            });
            button.Show(new Rectangle(offscreen, hit.Size));
            button.TestClick();
            Check(!layer.Area.IsEmpty, "click to open");
            button.TestClick();
            Check(layer.Area.IsEmpty, "click to close");
        }
        chart.Save(Path.ChangeExtension(preview, ".chart.png"), ImageFormat.Png);
        empty.Save(Path.ChangeExtension(preview, ".empty.png"), ImageFormat.Png);
        using var image = new Bitmap(792, 216, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(image);
        g.Clear(Color.White);
        using var night = new SolidBrush(Color.FromArgb(28, 30, 35));
        g.FillRectangle(night, 0, 72, 792, 72);
        g.DrawImageUnscaled(full!, (792 - full!.Width) / 2, 8);
        g.DrawImageUnscaled(noQuota!, (792 - noQuota!.Width) / 2, 80);
        g.DrawImageUnscaled(narrow!, (792 - narrow!.Width) / 2, 152);
        image.Save(preview, ImageFormat.Png);
    }

    private static void SeedRequest(string root, Guid thread, DateTimeOffset start)
    {
        using var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            { DataSource = Path.Combine(root, "logs_2.sqlite"), Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS logs(id INTEGER PRIMARY KEY, thread_id TEXT, ts INTEGER, ts_nanos INTEGER,
                target TEXT, feedback_log_body TEXT);
            INSERT INTO logs(thread_id,ts,ts_nanos,target,feedback_log_body)
            VALUES ($thread,$ts,$nanos,'feedback_tags','}: model="test" approval_policy=default');
            """;
        command.Parameters.AddWithValue("$thread", thread.ToString("D"));
        command.Parameters.AddWithValue("$ts", start.ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$nanos", start.Millisecond * 1000000);
        command.ExecuteNonQuery();
    }

    private static void ValidateSpeedHistory(DateTimeOffset since, string first, string early, string later,
        string background, Action<bool, string> check)
    {
        var home = Directory.CreateTempSubdirectory("cam-speed-log-");
        try
        {
            var root = home.FullName;
            var sessions = home.CreateSubdirectory("sessions/2026/12/12");
            string NewFile() => Path.Combine(sessions.FullName, $"rollout-test-{Guid.NewGuid():D}.jsonl");
            var a = NewFile();
            var b = NewFile();
            SeedRequest(root, Guid.Parse(Path.GetFileNameWithoutExtension(a)[^36..]), since.AddMilliseconds(600));
            SeedRequest(root, Guid.Parse(Path.GetFileNameWithoutExtension(b)[^36..]), since.AddMilliseconds(500));
            var at = since.AddMinutes(2);
            ComposerSpeedSample[] Read() => SpeedHistory.Read(root, since, at);
            File.WriteAllText(a, first + early[..^1]);
            File.WriteAllText(b, background);
            File.SetLastWriteTimeUtc(a, at.UtcDateTime);
            File.SetLastWriteTimeUtc(b, at.UtcDateTime);
            using (var log = new SpeedHistory(root, root))
            {
                log.Scan(at);
                check(Read().Single().Milliseconds == 3000, "background measurement with split foreground event");
                File.AppendAllText(a, "\n" + later);
                File.SetLastWriteTimeUtc(a, at.UtcDateTime);
                log.Scan(at);
                log.Scan(at);
                check(Read().Length == 2 && Read()[0].Speed == 40, "two threads, no duplicate usage");
            }
            using var resumed = new SpeedHistory(root, root);
            resumed.Scan(at);
            File.AppendAllText(a, later);
            File.SetLastWriteTimeUtc(a, at.UtcDateTime);
            resumed.Scan(at);
            var records = Read();
            check(records.Length == 2 && SpeedHistory.Read(root, since.AddSeconds(5), at).Length == 1,
                "restart, replay and selected window");
            var group = SpeedTrendChart.Group(records, TimeSpan.FromMinutes(1)).Single();
            check(group.Count == 2 && Math.Abs(group.Speed - 160d / 5) < .001 &&
                SpeedTrendChart.Group(records, TimeSpan.FromSeconds(5)).Length == 2,
                "time-weighted overall rate and missing bins");
            var csv = SpeedTrendChart.Csv(records).ToArray();
            check(csv.Length == 3 && csv[1].EndsWith(",80,2000,40.000") && !csv.Any(s => s.Contains(root)),
                "speed-only CSV");
            check(SpeedTrendChart.Ranges.Length == 5 &&
                SpeedTrendChart.Ranges.Take(4).All(o => at - Form1.GetQuotaTrendStartUtc(o.Range, at) == o.Range),
                "five independent short time ranges");
            File.WriteAllText(a, first);
            File.SetLastWriteTimeUtc(a, at.UtcDateTime);
            resumed.Scan(at);
            File.AppendAllText(a, early + later);
            File.SetLastWriteTimeUtc(a, at.UtcDateTime);
            resumed.Scan(at);
            check(Read().Length == 2, "truncated file duplicated a response");
            resumed.Scan(at.AddDays(34));
            check(Read().Length == 0, "expired samples survived pruning");
        }
        finally { home.Delete(recursive: true); }
    }

    private static void ValidateIncrementalRead(DateTimeOffset since, string first, string early, string later,
        Action<bool, string> check)
    {
        var home = Directory.CreateTempSubdirectory("cam-speed-read-");
        try
        {
            var id = Guid.NewGuid();
            var folder = home.CreateSubdirectory("sessions");
            var file = Path.Combine(folder.FullName, $"rollout-test-{id:D}.jsonl");
            void Seed(string dbName, string sql, string value)
            {
                using var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                    { DataSource = Path.Combine(home.FullName, dbName), Pooling = false }.ToString());
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = sql;
                command.Parameters.AddWithValue("$value", value);
                command.ExecuteNonQuery();
            }
            Seed(".codex-global-state.sqlite", """
                CREATE TABLE settings(scope TEXT, key TEXT, value TEXT, PRIMARY KEY(scope,key));
                INSERT INTO settings VALUES ('electron-owner-atoms:signed-out','desktop-last-route-v1',$value);
                """, "{\"route\":\"/local/" + id + "\"}");
            Seed("state_5.sqlite", $"""
                CREATE TABLE threads(id TEXT PRIMARY KEY, archived INTEGER, rollout_path TEXT);
                INSERT INTO threads VALUES ('{id:D}',0,$value);
                """, file);
            SeedRequest(home.FullName, id, since.AddMilliseconds(600));
            var reader = new ComposerStatisticsReader(home.FullName);
            File.WriteAllText(file, first + early[..^1]);
            check(reader.Read(since).TokensPerSecond == null, "partial append must wait for LF");
            File.AppendAllText(file, "\n");
            check(reader.Read(since).TokensPerSecond == 40, "response usage must be visible immediately");
            File.AppendAllText(file, later);
            check(reader.Read(since) == new ComposerStatistics(40, 75, 44), "append must enrich metrics");
            check(reader.Read(since.AddSeconds(4)) == default, "stale usage on account switch");
            File.WriteAllText(file, first);
            check(reader.Read(since) == default, "truncate must reset metrics");

            // Two conversations finish at the same instant. Neither the aggregate
            // chart nor a different active account may supply a guessed speed.
            var now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var end = now.AddSeconds(-4);
            var cutoff = now.AddMinutes(-1);
            var other = Guid.NewGuid();
            var otherFile = Path.Combine(folder.FullName, $"rollout-test-{other:D}.jsonl");
            Seed("state_5.sqlite", $"INSERT INTO threads VALUES ('{other:D}',0,$value)", otherFile);
            string Usage(string key) => System.Text.Json.JsonSerializer.Serialize(new
            {
                timestamp = end, type = "token_usage_record",
                payload = new { response_id = key, usage = new { output_tokens = 80 } }
            }) + "\n";
            void Route(string route) => Seed(".codex-global-state.sqlite", "UPDATE settings SET value=$value",
                System.Text.Json.JsonSerializer.Serialize(new { route }));
            File.WriteAllText(file, Usage("first"));
            File.WriteAllText(otherFile, Usage("other"));
            SeedRequest(home.FullName, id, end.AddSeconds(-2));
            SeedRequest(home.FullName, other, end.AddSeconds(-4));
            using var collector = new SpeedHistory(home.FullName, home.FullName);
            collector.Scan(now);
            Seed("logs_2.sqlite", "DELETE FROM logs WHERE $value='rotated'", "rotated");
            var live = new ComposerStatisticsReader(home.FullName, collector);
            check(live.Read(cutoff).TokensPerSecond == 40 && live.Recent(now).Length == 1,
                "merged observations must not double-count");
            Route($"/local/{other:D}/?x=1#focus");
            check(live.Read(cutoff).TokensPerSecond == 20 && live.Recent(now).Length == 1,
                "wrong response after thread switch");
            Route($"/local/{id:D}");
            check(live.Read(cutoff).TokensPerSecond == 40, "return to previous conversation");
            check(live.Read(end.AddSeconds(-1)).TokensPerSecond == null && live.Recent(now).Length == 0,
                "request began before account switch");
            using var restarted = new SpeedHistory(home.FullName, home.FullName);
            var cold = new ComposerStatisticsReader(home.FullName, restarted);
            check(cold.Read(cutoff).TokensPerSecond == 40 && cold.Recent(now).Length == 1,
                "cold restore after log rotation");
            File.WriteAllText(file, Usage("unrelated"));
            check(new ComposerStatisticsReader(home.FullName, restarted).Read(cutoff).TokensPerSecond == null,
                "a timestamp and token count alone cannot identify a request");
            Route("/new");
            check(live.Read(cutoff) == default && live.Recent(now).Length == 0, "new chat leaked a sample");
        }
        finally { home.Delete(recursive: true); }
    }
}
