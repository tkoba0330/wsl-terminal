# WSL Dev Tools のブランドアセット (app.ico / splash.png / tray.ico) を生成する。
# Phase 5d: 専用デザインが用意できたら Resources/ 配下の同名ファイルを差し替える前提で、
# 暫定として System.Drawing で「青→紫グラデーション + 白い W」アイコンを生成する。
#
# 使い方: アイコンを変えたくなったらこのスクリプトを実行する。
#   PS> . .\_GenerateAssets.ps1
#
# 出力:
#   app.ico    : 16/32/48/64/128/256 マルチサイズ (PNG 埋め込み形式)
#   splash.png : 480x270 のスプラッシュ画像

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$here = Split-Path -Parent $MyInvocation.MyCommand.Path

function New-BrandBitmap {
    param([int] $Size, [string] $Glyph = 'W', [bool] $WithLabel = $false)

    $bmp = New-Object System.Drawing.Bitmap $Size, $Size
    $g   = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode      = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.TextRenderingHint  = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit
    $g.InterpolationMode  = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic

    # 角丸の透過マスクを使う代わりに、矩形に背景を描き、後で角を透過する
    $rect = New-Object System.Drawing.Rectangle 0, 0, $Size, $Size

    # 青 -> 紫 のリニアグラデーション (左上 -> 右下)
    $color1 = [System.Drawing.Color]::FromArgb(255, 0x1E, 0x3A, 0x8A)
    $color2 = [System.Drawing.Color]::FromArgb(255, 0x6D, 0x28, 0xD9)
    $brush  = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, $color1, $color2, 135.0
    $g.FillRectangle($brush, $rect)
    $brush.Dispose()

    # 角を透過 (簡易 mask: 角の三角形だけ Color.Transparent で塗る)
    # → System.Drawing で角丸を直接 alpha 制御するのは手間なので、半径の対角線上の
    #    角ピクセルを後で SetPixel で透明化する。
    $radius = [int]([Math]::Max(2, $Size * 0.18))
    for ($y = 0; $y -lt $radius; $y++) {
        for ($x = 0; $x -lt $radius; $x++) {
            $dx = $radius - $x - 0.5
            $dy = $radius - $y - 0.5
            if ([Math]::Sqrt($dx * $dx + $dy * $dy) -gt $radius) {
                $bmp.SetPixel($x,                 $y,                 [System.Drawing.Color]::Transparent)
                $bmp.SetPixel($Size - 1 - $x,     $y,                 [System.Drawing.Color]::Transparent)
                $bmp.SetPixel($x,                 $Size - 1 - $y,     [System.Drawing.Color]::Transparent)
                $bmp.SetPixel($Size - 1 - $x,     $Size - 1 - $y,     [System.Drawing.Color]::Transparent)
            }
        }
    }

    # 中央に大きな "W"
    $fontHeight = [int]($Size * 0.72)
    if ($fontHeight -lt 6) { $fontHeight = 6 }
    $font = New-Object System.Drawing.Font 'Segoe UI', $fontHeight, ([System.Drawing.FontStyle]::Bold), ([System.Drawing.GraphicsUnit]::Pixel)
    $sf = New-Object System.Drawing.StringFormat
    $sf.Alignment     = [System.Drawing.StringAlignment]::Center
    $sf.LineAlignment = [System.Drawing.StringAlignment]::Center
    $textRect = New-Object System.Drawing.RectangleF 0, 0, $Size, $Size

    # 影 (1 px 下のシアン気味) + 本体 (白)
    if ($Size -ge 32) {
        $shadowBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(60, 0, 0, 0))
        $shadowRect  = New-Object System.Drawing.RectangleF 0, ([Math]::Max(1, $Size * 0.04)), $Size, $Size
        $g.DrawString($Glyph, $font, $shadowBrush, $shadowRect, $sf)
        $shadowBrush.Dispose()
    }
    $g.DrawString($Glyph, $font, [System.Drawing.Brushes]::White, $textRect, $sf)
    $font.Dispose()
    $sf.Dispose()
    $g.Dispose()

    return $bmp
}

function Save-IcoMultiSize {
    param([string] $Path, [int[]] $Sizes)

    # 各サイズの PNG バイト列を作成
    $pngs = @()
    foreach ($s in $Sizes) {
        $bmp = New-BrandBitmap -Size $s
        $ms  = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $bmp.Dispose()
        $pngs += [PSCustomObject]@{ Size = $s; Bytes = $ms.ToArray() }
        $ms.Dispose()
    }

    # ICO 構造を組み立て (PNG 埋め込み形式: Vista 以降で利用可)
    $bw = New-Object System.IO.BinaryWriter (New-Object System.IO.MemoryStream)
    # ICONDIR
    $bw.Write([UInt16] 0)              # reserved
    $bw.Write([UInt16] 1)              # type = icon
    $bw.Write([UInt16] $pngs.Count)

    $entrySize = 16
    $offset    = 6 + ($entrySize * $pngs.Count)

    # ICONDIRENTRY × N
    foreach ($p in $pngs) {
        $w = if ($p.Size -ge 256) { 0 } else { [byte]$p.Size }
        $h = $w
        $bw.Write([byte] $w)
        $bw.Write([byte] $h)
        $bw.Write([byte] 0)            # colorCount
        $bw.Write([byte] 0)            # reserved
        $bw.Write([UInt16] 1)          # planes
        $bw.Write([UInt16] 32)         # bpp
        $bw.Write([UInt32] $p.Bytes.Length)
        $bw.Write([UInt32] $offset)
        $offset += $p.Bytes.Length
    }

    # 画像本体
    foreach ($p in $pngs) {
        $bw.Write($p.Bytes)
    }

    $bytes = $bw.BaseStream.ToArray()
    $bw.Close()
    [System.IO.File]::WriteAllBytes($Path, $bytes)
}

function Save-SplashPng {
    param([string] $Path, [int] $Width = 480, [int] $Height = 270)

    $bmp = New-Object System.Drawing.Bitmap $Width, $Height
    $g   = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode      = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.TextRenderingHint  = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit

    # グラデーション背景
    $rect = New-Object System.Drawing.Rectangle 0, 0, $Width, $Height
    $color1 = [System.Drawing.Color]::FromArgb(255, 0x1E, 0x3A, 0x8A)
    $color2 = [System.Drawing.Color]::FromArgb(255, 0x6D, 0x28, 0xD9)
    $brush  = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, $color1, $color2, 135.0
    $g.FillRectangle($brush, $rect)
    $brush.Dispose()

    # 左に "W" マーク (角丸風)
    $markSize = [int]($Height * 0.55)
    $markX    = [int]($Width * 0.10)
    $markY    = [int](($Height - $markSize) / 2)
    $markBmp  = New-BrandBitmap -Size $markSize
    $g.DrawImage($markBmp, $markX, $markY, $markSize, $markSize)
    $markBmp.Dispose()

    # 右にタイトル
    $titleFont   = New-Object System.Drawing.Font 'Segoe UI', 28, ([System.Drawing.FontStyle]::Bold), ([System.Drawing.GraphicsUnit]::Pixel)
    $subtitleFont = New-Object System.Drawing.Font 'Segoe UI', 14, ([System.Drawing.FontStyle]::Regular), ([System.Drawing.GraphicsUnit]::Pixel)

    $textX = $markX + $markSize + 24
    $g.DrawString('WSL Dev Tools', $titleFont, [System.Drawing.Brushes]::White, [float]$textX, [float]($Height * 0.38))
    $subtitleBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(220, 0xCB, 0xD5, 0xE1))
    $g.DrawString('Loading...', $subtitleFont, $subtitleBrush, [float]$textX, [float]($Height * 0.55))
    $subtitleBrush.Dispose()
    $titleFont.Dispose()
    $subtitleFont.Dispose()

    $g.Dispose()
    $bmp.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
}

# 出力
$icoPath    = Join-Path $here 'app.ico'
$splashPath = Join-Path $here 'splash.png'
$trayPath   = Join-Path $here 'tray.ico'

Save-IcoMultiSize -Path $icoPath    -Sizes @(16, 32, 48, 64, 128, 256)
Save-IcoMultiSize -Path $trayPath   -Sizes @(16, 24, 32, 48)
Save-SplashPng    -Path $splashPath -Width 480 -Height 270

Write-Host "Generated:"
Write-Host "  $icoPath"
Write-Host "  $trayPath"
Write-Host "  $splashPath"
