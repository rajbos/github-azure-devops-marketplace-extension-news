# Runs checkMatrixSize.ps1 with a mocked gh command, so no network requests are made.
$ErrorActionPreference = 'Stop'
$scriptPath = Join-Path $PSScriptRoot '..' 'checkMatrixSize.ps1'
$metricsPath = Join-Path ([IO.Path]::GetTempPath()) "matrix-size-test-$([guid]::NewGuid())"
$originalSummary = $env:GITHUB_STEP_SUMMARY
$env:GITHUB_STEP_SUMMARY = ''
# one shared object: $script: variables would resolve to the scope of the script that calls the mock
$mock = @{}

function Assert($condition, $message) {
    if (-not $condition) { throw $message }
}

function gh {
    $stdin = @($input) -join "`n"
    $method = $args[2]
    $path = $args[3]
    $global:LASTEXITCODE = $mock.exitCode
    if ($method -ne 'GET') {
        $mock.writes += [pscustomobject]@{ Method = $method; Path = $path; Body = $stdin | ConvertFrom-Json }
        return '{"number": 7}'
    }
    if ($path -match '/jobs\?.*page=(\d+)$') {
        # two jobs per page, to cover the paging
        $items = @($mock.jobs | Select-Object -Skip (2 * ([int]$Matches[1] - 1)) -First 2)
        return @{ total_count = $mock.jobs.Count; jobs = $items } | ConvertTo-Json -Depth 5
    }
    if ($path -match '/issues\?') { return ConvertTo-Json -InputObject @($mock.issues) -Depth 5 }
    throw "Unexpected call: $method $path"
}

function New-Job($character, $minutes, $conclusion = 'success') {
    $start = [datetime]::new(2026, 1, 1, 0, 0, 0, [DateTimeKind]::Utc)
    @{
        name = "GatherCharacter ($character)"; conclusion = $conclusion; html_url = "https://example.test/$character"
        started_at = $start.ToString('o'); completed_at = $start.AddMinutes($minutes).ToString('o')
    }
}

function Invoke-Check($jobs, $results, $issues = @(), $exitCode = 0) {
    $mock.jobs = @(@{ name = 'Build'; conclusion = 'success' }) + $jobs
    $mock.issues = $issues
    $mock.exitCode = $exitCode
    $mock.writes = @()
    if (Test-Path $metricsPath) { Remove-Item -LiteralPath $metricsPath -Recurse -Force }
    New-Item $metricsPath -ItemType Directory | Out-Null
    foreach ($character in $results.Keys) {
        @{ query = $character; results = $results[$character]; searches = @{ "${character}a" = 1; "${character}b" = $results[$character] - 1 } } |
            ConvertTo-Json | Set-Content (Join-Path $metricsPath "shard-metrics-$character.json")
    }
    & $scriptPath -runId 42 -metricsPath $metricsPath -repository 'owner/repo' 6>$null
}

function New-Issue($characters, $title = 'Matrix jobs of the deploy workflow are close to the job limit') {
    @{ number = 7; title = $title; body = "text <!-- characters: $characters -->" }
}

try {
    Invoke-Check @((New-Job 'a' 179), (New-Job 'b' 2)) @{ a = 3999; b = 5 }
    Assert ($mock.writes.Count -eq 0) 'Jobs below the limits must not be reported.'

    Invoke-Check @((New-Job 'a' 5), (New-Job 'b' 2), (New-Job 'c' 180)) @{ a = 4000; b = 5; c = 10 }
    Assert ($mock.writes.Count -eq 1 -and $mock.writes[0].Method -eq 'POST' -and $mock.writes[0].Path -eq 'repos/owner/repo/issues') 'A new risk must create one issue.'
    $body = $mock.writes[0].Body.body
    Assert ($body -match '\| \[a\]\(https://example.test/a\) \| 5 \| 4000 \| ab \(3999\), aa \(1\) \|') 'Too many results must be reported with the largest searches.'
    Assert ($body -match '\| \[c\]\(https://example.test/c\) \| 180 \| 10 \|') 'A slow job on a later page must be reported.'
    Assert ($body -notmatch '\| \[b\]') 'A small job must not be reported.'
    Assert ($body -match '<!-- characters: a,c -->') 'The issue must keep the reported characters.'

    Invoke-Check @(, (New-Job 'a' 360 'cancelled')) @{}
    Assert ($mock.writes.Count -eq 1 -and $mock.writes[0].Body.body -match '\| 360 \| unknown \|') 'A job that hit the job limit has no results, but must be reported.'

    Invoke-Check @(, (New-Job 'a' 200)) @{ a = 10 } @((New-Issue 'a' 'Another issue'), (New-Issue 'a'))
    Assert ($mock.writes.Count -eq 1 -and $mock.writes[0].Method -eq 'PATCH' -and $mock.writes[0].Path -eq 'repos/owner/repo/issues/7') 'A known risk must only update the issue.'

    Invoke-Check @((New-Job 'a' 200), (New-Job 'b' 200)) @{ a = 10; b = 10 } @(, (New-Issue 'a'))
    Assert ($mock.writes.Count -eq 2 -and $mock.writes[1].Path -match '/comments$' -and $mock.writes[1].Body.body -match ': b$') 'An added risk must be commented.'

    Invoke-Check @((New-Job 'a' 5), (New-Job 'b' 5 'cancelled')) @{ a = 10 } @(, (New-Issue 'a'))
    Assert ($mock.writes.Count -eq 0) 'An incomplete run must not close the issue.'

    Invoke-Check @(, (New-Job 'a' 5)) @{ a = 10 } @(, (New-Issue 'a'))
    Assert ($mock.writes.Count -eq 2 -and $mock.writes[1].Method -eq 'PATCH' -and $mock.writes[1].Body.state -eq 'closed') 'A complete run without risks must close the issue.'

    Invoke-Check @() @{} @(, (New-Issue 'a'))
    Assert ($mock.writes.Count -eq 0) 'A run without matrix jobs must be ignored.'

    $failure = $null
    try { Invoke-Check @(, (New-Job 'a' 5)) @{ a = 10 } @() 1 } catch { $failure = $_ }
    Assert ($failure -match 'GitHub API call failed') 'A failed API call must fail the check.'

    # the check depends on names in the deploy workflow
    $deploy = Get-Content (Join-Path $PSScriptRoot '..' 'deploy.yml') -Raw
    $check = Get-Content (Join-Path $PSScriptRoot '..' 'check-matrix-size.yml') -Raw
    Assert ($deploy -match '(?m)^name: Scheduled Build and Deploy\s*$' -and $check -match 'workflows: \["Scheduled Build and Deploy"\]') 'The check must run after the deploy workflow.'
    Assert ($deploy -match '(?m)^  GatherCharacter:') 'The matrix job name must match the name in the check.'

    Write-Host 'Matrix size regression checks passed.'
}
finally {
    $env:GITHUB_STEP_SUMMARY = $originalSummary
    $global:LASTEXITCODE = 0
    if (Test-Path $metricsPath) { Remove-Item -LiteralPath $metricsPath -Recurse -Force }
}
