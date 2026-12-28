#!/usr/bin/env pwsh
# Scripts/ga-rollback.ps1
# Emergency swap to the other slot

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

. "$PSScriptRoot\lib\SlotState.ps1"

$state = Get-SlotState
if (-not $state) {
    Write-Host "ERROR: No .slot-state.json found." -ForegroundColor Red
    exit 1
}

$current = Get-ActiveSlot
$target = Get-InactiveSlot

Write-Host "`n=== Emergency Rollback ===" -ForegroundColor Red
Write-Host "  Rolling back: $current -> $target"

try {
    $result = Switch-ActiveSlot
} catch {
    Write-Host "  NOT ROLLED BACK: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}

if ($result -eq "moved") {
    Write-Host "`n=== Rollback Complete ===" -ForegroundColor Green
    Write-Host "  Active: $target"
    exit 0
}
if ($result -eq "back") {
    Write-Host "`n=== NOT ROLLED BACK: $current serves again ===" -ForegroundColor Yellow
} else {
    Write-NoServer
}
exit 1
