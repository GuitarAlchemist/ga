#!/usr/bin/env pwsh
# Scripts/ga-build.ps1
# Build to inactive slot, health check, auto-swap

param(
    [switch]$NoSwap,       # Build only, don't auto-swap
    [switch]$SkipHealthCheck,
    [int]$HealthTimeout = 30
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

. "$PSScriptRoot\lib\SlotState.ps1"

$state = Get-SlotState
if (-not $state) {
    Write-Host "ERROR: No .slot-state.json found. Run ga-bootstrap.ps1 first." -ForegroundColor Red
    exit 1
}

$inactive = Get-InactiveSlot
$active = Get-ActiveSlot

Write-Host "`n=== Blue/Green Build ===" -ForegroundColor Cyan
Write-Host "  Active slot:  $active (running)"
Write-Host "  Build target: $inactive"

# Step 1: Ensure .slot-target points to inactive
Set-SlotTarget -Slot $inactive

# A slot built before manifests existed: record it, so a build that fails halfway shows
try {
    $old = Get-SlotBuild -Slot $inactive
    if (-not $old.Recorded) { Set-SlotBuildRecord -Slot $inactive -Framework $old.Framework -Commit $state.slots.$inactive.commitHash }
} catch { }  # An empty or ambiguous slot stays without a record

# Step 2: Build. Without UseBlueGreenSlots the build lands in bin\Debug, and the slot keeps its old one.
Write-Host "`n[Build] dotnet build -> $inactive slot..." -ForegroundColor White
$buildStart = Get-Date
$buildResult = dotnet build "$Script:SolutionRoot\Apps\ga-server\GaApi\GaApi.csproj" --configuration Debug -p:UseBlueGreenSlots=true 2>&1
$buildExitCode = $LASTEXITCODE

if ($buildExitCode -ne 0) {
    Write-Host "`n[Build] FAILED (exit code $buildExitCode)" -ForegroundColor Red
    Write-Host "  Active slot '$active' is unaffected." -ForegroundColor Yellow
    $buildResult | Where-Object { $_ -match "error " } | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }
    exit 1
}

Write-Host "[Build] SUCCESS ($(((Get-Date) - $buildStart).TotalSeconds.ToString('F1'))s)" -ForegroundColor Green

# Step 3: Update state
$commitHash = try { git -C $Script:SolutionRoot rev-parse --short HEAD 2>$null } catch { "unknown" }
Ensure-SlotRuntimeFiles -Slot $inactive
Set-SlotBuildRecord -Slot $inactive -Framework $Script:BuildFramework -Commit $commitHash -ReportsIds
$state = Get-SlotState
$state.lastBuild = (Get-Date).ToUniversalTime().ToString("o")
$state.slots.$inactive.builtAt = $state.lastBuild
$state.slots.$inactive.commitHash = $commitHash
$state.slots.$inactive.healthy = $null
Set-SlotState -State $state

# Step 4: Health check
if (-not $SkipHealthCheck) {
    Write-Host "`n[Health] Starting server from $inactive slot for health check..." -ForegroundColor White

    # Start temp server on a different port to avoid conflict with running active server
    $launch = Start-GaApiServer -Build (Get-SlotBuild -Slot $inactive) -Port 5299 -Temporary
    try {
        $healthy = Test-ServerHealth -Launch $launch -TimeoutSeconds $HealthTimeout
        $state.slots.$inactive.healthy = $healthy

        if ($healthy) {
            Write-Host "[Health] PASS - $inactive slot is healthy" -ForegroundColor Green
        } else {
            Write-Host "[Health] FAIL - $inactive slot did not respond within ${HealthTimeout}s" -ForegroundColor Red
        }
    } finally {
        # Always kill health check process to prevent file locks
        Stop-LaunchedServer $launch
    }
    Set-SlotState -State $state

    # Update belief state
    if ($state.slots.$inactive.healthy -eq $true) {
        Update-SlotBelief -Slot $inactive -TruthValue "P" -Confidence 0.7 -EvidenceClaim "Health check passed: /api/health/ping returned 200"
        Emit-AlgedonicSignal -Type "pleasure" -Severity "info" -Description "Build slot '$inactive' passed health check" -NodeId "build-slot-$inactive"
    } elseif ($state.slots.$inactive.healthy -eq $false) {
        Update-SlotBelief -Slot $inactive -TruthValue "D" -Confidence 0.3 -EvidenceClaim "Health check failed: server did not respond"
        Emit-AlgedonicSignal -Type "pain" -Severity "warning" -Description "Build slot '$inactive' failed health check" -NodeId "build-slot-$inactive"
    }
} else {
    Write-Host "`n[Health] Skipped" -ForegroundColor Yellow
}

# Step 5: Auto-swap
if (-not $NoSwap -and $state.slots.$inactive.healthy -eq $true) {
    Write-Host "`n[Swap] Auto-swapping to $inactive..." -ForegroundColor Cyan
    & "$PSScriptRoot\ga-swap.ps1"
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
} elseif (-not $NoSwap -and $state.slots.$inactive.healthy -ne $true) {
    Write-Host "`n[Swap] Skipped (health check did not pass)" -ForegroundColor Yellow
    Write-Host "  Run 'ga-swap.ps1' manually to force swap." -ForegroundColor Gray
}

Write-Host "`n=== Build Complete ===" -ForegroundColor Cyan
exit 0
