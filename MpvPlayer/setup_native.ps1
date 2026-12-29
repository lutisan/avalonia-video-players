$ErrorActionPreference = "Stop"

$ProjectDir = Join-Path $PSScriptRoot "MpvPlayer"
$TempDir = Join-Path $PSScriptRoot "temp_download"
$ArchiveFile = Join-Path $TempDir "mpv-dev.7z"

if (-not (Test-Path $TempDir)) {
    New-Item -ItemType Directory -Path $TempDir -Force | Out-Null
}

Write-Host "Fetching latest release information from zhongfly/mpv-winbuild..."
$release = Invoke-RestMethod -Uri "https://api.github.com/repos/zhongfly/mpv-winbuild/releases/latest"
$asset = $release.assets | Where-Object { $_.name -like "mpv-dev-x86_64-v3-*.7z" } | Select-Object -First 1

if ($null -eq $asset) {
    Write-Host "v3 optimized build not found, falling back to generic x86_64 build..."
    $asset = $release.assets | Where-Object { $_.name -like "mpv-dev-x86_64-*.7z" } | Select-Object -First 1
}

if ($null -eq $asset) {
    throw "Could not find any suitable mpv-dev-x86_64 asset in the latest release."
}

$downloadUrl = $asset.browser_download_url
$fileName = $asset.name
Write-Host "Downloading $fileName from $downloadUrl..."
Invoke-WebRequest -Uri $downloadUrl -OutFile $ArchiveFile

Write-Host "Extracting archive using tar.exe..."
$ExtractPath = Join-Path $TempDir "extracted"
if (-not (Test-Path $ExtractPath)) {
    New-Item -ItemType Directory -Path $ExtractPath -Force | Out-Null
}

# tar -xf on Windows system32 supports extracting 7z archives
tar -xf $ArchiveFile -C $ExtractPath

Write-Host "Searching for DLL files..."
$dllFiles = Get-ChildItem -Path $ExtractPath -Recurse -Filter "*.dll"

if ($dllFiles.Count -eq 0) {
    throw "No DLL found in the extracted files."
}

# Copy all found DLLs to the project folder
foreach ($dll in $dllFiles) {
    $dest = Join-Path $ProjectDir $dll.Name
    Write-Host "Copying $($dll.FullName) to $dest"
    Copy-Item -Path $dll.FullName -Destination $dest -Force
}

# Clean up temp directory
Write-Host "Cleaning up temp files..."
Remove-Item -Path $TempDir -Recurse -Force

Write-Host "Native libmpv setup complete!"
