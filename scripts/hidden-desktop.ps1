<#
.SYNOPSIS
  Dot-source helper: start processes on a Windows desktop of their own that is never shown, so their windows can't take
  the keyboard focus or the mouse pointer from whoever is using the PC. Same method as TelltaleWorkshop's
  tools/run_on_hidden_desktop.ps1 (CreateDesktop + CreateProcess with STARTUPINFO.lpDesktop = "WinSta0\<name>").

  . "$PSScriptRoot\hidden-desktop.ps1"
  $pid = Start-OnHiddenDesktop -CommandLine '"C:\game\Game.exe" -screen-fullscreen 0' -WorkDir 'C:\game'
  Get-HiddenDesktopWindows -Desktop ibmp_tests   # top-level windows on that desktop (handle, pid, class)

  The new process inherits this process's environment (set IBMP_* env vars before calling). The desktop lives on while any
  process runs on it; CreateDesktop with an existing name opens it, so later calls share the same desktop.
#>

if (-not ('IbmpHiddenDesktop' -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
public static class IbmpHiddenDesktop {
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct STARTUPINFO { public int cb; public string lpReserved; public string lpDesktop; public string lpTitle; public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags; public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError; }
    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr devmode, int flags, uint access, IntPtr sa);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr OpenDesktop(string name, int flags, bool inherit, uint access);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool CloseDesktop(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool CreateProcess(string app, string cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll")] public static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll")] public static extern bool GetExitCodeProcess(IntPtr h, out uint code);
    [DllImport("kernel32.dll")] public static extern bool TerminateProcess(IntPtr h, uint code);
    [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool SetPriorityClass(IntPtr h, uint cls);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool SetProcessAffinityMask(IntPtr h, UIntPtr mask);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern uint ResumeThread(IntPtr h);

    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumDesktopWindows(IntPtr desk, EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern int GetClassName(IntPtr h, StringBuilder b, int max);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);

    /// <summary>"hwnd|pid|class" for each visible top-level window on the named desktop.</summary>
    public static List<string> Windows(string desktop) {
        var res = new List<string>();
        IntPtr d = OpenDesktop(desktop, 0, false, 0x0040 /*DESKTOP_ENUMERATE*/ | 0x0001 /*READOBJECTS*/);
        if (d == IntPtr.Zero) return res;
        try {
            EnumDesktopWindows(d, (h, l) => {
                if (!IsWindowVisible(h)) return true;
                uint pid; GetWindowThreadProcessId(h, out pid);
                var sb = new StringBuilder(256); GetClassName(h, sb, 256);
                res.Add(h.ToInt64() + "|" + pid + "|" + sb);
                return true;
            }, IntPtr.Zero);
        } finally { CloseDesktop(d); }
        return res;
    }
}
"@
}

$script:IbmpGenericAll = 0x10000000

function Start-OnHiddenDesktop {
    param(
        [Parameter(Mandatory)] [string] $CommandLine,
        [string] $WorkDir = (Get-Location).Path,
        [string] $Desktop = 'ibmp_tests',
        [uint32] $Flags = 0,          # e.g. 0x08000000 CREATE_NO_WINDOW for cmd.exe wrappers
        [switch] $Wait,
        [int] $TimeoutSec = 900,
        # Optional limits. When either is given the process is created suspended, limited, then resumed, so they are
        # in place before the program's first instruction (Unity sizes its worker threads at startup). A limit that
        # fails to apply is warned about and the process runs anyway; it is never left suspended.
        [ValidateSet('', 'Idle', 'BelowNormal', 'Normal')] [string] $Priority = '',
        [UInt64] $AffinityMask = 0
    )
    $desk = [IbmpHiddenDesktop]::CreateDesktop($Desktop, [IntPtr]::Zero, [IntPtr]::Zero, 0, $script:IbmpGenericAll, [IntPtr]::Zero)
    if ($desk -eq [IntPtr]::Zero) { throw "Could not make the desktop '$Desktop' (Windows error $([Runtime.InteropServices.Marshal]::GetLastWin32Error()))." }
    try {
        $si = New-Object IbmpHiddenDesktop+STARTUPINFO
        $si.cb = [Runtime.InteropServices.Marshal]::SizeOf($si)
        $si.lpDesktop = "WinSta0\$Desktop"
        $pi = New-Object IbmpHiddenDesktop+PROCESS_INFORMATION
        # [NullString]::Value: a PowerShell $null would reach Windows as an empty program name.
        $limited = ($Priority -and $Priority -ne 'Normal') -or $AffinityMask -ne 0
        $createFlags = if ($limited) { $Flags -bor 0x4 } else { $Flags }   # CREATE_SUSPENDED
        if (-not [IbmpHiddenDesktop]::CreateProcess([NullString]::Value, $CommandLine, [IntPtr]::Zero, [IntPtr]::Zero, $false, $createFlags, [IntPtr]::Zero, $WorkDir, [ref]$si, [ref]$pi)) {
            throw "Could not start '$CommandLine' (Windows error $([Runtime.InteropServices.Marshal]::GetLastWin32Error()))."
        }
        $procId = $pi.dwProcessId
        if ($limited) {
            try {
                if ($Priority -and $Priority -ne 'Normal') {
                    $cls = @{ Idle = 0x40; BelowNormal = 0x4000 }[$Priority]
                    if (-not [IbmpHiddenDesktop]::SetPriorityClass($pi.hProcess, [uint32]$cls)) { Write-Warning "pid ${procId}: could not set priority $Priority (Windows error $([Runtime.InteropServices.Marshal]::GetLastWin32Error()))." }
                }
                if ($AffinityMask -ne 0) {
                    if (-not [IbmpHiddenDesktop]::SetProcessAffinityMask($pi.hProcess, [UIntPtr]$AffinityMask)) { Write-Warning "pid ${procId}: could not set affinity 0x$($AffinityMask.ToString('X')) (Windows error $([Runtime.InteropServices.Marshal]::GetLastWin32Error()))." }
                }
            }
            catch { Write-Warning "pid ${procId}: applying limits failed: $($_.Exception.Message)" }
            finally {
                # Always resume, whatever happened above.
                if ([IbmpHiddenDesktop]::ResumeThread($pi.hThread) -eq [uint32]::MaxValue) {
                    Write-Warning "pid ${procId}: ResumeThread failed; stopping it so no suspended process is left behind."
                    [IbmpHiddenDesktop]::TerminateProcess($pi.hProcess, 1) | Out-Null
                }
            }
        }
        $code = $null
        if ($Wait) {
            if ([IbmpHiddenDesktop]::WaitForSingleObject($pi.hProcess, [uint32]($TimeoutSec * 1000)) -ne 0) {
                [IbmpHiddenDesktop]::TerminateProcess($pi.hProcess, 124) | Out-Null
                [IbmpHiddenDesktop]::WaitForSingleObject($pi.hProcess, 10000) | Out-Null
                Write-Warning "Stopped after $TimeoutSec s."
            }
            $c = [uint32]0; [IbmpHiddenDesktop]::GetExitCodeProcess($pi.hProcess, [ref]$c) | Out-Null; $code = $c
        }
        [IbmpHiddenDesktop]::CloseHandle($pi.hThread) | Out-Null
        [IbmpHiddenDesktop]::CloseHandle($pi.hProcess) | Out-Null
        if ($Wait) { return $code } else { return $procId }
    }
    finally { [IbmpHiddenDesktop]::CloseDesktop($desk) | Out-Null }   # running processes keep the desktop alive
}

function Get-HiddenDesktopWindows {
    param([string] $Desktop = 'ibmp_tests')
    foreach ($w in [IbmpHiddenDesktop]::Windows($Desktop)) {
        $p = $w.Split('|', 3)
        [pscustomobject]@{ Handle = [IntPtr][long]$p[0]; ProcessId = [int]$p[1]; Class = $p[2] }
    }
}
