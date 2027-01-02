#Requires -Version 7.2
<#
.SYNOPSIS
    Deploys a self-contained voice-input Option B bundle on the local Windows machine.

.DESCRIPTION
    Syncs the 5 locked runtime Python dependencies via uv (--frozen --no-dev), eagerly
    validates that .venv\pyvenv.cfg resolves to an underlying CPython interpreter (preferring
    pythonw.exe and never a .venv\Scripts launcher shim) plus .venv\Lib\site-packages, copies
    the verified 7 minimal llama.cpp DLLs and the 3 Qwen3-ASR-1.7B model files into the deploy
    directory (skipping unchanged files unless -ForceCopyModels is specified), keeps config.json
    free of absolute paths (for default self-contained mode), and optionally creates a user
    Startup shortcut or starts/restarts VoiceInput.exe with startup verification.

.PARAMETER DeployDir
    Target staged bundle directory. When omitted, defaults to the script directory if running
    from a staged bundle, or <repo>\dist\voice-input when running from scripts\deploy.ps1.

.PARAMETER LlamaSourceDir
    Read-only directory containing llama.cpp DLLs.
    Defaults to C:\apps\CapsWriter-Offline\core\server\engines\llama\bin.

.PARAMETER ModelSourceDir
    Read-only directory containing the 3 Qwen3-ASR-1.7B model files to copy into the bundle.
    Defaults to C:\apps\CapsWriter-Offline\models\Qwen3-ASR\Qwen3-ASR-1.7B.

.PARAMETER ModelDir
    Optional explicit override for model.dir in the deployed config.json. Unless -ModelSourceDir
    or -ForceCopyModels is also specified, weights in -ModelDir are validated in place.

.PARAMETER ForceCopyModels
    Re-copies the 3 Qwen3-ASR-1.7B model files even when destination files already exist with
    matching size and timestamp.

.PARAMETER CreateStartupShortcut
    When specified, creates or updates voice-input.lnk in the current user's Startup folder
    without touching existing capswriter_*.lnk shortcuts. Disable or remove legacy
    capswriter_client.lnk / capswriter_server.lnk shortcuts before using this switch to
    prevent both tools from autostarting and colliding on VK_CAPITAL at login.

.PARAMETER Start
    Launches <DeployDir>\VoiceInput.exe cleanly detached after deployment and verifies startup.

.PARAMETER Restart
    Restarts <DeployDir>\VoiceInput.exe cleanly detached after deployment if a running instance
    in <DeployDir> was stopped by this script.

.PARAMETER ValidateOnly
    Runs read-only preflight validation (sources, config portability, path overlaps) and exits
    without stopping running instances or mutating any files.

.PARAMETER IgnoreExistingTargets
    Used with -ValidateOnly (for example before a -Clean rebuild) to require valid source files
    instead of falling back to existing copies in DeployDir.

.PARAMETER ConfigSourcePath
    Optional config.json path to validate during -ValidateOnly preflight before staging runs.
#>
[CmdletBinding()]
param(
    [string]$DeployDir,

    [string]$LlamaSourceDir = 'C:\apps\CapsWriter-Offline\core\server\engines\llama\bin',

    [string]$ModelSourceDir = 'C:\apps\CapsWriter-Offline\models\Qwen3-ASR\Qwen3-ASR-1.7B',

    [string]$ModelDir,

    [switch]$ForceCopyModels,

    [switch]$CreateStartupShortcut,

    [switch]$Start,

    [switch]$Restart,

    [switch]$ValidateOnly,

    [switch]$IgnoreExistingTargets,

    [string]$ConfigSourcePath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($IgnoreExistingTargets -and -not $ValidateOnly) {
    throw '-IgnoreExistingTargets can only be used with -ValidateOnly.'
}
if (-not [string]::IsNullOrWhiteSpace($ConfigSourcePath) -and -not $ValidateOnly) {
    throw '-ConfigSourcePath can only be used with -ValidateOnly.'
}

$requiredLlamaDlls = @(
    'llama.dll',
    'ggml.dll',
    'ggml-base.dll',
    'libomp.dll',
    'ggml-vulkan.dll',
    'ggml-cpu-zen4.dll',
    'ggml-cpu-x64.dll'
)

$defaultRelativeModelDir = 'models/Qwen3-ASR-1.7B'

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

function Resolve-DefaultDeployDir {
    param([Parameter(Mandatory)][string]$ScriptRoot)

    $isStagedBundle =
        (Test-Path -LiteralPath (Join-Path $ScriptRoot 'VoiceInput.exe') -PathType Leaf) -and
        (Test-Path -LiteralPath (Join-Path $ScriptRoot 'pyproject.toml') -PathType Leaf) -and
        (Test-Path -LiteralPath (Join-Path $ScriptRoot 'config.json') -PathType Leaf)

    if ($isStagedBundle) {
        return Resolve-FullPath $ScriptRoot
    }

    $repoRoot = Split-Path -Parent $ScriptRoot
    return Resolve-FullPath (Join-Path $repoRoot 'dist\voice-input')
}

function Resolve-ConfigPath {
    param(
        [Parameter(Mandatory)][string]$RawPath,
        [Parameter(Mandatory)][string]$BaseDir
    )

    if ([System.IO.Path]::IsPathRooted($RawPath)) {
        return [System.IO.Path]::GetFullPath($RawPath)
    }

    return [System.IO.Path]::GetFullPath((Join-Path $BaseDir $RawPath))
}

function Test-AllNonEmptyFilesExist {
    param(
        [Parameter(Mandatory)][string]$Directory,
        [Parameter(Mandatory)][string[]]$FileNames
    )

    if (-not (Test-Path -LiteralPath $Directory -PathType Container)) {
        return $false
    }

    foreach ($name in $FileNames) {
        $full = Join-Path $Directory $name
        if (-not (Test-Path -LiteralPath $full -PathType Leaf)) {
            return $false
        }
        if ((Get-Item -LiteralPath $full).Length -le 0) {
            return $false
        }
    }

    return $true
}

function Get-MissingOrEmptyFiles {
    param(
        [Parameter(Mandatory)][string]$Directory,
        [Parameter(Mandatory)][string[]]$FileNames
    )

    $missing = @()
    foreach ($name in $FileNames) {
        $full = Join-Path $Directory $name
        if (-not (Test-Path -LiteralPath $full -PathType Leaf) -or (Get-Item -LiteralPath $full).Length -le 0) {
            $missing += $name
        }
    }
    return @($missing)
}

function Get-PyvenvHome {
    param([Parameter(Mandatory)][string]$PyvenvCfgPath)

    $lines = @(Get-Content -LiteralPath $PyvenvCfgPath -Encoding utf8)
    foreach ($rawLine in $lines) {
        $line = $rawLine.Trim()
        if ([string]::IsNullOrEmpty($line) -or $line.StartsWith('#')) {
            continue
        }

        $eqIndex = $line.IndexOf('=')
        if ($eqIndex -le 0) {
            continue
        }

        $key = $line.Substring(0, $eqIndex).Trim()
        if (-not $key.Equals('home', [System.StringComparison]::OrdinalIgnoreCase)) {
            continue
        }

        $value = $line.Substring($eqIndex + 1).Trim().Trim('"')
        if (-not [string]::IsNullOrWhiteSpace($value)) {
            return [System.IO.Path]::GetFullPath($value)
        }
    }

    throw "pyvenv.cfg does not contain a valid home entry: $PyvenvCfgPath"
}

function Resolve-UnderlyingCPython {
    param([Parameter(Mandatory)][string]$VenvRoot)

    $pyvenvCfgPath = Join-Path $VenvRoot 'pyvenv.cfg'
    if (-not (Test-Path -LiteralPath $pyvenvCfgPath -PathType Leaf)) {
        throw "Missing virtual environment metadata: $pyvenvCfgPath"
    }

    $homeDir = Get-PyvenvHome -PyvenvCfgPath $pyvenvCfgPath
    $pythonwExe = Join-Path $homeDir 'pythonw.exe'
    $pythonExe = Join-Path $homeDir 'python.exe'

    $resolved = if (Test-Path -LiteralPath $pythonwExe -PathType Leaf) {
        [System.IO.Path]::GetFullPath($pythonwExe)
    } elseif (Test-Path -LiteralPath $pythonExe -PathType Leaf) {
        [System.IO.Path]::GetFullPath($pythonExe)
    } else {
        throw "Neither pythonw.exe nor python.exe was found in CPython home directory: $homeDir"
    }

    if ($resolved -imatch '[\\/]\.venv[\\/]Scripts[\\/]') {
        throw "Resolved Python executable points to a venv launcher shim instead of CPython: $resolved"
    }

    return $resolved
}

function Assert-NoAbsolutePathsInConfigNode {
    param(
        [Parameter(Mandatory)][System.Text.Json.Nodes.JsonNode]$Node,
        [string]$JsonPath = '',
        [switch]$AllowAbsoluteModelDir
    )

    if ($Node -is [System.Text.Json.Nodes.JsonObject]) {
        foreach ($prop in $Node.GetEnumerator()) {
            if ($null -eq $prop.Value) {
                continue
            }
            $childPath = if ([string]::IsNullOrEmpty($JsonPath)) { $prop.Key } else { '{0}.{1}' -f $JsonPath, $prop.Key }
            Assert-NoAbsolutePathsInConfigNode -Node $prop.Value -JsonPath $childPath -AllowAbsoluteModelDir:$AllowAbsoluteModelDir
        }
        return
    }

    if ($Node -is [System.Text.Json.Nodes.JsonArray]) {
        for ($i = 0; $i -lt $Node.Count; $i++) {
            $elem = $Node[$i]
            if ($null -eq $elem) {
                continue
            }
            $childPath = '{0}[{1}]' -f $JsonPath, $i
            Assert-NoAbsolutePathsInConfigNode -Node $elem -JsonPath $childPath -AllowAbsoluteModelDir:$AllowAbsoluteModelDir
        }
        return
    }

    if ($Node -is [System.Text.Json.Nodes.JsonValue]) {
        $strVal = ''
        if ($Node.TryGetValue([ref]$strVal) -and -not [string]::IsNullOrWhiteSpace($strVal)) {
            if ($JsonPath -ieq 'model.context') {
                return
            }
            if ($AllowAbsoluteModelDir -and $JsonPath -ieq 'model.dir') {
                return
            }
            if ([System.IO.Path]::IsPathRooted($strVal.Trim())) {
                throw ('Deployed config.json contains a rooted/absolute path at ''{0}'': {1}' -f $JsonPath, $strVal)
            }
        }
    }
}

function Assert-AudioSectionValid {
    param(
        [Parameter(Mandatory)][System.Text.Json.Nodes.JsonObject]$ConfigNode,
        [Parameter(Mandatory)][string]$ConfigPath
    )

    if (-not $ConfigNode.ContainsKey('audio') -or $null -eq $ConfigNode['audio']) {
        return
    }

    $audioNode = $ConfigNode['audio']
    if ($audioNode -isnot [System.Text.Json.Nodes.JsonObject]) {
        throw "config.json audio section must be a JSON object: $ConfigPath"
    }

    if (-not $audioNode.ContainsKey('input_device_id') -or $null -eq $audioNode['input_device_id']) {
        return
    }

    $deviceNode = $audioNode['input_device_id']
    $strVal = ''
    if ($deviceNode -isnot [System.Text.Json.Nodes.JsonValue] -or -not $deviceNode.TryGetValue([ref]$strVal)) {
        throw "config.json audio.input_device_id must be a JSON string: $ConfigPath"
    }

    $trimmed = $strVal.Trim()
    if (-not [string]::IsNullOrWhiteSpace($trimmed) -and [System.IO.Path]::IsPathRooted($trimmed)) {
        throw ('Deployed config.json contains a rooted/absolute path at ''audio.input_device_id'': {0}' -f $strVal)
    }
}

function Read-NormalizedDeployConfig {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$ConfiguredModelDirValue,
        [switch]$AllowAbsoluteModelDir
    )

    $raw = [System.IO.File]::ReadAllText($Path, [System.Text.Encoding]::UTF8)
    $node = [System.Text.Json.Nodes.JsonNode]::Parse($raw)
    if ($null -eq $node -or $node -isnot [System.Text.Json.Nodes.JsonObject]) {
        throw "Invalid JSON object in $Path"
    }

    $modelNode = $node['model']
    if ($null -eq $modelNode -or $modelNode -isnot [System.Text.Json.Nodes.JsonObject]) {
        throw "config.json is missing required model section: $Path"
    }

    Assert-AudioSectionValid -ConfigNode $node -ConfigPath $Path

    $encoderFrontend = if ($null -ne $modelNode['encoder_frontend']) { [string]$modelNode['encoder_frontend'] } else { 'qwen3_asr_encoder_frontend.onnx' }
    $encoderBackend = if ($null -ne $modelNode['encoder_backend']) { [string]$modelNode['encoder_backend'] } else { 'qwen3_asr_encoder_backend.onnx' }
    $llmGguf = if ($null -ne $modelNode['llm_gguf']) { [string]$modelNode['llm_gguf'] } else { 'qwen3_asr_llm.gguf' }
    $modelFiles = @($encoderFrontend, $encoderBackend, $llmGguf)
    Assert-SafeModelFileNames -FileNames $modelFiles

    $modelNode['dir'] = [System.Text.Json.Nodes.JsonValue]::Create($ConfiguredModelDirValue)
    $runtimeNode = $node['runtime']
    if ($null -eq $runtimeNode -or $runtimeNode -isnot [System.Text.Json.Nodes.JsonObject]) {
        $runtimeNode = [System.Text.Json.Nodes.JsonObject]::new()
        $node['runtime'] = $runtimeNode
    }
    $runtimeNode['llama_bin_dir'] = [System.Text.Json.Nodes.JsonValue]::Create('llama')
    $runtimeNode['python_executable'] = [System.Text.Json.Nodes.JsonValue]::Create('')
    $runtimeNode['python_site_packages'] = [System.Text.Json.Nodes.JsonValue]::Create('')
    Assert-NoAbsolutePathsInConfigNode -Node $node -AllowAbsoluteModelDir:$AllowAbsoluteModelDir

    return [pscustomobject]@{
        ConfigNode         = $node
        RequiredModelFiles = $modelFiles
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

function Assert-SafeModelFileNames {
    param([Parameter(Mandatory)][string[]]$FileNames)

    $seen = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($name in $FileNames) {
        if ([string]::IsNullOrWhiteSpace($name)) {
            throw 'Model filename in config.json must not be empty.'
        }
        if ($name -ne $name.Trim()) {
            throw "Model filename in config.json must not have leading or trailing whitespace: '$name'"
        }
        if ([System.IO.Path]::IsPathRooted($name) -or $name.IndexOfAny([char[]]@('\', '/')) -ge 0 -or $name -eq '.' -or $name -eq '..') {
            throw "Model filename in config.json must be a plain leaf filename without directory segments: '$name'"
        }
        if (-not $seen.Add($name)) {
            throw "Model filenames in config.json must be distinct; duplicate entry: '$name'"
        }
    }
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

function Get-SameSessionVoiceInputInstances {
    $currentSessionId = [System.Diagnostics.Process]::GetCurrentProcess().SessionId
    $candidates = @(Get-CimInstance -ClassName Win32_Process -Filter "Name = 'VoiceInput.exe'")
    $result = @()
    foreach ($proc in $candidates) {
        if ([int]$proc.SessionId -ne $currentSessionId) {
            continue
        }
        $exePath = [string]$proc.ExecutablePath
        if ([string]::IsNullOrWhiteSpace($exePath)) {
            if ($null -ne (Get-Process -Id ([int]$proc.ProcessId) -ErrorAction SilentlyContinue)) {
                throw ('Unable to inspect running VoiceInput.exe (PID={0}) in this session (possibly elevated). Exit it manually before deploying.' -f $proc.ProcessId)
            }
            continue
        }
        $result += [pscustomobject]@{
            Pid          = [int]$proc.ProcessId
            Name         = [string]$proc.Name
            CreationDate = $proc.CreationDate
            FullExePath  = [System.IO.Path]::GetFullPath($exePath)
        }
    }
    return @($result)
}

function Stop-VoiceInputInstances {
    param([Parameter(Mandatory)][string]$TargetDir)

    if (-not (Test-Path -LiteralPath $TargetDir -PathType Container)) {
        return @()
    }

    $currentSessionId = [System.Diagnostics.Process]::GetCurrentProcess().SessionId
    $expectedExePath = [System.IO.Path]::GetFullPath((Join-Path $TargetDir 'VoiceInput.exe'))

    $sameSessionFrontends = @(Get-SameSessionVoiceInputInstances)
    $matchingFrontends = @($sameSessionFrontends | Where-Object { $_.FullExePath -ieq $expectedExePath })

    $trackedTargets = @()
    $stoppedFrontendPids = @()
    $trackedPidSet = [System.Collections.Generic.HashSet[int]]::new()

    foreach ($proc in $matchingFrontends) {
        if ($trackedPidSet.Add($proc.Pid)) {
            $stoppedFrontendPids += $proc.Pid
            $trackedTargets += [pscustomobject]@{
                Pid          = $proc.Pid
                Name         = $proc.Name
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
            Write-Host ('Stopping running VoiceInput instance (PID={0})...' -f $entry.Pid)
            Stop-VerifiedProcess -ProcessId $entry.Pid -ExpectedName $entry.Name -ExpectedCreationDate $entry.CreationDate
        }
    }
    foreach ($entry in $strayWorkerTargets) {
        Write-Host ('Stopping stray worker process (PID={0})...' -f $entry.Pid)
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

function Copy-FileIfChanged {
    param(
        [Parameter(Mandatory)][string]$SourcePath,
        [Parameter(Mandatory)][string]$DestinationPath,
        [switch]$Force
    )

    $srcItem = Get-Item -LiteralPath $SourcePath
    if (-not $Force -and (Test-Path -LiteralPath $DestinationPath -PathType Leaf)) {
        $dstItem = Get-Item -LiteralPath $DestinationPath
        if ($dstItem.Length -eq $srcItem.Length -and $dstItem.LastWriteTimeUtc -eq $srcItem.LastWriteTimeUtc) {
            return $false
        }
    }

    $tempPath = '{0}.voice-input-tmp.{1}' -f $DestinationPath, [Guid]::NewGuid().ToString('N')
    try {
        Copy-Item -LiteralPath $SourcePath -Destination $tempPath -Force
        [System.IO.File]::SetLastWriteTimeUtc($tempPath, $srcItem.LastWriteTimeUtc)
        Move-Item -LiteralPath $tempPath -Destination $DestinationPath -Force
    } catch {
        if (Test-Path -LiteralPath $tempPath -PathType Leaf) {
            Remove-Item -LiteralPath $tempPath -Force -ErrorAction SilentlyContinue
        }
        throw
    }

    $copiedItem = Get-Item -LiteralPath $DestinationPath
    if ($copiedItem.Length -ne $srcItem.Length) {
        throw ('Copied file size mismatch for {0}: expected {1} bytes, got {2} bytes' -f $DestinationPath, $srcItem.Length, $copiedItem.Length)
    }

    return $true
}

function Read-SharedLogTail {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][ref]$Offset
    )

    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        return ''
    }

    $stream = $null
    $reader = $null
    try {
        $stream = [System.IO.FileStream]::new(
            $Path,
            [System.IO.FileMode]::Open,
            [System.IO.FileAccess]::Read,
            [System.IO.FileShare]::ReadWrite)

        if ($stream.Length -lt $Offset.Value) {
            $Offset.Value = 0
        }

        $null = $stream.Seek($Offset.Value, [System.IO.SeekOrigin]::Begin)
        $reader = [System.IO.StreamReader]::new($stream, [System.Text.Encoding]::UTF8, $true)
        $text = $reader.ReadToEnd()
        $Offset.Value = $stream.Position
        return $text
    } finally {
        if ($null -ne $reader) {
            $reader.Dispose()
        } elseif ($null -ne $stream) {
            $stream.Dispose()
        }
    }
}

function Start-VoiceInputAndVerify {
    param(
        [Parameter(Mandatory)][string]$DeployRoot,
        [Parameter(Mandatory)][System.Text.Json.Nodes.JsonObject]$ConfigNode
    )

    $launchExe = [System.IO.Path]::GetFullPath((Join-Path $DeployRoot 'VoiceInput.exe'))

    # Stop only instances belonging to DeployRoot; fail clearly if another install holds the single-instance mutex.
    $null = Stop-VoiceInputInstances -TargetDir $DeployRoot
    $conflicting = @(Get-SameSessionVoiceInputInstances | Where-Object { $_.FullExePath -ine $launchExe })
    if ($conflicting.Count -gt 0) {
        $details = ($conflicting | ForEach-Object { 'PID={0} ({1})' -f $_.Pid, $_.FullExePath }) -join '; '
        throw ('Cannot start {0} because another VoiceInput instance is running in this session: {1}. Exit it first.' -f $launchExe, $details)
    }

    $loggingNode = $ConfigNode['logging']
    $rawLogDir = if ($null -ne $loggingNode -and $null -ne $loggingNode['dir'] -and -not [string]::IsNullOrWhiteSpace([string]$loggingNode['dir'])) {
        [string]$loggingNode['dir']
    } else {
        'logs'
    }
    $logLevel = if ($null -ne $loggingNode -and $null -ne $loggingNode['level'] -and -not [string]::IsNullOrWhiteSpace([string]$loggingNode['level'])) {
        ([string]$loggingNode['level']).Trim().ToUpperInvariant()
    } else {
        'INFO'
    }

    $resolvedLogDir = Resolve-ConfigPath -RawPath $rawLogDir -BaseDir $DeployRoot
    $frontendLogPath = Join-Path $resolvedLogDir 'frontend.log'
    $logOffset = if (Test-Path -LiteralPath $frontendLogPath -PathType Leaf) {
        (Get-Item -LiteralPath $frontendLogPath).Length
    } else {
        [long]0
    }

    Write-Host "Starting $launchExe (detached)..."
    $proc = Start-Process -FilePath $launchExe -WorkingDirectory $DeployRoot -PassThru
    $frontendPid = [int]$proc.Id

    $expectInfoLogs = $logLevel -iin @('INFO', 'DEBUG')
    $timeoutSeconds = if ($expectInfoLogs) { 75 } else { 20 }
    $deadline = [DateTime]::UtcNow.AddSeconds($timeoutSeconds)
    $accumulatedLog = ''
    $startMarker = 'Voice Input front-end starting (PID={0},' -f $frontendPid

    while ([DateTime]::UtcNow -lt $deadline) {
        $liveFrontend = Get-Process -Id $frontendPid -ErrorAction SilentlyContinue
        if ($null -eq $liveFrontend) {
            $accumulatedLog += Read-SharedLogTail -Path $frontendLogPath -Offset ([ref]$logOffset)
            throw ('Launched VoiceInput.exe (PID={0}) exited unexpectedly during startup. Recent frontend.log: {1}' -f $frontendPid, $accumulatedLog.Trim())
        }

        if ($expectInfoLogs) {
            $accumulatedLog += Read-SharedLogTail -Path $frontendLogPath -Offset ([ref]$logOffset)
            $markerIndex = $accumulatedLog.IndexOf($startMarker, [System.StringComparison]::Ordinal)
            if ($markerIndex -ge 0) {
                $relevantLog = $accumulatedLog.Substring($markerIndex)
                $readyMatches = [regex]::Matches(
                    $relevantLog,
                    'Worker READY \(PID=(\d+), load=[^,]+ms, warmup=[^,]+ms, hotwords=(\d+), rules=(\d+)\)')
                if ($readyMatches.Count -gt 0) {
                    $latestReady = $readyMatches[$readyMatches.Count - 1]
                    $workerPid = [int]$latestReady.Groups[1].Value
                    $liveWorker = Get-Process -Id $workerPid -ErrorAction SilentlyContinue
                    $liveFrontendAfter = Get-Process -Id $frontendPid -ErrorAction SilentlyContinue
                    if ($null -ne $liveFrontendAfter -and $null -ne $liveWorker) {
                        return [pscustomobject]@{
                            FrontendPid  = $frontendPid
                            WorkerPid    = $workerPid
                            HotwordCount = [int]$latestReady.Groups[2].Value
                            RuleCount    = [int]$latestReady.Groups[3].Value
                            ReadySummary = $latestReady.Value
                        }
                    }
                }
            }
        } else {
            $children = @(Get-CimInstance -ClassName Win32_Process -Filter ('ParentProcessId = {0}' -f $frontendPid) |
                Where-Object {
                    $_.Name -iin @('pythonw.exe', 'python.exe') -and
                    (Test-WorkerCommandTargetsDir -CommandLine ([string]$_.CommandLine) -TargetDir $DeployRoot)
                })
            if ($children.Count -gt 0) {
                $workerPid = [int]$children[0].ProcessId
                Start-Sleep -Seconds 2
                if ($null -ne (Get-Process -Id $frontendPid -ErrorAction SilentlyContinue) -and
                    $null -ne (Get-Process -Id $workerPid -ErrorAction SilentlyContinue)) {
                    return [pscustomobject]@{
                        FrontendPid  = $frontendPid
                        WorkerPid    = $workerPid
                        HotwordCount = $null
                        RuleCount    = $null
                        ReadySummary = ('Processes launched (worker PID={0}; READY log verification skipped because logging.level={1})' -f $workerPid, $logLevel)
                    }
                }
            }
        }

        Start-Sleep -Milliseconds 400
    }

    $accumulatedLog += Read-SharedLogTail -Path $frontendLogPath -Offset ([ref]$logOffset)
    throw ('Timed out waiting for VoiceInput.exe (PID={0}) to reach READY within {1}s. Inspect {2}. Recent output: {3}' -f $frontendPid, $timeoutSeconds, $frontendLogPath, $accumulatedLog.Trim())
}

function Assert-StartupShortcutWritable {
    $startupDir = [Environment]::GetFolderPath('Startup')
    if ([string]::IsNullOrWhiteSpace($startupDir) -or -not (Test-Path -LiteralPath $startupDir -PathType Container)) {
        throw "Unable to locate user Startup directory: $startupDir"
    }

    $shortcutPath = Join-Path $startupDir 'voice-input.lnk'
    if (-not (Test-Path -LiteralPath $shortcutPath)) {
        return
    }
    if (-not (Test-Path -LiteralPath $shortcutPath -PathType Leaf)) {
        throw "Refusing to overwrite non-file entry at Startup shortcut path: $shortcutPath"
    }

    $shell = $null
    $shortcut = $null
    try {
        $shell = New-Object -ComObject WScript.Shell
        $shortcut = $shell.CreateShortcut($shortcutPath)
        $existingTarget = [string]$shortcut.TargetPath
        $existingLeaf = if ([string]::IsNullOrWhiteSpace($existingTarget)) { '' } else { Split-Path -Leaf $existingTarget }

        if (-not $existingLeaf.Equals('VoiceInput.exe', [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "Refusing to overwrite unrelated existing Startup shortcut: $shortcutPath (target: $existingTarget)"
        }
    } finally {
        if ($null -ne $shortcut) {
            $null = [System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($shortcut)
        }
        if ($null -ne $shell) {
            $null = [System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell)
        }
    }
}

function New-StartupShortcut {
    param(
        [Parameter(Mandatory)][string]$TargetExe,
        [Parameter(Mandatory)][string]$WorkingDir
    )

    Assert-StartupShortcutWritable

    $startupDir = [Environment]::GetFolderPath('Startup')
    $shortcutPath = Join-Path $startupDir 'voice-input.lnk'
    $shell = $null
    $shortcut = $null
    try {
        $shell = New-Object -ComObject WScript.Shell
        $alreadyExists = Test-Path -LiteralPath $shortcutPath -PathType Leaf
        $shortcut = $shell.CreateShortcut($shortcutPath)

        if ($alreadyExists) {
            $existingTarget = [string]$shortcut.TargetPath
            $existingWorkingDir = [string]$shortcut.WorkingDirectory
            $existingArgs = [string]$shortcut.Arguments

            if ($existingTarget -ieq $TargetExe -and
                $existingWorkingDir -ieq $WorkingDir -and
                [string]::IsNullOrEmpty($existingArgs)) {
                return $shortcutPath
            }
        }

        $shortcut.TargetPath = $TargetExe
        $shortcut.Arguments = ''
        $shortcut.WorkingDirectory = $WorkingDir
        $shortcut.Description = 'Voice Input - Local offline voice dictation'
        $shortcut.Save()
    } finally {
        if ($null -ne $shortcut) {
            $null = [System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($shortcut)
        }
        if ($null -ne $shell) {
            $null = [System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell)
        }
    }

    return $shortcutPath
}

$resolvedDeployDir = if ([string]::IsNullOrWhiteSpace($DeployDir)) {
    Resolve-DefaultDeployDir -ScriptRoot $PSScriptRoot
} else {
    Resolve-FullPath $DeployDir
}

$protectedLegacyRoot = 'C:\apps\CapsWriter-Offline'
if (Test-PathsOverlap -PathA $resolvedDeployDir -PathB $protectedLegacyRoot) {
    throw "Refusing to deploy across protected production directory: $resolvedDeployDir"
}

$useExternalConfigForPreflight = $ValidateOnly -and -not [string]::IsNullOrWhiteSpace($ConfigSourcePath)
if (-not $useExternalConfigForPreflight) {
    if (-not (Test-Path -LiteralPath $resolvedDeployDir -PathType Container)) {
        throw "DeployDir does not exist: $resolvedDeployDir. Run scripts\build.ps1 first."
    }

    $requiredStagedFiles = @(
        'VoiceInput.exe',
        'pyproject.toml',
        'uv.lock',
        'config.json'
    )
    $missingStaged = @($requiredStagedFiles | Where-Object {
        -not (Test-Path -LiteralPath (Join-Path $resolvedDeployDir $_) -PathType Leaf)
    })
    if (-not (Test-Path -LiteralPath (Join-Path $resolvedDeployDir 'worker') -PathType Container)) {
        $missingStaged += 'worker'
    }
    if ($missingStaged.Count -gt 0) {
        $missingList = $missingStaged -join ', '
        throw "DeployDir $resolvedDeployDir is missing staged artifacts ($missingList). Run scripts\build.ps1 first."
    }
}

$null = Get-Command uv -ErrorAction Stop

# 1. Fail-fast read-only validation of config.json, llama.cpp source DLLs, Qwen3-ASR-1.7B model files,
#    and destination path safety before stopping running instances or mutating any files.
$configPath = Join-Path $resolvedDeployDir 'config.json'
$configReadPath = if ($useExternalConfigForPreflight) {
    Resolve-FullPath $ConfigSourcePath
} else {
    $configPath
}
if (-not (Test-Path -LiteralPath $configReadPath -PathType Leaf)) {
    throw "Configuration file not found: $configReadPath"
}

$explicitModelDir = $PSBoundParameters.ContainsKey('ModelDir') -and -not [string]::IsNullOrWhiteSpace($ModelDir)
$explicitModelSource = $PSBoundParameters.ContainsKey('ModelSourceDir') -and -not [string]::IsNullOrWhiteSpace($ModelSourceDir)
$explicitLlamaSource = $PSBoundParameters.ContainsKey('LlamaSourceDir') -and -not [string]::IsNullOrWhiteSpace($LlamaSourceDir)

$allowAbsoluteModelDir = $false
if ($explicitModelDir) {
    if ([System.IO.Path]::IsPathRooted($ModelDir)) {
        $configuredModelDirValue = [System.IO.Path]::GetFullPath($ModelDir)
        $allowAbsoluteModelDir = $true
    } else {
        $configuredModelDirValue = $ModelDir.Replace('\', '/')
    }
} else {
    $configuredModelDirValue = $defaultRelativeModelDir
}

# Validate proposed config portability and schema in memory before stopping anything or mutating disk.
$preflightConfig = Read-NormalizedDeployConfig -Path $configReadPath -ConfiguredModelDirValue $configuredModelDirValue -AllowAbsoluteModelDir:$allowAbsoluteModelDir
$configNode = $preflightConfig.ConfigNode
$requiredModelFiles = @($preflightConfig.RequiredModelFiles)

$targetModelDir = Resolve-ConfigPath -RawPath $configuredModelDirValue -BaseDir $resolvedDeployDir
$llamaDestDir = Join-Path $resolvedDeployDir 'llama'
$venvRoot = Join-Path $resolvedDeployDir '.venv'

Assert-NoReparsePointInExistingPath -TargetPath $resolvedDeployDir
Assert-NoReparsePoint -TargetPath $llamaDestDir
Assert-NoReparsePoint -TargetPath $venvRoot

if (Test-PathsOverlap -PathA $llamaDestDir -PathB $targetModelDir) {
    throw "Llama destination directory must not overlap model directory: $llamaDestDir vs $targetModelDir"
}
if (Test-PathsOverlap -PathA $venvRoot -PathB $targetModelDir) {
    throw "Virtual environment directory must not overlap model directory: $venvRoot vs $targetModelDir"
}

$resolvedLlamaSourceDir = Resolve-FullPath $LlamaSourceDir
$targetHasValidLlama = (-not $IgnoreExistingTargets) -and (Test-AllNonEmptyFilesExist -Directory $llamaDestDir -FileNames $requiredLlamaDlls)
$sourceLlamaDirExists = Test-Path -LiteralPath $resolvedLlamaSourceDir -PathType Container
$shouldSyncLlamaFromSource = $false

$mutatedDestinations = @($llamaDestDir, $venvRoot)
$copyModels = (-not $explicitModelDir) -or $explicitModelSource -or $ForceCopyModels
if ($copyModels) {
    $mutatedDestinations += $targetModelDir
}
if ($IgnoreExistingTargets) {
    # Clean rebuild wipes the entire DeployDir, so no read-only source may reside inside DeployDir.
    $mutatedDestinations += $resolvedDeployDir
}

if ($explicitLlamaSource -or -not $targetHasValidLlama) {
    if (-not $sourceLlamaDirExists) {
        throw "LlamaSourceDir does not exist: $resolvedLlamaSourceDir"
    }
    $missingDlls = @(Get-MissingOrEmptyFiles -Directory $resolvedLlamaSourceDir -FileNames $requiredLlamaDlls)
    if ($missingDlls.Count -gt 0) {
        $missingDllList = $missingDlls -join ', '
        throw ('Missing required llama.cpp DLL(s) in {0}: {1}' -f $resolvedLlamaSourceDir, $missingDllList)
    }
    foreach ($destPath in $mutatedDestinations) {
        if (Test-PathsOverlap -PathA $destPath -PathB $resolvedLlamaSourceDir) {
            throw "Destination directory must not overlap LlamaSourceDir: $destPath vs $resolvedLlamaSourceDir"
        }
    }
    $shouldSyncLlamaFromSource = $true
} elseif ($sourceLlamaDirExists -and (Test-AllNonEmptyFilesExist -Directory $resolvedLlamaSourceDir -FileNames $requiredLlamaDlls)) {
    $llamaSourceOverlaps = $false
    foreach ($destPath in $mutatedDestinations) {
        if (Test-PathsOverlap -PathA $destPath -PathB $resolvedLlamaSourceDir) {
            $llamaSourceOverlaps = $true
            break
        }
    }
    if (-not $llamaSourceOverlaps) {
        $shouldSyncLlamaFromSource = $true
    }
}

$resolvedModelSourceDir = Resolve-FullPath $ModelSourceDir
$shouldSyncModelsFromSource = $false

if ($copyModels) {
    if (Test-PathsOverlap -PathA $targetModelDir -PathB $protectedLegacyRoot) {
        throw "Refusing to copy models into protected production directory: $targetModelDir"
    }
    Assert-NoReparsePointInExistingPath -TargetPath $targetModelDir

    $targetHasValidModels = (-not $IgnoreExistingTargets) -and (Test-AllNonEmptyFilesExist -Directory $targetModelDir -FileNames $requiredModelFiles)
    $sourceModelDirExists = Test-Path -LiteralPath $resolvedModelSourceDir -PathType Container

    if ($explicitModelSource -or $ForceCopyModels -or -not $targetHasValidModels) {
        if (-not $sourceModelDirExists) {
            throw "ModelSourceDir does not exist: $resolvedModelSourceDir"
        }
        $missingModelFiles = @(Get-MissingOrEmptyFiles -Directory $resolvedModelSourceDir -FileNames $requiredModelFiles)
        if ($missingModelFiles.Count -gt 0) {
            $missingModelList = $missingModelFiles -join ', '
            throw ('Missing required Qwen3-ASR-1.7B model file(s) in {0}: {1}' -f $resolvedModelSourceDir, $missingModelList)
        }
        foreach ($destPath in $mutatedDestinations) {
            if (Test-PathsOverlap -PathA $destPath -PathB $resolvedModelSourceDir) {
                throw "Destination directory must not overlap ModelSourceDir: $destPath vs $resolvedModelSourceDir"
            }
        }
        $shouldSyncModelsFromSource = $true
    } elseif ($sourceModelDirExists -and (Test-AllNonEmptyFilesExist -Directory $resolvedModelSourceDir -FileNames $requiredModelFiles)) {
        $modelSourceOverlaps = $false
        foreach ($destPath in $mutatedDestinations) {
            if (Test-PathsOverlap -PathA $destPath -PathB $resolvedModelSourceDir) {
                $modelSourceOverlaps = $true
                break
            }
        }
        if (-not $modelSourceOverlaps) {
            $shouldSyncModelsFromSource = $true
        }
    }
} else {
    if ($IgnoreExistingTargets -and (Test-PathsOverlap -PathA $resolvedDeployDir -PathB $targetModelDir)) {
        throw "Refusing clean rebuild when in-place -ModelDir resides inside DeployDir: $targetModelDir"
    }
    if (-not (Test-Path -LiteralPath $targetModelDir -PathType Container)) {
        throw "Model directory does not exist: $targetModelDir"
    }
    $missingModelFiles = @(Get-MissingOrEmptyFiles -Directory $targetModelDir -FileNames $requiredModelFiles)
    if ($missingModelFiles.Count -gt 0) {
        $missingModelList = $missingModelFiles -join ', '
        throw ('Missing required Qwen3-ASR-1.7B model file(s) in {0}: {1}' -f $targetModelDir, $missingModelList)
    }
}

if ($CreateStartupShortcut) {
    Assert-StartupShortcutWritable
}

if ($ValidateOnly) {
    Write-Host "Deployment preflight validation passed for $resolvedDeployDir"
    return
}

$targetLock = Enter-TargetDirectoryLock -TargetDir $resolvedDeployDir
try {
    # 2. Stop any running VoiceInput.exe instance in DeployDir before mutating runtime files,
    #    then reload config.json under the target lock so any tray-saved audio.input_device_id
    #    written right before shutdown is not overwritten by the pre-stop snapshot.
    $stoppedPids = @(Stop-VoiceInputInstances -TargetDir $resolvedDeployDir)
    $wasRunning = $stoppedPids.Count -gt 0

    $postStopConfig = Read-NormalizedDeployConfig -Path $configPath -ConfiguredModelDirValue $configuredModelDirValue -AllowAbsoluteModelDir:$allowAbsoluteModelDir
    $configNode = $postStopConfig.ConfigNode

    # 3. Sync only the 5 locked runtime dependencies into <DeployDir>\.venv (excluding dev deps like pytest),
    #    and eagerly validate CPython + site-packages resolution while keeping config.json portable.
    Write-Host "Syncing locked runtime Python dependencies via uv in $resolvedDeployDir"

    $prevVirtualEnv = $env:VIRTUAL_ENV
    $prevUvProjectEnv = $env:UV_PROJECT_ENVIRONMENT
    Push-Location -LiteralPath $resolvedDeployDir
    try {
        $env:VIRTUAL_ENV = $null
        $env:UV_PROJECT_ENVIRONMENT = $null

        & uv sync --frozen --no-dev
        if ($LASTEXITCODE -ne 0) {
            throw "uv sync --frozen --no-dev failed with exit code $LASTEXITCODE"
        }
    } finally {
        Pop-Location
        $env:VIRTUAL_ENV = $prevVirtualEnv
        $env:UV_PROJECT_ENVIRONMENT = $prevUvProjectEnv
    }

    $sitePackagesDir = Join-Path $venvRoot 'Lib\site-packages'
    if (-not (Test-Path -LiteralPath $sitePackagesDir -PathType Container)) {
        throw "Expected site-packages directory was not created: $sitePackagesDir"
    }

    $pytestPath = Join-Path $sitePackagesDir 'pytest'
    if (Test-Path -LiteralPath $pytestPath) {
        throw "Dev dependency pytest unexpectedly present in deployed .venv: $pytestPath"
    }

    $resolvedPythonExe = Resolve-UnderlyingCPython -VenvRoot $venvRoot
    $resolvedSitePackages = [System.IO.Path]::GetFullPath($sitePackagesDir)

    # 4. Sync ONLY the verified 7 minimal llama.cpp DLLs atomically (source remains strictly read-only).
    $llamaCopiedCount = 0
    if ($shouldSyncLlamaFromSource) {
        $null = New-Item -ItemType Directory -Path $llamaDestDir -Force

        # Remove any unexpected extra files so llama\ keeps strictly the verified 7 DLLs.
        $existingLlamaEntries = @(Get-ChildItem -LiteralPath $llamaDestDir -Force)
        foreach ($entry in $existingLlamaEntries) {
            if ($entry.PSIsContainer -or $requiredLlamaDlls -notcontains $entry.Name) {
                Remove-Item -LiteralPath $entry.FullName -Recurse -Force
            }
        }

        foreach ($dllName in $requiredLlamaDlls) {
            $srcDll = Join-Path $resolvedLlamaSourceDir $dllName
            $dstDll = Join-Path $llamaDestDir $dllName
            if (Copy-FileIfChanged -SourcePath $srcDll -DestinationPath $dstDll) {
                $llamaCopiedCount++
            }
        }
    } else {
        Write-Host "Reusing existing validated llama.cpp DLLs in $llamaDestDir"
    }

    $deployedDlls = @(Get-ChildItem -LiteralPath $llamaDestDir -File)
    if ($deployedDlls.Count -ne $requiredLlamaDlls.Count) {
        throw ('Expected {0} llama.cpp DLLs in {1}, found {2}' -f $requiredLlamaDlls.Count, $llamaDestDir, $deployedDlls.Count)
    }

    # 5. Copy/sync the 3 Qwen3-ASR-1.7B model files atomically into <DeployDir>\models\Qwen3-ASR-1.7B\
    #    (skipping unchanged files unless -ForceCopyModels is set).
    $modelsCopiedCount = 0
    $modelsSkippedCount = 0
    if ($copyModels) {
        if ($shouldSyncModelsFromSource) {
            $null = New-Item -ItemType Directory -Path $targetModelDir -Force

            foreach ($modelFile in $requiredModelFiles) {
                $srcModel = Join-Path $resolvedModelSourceDir $modelFile
                $dstModel = Join-Path $targetModelDir $modelFile
                $sizeMb = [Math]::Round((Get-Item -LiteralPath $srcModel).Length / 1MB, 1)
                if (Copy-FileIfChanged -SourcePath $srcModel -DestinationPath $dstModel -Force:$ForceCopyModels) {
                    $modelsCopiedCount++
                    Write-Host ('Copied model file: {0} ({1} MB)' -f $modelFile, $sizeMb)
                } else {
                    $modelsSkippedCount++
                }
            }
        } else {
            $modelsSkippedCount = $requiredModelFiles.Count
            Write-Host "Reusing existing validated model files in $targetModelDir"
        }

        $missingAfterSync = @(Get-MissingOrEmptyFiles -Directory $targetModelDir -FileNames $requiredModelFiles)
        if ($missingAfterSync.Count -gt 0) {
            $missingList = $missingAfterSync -join ', '
            throw ('Model deployment verification failed in {0}; missing: {1}' -f $targetModelDir, $missingList)
        }
    }

    # 6. Write validated config.json atomically.
    $jsonOptions = [System.Text.Json.JsonSerializerOptions]::new()
    $jsonOptions.WriteIndented = $true
    $jsonOptions.Encoder = [System.Text.Encodings.Web.JavaScriptEncoder]::UnsafeRelaxedJsonEscaping
    $updatedJson = $configNode.ToJsonString($jsonOptions) + [Environment]::NewLine

    $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
    $tempConfigPath = '{0}.voice-input-tmp.{1}' -f $configPath, [Guid]::NewGuid().ToString('N')
    try {
        [System.IO.File]::WriteAllText($tempConfigPath, $updatedJson, $utf8NoBom)
        Move-Item -LiteralPath $tempConfigPath -Destination $configPath -Force
    } catch {
        if (Test-Path -LiteralPath $tempConfigPath -PathType Leaf) {
            Remove-Item -LiteralPath $tempConfigPath -Force -ErrorAction SilentlyContinue
        }
        throw
    }

    # 7. Optionally create or update user Startup shortcut without touching existing capswriter_*.lnk shortcuts.
    $shortcutPath = $null
    $legacyStartupShortcuts = @()
    if ($CreateStartupShortcut) {
        $targetExe = Join-Path $resolvedDeployDir 'VoiceInput.exe'
        $shortcutPath = New-StartupShortcut -TargetExe $targetExe -WorkingDir $resolvedDeployDir
        $startupDir = [Environment]::GetFolderPath('Startup')
        $legacyStartupShortcuts = @(Get-ChildItem -LiteralPath $startupDir -Filter 'capswriter_*.lnk' -File -ErrorAction SilentlyContinue)
    }

    # 8. Optionally start/restart VoiceInput.exe cleanly detached and verify startup.
    $startupInfo = $null
    if ($Start -or ($Restart -and $wasRunning)) {
        $startupInfo = Start-VoiceInputAndVerify -DeployRoot $resolvedDeployDir -ConfigNode $configNode
    }

    $launchExe = Join-Path $resolvedDeployDir 'VoiceInput.exe'
    $modelStatusText = if ($copyModels) {
        '{0} (copied={1}, unchanged={2})' -f $targetModelDir, $modelsCopiedCount, $modelsSkippedCount
    } else {
        '{0} (validated in place)' -f $targetModelDir
    }

    Write-Host ''
    Write-Host 'voice-input Option B deployment completed:'
    Write-Host "  DeployDir:        $resolvedDeployDir"
    Write-Host "  CPython (valid):  $resolvedPythonExe (auto-resolved at runtime)"
    Write-Host "  SitePackages:     $resolvedSitePackages (auto-resolved at runtime)"
    Write-Host ('  Llama DLLs:       {0} ({1} files, updated={2})' -f $llamaDestDir, $deployedDlls.Count, $llamaCopiedCount)
    Write-Host "  ModelDir:         $modelStatusText"
    Write-Host "  Config model.dir: $configuredModelDirValue"
    if ($null -ne $shortcutPath) {
        Write-Host "  StartupShortcut:  $shortcutPath"
        if ($legacyStartupShortcuts.Count -gt 0) {
            $legacyNames = ($legacyStartupShortcuts | ForEach-Object { $_.Name }) -join ', '
            Write-Warning "Legacy Startup shortcut(s) still present ($legacyNames) and were left untouched; disable or remove them to prevent VK_CAPITAL hook collisions at next login."
        }
    }
    if ($null -ne $startupInfo) {
        Write-Host ('  Running:          VoiceInput.exe PID={0}, worker PID={1} ({2})' -f $startupInfo.FrontendPid, $startupInfo.WorkerPid, $startupInfo.ReadySummary)
    } else {
        Write-Host "  Launch:           $launchExe"
    }
} finally {
    Exit-TargetDirectoryLock -Mutex $targetLock
}
