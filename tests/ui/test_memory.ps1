# Memory regression test: run N capture+OCR sessions and assert the process does not
# grow without bound. Guards the ONNX Runtime CPU arena being left enabled (Ocr/OnnxModels.cs)
# and the post-session trim (Core/MemoryTrim.cs); with either undone this fails loudly.
#
# Before the fix the resident process climbed ~150MB per capture and never came back down
# (68MB -> 1549MB over 10 rounds). After it, it oscillates around a flat line.
#
# Pure ASCII (PowerShell 5.1 reads .ps1 as ANSI). Self-launches the app.
param(
  [string]$Exe = (Join-Path $PSScriptRoot '..\..\bin\Release\net10.0-windows\WeCapture.exe'),
  [int]$Rounds = 8,
  # idle ceiling: fixed build settles near 350MB, broken build blows past this by round 2
  [int]$MaxIdleMB = 800,
  # idle must fall well below the working peak, i.e. the process actually hands memory back.
  # Measured: broken 1549/1639 = 0.95 (hands back nothing), fixed 356/724 = 0.49.
  [double]$MaxIdleOverPeak = 0.75
)

# Deliberately NOT asserted: round-over-round growth. The arena saturates once it is big
# enough for the largest capture seen, so a broken build goes flat too (measured ratio 1.31
# broken vs 1.00 fixed) - too weak to discriminate, and it produces false failures while the
# GC heap is still settling over the first few rounds. The two checks below separate the
# cases by 4x and 2x respectively.

Add-Type @"
using System;
using System.Runtime.InteropServices;
public class MemSim {
  [StructLayout(LayoutKind.Sequential)] public struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }
  [StructLayout(LayoutKind.Sequential)] public struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }
  [StructLayout(LayoutKind.Explicit)] public struct U { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
  [StructLayout(LayoutKind.Sequential)] public struct INPUT { public uint type; public U u; }
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern uint SendInput(uint n, INPUT[] p, int cb);
  public static void Drag(int x1,int y1,int x2,int y2,int steps) {
    SetCursorPos(x1,y1); System.Threading.Thread.Sleep(80);
    var d=new INPUT(); d.type=0; d.u.mi.dwFlags=0x0002; SendInput(1,new[]{d},Marshal.SizeOf(typeof(INPUT)));
    for(int t=1;t<=steps;t++){ SetCursorPos(x1+(x2-x1)*t/steps, y1+(y2-y1)*t/steps); System.Threading.Thread.Sleep(12); }
    var u=new INPUT(); u.type=0; u.u.mi.dwFlags=0x0004; SendInput(1,new[]{u},Marshal.SizeOf(typeof(INPUT)));
    System.Threading.Thread.Sleep(120);
  }
  public static void Click(int x,int y) {
    SetCursorPos(x,y); System.Threading.Thread.Sleep(80);
    var d=new INPUT(); d.type=0; d.u.mi.dwFlags=0x0002; SendInput(1,new[]{d},Marshal.SizeOf(typeof(INPUT)));
    System.Threading.Thread.Sleep(20);
    var u=new INPUT(); u.type=0; u.u.mi.dwFlags=0x0004; SendInput(1,new[]{u},Marshal.SizeOf(typeof(INPUT)));
    System.Threading.Thread.Sleep(120);
  }
  public static void Key(ushort vk) {
    var d=new INPUT(); d.type=1; d.u.ki.wVk=vk; SendInput(1,new[]{d},Marshal.SizeOf(typeof(INPUT)));
    var u=new INPUT(); u.type=1; u.u.ki.wVk=vk; u.u.ki.dwFlags=0x0002; SendInput(1,new[]{u},Marshal.SizeOf(typeof(INPUT)));
    System.Threading.Thread.Sleep(150);
  }
  public static void Esc() {
    var d=new INPUT(); d.type=1; d.u.ki.wVk=0x1B; SendInput(1,new[]{d},Marshal.SizeOf(typeof(INPUT)));
    var u=new INPUT(); u.type=1; u.u.ki.wVk=0x1B; u.u.ki.dwFlags=0x0002; SendInput(1,new[]{u},Marshal.SizeOf(typeof(INPUT)));
    System.Threading.Thread.Sleep(150);
  }
}
"@

if (-not (Test-Path $Exe)) { Write-Output "EXE_NOT_FOUND $Exe"; exit 1 }

$log = Join-Path $env:TEMP 'wec_log.txt'
function LineCount { if (Test-Path $log) { return @(Get-Content $log).Count } else { return 0 } }
function Tail([int]$from, [string]$pat) {
  try {
    $l = @(Get-Content $log -Encoding UTF8)
    if ($l.Count -lt $from) { $from = 0 }   # log rotated since the snapshot
    if ($l.Count -le $from) { return @() }
    return @($l[$from..($l.Count-1)] | Where-Object { $_ -match $pat })
  } catch { return @() }
}
function PrivMB {
  $p = Get-Process WeCapture -ErrorAction SilentlyContinue
  if (-not $p) { return -1 }
  $p.Refresh(); return [math]::Round($p.PrivateMemorySize64 / 1MB)
}

# a second process just signals the resident one and exits, so the old build must go first
taskkill /F /IM WeCapture.exe 2>$null | Out-Null
Start-Sleep -Milliseconds 800
Start-Process $Exe | Out-Null
Start-Sleep -Seconds 3
$start = PrivMB
Write-Output ("resident start   Priv={0,5}MB" -f $start)

$after = @()
$peakMax = 0
for ($r = 1; $r -le $Rounds; $r++) {
  $base = LineCount
  Start-Process $Exe -ArgumentList '--capture' | Out-Null

  $ok = $false
  for ($i = 0; $i -lt 80; $i++) {
    Start-Sleep -Milliseconds 100
    if ((Tail $base 'OverlayWindow shown').Count -gt 0) { $ok = $true; break }
  }
  if (-not $ok) { Write-Output "round $r OVERLAY_TIMEOUT"; 1..4 | ForEach-Object { [MemSim]::Esc() }; continue }
  Start-Sleep -Milliseconds 250

  # a region wide enough for a real detect+recognize pass
  [MemSim]::Drag(400, 300, 1900, 1150, 18)

  # Explicitly enter text-select mode ('I') to force one OCR pass. Do not rely on
  # AutoTextSelect - it defaults to off now, and the whole point of this test is the OCR path.
  [MemSim]::Key(0x49)

  for ($i = 0; $i -lt 200; $i++) {
    Start-Sleep -Milliseconds 100
    if ((Tail $base 'TextLayer ready|OCR done|OCR single-line|TextLayer build failed').Count -gt 0) { break }
  }

  $peak = PrivMB      # right after OCR finished, before the overlay closes
  if ($peak -gt $peakMax) { $peakMax = $peak }

  # exit via the toolbar button, whose coords the app logs; Esc is staged (drop text
  # selection -> drop selection -> exit) and races the OCR, so it is only the fallback
  $tb = @(Tail $base 'ToolbarRects ')
  if ($tb.Count -gt 0 -and $tb[-1] -match 'exit=(\d+),(\d+)') {
    [MemSim]::Click([int]$Matches[1], [int]$Matches[2])
  }
  for ($k = 0; $k -lt 8; $k++) {
    if ((Tail $base 'ExitAll called').Count -gt 0) { break }
    [MemSim]::Esc(); Start-Sleep -Milliseconds 200
  }
  Start-Sleep -Milliseconds 900

  $m = PrivMB
  $after += $m
  Write-Output ("round {0,2}        peak={1,5}MB  after-exit={2,5}MB" -f $r, $peak, $m)
}

# MemoryTrim waits 1.5s after the last session, then compacts
Start-Sleep -Seconds 4
$idle = PrivMB
Write-Output ("idle             Priv={0,5}MB" -f $idle)

if ($after.Count -lt 4) { Write-Output "FAIL too few rounds completed ($($after.Count))"; exit 1 }

$ratio = [math]::Round($idle / [math]::Max($peakMax, 1), 2)
Write-Output ("peak={0}MB idle={1}MB  idle/peak={2}" -f $peakMax, $idle, $ratio)

$fail = $false
if ($idle -gt $MaxIdleMB) {
  Write-Output "FAIL idle ${idle}MB exceeds ${MaxIdleMB}MB - memory is being retained"
  $fail = $true
}
if ($ratio -gt $MaxIdleOverPeak) {
  Write-Output "FAIL idle/peak $ratio exceeds $MaxIdleOverPeak - memory is not handed back when idle"
  $fail = $true
}
if ($fail) { exit 1 }

Write-Output 'PASS'
