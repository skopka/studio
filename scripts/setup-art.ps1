# Regenerate the checked-in Inno Setup panels on Windows with pwsh -STA.
# The installer build itself only needs the PNGs.
using namespace System.Windows
using namespace System.Windows.Media
using namespace System.Windows.Media.Imaging

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore
$assets = Join-Path $PSScriptRoot '../Assets'
$brand = [xml](Get-Content "$assets/Brand.axaml" -Raw)
$resources = $brand.Styles.'Styles.Resources'.ResourceDictionary
$mark = [Geometry]::Parse($resources.StreamGeometry.InnerText)

foreach ($theme in $resources.'ResourceDictionary.ThemeDictionaries'.ResourceDictionary) {
    $brush = @{}
    foreach ($item in $theme.SolidColorBrush) { $brush[$item.Key] = [Brush]$item.InnerText }
    $dark = $theme.Key -eq 'Dark'
    $name = $theme.Key.ToLowerInvariant()
    $canvas = [DrawingVisual]::new()
    $dc = $canvas.RenderOpen()
    # Inno Setup uses a 164 x 314 panel. Render at 4x for high DPI displays.
    $dc.PushTransform([ScaleTransform]::new(4,4))
    $bounds = [Rect]::new(0,0,164,314)
    $dc.PushClip([RectangleGeometry]::new($bounds))
    $dc.DrawRectangle($brush.Canvas, $null, $bounds)
    $wash = [RadialGradientBrush]::new($brush.Tint.Color, $brush.Canvas.Color)
    $wash.RadiusX = 0.8
    $wash.RadiusY = 0.57
    $dc.DrawRectangle($wash, $null, $bounds)

    # The site's wave motif, laid out around the mark for a portrait panel.
    $ink = $brush.AccentInk.Clone()
    $ink.Opacity = if ($dark) { 0.49 } else { 0.38 }
    $pen = [Pen]::new($ink,0.55)
    for ($i = 0; $i -lt 25; $i++) {
        $top = "M-12,$(10+3*$i) C42,$(108-2*$i) 95,$(68+2*$i) 176,$(-24+3*$i)"
        $bottom = "M-12,$(257+3*$i) C48,$(163+4*$i) 94,$(308-3*$i) 176,$(211+3*$i)"
        $dc.DrawGeometry($null, $pen, [Geometry]::Parse("$top $bottom"))
    }

    $dc.PushTransform([TranslateTransform]::new(39.6,120.2))
    $dc.PushTransform([ScaleTransform]::new(0.8,0.8))
    $dc.DrawGeometry($brush.AccentInk, $null, $mark)
    $dc.Pop()
    $dc.Pop()
    $dc.Pop()
    $dc.Pop()
    $dc.Close()

    $bitmap = [RenderTargetBitmap]::new(656,1256,96,96,[PixelFormats]::Pbgra32)
    $bitmap.Render($canvas)
    $png = [PngBitmapEncoder]::new()
    $png.Frames.Add([BitmapFrame]::Create($bitmap))
    $stream = [IO.File]::Create("$assets/setup-$name.png")
    try { $png.Save($stream) } finally { $stream.Dispose() }
}
