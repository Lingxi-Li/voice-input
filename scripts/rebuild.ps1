#Requires -Version 7.2
<#
.SYNOPSIS
    Rebuilds and redeploys the local dist\voice-input install with automatic stop and restart.

.DESCRIPTION
    Detects whether VoiceInput.exe is currently running from the target directory, stops it
    cleanly by PID (letting its Windows Job Object terminate the child worker), runs
    scripts\build.ps1 and scripts\deploy.ps1 in-place (preserving models\, .venv\, llama\,
    logs\, and any saved audio.input_device_id in config.json unless -Clean is specified),
    and restarts VoiceInput.exe cleanly detached with startup verification if it was
    previously running (or when -Start is passed).

.PARAMETER DeployDir
    Target local install directory. Defaults to <repo>\dist\voice-input.

.PARAMETER Configuration
    .NET build configuration (Release or Debug). Defaults to Release.

.PARAMETER LlamaSourceDir
    Optional read-only directory override for llama.cpp DLLs.

.PARAMETER ModelSourceDir
    Optional read-only directory override for the 3 Qwen3-ASR-1.7B model files.

.PARAMETER ModelDir
    Optional explicit model.dir override forwarded to deploy.ps1.

.PARAMETER Clean
    Performs a clean build by removing all files in DeployDir before staging and redeploying.

.PARAMETER PreserveConfig
    Preserves existing config.json, config\hot.txt, and config\hot-rule.txt during rebuild.

.PARAMETER ForceCopyModels
    Re-copies the 3 Qwen3-ASR-1.7B model files even if destination files are unchanged.

.PARAMETER CreateStartupShortcut
    Creates or updates voice-input.lnk in the user Startup folder.

.PARAMETER Start
    Starts VoiceInput.exe after rebuild even if it was not running beforehand.

.PARAMETER NoRestart
    Leaves VoiceInput.exe stopped after rebuild even if it was running beforehand.
#>
[CmdletBinding()]
param(
    [string]$DeployDir,

    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release',

    [string]$LlamaSourceDir,

    [string]$ModelSourceDir,

    [string]$ModelDir,

    [switch]$Clean,

    [switch]$PreserveConfig,

    [switch]$ForceCopyModels,

    [switch]$CreateStartupShortcut,

    [switch]$Start,

    [switch]$NoRestart
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($Clean -and $PreserveConfig) {
    throw 'Cannot combine -Clean and -PreserveConfig.'
}
if ($Start -and $NoRestart) {
    throw 'Cannot combine -Start and -NoRestart.'
}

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

function Test-VoiceInputRunningInDir {
    param([Parameter(Mandatory)][string]$TargetDir)

    $currentSessionId = [System.Diagnostics.Process]::GetCurrentProcess().SessionId
    $expectedExePath = [System.IO.Path]::GetFullPath((Join-Path $TargetDir 'VoiceInput.exe'))

    # Fail closed on CIM discovery errors rather than assuming no instance is running.
    $candidates = @(Get-CimInstance -ClassName Win32_Process -Filter "Name = 'VoiceInput.exe'")
    foreach ($proc in $candidates) {
        if ([int]$proc.SessionId -ne $currentSessionId) {
            continue
        }

        $exePath = [string]$proc.ExecutablePath
        if ([string]::IsNullOrWhiteSpace($exePath)) {
            if ($null -ne (Get-Process -Id ([int]$proc.ProcessId) -ErrorAction SilentlyContinue)) {
                throw ('Unable to inspect running VoiceInput.exe (PID={0}) in this session (possibly elevated). Exit it manually before rebuilding.' -f $proc.ProcessId)
            }
            continue
        }

        $fullExe = [System.IO.Path]::GetFullPath($exePath)
        if ($fullExe -ieq $expectedExePath) {
            return $true
        }
    }
    return $false
}

$repoRoot = Resolve-FullPath (Split-Path -Parent $PSScriptRoot)
$buildScript = Join-Path $PSScriptRoot 'build.ps1'
$deployScript = Join-Path $PSScriptRoot 'deploy.ps1'

if (-not (Test-Path -LiteralPath $buildScript -PathType Leaf)) {
    throw "Missing build script: $buildScript"
}
if (-not (Test-Path -LiteralPath $deployScript -PathType Leaf)) {
    throw "Missing deploy script: $deployScript"
}

$resolvedDeployDir = if ([string]::IsNullOrWhiteSpace($DeployDir)) {
    Join-Path $repoRoot 'dist\voice-input'
} else {
    Resolve-FullPath $DeployDir
}

# Build common deploy parameters and run read-only preflight BEFORE stopping VoiceInput or mutating files.
$deployParams = @{
    DeployDir = $resolvedDeployDir
}
if ($PSBoundParameters.ContainsKey('LlamaSourceDir') -and -not [string]::IsNullOrWhiteSpace($LlamaSourceDir)) {
    $deployParams['LlamaSourceDir'] = $LlamaSourceDir
}
if ($PSBoundParameters.ContainsKey('ModelSourceDir') -and -not [string]::IsNullOrWhiteSpace($ModelSourceDir)) {
    $deployParams['ModelSourceDir'] = $ModelSourceDir
}
if ($PSBoundParameters.ContainsKey('ModelDir') -and -not [string]::IsNullOrWhiteSpace($ModelDir)) {
    $deployParams['ModelDir'] = $ModelDir
}
if ($ForceCopyModels) {
    $deployParams['ForceCopyModels'] = $true
}
if ($CreateStartupShortcut) {
    $deployParams['CreateStartupShortcut'] = $true
}

$existingDeployConfig = Join-Path $resolvedDeployDir 'config.json'
$effectiveConfigPath = if ($PreserveConfig -and (Test-Path -LiteralPath $existingDeployConfig -PathType Leaf)) {
    $existingDeployConfig
} else {
    Join-Path $repoRoot 'config.json'
}

$preflightParams = @{}
foreach ($kvp in $deployParams.GetEnumerator()) {
    $preflightParams[$kvp.Key] = $kvp.Value
}
$preflightParams['ValidateOnly'] = $true
$preflightParams['ConfigSourcePath'] = $effectiveConfigPath
if ($Clean) {
    $preflightParams['IgnoreExistingTargets'] = $true
}

& $deployScript @preflightParams

$wasRunning = Test-VoiceInputRunningInDir -TargetDir $resolvedDeployDir
$shouldStart = ($wasRunning -and -not $NoRestart) -or $Start

if ($wasRunning) {
    Write-Host "Detected running VoiceInput.exe in $resolvedDeployDir; it will be stopped before build and restarted after deploy."
}

$buildParams = @{
    OutputDir     = $resolvedDeployDir
    Configuration = $Configuration
}
if ($Clean) {
    $buildParams['Clean'] = $true
}
if ($PreserveConfig) {
    $buildParams['PreserveConfig'] = $true
}

& $buildScript @buildParams

if ($shouldStart) {
    $deployParams['Start'] = $true
}

& $deployScript @deployParams
