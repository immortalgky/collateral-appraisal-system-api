#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Prints, as Markdown, what someone must do when deploying the changes between two git refs.

.DESCRIPTION
    Part A - deploy-relevant files that changed (EF migrations, one-time data scripts, views/procs,
             appsettings, web.config, .env files), found with `git diff` between the two refs.
    Part B - the `## Deploy notes` section of every PR merged in the range (squash-merge subjects
             ending in "(#123)"), read with `gh`. PRs without the section are listed so a forgotten
             one is visible. If gh is missing or not signed in, only Part A is printed.

    PR bodies are untrusted text: they are only copied into the Markdown, never executed.
    Exit code: 0 = done, 2 = the check itself failed (bad ref, not a repo, ...).

.PARAMETER RepoPath  Repo to read. Default: the repo containing this script.
.PARAMETER From      Older ref (usually the last release tag that reached PRD).
.PARAMETER To        Newer ref. Default: HEAD.

.EXAMPLE
    pwsh deploy/Get-DeployNotes.ps1 -From v6.0.1 -To v6.2.0
    pwsh deploy/Get-DeployNotes.ps1 -RepoPath ../collateral-appraisal-system-app -From v6.0.1
#>
[CmdletBinding()]
param(
    [string]$RepoPath = (Split-Path -Parent $PSScriptRoot),   # deploy/ -> repo root
    [Parameter(Mandatory)][string]$From,
    [string]$To = 'HEAD'
)

$ErrorActionPreference = 'Stop'

# One row per group; first match wins. Paths are repo-relative with '/'.
$groups = @(
    @{ Title = 'EF migrations';                  Pattern = '(^|/)Migrations/\d{14}_[^/]+(?<!\.Designer)\.cs$'
       Hint  = 'Schema changes. The DBA runs the generated db/ bundle; check each one is additive.' }
    @{ Title = 'One-time data scripts (Database/Migration/Scripts)'; Pattern = '^Database/Migration/Scripts/'
       Hint  = 'Read each one: it may delete or overwrite data.' }
    @{ Title = 'Views, procedures, maintenance scripts (Database/Scripts)'; Pattern = '^Database/Scripts/'
       Hint  = 'Re-applied by the migrate tool / DBA bundle.' }
    @{ Title = 'appsettings';                    Pattern = '(^|/)appsettings[^/]*$'
       Hint  = 'New or renamed keys may need adding to the PRD template / server file.' }
    @{ Title = 'web.config';                     Pattern = '(^|/)web\.config$'
       Hint  = 'IIS settings; the server may keep its own copy.' }
    @{ Title = 'Environment files (.env*)';      Pattern = '(^|/)\.env[^/]*$'
       Hint  = 'Build-time values; check the build box has the new keys.' }
)

function Invoke-Git {
    $out = & git -C $RepoPath -c core.quotepath=false @args
    if ($LASTEXITCODE -ne 0) { throw "git $($args -join ' ') failed in $RepoPath (exit $LASTEXITCODE)" }
    $out
}

function Get-PrDeployNote {   # $null = no usable section; '' = section says None; else the text
    param([string]$Body)
    $b = ($Body -replace "`r`n?", "`n")
    $m = [regex]::Match($b, '(?ims)^##[ \t]+Deploy notes[ \t]*$(.*?)(?=^##[ \t]|\z)')
    if (-not $m.Success) { return $null }
    $t = ([regex]::Replace($m.Groups[1].Value, '(?s)<!--.*?-->', '')).Trim()
    if (-not $t) { return $null }
    $bare = $t -replace '^[\s\-\*_`>.]+|[\s\-\*_`.]+$', ''
    if ($bare -eq '' -or $bare -match '^(none|n/?a|ไม่มี)$') { return '' }
    $t
}

function Get-DeployNotes {
    $md = [System.Collections.Generic.List[string]]::new()
    $shaFrom = @(Invoke-Git rev-parse --verify --quiet --short "$From^{commit}")[0]
    $shaTo   = @(Invoke-Git rev-parse --verify --quiet --short "$To^{commit}")[0]
    $url  = @(Invoke-Git remote get-url origin)[0]
    $repo = (($url -replace '\.git$', '').TrimEnd('/') -split '[/:]')[-1]

    $md.Add("# Deploy notes: $repo")
    $md.Add('')
    $md.Add("``$From..$To`` ($shaFrom..$shaTo)")
    $md.Add('')

    # --- Part A: files -------------------------------------------------------
    $md.Add('## Files that need attention')
    $md.Add('')
    $changes = foreach ($l in @(Invoke-Git diff --name-status --diff-filter=AMDR $From $To)) {
        $p = $l -split "`t"   # 'M<TAB>path', 'R087<TAB>old<TAB>new'
        [pscustomobject]@{ Status = $p[0].Substring(0, 1); Path = $p[-1]; Old = $(if ($p[0] -like 'R*') { $p[1] }) }
    }
    $any = $false
    foreach ($g in $groups) {
        $hit = @($changes | Where-Object { $_.Path -match $g.Pattern })
        if (-not $hit) { continue }
        $any = $true
        $md.Add("### $($g.Title) ($($hit.Count))")
        $md.Add("_$($g.Hint)_")
        $md.Add('')
        foreach ($h in $hit) {
            $tag = switch ($h.Status) { 'A' { '' } 'M' { ' (modified)' } 'D' { ' (deleted)' } 'R' { " (renamed from ``$($h.Old)``)" } }
            $md.Add("- ``$($h.Path)``$tag")
        }
        $md.Add('')
    }
    if (-not $any) { $md.Add('None of the watched files changed.'); $md.Add('') }

    # --- Part B: PR bodies ---------------------------------------------------
    $md.Add('## Deploy notes from PRs')
    $md.Add('')
    $skip = $null
    if (-not (Get-Command gh -ErrorAction SilentlyContinue)) { $skip = 'gh is not installed' }
    else {
        & gh auth status *> $null
        if ($LASTEXITCODE -ne 0) { $skip = 'gh is not signed in (run gh auth login)' }
    }
    $slug = if ($url -match 'github\.com[:/]([^/]+/[^/]+?)(\.git)?/?$') { $Matches[1] }
    if (-not $skip -and -not $slug) { $skip = "origin '$url' is not a GitHub remote" }
    if ($skip) {
        $md.Add("Skipped: $skip. Read the PR descriptions by hand.")
        return $md
    }

    $prs = [ordered]@{}; $noPr = @()
    foreach ($l in @(Invoke-Git log --no-merges "--format=%h%x1f%s" "$From..$To")) {
        $sha, $subj = $l -split [char]0x1f, 2
        if ($subj -match '\(#(\d+)\)\s*$') { $prs[$Matches[1]] = $true } else { $noPr += "- ``$sha`` $subj" }
    }

    $withNotes = @(); $missing = @(); $unreadable = @(); $noneCount = 0
    foreach ($n in $prs.Keys) {
        $json = & gh pr view $n --repo $slug --json number,title,url,body 2>$null
        if ($LASTEXITCODE -ne 0) { $unreadable += "- #$n"; continue }
        $pr = $json | ConvertFrom-Json
        $note = Get-PrDeployNote $pr.body
        if ($null -eq $note) { $missing += "- #$n $($pr.title) ($($pr.url))" }
        elseif ($note -eq '') { $noneCount++ }
        else {
            $withNotes += "- #$n $($pr.title) ($($pr.url))"
            $withNotes += @($note -split "`n" | ForEach-Object { "    $_".TrimEnd() })
        }
    }

    if ($withNotes) { $md.AddRange([string[]]$withNotes) } else { $md.Add('None.') }
    $md.Add('')
    $md.Add('## PRs without deploy notes')
    $md.Add('')
    if ($missing) { $md.AddRange([string[]]$missing) } else { $md.Add('None.') }
    $md.Add('')
    $md.Add("$noneCount of $($prs.Count) PRs say None.")
    if ($unreadable) {
        $md.Add(''); $md.Add('## Numbers gh cannot open as a PR (probably issues)'); $md.Add('')
        $md.AddRange([string[]]$unreadable)
    }
    if ($noPr) {
        $md.Add(''); $md.Add('## Commits without a PR'); $md.Add('')
        $md.AddRange([string[]]$noPr)
    }
    $md
}

try {
    [Console]::OutputEncoding = [System.Text.Encoding]::UTF8   # PR titles / bodies may be Thai
} catch { }   # no console attached: keep the default

try {
    $out = Get-DeployNotes
} catch {
    [Console]::Error.WriteLine("Get-DeployNotes failed: $($_.Exception.Message)")
    exit 2
}
$out
exit 0
