<#
.SYNOPSIS
  Capture each running Iron Blight game window to PNG with PrintWindow (no screen copy, works for covered windows).

.PARAMETER Out
  Output folder. Files are <Tag>-host.png / <Tag>-client.png (role from IBMP_MODE is unknown here, so the role is the
  process's game folder: the one matching IronBlightDir2 in IronBlightMP.local.props is "client").

.PARAMETER Desktop
  Hidden desktop to look on (from launch-coop.ps1 -Hidden). Omit for windows on the visible desktop. Window handles are
  only usable from the desktop that owns them, so the script re-runs itself on that desktop and prints its output.
#>
param(
    [string]$Tag = 'cap',
    [Parameter(Mandatory)] [string]$Out,
    [string]$Desktop = '',
    [string]$ClientDir = '',     # game copy that counts as "client" (default: IronBlightDir2)
    [string]$OnDesktopLog = ''   # internal: set when re-run on the hidden desktop
)
$ErrorActionPreference = 'Stop'

if ($Desktop -and -not $OnDesktopLog) {
    . (Join-Path $PSScriptRoot 'hidden-desktop.ps1')
    $log = Join-Path ([IO.Path]::GetTempPath()) "ibmp_capture_$PID.txt"
    $pwsh = (Get-Process -Id $PID).Path
    $line = '"{0}" -NoProfile -ExecutionPolicy Bypass -File "{1}" -Tag "{2}" -Out "{3}" -OnDesktopLog "{4}" -ClientDir "{5}"' -f $pwsh, $PSCommandPath, $Tag, $Out, $log, $ClientDir
    $code = Start-OnHiddenDesktop -CommandLine $line -WorkDir $PSScriptRoot -Desktop $Desktop -Flags 0x08000000 -Wait -TimeoutSec 60
    if (Test-Path $log) { Get-Content $log | Where-Object { $_ -match '\.png$|WARNING|Exception|error' }; Remove-Item $log -Force }
    if ($code -ne 0) { Write-Warning "Capture on desktop '$Desktop' exited with code $code." }
    exit [int]$code
}
if ($OnDesktopLog) { Start-Transcript -Path $OnDesktopLog -UseMinimalHeader | Out-Null }
Add-Type -AssemblyName System.Drawing
if (-not ('IbmpCap' -as [type])) {
    Add-Type @"
using System; using System.Runtime.InteropServices; using System.Text;
public static class IbmpCap {
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint f);
  [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] static extern bool EnumWindows(EP cb, IntPtr l);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint p);
  [DllImport("user32.dll")] static extern int GetClassName(IntPtr h, StringBuilder b, int m);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  public struct RECT { public int L, T, R, B; }
  delegate bool EP(IntPtr h, IntPtr l);
  public static IntPtr Find(uint pid) { IntPtr f = IntPtr.Zero; EnumWindows((h,l)=>{ uint p; GetWindowThreadProcessId(h, out p); if (p!=pid||!IsWindowVisible(h)) return true; var sb=new StringBuilder(256); GetClassName(h,sb,256); if (sb.ToString()=="UnityWndClass"){f=h;return false;} return true;}, IntPtr.Zero); return f; }
}
"@
}

$propsPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'IronBlightMP.local.props'
if (-not $ClientDir -and (Test-Path $propsPath)) { $ClientDir = "$(([xml](Get-Content -Raw $propsPath)).Project.PropertyGroup.IronBlightDir2)".Trim() }

New-Item -ItemType Directory -Force $Out | Out-Null
foreach ($p in Get-Process 'Iron Blight' -ErrorAction SilentlyContinue) {
    $role = if ($clientDir -and $p.Path -like "$clientDir*") { 'client' } else { 'host' }
    $h = [IbmpCap]::Find([uint32]$p.Id)   # EnumWindows sees the windows of the desktop this process runs on
    if ($h -eq [IntPtr]::Zero) { continue }
    $r = New-Object IbmpCap+RECT; [void][IbmpCap]::GetClientRect($h, [ref]$r)
    $w = $r.R - $r.L; $ht = $r.B - $r.T; if ($w -le 0 -or $ht -le 0) { continue }
    $bmp = New-Object System.Drawing.Bitmap $w, $ht
    $g = [System.Drawing.Graphics]::FromImage($bmp); $hdc = $g.GetHdc()
    $ok = [IbmpCap]::PrintWindow($h, $hdc, 3)   # PW_CLIENTONLY | PW_RENDERFULLCONTENT
    $g.ReleaseHdc($hdc); $g.Dispose()
    $f = Join-Path $Out "$Tag-$role.png"; $bmp.Save($f, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
    if (-not $ok) { Write-Warning "PrintWindow failed for $role (pid $($p.Id))." }
    Write-Output $f
}
if ($OnDesktopLog) { Stop-Transcript | Out-Null }
