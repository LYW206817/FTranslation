# 处理流程：当前 master-alpha.png（P5 定稿透明图）→ 各尺寸 PNG + FastTranslation.ico
# 旧版从 icon-master.jpg 圆角蒙版生成的流程已停用，避免误运行脚本把旧图标写回正式资产。
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$dir = $PSScriptRoot

function Save-Png([int]$size, [string]$out) {
    $src = [System.Drawing.Image]::FromFile((Join-Path $dir 'master-alpha.png'))
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
    $g.DrawImage($src, (New-Object System.Drawing.Rectangle(0, 0, $size, $size)))
    $g.Dispose(); $src.Dispose()
    $bmp.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
}
foreach ($s in 256, 64, 48, 32, 24, 16) { Save-Png $s (Join-Path $dir "icon-$s.png") }
Write-Host 'sized pngs done from master-alpha.png (P5)'

$sizes = @(16, 24, 32, 48, 64, 256)
$blobs = @()
foreach ($s in $sizes) { $blobs += ,[System.IO.File]::ReadAllBytes((Join-Path $dir "icon-$s.png")) }
$out = New-Object System.IO.MemoryStream
$bw = New-Object System.IO.BinaryWriter($out)
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $bw.Write([byte]$dim); $bw.Write([byte]$dim)
    $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32)
    $bw.Write([uint32]$blobs[$i].Length); $bw.Write([uint32]$offset)
    $offset += $blobs[$i].Length
}
foreach ($b2 in $blobs) { $bw.Write($b2) }
$bw.Flush()
[System.IO.File]::WriteAllBytes((Join-Path $dir 'FastTranslation.ico'), $out.ToArray())
Write-Host ('FastTranslation.ico: ' + (Get-Item (Join-Path $dir 'FastTranslation.ico')).Length + ' bytes')
