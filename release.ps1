# Builds a Jellyshare release for the plugin repository.
#
#   .\release.ps1 -Version 0.2.0 -Changelog "Friends of friends"
#
# Sets the version, builds, zips the plugin into dist\, and adds the version to manifest.json.
# It publishes nothing: the printed commands upload the zip as a GitHub release and push the
# manifest. Friends add the manifest's address under Dashboard -> Plugins -> Repositories.
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$Changelog = "",
    [string]$Repo = "tastycorn-coding/jellyshare",
    [string]$TargetAbi = "12.4.0.0"
)

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Version must look like 1.2.3" }
$assemblyVersion = "$Version.0"
$guid = "021fc646-f5ff-40e0-8ae5-47244aeee83b"
$name = "Jellyshare"

# 1. Version in the project.
$csproj = "Jellyshare\Jellyshare.csproj"
$xml = Get-Content $csproj -Raw
$xml = $xml -replace '<AssemblyVersion>[^<]*</AssemblyVersion>', "<AssemblyVersion>$assemblyVersion</AssemblyVersion>"
$xml = $xml -replace '<FileVersion>[^<]*</FileVersion>', "<FileVersion>$assemblyVersion</FileVersion>"
[System.IO.File]::WriteAllText((Resolve-Path $csproj), $xml)

# 2. Build.
dotnet build $csproj -c Release
if ($LASTEXITCODE -ne 0) { throw "Build failed" }

# 3. Zip: the plugin DLL plus meta.json (Jellyfin reads it for manual installs too).
$timestamp = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
$stage = Join-Path $env:TEMP "jellyshare-release-$Version"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory $stage | Out-Null
Copy-Item "Jellyshare\bin\Release\net10.0\Jellyfin.Plugin.Jellyshare.dll" $stage

$meta = [ordered]@{
    category    = "General"
    changelog   = $Changelog
    description = "Watch friends' Jellyfin libraries from your own server."
    guid        = $guid
    name        = $name
    overview    = "Bring friends' movies and shows into your Jellyfin library."
    owner       = $Repo.Split('/')[0]
    targetAbi   = $TargetAbi
    timestamp   = $timestamp
    version     = $assemblyVersion
}
[System.IO.File]::WriteAllText((Join-Path $stage "meta.json"), ($meta | ConvertTo-Json))

New-Item -ItemType Directory -Force dist | Out-Null
$zipName = "jellyshare_$assemblyVersion.zip"
$zip = Join-Path (Resolve-Path dist) $zipName
if (Test-Path $zip) { Remove-Item $zip }
Compress-Archive -Path (Join-Path $stage "*") -DestinationPath $zip
Remove-Item $stage -Recurse -Force

$checksum = (Get-FileHash $zip -Algorithm MD5).Hash.ToLowerInvariant()

# 4. Manifest: newest version first; re-running a version replaces it.
$sourceUrl = "https://github.com/$Repo/releases/download/v$Version/$zipName"
$entry = [pscustomobject][ordered]@{
    version   = $assemblyVersion
    changelog = $Changelog
    targetAbi = $TargetAbi
    sourceUrl = $sourceUrl
    checksum  = $checksum
    timestamp = $timestamp
}

$versions = @()
if (Test-Path manifest.json) {
    $existing = @(Get-Content manifest.json -Raw | ConvertFrom-Json)
    $plugin = $existing | Where-Object { $_.guid -eq $guid } | Select-Object -First 1
    if ($plugin) { $versions = @($plugin.versions | Where-Object { $_.version -ne $assemblyVersion }) }
}

$manifestPlugin = [pscustomobject][ordered]@{
    guid        = $guid
    name        = $name
    description = $meta.description
    overview    = $meta.overview
    owner       = $meta.owner
    category    = $meta.category
    imageUrl    = "https://raw.githubusercontent.com/$Repo/main/images/logo.jpg"
    versions    = @($entry) + $versions
}
[System.IO.File]::WriteAllText((Join-Path $PSScriptRoot "manifest.json"), (ConvertTo-Json -InputObject @($manifestPlugin) -Depth 5))

Write-Host ""
Write-Host "Built $zip"
Write-Host "MD5   $checksum"
Write-Host ""
Write-Host "To publish:"
Write-Host "  git add manifest.json Jellyshare/Jellyshare.csproj; git commit -m `"Release $Version`"; git push"
Write-Host "  gh release create v$Version `"$zip`" --repo $Repo --title `"Jellyshare $Version`" --notes `"$Changelog`""
Write-Host ""
Write-Host "Repository address for friends:"
Write-Host "  https://raw.githubusercontent.com/$Repo/main/manifest.json"
