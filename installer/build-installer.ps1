$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$appProj = Join-Path $root 'src\Torrent.App\Torrent.App.csproj'
$stageDir = Join-Path $root 'installer\stage'
$issFile = Join-Path $root 'installer\Torrent.iss'
$outDir = Join-Path $root 'installer\output'

# Locate Inno Setup 6 compiler (ISCC.exe)
$isccCandidates = @(
    (Get-Command iscc -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source),
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe"
)
$iscc = $isccCandidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $iscc) {
    throw "Inno Setup 6 (ISCC.exe) not found. Install via: winget install JRSoftware.InnoSetup"
}

Write-Host '=== 1. Publishing Torrent.App (win-x64, single-file, framework-dependent) ===' -ForegroundColor Cyan
if (Test-Path $stageDir) { Remove-Item -Recurse -Force $stageDir }
New-Item -ItemType Directory -Force -Path $stageDir, $outDir | Out-Null

dotnet publish $appProj -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -o $stageDir
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "=== 2. Compiling Inno Setup installer with $iscc ===" -ForegroundColor Cyan
& $iscc $issFile
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Remove-Item -Recurse -Force $stageDir

$setupExe = Join-Path $outDir 'TorrentSetup.exe'
$info = Get-Item $setupExe
Write-Host "=== Done! Inno Setup Installer ready: $($info.FullName) ($([Math]::Round($info.Length / 1KB, 1)) KB) ===" -ForegroundColor Green
