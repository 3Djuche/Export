$ErrorActionPreference = 'Stop'
# Renders the program icon to the window's icon.ico and the PNG sizes SolidWorks uses for the menu, toolbar and
# Add-Ins list (icons\addin). Run it after changing the artwork. Small sizes come from simplified drawings, as the
# full one blurs below about 48 px: auto-export-small (16-24 px) and auto-export-medium (30-64 px), each a .svg with a
# 1024 px .png; auto-export.png for the rest. Edit the .svg files and export their .png before running this. The
# shipped icon.ico was made the same way, with each small size also nudged by part of a pixel so its edges fall on
# whole pixels (sharper); this script doesn't do that.
Add-Type -AssemblyName System.Drawing
$root = Split-Path -Parent $PSScriptRoot
$sources = @{
    small = [Drawing.Image]::FromFile((Join-Path $root 'icons/app/auto-export-small.png'))
    medium = [Drawing.Image]::FromFile((Join-Path $root 'icons/app/auto-export-medium.png'))
    full = [Drawing.Image]::FromFile((Join-Path $root 'icons/app/auto-export.png'))
}
# The window (Tauri) takes the first image in the ICO, so 32 px comes first. 30 and 36 are the taskbar's sizes at
# 125% and 150% display scaling.
$sizes = @(32, 16, 20, 24, 30, 36, 40, 48, 60, 64, 72, 80, 96, 128, 256)
$frames = @()
try {
    foreach ($size in $sizes) {
        $source = if ($size -le 24) { $sources.small } elseif ($size -le 64) { $sources.medium } else { $sources.full }
        $bitmap = New-Object Drawing.Bitmap($size, $size, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $graphics = [Drawing.Graphics]::FromImage($bitmap)
        $stream = New-Object IO.MemoryStream
        try {
            $graphics.Clear([Drawing.Color]::Transparent)
            $graphics.CompositingMode = [Drawing.Drawing2D.CompositingMode]::SourceCopy
            $graphics.CompositingQuality = [Drawing.Drawing2D.CompositingQuality]::HighQuality
            $graphics.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $graphics.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
            $attributes = New-Object Drawing.Imaging.ImageAttributes
            try {
                $attributes.SetWrapMode([Drawing.Drawing2D.WrapMode]::TileFlipXY)
                $graphics.DrawImage($source, [Drawing.Rectangle]::new(0, 0, $size, $size), 0, 0, $source.Width, $source.Height, [Drawing.GraphicsUnit]::Pixel, $attributes)
            } finally { $attributes.Dispose() }
            $bitmap.Save($stream, [Drawing.Imaging.ImageFormat]::Png)
            $bytes = $stream.ToArray()
            $frames += [pscustomobject]@{ Size = $size; Bytes = $bytes }
            if ($size -in @(16, 20, 32, 40, 64, 96, 128)) {
                [IO.File]::WriteAllBytes((Join-Path $root "icons/addin/auto-export_$size.png"), $bytes)
            }
        } finally { $stream.Dispose(); $graphics.Dispose(); $bitmap.Dispose() }
    }
    # ICO directory followed by PNG frames, retaining full alpha at every size.
    $output = [IO.File]::Create((Join-Path $root 'icons/app/icon.ico'))
    $writer = New-Object IO.BinaryWriter($output)
    try {
        $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$frames.Count)
        $offset = 6 + 16 * $frames.Count
        foreach ($frame in $frames) {
            $dimension = if ($frame.Size -eq 256) { 0 } else { $frame.Size }
            $writer.Write([byte]$dimension); $writer.Write([byte]$dimension)
            $writer.Write([byte]0); $writer.Write([byte]0)
            $writer.Write([uint16]1); $writer.Write([uint16]32)
            $writer.Write([uint32]$frame.Bytes.Length); $writer.Write([uint32]$offset)
            $offset += $frame.Bytes.Length
        }
        foreach ($frame in $frames) { $writer.Write([byte[]]$frame.Bytes) }
    } finally { $writer.Dispose(); $output.Dispose() }
} finally { foreach ($image in $sources.Values) { $image.Dispose() } }
Write-Host 'Generated the program ICO and seven SolidWorks PNG sizes.'
