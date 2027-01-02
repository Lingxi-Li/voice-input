#Requires -Version 7.2
<#
.SYNOPSIS
    Builds an Option B release bundle for voice-input with a single-file compressed self-contained .NET 10 front-end.

.DESCRIPTION
    Publishes the single-file compressed self-contained .NET 10 win-x64 WinExe front-end
    (preventing background .NET Desktop Runtime updates from breaking the installed app) and
    stages the slim Python worker source (excluding __pycache__ and bytecode), uv lockfiles,
    default configuration, wordlists, license notices, and the local deployment script into
    the output directory without bundling a Python runtime or using PyInstaller.

    When rebuilding in-place into an existing directory (such as dist\voice-input), any
    running VoiceInput.exe instance from that directory is stopped cleanly by PID first, stale
    root-level build artifacts are removed, heavy deployed runtime directories (models\,
    .venv\, llama\, logs\) are preserved, and any existing non-empty audio.input_device_id in
    OutputDir\config.json is carried over into the newly staged config.json by default unless
    -Clean is specified.

.PARAMETER OutputDir
    Target directory for the staged release bundle. Defaults to <repo>\dist\voice-input.

.PARAMETER Configuration
    .NET build configuration to publish (Release or Debug). Defaults to Release.

.PARAMETER Clean
    Removes the entire OutputDir (including models\, .venv\, llama\, and logs\) before
    staging a completely fresh bundle.

.PARAMETER PreserveConfig
    Preserves existing config.json, config\hot.txt, and config\hot-rule.txt in OutputDir
    during an in-place rebuild, copying defaults only for files that do not yet exist.
    Cannot be combined with -Clean.
#>
[CmdletBinding()]
param(
    [string]$OutputDir,

    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release',

    [switch]$Clean,

    [switch]$PreserveConfig
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($Clean -and $PreserveConfig) {
    throw 'Cannot combine -Clean and -PreserveConfig.'
}

$preservedRuntimeDirNames = @('models', '.venv', 'llama', 'logs')

function Resolve-FullPath {
    param([Parameter(Mandatory)][string]$Path)
    $unresolved = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
    return [System.IO.Path]::GetFullPath($unresolved)
}

function Test-PathIsSameOrDescendant {
    param(
        [Parameter(Mandatory)][string]$Candidate,
        [Parameter(Mandatory)][string]$Base
    )

    $normCandidate = $Candidate.TrimEnd('\', '/')
    $normBase = $Base.TrimEnd('\', '/')
    return $normCandidate -ieq $normBase -or
        $normCandidate.StartsWith($normBase + '\', [System.StringComparison]::OrdinalIgnoreCase)
}

function Test-PathsOverlap {
    param(
        [Parameter(Mandatory)][string]$PathA,
        [Parameter(Mandatory)][string]$PathB
    )

    return (Test-PathIsSameOrDescendant -Candidate $PathA -Base $PathB) -or
        (Test-PathIsSameOrDescendant -Candidate $PathB -Base $PathA)
}

function Assert-NoReparsePoint {
    param([Parameter(Mandatory)][string]$TargetPath)

    if (Test-Path -LiteralPath $TargetPath) {
        $item = Get-Item -LiteralPath $TargetPath -Force
        if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Refusing to mutate symlink or junction: $TargetPath"
        }
    }
}

function Assert-NoReparsePointInExistingPath {
    param([Parameter(Mandatory)][string]$TargetPath)

    $current = $TargetPath.TrimEnd('\', '/')
    while (-not [string]::IsNullOrEmpty($current)) {
        Assert-NoReparsePoint -TargetPath $current
        $parent = Split-Path -Parent $current
        if ([string]::IsNullOrEmpty($parent) -or $parent -ieq $current) {
            break
        }
        $current = $parent
    }
}

function Assert-SafeOutputDirectory {
    param(
        [Parameter(Mandatory)][string]$TargetDir,
        [Parameter(Mandatory)][string]$RepoRoot
    )

    $normalizedTarget = $TargetDir.TrimEnd('\', '/')
    $normalizedRepo = $RepoRoot.TrimEnd('\', '/')
    $rootDrive = ([System.IO.Path]::GetPathRoot($TargetDir)).TrimEnd('\', '/')

    if ([string]::IsNullOrWhiteSpace($normalizedTarget) -or $normalizedTarget -ieq $rootDrive) {
        throw "Refusing to clean filesystem root: $TargetDir"
    }

    if ($normalizedTarget -ieq $normalizedRepo) {
        throw "Refusing to use repository root as OutputDir: $TargetDir"
    }

    if (Test-PathIsSameOrDescendant -Candidate $normalizedRepo -Base $normalizedTarget) {
        throw "Refusing to clean an ancestor of the repository root: $TargetDir"
    }

    $protectedLegacyRoot = 'C:\apps\CapsWriter-Offline'
    if (Test-PathsOverlap -PathA $normalizedTarget -PathB $protectedLegacyRoot) {
        throw "Refusing to target or delete across protected production directory: $TargetDir"
    }

    $protectedRepoDirs = @(
        '.git',
        '.venv',
        'benchmarks',
        'config',
        'docs',
        'llama',
        'models',
        'scripts',
        'src',
        'tests',
        'worker'
    )
    foreach ($relDir in $protectedRepoDirs) {
        $protectedPath = Join-Path $normalizedRepo $relDir
        if (Test-PathsOverlap -PathA $normalizedTarget -PathB $protectedPath) {
            throw "Refusing to use repository source or runtime directory as OutputDir: $TargetDir"
        }
    }

    Assert-NoReparsePointInExistingPath -TargetPath $normalizedTarget

    if (Test-Path -LiteralPath $normalizedTarget) {
        if (-not (Test-Path -LiteralPath $normalizedTarget -PathType Container)) {
            throw "OutputDir exists and is not a directory: $TargetDir"
        }

        $distRoot = Join-Path $normalizedRepo 'dist'
        $isUnderDist = Test-PathIsSameOrDescendant -Candidate $normalizedTarget -Base $distRoot
        $existingEntries = @(Get-ChildItem -LiteralPath $normalizedTarget -Force)
        $isExistingBundle =
            (Test-Path -LiteralPath (Join-Path $normalizedTarget 'VoiceInput.exe') -PathType Leaf) -and
            (Test-Path -LiteralPath (Join-Path $normalizedTarget 'pyproject.toml') -PathType Leaf)

        if (-not $isUnderDist -and $existingEntries.Count -gt 0 -and -not $isExistingBundle) {
            throw "Refusing to mutate non-empty unrelated directory: $TargetDir"
        }
    }
}

function Wait-TargetFilesUnlocked {
    param([Parameter(Mandatory)][string]$TargetDir)

    $lockProbeFiles = @(
        (Join-Path $TargetDir 'VoiceInput.exe'),
        (Join-Path $TargetDir 'VoiceInput.dll'),
        (Join-Path $TargetDir 'coreclr.dll'),
        (Join-Path $TargetDir 'llama\llama.dll')
    )

    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $deadline) {
        $allUnlocked = $true
        foreach ($probeFile in $lockProbeFiles) {
            if (-not (Test-Path -LiteralPath $probeFile -PathType Leaf)) {
                continue
            }

            $stream = $null
            try {
                $stream = [System.IO.File]::Open(
                    $probeFile,
                    [System.IO.FileMode]::Open,
                    [System.IO.FileAccess]::ReadWrite,
                    [System.IO.FileShare]::None)
            } catch [System.IO.IOException] {
                $allUnlocked = $false
                break
            } catch [System.UnauthorizedAccessException] {
                $allUnlocked = $false
                break
            } finally {
                if ($null -ne $stream) {
                    $stream.Dispose()
                }
            }
        }

        if ($allUnlocked) {
            return
        }

        Start-Sleep -Milliseconds 100
    }

    throw "Timed out waiting for file locks to clear in $TargetDir"
}

function Enter-TargetDirectoryLock {
    param([Parameter(Mandatory)][string]$TargetDir)

    $normalized = $TargetDir.TrimEnd('\', '/').ToLowerInvariant()
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($normalized)
    $hashBytes = [System.Security.Cryptography.SHA256]::HashData($bytes)
    $hashHex = ([System.BitConverter]::ToString($hashBytes)).Replace('-', '').Substring(0, 16)
    $mutexName = 'Local\VoiceInput_BundleLock_{0}' -f $hashHex

    $mutex = [System.Threading.Mutex]::new($false, $mutexName)
    $acquired = $false
    try {
        try {
            $acquired = $mutex.WaitOne(0)
        } catch [System.Threading.AbandonedMutexException] {
            $acquired = $true
        }

        if (-not $acquired) {
            $mutex.Dispose()
            throw "Another voice-input build or deploy is already operating on $TargetDir"
        }

        return $mutex
    } catch {
        if (-not $acquired) {
            $mutex.Dispose()
        }
        throw
    }
}

function Exit-TargetDirectoryLock {
    param([System.Threading.Mutex]$Mutex)

    if ($null -eq $Mutex) {
        return
    }
    try {
        $Mutex.ReleaseMutex()
    } catch {
        # Ignore release error if already released.
    } finally {
        $Mutex.Dispose()
    }
}

function Test-WorkerCommandTargetsDir {
    param(
        [string]$CommandLine,
        [Parameter(Mandatory)][string]$TargetDir
    )

    if ([string]::IsNullOrWhiteSpace($CommandLine)) {
        return $false
    }
    if ($CommandLine -inotmatch '(?:^|\s)-m\s+worker(?:\s|$)') {
        return $false
    }

    $cfgMatch = [regex]::Match($CommandLine, '(?:^|\s)--config(?:=|\s+)(?:"([^"]+)"|(\S+))', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
    if (-not $cfgMatch.Success) {
        return $false
    }

    $rawCfgPath = if ($cfgMatch.Groups[1].Success) { $cfgMatch.Groups[1].Value } else { $cfgMatch.Groups[2].Value }
    if ([string]::IsNullOrWhiteSpace($rawCfgPath) -or -not [System.IO.Path]::IsPathRooted($rawCfgPath)) {
        return $false
    }

    try {
        $fullCfgPath = [System.IO.Path]::GetFullPath($rawCfgPath)
    } catch {
        return $false
    }

    return Test-PathIsSameOrDescendant -Candidate $fullCfgPath -Base $TargetDir
}

function Stop-VerifiedProcess {
    param(
        [Parameter(Mandatory)][int]$ProcessId,
        [Parameter(Mandatory)][string]$ExpectedName,
        $ExpectedCreationDate
    )

    $live = @(Get-CimInstance -ClassName Win32_Process -Filter ('ProcessId = {0}' -f $ProcessId))
    if ($live.Count -eq 0) {
        return
    }

    $proc = $live[0]
    if (-not ([string]$proc.Name).Equals($ExpectedName, [System.StringComparison]::OrdinalIgnoreCase)) {
        return
    }
    if ($null -ne $ExpectedCreationDate -and $proc.CreationDate -ne $ExpectedCreationDate) {
        return
    }

    Stop-Process -Id $ProcessId -Force -ErrorAction SilentlyContinue
}

function Stop-RunningTargetInstances {
    param([Parameter(Mandatory)][string]$TargetDir)

    if (-not (Test-Path -LiteralPath $TargetDir -PathType Container)) {
        return @()
    }

    $currentSessionId = [System.Diagnostics.Process]::GetCurrentProcess().SessionId
    $expectedExePath = [System.IO.Path]::GetFullPath((Join-Path $TargetDir 'VoiceInput.exe'))

    # Fail closed on process discovery errors instead of silently assuming nothing is running.
    $candidates = @(Get-CimInstance -ClassName Win32_Process -Filter "Name = 'VoiceInput.exe'")
    $matchingFrontends = @()
    foreach ($proc in $candidates) {
        if ([int]$proc.SessionId -ne $currentSessionId) {
            continue
        }

        $exePath = [string]$proc.ExecutablePath
        if ([string]::IsNullOrWhiteSpace($exePath)) {
            if ($null -ne (Get-Process -Id ([int]$proc.ProcessId) -ErrorAction SilentlyContinue)) {
                throw ('Unable to inspect running VoiceInput.exe (PID={0}) in this session (possibly elevated). Exit it manually before building.' -f $proc.ProcessId)
            }
            continue
        }

        $fullExe = [System.IO.Path]::GetFullPath($exePath)
        if ($fullExe -ieq $expectedExePath) {
            $matchingFrontends += $proc
        }
    }

    $trackedTargets = @()
    $stoppedFrontendPids = @()
    $trackedPidSet = [System.Collections.Generic.HashSet[int]]::new()

    foreach ($proc in $matchingFrontends) {
        $procId = [int]$proc.ProcessId
        if ($trackedPidSet.Add($procId)) {
            $stoppedFrontendPids += $procId
            $trackedTargets += [pscustomobject]@{
                Pid          = $procId
                Name         = [string]$proc.Name
                CreationDate = $proc.CreationDate
                Role         = 'frontend'
            }
        }
    }

    # Match child or stray Python worker processes strictly by --config path inside TargetDir.
    $pythonProcs = @(Get-CimInstance -ClassName Win32_Process -Filter "Name = 'pythonw.exe' OR Name = 'python.exe'")
    $strayWorkerTargets = @()
    foreach ($pyProc in $pythonProcs) {
        if ([int]$pyProc.SessionId -ne $currentSessionId) {
            continue
        }

        $pyPid = [int]$pyProc.ProcessId
        $cmdLine = [string]$pyProc.CommandLine
        $isChildOfTarget = $stoppedFrontendPids -contains ([int]$pyProc.ParentProcessId)
        $matchesTargetConfig = Test-WorkerCommandTargetsDir -CommandLine $cmdLine -TargetDir $TargetDir

        if ($matchesTargetConfig -and $trackedPidSet.Add($pyPid)) {
            $entry = [pscustomobject]@{
                Pid          = $pyPid
                Name         = [string]$pyProc.Name
                CreationDate = $pyProc.CreationDate
                Role         = if ($isChildOfTarget) { 'child-worker' } else { 'stray-worker' }
            }
            $trackedTargets += $entry
            if (-not $isChildOfTarget) {
                $strayWorkerTargets += $entry
            }
        }
    }

    foreach ($entry in $trackedTargets) {
        if ($entry.Role -eq 'frontend') {
            Write-Host ('Stopping running VoiceInput instance (PID={0}) before build...' -f $entry.Pid)
            Stop-VerifiedProcess -ProcessId $entry.Pid -ExpectedName $entry.Name -ExpectedCreationDate $entry.CreationDate
        }
    }
    foreach ($entry in $strayWorkerTargets) {
        Write-Host ('Stopping stray worker process (PID={0}) targeting {1}...' -f $entry.Pid, $TargetDir)
        Stop-VerifiedProcess -ProcessId $entry.Pid -ExpectedName $entry.Name -ExpectedCreationDate $entry.CreationDate
    }

    if ($trackedTargets.Count -gt 0) {
        $deadline = [DateTime]::UtcNow.AddSeconds(10)
        $fallbackStopAttempted = $false

        while ([DateTime]::UtcNow -lt $deadline) {
            $stillAlive = @($trackedTargets | Where-Object {
                $null -ne (Get-Process -Id $_.Pid -ErrorAction SilentlyContinue)
            })
            if ($stillAlive.Count -eq 0) {
                break
            }

            if (-not $fallbackStopAttempted -and [DateTime]::UtcNow -gt $deadline.AddSeconds(-7)) {
                $fallbackStopAttempted = $true
                foreach ($alive in $stillAlive) {
                    Stop-VerifiedProcess -ProcessId $alive.Pid -ExpectedName $alive.Name -ExpectedCreationDate $alive.CreationDate
                }
            }

            Start-Sleep -Milliseconds 100
        }

        $remaining = @($trackedTargets | Where-Object {
            $null -ne (Get-Process -Id $_.Pid -ErrorAction SilentlyContinue)
        })
        if ($remaining.Count -gt 0) {
            $remainingList = ($remaining | ForEach-Object { $_.Pid }) -join ', '
            throw ('Timed out waiting for VoiceInput/worker process(es) to exit: PID {0}' -f $remainingList)
        }
    }

    # Always verify target files are unlocked before mutating, even if no process was matched.
    Wait-TargetFilesUnlocked -TargetDir $TargetDir
    return @($stoppedFrontendPids)
}

function Copy-WorkerSource {
    param(
        [Parameter(Mandatory)][string]$SourceDir,
        [Parameter(Mandatory)][string]$DestinationDir
    )

    $null = New-Item -ItemType Directory -Path $DestinationDir -Force
    $items = @(Get-ChildItem -LiteralPath $SourceDir -Recurse -Force)

    foreach ($item in $items) {
        $relativePath = [System.IO.Path]::GetRelativePath($SourceDir, $item.FullName)
        $segments = @($relativePath -split '[\\/]')

        if ($segments -contains '__pycache__') {
            continue
        }

        if (-not $item.PSIsContainer) {
            if ($item.Extension -iin @('.pyc', '.pyo')) {
                continue
            }

            $destFile = Join-Path $DestinationDir $relativePath
            $destParent = Split-Path -Parent $destFile
            if (-not (Test-Path -LiteralPath $destParent -PathType Container)) {
                $null = New-Item -ItemType Directory -Path $destParent -Force
            }
            Copy-Item -LiteralPath $item.FullName -Destination $destFile -Force
        }
    }
}

function Get-SavedInputDeviceId {
    param([Parameter(Mandatory)][string]$ConfigPath)

    $raw = [System.IO.File]::ReadAllText($ConfigPath, [System.Text.Encoding]::UTF8)
    $root = [System.Text.Json.Nodes.JsonNode]::Parse($raw)
    if ($null -eq $root -or $root -isnot [System.Text.Json.Nodes.JsonObject]) {
        throw "Existing config.json does not contain a root JSON object: $ConfigPath (fix it or rerun with -Clean)"
    }

    if (-not $root.ContainsKey('audio') -or $null -eq $root['audio']) {
        return $null
    }

    $audioNode = $root['audio']
    if ($audioNode -isnot [System.Text.Json.Nodes.JsonObject]) {
        throw "Existing config.json audio section must be a JSON object: $ConfigPath (fix it or rerun with -Clean)"
    }

    if (-not $audioNode.ContainsKey('input_device_id') -or $null -eq $audioNode['input_device_id']) {
        return $null
    }

    $deviceNode = $audioNode['input_device_id']
    $value = ''
    if ($deviceNode -isnot [System.Text.Json.Nodes.JsonValue] -or -not $deviceNode.TryGetValue([ref]$value)) {
        throw "Existing config.json audio.input_device_id must be a JSON string: $ConfigPath (fix it or rerun with -Clean)"
    }

    if ([string]::IsNullOrWhiteSpace($value)) {
        return $null
    }

    $trimmed = $value.Trim()
    if ([System.IO.Path]::IsPathRooted($trimmed)) {
        throw ('Existing config.json contains a rooted path in audio.input_device_id: {0} (fix it or rerun with -Clean)' -f $value)
    }

    return $trimmed
}

function Copy-ConfigFileAtomic {
    param(
        [Parameter(Mandatory)][string]$SourcePath,
        [Parameter(Mandatory)][string]$DestinationPath,
        [string]$InputDeviceId
    )

    $tempPath = '{0}.voice-input-tmp.{1}' -f $DestinationPath, [Guid]::NewGuid().ToString('N')
    try {
        if ([string]::IsNullOrWhiteSpace($InputDeviceId)) {
            Copy-Item -LiteralPath $SourcePath -Destination $tempPath -Force
        } else {
            $raw = [System.IO.File]::ReadAllText($SourcePath, [System.Text.Encoding]::UTF8)
            $root = [System.Text.Json.Nodes.JsonNode]::Parse($raw)
            if ($null -eq $root -or $root -isnot [System.Text.Json.Nodes.JsonObject]) {
                throw "Invalid JSON object in $SourcePath"
            }

            $audioNode = $root['audio']
            if ($null -eq $audioNode -or $audioNode -isnot [System.Text.Json.Nodes.JsonObject]) {
                $audioNode = [System.Text.Json.Nodes.JsonObject]::new()
                $root['audio'] = $audioNode
            }
            $audioNode['input_device_id'] = [System.Text.Json.Nodes.JsonValue]::Create($InputDeviceId)

            $jsonOptions = [System.Text.Json.JsonSerializerOptions]::new()
            $jsonOptions.WriteIndented = $true
            $jsonOptions.Encoder = [System.Text.Encodings.Web.JavaScriptEncoder]::UnsafeRelaxedJsonEscaping
            $updatedJson = $root.ToJsonString($jsonOptions) + [Environment]::NewLine

            $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
            [System.IO.File]::WriteAllText($tempPath, $updatedJson, $utf8NoBom)
        }

        Move-Item -LiteralPath $tempPath -Destination $DestinationPath -Force
    } catch {
        if (Test-Path -LiteralPath $tempPath -PathType Leaf) {
            Remove-Item -LiteralPath $tempPath -Force -ErrorAction SilentlyContinue
        }
        throw
    }
}

$repoRoot = Resolve-FullPath (Split-Path -Parent $PSScriptRoot)
$csprojPath = Join-Path $repoRoot 'src\VoiceInput\VoiceInput.csproj'

if (-not (Test-Path -LiteralPath $csprojPath -PathType Leaf)) {
    throw "Unable to locate VoiceInput.csproj at $csprojPath"
}

$null = Get-Command dotnet -ErrorAction Stop

$resolvedOutputDir = if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    Join-Path $repoRoot 'dist\voice-input'
} else {
    Resolve-FullPath $OutputDir
}

Assert-SafeOutputDirectory -TargetDir $resolvedOutputDir -RepoRoot $repoRoot

$targetLock = Enter-TargetDirectoryLock -TargetDir $resolvedOutputDir
try {
    $null = Stop-RunningTargetInstances -TargetDir $resolvedOutputDir

    Write-Host "Building voice-input Option B bundle ($Configuration) -> $resolvedOutputDir"

    $keptRuntimeDirs = @()
    $preservedInputDeviceId = $null
    if ($Clean -or -not (Test-Path -LiteralPath $resolvedOutputDir)) {
        if (Test-Path -LiteralPath $resolvedOutputDir) {
            Remove-Item -LiteralPath $resolvedOutputDir -Recurse -Force
        }
        $null = New-Item -ItemType Directory -Path $resolvedOutputDir -Force
    } else {
        if (-not $PreserveConfig) {
            $existingConfigPath = Join-Path $resolvedOutputDir 'config.json'
            if (Test-Path -LiteralPath $existingConfigPath -PathType Leaf) {
                Assert-NoReparsePoint -TargetPath $existingConfigPath
                $preservedInputDeviceId = Get-SavedInputDeviceId -ConfigPath $existingConfigPath
            }
        }

        $existingEntries = @(Get-ChildItem -LiteralPath $resolvedOutputDir -Force)
        foreach ($entry in $existingEntries) {
            if ($entry.PSIsContainer -and $preservedRuntimeDirNames -contains $entry.Name.ToLowerInvariant()) {
                Assert-NoReparsePoint -TargetPath $entry.FullName
                $keptRuntimeDirs += $entry.Name
                continue
            }

            if (-not $entry.PSIsContainer -and $entry.Name -ieq 'config.json') {
                # Keep existing config.json intact on disk until publish and staging succeed so
                # a failed build never loses the locally saved audio.input_device_id.
                Assert-NoReparsePoint -TargetPath $entry.FullName
                continue
            }

            if ($PreserveConfig -and $entry.PSIsContainer -and $entry.Name -ieq 'config') {
                Assert-NoReparsePoint -TargetPath $entry.FullName
                continue
            }

            Remove-Item -LiteralPath $entry.FullName -Recurse -Force
        }
    }

    # 1. Publish single-file compressed self-contained .NET 10 win-x64 WinExe (no bundled Python runtime or PyInstaller).
    $publishArgs = @(
        'publish',
        $csprojPath,
        '-c', $Configuration,
        '-r', 'win-x64',
        '--self-contained', 'true',
        '-p:PublishSingleFile=true',
        '-p:EnableCompressionInSingleFile=true',
        '-o', $resolvedOutputDir,
        '--nologo'
    )
    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE"
    }

    $publishedExe = Join-Path $resolvedOutputDir 'VoiceInput.exe'
    if (-not (Test-Path -LiteralPath $publishedExe -PathType Leaf)) {
        throw "Expected published executable was not found: $publishedExe"
    }

    $publishedExeSize = (Get-Item -LiteralPath $publishedExe).Length
    if ($publishedExeSize -le 10MB) {
        $publishedExeMb = [Math]::Round($publishedExeSize / 1MB, 2)
        throw ('Expected self-contained single-file VoiceInput.exe (> 10 MB), but found {0} MB at {1}' -f $publishedExeMb, $publishedExe)
    }

    $unexpectedLooseRuntimeFiles = @(Get-ChildItem -LiteralPath $resolvedOutputDir -File -Force | Where-Object {
        $_.Extension -ieq '.dll' -or
        $_.Name -ilike '*.deps.json' -or
        $_.Name -ilike '*.runtimeconfig.json'
    })
    if ($unexpectedLooseRuntimeFiles.Count -gt 0) {
        $looseNames = ($unexpectedLooseRuntimeFiles | ForEach-Object { $_.Name }) -join ', '
        throw "Expected single-file publish without loose .NET runtime files in $resolvedOutputDir, but found: $looseNames"
    }

    # 2. Stage slim Python worker source without __pycache__ or bytecode files.
    $workerSource = Join-Path $repoRoot 'worker'
    $workerDest = Join-Path $resolvedOutputDir 'worker'
    Copy-WorkerSource -SourceDir $workerSource -DestinationDir $workerDest

    # 3. Stage Option B uv lockfiles, notices, default configuration, wordlists, and deploy.ps1.
    $rootFiles = @(
        'pyproject.toml',
        'uv.lock',
        '.python-version',
        'LICENSE',
        'THIRD_PARTY_NOTICES.md',
        'config.json'
    )
    foreach ($fileName in $rootFiles) {
        $srcPath = Join-Path $repoRoot $fileName
        if (-not (Test-Path -LiteralPath $srcPath -PathType Leaf)) {
            throw "Required release file is missing: $srcPath"
        }
        $destPath = Join-Path $resolvedOutputDir $fileName
        if ($fileName -ieq 'config.json') {
            if ($PreserveConfig -and (Test-Path -LiteralPath $destPath -PathType Leaf)) {
                Write-Host "Preserving existing $destPath"
                continue
            }

            Copy-ConfigFileAtomic -SourcePath $srcPath -DestinationPath $destPath -InputDeviceId $preservedInputDeviceId
            if (-not [string]::IsNullOrWhiteSpace($preservedInputDeviceId)) {
                Write-Host "Preserved existing audio.input_device_id in $destPath"
            }
            continue
        }
        Copy-Item -LiteralPath $srcPath -Destination $destPath -Force
    }

    $configDestDir = Join-Path $resolvedOutputDir 'config'
    $null = New-Item -ItemType Directory -Path $configDestDir -Force
    $configFiles = @(
        'config\hot.txt',
        'config\hot-rule.txt'
    )
    foreach ($relConfig in $configFiles) {
        $srcPath = Join-Path $repoRoot $relConfig
        if (-not (Test-Path -LiteralPath $srcPath -PathType Leaf)) {
            throw "Required wordlist file is missing: $srcPath"
        }
        $leaf = Split-Path -Leaf $relConfig
        $destPath = Join-Path $configDestDir $leaf
        if ($PreserveConfig -and (Test-Path -LiteralPath $destPath -PathType Leaf)) {
            Assert-NoReparsePoint -TargetPath $destPath
            Write-Host "Preserving existing $destPath"
            continue
        }
        Copy-Item -LiteralPath $srcPath -Destination $destPath -Force
    }

    $deployScriptSrc = Join-Path $repoRoot 'scripts\deploy.ps1'
    if (-not (Test-Path -LiteralPath $deployScriptSrc -PathType Leaf)) {
        throw "Required deployment script is missing: $deployScriptSrc"
    }
    Copy-Item -LiteralPath $deployScriptSrc -Destination (Join-Path $resolvedOutputDir 'deploy.ps1') -Force

    # 4. Sanity-verify Option B packaging invariants on staged app files (excluding preserved runtime dirs).
    $stagedEntries = @(Get-ChildItem -LiteralPath $resolvedOutputDir -Force | Where-Object {
        -not ($_.PSIsContainer -and $preservedRuntimeDirNames -contains $_.Name.ToLowerInvariant())
    })

    $stagedAllItems = @()
    foreach ($entry in $stagedEntries) {
        $stagedAllItems += $entry
        if ($entry.PSIsContainer) {
            $stagedAllItems += @(Get-ChildItem -LiteralPath $entry.FullName -Recurse -Force)
        }
    }

    $allowedStagedTopDirs = @('worker', 'config', 'en-us')
    $unexpectedTopDirs = @($stagedEntries | Where-Object {
        $_.PSIsContainer -and $allowedStagedTopDirs -notcontains $_.Name.ToLowerInvariant()
    })
    if ($unexpectedTopDirs.Count -gt 0) {
        $dirNames = ($unexpectedTopDirs | ForEach-Object { $_.Name }) -join ', '
        throw "Staged bundle contains unexpected top-level directories (expected only en-US satellite resources if any): $dirNames"
    }

    $forbiddenArtifacts = @($stagedAllItems | Where-Object {
        ($_.PSIsContainer -and $_.Name -ieq '__pycache__') -or
        (-not $_.PSIsContainer -and (
            $_.Extension -iin @('.pyc', '.pyo', '.onnx', '.gguf') -or
            $_.Name -ilike 'python3*.dll'
        ))
    })
    if ($forbiddenArtifacts.Count -gt 0) {
        $names = ($forbiddenArtifacts | ForEach-Object { $_.FullName }) -join ', '
        throw "Staged bundle contains forbidden artifacts: $names"
    }

    $stagedFiles = @($stagedAllItems | Where-Object { -not $_.PSIsContainer })
    $totalBytes = ($stagedFiles | Measure-Object -Property Length -Sum).Sum
    $totalMb = [Math]::Round($totalBytes / 1MB, 2)
    $stagedDeployPath = Join-Path $resolvedOutputDir 'deploy.ps1'

    Write-Host ('Staged {0} app files ({1} MB) into {2}' -f $stagedFiles.Count, $totalMb, $resolvedOutputDir)
    if ($keptRuntimeDirs.Count -gt 0) {
        $keptList = $keptRuntimeDirs -join ', '
        Write-Host "Preserved existing runtime directories: $keptList"
    }
    Write-Host "Next step: pwsh -File $stagedDeployPath"
} finally {
    Exit-TargetDirectoryLock -Mutex $targetLock
}
