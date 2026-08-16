# Draws the Windows Director's application icon at every size Windows asks for, and packs
# them into one .ico.
#
# Generated rather than checked in as art, for the same reason the Android launcher icon
# is: a change to the palette is three colour strings here, not five exports from an image
# editor. The design deliberately matches AndroidHelper/tools/make-icons.ps1 - the same
# magenta rim and cyan voice bars - so the two clients are recognisably one product.
#
# Run from the Automaton.WindowsDirector folder:
#   pwsh -File tools/make-windows-icon.ps1

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Drawing

$root = Split-Path -Parent $PSScriptRoot
$output = Join-Path $root 'Automaton.WindowsDirector.ico'

# Every size Windows picks from: the taskbar and desktop take 32 and 48, the jump list and
# Alt+Tab take larger, and Explorer's extra-large view takes 256.
$sizes = @(16, 20, 24, 32, 40, 48, 64, 128, 256)

function New-RoundedRect
{
    param([System.Drawing.RectangleF] $Rect, [double] $Radius)

    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = [float]($Radius * 2)
    $p.AddArc($Rect.X, $Rect.Y, $d, $d, 180, 90)
    $p.AddArc($Rect.Right - $d, $Rect.Y, $d, $d, 270, 90)
    $p.AddArc($Rect.Right - $d, $Rect.Bottom - $d, $d, $d, 0, 90)
    $p.AddArc($Rect.X, $Rect.Bottom - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function New-Icon
{
    param([int] $Size)

    $bitmap = New-Object System.Drawing.Bitmap($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bitmap)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic

    $s = [double] $Size

    # Below this the halo is invisible and the bars are thinner than a pixel, so the icon
    # is drawn plainer rather than drawn the same and turning to mush.
    $tiny = $Size -lt 32

    # And below this the rim stops being a ring and becomes a smudge that swallows the
    # bars. The bars are the part that means something, so at these sizes they get the
    # whole tile and the ring is dropped rather than drawn badly.
    $minimal = $Size -lt 24

    # Ground: a rounded square. Windows applies no mask of its own, so the icon has to be
    # its own shape.
    $radius = $s * 0.22
    $path = New-RoundedRect (New-Object System.Drawing.RectangleF(0, 0, [float]$s, [float]$s)) $radius

    $rect = New-Object System.Drawing.RectangleF(0, 0, [float]$s, [float]$s)
    $ground = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $rect,
        [System.Drawing.ColorTranslator]::FromHtml('#2A0F4D'),
        [System.Drawing.ColorTranslator]::FromHtml('#07050F'),
        [System.Drawing.Drawing2D.LinearGradientMode]::ForwardDiagonal)
    $g.FillPath($ground, $path)

    $centre = $s / 2.0
    $ringRadius = $s * 0.33

    # The halo, faked with a stack of widening translucent rings. GDI+ has no blur.
    if (-not $tiny)
    {
        for ($i = 6; $i -ge 1; $i--)
        {
            $alpha = [int](10 + 8 * (7 - $i))
            $width = $s * 0.030 * $i
            $colour = [System.Drawing.Color]::FromArgb($alpha, 255, 45, 149)
            $pen = New-Object System.Drawing.Pen($colour, [float]$width)
            $g.DrawEllipse($pen, [float]($centre - $ringRadius), [float]($centre - $ringRadius), [float]($ringRadius * 2), [float]($ringRadius * 2))
            $pen.Dispose()
        }
    }

    # The rim, wherever there is room for it to read as a ring.
    if (-not $minimal)
    {
        $rimWidth = [Math]::Max($s * 0.055, 1.25)
        $rimPen = New-Object System.Drawing.Pen(
            [System.Drawing.ColorTranslator]::FromHtml('#FF2D95'),
            [float]$rimWidth)
        $g.DrawEllipse($rimPen, [float]($centre - $ringRadius), [float]($centre - $ringRadius), [float]($ringRadius * 2), [float]($ringRadius * 2))
        $rimPen.Dispose()
    }

    # Three bars: a voice. The part that has to survive being drawn small, so the smaller
    # the icon the more of the tile they take.
    if ($minimal)
    {
        $barWidth = [Math]::Max($s * 0.16, 2.0)
        $gap = $s * 0.11
        $heights = @(($s * 0.34), ($s * 0.58), ($s * 0.42))
    }
    elseif ($tiny)
    {
        $barWidth = [Math]::Max($s * 0.11, 2.0)
        $gap = $s * 0.085
        $heights = @(($s * 0.20), ($s * 0.34), ($s * 0.24))
    }
    else
    {
        $barWidth = $s * 0.075
        $gap = $s * 0.075
        $heights = @(($s * 0.20), ($s * 0.34), ($s * 0.24))
    }
    $cyan = New-Object System.Drawing.SolidBrush([System.Drawing.ColorTranslator]::FromHtml('#00E5FF'))

    for ($i = 0; $i -lt 3; $i++)
    {
        $x = $centre + ($i - 1) * ($barWidth + $gap) - $barWidth / 2.0
        $h = $heights[$i]
        $y = $centre - $h / 2.0
        $bar = New-Object System.Drawing.RectangleF([float]$x, [float]$y, [float]$barWidth, [float]$h)
        $rounded = New-RoundedRect $bar ($barWidth / 2.0)
        $g.FillPath($cyan, $rounded)
        $rounded.Dispose()
    }

    $cyan.Dispose()
    $ground.Dispose()
    $path.Dispose()
    $g.Dispose()
    return $bitmap
}

# Render every size to PNG bytes first: an .ico is a directory of images, and each entry
# has to know how long its own image is before the file can be laid out.
$images = @()
foreach ($size in $sizes)
{
    $bitmap = New-Icon -Size $size
    $stream = New-Object System.IO.MemoryStream
    $bitmap.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
    $images += [pscustomobject]@{ Size = $size; Bytes = $stream.ToArray() }
    $stream.Dispose()
    $bitmap.Dispose()
}

$file = [System.IO.File]::Create($output)
$writer = New-Object System.IO.BinaryWriter($file)

# ICONDIR: reserved, type 1 (icon), image count.
$writer.Write([uint16]0)
$writer.Write([uint16]1)
$writer.Write([uint16]$images.Count)

# Each image's data starts after the directory, which is 6 bytes plus 16 per entry.
$offset = 6 + (16 * $images.Count)
foreach ($image in $images)
{
    # A byte of 0 means 256: the field is one byte and 256 does not fit.
    $dimension = if ($image.Size -ge 256) { 0 } else { $image.Size }

    $writer.Write([byte]$dimension)     # width
    $writer.Write([byte]$dimension)     # height
    $writer.Write([byte]0)              # palette size; 0 for truecolour
    $writer.Write([byte]0)              # reserved
    $writer.Write([uint16]1)            # colour planes
    $writer.Write([uint16]32)           # bits per pixel
    $writer.Write([uint32]$image.Bytes.Length)
    $writer.Write([uint32]$offset)

    $offset += $image.Bytes.Length
}

foreach ($image in $images)
{
    $writer.Write($image.Bytes)
}

$writer.Flush()
$writer.Dispose()
$file.Dispose()

Write-Host "wrote $output ($($images.Count) sizes: $($sizes -join ', '))"

# The window's title-bar icon comes from somewhere else entirely. MonoGame's DesktopGL
# backend loads an embedded Icon.bmp through SDL and falls back to its own if the game
# supplies none, so the .ico alone leaves the title bar showing MonoGame's default.
#
# 128 rather than 256: a BMP is uncompressed, so the larger size is a quarter of a
# megabyte committed to the repository for an image shown at title-bar scale.
$bmpPath = Join-Path $root 'Icon.bmp'
$bmp = New-Icon -Size 128
$bmp.Save($bmpPath, [System.Drawing.Imaging.ImageFormat]::Bmp)
$bmp.Dispose()

Write-Host "wrote $bmpPath (128px, for the window title bar)"
