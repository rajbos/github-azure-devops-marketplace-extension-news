# Checks the reporting of failed AI summaries with mocked API calls, so no network requests are made.
$ErrorActionPreference = 'Stop'
$checkScript = Join-Path $PSScriptRoot '..' 'checkSummaries.ps1'
$tempDirectory = Join-Path ([IO.Path]::GetTempPath()) "summaries-test-$([guid]::NewGuid())"
$metricsPath = Join-Path $tempDirectory 'summary-metrics.json'
$originalSummary = $env:GITHUB_STEP_SUMMARY
$mock = @{}

function Assert($condition, $message) {
    if (-not $condition) { throw $message }
}

# load only the functions of the publishing script, running it would create and push posts
$ast = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot '..' 'createBlogPostsFromUpdates.ps1'), [ref]$null, [ref]$null)
foreach ($name in 'GetReadmeContent', 'GetActionSummary', 'CallOllama', 'WriteSummaryReport') {
    $function = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name }.GetNewClosure(), $true)
    . ([scriptblock]::Create($function.Extent.Text))
}
function LoadPromptTemplate { 'Summarize {README_CONTENT}' }
function Start-Sleep { }
function ApiCall {
    if ($mock.status) {
        $response = [System.Net.Http.HttpResponseMessage]::new([System.Net.HttpStatusCode]$mock.status)
        throw [Microsoft.PowerShell.Commands.HttpResponseException]::new('Synthetic failure', $response)
    }
    @{ content = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes('readme')) }
}
function Invoke-RestMethod {
    if ($mock.ollamaFails) { throw 'connection refused' }
    @{ message = @{ content = 'A summary' } }
}
function Get-Failure($status, $ollamaFails) {
    $mock.status = $status
    $mock.ollamaFails = $ollamaFails
    $script:summaryFailure = $null
    $summary = GetActionSummary -repo 'repo' -owner 'owner' 3>$null 6>$null
    [pscustomobject]@{ Summary = $summary; Reason = $script:summaryFailure }
}

function gh {
    $stdin = @($input) -join "`n"
    $global:LASTEXITCODE = 0
    if ($args[2] -eq 'GET') { return ConvertTo-Json -InputObject @($mock.issues) -Depth 5 }
    $mock.writes += [pscustomobject]@{ Method = $args[2]; Path = $args[3]; Body = $stdin | ConvertFrom-Json }
    '{"number": 7}'
}
function Invoke-Check($results, $issues = @()) {
    $mock.issues = $issues
    $mock.writes = @()
    WriteSummaryReport -results $results -metricsPath $metricsPath 6>$null
    & $checkScript -runId 42 -metricsPath $metricsPath -repository 'owner/repo' 6>$null
}

try {
    New-Item $tempDirectory -ItemType Directory | Out-Null
    $env:GITHUB_STEP_SUMMARY = ''

    $result = Get-Failure 0 $false
    Assert ($result.Summary -eq 'A summary' -and -not $result.Reason) 'A generated summary must not be a failure.'
    Assert ((Get-Failure 401 $false).Reason -eq 'Could not read the README: HTTP 401') 'An expired token must be a failure.'
    Assert (-not (Get-Failure 404 $false).Reason) 'A repository without a README must not be a failure.'
    Assert ((Get-Failure 0 $true).Reason -eq 'Ollama: connection refused') 'An Ollama error must be a failure.'

    $generated = [pscustomobject]@{ Repo = 'o/good'; Status = 'generated'; Reason = $null }
    $noReadme = [pscustomobject]@{ Repo = 'o/empty'; Status = 'no-readme'; Reason = $null }
    $failed = [pscustomobject]@{ Repo = 'o/bad'; Status = 'failed'; Reason = "HTTP 401 |`nBad" }
    $issue = @{ number = 7; title = 'All AI summaries failed in a deploy run' }

    $env:GITHUB_STEP_SUMMARY = Join-Path $tempDirectory 'summary.md'
    WriteSummaryReport -results @($generated, $failed, $noReadme) 6>$null
    $stepSummary = Get-Content $env:GITHUB_STEP_SUMMARY -Raw
    Assert ($stepSummary.Contains('1 of the 2 AI summaries failed')) 'The step summary must show the number of failures.'
    Assert ($stepSummary.Contains('| o/bad | HTTP 401 \| Bad |')) 'The step summary must list the failure on one table row.'
    Assert (-not $stepSummary.Contains('o/good')) 'The step summary must list only failures.'
    $env:GITHUB_STEP_SUMMARY = ''

    Invoke-Check @($failed, $failed, $noReadme)
    Assert ($mock.writes.Count -eq 1 -and $mock.writes[0].Path -eq 'repos/owner/repo/issues') 'A run without any summary must create one issue.'
    Assert ($mock.writes[0].Body.body -match 'All 2 AI summaries failed' -and $mock.writes[0].Body.body -match '- 2x HTTP 401') 'The issue must show the reasons.'

    Invoke-Check @($failed) @($issue)
    Assert ($mock.writes.Count -eq 1 -and $mock.writes[0].Path -eq 'repos/owner/repo/issues/7/comments') 'The next failing run must comment on the open issue.'

    Invoke-Check @($generated, $failed)
    Assert ($mock.writes.Count -eq 0) 'A run with some summaries must not create an issue.'

    Invoke-Check @($generated, $failed) @($issue)
    Assert ($mock.writes.Count -eq 2 -and $mock.writes[1].Body.state -eq 'closed') 'A run with summaries must close the issue.'

    Invoke-Check @($noReadme) @($issue)
    Invoke-Check @() @($issue)
    Assert ($mock.writes.Count -eq 0) 'A run without summaries to generate says nothing about the issue.'

    Remove-Item $metricsPath
    & $checkScript -runId 42 -metricsPath $metricsPath -repository 'owner/repo' 6>$null
    Assert ($mock.writes.Count -eq 0) 'A run without results must be ignored.'

    Write-Host 'AI summary checks passed (mocked API calls).'
}
finally {
    $env:GITHUB_STEP_SUMMARY = $originalSummary
    if (Test-Path $tempDirectory) { Remove-Item -LiteralPath $tempDirectory -Recurse -Force }
}
