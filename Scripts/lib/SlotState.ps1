# Scripts/lib/SlotState.ps1
# Shared functions for blue/green slot management

$Script:SolutionRoot = (Resolve-Path "$PSScriptRoot\..\..").Path
$Script:SlotTargetPath = Join-Path $SolutionRoot ".slot-target"
$Script:SlotStatePath = Join-Path $SolutionRoot ".slot-state.json"

function Get-SlotTarget {
    if (Test-Path $Script:SlotTargetPath) {
        return (Get-Content $Script:SlotTargetPath -Raw).Trim()
    }
    return $null
}

function Set-SlotTarget {
    param([ValidateSet("blue","green")][string]$Slot)
    $temp = "$Script:SlotTargetPath.tmp"
    Set-Content -Path $temp -Value $Slot -NoNewline
    Move-Item -Path $temp -Destination $Script:SlotTargetPath -Force
}

function Get-SlotState {
    if (Test-Path $Script:SlotStatePath) {
        return Get-Content $Script:SlotStatePath -Raw | ConvertFrom-Json
    }
    return $null
}

function Set-SlotState {
    param([PSCustomObject]$State)
    $temp = "$Script:SlotStatePath.tmp"
    $State | ConvertTo-Json -Depth 5 | Set-Content -Path $temp
    Move-Item -Path $temp -Destination $Script:SlotStatePath -Force
}

function Get-ActiveSlot {
    $state = Get-SlotState
    if ($state) { return $state.activeSlot }
    return "blue"
}

function Get-InactiveSlot {
    $active = Get-ActiveSlot
    return $(if ($active -eq "blue") { "green" } else { "blue" })
}

function Get-GaApiBinPath {
    return Join-Path $Script:SolutionRoot "Apps\ga-server\GaApi\bin"
}

function Get-SlotBinPath {
    param([ValidateSet("blue","green")][string]$Slot)
    return Join-Path (Get-GaApiBinPath) $Slot
}

function Get-ActiveBinPath {
    return Join-Path (Get-GaApiBinPath) "active"
}

function Test-Junction {
    param([string]$Path)
    if (-not (Test-Path $Path)) { return $false }
    $item = Get-Item $Path -Force
    return ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0
}

function New-Junction {
    param([string]$Link, [string]$Target)
    cmd /c "mklink /J `"$Link`" `"$Target`"" | Out-Null
    return $LASTEXITCODE -eq 0
}

function Move-Junction {
    param([string]$Path, [string]$Destination)
    try { [System.IO.Directory]::Move($Path, $Destination); return $true } catch { return $false }
}

function Remove-Junction {
    param([string]$Path)
    if (Test-Junction $Path) {
        cmd /c rmdir "`"$Path`"" | Out-Null
        return $LASTEXITCODE -eq 0
    }
    return $true
}

# --- The build a slot holds ---
#
# ga-build writes build-manifest.json in the slot: the framework, the commit, whether the build reports
# its IDs, and the SHA-256 of every file. The build ID is the SHA-256 of all of that. A slot built before a target framework
# change keeps its own folder (net10.0, for example), and the manifest says which folder to run.

$Script:BuildFramework = "net11.0"  # What GaApi.csproj targets, and so what ga-build puts in a slot

function Get-SlotManifestPath {
    param([ValidateSet("blue","green")][string]$Slot)
    return Join-Path (Get-SlotBinPath -Slot $Slot) "build-manifest.json"
}

# Every file of a build, except state/: indexes, and the telemetry the server writes while it runs
function Get-BuildFiles {
    param([string]$Directory)
    $root = (Get-Item -LiteralPath $Directory).FullName.TrimEnd('\', '/')
    $links = @(Get-ChildItem -LiteralPath $root -Recurse -Directory -Force | Where-Object { $_.Attributes -band [System.IO.FileAttributes]::ReparsePoint })
    if ($links.Count) { throw "$($links[0].FullName) is a link to another folder." }
    $files = @{}
    Get-ChildItem -LiteralPath $root -Recurse -File -Force | ForEach-Object {
        $name = $_.FullName.Substring($root.Length + 1).Replace('\', '/')
        if ($name -notmatch '^state/') { $files[$name] = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
    }
    return $files
}

function Get-BuildId {
    param([string]$Framework, [string]$Commit, [bool]$ReportsIds, [hashtable]$Files)
    $names = [string[]]@($Files.Keys)
    [Array]::Sort($names, [StringComparer]::Ordinal)
    $text = (@($Framework, $Commit, $ReportsIds) + @($names | ForEach-Object { "$_ $($Files[$_])" })) -join "`n"
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { $hash = $sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($text)) } finally { $sha.Dispose() }
    return [BitConverter]::ToString($hash).Replace('-', '')
}

$Script:FrameworkName = '\Anet[1-9][0-9]*\.[0-9]+\z'

# The folder of a framework in a slot. A name such as "..\blue\net10.0" would leave the slot.
function Get-SlotFrameworkPath {
    param([ValidateSet("blue","green")][string]$Slot, [string]$Framework)
    if ($Framework -cnotmatch $Script:FrameworkName) {
        throw "'$Framework' is not a target framework name (slot $Slot)."
    }
    $path = Join-Path (Get-SlotBinPath -Slot $Slot) $Framework
    if ((Test-Junction (Get-SlotBinPath -Slot $Slot)) -or (Test-Junction $path)) {
        throw "Slot ${Slot}: $path is a link to another folder."
    }
    return $path
}

# Records the build a slot holds. -ReportsIds: the build gives its build and launch IDs back in its
# health answer, which GaApi does since this manifest exists.
function Set-SlotBuildRecord {
    param([ValidateSet("blue","green")][string]$Slot, [string]$Framework, [string]$Commit, [switch]$ReportsIds)
    $dir = Get-SlotFrameworkPath -Slot $Slot -Framework $Framework
    if (-not (Test-Path -LiteralPath (Join-Path $dir "GaApi.dll"))) { throw "Slot ${Slot}: no GaApi.dll in $dir." }
    $files = Get-BuildFiles -Directory $dir
    $buildId = Get-BuildId -Framework $Framework -Commit $Commit -ReportsIds $ReportsIds -Files $files
    [PSCustomObject]@{ framework = $Framework; commit = $Commit; reportsIds = [bool]$ReportsIds; buildId = $buildId; files = $files } |
        ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Get-SlotManifestPath -Slot $Slot)
    $state = Get-SlotState
    $state.slots.$Slot | Add-Member -NotePropertyName buildId -NotePropertyValue $buildId -Force
    Set-SlotState -State $state
}

# The exact build a slot would start, checked file by file. Throws, and changes nothing, when it is
# missing, changed or ambiguous: call it before stopping the running server. A slot built before
# manifests existed has no record: -RunningFramework, the one its running server uses, then says which
# of several builds is meant.
function Get-SlotBuild {
    param([ValidateSet("blue","green")][string]$Slot, [string]$RunningFramework)
    $state = Get-SlotState
    $expected = $null
    if ($state -and $state.slots.$Slot.PSObject.Properties["buildId"]) { $expected = $state.slots.$Slot.buildId }
    $manifestPath = Get-SlotManifestPath -Slot $Slot
    $recorded = Test-Path -LiteralPath $manifestPath
    $commit = ""
    $reportsIds = $false

    if ($recorded) {
        $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
        $framework = [string]$manifest.framework
        $null = Get-SlotFrameworkPath -Slot $Slot -Framework $framework
        $commit = [string]$manifest.commit
        $reportsIds = $manifest.reportsIds -eq $true
        $listed = @{}
        $manifest.files.PSObject.Properties | ForEach-Object { $listed[$_.Name] = $_.Value }
        $listedId = Get-BuildId -Framework $framework -Commit $commit -ReportsIds $reportsIds -Files $listed
        if (-not $expected -or $manifest.buildId -ne $expected -or $listedId -ne $expected) {
            throw "Slot ${Slot}: its manifest is not the one of its last build. Run ga-build.ps1."
        }
    } elseif ($expected) {
        throw "Slot ${Slot}: the build recorded for it is not there. Run ga-build.ps1."
    } elseif ($RunningFramework) {
        $framework = $RunningFramework
    } else {
        $found = @(Get-ChildItem -LiteralPath (Get-SlotBinPath -Slot $Slot) -Directory -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -cmatch $Script:FrameworkName -and (Test-Path -LiteralPath (Join-Path $_.FullName "GaApi.dll")) })
        if ($found.Count -eq 0) { throw "Slot $Slot holds no build. Run ga-build.ps1." }
        if ($found.Count -gt 1) {
            throw "Slot $Slot holds several builds ($(($found | ForEach-Object Name) -join ', ')) and no record of the right one. Run ga-build.ps1."
        }
        $framework = $found[0].Name
    }

    $dir = Get-SlotFrameworkPath -Slot $Slot -Framework $framework
    foreach ($f in @("GaApi.dll", "GaApi.runtimeconfig.json", "GaApi.deps.json")) {
        if (-not (Test-Path -LiteralPath (Join-Path $dir $f) -PathType Leaf)) { throw "Slot ${Slot}: $framework/$f is missing. Run ga-build.ps1." }
    }
    $buildId = Get-BuildId -Framework $framework -Commit $commit -ReportsIds $reportsIds -Files (Get-BuildFiles -Directory $dir)
    if ($recorded -and $buildId -ne $expected) {
        throw "Slot ${Slot}: its files changed since they were recorded. Run ga-build.ps1."
    }
    return [PSCustomObject]@{
        Slot       = $Slot
        Framework  = $framework
        Dll        = (Get-Item -LiteralPath (Join-Path $dir "GaApi.dll")).FullName
        Commit     = $commit
        BuildId    = $buildId
        Recorded   = $recorded
        ReportsIds = $reportsIds
    }
}

# Whether the files of a checked build are still the same.
function Test-BuildUnchanged {
    param([PSCustomObject]$Build)
    if (-not $Build -or -not $Build.BuildId) { return $false }
    $files = Get-BuildFiles -Directory (Split-Path $Build.Dll -Parent)
    return $Build.BuildId -eq (Get-BuildId -Framework $Build.Framework -Commit $Build.Commit -ReportsIds $Build.ReportsIds -Files $files)
}

# --- The running server ---
#
# A process is this checkout's server when its program is exactly a slot's GaApi, run by the same user,
# and no other process is. .slot-server.json says which build the scripts started, as which process, on
# which port: it can only add a doubt, never lift one. Swap and rollback stop a server only when they
# could start that same build again. In doubt, nothing is stopped.

$Script:GaApiPort = 5232
$Script:SlotServerPath = Join-Path $SolutionRoot ".slot-server.json"

function Get-SlotServerRecord {
    if (-not (Test-Path -LiteralPath $Script:SlotServerPath)) { return $null }
    $record = Get-Content -LiteralPath $Script:SlotServerPath -Raw | ConvertFrom-Json
    foreach ($name in @("pid", "startedAtMs", "exe", "dll", "owner", "slot", "port", "buildId")) {
        if (-not $record -or -not $record.PSObject.Properties[$name] -or -not $record.$name) {
            throw ".slot-server.json has no $name. Delete it once you know which server runs. Nothing was stopped."
        }
    }
    return $record
}

function Split-CommandLine {
    param([string]$Text)
    return @([regex]::Matches($Text, '"([^"]*)"|(\S+)') | ForEach-Object {
        if ($_.Groups[1].Success) { $_.Groups[1].Value } else { $_.Groups[2].Value }
    })
}

function Get-CurrentOwner {
    if ([Environment]::OSVersion.Platform -eq "Win32NT") {
        return [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    }
    return [string](id -u)
}

# What tells one process from another, or $null when it is gone or cannot be read.
function Get-ProcessIdentity {
    param([int]$Id)
    try {
        $process = Get-Process -Id $Id -ErrorAction Stop
        $null = $process.Handle  # Held open: this object keeps meaning the same process
        $started = $process.StartTime.ToUniversalTime()
        if ([Environment]::OSVersion.Platform -eq "Win32NT") {
            $cim = Get-CimInstance Win32_Process -Filter "ProcessId = $Id" -ErrorAction Stop
            $arguments = @(Split-CommandLine $cim.CommandLine)
            $exe = $cim.ExecutablePath
            $answer = Invoke-CimMethod -InputObject $cim -MethodName GetOwnerSid -ErrorAction Stop
            $owner = if ($answer.ReturnValue -eq 0) { $answer.Sid } else { $null }
        } else {
            $arguments = @([System.IO.File]::ReadAllText("/proc/$Id/cmdline").TrimEnd([char]0).Split([char]0))
            $exe = $process.Path
            $owner = [string](stat -c %u "/proc/$Id")
        }
        if ($process.HasExited -or -not $exe -or -not $owner -or $arguments.Count -eq 0) { return $null }
        return [PSCustomObject]@{ Id = $Id; StartedAt = $started; Exe = $exe; Arguments = $arguments; Owner = $owner; Process = $process }
    } catch {
        return $null
    }
}

# The program a process runs: the DLL given to dotnet as its first argument, or its own exe. A path
# anywhere else on the command line says nothing ("dotnet Tool.dll C:\...\GaApi.dll").
function Get-IdentityProgram {
    param([PSCustomObject]$Identity)
    if (-not $Identity.Exe) { return $null }
    if ([System.IO.Path]::GetFileNameWithoutExtension($Identity.Exe) -eq "dotnet") {
        if (@($Identity.Arguments).Count -lt 2) { return $null }
        $program = $Identity.Arguments[1]
    } else {
        $program = $Identity.Exe
    }
    try {
        if (-not [System.IO.Path]::IsPathRooted($program)) { return $null }
        return [System.IO.Path]::GetFullPath($program)
    } catch {
        return $null  # Not a path: .NET Framework throws on characters such as "
    }
}

function Test-SamePath {
    param([string]$A, [string]$B)
    if (-not $A -or -not $B) { return $false }
    $comparison = if ([Environment]::OSVersion.Platform -eq "Win32NT") { "OrdinalIgnoreCase" } else { "Ordinal" }
    return [string]::Equals($A, $B, [StringComparison]$comparison)
}

# Whether two readings are of the same process, with nothing changed.
function Test-SameProcess {
    param([PSCustomObject]$A, [PSCustomObject]$B)
    if (-not $A -or -not $B) { return $false }
    if ($A.Id -le 0 -or $A.StartedAt -isnot [datetime] -or $B.StartedAt -isnot [datetime]) { return $false }
    return $A.Id -eq $B.Id -and $A.StartedAt -eq $B.StartedAt -and
        (Test-SamePath $A.Exe $B.Exe) -and
        (Test-SamePath (Get-IdentityProgram $A) (Get-IdentityProgram $B)) -and
        $A.Owner -and $A.Owner -eq $B.Owner
}

# Whether a live process is the one the record describes.
function Test-ServerIdentity {
    param([PSCustomObject]$Record, [PSCustomObject]$Identity)
    if (-not $Record -or -not $Identity) { return $false }
    $running = Get-IdentitySlot $Identity
    $recordedStart = ([DateTimeOffset]::FromUnixTimeMilliseconds([long]$Record.startedAtMs)).UtcDateTime
    return $running -and $running.Slot -eq $Record.slot -and
        $Identity.Id -eq [int]$Record.pid -and
        [Math]::Abs(($Identity.StartedAt - $recordedStart).TotalSeconds) -lt 1 -and
        (Test-SamePath $Identity.Exe $Record.exe) -and
        (Test-SamePath (Get-IdentityProgram $Identity) $Record.dll) -and
        $Identity.Owner -eq $Record.owner
}

# The slot and framework a process runs GaApi from, or $null unless it is exactly a program of this
# checkout, run by the same user. The slot is "active" for a server started through that junction, which
# may have moved since: its path no longer says which slot it runs.
function Get-IdentitySlot {
    param([PSCustomObject]$Identity)
    $program = Get-IdentityProgram $Identity
    if (-not $program -or $Identity.Owner -ne (Get-CurrentOwner)) { return $null }
    $framework = Split-Path (Split-Path $program -Parent) -Leaf
    if ($framework -cnotmatch $Script:FrameworkName) { return $null }
    $roots = @{ blue = (Get-SlotBinPath -Slot "blue"); green = (Get-SlotBinPath -Slot "green"); active = (Get-ActiveBinPath) }
    foreach ($root in $roots.Keys) {
        foreach ($name in @("GaApi.dll", "GaApi.exe")) {
            if (Test-SamePath $program ([System.IO.Path]::GetFullPath((Join-Path (Join-Path $roots[$root] $framework) $name)))) {
                return [PSCustomObject]@{ Slot = $root; Framework = $framework }
            }
        }
    }
    return $null
}

# Read from the system, not tried: on Windows a connection to a closed port takes seconds to fail
function Test-PortInUse {
    param([int]$Port = $Script:GaApiPort)
    $listeners = [System.Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners()
    return @($listeners | Where-Object { $_.Port -eq $Port }).Count -gt 0
}

# Whether a process is the only one to listen on a port. Not read outside Windows, where it is true.
function Test-PortOwner {
    param([int]$Port, [int]$ProcessId)
    if ([Environment]::OSVersion.Platform -ne "Win32NT") { return $true }
    if (-not (Get-Command Get-NetTCPConnection -ErrorAction SilentlyContinue)) { return $false }
    $owners = @(Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue | ForEach-Object OwningProcess | Select-Object -Unique)
    return $owners.Count -eq 1 -and $owners[0] -eq $ProcessId
}

# The server of this checkout, or $null. Throws when it is not certain which process that is.
function Get-GaApiServer {
    $record = Get-SlotServerRecord
    $recordedName = if ($record) { [System.IO.Path]::GetFileNameWithoutExtension($record.exe) } else { $null }
    $found = @()
    foreach ($process in @(Get-Process -Name "dotnet", "GaApi" -ErrorAction SilentlyContinue)) {
        $identity = Get-ProcessIdentity -Id $process.Id
        if ($identity) {
            if (Get-IdentitySlot $identity) { $found += $identity }
        } elseif (($process.ProcessName -eq "GaApi" -or ($record -and $process.Id -eq [int]$record.pid -and $process.ProcessName -eq $recordedName)) -and
            (Get-Process -Id $process.Id -ErrorAction SilentlyContinue)) {
            throw "PID $($process.Id) may be the GaApi server, but it cannot be read (started as administrator?). Nothing was stopped."
        }
    }
    if ($found.Count -gt 1) {
        throw "Several GaApi servers run from this checkout (PID $(($found | ForEach-Object Id) -join ', ')). Stop the wrong ones first."
    }
    if ($found.Count -eq 0) { return $null }
    if ($record -and $found[0].Id -eq [int]$record.pid -and -not (Test-ServerIdentity -Record $record -Identity $found[0])) {
        throw "PID $($found[0].Id) is not the server .slot-server.json describes. Nothing was stopped."
    }
    return $found[0]
}

# Get-GaApiServer, for a script about to use the port. The server must own it, even when the scripts
# started it; a server they do not know there is an error.
function Assert-GaApiServer {
    $server = Get-GaApiServer
    if (Test-PortInUse) {
        if (-not $server -or -not (Test-PortOwner -Port $Script:GaApiPort -ProcessId $server.Id)) {
            throw "Port $Script:GaApiPort is used by a program these scripts did not start. Nothing was stopped."
        }
    } elseif ($server) {
        throw "GaApi runs from this checkout (PID $($server.Id)), but not on port $Script:GaApiPort. Nothing was stopped."
    }
    return $server
}

# Throws unless a server is exactly what starting a build again would give: the state, the record, the
# port and the process agree on the slot, the program and the build.
function Assert-CanStartAgain {
    param([PSCustomObject]$Server, [PSCustomObject]$Build)
    $running = Get-IdentitySlot $Server
    $record = Get-SlotServerRecord
    $why = $null
    if (-not $running -or -not $Build) { $why = "its build cannot be checked" }
    elseif ($running.Slot -ne (Get-ActiveSlot) -or $running.Slot -ne $Build.Slot) { $why = "it runs from '$($running.Slot)', and the active slot is '$(Get-ActiveSlot)'" }
    elseif (-not (Test-SamePath (Get-IdentityProgram $Server) $Build.Dll)) { $why = "it does not run $($Build.Dll)" }
    elseif (-not $record -or -not (Test-ServerIdentity -Record $record -Identity $Server)) { $why = "ga-start, ga-swap or ga-rollback did not start it" }
    elseif ($record.port -ne $Script:GaApiPort) { $why = "it was started on port $($record.port)" }
    elseif ($record.buildId -cne $Build.BuildId) { $why = "slot $($Build.Slot) no longer holds the build it was started from" }
    if ($why) {
        throw "The running server (PID $($Server.Id)) could not be started again as it is: $why. Nothing was stopped. To go on without it, stop it yourself."
    }
}

# -Build: the build to start again if need be. The server is then stopped only if it is exactly that build.
function Stop-GaApiServer {
    param([PSCustomObject]$Server, [PSCustomObject]$Build, [int]$GracePeriod = 10)
    if (-not $Server) { return }
    # Every check again, right before the kill, which goes through the handle opened at the first reading
    $now = Assert-GaApiServer
    if ($now) {
        if (-not (Test-SameProcess $now $Server)) { throw "PID $($Server.Id) is no longer the GaApi server. Nothing was stopped." }
        if ($PSBoundParameters.ContainsKey("Build")) { Assert-CanStartAgain -Server $now -Build $Build }
        $Server.Process.Kill()
        if (-not $Server.Process.WaitForExit($GracePeriod * 1000)) { throw "GaApi (PID $($Server.Id)) did not stop." }
        Write-Host "  Server stopped (PID $($Server.Id))" -ForegroundColor Yellow
    } elseif (-not $Server.Process.HasExited) {
        throw "PID $($Server.Id) can no longer be identified. Nothing was stopped."
    }
    Remove-Item -LiteralPath $Script:SlotServerPath -Force -ErrorAction SilentlyContinue
}

# Starts a checked build. The launch ID, new each time, comes back in the health answer.
function Start-GaApiServer {
    param([PSCustomObject]$Build, [int]$Port = $Script:GaApiPort, [switch]$Temporary)
    if (Test-PortInUse -Port $Port) { throw "Port $Port is already in use." }
    if (-not (Test-BuildUnchanged $Build)) { throw "Slot $($Build.Slot): its files changed since they were checked." }
    $launchId = [guid]::NewGuid().ToString("N")
    $process = Start-Process -FilePath "dotnet" -PassThru -WindowStyle Hidden -ArgumentList @(
        "`"$($Build.Dll)`"", "--urls", "http://localhost:$Port", "--Slot:BuildId=$($Build.BuildId)", "--Slot:LaunchId=$launchId")
    $identity = $null
    for ($i = 0; $i -lt 5 -and -not $identity -and -not $process.HasExited; $i++) {
        if ($i) { Start-Sleep -Milliseconds 200 }
        $identity = Get-ProcessIdentity -Id $process.Id
    }
    if (-not $identity -and -not $process.HasExited) {
        $process.Kill()  # Started just above, and no later check could tell what it is
        throw "The server just started cannot be identified."
    }
    if ($identity -and -not $Temporary) {
        $record = [PSCustomObject]@{
            pid = $identity.Id; startedAtMs = ([DateTimeOffset]$identity.StartedAt).ToUnixTimeMilliseconds()
            exe = $identity.Exe; dll = $Build.Dll; owner = $identity.Owner
            slot = $Build.Slot; port = $Port; buildId = $Build.BuildId; launchId = $launchId
        }
        $temp = "$Script:SlotServerPath.tmp"
        $record | ConvertTo-Json | Set-Content -LiteralPath $temp
        Move-Item -LiteralPath $temp -Destination $Script:SlotServerPath -Force
    }
    return [PSCustomObject]@{ Process = $process; Identity = $identity; Port = $Port; Build = $Build; LaunchId = $launchId }
}

# Whether the process of a launch is still the one that started, runs the checked build and is alone on its port.
function Test-LaunchedServer {
    param([PSCustomObject]$Launch)
    if ($Launch.Process.HasExited) { return $false }
    $now = Get-ProcessIdentity -Id $Launch.Process.Id
    $running = if ($now) { Get-IdentitySlot $now } else { $null }
    return (Test-SameProcess $now $Launch.Identity) -and
        $running -and $running.Slot -eq $Launch.Build.Slot -and
        (Test-SamePath (Get-IdentityProgram $now) $Launch.Build.Dll) -and
        (Test-PortOwner -Port $Launch.Port -ProcessId $now.Id) -and
        (Test-BuildUnchanged $Launch.Build) -and
        -not $Launch.Process.HasExited
}

# Whether a health answer is OK and from this launch. A build older than the IDs gives none back.
function Test-HealthAnswer {
    param([PSCustomObject]$Launch, $Answer)
    $said = @{ status = $null; buildId = $null; launchId = $null }
    foreach ($name in @($said.Keys)) {
        if ($Answer -and $Answer.PSObject.Properties[$name]) { $said[$name] = $Answer.$name }
    }
    if ($Launch.Build.ReportsIds -isnot [bool]) { return $false }
    foreach ($pair in @(@($said.buildId, $Launch.Build.BuildId), @($said.launchId, $Launch.LaunchId))) {
        if ($null -eq $pair[0] -and -not $Launch.Build.ReportsIds) { continue }
        if ($pair[0] -isnot [string] -or $pair[0] -eq "" -or $pair[0] -cne $pair[1]) { return $false }
    }
    return $said.status -is [string] -and $said.status -ceq "OK"
}

# Whether the build just started is healthy: it answers OK with its IDs, and after the answer its process
# is still the one that was started.
function Test-ServerHealth {
    param([PSCustomObject]$Launch, [int]$TimeoutSeconds = 30)
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    $why = "no answer"
    while ((Get-Date) -lt $deadline) {
        if ($Launch.Process.HasExited) { $why = "it stopped"; break }
        $answer = $null
        try {
            $answer = Invoke-RestMethod -Uri "http://localhost:$($Launch.Port)/api/health/ping" -TimeoutSec 3 -ErrorAction Stop
        } catch { }
        if (Test-HealthAnswer -Launch $Launch -Answer $answer) {
            Start-Sleep -Milliseconds 500  # A server that stops right after its answer is not healthy
            if (Test-LaunchedServer $Launch) { return $true }
            $why = "the answer is not from the server just started, or it has stopped"
            break
        } elseif ($answer) {
            $why = "not OK, or another build answers"
        }
        Start-Sleep -Seconds 1
    }
    Write-Host "  Not healthy on port $($Launch.Port): $why." -ForegroundColor Red
    return $false
}

# Stops the process of a launch, through the handle its start gave.
function Stop-LaunchedServer {
    param([PSCustomObject]$Launch)
    if (-not $Launch -or $Launch.Process.HasExited) { return }
    $Launch.Process.Kill()
    if (-not $Launch.Process.WaitForExit(10000)) { throw "The server just started (PID $($Launch.Process.Id)) did not stop." }
}

# Completes a new build, before it is recorded: the build redirect sometimes misses these files.
function Ensure-SlotRuntimeFiles {
    param([ValidateSet("blue","green")][string]$Slot)
    $slotDir = Get-SlotFrameworkPath -Slot $Slot -Framework $Script:BuildFramework
    $debugDir = Join-Path (Get-GaApiBinPath) "Debug\$Script:BuildFramework"
    foreach ($f in @("GaApi.runtimeconfig.json", "GaApi.deps.json")) {
        $target = Join-Path $slotDir $f
        $source = Join-Path $debugDir $f
        if (-not (Test-Path $target) -and (Test-Path $source)) {
            Copy-Item $source $target
            Write-Host "  Copied missing $f from Debug" -ForegroundColor Gray
        }
    }
}

# Makes bin\active.next, the junction to a slot that will take the place of bin\active.
function New-NextJunction {
    param([ValidateSet("blue","green")][string]$Slot)
    $next = "$(Get-ActiveBinPath).next"
    if (-not (Remove-Junction -Path $next) -or -not (New-Junction -Link $next -Target (Get-SlotBinPath -Slot $Slot))) {
        throw "No junction to $Slot can be made in $(Get-GaApiBinPath)."
    }
    return $next
}

# Points the state and the active junction to a slot. When that fails, both are put back, and it throws.
function Set-ActiveSlot {
    param([ValidateSet("blue","green")][string]$Slot)
    $activePath = Get-ActiveBinPath
    $other = if ($Slot -eq "blue") { "green" } else { "blue" }
    $before = Get-SlotState
    $targetBefore = Get-SlotTarget
    $next = New-NextJunction -Slot $Slot
    try {
        $state = Get-SlotState
        $state.activeSlot = $Slot
        $state.buildTarget = $other
        $state.lastSwap = (Get-Date).ToUniversalTime().ToString("o")
        Set-SlotState -State $state
        Set-SlotTarget -Slot $other
        if (-not (Remove-Junction -Path $activePath) -or -not (Move-Junction -Path $next -Destination $activePath)) {
            throw "The active junction could not be moved to $Slot."
        }
    } catch {
        $reason = $_.Exception.Message
        Set-SlotState -State $before
        if ($targetBefore) { Set-SlotTarget -Slot $targetBefore }
        if (-not (Test-Junction $activePath)) {
            New-Junction -Link $activePath -Target (Get-SlotBinPath -Slot $before.activeSlot) | Out-Null
        }
        throw $reason
    }
}

# Moves the server from the active slot to the other one. Everything is checked before the running server
# is stopped, and a refusal throws with nothing changed. When the other slot is not healthy, its server is
# stopped and the previous build started again.
# Returns "moved", "back" (the previous build serves again), "forced" (not healthy, left as is: -Force) or "none".
# A running server is stopped only when that same build could be started again. Without one, the previous
# build is not required.
function Switch-ActiveSlot {
    param([int]$HealthTimeout = 30, [switch]$Force)
    $from = Get-ActiveSlot
    $to = Get-InactiveSlot

    $build = Get-SlotBuild -Slot $to
    $server = Assert-GaApiServer
    $running = if ($server) { Get-IdentitySlot $server } else { $null }
    $framework = if ($running -and $running.Slot -eq $from) { $running.Framework } else { "" }
    $previous = $null
    try {
        $previous = Get-SlotBuild -Slot $from -RunningFramework $framework
    } catch {
        if ($server) { throw "No way back if $to fails. $($_.Exception.Message) The running server (PID $($server.Id)) was left alone." }
        Write-Host "  No way back if $to fails: $($_.Exception.Message)" -ForegroundColor Yellow
    }
    if ($server) { Assert-CanStartAgain -Server $server -Build $previous }
    Remove-Junction -Path (New-NextJunction -Slot $to) | Out-Null
    Write-Host "  $to holds $($build.Framework), build $($build.BuildId.Substring(0, 12))" -ForegroundColor Green

    if (-not (Test-BuildUnchanged $build) -or ($previous -and -not (Test-BuildUnchanged $previous))) {
        throw "A slot's files are changing. Nothing was stopped."
    }
    Stop-GaApiServer -Server $server -Build $previous

    $launch = $null
    try {
        if ($previous -and -not $previous.Recorded) {
            # The running server said which build is the right one: keep that for a later rollback
            $state = Get-SlotState
            Set-SlotBuildRecord -Slot $from -Framework $previous.Framework -Commit $state.slots.$from.commitHash
            $previous = Get-SlotBuild -Slot $from
        }
        Set-ActiveSlot -Slot $to
        $launch = Start-GaApiServer -Build $build
        if (Test-ServerHealth -Launch $launch -TimeoutSeconds $HealthTimeout) { return "moved" }
        if ($Force) { return "forced" }
    } catch {
        Write-Host "  $($_.Exception.Message)" -ForegroundColor Red
    }

    Write-Host "  $to is not healthy. Going back to $from..." -ForegroundColor Red
    try {
        Stop-LaunchedServer $launch
        if ((Get-ActiveSlot) -ne $from) { Set-ActiveSlot -Slot $from }
        if ($previous) {
            $launch = Start-GaApiServer -Build $previous
            if (Test-ServerHealth -Launch $launch -TimeoutSeconds 30) { return "back" }
        }
    } catch {
        Write-Host "  $($_.Exception.Message)" -ForegroundColor Red
    }
    return "none"
}

function Write-NoServer {
    Emit-AlgedonicSignal -Type "pain" -Severity "emergency" -Description "Both build slots unhealthy - manual intervention required" -NodeId "build-junction"
    Write-Host "`n=== BOTH SLOTS UNHEALTHY ===" -ForegroundColor Red
    Write-Host "  Recovery options:"
    Write-Host "    1. Build from Visual Studio (SAC-whitelisted)"
    Write-Host "    2. Run via Docker: docker compose up -d gaapi"
    Write-Host "    3. Wait for SAC trust to build on current binaries"
}

function New-SlotState {
    return [PSCustomObject]@{
        activeSlot      = "blue"
        lastSwap        = $null
        lastBuild       = $null
        buildTarget     = "green"
        trustedBaseline = $null
        slots           = [PSCustomObject]@{
            blue  = [PSCustomObject]@{ builtAt = $null; healthy = $null; commitHash = $null }
            green = [PSCustomObject]@{ builtAt = $null; healthy = $null; commitHash = $null }
        }
    }
}

# --- Governance Integration ---

function Update-SlotBelief {
    param(
        [ValidateSet("blue","green")][string]$Slot,
        [ValidateSet("T","P","U","D","F","C")][string]$TruthValue,
        [double]$Confidence,
        [string]$EvidenceClaim,
        [string]$EvidenceSource = "ga-build-system"
    )

    $beliefDir = Join-Path $Script:SolutionRoot "governance\demerzel\state\beliefs"
    $beliefFile = Join-Path $beliefDir "slot-$Slot-health.belief.json"

    if (-not (Test-Path $beliefFile)) { return }

    $belief = Get-Content $beliefFile -Raw | ConvertFrom-Json
    $belief.truth_value = $TruthValue
    $belief.confidence = $Confidence
    $belief.last_updated = (Get-Date).ToUniversalTime().ToString("o")

    $evidence = [PSCustomObject]@{
        source    = $EvidenceSource
        claim     = $EvidenceClaim
        timestamp = $belief.last_updated
        reliability = $Confidence
    }

    if ($TruthValue -in @("T","P")) {
        if (-not $belief.evidence.supporting) { $belief.evidence.supporting = @() }
        $belief.evidence.supporting += $evidence
    } else {
        if (-not $belief.evidence.contradicting) { $belief.evidence.contradicting = @() }
        $belief.evidence.contradicting += $evidence
    }

    $belief | ConvertTo-Json -Depth 5 | Set-Content $beliefFile
}

function Emit-AlgedonicSignal {
    param(
        [ValidateSet("pain","pleasure")][string]$Type,
        [ValidateSet("info","warning","emergency","critical")][string]$Severity,
        [string]$Description,
        [string]$NodeId
    )

    $signalDir = Join-Path $Script:SolutionRoot "governance\demerzel\state\algedonic"
    if (-not (Test-Path $signalDir)) { New-Item -ItemType Directory -Path $signalDir -Force | Out-Null }

    $timestamp = (Get-Date).ToUniversalTime().ToString("o")
    $guid = [guid]::NewGuid().ToString().Substring(0, 8)
    $signal = [PSCustomObject]@{
        id          = "sig-build_slot_health-$((Get-Date).ToString('yyyyMMddHHmmss'))-$guid"
        timestamp   = $timestamp
        signal      = "build_slot_health"
        type        = $Type
        severity    = $Severity
        status      = "active"
        source      = "ga"
        description = $Description
        node_id     = $NodeId
    }

    $fileName = "sig-build_slot_health-$((Get-Date).ToString('yyyy-MM-dd'))-$guid.signal.json"
    $signal | ConvertTo-Json -Depth 3 | Set-Content (Join-Path $signalDir $fileName)

    $color = if ($Type -eq "pain") { "Red" } else { "Green" }
    Write-Host "  [Algedonic] $Type/$Severity - $Description" -ForegroundColor $color
}
