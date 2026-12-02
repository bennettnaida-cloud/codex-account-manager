using System.Text.Json;

namespace CodexAccountManager;

internal sealed partial class AppUpdateService
{
    internal static void ValidateArtifactCleanup()
    {
        static void Require(bool value, string message)
        { if (!value) throw new InvalidOperationException(message); }
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "CAM-cleanup-test-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(root);
        var links = new List<string>();
        try
        {
            var versions = Path.Combine(root, "versions");
            Directory.CreateDirectory(versions);
            string Install(string version)
            {
                var directory = Path.Combine(versions, version);
                Directory.CreateDirectory(Path.Combine(directory, "assets"));
                Directory.CreateDirectory(Path.Combine(directory, ".tools", "codex-cli"));
                File.WriteAllText(Path.Combine(directory, "package-version.txt"), version);
                File.WriteAllText(Path.Combine(directory, "CodexAccountManager.exe"), "fixture");
                File.WriteAllText(Path.Combine(directory, "assets", "payload"), "old program");
                File.WriteAllText(Path.Combine(directory, ".tools", "codex-cli", "runtime"), "old runtime");
                return directory;
            }
            var obsolete = Install("2.4.14");
            File.WriteAllText(Path.Combine(obsolete, "accounts.json"), "KEEP account metadata");
            File.WriteAllText(Path.Combine(obsolete, "auth.json"), "KEEP credentials");
            Directory.CreateDirectory(Path.Combine(obsolete, "sessions"));
            File.WriteAllText(Path.Combine(obsolete, "sessions", "chat"), "KEEP conversations");
            var current = Install("2.4.15.1");
            var future = Install("2.4.16");
            var live = Install("2.4.13");
            var data = Install("2.4.12");
            var invalid = Install("2.4.11");
            File.WriteAllText(Path.Combine(invalid, "package-version.txt"), "9.9.9");
            var outside = Path.Combine(root, "unrelated");
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "keep"), "outside sentinel");
            var linked = Install("2.4.10");
            try
            {
                var link = Path.Combine(linked, "assets", "outside-link");
                Directory.CreateSymbolicLink(link, outside);
                links.Add(link);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                // Junctions exercise the same reparse-point guard without requiring
                // Windows' symbolic-link privilege or Developer Mode.
                var link = Path.Combine(linked, "assets", "outside-link");
                var start = new System.Diagnostics.ProcessStartInfo("powershell.exe")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                start.Environment["CAM_CLEANUP_TEST_LINK"] = link;
                start.Environment["CAM_CLEANUP_TEST_TARGET"] = outside;
                foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command",
                    "$ErrorActionPreference='Stop'; New-Item -ItemType Junction -Path $env:CAM_CLEANUP_TEST_LINK -Target $env:CAM_CLEANUP_TEST_TARGET | Out-Null" })
                    start.ArgumentList.Add(arg);
                using var process = System.Diagnostics.Process.Start(start)
                    ?? throw new InvalidOperationException("Could not create cleanup junction fixture.");
                if (!process.WaitForExit(10_000) || process.ExitCode != 0)
                    throw new InvalidOperationException("Cleanup junction fixture failed.");
                links.Add(link);
            }
            var version = new Version("2.4.15.1");
            CleanupInstalledVersions(versions, version, new[] { current, Path.Combine(data, "account-home") },
                new[] { Path.Combine(live, "CodexAccountManager.exe") }, (_, _) => true);
            Require(!File.Exists(Path.Combine(obsolete, "CodexAccountManager.exe")) &&
                !Directory.Exists(Path.Combine(obsolete, "assets")) && !Directory.Exists(Path.Combine(obsolete, ".tools")),
                "Obsolete managed program files were not removed.");
            Require(File.ReadAllText(Path.Combine(obsolete, "accounts.json")).StartsWith("KEEP") &&
                File.Exists(Path.Combine(obsolete, "auth.json")) && File.Exists(Path.Combine(obsolete, "sessions", "chat")),
                "Cleanup removed user data beside an old executable.");
            foreach (var retained in new[] { current, future, live, data, invalid }.Concat(links.Count > 0 ? new[] { linked } : Array.Empty<string>()))
                Require(File.Exists(Path.Combine(retained, "CodexAccountManager.exe")), "Protected version was deleted.");
            Require(File.Exists(Path.Combine(outside, "keep")), "Cleanup escaped its directory boundary.");
            CleanupInstalledVersions(versions, version, new[] { current, data }, Array.Empty<string>(), (_, _) => true);
            Require(!Directory.Exists(live), "An old version was not retried after its gateway exited.");

            var cache = Path.Combine(root, "cache");
            Directory.CreateDirectory(cache);
            void Cache(string cachedVersion)
            {
                File.WriteAllText(Path.Combine(cache, "windows-update.verified.zip"), "zip");
                File.WriteAllText(Path.Combine(cache, "windows-update.verified.json"), JsonSerializer.Serialize(
                    new DownloadResumeMetadata(cachedVersion, "fixture.zip", "https://example.invalid/test", new string('A', 64), 3, null, null)));
            }
            Cache("2.4.15.1");
            File.WriteAllText(Path.Combine(cache, "unrelated.zip"), "KEEP");
            using (AcquireDownloadLock(Path.Combine(cache, "windows-update.lock")))
            {
                try { CleanupDownloadCache(cache, version); }
                catch (InvalidOperationException ex) when (ex.InnerException is IOException) { }
                Require(File.Exists(Path.Combine(cache, "windows-update.verified.zip")), "Active download cache was deleted.");
            }
            CleanupDownloadCache(cache, version);
            Require(!File.Exists(Path.Combine(cache, "windows-update.verified.zip")) &&
                File.Exists(Path.Combine(cache, "unrelated.zip")), "Cache cleanup was incomplete or too broad.");
            Cache("2.4.16");
            CleanupDownloadCache(cache, version);
            Require(File.Exists(Path.Combine(cache, "windows-update.verified.zip")), "A future update was deleted.");
            Console.WriteLine("Update cleanup passed: old payload/cache, active gateway, deferred retry, user data, version/path boundaries and download lock.");
        }
        finally
        {
            foreach (var link in links) if (Directory.Exists(link)) Directory.Delete(link);
            if (Path.GetDirectoryName(root) == Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) &&
                Path.GetFileName(root).StartsWith("CAM-cleanup-test-", StringComparison.Ordinal) && !PathHasReparsePoint(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
