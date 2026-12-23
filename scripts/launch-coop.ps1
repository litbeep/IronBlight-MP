<#
.SYNOPSIS
  Launch the two-instance local co-op test: host (left) + client (right), side by side.

.DESCRIPTION
  Starts the host from IronBlightDir and the client from IronBlightDir2 (both read from the
  gitignored IronBlightMP.local.props at the repo root - see IronBlightMP.local.props.example),
  wired over localhost with the IBMP_* env vars, then places the two game windows side by side
  on the primary screen: each gets the largest 16:9 client area that fits its half with -Gap
  pixels around and between them, centered vertically (1216x684 each on a 2560x1440 display).

  Window positioning only takes effect when the game runs WINDOWED (not exclusive
  fullscreen). If a window stays fullscreen, set the game to Windowed once and it'll
  place correctly on subsequent launches.

.PARAMETER Port
  Host listen / client connect port (default 9050).

.PARAMETER Autoload
  Default off: both instances wait in the co-op lobby, connected. -Autoload $true continues into the latest save.

.PARAMETER Hidden
  Start both instances on a hidden Windows desktop (scripts/hidden-desktop.ps1) so they never take the keyboard focus or
  mouse pointer. Windows are not positioned; each renders at -Width x -Height. Capture them with
  scripts/capture-windows.ps1 -Desktop <name>. Use this for automated test runs.

.PARAMETER Desktop
  Name of the hidden desktop (default ibmp_tests).

.PARAMETER Gap
  Minimum spacing in pixels between the windows and the screen edges (default 24).
#>
param(
    [int]$Port = 9050,
    [bool]$Autoload = $false,
    # Dev overrides: game copies other than the ones in IronBlightMP.local.props, and extra per-role IBMP_* env vars.
    [string]$HostDir = '',
    [string]$ClientDir = '',
    [hashtable]$HostEnv = @{},
    [hashtable]$ClientEnv = @{},
    [switch]$Hidden,
    [string]$Desktop = 'ibmp_tests',
    [int]$Width = 1280,
    [int]$Height = 720,
    [int]$Gap = 24,
    # -Hidden only: process limits applied before the game's first instruction (see Start-OnHiddenDesktop). 0 / '' = none.
    [UInt64]$HostAffinity = 0,
    [UInt64]$ClientAffinity = 0,
    [ValidateSet('', 'Idle', 'BelowNormal', 'Normal')] [string]$Priority = ''
)

$ErrorActionPreference = 'Stop'

# Game-copy paths come from the same local props file the build uses, so a drive move or a
# fresh clone only has to edit one file.
$propsPath = Join-Path $PSScriptRoot '..\IronBlightMP.local.props'
if (-not (Test-Path $propsPath)) {
    throw "Missing $propsPath - copy IronBlightMP.local.props.example to IronBlightMP.local.props and set IronBlightDir / IronBlightDir2."
}
$props     = ([xml](Get-Content -Raw $propsPath)).Project.PropertyGroup
$hostDir   = if ($HostDir)   { $HostDir }   else { "$($props.IronBlightDir)".Trim() }
$clientDir = if ($ClientDir) { $ClientDir } else { "$($props.IronBlightDir2)".Trim() }
if (-not $hostDir -or -not $clientDir) { throw "IronBlightDir and IronBlightDir2 must both be set in $propsPath for a two-instance launch." }
foreach ($d in @($hostDir, $clientDir)) {
    if (-not (Test-Path (Join-Path $d 'MelonLoader'))) { throw "No MelonLoader install in $d" }
    # Without the proxy DLL the game starts unmodded and never joins. Antivirus has quarantined it before.
    if (-not (Test-Path (Join-Path $d 'winhttp.dll'))) { throw "winhttp.dll (the MelonLoader proxy) is missing in $d, so the mod would not load. Check the antivirus quarantine." }
}
$exeName   = 'Iron Blight.exe'

Add-Type -AssemblyName System.Windows.Forms
# A loaded type can't be redefined in the same PowerShell session: bump the version suffix
# whenever this C# changes, or a session that ran an older copy of the script breaks.
if (-not ('IbmpWinV2' -as [type])) {
Add-Type @"
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
public static class IbmpWinV2 {
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
    [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr hWnd, int X, int Y, int nWidth, int nHeight, bool bRepaint);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] static extern int GetClassName(IntPtr hWnd, StringBuilder buf, int max);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
    delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    // The Unity render window of a process, identified by its window class ("UnityWndClass"),
    // NOT the MelonLoader console that also belongs to the same process.
    public static IntPtr FindUnityWindow(uint targetPid) {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, l) => {
            uint pid; GetWindowThreadProcessId(h, out pid);
            if (pid != targetPid || !IsWindowVisible(h)) return true;
            var sb = new StringBuilder(256);
            GetClassName(h, sb, sb.Capacity);
            if (sb.ToString() == "UnityWndClass") { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
"@
}

# Physical pixels, so the layout is right under display scaling (125%, 150%, ...).
[void][IbmpWinV2]::SetProcessDPIAware()

# Side-by-side 16:9 layout on the primary screen's work area (excludes the taskbar).
# Sizes are the game's CLIENT area; the title bar/border is added when the window is moved.
$wa = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
$frameW = 16; $frameH = 39   # planning estimate of the window frame; the real one is measured per window
$clientW = [math]::Floor(((($wa.Width - 3 * $Gap) / 2) - $frameW) / 16) * 16
$maxClientH = $wa.Height - 2 * $Gap - $frameH
if ($clientW * 9 / 16 -gt $maxClientH) { $clientW = [math]::Floor($maxClientH / 9) * 16 }
$clientW = [int]$clientW; $clientH = [int]($clientW * 9 / 16)
$sideGap = [int](($wa.Width - 2 * ($clientW + $frameW)) / 3)
$leftX   = $wa.X + $sideGap
$rightX  = $leftX + $clientW + $frameW + $sideGap
$topY    = $wa.Y + [int](($wa.Height - ($clientH + $frameH)) / 2)

function Start-Instance {
    param([string]$Dir, [hashtable]$EnvVars, [UInt64]$Affinity = 0)
    foreach ($k in $EnvVars.Keys) { Set-Item "Env:$k" $EnvVars[$k] }
    $extra = if ($EnvVars.ContainsKey('IBMP_MODE') -and $EnvVars['IBMP_MODE'] -eq 'host') { $HostEnv } else { $ClientEnv }
    foreach ($k in $extra.Keys) { Set-Item "Env:$k" "$($extra[$k])" }
    # Remove IBMP_HOST for the host role so a stale value doesn't leak in.
    if (-not $EnvVars.ContainsKey('IBMP_HOST')) { Remove-Item Env:IBMP_HOST -ErrorAction SilentlyContinue }
    # Force windowed so the window can be positioned (fullscreen windows can't be moved).
    # Starting at the target resolution keeps the game from rendering at its saved size and then being squashed.
    $unityArgs = @('-screen-fullscreen', '0', '-screen-width', "$clientW", '-screen-height', "$clientH")
    if ($Hidden) {
        $line = '"{0}" -screen-fullscreen 0 -screen-width {1} -screen-height {2}' -f (Join-Path $Dir $exeName), $Width, $Height
        $procId = Start-OnHiddenDesktop -CommandLine $line -WorkDir $Dir -Desktop $Desktop -Priority $Priority -AffinityMask $Affinity
        $proc = Get-Process -Id $procId
    } else {
        $proc = Start-Process -FilePath (Join-Path $Dir $exeName) -WorkingDirectory $Dir -ArgumentList $unityArgs -PassThru
    }
    foreach ($k in $extra.Keys) { Remove-Item "Env:$k" -ErrorAction SilentlyContinue }   # don't leak role-specific vars to the next instance
    return $proc
}

function Move-WhenReady {
    param([System.Diagnostics.Process]$Proc, [int]$X, [int]$Y, [int]$W, [int]$H, [string]$Label)
    $handle = [IntPtr]::Zero
    $deadline = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $deadline) {
        $Proc.Refresh()
        if ($Proc.HasExited) { Write-Warning "$Label exited before it could be positioned."; return }
        # Find the Unity render window (by class), not the MelonLoader console.
        $handle = [IbmpWinV2]::FindUnityWindow([uint32]$Proc.Id)
        if ($handle -ne [IntPtr]::Zero) { break }
        Start-Sleep -Milliseconds 300
    }
    if ($handle -eq [IntPtr]::Zero) { Write-Warning "$Label Unity window never appeared; not positioned."; return }

    # The game repositions/sizes its own window during startup, so a single MoveWindow gets
    # overridden. Re-apply for a few seconds until it settles and our placement wins.
    # $W x $H is the client area: add the window's real frame (title bar + borders) each pass.
    $wr = New-Object IbmpWinV2+RECT; $cr = New-Object IbmpWinV2+RECT
    for ($i = 0; $i -lt 16; $i++) {
        [void][IbmpWinV2]::ShowWindow($handle, 9)  # SW_RESTORE (undo any maximize)
        [void][IbmpWinV2]::GetWindowRect($handle, [ref]$wr); [void][IbmpWinV2]::GetClientRect($handle, [ref]$cr)
        $fw = ($wr.R - $wr.L) - ($cr.R - $cr.L); $fh = ($wr.B - $wr.T) - ($cr.B - $cr.T)
        [void][IbmpWinV2]::MoveWindow($handle, $X, $Y, $W + $fw, $H + $fh, $true)
        Start-Sleep -Milliseconds 500
    }
    [void][IbmpWinV2]::GetClientRect($handle, [ref]$cr)
    Write-Host ("{0} positioned at ({1},{2}), client {3}x{4}." -f $Label, $X, $Y, ($cr.R - $cr.L), ($cr.B - $cr.T))
}

$autoVal = if ($Autoload) { '1' } else { '0' }

if ($Hidden) {
    . (Join-Path $PSScriptRoot 'hidden-desktop.ps1')
    # Hold a handle on the desktop until both game windows exist, so it can't vanish before their GUI threads attach.
    $keeper = [IbmpHiddenDesktop]::CreateDesktop($Desktop, [IntPtr]::Zero, [IntPtr]::Zero, 0, 0x10000000, [IntPtr]::Zero)
    if ($keeper -eq [IntPtr]::Zero) { throw "Could not make the hidden desktop '$Desktop'." }
}

function Wait-HiddenWindow {
    param([System.Diagnostics.Process]$Proc, [string]$Label)
    $deadline = (Get-Date).AddSeconds(90)
    while ((Get-Date) -lt $deadline) {
        $Proc.Refresh()
        if ($Proc.HasExited) { Write-Warning "$Label exited (code $($Proc.ExitCode))."; return }
        if (Get-HiddenDesktopWindows -Desktop $Desktop | Where-Object { $_.ProcessId -eq $Proc.Id -and $_.Class -eq 'UnityWndClass' }) {
            Write-Host "$Label window is up on hidden desktop '$Desktop' (pid $($Proc.Id))."; return
        }
        Start-Sleep -Milliseconds 500
    }
    Write-Warning "$Label Unity window never appeared on '$Desktop'."
}

Write-Host "Launching HOST (left)  from $hostDir  on port $Port ..."
$hostProc = Start-Instance -Dir $hostDir -EnvVars @{
    IBMP_MODE = 'host'; IBMP_PORT = "$Port"; IBMP_AUTOLOAD = $autoVal; IBMP_DEBUG = '1'
} -Affinity $HostAffinity

Start-Sleep -Seconds 1

Write-Host "Launching CLIENT (right) from $clientDir -> 127.0.0.1:$Port ..."
$clientProc = Start-Instance -Dir $clientDir -EnvVars @{
    IBMP_MODE = 'client'; IBMP_HOST = '127.0.0.1'; IBMP_PORT = "$Port"; IBMP_AUTOLOAD = $autoVal; IBMP_DEBUG = '1'
} -Affinity $ClientAffinity

if ($Hidden) {
    Wait-HiddenWindow -Proc $hostProc -Label 'HOST'
    Wait-HiddenWindow -Proc $clientProc -Label 'CLIENT'
    [void][IbmpHiddenDesktop]::CloseDesktop($keeper)
    Write-Host "HOST pid $($hostProc.Id), CLIENT pid $($clientProc.Id). Stop them with Stop-Process -Id <pid>."
} else {
Move-WhenReady -Proc $hostProc   -X $leftX  -Y $topY -W $clientW -H $clientH -Label 'HOST'
Move-WhenReady -Proc $clientProc -X $rightX -Y $topY -W $clientW -H $clientH -Label 'CLIENT'
}

Write-Host 'Both instances launched.'
