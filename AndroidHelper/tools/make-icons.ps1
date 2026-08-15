# Draws the launcher icon at every density the platform asks for.
#
# The icon is generated rather than checked in as art so that a change to the palette in
# NeonTheme can be mirrored here by editing three colour strings, instead of by opening
# an image editor and exporting five files by hand.
#
# Run from the AndroidHelper folder:  pwsh -File tools/make-icons.ps1

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Drawing

$root = Split-Path -Parent $PSScriptRoot
$resources = Join-Path $root 'Resources'

# Density buckets, and the launcher icon edge each one wants.
$targets = @(
    @{ Folder = 'mipmap-mdpi';    Size = 48   },
    @{ Folder = 'mipmap-hdpi';    Size = 72   },
    @{ Folder = 'mipmap-xhdpi';   Size = 96   },
    @{ Folder = 'mipmap-xxhdpi';  Size = 144  },
    @{ Folder = 'mipmap-xxxhdpi'; Size = 192  }
)

function New-Icon
{
    param([int] $Size)

    $bitmap = New-Object System.Drawing.Bitmap($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bitmap)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic

    $s = [double] $Size

    # Ground: a rounded square, so the icon still reads as one shape on launchers that
    # do not apply their own mask.
    $radius = $s * 0.22
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $radius * 2
    $path.AddArc(0, 0, $d, $d, 180, 90)
    $path.AddArc($s - $d, 0, $d, $d, 270, 90)
    $path.AddArc($s - $d, $s - $d, $d, $d, 0, 90)
    $path.AddArc(0, $s - $d, $d, $d, 90, 90)
    $path.CloseFigure()

    $rect = New-Object System.Drawing.RectangleF(0, 0, [float]$s, [float]$s)
    $ground = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $rect,
        [System.Drawing.ColorTranslator]::FromHtml('#2A0F4D'),
        [System.Drawing.ColorTranslator]::FromHtml('#07050F'),
        [System.Drawing.Drawing2D.LinearGradientMode]::ForwardDiagonal)
    $g.FillPath($ground, $path)

    $centre = $s / 2.0

    # The halo, faked with a stack of widening translucent rings. GDI+ has no blur.
    $ringRadius = $s * 0.33
    for ($i = 6; $i -ge 1; $i--)
    {
        $alpha = [int](10 + 8 * (7 - $i))
        $width = $s * 0.030 * $i
        $colour = [System.Drawing.Color]::FromArgb($alpha, 255, 45, 149)
        $pen = New-Object System.Drawing.Pen($colour, [float]$width)
        $g.DrawEllipse($pen, [float]($centre - $ringRadius), [float]($centre - $ringRadius), [float]($ringRadius * 2), [float]($ringRadius * 2))
        $pen.Dispose()
    }

    # The rim itself.
    $rimPen = New-Object System.Drawing.Pen(
        [System.Drawing.ColorTranslator]::FromHtml('#FF2D95'),
        [float]($s * 0.055))
    $g.DrawEllipse($rimPen, [float]($centre - $ringRadius), [float]($centre - $ringRadius), [float]($ringRadius * 2), [float]($ringRadius * 2))
    $rimPen.Dispose()

    # Three bars: a voice, and the only part of the icon that has to survive being drawn
    # at 48 pixels, so they are thick and widely spaced.
    $barWidth = $s * 0.075
    $gap = $s * 0.075
    $heights = @(($s * 0.20), ($s * 0.34), ($s * 0.24))
    $cyan = New-Object System.Drawing.SolidBrush([System.Drawing.ColorTranslator]::FromHtml('#00E5FF'))

    for ($i = 0; $i -lt 3; $i++)
    {
        $x = $centre + ($i - 1) * ($barWidth + $gap) - $barWidth / 2.0
        $h = $heights[$i]
        $y = $centre - $h / 2.0
        $bar = New-Object System.Drawing.RectangleF([float]$x, [float]$y, [float]$barWidth, [float]$h)
        $g.FillPath($cyan, (New-RoundedRect $bar ($barWidth / 2.0)))
    }

    $cyan.Dispose()
    $ground.Dispose()
    $path.Dispose()
    $g.Dispose()
    return $bitmap
}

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

foreach ($target in $targets)
{
    $folder = Join-Path $resources $target.Folder
    if (-not (Test-Path $folder))
    {
        New-Item -ItemType Directory -Path $folder | Out-Null
    }

    $bitmap = New-Icon -Size $target.Size
    $file = Join-Path $folder 'appicon.png'
    $bitmap.Save($file, [System.Drawing.Imaging.ImageFormat]::Png)
    $bitmap.Dispose()

    Write-Host "wrote $file ($($target.Size)px)"
}

Write-Host 'done'
