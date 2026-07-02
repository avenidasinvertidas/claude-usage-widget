# Gera app.ico (ícone do executável): quadrado arredondado terracota com "C".
# ICO de entrada única com PNG embutido (suportado desde o Vista).
Add-Type -AssemblyName System.Drawing

$size = 256
$bmp = New-Object System.Drawing.Bitmap $size, $size
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAlias
$g.Clear([System.Drawing.Color]::Transparent)

# Quadrado arredondado
$rect = New-Object System.Drawing.RectangleF 8, 8, 240, 240
$radius = 56.0
$d = $radius * 2
$path = New-Object System.Drawing.Drawing2D.GraphicsPath
$path.AddArc($rect.X, $rect.Y, $d, $d, 180, 90)
$path.AddArc($rect.Right - $d, $rect.Y, $d, $d, 270, 90)
$path.AddArc($rect.Right - $d, $rect.Bottom - $d, $d, $d, 0, 90)
$path.AddArc($rect.X, $rect.Bottom - $d, $d, $d, 90, 90)
$path.CloseFigure()

$top = [System.Drawing.Color]::FromArgb(255, 226, 143, 111)   # terracota claro
$bottom = [System.Drawing.Color]::FromArgb(255, 200, 100, 70) # terracota escuro
$brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush($rect, $top, $bottom, 90.0)
$g.FillPath($brush, $path)

$font = New-Object System.Drawing.Font("Segoe UI", 150, [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Pixel)
$sf = New-Object System.Drawing.StringFormat
$sf.Alignment = [System.Drawing.StringAlignment]::Center
$sf.LineAlignment = [System.Drawing.StringAlignment]::Center
$textRect = New-Object System.Drawing.RectangleF 0, -6, 256, 256
$g.DrawString("C", $font, [System.Drawing.Brushes]::White, $textRect, $sf)
$g.Dispose()

# PNG em memória
$ms = New-Object System.IO.MemoryStream
$bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
$png = $ms.ToArray()
$bmp.Dispose()

# Contentor ICO
$out = New-Object System.IO.MemoryStream
$bw = New-Object System.IO.BinaryWriter($out)
$bw.Write([UInt16]0)            # reservado
$bw.Write([UInt16]1)            # tipo: ícone
$bw.Write([UInt16]1)            # nº de imagens
$bw.Write([Byte]0)              # largura (0 = 256)
$bw.Write([Byte]0)              # altura (0 = 256)
$bw.Write([Byte]0)              # cores
$bw.Write([Byte]0)              # reservado
$bw.Write([UInt16]1)            # planos
$bw.Write([UInt16]32)           # bits/pixel
$bw.Write([UInt32]$png.Length)  # tamanho dos dados
$bw.Write([UInt32]22)           # offset
$bw.Write($png)
$bw.Flush()
[System.IO.File]::WriteAllBytes((Join-Path $PSScriptRoot "app.ico"), $out.ToArray())
Write-Host "app.ico criado ($($png.Length) bytes de PNG)."
