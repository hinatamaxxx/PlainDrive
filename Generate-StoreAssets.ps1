# Renders the Microsoft Store's images of PlainDrive from the same vector drawing as the app icon (Generate-AppIcon.ps1),
# each at its own pixel size (nothing is scaled down from a bitmap, so no size is blurry):
#   src\CryptDrive\StorePackage\Assets\   what the package carries (the manifest names them; resources.pri picks the size)
#     StoreLogo.scale-*.png                   50 x 50 at 100 % ... 200 x 200 at 400 %
#     Square44x44Logo.scale-*.png             44 x 44 at 100 % ... (Start menu's list, the title bar)
#     Square44x44Logo.targetsize-*.png        16 ... 256 px, with _altform-unplated and _altform-lightunplated (the taskbar,
#                                             Settings > Apps: the icon itself, no plate)
#     Square71x71Logo / Square150x150Logo / Wide310x150Logo .scale-*.png   the Start menu's tiles
#   artifacts\store-assets\               what Partner Center's Store listing asks for
#     BoxArt-300x300.png (the Store logo), SquareArt-1080x1080.png (1:1 box art), PosterArt-720x1080.png (2:3 poster art), SuperHeroArt-1920x1080.png (16:9 super hero art)
# The screenshots (<locale>\Screenshot-*.png, 1920 x 1080: the PlainDrive Explorer, the window's pages, the transfer window and the notification area's panel, light and dark ('-dark'), in the 12 listing languages ja-jp, en-us, zh-cn, zh-tw, ko-kr, es-es, pt-br, fr-fr, de-de, id-id, th-th, vi-vn) are drawn by the tests' StoreScreenshots (Pack-StoreMsix.ps1).
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Generate-AppIcon.ps1') -LibraryOnly

$packageAssets = Join-Path $PSScriptRoot 'src\CryptDrive\StorePackage\Assets'
$listing = Join-Path $PSScriptRoot 'artifacts\store-assets'
foreach ($folder in @($packageAssets, $listing)) { [IO.Directory]::CreateDirectory($folder) | Out-Null }

function Save-Png([Windows.Media.DrawingVisual]$visual, [int]$width, [int]$height, [string]$path, [bool]$opaque = $false) {
    $bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new($width, $height, 96, 96, [Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $source = if ($opaque) { [Windows.Media.Imaging.FormatConvertedBitmap]::new($bitmap, [Windows.Media.PixelFormats]::Rgb24, $null, 0) } else { $bitmap }
    $encoder = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($source))
    $stream = [IO.File]::Create($path)
    try { $encoder.Save($stream) } finally { $stream.Dispose() }
}

# The icon $iconSize pixels wide, centered on a transparent $width x $height image (rounded to whole pixels, so it stays sharp).
function Write-Tile([int]$width, [int]$height, [double]$iconSize, [string]$path, [bool]$explorer = $false) {
    $visual = [Windows.Media.DrawingVisual]::new()
    $dc = $visual.RenderOpen()
    $x = [Math]::Round(($width - $iconSize) / 2)
    $y = [Math]::Round(($height - $iconSize) / 2)
    $dc.PushTransform([Windows.Media.TranslateTransform]::new($x, $y))
    if ($explorer) { Draw-ExplorerIcon $dc $iconSize } else { Draw-Icon $dc $iconSize $false }
    $dc.Pop()
    $dc.Close()
    Save-Png $visual $width $height $path
}

$scales = @(100, 125, 150, 200, 400)
Get-ChildItem -LiteralPath $packageAssets -Filter *.png -ErrorAction SilentlyContinue | Remove-Item -Force
foreach ($scale in $scales) {
    $f = $scale / 100.0
    # The Store logo and the small app icon (shown on a plate): the icon with a little room around it, 1/24 of the side
    # on each edge (2 px at 44 and 50 px), since the drawing itself is full-bleed (as OneDrive's, see Generate-AppIcon.ps1).
    foreach ($tile in @(@('StoreLogo', 50), @('Square44x44Logo', 44))) {
        $side = [int][Math]::Round($tile[1] * $f)
        Write-Tile $side $side ($side - 2 * [Math]::Round($side / 24.0)) (Join-Path $packageAssets "$($tile[0]).scale-$scale.png")
    }
    $explorer44 = [int][Math]::Round(44 * $f)
    Write-Tile $explorer44 $explorer44 ($explorer44 - 2 * [Math]::Round($explorer44 / 24.0)) (Join-Path $packageAssets "ExplorerSquare44x44Logo.scale-$scale.png") $true
    # The tiles: the icon in the middle, as Windows' own tiles have it (about 60 % of the small side), the name below it.
    Write-Tile ([int][Math]::Round(71 * $f)) ([int][Math]::Round(71 * $f)) ([Math]::Round(48 * $f)) (Join-Path $packageAssets "Square71x71Logo.scale-$scale.png")
    Write-Tile ([int][Math]::Round(150 * $f)) ([int][Math]::Round(150 * $f)) ([Math]::Round(88 * $f)) (Join-Path $packageAssets "Square150x150Logo.scale-$scale.png")
    Write-Tile ([int][Math]::Round(310 * $f)) ([int][Math]::Round(150 * $f)) ([Math]::Round(88 * $f)) (Join-Path $packageAssets "Wide310x150Logo.scale-$scale.png")
    Write-Tile ([int][Math]::Round(71 * $f)) ([int][Math]::Round(71 * $f)) ([Math]::Round(48 * $f)) (Join-Path $packageAssets "ExplorerSquare71x71Logo.scale-$scale.png") $true
    Write-Tile ([int][Math]::Round(150 * $f)) ([int][Math]::Round(150 * $f)) ([Math]::Round(88 * $f)) (Join-Path $packageAssets "ExplorerSquare150x150Logo.scale-$scale.png") $true
}
# The taskbar's and Settings' icons (unplated): the icon itself at its full size, 1:1 with OneDrive's and File Explorer's.
foreach ($size in @(16, 20, 24, 30, 32, 36, 40, 48, 60, 64, 72, 80, 96, 256)) {
    foreach ($suffix in @('', '_altform-unplated', '_altform-lightunplated')) {
        Write-Tile $size $size $size (Join-Path $packageAssets "Square44x44Logo.targetsize-$size$suffix.png")
        Write-Tile $size $size $size (Join-Path $packageAssets "ExplorerSquare44x44Logo.targetsize-$size$suffix.png") $true
    }
}
"Package images: $((Get-ChildItem -LiteralPath $packageAssets -Filter *.png).Count) in $packageAssets"

# The Store listing's art: the icon on PlainDrive's sky-blue gradient, with the name (the poster), no other words (every language's listing shows it).
function Write-Art([int]$width, [int]$height, [double]$iconSize, [bool]$title, [string]$path) {
    $visual = [Windows.Media.DrawingVisual]::new()
    $dc = $visual.RenderOpen()
    $background = [Windows.Media.LinearGradientBrush]::new(
        [Windows.Media.ColorConverter]::ConvertFromString('#F0F9FF'), [Windows.Media.ColorConverter]::ConvertFromString('#BAE6FD'),
        [Windows.Point]::new(0, 0), [Windows.Point]::new(1, 1))
    $dc.DrawRectangle($background, $null, [Windows.Rect]::new(0, 0, $width, $height))
    $glow = [Windows.Media.RadialGradientBrush]::new([Windows.Media.ColorConverter]::ConvertFromString('#FFFFFFFF'), [Windows.Media.ColorConverter]::ConvertFromString('#00FFFFFF'))
    $centerY = if ($title) { $height * 0.42 } else { $height / 2 }
    $dc.DrawEllipse($glow, $null, [Windows.Point]::new($width / 2, $centerY), $iconSize * 0.75, $iconSize * 0.75)
    $dc.PushTransform([Windows.Media.TranslateTransform]::new([Math]::Round(($width - $iconSize) / 2), [Math]::Round($centerY - $iconSize / 2)))
    Draw-Icon $dc $iconSize $false
    $dc.Pop()
    if ($title) {
        $typeface = [Windows.Media.Typeface]::new([Windows.Media.FontFamily]::new('Segoe UI Variable Display, Segoe UI'), 'Normal', 'SemiBold', 'Normal')
        $text = [Windows.Media.FormattedText]::new('PlainDrive', [Globalization.CultureInfo]::InvariantCulture, 'LeftToRight', $typeface, [Math]::Min($width, $height) * 0.12,
            (Brush '#0C4A6E'), 1.0)
        $dc.DrawText($text, [Windows.Point]::new(($width - $text.Width) / 2, $centerY + $iconSize / 2 + $height * 0.04))
    }
    $dc.Close()
    Save-Png $visual $width $height $path $true
}
Write-Art 300 300 220 $false (Join-Path $listing 'BoxArt-300x300.png')
Write-Art 1080 1080 720 $false (Join-Path $listing 'SquareArt-1080x1080.png')
Write-Art 720 1080 460 $true (Join-Path $listing 'PosterArt-720x1080.png')
Write-Art 1920 1080 620 $true (Join-Path $listing 'SuperHeroArt-1920x1080.png')
"Store listing art: $listing"
