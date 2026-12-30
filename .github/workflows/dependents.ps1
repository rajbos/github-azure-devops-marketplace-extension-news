function GetDependentsForRepo {
    Param (
        [Parameter(Mandatory=$true)]
        [string]$repo,
        [Parameter(Mandatory=$true)]
        [string]$owner
    )

    $url = "https://github.com/$owner/$repo/network/dependents"
    # why the number is unknown, for the step summary
    $script:dependentsFailure = $null
    try {
        # make the request
        $response = Invoke-WebRequest -Uri $url -UseBasicParsing

        # find the text where it says "10 Repositories" or "1 Repository"
        $match = [regex]::Match($response.Content, "(\d[\d,]*)\s*\n\s*Repositor(y|ies)\b")
        if ($match.Success) {
            return $match.Groups[1].Value
        }

        # keep what the page does say, to find out how the detection has to change
        $title = [regex]::Match($response.Content, "(?s)<title>(.*?)</title>").Groups[1].Value.Trim()
        $text = $response.Content -replace '(?s)<(script|style|svg|title)\b.*?</\1>', ' ' -replace '(?s)<[^>]*>', ' ' -replace '\s+', ' '
        # the number is normally shown after "Repositories that depend on <name>"
        $start = $text.IndexOf("that depend on")
        $part = $start -ge 0 ? "text after the description" : "description not found, start of the page"
        $text = $text.Substring([Math]::Max(0, $start)).Trim()
        $text = $text.Substring(0, [Math]::Min(300, $text.Length))
        $script:dependentsFailure = "No number on the page (HTTP $($response.StatusCode), title '$title'), ${part}: '$text'"
    }
    catch {
        $script:dependentsFailure = "Could not load the page: $($_.Exception.Message)"
    }

    Write-Warning "Unknown number of dependents for [$owner/$repo], see $url. $script:dependentsFailure"
    return "?"
}

function main {
    $repo = "satis-to-artifact-action"
    $owner = "mattgrul"
    $dependents = GetDependentsForRepo -repo $repo -owner $owner
    Write-Host "Dependents: $dependents repositories"
}
