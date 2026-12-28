# ga-slots.test.ps1 - swap, rollback and start only touch the build and the server they are sure of.
#
# Run:
#   pwsh Scripts/ga-slots.test.ps1
#
# Verifies, on a temporary copy of the scripts, with stand-in builds and processes. The only real process
# it stops is a sleeping shell it starts itself, and it calls no server:
#   1. A slot whose recorded build is missing, changed, ambiguous or outside the slot is refused.
#   2. Only GaApi started from this checkout's slots by this user counts as its server.
#   3. A process is stopped only when it is still the one that was identified, with no doubt about it.
#   4. The server just started is healthy only when it says OK with its own build and launch IDs, and is
#      still the process that was started, alone on its port.
#   5. Whole swaps, rollbacks, builds and starts, on simulated processes: a refused one changes nothing.

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$tmp = Join-Path ([IO.Path]::GetTempPath()) ("ga-slots-test-{0}" -f ([Guid]::NewGuid().ToString('N').Substring(0, 8)))
New-Item -ItemType Directory $tmp | Out-Null
$tmp = (Get-Item $tmp).FullName
Copy-Item $PSScriptRoot (Join-Path $tmp 'Scripts') -Recurse
. (Join-Path $tmp 'Scripts/lib/SlotState.ps1')
$shell = (Get-Process -Id $PID).Path
$sleeper = $null

$failures = @()
function Assert($cond, $msg) {
    if (-not $cond) {
        $script:failures += $msg
        Write-Host "  FAIL: $msg" -ForegroundColor Red
    } else {
        Write-Host "  ok:   $msg" -ForegroundColor Green
    }
}

function Assert-Refused([scriptblock]$action, $pattern, $msg) {
    $said = 'nothing'
    try { & $action | Out-Null } catch { $said = $_.Exception.Message }
    Assert ($said -match $pattern) "$msg (said: $said)"
}

function New-Build($slot, $framework, $content = 'code') {
    $dir = Join-Path (Get-SlotBinPath -Slot $slot) $framework
    New-Item -ItemType Directory $dir -Force | Out-Null
    foreach ($f in 'GaApi.dll', 'GaApi.runtimeconfig.json', 'GaApi.deps.json') { Set-Content (Join-Path $dir $f) "$content $slot $framework" }
}

function Reset-Slots {
    Remove-Item (Get-GaApiBinPath) -Recurse -Force -ErrorAction SilentlyContinue
    Set-SlotState -State (New-SlotState)
}

function New-Identity($exe, $arguments, $owner = (Get-CurrentOwner), $id = 4242) {
    [pscustomobject]@{ Id = $id; StartedAt = [datetime]::UtcNow; Exe = $exe; Arguments = @($exe) + $arguments; Owner = $owner; Process = $null }
}

try {
    Write-Host "Build of a slot"
    Reset-Slots
    Assert-Refused { Get-SlotBuild -Slot green } 'holds no build' 'an empty slot is refused'
    New-Build green net10.0
    Assert ((Get-SlotBuild -Slot green).Framework -eq 'net10.0') 'without a record, the only build is used'
    New-Build green net11.0
    Assert-Refused { Get-SlotBuild -Slot green } 'several builds' 'without a record, two builds are refused'
    Assert ((Get-SlotBuild -Slot green -RunningFramework net10.0).Framework -eq 'net10.0') 'the running server says which of two builds is meant'
    Set-SlotBuildRecord -Slot green -Framework net10.0 -Commit abc -ReportsIds
    $build = Get-SlotBuild -Slot green
    Assert ($build.Framework -eq 'net10.0' -and $build.ReportsIds) 'the recorded build is used, not the newest'

    Set-Content (Join-Path (Get-SlotFrameworkPath -Slot green -Framework net10.0) 'Other.dll') 'more'
    Assert-Refused { Get-SlotBuild -Slot green } 'files changed' 'a build with one file more than recorded is refused'
    Remove-Item (Join-Path (Get-SlotFrameworkPath -Slot green -Framework net10.0) 'Other.dll')
    Set-Content (Join-Path (Get-SlotFrameworkPath -Slot green -Framework net10.0) 'appsettings.json') '{}'
    Assert-Refused { Get-SlotBuild -Slot green } 'files changed' 'and so is one with other settings'
    Remove-Item (Join-Path (Get-SlotFrameworkPath -Slot green -Framework net10.0) 'appsettings.json')
    $saved = Get-Content (Get-SlotManifestPath -Slot green) -Raw
    foreach ($field in 'reportsIds', 'commit', 'files') {
        $manifest = $saved | ConvertFrom-Json
        if ($field -eq 'reportsIds') { $manifest.reportsIds = $false }
        if ($field -eq 'commit') { $manifest.commit = 'def' }
        if ($field -eq 'files') { $manifest.files.'GaApi.dll' = '00' }
        $manifest | ConvertTo-Json -Depth 4 | Set-Content (Get-SlotManifestPath -Slot green)
        Assert-Refused { Get-SlotBuild -Slot green } 'manifest is not the one' "a manifest whose $field changed is refused, with the same build ID"
    }
    Set-Content (Get-SlotManifestPath -Slot green) $saved
    Assert ((Get-SlotBuild -Slot green).ReportsIds) 'the untouched manifest is accepted again'
    Remove-Item (Join-Path (Get-SlotBinPath -Slot green) 'net10.0') -Recurse
    Assert-Refused { Get-SlotBuild -Slot green } 'is missing' 'the recorded build is missing: another one does not replace it'
    Remove-Item (Get-SlotManifestPath -Slot green)
    Assert-Refused { Get-SlotBuild -Slot green } 'not there' 'the manifest is missing: the build left in the slot is refused'

    foreach ($outside in '..\blue\net10.0', '../blue/net10.0', 'net10.0\..\..\blue\net10.0', "net10.0`n", '') {
        Reset-Slots
        New-Build blue net10.0
        New-Build green net10.0
        Set-SlotBuildRecord -Slot green -Framework net10.0 -Commit abc
        $manifest = Get-Content (Get-SlotManifestPath -Slot green) -Raw | ConvertFrom-Json
        $manifest.framework = $outside
        $manifest | ConvertTo-Json -Depth 4 | Set-Content (Get-SlotManifestPath -Slot green)
        Assert-Refused { Get-SlotBuild -Slot green } 'not a target framework name' "a manifest that names '$($outside.Trim())' is refused"
    }

    Reset-Slots
    New-Build blue net10.0
    New-Item -ItemType Directory (Get-SlotBinPath -Slot green) | Out-Null
    $link = Join-Path (Get-SlotBinPath -Slot green) 'net10.0'
    try {
        if ([Environment]::OSVersion.Platform -eq 'Win32NT') { New-Junction -Link $link -Target (Join-Path (Get-SlotBinPath -Slot blue) 'net10.0') | Out-Null }
        else { New-Item -ItemType SymbolicLink -Path $link -Value (Join-Path (Get-SlotBinPath -Slot blue) 'net10.0') | Out-Null }
    } catch { }
    if ((Test-Junction $link) -or $env:CI) {
        Assert-Refused { Get-SlotBuild -Slot green } 'is a link' 'a framework folder that is a link to the other slot is refused'
        [IO.Directory]::Delete($link)
        New-Build green net11.0
        $link = Join-Path (Get-SlotBinPath -Slot green) 'net11.0/runtimes'
        if ([Environment]::OSVersion.Platform -eq 'Win32NT') { New-Junction -Link $link -Target (Get-SlotBinPath -Slot blue) | Out-Null }
        else { New-Item -ItemType SymbolicLink -Path $link -Value (Get-SlotBinPath -Slot blue) | Out-Null }
        Assert-Refused { Get-SlotBuild -Slot green } 'is a link' 'and so is a link inside a build'
        [IO.Directory]::Delete($link)
    } else {
        Write-Host "  SKIP: this machine does not let the test create a junction" -ForegroundColor Yellow
    }

    Write-Host "Which process is the server"
    $windows = [Environment]::OSVersion.Platform -eq 'Win32NT'
    $dotnet = if ($windows) { 'C:\Program Files\dotnet\dotnet.exe' } else { '/usr/bin/dotnet' }
    $bin = [IO.Path]::GetFullPath((Get-GaApiBinPath))
    function In-Bin($path) { [IO.Path]::GetFullPath((Join-Path $bin $path)) }
    $greenDll = In-Bin 'green/net10.0/GaApi.dll'

    $found = Get-IdentitySlot (New-Identity $dotnet @($greenDll, '--urls', 'http://localhost:5232'))
    Assert ($found.Slot -eq 'green' -and $found.Framework -eq 'net10.0') "dotnet with the green slot's GaApi.dll"
    Assert ((Get-IdentitySlot (New-Identity (In-Bin 'blue/net11.0/GaApi.exe') @())).Slot -eq 'blue') "the blue slot's GaApi.exe"
    Assert ((Get-IdentitySlot (New-Identity $dotnet @(In-Bin 'active/net11.0/GaApi.dll'))).Slot -eq 'active') 'GaApi.dll through the active junction: ours, but its slot is not known'
    Assert (-not (Get-IdentitySlot (New-Identity (In-Bin '../../../../../other/GaApi.exe') @()))) "another checkout's GaApi.exe is not it"
    Assert (-not (Get-IdentitySlot (New-Identity $dotnet @(In-Bin '../bin-other/green/net10.0/GaApi.dll')))) 'a folder that starts with the same name is not it'
    Assert (-not (Get-IdentitySlot (New-Identity $dotnet @('Tool.dll', $greenDll)))) 'a tool given the path as an argument is not it'
    Assert (-not (Get-IdentitySlot (New-Identity $dotnet @((In-Bin 'green/net10.0/Tool.dll'), $greenDll)))) 'another program of the slot is not it'
    Assert (-not (Get-IdentitySlot (New-Identity $dotnet @($greenDll) 'someone else'))) "another user's server is not it"
    Assert (-not (Get-IdentitySlot (New-Identity $dotnet @('GaApi.dll')))) 'a relative path is not it'
    $split = Split-CommandLine '"C:\Program Files\dotnet\dotnet.exe" "C:\my repos\GaApi.dll" --urls http://localhost:5232'
    Assert ($split.Count -eq 4 -and $split[1] -eq 'C:\my repos\GaApi.dll') 'a Windows command line with quoted paths is split'

    $live = New-Identity $dotnet @($greenDll)
    function New-Record($changes = @{}) {
        $r = @{ pid = $live.Id; startedAtMs = ([DateTimeOffset]$live.StartedAt).ToUnixTimeMilliseconds(); exe = $live.Exe; dll = $greenDll; owner = $live.Owner; slot = 'green'; port = 5232; buildId = 'B' }
        foreach ($k in $changes.Keys) { $r[$k] = $changes[$k] }
        [pscustomobject]$r
    }
    Assert (Test-ServerIdentity -Record (New-Record) -Identity $live) 'a record that matches in full is the server'
    $foreign = New-Identity $dotnet @([IO.Path]::GetFullPath((Join-Path $bin '../../other/bin/green/net10.0/GaApi.dll')))
    Assert (-not (Test-ServerIdentity -Record (New-Record @{ dll = $foreign.Arguments[1] }) -Identity $foreign)) "a record that names another checkout's server does not make it ours"
    $stranger = New-Identity $dotnet @($greenDll) 'someone else'
    Assert (-not (Test-ServerIdentity -Record (New-Record @{ owner = 'someone else' }) -Identity $stranger)) "nor one that names another user's server"
    foreach ($change in @{ pid = 1 }, @{ startedAtMs = ([DateTimeOffset]$live.StartedAt).ToUnixTimeMilliseconds() - 5000 },
        @{ exe = 'other' }, @{ slot = 'blue' }, @{ dll = (In-Bin 'blue/net10.0/GaApi.dll') }, @{ owner = 'someone else' }) {
        Assert (-not (Test-ServerIdentity -Record (New-Record $change) -Identity $live)) "a record with another $(@($change.Keys)[0]) is not"
    }

    function New-Reading($changes = @{}) {
        $r = [ordered]@{ Id = $live.Id; StartedAt = $live.StartedAt; Exe = $live.Exe; Arguments = $live.Arguments; Owner = $live.Owner }
        foreach ($k in $changes.Keys) { $r[$k] = $changes[$k] }
        [pscustomobject]$r
    }
    Assert (Test-SameProcess (New-Reading) $live) 'two readings that agree are of the same process'
    Assert (-not (Test-SameProcess (New-Reading @{ StartedAt = $null }) (New-Reading @{ StartedAt = $null }))) 'two readings without a start time prove nothing'
    foreach ($change in @{ Id = 1 }, @{ StartedAt = $live.StartedAt.AddMilliseconds(1) }, @{ Exe = "$dotnet.other/dotnet" },
        @{ Arguments = @($dotnet, (In-Bin 'blue/net10.0/GaApi.dll')) }, @{ Owner = 'someone else' }) {
        Assert (-not (Test-SameProcess (New-Reading $change) $live)) "not with another $(@($change.Keys)[0])"
    }

    # The scan of the machine's processes, on stand-ins
    $realGetIdentity = ${function:Get-ProcessIdentity}
    $running = @()
    $unreadable = @()
    function Get-Process {
        param($Name, $Id)
        $script:running | Where-Object { -not $Id -or $_.Id -eq $Id } |
            ForEach-Object { [pscustomobject]@{ Id = $_.Id; ProcessName = [IO.Path]::GetFileNameWithoutExtension($_.Exe) } }
    }
    function Get-ProcessIdentity { param([int]$Id) $script:running | Where-Object { $_.Id -eq $Id -and $script:unreadable -notcontains $Id } }
    $tool = New-Identity $dotnet @('Tool.dll', $greenDll) -id 1
    $running = @($tool, $live)
    Assert ((Get-GaApiServer).Id -eq $live.Id) 'the server is found among other processes'
    New-Record | ConvertTo-Json | Set-Content $Script:SlotServerPath
    Assert ((Get-GaApiServer).Id -eq $live.Id) 'and with its record'
    $running += New-Identity (In-Bin 'blue/net11.0/GaApi.exe') @() -id 3
    Assert-Refused { Get-GaApiServer } 'Several GaApi servers' 'two servers of this checkout: a record of one does not settle it'
    Remove-Item $Script:SlotServerPath -Force
    Assert-Refused { Get-GaApiServer } 'Several GaApi servers' 'nor is one picked without a record'
    $running = @($tool, $live)
    New-Record @{ owner = 'someone else' } | ConvertTo-Json | Set-Content $Script:SlotServerPath
    Assert-Refused { Get-GaApiServer } 'is not the server' 'a record of the same PID that says something else is a doubt'
    New-Record | ConvertTo-Json | Set-Content $Script:SlotServerPath
    $unreadable = @($live.Id)
    Assert-Refused { Get-GaApiServer } 'cannot be read' 'the recorded process runs but cannot be read: refused, not taken for stopped'
    $running = @($tool)
    Assert ($null -eq (Get-GaApiServer)) 'the recorded process is gone: no server'
    Remove-Item $Script:SlotServerPath -Force
    $running = @(New-Identity (In-Bin 'blue/net11.0/GaApi.exe') @() -id 3)
    $unreadable = @(3)
    Assert-Refused { Get-GaApiServer } 'cannot be read' 'a GaApi.exe that cannot be read is refused'
    Remove-Item function:Get-Process
    Set-Item function:Get-ProcessIdentity $realGetIdentity

    Write-Host "Stopping"
    $listener = New-Object System.Net.Sockets.TcpListener ([System.Net.IPAddress]::Loopback), 0
    $listener.Start()
    $Script:GaApiPort = $listener.LocalEndpoint.Port
    Assert-Refused { Assert-GaApiServer } 'did not start' 'an unknown program on the port is refused'
    $listener.Stop()

    $sleeper = Start-Process $shell -ArgumentList '-NoProfile', '-Command', '"Start-Sleep 120"' -PassThru
    $identity = Get-ProcessIdentity -Id $sleeper.Id
    Assert ($identity -and $identity.Owner -eq (Get-CurrentOwner)) 'a real process is identified, with its owner'
    $realAssertServer = ${function:Assert-GaApiServer}
    $now = $null
    function Assert-GaApiServer { $script:now }
    function Copy-Identity($changes) {
        $copy = [ordered]@{}
        $identity.PSObject.Properties | ForEach-Object { $copy[$_.Name] = $_.Value }
        foreach ($k in $changes.Keys) { $copy[$k] = $changes[$k] }
        [pscustomobject]$copy
    }
    foreach ($change in @{ StartedAt = $identity.StartedAt.AddSeconds(-5) }, @{ Exe = $dotnet }, @{ Owner = 'someone else' }, @{ Id = 1 },
        @{ Exe = $dotnet; Arguments = @($dotnet, $greenDll) }) {
        $now = Copy-Identity $change
        Assert-Refused { Stop-GaApiServer -Server $identity } 'no longer' "the last check finds another $(($change.Keys | Sort-Object) -join ', '): refused"
    }
    $now = $null
    Assert-Refused { Stop-GaApiServer -Server $identity } 'no longer be identified' 'a process that can no longer be read is not taken for stopped'
    function Assert-GaApiServer { throw 'a doubt' }
    Assert-Refused { Stop-GaApiServer -Server $identity } 'a doubt' 'a doubt at the last check stops nothing'
    Assert (-not $sleeper.HasExited) 'and the process still runs'
    function Assert-GaApiServer { $script:now }
    $now = Copy-Identity @{}
    Stop-GaApiServer -Server $identity
    Assert ($sleeper.WaitForExit(5000)) 'the identified process is stopped'
    Set-Item function:Assert-GaApiServer $realAssertServer

    # From here on, a copy of the scripts whose processes, ports, junction and server answers are simulated
    Add-Content (Join-Path $tmp 'Scripts/lib/SlotState.ps1') @'

function Get-Live { @($global:World.Processes | Where-Object { -not $_.HasExited }) }
function Get-Process { param($Name, $Id, $ErrorAction) Get-Live | Where-Object { -not $Id -or $_.Id -eq $Id } }
function Get-ProcessIdentity {
    param([int]$Id)
    Get-Live | Where-Object { $_.Id -eq $Id } | ForEach-Object {
        [pscustomobject]@{ Id = $_.Id; StartedAt = $_.StartedAt; Exe = $_.Exe; Arguments = $_.Arguments; Owner = $_.Owner; Process = $_ }
    }
}
function Test-PortInUse { param([int]$Port = $Script:GaApiPort) @(Get-Live | Where-Object { $_.Port -eq $Port }).Count -gt 0 }
function Test-PortOwner { param([int]$Port, [int]$ProcessId) $on = @(Get-Live | Where-Object { $_.Port -eq $Port }); $on.Count -eq 1 -and $on[0].Id -eq $ProcessId }
function Test-Junction { param([string]$Path) $global:World.Junctions.ContainsKey((Split-Path $Path -Leaf)) }
function Remove-Junction { param([string]$Path) $global:World.Junctions.Remove((Split-Path $Path -Leaf)); $true }
function Move-Junction {
    param([string]$Path, [string]$Destination)
    $target = $global:World.Junctions[(Split-Path $Path -Leaf)]
    if ($global:World.MoveFails -eq $target) { return $false }
    $global:World.Junctions.Remove((Split-Path $Path -Leaf)); $global:World.Junctions[(Split-Path $Destination -Leaf)] = $target; $true
}
function New-Junction {
    param([string]$Link, [string]$Target)
    if ($global:World.JunctionFails -and (Split-Path $Target -Leaf) -eq $global:World.JunctionFails) { return $false }
    $global:World.Junctions[(Split-Path $Link -Leaf)] = Split-Path $Target -Leaf; $true
}
function Start-Sleep { }
function Start-Process {
    param($FilePath, $ArgumentList, $WindowStyle, [switch]$PassThru)
    if ($global:World.StartFails) { $global:World.StartFails = $false; throw 'start refused' }
    Add-Server -Dll $ArgumentList[0].Trim('"') -Port ([int]($ArgumentList[2] -replace '.*:')) -More @($ArgumentList | Select-Object -Skip 1)
}
function Invoke-RestMethod {
    param($Uri, $TimeoutSec, $ErrorAction)
    $server = @(Get-Live | Where-Object { $_.Port -eq ([uri]$Uri).Port })
    if (-not $server) { throw 'no answer' }
    $answer = [pscustomobject]@{ status = $global:World.Status; buildId = $null; launchId = $null }
    if ($global:World.OldServers -notcontains $server[0].Slot) {
        foreach ($a in $server[0].Arguments) { if ($a -match '^--Slot:(BuildId|LaunchId)=(.*)$') { $answer.($Matches[1]) = $Matches[2] } }
    }
    if ($server[0].Slot -eq 'green') { foreach ($k in $global:World.Says.Keys) { $answer.$k = $global:World.Says[$k] } }
    if ($global:World.OnAnswer) { & $global:World.OnAnswer $server[0] }
    $answer
}
# Stands for MSBuild: writes to the slot only when the redirect is asked for
function dotnet {
    if ("$args" -match 'UseBlueGreenSlots=true') { New-Build (Get-SlotTarget) net11.0 'new code' }
    $global:LASTEXITCODE = 0
}
'@
    function Add-Server($Dll, $Port, $More = @(), $Exe = $dotnet) {
        $slot = Split-Path (Split-Path (Split-Path $Dll -Parent) -Parent) -Leaf
        $global:World.LastId++
        $process = [pscustomobject]@{
            Id = $global:World.LastId; ProcessName = [IO.Path]::GetFileNameWithoutExtension($Exe); StartedAt = [datetime]::UtcNow; Exe = $Exe
            Arguments = @($Exe, $Dll) + $More; Owner = (Get-CurrentOwner); Port = $Port; Slot = $slot; HasExited = ($global:World.Broken -contains $slot)
        }
        $process | Add-Member ScriptMethod Kill { $global:World.Killed += $this.Id; $this.HasExited = $true }
        $process | Add-Member ScriptMethod WaitForExit { $this.HasExited }
        $global:World.Processes += $process
        $process
    }
    function New-World([scriptblock]$fill, $runs = 'net10.0') {
        . (Join-Path $tmp 'Scripts/lib/SlotState.ps1')
        $global:World = @{ Processes = @(); LastId = 100; Killed = @(); Broken = @(); OldServers = @('blue'); Junctions = @{ active = 'blue' }
            JunctionFails = $null; MoveFails = $null; StartFails = $false; Status = 'OK'; Says = @{}; OnAnswer = $null; Intruder = $null }
        Reset-Slots
        Remove-Item $Script:SlotServerPath -Force -ErrorAction SilentlyContinue
        Set-SlotTarget -Slot green
        . $fill
        if ($runs) {
            $global:World.First = Add-Server (In-Bin "blue/$runs/GaApi.dll") 5232
            Set-ServerRecord $global:World.First @{}
        }
    }
    # The record ga-start writes, with changes
    function Set-ServerRecord($process, $changes) {
        $slot = $process.Slot
        $record = @{ pid = $process.Id; startedAtMs = ([DateTimeOffset]$process.StartedAt).ToUnixTimeMilliseconds(); exe = $process.Exe; dll = $process.Arguments[1]
            owner = $process.Owner; slot = $slot; port = $process.Port; launchId = 'L'
            buildId = (Get-SlotBuild -Slot $slot -RunningFramework (Split-Path (Split-Path $process.Arguments[1] -Parent) -Leaf)).BuildId }
        foreach ($k in $changes.Keys) { $record[$k] = $changes[$k] }
        [pscustomobject]$record | ConvertTo-Json | Set-Content $Script:SlotServerPath
    }
    function Invoke-Script($name, $parameters = @{}) {
        $global:LASTEXITCODE = 0
        try { $output = & (Join-Path $tmp "Scripts/$name.ps1") @parameters *>&1 | Out-String -Width 4096 } catch { $output = "script stopped: $($_.Exception.Message)" }
        [pscustomobject]@{ Exit = $LASTEXITCODE; Output = $output }
    }
    function Assert-World($result, $slot, $framework, $exit, $msg, [switch]$Untouched) {
        $serving = @($global:World.Processes | Where-Object { -not $_.HasExited -and $_.Port -eq 5232 })
        $where = ($serving | ForEach-Object { $_.Arguments[1].Substring($bin.Length + 1).Replace('\', '/') }) -join ' and '
        $good = $where -eq "$slot/$framework/GaApi.dll" -and (Get-ActiveSlot) -eq $slot -and $global:World.Junctions.active -eq $slot -and $result.Exit -eq $exit
        if ($Untouched) { $good = $good -and $global:World.Killed.Count -eq 0 }
        Assert $good $msg
        if (-not $good) { Write-Host "    serves $where, active $(Get-ActiveSlot), junction $($global:World.Junctions.active), exit $($result.Exit), stopped $($global:World.Killed -join ',')`n$($result.Output)" }
    }
    $short = @{ HealthTimeout = 1 }

    Write-Host "What a health answer must hold"
    $launch = [pscustomobject]@{ LaunchId = 'L'; Build = [pscustomobject]@{ BuildId = 'B'; ReportsIds = $true } }
    $old = [pscustomobject]@{ LaunchId = 'L'; Build = [pscustomobject]@{ BuildId = 'B'; ReportsIds = $false } }
    Assert (Test-HealthAnswer $launch ('{"status":"OK","buildId":"B","launchId":"L"}' | ConvertFrom-Json)) 'OK with both IDs'
    Assert (Test-HealthAnswer $old ('{"status":"OK"}' | ConvertFrom-Json)) 'OK alone, for a build older than the IDs'
    foreach ($json in '{"status":"OK"}', '{"status":"OK","buildId":"B"}', '{"status":"OK","buildId":"B","launchId":"l"}', '{"status":"OK","buildId":[],"launchId":[]}',
        '{"status":["NOT_OK","OK"],"buildId":"B","launchId":"L"}', '{"status":"NOT_OK","buildId":"B","launchId":"L"}', '{"buildId":"B","launchId":"L"}', '"OK"') {
        Assert (-not (Test-HealthAnswer $launch ($json | ConvertFrom-Json))) "not $json"
    }
    Assert (-not (Test-HealthAnswer $launch $null)) 'not an empty answer'
    Assert (-not (Test-HealthAnswer $old ('{"status":"OK","buildId":"X","launchId":"Y"}' | ConvertFrom-Json))) 'not the IDs of another launch, even for an old build'
    foreach ($bad in $null, 'true') {
        $odd = [pscustomobject]@{ LaunchId = 'L'; Build = [pscustomobject]@{ BuildId = 'B'; ReportsIds = $bad } }
        Assert (-not (Test-HealthAnswer $odd ('{"status":"OK"}' | ConvertFrom-Json))) "not when reportsIds is '$bad'"
    }
    $odd = [pscustomobject]@{ LaunchId = $null; Build = [pscustomobject]@{ BuildId = $null; ReportsIds = $true } }
    Assert (-not (Test-HealthAnswer $odd ('{"status":"OK"}' | ConvertFrom-Json))) 'not when the launch has no IDs to compare'

    Write-Host "Whole swaps and rollbacks"
    New-World { New-Build blue net10.0; New-Build green net11.0; $global:World.OldServers = 'blue', 'green' }
    Assert-World (Invoke-Script ga-swap $short) green net11.0 0 'swap from net10.0 to net11.0, builds from before the manifest'
    Assert-World (Invoke-Script ga-rollback) blue net10.0 0 'then rollback to net10.0'
    New-World { New-Build blue net10.0; New-Build blue net11.0; New-Build green net11.0; $global:World.OldServers = 'blue', 'green' }
    Assert-World (Invoke-Script ga-swap $short) green net11.0 0 'swap away from a slot with two builds, whose server says which one runs'
    Assert-World (Invoke-Script ga-rollback) blue net10.0 0 'then rollback to the one that ran'
    New-World { New-Build blue net10.0 }
    Assert-World (Invoke-Script ga-build $short) green net11.0 0 'ga-build puts its build in the slot, checks it and swaps'
    New-World { New-Build blue net10.0; $global:World.Broken = 'green' }
    Assert-World (Invoke-Script ga-build $short) blue net10.0 0 'ga-build does not swap to a build that does not start' -Untouched
    New-World { New-Build blue net10.0 } $null
    Assert-World (Invoke-Script ga-start $short) blue net10.0 0 'ga-start starts the active slot'

    Write-Host "A new server that is not healthy: back to the previous one"
    New-World { New-Build blue net10.0; New-Build green net11.0; $global:World.Broken = 'green' }
    Assert-World (Invoke-Script ga-swap $short) blue net10.0 1 'it does not start'
    New-World { New-Build blue net10.0; New-Build green net11.0; $global:World.StartFails = $true }
    Assert-World (Invoke-Script ga-swap $short) blue net10.0 1 'it cannot be launched'
    New-World { New-Build blue net10.0; New-Build green net11.0; $global:World.MoveFails = 'green' }
    Assert-World (Invoke-Script ga-swap $short) blue net10.0 1 'the junction cannot be moved'
    New-World { New-Build blue net10.0; New-Build green net11.0; $global:World.Broken = 'green' }
    $result = Invoke-Script ga-swap @{ HealthTimeout = 1; Force = $true }
    Assert ($result.Exit -eq 0 -and (Get-ActiveSlot) -eq 'green' -and $result.Output -match 'UNHEALTHY') '-Force stays on the new slot all the same'
    foreach ($trouble in 'Broken', 'MoveFails') {
        New-World { New-Build blue net10.0; New-Build green net11.0; $global:World.OldServers = 'blue', 'green' }
        Invoke-Script ga-swap $short | Out-Null
        $global:World.$trouble = 'blue'
        Assert-World (Invoke-Script ga-rollback) green net11.0 1 "a rollback to a slot that fails ($trouble) comes back to the server that ran"
    }
    New-World { New-Build blue net10.0; New-Build green net11.0; $global:World.Broken = 'blue', 'green' } $null
    $result = Invoke-Script ga-swap $short
    Assert ($result.Exit -eq 1 -and $result.Output -match 'BOTH SLOTS UNHEALTHY') 'neither slot starts: it says so'
    $recorded = { New-Build blue net10.0; New-Build green net11.0; Set-SlotBuildRecord -Slot green -Framework net11.0 -Commit abc -ReportsIds }
    New-World $recorded
    $global:World.OldServers = 'blue', 'green'
    Assert-World (Invoke-Script ga-swap $short) blue net10.0 1 'it does not give back its IDs'
    foreach ($id in 'buildId', 'launchId') {
        New-World $recorded
        $global:World.Says = @{ $id = 'another' }
        Assert-World (Invoke-Script ga-swap $short) blue net10.0 1 "it gives back another $id"
    }
    New-World $recorded
    $global:World.OnAnswer = { param($s) if ($s.Slot -eq 'green') { $s.HasExited = $true } }
    Assert-World (Invoke-Script ga-swap $short) blue net10.0 1 'it stops while it answers, with the right IDs'
    New-World $recorded
    $global:World.OnAnswer = { param($s) $global:World.Status = if ($s.Slot -eq 'green') { 'NOT_OK' } else { 'OK' } }
    $global:World.Status = 'NOT_OK'
    Assert-World (Invoke-Script ga-swap $short) blue net10.0 1 'it does not say OK, with the right IDs'
    New-World $recorded
    $global:World.OnAnswer = { param($s) if ($s.Slot -eq 'green') { Set-Content (In-Bin 'green/net11.0/GaApi.dll') 'other' } }
    Assert-World (Invoke-Script ga-swap $short) blue net10.0 1 'its files change while it starts'

    # Someone else takes the port next to the new server: not healthy, and no server is stopped on a doubt
    New-World $recorded
    $global:World.OnAnswer = { param($s) if ($s.Slot -eq 'green' -and -not $global:World.Intruder) { $global:World.Intruder = Add-Server (In-Bin '../../other/bin/green/net11.0/GaApi.dll') 5232 } }
    $result = Invoke-Script ga-swap $short
    Assert ($result.Exit -eq 1 -and $result.Output -notmatch 'Swap Complete' -and -not $global:World.Intruder.HasExited) 'another program shares its port: not healthy, and that program is left alone'

    Write-Host "A refusal changes nothing, and the server goes on"
    foreach ($case in @(
        @('several builds', 'the other slot holds two builds', { New-Build green net10.0; New-Build green net11.0 }, {}),
        @('holds no build', 'the other slot is empty', {}, {}),
        @('Several GaApi', 'another server of this checkout runs', { New-Build green net11.0 }, { Add-Server (In-Bin 'green/net11.0/GaApi.dll') 5233 }),
        @('No junction', 'no junction can be made', { New-Build green net11.0; $global:World.JunctionFails = 'green' }, {}),
        @('not on port', 'the server is on another port, with a record of port 5232', { New-Build green net11.0 }, { $global:World.First.Port = 5299 }),
        @('not on port', 'the server is on another port, and its record says so', { New-Build green net11.0 }, { $global:World.First.Port = 5299; Set-ServerRecord $global:World.First @{} }),
        @('was started on port', 'the record names another port', { New-Build green net11.0 }, { Set-ServerRecord $global:World.First @{ port = 5299 } }),
        @('did not start it', 'the server has no record', { New-Build green net11.0 }, { Remove-Item $Script:SlotServerPath -Force }),
        @('did not start it', 'the record is of an older process', { New-Build green net11.0 }, { Set-ServerRecord $global:World.First @{ pid = 99 } }),
        @('no longer holds the build', 'the server runs an older build of its slot', { New-Build green net11.0 }, { Set-ServerRecord $global:World.First @{ buildId = 'older' } }),
        @('no longer holds the build', 'files of the running build changed', { New-Build green net11.0 }, { Set-Content (In-Bin 'blue/net10.0/Other.dll') 'x' }),
        @("runs from 'active'", 'the server was started through the junction', { New-Build green net11.0 }, {
            $global:World.First.Arguments[1] = In-Bin 'active/net10.0/GaApi.dll'; Set-ServerRecord $global:World.First @{ slot = 'active'; buildId = 'B' } }),
        @('does not run', 'the slot records another framework than the one that runs', { New-Build green net11.0; New-Build blue net11.0 }, {
            Set-SlotBuildRecord -Slot blue -Framework net11.0 -Commit abc -ReportsIds }),
        @('has no pid', 'the server record is damaged', { New-Build green net11.0 }, { Set-Content $Script:SlotServerPath '{ "pid": null, "exe": "x" }' }),
        @('did not start', 'another program shares the port', { New-Build green net11.0 }, { Add-Server (In-Bin '../../other/bin/blue/net10.0/GaApi.dll') 5232 }),
        @('manifest is not', 'reportsIds was changed in the manifest', { & $recorded; $m = Get-SlotManifestPath -Slot green; (Get-Content $m -Raw) -replace '("reportsIds":\s*)true', '${1}false' | Set-Content $m }, {})
    )) {
        New-World { New-Build blue net10.0; . $case[2] }
        . $case[3] | Out-Null
        foreach ($name in 'ga-swap', 'ga-rollback') {
            $before = (Get-Content $Script:SlotStatePath -Raw) + (Get-Content $Script:SlotTargetPath -Raw)
            $result = Invoke-Script $name
            $same = $before -eq (Get-Content $Script:SlotStatePath -Raw) + (Get-Content $Script:SlotTargetPath -Raw)
            $good = $result.Exit -eq 1 -and $result.Output -match $case[0] -and $same -and $global:World.Killed.Count -eq 0 -and
                -not $global:World.First.HasExited -and $global:World.Junctions.active -eq 'blue'
            Assert $good "${name}: $($case[1])"
            if (-not $good) { Write-Host "    exit $($result.Exit), stopped $($global:World.Killed -join ',')`n$($result.Output)" }
        }
    }
    # The same checks once more at the kill itself, whatever was found before
    New-World { New-Build blue net10.0; New-Build green net11.0 }
    & {
        . (Join-Path $tmp 'Scripts/lib/SlotState.ps1')
        $server = Assert-GaApiServer
        foreach ($build in $null, (Get-SlotBuild -Slot green)) {
            Assert-Refused { Stop-GaApiServer -Server $server -Build $build } 'could not be started again' "the kill is refused without the build to start again ($(if ($build) { 'green' } else { 'none' }))"
        }
        $blue = Get-SlotBuild -Slot blue
        Set-ServerRecord $global:World.First @{ buildId = 'older' }
        Assert-Refused { Stop-GaApiServer -Server $server -Build $blue } 'no longer holds' 'the kill is refused when the record changed since the first check'
        Assert ($global:World.Killed.Count -eq 0) 'and nothing was stopped'
    }

    # The state says blue, and it is green that serves: starting blue again would not bring it back
    foreach ($broken in $null, 'blue', 'green') {
        foreach ($name in 'ga-swap', 'ga-rollback') {
            New-World { New-Build blue net10.0; New-Build green net11.0; $global:World.Broken = @($broken) } $null
            $global:World.Broken = @()
            $green = Add-Server (In-Bin 'green/net11.0/GaApi.dll') 5232
            $global:World.Broken = @($broken)
            Set-ServerRecord $green @{}
            $result = Invoke-Script $name
            Assert ($result.Exit -eq 1 -and $result.Output -match "runs from 'green'" -and -not $green.HasExited -and $global:World.Processes.Count -eq 1) "${name}: the state says blue but green serves (slot that would not start: '$broken')"
        }
    }

    New-World { New-Build blue net10.0; New-Build green net11.0 } $null
    $other = Add-Server (In-Bin '../../other/bin/blue/net10.0/GaApi.dll') 5232
    foreach ($name in 'ga-swap', 'ga-start') {
        $result = Invoke-Script $name
        Assert ($result.Exit -eq 1 -and $result.Output -match 'did not start' -and -not $other.HasExited -and $global:World.Processes.Count -eq 1) "${name}: another program holds the port"
    }
} finally {
    if ($sleeper -and -not $sleeper.HasExited) { $sleeper.Kill() }
    Remove-Item $tmp -Recurse -Force
}

if ($failures.Count) {
    Write-Host "`n$($failures.Count) FAILED" -ForegroundColor Red
    exit 1
}
Write-Host "`nAll passed" -ForegroundColor Green
exit 0
