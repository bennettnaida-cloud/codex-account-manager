using System.Diagnostics;
using System.Text.RegularExpressions;

namespace CodexAccountManager;

internal sealed partial class AppUpdateService
{
    private const string SuccessfulUpdateMarker = ".codex-account-manager-update-complete";
    private const string SuccessfulUpdateMarkerContent = "CodexAccountManager successful update v1";

    // The updater writes the receipt only after installing, verifying the new process
    // and closing the previous UI. Future starts retry folders kept for a live gateway.
    internal static void CleanupSuccessfulUpdate()
    {
        try
        {
            var currentDirectory = Path.GetFullPath(AppContext.BaseDirectory);
            var receipt = Path.Combine(currentDirectory, SuccessfulUpdateMarker);
            if (PathHasReparsePoint(receipt) || !File.Exists(receipt) ||
                File.ReadAllText(receipt).Trim() != SuccessfulUpdateMarkerContent ||
                !Version.TryParse(CurrentVersion, out var version)) return;

            var store = new AccountStore();
            var protectedPaths = store.LoadAccounts().Select(account => account.CodexHome)
                .Append(store.RootPath).Append(CodexCliService.GetDefaultCodexHome())
                .Append(currentDirectory).Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(Path.GetFullPath).ToArray();
            CleanupDownloadCache(GetUpdateDownloadCacheRoot(), version);
            var runningPaths = CaptureRunningArtifactPaths();
            if (runningPaths == null) return; // Cannot prove the old gateway has exited.
            CleanupInstalledVersions(GetVersionedInstallRoot(), version, protectedPaths,
                runningPaths, IsInstalledManagerVersion);
            CleanupStaleUpdateSessions(GetUpdateStagingRoot());
            ManagerLifecycleDiagnostics.Write("update-artifacts-cleanup-completed",
                "scope=managed-update-cache-and-versioned-program-files; live-versions-and-user-data=preserved");
        }
        catch (Exception ex)
        {
            ManagerLifecycleDiagnostics.WriteException("update-artifacts-cleanup-deferred", ex);
        }
    }

    private static bool PathHasReparsePoint(string path)
    {
        for (var current = Path.GetFullPath(path); !string.IsNullOrEmpty(current);
             current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
        return false;
    }

    private static Version FourPartVersion(Version value) =>
        new(value.Major, value.Minor, Math.Max(0, value.Build), Math.Max(0, value.Revision));

    private static void CleanupDownloadCache(string cacheRoot, Version installedVersion)
    {
        if (!Directory.Exists(cacheRoot) || PathHasReparsePoint(cacheRoot) ||
            SessionTreeContainsReparsePoint(new DirectoryInfo(cacheRoot))) return;
        // Same lock as the downloader: never race a download/copy or delete the lock file.
        using var cacheLock = AcquireDownloadLock(Path.Combine(cacheRoot, "windows-update.lock"));
        foreach (var (archive, metadata) in new[]
                 {
                     ("windows-update.partial", "windows-update.partial.json"),
                     ("windows-update.verified.zip", "windows-update.verified.json")
                 })
        {
            var metadataPath = Path.Combine(cacheRoot, metadata);
            var info = ReadResumeMetadata(metadataPath);
            if (info == null || !Version.TryParse(info.Version, out var cachedVersion) ||
                FourPartVersion(cachedVersion) > FourPartVersion(installedVersion)) continue;
            File.Delete(Path.Combine(cacheRoot, archive));
            File.Delete(metadataPath);
        }
    }

    private static string[]? CaptureRunningArtifactPaths()
    {
        var paths = new List<string>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                var name = string.Empty;
                try
                {
                    if (process.Id <= 4) continue;
                    name = process.ProcessName;
                    if (process.HasExited) continue;
                    if (process.MainModule?.FileName is { } path) paths.Add(Path.GetFullPath(path));
                    else if (IsManagedRuntime(name)) return null;
                }
                catch
                {
                    // Protected OS processes are expected to deny module inspection.
                    // An unreadable manager/runtime is different: retain every version.
                    if (IsManagedRuntime(name)) return null;
                }
            }
        }
        return paths.ToArray();
    }

    private static bool IsManagedRuntime(string name) =>
        name.Equals("CodexAccountManager", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("node", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("codex", StringComparison.OrdinalIgnoreCase);

    private static bool IsInstalledManagerVersion(string path, Version expected)
    {
        var info = FileVersionInfo.GetVersionInfo(path);
        return info.ProductName == "CodexAccountManager" &&
            Version.TryParse(info.ProductVersion?.Split('+')[0], out var actual) &&
            FourPartVersion(actual) == FourPartVersion(expected);
    }

    private static void CleanupInstalledVersions(string versionsRoot, Version currentVersion,
        IReadOnlyList<string> protectedPaths, IReadOnlyList<string> runningPaths,
        Func<string, Version, bool> verifyExecutable)
    {
        var root = Path.GetFullPath(versionsRoot);
        if (!Directory.Exists(root) || PathHasReparsePoint(root)) return;
        foreach (var directory in new DirectoryInfo(root).EnumerateDirectories())
        {
            try
            {
                // Only direct, canonical version children of the managed installation root.
                // Portable dist folders, Downloads, and the original data root are not swept.
                if (!string.Equals(directory.Parent?.FullName, root, StringComparison.OrdinalIgnoreCase) ||
                    !Regex.IsMatch(directory.Name, @"\A\d+\.\d+\.\d+(?:\.\d+)?\z") ||
                    !Version.TryParse(directory.Name, out var version) ||
                    FourPartVersion(version) >= FourPartVersion(currentVersion) ||
                    PathHasReparsePoint(directory.FullName) || SessionTreeContainsReparsePoint(directory) ||
                    protectedPaths.Concat(runningPaths).Any(path => IsSamePathOrDescendant(path, directory.FullName)))
                    continue;
                var versionPath = Path.Combine(directory.FullName, "package-version.txt");
                var executable = Path.Combine(directory.FullName, "CodexAccountManager.exe");
                if (!File.Exists(versionPath) || !Version.TryParse(File.ReadAllText(versionPath).Trim(), out var markerVersion) ||
                    FourPartVersion(markerVersion) != FourPartVersion(version) || !File.Exists(executable) ||
                    !verifyExecutable(executable, version)) continue;

                // Explicit program payload only. Never recursively delete the version root:
                // older installers put accounts/settings beside the executable by default.
                foreach (var relative in new[] { "assets", ".tools/codex-cli", "CodexDreamSkin" })
                {
                    var target = Path.GetFullPath(Path.Combine(directory.FullName, relative));
                    if (!IsSamePathOrDescendant(target, directory.FullName) || PathHasReparsePoint(target))
                        throw new IOException("Update cleanup target escaped the managed version directory.");
                    if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
                }
                foreach (var file in new[] { "CodexAccountManager.pdb", "Uninstall-CodexAccountManager.ps1",
                    "卸载 Codex Account Manager.cmd", "README.md", "安装说明.txt", SuccessfulUpdateMarker })
                    File.Delete(Path.Combine(directory.FullName, file));
                File.Delete(executable);
                File.Delete(versionPath);
                var toolsDirectory = Path.Combine(directory.FullName, ".tools");
                if (Directory.Exists(toolsDirectory) && !Directory.EnumerateFileSystemEntries(toolsDirectory).Any())
                    Directory.Delete(toolsDirectory);
                if (!directory.EnumerateFileSystemInfos().Any()) Directory.Delete(directory.FullName);
            }
            catch (Exception ex)
            {
                ManagerLifecycleDiagnostics.WriteException("old-update-version-cleanup-deferred", ex);
            }
        }
    }
}
