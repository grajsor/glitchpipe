# app-icon.ps1 - draws app.ico, the header's app mark (DESIGNGUIDE 7.1) as
# the exe's icon: a Bg rounded square, BtnLine outline, ">_" in Acc.
#   pwsh -STA -File src\Ssh.App\app-icon.ps1
# Classic 32-bit frames up to 48 px (any loader reads them), PNG for 256.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, WindowsBase

function Brush([string]$hex) { [Windows.Media.SolidColorBrush]::new([Windows.Media.ColorConverter]::ConvertFromString($hex)) }
$bg = Brush '#14161A'     # Bg
$line = Brush '#3B4457'   # BtnLine
$acc = Brush '#6EA8FE'    # Acc

function Render([int]$size) {
    $visual = [Windows.Media.DrawingVisual]::new()
    $dc = $visual.RenderOpen()
    $edge = [Math]::Max(1.0, $size / 20)
    $half = $edge / 2
    $dc.DrawRoundedRectangle($bg, [Windows.Media.Pen]::new($line, $edge),
        [Windows.Rect]::new($half, $half, $size - $edge, $size - $edge), $size * 0.2, $size * 0.2)

    $pen = [Windows.Media.Pen]::new($acc, [Math]::Max(1.5, $size * 0.09))
    $pen.StartLineCap = $pen.EndLineCap = $pen.LineJoin = 'Round'
    function P([double]$x, [double]$y) { [Windows.Point]::new($x * $size, $y * $size) }
    $chevron = [Windows.Media.StreamGeometry]::new()
    $g = $chevron.Open()
    $g.BeginFigure((P 0.26 0.32), $false, $false)
    $g.LineTo((P 0.46 0.5), $true, $true)
    $g.LineTo((P 0.26 0.68), $true, $true)
    $g.Close()
    $dc.DrawGeometry($null, $pen, $chevron)
    $dc.DrawLine($pen, (P 0.54 0.68), (P 0.76 0.68))
    $dc.Close()

    $bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new($size, $size, 96, 96, [Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $bitmap
}

function Dib([Windows.Media.Imaging.BitmapSource]$bitmap) {
    # BITMAPINFOHEADER (height doubled for the mask), BGRA bottom-up, empty AND mask.
    $size = $bitmap.PixelWidth
    $straight = [Windows.Media.Imaging.FormatConvertedBitmap]::new($bitmap, [Windows.Media.PixelFormats]::Bgra32, $null, 0)
    $pixels = [byte[]]::new($size * $size * 4)
    $straight.CopyPixels($pixels, $size * 4, 0)
    $stream = [IO.MemoryStream]::new()
    $w = [IO.BinaryWriter]::new($stream)
    $w.Write([int]40); $w.Write([int]$size); $w.Write([int]($size * 2)); $w.Write([int16]1); $w.Write([int16]32)
    $w.Write([int]0); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0)
    for ($row = $size - 1; $row -ge 0; $row--) { $w.Write($pixels, $row * $size * 4, $size * 4) }
    $w.Write([byte[]]::new([Math]::Ceiling($size / 32) * 4 * $size))
    $w.Flush()
    , $stream.ToArray()
}

function Png([Windows.Media.Imaging.BitmapSource]$bitmap) {
    $encoder = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $stream = [IO.MemoryStream]::new()
    $encoder.Save($stream)
    , $stream.ToArray()
}

$sizes = 16, 20, 24, 32, 40, 48, 256
$frames = [Collections.Generic.List[byte[]]]::new()
foreach ($s in $sizes) { $frames.Add($(if ($s -ge 256) { Png (Render $s) } else { Dib (Render $s) })) }

$out = [IO.MemoryStream]::new()
$w = [IO.BinaryWriter]::new($out)
$w.Write([int16]0); $w.Write([int16]1); $w.Write([int16]$sizes.Count)
$offset = 6 + (16 * $sizes.Count)
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i] % 256   # 256 is written as 0
    $w.Write([byte]$s); $w.Write([byte]$s); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([int16]1); $w.Write([int16]32); $w.Write([int]$frames[$i].Length); $w.Write([int]$offset)
    $offset += $frames[$i].Length
}
foreach ($f in $frames) { $w.Write($f) }
$w.Flush()
[IO.File]::WriteAllBytes((Join-Path $PSScriptRoot 'app.ico'), $out.ToArray())
