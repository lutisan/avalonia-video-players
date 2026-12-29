$ErrorActionPreference = "Stop"

$ProjectDir = Join-Path $PSScriptRoot "MpvPlayer"
$TempDir = Join-Path $PSScriptRoot "temp_download"
$ArchiveFile = Join-Path $TempDir "libmpv.zip"

if (-not (Test-Path $TempDir)) {
    New-Item -ItemType Directory -Path $TempDir -Force | Out-Null
}

# Pinned: official mpv release. Unlike the daily builds of other projects, it stays available,
# and it also runs on processors without AVX2.
$downloadUrl = "https://github.com/mpv-player/mpv/releases/download/v0.42.0/libmpv-v0.42.0-x86_64-w64-mingw32-gpl.zip"
Write-Host "Downloading libmpv from $downloadUrl..."
Invoke-WebRequest -Uri $downloadUrl -OutFile $ArchiveFile

Write-Host "Extracting archive..."
$ExtractPath = Join-Path $TempDir "extracted"
if (-not (Test-Path $ExtractPath)) {
    New-Item -ItemType Directory -Path $ExtractPath -Force | Out-Null
}

Expand-Archive -Path $ArchiveFile -DestinationPath $ExtractPath -Force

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
