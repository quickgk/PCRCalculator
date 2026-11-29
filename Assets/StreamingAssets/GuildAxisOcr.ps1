# Windows PowerShell 5.1: emit WinRT text boxes as UTF-8 JSON; diagnostics go to stderr.
$ErrorActionPreference='Stop'
[Console]::OutputEncoding=New-Object Text.UTF8Encoding($false)
$ProgressPreference='SilentlyContinue'
function Await-Ocr($operation,[Type]$type) {
    $task=$script:asTask.MakeGenericMethod($type).Invoke($null,@($operation)); $task.Wait(); return $task.Result
}
function Read-Ocr([Drawing.Bitmap]$image,$engine) {
    $bytes=[IO.MemoryStream]::new()
    try {
        $image.Save($bytes,[Drawing.Imaging.ImageFormat]::Png); $bytes.Position=0
        $stream=[System.IO.WindowsRuntimeStreamExtensions]::AsRandomAccessStream($bytes)
        try {
            $decoder=Await-Ocr ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
            $sb=Await-Ocr ($decoder.GetSoftwareBitmapAsync([Windows.Graphics.Imaging.BitmapPixelFormat]::Bgra8,[Windows.Graphics.Imaging.BitmapAlphaMode]::Ignore)) ([Windows.Graphics.Imaging.SoftwareBitmap])
            try { return Await-Ocr ($engine.RecognizeAsync($sb)) ([Windows.Media.Ocr.OcrResult]) }
            finally { $sb.Dispose() }
        } finally { $stream.Dispose() }
    } finally { $bytes.Dispose() }
}
function Read-Words($result,[double]$scale) {
    foreach ($line in $result.Lines) {
        $items=@($line.Words | Where-Object {$_.BoundingRect.Height -gt 0}); if (!$items.Count) { continue }
        $heights=@($items | ForEach-Object {$_.BoundingRect.Height} | Sort-Object); $height=$heights[[int][Math]::Floor($heights.Count/2)]
        $centers=@($items | Where-Object {$_.BoundingRect.Height -ge .65*$height} | ForEach-Object {$_.BoundingRect.Y+.5*$_.BoundingRect.Height} | Sort-Object)
        $y=$centers[[int][Math]::Floor($centers.Count/2)]
        foreach ($word in $items) { $r=$word.BoundingRect
            [pscustomobject]@{Text=$word.Text; X=$r.X/$scale; Right=($r.X+$r.Width)/$scale; Y=$y/$scale; H=$height/$scale}
        }
    }
}
try {
    Add-Type -AssemblyName System.Runtime.WindowsRuntime
    Add-Type -AssemblyName System.Drawing
    $null=[Windows.Media.Ocr.OcrEngine,Windows.Foundation,ContentType=WindowsRuntime]
    $null=[Windows.Media.Ocr.OcrResult,Windows.Foundation,ContentType=WindowsRuntime]
    $null=[Windows.Graphics.Imaging.BitmapDecoder,Windows.Foundation,ContentType=WindowsRuntime]
    $null=[Windows.Graphics.Imaging.SoftwareBitmap,Windows.Foundation,ContentType=WindowsRuntime]
    $null=[Windows.Graphics.Imaging.BitmapPixelFormat,Windows.Foundation,ContentType=WindowsRuntime]
    $null=[Windows.Graphics.Imaging.BitmapAlphaMode,Windows.Foundation,ContentType=WindowsRuntime]
    $script:asTask=@([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {$_.Name -eq 'AsTask' -and $_.IsGenericMethodDefinition -and $_.GetGenericArguments().Count -eq 1 -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'})[0]
    $langs=@([Windows.Media.Ocr.OcrEngine]::AvailableRecognizerLanguages | Where-Object {$_.LanguageTag -match '^zh(-|$)'} | Sort-Object @{Expression={if ($_.LanguageTag -match 'Hans|CN|SG') {0} else {1}}})
    if (!$langs.Count) { throw '未安装 Windows 中文 OCR 语言。请在 Windows 语言选项中安装中文光学字符识别，或粘贴文字。' }
    $engine=[Windows.Media.Ocr.OcrEngine]::TryCreateFromLanguage($langs[0]); if (!$engine) { throw '无法启动本机中文 OCR。' }
    $src=$null; $bmp=$null
    try {
        $path=[IO.Path]::GetFullPath($env:GUILD_AXIS_IMAGE)
        if ($path.StartsWith('\\') -or $path -notmatch '\.(png|jpe?g)$') { throw '请选择本机 PNG/JPEG。' }
        $src=[Drawing.Image]::FromFile($path)
        $w=$src.Width; $h=$src.Height
        if ([long]$w*$h -gt 24000000 -or $w -lt 8 -or $h -lt 8) { throw '图片尺寸异常或过大，请裁剪到文字区域。' }
        $limit=[Windows.Media.Ocr.OcrEngine]::MaxImageDimension
        $scale=[Math]::Min(3.0,[Math]::Min($limit/[double][Math]::Max($w,$h),[Math]::Sqrt(8000000.0/($w*$h))))
        $bmp=[Drawing.Bitmap]::new([int][Math]::Floor($w*$scale),[int][Math]::Floor($h*$scale),[Drawing.Imaging.PixelFormat]::Format24bppRgb)
        $g=[Drawing.Graphics]::FromImage($bmp)
        try { $g.Clear([Drawing.Color]::White); $g.InterpolationMode=[Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic; $g.DrawImage($src,0,0,$bmp.Width,$bmp.Height) } finally { $g.Dispose() }
        $result=Read-Ocr $bmp $engine
        if ($null -ne $result.TextAngle -and [Math]::Abs($result.TextAngle) -gt 3) { throw '请将图片文字旋转至水平后重试。' }
        [Console]::Out.Write((ConvertTo-Json -InputObject @(Read-Words $result $scale) -Compress))
    } finally { if ($bmp) { $bmp.Dispose() }; if ($src) { $src.Dispose() } }
} catch { [Console]::Error.WriteLine($_.Exception.GetBaseException().Message); exit 1 }
