#!/usr/bin/env pwsh
<#
.SYNOPSIS
  Deterministic architecture lint: unresolved ProjectReference targets and cycles.
.DESCRIPTION
  Static (no MSBuild evaluation). Parses *.csproj/*.fsproj via XML, so commented-out
  references are ignored. References whose element or parent ItemGroup has a Condition,
  or whose path contains '$(', are reported as "conditional" and not treated as failures.
  Exit 1 on unresolved unconditional references or cycles. Optional -Json writes a graph.
#>
param(
    [string]$Root = (Resolve-Path "$PSScriptRoot/..").Path,
    [string]$Json
)
$ErrorActionPreference = 'Stop'
$files = Get-ChildItem -Path $Root -Recurse -Include *.csproj, *.fsproj -File |
    Where-Object { $_.FullName -notmatch '[\\/](node_modules|bin|obj|\.git|ReactComponents)[\\/]' }
$graph = [ordered]@{}; $unresolved = @(); $conditional = @(); $count = 0
foreach ($f in ($files | Sort-Object FullName)) {
    $key = [IO.Path]::GetRelativePath($Root, $f.FullName).Replace('\', '/')
    $graph[$key] = @()
    try { [xml]$xml = Get-Content -Raw $f.FullName } catch { Write-Warning "Unparseable: $key"; continue }
    foreach ($pr in $xml.SelectNodes('//ProjectReference')) {
        $count++
        $inc = $pr.GetAttribute('Include')
        $cond = $pr.GetAttribute('Condition') + $pr.ParentNode.GetAttribute('Condition')
        if ($cond -or $inc -match '\$\(') { $conditional += "$key -> $inc"; continue }
        $target = [IO.Path]::GetFullPath((Join-Path $f.DirectoryName $inc.Replace('\', '/')))
        if (-not (Test-Path -LiteralPath $target)) { $unresolved += "$key -> $inc"; continue }
        $graph[$key] += [IO.Path]::GetRelativePath($Root, $target).Replace('\', '/')
    }
}
# Cycle detection (iterative DFS colouring)
$state = @{}; $cycles = @()
function Visit($n, $stack) {
    $state[$n] = 1
    foreach ($m in $graph[$n]) {
        if (-not $graph.Contains($m)) { continue }
        if ($state[$m] -eq 1) { $script:cycles += (($stack + $n + $m) -join ' -> ') }
        elseif (-not $state.ContainsKey($m)) { Visit $m ($stack + $n) }
    }
    $state[$n] = 2
}
foreach ($n in $graph.Keys) { if (-not $state.ContainsKey($n)) { Visit $n @() } }
"Projects: $($graph.Count)  ProjectReference elements: $count  conditional/skipped: $($conditional.Count)"
if ($Json) { $graph | ConvertTo-Json -Depth 4 | Set-Content $Json }
if ($unresolved) { "UNRESOLVED:"; $unresolved | ForEach-Object { "  $_" } }
if ($cycles) { "CYCLES:"; $cycles | ForEach-Object { "  $_" } }
if ($unresolved -or $cycles) { exit 1 }
"OK: no unresolved unconditional references, no cycles."
