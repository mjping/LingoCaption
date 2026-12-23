using namespace System.Windows.Media
using namespace System.Windows.Media.Imaging

param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\src\LingoCaption\Assets')
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, WindowsBase

# Draw the tile and the two caption bubbles on a 64-unit grid.
$tile = [Geometry]::Parse('
    M 32,2 C 19,2 13,2 7.5,7.5 C 2,13 2,19 2,32
    C 2,45 2,51 7.5,56.5 C 13,62 19,62 32,62
    C 45,62 51,62 56.5,56.5 C 62,51 62,45 62,32
    C 62,19 62,13 56.5,7.5 C 51,2 45,2 32,2 Z')
$captions = [Geometry]::Parse('
    M 17,15 H 41 A 6,6 0 0 1 41,27 H 28 L 19,33 Q 17,34.5 17,32 V 27 A 6,6 0 0 1 17,15 Z
    M 30,33 H 47 A 6,6 0 0 1 47,45 V 50 Q 47,52.5 45,51 L 36,45 H 30 A 6,6 0 0 1 30,33 Z')
$tileBrush = [SolidColorBrush]::new([Color]::FromRgb(32, 32, 32))

function New-IconPng {
    param([int]$Size)

    $visual = [DrawingVisual]::new()
    $drawing = $visual.RenderOpen()
    try {
        $drawing.PushTransform([ScaleTransform]::new($Size / 64, $Size / 64))
        $drawing.DrawGeometry($tileBrush, $null, $tile)
        $drawing.DrawGeometry([Brushes]::White, $null, $captions)
        $drawing.Pop()
    }
    finally {
        $drawing.Close()
    }

    $bitmap = [RenderTargetBitmap]::new($Size, $Size, 96, 96, [PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $encoder = [PngBitmapEncoder]::new()
    $encoder.Frames.Add([BitmapFrame]::Create($bitmap))
    $stream = [System.IO.MemoryStream]::new()
    try {
        $encoder.Save($stream)
        return ,$stream.ToArray()
    }
    finally {
        $stream.Dispose()
    }
}

$resolvedOutputDirectory = [System.IO.Path]::GetFullPath($OutputDirectory)
[System.IO.Directory]::CreateDirectory($resolvedOutputDirectory) | Out-Null
$iconPath = Join-Path $resolvedOutputDirectory 'LingoCaption.ico'
$previewPath = Join-Path $resolvedOutputDirectory 'LingoCaption.png'
$sizes = @(16, 20, 24, 32, 40, 48, 64, 128, 256)
$frames = foreach ($size in $sizes) {
    [pscustomobject]@{
        Size = $size
        Bytes = New-IconPng $size
    }
}

$fileStream = [System.IO.File]::Create($iconPath)
$writer = [System.IO.BinaryWriter]::new($fileStream)
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$frames.Count)

    $offset = 6 + (16 * $frames.Count)
    foreach ($frame in $frames) {
        $dimension = if ($frame.Size -eq 256) { 0 } else { $frame.Size }
        $writer.Write([byte]$dimension)
        $writer.Write([byte]$dimension)
        $writer.Write([byte]0)
        $writer.Write([byte]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$frame.Bytes.Length)
        $writer.Write([uint32]$offset)
        $offset += $frame.Bytes.Length
    }

    foreach ($frame in $frames) {
        $writer.Write($frame.Bytes)
    }
}
finally {
    $writer.Dispose()
}

[System.IO.File]::WriteAllBytes($previewPath, (New-IconPng 512))

Write-Host "Generated $iconPath"
Write-Host "Generated $previewPath"
