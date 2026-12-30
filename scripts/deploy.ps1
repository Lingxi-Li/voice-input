#Requires -Version 7.2
<#
.SYNOPSIS
    Deploys a staged voice-input Option B bundle on the local Windows machine.

.DESCRIPTION
    Syncs the 5 locked runtime Python dependencies via uv (--frozen --no-dev), resolves the
    underlying CPython interpreter (preferring pythonw.exe over python.exe and never using a
    .venv\Scripts launcher shim), copies only the verified 7 minimal llama.cpp DLLs from a
    read-only source directory, validates the external Qwen3-ASR-1.7B model weights without
    duplicating them, updates config.json, and optionally creates a user Startup shortcut.

.PARAMETER DeployDir
    Target staged bundle directory. When omitted, defaults to the script directory if running
    from a staged bundle, or <repo>\dist\voice-input when running from scripts\deploy.ps1.

.PARAMETER LlamaSourceDir
    Read-only directory containing llama.cpp DLLs.
    Defaults to C:\apps\CapsWriter-Offline\core\server\engines\llama\bin.

.PARAMETER ModelDir
    Optional override for model.dir in the deployed config.json. Model weights are validated
    in place and never copied.

.PARAMETER CreateStartupShortcut
    When specified, creates or updates voice-input.lnk in the current user's Startup folder
    without touching existing capswriter_*.lnk shortcuts. Disable or remove legacy
    capswriter_client.lnk / capswriter_server.lnk shortcuts before using this switch to
    prevent both tools from autostarting and colliding on VK_CAPITAL at login.
#>
[CmdletBinding()]
param(
    [string]$DeployDir,

    [string]$LlamaSourceDir = 'C:\apps\CapsWriter-Offline\core\server\engines\llama\bin',

    [string]$ModelDir,

    [switch]$CreateStartupShortcut
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$requiredLlamaDlls = @(
    'llama.dll',
    'ggml.dll',
    'ggml-base.dll',
    'libomp.dll',
    'ggml-vulkan.dll',
    'ggml-cpu-zen4.dll',
    'ggml-cpu-x64.dll'
)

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

function New-StartupShortcut {
    param(
        [Parameter(Mandatory)][string]$TargetExe,
        [Parameter(Mandatory)][string]$WorkingDir
    )

    $startupDir = [Environment]::GetFolderPath('Startup')
    if ([string]::IsNullOrWhiteSpace($startupDir) -or -not (Test-Path -LiteralPath $startupDir -PathType Container)) {
        throw "Unable to locate user Startup directory: $startupDir"
    }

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
            $existingLeaf = if ([string]::IsNullOrWhiteSpace($existingTarget)) { '' } else { Split-Path -Leaf $existingTarget }

            if (-not $existingLeaf.Equals('VoiceInput.exe', [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "Refusing to overwrite unrelated existing Startup shortcut: $shortcutPath (target: $existingTarget)"
            }

            if ($existingTarget -ieq $TargetExe -and $existingWorkingDir -ieq $WorkingDir) {
                return $shortcutPath
            }
        }

        $shortcut.TargetPath = $TargetExe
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

$null = Get-Command uv -ErrorAction Stop

# 1. Fail-fast validation of llama.cpp source DLLs, external Qwen3-ASR-1.7B model weights,
#    and mutable destination path safety before mutating .venv, llama\, or config.json.
$resolvedLlamaSourceDir = Resolve-FullPath $LlamaSourceDir
if (-not (Test-Path -LiteralPath $resolvedLlamaSourceDir -PathType Container)) {
    throw "LlamaSourceDir does not exist: $resolvedLlamaSourceDir"
}

$missingDlls = @($requiredLlamaDlls | Where-Object {
    -not (Test-Path -LiteralPath (Join-Path $resolvedLlamaSourceDir $_) -PathType Leaf)
})
if ($missingDlls.Count -gt 0) {
    $missingDllList = $missingDlls -join ', '
    throw "Missing required llama.cpp DLL(s) in $resolvedLlamaSourceDir`: $missingDllList"
}

$llamaDestDir = Join-Path $resolvedDeployDir 'llama'
if (Test-PathsOverlap -PathA $llamaDestDir -PathB $resolvedLlamaSourceDir) {
    throw "Llama destination directory must not overlap LlamaSourceDir: $llamaDestDir vs $resolvedLlamaSourceDir"
}
Assert-NoReparsePoint -TargetPath $llamaDestDir

$configPath = Join-Path $resolvedDeployDir 'config.json'
$configRaw = [System.IO.File]::ReadAllText($configPath, [System.Text.Encoding]::UTF8)
$configNode = [System.Text.Json.Nodes.JsonNode]::Parse($configRaw)
if ($null -eq $configNode -or $configNode -isnot [System.Text.Json.Nodes.JsonObject]) {
    throw "Invalid JSON object in $configPath"
}

$modelNode = $configNode['model']
if ($null -eq $modelNode -or $modelNode -isnot [System.Text.Json.Nodes.JsonObject]) {
    throw "config.json is missing required model section: $configPath"
}

$rawModelDir = if (-not [string]::IsNullOrWhiteSpace($ModelDir)) {
    Resolve-FullPath $ModelDir
} else {
    $existingModelDir = [string]$modelNode['dir']
    if ([string]::IsNullOrWhiteSpace($existingModelDir)) {
        throw "model.dir is empty in $configPath and -ModelDir was not provided."
    }
    Resolve-ConfigPath -RawPath $existingModelDir -BaseDir $resolvedDeployDir
}

if (-not (Test-Path -LiteralPath $rawModelDir -PathType Container)) {
    throw "Model directory does not exist: $rawModelDir"
}

if (Test-PathsOverlap -PathA $llamaDestDir -PathB $rawModelDir) {
    throw "Llama destination directory must not overlap ModelDir: $llamaDestDir vs $rawModelDir"
}

$venvRoot = Join-Path $resolvedDeployDir '.venv'
if (Test-PathsOverlap -PathA $venvRoot -PathB $resolvedLlamaSourceDir) {
    throw "Virtual environment directory must not overlap LlamaSourceDir: $venvRoot vs $resolvedLlamaSourceDir"
}
if (Test-PathsOverlap -PathA $venvRoot -PathB $rawModelDir) {
    throw "Virtual environment directory must not overlap ModelDir: $venvRoot vs $rawModelDir"
}

$encoderFrontend = if ($null -ne $modelNode['encoder_frontend']) { [string]$modelNode['encoder_frontend'] } else { 'qwen3_asr_encoder_frontend.onnx' }
$encoderBackend = if ($null -ne $modelNode['encoder_backend']) { [string]$modelNode['encoder_backend'] } else { 'qwen3_asr_encoder_backend.onnx' }
$llmGguf = if ($null -ne $modelNode['llm_gguf']) { [string]$modelNode['llm_gguf'] } else { 'qwen3_asr_llm.gguf' }

$requiredModelFiles = @($encoderFrontend, $encoderBackend, $llmGguf)
$missingModelFiles = @($requiredModelFiles | Where-Object {
    -not (Test-Path -LiteralPath (Join-Path $rawModelDir $_) -PathType Leaf)
})
if ($missingModelFiles.Count -gt 0) {
    $missingModelList = $missingModelFiles -join ', '
    throw "Missing required Qwen3-ASR-1.7B model file(s) in $rawModelDir`: $missingModelList"
}

# 2. Sync only the 5 locked runtime dependencies into <DeployDir>\.venv (excluding dev deps like pytest).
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

# 3. Copy ONLY the verified 7 minimal llama.cpp DLLs (source remains strictly read-only).
if (Test-Path -LiteralPath $llamaDestDir) {
    Remove-Item -LiteralPath $llamaDestDir -Recurse -Force
}
$null = New-Item -ItemType Directory -Path $llamaDestDir -Force

foreach ($dllName in $requiredLlamaDlls) {
    $srcDll = Join-Path $resolvedLlamaSourceDir $dllName
    $dstDll = Join-Path $llamaDestDir $dllName
    Copy-Item -LiteralPath $srcDll -Destination $dstDll -Force
}

$copiedDlls = @(Get-ChildItem -LiteralPath $llamaDestDir -File)
if ($copiedDlls.Count -ne $requiredLlamaDlls.Count) {
    throw ('Expected {0} llama.cpp DLLs in {1}, found {2}' -f $requiredLlamaDlls.Count, $llamaDestDir, $copiedDlls.Count)
}

# 4. Update deployed config.json atomically with resolved CPython, site-packages, and model.dir.
if (-not [string]::IsNullOrWhiteSpace($ModelDir)) {
    $modelNode['dir'] = [System.Text.Json.Nodes.JsonValue]::Create($rawModelDir)
}

$runtimeNode = $configNode['runtime']
if ($null -eq $runtimeNode -or $runtimeNode -isnot [System.Text.Json.Nodes.JsonObject]) {
    $runtimeNode = [System.Text.Json.Nodes.JsonObject]::new()
    $configNode['runtime'] = $runtimeNode
}

$runtimeNode['llama_bin_dir'] = [System.Text.Json.Nodes.JsonValue]::Create('llama')
$runtimeNode['python_executable'] = [System.Text.Json.Nodes.JsonValue]::Create($resolvedPythonExe)
$runtimeNode['python_site_packages'] = [System.Text.Json.Nodes.JsonValue]::Create($resolvedSitePackages)

$jsonOptions = [System.Text.Json.JsonSerializerOptions]::new()
$jsonOptions.WriteIndented = $true
$jsonOptions.Encoder = [System.Text.Encodings.Web.JavaScriptEncoder]::UnsafeRelaxedJsonEscaping
$updatedJson = $configNode.ToJsonString($jsonOptions) + [Environment]::NewLine

$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
$tempConfigPath = '{0}.tmp.{1}' -f $configPath, [Guid]::NewGuid().ToString('N')
[System.IO.File]::WriteAllText($tempConfigPath, $updatedJson, $utf8NoBom)
Move-Item -LiteralPath $tempConfigPath -Destination $configPath -Force

# 5. Optionally create or update user Startup shortcut without touching existing capswriter_*.lnk shortcuts.
$shortcutPath = $null
$legacyStartupShortcuts = @()
if ($CreateStartupShortcut) {
    $targetExe = Join-Path $resolvedDeployDir 'VoiceInput.exe'
    $shortcutPath = New-StartupShortcut -TargetExe $targetExe -WorkingDir $resolvedDeployDir
    $startupDir = [Environment]::GetFolderPath('Startup')
    $legacyStartupShortcuts = @(Get-ChildItem -LiteralPath $startupDir -Filter 'capswriter_*.lnk' -File -ErrorAction SilentlyContinue)
}

$launchExe = Join-Path $resolvedDeployDir 'VoiceInput.exe'

Write-Host ''
Write-Host 'voice-input Option B deployment completed:'
Write-Host "  DeployDir:        $resolvedDeployDir"
Write-Host "  CPython:          $resolvedPythonExe"
Write-Host "  SitePackages:     $resolvedSitePackages"
Write-Host ('  Llama DLLs:       {0} ({1} files)' -f $llamaDestDir, $copiedDlls.Count)
Write-Host "  ModelDir:         $rawModelDir (verified in place)"
if ($null -ne $shortcutPath) {
    Write-Host "  StartupShortcut:  $shortcutPath"
    if ($legacyStartupShortcuts.Count -gt 0) {
        $legacyNames = ($legacyStartupShortcuts | ForEach-Object { $_.Name }) -join ', '
        Write-Warning "Legacy Startup shortcut(s) still present ($legacyNames) and were left untouched; disable or remove them to prevent VK_CAPITAL hook collisions at next login."
    }
}
Write-Host "  Launch:           $launchExe"
