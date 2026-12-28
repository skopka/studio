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
    # The wizard places the stage list over the solid middle of this panel.
    $dc.PushTransform([ScaleTransform]::new(4,4))
    $bounds = [Rect]::new(0,0,208,500)
    $dc.PushClip([RectangleGeometry]::new($bounds))
    $dc.DrawRectangle($brush.Canvas, $null, $bounds)
    $ink = $brush.AccentInk.Clone()
    $ink.Opacity = if ($dark) { 0.46 } else { 0.34 }
    $pen = [Pen]::new($ink,0.7)
    for ($i = 0; $i -lt 28; $i++) {
        $wave = "M-12,$(440+3*$i) C60,$(339+5*$i) 124,$(503-3*$i) 220,$(382+4*$i)"
        $dc.DrawGeometry($null, $pen, [Geometry]::Parse($wave))
    }
    $dc.PushTransform([TranslateTransform]::new(25,30))
    $dc.PushTransform([ScaleTransform]::new(0.44,0.44))
    $dc.DrawGeometry($brush.AccentInk, $null, $mark)
    $dc.Pop()
    $dc.Pop()
    $dc.Pop()
    $dc.Pop()
    $dc.Close()

    $bitmap = [RenderTargetBitmap]::new(832,2000,96,96,[PixelFormats]::Pbgra32)
    $bitmap.Render($canvas)
    $png = [PngBitmapEncoder]::new()
    $png.Frames.Add([BitmapFrame]::Create($bitmap))
    $stream = [IO.File]::Create("$assets/setup-$name.png")
    try { $png.Save($stream) } finally { $stream.Dispose() }
}
