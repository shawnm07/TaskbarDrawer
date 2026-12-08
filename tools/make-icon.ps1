# Draws src\TaskbarDrawer.ico: the drawer's row of apps resting on the taskbar.
# Small sizes are drawn on whole pixels so they stay crisp. PNG previews go to -PreviewDir if given.
param([string]$PreviewDir)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

function New-Round([double]$x, [double]$y, [double]$w, [double]$h, [double]$r) {
    $p = New-Object Drawing.Drawing2D.GraphicsPath
    $d = [Math]::Min(2 * $r, [Math]::Min($w, $h))
    if ($d -le 0) { $p.AddRectangle((New-Object Drawing.RectangleF $x, $y, $w, $h)); return ,$p }
    $p.AddArc($x, $y, $d, $d, 180, 90); $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90); $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure(); return ,$p
}

function Fill-Round($g, [double]$x, [double]$y, [double]$w, [double]$h, [double]$r, $top, $bottom) {
    $rect = New-Object Drawing.RectangleF $x, ($y - 1), $w, ($h + 2)
    $brush = New-Object Drawing.Drawing2D.LinearGradientBrush $rect, $top, $bottom, 90.0
    $g.FillPath($brush, (New-Round $x $y $w $h $r))
    $brush.Dispose()
}

# A flat Fluent mark with no tile: three app squares resting on the taskbar, light over deep blue,
# so it reads on dark and light taskbars alike.
function New-IconBitmap([int]$s) {
    $bmp = New-Object Drawing.Bitmap $s, $s, ([Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'Half'; $g.CompositingQuality = 'HighQuality'

    $gap = [Math]::Max(1, [Math]::Round($s * 0.07))
    $app = [Math]::Floor(($s * 0.90 - 2 * $gap) / 3)
    $used = 3 * $app + 2 * $gap
    $x0 = [Math]::Floor(($s - $used) / 2)
    $barH = [Math]::Max(3, [Math]::Round($s * 0.25))
    $vGap = [Math]::Max(1, [Math]::Round($s * 0.08))
    $y0 = [Math]::Floor(($s - ($app + $vGap + $barH)) / 2)

    $appTop = [Drawing.Color]::FromArgb(0x85, 0xD6, 0xFF); $appBottom = [Drawing.Color]::FromArgb(0x3A, 0xAD, 0xF5)
    $barTop = [Drawing.Color]::FromArgb(0x1E, 0x90, 0xEC); $barBottom = [Drawing.Color]::FromArgb(0x06, 0x62, 0xC8)
    $appR = [Math]::Max(1, $s * 0.055); $barR = [Math]::Max(1, $s * 0.08)
    for ($i = 0; $i -lt 3; $i++) { Fill-Round $g ($x0 + $i * ($app + $gap)) $y0 $app $app $appR $appTop $appBottom }
    Fill-Round $g $x0 ($y0 + $app + $vGap) $used $barH $barR $barTop $barBottom
    $g.Dispose()
    return ,$bmp
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 256
$images = @()
foreach ($s in $sizes) {
    $bmp = New-IconBitmap $s
    if ($PreviewDir) { $bmp.Save((Join-Path $PreviewDir "icon$s.png")) }
    $ms = New-Object IO.MemoryStream
    if ($s -eq 256) { $bmp.Save($ms, [Drawing.Imaging.ImageFormat]::Png) }
    else {
        # Classic icon entry: 40-byte header, BGRA bottom-up, 1-bit mask (unused with alpha).
        $w = New-Object IO.BinaryWriter $ms
        $w.Write([int]40); $w.Write([int]$s); $w.Write([int]($s * 2)); $w.Write([int16]1); $w.Write([int16]32)
        $w.Write([int]0); $w.Write([int]($s * $s * 4)); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0)
        for ($y = $s - 1; $y -ge 0; $y--) { for ($x = 0; $x -lt $s; $x++) { $c = $bmp.GetPixel($x, $y); $w.Write([byte]$c.B); $w.Write([byte]$c.G); $w.Write([byte]$c.R); $w.Write([byte]$c.A) } }
        $stride = [int]([Math]::Ceiling($s / 32.0) * 4)
        $w.Write((New-Object byte[] ($stride * $s)))
        $w.Flush()
    }
    $images += ,@($s, $ms.ToArray())
    $bmp.Dispose()
}

$out = New-Object IO.MemoryStream
$w = New-Object IO.BinaryWriter $out
$w.Write([int16]0); $w.Write([int16]1); $w.Write([int16]$images.Count)
$offset = 6 + 16 * $images.Count
foreach ($im in $images) {
    $s = $im[0]; $data = $im[1]; $b = if ($s -ge 256) { 0 } else { $s }
    $w.Write([byte]$b); $w.Write([byte]$b); $w.Write([byte]0); $w.Write([byte]0); $w.Write([int16]1); $w.Write([int16]32)
    $w.Write([int]$data.Length); $w.Write([int]$offset); $offset += $data.Length
}
foreach ($im in $images) { $w.Write([byte[]]$im[1]) }
$w.Flush()
[IO.File]::WriteAllBytes((Join-Path $PSScriptRoot '..\src\TaskbarDrawer.ico'), $out.ToArray())
Write-Host "Wrote TaskbarDrawer.ico"
