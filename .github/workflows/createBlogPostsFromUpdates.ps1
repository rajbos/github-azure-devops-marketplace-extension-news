Param(
    [Parameter(Mandatory = $true)]
    [string]$filePath,
    # where to store the number of generated and failed AI summaries, for checkSummaries.ps1
    [string]$summaryMetricsPath
)

# load the dependents functions
. $PSScriptRoot/dependents.ps1
Write-Host "Got this file path $($filePath)"
Write-Host "We are running from this location: $PSScriptRoot"
Get-Location
$repositoryUrl = "https://github.com/devops-actions/github-actions-marketplace-news.git"
if ([string]::IsNullOrWhiteSpace($env:NEWS_PUBLISH_TOKEN)) {
    throw "Set NEWS_PUBLISH_TOKEN to a credential with Contents write access to devops-actions/github-actions-marketplace-news."
}

# load the json file from disk
$updates = Get-Content -Path $filePath | ConvertFrom-Json
if ($null -eq $updates) {
    Write-Host "No updates found"
    exit 0
}
$totalUpdates = @($updates).Count
Write-Host "Need to create [$totalUpdates] blog posts"

# get the name of the new folder
$folderName = $repositoryUrl.Split("/")[-1].Split(".")[0]
# remove the folder if it already exists
if (Test-Path -Path $folderName) {
    Remove-Item -Path $folderName -Recurse -Force
}

# clone the git repository
$cloneOutput = git clone $repositoryUrl 2>&1
if ($LASTEXITCODE -ne 0) {
    throw "Failed to clone the public news repository. Exit code: $LASTEXITCODE. Check repository availability and network connectivity."
}
# change into the repository
Set-Location $folderName

function PushNews {
    Param([switch]$ValidateAccess)

    if ([string]::IsNullOrWhiteSpace($env:NEWS_PUBLISH_TOKEN)) {
        throw "Set NEWS_PUBLISH_TOKEN to a credential with Contents write access to devops-actions/github-actions-marketplace-news."
    }
    # Supply authentication only to the push process, never to arguments or .git/config.
    $settings = @{
        GIT_CONFIG_COUNT = '3'
        GIT_CONFIG_KEY_0 = 'credential.helper'
        GIT_CONFIG_VALUE_0 = ''
        GIT_CONFIG_KEY_1 = 'http.https://github.com/devops-actions/github-actions-marketplace-news.git.extraheader'
        GIT_CONFIG_VALUE_1 = ''
        GIT_CONFIG_KEY_2 = 'http.https://github.com/devops-actions/github-actions-marketplace-news.git.extraheader'
        GIT_CONFIG_VALUE_2 = "AUTHORIZATION: basic $([Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("x:$env:NEWS_PUBLISH_TOKEN")))"
        GIT_TERMINAL_PROMPT = '0'
        GIT_TRACE_REDACT = '1'
    }
    $previous = @{}
    try {
        foreach ($name in $settings.Keys) {
            $previous[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
            [Environment]::SetEnvironmentVariable($name, $settings[$name], 'Process')
        }
        try {
            if ($ValidateAccess) {
                $pushOutput = git push --dry-run 2>&1
            }
            else {
                $pushOutput = git push 2>&1
            }
        }
        catch {
            throw "Could not execute the news publishing Git command. Check Git availability, repository access, and the repository Actions secret PAT."
        }
        if ($LASTEXITCODE -ne 0) {
            $operation = if ($ValidateAccess) { 'validate news publishing access' } else { 'push blog posts' }
            throw "Failed to $operation. Git exit code: $LASTEXITCODE. Check repository Actions secret PAT: it must be valid and have Contents write access to devops-actions/github-actions-marketplace-news (including any required organization approval or SSO authorization). Check network connectivity and remote branch changes as well."
        }
        if ($ValidateAccess) {
            Write-Host "News publishing access validated"
        }
        else {
            Write-Host "Successfully pushed blog posts to repository"
        }
    }
    finally {
        foreach ($name in $previous.Keys) {
            if ($null -eq $previous[$name]) {
                if (Test-Path "Env:\$name") { Remove-Item "Env:\$name" }
            }
            else {
                [Environment]::SetEnvironmentVariable($name, $previous[$name], 'Process')
            }
        }
    }
}

# Creating the posts can take hours. When another deploy run pushed its posts in the meantime, the push is
# rejected, so put the new posts on top of those and try again.
function PushNewsWithRetry {
    Param([int]$maxAttempts = 5)

    for ($attempt = 1; $true; $attempt++) {
        try {
            PushNews
            return
        }
        catch {
            $pushError = $_
            if ($attempt -ge $maxAttempts) { throw $pushError }

            # the news repository is public, so this needs no credentials
            $fetchOutput = git fetch origin 2>&1
            if ($LASTEXITCODE -ne 0) { throw $pushError }
            $newCommits = git rev-list --count 'HEAD..@{upstream}'
            # without new commits the push failed for another reason, like the credentials: trying again does not help
            if ($LASTEXITCODE -ne 0 -or [int]$newCommits -eq 0) { throw $pushError }

            Write-Host "Push attempt [$attempt/$maxAttempts] failed: the news repository has [$newCommits] new commits, rebasing the blog posts"
            # both runs can have created the same post: "theirs" is the commit that is being rebased, so this run
            $rebaseOutput = git rebase -X theirs '@{upstream}' 2>&1
            if ($LASTEXITCODE -ne 0) {
                $rebaseExitCode = $LASTEXITCODE
                $abortOutput = git rebase --abort 2>&1
                throw "Failed to rebase the blog posts on the new commits in the news repository. Git exit code: $rebaseExitCode."
            }
        }
    }
}

function GetBasicAuthenticationHeader() {
    Param (
        $access_token = $env:GITHUB_TOKEN
    )

    $CredPair = "x:$access_token"
    $EncodedCredentials = [System.Convert]::ToBase64String([System.Text.Encoding]::ASCII.GetBytes($CredPair))

    return "Basic $EncodedCredentials";
}

function ApiCall {
    Param (
        $url,
        $access_token = $env:GITHUB_TOKEN
    )
    $headers = @{
        Authorization = GetBasicAuthenticationHeader -access_token $access_token
    }
    if ($null -ne $body) {
        $headers.Add('Content-Type', 'application/json')
        $headers.Add('User-Agent', 'rajbos')
    }
    $method = "GET"
    $result = Invoke-WebRequest -Uri $url -Headers $headers -Method $method -ErrorAction Stop
    $response = $result.Content | ConvertFrom-Json

    return $response
}

function GetReleaseBody {
    Param (
        [Parameter(Mandatory = $true)]
        [string] $repo,
        [Parameter(Mandatory = $true)]
        [string] $owner,
        [Parameter(Mandatory = $true)]
        [string] $tag
    )

    $url = "https://api.github.com/repos/$owner/$repo/releases/tags/$tag"
    try {
        $release = ApiCall -url $url
        return $release.body
    }
    catch {
        Write-Warning "Error getting release body for repo [$repo] and tag [$tag]"
        Write-Warning "$_"
        return ""
    }

}

function GetCommitsForTag {
    Param (
        [Parameter(Mandatory = $true)]
        [string] $repo,
        [Parameter(Mandatory = $true)]
        [string] $owner,
        [Parameter(Mandatory = $true)]
        [string] $tag
    )

    try {
        $url = "https://api.github.com/repos/$owner/$repo/commits?sha=$tag&per_page=10"
        $commits = ApiCall -url $url

        if ($null -eq $commits -or $commits.Count -eq 0) {
            Write-Warning "No commits found for repo [$repo] and tag [$tag]"
            return ""
        }

        $commitLines = @()
        foreach ($commit in $commits) {
            $message = [System.Text.RegularExpressions.Regex]::Split($commit.commit.message, "`r`n|`n|`r")[0].Trim()
            if ($message -ne "") {
                $shortSha = $commit.sha.Substring(0, 7)
                $commitLines += "- $message ($shortSha)"
            }
        }

        return $commitLines -join "`r`n"
    }
    catch {
        Write-Warning "Error getting commits for repo [$repo] and tag [$tag]: $_"
        return ""
    }
}

function GetReadmeContent {
    Param (
        [Parameter(Mandatory = $true)]
        [string] $repo,
        [Parameter(Mandatory = $true)]
        [string] $owner
    )

    $url = "https://api.github.com/repos/$owner/$repo/readme"
    try {
        $readme = ApiCall -url $url
        if ($readme.content) {
            # The content is base64 encoded, decode it
            $decodedContent = [System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String($readme.content))
            return $decodedContent
        }
        return ""
    }
    catch {
        Write-Warning "Error getting README for repo [$repo] and owner [$owner]"
        Write-Warning "$_"
        $statusCode = [int]$_.Exception.Response.StatusCode
        # a repository without a README has nothing to summarize, every other error is a failure
        if ($statusCode -ne 404) {
            $script:summaryFailure = if ($statusCode) { "Could not read the README: HTTP $statusCode" } else { "Could not read the README: $($_.Exception.Message)" }
        }
        return ""
    }
}

function LoadPromptTemplate {
    $promptPath = Join-Path $PSScriptRoot "action-summary-prompt.txt"
    try {
        if (Test-Path $promptPath) {
            return Get-Content -Path $promptPath -Raw
        }
        else {
            Write-Warning "Prompt template not found at [$promptPath]"
            return $null
        }
    }
    catch {
        Write-Warning "Error loading prompt template: $_"
        return $null
    }
}

function CallOllama {
    Param (
        [Parameter(Mandatory = $true)]
        [string] $prompt,
        [Parameter(Mandatory = $true)]
        [string] $readmeContent,
        [int] $attempt = 1
    )

    $maxAttempts = 2
    $backoffSeconds = 30
    $ollamaUrl = $env:OLLAMA_URL ?? "http://localhost:11434"
    $model = $env:OLLAMA_MODEL ?? "qwen2.5-coder:3b"

    try {
        $fullPrompt = $prompt -replace '\{README_CONTENT\}', $readmeContent

        $body = @{
            model = $model
            stream = $false
            messages = @(
                @{
                    role = "user"
                    content = $fullPrompt
                }
            )
            options = @{
                temperature = 0.7
                num_predict = 500
            }
        } | ConvertTo-Json -Depth 10

        $url = "$($ollamaUrl.TrimEnd('/'))/api/chat"
        $response = Invoke-RestMethod -Uri $url -Method Post -Body $body -ContentType "application/json" -ErrorAction Stop

        if ($response.message -and $response.message.content) {
            return $response.message.content.Trim()
        }
        else {
            throw "No response from Ollama"
        }
    }
    catch {
        $errorMessage = $_.Exception.Message
        Write-Warning "Attempt $attempt failed to call Ollama: $errorMessage"

        if ($attempt -lt $maxAttempts) {
            Write-Host "Waiting $backoffSeconds seconds before retry $($attempt + 1)/$maxAttempts..."
            Start-Sleep -Seconds $backoffSeconds
            return CallOllama -prompt $prompt -readmeContent $readmeContent -attempt ($attempt + 1)
        }
        else {
            Write-Warning "Failed to generate action summary after $maxAttempts attempts"
            Write-Warning "Error: $errorMessage"
            $script:summaryFailure = "Ollama: $errorMessage"
            return $null
        }
    }
}

function GetActionSummary {
    Param (
        [Parameter(Mandatory = $true)]
        [string] $repo,
        [Parameter(Mandatory = $true)]
        [string] $owner,
        [string] $readmeContent
    )

    try {
        # Load the prompt template
        $promptTemplate = LoadPromptTemplate
        if (-not $promptTemplate) {
            Write-Warning "Cannot generate action summary without prompt template"
            $script:summaryFailure = "Could not load the prompt template"
            return $null
        }

        if (-not $readmeContent -or $readmeContent -eq "") {
            Write-Warning "Cannot generate action summary without README content"
            return $null
        }

        # Truncate README if too long (keep first 4000 characters to stay within token limits)
        if ($readmeContent.Length -gt 4000) {
            $readmeContent = $readmeContent.Substring(0, 4000) + "`n`n[README truncated for summary generation]"
        }

        $summary = CallOllama -prompt $promptTemplate -readmeContent $readmeContent -attempt 1
        
        return $summary
    }
    catch {
        Write-Warning "Error generating action summary for repo [$repo] and owner [$owner]: $_"
        $script:summaryFailure = "$($_.Exception.Message)"
        return $null
    }
}

function WriteSummaryReport {
    Param (
        [object[]] $results = @(),
        [string] $metricsPath
    )

    $generated = @($results | Where-Object Status -eq 'generated').Count
    $noReadme = @($results | Where-Object Status -eq 'no-readme').Count
    $failures = @($results | Where-Object Status -eq 'failed')
    Write-Host "AI summaries: [$generated] generated, [$($failures.Count)] failed, [$noReadme] without a README"

    if ($metricsPath) {
        @{
            generated = $generated
            noReadme  = $noReadme
            failures  = @($failures | Select-Object Repo, Reason)
        } | ConvertTo-Json -Depth 3 | Set-Content -Path $metricsPath
    }

    $summaryFile = $env:GITHUB_STEP_SUMMARY
    if (-not $summaryFile) { return }

    $lines = @("## AI summaries", "", "- Generated: $generated", "- Failed: $($failures.Count)", "- No README to summarize: $noReadme", "")
    if ($failures.Count -gt 0) {
        $lines += @("> [!WARNING]", "> $($failures.Count) of the $($generated + $failures.Count) AI summaries failed, these posts have no summary.", "")
        $lines += @("| Repository | Reason |", "| --- | --- |")
        foreach ($failure in $failures) {
            $reason = ($failure.Reason -replace '\s+', ' ').Replace('|', '\|')
            $lines += "| $($failure.Repo) | $reason |"
        }
        $lines += ""
    }
    Add-Content -Path $summaryFile -Value $lines
}

function WriteFailedPostsReport {
    Param (
        [object[]] $failedPosts = @()
    )

    $summaryFile = $env:GITHUB_STEP_SUMMARY
    if (-not $summaryFile -or $failedPosts.Count -eq 0) { return }

    $lines = @("## Failed blog posts", "", "> [!WARNING]", "> $($failedPosts.Count) blog posts could not be created, this news is not published.", "")
    $lines += @("| Action | Version | Reason |", "| --- | --- | --- |")
    foreach ($post in $failedPosts) {
        $cells = @($post.Url, $post.Version, $post.Reason) | ForEach-Object { ("$_" -replace '\s+', ' ').Replace('|', '\|') }
        $lines += "| $($cells -join ' | ') |"
    }
    $lines += ""
    Add-Content -Path $summaryFile -Value $lines
}

function WriteUnknownDependentsReport {
    Param (
        [object[]] $unknownDependents = @()
    )

    $summaryFile = $env:GITHUB_STEP_SUMMARY
    if (-not $summaryFile -or $unknownDependents.Count -eq 0) { return }

    $lines = @("## Unknown number of dependents", "", "The posts of these $($unknownDependents.Count) actions show a ``?``. Use the reason to improve the detection in ``dependents.ps1``.", "")
    $lines += @("| Repository | Reason |", "| --- | --- |")
    foreach ($item in $unknownDependents) {
        $reason = ("$($item.Reason)" -replace '\s+', ' ').Replace('|', '\|').Replace('<', '&lt;')
        $lines += "| [$($item.Repo)](https://github.com/$($item.Repo)/network/dependents) | $reason |"
    }
    $lines += ""
    Add-Content -Path $summaryFile -Value $lines
}

# Reads everything that needs the GitHub App token. That token expires after an hour and generating the
# summaries takes longer, so this has to be done for all updates before the first summary.
function GetUpdateSources {
    Param (
        [object[]] $allUpdates
    )

    foreach ($item in $allUpdates) {
        $source = [PSCustomObject]@{ Owner = $null; Repo = $null; ReleaseBody = ""; Readme = ""; ReadmeFailure = $null; Error = $null }
        # one result per update, also without a repository: the results are matched by position
        if ($item.RepoUrl) {
            try {
                $splitted = $item.RepoUrl.Replace(";", "").Replace("https://github.com/", "").Split("/")
                $source.Owner = $splitted[0]
                $source.Repo = $splitted[1]

                $source.ReleaseBody = GetReleaseBody -repo $source.Repo -owner $source.Owner -tag $item.Version
                if ([string]::IsNullOrEmpty($source.ReleaseBody)) {
                    Write-Host "No release notes found for [$($source.Owner)/$($source.Repo)] tag [$($item.Version)], falling back to commit list..."
                    $source.ReleaseBody = GetCommitsForTag -repo $source.Repo -owner $source.Owner -tag $item.Version
                }

                $script:summaryFailure = $null
                $source.Readme = GetReadmeContent -repo $source.Repo -owner $source.Owner
                $source.ReadmeFailure = $script:summaryFailure
            }
            catch {
                # reported when the post is created, so the other updates continue
                $source.Error = "$_"
            }
        }
        $source
    }
}

function CreateBlogPost {
    Param (
        [Parameter(Mandatory = $true)]
        [PSCustomObject]$update,
        [Parameter(Mandatory = $true)]
        [PSCustomObject]$source
    )

    if (!$update.RepoUrl || $update.RepoUrl -eq "") {
        Write-Warning "RepoUrl is empty for update [$update], skipping blogpost creation"
        return
    }

    if ($source.Error) {
        throw $source.Error
    }

    $owner = $source.Owner
    $repo = $source.Repo
    Write-Host "Found repo [$repo] and owner [$owner] for update [$update]"
    $dependentsNumber = GetDependentsForRepo -repo $repo -owner $owner
    if ($dependentsNumber -eq "?") {
        $script:unknownDependents += [PSCustomObject]@{ Repo = "$owner/$repo"; Reason = $script:dependentsFailure }
    }

    $releaseBody = $source.ReleaseBody

    # Get action summary using GitHub Models
    Write-Host "Attempting to generate action summary for [$owner/$repo]..."
    $script:summaryFailure = $source.ReadmeFailure
    $actionSummary = GetActionSummary -repo $repo -owner $owner -readmeContent $source.Readme
    $summaryStatus = if ($actionSummary) { 'generated' } elseif ($script:summaryFailure) { 'failed' } else { 'no-readme' }
    $script:summaryResults += [PSCustomObject]@{ Repo = "$owner/$repo"; Status = $summaryStatus; Reason = $script:summaryFailure }
    if ($actionSummary) {
        Write-Host "Successfully generated action summary for [$owner/$repo]"
    }
    else {
        Write-Warning "Could not generate action summary for [$owner/$repo], blog post will be created without it"
    }

    # create the file name based on the repo
    $fileName = "$((Get-Date).ToString("dd-HH"))-$owner-$repo"
    # get current date and split ISO representation into yyyy/MM
    $date = (Get-Date).ToString("yyyy/MM")
    Write-Host("This is the value of date [$date]")
    $fileName = "$($fileName).md"
    Write-Host("This is the value of fileName [$fileName]")
    # create the file in the following folder 'content/posts/yyyy/MM'
    $filePath = "content/posts/$($date)/$($fileName)"
    Write-Host("This is the value of filePath [$filePath]")
    # get the content to write into the file, before creating it: a failure must not leave an empty post behind
    $content = GetContent -update $update -dependentsNumber "$dependentsNumber" -releaseBody $releaseBody -actionSummary $actionSummary
    # create the file
    New-Item -Path $filePath -ItemType File -Force | Out-Null
    # write the content into the file
    Set-Content -Path $filePath -Value $content
}

# Write a value as a double quoted YAML string, so any text is valid in the front matter. A JSON string is also a valid
# YAML string, except for some control characters that JSON leaves as they are and YAML does not allow.
function ConvertToYamlString {
    Param (
        [string]$value
    )

    $json = ConvertTo-Json -InputObject $value -Compress
    return [regex]::Replace($json, '[\x7F-\x9F\uFEFF\uFFFE\uFFFF]', { param($match) '\u{0:x4}' -f [int][char]$match.Value })
}

function ConvertToSlug {
    Param (
        [Parameter(Mandatory = $true)]
        [string]$text
    )
    
    # Convert to lowercase
    $slug = $text.ToLower()
    
    # Replace spaces and common separators with hyphens
    $slug = $slug -replace '[\s_]+', '-'
    
    # Remove special characters, keeping only alphanumeric, hyphens and the @ that Hugo also keeps
    $slug = $slug -replace '[^a-z0-9@\-]', ''
    
    # Remove multiple consecutive hyphens
    $slug = $slug -replace '\-{2,}', '-'
    
    # Remove leading and trailing hyphens
    $slug = $slug.Trim('-')
    
    return $slug
}

function GetContent {
    Param (
        [Parameter(Mandatory = $true)]
        [PSCustomObject]$update,
        [Parameter(Mandatory = $true)]
        [string]$dependentsNumber,
        [Parameter(Mandatory = $false)]
        [string]$releaseBody,
        [Parameter(Mandatory = $false)]
        [string]$actionSummary
    )

    # the site needs a title for the page and its URL: report the post as failed instead of publishing it without one
    if ([string]::IsNullOrWhiteSpace($update.Title)) {
        throw "The title is empty"
    }

    # write the content as a multiline array
    if ($dependentsNumber -eq "?") {
        $dependentsNumberString = "?"
    }
    else {
        $dependentsNumberString = $dependentsNumber
    }
    $content = @(
        "---"
        "title: $(ConvertToYamlString $update.Title)"
        "date: $(Get-Date -Format "yyyy-MM-dd HH:mm:ss +00:00")"
        "tags:"
        "  - $(ConvertToYamlString $update.Publisher)"
        "  - GitHub Actions"
        "draft: false"
        "repo: $(ConvertToYamlString $update.RepoUrl)"
        "marketplace: $(ConvertToYamlString $update.Url)"
        "version: $(ConvertToYamlString $update.Version)"
        "dependentsNumber: $(ConvertToYamlString $dependentsNumberString)"
    )
    if ($update.ActionType) {
        $content += "actionType: $(ConvertToYamlString $update.ActionType)"
    }
    if ($update.NodeVersion) {
        $content += "nodeVersion: $(ConvertToYamlString $update.NodeVersion)"
    }
    if ($actionSummary -and $actionSummary -ne "") {
        $content += "actionSummary: $(ConvertToYamlString $actionSummary)"
    }
    $content += "---"
    $content += ""
    # add an empty line
    $content += ""
    # add the content of the update
    if ($update.Version) {
        $content += "Version updated for **$($update.RepoUrl)** to version **$($update.Version)**."
    }

    if ($update.Verified) {
        $content += "- This publisher is shown as 'verified' by GitHub."
    }
    if ("" -ne $dependentsNumber) {
        $content += ""
        $content += "- This action is used across all versions by **$dependentsNumber** $($dependentsNumber -eq "1" ? "repository" : "repositories")."
    }
    if ($update.ActionType) {
        $content += ""
        $content += "## Action Type"
        $actionTypeInfo = "This is a **$($update.ActionType)** action"
        if ($update.ActionType -eq "Node" -and $update.NodeVersion) {
            $actionTypeInfo += " using Node version **$($update.NodeVersion)**"
        }
        $actionTypeInfo += "."
        $content += $actionTypeInfo
    }
    $content += ""
    $content += "Go to the [GitHub Marketplace]($($update.Url)) to find the latest changes."
    $content += ""
    
    # Add action summary section if available (before release notes)
    if ($actionSummary -and $actionSummary -ne "") {
        $content += "## Action Summary"
        $content += ""
        $content += $actionSummary
        $content += ""
    }
    
    if ($releaseBody -ne "") {
        $content += "## What's Changed"
        $content += ""
        # convert newlines in the text to lines in the array
        foreach ($line in [System.Text.RegularExpressions.Regex]::Split($releaseBody, "`r`n|`n|`r")) {
            $content += $line
        }
    }

    # return the content of the update
    return $content
}

# Check the Git write endpoint before generating posts; public clone success only proves read access.
PushNews -ValidateAccess

# loop through the updates
# each entry will be in the following format:
# {
#     "Url": "https://github.com/marketplace/actions/webhook-trigger",
#     "Title": "Webhook Trigger",
#     "Publisher": "zzzze",
#     "Version": "v1.0.0",
#     "Updated": "2020-12-09T17:25:39.0724078Z",
#     "RepoUrl": "zzzze/webhook-trigger"
#   }
Write-Host "Reading the release notes and READMEs of [$totalUpdates] updates"
$sources = @(GetUpdateSources -allUpdates $updates)
Write-Host "Finished reading the release notes and READMEs"

$counter = 0
$processed = 0
$summaryResults = @()
$failedPosts = @()
$unknownDependents = @()
foreach ($update in $updates) {
    # create the file name
    try {
        CreateBlogPost -update $update -source $sources[$processed]
        # sleep 2 seconds
        Start-Sleep -Seconds 2
        $counter++
    }
    catch {
        Write-Host "Error creating blog post for update [$update]"
        Write-Host "$_"
        $failedPosts += [PSCustomObject]@{ Url = $update.Url; Version = $update.Version; Reason = "$_" }
    }
    # count failures as well, so the progress always reaches the total
    $processed++
    Write-Host "Progress: processed [$processed/$totalUpdates] blog posts"
}

# show what we did
Write-Host "Created [$counter] blog posts"
# report before the push, so the failures are also visible when the push fails
WriteFailedPostsReport -failedPosts $failedPosts
WriteUnknownDependentsReport -unknownDependents $unknownDependents
WriteSummaryReport -results $summaryResults -metricsPath $summaryMetricsPath

# use git porcelain to check if there are any changes
$changes = git status --porcelain
# if there are changes
if ($changes) {
    # configure git user
    git config --local user.email "bot@github-actions.com"
    git config --local user.name "github-actions"
    
    # add all changes
    git add .
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to stage blog posts. Git exit code: $LASTEXITCODE."
    }
    $commitOutput = git commit -m "Update blog posts for $(Get-Date -Format "yyyy-MM-ddTHH:mm:ssZ")" 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to commit blog posts. Git exit code: $LASTEXITCODE."
    }
    Write-Host $commitOutput
    PushNewsWithRetry
    
    # Parse the commit output to extract created blog post files
    $blogPostLinks = @()
    $commitOutputLines = $commitOutput -split '\r?\n'
    foreach ($line in $commitOutputLines) {
        # Look for lines that start with "create mode" and contain blog post files
        if ($line -match "create mode \d+ (content/posts/.+\.md)$") {
            $filePath = $matches[1].Trim()
            # Pattern: content/posts/yyyy/MM/dd-HH-owner-repo.md
            # Hugo generates URLs based on the title field in front matter, not the filename
            if ($filePath -match "content/posts/(\d{4})/(\d{2})/(\d{2})-\d{2}-(.+)\.md$") {
                $year = $matches[1]
                $month = $matches[2]
                $day = $matches[3]
                $fileNameSlug = $matches[4].ToLower()
                $slug = $null
                
                # Read the file to extract the title from front matter
                if (Test-Path $filePath) {
                    try {
                        $fileContent = Get-Content -Path $filePath -Raw
                        # Extract title from front matter (format: title: "Title Text", see ConvertToYamlString)
                        if ($fileContent -match '(?m)^title:\s*(".*")\s*$') {
                            $title = [System.Text.Json.JsonDocument]::Parse($matches[1]).RootElement.GetString()
                            # Convert title to slug (same way Hugo does it)
                            $slug = ConvertToSlug -text $title
                        }
                        else {
                            # Title not found, will use fallback
                            Write-Warning "Could not extract title from $filePath, using filename for URL"
                        }
                    }
                    catch {
                        # Error reading file, will use fallback
                        Write-Warning "Error reading file $filePath : $_"
                    }
                }
                else {
                    # File doesn't exist (shouldn't happen but handle it)
                    Write-Warning "File not found: $filePath, using filename for URL"
                }
                
                # Use filename-based slug as fallback if title extraction failed
                if (-not $slug) {
                    $slug = $fileNameSlug
                }
                
                # Generate the blog URL
                $blogUrl = "https://devops-actions.github.io/github-actions-marketplace-news/blog/$year/$month/$day/$slug/"
                $blogPostLinks += $blogUrl
            }
        }
    }
    
    # Write to the step summary file
    $summaryFile = $env:GITHUB_STEP_SUMMARY
    if ($summaryFile -and (Test-Path -Path $summaryFile)) {
        Add-Content -Path $summaryFile -Value "Created [$counter] blog posts"
        Add-Content -Path $summaryFile -Value ""
        if ($blogPostLinks.Count -gt 0) {
            Add-Content -Path $summaryFile -Value "## Blog Post Links"
            Add-Content -Path $summaryFile -Value ""
            foreach ($link in $blogPostLinks) {
                Add-Content -Path $summaryFile -Value "- $link"
            }
        }
    }
}
else {
    # Write to the step summary file even if no changes
    $summaryFile = $env:GITHUB_STEP_SUMMARY
    if ($summaryFile -and (Test-Path -Path $summaryFile)) {
        Add-Content -Path $summaryFile -Value "Created [$counter] blog posts"
    }
}
