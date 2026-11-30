# Builds the mod and refreshes the package/ folder (what gets published to Thunderstore),
# then builds the upload-ready zips:
#   bin/1-UPLOAD-FIRST_NetworkingRefreshed-<version>.zip   the mod (its own page)
#   bin/2-UPLOAD-SECOND_RevivalSync-redirect-<version>.zip the old name's redirect package
#                                                          (no code, depends on the mod)
# Upload NetworkingRefreshed FIRST: Thunderstore refuses a package whose dependency does not
# exist yet.
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

dotnet build RevivalSync.csproj -c Release
if ($LASTEXITCODE -ne 0) { throw "build failed" }

$dll = "$PSScriptRoot\bin\Release\NetworkingRefreshed.dll"
New-Item -ItemType Directory -Force "$PSScriptRoot\package" | Out-Null
# the DLL was RevivalSync.dll up to 1.8.3; never ship both
if (Test-Path "$PSScriptRoot\package\RevivalSync.dll") { Remove-Item "$PSScriptRoot\package\RevivalSync.dll" -Force }
Copy-Item $dll "$PSScriptRoot\package\NetworkingRefreshed.dll" -Force
Copy-Item "$PSScriptRoot\CHANGELOG.md" "$PSScriptRoot\package\CHANGELOG.md" -Force
Write-Output "package/ refreshed"

$version = (Get-Content "$PSScriptRoot\manifest.json" -Raw | ConvertFrom-Json).version_number

function New-UploadZip($fileName, [string[]]$files) {
    $staging = "$PSScriptRoot\bin\zip-staging"
    if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
    New-Item -ItemType Directory -Force $staging | Out-Null
    Copy-Item $files $staging -Force
    # the file name only labels the zip for whoever uploads it; Thunderstore takes the
    # package name from manifest.json inside
    $zip = "$PSScriptRoot\bin\$fileName"
    if (Test-Path $zip) { Remove-Item $zip -Force }
    Compress-Archive -Path "$staging\*" -DestinationPath $zip
    Remove-Item $staging -Recurse -Force
    Write-Output "upload-ready zip: $zip"
}

# the mod (MANUAL upload on thunderstore.io: Develop > Upload Package)
New-UploadZip "1-UPLOAD-FIRST_NetworkingRefreshed-$version.zip" @($dll, "$PSScriptRoot\README.md", "$PSScriptRoot\CHANGELOG.md", "$PSScriptRoot\manifest.json", "$PSScriptRoot\icon.png")

# the redirect: same version number, its manifest depends on this exact NetworkingRefreshed
$redirect = "$PSScriptRoot\redirect-RevivalSync"
$rm = Get-Content "$redirect\manifest.json" -Raw | ConvertFrom-Json
if ($rm.version_number -ne $version) {
    # the redirect only needs re-uploading when it changes; the live one keeps installing
    # NetworkingRefreshed and mod managers then offer its newer versions as normal updates
    Write-Output "redirect-RevivalSync stays at $($rm.version_number) (already live) - no redirect zip this time"
} elseif (-not ($rm.dependencies -contains "Revival-NetworkingRefreshed-$version")) {
    throw "redirect-RevivalSync/manifest.json $version must depend on Revival-NetworkingRefreshed-$version"
} else {
    New-UploadZip "2-UPLOAD-SECOND_RevivalSync-redirect-$version.zip" @("$redirect\manifest.json", "$redirect\README.md", "$PSScriptRoot\icon.png")
}
