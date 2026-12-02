# Helpers shared by the installer and its isolated package tests.
# Keep this file compatible with Windows PowerShell 5.1.
function Test-ManagerPathHasDirectoryReparse {
    param([Parameter(Mandatory)][string]$Path)

    $cursor = [IO.Path]::GetFullPath($Path)
    while (-not [string]::IsNullOrWhiteSpace($cursor)) {
        if (Test-Path -LiteralPath $cursor) {
            $item = Get-Item -LiteralPath $cursor -Force
            if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -and
                ($item.PSIsContainer -or $item.LinkType -in @('SymbolicLink', 'Junction'))) {
                return $true
            }
        }
        $parent = Split-Path -Parent $cursor
        if ([string]::IsNullOrWhiteSpace($parent) -or
            [string]::Equals($parent, $cursor, [StringComparison]::OrdinalIgnoreCase)) {
            break
        }
        $cursor = $parent
    }
    return $false
}

function Expand-ManagerApplication {
    param(
        [Parameter(Mandatory)][string]$ArchivePath,
        [Parameter(Mandatory)][string]$ExecutablePath
    )
    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($ArchivePath)
    try {
        if ($archive.Entries.Count -ne 1 -or $archive.Entries[0].FullName -cne 'CodexAccountManager.exe') {
            throw '主程序压缩包格式无效。'
        }
        for ($attempt = 1; $attempt -le 40; $attempt++) {
            try {
                [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.Entries[0], $ExecutablePath, $true)
                return
            } catch {
                $cause = $_.Exception.GetBaseException()
                if ($attempt -eq 40 -or ($cause -isnot [IO.IOException] -and $cause -isnot [UnauthorizedAccessException])) { throw }
                Start-Sleep -Milliseconds 250
            }
        }
    } finally { $archive.Dispose() }
}

function Expand-ManagerCliRuntime {
    param(
        [Parameter(Mandatory)][string]$ArchivePath,
        [Parameter(Mandatory)][string]$Destination,
        [string]$ApplicationExecutablePath
    )

    if ($ArchivePath.EndsWith('.tar.zst', [StringComparison]::OrdinalIgnoreCase) -or
        $ArchivePath.EndsWith('.zst', [StringComparison]::OrdinalIgnoreCase)) {
        if ([string]::IsNullOrWhiteSpace($ApplicationExecutablePath) -or
            -not (Test-Path -LiteralPath $ApplicationExecutablePath -PathType Leaf)) {
            throw '缺少用于解压 Zstd 运行组件的主程序文件。'
        }
        if (Test-ManagerPathHasDirectoryReparse -Path $Destination) {
            throw '本地运行组件目标路径不能包含目录重定向或符号链接。'
        }
        $stdoutFile = [IO.Path]::GetTempFileName()
        $stderrFile = [IO.Path]::GetTempFileName()
        try {
            $quotedArgs = @(
                '--extract-cli-zstd',
                ('"' + $ArchivePath.Replace('"', '\"') + '"'),
                ('"' + $Destination.Replace('"', '\"') + '"')
            )
            $proc = Start-Process -FilePath $ApplicationExecutablePath -ArgumentList $quotedArgs `
                -WindowStyle Hidden -Wait -PassThru `
                -RedirectStandardOutput $stdoutFile -RedirectStandardError $stderrFile
            if ($proc.ExitCode -ne 0) {
                $detail = (
                    (Get-Content -LiteralPath $stderrFile -Raw -ErrorAction SilentlyContinue) + "`r`n" +
                    (Get-Content -LiteralPath $stdoutFile -Raw -ErrorAction SilentlyContinue)
                ).Trim()
                if ([string]::IsNullOrWhiteSpace($detail)) {
                    throw "本地运行组件 Zstd 解压失败（退出码 $($proc.ExitCode)）。"
                }
                throw $detail
            }
        }
        finally {
            Remove-Item -LiteralPath $stdoutFile, $stderrFile -Force -ErrorAction SilentlyContinue
        }
        return
    }

    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
    $root = [IO.Path]::GetFullPath($Destination).TrimEnd('\')
    $prefix = $root + '\'
    $archive = [IO.Compression.ZipFile]::OpenRead($ArchivePath)
    try {
        $files = [Collections.Generic.List[object]]::new()
        $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($entry in $archive.Entries) {
            $relative = $entry.FullName.Replace('/', '\')
            $parts = $relative.TrimEnd('\').Split('\')
            if (($parts.Count -lt 2 -and -not $relative.EndsWith('\')) -or $parts[0] -ne 'node_modules' -or
                @($parts | Where-Object {
                    [string]::IsNullOrWhiteSpace($_) -or $_ -in @('.', '..') -or
                    $_ -ne $_.TrimEnd('.', ' ') -or $_.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0
                }).Count -gt 0) {
                throw '本地运行组件压缩包包含无效路径。'
            }
            $target = [IO.Path]::GetFullPath((Join-Path $root $relative))
            if (-not $target.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) -or
                -not $seen.Add($target.TrimEnd('\'))) {
                throw '本地运行组件压缩包包含越界或重复路径。'
            }
            if (Test-ManagerPathHasDirectoryReparse -Path $target) {
                throw '本地运行组件目标路径不能包含目录重定向或符号链接。'
            }
            if (-not $relative.EndsWith('\')) {
                $files.Add([pscustomobject]@{ Entry = $entry; Target = $target })
            }
        }
        $cliRelative = 'node_modules\@openai\codex-win32-x64\vendor\x86_64-pc-windows-msvc\bin\codex.exe'
        if (-not $seen.Contains((Join-Path $root $cliRelative))) {
            throw '本地运行组件压缩包缺少 Codex CLI。'
        }
        # Validate every entry before writing anything; old flat payloads remain
        # supported by the caller. Extract directly to avoid a second full copy.
        foreach ($file in $files) {
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $file.Target) | Out-Null
            [IO.Compression.ZipFileExtensions]::ExtractToFile($file.Entry, $file.Target, $true)
        }
    }
    finally {
        $archive.Dispose()
    }
}

function Get-ManagerCliRuntimeVersion {
    param([Parameter(Mandatory)][string]$CliRoot)

    $packageJson = Join-Path $CliRoot 'node_modules\@openai\codex\package.json'
    if (-not (Test-Path -LiteralPath $packageJson -PathType Leaf)) {
        return $null
    }
    try {
        $parsed = Get-Content -LiteralPath $packageJson -Raw -Encoding UTF8 | ConvertFrom-Json
        $version = [string]$parsed.version
        if ([string]::IsNullOrWhiteSpace($version)) { return $null }
        return $version.Trim()
    }
    catch {
        return $null
    }
}

function Test-ManagerCliRuntimeComplete {
    param(
        [Parameter(Mandatory)][string]$CliRoot,
        [string]$ExpectedVersion
    )

    if ([string]::IsNullOrWhiteSpace($CliRoot) -or
        -not (Test-Path -LiteralPath $CliRoot -PathType Container) -or
        (Test-ManagerPathHasDirectoryReparse -Path $CliRoot)) {
        return $false
    }
    $requiredRelative = @(
        'node_modules\@openai\codex\package.json',
        'node_modules\@openai\codex-win32-x64\vendor\x86_64-pc-windows-msvc\bin\codex.exe',
        'node_modules\@openai\codex-win32-x64\vendor\x86_64-pc-windows-msvc\codex-resources\codex-command-runner.exe'
    )
    foreach ($rel in $requiredRelative) {
        $full = Join-Path $CliRoot $rel
        if (-not (Test-Path -LiteralPath $full -PathType Leaf)) {
            return $false
        }
    }
    if (-not [string]::IsNullOrWhiteSpace($ExpectedVersion)) {
        $actual = Get-ManagerCliRuntimeVersion -CliRoot $CliRoot
        if (-not [string]::Equals($actual, $ExpectedVersion.Trim(), [StringComparison]::OrdinalIgnoreCase)) {
            return $false
        }
    }
    return $true
}

function Initialize-ManagerHardLinkHelper {
    if (-not ('CamNativeHardLink' -as [type])) {
        Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class CamNativeHardLink {
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);
}
"@
    }
}

function Copy-ManagerExistingCliRuntime {
    param(
        [Parameter(Mandatory)][string]$Source,
        [Parameter(Mandatory)][string]$Destination,
        [string]$ExpectedVersion
    )

    $sourceFull = [IO.Path]::GetFullPath($Source).TrimEnd('\')
    $destFull = [IO.Path]::GetFullPath($Destination).TrimEnd('\')
    if (-not (Test-ManagerCliRuntimeComplete -CliRoot $sourceFull -ExpectedVersion $ExpectedVersion)) {
        throw "现有本地 Codex CLI 运行组件不完整或版本不匹配（期望版本：$ExpectedVersion）：$sourceFull"
    }
    if (Test-ManagerPathHasDirectoryReparse -Path $destFull) {
        throw '本地运行组件目标路径不能包含目录重定向或符号链接。'
    }
    if ([string]::Equals($sourceFull, $destFull, [StringComparison]::OrdinalIgnoreCase)) {
        return [pscustomobject]@{ Mode = 'InPlace'; HardLinked = 0; Copied = 0 }
    }

    $sourceNodeModules = Join-Path $sourceFull 'node_modules'
    $destNodeModules = Join-Path $destFull 'node_modules'
    if (Test-ManagerPathHasDirectoryReparse -Path $sourceNodeModules) {
        throw '源本地运行组件目录不能包含目录重定向或符号链接。'
    }

    Initialize-ManagerHardLinkHelper
    $sourcePrefix = $sourceFull + '\'
    $hardLinked = 0
    $copied = 0
    $stack = [Collections.Generic.Stack[string]]::new()
    $stack.Push($sourceNodeModules)
    while ($stack.Count -gt 0) {
        $current = $stack.Pop()
        $currentItem = Get-Item -LiteralPath $current -Force
        if (($currentItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "源本地运行组件包含目录重定向：$current"
        }
        $relDir = $current.Substring($sourcePrefix.Length)
        $targetDir = Join-Path $destFull $relDir
        New-Item -ItemType Directory -Force -Path $targetDir | Out-Null
        foreach ($entry in Get-ChildItem -LiteralPath $current -Force) {
            if ($entry.PSIsContainer) {
                $stack.Push($entry.FullName)
                continue
            }
            if (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -and
                $entry.LinkType -in @('SymbolicLink', 'Junction')) {
                throw "源本地运行组件包含符号链接文件：$($entry.FullName)"
            }
            $relFile = $entry.FullName.Substring($sourcePrefix.Length)
            $targetFile = Join-Path $destFull $relFile
            if (Test-Path -LiteralPath $targetFile -PathType Leaf) {
                Remove-Item -LiteralPath $targetFile -Force
            }
            if ([CamNativeHardLink]::CreateHardLinkW($targetFile, $entry.FullName, [IntPtr]::Zero)) {
                $hardLinked++
            }
            else {
                Copy-Item -LiteralPath $entry.FullName -Destination $targetFile -Force
                $copied++
            }
        }
    }

    $sourcePkgJson = Join-Path $sourceFull 'package.json'
    if (Test-Path -LiteralPath $sourcePkgJson -PathType Leaf) {
        $targetPkgJson = Join-Path $destFull 'package.json'
        if (Test-Path -LiteralPath $targetPkgJson -PathType Leaf) {
            Remove-Item -LiteralPath $targetPkgJson -Force
        }
        if ([CamNativeHardLink]::CreateHardLinkW($targetPkgJson, $sourcePkgJson, [IntPtr]::Zero)) {
            $hardLinked++
        }
        else {
            Copy-Item -LiteralPath $sourcePkgJson -Destination $targetPkgJson -Force
            $copied++
        }
    }

    $mode = if ($copied -eq 0 -and $hardLinked -gt 0) { 'HardLink' } elseif ($hardLinked -gt 0) { 'Mixed' } else { 'Copy' }
    return [pscustomobject]@{ Mode = $mode; HardLinked = $hardLinked; Copied = $copied }
}

function Compress-ManagerInstalledBinaries {
    param([Parameter(Mandatory)][string]$InstallRoot)

    # Windows transparently decompresses executable pages when reading them.
    # Only shipped binaries are touched; settings, credentials and history are not.
    $root = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\')
    $compact = Join-Path $env:SystemRoot 'System32\compact.exe'
    $result = [pscustomobject]@{ Compressed = 0; Skipped = 0; Failed = 0; Algorithm = 'LZX' }
    if (-not (Test-Path -LiteralPath $compact -PathType Leaf)) { return $result }
    $files = [Collections.Generic.List[string]]::new()
    $manager = Join-Path $root 'CodexAccountManager.exe'
    if (Test-Path -LiteralPath $manager -PathType Leaf) { $files.Add($manager) }
    $cliRoot = Join-Path $root '.tools\codex-cli\node_modules'
    foreach ($candidate in @($root, $cliRoot)) {
        if (Test-ManagerPathHasDirectoryReparse -Path $candidate) {
            return $result
        }
    }
    $directories = [Collections.Generic.Stack[string]]::new()
    if (Test-Path -LiteralPath $cliRoot -PathType Container) { $directories.Push($cliRoot) }
    while ($directories.Count -gt 0) {
        $directory = $directories.Pop()
        if (((Get-Item -LiteralPath $directory -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { continue }
        foreach ($item in Get-ChildItem -LiteralPath $directory -Force) {
            if ($item.PSIsContainer) { $directories.Push($item.FullName) }
            elseif ($item.Extension -in @('.exe', '.dll', '.node') -and $item.Length -ge 64KB) { $files.Add($item.FullName) }
        }
    }
    foreach ($file in $files) {
        $item = Get-Item -LiteralPath $file -Force
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            $result.Skipped++
            continue
        }
        try {
            # Prefer LZX (same algorithm as Windows CompactOS) for maximum disk savings
            # on cold/large Rust CLI binaries; fall back to XPRESS16K if unavailable.
            # No /S or directory flag: never mark user-data directories compressed.
            & $compact /C /EXE:LZX /Q $file 2>&1 | Out-Null
            if ($LASTEXITCODE -eq 0) {
                $result.Compressed++
            }
            else {
                & $compact /C /EXE:XPRESS16K /Q $file 2>&1 | Out-Null
                if ($LASTEXITCODE -eq 0) {
                    $result.Compressed++
                    $result.Algorithm = 'XPRESS16K'
                }
                else {
                    $result.Failed++
                }
            }
        }
        catch { $result.Failed++ }
    }
    # FAT/exFAT, locked files and unsupported Windows configurations are harmless:
    # the complete, byte-identical runtime remains usable without compression.
    return $result
}
