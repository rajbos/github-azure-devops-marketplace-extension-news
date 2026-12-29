# Reports the matrix jobs of a deploy run that get close to the 6-hour job limit in one GitHub issue.
param(
    [Parameter(Mandatory)] [string] $runId,
    [Parameter(Mandatory)] [string] $metricsPath,
    [string] $repository = $env:GITHUB_REPOSITORY,
    # half of the job limit
    [int] $maxMinutes = 180,
    # An action takes about 5 seconds when the GitHub API lookups are not available, so 4000 results need more
    # than 5 hours in that case. The run time alone does not show this: with the lookups it is only minutes.
    [int] $maxResults = 4000
)

$ErrorActionPreference = 'Stop'
$jobPattern = '^GatherCharacter \((.+)\)$'
$issueTitle = 'Matrix jobs of the deploy workflow are close to the job limit'

function Invoke-GitHubApi($path, $method = 'GET', $body) {
    if ($body) {
        $response = $body | ConvertTo-Json -Depth 5 | gh api --method $method $path --input -
    }
    else {
        $response = gh api --method $method $path
    }
    if ($LASTEXITCODE -ne 0) { throw "GitHub API call failed: $method $path" }
    # return the items of an array one by one
    ($response | Out-String | ConvertFrom-Json) | ForEach-Object { $_ }
}

# the results per matrix job, a cancelled job may not have them
$metrics = @{}
if (Test-Path $metricsPath) {
    foreach ($file in Get-ChildItem $metricsPath -Filter 'shard-metrics-*.json' -File -Recurse) {
        $metric = Get-Content $file.FullName -Raw | ConvertFrom-Json
        $metrics[$metric.query] = $metric
    }
}

$jobs = @()
$page = 1
do {
    $response = Invoke-GitHubApi "repos/$repository/actions/runs/$runId/jobs?per_page=100&page=$page"
    $jobs += $response.jobs
    $page++
} while ($response.jobs.Count -gt 0 -and $jobs.Count -lt $response.total_count)

$complete = $true
$shards = foreach ($job in $jobs) {
    if ($job.name -notmatch $jobPattern) { continue }
    $character = $Matches[1]
    $metric = $metrics[$character]
    if ($job.conclusion -ne 'success' -or -not $metric) { $complete = $false }

    $minutes = 0
    if ($job.started_at -and $job.completed_at) {
        $minutes = [math]::Max(0, [math]::Floor(([datetime]$job.completed_at - [datetime]$job.started_at).TotalMinutes))
    }
    $largest = if ($metric) {
        ($metric.searches.PSObject.Properties | Sort-Object { [int]$_.Value } -Descending | Select-Object -First 5 |
            ForEach-Object { "$($_.Name) ($($_.Value))" }) -join ', '
    }
    [pscustomobject]@{
        Character = $character
        Minutes   = $minutes
        Results   = if ($metric) { [int]$metric.results } else { $null }
        Largest   = $largest
        Url       = $job.html_url
        AtRisk    = $minutes -ge $maxMinutes -or ($metric -and $metric.results -ge $maxResults)
    }
}
$shards = @($shards)
if ($shards.Count -eq 0) {
    # not an error: the Build job can fail before the matrix starts
    Write-Host "Run [$runId] has no matrix jobs to check."
    return
}

$risks = @($shards | Where-Object AtRisk | Sort-Object Minutes, Results -Descending)
Write-Host "Checked [$($shards.Count)] matrix jobs of run [$runId]: [$($risks.Count)] close to the job limit, complete run: [$complete]"

$issue = Invoke-GitHubApi "repos/$repository/issues?state=open&creator=github-actions%5Bbot%5D&per_page=100" |
    Where-Object { $_.title -eq $issueTitle -and -not $_.pull_request } | Select-Object -First 1
$runLink = "[run $runId](https://github.com/$repository/actions/runs/$runId)"

if ($risks.Count -eq 0) {
    # a cancelled or failed job says nothing about its size, so only a complete run can close the issue
    if ($issue -and $complete) {
        Invoke-GitHubApi "repos/$repository/issues/$($issue.number)/comments" 'POST' @{ body = "No matrix job is close to the job limit anymore in $runLink." } | Out-Null
        Invoke-GitHubApi "repos/$repository/issues/$($issue.number)" 'PATCH' @{ state = 'closed'; state_reason = 'completed' } | Out-Null
        Write-Host "Closed issue [$($issue.number)]"
    }
    return
}

$rows = foreach ($risk in $risks) {
    $results = if ($null -eq $risk.Results) { 'unknown' } else { $risk.Results }
    "| [$($risk.Character)]($($risk.Url)) | $($risk.Minutes) | $results | $($risk.Largest) |"
}
$body = @"
GitHub cancels a matrix job after 360 minutes, and its results are then lost. These ``GatherCharacter`` jobs in $runLink ran for $maxMinutes minutes or more, or had $maxResults search results or more:

| Character | Minutes | Results | Largest searches |
| --- | ---: | ---: | --- |
$($rows -join "`n")

A job with many results can be fast, but it takes about 5 seconds per result when the GitHub API version lookups are not available.

To fix this, split the character into smaller searches in the ``character`` matrix of ``.github/workflows/deploy.yml``. This issue is updated after every deploy run, and closed after a complete run without such jobs.

<!-- characters: $(($risks.Character | Sort-Object) -join ',') -->
"@
if ($env:GITHUB_STEP_SUMMARY) { $body | Out-File $env:GITHUB_STEP_SUMMARY -Append }

if (-not $issue) {
    $created = Invoke-GitHubApi "repos/$repository/issues" 'POST' @{ title = $issueTitle; body = $body }
    Write-Host "Created issue [$($created.number)]"
    return
}

$known = if ($issue.body -match '<!-- characters: (.*?) -->') { $Matches[1] -split ',' } else { @() }
$added = @($risks.Character | Where-Object { $_ -notin $known } | Sort-Object)
Invoke-GitHubApi "repos/$repository/issues/$($issue.number)" 'PATCH' @{ body = $body } | Out-Null
if ($added.Count -gt 0) {
    # editing an issue does not notify anyone, a comment does
    Invoke-GitHubApi "repos/$repository/issues/$($issue.number)/comments" 'POST' @{ body = "Now also close to the job limit in ${runLink}: $($added -join ', ')" } | Out-Null
}
Write-Host "Updated issue [$($issue.number)]"
