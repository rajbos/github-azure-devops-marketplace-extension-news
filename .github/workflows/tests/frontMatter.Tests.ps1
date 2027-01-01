# Checks that the posts have valid front matter, by parsing it with a YAML parser. Nothing is published.
$ErrorActionPreference = 'Stop'
$scriptPath = Join-Path $PSScriptRoot '..' 'createBlogPostsFromUpdates.ps1'
$tempDirectory = Join-Path ([IO.Path]::GetTempPath()) "front-matter-test-$([guid]::NewGuid())"
$originalLocation = Get-Location

function Assert($condition, $message) {
    if (-not $condition) { throw $message }
}

if (-not (Get-Module -ListAvailable powershell-yaml)) {
    throw 'Install the YAML parser first: Install-Module powershell-yaml -Scope CurrentUser'
}
Import-Module powershell-yaml

# load only the functions of the publishing script, running it would create and push posts
$ast = [System.Management.Automation.Language.Parser]::ParseFile($scriptPath, [ref]$null, [ref]$null)
foreach ($name in 'CreateBlogPost', 'GetContent', 'ConvertToYamlString', 'ConvertToSlug') {
    $function = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name }.GetNewClosure(), $true)
    . ([scriptblock]::Create($function.Extent.Text))
}
function GetDependentsForRepo { '1,234' }
function GetActionSummary { $actionSummary }

function New-Update($values = @{}) {
    $update = @{
        Title = 'Test'; Url = 'https://github.com/marketplace/actions/test'; Publisher = 'owner'; Version = 'v1.0.0'
        RepoUrl = 'https://github.com/owner/repo'; ActionType = 'Node'; NodeVersion = '24'
    }
    foreach ($key in $values.Keys) { $update[$key] = $values[$key] }
    [pscustomobject]$update
}

# creates a real post in the temp directory and returns its parsed front matter
function Get-FrontMatter($update, $actionSummary) {
    $source = [pscustomobject]@{ Owner = 'owner'; Repo = 'repo'; ReleaseBody = "notes`n---`ntitle: body"; Readme = 'readme'; ReadmeFailure = $null; Error = $null }
    CreateBlogPost -update $update -source $source 3>$null 6>$null
    $post = Get-ChildItem content -Recurse -File | Get-Content -Raw
    Remove-Item content -Recurse
    Assert ($post -match '(?s)\A---\r?\n(.*?)\r?\n---\r?\n') 'The post must start with front matter.'
    $matches[1] | ConvertFrom-Yaml
}

try {
    New-Item $tempDirectory -ItemType Directory | Out-Null
    Set-Location $tempDirectory
    $summaryResults = @()
    $unknownDependents = @()

    $texts = @(
        'Plain title'
        '[Test] Container image scan'
        '{braces} first', '*star', '&anchor', '!bang', '%percent', '|pipe', '> arrow', ', comma', '`code` title'
        '@scope/name', '#hash', '- dash', '? question', '---', '...'
        'Build: deploy', 'Trailing colon:', 'Issue #1 and #2'
        '"Quoted" start', "'Single' start", "It's ""both""", 'Ends with "'
        'C:\temp\new', 'Ends with \', '\"'
        "Two`nlines", "Windows`r`nlines", "Old`rlines", "Tab`tin title", ' spaces around '
        'true', 'null', '~', '123', '1.10', '2026-12-29'
        "T$([char]0xE9)st $([char]::ConvertFromUtf32(0x1F680))"
        "Control$([char]0x07)$([char]0x7F)$([char]0x85)$([char]0x9B)$([char]0x2028)$([char]0xFEFF) characters"
        '$(Get-Date) $env:PATH'
    )
    foreach ($text in $texts) {
        $values = Get-FrontMatter (New-Update @{ Title = $text; Publisher = $text; Version = $text; ActionType = $text; NodeVersion = $text; Url = $text }) $text
        foreach ($key in 'title', 'version', 'actionType', 'nodeVersion', 'marketplace', 'actionSummary') {
            Assert ($values[$key] -is [string] -and $values[$key] -ceq $text) "The $key must stay '$text', but is '$($values[$key])'."
        }
        Assert ($values.tags.Count -eq 2 -and $values.tags[0] -ceq $text -and $values.tags[1] -eq 'GitHub Actions') "The tags must contain '$text'."
        Assert ($values.repo -eq 'https://github.com/owner/repo' -and $values.dependentsNumber -eq '1,234') 'The other values must not change.'
        Assert ($values.draft -eq $false -and $values.date) 'The date and draft must be set.'
    }

    $summary = "First: line`r`n`r`n  - indented ``code```n---`n# heading"
    Assert ((Get-FrontMatter (New-Update) $summary).actionSummary -ceq $summary) 'A summary with several lines must not change.'

    $values = Get-FrontMatter (New-Update @{ Publisher = $null; Version = ''; ActionType = $null; NodeVersion = '' }) ''
    Assert ($values.version -ceq '' -and $values.tags[0] -ceq '') 'An empty value must be an empty string.'
    Assert (-not $values.ContainsKey('actionType') -and -not $values.ContainsKey('nodeVersion') -and -not $values.ContainsKey('actionSummary')) 'Optional values must be left out when they are empty.'

    foreach ($title in '', $null, '  ') {
        $failure = $null
        try { Get-FrontMatter (New-Update @{ Title = $title }) | Out-Null } catch { $failure = "$_" }
        Assert ($failure -eq 'The title is empty' -and -not (Test-Path content)) "A post without a title must fail without leaving a file: $failure"
    }

    # the links in the step summary are made from the title in the post, use the code of the script for that
    $extract = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.IfStatementAst] -and $node.Clauses[0].Item1.Extent.Text -match '\^title:' }, $true)
    Assert $extract 'The code that reads the title from the post was not found.'
    $slugs = @{
        'Plain title' = 'plain-title'
        'Build: "deploy" it''s' = 'build-deploy-its'
        '[Test] C:\new' = 'test-cnew'
        'Use @scope' = 'use-@scope'
        "Two`nlines" = 'two-lines'
    }
    foreach ($title in $slugs.Keys) {
        $fileContent = (GetContent -update (New-Update @{ Title = $title }) -dependentsNumber '1') -join [Environment]::NewLine
        $slug = $null
        . ([scriptblock]::Create($extract.Extent.Text))
        Assert ($slug -ceq $slugs[$title]) "The link for '$title' must use '$($slugs[$title])', but uses '$slug'."
    }

    Write-Host "Front matter checks passed for [$($texts.Count)] texts (no posts published)."
}
finally {
    Set-Location $originalLocation
    if (Test-Path $tempDirectory) { Remove-Item -LiteralPath $tempDirectory -Recurse -Force }
}
