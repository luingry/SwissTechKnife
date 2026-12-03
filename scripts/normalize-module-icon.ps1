<#
    Turns a module icon into a catalog tile image (docs/DESIGN_SYSTEM.md, "Module tile images"):
    a 256x256, fully opaque, full-bleed square PNG. The host fills the whole tile with it and
    rounds the corners itself, so the image must not carry its own margin, plate or corners.

      - Icon on its own plate (an app icon with rounded corners and a transparent margin):
        cropped to the plate, its rounded corners filled with the plate color, scaled to 256.
        Its color near the top edge is the tile color (-Background is ignored).
      - Glyph on a transparent background: centered on -Background, its larger side at
        -GlyphScale of the tile.

    Usage: powershell -File scripts/normalize-module-icon.ps1 -Source icon.png [-Output catalog/icons/x.png] [-Background '#ECE6DD']
    Prints the tile color to use as the catalog entry's iconBackground.
#>
param(
    [Parameter(Mandatory = $true)][string]$Source,
    [string]$Output = $Source,
    [string]$Background,
    [double]$GlyphScale = 0.62,
    [int]$Size = 256
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$bytes = [IO.File]::ReadAllBytes((Resolve-Path $Source))
$ms = New-Object IO.MemoryStream (, $bytes)
$loaded = [Drawing.Image]::FromStream($ms)
$src = New-Object Drawing.Bitmap $loaded.Width, $loaded.Height, ([Drawing.Imaging.PixelFormat]::Format32bppArgb)
$g = [Drawing.Graphics]::FromImage($src); $g.DrawImage($loaded, 0, 0, $loaded.Width, $loaded.Height); $g.Dispose()
$loaded.Dispose(); $ms.Dispose()

# Alpha channel into an array (LockBits: GetPixel is too slow).
$w = $src.Width; $h = $src.Height
$data = $src.LockBits((New-Object Drawing.Rectangle 0, 0, $w, $h), 'ReadOnly', ([Drawing.Imaging.PixelFormat]::Format32bppArgb))
$px = New-Object byte[] ($data.Stride * $h)
[Runtime.InteropServices.Marshal]::Copy($data.Scan0, $px, 0, $px.Length)
$stride = $data.Stride
$src.UnlockBits($data)
function A([int]$x, [int]$y) { $px[$y * $stride + $x * 4 + 3] }
function C([int]$x, [int]$y) { $i = $y * $stride + $x * 4; [Drawing.Color]::FromArgb(255, $px[$i + 2], $px[$i + 1], $px[$i]) }

# Bounding box of visible pixels.
$minX = $w; $minY = $h; $maxX = -1; $maxY = -1
for ($y = 0; $y -lt $h; $y++) { for ($x = 0; $x -lt $w; $x++) {
    if ((A $x $y) -gt 16) { if ($x -lt $minX) { $minX = $x }; if ($x -gt $maxX) { $maxX = $x }; if ($y -lt $minY) { $minY = $y }; if ($y -gt $maxY) { $maxY = $y } }
} }
if ($maxX -lt 0) { throw "$Source is empty." }

# A plate is opaque at the middle of every edge of the bounding box and roughly square.
$cx = [int](($minX + $maxX) / 2); $cy = [int](($minY + $maxY) / 2)
$edges = @(@($cx, ($minY + 2)), @($cx, ($maxY - 2)), @(($minX + 2), $cy), @(($maxX - 2), $cy))
$bw = $maxX - $minX + 1; $bh = $maxY - $minY + 1
$isPlate = ([Math]::Abs($bw - $bh) -le 0.04 * [Math]::Max($bw, $bh)) -and (@($edges | Where-Object { (A $_[0] $_[1]) -lt 250 }).Count -eq 0)

$out = New-Object Drawing.Bitmap $Size, $Size, ([Drawing.Imaging.PixelFormat]::Format32bppArgb)
$g = [Drawing.Graphics]::FromImage($out)
$g.InterpolationMode = 'HighQualityBicubic'; $g.PixelOffsetMode = 'HighQuality'; $g.SmoothingMode = 'HighQuality'; $g.CompositingQuality = 'HighQuality'
$attr = New-Object Drawing.Imaging.ImageAttributes
$attr.SetWrapMode([Drawing.Drawing2D.WrapMode]::TileFlipXY)   # no darkened edges when scaling

if ($isPlate) {
    # Walk the diagonal from each corner until the plate is opaque: that inset clears its rounded corner.
    $inset = 0
    foreach ($corner in @(@($minX, $minY, 1, 1), @($maxX, $minY, -1, 1), @($minX, $maxY, 1, -1), @($maxX, $maxY, -1, -1))) {
        $t = 0
        while ($t -lt $bw / 2 -and (A ($corner[0] + $corner[2] * $t) ($corner[1] + $corner[3] * $t)) -lt 255) { $t++ }
        if ($t -gt $inset) { $inset = $t }
    }
    $inset += 2
    # Keep the whole plate (and the artwork's own margin) but fill its rounded corners, each with
    # the plate color just inside it: the host's corner radius then clips them away again.
    $q = [int][Math]::Ceiling($bw / 2)
    foreach ($corner in @(@($minX, $minY, 1, 1), @($maxX, $minY, -1, 1), @($minX, $maxY, 1, -1), @($maxX, $maxY, -1, -1))) {
        $fill = C ($corner[0] + $corner[2] * $inset) ($corner[1] + $corner[3] * $inset)
        for ($dy = 0; $dy -lt $q; $dy++) { for ($dx = 0; $dx -lt $q; $dx++) {
            $x = $corner[0] + $corner[2] * $dx; $y = $corner[1] + $corner[3] * $dy
            if ($x -lt $minX -or $x -gt $maxX -or $y -lt $minY -or $y -gt $maxY) { continue }
            $i = $y * $stride + $x * 4; $a = $px[$i + 3]
            if ($a -eq 255) { continue }
            $k = $a / 255.0
            $px[$i] = [byte]($px[$i] * $k + $fill.B * (1 - $k)); $px[$i + 1] = [byte]($px[$i + 1] * $k + $fill.G * (1 - $k))
            $px[$i + 2] = [byte]($px[$i + 2] * $k + $fill.R * (1 - $k)); $px[$i + 3] = 255
        } }
    }
    $data = $src.LockBits((New-Object Drawing.Rectangle 0, 0, $w, $h), 'WriteOnly', ([Drawing.Imaging.PixelFormat]::Format32bppArgb))
    [Runtime.InteropServices.Marshal]::Copy($px, 0, $data.Scan0, $px.Length)
    $src.UnlockBits($data)
    $side = [Math]::Min($bw, $bh)
    $sx = [int]($minX + ($bw - $side) / 2); $sy = [int]($minY + ($bh - $side) / 2)
    $tile = C $cx ($minY + $inset)
    $Background = '#{0:X2}{1:X2}{2:X2}' -f $tile.R, $tile.G, $tile.B   # the plate is the tile
    $g.Clear([Drawing.ColorTranslator]::FromHtml($Background))
    $g.DrawImage($src, (New-Object Drawing.Rectangle 0, 0, $Size, $Size), $sx, $sy, $side, $side, 'Pixel', $attr)
    $kind = 'plate (corners filled)'
} else {
    if (-not $Background) { throw "$Source is a glyph on a transparent background: pass -Background with its tile color." }
    $bg = [Drawing.ColorTranslator]::FromHtml($Background)
    $g.Clear($bg)
    $scale = $GlyphScale * $Size / [Math]::Max($bw, $bh)
    $dw = $bw * $scale; $dh = $bh * $scale
    $dest = New-Object Drawing.Rectangle ([int](($Size - $dw) / 2)), ([int](($Size - $dh) / 2)), ([int]$dw), ([int]$dh)
    $g.DrawImage($src, $dest, $minX, $minY, $bw, $bh, 'Pixel', $attr)
    $kind = 'glyph'
}
$g.Dispose()

$dir = Split-Path -Parent ([IO.Path]::GetFullPath($Output))
New-Item -ItemType Directory -Force $dir | Out-Null
$out.Save([IO.Path]::GetFullPath($Output), [Drawing.Imaging.ImageFormat]::Png)
$out.Dispose(); $src.Dispose()
Write-Output ("{0}: {1} -> {2}, iconBackground {3}" -f (Split-Path -Leaf $Source), $kind, $Output, $Background.ToUpperInvariant())
