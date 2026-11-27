<#
.SYNOPSIS
    Builds Ferry as one self-contained Ferry.exe that runs on any Windows 10/11 PC
    without installing .NET.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File build/publish.ps1
    powershell -ExecutionPolicy Bypass -File build/publish.ps1 -Runtime win-arm64 -SkipTests
#>
param(
    [ValidateSet("win-x64", "win-arm64")]
    [string]$Runtime = "win-x64",
    [string]$Output = "artifacts/publish",
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
Set-Location (Split-Path $PSScriptRoot -Parent)

if (-not $SkipTests) {
    Write-Host "Running tests..." -ForegroundColor Cyan
    dotnet test tests/Ferry.Tests -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw "Tests failed; not publishing." }
}

$target = Join-Path $Output $Runtime
Write-Host "Publishing Ferry for $Runtime..." -ForegroundColor Cyan
dotnet publish src/Ferry.App -c Release -r $Runtime --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none `
    -o $target --nologo
if ($LASTEXITCODE -ne 0) { throw "Publish failed." }

$exe = Get-Item (Join-Path $target "Ferry.exe")
$hash = (Get-FileHash $exe.FullName -Algorithm SHA256).Hash
Set-Content -Path (Join-Path $target "Ferry.exe.sha256") -Value "$hash  Ferry.exe" -Encoding ascii
Write-Host ""
Write-Host ("Built {0} ({1:N1} MB)" -f $exe.FullName, ($exe.Length / 1MB)) -ForegroundColor Green
Write-Host "SHA-256 $hash"
