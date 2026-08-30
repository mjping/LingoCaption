param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\src\LingoCaption\Assets')
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

function New-RoundedRectanglePath {
    param(
        [System.Drawing.RectangleF]$Rectangle,
        [float]$Radius
    )

    $diameter = $Radius * 2
    $path = [System.Drawing.Drawing2D.GraphicsPath]::new()
    $path.AddArc($Rectangle.Left, $Rectangle.Top, $diameter, $diameter, 180, 90)
    $path.AddArc($Rectangle.Right - $diameter, $Rectangle.Top, $diameter, $diameter, 270, 90)
    $path.AddArc($Rectangle.Right - $diameter, $Rectangle.Bottom - $diameter, $diameter, $diameter, 0, 90)
    $path.AddArc($Rectangle.Left, $Rectangle.Bottom - $diameter, $diameter, $diameter, 90, 90)
    $path.CloseFigure()
    return $path
}

function New-IconBitmap {
    param([int]$Size)

    $bitmap = [System.Drawing.Bitmap]::new(
        $Size,
        $Size,
        [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)

    try {
        $graphics.Clear([System.Drawing.Color]::Transparent)
        $graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $graphics.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $graphics.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality

        $margin = [float]($Size * 0.055)
        $tileRectangle = [System.Drawing.RectangleF]::new(
            $margin,
            $margin,
            [float]($Size - 2 * $margin),
            [float]($Size - 2 * $margin))
        $tilePath = New-RoundedRectanglePath $tileRectangle ([float]($Size * 0.22))
        $tileBrush = [System.Drawing.Drawing2D.LinearGradientBrush]::new(
            $tileRectangle,
            [System.Drawing.ColorTranslator]::FromHtml('#263451'),
            [System.Drawing.ColorTranslator]::FromHtml('#101722'),
            52.0)

        try {
            $graphics.FillPath($tileBrush, $tilePath)
            $borderPen = [System.Drawing.Pen]::new(
                [System.Drawing.Color]::FromArgb(72, 154, 173, 255),
                [float][Math]::Max(1, $Size * 0.012))
            try {
                $graphics.DrawPath($borderPen, $tilePath)
            }
            finally {
                $borderPen.Dispose()
            }
        }
        finally {
            $tileBrush.Dispose()
            $tilePath.Dispose()
        }

        $bubbleRectangle = [System.Drawing.RectangleF]::new(
            [float]($Size * 0.17),
            [float]($Size * 0.18),
            [float]($Size * 0.66),
            [float]($Size * 0.50))
        $bubblePath = New-RoundedRectanglePath $bubbleRectangle ([float]($Size * 0.13))
        $bubbleBrush = [System.Drawing.Drawing2D.LinearGradientBrush]::new(
            $bubbleRectangle,
            [System.Drawing.ColorTranslator]::FromHtml('#7EE7F2'),
            [System.Drawing.ColorTranslator]::FromHtml('#6578F1'),
            28.0)
        $tail = [System.Drawing.PointF[]]@(
            [System.Drawing.PointF]::new([float]($Size * 0.27), [float]($Size * 0.62)),
            [System.Drawing.PointF]::new([float]($Size * 0.22), [float]($Size * 0.78)),
            [System.Drawing.PointF]::new([float]($Size * 0.41), [float]($Size * 0.66)))

        try {
            $graphics.FillPolygon($bubbleBrush, $tail)
            $graphics.FillPath($bubbleBrush, $bubblePath)
        }
        finally {
            $bubbleBrush.Dispose()
            $bubblePath.Dispose()
        }

        $waveformBars = @(
            @{ X = 0.285; Y = 0.385; Height = 0.10 },
            @{ X = 0.365; Y = 0.335; Height = 0.20 },
            @{ X = 0.445; Y = 0.285; Height = 0.30 },
            @{ X = 0.525; Y = 0.325; Height = 0.22 },
            @{ X = 0.605; Y = 0.375; Height = 0.12 },
            @{ X = 0.685; Y = 0.405; Height = 0.06 }
        )
        $waveformBrush = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::White)

        try {
            foreach ($bar in $waveformBars) {
                $barWidth = [float]($Size * 0.052)
                $barRectangle = [System.Drawing.RectangleF]::new(
                    [float]($Size * $bar.X),
                    [float]($Size * $bar.Y),
                    $barWidth,
                    [float]($Size * $bar.Height))
                $barPath = New-RoundedRectanglePath $barRectangle ([float]($barWidth / 2))
                try {
                    $graphics.FillPath($waveformBrush, $barPath)
                }
                finally {
                    $barPath.Dispose()
                }
            }
        }
        finally {
            $waveformBrush.Dispose()
        }

        $liveDotRectangle = [System.Drawing.RectangleF]::new(
            [float]($Size * 0.69),
            [float]($Size * 0.69),
            [float]($Size * 0.14),
            [float]($Size * 0.14))
        $liveDotBrush = [System.Drawing.SolidBrush]::new(
            [System.Drawing.ColorTranslator]::FromHtml('#56E3AE'))
        $liveDotBorder = [System.Drawing.Pen]::new(
            [System.Drawing.ColorTranslator]::FromHtml('#18243A'),
            [float][Math]::Max(1, $Size * 0.018))

        try {
            $graphics.FillEllipse($liveDotBrush, $liveDotRectangle)
            $graphics.DrawEllipse($liveDotBorder, $liveDotRectangle)
        }
        finally {
            $liveDotBrush.Dispose()
            $liveDotBorder.Dispose()
        }
    }
    finally {
        $graphics.Dispose()
    }

    return $bitmap
}

$resolvedOutputDirectory = [System.IO.Path]::GetFullPath($OutputDirectory)
[System.IO.Directory]::CreateDirectory($resolvedOutputDirectory) | Out-Null
$iconPath = Join-Path $resolvedOutputDirectory 'LingoCaption.ico'
$previewPath = Join-Path $resolvedOutputDirectory 'LingoCaption.png'
$sizes = @(16, 20, 24, 32, 40, 48, 64, 128, 256)
$frames = [System.Collections.Generic.List[object]]::new()

try {
    foreach ($size in $sizes) {
        $bitmap = New-IconBitmap $size
        $stream = [System.IO.MemoryStream]::new()
        try {
            $bitmap.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
            $frames.Add([pscustomobject]@{
                Size = $size
                Bytes = $stream.ToArray()
            })
        }
        finally {
            $stream.Dispose()
            $bitmap.Dispose()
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

    $previewBitmap = New-IconBitmap 512
    try {
        $previewBitmap.Save($previewPath, [System.Drawing.Imaging.ImageFormat]::Png)
    }
    finally {
        $previewBitmap.Dispose()
    }
}
finally {
    foreach ($frame in $frames) {
        $frame.Bytes = $null
    }
}

Write-Host "Generated $iconPath"
Write-Host "Generated $previewPath"
