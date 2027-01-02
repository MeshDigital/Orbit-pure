# Draws ORBIT's program icon: app_icon.ico, app_icon.png and the website's copy. Windows only (System.Drawing).
# Same shapes as Views/Avalonia/Controls/OrbitMark.axaml, on a dark tile so it shows on light and dark taskbars.
# Run it again after changing the logo:  pwsh Tools/packaging/make-app-icon.ps1
param([string]$OutDir = (Resolve-Path "$PSScriptRoot/../..").Path)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

function New-IconPng([int]$Size) {
    $big = $Size * [Math]::Max(1, [Math]::Floor(2048 / $Size))
    $bmp = [Drawing.Bitmap]::new($big, $big)
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'
    $g.ScaleTransform($big / 64, $big / 64)

    # Tile: ColorBg-like dark with a lit top edge.
    $r = 28
    $tile = [Drawing.Drawing2D.GraphicsPath]::new()
    $tile.AddArc(1, 1, $r, $r, 180, 90); $tile.AddArc(63 - $r, 1, $r, $r, 270, 90)
    $tile.AddArc(63 - $r, 63 - $r, $r, $r, 0, 90); $tile.AddArc(1, 63 - $r, $r, $r, 90, 90); $tile.CloseFigure()
    $fill = [Drawing.Drawing2D.LinearGradientBrush]::new([Drawing.PointF]::new(0, 0), [Drawing.PointF]::new(0, 64),
        [Drawing.ColorTranslator]::FromHtml('#30343B'), [Drawing.ColorTranslator]::FromHtml('#15171A'))
    $g.FillPath($fill, $tile)

    # Up to 24 px the fine details blur, so the mark is larger and bolder there.
    $small = $Size -le 24
    $scale = if ($small) { 0.90 } else { 0.76 }
    $g.TranslateTransform(32, 32); $g.ScaleTransform($scale, $scale); $g.TranslateTransform(-32, -32)

    $accent = [Drawing.Pen]::new([Drawing.ColorTranslator]::FromHtml('#4EC9B0'), $(if ($small) { 7.5 } else { 5.5 }))
    $accent.StartCap = 'Round'; $accent.EndCap = 'Round'
    $gap = if ($small) { 8 } else { 0 }
    $g.DrawArc($accent, 7, 7, 50, 50, -21 + $gap, 312 - 2 * $gap)
    $white = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#E8EAED'))
    $d = if ($small) { 14 } else { 10.5 }
    $g.FillEllipse($white, [single](49.7 - $d / 2), [single](14.3 - $d / 2), [single]$d, [single]$d)
    $play = [Drawing.PointF[]]@([Drawing.PointF]::new(26.5, 23), [Drawing.PointF]::new(41.5, 32), [Drawing.PointF]::new(26.5, 41))
    $edge = [Drawing.Pen]::new($white, 4); $edge.LineJoin = 'Round'
    $g.FillPolygon($white, $play); $g.DrawPolygon($edge, $play)
    $g.Dispose()

    $out = [Drawing.Bitmap]::new($Size, $Size)
    $h = [Drawing.Graphics]::FromImage($out)
    $h.InterpolationMode = 'HighQualityBicubic'; $h.PixelOffsetMode = 'HighQuality'; $h.CompositingMode = 'SourceCopy'
    # Halve step by step: one big reduction would skip pixels.
    while ($bmp.Width -ge 4 * $Size) {
        $half = [Drawing.Bitmap]::new([int]($bmp.Width / 2), [int]($bmp.Width / 2))
        $hg = [Drawing.Graphics]::FromImage($half)
        $hg.InterpolationMode = 'HighQualityBilinear'; $hg.PixelOffsetMode = 'HighQuality'; $hg.CompositingMode = 'SourceCopy'
        $hg.DrawImage($bmp, 0, 0, $half.Width, $half.Height); $hg.Dispose(); $bmp.Dispose(); $bmp = $half
    }
    $h.DrawImage($bmp, 0, 0, $Size, $Size); $h.Dispose(); $bmp.Dispose()
    $ms = [IO.MemoryStream]::new(); $out.Save($ms, [Drawing.Imaging.ImageFormat]::Png); $out.Dispose()
    return , $ms.ToArray()
}

$png = New-IconPng 1024
[IO.File]::WriteAllBytes((Join-Path $OutDir 'app_icon.png'), $png)
[IO.File]::WriteAllBytes((Join-Path $OutDir 'site/assets/app_icon.png'), $png)

$sizes = 16, 24, 32, 48, 64, 128, 256
$images = foreach ($s in $sizes) { , (New-IconPng $s) }
$ico = [IO.MemoryStream]::new(); $w = [IO.BinaryWriter]::new($ico)
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $edge = [byte]($sizes[$i] % 256) # 0 means 256
    $w.Write($edge); $w.Write($edge); $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$images[$i].Length); $w.Write([uint32]$offset); $offset += $images[$i].Length
}
foreach ($bytes in $images) { $w.Write([byte[]]$bytes) }
[IO.File]::WriteAllBytes((Join-Path $OutDir 'app_icon.ico'), $ico.ToArray())
Write-Output "Icon written to $OutDir"
