# Builds Jellyshare and copies it into the local Jellyfin server's plugins folder.
# Restart Jellyfin afterwards to load it.
param(
    [string]$PluginsDir = "C:\ProgramData\Jellyfin\Server\plugins"
)

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

dotnet build Jellyshare\Jellyshare.csproj -c Release
if ($LASTEXITCODE -ne 0) { throw "Build failed" }

$target = Join-Path $PluginsDir "Jellyshare_0.1.0.0"
New-Item -ItemType Directory -Force -Path $target | Out-Null
Copy-Item "Jellyshare\bin\Release\net9.0\Jellyfin.Plugin.Jellyshare.dll" $target -Force

Write-Host "Installed to $target. Restart Jellyfin to load the plugin."
