#Requires -Version 7.2
<#
.SYNOPSIS
    Builds an Option B release bundle for voice-input without bundling Python or model weights.

.DESCRIPTION
    Publishes the framework-dependent .NET 10 WinExe front-end and stages the slim Python
    worker source (excluding __pycache__ and bytecode), uv lockfiles, default configuration,
    wordlists, license notices, and the local deployment script into the output directory.

.PARAMETER OutputDir
    Target directory for the staged release bundle. Defaults to <repo>\dist\voice-input.

.PARAMETER Configuration
    .NET build configuration to publish (Release or Debug). Defaults to Release.
#>
[CmdletBinding()]
param(
    [string]$OutputDir,

    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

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

function Assert-NoReparsePointInExistingPath {
    param([Parameter(Mandatory)][string]$TargetPath)

    $current = $TargetPath.TrimEnd('\', '/')
    while (-not [string]::IsNullOrEmpty($current)) {
        if (Test-Path -LiteralPath $current) {
            $item = Get-Item -LiteralPath $current -Force
            if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Refusing to mutate path traversing a symlink or junction: $current"
            }
        }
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
            throw "Refusing to recursively delete non-empty unrelated directory: $TargetDir"
        }
    }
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

Write-Host "Building voice-input Option B bundle ($Configuration) -> $resolvedOutputDir"

if (Test-Path -LiteralPath $resolvedOutputDir) {
    Remove-Item -LiteralPath $resolvedOutputDir -Recurse -Force
}
$null = New-Item -ItemType Directory -Path $resolvedOutputDir -Force

# 1. Publish framework-dependent .NET 10 WinExe (no bundled runtime or PyInstaller).
$publishArgs = @(
    'publish',
    $csprojPath,
    '-c', $Configuration,
    '--no-self-contained',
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
    Copy-Item -LiteralPath $srcPath -Destination (Join-Path $resolvedOutputDir $fileName) -Force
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
    Copy-Item -LiteralPath $srcPath -Destination (Join-Path $configDestDir $leaf) -Force
}

$deployScriptSrc = Join-Path $repoRoot 'scripts\deploy.ps1'
if (-not (Test-Path -LiteralPath $deployScriptSrc -PathType Leaf)) {
    throw "Required deployment script is missing: $deployScriptSrc"
}
Copy-Item -LiteralPath $deployScriptSrc -Destination (Join-Path $resolvedOutputDir 'deploy.ps1') -Force

# 4. Sanity-verify Option B packaging invariants on the staged bundle.
$forbiddenArtifacts = @(Get-ChildItem -LiteralPath $resolvedOutputDir -Recurse -Force | Where-Object {
    ($_.PSIsContainer -and $_.Name -ieq '__pycache__') -or
    (-not $_.PSIsContainer -and $_.Extension -iin @('.pyc', '.pyo', '.onnx', '.gguf'))
})
if ($forbiddenArtifacts.Count -gt 0) {
    $names = ($forbiddenArtifacts | ForEach-Object { $_.FullName }) -join ', '
    throw "Staged bundle contains forbidden artifacts: $names"
}

$stagedFiles = @(Get-ChildItem -LiteralPath $resolvedOutputDir -Recurse -File -Force)
$totalBytes = ($stagedFiles | Measure-Object -Property Length -Sum).Sum
$totalMb = [Math]::Round($totalBytes / 1MB, 2)
$stagedDeployPath = Join-Path $resolvedOutputDir 'deploy.ps1'

Write-Host ('Staged {0} files ({1} MB) into {2}' -f $stagedFiles.Count, $totalMb, $resolvedOutputDir)
Write-Host "Next step: pwsh -File $stagedDeployPath"
