# One-click release packager for FolderLens
param(
    [string]$Version = "1.0.0"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$proj = Join-Path $root "FolderHintOverlay.csproj"
$dist = Join-Path $root "dist"
$scOut = Join-Path $dist "_stage_sc"
$fdOut = Join-Path $dist "_stage_fd"

Remove-Item -Recurse -Force $dist -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path $dist | Out-Null

Write-Host "==> Publishing self-contained single-file win-x64 exe..." -ForegroundColor Cyan
dotnet publish $proj -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:DebugSymbols=false -o $scOut

Copy-Item (Join-Path $scOut "FolderHintOverlay.exe") (Join-Path $dist "FolderLens_v${Version}_免环境单文件版.exe") -Force

Write-Host "==> Publishing framework-dependent tiny single-file win-x64 exe..." -ForegroundColor Cyan
dotnet publish $proj -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true -p:DebugType=none -p:DebugSymbols=false -o $fdOut

Copy-Item (Join-Path $fdOut "FolderHintOverlay.exe") (Join-Path $dist "FolderLens_v${Version}_轻量版_需NET8.exe") -Force

Remove-Item -Recurse -Force $scOut, $fdOut -ErrorAction SilentlyContinue

Write-Host "`nDone! Output files in $dist`:" -ForegroundColor Green
Get-ChildItem $dist | Select-Object Name, @{N='SizeMB';E={[math]::Round($_.Length/1MB,2)}} | Format-Table -AutoSize
