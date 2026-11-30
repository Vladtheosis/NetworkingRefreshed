# Generates icon.png (256x256) for NetworkingRefreshed (formerly RevivalSync) - dark R.E.P.O.-style look: a glowing red sync
# ring around a little robot head with glowing eyes. Drawn at 1024px and scaled down for
# clean edges; the glow is a blurred copy of the bright parts (draw small, scale up).
Add-Type -AssemblyName System.Drawing

$S = 1024                     # working size
$C = $S / 2.0                 # centre

function New-Color($a, $r, $g, $b) { [System.Drawing.Color]::FromArgb($a, $r, $g, $b) }
function New-PointF($x, $y) { New-Object System.Drawing.PointF([float]$x, [float]$y) }
function New-Canvas {
    $bmp = New-Object System.Drawing.Bitmap($S, $S, [System.Drawing.Imaging.PixelFormat]::Format32bppPArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    return @($bmp, $g)
}
# blur by scaling down then up (cheap, smooth bloom)
function Get-Blurred($src, $small) {
    $tiny = New-Object System.Drawing.Bitmap($small, $small, [System.Drawing.Imaging.PixelFormat]::Format32bppPArgb)
    $tg = [System.Drawing.Graphics]::FromImage($tiny)
    $tg.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $tg.DrawImage($src, 0, 0, $small, $small); $tg.Dispose()
    $big = New-Object System.Drawing.Bitmap($S, $S, [System.Drawing.Imaging.PixelFormat]::Format32bppPArgb)
    $bg = [System.Drawing.Graphics]::FromImage($big)
    $bg.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $bg.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $bg.DrawImage($tiny, -2, -2, $S + 4, $S + 4); $bg.Dispose(); $tiny.Dispose()
    return $big
}
function Add-RoundRect($path, $x, $y, $w, $h, $r) {
    $d = 2 * $r
    $path.AddArc([float]$x, [float]$y, [float]$d, [float]$d, 180, 90)
    $path.AddArc([float]($x + $w - $d), [float]$y, [float]$d, [float]$d, 270, 90)
    $path.AddArc([float]($x + $w - $d), [float]($y + $h - $d), [float]$d, [float]$d, 0, 90)
    $path.AddArc([float]$x, [float]($y + $h - $d), [float]$d, [float]$d, 90, 90)
    $path.CloseFigure()
}

# ---------------- the sync ring: two arcs, each ending in an arrowhead ----------------
$R = 292.0          # ring radius (ring + arrowheads + glow stay well inside the edges)
$W = 56.0           # stroke width
$sweep = 124.0
$arcs = @(@(-66.0, $sweep), @(114.0, $sweep))   # GDI degrees (clockwise from +x, y down)

function Add-Ring($g, $alpha, $widthAdd, $solid) {
    foreach ($a in $arcs) {
        $start = $a[0]; $sw = $a[1]
        $rect = New-Object System.Drawing.RectangleF([float]($C - $R), [float]($C - $R), [float](2 * $R), [float](2 * $R))
        if ($solid) {
            # warm at the arrow end, deep red at the tail
            $t0 = ($start) * [Math]::PI / 180; $t1 = ($start + $sw) * [Math]::PI / 180
            $x0 = $C + $R * [Math]::Cos($t0); $y0 = $C + $R * [Math]::Sin($t0)
            $x1 = $C + $R * [Math]::Cos($t1); $y1 = $C + $R * [Math]::Sin($t1)
            # stretch the gradient past both ends: GDI+ repeats a gradient outside its two
            # points, which put bright bands on the round tail and the arrowhead
            $dx = $x1 - $x0; $dy = $y1 - $y0
            $p0 = New-PointF ($x0 - $dx * 0.35) ($y0 - $dy * 0.35)
            $p1 = New-PointF ($x1 + $dx * 0.35) ($y1 + $dy * 0.35)
            $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush($p0, $p1, (New-Color 255 130 10 20), (New-Color 255 255 92 58))
            $pen = New-Object System.Drawing.Pen($brush, [float]($W + $widthAdd))
        } else {
            $pen = New-Object System.Drawing.Pen((New-Color $alpha 255 40 30), [float]($W + $widthAdd))
        }
        $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
        $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Flat
        $g.DrawArc($pen, $rect, [float]$start, [float]($sw - 1))
        $pen.Dispose()

        # arrowhead at the clockwise end, pointing along the ring
        $end = ($start + $sw) * [Math]::PI / 180
        $ox = [Math]::Cos($end); $oy = [Math]::Sin($end)          # outward
        $tx = -$oy; $ty = $ox                                      # clockwise tangent
        $bx = $C + $R * $ox; $by = $C + $R * $oy
        $half = $W * 1.2 + $widthAdd / 2
        $len = $W * 1.55 + $widthAdd / 2
        $back = 2.0
        $pts = [System.Drawing.PointF[]]@(
            (New-PointF ($bx + $tx * $len) ($by + $ty * $len)),
            (New-PointF ($bx + $ox * $half - $tx * $back) ($by + $oy * $half - $ty * $back)),
            (New-PointF ($bx - $ox * $half - $tx * $back) ($by - $oy * $half - $ty * $back)))
        if ($solid) { $fill = New-Object System.Drawing.SolidBrush((New-Color 255 255 92 58)) }
        else { $fill = New-Object System.Drawing.SolidBrush((New-Color $alpha 255 40 30)) }
        $g.FillPolygon($fill, $pts)
        $fill.Dispose()
    }
}

# ---------------- robot head: one rounded shape, two eyes ----------------
$hw = 330.0; $hh = 236.0
$hx = $C - $hw / 2; $hy = $C - $hh / 2
function Get-HeadPath {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    Add-RoundRect $p $hx $hy $hw $hh 100
    return $p
}
$eyeY = $C
$eyeDX = 64.0
$eyeW = 52.0; $eyeH = 104.0

# ---------------- alternative centre: an "RS" monogram ----------------
# second argument picks the centre: "head" (default) or the letters to draw, e.g. "rs"
$mark = if ($args.Count -gt 1) { $args[1] } else { 'nr' }
$markW = 392.0
function Get-MarkPath {
    $fam = [System.Drawing.FontFamily]::Families | Where-Object { $_.Name -eq 'Bahnschrift' } | Select-Object -First 1
    if (-not $fam) { $fam = New-Object System.Drawing.FontFamily('Segoe UI Black') }
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $p.FillMode = [System.Drawing.Drawing2D.FillMode]::Winding   # the font's contours overlap
    $p.AddString($mark.ToUpper(), $fam, [int][System.Drawing.FontStyle]::Bold, 400, (New-PointF 0 0), [System.Drawing.StringFormat]::GenericTypographic)
    $b = $p.GetBounds()
    $k = $markW / $b.Width
    $m = New-Object System.Drawing.Drawing2D.Matrix
    $app = [System.Drawing.Drawing2D.MatrixOrder]::Append
    $m.Translate(-($b.X + $b.Width / 2), -($b.Y + $b.Height / 2), $app)
    $m.Scale($k, $k, $app)
    $m.Translate($C, $C, $app)
    $p.Transform($m)
    # Optical centring: the bounding box is centred, but the INK is not when one letter is
    # more open than the other (N is solid, R is open under its bowl: the ink sat ~9px left
    # at 1024, "NR doesn't seem to be centered"). Shift by most of the gap between the box
    # centre and the ink's centre of mass; a full shift over-corrects to the eye.
    if ($null -eq $script:markShift) {
        $probe = New-Object System.Drawing.Bitmap(256, 256)
        $pg = [System.Drawing.Graphics]::FromImage($probe)
        $pg.ScaleTransform(0.25, 0.25)
        $pg.FillPath([System.Drawing.Brushes]::White, $p)
        $pg.Dispose()
        $sum = 0.0; $n = 0
        for ($y = 0; $y -lt 256; $y++) { for ($x = 0; $x -lt 256; $x++) { if ($probe.GetPixel($x, $y).R -gt 128) { $sum += $x + 0.5; $n++ } } }
        $probe.Dispose()
        $script:markShift = if ($n -gt 0) { ($C - ($sum / $n) * 4) * 0.75 } else { 0 }
    }
    $shift = New-Object System.Drawing.Drawing2D.Matrix
    $shift.Translate([float]$script:markShift, 0)
    $p.Transform($shift)
    return $p
}
$script:markShift = $null

# ================= compose =================
$canvas = New-Canvas; $img = $canvas[0]; $g = $canvas[1]

# background: deep crimson glow in the middle fading to near black
$g.Clear((New-Color 255 8 7 11))
$bgPath = New-Object System.Drawing.Drawing2D.GraphicsPath
$bgPath.AddEllipse([float]($C - 720), [float]($C - 720), 1440, 1440)
$bg = New-Object System.Drawing.Drawing2D.PathGradientBrush($bgPath)
$bg.CenterColor = New-Color 255 64 10 18
$bg.SurroundColors = @((New-Color 255 8 7 11))
$bg.FocusScales = New-Object System.Drawing.PointF(0.05, 0.05)
$g.FillRectangle($bg, 0, 0, $S, $S)

# faint tech grid
$gridPen = New-Object System.Drawing.Pen((New-Color 16 255 80 60), 2)
for ($x = 0; $x -le $S; $x += 64) { $g.DrawLine($gridPen, $x, 0, $x, $S); $g.DrawLine($gridPen, 0, $x, $S, $x) }

# glow layer: everything bright, drawn fat, then blurred twice (wide + tight)
$glowC = New-Canvas; $glow = $glowC[0]; $gg = $glowC[1]
Add-Ring $gg 255 40 $false
if ($mark -ne 'head') {
    $mp = Get-MarkPath
    $gp = New-Object System.Drawing.Pen((New-Color 255 255 110 50), 34)
    $gp.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
    $gg.DrawPath($gp, $mp); $gg.FillPath((New-Object System.Drawing.SolidBrush((New-Color 255 255 110 50))), $mp)
    $gp.Dispose()
} else {
    foreach ($sx in @(-1, 1)) {
        $eb = New-Object System.Drawing.SolidBrush((New-Color 255 255 120 50))
        $gg.FillEllipse($eb, [float]($C + $sx * $eyeDX - $eyeW), [float]($eyeY - $eyeH), [float]($eyeW * 2), [float]($eyeH * 2))
        $eb.Dispose()
    }
}
$gg.Dispose()
$wide = Get-Blurred $glow 40
$tight = Get-Blurred $glow 120
$fade = New-Object System.Drawing.Imaging.ImageAttributes
$cm = New-Object System.Drawing.Imaging.ColorMatrix; $cm.Matrix33 = 0.85; $fade.SetColorMatrix($cm)
$g.DrawImage($wide, (New-Object System.Drawing.Rectangle(0, 0, $S, $S)), 0, 0, $S, $S, [System.Drawing.GraphicsUnit]::Pixel, $fade)
$cm2 = New-Object System.Drawing.Imaging.ColorMatrix; $cm2.Matrix33 = 0.75; $fade2 = New-Object System.Drawing.Imaging.ImageAttributes; $fade2.SetColorMatrix($cm2)
$g.DrawImage($tight, (New-Object System.Drawing.Rectangle(0, 0, $S, $S)), 0, 0, $S, $S, [System.Drawing.GraphicsUnit]::Pixel, $fade2)

# the ring itself
Add-Ring $g 255 0 $true

$eg = $null; $eyeBloom = $null
if ($mark -ne 'head') {
    # monogram: dark outline for contrast, then a white-hot to orange fill
    $mp = Get-MarkPath
    $mb = $mp.GetBounds()
    $edge = New-Object System.Drawing.Pen((New-Color 230 40 6 10), 14)
    $edge.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
    $g.DrawPath($edge, $mp)
    $tb = New-Object System.Drawing.Drawing2D.LinearGradientBrush((New-PointF 0 ($mb.Top - 40)), (New-PointF 0 ($mb.Bottom + 40)), (New-Color 255 255 236 200), (New-Color 255 255 96 40))
    $g.FillPath($tb, $mp)
} else {
# head: a plain dark rounded plate with a thin red edge
$head = Get-HeadPath
$hb = New-Object System.Drawing.Drawing2D.LinearGradientBrush((New-PointF 0 ($hy - 2)), (New-PointF 0 ($hy + $hh + 2)), (New-Color 255 30 28 35), (New-Color 255 12 11 15))
$g.FillPath($hb, $head)
$rim = New-Object System.Drawing.Pen((New-Color 170 255 60 44), 6)
$g.DrawPath($rim, $head)

# eyes: tall pills, white-hot core, orange body
foreach ($sx in @(-1, 1)) {
    $ex = $C + $sx * $eyeDX
    foreach ($e in @(@(1.0, 255, 255, 120, 40), @(0.72, 255, 255, 180, 90), @(0.42, 255, 255, 244, 214))) {
        $f = $e[0]
        $p = New-Object System.Drawing.Drawing2D.GraphicsPath
        $w = $eyeW * $f; $h = $eyeH * $f
        Add-RoundRect $p ($ex - $w / 2) ($eyeY - $h / 2) $w $h ($w / 2 - 0.5)
        $b = New-Object System.Drawing.SolidBrush((New-Color $e[1] $e[2] $e[3] $e[4]))
        $g.FillPath($b, $p)
        $b.Dispose(); $p.Dispose()
    }
}
# a second, smaller pass of eye bloom on top so they read at 64px
$eyeGlowC = New-Canvas; $eg = $eyeGlowC[0]; $egg = $eyeGlowC[1]
foreach ($sx in @(-1, 1)) {
    $b = New-Object System.Drawing.SolidBrush((New-Color 255 255 150 70))
    $egg.FillEllipse($b, [float]($C + $sx * $eyeDX - $eyeW * 0.8), [float]($eyeY - $eyeH * 0.8), [float]($eyeW * 1.6), [float]($eyeH * 1.6))
    $b.Dispose()
}
$egg.Dispose()
$eyeBloom = Get-Blurred $eg 90
$cm3 = New-Object System.Drawing.Imaging.ColorMatrix; $cm3.Matrix33 = 0.55; $fade3 = New-Object System.Drawing.Imaging.ImageAttributes; $fade3.SetColorMatrix($cm3)
$g.DrawImage($eyeBloom, (New-Object System.Drawing.Rectangle(0, 0, $S, $S)), 0, 0, $S, $S, [System.Drawing.GraphicsUnit]::Pixel, $fade3)
}

# fine scanlines + vignette
$scan = New-Object System.Drawing.Pen((New-Color 18 0 0 0), 4)
for ($y = 0; $y -le $S; $y += 12) { $g.DrawLine($scan, 0, $y, $S, $y) }
$vPath = New-Object System.Drawing.Drawing2D.GraphicsPath
$vPath.AddEllipse(-220, -220, $S + 440, $S + 440)
$vign = New-Object System.Drawing.Drawing2D.PathGradientBrush($vPath)
$vign.CenterColor = New-Color 0 0 0 0
$vign.SurroundColors = @((New-Color 210 0 0 0))
$vign.FocusScales = New-Object System.Drawing.PointF(0.55, 0.55)
$g.FillRectangle($vign, 0, 0, $S, $S)
$g.Dispose()

# ---------------- scale down to 256 ----------------
$out = New-Object System.Drawing.Bitmap(256, 256, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$og = [System.Drawing.Graphics]::FromImage($out)
$og.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
$og.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
$og.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$og.DrawImage($img, 0, 0, 256, 256)
$og.Dispose()
$target = if ($args.Count -gt 0) { $args[0] } else { Join-Path $PSScriptRoot "icon.png" }
$out.Save($target, [System.Drawing.Imaging.ImageFormat]::Png)
$out.Dispose(); $img.Dispose(); $glow.Dispose(); $wide.Dispose(); $tight.Dispose()
if ($eg) { $eg.Dispose() }; if ($eyeBloom) { $eyeBloom.Dispose() }
Write-Output "saved $target"
