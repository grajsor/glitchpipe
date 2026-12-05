# app-icon.ps1 - draws app.ico from AppMark.xaml, the same mark the header
# shows: two linked ends on a navy tile, the line between them a chevron.
#   pwsh -STA -File src\Ssh.App\app-icon.ps1
# Classic 32-bit frames up to 48 px (any loader reads them), PNG for 256.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase

$reader = [IO.File]::OpenRead((Join-Path $PSScriptRoot 'AppMark.xaml'))
try {
    $mark = ([Windows.Markup.XamlReader]::Load($reader))['AppMark']
}
finally {
    $reader.Dispose()
}

function Render([int]$size) {
    $visual = [Windows.Media.DrawingVisual]::new()
    $dc = $visual.RenderOpen()
    $dc.DrawImage($mark, [Windows.Rect]::new(0, 0, $size, $size))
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
