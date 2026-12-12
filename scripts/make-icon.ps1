# Rebuilds src\Recorder\wwwroot\favicon.ico from the shapes below.
# The shapes match favicon.svg (a 64 x 64 grid): keep the two in step by hand.
# No admin needed. Run:  powershell -ExecutionPolicy Bypass -File scripts\make-icon.ps1
# Optional: -ContactSheet <file.png> also writes a preview of every size on
# a dark and a light background.

param(
    [string]$OutFile = (Join-Path $PSScriptRoot '..\src\Recorder\wwwroot\favicon.ico'),
    [string]$ContactSheet = ''
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$sizes = 16, 24, 32, 48, 64, 256

function New-RoundRectPath([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    if ($r -le 0) {
        $p.AddRectangle((New-Object System.Drawing.RectangleF($x, $y, $w, $h)))
        return $p
    }
    $d = 2 * $r
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

# Draws the icon at one size and returns the bitmap (transparent background).
function New-IconBitmap([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::Half
    $g.Clear([System.Drawing.Color]::Transparent)
    $g.ScaleTransform($size / 64.0, $size / 64.0)

    $tile   = New-Object System.Drawing.SolidBrush ([System.Drawing.ColorTranslator]::FromHtml('#14171c'))
    $red    = New-Object System.Drawing.SolidBrush ([System.Drawing.ColorTranslator]::FromHtml('#e5393b'))
    $green  = New-Object System.Drawing.SolidBrush ([System.Drawing.ColorTranslator]::FromHtml('#37b36a'))
    $edge   = New-Object System.Drawing.Pen ([System.Drawing.ColorTranslator]::FromHtml('#4a5262')), 2

    # Dark tile with a thin lighter edge so it still shows on a dark taskbar.
    $path = New-RoundRectPath 1 1 62 62 13
    $g.FillPath($tile, $path)
    $g.DrawPath($edge, $path)
    $path.Dispose()

    # Red record dot.
    $g.FillEllipse($red, 8, 21, 22, 22)

    # Three green level bars, snapped to whole pixels so they stay sharp.
    # Square ends at small sizes for the same reason.
    $r = if ($size -ge 48) { 2 } else { 0 }
    $k = $size / 64.0
    foreach ($bar in @(@(36, 24, 16), @(44, 16, 32), @(52, 20, 24))) {
        $bx = [math]::Floor($bar[0] * $k + 0.5) / $k
        $by = [math]::Floor($bar[1] * $k + 0.5) / $k
        $bw = [math]::Max(1, [math]::Floor(4 * $k + 0.5)) / $k
        $bh = [math]::Max(1, [math]::Floor($bar[2] * $k + 0.5)) / $k
        $path = New-RoundRectPath $bx $by $bw $bh $r
        $g.FillPath($green, $path)
        $path.Dispose()
    }

    $tile.Dispose(); $red.Dispose(); $green.Dispose(); $edge.Dispose(); $g.Dispose()
    return $bmp
}

# Classic icon image: a 40-byte bitmap header, 32-bit BGRA pixels bottom row
# first, then a 1-bit transparency mask. Every Windows program reads this.
function ConvertTo-IconDib([System.Drawing.Bitmap]$bmp) {
    $n = $bmp.Width
    $rect = New-Object System.Drawing.Rectangle(0, 0, $n, $n)
    $data = $bmp.LockBits($rect, [System.Drawing.Imaging.ImageLockMode]::ReadOnly, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $px = New-Object byte[] ($n * $n * 4)
    for ($y = 0; $y -lt $n; $y++) {
        $row = [IntPtr]::Add($data.Scan0, $y * $data.Stride)
        [System.Runtime.InteropServices.Marshal]::Copy($row, $px, $y * $n * 4, $n * 4)
    }
    $bmp.UnlockBits($data)

    $maskStride = [int]([math]::Ceiling($n / 32.0)) * 4
    $ms = New-Object System.IO.MemoryStream
    $bw = New-Object System.IO.BinaryWriter($ms)
    $bw.Write([uint32]40); $bw.Write([int32]$n); $bw.Write([int32]($n * 2))   # height counts image + mask
    $bw.Write([uint16]1); $bw.Write([uint16]32); $bw.Write([uint32]0)
    $bw.Write([uint32]($n * $n * 4 + $maskStride * $n))
    $bw.Write([int32]0); $bw.Write([int32]0); $bw.Write([uint32]0); $bw.Write([uint32]0)
    for ($y = $n - 1; $y -ge 0; $y--) { $bw.Write($px, $y * $n * 4, $n * 4) }
    for ($y = $n - 1; $y -ge 0; $y--) {
        $line = New-Object byte[] $maskStride
        for ($x = 0; $x -lt $n; $x++) {
            if ($px[($y * $n + $x) * 4 + 3] -eq 0) {
                $line[$x -shr 3] = $line[$x -shr 3] -bor (0x80 -shr ($x -band 7))
            }
        }
        $bw.Write($line)
    }
    $bw.Flush()
    $bytes = $ms.ToArray()
    $bw.Dispose()
    return , $bytes
}

# Render every size. 256 px is stored as PNG (the Windows convention, and it
# keeps the file small); the smaller sizes as classic bitmaps, which older
# programs need.
$pngs = @()
$bitmaps = @()
foreach ($s in $sizes) {
    $bmp = New-IconBitmap $s
    if ($s -ge 256) {
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $pngs += , $ms.ToArray()
        $ms.Dispose()
    } else {
        $pngs += , (ConvertTo-IconDib $bmp)
    }
    $bitmaps += $bmp
}

# ICO container: 6-byte header, one 16-byte directory entry per image, then
# the image data. A width or height byte of 0 means 256.
$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter($out)
$w.Write([uint16]0)              # reserved
$w.Write([uint16]1)              # type 1 = icon
$w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $w.Write([byte]$dim)         # width
    $w.Write([byte]$dim)         # height
    $w.Write([byte]0)            # palette colours (none)
    $w.Write([byte]0)            # reserved
    $w.Write([uint16]1)          # colour planes
    $w.Write([uint16]32)         # bits per pixel
    $w.Write([uint32]$pngs[$i].Length)
    $w.Write([uint32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($png in $pngs) { $w.Write($png) }
$w.Flush()
$OutFile = [System.IO.Path]::GetFullPath($OutFile)
[System.IO.File]::WriteAllBytes($OutFile, $out.ToArray())
$w.Dispose()
Write-Host "Wrote $OutFile ($((Get-Item $OutFile).Length) bytes, sizes: $($sizes -join ', '))"

if ($ContactSheet) {
    # Top row: actual size. Bottom row: 16-48 px enlarged 4x with hard pixels.
    # Drawn from the finished .ico, so it shows what Windows will show.
    # (Windows PowerShell cannot decode the 256 px PNG image this way, so
    # that one is shown as it was drawn.)
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        if ($sizes[$i] -ge 256) { continue }
        $ic = New-Object System.Drawing.Icon($OutFile, $sizes[$i], $sizes[$i])
        $bitmaps[$i].Dispose()
        $bitmaps[$i] = $ic.ToBitmap()
        $ic.Dispose()
    }
    $pad = 16
    $rowW = $pad
    foreach ($s in $sizes) { $rowW += $s + $pad }
    $zoomed = $sizes | Where-Object { $_ -le 48 }
    $rowH = 256 + 2 * $pad + 48 * 4 + $pad
    $sheet = New-Object System.Drawing.Bitmap($rowW, (2 * $rowH))
    $g = [System.Drawing.Graphics]::FromImage($sheet)
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::NearestNeighbor
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::Half
    $backs = '#202020', '#f3f3f3'
    for ($row = 0; $row -lt 2; $row++) {
        $brush = New-Object System.Drawing.SolidBrush ([System.Drawing.ColorTranslator]::FromHtml($backs[$row]))
        $g.FillRectangle($brush, 0, $row * $rowH, $rowW, $rowH)
        $brush.Dispose()
        $x = $pad
        for ($i = 0; $i -lt $sizes.Count; $i++) {
            $s = $sizes[$i]
            $g.DrawImage($bitmaps[$i], $x, $row * $rowH + $pad + 256 - $s, $s, $s)
            $x += $s + $pad
        }
        $x = $pad
        for ($i = 0; $i -lt $zoomed.Count; $i++) {
            $s = $zoomed[$i] * 4
            $g.DrawImage($bitmaps[$i], $x, $row * $rowH + 256 + 2 * $pad + 192 - $s, $s, $s)
            $x += $s + $pad
        }
    }
    $g.Dispose()
    $ContactSheet = [System.IO.Path]::GetFullPath($ContactSheet)
    $sheet.Save($ContactSheet, [System.Drawing.Imaging.ImageFormat]::Png)
    $sheet.Dispose()
    Write-Host "Wrote $ContactSheet"
}

foreach ($b in $bitmaps) { $b.Dispose() }
