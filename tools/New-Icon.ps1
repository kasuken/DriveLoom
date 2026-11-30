# Renders the geometry from the original SVG into a multi-resolution Windows icon.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, WindowsBase
$assets = Join-Path $PSScriptRoot '..\assets'
[xml]$svg = Get-Content -Raw (Join-Path $assets 'logo.svg')
$brush = [Windows.Media.BrushConverter]::new()
$frames = foreach ($size in 16, 24, 32, 48, 64, 128, 256) {
    $visual = [Windows.Media.DrawingVisual]::new()
    $dc = $visual.RenderOpen()
    $dc.PushTransform([Windows.Media.ScaleTransform]::new($size / 64, $size / 64))
    $dc.DrawRoundedRectangle($brush.ConvertFromString($svg.svg.rect.fill), $null, [Windows.Rect]::new(0,0,64,64), 13, 13)
    foreach ($path in $svg.svg.path) {
        $dc.DrawGeometry($brush.ConvertFromString($path.fill), $null, [Windows.Media.Geometry]::Parse($path.d))
    }
    $dc.Pop()
    $dc.Close()
    $bmp = [Windows.Media.Imaging.RenderTargetBitmap]::new($size, $size, 96, 96, [Windows.Media.PixelFormats]::Pbgra32)
    $bmp.Render($visual)
    $png = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    $png.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bmp))
    $ms = [IO.MemoryStream]::new()
    $png.Save($ms)
    [pscustomobject]@{Size=$size; Bytes=$ms.ToArray()}
    $ms.Dispose()
}
$writer = [IO.BinaryWriter]::new([IO.File]::Create((Join-Path $assets 'driveloom.ico')))
try {
    $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$frames.Count)
    $offset = 6 + 16 * $frames.Count
    foreach ($frame in $frames) {
        $w = [byte]($frame.Size % 256)
        $writer.Write($w); $writer.Write($w); $writer.Write([uint16]0)
        $writer.Write([uint16]1); $writer.Write([uint16]32)
        $writer.Write([uint32]$frame.Bytes.Length); $writer.Write([uint32]$offset)
        $offset += $frame.Bytes.Length
    }
    foreach ($frame in $frames) { $writer.Write([byte[]]$frame.Bytes) }
} finally { $writer.Dispose() }
