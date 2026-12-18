<#
.SYNOPSIS
  Launch the two-instance local co-op test: host (left half) + client (right half).

.DESCRIPTION
  Starts the host from IronBlightDir and the client from IronBlightDir2 (both read from the
  gitignored IronBlightMP.local.props at the repo root - see IronBlightMP.local.props.example),
  wired over localhost with the IBMP_* env vars, then positions each game window on its
  half of the primary screen so the two instances stay organized.

  Window positioning only takes effect when the game runs WINDOWED (not exclusive
  fullscreen). If a window stays fullscreen, set the game to Windowed once and it'll
  place correctly on subsequent launches.

.PARAMETER Port
  Host listen / client connect port (default 9050).

.PARAMETER Autoload
  Auto-continue into the latest save on both instances (default on). Pass -Autoload:$false to disable.
#>
param(
    [int]$Port = 9050,
    [bool]$Autoload = $true
)

$ErrorActionPreference = 'Stop'

# Game-copy paths come from the same local props file the build uses, so a drive move or a
# fresh clone only has to edit one file.
$propsPath = Join-Path $PSScriptRoot '..\IronBlightMP.local.props'
if (-not (Test-Path $propsPath)) {
    throw "Missing $propsPath - copy IronBlightMP.local.props.example to IronBlightMP.local.props and set IronBlightDir / IronBlightDir2."
}
$props     = ([xml](Get-Content -Raw $propsPath)).Project.PropertyGroup
$hostDir   = "$($props.IronBlightDir)".Trim()
$clientDir = "$($props.IronBlightDir2)".Trim()
if (-not $hostDir -or -not $clientDir) { throw "IronBlightDir and IronBlightDir2 must both be set in $propsPath for a two-instance launch." }
foreach ($d in @($hostDir, $clientDir)) {
    if (-not (Test-Path (Join-Path $d 'MelonLoader'))) { throw "No MelonLoader install in $d" }
}
$exeName   = 'Iron Blight.exe'

Add-Type -AssemblyName System.Windows.Forms
Add-Type @"
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
public static class Win {
    [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr hWnd, int X, int Y, int nWidth, int nHeight, bool bRepaint);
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

# Primary screen work area, split into left / right halves.
$wa = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
$halfW = [int]($wa.Width / 2)

function Start-Instance {
    param([string]$Dir, [hashtable]$EnvVars)
    foreach ($k in $EnvVars.Keys) { Set-Item "Env:$k" $EnvVars[$k] }
    # Remove IBMP_HOST for the host role so a stale value doesn't leak in.
    if (-not $EnvVars.ContainsKey('IBMP_HOST')) { Remove-Item Env:IBMP_HOST -ErrorAction SilentlyContinue }
    # Force windowed so the window can be positioned (fullscreen windows can't be moved).
    $unityArgs = @('-screen-fullscreen', '0')
    return Start-Process -FilePath (Join-Path $Dir $exeName) -WorkingDirectory $Dir -ArgumentList $unityArgs -PassThru
}

function Move-WhenReady {
    param([System.Diagnostics.Process]$Proc, [int]$X, [int]$Y, [int]$W, [int]$H, [string]$Label)
    $handle = [IntPtr]::Zero
    $deadline = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $deadline) {
        $Proc.Refresh()
        if ($Proc.HasExited) { Write-Warning "$Label exited before it could be positioned."; return }
        # Find the Unity render window (by class), not the MelonLoader console.
        $handle = [Win]::FindUnityWindow([uint32]$Proc.Id)
        if ($handle -ne [IntPtr]::Zero) { break }
        Start-Sleep -Milliseconds 300
    }
    if ($handle -eq [IntPtr]::Zero) { Write-Warning "$Label Unity window never appeared; not positioned."; return }

    # The game repositions/sizes its own window during startup, so a single MoveWindow gets
    # overridden. Re-apply for a few seconds until it settles and our placement wins.
    for ($i = 0; $i -lt 16; $i++) {
        [void][Win]::ShowWindow($handle, 9)  # SW_RESTORE (undo any maximize)
        [void][Win]::MoveWindow($handle, $X, $Y, $W, $H, $true)
        Start-Sleep -Milliseconds 500
    }
    Write-Host ("{0} positioned at ({1},{2}) {3}x{4}." -f $Label, $X, $Y, $W, $H)
}

$autoVal = if ($Autoload) { '1' } else { '0' }

Write-Host "Launching HOST (left)  from $hostDir  on port $Port ..."
$hostProc = Start-Instance -Dir $hostDir -EnvVars @{
    IBMP_MODE = 'host'; IBMP_PORT = "$Port"; IBMP_AUTOLOAD = $autoVal; IBMP_DEBUG = '1'
}

Start-Sleep -Seconds 1

Write-Host "Launching CLIENT (right) from $clientDir -> 127.0.0.1:$Port ..."
$clientProc = Start-Instance -Dir $clientDir -EnvVars @{
    IBMP_MODE = 'client'; IBMP_HOST = '127.0.0.1'; IBMP_PORT = "$Port"; IBMP_AUTOLOAD = $autoVal; IBMP_DEBUG = '1'
}

Move-WhenReady -Proc $hostProc   -X $wa.X            -Y $wa.Y -W $halfW              -H $wa.Height -Label 'HOST'
Move-WhenReady -Proc $clientProc -X ($wa.X + $halfW) -Y $wa.Y -W ($wa.Width - $halfW) -H $wa.Height -Label 'CLIENT'

Write-Host 'Both instances launched.'
