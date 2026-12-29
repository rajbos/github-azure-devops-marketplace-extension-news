# Shared by the scripts that report the results of a deploy run in an issue.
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
