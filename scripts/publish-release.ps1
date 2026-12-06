[CmdletBinding()]
param(
    [string]$Version = '1.0.0',
    [switch]$StopRunning
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if ([string]::IsNullOrWhiteSpace($Version)) {
    throw 'Version must not be empty.'
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$distDir = Join-Path $repoRoot 'dist'
$publishDir = Join-Path $distDir 'Unfold-win-x64'
$zipPath = Join-Path $distDir 'Unfold-win-x64.zip'
$hashPath = Join-Path $distDir 'Unfold-win-x64.sha256.txt'
$exePath = Join-Path $publishDir 'Unfold.exe'

$running = @(Get-Process -Name 'Unfold' -ErrorAction SilentlyContinue)
if ($running.Count -gt 0) {
    if (-not $StopRunning) {
        throw 'Unfold is currently running. Close it from the system tray or re-run with -StopRunning before publishing.'
    }

    Write-Host 'Stopping running Unfold process(es)...'
    $running | Stop-Process -Force
    $running | Wait-Process -Timeout 10 -ErrorAction SilentlyContinue

    $remaining = @(Get-Process -Name 'Unfold' -ErrorAction SilentlyContinue)
    if ($remaining.Count -gt 0) {
        throw 'Failed to stop all running Unfold processes.'
    }
}

if (Test-Path -LiteralPath $publishDir) {
    Remove-Item -LiteralPath $publishDir -Recurse -Force
}
if (Test-Path -LiteralPath $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}
if (Test-Path -LiteralPath $hashPath) {
    Remove-Item -LiteralPath $hashPath -Force
}

Push-Location $repoRoot
try {
    & dotnet publish 'src\Unfold\Unfold.csproj' `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        "-p:Version=$Version" `
        -o 'dist\Unfold-win-x64'

    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE."
    }
}
finally {
    Pop-Location
}

if (-not (Test-Path -LiteralPath $exePath)) {
    throw "Expected executable not found at '$exePath'."
}

$pdbFiles = @(Get-ChildItem -LiteralPath $publishDir -Filter '*.pdb' -Recurse -File)
foreach ($pdb in $pdbFiles) {
    Remove-Item -LiteralPath $pdb.FullName -Force
}

Compress-Archive -Path (Join-Path $publishDir '*') -DestinationPath $zipPath -CompressionLevel Optimal -Force

$sha256 = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
"$sha256  Unfold-win-x64.zip" | Set-Content -LiteralPath $hashPath -Encoding ASCII

$exeBytes = (Get-Item -LiteralPath $exePath).Length
$zipBytes = (Get-Item -LiteralPath $zipPath).Length
$exeMb = [Math]::Round($exeBytes / 1MB, 2)
$zipMb = [Math]::Round($zipBytes / 1MB, 2)

Write-Host ''
Write-Host "Release package ready (version $Version):"
Write-Host "  EXE       : $exePath ($exeBytes bytes / $exeMb MB)"
Write-Host "  ZIP       : $zipPath ($zipBytes bytes / $zipMb MB)"
Write-Host "  SHA256    : $sha256"
Write-Host "  HASH FILE : $hashPath"
