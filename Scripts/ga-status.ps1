#!/usr/bin/env pwsh
# Scripts/ga-status.ps1
# Show blue/green slot status dashboard

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

. "$PSScriptRoot\lib\SlotState.ps1"

$state = Get-SlotState

Write-Host "`n=== Blue/Green Status ===" -ForegroundColor Cyan

if (-not $state) {
    Write-Host "  Not initialized. Run ga-bootstrap.ps1" -ForegroundColor Yellow
    exit 0
}

# Slot info
$active = $state.activeSlot
$target = $state.buildTarget

Write-Host ""
foreach ($slot in @("blue", "green")) {
    $info = $state.slots.$slot
    $isActive = $slot -eq $active
    $marker = if ($isActive) { " [ACTIVE]" } else { " [build target]" }
    $color = if ($isActive) { "Green" } else { "Gray" }

    Write-Host "  $($slot.ToUpper())$marker" -ForegroundColor $color

    if ($info.builtAt) {
        $age = [math]::Round(((Get-Date) - [DateTime]::Parse($info.builtAt)).TotalHours, 1)
        Write-Host "    Built:  $($info.builtAt) (${age}h ago)" -ForegroundColor Gray
    } else {
        Write-Host "    Built:  never" -ForegroundColor DarkGray
    }

    Write-Host "    Commit: $(if ($info.commitHash) { $info.commitHash } else { 'unknown' })" -ForegroundColor Gray
    Write-Host "    Health: $(if ($null -ne $info.healthy) { $info.healthy } else { 'untested' })" -ForegroundColor Gray

    try {
        $build = Get-SlotBuild -Slot $slot
        Write-Host "    Build:  $($build.Framework), $($build.BuildId.Substring(0, 12))$(if (-not $build.Recorded) { ' (not recorded)' })" -ForegroundColor Gray
    } catch {
        Write-Host "    Build:  $($_.Exception.Message)" -ForegroundColor Yellow
    }
    Write-Host ""
}

# Junction status
$activePath = Get-ActiveBinPath
if (Test-Junction $activePath) {
    $junctionTarget = [string](Get-Item $activePath).Target
    Write-Host "  Junction: active -> $junctionTarget" -ForegroundColor Green
} else {
    Write-Host "  Junction: MISSING" -ForegroundColor Red
}

# Server status
try {
    $server = Assert-GaApiServer
    if ($server) {
        Write-Host "  Server:   Running (PID $($server.Id))" -ForegroundColor Green
    } else {
        Write-Host "  Server:   Not running" -ForegroundColor Yellow
    }
} catch {
    Write-Host "  Server:   $($_.Exception.Message)" -ForegroundColor Red
}

# Last swap
if ($state.lastSwap) {
    $swapAge = [math]::Round(((Get-Date) - [DateTime]::Parse($state.lastSwap)).TotalMinutes, 0)
    Write-Host "  Last swap: $($state.lastSwap) (${swapAge}m ago)" -ForegroundColor Gray
}

Write-Host ""
