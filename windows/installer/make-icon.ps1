<#
Draws Pointling.ico (the old Clicky art, until Pointling gets its own): the tray icon's blue cursor (TrayIconManager.CreateClickyTrayIcon) at the usual icon sizes.
Pointling.exe carries it (ApplicationIcon in the csproj, so the Start Menu shortcut shows it), and `vpk pack --icon` uses it for
Setup and the Apps list entry.
Rerun only if the tray icon's shape or colour changes:  pwsh -File windows/installer/make-icon.ps1
#>
Add-Type -AssemblyName System.Drawing
$sizes = 16, 24, 32, 48, 64, 256
$pngs = foreach ($size in $sizes) {
    $bitmap = [System.Drawing.Bitmap]::new($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $graphics.SmoothingMode = 'AntiAlias'
    # Same unit polygon, fill and outline as the tray icon.
    $points = @(@(0.18, 0.08), @(0.86, 0.56), @(0.52, 0.60), @(0.34, 0.92)) |
        ForEach-Object { [System.Drawing.PointF]::new($_[0] * $size, $_[1] * $size) }
    $path = [System.Drawing.Drawing2D.GraphicsPath]::new()
    $path.AddPolygon([System.Drawing.PointF[]]$points)
    $pen = [System.Drawing.Pen]::new([System.Drawing.Color]::White, [Math]::Max(1, $size / 12))
    $pen.LineJoin = 'Round'
    $graphics.FillPath([System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(0x33, 0x80, 0xFF)), $path)
    $graphics.DrawPath($pen, $path)
    $graphics.Dispose()
    $stream = [System.IO.MemoryStream]::new()
    $bitmap.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
    $bitmap.Dispose()
    , $stream.ToArray()
}

# ICO file: 6-byte header, a 16-byte entry per image, then the PNG images (PNG entries are valid from Windows Vista).
$out = [System.IO.MemoryStream]::new()
$writer = [System.IO.BinaryWriter]::new($out)
$writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dimension = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }  # 0 means 256
    $writer.Write([byte]$dimension); $writer.Write([byte]$dimension); $writer.Write([byte]0); $writer.Write([byte]0)
    $writer.Write([uint16]1); $writer.Write([uint16]32); $writer.Write([uint32]$pngs[$i].Length); $writer.Write([uint32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($png in $pngs) { $writer.Write($png) }
$writer.Flush()
[System.IO.File]::WriteAllBytes((Join-Path $PSScriptRoot 'Pointling.ico'), $out.ToArray())
