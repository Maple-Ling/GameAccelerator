Add-Type -AssemblyName System.Drawing

function New-IconBitmap([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)

    # 圆角矩形路径
    $rect = New-Object System.Drawing.Rectangle 0, 0, $size, $size
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $r = [int]($size * 0.22)
    $d = $r * 2
    $path.AddArc(0, 0, $d, $d, 180, 90)
    $path.AddArc($size - $d, 0, $d, $d, 270, 90)
    $path.AddArc($size - $d, $size - $d, $d, $d, 0, 90)
    $path.AddArc(0, $size - $d, $d, $d, 90, 90)
    $path.CloseFigure()

    # 蓝紫 → 青 渐变
    $c1 = [System.Drawing.Color]::FromArgb(255, 79, 70, 229)
    $c2 = [System.Drawing.Color]::FromArgb(255, 6, 182, 212)
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, $c1, $c2, 45
    $g.FillPath($brush, $path)

    # 白色闪电
    $pts = @(
        (New-Object System.Drawing.PointF ([float](0.58 * $size)), ([float](0.09 * $size))),
        (New-Object System.Drawing.PointF ([float](0.28 * $size)), ([float](0.57 * $size))),
        (New-Object System.Drawing.PointF ([float](0.47 * $size)), ([float](0.57 * $size))),
        (New-Object System.Drawing.PointF ([float](0.38 * $size)), ([float](0.91 * $size))),
        (New-Object System.Drawing.PointF ([float](0.74 * $size)), ([float](0.43 * $size))),
        (New-Object System.Drawing.PointF ([float](0.53 * $size)), ([float](0.43 * $size)))
    )
    $wb = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::White)
    $g.FillPolygon($wb, [System.Drawing.PointF[]]$pts)

    $brush.Dispose(); $wb.Dispose(); $path.Dispose(); $g.Dispose()
    return $bmp
}

$out = $args[0]
$sizes = @(16, 24, 32, 48, 64, 128, 256)
$pngs = @()
foreach ($s in $sizes) {
    $bmp = New-IconBitmap $s
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngs += , $ms.ToArray()
    $ms.Dispose()
    $bmp.Dispose()
}

$fs = [System.IO.File]::Create($out)
$bw = New-Object System.IO.BinaryWriter($fs)
$bw.Write([uint16]0)                      # reserved
$bw.Write([uint16]1)                      # type = icon
$bw.Write([uint16]$sizes.Count)           # count
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]
    $len = $pngs[$i].Length
    $dim = if ($s -ge 256) { 0 } else { $s }
    $bw.Write([byte]$dim)                 # width
    $bw.Write([byte]$dim)                 # height
    $bw.Write([byte]0)                    # colors
    $bw.Write([byte]0)                    # reserved
    $bw.Write([uint16]1)                  # planes
    $bw.Write([uint16]32)                 # bitcount
    $bw.Write([uint32]$len)               # bytes
    $bw.Write([uint32]$offset)            # offset
    $offset += $len
}
foreach ($p in $pngs) { $bw.Write($p) }
$bw.Flush(); $bw.Close(); $fs.Close()
Write-Output ("ICO written: " + $out + "  size=" + (Get-Item $out).Length)
