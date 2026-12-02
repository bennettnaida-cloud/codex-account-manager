Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\packaging\installer\Install-ManagerPayload.ps1')
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('cam-payload-test-' + [guid]::NewGuid().ToString('N'))
$cliPath = 'node_modules/@openai/codex-win32-x64/vendor/x86_64-pc-windows-msvc/bin/codex.exe'
$junction = $null

function New-FixtureArchive {
    param([string]$Path, [string[]]$Names)
    $zip = [IO.Compression.ZipFile]::Open($Path, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($name in $Names) {
            $entry = $zip.CreateEntry($name)
            $writer = [IO.StreamWriter]::new($entry.Open())
            try { $writer.Write(('fixture-content' * 12000)) } finally { $writer.Dispose() }
        }
    } finally { $zip.Dispose() }
}

try {
    New-Item -ItemType Directory -Path $testRoot | Out-Null
    $valid = Join-Path $testRoot 'valid.zip'
    New-FixtureArchive $valid @($cliPath, 'node_modules/voice/test.dll', 'node_modules/license.txt')
    $install = Join-Path $testRoot '安装 空格'
    New-Item -ItemType Directory -Path $install | Out-Null
    $appArchive = Join-Path $testRoot 'app.zip'
    New-FixtureArchive $appArchive @('CodexAccountManager.exe')
    $appExe = Join-Path $install 'CodexAccountManager.exe'
    Expand-ManagerApplication $appArchive $appExe
    $appHash = (Get-FileHash -LiteralPath $appExe).Hash
    $badAppArchive = Join-Path $testRoot 'bad-app.zip'
    New-FixtureArchive $badAppArchive @('../CodexAccountManager.exe')
    $rejected = $false
    try { Expand-ManagerApplication $badAppArchive $appExe } catch { $rejected = $true }
    if (-not $rejected -or (Get-FileHash -LiteralPath $appExe).Hash -ne $appHash) {
        throw 'Invalid application archive replaced the original executable.'
    }
    $runtime = Join-Path $install '.tools\codex-cli'
    Expand-ManagerCliRuntime $valid $runtime
    $cli = Join-Path $runtime $cliPath
    $originalHash = (Get-FileHash -LiteralPath $cli).Hash
    $data = Join-Path $install 'accounts.json'
    [IO.File]::WriteAllText($data, '[{"name":"fixture"}]')
    $dataHash = (Get-FileHash -LiteralPath $data).Hash
    $compression = Compress-ManagerInstalledBinaries $install
    if ((Get-FileHash -LiteralPath $cli).Hash -ne $originalHash -or
        (Get-FileHash -LiteralPath $data).Hash -ne $dataHash) { throw 'Compression changed file contents.' }
    if (((Get-Item -LiteralPath $data).Attributes -band ([IO.FileAttributes]::Compressed -bor [IO.FileAttributes]::ReparsePoint)) -ne 0) {
        throw 'Compression touched user settings.'
    }
    # A later upgrade must overwrite transparently compressed files normally.
    Expand-ManagerCliRuntime $valid $runtime
    Expand-ManagerApplication $appArchive $appExe
    if ((Get-FileHash -LiteralPath $appExe).Hash -ne $appHash) { throw 'Compressed application upgrade changed bytes.' }
    if ((Get-FileHash -LiteralPath $cli).Hash -ne $originalHash) { throw 'Reinstall changed runtime bytes.' }

    # A locked binary must remain intact and be reported as an optional failure.
    $lockedRoot = Join-Path $testRoot 'locked'
    New-Item -ItemType Directory -Path $lockedRoot | Out-Null
    $lockedExe = Join-Path $lockedRoot 'CodexAccountManager.exe'
    Copy-Item -LiteralPath $appExe -Destination $lockedExe
    $lockedHash = (Get-FileHash -LiteralPath $lockedExe).Hash
    $lock = [IO.File]::Open($lockedExe, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None)
    try { $lockedResult = Compress-ManagerInstalledBinaries $lockedRoot } finally { $lock.Dispose() }
    if ($lockedResult.Failed -ne 1 -or (Get-FileHash -LiteralPath $lockedExe).Hash -ne $lockedHash) {
        throw ('Locked-file compression did not fall back safely: ' + ($lockedResult | ConvertTo-Json -Compress) + '; attributes=' + (Get-Item -LiteralPath $lockedExe).Attributes)
    }

    $invalidCases = @(
        @($cliPath, '../outside.txt'),
        @($cliPath, 'node_modules/../../outside.txt'),
        @($cliPath, 'node_modules/a:stream'),
        @($cliPath, 'node_modules/trailing. '),
        @($cliPath, $cliPath.ToUpperInvariant()),
        @('node_modules/missing-cli.txt')
    )
    for ($i = 0; $i -lt $invalidCases.Count; $i++) {
        $archive = Join-Path $testRoot ("invalid-$i.zip")
        $destination = Join-Path $testRoot ("rejected-$i")
        New-FixtureArchive $archive $invalidCases[$i]
        $rejected = $false
        try { Expand-ManagerCliRuntime $archive $destination } catch { $rejected = $true }
        if (-not $rejected -or (Test-Path -LiteralPath $destination)) {
            throw "Archive case $i was not rejected before writing."
        }
    }
    $outside = Join-Path $testRoot 'outside'
    New-Item -ItemType Directory -Path $outside | Out-Null
    $junction = Join-Path $testRoot 'redirect'
    New-Item -ItemType Junction -Path $junction -Target $outside | Out-Null
    $rejected = $false
    try { Expand-ManagerCliRuntime $valid $junction } catch { $rejected = $true }
    if (-not $rejected -or @(Get-ChildItem -LiteralPath $outside -Force).Count -ne 0) {
        throw 'Archive extraction followed a directory redirect.'
    }
    $redirectResult = Compress-ManagerInstalledBinaries $junction
    if ($redirectResult.Compressed -ne 0) { throw 'Compression followed a directory redirect.' }

    # Existing CLI reuse via hardlink must survive deleting the old version folder.
    $reuseSrc = Join-Path $testRoot 'old-version\.tools\codex-cli'
    $reuseDst = Join-Path $testRoot 'new-version\.tools\codex-cli'
    $reuseCliRel = 'node_modules\@openai\codex-win32-x64\vendor\x86_64-pc-windows-msvc\bin\codex.exe'
    $reuseRunnerRel = 'node_modules\@openai\codex-win32-x64\vendor\x86_64-pc-windows-msvc\codex-resources\codex-command-runner.exe'
    $reusePkgRel = 'node_modules\@openai\codex\package.json'
    foreach ($rel in @($reuseCliRel, $reuseRunnerRel, $reusePkgRel)) {
        $full = Join-Path $reuseSrc $rel
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $full) | Out-Null
        if ($rel -eq $reusePkgRel) {
            [IO.File]::WriteAllText($full, '{"name":"@openai/codex","version":"0.163.0"}')
        } else {
            [IO.File]::WriteAllText($full, ('cli-reuse-fixture-' * 10000))
        }
    }
    $reuseHash = (Get-FileHash -LiteralPath (Join-Path $reuseSrc $reuseCliRel)).Hash
    $reuseResult = Copy-ManagerExistingCliRuntime -Source $reuseSrc -Destination $reuseDst -ExpectedVersion '0.163.0'
    if ($reuseResult.HardLinked -lt 3) {
        throw ('Expected same-volume NTFS hardlink reuse, got: ' + ($reuseResult | ConvertTo-Json -Compress))
    }
    Remove-Item -LiteralPath (Join-Path $testRoot 'old-version') -Recurse -Force
    if ((Get-FileHash -LiteralPath (Join-Path $reuseDst $reuseCliRel)).Hash -ne $reuseHash) {
        throw 'Reused CLI binary did not survive removal of the previous version directory.'
    }
    $mismatchRejected = $false
    try {
        Copy-ManagerExistingCliRuntime -Source $reuseDst -Destination (Join-Path $testRoot 'mismatch-version') -ExpectedVersion '0.164.0' | Out-Null
    } catch { $mismatchRejected = $true }
    if (-not $mismatchRejected) { throw 'CLI reuse accepted a mismatched version.' }

    Write-Output ('Payload regression tests passed: offline extraction, full hashes, LZX/compressed-file upgrade, locked-file fallback, hardlink CLI reuse, data isolation, seven invalid archives and junction boundary. Compressed={0} ({1})' -f $compression.Compressed, $compression.Algorithm)
}
finally {
    if ($junction -and (Test-Path -LiteralPath $junction)) { [IO.Directory]::Delete($junction) }
    $boundary = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
    $resolved = [IO.Path]::GetFullPath($testRoot)
    if ($resolved.StartsWith($boundary, [StringComparison]::OrdinalIgnoreCase) -and
        [IO.Path]::GetFileName($resolved).StartsWith('cam-payload-test-') -and (Test-Path -LiteralPath $resolved)) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
