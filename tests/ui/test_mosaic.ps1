# Mosaic granularity test: the block-size picker must actually change the output.
# It shipped as a no-op once (SessionModel stored MosaicRadiusPx, MosaicImageFactory hardcoded
# BlockSize = 16, nothing ever read the setting), so this asserts on real exported pixels.
#
# Method: select a region, pick the mosaic tool, click one of the granularity dots, drag a
# mosaic block, copy. Then measure the longest run of identical pixels on a scanline inside
# the mosaic - that run length IS the block size.
#
# Pure ASCII (PowerShell 5.1 reads .ps1 as ANSI). Self-launches the app.
param(
  [string]$Exe = (Join-Path $PSScriptRoot '..\..\bin\Release\net10.0-windows\WeCapture.exe')
)

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName PresentationCore
Add-Type @"
using System;
using System.Runtime.InteropServices;
public class MosSim {
  [StructLayout(LayoutKind.Sequential)] public struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }
  [StructLayout(LayoutKind.Sequential)] public struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }
  [StructLayout(LayoutKind.Explicit)] public struct U { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
  [StructLayout(LayoutKind.Sequential)] public struct INPUT { public uint type; public U u; }
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern uint SendInput(uint n, INPUT[] p, int cb);
  public static void Drag(int x1,int y1,int x2,int y2,int steps) {
    SetCursorPos(x1,y1); System.Threading.Thread.Sleep(90);
    var d=new INPUT(); d.type=0; d.u.mi.dwFlags=0x0002; SendInput(1,new[]{d},Marshal.SizeOf(typeof(INPUT)));
    for(int t=1;t<=steps;t++){ SetCursorPos(x1+(x2-x1)*t/steps, y1+(y2-y1)*t/steps); System.Threading.Thread.Sleep(14); }
    var u=new INPUT(); u.type=0; u.u.mi.dwFlags=0x0004; SendInput(1,new[]{u},Marshal.SizeOf(typeof(INPUT)));
    System.Threading.Thread.Sleep(160);
  }
  public static void Click(int x,int y) {
    SetCursorPos(x,y); System.Threading.Thread.Sleep(90);
    var d=new INPUT(); d.type=0; d.u.mi.dwFlags=0x0002; SendInput(1,new[]{d},Marshal.SizeOf(typeof(INPUT)));
    System.Threading.Thread.Sleep(25);
    var u=new INPUT(); u.type=0; u.u.mi.dwFlags=0x0004; SendInput(1,new[]{u},Marshal.SizeOf(typeof(INPUT)));
    System.Threading.Thread.Sleep(160);
  }
  public static void Key(ushort vk, bool ctrl) {
    var list = new System.Collections.Generic.List<INPUT>();
    if (ctrl) { var c=new INPUT(); c.type=1; c.u.ki.wVk=0x11; list.Add(c); }
    var d=new INPUT(); d.type=1; d.u.ki.wVk=vk; list.Add(d);
    var u=new INPUT(); u.type=1; u.u.ki.wVk=vk; u.u.ki.dwFlags=0x0002; list.Add(u);
    if (ctrl) { var c2=new INPUT(); c2.type=1; c2.u.ki.wVk=0x11; c2.u.ki.dwFlags=0x0002; list.Add(c2); }
    SendInput((uint)list.Count, list.ToArray(), Marshal.SizeOf(typeof(INPUT)));
    System.Threading.Thread.Sleep(200);
  }
}
"@

if (-not (Test-Path $Exe)) { Write-Output "EXE_NOT_FOUND $Exe"; exit 1 }
$log = Join-Path $env:TEMP 'wec_log.txt'
function LineCount { if (Test-Path $log) { return @(Get-Content $log).Count } else { return 0 } }
function Tail([int]$from, [string]$pat) {
  try {
    $l = @(Get-Content $log -Encoding UTF8)
    if ($l.Count -lt $from) { $from = 0 }
    if ($l.Count -le $from) { return @() }
    return @($l[$from..($l.Count-1)] | Where-Object { $_ -match $pat })
  } catch { return @() }
}

# The mosaic grid is aligned to the selection origin, so colour can only change at multiples
# of the block size. Measuring the smallest gap between colour changes INSIDE the mosaic gives
# the block size directly. (Longest-identical-run does not work: a flat patch of desktop
# outside - or inside - the mosaic produces an arbitrarily long run.)
function BlockPitch($bmp, [int[]]$rows, [int]$x0, [int]$x1) {
  $w = $bmp.PixelWidth
  $stride = $w * 4
  $x1 = [Math]::Min($x1, $w - 1)
  $minGap = [int]::MaxValue
  $changes = 0
  foreach ($row in $rows) {
    if ($row -ge $bmp.PixelHeight) { continue }
    $buf = New-Object byte[] $stride
    $rect = New-Object System.Windows.Int32Rect 0, $row, $w, 1
    $bmp.CopyPixels($rect, $buf, $stride, 0)
    $prevChange = -1
    for ($x = $x0 + 1; $x -le $x1; $x++) {
      $same = ($buf[$x*4] -eq $buf[($x-1)*4]) -and ($buf[$x*4+1] -eq $buf[($x-1)*4+1]) -and ($buf[$x*4+2] -eq $buf[($x-1)*4+2])
      if ($same) { continue }
      if ($prevChange -ge 0) {
        $gap = $x - $prevChange
        $changes++
        if ($gap -lt $minGap) { $minGap = $gap }
      }
      $prevChange = $x
    }
  }
  if ($changes -lt 5) { return -1 }   # region too flat to measure
  return $minGap
}

$expected = @{ 0 = 12; 1 = 20; 2 = 32 }   # MosaicBlocks in ToolbarControl
$results = @()

# One resident instance up front. Launching --capture with nothing resident makes the very
# first session race the app's own startup and the drag gets lost.
taskkill /F /IM WeCapture.exe 2>$null | Out-Null
Start-Sleep -Milliseconds 800
Start-Process $Exe | Out-Null
Start-Sleep -Seconds 3

foreach ($dot in 0, 1, 2) {
  $base = LineCount
  Start-Process $Exe -ArgumentList '--capture' | Out-Null

  $ok = $false
  for ($i = 0; $i -lt 80; $i++) {
    Start-Sleep -Milliseconds 100
    if ((Tail $base 'OverlayWindow shown').Count -gt 0) { $ok = $true; break }
  }
  if (-not $ok) { Write-Output "dot $dot OVERLAY_TIMEOUT"; continue }
  Start-Sleep -Milliseconds 500

  [MosSim]::Drag(500, 400, 1500, 1000, 16)     # selection
  Start-Sleep -Milliseconds 400
  [MosSim]::Key(0x4D, $false)                  # 'M' = mosaic tool, makes the style dots appear
  Start-Sleep -Milliseconds 800

  # granularity dots come from the app's own ToolbarRects line (style0/style1/style2)
  $tb = @(Tail $base 'ToolbarRects .*style0=')
  if ($tb.Count -eq 0) { Write-Output "dot $dot NO_STYLE_RECTS"; [MosSim]::Key(0x1B,$false); continue }
  if ($tb[-1] -notmatch "style$dot=(\d+),(\d+)") { Write-Output "dot $dot NO_STYLE$dot"; [MosSim]::Key(0x1B,$false); continue }
  [MosSim]::Click([int]$Matches[1], [int]$Matches[2])

  [MosSim]::Drag(600, 500, 1400, 900, 14)      # paint the mosaic
  Start-Sleep -Milliseconds 300
  [MosSim]::Key(0x43, $true)                   # Ctrl+C -> copy and exit
  Start-Sleep -Milliseconds 900

  $img = [System.Windows.Clipboard]::GetImage()
  if ($null -eq $img) { Write-Output "dot $dot NO_CLIPBOARD_IMAGE"; continue }
  # selection screen (500,400)-(1500,1000) -> image 1000x600; mosaic (600,500)-(1400,900)
  # -> image x 100..900, y 100..500. Stay well inside so clipped edge blocks do not count.
  $pitch = BlockPitch $img @(150, 200, 250, 300, 350) 130 870
  $results += [pscustomobject]@{ Dot = $dot; Expected = $expected[$dot]; Actual = $pitch }
  Write-Output ("dot {0}  expected block={1,3}  measured pitch={2,3}" -f $dot, $expected[$dot], $pitch)
}

if ($results.Count -lt 3) { Write-Output "FAIL only $($results.Count)/3 rounds produced an image"; exit 1 }

$fail = $false
foreach ($r in $results) {
  if ($r.Actual -ne $r.Expected) {
    Write-Output "FAIL dot $($r.Dot): expected block $($r.Expected), measured pitch $($r.Actual)"
    $fail = $true
  }
}
if (($results | Select-Object -ExpandProperty Actual | Sort-Object -Unique).Count -lt 3) {
  Write-Output "FAIL the three granularities did not produce three different results"
  $fail = $true
}
if ($fail) { exit 1 }
Write-Output 'PASS'
