<#
.SYNOPSIS
  Drive the in-game AI test server (src/Client/Debug/AiTest.cs) in a host + client pair, from the command line.

.DESCRIPTION
  up       Launch both instances on a hidden desktop with the server on, and wait until both are in game and connected.
  down     Stop the instances that `up` started (never any others).
  host     Send one command to the host:    aitest.ps1 host npcs alive=1
  client   Send one command to the client:  aitest.ps1 client see id=nearest
  both     Send one command to both peers.
  spawn    Spawn on the host, with an optional enemy type set on BOTH peers first:
             aitest.ps1 spawn prefab=gopnik at=1,0,3
  layout   Put the two players somewhere (reference = the host's spot, or an enemy with npc=<id>):
             together | split (25-60 m apart) | far (as far apart as the map allows) | indoors | outdoors | inout
             with an enemy (npc=<id>, default nearest): cover (host in the open, client behind something) | hidden (both) |
             flank (either side) | frontback
             custom: aitest.ps1 layout custom host="where=indoor min=5 max=15" client="los=blocked npc=nearest"
           Enemies are frozen while players are placed; hold=1 keeps them frozen until `aitest.ps1 host ai on=1`.
           seed=N picks other spots. Ends with a report of where each player really stands.
  save     Remember both players' spots in this scene: aitest.ps1 save name=stairwell
  load     Put both players back on saved spots. `load` without a name lists them.
  where    Report where each player stands now.
  settle   Wait (timeout=10 s) until both players stand still and each doll is within 0.25 m on the other peer.
  compare  Join both peers' enemy lists by id and show where they disagree.
  watch    Sample `compare` repeatedly: aitest.ps1 watch seconds=10 every=0.5
  shot     Screenshot both windows: aitest.ps1 shot tag=name   (PNGs in scratchpad/ai/shots)
  throttle Change the running pair: aitest.ps1 throttle fps=60 [priority=Normal]; fps=0 removes the cap. No args reports it.
  log      Problems in both Latest.log files (crash code, exceptions, errors, missing hooks, failed client Die()).

  Run `aitest.ps1 host help` for the in-game commands. Replies are printed as JSON.

.PARAMETER FpsCap
  `up` caps both instances at this frame rate (default 30; 0 = no throttling at all: no cap, normal priority, all cores).
  -Cores N logical processors each (default 4, whole physical cores, slowest cores first, disjoint), -Priority (default
  BelowNormal), -Prefer slow|fast. Only the processes `up` starts are limited.

.PARAMETER HostEnv
  Extra IBMP_* variables for the host on `up`; -ClientEnv likewise for the client.
#>
param(
    [Parameter(Mandatory, Position = 0)]
    [ValidateSet('up', 'down', 'host', 'client', 'both', 'spawn', 'layout', 'save', 'load', 'where', 'compare', 'watch', 'shot', 'log', 'throttle', 'settle')]
    [string]$Action,
    [Parameter(Position = 1, ValueFromRemainingArguments)] [string[]]$Rest = @(),
    [string]$HostDir = '',
    [string]$ClientDir = '',
    [hashtable]$HostEnv = @{},
    [hashtable]$ClientEnv = @{},
    [int]$Port = 9050,
    [int]$HostCmdPort = 9151,
    [int]$ClientCmdPort = 9152,
    [string]$Desktop = 'ibmp_tests',
    [int]$TimeoutSec = 180,
    # Background-instance throttle for `up` (so the owner's foreground game stays smooth). -FpsCap 0 = no throttling at all.
    [int]$FpsCap = 30,
    [int]$Cores = 4,                                   # logical processors per instance (whole physical cores)
    [ValidateSet('BelowNormal', 'Idle', 'Normal')] [string]$Priority = 'BelowNormal',
    [ValidateSet('slow', 'fast')] [string]$Prefer = 'slow'   # which cores the bench takes: slow = E-cores first
)
$ErrorActionPreference = 'Stop'

$root      = Split-Path $PSScriptRoot
$work      = Join-Path $root 'scratchpad\ai'
$stateFile = Join-Path $work 'session.json'
$spotFile  = Join-Path $work 'spots.json'
$null = New-Item -ItemType Directory -Force $work
$session = if (Test-Path $stateFile) { Get-Content -Raw $stateFile | ConvertFrom-Json } else { $null }

# The other actions follow whatever `up` was started with, so ports and folders are given once.
if ($session -and $Action -ne 'up') {
    $HostCmdPort = $session.hostCmdPort; $ClientCmdPort = $session.clientCmdPort
    $HostDir = $session.hostDir; $ClientDir = $session.clientDir; $Desktop = $session.desktop
}
if (-not $HostDir -or -not $ClientDir) {
    $props = ([xml](Get-Content -Raw (Join-Path $root 'IronBlightMP.local.props'))).Project.PropertyGroup
    if (-not $HostDir)   { $HostDir   = "$($props.IronBlightDir)".Trim() }
    if (-not $ClientDir) { $ClientDir = "$($props.IronBlightDir2)".Trim() }
}

# Undo what PowerShell does to arguments: it strips quotes, and it turns at=1,2,3 into an array ("at=1 2 3").
function Join-Command([string[]]$Parts) {
    $Parts = $Parts | ForEach-Object { if ($_ -match '^(at|ref|describe)=[-\d.]+( [-\d.]+){2}$') { $_ -replace ' ', ',' } else { $_ } }
    ($Parts | ForEach-Object { if ($_ -match '^([A-Za-z]+)=(.*\s.*)$') { '{0}="{1}"' -f $Matches[1], $Matches[2] } else { $_ } }) -join ' '
}

function Send-Raw([int]$CmdPort, [string]$Line) {
    $tcp = [Net.Sockets.TcpClient]::new()
    try {
        $tcp.Connect('127.0.0.1', $CmdPort)
        $tcp.ReceiveTimeout = 15000
        $stream = $tcp.GetStream()
        $bytes = [Text.Encoding]::UTF8.GetBytes("$Line`n")
        $stream.Write($bytes, 0, $bytes.Length)
        $reply = [IO.StreamReader]::new($stream, [Text.Encoding]::UTF8).ReadLine()
        if (-not $reply) { throw "Port $CmdPort closed the connection without a reply." }
        return $reply
    }
    finally { $tcp.Dispose() }
}
function Send-Command([int]$CmdPort, [string]$Line) { Send-Raw $CmdPort $Line | ConvertFrom-Json }

function Get-Arg([string]$Name, $Default) {
    foreach ($r in $Rest) { if ($r -like "$Name=*") { return $r.Substring($Name.Length + 1) } }
    return $Default
}

function Get-Distance($A, $B) {
    if (-not $A -or -not $B) { return $null }
    [math]::Round([math]::Sqrt([math]::Pow($A[0] - $B[0], 2) + [math]::Pow($A[1] - $B[1], 2) + [math]::Pow($A[2] - $B[2], 2)), 2)
}

# Each peer calls its own player "local", so translate to who is really targeted before comparing.
function Get-TargetOwner([string]$Target, [string]$Role) {
    if ($Target -eq 'local') { return $Role }
    if ($Target -like 'avatar:*') { if ($Role -eq 'host') { return 'client' } else { return 'host' } }
    return $Target
}

function Compare-Peers {
    $h = Send-Command $HostCmdPort 'npcs'
    $c = Send-Command $ClientCmdPort 'npcs'
    foreach ($r in @($h, $c)) { if (-not $r.ok) { throw $r.error } }
    $byId = @{}; foreach ($n in $c.npcs) { $byId[$n.id] = $n }
    $seen = @{}
    foreach ($n in $h.npcs) {
        $seen[$n.id] = $true
        $m = $byId[$n.id]
        $diff = @()
        if (-not $m) { if (-not $n.dead) { $diff += 'MISSING-ON-CLIENT' } }
        else {
            foreach ($k in 'variant', 'dead', 'alert', 'attacking', 'attackingDoor') { if ($n.$k -ne $m.$k) { $diff += "$k $($n.$k)/$($m.$k)" } }
            if ((Get-TargetOwner $n.target 'host') -ne (Get-TargetOwner $m.target 'client')) { $diff += 'target' }
            if ([math]::Abs($n.health - $m.health) -gt 0.5) { $diff += "health $($n.health)/$($m.health)" }
        }
        [pscustomobject]@{
            Id = $n.id.Substring(0, [math]::Min(8, $n.id.Length)); Variant = $n.variant; Dead = $n.dead; Alert = $n.alert
            HostTarget = Get-TargetOwner $n.target 'host'; Off_m = if ($m) { Get-Distance $n.pos $m.pos }
            YawOff = if ($m) { [math]::Round([math]::Abs((($n.yaw - $m.yaw + 540) % 360) - 180), 1) }
            Diff = $diff -join '; '
        }
    }
    foreach ($m in $c.npcs) {
        if (-not $seen[$m.id] -and -not $m.dead) {
            [pscustomobject]@{ Id = $m.id.Substring(0, [math]::Min(8, $m.id.Length)); Variant = $m.variant; Dead = $m.dead; Alert = $m.alert
                HostTarget = ''; Off_m = $null; YawOff = $null; Diff = 'ONLY-ON-CLIENT' }
        }
    }
}

# Ask for a spot by description and move that player there. Both peers have the same map, so the host answers for both.
function Move-ToSpot([int]$CmdPort, [string]$Query, [string]$Face) {
    if ($Query -match ' angle=(-?\d+)') {
        # Walls are often closer than the wanted distance, so step in (and a little to the side) until there is floor.
        $angle = [int]$Matches[1]
        foreach ($dist in 7, 5, 3.5, 2.5) { foreach ($turn in 0, 25, -25) {
            $line = "tp $($Query -replace ' angle=.*$', '') dist=$dist angle=$($angle + $turn)"
            if ($Face) { $line += ' face="{0}"' -f $Face }
            $m = Send-Command $CmdPort $line
            if ($m.ok) { return $m.pos }
            if ($m.error -ne 'no floor at the requested spot') { throw "tp: $($m.error)" }
        } }
        throw "No floor around the enemy at angle $angle."
    }
    else {
        $r = Send-Command $HostCmdPort "points count=1 $Query"
        if (-not $r.ok) { throw $r.error }
        if (-not $r.points) { throw "No spot on this map fits: $Query" }
        $line = "tp at=$($r.points[0].pos -join ',')"
    }
    if ($Face) { $line += ' face="{0}"' -f $Face }
    $m = Send-Command $CmdPort $line
    if (-not $m.ok) { throw "tp: $($m.error)" }
    return $m.pos
}

# Wait for the real condition instead of a fixed sleep (a fixed 1.5 s is 45 frames at 30 fps but 6 at 4 fps under load):
# both players on their feet where they were put, and each doll within 0.25 m of the other peer's player, in two samples
# in a row. Returns when true, or warns after the timeout and carries on.
function Wait-Settled([double]$TimeoutSec = 10) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec); $ok = 0; $prev = $null
    while ((Get-Date) -lt $deadline) {
        $hs = Send-Command $HostCmdPort 'state'; $cs = Send-Command $ClientCmdPort 'state'
        $dh = if ($cs.avatars) { Get-Distance $hs.feet $cs.avatars[0].pos } else { 99 }   # the host's player vs its doll on the client
        $dc = if ($hs.avatars) { Get-Distance $cs.feet $hs.avatars[0].pos } else { 99 }
        $cur = "$($hs.feet -join ',')|$($cs.feet -join ',')"
        if ($dh -lt 0.25 -and $dc -lt 0.25 -and $cur -eq $prev) { $ok++ } else { $ok = 0 }
        if ($ok -ge 2) { return }
        $prev = $cur; Start-Sleep -Milliseconds 250
    }
    Write-Warning "Players and dolls had not settled after $TimeoutSec s; carrying on."
}

function Show-Where {
    $h = Send-Command $HostCmdPort 'where'; $c = Send-Command $ClientCmdPort 'where'
    $hs = Send-Command $HostCmdPort 'state'; $cs = Send-Command $ClientCmdPort 'state'
    foreach ($r in @($h, $c, $hs, $cs)) { if (-not $r.ok) { throw $r.error } }
    foreach ($x in @(@('HOST  ', $h, $hs, $cs), @('CLIENT', $c, $cs, $hs))) {
        $doll = if ($x[3].avatars) { Get-Distance $x[2].feet $x[3].avatars[0].pos } else { 'none' }
        $place = if (-not $x[1].onFloor) { 'NO FLOOR HERE' } elseif ($x[1].indoor) { "indoor (ceiling $($x[1].ceiling) m)" } else { 'outdoor' }
        "$($x[0]) $($x[2].feet -join ',')  $place  nearest enemy $($x[1].nearestNpc) m  doll error on the other peer $doll m"
    }
    $between = Send-Command $HostCmdPort "points describe=$($cs.feet -join ',')"
    $sight = if (-not $between.onFloor) { '?' } elseif ($between.clear) { 'clear' } else { "blocked by $($between.blocker)" }
    "Apart  $(Get-Distance $hs.feet $cs.feet) m  walking $($between.pathLength) m  sight between them: $sight"
}

function Stop-Session {
    if (-not $session) { Write-Host 'No session to stop.'; return }
    foreach ($s in $session.procs) {
        # Compare the start time too: Windows reuses process ids.
        $p = Get-Process -Id $s.id -ErrorAction SilentlyContinue
        if ($p -and $p.StartTime.ToFileTimeUtc() -eq $s.start) { Stop-Process -Id $s.id -Force; $p.WaitForExit(10000) | Out-Null; Write-Host "Stopped pid $($s.id)." }
    }
    Remove-Item $stateFile -Force
}

switch ($Action) {
    'up' {
        $exes = @($HostDir, $ClientDir) | ForEach-Object { (Join-Path $_ 'Iron Blight.exe') }
        $busy = @(Get-Process 'Iron Blight' -ErrorAction SilentlyContinue | Where-Object { $_.Path -in $exes })
        if ($busy) { throw "Already running from these folders (pid $($busy.Id -join ', ')). Use 'down' if they are test instances, or pass -HostDir/-ClientDir for other copies." }

        $limits = @{}
        if ($FpsCap -gt 0) {
            if (-not $HostEnv.ContainsKey('IBMP_FPS_CAP'))   { $HostEnv['IBMP_FPS_CAP']   = "$FpsCap" }
            if (-not $ClientEnv.ContainsKey('IBMP_FPS_CAP')) { $ClientEnv['IBMP_FPS_CAP'] = "$FpsCap" }
            . (Join-Path $PSScriptRoot 'bench-throttle.ps1')
            if ($Cores -gt 0) {
                $m = @(Get-BenchAffinity -LogicalPerInstance $Cores -Instances 2 -Prefer $Prefer)
                $limits = @{ HostAffinity = [UInt64]$m[0]; ClientAffinity = [UInt64]$m[1] }
                Write-Host ("Throttle: {0} fps, priority {1}, host cores 0x{2:X}, client cores 0x{3:X}" -f $FpsCap, $Priority, $m[0], $m[1])
            }
            $limits['Priority'] = $Priority
        }
        & (Join-Path $PSScriptRoot 'launch-coop.ps1') -Hidden -Autoload $true -Desktop $Desktop -Port $Port -HostDir $HostDir -ClientDir $ClientDir @limits `
            -HostEnv ($HostEnv + @{ IBMP_AITEST_PORT = $HostCmdPort }) -ClientEnv ($ClientEnv + @{ IBMP_AITEST_PORT = $ClientCmdPort })

        $procs = @(Get-Process 'Iron Blight' | Where-Object { $_.Path -in $exes } | ForEach-Object { @{ id = $_.Id; start = $_.StartTime.ToFileTimeUtc() } })
        @{ procs = $procs; hostCmdPort = $HostCmdPort; clientCmdPort = $ClientCmdPort; hostDir = $HostDir; clientDir = $ClientDir; desktop = $Desktop } |
            ConvertTo-Json -Depth 4 | Set-Content $stateFile

        $deadline = (Get-Date).AddSeconds($TimeoutSec); $last = ''
        while ((Get-Date) -lt $deadline) {
            foreach ($p in $procs) { if (-not (Get-Process -Id $p.id -ErrorAction SilentlyContinue)) { throw "pid $($p.id) exited while starting. See Latest.log." } }
            $ready = 0
            foreach ($cp in $HostCmdPort, $ClientCmdPort) {
                try { $r = Send-Command $cp 'ping'; $last = $r | ConvertTo-Json -Compress } catch { $last = $_.Exception.Message; continue }
                if ($r.inGame -and $r.hasPeer -and $r.sameScene -and $r.detours) { $ready++ }
            }
            if ($ready -eq 2) { Write-Host "READY: $last"; return }
            Start-Sleep -Seconds 1
        }
        throw "Not ready after $TimeoutSec s. Last status: $last"
    }
    'throttle' {
        # Live change of the frame cap (and priority) of the running pair: aitest.ps1 throttle fps=60 [priority=Normal|BelowNormal]; fps=0 = off.
        $fps = Get-Arg 'fps' ''
        if ($fps -ne '') { foreach ($cp in $HostCmdPort, $ClientCmdPort) { $r = Send-Command $cp "fpscap n=$fps"; ($r | ConvertTo-Json -Compress) } }
        $pr = Get-Arg 'priority' ''
        if ($pr) {
            foreach ($s in $session.procs) {
                $p = Get-Process -Id $s.id -ErrorAction SilentlyContinue
                if ($p -and $p.StartTime.ToFileTimeUtc() -eq $s.start) { $p.PriorityClass = $pr; "pid $($s.id) priority $($p.PriorityClass)" }
            }
        }
        if ($fps -eq '' -and -not $pr) { foreach ($cp in $HostCmdPort, $ClientCmdPort) { (Send-Command $cp 'fpscap') | ConvertTo-Json -Compress } }
    }
    'down'    { Stop-Session }
    'host'    { Send-Raw $HostCmdPort (Join-Command $Rest) }
    'client'  { Send-Raw $ClientCmdPort (Join-Command $Rest) }
    'both'    { $l = Join-Command $Rest; "HOST   $(Send-Raw $HostCmdPort $l)"; "CLIENT $(Send-Raw $ClientCmdPort $l)" }
    'spawn' {
        $prefab = Get-Arg 'prefab' ''
        $spawnArgs = @($Rest | Where-Object { $_ -notlike 'prefab=*' })
        if ($prefab) {
            $sp = Get-Arg 'spawner' ''
            if (-not $sp) {
                $free = Send-Command $HostCmdPort 'spawners free=1'
                if (-not $free.ok) { throw $free.error }
                if (-not $free.spawners) { throw 'No free spawner in this scene.' }
                $sp = $free.spawners[0].id
                $spawnArgs += "spawner=$sp"
            }
            foreach ($cp in $HostCmdPort, $ClientCmdPort) {
                $r = Send-Command $cp (Join-Command @('setprefab', "spawner=$sp", "prefab=$prefab"))
                if (-not $r.ok) { throw "setprefab on port ${cp}: $($r.error)" }
            }
        }
        Send-Raw $HostCmdPort (Join-Command (@('spawn') + $spawnArgs))
    }
    'layout' {
        $name = if ($Rest -and $Rest[0] -notlike '*=*') { $Rest[0] } else { 'together' }
        $seed = [int](Get-Arg 'seed' 1); $npc = Get-Arg 'npc' ''
        $needsNpc = $name -in 'cover', 'hidden', 'flank', 'frontback'
        if ($needsNpc -and -not $npc) { $npc = 'nearest' }
        if ($npc) {
            # Pin the id: "nearest" would mean another enemy once the first player has moved.
            $n = Send-Command $HostCmdPort ('npc id="{0}"' -f $npc)
            if (-not $n.ok) { throw $n.error }
            $npc = $n.id
        }
        $ref = if ($npc) { 'npc="{0}"' -f $npc } else { "ref=$((Send-Command $HostCmdPort 'state').feet -join ',')" }
        $q = switch ($name) {
            'together'  { @("$ref max=15 sort=near", 'min=1.2 max=3 los=clear') }
            'split'     { @("$ref max=30 reach=1", 'min=25 max=60 reach=1') }
            'far'       { @("$ref max=30 reach=1", 'sort=far reach=1') }
            'indoors'   { @("$ref where=indoor sort=near reach=1", 'where=indoor min=2 max=12') }
            'outdoors'  { @("$ref where=outdoor sort=near reach=1", 'where=outdoor min=2 max=12') }
            'inout'     { @("$ref where=indoor sort=near reach=1", 'where=outdoor sort=near min=3') }
            'cover'     { @("$ref min=5 max=14 samefloor=1 los=clear", "$ref min=4 max=14 samefloor=1 los=blocked") }
            'hidden'    { @("$ref min=4 max=14 samefloor=1 los=blocked", "$ref min=4 max=14 samefloor=1 los=blocked npcclear=3") }
            'flank'     { @("$ref angle=90", "$ref angle=-90") }
            'frontback' { @("$ref angle=0", "$ref angle=180") }
            'custom'    { @((Get-Arg 'host' ''), (Get-Arg 'client' '')) }
            default     { throw "Unknown layout '$name'." }
        }
        # Enemies stand still while the players are placed; hold=1 leaves them frozen until `host ai on=1`.
        if ($npc) { $null = Send-Command $HostCmdPort 'ai on=0' }
        try {
        if ($q[0]) { $null = Move-ToSpot $HostCmdPort "$($q[0]) seed=$seed" $npc }
        $hostPos = (Send-Command $HostCmdPort 'state').feet
        # The client's spot is relative to where the host just landed, unless the query names an enemy or a position.
        $cq = $q[1]
        if ($cq -and $cq -notmatch '(^| )(ref|npc)=') { $cq = "ref=$($hostPos -join ',') $cq" }
        if ($cq) { $null = Move-ToSpot $ClientCmdPort "$cq seed=$($seed + 1)" $npc }
        Wait-Settled   # both players landed and the dolls caught up, so the report shows the real result
        Show-Where
        }
        finally { if ($npc -and (Get-Arg 'hold' 0) -ne '1') { $null = Send-Command $HostCmdPort 'ai on=1' } }
    }
    'where' { Show-Where }
    'settle' { Wait-Settled ([double](Get-Arg 'timeout' 10)); 'settled' }
    'save' {
        $name = Get-Arg 'name' ''; if (-not $name) { throw 'save needs name=<name>' }
        $all = if (Test-Path $spotFile) { Get-Content -Raw $spotFile | ConvertFrom-Json -AsHashtable } else { @{} }
        $h = Send-Command $HostCmdPort 'state'; $c = Send-Command $ClientCmdPort 'state'
        $all[$name] = @{ scene = $h.localScene; host = @{ pos = $h.pos; yaw = $h.yaw }; client = @{ pos = $c.pos; yaw = $c.yaw } }
        $all | ConvertTo-Json -Depth 5 | Set-Content $spotFile
        "Saved '$name' in scene $($h.localScene)."
    }
    'load' {
        $all = if (Test-Path $spotFile) { Get-Content -Raw $spotFile | ConvertFrom-Json -AsHashtable } else { @{} }
        $name = Get-Arg 'name' ''
        if (-not $name) { $all.GetEnumerator() | ForEach-Object { "$($_.Key)  [$($_.Value.scene)]" }; return }
        if (-not $all[$name]) { throw "No saved spot '$name'." }
        $s = $all[$name]; $scene = (Send-Command $HostCmdPort 'ping').scene
        if ($s.scene -ne $scene) { throw "'$name' is in scene $($s.scene); the host is in $scene." }
        foreach ($x in @(@($HostCmdPort, $s.host), @($ClientCmdPort, $s.client))) {
            $m = Send-Command $x[0] "tp snap=0 at=$($x[1].pos -join ',') yaw=$($x[1].yaw)"
            if (-not $m.ok) { throw "tp: $($m.error)" }
        }
        Wait-Settled
        Show-Where
    }
    'compare' { Compare-Peers | Format-Table -AutoSize | Out-String -Width 220 }
    'watch' {
        $until = (Get-Date).AddSeconds([double](Get-Arg 'seconds' 10)); $every = [double](Get-Arg 'every' 0.5)
        while ((Get-Date) -lt $until) {
            $stamp = Get-Date -Format 'HH:mm:ss.f'
            Compare-Peers | Where-Object { -not $_.Dead -or $_.Diff } | ForEach-Object {
                "$stamp $($_.Id) $($_.Variant) alert=$($_.Alert) target=$($_.HostTarget) off=$($_.Off_m)m yaw=$($_.YawOff) $($_.Diff)"
            }
            Start-Sleep -Seconds $every
        }
    }
    'shot' {
        $out = Join-Path $work 'shots'; $null = New-Item -ItemType Directory -Force $out
        & (Join-Path $PSScriptRoot 'capture-windows.ps1') -Tag (Get-Arg 'tag' 'shot') -Out $out -Desktop $Desktop -ClientDir $ClientDir
    }
    'log' {
        foreach ($d in $HostDir, $ClientDir) {
            $f = Join-Path $d 'MelonLoader\Latest.log'
            $bad = @(Select-String -Path $f -Pattern '0x80131506|Exception|\[ERROR\]|method is null|Die\(\) threw')
            "$f : $($bad.Count) problem line(s)"
            $bad | Select-Object -First 20 | ForEach-Object { "  $($_.LineNumber): $($_.Line)" }
        }
    }
}
