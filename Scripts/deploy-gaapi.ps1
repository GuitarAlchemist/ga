#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Deploy GaApi as a production host on :5262 from a clean git ref.
.DESCRIPTION
    Production twin of the GaApi that the Aspire dev stack runs on :5232. It serves
    the public chat routes (/chatbot/*, /api/chatbot/*, /api/a2a/*), which moved there
    from the retired GaChatbot.Api (:5252, ADR-0005), so the tunnel never points at a
    dev process. It builds a git ref (default
    origin/main) in a dedicated detached worktree, publishes it to a release folder,
    switches the `current` junction to it, restarts the scheduled task that runs it and
    smoke-tests it with a real chat request. A failed smoke test switches back to the
    previous release.

    Layout under -DeployRoot (a worktree of this repository):
      .deploy/releases/<sha>/   one `dotnet publish` output per deployed commit
      .deploy/current           junction to the running release
      .deploy/work/             working directory of the host (see below)
      .deploy/run-gaapi.cmd     launcher run by the scheduled task (restarts on exit)
      .deploy/local-env.cmd     optional, operator-owned: `set` lines the launcher calls
                                before the first start (e.g. Ollama__ChatModel).
                                Never generated or overwritten; never put secrets in it.
      .deploy/logs/             stdout, stderr and restart logs (rotated at 10 MB, one old copy)

    GaApi writes caches and a SQLite file relative to its working directory, so it runs
    from .deploy/work, which survives releases and is outside the clean-worktree check.
    Its content root (appsettings.json, wwwroot) is the release folder.

    See docs/runbooks/gaapi-deploy.md.
.PARAMETER Ref
    Git ref to deploy. Fetched from origin first.
.PARAMETER DeployRoot
    Deploy worktree. Created on first use. Default: ga-deploy-gaapi next to the main checkout.
.PARAMETER TaskName
    Scheduled task that runs the launcher. Created or updated; see step 3.
.PARAMETER SmokePrompt
    Chat message sent to the new release.
.PARAMETER ExpectedAgent
    Agent that must answer -SmokePrompt.
.PARAMETER PublicProbe
    Also probe https://<PublicHost>/chatbot/ and /api/chatbot/status. Only meaningful once
    cloudflared routes those paths to this port.
.PARAMETER KeepReleases
    Number of release folders kept after a successful deploy.
.PARAMETER EmbeddingProvider
    onnx (default): GaApi embeds in process with the pinned ONNX models below, so the
    host needs no Ollama. ollama: the previous setup, embeddings through local Ollama
    (nomic-embed-text and bge-large must be pulled).
.PARAMETER OnnxModelsDir
    Folder holding bge-large-en-v1.5/ and nomic-embed-text-v1.5/ (each with vocab.txt
    and onnx/model.onnx). Default: .deploy/models, filled from Hugging Face at the pinned
    revisions on first use (about 1.9 GB).
#>

param(
    [string]$Ref = 'origin/main',
    [string]$DeployRoot = '',
    [string]$TaskName = 'GA-GaApi-5262',
    [int]$Port = 5262,
    [string]$SmokePrompt = 'which arpeggio fits Am F C G',
    [string]$ExpectedAgent = 'skill.improvisation',
    [string]$PublicHost = 'demos.guitaralchemist.com',
    [int]$StartupTimeoutSeconds = 180,
    [int]$KeepReleases = 3,
    [ValidateSet('onnx', 'ollama')]
    [string]$EmbeddingProvider = 'onnx',
    [string]$OnnxModelsDir = '',
    [switch]$PublicProbe
)

$ErrorActionPreference = 'Stop'
$repoRoot = (git -C $PSScriptRoot rev-parse --show-toplevel).Trim()
# The main checkout holds the gitignored OPTK index; worktrees do not.
$mainCheckout = Split-Path -Parent (git -C $repoRoot rev-parse --path-format=absolute --git-common-dir).Trim()
if (-not $DeployRoot) { $DeployRoot = Join-Path (Split-Path -Parent $mainCheckout) 'ga-deploy-gaapi' }
$deployDir = Join-Path $DeployRoot '.deploy'
$releasesDir = Join-Path $deployDir 'releases'
$currentLink = Join-Path $deployDir 'current'
$workDir = Join-Path $deployDir 'work'
$logDir = Join-Path $deployDir 'logs'
$launcher = Join-Path $deployDir 'run-gaapi.cmd'
$localBase = "http://localhost:$Port"
# Outside Development, GaApi answers 401 on the keyed /api/chatbot/* routes. The status probe and
# the JSON chat are anonymous in current builds; builds before the public page checked only that
# an X-Api-Key header was present, so the smoke test sends one to deploy such a ref too.
$smokeHeaders = @{ 'X-Api-Key' = 'deploy-gaapi-smoke' }
if (-not $OnnxModelsDir) { $OnnxModelsDir = Join-Path $deployDir 'models' }
# The launcher runs from .deploy\work, so a relative path given here would point elsewhere there.
$OnnxModelsDir = [System.IO.Path]::GetFullPath($OnnxModelsDir, (Get-Location).Path)

# ONNX embedders, pinned to the revisions .github/workflows/chatbot-eval.yml evaluates
# (parity with the Ollama models: cosine >= 0.99999). Default embedder: nomic, mean
# pooling; routing embedder: bge-large, CLS pooling (the router's thresholds below are
# calibrated on it).
$onnxModels = @(
    @{ Dir = 'nomic-embed-text-v1.5'; Repo = 'nomic-ai/nomic-embed-text-v1.5'; Rev = 'e9b6763023c676ca8431644204f50c2b100d9aab' }
    @{ Dir = 'bge-large-en-v1.5'; Repo = 'BAAI/bge-large-en-v1.5'; Rev = 'd4aa6901d3a41ba39fb536a557fa166f842b0e09' }
)

# Downloads the pinned files of each model that is missing or at another revision. Each
# file lands under a temporary name first, so an interrupted download is never used.
function Install-OnnxModels([string]$Root) {
    foreach ($model in $onnxModels) {
        $dir = Join-Path $Root $model.Dir
        $revFile = Join-Path $dir 'REVISION'
        $vocab = Join-Path $dir 'vocab.txt'
        $onnx = Join-Path $dir 'onnx\model.onnx'
        $current = if (Test-Path -LiteralPath $revFile) { (Get-Content -LiteralPath $revFile -Raw).Trim() } else { '' }
        if ($current -eq $model.Rev -and (Test-Path -LiteralPath $vocab) -and (Test-Path -LiteralPath $onnx)) {
            Write-Host "  ONNX: $($model.Dir) @ $($model.Rev.Substring(0, 8)) present"
            continue
        }
        Write-Host "  ONNX: downloading $($model.Repo) @ $($model.Rev.Substring(0, 8))"
        New-Item -ItemType Directory -Path (Join-Path $dir 'onnx') -Force | Out-Null
        foreach ($file in @(@{ Remote = 'vocab.txt'; Local = $vocab }, @{ Remote = 'onnx/model.onnx'; Local = $onnx })) {
            $part = "$($file.Local).part"
            Invoke-WebRequest -Uri "https://huggingface.co/$($model.Repo)/resolve/$($model.Rev)/$($file.Remote)" -OutFile $part -UseBasicParsing
            Move-Item -LiteralPath $part -Destination $file.Local -Force
        }
        Set-Content -LiteralPath $revFile -Value $model.Rev -Encoding ascii
    }
}

function Invoke-Git {
    git @args
    if ($LASTEXITCODE -ne 0) { throw "git $($args -join ' ') failed with exit code $LASTEXITCODE" }
}

function Get-CurrentRelease {
    $item = Get-Item -LiteralPath $currentLink -ErrorAction SilentlyContinue
    if ($item -and $item.LinkType -eq 'Junction') { return [string]$item.Target }
    return $null
}

function Set-CurrentRelease([string]$Target) {
    # rmdir removes the junction itself, never the release it points to.
    if (Test-Path -LiteralPath $currentLink) { cmd /c rmdir "$currentLink" | Out-Null }
    New-Item -ItemType Junction -Path $currentLink -Target $Target | Out-Null
}

function Stop-GaApi {
    Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    # A launcher loop that outlived its task would restart the host behind our back.
    Get-CimInstance Win32_Process -Filter "Name = 'cmd.exe' OR Name = 'conhost.exe'" |
        Where-Object { $_.CommandLine -and $_.CommandLine.Contains($launcher) } |
        ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    # Then stop whatever still listens on the port. Only this port: the dev GaApi on :5232
    # has the same process name and must never be touched.
    $owners = Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue |
        Select-Object -ExpandProperty OwningProcess -Unique
    foreach ($processId in $owners) {
        $process = Get-Process -Id $processId -ErrorAction SilentlyContinue
        if ($process -and $process.ProcessName -eq 'GaApi') {
            Write-Host "  Stopping GaApi (PID $processId, $($process.Path))"
            Stop-Process -Id $processId -Force
        }
        elseif ($process) {
            throw "Port $Port is held by $($process.ProcessName) (PID $processId), not GaApi; refusing to stop it."
        }
    }
    $deadline = (Get-Date).AddSeconds(15)
    while ((Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 500
    }
}

function Start-GaApi {
    Start-ScheduledTask -TaskName $TaskName
    $deadline = (Get-Date).AddSeconds($StartupTimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        try {
            return Invoke-RestMethod -Uri "$localBase/api/chatbot/status" -Headers $smokeHeaders -TimeoutSec 30
        }
        catch {
            Start-Sleep -Seconds 2
        }
    }
    throw "GaApi did not answer $localBase/api/chatbot/status within $StartupTimeoutSeconds s. See $logDir."
}

function Get-GaApiProbes {
    # The GET requests that prove a release at $BaseUrl healthy, each with the headers it
    # needs. Outside Development, GaApi answers 401 on /api/chatbot/* without an X-Api-Key
    # header, and only builds that ship the public page exempt that page's own calls. So
    # the status probe always carries the key and passes on either kind of build; the page
    # and the anonymous status call it makes are probed only when the build ships the page,
    # exactly as a browser on /chatbot/ sends them. Html marks a probe that must be a page.
    # Tests/Apps/GaApi.Tests/Deploy/DeployGaApiProbeTests.cs runs this function and replays
    # its probes against GaApi in Production; keep it self-contained at column 0.
    param([string]$BaseUrl, [bool]$HasChatbotPage, [hashtable]$KeyHeaders)
    $probes = @([pscustomobject]@{ Uri = "$BaseUrl/api/chatbot/status"; Headers = $KeyHeaders; Html = $false })
    if ($HasChatbotPage) {
        $probes += [pscustomobject]@{ Uri = "$BaseUrl/chatbot/"; Headers = @{}; Html = $true }
        $probes += [pscustomobject]@{ Uri = "$BaseUrl/chatbot/api/chatbot/status"; Headers = @{}; Html = $false }
    }
    return $probes
}

function Test-Probe($Probe) {
    try {
        $response = Invoke-WebRequest -Uri $Probe.Uri -Headers $Probe.Headers -UseBasicParsing -TimeoutSec 60
        if ($response.StatusCode -ne 200) { return "$($Probe.Uri): HTTP $($response.StatusCode)" }
        if ($Probe.Html -and $response.Headers['Content-Type'] -notmatch 'text/html') {
            return "$($Probe.Uri): Content-Type $($response.Headers['Content-Type'])"
        }
        return $null
    }
    catch {
        return "$($Probe.Uri): $($_.Exception.Message)"
    }
}

function Test-Release($Status, [string]$ReleaseDir) {
    $failures = @()
    if (-not $Status.isAvailable) { $failures += "status: isAvailable=false ($($Status.message))" }

    try {
        $body = @{ Message = $SmokePrompt } | ConvertTo-Json
        $chat = Invoke-RestMethod -Uri "$localBase/api/chatbot/chat" -Method Post -ContentType 'application/json' `
            -Headers $smokeHeaders -Body $body -TimeoutSec 180
        Write-Host "  Smoke: agent=$($chat.agentId) method=$($chat.routingMethod) elapsed=$($chat.elapsedMs)ms"
        if ([string]::IsNullOrWhiteSpace($chat.naturalLanguageAnswer)) { $failures += 'chat: empty answer' }
        if ($chat.agentId -ne $ExpectedAgent) { $failures += "chat: answered by '$($chat.agentId)', expected '$ExpectedAgent'" }
    }
    catch {
        $failures += "chat: $($_.Exception.Message)"
    }

    # The public chatbot page ships with GaApi from the commit that adds
    # wwwroot/chatbot/index.html.
    $hasPage = Test-Path -LiteralPath (Join-Path $ReleaseDir 'wwwroot\chatbot\index.html')
    if (-not $hasPage) { Write-Host '  Page: this build has no wwwroot/chatbot/index.html; skipping the /chatbot/ checks.' }

    $bases = @($localBase)
    if ($PublicProbe) { $bases += "https://$PublicHost" }
    foreach ($base in $bases) {
        foreach ($probe in Get-GaApiProbes -BaseUrl $base -HasChatbotPage $hasPage -KeyHeaders $smokeHeaders) {
            $failure = Test-Probe $probe
            if ($failure) { $failures += $failure } else { Write-Host "  Probe: $($probe.Uri) 200" }
        }
    }
    return $failures
}

# 1. Resolve the ref and prepare the clean deploy worktree.
Write-Host "Deploying $Ref to $DeployRoot" -ForegroundColor Cyan
Invoke-Git -C $repoRoot fetch origin --quiet
$sha = (git -C $repoRoot rev-parse --verify "$Ref^{commit}").Trim()
if ($LASTEXITCODE -ne 0) { throw "Cannot resolve $Ref" }
$shortSha = $sha.Substring(0, 8)

if (-not (Test-Path -LiteralPath $DeployRoot)) {
    Invoke-Git -C $repoRoot worktree add --detach $DeployRoot $sha
}
else {
    if (-not (Test-Path -LiteralPath (Join-Path $DeployRoot '.git') -PathType Leaf)) {
        throw "$DeployRoot exists but is not a git worktree."
    }
    # Untracked files count too: SDK projects compile any stray *.cs under the project
    # directory, so the binary would no longer match the ref. Only .deploy is ours.
    $dirty = git -C $DeployRoot status --porcelain -- . ':(exclude).deploy'
    if ($dirty) { throw "Deploy worktree has local changes or untracked files; it must match the ref exactly:`n$dirty" }
    Invoke-Git -C $DeployRoot checkout --detach --quiet $sha
}
Write-Host "  Commit: $(git -C $DeployRoot log -1 --format='%h %s')"

# 2. Publish to a release folder. The running release is untouched, so no file locks.
$release = Join-Path $releasesDir $shortSha
dotnet publish (Join-Path $DeployRoot 'Apps/ga-server/GaApi/GaApi.csproj') -c Release -o $release --nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

# 2b. ONNX embedders, before anything stops: a failed download leaves the old host serving.
if ($EmbeddingProvider -eq 'onnx') { Install-OnnxModels $OnnxModelsDir }

# 3. Launcher and scheduled task (idempotent). The launcher loops so a crash restarts
#    the host, and rotates each log past 10 MB (one old copy) before every start. The
#    task starts it at logon and again every 5 minutes in case the launcher itself
#    died; IgnoreNew makes a repetition a no-op while it runs.
#
#    Configuration outside Aspire (Aspire would inject ConnectionStrings__* and
#    services__*; none of them is needed by the chat path):
#    - Production: no appsettings.Development.json, no user secrets, no Swagger, and the
#      X-Api-Key gate on /api/chatbot/* (the public page's own calls are exempt in builds
#      that ship the page).
#    - Chat provider Claude with the Mistral cascade (Ollama is phased out; local-env.cmd
#      may still override it). Generation (query understanding, narration) goes through
#      the same chat client unless AI__Generate__Provider=ollama. MISTRAL_API_KEY comes
#      from the user environment.
#    - Embeddings in process from the pinned ONNX models (step 2b): nomic for the default
#      embedder, bge-large for routing. -EmbeddingProvider ollama keeps the old Ollama
#      embedders instead. The routing pair is also in
#      Apps/ga-server/GaApi/appsettings.Production.json. MinConfidence=0.64 is calibrated
#      for bge-large; the two settings
#      only make sense together. AmbiguousBelow=0.75 with MinMargin=0.03 is calibrated on
#      the same embedder: a skill scoring under 0.75 must lead the runner-up by 0.03, or a
#      free-form question goes to the agent path.
#    - OPTIC-K voicing search reads the index in the main checkout, read-only. With it,
#      voicing search needs no warmup, so the startup indexer (which embeds every voicing)
#      stays off.
#    - Governance:DemerzelRoot pins governance state under .deploy/work. Unset, GaApi
#      falls back to the main checkout's governance/demerzel and writes signals there.
#    - Proxy:PublicHost makes the session cookie Secure behind the tunnel; GaApi's
#      appsettings.json does not set it. Never set it blank.
#    - No MongoDB or Redis: GaApi starts without them, Redis is skipped when unset.
New-Item -ItemType Directory -Path $logDir, $workDir, (Join-Path $workDir 'governance\demerzel') -Force | Out-Null
$opticIndex = Join-Path $mainCheckout 'state\voicings\optick.index'
$indexLine = if (Test-Path -LiteralPath $opticIndex) { "set VoicingSearch__OpticIndexPath=$opticIndex" } else { 'rem optick.index not found; voicing search is unavailable (startup indexing is off)' }
$embeddingLines = if ($EmbeddingProvider -eq 'onnx') {
    @(
        'set AI__EmbeddingProvider=onnx'
        "set AI__Embedding__Default__OnnxDir=$(Join-Path $OnnxModelsDir 'nomic-embed-text-v1.5')"
        'set AI__Embedding__Default__Pooling=mean'
        'set AI__Embedding__Default__Model=nomic-embed-text'
        "set AI__Embedding__Routing__OnnxDir=$(Join-Path $OnnxModelsDir 'bge-large-en-v1.5')"
        'set AI__Embedding__Routing__Pooling=cls'
    ) -join "`r`n"
} else { 'rem Embeddings through local Ollama (-EmbeddingProvider ollama)' }
@"
@echo off
rem Generated by Scripts/deploy-gaapi.ps1. Rerun the script instead of editing this file.
set ASPNETCORE_ENVIRONMENT=Production
set ASPNETCORE_URLS=$localBase
set AI__ChatProvider=claude
set AI__CascadeProvider=mistral
$embeddingLines
set AI__Embedding__Routing__Model=bge-large
set AI__Routing__MinConfidence=0.64
set AI__Routing__AmbiguousBelow=0.75
set AI__Routing__MinMargin=0.03
$indexLine
set VoicingSearch__EnableIndexing=false
set Governance__DemerzelRoot=$workDir\governance\demerzel
set Proxy__PublicHost=$PublicHost
if exist "$deployDir\local-env.cmd" call "$deployDir\local-env.cmd"
cd /d "$workDir"
:run
call :rotate "$logDir\gaapi.out.log"
call :rotate "$logDir\gaapi.err.log"
call :rotate "$logDir\restarts.log"
"$currentLink\GaApi.exe" --contentRoot "$currentLink" >> "$logDir\gaapi.out.log" 2>> "$logDir\gaapi.err.log"
echo %date% %time% GaApi exited with code %errorlevel%, restarting in 10 s >> "$logDir\restarts.log"
ping -n 11 127.0.0.1 > nul
goto run

:rotate
if exist "%~1" for %%F in ("%~1") do if %%~zF GTR 10485760 move /y "%~1" "%~1.1" > nul
exit /b
"@ | Set-Content -LiteralPath $launcher -Encoding ascii

$user = "$env:USERDOMAIN\$env:USERNAME"
$taskAction = New-ScheduledTaskAction -Execute 'conhost.exe' -Argument "--headless cmd.exe /c `"$launcher`""
$taskTriggers = @(
    New-ScheduledTaskTrigger -AtLogOn -User $user
    New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(5) -RepetitionInterval (New-TimeSpan -Minutes 5)
)
$taskSettings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew `
    -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1) -StartWhenAvailable `
    -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
$taskPrincipal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited

# Registered before anything stops, so a refused registration leaves the old host serving.
Register-ScheduledTask -TaskName $TaskName -Action $taskAction -Trigger $taskTriggers -Settings $taskSettings `
    -Principal $taskPrincipal -Description "GaApi (production) on :$Port, deployed by Scripts/deploy-gaapi.ps1" -Force | Out-Null

# 4. Switch releases and verify; roll back on failure.
$previous = Get-CurrentRelease
Stop-GaApi
Set-CurrentRelease $release

$failures = @()
try {
    $failures = @(Test-Release (Start-GaApi) $release)
}
catch {
    $failures = @($_.Exception.Message)
}

if ($failures.Count -gt 0) {
    Write-Host "Release $shortSha failed verification:" -ForegroundColor Red
    $failures | ForEach-Object { Write-Host "  - $_" -ForegroundColor Red }
    if ($previous -and $previous -ne $release) {
        Write-Host "Rolling back to $previous" -ForegroundColor Yellow
        Stop-GaApi
        Set-CurrentRelease $previous
        $null = Start-GaApi
    }
    else {
        Write-Host 'No previous release to roll back to; GaApi stays on the failed release.' -ForegroundColor Yellow
    }
    exit 1
}

# 5. Keep the newest releases, never the running or previous one.
Get-ChildItem -LiteralPath $releasesDir -Directory |
    Sort-Object LastWriteTime -Descending |
    Select-Object -Skip $KeepReleases |
    Where-Object { $_.FullName -ne $release -and $_.FullName -ne $previous } |
    Remove-Item -Recurse -Force

Write-Host "Deployed $shortSha; GaApi is serving on $localBase." -ForegroundColor Green
