# Builds a self-contained single-folder Windows x64 release of WARNO Studio (no .NET install required).
# Publishes only src/WarnoStudio.App; the projects under tests/ are never included in the release.
param(
    [string]$OutputDir = "$PSScriptRoot\publish\WARNO-Studio-win-x64"
)

$ErrorActionPreference = "Stop"

Write-Host "Publishing WARNO Studio (self-contained win-x64)..." -ForegroundColor Yellow
dotnet publish "$PSScriptRoot\src\WarnoStudio.App\WarnoStudio.App.csproj" `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=false `
    -o $OutputDir

$zipPath = "$PSScriptRoot\publish\WARNO-Studio-win-x64.zip"
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Compress-Archive -Path "$OutputDir\*" -DestinationPath $zipPath

Write-Host "Release built: $zipPath" -ForegroundColor Green
