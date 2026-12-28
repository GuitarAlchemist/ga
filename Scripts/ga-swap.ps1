#!/usr/bin/env pwsh
# Scripts/ga-swap.ps1
# Move the active junction to the other slot, restart server

param(
    [switch]$Force,  # Swap even if health check fails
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

$oldActive = Get-ActiveSlot
$newActive = Get-InactiveSlot

Write-Host "`n=== Blue/Green Swap ===" -ForegroundColor Cyan
Write-Host "  Swapping: $oldActive -> $newActive"

try {
    $result = Switch-ActiveSlot -HealthTimeout $HealthTimeout -Force:$Force
} catch {
    Write-Host "  NOT SWAPPED: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}

if ($result -eq "moved") {
    Write-Host "`n=== Swap Complete ===" -ForegroundColor Green
    Write-Host "  Active: $newActive | Build target: $oldActive"
    Update-SlotBelief -Slot $newActive -TruthValue "T" -Confidence 0.9 -EvidenceClaim "Swap succeeded, server healthy"
    Emit-AlgedonicSignal -Type "pleasure" -Severity "info" -Description "Swapped to '$newActive' slot successfully" -NodeId "build-slot-$newActive"
    exit 0
}
if ($result -eq "forced") {
    Write-Host "`n[Warning] Health check failed but -Force was specified." -ForegroundColor Yellow
    Write-Host "  Active: $newActive (UNHEALTHY)" -ForegroundColor Red
    exit 0
}
if ($result -eq "back") {
    Write-Host "`n=== NOT SWAPPED: $oldActive serves again ===" -ForegroundColor Yellow
} else {
    Write-NoServer
}
exit 1
