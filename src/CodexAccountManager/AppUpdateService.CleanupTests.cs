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

            // Verify WOF-compressed regular binaries (compact /EXE:LZX or XPRESS16K) are still
            // cleaned up on obsolete versions while directory junctions remain strictly blocked.
            Require(System.Runtime.InteropServices.Marshal.OffsetOf<WIN32_FIND_DATAW>(nameof(WIN32_FIND_DATAW.dwReserved0)).ToInt32() == 36 &&
                System.Runtime.InteropServices.Marshal.SizeOf<WIN32_FIND_DATAW>() == 592,
                "Native file information layout cannot reliably read the WOF reparse tag.");
            var wofVersion = Install("2.4.9");
            var wofBinary = Path.Combine(wofVersion, ".tools", "codex-cli", "wof-fixture.exe");
            File.WriteAllText(wofBinary, string.Concat(Enumerable.Repeat("wof-compressible-fixture-", 5000)));
            var compactPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "compact.exe");
            if (File.Exists(compactPath))
            {
                using var compactProc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(compactPath)
                {
                    Arguments = $"/C /EXE:LZX /Q \"{wofBinary}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                compactProc?.WaitForExit(10_000);
            }
            CleanupInstalledVersions(versions, version, new[] { current, data }, Array.Empty<string>(), (_, _) => true);
            Require(!Directory.Exists(wofVersion), "Obsolete version containing WOF-compressed binaries was not cleaned.");

            ValidateAppOnlyUpdateSelection(root, links);
            Console.WriteLine("Update cleanup & incremental CLI selection passed: old payload/cache, WOF binaries, active gateway, deferred retry, user data, version/path boundaries, download lock and CLI reuse.");
        }
        finally
        {
            foreach (var link in links) if (Directory.Exists(link)) Directory.Delete(link);
            if (Path.GetDirectoryName(root) == Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) &&
                Path.GetFileName(root).StartsWith("CAM-cleanup-test-", StringComparison.Ordinal) && !PathHasReparsePoint(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static void ValidateAppOnlyUpdateSelection(string tempRoot, List<string> linksToCleanup)
    {
        static void Require(bool value, string message)
        { if (!value) throw new InvalidOperationException(message); }

        var cliFixtureRoot = Path.Combine(tempRoot, "reusable-cli");
        var cliRequiredFiles = new[]
        {
            Path.Combine(cliFixtureRoot, "node_modules", "@openai", "codex", "package.json"),
            Path.Combine(cliFixtureRoot, "node_modules", "@openai", "codex-win32-x64", "vendor", "x86_64-pc-windows-msvc", "bin", "codex.exe"),
            Path.Combine(cliFixtureRoot, "node_modules", "@openai", "codex-win32-x64", "vendor", "x86_64-pc-windows-msvc", "bin", "codex-code-mode-host.exe"),
            Path.Combine(cliFixtureRoot, "node_modules", "@openai", "codex-win32-x64", "vendor", "x86_64-pc-windows-msvc", "codex-resources", "codex-windows-sandbox-setup.exe"),
            Path.Combine(cliFixtureRoot, "node_modules", "@openai", "codex-win32-x64", "vendor", "x86_64-pc-windows-msvc", "codex-resources", "codex-command-runner.exe"),
            Path.Combine(cliFixtureRoot, "node_modules", "@openai", "codex-win32-x64", "vendor", "x86_64-pc-windows-msvc", "codex-path", "rg.exe")
        };
        foreach (var file in cliRequiredFiles)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, file.EndsWith("package.json", StringComparison.OrdinalIgnoreCase)
                ? "{\"name\":\"@openai/codex\",\"version\":\"0.163.0\"}"
                : "fixture");
        }

        var fullSha = new string('A', 64);
        var appSha = new string('B', 64);
        var releaseAssets = new[]
        {
            new ReleaseAsset("CodexAccountManager-Windows-2.4.16.2.zip", "https://example.invalid/full.zip", null),
            new ReleaseAsset("CodexAccountManager-Windows-AppUpdate-2.4.16.2.zip", "https://example.invalid/app.zip", null)
        };

        using var matchingManifest = JsonDocument.Parse($$"""
        {
          "name": "CodexAccountManager-Windows-2.4.16.2.zip",
          "sha256": "{{fullSha}}",
          "cliVersion": "0.163.0",
          "appUpdate": {
            "name": "CodexAccountManager-Windows-AppUpdate-2.4.16.2.zip",
            "sha256": "{{appSha}}",
            "requiresCliVersion": "0.163.0"
          }
        }
        """);

        var matched = SelectPlatformUpdate(
            matchingManifest.RootElement, releaseAssets, "2.4.16.2", "abc", "https://example.invalid/rel",
            new[] { cliFixtureRoot });
        Require(matched.Status == AppUpdateCheckStatus.UpdateAvailable &&
            matched.Update?.AssetName == "CodexAccountManager-Windows-AppUpdate-2.4.16.2.zip" &&
            matched.Update?.Sha256 == appSha &&
            matched.Update?.ReusedCliVersion == "0.163.0" &&
            string.Equals(matched.Update?.ExistingCliSourcePath, Path.GetFullPath(cliFixtureRoot), StringComparison.OrdinalIgnoreCase),
            "Matching local CLI version did not select lightweight app-only update package.");

        // A release which forces CLI installation omits appUpdate, even if the
        // matching lightweight asset and a reusable local runtime both exist.
        using var fullOnly = JsonDocument.Parse($$"""
        {
          "name": "CodexAccountManager-Windows-2.4.16.2.zip",
          "sha256": "{{fullSha}}",
          "cliVersion": "0.163.0"
        }
        """);
        var forced = SelectPlatformUpdate(fullOnly.RootElement, releaseAssets, "2.4.16.2",
            "abc", "https://example.invalid/rel", new[] { cliFixtureRoot });
        Require(forced.Update?.Sha256 == fullSha && forced.Update.ExistingCliSourcePath == null &&
            forced.Update.ReusedCliVersion == null, "Full-only update reused an existing runtime.");

        // Missing local CLI must fall back to full offline package.
        var missingFallback = SelectPlatformUpdate(
            matchingManifest.RootElement, releaseAssets, "2.4.16.2", "abc", "https://example.invalid/rel",
            new[] { Path.Combine(tempRoot, "nonexistent-cli") });
        Require(missingFallback.Status == AppUpdateCheckStatus.UpdateAvailable &&
            missingFallback.Update?.AssetName == "CodexAccountManager-Windows-2.4.16.2.zip" &&
            missingFallback.Update?.ExistingCliSourcePath is null,
            "Missing local CLI did not fall back to full update package.");

        // Upgraded remote CLI version must fall back to full package so new CLI is downloaded.
        using var newerCliManifest = JsonDocument.Parse($$"""
        {
          "name": "CodexAccountManager-Windows-2.4.16.2.zip",
          "sha256": "{{fullSha}}",
          "cliVersion": "0.164.0",
          "appUpdate": {
            "name": "CodexAccountManager-Windows-AppUpdate-2.4.16.2.zip",
            "sha256": "{{appSha}}",
            "requiresCliVersion": "0.164.0"
          }
        }
        """);
        var versionMismatch = SelectPlatformUpdate(
            newerCliManifest.RootElement, releaseAssets, "2.4.16.2", "abc", "https://example.invalid/rel",
            new[] { cliFixtureRoot });
        Require(versionMismatch.Status == AppUpdateCheckStatus.UpdateAvailable &&
            versionMismatch.Update?.AssetName == "CodexAccountManager-Windows-2.4.16.2.zip" &&
            versionMismatch.Update?.ExistingCliSourcePath is null,
            "CLI version mismatch did not fall back to full update package.");

        // A directory junction posing as local CLI must be rejected and fall back to full package.
        var junctionCli = Path.Combine(tempRoot, "junction-cli");
        var mklink = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionCli}\" \"{cliFixtureRoot}\"")
        { UseShellExecute = false, CreateNoWindow = true };
        using (var proc = System.Diagnostics.Process.Start(mklink)) { proc?.WaitForExit(5000); }
        if (Directory.Exists(junctionCli))
        {
            linksToCleanup.Add(junctionCli);
            var junctionFallback = SelectPlatformUpdate(
                matchingManifest.RootElement, releaseAssets, "2.4.16.2", "abc", "https://example.invalid/rel",
                new[] { junctionCli });
            Require(junctionFallback.Status == AppUpdateCheckStatus.UpdateAvailable &&
                junctionFallback.Update?.AssetName == "CodexAccountManager-Windows-2.4.16.2.zip" &&
                junctionFallback.Update?.ExistingCliSourcePath is null,
                "Directory junction CLI source was not rejected during update selection.");
        }
    }
}
