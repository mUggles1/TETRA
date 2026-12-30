param([Parameter(Mandatory)][string]$Executable)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class TetraFrameTest {
    [StructLayout(LayoutKind.Sequential)]
    public struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")]
    public static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);
    [DllImport("dwmapi.dll")]
    public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
}
"@
$root = (Resolve-Path -LiteralPath 'work/tetra-desktop').Path
$reportFile = Join-Path $root ('frame-test-' + [Guid]::NewGuid().ToString('N') + '.json')
$exe = (Resolve-Path -LiteralPath $Executable).Path
$process = Start-Process -FilePath $exe -ArgumentList @('--check-window', $reportFile) -WindowStyle Hidden -PassThru
try {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $activeHandle = [IntPtr]::Zero
    do {
        Start-Sleep -Milliseconds 70
        $process.Refresh()
        if($process.HasExited) {break}
        $activeHandle = $process.MainWindowHandle
    } until ($activeHandle -ne [IntPtr]::Zero -or $clock.Elapsed.TotalSeconds -ge 14)
    if ($activeHandle -eq [IntPtr]::Zero) {throw 'Test window handle unavailable'}
    $dwm = [int]0
    $query = [TetraFrameTest]::DwmGetWindowAttribute($activeHandle,35,[ref]$dwm,4)
    $bounds = [TetraFrameTest+Rect]::new()
    if (-not [TetraFrameTest]::GetWindowRect($activeHandle,[ref]$bounds)) {throw 'Cannot measure window'}
    $w = $bounds.Right - $bounds.Left
    $h = $bounds.Bottom - $bounds.Top
    $bitmap = [Drawing.Bitmap]::new($w,$h)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    try {
        $dc = $graphics.GetHdc()
        try { $captured = [TetraFrameTest]::PrintWindow($activeHandle,$dc,2) }
        finally { $graphics.ReleaseHdc($dc) }
        if ($captured) {
            $bitmap.Save((Join-Path $root 'native-frame-capture.png'),[System.Drawing.Imaging.ImageFormat]::Png)
            $sample = $bitmap.GetPixel([int]($w/2),18)
            "Native caption sample RGB $($sample.R),$($sample.G),$($sample.B)"
        }
    } finally { $graphics.Dispose(); $bitmap.Dispose() }
    if (-not $process.WaitForExit(30000)) {throw 'Native check timed out'}
    $report = Get-Content -LiteralPath $reportFile -Raw -Encoding utf8 | ConvertFrom-Json
    if (-not ($report.ok -and $report.darkFrameApplied)) {
        throw (Get-Content -LiteralPath $reportFile -Raw -Encoding utf8)
    }
    if ($query -eq 0 -and $dwm -ne 0x150B08) {throw "Unexpected caption COLORREF $dwm"}
    [pscustomobject]@{WindowCheck=$report.ok; DwmThemeApplied=$report.darkFrameApplied; CaptionColorRead=('{0:X6}' -f $dwm); DwmReadResult=$query; Capture=$captured}
} finally {
    if (-not $process.HasExited) {Stop-Process -Id $process.Id}
    $process.Dispose()
}
