<#
.SYNOPSIS
    Draws the RaopCast application icon (speaker with sound waves on a blue rounded square)
    and writes a multi-size .ico file plus a 256 px PNG preview.
.EXAMPLE
    ./build/make-icon.ps1
#>
param(
    [string]$IcoPath = (Join-Path (Split-Path -Parent $PSScriptRoot) "src/RaopCast.App/Assets/RaopCast.ico"),
    [string]$PngPath = (Join-Path (Split-Path -Parent $PSScriptRoot) "docs/icon.png")
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing

function New-RoundedRect([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = 2 * $r
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function New-IconBitmap([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    # Everything is designed on a 256 x 256 grid and scaled.
    $s = $size / 256.0
    $margin = if ($size -le 16) { 0 } elseif ($size -le 32) { 4 } else { 12 }
    $bg = New-RoundedRect ($margin * $s) ($margin * $s) ((256 - 2 * $margin) * $s) ((256 - 2 * $margin) * $s) (56 * $s)
    $rect = New-Object System.Drawing.RectangleF 0, 0, $size, $size
    $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect,
        ([System.Drawing.Color]::FromArgb(255, 32, 150, 255)), ([System.Drawing.Color]::FromArgb(255, 88, 70, 220)), 60.0
    $g.FillPath($grad, $bg)

    $white = [System.Drawing.Color]::White
    $brush = New-Object System.Drawing.SolidBrush $white
    # Speaker body
    $body = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF (46 * $s), (100 * $s)),
        (New-Object System.Drawing.PointF (84 * $s), (100 * $s)),
        (New-Object System.Drawing.PointF (132 * $s), (56 * $s)),
        (New-Object System.Drawing.PointF (132 * $s), (200 * $s)),
        (New-Object System.Drawing.PointF (84 * $s), (156 * $s)),
        (New-Object System.Drawing.PointF (46 * $s), (156 * $s))
    )
    $g.FillPolygon($brush, $body)

    # Sound waves (two at small sizes, three when there is room)
    $width = [Math]::Max(1.6, 16 * $s)
    $pen = New-Object System.Drawing.Pen $white, $width
    $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $waves = if ($size -lt 32) { @(36, 72) } else { @(30, 58, 86) }
    foreach ($r in $waves) {
        $cx = 136; $cy = 128
        $g.DrawArc($pen, ($cx - $r) * $s, ($cy - $r) * $s, 2 * $r * $s, 2 * $r * $s, -48, 96)
    }
    $g.Dispose()
    return $bmp
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
# Classic 32-bit DIB icon image: BITMAPINFOHEADER, bottom-up BGRA rows, empty AND mask.
function ConvertTo-IconDib([System.Drawing.Bitmap]$bmp) {
    $n = $bmp.Width
    $ms = New-Object System.IO.MemoryStream
    $bw = New-Object System.IO.BinaryWriter $ms
    $bw.Write([uint32]40); $bw.Write([int32]$n); $bw.Write([int32](2 * $n))
    $bw.Write([uint16]1); $bw.Write([uint16]32); $bw.Write([uint32]0)
    $bw.Write([uint32]0); $bw.Write([int32]0); $bw.Write([int32]0); $bw.Write([uint32]0); $bw.Write([uint32]0)
    for ($y = $n - 1; $y -ge 0; $y--) {
        for ($x = 0; $x -lt $n; $x++) {
            $c = $bmp.GetPixel($x, $y)
            $bw.Write([byte]$c.B); $bw.Write([byte]$c.G); $bw.Write([byte]$c.R); $bw.Write([byte]$c.A)
        }
    }
    $maskRow = [int]([Math]::Ceiling($n / 32.0) * 4)
    $bw.Write((New-Object byte[] ($maskRow * $n)))
    $bw.Flush()
    return , $ms.ToArray()
}

$images = foreach ($size in $sizes) {
    $bmp = New-IconBitmap $size
    if ($size -eq 256) {
        # The large image is stored as PNG (supported since Windows Vista) to keep the file small.
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        New-Item -ItemType Directory -Force (Split-Path -Parent $PngPath) | Out-Null
        $bmp.Save($PngPath, [System.Drawing.Imaging.ImageFormat]::Png)
        $bytes = $ms.ToArray()
    }
    else {
        $bytes = ConvertTo-IconDib $bmp
    }
    $bmp.Dispose()
    , $bytes
}

# ICO container: header, directory entries, then the images.
New-Item -ItemType Directory -Force (Split-Path -Parent $IcoPath) | Out-Null
$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter $out
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$images[$i].Length); $w.Write([uint32]$offset)
    $offset += $images[$i].Length
}
foreach ($img in $images) { $w.Write($img) }
$w.Flush()
[IO.File]::WriteAllBytes($IcoPath, $out.ToArray())
"Wrote $IcoPath ($([math]::Round($out.Length / 1KB, 1)) KB) and $PngPath"
