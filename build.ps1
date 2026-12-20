# Builds the program with the compiler that ships with Windows. Usage: build.ps1 [-Out path.exe]. The result is one file that needs nothing beside it.
param([string]$Out = (Join-Path $PSScriptRoot '窗口隐身.exe'))
$ErrorActionPreference = 'Stop'
$src = Join-Path $PSScriptRoot 'src'
$ico = Join-Path $src 'app.ico'

if (-not (Test-Path $ico)) {
    Add-Type -AssemblyName System.Drawing
    $pngs = foreach ($n in 16, 20, 24, 32, 48, 64, 256) {
        $b = New-Object Drawing.Bitmap $n, $n
        $g = [Drawing.Graphics]::FromImage($b)
        $g.SmoothingMode = 'AntiAlias'
        $g.ScaleTransform($n / 64, $n / 64)
        # the stage: a window whose left half is lit (seen) and whose right half is only an outline (hidden)
        function Get-Round($x, $y, $w, $h, $r) { $q = New-Object Drawing.Drawing2D.GraphicsPath; $q.AddArc($x, $y, $r, $r, 180, 90); $q.AddArc($x + $w - $r, $y, $r, $r, 270, 90); $q.AddArc($x + $w - $r, $y + $h - $r, $r, $r, 0, 90); $q.AddArc($x, $y + $h - $r, $r, $r, 90, 90); $q.CloseFigure(); , $q }
        $g.FillPath((New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(31, 48, 41))), (Get-Round 1 1 62 62 24))
        $gold = [Drawing.Color]::FromArgb(240, 192, 79); $win = Get-Round 12 15 40 34 10
        $g.SetClip((New-Object Drawing.Rectangle 0, 0, 33, 64)); $g.FillPath((New-Object Drawing.SolidBrush $gold), $win); $g.ResetClip()
        $g.DrawPath((New-Object Drawing.Pen $gold, 5), $win)
        $g.Dispose()
        $m = New-Object IO.MemoryStream; $b.Save($m, [Drawing.Imaging.ImageFormat]::Png); $b.Dispose()
        , @($n, $m.ToArray())
    }
    $fs = [IO.File]::Create($ico); $bw = New-Object IO.BinaryWriter $fs
    $bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$pngs.Count)
    $off = 6 + 16 * $pngs.Count
    foreach ($e in $pngs) {
        $bw.Write([byte]($e[0] % 256)); $bw.Write([byte]($e[0] % 256)); $bw.Write([uint16]0)
        $bw.Write([uint16]1); $bw.Write([uint16]32); $bw.Write([uint32]$e[1].Length); $bw.Write([uint32]$off); $off += $e[1].Length
    }
    foreach ($e in $pngs) { $bw.Write([byte[]]$e[1]) }
    $bw.Dispose()
}

$tmp = Join-Path (Split-Path -Parent ([IO.Path]::GetFullPath($Out))) "WindowHider-build-$PID.exe"
$fw = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
& "$fw\csc.exe" /nologo /codepage:65001 /optimize /target:winexe /platform:x64 /out:$tmp `
    /win32icon:$ico "/win32manifest:$src\app.manifest" "/resource:$src\Ui.xaml,Ui.xaml" `
    /lib:"$fw\WPF" /r:PresentationCore.dll /r:PresentationFramework.dll /r:WindowsBase.dll /r:System.Xaml.dll `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll (Get-ChildItem $src -Filter *.cs | ForEach-Object FullName)
if ($LASTEXITCODE) { throw "build failed" }
Move-Item -LiteralPath $tmp -Destination $Out -Force
"built $Out"
