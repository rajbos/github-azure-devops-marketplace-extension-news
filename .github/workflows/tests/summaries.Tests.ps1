# Checks the reporting of failed AI summaries with mocked API calls, so no network requests are made.
$ErrorActionPreference = 'Stop'
$checkScript = Join-Path $PSScriptRoot '..' 'checkSummaries.ps1'
$tempDirectory = Join-Path ([IO.Path]::GetTempPath()) "summaries-test-$([guid]::NewGuid())"
$metricsPath = Join-Path $tempDirectory 'summary-metrics.json'
$originalSummary = $env:GITHUB_STEP_SUMMARY
$originalLocation = Get-Location
$mock = @{}

function Assert($condition, $message) {
    if (-not $condition) { throw $message }
}

# load only the functions of the publishing script, running it would create and push posts
$ast = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot '..' 'createBlogPostsFromUpdates.ps1'), [ref]$null, [ref]$null)
foreach ($name in 'GetReleaseBody', 'GetCommitsForTag', 'GetReadmeContent', 'GetUpdateSources', 'GetActionSummary', 'CallOllama', 'WriteSummaryReport', 'WriteFailedPostsReport', 'WriteUnknownDependentsReport', 'CreateBlogPost', 'GetContent', 'ConvertToYamlString') {
    $function = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name }.GetNewClosure(), $true)
    . ([scriptblock]::Create($function.Extent.Text))
}
. (Join-Path $PSScriptRoot '..' 'dependents.ps1')
function Invoke-WebRequest {
    if ($mock.pageFails) { throw 'Synthetic HTTP 429' }
    [pscustomobject]@{ StatusCode = 200; Content = $mock.page }
}
# the parts of a dependents page that matter: the description has no number, the link has
function New-Page($count) {
    "<title>Dependents</title><p role=""status"">`nRepositories`nthat depend on <strong>o/repo</strong></p><a class=""btn-link"">`n<svg></svg>`n$count`n</a>"
}
function LoadPromptTemplate { 'Summarize {README_CONTENT}' }
function Start-Sleep { }
function ApiCall($url) {
    if ($url -match '/releases/tags/') { return @{ body = "notes of $url" } }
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
    $update = [pscustomobject]@{ RepoUrl = 'https://github.com/owner/repo'; Version = 'v1' }
    $source = GetUpdateSources -allUpdates $update 3>$null 6>$null
    $script:summaryFailure = $source.ReadmeFailure
    $summary = GetActionSummary -repo 'repo' -owner 'owner' -readmeContent $source.Readme 3>$null 6>$null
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

    $mock.status = 0
    $sources = @(GetUpdateSources -allUpdates @(
        [pscustomobject]@{ RepoUrl = 'https://github.com/o/first'; Version = 'v1' }
        [pscustomobject]@{ RepoUrl = ''; Version = 'v1' }
        [pscustomobject]@{ RepoUrl = 'https://github.com/o/no-version'; Version = '' }
        [pscustomobject]@{ RepoUrl = 'https://github.com/o/last'; Version = 'v2' }
    ) 3>$null 6>$null)
    Assert ($sources.Count -eq 4) 'Every update must have a result, they are matched by position.'
    Assert ($sources[0].Readme -eq 'readme' -and $sources[0].ReleaseBody -match 'o/first/releases/tags/v1') 'The README and release notes must be read.'
    Assert ($sources[2].Error -and $sources[3].Repo -eq 'last' -and -not $sources[3].Error) 'A failed update must not stop the next ones.'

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
    Assert (-not $stepSummary.Contains('Failed blog posts')) 'Failed posts must only be shown when there are any.'
    WriteFailedPostsReport
    Assert ((Get-Content $env:GITHUB_STEP_SUMMARY -Raw) -eq $stepSummary) 'A run without failed posts must not report them.'
    WriteFailedPostsReport -failedPosts @([pscustomobject]@{ Url = 'https://example.test/bad'; Version = 'v1'; Reason = "Broken |`npost" })
    Assert ((Get-Content $env:GITHUB_STEP_SUMMARY -Raw).Contains('| https://example.test/bad | v1 | Broken \| post |')) 'A failed post must be listed on one table row.'
    $env:GITHUB_STEP_SUMMARY = ''

    # create real posts in the temp directory
    Set-Location $tempDirectory
    $mock.ollamaFails = $false
    $summaryResults = @()
    $update = [pscustomobject]@{ Title = 'Test'; Url = 'https://example.test/a'; Publisher = 'o'; Version = 'v1'; RepoUrl = 'https://github.com/o/repo' }
    $source = [pscustomobject]@{ Owner = 'o'; Repo = 'repo'; ReleaseBody = 'notes'; Readme = 'readme'; ReadmeFailure = $null; Error = $null }
    $unknownDependents = @()
    $cases = @(
        @{ Page = New-Page "16,169,802`n  Repositories"; Number = '16,169,802'; Text = 'by **16,169,802** repositories.' }
        @{ Page = New-Page "1`n  Repository"; Number = '1'; Text = 'by **1** repository.' }
        @{ Page = New-Page "Many`n  Repositories"; Number = '?'; Text = 'by **?** repositories.' }
        @{ PageFails = $true; Number = '?'; Text = 'by **?** repositories.' }
    )
    foreach ($case in $cases) {
        $mock.page = $case.Page
        $mock.pageFails = $case.PageFails
        CreateBlogPost -update $update -source $source 3>$null 6>$null
        $post = Get-ChildItem content -Recurse -File | Get-Content -Raw
        Assert ($post.Contains("dependentsNumber: ""$($case.Number)""") -and $post.Contains($case.Text)) "The post must show '$($case.Number)' as the number of dependents."
        Remove-Item content -Recurse
    }
    Assert ($unknownDependents.Count -eq 2) 'Only the unknown numbers must be reported.'
    Assert ($unknownDependents[0].Reason -match "HTTP 200, title 'Dependents'" -and $unknownDependents[0].Reason -match 'Many Repositories') "The reason must show what the page says: $($unknownDependents[0].Reason)"
    Assert ($unknownDependents[1].Reason -eq 'Could not load the page: Synthetic HTTP 429') 'The reason must show why the page could not be loaded.'
    $env:GITHUB_STEP_SUMMARY = Join-Path $tempDirectory 'dependents.md'
    WriteUnknownDependentsReport
    Assert (-not (Test-Path $env:GITHUB_STEP_SUMMARY)) 'A run that knows all numbers must not report them.'
    WriteUnknownDependentsReport -unknownDependents $unknownDependents
    $dependentsSummary = Get-Content $env:GITHUB_STEP_SUMMARY -Raw
    Assert ($dependentsSummary.Contains('| [o/repo](https://github.com/o/repo/network/dependents) | Could not load the page: Synthetic HTTP 429 |')) 'The step summary must link the page and show the reason.'
    $env:GITHUB_STEP_SUMMARY = ''
    $update.Title = ''
    $failure = $null
    try { CreateBlogPost -update $update -source $source 6>$null } catch { $failure = $_ }
    Assert ($failure -and -not (Test-Path content)) 'A failed post must not leave an empty file.'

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
    Set-Location $originalLocation
    if (Test-Path $tempDirectory) { Remove-Item -LiteralPath $tempDirectory -Recurse -Force }
}
