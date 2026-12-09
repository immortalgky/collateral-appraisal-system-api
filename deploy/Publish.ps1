#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Build the deployable artifact bundle (backend + frontend + database tool).
    Cross-platform: runs on macOS or Windows under PowerShell 7 (pwsh).
    Uses only dotnet / npm / Copy-Item / Compress-Archive — no robocopy.

.DESCRIPTION
    Produces  <OutDir>/CAS-<Version>.zip  containing:
        api/        framework-dependent publish of Bootstrapper/Api
        web/        Vite production build of the frontend repo
        db/         plain .sql deployment scripts for the DBA (no exe needed)
        database/   publish of the DbUp migration tool (Database.csproj) — the
                    optional fallback; omit with -SkipDbTool
        tools/      CasSecretTool — run on the app server to encrypt config
                    secrets (produces ENC:v1: values for appsettings.Production.json)
        version.json  which commits this build came from (BE + FE sha, build time)
        DEPLOY-NOTES.md  what to do at deploy: changed migrations/scripts/config files plus the
                    "## Deploy notes" of every PR since the last PRD tag (release versions only;
                    see -DeployNotesSince)

    Framework-dependent publish is portable: build on macOS, run on the Windows
    server (which needs the ASP.NET Core 9 Hosting Bundle installed).

.EXAMPLE
    pwsh deploy/Publish.ps1
    pwsh deploy/Publish.ps1 -Version 2026.06.24-1 -FrontendRepo ../collateral-appraisal-system-app
    pwsh deploy/Publish.ps1 -FrontendMode uat1        # build the SPA against .env.uat1
#>
[CmdletBinding()]
param(
    # Default: `git describe --tags --always --dirty` of this repo (v6.2.0 on a tag, v6.2.0-14-g1a2b3c4 past it,
    # -dirty with uncommitted changes); a timestamp only if git fails.
    [string]$Version,
    [string]$FrontendRepo = '../collateral-appraisal-system-app',
    [string]$OutDir       = './dist-artifacts',
    [string]$Configuration = 'Release',
    # Vite mode -> which .env.<mode> file supplies VITE_API_URL. The SPA bakes the
    # API URL in at BUILD time, so this must match the target environment.
    [string]$FrontendMode = 'production',
    [switch]$SkipDbScripts,
    # The API's public base URL (the environment's AppBaseUrl). The `spa` OAuth client's sign-in callbacks
    # are registered against it by a one-time DB script. Defaults to VITE_API_URL of .env.<FrontendMode>,
    # which is the same public API address.
    [string]$ApiBaseUrl,
    [switch]$SkipDbTool,
    # Target RID for the .NET outputs. Framework-dependent either way (the server
    # supplies the runtime), but naming the RID makes the build emit the WINDOWS
    # apphosts — Api.exe, Database.exe, CasSecretTool.exe — instead of a host for
    # whatever machine did the build. Building on macOS without this produces a
    # Mach-O binary with no .exe at all, and the CasSecretTool operator manual
    # tells the server operator to run `.\CasSecretTool.exe`.
    # Pass '' to publish portable (no apphost) instead.
    [string]$RuntimeIdentifier = 'win-x64',
    # Older ref for DEPLOY-NOTES.md. Default: the highest vX.Y.Z tag (no -rc) below $Version, i.e. the last
    # build that reached PRD. Release versions only.
    [string]$DeployNotesSince
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot   # deploy/ -> repo root
Set-Location $repoRoot

if (-not $Version) {
    $Version = git -C $repoRoot describe --tags --always --dirty 2>$null
    if ($LASTEXITCODE -ne 0 -or -not $Version) { $Version = Get-Date -Format 'yyyyMMdd-HHmmss' }
    $global:LASTEXITCODE = 0
}
if ($Version.Contains('+')) { throw "-Version must not contain '+' (it separates the label from the commit sha in InformationalVersion)." }

function Invoke-Step {
    param([string]$Name, [scriptblock]$Body)
    Write-Host "==> $Name" -ForegroundColor Cyan
    & $Body
    if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) { throw "$Name failed (exit $LASTEXITCODE)" }
}

# Display only: returns text saying which branch/commit a repo is built from, so a checkout left on
# the wrong branch is noticed. Never fails the build; untracked files are ignored on purpose.
# Captured once up front and re-printed at the end, so the final banner describes what was built.
function Get-SourceInfo {
    param([string]$Label, [string]$Path)
    $head = "  $Label  "
    $pad  = ' ' * $head.Length
    if ([string]::IsNullOrWhiteSpace($Path)) { return "$head(path not set)" }
    try {
        # Same (wildcard) Resolve-Path the frontend build uses, so we describe the folder that is built.
        $full = (Resolve-Path $Path -ErrorAction SilentlyContinue).ProviderPath
        if (-not $full) { return "$head$Path  (path not found)" }
        $commit = git -C $full log -1 --format='%h %s' 2>$null   # non-zero exit = not a repo
        if ($LASTEXITCODE -ne 0) { return "$head$full  (not a git repository)" }
        $branch = git -C $full branch --show-current 2>$null   # empty when detached
        $dirty  = @(git -C $full status --porcelain --untracked-files=no 2>$null).Count
        "$head$full"
        "$pad$(if ($branch) { $branch } else { 'detached' })  $commit"
        if ($dirty) { "${pad}uncommitted changes: $dirty files" }
    } catch {
        "$head$Path  (could not read repository info)"
    } finally { $global:LASTEXITCODE = 0 }   # don't let git's exit code trip Invoke-Step
}

# --- Frontend env check, first, so a bad -FrontendMode fails in seconds instead of after the backend build ---
# The SPA reads VITE_API_URL at BUILD time (src/config/index.ts), so the env file
# for the target environment must exist and carry the public API URL. A missing
# value silently falls back to http://localhost:3000/api and the deployed SPA
# cannot reach the backend — fail the build instead.
$feFull = (Resolve-Path $FrontendRepo -ErrorAction SilentlyContinue).Path
if (-not $feFull) { throw "Frontend repo '$FrontendRepo' not found. Pass -FrontendRepo <path>." }
$envFile = Join-Path $feFull ".env.$FrontendMode"
if (-not (Test-Path $envFile)) {
    $modes = @(Get-ChildItem -Path $feFull -Filter '.env.*' -File -Force | Where-Object Name -ne '.env.example' |
        ForEach-Object { $_.Name.Substring(5) } | Sort-Object) -join ', '
    throw "Missing $envFile. Create it on the build box with VITE_API_URL / VITE_APP_URL for the target environment (see .env.example), or pass -FrontendMode <name>. Available: $modes"
}
if (-not (Select-String -Path $envFile -Pattern '^\s*VITE_API_URL\s*=\s*\S' -Quiet)) {
    throw "VITE_API_URL is not set in $envFile — the SPA would fall back to http://localhost:3000/api."
}

$sourceInfo = @(Get-SourceInfo 'Backend ' $repoRoot) + @(Get-SourceInfo 'Frontend' $FrontendRepo)
Write-Host "==> Building from" -ForegroundColor Cyan
$sourceInfo | Write-Host

# Which commits this build came from: stamped into the Api assembly, the SPA build and version.json.
function Get-GitStamp {
    param([string]$Path)
    $describe = git -C $Path describe --tags --always --dirty 2>$null
    $sha      = git -C $Path rev-parse HEAD 2>$null
    $ok = $LASTEXITCODE -eq 0 -and $describe -and $sha
    $global:LASTEXITCODE = 0
    if ($ok) { @{ describe = $describe; sha = $sha } } else { @{ describe = 'unknown'; sha = 'unknown' } }
}
$apiStamp = Get-GitStamp $repoRoot
$webStamp = Get-GitStamp $feFull
Write-Host "  Version  $Version  (api $($apiStamp.describe), web $($webStamp.describe))"

# --- Release port check: every fix on release/vX.Y should already be in main ---
# Only for release versions (v6.1.0, v6.1.0-rc9). Timestamp dev builds skip it. It WARNS and never blocks, so
# an exception case can still build; the banner is printed again in the final summary.
function Write-PortBanner {
    param([string[]]$Lines)
    Write-Host ''
    Write-Host '################ RELEASE PORT CHECK WARNING ################' -ForegroundColor Red
    $Lines | ForEach-Object { Write-Host $_ -ForegroundColor Yellow }
    Write-Host '#############################################################' -ForegroundColor Red
    Write-Host ''
}
$portWarning = @()
if ($Version -match '^v(\d+)\.(\d+)\.\d+(-rc\d+)?$') {
    $releaseRef = "origin/release/v$($Matches[1]).$($Matches[2])"
    Write-Host "==> Release port check ($releaseRef, backend + frontend)" -ForegroundColor Cyan
    try {
        $unported = @()
        foreach ($repo in @($repoRoot, $FrontendRepo)) {
            $repoFull = (Resolve-Path $repo -ErrorAction SilentlyContinue).ProviderPath
            if (-not $repoFull) { throw "repo path '$repo' not found" }
            $json = & "$PSScriptRoot/Test-ReleasePorts.ps1" -RepoPath $repoFull -Branch $releaseRef -Fetch -AsJson
            if ($LASTEXITCODE -gt 1) { throw "the checker could not run for $repoFull (see the error above)" }
            $unported += @($json | ConvertFrom-Json)
        }
        if ($unported.Count) {
            $portWarning = @("$($unported.Count) commit(s) on $releaseRef have not reached main:") +
                @($unported | ForEach-Object { "  $($_.Repo) $($_.Branch) $($_.ShortSha) $($_.Author) $($_.Date) $($_.Subject)" }) +
                "Port each: 'git cherry-pick -x <sha>' on a branch off origin/main, then PR it to main." +
                "Must not go to main? Next time put a 'No-Port: <reason>' line in the squash-merge message." +
                "Already merged? A main commit with '(cherry picked from commit <full sha>)' + the reason clears it." +
                "An intentional exception can still be built: this is only a warning."
        }
    } catch {
        $portWarning = @("The port check could not run: $($_.Exception.Message)", "Building anyway - verify by hand that $releaseRef is fully ported to main.")
    }
    $global:LASTEXITCODE = 0   # the checker's exit code must not trip Invoke-Step
    if ($portWarning) { Write-PortBanner $portWarning }
} else {
    Write-Host "==> Release port check skipped (version '$Version' is not vX.Y.Z[-rcN])" -ForegroundColor DarkGray
}

$stage = Join-Path $OutDir $Version
$apiOut = Join-Path $stage 'api'
$dbOut  = Join-Path $stage 'database'
$webOut = Join-Path $stage 'web'

if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Path $stage -Force | Out-Null

# --- Deploy notes: what must be done at deploy, harvested from git + PR bodies -> DEPLOY-NOTES.md ---
# Release versions only. Warn-only like the port check: a failure never blocks the build.
# A non-rc tag means "reached PRD", so the base is the highest such tag below this version.
function Get-DefaultNotesBase {
    param([string]$Repo, [string]$Version)
    $cur = [version]($Version -replace '^v(\d+\.\d+\.\d+).*$', '$1')
    git -C $Repo tag --list 'v*' | Where-Object { $_ -match '^v\d+\.\d+\.\d+$' -and [version]$_.Substring(1) -lt $cur } |
        Sort-Object { [version]$_.Substring(1) } | Select-Object -Last 1
}
if ($Version -match '^v(\d+)\.(\d+)\.\d+(-rc\d+)?$') {
    $notes = @()
    foreach ($repo in @($repoRoot, $FrontendRepo)) {
        try {
            $repoFull = (Resolve-Path $repo -ErrorAction SilentlyContinue).ProviderPath
            if (-not $repoFull) { throw "repo path '$repo' not found" }
            $since = if ($DeployNotesSince) { $DeployNotesSince } else { Get-DefaultNotesBase $repoFull $Version }
            if (-not $since) { throw "no earlier vX.Y.Z tag in $repoFull; pass -DeployNotesSince" }
            Write-Host "==> Deploy notes ($since..HEAD, $repoFull)" -ForegroundColor Cyan
            $global:LASTEXITCODE = 0
            $notes += @(& "$PSScriptRoot/Get-DeployNotes.ps1" -RepoPath $repoFull -From $since -To HEAD) + ''
            if ($LASTEXITCODE -ne 0) { throw "Get-DeployNotes.ps1 failed for $repoFull (see the error above)" }
        } catch {
            Write-Warning "Deploy notes for '$repo' could not be generated: $($_.Exception.Message)"
            $notes += "# Deploy notes: $repo", '', "Could not be generated: $($_.Exception.Message)", ''
        }
    }
    $global:LASTEXITCODE = 0   # the script's exit code must not trip Invoke-Step
    $notesFile = Join-Path $stage 'DEPLOY-NOTES.md'
    Set-Content -Path $notesFile -Value $notes -Encoding utf8
    Write-Host "==> Deploy notes written to $notesFile (read it before deploying)" -ForegroundColor Cyan
} else {
    Write-Host "==> Deploy notes skipped (version '$Version' is not vX.Y.Z[-rcN])" -ForegroundColor DarkGray
}

# Framework-dependent, but RID-qualified so the Windows apphosts (*.exe) are
# emitted regardless of which OS built the bundle. --self-contained false keeps
# the runtime off the artifact — the server's ASP.NET Core 9 Hosting Bundle
# supplies it.
$ridArgs = @()
if ($RuntimeIdentifier) { $ridArgs = @('-r', $RuntimeIdentifier, '--self-contained', 'false') }
Write-Host "==> Runtime identifier: $(if ($RuntimeIdentifier) { $RuntimeIdentifier } else { '(portable, no .exe)' })" -ForegroundColor DarkGray

# --- Backend -------------------------------------------------------------
Invoke-Step "Publish backend (Api)" {
    # InformationalVersion = <label>+<full sha>, read by /health/details. The SDK must not append its own +sha.
    # Do NOT pass -p:Version: it is global, so it would change AssemblyVersion of every referenced project, and
    # outbox rows store AssemblyQualifiedName (Version=...), so they would stop resolving after a rollback.
    $verArgs = @("-p:InformationalVersion=$Version+$($apiStamp.sha)", '-p:IncludeSourceRevisionInInformationalVersion=false')
    dotnet publish Bootstrapper/Api/Api.csproj -c $Configuration -o $apiOut @ridArgs @verArgs --nologo
}

# --- Database tool (DbUp: EF migrations + views/procs) -------------------
if ($SkipDbTool) {
    Write-Host "==> Publish database tool (skipped)" -ForegroundColor Yellow
} else {
    Invoke-Step "Publish database tool" {
        dotnet publish Database/Database.csproj -c $Configuration -o $dbOut @ridArgs --nologo
    }
}

# --- Secret encryption tool (run on the app server to produce ENC:v1: values) --
# The operator manual (docs/deployment/cas-secret-tool-manual.md) tells the server
# operator to run `.\CasSecretTool.exe`, so the .exe MUST be in the bundle.
Invoke-Step "Publish secret tool (CasSecretTool)" {
    dotnet publish tools/CasSecretTool/CasSecretTool.csproj -c $Configuration -o (Join-Path $stage 'tools') @ridArgs --nologo
}

# --- Database SQL scripts (what the DBA actually runs) -------------------
if ($SkipDbScripts) {
    Write-Host "==> Generate database SQL scripts (skipped)" -ForegroundColor Yellow
} else {
    if (-not $ApiBaseUrl) {
        $feEnv = Join-Path $FrontendRepo ".env.$FrontendMode"
        $m = if (Test-Path $feEnv) { Select-String -Path $feEnv -Pattern '^\s*VITE_API_URL\s*=\s*(\S+)' | Select-Object -First 1 }
        if ($m) {
            # .env values may be quoted and may carry a path; the DB scripts need only scheme://host[:port].
            $raw = $m.Matches[0].Groups[1].Value.Trim('"', "'")
            $uri = $null
            if (-not [Uri]::TryCreate($raw, [UriKind]::Absolute, [ref]$uri) -or $uri.Scheme -notin 'http', 'https') {
                throw "VITE_API_URL in $feEnv is '$raw', which is not an absolute http(s) URL. Fix it or pass -ApiBaseUrl."
            }
            $ApiBaseUrl = $uri.GetLeftPart('Authority')
        }
    }
    Invoke-Step "Generate database SQL scripts" {
        & "$PSScriptRoot/New-DbDeploymentScripts.ps1" -Version $Version -OutDir (Join-Path $stage 'db') -ApiBaseUrl $ApiBaseUrl
    }
}

# --- Rollback SQL (run by hand, never by the bundle) ----------------------
# Kept at the artifact root, NOT under db\, so Invoke-SqlDeploy.ps1 can never pick it up.
$rollbackSrc = Join-Path $PSScriptRoot 'rollback'
if (Test-Path $rollbackSrc) {
    Copy-Item $rollbackSrc (Join-Path $stage 'rollback') -Recurse
}

# --- Frontend ------------------------------------------------------------
# (.env.<FrontendMode> was validated at the top of the script.)
Invoke-Step "Build frontend (Vite, mode=$FrontendMode)" {
    $oldVer, $oldSha = $env:VITE_APP_VERSION, $env:VITE_GIT_SHA
    Push-Location $feFull
    try {
        # The repo enforces pnpm (package.json preinstall: only-allow pnpm).
        pnpm install --frozen-lockfile
        pnpm exec tsc -b                            # same type-check gate as `pnpm build`
        # Stamp the build for vite only; restored in finally so they do not leak into later steps.
        $env:VITE_APP_VERSION = $Version
        $env:VITE_GIT_SHA     = $webStamp.sha
        pnpm exec vite build --mode $FrontendMode   # --mode selects .env.<mode>
    } finally {
        $env:VITE_APP_VERSION, $env:VITE_GIT_SHA = $oldVer, $oldSha
        Pop-Location
    }
}
$feDist = Join-Path $feFull 'dist'
if (-not (Test-Path $feDist)) { throw "Frontend build produced no dist/ at $feDist" }
if (-not (Test-Path (Join-Path $feDist 'web.config'))) {
    Write-Warning "dist/web.config missing — the IIS SPA-fallback rewrite will not be deployed."
}
Copy-Item $feDist $webOut -Recurse

# --- Strip config that must NEVER ship (server owns its own copy) --------
# appsettings.Production.json is generated on the server from the template.
# (appsettings.json / web.config still ship as reference but are excluded
#  from the copy by Deploy-App.ps1, so server versions always win.)
Remove-Item (Join-Path $apiOut 'appsettings.Production.json') -ErrorAction SilentlyContinue

# --- version.json: which commits this zip was built from (local time + offset, never UTC) ---
[ordered]@{
    version = $Version
    api     = [ordered]@{ describe = $apiStamp.describe; sha = $apiStamp.sha }
    web     = [ordered]@{ describe = $webStamp.describe; sha = $webStamp.sha }
    builtAt = Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz'
} | ConvertTo-Json | Set-Content -Path (Join-Path $stage 'version.json') -Encoding utf8

# --- Bundle --------------------------------------------------------------
$zip = Join-Path $OutDir "CAS-$Version.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip -Force

Write-Host ""
Write-Host "Built $zip" -ForegroundColor Green
$sourceInfo | Write-Host
Write-Host "  contains: api/  web/  tools/  db/  version.json$(if (Test-Path (Join-Path $stage 'DEPLOY-NOTES.md')) { '  DEPLOY-NOTES.md' })$(if (Test-Path (Join-Path $stage 'rollback')) { '  rollback/' })$(if (-not $SkipDbTool) { '  database/' })   (version $Version)"
if ($portWarning) { Write-PortBanner $portWarning }
Write-Host ""
Write-Host "Next:"
Write-Host "  1. Copy this zip to C:\Deploy\temp on each app server and expand it."
Write-Host "  2. Give db\ to the DBA — run 00_CreateDatabase (against master), then 00_Prepare,"
Write-Host "     01_EF_01..11, 02, 03 in that order, with Invoke-SqlDeploy.ps1, sqlcmd or SSMS."
Write-Host "     Review 00_CreateDatabase.sql's DECLARE block first on a NEW environment."
Write-Host "     Then run 99_Verify.sql."
Write-Host "  3. Deploy-App.ps1 / Deploy-Web.ps1 on each node, one node at a time."
