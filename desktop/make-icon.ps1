# Draws paperboard.ico: the four quadrant squares from the web favicon,
# on a cream paper tile for sizes 32px and up (small sizes keep only the squares so they stay legible).
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File make-icon.ps1 [-Preview preview.png]
param([string]$Preview = "")

Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$out = Join-Path $here "paperboard.ico"

function New-RoundRect([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = [Math]::Min($r * 2, [Math]::Min($w, $h))
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}
function C([string]$hex, [int]$a = 255) {
    $c = [System.Drawing.ColorTranslator]::FromHtml($hex)
    return [System.Drawing.Color]::FromArgb($a, $c.R, $c.G, $c.B)
}

$quadColors = @("#e4572e", "#d9a420", "#0369a1", "#78716c")

function Draw-Icon([int]$S) {
    $bmp = New-Object System.Drawing.Bitmap($S, $S, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)
    $u = $S / 32.0

    if ($S -ge 32) {
        # paper tile with a soft shadow
        for ($i = 3; $i -ge 1; $i--) {
            $sh = New-RoundRect (1.2 * $u) (1.6 * $u + $i * 0.35 * $u) (29.6 * $u) (29.2 * $u) (6.5 * $u)
            $g.FillPath((New-Object System.Drawing.SolidBrush (C "#5b4a32" (14 * $i))), $sh)
        }
        $tile = New-RoundRect (1.2 * $u) (1.0 * $u) (29.6 * $u) (29.2 * $u) (6.5 * $u)
        $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush((New-Object System.Drawing.PointF(0, 0)), (New-Object System.Drawing.PointF(0, $S)), (C "#fffdf7"), (C "#f3ead8"))
        $g.FillPath($grad, $tile)
        $pen = New-Object System.Drawing.Pen((C "#d8ccb4"), [single][Math]::Max(1.0, 0.7 * $u))
        $g.DrawPath($pen, $tile)
        $x0 = 6.4 * $u; $y0 = 6.0 * $u; $q = 9.0 * $u; $gap = 1.8 * $u; $r = 2.4 * $u
    } else {
        $x0 = 1.0 * $u; $y0 = 1.0 * $u; $q = 14.0 * $u; $gap = 2.0 * $u; $r = 3.0 * $u
    }

    for ($i = 0; $i -lt 4; $i++) {
        $cx = $x0 + ($i % 2) * ($q + $gap)
        $cy = $y0 + [Math]::Floor($i / 2) * ($q + $gap)
        $sq = New-RoundRect $cx $cy $q $q $r
        $g.FillPath((New-Object System.Drawing.SolidBrush (C $quadColors[$i])), $sq)
    }

    if ($S -ge 32) {
        # white check on the "important & urgent" square
        $w = [single][Math]::Max(1.6, 1.5 * $u)
        $ck = New-Object System.Drawing.Pen([System.Drawing.Color]::White, $w)
        $ck.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
        $ck.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
        $ck.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
        $pts = [System.Drawing.PointF[]]@(
            (New-Object System.Drawing.PointF(($x0 + 2.3 * $u), ($y0 + 4.7 * $u))),
            (New-Object System.Drawing.PointF(($x0 + 4.0 * $u), ($y0 + 6.4 * $u))),
            (New-Object System.Drawing.PointF(($x0 + 6.9 * $u), ($y0 + 2.9 * $u))))
        $g.DrawLines($ck, $pts)
    }
    $g.Dispose()
    return $bmp
}

# Classic 32-bit DIB frame (BITMAPINFOHEADER + bottom-up BGRA + empty AND mask).
# Sizes below 256 use this: .NET's Icon class (used for the tray icon) cannot read PNG frames.
function Get-DibBytes([System.Drawing.Bitmap]$bmp) {
    $s = $bmp.Width
    $ms = New-Object System.IO.MemoryStream
    $w = New-Object System.IO.BinaryWriter($ms)
    $w.Write([UInt32]40); $w.Write([Int32]$s); $w.Write([Int32]($s * 2))
    $w.Write([UInt16]1); $w.Write([UInt16]32); $w.Write([UInt32]0)
    $w.Write([UInt32]($s * $s * 4)); $w.Write([Int32]0); $w.Write([Int32]0); $w.Write([UInt32]0); $w.Write([UInt32]0)
    $rect = New-Object System.Drawing.Rectangle(0, 0, $s, $s)
    $data = $bmp.LockBits($rect, [System.Drawing.Imaging.ImageLockMode]::ReadOnly, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $px = New-Object byte[] ($data.Stride * $s)
    [System.Runtime.InteropServices.Marshal]::Copy($data.Scan0, $px, 0, $px.Length)
    $bmp.UnlockBits($data)
    for ($y = $s - 1; $y -ge 0; $y--) { $w.Write($px, $y * $data.Stride, $s * 4) }
    $maskRow = [int]([Math]::Ceiling($s / 32.0) * 4)
    $w.Write((New-Object byte[] ($maskRow * $s)))
    $w.Flush()
    return , $ms.ToArray()   # leading comma keeps PowerShell from unrolling the byte array
}

$sizes = @(16, 20, 24, 32, 40, 48, 64, 128, 256)
$pngs = @()
foreach ($s in $sizes) {
    $bmp = Draw-Icon $s
    if ($s -ge 256) {
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $pngs += , $ms.ToArray()
    } else { $pngs += , (Get-DibBytes $bmp) }
    $bmp.Dispose()
}

# ICO container: DIB frames up to 128px, PNG for 256px (the usual layout Windows expects)
$fs = [System.IO.File]::Create($out)
$bw = New-Object System.IO.BinaryWriter($fs)
$bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $len = $pngs[$i].Length
    $bw.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $bw.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([UInt16]1); $bw.Write([UInt16]32)
    $bw.Write([UInt32]$len); $bw.Write([UInt32]$offset)
    $offset += $len
}
foreach ($p in $pngs) { $bw.Write($p) }
$bw.Close()
Write-Output "icon: $out"

if ($Preview) {
    # every size side by side on light and dark backgrounds, for checking
    $W = [int](40 + ($sizes | Measure-Object -Sum).Sum + 20 * $sizes.Count)
    $sheet = New-Object System.Drawing.Bitmap($W, 600)
    $g = [System.Drawing.Graphics]::FromImage($sheet)
    $g.Clear((C "#f6f1e7"))
    $g.FillRectangle((New-Object System.Drawing.SolidBrush (C "#202020")), 0, 300, $W, 300)
    $x = 20
    foreach ($s in $sizes) {
        $b = Draw-Icon $s
        $g.DrawImage($b, $x, 20, $s, $s); $g.DrawImage($b, $x, 320, $s, $s)
        $x += $s + 20; $b.Dispose()
    }
    $g.Dispose(); $sheet.Save($Preview, [System.Drawing.Imaging.ImageFormat]::Png); $sheet.Dispose()
    Write-Output "preview: $Preview"
}
