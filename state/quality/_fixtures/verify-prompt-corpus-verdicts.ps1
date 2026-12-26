#!/usr/bin/env pwsh
# verify-prompt-corpus-verdicts.ps1 — asserts Scripts/run-prompt-corpus.ps1 keeps a wrong answer (FAIL),
# an outage (HOLD) and a missing measurement (NOT_MEASURED) apart, and publishes a pass rate only
# when every active prompt was measured.
#
# Runs the real script in a temp checkout against a stand-in `dotnet`. No build, no network.
#   pwsh state/quality/_fixtures/verify-prompt-corpus-verdicts.ps1
$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')
$tmp = Join-Path ([System.IO.Path]::GetTempPath()) "verify-corpus-$([guid]::NewGuid().ToString('N'))"
$script:fail = 0
function Check($name, $cond) {
    if ($cond) { Write-Host "  PASS  $name" -ForegroundColor Green }
    else { Write-Host "  FAIL  $name" -ForegroundColor Red; $script:fail++ }
}

# A function wins over the executable, so the script under test calls this one.
function global:dotnet {
    $failed = @($global:FakeResults | Where-Object verdict -ne 'PASS')
    if ($env:GA_CORPUS_RESULTS) {
        $global:FakeResults | ForEach-Object { $_ | ConvertTo-Json -Compress } | Set-Content $env:GA_CORPUS_RESULTS -Encoding UTF8
    }
    if ($global:FakeCrash) { 'error CS1002: ; expected'; $global:LASTEXITCODE = 1; return }
    if ($failed) { "  Prompts violating invariants ($($failed.Count)):"; $failed | ForEach-Object { "  - $($_.reason)" } }
    'Total tests: 1'
    if (-not $failed) { 'Test Run Successful' }
    $global:LASTEXITCODE = [int][bool]$failed
}

function Result($prompt, $verdict, $why) {
    [pscustomobject]@{ prompt = $prompt; category = 'c'; verdict = $verdict; reason = $(if ($why) { "[c] '$prompt' → $why" }) }
}

function Invoke-Corpus($results, [switch]$Crash, [switch]$Incomplete) {
    $global:FakeResults = $results; $global:FakeCrash = [bool]$Crash
    $env:GA_CORPUS_ENV_DEGRADED = if ($Incomplete) { '1' } else { '0' }
    Get-ChildItem (Join-Path $tmp 'state/quality/chatbot-qa') -Filter '*.json' -ErrorAction SilentlyContinue | Remove-Item
    & (Join-Path $tmp 'Scripts/run-prompt-corpus.ps1') -Snapshot -Json (Join-Path $tmp 'out.json') *>&1 | Out-Null
    $exit = $LASTEXITCODE
    $snap = Get-ChildItem (Join-Path $tmp 'state/quality/chatbot-qa') -Filter '*.json' -ErrorAction SilentlyContinue | Select-Object -First 1
    $lines = Get-ChildItem (Join-Path $tmp 'state/quality/chatbot-qa/verdicts') -Filter '*.jsonl' -ErrorAction SilentlyContinue | Select-Object -First 1
    [pscustomobject]@{
        exit = $exit
        snap = if ($snap) { Get-Content $snap.FullName -Raw | ConvertFrom-Json }
        json = Get-Content (Join-Path $tmp 'out.json') -Raw | ConvertFrom-Json
        rows = if ($lines) { @(Get-Content $lines.FullName | ForEach-Object { $_ | ConvertFrom-Json }) }
    }
}

try {
    $corpus = New-Item -ItemType Directory -Force (Join-Path $tmp 'Tests/Apps/GaApi.Tests/Corpus')
    New-Item -ItemType Directory -Force (Join-Path $tmp 'Scripts') | Out-Null
    Copy-Item (Join-Path $root 'Scripts/run-prompt-corpus.ps1') (Join-Path $tmp 'Scripts')
    @'
prompts:
  - prompt: "a"
    category: c
  - prompt: "b"      # comment
    category: c
  - prompt: "c"
    category: c
  - prompt: "later"
    category: c
    skip: true
    skip_reason: "not built"
'@ | Set-Content (Join-Path $corpus 'prompts.yaml')

    $ok = (Result a PASS), (Result b PASS)

    Write-Host 'every prompt right'
    $r = Invoke-Corpus ($ok + (Result c PASS))
    Check 'verdict PASS, 100 %, exit 0' ($r.snap.verdict -eq 'PASS' -and $r.snap.pass_pct -eq 100 -and $r.exit -eq 0)
    Check 'dashboard envelope says ok' ($r.snap.oracle_status -eq 'ok' -and $r.snap.metric_value -eq 1 -and $r.snap.summary)
    Check 'snapshot declares its cadence' ($r.snap.expected_every_hours -eq 24)
    Check 'skipped prompt is not in the total' ($r.snap.total_prompts -eq 3)

    Write-Host 'one wrong answer'
    $r = Invoke-Corpus ($ok + (Result c FAIL 'missing required substring: "Ionian"'))
    Check 'verdict FAIL, 66.67 %, not degraded' ($r.snap.verdict -eq 'FAIL' -and $r.snap.pass_pct -eq 66.67 -and $r.snap.degraded -eq $false)
    Check 'dashboard envelope says error' ($r.snap.oracle_status -eq 'error' -and $r.snap.metric_value -eq 0.6667)
    Check 'prompt row is FAIL with its reason' ($r.rows[2].status -eq 'FAIL' -and $r.rows[2].verdict -eq 'fail' -and $r.rows[2].reason -match 'Ionian')

    Write-Host 'backend unavailable'
    $r = Invoke-Corpus ($ok + (Result c HOLD "BACKEND_DEGRADED: routing method 'error-unavailable'"))
    Check 'verdict HOLD, no pass rate, exit 2' ($r.snap.verdict -eq 'HOLD' -and $null -eq $r.snap.pass_pct -and $r.exit -eq 2)
    Check 'dashboard envelope says warn, no value' ($r.snap.oracle_status -eq 'warn' -and $null -eq $r.snap.metric_value)
    Check 'reason is backend_unavailable' ($r.snap.degraded_reason -eq 'backend_unavailable' -and $r.snap.counts.HOLD -eq 1)
    Check 'prompt row is HOLD, unknown to older readers' ($r.rows[2].status -eq 'HOLD' -and $r.rows[2].verdict -eq 'unknown')
    Check '-Json gives no metric' ($r.json.oracle_status -eq 'backend_unavailable' -and $null -eq $r.json.metric_value)

    Write-Host 'wrong answer in an environment declared incomplete'
    $r = Invoke-Corpus ($ok + (Result c FAIL 'routed elsewhere')) -Incomplete
    Check 'verdict NOT_MEASURED, environment_incomplete' ($r.snap.verdict -eq 'NOT_MEASURED' -and $r.snap.degraded_reason -eq 'environment_incomplete' -and $null -eq $r.snap.pass_pct)

    Write-Host 'a prompt without a result'
    $r = Invoke-Corpus $ok
    Check 'verdict NOT_MEASURED, no pass rate' ($r.snap.verdict -eq 'NOT_MEASURED' -and $r.snap.counts.NOT_MEASURED -eq 1 -and $null -eq $r.snap.pass_pct)
    Check 'reason is runner_incomplete' ($r.snap.degraded_reason -eq 'runner_incomplete')

    Write-Host 'runner crashed'
    $r = Invoke-Corpus @() -Crash
    Check 'no snapshot, non-zero exit' ($null -eq $r.snap -and $r.exit -eq 1)

    Write-Host 'the real corpus'
    Copy-Item (Join-Path $root 'Tests/Apps/GaApi.Tests/Corpus/prompts.yaml') $corpus -Force
    $active = Select-String -Path (Join-Path $corpus 'prompts.yaml') -Pattern '^\s*- prompt:' | Measure-Object
    $skipped = Select-String -Path (Join-Path $corpus 'prompts.yaml') -Pattern '^\s+skip: true' | Measure-Object
    $r = Invoke-Corpus @(Result 'What is dorian' PASS)
    Check 'every active prompt is in the roster' ($r.snap.total_prompts -eq $active.Count - $skipped.Count)
    Check 'the one result is joined, the rest is NOT_MEASURED' ($r.snap.counts.PASS -eq 1 -and $r.snap.counts.NOT_MEASURED -eq $r.snap.total_prompts - 1)
}
finally {
    Remove-Item Function:\global:dotnet, Env:GA_CORPUS_ENV_DEGRADED -ErrorAction SilentlyContinue
    if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force }
}

if ($script:fail -gt 0) { Write-Host "prompt-corpus verdicts: $($script:fail) FAILED" -ForegroundColor Red; exit 1 }
Write-Host 'prompt-corpus verdicts: all checks passed' -ForegroundColor Green
