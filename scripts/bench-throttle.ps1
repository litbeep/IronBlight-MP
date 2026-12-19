<#
.SYNOPSIS
  Dot-source helper for the AI test bench: read the machine's real CPU layout and choose CPU sets for the bench instances.

  . "$PSScriptRoot\bench-throttle.ps1"
  Get-CoreLayout | ft                                   # one row per physical core: threads, efficiency class, mask
  Get-BenchAffinity -LogicalPerInstance 4 -Instances 2  # one 64-bit mask per instance, disjoint, whole physical cores

  Policy: whole physical cores only (all hyperthread siblings of a chosen core go to the same instance); the two instances
  never share a core; the SLOWEST cores (lowest Windows efficiency class, i.e. E-cores on hybrid chips) go first and, within a
  class, the highest-numbered ones, so the foreground game keeps the fast cores and the first cores. -Prefer fast reverses
  the class order. Only processor group 0 is used (up to 64 logical processors).
#>
if (-not ('IbmpCpuLayout' -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
public static class IbmpCpuLayout {
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetLogicalProcessorInformationEx(int relationship, IntPtr buffer, ref int length);
    /// <summary>"efficiencyClass|mask|group" for each physical core (RelationProcessorCore).</summary>
    public static List<string> Cores() {
        int len = 0;
        GetLogicalProcessorInformationEx(0, IntPtr.Zero, ref len);
        IntPtr buf = Marshal.AllocHGlobal(len);
        var res = new List<string>();
        try {
            if (!GetLogicalProcessorInformationEx(0, buf, ref len)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            int off = 0;
            while (off < len) {
                int rel = Marshal.ReadInt32(buf, off), size = Marshal.ReadInt32(buf, off + 4);
                if (rel == 0) {
                    byte eff = Marshal.ReadByte(buf, off + 9);
                    ushort groups = (ushort)Marshal.ReadInt16(buf, off + 30);
                    for (int g = 0; g < groups; g++) {
                        long mask = Marshal.ReadInt64(buf, off + 32 + g * 16);
                        ushort grp = (ushort)Marshal.ReadInt16(buf, off + 40 + g * 16);
                        res.Add(eff + "|" + (ulong)mask + "|" + grp);
                    }
                }
                off += size;
            }
        } finally { Marshal.FreeHGlobal(buf); }
        return res;
    }
}
"@
}

function Get-CoreLayout {
    $i = 0
    foreach ($c in [IbmpCpuLayout]::Cores()) {
        $p = $c.Split('|'); $mask = [UInt64]$p[1]
        $bits = 0..63 | Where-Object { ($mask -shr $_) -band 1 }
        [pscustomobject]@{ Core = $i++; Group = [int]$p[2]; EfficiencyClass = [int]$p[0]; Threads = @($bits).Count; Logical = ($bits -join ','); Mask = $mask }
    }
}

function Get-BenchAffinity {
    param([int]$LogicalPerInstance = 4, [int]$Instances = 2, [ValidateSet('slow', 'fast')] [string]$Prefer = 'slow')
    $cores = @(Get-CoreLayout | Where-Object Group -eq 0)
    $ordered = if ($Prefer -eq 'slow') { $cores | Sort-Object EfficiencyClass, @{ Expression = { ($_.Logical -split ',')[0] -as [int] }; Descending = $true } }
               else { $cores | Sort-Object @{ Expression = 'EfficiencyClass'; Descending = $true }, @{ Expression = { ($_.Logical -split ',')[0] -as [int] }; Descending = $true } }
    $queue = [System.Collections.Generic.Queue[object]]::new(); $ordered | ForEach-Object { $queue.Enqueue($_) }
    $masks = @()
    for ($n = 0; $n -lt $Instances; $n++) {
        [UInt64]$m = 0; $have = 0
        while ($have -lt $LogicalPerInstance -and $queue.Count -gt 0) { $c = $queue.Dequeue(); $m = $m -bor $c.Mask; $have += $c.Threads }
        if ($m -eq 0) { throw "Not enough cores for $Instances instances of $LogicalPerInstance logical processors." }
        # Never hand out more than half of the machine in total.
        $masks += $m
    }
    $total = ($masks | ForEach-Object { $v = $_; (0..63 | Where-Object { ($v -shr $_) -band 1 }).Count } | Measure-Object -Sum).Sum
    $all = ($cores | Measure-Object Threads -Sum).Sum
    if ($total * 2 -gt $all) { Write-Warning "The bench would take $total of $all logical processors (more than half); lower -Cores." }
    return $masks
}
