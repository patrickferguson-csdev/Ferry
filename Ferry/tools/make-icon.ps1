<#
.SYNOPSIS
    Renders the Ferry logo into a multi-size Windows icon (.ico) and a 256 px PNG.

.DESCRIPTION
    The mark is a rounded tile with a blue-to-teal gradient and two opposing arrows,
    drawn from the same geometry as the in-app vector logo (Themes/Controls.xaml).
    Run from the repository root:  powershell -File tools/make-icon.ps1
#>
param(
    [string]$IconPath = "src/Ferry.App/Assets/Ferry.ico",
    [string]$PngPath = "assets/ferry-256.png"
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing

function New-LogoBitmap([int]$size) {
    $bitmap = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bitmap)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    $s = $size / 32.0
    # Rounded tile (radius 7.5 of 32), inset half a pixel at small sizes to keep edges crisp.
    $inset = if ($size -le 24) { 0 } else { 0.5 }
    $r = 7.5 * $s
    $w = $size - 2 * $inset
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc($inset, $inset, 2 * $r, 2 * $r, 180, 90)
    $path.AddArc($inset + $w - 2 * $r, $inset, 2 * $r, 2 * $r, 270, 90)
    $path.AddArc($inset + $w - 2 * $r, $inset + $w - 2 * $r, 2 * $r, 2 * $r, 0, 90)
    $path.AddArc($inset, $inset + $w - 2 * $r, 2 * $r, 2 * $r, 90, 90)
    $path.CloseFigure()

    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF(0, 0)),
        (New-Object System.Drawing.PointF($size, $size)),
        [System.Drawing.Color]::FromArgb(255, 0x3B, 0x6F, 0xF6),
        [System.Drawing.Color]::FromArgb(255, 0x12, 0xB5, 0xCB))
    $g.FillPath($brush, $path)

    # Slightly heavier strokes at tiny sizes so the arrows stay legible.
    $stroke = if ($size -le 16) { 3.2 } elseif ($size -le 24) { 3.0 } else { 2.7 }
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), ($stroke * $s)
    $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $pen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round

    function P([double]$x, [double]$y) { New-Object System.Drawing.PointF(($x * $s), ($y * $s)) }
    $g.DrawLine($pen, (P 8.6 12.5), (P 22.7 12.5))
    $g.DrawLines($pen, [System.Drawing.PointF[]]@((P 19.2 9), (P 22.7 12.5), (P 19.2 16)))
    $g.DrawLine($pen, (P 23.4 19.5), (P 9.3 19.5))
    $g.DrawLines($pen, [System.Drawing.PointF[]]@((P 12.8 16), (P 9.3 19.5), (P 12.8 23)))

    $pen.Dispose(); $brush.Dispose(); $path.Dispose(); $g.Dispose()
    return $bitmap
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 96, 128, 256
$images = foreach ($size in $sizes) {
    $bitmap = New-LogoBitmap $size
    $stream = New-Object System.IO.MemoryStream
    $bitmap.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
    if ($size -eq 256) {
        New-Item -ItemType Directory -Force (Split-Path $PngPath) | Out-Null
        $bitmap.Save($PngPath, [System.Drawing.Imaging.ImageFormat]::Png)
    }
    $bitmap.Dispose()
    [pscustomobject]@{ Size = $size; Bytes = $stream.ToArray() }
}

# ICO container: header, one directory entry per image, then the PNG payloads.
New-Item -ItemType Directory -Force (Split-Path $IconPath) | Out-Null
$out = New-Object System.IO.MemoryStream
$writer = New-Object System.IO.BinaryWriter $out
$writer.Write([UInt16]0); $writer.Write([UInt16]1); $writer.Write([UInt16]$images.Count)
$offset = 6 + 16 * $images.Count
foreach ($image in $images) {
    $dimension = if ($image.Size -ge 256) { 0 } else { $image.Size }
    $writer.Write([byte]$dimension); $writer.Write([byte]$dimension)
    $writer.Write([byte]0); $writer.Write([byte]0)
    $writer.Write([UInt16]1); $writer.Write([UInt16]32)
    $writer.Write([UInt32]$image.Bytes.Length); $writer.Write([UInt32]$offset)
    $offset += $image.Bytes.Length
}
foreach ($image in $images) { $writer.Write($image.Bytes) }
$writer.Flush()
[System.IO.File]::WriteAllBytes((Join-Path (Get-Location) $IconPath), $out.ToArray())
Write-Host "Wrote $IconPath ($($images.Count) sizes) and $PngPath"
