#Requires -Version 5.1
param(
    [string]$Version = "1.0.0",
    [string]$Configuration = "Release",
    [string]$OutputDir = "publish",
    [switch]$SelfContained,
    [switch]$BuildInstaller,
    [switch]$SkipSelfTest
)

[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$csproj = Join-Path $repoRoot "DiskGuard.csproj"
$outPath = Join-Path $repoRoot $OutputDir

if ($BuildInstaller) { $SelfContained = $true }

Write-Host "=== Publishing DiskGuard v$Version ($Configuration) -> $outPath ===" -ForegroundColor Cyan

$publishArgs = @(
    "publish", $csproj,
    "-c", $Configuration,
    "-p:Version=$Version",
    "-p:DebugType=none",
    "-p:DebugSymbols=false",
    "-o", $outPath,
    "--nologo"
)
if ($SelfContained) {
    $publishArgs += @("-r", "win-x64", "--self-contained", "true")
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

if ($BuildInstaller) {
    $iscc = @(
        (Get-Command ISCC.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source),
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "C:\Program Files\Inno Setup 6\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
    ) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1

    if (-not $iscc) {
        throw "未找到 Inno Setup 6 (ISCC.exe)。请先安装 Inno Setup 6 或通过 GitHub Actions Release 工作流自动构建安装包。"
    }

    $releaseDir = Join-Path $repoRoot "release"
    New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null
    $issPath = Join-Path $repoRoot "installer\DiskGuard.iss"
    $innoDir = Split-Path -Parent $iscc
    $zhIsl = Join-Path $innoDir "Languages\ChineseSimplified.isl"

    $isccArgs = @(
        "/DAppVersion=$Version",
        "/DPublishDir=$outPath",
        "/DOutputDir=$releaseDir"
    )
    if (Test-Path $zhIsl) { $isccArgs += "/DHasZhCN" }
    $isccArgs += $issPath

    Write-Host "=== Building Windows Installer via Inno Setup 6 ===" -ForegroundColor Cyan
    & $iscc @isccArgs
    if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit code $LASTEXITCODE" }
    Write-Host "=== Installer created in $releaseDir ===" -ForegroundColor Green
}

Write-Host "=== Done! Executable: $exe ===" -ForegroundColor Green
