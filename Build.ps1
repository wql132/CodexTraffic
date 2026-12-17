param([string]$OutputDirectory = (Join-Path $PSScriptRoot 'dist'))
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$framework = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) {throw 'The .NET Framework x64 compiler is required.'}
$null = New-Item -ItemType Directory -Path $OutputDirectory -Force
$exe = Join-Path $OutputDirectory 'CodexTraffic.exe'
$ico = Join-Path $OutputDirectory 'CodexTraffic.ico'
$sizes = @(16,24,32,48,64,128,256)
$images = [Collections.Generic.List[byte[]]]::new()
foreach ($size in $sizes) {
    $bmp = [Drawing.Bitmap]::new($size,$size)
    $canvas = [Drawing.Graphics]::FromImage($bmp)
    $canvas.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $canvas.ScaleTransform($size / 64.0, $size / 64.0)
    $shape = [Drawing.Drawing2D.GraphicsPath]::new()
    $shape.AddArc(1,1,30,30,180,90)
    $shape.AddArc(33,1,30,30,270,90)
    $shape.AddArc(33,33,30,30,0,90)
    $shape.AddArc(1,33,30,30,90,90)
    $shape.CloseFigure()
    $rect = [Drawing.Rectangle]::new(0,0,64,64)
    $paint = [Drawing.Drawing2D.LinearGradientBrush]::new($rect,[Drawing.Color]::FromArgb(40,66,98),[Drawing.Color]::FromArgb(12,22,42),50.0)
    $canvas.FillPath($paint,$shape)
    $line = [Drawing.Pen]::new([Drawing.Color]::FromArgb(79,238,194),5.5)
    $line.StartCap = $line.EndCap = [Drawing.Drawing2D.LineCap]::Round
    $line.LineJoin = [Drawing.Drawing2D.LineJoin]::Round
    $canvas.DrawLine($line,21,15,21,47)
    $canvas.DrawLines($line,[Drawing.Point[]]@([Drawing.Point]::new(12,38),[Drawing.Point]::new(21,48),[Drawing.Point]::new(30,38)))
    $line.Color = [Drawing.Color]::FromArgb(137,191,255)
    $canvas.DrawLine($line,43,49,43,17)
    $canvas.DrawLines($line,[Drawing.Point[]]@([Drawing.Point]::new(34,26),[Drawing.Point]::new(43,16),[Drawing.Point]::new(52,26)))
    $stream = [IO.MemoryStream]::new()
    $bmp.Save($stream,[Drawing.Imaging.ImageFormat]::Png)
    $images.Add($stream.ToArray())
    $stream.Dispose()
    $line.Dispose()
    $paint.Dispose()
    $shape.Dispose()
    $canvas.Dispose()
    $bmp.Dispose()
}
$writer = [IO.BinaryWriter]::new([IO.File]::Create($ico))
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$images.Count)
    $offset = 6 + $images.Count * 16
    for ($i = 0; $i -lt $images.Count; $i++) {
        $side = [byte]($sizes[$i] % 256)
        $writer.Write($side)
        $writer.Write($side)
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$images[$i].Length)
        $writer.Write([uint32]$offset)
        $offset += $images[$i].Length
    }
    foreach ($image in $images) { $writer.Write($image) }
} finally { $writer.Dispose() }

$references = @('System.dll','System.Core.dll','System.Drawing.dll','System.Windows.Forms.dll','System.Xaml.dll',
    'Microsoft.CSharp.dll','WPF\WindowsBase.dll','WPF\PresentationCore.dll','WPF\PresentationFramework.dll') |
    ForEach-Object { '/reference:' + (Join-Path $framework $_) }
$resources = @('Widget.xaml', 'Christmas.xaml') | ForEach-Object { "/resource:$PSScriptRoot\$_,$_" }
& $compiler /nologo /target:winexe /optimize+ /platform:x64 /codepage:65001 "/out:$exe" "/win32icon:$ico" "/win32manifest:$PSScriptRoot\app.manifest" @references @resources "$PSScriptRoot\NetworkTrace.cs" "$PSScriptRoot\TrafficMeter.cs" "$PSScriptRoot\Widget.cs"
if ($LASTEXITCODE -ne 0) { throw 'Compile failed.' }
Get-Item -LiteralPath $exe | Select-Object FullName,Length
