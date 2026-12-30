$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$appProj = Join-Path $root 'src\Trrent.App\Trrent.App.csproj'
$setupProj = Join-Path $root 'installer\Trrent.Setup\Trrent.Setup.csproj'
$stageDir = Join-Path $root 'installer\Trrent.Setup\Payload\stage'
$payloadZip = Join-Path $root 'installer\Trrent.Setup\Payload\TrrentPayload.zip'
$outDir = Join-Path $root 'installer\output'

Write-Host '=== 1. Publishing Trrent.App (win-x64, single-file, framework-dependent) ===' -ForegroundColor Cyan
if (Test-Path $stageDir) { Remove-Item -Recurse -Force $stageDir }
if (Test-Path $payloadZip) { Remove-Item -Force $payloadZip }
New-Item -ItemType Directory -Force -Path $stageDir, $outDir | Out-Null

dotnet publish $appProj -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -o $stageDir
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host '=== 2. Packing TrrentPayload.zip ===' -ForegroundColor Cyan
Compress-Archive -Path (Join-Path $stageDir '*') -DestinationPath $payloadZip -Force

Write-Host '=== 3. Building single-file TrrentSetup.exe ===' -ForegroundColor Cyan
dotnet publish $setupProj -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -o $outDir
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Remove-Item -Recurse -Force $stageDir
Remove-Item -Force $payloadZip

$setupExe = Join-Path $outDir 'TrrentSetup.exe'
$info = Get-Item $setupExe
Write-Host "=== Done! Installer ready: $($info.FullName) ($([Math]::Round($info.Length / 1KB, 1)) KB) ===" -ForegroundColor Green
