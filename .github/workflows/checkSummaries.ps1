# Reports a deploy run in which all AI summaries failed in one GitHub issue.
param(
    [Parameter(Mandatory)] [string] $runId,
    [Parameter(Mandatory)] [string] $metricsPath,
    [string] $repository = $env:GITHUB_REPOSITORY
)

$ErrorActionPreference = 'Stop'
$issueTitle = 'All AI summaries failed in a deploy run'

. $PSScriptRoot/githubApi.ps1

if (-not (Test-Path $metricsPath)) {
    # not an error: there were no updates, or the job stopped before the posts were done
    Write-Host "Run [$runId] has no AI summary results to check."
    return
}
$metrics = Get-Content $metricsPath -Raw | ConvertFrom-Json
$failures = @($metrics.failures)
Write-Host "Run [$runId]: [$($metrics.generated)] AI summaries generated, [$($failures.Count)] failed"

if ($metrics.generated -eq 0 -and $failures.Count -eq 0) { return }

$issue = Invoke-GitHubApi "repos/$repository/issues?state=open&creator=github-actions%5Bbot%5D&per_page=100" |
    Where-Object { $_.title -eq $issueTitle -and -not $_.pull_request } | Select-Object -First 1
$runLink = "[run $runId](https://github.com/$repository/actions/runs/$runId)"

if ($metrics.generated -gt 0) {
    if ($issue) {
        Invoke-GitHubApi "repos/$repository/issues/$($issue.number)/comments" 'POST' @{ body = "$($metrics.generated) AI summaries were generated again in $runLink, $($failures.Count) failed." } | Out-Null
        Invoke-GitHubApi "repos/$repository/issues/$($issue.number)" 'PATCH' @{ state = 'closed'; state_reason = 'completed' } | Out-Null
        Write-Host "Closed issue [$($issue.number)]"
    }
    return
}

$reasons = $failures | Group-Object Reason | Sort-Object Count -Descending | ForEach-Object {
    "- $($_.Count)x $($_.Name -replace '\s+', ' ')"
}
$body = @"
All $($failures.Count) AI summaries failed in $runLink, so its posts were created without a summary:

$($reasons -join "`n")

The step summary of the ``PostNews`` job lists the repositories. This issue gets a comment for every next run in which all summaries fail, and is closed after a run that generates summaries again.
"@

if ($issue) {
    Invoke-GitHubApi "repos/$repository/issues/$($issue.number)/comments" 'POST' @{ body = $body } | Out-Null
    Write-Host "Added a comment to issue [$($issue.number)]"
}
else {
    $created = Invoke-GitHubApi "repos/$repository/issues" 'POST' @{ title = $issueTitle; body = $body }
    Write-Host "Created issue [$($created.number)]"
}
