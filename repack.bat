@echo off
setlocal EnableExtensions
chcp 65001 >nul

set "REPACK_REPO_DIR=%~dp0"
set "REPACK_SELF=%~f0"
set "REPACK_TARGET=%~1"
set "REPACK_EXTRA_COUNT=0"

if "%~1"=="" goto :run_ps

:collect_args
shift
if "%~1"=="" goto :run_ps
set /a REPACK_EXTRA_COUNT+=1
set "REPACK_EXTRA_%REPACK_EXTRA_COUNT%=%~1"
goto :collect_args

:run_ps
powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "$lines = [System.IO.File]::ReadAllLines($env:REPACK_SELF, [System.Text.Encoding]::UTF8); $idx = [Array]::IndexOf($lines, '#__POWERSHELL_SCRIPT_START__'); if ($idx -lt 0) { Write-Error 'Internal error: script marker not found.'; exit 1 }; $code = ($lines[($idx + 1)..($lines.Length - 1)] -join [Environment]::NewLine); & ([scriptblock]::Create($code)); exit $LASTEXITCODE"
set "REPACK_EXIT=%ERRORLEVEL%"

echo %cmdcmdline% | find /i "cmd.exe /c """ >nul
if not errorlevel 1 (
    echo.
    pause
)

endlocal & exit /b %REPACK_EXIT%

#__POWERSHELL_SCRIPT_START__
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

function Fail {
    param([string]$Message, [int]$Code = 1)
    [Console]::Error.WriteLine("[repack] ERROR: $Message")
    exit $Code
}

function Show-Usage {
    Write-Host "ChiralPacker Repack Helper — clean and re-export an existing bundle directory"
    Write-Host ""
    Write-Host "Usage:"
    Write-Host "  repack.bat <bundle_dir> [extra chiralpacker pack options] [--dry-run]"
    Write-Host ""
    Write-Host "Examples:"
    Write-Host "  repack.bat out\MagellanSubGun"
    Write-Host "  repack.bat out\MagellanSubGun --all-lods --flip-normal-y"
    Write-Host "  repack.bat out\MagellanSubGun --game-dir ""K:\SteamLibrary\steamapps\common\DEATH STRANDING 2 - ON THE BEACH"""
    Write-Host ""
    Write-Host "You can also drag and drop a bundle folder (e.g. out\MagellanSubGun) onto repack.bat."
}

$repoDir = [System.IO.Path]::GetFullPath($env:REPACK_REPO_DIR).TrimEnd('\', '/')
$rawTarget = $env:REPACK_TARGET

if ([string]::IsNullOrWhiteSpace($rawTarget) -or $rawTarget -in @('-h', '--help', '/?')) {
    Show-Usage
    if ([string]::IsNullOrWhiteSpace($rawTarget)) { exit 1 } else { exit 0 }
}

# Collect extra arguments without shell-quoting corruption
$extraArgs = [System.Collections.Generic.List[string]]::new()
$extraCount = 0
[void][int]::TryParse($env:REPACK_EXTRA_COUNT, [ref]$extraCount)
$dryRun = $false
$userGameDir = $null
$hasUserOut = $false
$hasUserName = $false

for ($i = 1; $i -le $extraCount; $i++) {
    $arg = [Environment]::GetEnvironmentVariable("REPACK_EXTRA_$i")
    if ($null -eq $arg) { continue }
    if ($arg -eq '--dry-run') {
        $dryRun = $true
        continue
    }
    if ($arg -eq '--game-dir' -and $i -lt $extraCount) {
        $userGameDir = [Environment]::GetEnvironmentVariable("REPACK_EXTRA_$($i + 1)")
    } elseif ($arg -eq '--out') {
        $hasUserOut = $true
    } elseif ($arg -eq '--name') {
        $hasUserName = $true
    }
    $extraArgs.Add($arg)
}

# Resolve target directory (cwd first, then repo root fallback)
$cleanTarget = $rawTarget.Trim().TrimEnd('\', '/')
if ([string]::IsNullOrWhiteSpace($cleanTarget)) {
    Fail "Target bundle directory is empty."
}

$bundleDir = [System.IO.Path]::GetFullPath($cleanTarget)
if (-not (Test-Path -LiteralPath $bundleDir -PathType Container)) {
    $repoRelative = [System.IO.Path]::GetFullPath((Join-Path $repoDir $cleanTarget))
    if (Test-Path -LiteralPath $repoRelative -PathType Container) {
        $bundleDir = $repoRelative
    } else {
        Fail "Bundle directory not found: $rawTarget"
    }
}

$bundleDir = $bundleDir.TrimEnd('\', '/')
$parentOutDir = Split-Path -Parent $bundleDir
$bundleName = Split-Path -Leaf $bundleDir

# Safety checks before anything destructive
if ([string]::IsNullOrWhiteSpace($parentOutDir) -or [string]::IsNullOrWhiteSpace($bundleName)) {
    Fail "Refusing to delete drive root or invalid path: $bundleDir"
}
if ($bundleDir.Equals($repoDir, [System.StringComparison]::OrdinalIgnoreCase)) {
    Fail "Refusing to delete repository root: $bundleDir"
}
if ($bundleName.Equals('_shared', [System.StringComparison]::OrdinalIgnoreCase)) {
    Fail "Refusing to delete shared texture directory: $bundleDir"
}

# Read roots from manifest.json (fallback to crawl_summary.json)
$manifestPath = Join-Path $bundleDir 'manifest.json'
$crawlPath = Join-Path $bundleDir 'crawl_summary.json'
$metaPath = $null
if (Test-Path -LiteralPath $manifestPath -PathType Leaf) {
    $metaPath = $manifestPath
} elseif (Test-Path -LiteralPath $crawlPath -PathType Leaf) {
    $metaPath = $crawlPath
} else {
    Fail "Neither manifest.json nor crawl_summary.json found in '$bundleDir'. Refusing to delete a non-bundle directory."
}

$metaJson = [System.IO.File]::ReadAllText($metaPath, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
$roots = [System.Collections.Generic.List[string]]::new()
if ($null -ne $metaJson.roots) {
    foreach ($r in $metaJson.roots) {
        $s = [string]$r
        if ($s -match '^\d+:\d+$' -and -not $roots.Contains($s)) {
            $roots.Add($s)
        }
    }
}

if ($roots.Count -eq 0) {
    Fail "No valid <group:index> roots found in '$metaPath'. Aborting without deleting '$bundleDir'."
}

# Resolve game directory before deleting old output
function Find-Ds2GameDir {
    param([string]$ExplicitDir)

    if (-not [string]::IsNullOrWhiteSpace($ExplicitDir)) {
        return $ExplicitDir
    }
    if (-not [string]::IsNullOrWhiteSpace($env:CHIRALPACKER_GAME_DIR)) {
        return $env:CHIRALPACKER_GAME_DIR
    }

    $ds2Rel = 'steamapps\common\DEATH STRANDING 2 - ON THE BEACH'
    $candidates = [System.Collections.Generic.List[string]]::new()

    # Check Steam registry + libraryfolders.vdf
    $steamRoots = [System.Collections.Generic.List[string]]::new()
    try {
        $regPath = (Get-ItemProperty -Path 'HKCU:\Software\Valve\Steam' -Name 'SteamPath' -ErrorAction SilentlyContinue).SteamPath
        if (-not [string]::IsNullOrWhiteSpace($regPath)) {
            $steamRoots.Add(($regPath -replace '/', '\'))
        }
    } catch {}
    $steamRoots.Add('C:\Program Files (x86)\Steam')
    $steamRoots.Add('C:\Program Files\Steam')

    foreach ($sr in $steamRoots | Select-Object -Unique) {
        try {
            if (-not (Test-Path -LiteralPath $sr -PathType Container -ErrorAction SilentlyContinue)) { continue }
            $candidates.Add((Join-Path $sr $ds2Rel))
            $vdf = Join-Path $sr 'steamapps\libraryfolders.vdf'
            if (Test-Path -LiteralPath $vdf -PathType Leaf -ErrorAction SilentlyContinue) {
                $vdfText = [System.IO.File]::ReadAllText($vdf, [System.Text.Encoding]::UTF8)
                foreach ($m in [regex]::Matches($vdfText, '"path"\s+"([^"]+)"')) {
                    $libPath = $m.Groups[1].Value -replace '\\\\', '\'
                    $candidates.Add((Join-Path $libPath $ds2Rel))
                }
            }
        } catch {}
    }

    # Scan common SteamLibrary roots on all filesystem drives
    try {
        foreach ($drv in [System.IO.DriveInfo]::GetDrives()) {
            try {
                if ($drv.DriveType -notin @('Fixed', 'Removable', 'Network')) { continue }
                if (-not $drv.IsReady) { continue }
                $root = $drv.RootDirectory.FullName
                $candidates.Add((Join-Path $root "SteamLibrary\$ds2Rel"))
                $candidates.Add((Join-Path $root "Steam\$ds2Rel"))
                $candidates.Add((Join-Path $root "Games\SteamLibrary\$ds2Rel"))
            } catch {}
        }
    } catch {}

    foreach ($cand in $candidates | Select-Object -Unique) {
        try {
            if (Test-Path -LiteralPath (Join-Path $cand 'DS2.exe') -PathType Leaf -ErrorAction SilentlyContinue) {
                return $cand
            }
        } catch {}
    }
    return $null
}

$gameDir = Find-Ds2GameDir -ExplicitDir $userGameDir
$hasDs2Exe = $false
if (-not [string]::IsNullOrWhiteSpace($gameDir)) {
    try {
        $hasDs2Exe = Test-Path -LiteralPath (Join-Path $gameDir 'DS2.exe') -PathType Leaf -ErrorAction SilentlyContinue
    } catch {}
}
if (-not $hasDs2Exe) {
    Fail "Could not locate DS2.exe. Pass --game-dir ""<DS2_dir>"" or set CHIRALPACKER_GAME_DIR. Aborting without deleting '$bundleDir'."
}

# Build chiralpacker pack command
$exePath = Join-Path $repoDir 'src\ChiralPacker.Cli\bin\Release\net10.0\chiralpacker.exe'
$csprojPath = Join-Path $repoDir 'src\ChiralPacker.Cli\ChiralPacker.Cli.csproj'
$packArgs = [System.Collections.Generic.List[string]]::new()
$packArgs.Add('pack')

if ([string]::IsNullOrWhiteSpace($userGameDir)) {
    $packArgs.Add('--game-dir')
    $packArgs.Add($gameDir)
}
if (-not $hasUserOut) {
    $packArgs.Add('--out')
    $packArgs.Add($parentOutDir)
}
if (-not $hasUserName) {
    $packArgs.Add('--name')
    $packArgs.Add($bundleName)
}
foreach ($r in $roots) {
    $packArgs.Add('--root')
    $packArgs.Add($r)
}
foreach ($ea in $extraArgs) {
    $packArgs.Add($ea)
}

Write-Host "[repack] Bundle   : $bundleDir"
Write-Host "[repack] Metadata : $metaPath"
Write-Host "[repack] Roots    : $($roots -join ', ')"
Write-Host "[repack] GameDir  : $gameDir"

if ($dryRun) {
    Write-Host "[repack] [DRY-RUN] Would delete: $bundleDir"
    if (Test-Path -LiteralPath $exePath -PathType Leaf) {
        Write-Host "[repack] [DRY-RUN] Would run: $exePath $($packArgs -join ' ')"
    } else {
        Write-Host "[repack] [DRY-RUN] Would run: dotnet run --project $csprojPath -c Release -- $($packArgs -join ' ')"
    }
    exit 0
}

Write-Host "[repack] Removing previous output: $bundleDir"
try {
    Remove-Item -LiteralPath $bundleDir -Recurse -Force -ErrorAction Stop
} catch {
    Fail "Failed to remove '$bundleDir' (a file inside may be locked by another app): $($_.Exception.Message)"
}

if (Test-Path -LiteralPath $bundleDir) {
    Fail "Directory still exists after deletion: $bundleDir"
}

Write-Host "[repack] Starting fresh export..."
Push-Location $repoDir
try {
    if (Test-Path -LiteralPath $exePath -PathType Leaf) {
        & $exePath @packArgs
        $code = $LASTEXITCODE
    } else {
        & dotnet run --project $csprojPath -c Release -- @packArgs
        $code = $LASTEXITCODE
    }
} finally {
    Pop-Location
}

if ($code -ne 0) {
    Fail "chiralpacker pack exited with code $code" $code
}

Write-Host "[repack] Done -> $bundleDir"
exit 0
