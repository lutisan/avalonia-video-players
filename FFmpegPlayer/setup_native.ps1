$ErrorActionPreference = "Stop"

$ProjectDir = Join-Path $PSScriptRoot "FFmpegPlayer"
$TempDir = Join-Path $PSScriptRoot "temp_download"
$ArchiveFile = Join-Path $TempDir "ffmpeg-shared.7z"

if (-not (Test-Path $TempDir)) {
    New-Item -ItemType Directory -Path $TempDir -Force | Out-Null
}

# Pinned: FFmpeg.AutoGen 8.1 needs the FFmpeg 8.x libraries (avcodec-62 etc.), a newer major version does not load.
$downloadUrl = "https://github.com/GyanD/codexffmpeg/releases/download/8.1.1/ffmpeg-8.1.1-full_build-shared.7z"
Write-Host "Downloading FFmpeg shared build from $downloadUrl..."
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

Write-Host "Native FFmpeg setup complete!"
