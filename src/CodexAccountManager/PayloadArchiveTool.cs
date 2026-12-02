using System.Diagnostics;
using System.Formats.Tar;
using System.Security.Cryptography;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace CodexAccountManager;

/// <summary>
/// Streaming solid .tar.zst packer and validated offline extractor for the bundled
/// Codex CLI runtime. Uses the already-referenced ZstdSharp.Port and .NET's built-in
/// System.Formats.Tar so installation stays 100% offline with zero extra dependencies.
/// </summary>
internal static class PayloadArchiveTool
{
    internal const int DefaultCompressionLevel = 19;
    private const int WindowLog = 27; // 128 MiB window enables cross-binary matching across Rust executables.
    private const string RequiredCliRelativePath =
        "node_modules/@openai/codex-win32-x64/vendor/x86_64-pc-windows-msvc/bin/codex.exe";

    private static readonly char[] InvalidPathSegmentChars = Path.GetInvalidFileNameChars();

    internal static int RunPackCommand(string[] args)
    {
        var packIndex = Array.FindIndex(
            args,
            argument => argument.Equals("--pack-cli-zstd", StringComparison.OrdinalIgnoreCase));
        if (packIndex < 0 || packIndex + 2 >= args.Length)
        {
            Console.Error.WriteLine("Usage: --pack-cli-zstd <source-cli-root> <output-tar-zst> [--level <1-22>]");
            return 2;
        }

        var sourceRoot = args[packIndex + 1];
        var outputPath = args[packIndex + 2];
        var level = DefaultCompressionLevel;
        var levelIndex = Array.FindIndex(
            args,
            argument => argument.Equals("--level", StringComparison.OrdinalIgnoreCase));
        if (levelIndex >= 0)
        {
            if (levelIndex + 1 >= args.Length ||
                !int.TryParse(args[levelIndex + 1], out level) ||
                level is < 1 or > 22)
            {
                Console.Error.WriteLine("--level must be an integer between 1 and 22.");
                return 2;
            }
        }

        try
        {
            var summary = PackCliRuntime(sourceRoot, outputPath, level);
            Console.WriteLine(
                $"Packed {summary.FileCount} CLI runtime files: " +
                $"{summary.RawBytes / 1048576.0:0.00} MiB -> {summary.CompressedBytes / 1048576.0:0.00} MiB " +
                $"({summary.CompressedBytes * 100.0 / Math.Max(1, summary.RawBytes):0.0}%) in {summary.ElapsedSeconds:0.0}s " +
                $"(zstd level {level}, LDM window 128 MiB).");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to pack CLI runtime archive: {ex.Message}");
            return 1;
        }
    }

    internal static int RunExtractCommand(string[] args)
    {
        var extractIndex = Array.FindIndex(
            args,
            argument => argument.Equals("--extract-cli-zstd", StringComparison.OrdinalIgnoreCase));
        if (extractIndex < 0 || extractIndex + 2 >= args.Length)
        {
            Console.Error.WriteLine("Usage: --extract-cli-zstd <archive-tar-zst> <destination-cli-root>");
            return 2;
        }

        var archivePath = args[extractIndex + 1];
        var destinationRoot = args[extractIndex + 2];
        try
        {
            var extractedCount = ExtractCliRuntime(archivePath, destinationRoot);
            Console.WriteLine($"Extracted {extractedCount} verified CLI runtime files to {destinationRoot}.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to extract CLI runtime archive: {ex.Message}");
            return 1;
        }
    }

    internal static PackSummary PackCliRuntime(string sourceRoot, string outputPath, int level = DefaultCompressionLevel)
    {
        if (string.IsNullOrWhiteSpace(sourceRoot) || string.IsNullOrWhiteSpace(outputPath))
        {
            throw new ArgumentException("Source directory and output archive path are required.");
        }

        var fullSource = Path.GetFullPath(sourceRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var nodeModulesRoot = Path.Combine(fullSource, "node_modules");
        if (!Directory.Exists(nodeModulesRoot))
        {
            throw new DirectoryNotFoundException($"CLI runtime node_modules directory not found: {nodeModulesRoot}");
        }

        EnsureNoDirectoryReparseInAncestors(nodeModulesRoot);
        var files = CollectRegularFiles(fullSource, nodeModulesRoot);
        var hasRequiredCli = files.Any(file =>
            string.Equals(file.RelativeTarPath, RequiredCliRelativePath, StringComparison.OrdinalIgnoreCase));
        if (!hasRequiredCli)
        {
            throw new InvalidOperationException("Source CLI runtime is missing the required Windows codex.exe binary.");
        }

        // Group same-extension large binaries together so Zstd LDM exploits shared Rust/C++ code sections.
        var ordered = files
            .OrderBy(file => GetCompressionGroupRank(file.RelativeTarPath))
            .ThenByDescending(file => file.Length)
            .ThenBy(file => file.RelativeTarPath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var fullOutput = Path.GetFullPath(outputPath);
        var outputParent = Path.GetDirectoryName(fullOutput);
        if (!string.IsNullOrWhiteSpace(outputParent))
        {
            Directory.CreateDirectory(outputParent);
        }

        var tempOutput = fullOutput + ".tmp-" + Guid.NewGuid().ToString("N");
        var sw = Stopwatch.StartNew();
        long rawBytes = 0;
        try
        {
            using (var outputStream = new FileStream(
                       tempOutput,
                       FileMode.Create,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 1024 * 1024))
            using (var zstdStream = CreateCompressionStream(outputStream, level))
            using (var tarWriter = new TarWriter(zstdStream, TarEntryFormat.Pax, leaveOpen: true))
            {
                foreach (var file in ordered)
                {
                    rawBytes += file.Length;
                    var entry = new PaxTarEntry(TarEntryType.RegularFile, file.RelativeTarPath)
                    {
                        ModificationTime = file.LastWriteTimeUtc
                    };
                    using var fileStream = new FileStream(
                        file.FullPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read,
                        bufferSize: 256 * 1024,
                        FileOptions.SequentialScan);
                    entry.DataStream = fileStream;
                    tarWriter.WriteEntry(entry);
                }
            }

            sw.Stop();
            File.Move(tempOutput, fullOutput, overwrite: true);
            var compressedBytes = new FileInfo(fullOutput).Length;
            return new PackSummary(ordered.Count, rawBytes, compressedBytes, sw.Elapsed.TotalSeconds);
        }
        finally
        {
            try
            {
                if (File.Exists(tempOutput))
                {
                    File.Delete(tempOutput);
                }
            }
            catch
            {
            }
        }
    }

    internal static int ExtractCliRuntime(string archivePath, string destinationRoot)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || string.IsNullOrWhiteSpace(destinationRoot))
        {
            throw new ArgumentException("Archive path and destination directory are required.");
        }

        var fullArchive = Path.GetFullPath(archivePath);
        if (!File.Exists(fullArchive))
        {
            throw new FileNotFoundException("CLI runtime archive does not exist.", fullArchive);
        }

        var fullDestination = Path.GetFullPath(destinationRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var destinationPrefix = fullDestination + Path.DirectorySeparatorChar;
        EnsureNoDirectoryReparseInAncestors(fullDestination);

        // Pass 1: Read-only full archive validation before touching disk.
        var validatedTargets = ValidateArchiveEntries(fullArchive, fullDestination, destinationPrefix);

        // Pass 2: Stream files directly to destination with retry on transient file locks.
        var extracted = 0;
        using var input = new FileStream(
            fullArchive,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 1024 * 1024,
            FileOptions.SequentialScan);
        using var zstdStream = CreateDecompressionStream(input);
        using var tarReader = new TarReader(zstdStream, leaveOpen: true);
        while (tarReader.GetNextEntry(copyData: false) is { } entry)
        {
            if (entry.EntryType == TarEntryType.Directory)
            {
                continue;
            }

            var targetPath = ResolveAndValidateTargetPath(entry.Name, fullDestination, destinationPrefix);
            EnsureNoDirectoryReparseInAncestors(targetPath);
            var parentDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrWhiteSpace(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            WriteEntryWithRetry(entry, targetPath);
            extracted++;
        }

        if (extracted != validatedTargets)
        {
            throw new InvalidOperationException(
                $"CLI runtime extraction file count mismatch: expected {validatedTargets}, extracted {extracted}.");
        }

        return extracted;
    }

    internal static void ValidateSelfTest()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "cam-zstd-payload-test-" + Guid.NewGuid().ToString("N"));
        string? junctionPath = null;
        try
        {
            var sourceRoot = Path.Combine(tempRoot, "src");
            var requiredFull = Path.Combine(sourceRoot, RequiredCliRelativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(requiredFull)!);
            var repeatedPayload = string.Concat(Enumerable.Repeat("codex-zstd-solid-fixture-", 2000));
            File.WriteAllText(requiredFull, repeatedPayload + "cli");

            var siblingDll = Path.Combine(sourceRoot, "node_modules", "voice", "test.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(siblingDll)!);
            File.WriteAllText(siblingDll, repeatedPayload + "dll");

            var licenseFile = Path.Combine(sourceRoot, "node_modules", "license.txt");
            File.WriteAllText(licenseFile, "MIT");

            var archivePath = Path.Combine(tempRoot, "codex-cli-runtime.tar.zst");
            var summary = PackCliRuntime(sourceRoot, archivePath, level: 6);
            if (summary.FileCount != 3 || summary.CompressedBytes >= summary.RawBytes)
            {
                throw new InvalidOperationException("Zstd solid packing did not compress test fixtures as expected.");
            }

            var extractRoot = Path.Combine(tempRoot, "安装 空格", ".tools", "codex-cli");
            var extracted = ExtractCliRuntime(archivePath, extractRoot);
            if (extracted != 3)
            {
                throw new InvalidOperationException($"Unexpected extracted count: {extracted}");
            }

            var extractedCli = Path.Combine(extractRoot, RequiredCliRelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!ComputeSha256(requiredFull).Equals(ComputeSha256(extractedCli), StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Extracted CLI file hash did not match source.");
            }

            // Re-extracting over existing files must succeed cleanly.
            if (ExtractCliRuntime(archivePath, extractRoot) != 3)
            {
                throw new InvalidOperationException("Overwrite re-extraction failed.");
            }

            var invalidEntrySets = new (string Name, TarEntryType Type)[][]
            {
                [(RequiredCliRelativePath, TarEntryType.RegularFile), ("../outside.txt", TarEntryType.RegularFile)],
                [(RequiredCliRelativePath, TarEntryType.RegularFile), ("node_modules/../../outside.txt", TarEntryType.RegularFile)],
                [(RequiredCliRelativePath, TarEntryType.RegularFile), ("node_modules/a:stream", TarEntryType.RegularFile)],
                [(RequiredCliRelativePath, TarEntryType.RegularFile), ("node_modules/trailing. ", TarEntryType.RegularFile)],
                [(RequiredCliRelativePath, TarEntryType.RegularFile), (RequiredCliRelativePath.ToUpperInvariant(), TarEntryType.RegularFile)],
                [("node_modules/missing-cli.txt", TarEntryType.RegularFile)],
                [(RequiredCliRelativePath, TarEntryType.RegularFile), ("node_modules/bad-link", TarEntryType.SymbolicLink)]
            };

            for (var i = 0; i < invalidEntrySets.Length; i++)
            {
                var badArchive = Path.Combine(tempRoot, $"invalid-{i}.tar.zst");
                CreateRawTestArchive(badArchive, invalidEntrySets[i]);
                var rejectedDir = Path.Combine(tempRoot, $"rejected-{i}");
                var rejected = false;
                try
                {
                    ExtractCliRuntime(badArchive, rejectedDir);
                }
                catch
                {
                    rejected = true;
                }

                if (!rejected || Directory.Exists(rejectedDir))
                {
                    throw new InvalidOperationException($"Invalid tar.zst case {i} was not rejected before writing.");
                }
            }

            var outsideDir = Path.Combine(tempRoot, "outside");
            Directory.CreateDirectory(outsideDir);
            junctionPath = Path.Combine(tempRoot, "redirect");
            CreateDirectoryJunction(junctionPath, outsideDir);
            var junctionRejected = false;
            try
            {
                ExtractCliRuntime(archivePath, junctionPath);
            }
            catch
            {
                junctionRejected = true;
            }

            if (!junctionRejected || Directory.EnumerateFileSystemEntries(outsideDir).Any())
            {
                throw new InvalidOperationException("tar.zst extractor followed a directory junction.");
            }

            Console.WriteLine("Zstd tar.zst payload self-test passed: solid compression, round-trip hashes, 7 invalid archives and junction boundary.");
        }
        finally
        {
            try
            {
                if (!string.IsNullOrEmpty(junctionPath) && Directory.Exists(junctionPath))
                {
                    Directory.Delete(junctionPath, recursive: false);
                }
            }
            catch
            {
            }

            try
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private static CompressionStream CreateCompressionStream(Stream output, int level)
    {
        var stream = new CompressionStream(output, level: level, bufferSize: 256 * 1024, leaveOpen: true);
        stream.SetParameter(ZSTD_cParameter.ZSTD_c_checksumFlag, 1);
        stream.SetParameter(ZSTD_cParameter.ZSTD_c_windowLog, WindowLog);
        stream.SetParameter(ZSTD_cParameter.ZSTD_c_enableLongDistanceMatching, 1);
        var workers = Math.Clamp(Environment.ProcessorCount, 1, 8);
        if (workers > 1)
        {
            try
            {
                stream.SetParameter(ZSTD_cParameter.ZSTD_c_nbWorkers, workers);
            }
            catch
            {
                // Single-threaded fallback if worker threads are not supported by this build.
            }
        }

        return stream;
    }

    private static DecompressionStream CreateDecompressionStream(Stream input)
    {
        var decompressor = new Decompressor();
        decompressor.SetParameter(ZSTD_dParameter.ZSTD_d_windowLogMax, WindowLog);
        return new DecompressionStream(input, decompressor, bufferSize: 256 * 1024, leaveOpen: true);
    }

    private static int ValidateArchiveEntries(string archivePath, string fullDestination, string destinationPrefix)
    {
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var requiredTarget = Path.GetFullPath(
            Path.Combine(fullDestination, RequiredCliRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        var fileCount = 0;

        using var input = new FileStream(
            archivePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 1024 * 1024,
            FileOptions.SequentialScan);
        using var zstdStream = CreateDecompressionStream(input);
        using var tarReader = new TarReader(zstdStream, leaveOpen: true);
        while (tarReader.GetNextEntry(copyData: false) is { } entry)
        {
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.Directory))
            {
                throw new InvalidOperationException($"本地运行组件压缩包包含不受支持的条目类型：{entry.EntryType}");
            }

            var target = ResolveAndValidateTargetPath(entry.Name, fullDestination, destinationPrefix);
            var normalizedKey = target.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!seenPaths.Add(normalizedKey))
            {
                throw new InvalidOperationException($"本地运行组件压缩包包含重复路径：{entry.Name}");
            }

            EnsureNoDirectoryReparseInAncestors(target);
            if (entry.EntryType == TarEntryType.RegularFile)
            {
                fileCount++;
            }
        }

        if (!seenPaths.Contains(requiredTarget))
        {
            throw new InvalidOperationException("本地运行组件压缩包缺少 Codex CLI。");
        }

        return fileCount;
    }

    private static string ResolveAndValidateTargetPath(string rawEntryName, string fullDestination, string destinationPrefix)
    {
        if (string.IsNullOrWhiteSpace(rawEntryName))
        {
            throw new InvalidOperationException("本地运行组件压缩包包含空路径。");
        }

        var relative = rawEntryName.Replace('/', '\\');
        var isDir = relative.EndsWith('\\');
        var trimmed = relative.TrimEnd('\\');
        var parts = trimmed.Split('\\');
        if ((!isDir && parts.Length < 2) ||
            !string.Equals(parts[0], "node_modules", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"本地运行组件压缩包包含无效路径：{rawEntryName}");
        }

        foreach (var part in parts)
        {
            if (string.IsNullOrWhiteSpace(part) ||
                part is "." or ".." ||
                !string.Equals(part, part.TrimEnd('.', ' '), StringComparison.Ordinal) ||
                part.IndexOfAny(InvalidPathSegmentChars) >= 0)
            {
                throw new InvalidOperationException($"本地运行组件压缩包包含非法路径段：{rawEntryName}");
            }
        }

        var target = Path.GetFullPath(Path.Combine(fullDestination, trimmed));
        if (!target.StartsWith(destinationPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"本地运行组件压缩包包含越界路径：{rawEntryName}");
        }

        return target;
    }

    private static void EnsureNoDirectoryReparseInAncestors(string path)
    {
        var cursor = path;
        while (!string.IsNullOrWhiteSpace(cursor))
        {
            if (Directory.Exists(cursor))
            {
                var attrs = File.GetAttributes(cursor);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidOperationException("本地运行组件目标路径不能包含目录重定向或符号链接。");
                }
            }
            else if (File.Exists(cursor))
            {
                var info = new FileInfo(cursor);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0 &&
                    !string.IsNullOrEmpty(info.LinkTarget))
                {
                    throw new InvalidOperationException("本地运行组件目标路径不能包含符号链接文件。");
                }
            }

            var parent = Path.GetDirectoryName(cursor);
            if (string.Equals(parent, cursor, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            cursor = parent;
        }
    }

    private static List<SourceFileEntry> CollectRegularFiles(string sourceRoot, string nodeModulesRoot)
    {
        var result = new List<SourceFileEntry>();
        var stack = new Stack<DirectoryInfo>();
        stack.Push(new DirectoryInfo(nodeModulesRoot));
        var rootPrefix = sourceRoot + Path.DirectorySeparatorChar;

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException($"Refusing to pack symbolic link/junction directory: {current.FullName}");
            }

            foreach (var entry in current.EnumerateFileSystemInfos())
            {
                if (entry is DirectoryInfo dir)
                {
                    if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        throw new InvalidOperationException($"Refusing to pack symbolic link/junction directory: {dir.FullName}");
                    }
                    stack.Push(dir);
                }
                else if (entry is FileInfo file)
                {
                    if ((file.Attributes & FileAttributes.ReparsePoint) != 0 && !string.IsNullOrEmpty(file.LinkTarget))
                    {
                        throw new InvalidOperationException($"Refusing to pack symbolic link file: {file.FullName}");
                    }

                    if (!file.FullName.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException($"File escaped source root: {file.FullName}");
                    }

                    var rel = file.FullName[rootPrefix.Length..].Replace('\\', '/');
                    result.Add(new SourceFileEntry(file.FullName, rel, file.Length, file.LastWriteTimeUtc));
                }
            }
        }

        return result;
    }

    private static int GetCompressionGroupRank(string relativePath)
    {
        var ext = Path.GetExtension(relativePath);
        if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)) return 0;
        if (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)) return 1;
        if (ext.Equals(".node", StringComparison.OrdinalIgnoreCase)) return 2;
        return 3;
    }

    private static void WriteEntryWithRetry(TarEntry entry, string targetPath)
    {
        for (var attempt = 1; attempt <= 40; attempt++)
        {
            try
            {
                using (var dest = new FileStream(
                           targetPath,
                           FileMode.Create,
                           FileAccess.Write,
                           FileShare.None,
                           bufferSize: 256 * 1024))
                {
                    if (entry.DataStream is not null)
                    {
                        entry.DataStream.CopyTo(dest, 256 * 1024);
                    }
                }

                if (entry.ModificationTime > DateTimeOffset.MinValue)
                {
                    File.SetLastWriteTimeUtc(targetPath, entry.ModificationTime.UtcDateTime);
                }
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 40)
            {
                Thread.Sleep(250);
            }
        }
    }

    private static void CreateRawTestArchive(string outputPath, (string Name, TarEntryType Type)[] entries)
    {
        using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var zstd = CreateCompressionStream(fs, level: 3);
        using var writer = new TarWriter(zstd, TarEntryFormat.Pax, leaveOpen: true);
        foreach (var (name, type) in entries)
        {
            if (type == TarEntryType.SymbolicLink)
            {
                var linkEntry = new PaxTarEntry(TarEntryType.SymbolicLink, name)
                {
                    LinkName = "../outside.txt"
                };
                writer.WriteEntry(linkEntry);
            }
            else
            {
                var fileEntry = new PaxTarEntry(TarEntryType.RegularFile, name)
                {
                    DataStream = new MemoryStream("fixture"u8.ToArray())
                };
                writer.WriteEntry(fileEntry);
            }
        }
    }

    private static void CreateDirectoryJunction(string junctionPath, string targetPath)
    {
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{targetPath}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to create test junction.");
        proc.WaitForExit(5000);
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException("mklink /J failed: " + proc.StandardError.ReadToEnd());
        }
    }

    private static string ComputeSha256(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    internal sealed record PackSummary(int FileCount, long RawBytes, long CompressedBytes, double ElapsedSeconds);

    private sealed record SourceFileEntry(string FullPath, string RelativeTarPath, long Length, DateTime LastWriteTimeUtc);
}
