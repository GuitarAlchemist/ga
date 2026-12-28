#!/usr/bin/env pwsh
# Scripts/ga-start.ps1
# Start server from the active slot

param([int]$HealthTimeout = 30)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

. "$PSScriptRoot\lib\SlotState.ps1"

# Check if already running
try {
    $existing = Assert-GaApiServer
} catch {
    Write-Host "NOT STARTED: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
if ($existing) {
    Write-Host "GaApi is already running (PID $($existing.Id))" -ForegroundColor Yellow
    Write-Host "  Use Stop-Process -Id $($existing.Id) to stop it first." -ForegroundColor Gray
    exit 0
}

# Check for bootstrap
$activePath = Get-ActiveBinPath
if (-not (Test-Junction $activePath)) {
    Write-Host "ERROR: No active junction found at $activePath" -ForegroundColor Red
    Write-Host "  Run ga-bootstrap.ps1 first." -ForegroundColor Yellow
    exit 1
}

$active = Get-ActiveSlot
try {
    $build = Get-SlotBuild -Slot $active
} catch {
    Write-Host "NOT STARTED: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}

Write-Host "Starting GaApi from $active slot..." -ForegroundColor Cyan
$launch = Start-GaApiServer -Build $build

if (Test-ServerHealth -Launch $launch -TimeoutSeconds $HealthTimeout) {
    Write-Host "Server running (PID $($launch.Process.Id)) on http://localhost:5232" -ForegroundColor Green
    exit 0
} else {
    Write-Host "Server started but health check timed out after ${HealthTimeout}s" -ForegroundColor Yellow
    Write-Host "  Check logs or try: curl http://localhost:5232/api" -ForegroundColor Gray
    exit 1
}
