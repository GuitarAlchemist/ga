<#
.SYNOPSIS
    Deletes the build outputs (bin/ and obj/ next to a project file) of this repository's idle
    linked worktrees, to free disk space. Sources, branches and commits are not touched; a
    `dotnet build` regenerates what it deletes.

.DESCRIPTION
    A worktree is idle when its git index has not changed for -IdleHours (a checkout, an add or a
    commit writes the index). The main checkout and the worktree running the script are always
    kept. A file locked by a running process (a GaApi host, a test run) is skipped, not forced.

    On 2026-12-01 about 180 worktrees under C:\tmp had filled the disk to 0.13 GB free; this
    cleanup freed about 167 GB in a few minutes.

.EXAMPLE
    pwsh Scripts/clean-worktree-builds.ps1 -WhatIf
    pwsh Scripts/clean-worktree-builds.ps1 -IdleHours 48 -Keep ga-main-host
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    # Hours since the worktree's index last changed.
    [int]$IdleHours = 24,
    # Worktree folder names to keep whatever their age.
    [string[]]$Keep = @()
)

$ErrorActionPreference = 'Stop'
$repo = (git rev-parse --show-toplevel).Trim()
$main = (git -C $repo worktree list --porcelain | Select-Object -First 1) -replace '^worktree\s+', ''
$here = $repo
$cutoff = (Get-Date).AddHours(-$IdleHours)

$worktrees = git -C $repo worktree list --porcelain |
    Where-Object { $_ -like 'worktree *' } |
    ForEach-Object { ($_ -replace '^worktree\s+', '').Trim() } |
    Where-Object { $_ -ne $main -and $_ -ne $here -and (Test-Path $_) }

$freedBytes = 0L
$cleaned = 0
foreach ($wt in $worktrees) {
    $name = Split-Path $wt -Leaf
    if ($Keep -contains $name) { continue }

    $gitFile = Join-Path $wt '.git'
    if (-not (Test-Path $gitFile -PathType Leaf)) { continue }
    $gitDir = ((Get-Content $gitFile -TotalCount 1) -replace '^gitdir:\s*', '').Trim()
    $index = Join-Path $gitDir 'index'
    $lastUse = if (Test-Path $index) { (Get-Item $index).LastWriteTime } else { (Get-Item $gitFile).LastWriteTime }
    if ($lastUse -gt $cutoff) { continue }

    # The project files git tracks name the folders that can hold build outputs; walking the whole
    # tree instead reads every node_modules and takes minutes per worktree.
    $outputs = @(git -C $wt ls-files '*.csproj' '*.fsproj' 2>$null |
            ForEach-Object { Split-Path (Join-Path $wt $_) -Parent } |
            Sort-Object -Unique |
            ForEach-Object { Join-Path $_ 'bin'; Join-Path $_ 'obj' } |
            Where-Object { Test-Path $_ -PathType Container } |
            ForEach-Object { Get-Item $_ })
    if (-not $outputs) { continue }

    $size = ($outputs | ForEach-Object {
            (Get-ChildItem $_.FullName -File -Recurse -Force -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum
        } | Measure-Object -Sum).Sum
    if ($PSCmdlet.ShouldProcess($wt, ("delete {0} bin/obj folders ({1:N1} GB), idle since {2:yyyy-MM-dd HH:mm}" -f $outputs.Count, ($size / 1GB), $lastUse))) {
        foreach ($dir in $outputs) {
            try { Remove-Item $dir.FullName -Recurse -Force -ErrorAction Stop } catch { Write-Verbose "skipped (in use): $($dir.FullName)" }
        }
        $cleaned++
    }
    $freedBytes += $size
}

$verb = if ($WhatIfPreference) { 'would free' } else { 'freed up to' }
"{0} worktree(s); {1} {2:N1} GB." -f $(if ($WhatIfPreference) { 'preview over idle' } else { $cleaned }), $verb, ($freedBytes / 1GB)
