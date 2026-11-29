# Generates icon.png (256x256) for RevivalSync - dark R.E.P.O.-style look: a glowing red sync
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
$R = 330.0          # ring radius
$W = 58.0           # stroke width
$sweep = 124.0
$arcs = @(@(-66.0, $sweep), @(114.0, $sweep))   # GDI degrees (clockwise from +x, y down)

function Add-Ring($g, $alpha, $widthAdd, $solid) {
    foreach ($a in $arcs) {
        $start = $a[0]; $sw = $a[1]
        $rect = New-Object System.Drawing.RectangleF([float]($C - $R), [float]($C - $R), [float](2 * $R), [float](2 * $R))
        if ($solid) {
            # warm at the arrow end, deep red at the tail
            $t0 = ($start) * [Math]::PI / 180; $t1 = ($start + $sw) * [Math]::PI / 180
            $p0 = New-PointF ($C + $R * [Math]::Cos($t0)) ($C + $R * [Math]::Sin($t0))
            $p1 = New-PointF ($C + $R * [Math]::Cos($t1)) ($C + $R * [Math]::Sin($t1))
            $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush($p0, $p1, (New-Color 255 150 14 24), (New-Color 255 255 84 52))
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

# ---------------- robot head ----------------
$hw = 392.0; $hh = 318.0
$hx = $C - $hw / 2; $hy = $C - $hh / 2 + 12
function Get-HeadPath {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    Add-RoundRect $p $hx $hy $hw $hh 120
    return $p
}
$vw = 296.0; $vh = 158.0
$vx = $C - $vw / 2; $vy = $hy + 78
function Get-VisorPath {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    Add-RoundRect $p $vx $vy $vw $vh 70
    return $p
}
$eyeY = $vy + $vh / 2
$eyeDX = 66.0
$eyeW = 50.0; $eyeH = 98.0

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
foreach ($sx in @(-1, 1)) {
    $eb = New-Object System.Drawing.SolidBrush((New-Color 255 255 120 50))
    $gg.FillEllipse($eb, [float]($C + $sx * $eyeDX - $eyeW), [float]($eyeY - $eyeH), [float]($eyeW * 2), [float]($eyeH * 2))
    $eb.Dispose()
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
# thin bright core line along each arc for a lit-tube look
foreach ($a in $arcs) {
    $core = New-Object System.Drawing.Pen((New-Color 70 255 200 160), 6)
    $core.StartCap = [System.Drawing.Drawing2D.LineCap]::Round; $core.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $rect = New-Object System.Drawing.RectangleF([float]($C - $R + 10), [float]($C - $R + 10), [float](2 * $R - 20), [float](2 * $R - 20))
    $g.DrawArc($core, $rect, [float]($a[0] + 8), [float]($a[1] - 26))
    $core.Dispose()
}

# head: drop shadow, gunmetal body, top highlight, red rim from the ring
$shadow = New-Object System.Drawing.Drawing2D.GraphicsPath
Add-RoundRect $shadow ($hx + 6) ($hy + 22) $hw $hh 120
$sb = New-Object System.Drawing.SolidBrush((New-Color 150 0 0 0))
$g.FillPath($sb, $shadow)
$head = Get-HeadPath
$hb = New-Object System.Drawing.Drawing2D.LinearGradientBrush((New-PointF 0 $hy), (New-PointF 0 ($hy + $hh)), (New-Color 255 74 74 84), (New-Color 255 22 21 27))
$g.FillPath($hb, $head)
$hl = New-Object System.Drawing.Drawing2D.GraphicsPath
Add-RoundRect $hl ($hx + 34) ($hy + 16) ($hw - 68) 70 35
$hlb = New-Object System.Drawing.Drawing2D.LinearGradientBrush((New-PointF 0 ($hy + 16)), (New-PointF 0 ($hy + 86)), (New-Color 70 255 255 255), (New-Color 0 255 255 255))
$g.FillPath($hlb, $hl)
$rim = New-Object System.Drawing.Pen((New-Color 200 255 70 50), 7)
$g.DrawPath($rim, $head)
$edge = New-Object System.Drawing.Pen((New-Color 255 12 11 15), 3)
$g.DrawPath($edge, $head)
# side "ear" bolts
foreach ($sx in @(-1, 1)) {
    $bx = $C + $sx * ($hw / 2 + 4) - 26
    $bolt = New-Object System.Drawing.Drawing2D.GraphicsPath
    Add-RoundRect $bolt $bx ($hy + 104) 52 92 22
    $boltB = New-Object System.Drawing.Drawing2D.LinearGradientBrush((New-PointF 0 ($hy + 104)), (New-PointF 0 ($hy + 196)), (New-Color 255 60 60 70), (New-Color 255 18 17 22))
    $g.FillPath($boltB, $bolt)
    $g.DrawPath($edge, $bolt)
    $led = New-Object System.Drawing.SolidBrush((New-Color 255 255 70 50))
    $g.FillEllipse($led, [float]($bx + 18), [float]($hy + 140), 16, 16)
    $led.Dispose(); $boltB.Dispose(); $bolt.Dispose()
}

# visor: near-black glass with a soft red inner glow and a glass reflection
$visor = Get-VisorPath
$vb = New-Object System.Drawing.Drawing2D.LinearGradientBrush((New-PointF 0 $vy), (New-PointF 0 ($vy + $vh)), (New-Color 255 6 5 8), (New-Color 255 28 6 10))
$g.FillPath($vb, $visor)
$vEdge = New-Object System.Drawing.Pen((New-Color 255 4 4 6), 8)
$g.DrawPath($vEdge, $visor)
$refl = New-Object System.Drawing.Drawing2D.GraphicsPath
Add-RoundRect $refl ($vx + 26) ($vy + 14) ($vw * 0.55) 22 11
$rb = New-Object System.Drawing.SolidBrush((New-Color 40 255 255 255))
$g.FillPath($rb, $refl)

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
$out.Dispose(); $img.Dispose(); $glow.Dispose(); $wide.Dispose(); $tight.Dispose(); $eg.Dispose(); $eyeBloom.Dispose()
Write-Output "saved $target"
