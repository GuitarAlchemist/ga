#!/usr/bin/env pwsh
<#
.SYNOPSIS
  Static ProjectReference lint: malformed project XML, unresolved targets, cycles.
.DESCRIPTION
  STATIC graph only - no MSBuild evaluation. Parses *.csproj/*.fsproj as XML, so
  commented-out references are ignored by construction. Not seen by this lint:
  Directory.Build.props/targets imports, Update/Remove items, property-driven paths.
  Classification of each <ProjectReference Include=...>:
    resolved     unconditional, target file exists        -> graph edge
    unresolved   unconditional, target file missing       -> FAIL
    unevaluated  Condition on element/ancestor, '$(' or wildcard in Include
                 -> reported, never a failure (needs MSBuild to decide)
  Malformed project XML is a FAIL. Cycles among resolved edges (incl. self) FAIL.
  Exit 0 = clean, 1 = findings. -Json writes {graph, unevaluated, unresolved, malformed, cycles}.
#>
param(
    [string]$Root = (Resolve-Path "$PSScriptRoot/..").Path,
    [string]$Json
)
$ErrorActionPreference = 'Stop'
$Root = (Resolve-Path $Root).Path
$files = Get-ChildItem -Path $Root -Recurse -Include *.csproj, *.fsproj -File |
    Where-Object { $_.FullName -notmatch '[\\/](node_modules|bin|obj|\.git|ReactComponents)[\\/]' }
$graph = [ordered]@{}; $unresolved = @(); $unevaluated = @(); $malformed = @(); $count = 0
foreach ($f in ($files | Sort-Object FullName)) {
    $key = [IO.Path]::GetRelativePath($Root, $f.FullName).Replace('\', '/')
    $graph[$key] = @()
    try { $xml = [xml](Get-Content -Raw $f.FullName) } catch { $malformed += $key; continue }
    foreach ($pr in $xml.SelectNodes('//ProjectReference[@Include]')) {
        $count++
        $inc = $pr.GetAttribute('Include')
        $cond = $false
        for ($n = $pr; $n -is [Xml.XmlElement]; $n = $n.ParentNode) {
            if ($n.GetAttribute('Condition')) { $cond = $true; break }
        }
        if ($cond -or $inc -match '\$\(|[*?]') { $unevaluated += "$key -> $inc"; continue }
        $target = [IO.Path]::GetFullPath((Join-Path $f.DirectoryName $inc.Replace('\', '/')))
        if (-not (Test-Path -LiteralPath $target -PathType Leaf)) { $unresolved += "$key -> $inc"; continue }
        $graph[$key] += [IO.Path]::GetRelativePath($Root, $target).Replace('\', '/')
    }
}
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
"Projects: $($graph.Count)  ProjectReference elements: $count  unevaluated: $($unevaluated.Count)  (static graph, not MSBuild)"
if ($Json) {
    [ordered]@{ graph = $graph; unevaluated = $unevaluated; unresolved = $unresolved; malformed = $malformed; cycles = $cycles } |
        ConvertTo-Json -Depth 5 | Set-Content $Json
}
if ($unevaluated) { "UNEVALUATED (conditional/property/wildcard - not checked):"; $unevaluated | ForEach-Object { "  $_" } }
if ($malformed) { "MALFORMED XML:"; $malformed | ForEach-Object { "  $_" } }
if ($unresolved) { "UNRESOLVED:"; $unresolved | ForEach-Object { "  $_" } }
if ($cycles) { "CYCLES:"; $cycles | ForEach-Object { "  $_" } }
if ($unresolved -or $cycles -or $malformed) { exit 1 }
"OK: no malformed projects, no unresolved unconditional references, no cycles."
