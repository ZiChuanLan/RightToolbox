$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

function New-IconFromDrawer {
    param(
        [string]$OutputPath,
        [scriptblock]$DrawShape
    )
    $sizes = @(16, 24, 32, 48, 256)
    $frames = New-Object System.Collections.Generic.List[object]

    foreach ($size in $sizes) {
        $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $g.Clear([System.Drawing.Color]::Transparent)

        & $DrawShape $g $size
        $g.Dispose()

        if ($size -ge 256) {
            $ms = New-Object System.IO.MemoryStream
            $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
            $frames.Add(@{ Size = $size; Bytes = $ms.ToArray() })
            $ms.Dispose()
        } else {
            # Write classic 32-bit DIB (BITMAPINFOHEADER + BGRA bottom-up + 1bpp AND mask) for 100% Win32/Explorer/NotifyIcon compatibility
            $rect = New-Object System.Drawing.Rectangle 0, 0, $size, $size
            $data = $bmp.LockBits($rect, [System.Drawing.Imaging.ImageLockMode]::ReadOnly, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
            $stride = $data.Stride
            $raw = New-Object byte[] ($stride * $size)
            [System.Runtime.InteropServices.Marshal]::Copy($data.Scan0, $raw, 0, $raw.Length)
            $bmp.UnlockBits($data)

            $andStride = [int]((($size + 31) -band (-bnot 31)) / 8)
            $ms = New-Object System.IO.MemoryStream
            $bw = New-Object System.IO.BinaryWriter $ms
            # BITMAPINFOHEADER (40 bytes)
            $bw.Write([int]40)
            $bw.Write([int]$size)
            $bw.Write([int]($size * 2))
            $bw.Write([int16]1)
            $bw.Write([int16]32)
            $bw.Write([int]0)
            $bw.Write([int]($size * $size * 4))
            $bw.Write([int]0)
            $bw.Write([int]0)
            $bw.Write([int]0)
            $bw.Write([int]0)
            # Bottom-up BGRA pixels
            for ($y = $size - 1; $y -ge 0; $y--) {
                $offset = $y * $stride
                $bw.Write($raw, $offset, $size * 4)
            }
            # AND mask (0 for all pixels using alpha)
            $mask = New-Object byte[] ($andStride * $size)
            $bw.Write($mask)
            $bw.Flush()
            $frames.Add(@{ Size = $size; Bytes = $ms.ToArray() })
            $bw.Dispose()
            $ms.Dispose()
        }
        $bmp.Dispose()
    }

    $dir = Split-Path $OutputPath -Parent
    if ($dir) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    $fs = [System.IO.File]::Create($OutputPath)
    $out = New-Object System.IO.BinaryWriter $fs
    # ICONDIR header
    $out.Write([int16]0)
    $out.Write([int16]1)
    $out.Write([int16]$frames.Count)

    $offset = 6 + 16 * $frames.Count
    foreach ($frame in $frames) {
        $dim = if ($frame.Size -ge 256) { [byte]0 } else { [byte]$frame.Size }
        $out.Write($dim)
        $out.Write($dim)
        $out.Write([byte]0)
        $out.Write([byte]0)
        $out.Write([int16]1)
        $out.Write([int16]32)
        $out.Write([int]$frame.Bytes.Length)
        $out.Write([int]$offset)
        $offset += $frame.Bytes.Length
    }
    foreach ($frame in $frames) {
        $out.Write($frame.Bytes)
    }
    $out.Dispose()
    $fs.Dispose()
}

function Add-RoundedRectPath {
    param([float]$x, [float]$y, [float]$w, [float]$h, [float]$r)
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $path.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $path.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

function Draw-BadgeIcon {
    param(
        [System.Drawing.Graphics]$g,
        [int]$size,
        [string]$bgTopHex,
        [string]$bgBotHex,
        [scriptblock]$Glyph
    )
    $pad = $size * 0.06
    $box = $size - 2 * $pad
    $rad = $size * 0.24
    $path = Add-RoundedRectPath $pad $pad $box $box $rad
    $c1 = [System.Drawing.ColorTranslator]::FromHtml($bgTopHex)
    $c2 = [System.Drawing.ColorTranslator]::FromHtml($bgBotHex)
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.PointF 0, $pad), (New-Object System.Drawing.PointF 0, ($pad + $box)), $c1, $c2
    $g.FillPath($brush, $path)
    $brush.Dispose()
    $path.Dispose()

    $s = $size / 24.0
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), ([Math]::Max(1.3, 1.85 * $s))
    $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $pen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
    & $Glyph $g $s $pen
    $pen.Dispose()
}

$root = Split-Path $PSScriptRoot -Parent
$appIcon = Join-Path $root 'src/RightToolbox.App/Assets/RightToolbox.ico'
$nativeIcons = Join-Path $root 'native/ShellBridge/icons'

# 101: Main App / Root Toolbox (Cobalt Sapphire toolbox grid + quick lightning notch)
$drawRoot = {
    param($g, $size)
    Draw-BadgeIcon $g $size '#3B82F6' '#1D4ED8' {
        param($g, $s, $pen)
        # Toolbox top + 3 modular tiles
        $g.DrawLine($pen, 6.2*$s, 7.2*$s, 17.8*$s, 7.2*$s)
        $g.DrawLine($pen, 6.2*$s, 7.2*$s, 6.2*$s, 17.2*$s)
        $g.DrawLine($pen, 6.2*$s, 17.2*$s, 17.8*$s, 17.2*$s)
        $g.DrawLine($pen, 17.8*$s, 7.2*$s, 17.8*$s, 17.2*$s)
        $g.DrawLine($pen, 6.2*$s, 10.8*$s, 17.8*$s, 10.8*$s)
        $g.DrawLine($pen, 11.2*$s, 10.8*$s, 11.2*$s, 17.2*$s)
        $g.DrawLine($pen, 9.5*$s, 5.2*$s, 14.5*$s, 5.2*$s)
    }
}
New-IconFromDrawer $appIcon $drawRoot
New-IconFromDrawer (Join-Path $nativeIcons '101_root.ico') $drawRoot

# 102: Quick Popover / Lightning Spark (Amber-Blue Spark)
New-IconFromDrawer (Join-Path $nativeIcons '102_quick.ico') {
    param($g, $size)
    Draw-BadgeIcon $g $size '#0EA5E9' '#2563EB' {
        param($g, $s, $pen)
        $pts = @(
            (New-Object System.Drawing.PointF (13.2*$s), (5.0*$s)),
            (New-Object System.Drawing.PointF (7.6*$s), (12.8*$s)),
            (New-Object System.Drawing.PointF (12.0*$s), (12.8*$s)),
            (New-Object System.Drawing.PointF (10.8*$s), (19.0*$s)),
            (New-Object System.Drawing.PointF (16.4*$s), (11.2*$s)),
            (New-Object System.Drawing.PointF (12.0*$s), (11.2*$s))
        )
        $g.DrawPolygon($pen, $pts)
    }
}

# 103: File Tools (Blue)
New-IconFromDrawer (Join-Path $nativeIcons '103_file.ico') {
    param($g, $size)
    Draw-BadgeIcon $g $size '#3B82F6' '#2563EB' {
        param($g, $s, $pen)
        $pts = @(
            (New-Object System.Drawing.PointF (7.0*$s), (5.2*$s)),
            (New-Object System.Drawing.PointF (13.8*$s), (5.2*$s)),
            (New-Object System.Drawing.PointF (17.2*$s), (8.6*$s)),
            (New-Object System.Drawing.PointF (17.2*$s), (18.8*$s)),
            (New-Object System.Drawing.PointF (7.0*$s), (18.8*$s))
        )
        $g.DrawPolygon($pen, $pts)
        $g.DrawLine($pen, 13.6*$s, 5.4*$s, 13.6*$s, 8.8*$s)
        $g.DrawLine($pen, 13.6*$s, 8.8*$s, 17.0*$s, 8.8*$s)
        $g.DrawLine($pen, 9.6*$s, 13.0*$s, 14.6*$s, 13.0*$s)
        $g.DrawLine($pen, 9.6*$s, 15.8*$s, 13.2*$s, 15.8*$s)
    }
}

# 104: Image Tools (Violet)
New-IconFromDrawer (Join-Path $nativeIcons '104_image.ico') {
    param($g, $size)
    Draw-BadgeIcon $g $size '#8B5CF6' '#6D28D9' {
        param($g, $s, $pen)
        $g.DrawRectangle($pen, 5.5*$s, 6.2*$s, 13.0*$s, 11.6*$s)
        $g.DrawEllipse($pen, 8.2*$s, 8.6*$s, 2.2*$s, 2.2*$s)
        $g.DrawLine($pen, 6.2*$s, 16.4*$s, 10.8*$s, 11.8*$s)
        $g.DrawLine($pen, 10.8*$s, 11.8*$s, 14.0*$s, 15.0*$s)
        $g.DrawLine($pen, 13.5*$s, 14.4*$s, 15.8*$s, 12.2*$s)
        $g.DrawLine($pen, 15.8*$s, 12.2*$s, 18.2*$s, 15.4*$s)
    }
}

# 105: Video & Audio Tools (Rose)
New-IconFromDrawer (Join-Path $nativeIcons '105_media.ico') {
    param($g, $size)
    Draw-BadgeIcon $g $size '#F43F5E' '#BE123C' {
        param($g, $s, $pen)
        $g.DrawRectangle($pen, 5.2*$s, 6.6*$s, 13.6*$s, 10.8*$s)
        $pts = @(
            (New-Object System.Drawing.PointF (10.2*$s), (9.3*$s)),
            (New-Object System.Drawing.PointF (15.0*$s), (12.0*$s)),
            (New-Object System.Drawing.PointF (10.2*$s), (14.7*$s))
        )
        $g.DrawPolygon($pen, $pts)
    }
}

# 106: Document & PDF Tools (Amber)
New-IconFromDrawer (Join-Path $nativeIcons '106_doc.ico') {
    param($g, $size)
    Draw-BadgeIcon $g $size '#F59E0B' '#B45309' {
        param($g, $s, $pen)
        $g.DrawRectangle($pen, 6.4*$s, 5.4*$s, 11.2*$s, 13.2*$s)
        $g.DrawLine($pen, 9.0*$s, 9.2*$s, 15.0*$s, 9.2*$s)
        $g.DrawLine($pen, 9.0*$s, 12.2*$s, 15.0*$s, 12.2*$s)
        $g.DrawLine($pen, 9.0*$s, 15.2*$s, 13.0*$s, 15.2*$s)
    }
}

# 107: Archive Tools (Cyan)
New-IconFromDrawer (Join-Path $nativeIcons '107_archive.ico') {
    param($g, $size)
    Draw-BadgeIcon $g $size '#06B6D4' '#0E7490' {
        param($g, $s, $pen)
        $g.DrawRectangle($pen, 5.8*$s, 6.2*$s, 12.4*$s, 11.6*$s)
        $g.DrawLine($pen, 5.8*$s, 10.0*$s, 18.2*$s, 10.0*$s)
        $g.DrawLine($pen, 12.0*$s, 6.2*$s, 12.0*$s, 17.8*$s)
        $g.DrawLine($pen, 10.2*$s, 13.8*$s, 13.8*$s, 13.8*$s)
    }
}

# 108: Security & Lock Tools (Indigo)
New-IconFromDrawer (Join-Path $nativeIcons '108_security.ico') {
    param($g, $size)
    Draw-BadgeIcon $g $size '#6366F1' '#4338CA' {
        param($g, $s, $pen)
        $g.DrawRectangle($pen, 6.8*$s, 11.0*$s, 10.4*$s, 7.6*$s)
        $g.DrawArc($pen, 8.6*$s, 5.6*$s, 6.8*$s, 7.0*$s, 180, 180)
        $g.DrawLine($pen, 12.0*$s, 13.8*$s, 12.0*$s, 15.8*$s)
    }
}

# 109: Text & Code Tools (Teal)
New-IconFromDrawer (Join-Path $nativeIcons '109_text.ico') {
    param($g, $size)
    Draw-BadgeIcon $g $size '#14B8A6' '#0F766E' {
        param($g, $s, $pen)
        $g.DrawLine($pen, 9.2*$s, 8.0*$s, 5.6*$s, 12.0*$s)
        $g.DrawLine($pen, 5.6*$s, 12.0*$s, 9.2*$s, 16.0*$s)
        $g.DrawLine($pen, 14.8*$s, 8.0*$s, 18.4*$s, 12.0*$s)
        $g.DrawLine($pen, 18.4*$s, 12.0*$s, 14.8*$s, 16.0*$s)
        $g.DrawLine($pen, 13.2*$s, 6.8*$s, 10.8*$s, 17.2*$s)
    }
}

# 110: Transfer Tools (Emerald)
New-IconFromDrawer (Join-Path $nativeIcons '110_transfer.ico') {
    param($g, $size)
    Draw-BadgeIcon $g $size '#10B981' '#047857' {
        param($g, $s, $pen)
        $g.DrawLine($pen, 18.2*$s, 5.8*$s, 10.8*$s, 13.2*$s)
        $pts = @(
            (New-Object System.Drawing.PointF (18.2*$s), (5.8*$s)),
            (New-Object System.Drawing.PointF (13.4*$s), (18.6*$s)),
            (New-Object System.Drawing.PointF (10.8*$s), (13.2*$s)),
            (New-Object System.Drawing.PointF (5.4*$s), (10.6*$s))
        )
        $g.DrawPolygon($pen, $pts)
    }
}

Write-Output "Generated ICO assets at $appIcon and $nativeIcons"
Get-ChildItem $nativeIcons -Filter *.ico | Select-Object Name, Length