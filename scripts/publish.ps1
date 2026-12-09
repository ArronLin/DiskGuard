#Requires -Version 5.1
param(
    [string]$Configuration = "Release",
    [string]$OutputDir = "publish",
    [switch]$SelfContained,
    [switch]$SkipSelfTest
)

[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$csproj = Join-Path $repoRoot "DiskGuard.csproj"
$outPath = Join-Path $repoRoot $OutputDir

Write-Host "=== Publishing DiskGuard ($Configuration) -> $outPath ===" -ForegroundColor Cyan

$publishArgs = @(
    "publish", $csproj,
    "-c", $Configuration,
    "-o", $outPath,
    "--nologo"
)
if ($SelfContained) {
    $publishArgs += @("-r", "win-x64", "--self-contained", "true", "-p:PublishSingleFile=true")
} else {
    $publishArgs += "--no-self-contained"
}

& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

$exe = Join-Path $outPath "DiskGuard.exe"
if (-not (Test-Path $exe)) { throw "Published executable not found: $exe" }

if (-not $SkipSelfTest) {
    Write-Host "=== Running Read-Only SelfTest (--selftest) ===" -ForegroundColor Cyan
    $p = Start-Process -FilePath $exe -ArgumentList "--selftest" -Wait -PassThru
    if ($p.ExitCode -ne 0) { throw "SelfTest failed with exit code $($p.ExitCode)" }
    Write-Host "SelfTest PASSED (ExitCode=0)." -ForegroundColor Green
}

Write-Host "=== Done! Executable: $exe ===" -ForegroundColor Green
