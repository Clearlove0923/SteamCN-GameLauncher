[CmdletBinding()]
param([Parameter(Mandatory)][string]$OutputDirectory)

$ErrorActionPreference = 'Stop'
$version = '9.1'
$name = "ffmpeg-$version-essentials_build"
$archiveHash = 'B9BBBB3ACECE000CBEEC994F856649354E52C773807841E78908374B24D658FD'
$binaryHash = 'ED8F66CB877087A96F5BBB40A2944F0E764F2AD8870D5CB647360D912E62BC07'
$url = "https://github.com/GyanD/codexffmpeg/releases/download/$version/$name.zip"
$cache = Join-Path (Split-Path -Parent $PSScriptRoot) '.build\downloads'
$archive = Join-Path $cache "$name.zip"
$toolsDir = Join-Path ([IO.Path]::GetFullPath($OutputDirectory)) 'tools'
$exe = Join-Path $toolsDir 'ffmpeg.exe'

function Test-FFmpegHash([string]$Path, [string]$Expected) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $false }
    $stream = [IO.File]::OpenRead($Path)
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        return [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') -eq $Expected
    }
    finally {
        $sha.Dispose()
        $stream.Dispose()
    }
}

if (-not (Test-FFmpegHash $exe $binaryHash)) {
    $id = [Guid]::NewGuid().ToString('N')
    if (-not (Test-FFmpegHash $archive $archiveHash)) {
        New-Item -ItemType Directory -Path $cache -Force | Out-Null
        $download = "$archive.$id.part"
        try {
            & curl.exe -fsSL --proto '=https' --retry 2 --connect-timeout 20 --max-time 600 -o $download $url
            if ($LASTEXITCODE -ne 0 -or -not (Test-FFmpegHash $download $archiveHash)) {
                throw "FFmpeg $version download or archive SHA-256 verification failed."
            }
            Move-Item -LiteralPath $download -Destination $archive -Force
        }
        finally {
            if (Test-Path -LiteralPath $download) { Remove-Item -LiteralPath $download -Force }
        }
    }

    New-Item -ItemType Directory -Path $toolsDir -Force | Out-Null
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $staged = "$exe.$id.tmp"
    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        $entry = $zip.GetEntry("$name/bin/ffmpeg.exe")
        if (-not $entry) { throw 'FFmpeg executable missing from archive.' }
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $staged)
        if (-not (Test-FFmpegHash $staged $binaryHash)) { throw 'FFmpeg binary SHA-256 mismatch.' }
        Move-Item -LiteralPath $staged -Destination $exe -Force
    }
    finally {
        $zip.Dispose()
        if (Test-Path -LiteralPath $staged) { Remove-Item -LiteralPath $staged -Force }
    }
}

$banner = & $exe -version
if ($LASTEXITCODE -ne 0 -or $banner[0] -notlike "ffmpeg version $version-essentials_build-*") {
    throw "Expected FFmpeg $version Essentials."
}
Write-Output "Verified FFmpeg $version x64: $exe"

# Incremental outputs may still contain the old imageio-ffmpeg 0.6.0 binary.
$legacy = Join-Path $OutputDirectory 'python-runtime\Lib\site-packages\imageio_ffmpeg\binaries\ffmpeg-win-x86_64-v7.1.exe'
if (Test-FFmpegHash $legacy '2CE797A0F88D7F067180338FB227F7B1928EA727BD9A4D7A1D022F7C52AF71A3') {
    Remove-Item -LiteralPath $legacy -Force
}
