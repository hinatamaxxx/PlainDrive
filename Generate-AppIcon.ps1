# Generates PlainDrive's Sky-Blue / Cyan Cloud + USB Connector multi-resolution .ico files
# using vector WPF DrawingVisual (zero padlock, zero shield, zero amber/gold).
# Also provides Draw-Icon / Draw-ExplorerIcon / Brush helpers when dot-sourced with -LibraryOnly by Generate-StoreAssets.ps1.
param(
    [switch]$LibraryOnly
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase

function Brush([string]$hex) {
    $b = [Windows.Media.SolidColorBrush]::new([Windows.Media.ColorConverter]::ConvertFromString($hex))
    $b.Freeze()
    return $b
}

function Grad([string]$c1, [string]$c2, [double]$x1 = 0, [double]$y1 = 0, [double]$x2 = 1, [double]$y2 = 1) {
    $g = [Windows.Media.LinearGradientBrush]::new(
        [Windows.Media.ColorConverter]::ConvertFromString($c1),
        [Windows.Media.ColorConverter]::ConvertFromString($c2),
        [Windows.Point]::new($x1, $y1),
        [Windows.Point]::new($x2, $y2))
    $g.Freeze()
    return $g
}

function Draw-UsbBadge([Windows.Media.DrawingContext]$dc, [double]$cx, [double]$cy, [double]$r, [bool]$dev = $false) {
    $rimPen = [Windows.Media.Pen]::new((Brush '#F0F9FF'), [Math]::Max(1.0, $r * 0.14))
    $rimPen.Freeze()
    $bg = if ($dev) { Grad '#C084FC' '#7E22CE' 0 0 1 1 } else { Grad '#06B6D4' '#0E7490' 0 0 1 1 }
    $dc.DrawEllipse($bg, $rimPen, [Windows.Point]::new($cx, $cy), $r, $r)

    $white = Brush '#FFFFFF'
    $stroke = [Math]::Max(1.2, $r * 0.13)
    $pen = [Windows.Media.Pen]::new($white, $stroke)
    $pen.StartLineCap = [Windows.Media.PenLineCap]::Round
    $pen.EndLineCap = [Windows.Media.PenLineCap]::Round
    $pen.LineJoin = [Windows.Media.PenLineJoin]::Round
    $pen.Freeze()

    # Main vertical stem
    $topY = $cy - $r * 0.50
    $botY = $cy + $r * 0.44
    $dc.DrawLine($pen, [Windows.Point]::new($cx, $botY), [Windows.Point]::new($cx, $topY))

    # Top triangle arrowhead
    $tri = [Windows.Media.StreamGeometry]::new()
    $tctx = $tri.Open()
    $tctx.BeginFigure([Windows.Point]::new($cx, $cy - $r * 0.68), $true, $true)
    $tctx.LineTo([Windows.Point]::new($cx - $r * 0.19, $cy - $r * 0.40), $true, $false)
    $tctx.LineTo([Windows.Point]::new($cx + $r * 0.19, $cy - $r * 0.40), $true, $false)
    $tctx.Close()
    $tri.Freeze()
    $dc.DrawGeometry($white, $null, $tri)

    # Bottom circle
    $dc.DrawEllipse($white, $null, [Windows.Point]::new($cx, $botY), $r * 0.16, $r * 0.16)

    # Left branch -> circle
    $leftX = $cx - $r * 0.38
    $leftY = $cy - $r * 0.12
    $dc.DrawLine($pen, [Windows.Point]::new($cx, $cy + $r * 0.16), [Windows.Point]::new($leftX, $cy + $r * 0.02))
    $dc.DrawLine($pen, [Windows.Point]::new($leftX, $cy + $r * 0.02), [Windows.Point]::new($leftX, $leftY))
    $dc.DrawEllipse($white, $null, [Windows.Point]::new($leftX, $leftY - $r * 0.04), $r * 0.12, $r * 0.12)

    # Right branch -> square
    $rightX = $cx + $r * 0.38
    $rightY = $cy - $r * 0.22
    $dc.DrawLine($pen, [Windows.Point]::new($cx, $cy + $r * 0.02), [Windows.Point]::new($rightX, $cy - $r * 0.10))
    $dc.DrawLine($pen, [Windows.Point]::new($rightX, $cy - $r * 0.10), [Windows.Point]::new($rightX, $rightY))
    $sq = $r * 0.21
    $dc.DrawRoundedRectangle($white, $null, [Windows.Rect]::new($rightX - $sq / 2, $rightY - $sq / 2, $sq, $sq), $r * 0.04, $r * 0.04)
}

function Draw-SyncBadge([Windows.Media.DrawingContext]$dc, [double]$cx, [double]$cy, [double]$r) {
    $bg = Grad '#2DD4BF' '#0F766E' 0 0 1 1
    $rim = [Windows.Media.Pen]::new((Brush '#F0FDFA'), [Math]::Max(1.0, $r * 0.14))
    $rim.Freeze()
    $dc.DrawEllipse($bg, $rim, [Windows.Point]::new($cx, $cy), $r, $r)

    $pen = [Windows.Media.Pen]::new((Brush '#FFFFFF'), [Math]::Max(1.2, $r * 0.18))
    $pen.StartLineCap = [Windows.Media.PenLineCap]::Round
    $pen.EndLineCap = [Windows.Media.PenLineCap]::Round
    $pen.Freeze()

    $ar = $r * 0.50
    $arc1 = [Windows.Media.StreamGeometry]::new()
    $c1 = $arc1.Open()
    $c1.BeginFigure([Windows.Point]::new($cx - $ar, $cy), $false, $false)
    $c1.ArcTo([Windows.Point]::new($cx + $ar * 0.72, $cy - $ar * 0.68), [Windows.Size]::new($ar, $ar), 0, $false, [Windows.Media.SweepDirection]::Clockwise, $true, $false)
    $c1.Close()
    $arc1.Freeze()
    $dc.DrawGeometry($null, $pen, $arc1)

    $arc2 = [Windows.Media.StreamGeometry]::new()
    $c2 = $arc2.Open()
    $c2.BeginFigure([Windows.Point]::new($cx + $ar, $cy), $false, $false)
    $c2.ArcTo([Windows.Point]::new($cx - $ar * 0.72, $cy + $ar * 0.68), [Windows.Size]::new($ar, $ar), 0, $false, [Windows.Media.SweepDirection]::Clockwise, $true, $false)
    $c2.Close()
    $arc2.Freeze()
    $dc.DrawGeometry($null, $pen, $arc2)
}

function Draw-Icon([Windows.Media.DrawingContext]$dc, [double]$size, [bool]$syncing = $false, [bool]$dev = $false) {
    $s = $size / 48.0
    $dc.PushTransform([Windows.Media.ScaleTransform]::new($s, $s))

    # Cloud silhouette (Sky-Blue / Cyan, or Teal-Purple for DEV builds)
    $backGrad = if ($dev) { Grad '#5EEAD4' '#0F766E' 0.2 0 0.8 1 } else { Grad '#38BDF8' '#0284C7' 0.2 0 0.8 1 }
    $frontGrad = if ($dev) { Grad '#99F6E4' '#14B8A6' 0.1 0.1 0.9 1 } else { Grad '#7DD3FC' '#0EA5E9' 0.1 0.1 0.9 1 }
    $highGrad = if ($dev) { Grad '#CCFBF1' '#2DD4BF' 0 0 0.9 1 } else { Grad '#E0F2FE' '#38BDF8' 0 0 0.9 1 }

    $cloudGeo = [Windows.Media.Geometry]::Parse('M 8.0,35.5 A 7.8,7.8 0 0 1 7.8,19.9 A 13.0,13.0 0 1 1 33.4,18.2 A 8.4,8.4 0 0 1 33.2,35.5 Z')
    $cloudGeo.Freeze()

    # Back top dome
    $dc.DrawEllipse($backGrad, $null, [Windows.Point]::new(20.6, 19.8), 13.0, 13.0)
    # Main cloud body
    $dc.DrawGeometry($frontGrad, $null, $cloudGeo)

    # Soft highlight puff clipped inside cloud
    $dc.PushClip($cloudGeo)
    $dc.DrawEllipse($highGrad, $null, [Windows.Point]::new(11.5, 29.0), 10.5, 9.2)
    $dc.Pop()

    # USB Connector / Trident badge (bottom-right)
    Draw-UsbBadge $dc 35.8 33.2 10.6 $dev

    if ($syncing) {
        Draw-SyncBadge $dc 12.2 13.0 7.4
    }

    $dc.Pop()
}

function Draw-ExplorerIcon([Windows.Media.DrawingContext]$dc, [double]$size, [bool]$dev = $false) {
    $s = $size / 48.0
    $dc.PushTransform([Windows.Media.ScaleTransform]::new($s, $s))

    $backFolder = if ($dev) { Grad '#2DD4BF' '#0F766E' 0 0 1 1 } else { Grad '#0EA5E9' '#0369A1' 0 0 1 1 }
    $frontFolder = if ($dev) { Grad '#99F6E4' '#14B8A6' 0 0 0.9 1 } else { Grad '#7DD3FC' '#0284C7' 0 0 0.9 1 }
    $tabLine = if ($dev) { Brush '#CCFBF1' } else { Brush '#E0F2FE' }

    # Back folder body + tab
    $backGeo = [Windows.Media.Geometry]::Parse('M 4,11 Q 4,8 7,8 L 17.5,8 Q 19.5,8 21,9.8 L 23,12 L 40,12 Q 43,12 43,15 L 43,36 Q 43,39 40,39 L 7,39 Q 4,39 4,36 Z')
    $backGeo.Freeze()
    $dc.DrawGeometry($backFolder, $null, $backGeo)

    # Front folder flap
    $frontRect = [Windows.Rect]::new(4, 15.5, 39, 23.5)
    $dc.DrawRoundedRectangle($frontFolder, $null, $frontRect, 3.2, 3.2)

    # Top subtle highlight edge on front flap
    $dc.DrawRoundedRectangle($tabLine, $null, [Windows.Rect]::new(5.5, 16.5, 36, 1.4), 0.7, 0.7)

    # USB badge at bottom-right
    Draw-UsbBadge $dc 35.8 33.2 10.6 $dev

    $dc.Pop()
}

function Render-PngBytes([int]$size, [scriptblock]$draw) {
    $visual = [Windows.Media.DrawingVisual]::new()
    $dc = $visual.RenderOpen()
    & $draw $dc $size
    $dc.Close()
    $bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new($size, $size, 96, 96, [Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $encoder = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $ms = [IO.MemoryStream]::new()
    try {
        $encoder.Save($ms)
        $bytes = $ms.ToArray()
        return ,$bytes
    }
    finally {
        $ms.Dispose()
    }
}

function Write-Ico([string]$path, [int[]]$sizes, [scriptblock]$draw) {
    $frames = [System.Collections.Generic.List[object]]::new()
    foreach ($sz in $sizes) {
        [byte[]]$png = Render-PngBytes $sz $draw
        if ($png.Length -lt 64) { throw "PNG render for size $sz produced only $($png.Length) bytes." }
        $frames.Add([PSCustomObject]@{ Size = $sz; Bytes = $png })
    }
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path)) | Out-Null
    $fs = [IO.File]::Create($path)
    $bw = [IO.BinaryWriter]::new($fs)
    try {
        # ICONDIR header
        $bw.Write([uint16]0)
        $bw.Write([uint16]1)
        $bw.Write([uint16]$frames.Count)
        $offset = 6 + 16 * $frames.Count
        foreach ($f in $frames) {
            [byte[]]$data = $f.Bytes
            $dim = if ($f.Size -ge 256) { [byte]0 } else { [byte]$f.Size }
            $bw.Write($dim)
            $bw.Write($dim)
            $bw.Write([byte]0)
            $bw.Write([byte]0)
            $bw.Write([uint16]1)
            $bw.Write([uint16]32)
            $bw.Write([uint32]$data.Length)
            $bw.Write([uint32]$offset)
            $offset += $data.Length
        }
        foreach ($f in $frames) {
            [byte[]]$data = $f.Bytes
            $bw.Write($data)
        }
    }
    finally {
        $bw.Dispose()
        $fs.Dispose()
    }
}

if (-not $LibraryOnly) {
    $assets = Join-Path $PSScriptRoot 'src\CryptDrive\Assets'
    $sizes = @(16, 20, 24, 32, 48, 64, 128, 256)
    Write-Ico (Join-Path $assets 'PlainDrive.ico') $sizes { param($dc, $sz) Draw-Icon $dc $sz $false $false }
    Write-Ico (Join-Path $assets 'PlainDrive-sync.ico') $sizes { param($dc, $sz) Draw-Icon $dc $sz $true $false }
    Write-Ico (Join-Path $assets 'PlainDrive-explorer.ico') $sizes { param($dc, $sz) Draw-ExplorerIcon $dc $sz $false }
    Write-Ico (Join-Path $assets 'PlainDrive-dev.ico') $sizes { param($dc, $sz) Draw-Icon $dc $sz $false $true }
    Write-Ico (Join-Path $assets 'PlainDrive-sync-dev.ico') $sizes { param($dc, $sz) Draw-Icon $dc $sz $true $true }
    Write-Ico (Join-Path $assets 'PlainDrive-explorer-dev.ico') $sizes { param($dc, $sz) Draw-ExplorerIcon $dc $sz $true }
    "Generated 6 PlainDrive*.ico files in $assets"
}
