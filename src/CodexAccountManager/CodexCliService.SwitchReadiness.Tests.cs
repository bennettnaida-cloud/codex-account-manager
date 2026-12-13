using System.Net;
using System.Net.Sockets;
using Microsoft.Data.Sqlite;

namespace CodexAccountManager;

public sealed partial class CodexCliService
{
    private static void ValidateSwitchReadiness()
    {
        static void Require(bool ok, string check)
        {
            if (!ok) throw new InvalidOperationException("Switch readiness: " + check);
        }

        var generation = BeginWindowsClientLaunchGeneration();
        var sample = 0;
        Require(WaitForStableShutdown(generation, TimeSpan.FromSeconds(3),
            () => ++sample == 2 ? "official-process" : null, out _) && sample == 4,
            "a process reappearing between samples must restart the stability interval");
        Require(!WaitForStableShutdown(generation - 1, TimeSpan.FromSeconds(1),
            () => null, out var failure) && failure == "superseded", "stale launch accepted");

        using (var server = new TcpListener(IPAddress.Loopback, 0))
        {
            server.Start();
            var port = ((IPEndPoint)server.LocalEndpoint).Port;
            using var client = new TcpClient();
            client.Connect(IPAddress.Loopback, port);
            using var accepted = server.AcceptTcpClient();
            Require(FindBridgeBlocker([port], false) == "bridge-listener", "live listener missed");
            Require(FindBridgeBlocker([], true, [port]) == "bridge-listener" &&
                    FindBridgeBlocker([port], true, [port]) == "bridge-listener",
                "the shared shutdown sample missed a captured port or relaxed its ownership check");
            Require(!IsOfficialNativeFastCdpPortAvailable(port), "live listener selected for launch");
            server.Stop();
            Require(FindBridgeBlocker([], true, [port]) == null, "released captured port still blocks launch");
            Require(FindBridgeBlocker([port], false) == null,
                "an established connection was mistaken for a listening socket");
        }

        EnsureSqliteProvider();
        var root = Directory.CreateTempSubdirectory("cam-switch-");
        try
        {
            var home = root.FullName;
            var path = Path.Combine(home, DesktopCatalogDatabaseRelativePaths[0]);
            Require(WaitForDesktopDatabase(home, generation, TimeSpan.Zero, out _) && !File.Exists(path),
                "fresh profile must remain untouched");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var seed = CreateDesktopConnection(path, SqliteOpenMode.ReadWriteCreate))
            {
                seed.Open();
                using var write = seed.CreateCommand();
                write.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE test(n INTEGER); INSERT INTO test VALUES (42);";
                write.ExecuteNonQuery();
                using var writer = seed.BeginTransaction(deferred: false);
                Require(!WaitForDesktopDatabase(home, generation, TimeSpan.Zero, out failure)
                    && failure.StartsWith("SQLite ", StringComparison.Ordinal), "WAL writer ignored");
                writer.Rollback();
            }

            using (var fileLock = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Require(!WaitForDesktopDatabase(home, generation, TimeSpan.Zero, out _),
                    "exclusive file lock ignored");
                var release = Task.Run(async () => { await Task.Delay(1800); fileLock.Dispose(); });
                Require(WaitForDesktopDatabase(home, generation, DesktopDatabaseTimeout, out _),
                    "temporary file lock did not recover");
                release.GetAwaiter().GetResult();
            }

            var backup = BackupSqliteDatabase(path, Path.Combine(home, "backup"))!;
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None)) { }
            using (File.Open(backup, FileMode.Open, FileAccess.Read, FileShare.None)) { }
            using (var edit = CreateDesktopConnection(path))
            {
                edit.Open();
                using var change = edit.CreateCommand();
                change.CommandText = "UPDATE test SET n=43;";
                change.ExecuteNonQuery();
                RestoreSqliteDatabase(path, backup, true);
                change.CommandText = "SELECT n FROM test;";
                Require(Convert.ToInt64(change.ExecuteScalar()) == 42, "SQLite rollback lost data");
                change.CommandText = "PRAGMA quick_check;";
                Require((string?)change.ExecuteScalar() == "ok", "database integrity after rollback");
            }
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None)) { }
            var invalid = "not a SQLite database";
            File.WriteAllText(path, invalid);
            Require(!WaitForDesktopDatabase(home, generation, TimeSpan.Zero, out _)
                && File.ReadAllText(path) == invalid, "invalid database was replaced");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
