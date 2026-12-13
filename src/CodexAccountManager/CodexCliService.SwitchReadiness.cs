using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Data.Sqlite;

namespace CodexAccountManager;

public sealed partial class CodexCliService
{
    private static readonly TimeSpan DesktopDatabaseTimeout = TimeSpan.FromSeconds(5);

    private static string? FindBridgeBlocker(IReadOnlyCollection<int> ports, bool requireOfficialOwner,
        IReadOnlyCollection<int>? shutdownPorts = null)
    {
        if (ports.Count == 0 && shutdownPorts is not { Count: > 0 }) return null;
        try
        {
            // Rebinding is for choosing a NEW endpoint. For shutdown, observe only
            // listeners, never make a probe socket briefly look like the old bridge.
            foreach (var endpoint in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners())
            {
                if (!(endpoint.Address.Equals(IPAddress.Loopback) || endpoint.Address.Equals(IPAddress.Any)))
                    continue;
                if (shutdownPorts?.Contains(endpoint.Port) == true) return "bridge-listener";
                if (!ports.Contains(endpoint.Port)) continue;
                if (!requireOfficialOwner || TryGetOfficialCodexLoopbackListenerIdentity(endpoint.Port, out _))
                    return "bridge-listener";
            }
            return null;
        }
        catch (Exception ex) when (ex is NetworkInformationException or SocketException)
        {
            return "listener-scan";
        }
    }

    private static bool WaitForStableShutdown(long generation, TimeSpan timeout,
        Func<string?> sample, out string blocker)
    {
        var clock = Stopwatch.StartNew();
        int stable = 0;
        blocker = "unstable";
        while (clock.Elapsed < timeout)
        {
            if (!IsCurrentWindowsClientLaunchGeneration(generation))
            {
                blocker = "superseded";
                return false;
            }
            var current = sample();
            if (current == null)
            {
                if (++stable >= 2 && IsCurrentWindowsClientLaunchGeneration(generation))
                {
                    blocker = "";
                    return true;
                }
            }
            else
            {
                blocker = current;
                stable = 0;
            }
            Thread.Sleep(75);
        }
        WriteWindowsClientLaunchDiagnostic("windows-client-shutdown-timeout",
            $"blocker={blocker}; elapsed_ms={clock.ElapsedMilliseconds}");
        return false;
    }

    private static string DescribeShutdownBlocker(string blocker) => (blocker switch
    {
        "old-process" => "上一个 Codex 进程仍在退出。",
        "official-process" => "检测到仍在运行或重新打开的 Codex 进程。",
        "bridge-listener" => "旧 Codex 的本地桥接端口仍在监听。",
        "process-scan" => "Windows 暂时无法确认 Codex 进程是否已退出。",
        "listener-scan" => "Windows 暂时无法读取本地端口状态。",
        "superseded" => "已有新的启动请求。",
        _ => "Codex 尚未稳定退出。"
    }) + "账号凭据未更改，请稍后重试。";

    // A pooled connection outlives Dispose and can retain WAL handles across
    // the handoff to a different SQLite implementation in the desktop client.
    private static SqliteConnection CreateDesktopConnection(string path,
        SqliteOpenMode mode = SqliteOpenMode.ReadWrite, int timeout = 3) =>
        new(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Cache = SqliteCacheMode.Private,
            Pooling = false, DefaultTimeout = timeout
        }.ToString());

    private static void EnsureDesktopDatabaseReady(string home, long generation, bool beforeSwitch)
    {
        LaunchPhase("launch-database-check", "正在检查 Codex 本地数据库…",
            $"before_switch={beforeSwitch}");
        var clock = Stopwatch.StartNew();
        if (!WaitForDesktopDatabase(home, generation, DesktopDatabaseTimeout, out var reason))
        {
            if (reason == "superseded") throw new OperationCanceledException("已有新的启动请求。");
            WriteWindowsClientLaunchDiagnostic("desktop-database-not-ready",
                $"before_switch={beforeSwitch}; reason={reason}; elapsed_ms={clock.ElapsedMilliseconds}");
            var outcome = beforeSwitch ? "账号凭据未更改。" : "已暂停启动。";
            throw new InvalidOperationException(
                $"Codex 暂时无法读写本地数据库 sqlite\\codex.db（{reason}）。{outcome}" +
                "请确认其他 Codex 窗口已退出后重试。管理器未重建数据库。");
        }
        if (clock.ElapsedMilliseconds >= 150)
            WriteWindowsClientLaunchDiagnostic("desktop-database-ready-after-wait",
                $"before_switch={beforeSwitch}; elapsed_ms={clock.ElapsedMilliseconds}");
    }

    private static bool WaitForDesktopDatabase(string home, long generation, TimeSpan timeout, out string reason)
    {
        var path = Path.Combine(home, DesktopCatalogDatabaseRelativePaths[0]);
        var clock = Stopwatch.StartNew();
        reason = "";
        while (true)
        {
            if (!IsCurrentWindowsClientLaunchGeneration(generation))
            {
                reason = "superseded";
                return false;
            }
            try
            {
                ProbeDesktopDatabase(path);
                reason = IsCurrentWindowsClientLaunchGeneration(generation) ? "" : "superseded";
                return reason.Length == 0;
            }
            catch (SqliteException ex)
            {
                reason = $"SQLite {ex.SqliteExtendedErrorCode}";
                if (ex.SqliteErrorCode is not (5 or 6 or 10 or 14 or 15)) break;
            }
            catch (UnauthorizedAccessException)
            {
                reason = "访问被拒绝";
                break;
            }
            catch (IOException ex)
            {
                reason = $"I/O 0x{ex.HResult:X8}";
            }
            if (clock.Elapsed >= timeout) break;
            Thread.Sleep(150);
        }
        return false;
    }

    private static void ProbeDesktopDatabase(string path)
    {
        // Let the client initialize a missing database. Do not mistake access
        // denied (which File.Exists also hides) for a first launch.
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReadOnly | FileAttributes.Directory)) != 0)
                throw new UnauthorizedAccessException();
        }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }

        EnsureSqliteProvider();
        using var connection = CreateDesktopConnection(path, timeout: 1);
        connection.Open();
        // A simple SELECT can succeed while another writer still owns the WAL.
        // Acquire the writer slot, read the schema, then release it without any DML.
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master;";
        command.ExecuteScalar();
        transaction.Rollback();
    }
}
