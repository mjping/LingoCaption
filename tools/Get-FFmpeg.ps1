$ErrorActionPreference = "Stop"

$archiveName = "ffmpeg-n9.0.1-11-ge47273f4d9-win64-lgpl-shared-9.0.zip"
$archiveUrl = "https://github.com/BtbN/FFmpeg-Builds/releases/download/autobuild-2026-08-29-13-12/$archiveName"
$expectedSha256 = "e452726c9282e9d8b640dd29f012db91bf6133b490b5490a37e8b0a4d3ec7ae9"
$licenseUrl = "https://raw.githubusercontent.com/FFmpeg/FFmpeg/e47273f4d9/COPYING.LGPLv3"
$expectedLicenseSha256 = "da7eabb7bafdf7d3ae5e9f223aa5bdc1eece45ac569dc21b3b037520b4464768"
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$destination = Join-Path $repositoryRoot "src\LingoCaption\ffmpeg"
$temporaryRoot = Join-Path ([IO.Path]::GetTempPath()) ("LingoCaption-FFmpeg-" + [Guid]::NewGuid().ToString("N"))
$archivePath = Join-Path $temporaryRoot $archiveName
$licensePath = Join-Path $temporaryRoot "COPYING.LGPLv3"
$extractPath = Join-Path $temporaryRoot "extract"

try {
    New-Item -ItemType Directory -Path $temporaryRoot | Out-Null
    Invoke-WebRequest -Uri $archiveUrl -OutFile $archivePath

    $actualSha256 = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualSha256 -ne $expectedSha256) {
        throw "FFmpeg 下载文件校验失败。期望 $expectedSha256，实际 $actualSha256。"
    }

    Invoke-WebRequest -Uri $licenseUrl -OutFile $licensePath
    $actualLicenseSha256 = (Get-FileHash -LiteralPath $licensePath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualLicenseSha256 -ne $expectedLicenseSha256) {
        throw "FFmpeg 许可证文件校验失败。期望 $expectedLicenseSha256，实际 $actualLicenseSha256。"
    }

    Expand-Archive -LiteralPath $archivePath -DestinationPath $extractPath
    $ffmpegExecutable = Get-ChildItem -LiteralPath $extractPath -Filter "ffmpeg.exe" -Recurse |
        Select-Object -First 1
    if ($null -eq $ffmpegExecutable) {
        throw "FFmpeg 压缩包中缺少 ffmpeg.exe。"
    }

    $binaryDirectory = $ffmpegExecutable.Directory.FullName
    if (Test-Path -LiteralPath $destination) {
        Remove-Item -LiteralPath $destination -Recurse -Force
    }
    New-Item -ItemType Directory -Path $destination | Out-Null
    Copy-Item -LiteralPath (Join-Path $binaryDirectory "ffmpeg.exe") -Destination $destination
    Copy-Item -LiteralPath (Join-Path $binaryDirectory "ffprobe.exe") -Destination $destination
    Get-ChildItem -LiteralPath $binaryDirectory -Filter "*.dll" |
        Copy-Item -Destination $destination
    Copy-Item -LiteralPath (Join-Path $repositoryRoot "THIRD-PARTY-NOTICES\FFmpeg.txt") `
        -Destination (Join-Path $destination "FFmpeg-NOTICE.txt")
    Copy-Item -LiteralPath $licensePath -Destination (Join-Path $destination "COPYING.LGPLv3")

    Write-Host "FFmpeg 已安装到 $destination"
}
finally {
    if (Test-Path -LiteralPath $temporaryRoot) {
        Remove-Item -LiteralPath $temporaryRoot -Recurse -Force
    }
}
