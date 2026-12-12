# 生成 DesktopTwin 的青绿双屏图标。
# powershell -NoProfile -File build/make-icon.ps1
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

function New-RoundedRectangle([int]$X, [int]$Y, [int]$Width, [int]$Height, [int]$Radius) {
    $path = [Drawing.Drawing2D.GraphicsPath]::new()
    $diameter = 2 * $Radius
    $path.AddArc($X, $Y, $diameter, $diameter, 180, 90)
    $path.AddArc(($X + $Width - $diameter), $Y, $diameter, $diameter, 270, 90)
    $path.AddArc(($X + $Width - $diameter), ($Y + $Height - $diameter), $diameter, $diameter, 0, 90)
    $path.AddArc($X, ($Y + $Height - $diameter), $diameter, $diameter, 90, 90)
    $path.CloseFigure()
    $path
}

$sizes = @(16, 20, 24, 32, 40, 48, 64, 96, 128, 256)
$frames = foreach ($size in $sizes) {
    $bmp = [Drawing.Bitmap]::new($size, $size, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $graphics = [Drawing.Graphics]::FromImage($bmp)
    $stream = [IO.MemoryStream]::new()
    $tile = New-RoundedRectangle 8 8 240 240 48
    $rear = New-RoundedRectangle 106 54 96 77 13
    $front = New-RoundedRectangle 48 93 115 79 13
    $gradient = [Drawing.Drawing2D.LinearGradientBrush]::new(
        [Drawing.Point]::new(20, 15), [Drawing.Point]::new(232, 240),
        [Drawing.Color]::FromArgb(10, 138, 150), [Drawing.Color]::FromArgb(4, 80, 86))
    $backInk = [Drawing.Pen]::new([Drawing.Color]::FromArgb(139, 234, 239), 15)
    $frontInk = [Drawing.Pen]::new([Drawing.Color]::FromArgb(242, 255, 255), 15)
    $frontFill = [Drawing.SolidBrush]::new([Drawing.Color]::FromArgb(8, 112, 122))
    try {
        $graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $scale = [single]($size / 256)
        $graphics.ScaleTransform($scale, $scale)
        $graphics.FillPath($gradient, $tile)
        $graphics.DrawPath($backInk, $rear)
        $graphics.FillPath($frontFill, $front)
        $graphics.DrawPath($frontInk, $front)
        $frontInk.StartCap = [Drawing.Drawing2D.LineCap]::Round
        $frontInk.EndCap = [Drawing.Drawing2D.LineCap]::Round
        $graphics.DrawLine($frontInk, 105, 174, 105, 199)
        $graphics.DrawLine($frontInk, 78, 201, 133, 201)
        $bmp.Save($stream, [Drawing.Imaging.ImageFormat]::Png)
        [pscustomobject]@{ Size = $size; Data = $stream.ToArray() }
    }
    finally {
        $frontFill.Dispose()
        $frontInk.Dispose()
        $backInk.Dispose()
        $gradient.Dispose()
        $front.Dispose()
        $rear.Dispose()
        $tile.Dispose()
        $stream.Dispose()
        $graphics.Dispose()
        $bmp.Dispose()
    }
}

$output = Join-Path (Split-Path -Parent $PSScriptRoot) 'src/DesktopTwin/Assets/DesktopTwin.ico'
$file = [IO.File]::Create($output)
$writer = [IO.BinaryWriter]::new($file)
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$frames.Count)
    $offset = 6 + 16 * $frames.Count
    foreach ($frame in $frames) {
        $dimension = [byte]($frame.Size % 256)
        $writer.Write($dimension)
        $writer.Write($dimension)
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$frame.Data.Length)
        $writer.Write([uint32]$offset)
        $offset += $frame.Data.Length
    }
    foreach ($frame in $frames) {
        $writer.Write([byte[]]$frame.Data)
    }
}
finally {
    $writer.Dispose()
}
Write-Host $output
