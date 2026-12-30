# Azure DevOps and GitHub Marketplace Extension/Actions News

.NET Core tool to check the Azure DevOps API and scrape the GitHub Marketplace for new and updated extensions.

Build and runs with GitHub Actions:

## Reason for this project
The reason I started with this project is that I always wondered if there could be a way to stay up to date on Azure DevOps extensions or GitHub Actions on the Marketplace: there are many extensions available in it and if you don’t check the marketplace regularly, you can easily miss some gems. Of course, when you encounter a specific problem, you will probably find the extensions when you need them, but I thought this was a fun thing to do.

Searching around did seemed to prove there isn’t a good way to stay up to date on the extensions: there is no RSS feed, bot, or any other option than to regularly check the “Most recent” feed. Since I still am a developer, I thought I could probably make something myself and that this should be a fun thing to do that should not cost to much time to make!

More information can be found in this [blogpost](https://rajbos.github.io/blog/2019/08/16/AzDoMarketplaceNews).

The basic setup is as follows:
- Run through the Azure DevOps API
- Scrape through the pages on the GitHub Marketplace
- Scan organization repositories for actions not published to the marketplace
- Store all the results as json in Azure Blob storage
- On finding new items, post about it.

The posting to social media part has been disabled, as Twitter is no longer a safe place to post things and I will not promote it anymore. Haven't had time or inclination to set this up on Mastodon yet. 

Posting for the GitHub Actions news goes to https://devops-actions.github.io/github-actions-marketplace-news, which can be followed through an RSS feed. The source repository for that blog is here: https://github.com/devops-actions/github-actions-marketplace-news

Each run posts at most 100 new or updated GitHub Actions, oldest changes first, to keep the publishing job within its time limit. The remaining changes stay out of the stored `Actions-Full-Overview` baseline, so the next run picks them up.

### Version lookups for known actions
The versions of actions that are already stored are looked up with batched GitHub GraphQL queries (100 repositories per query, 1 point each). Only new actions, and actions without a known repository or version, are read from their marketplace page, which takes about 5 seconds per action. When the GraphQL rate limit is reached, the run waits for the reset (65 minutes at most in total) before it falls back to the REST API and the marketplace pages.

### Matrix size check
The deploy workflow splits the marketplace search over a matrix of characters, and GitHub cancels a matrix job after 6 hours. After every deploy run on `main`, the **Check matrix size** workflow looks for matrix jobs that get close to that limit:
- jobs that ran for 180 minutes or more
- jobs with 4000 search results or more. These can be fast now, but at about 5 seconds per action they take more than 5 hours when the version lookups fall back to the marketplace pages

It keeps one open issue up to date with these jobs and their largest searches, comments when a job is added, and closes the issue after a complete run without such jobs. To fix a reported job, split its value in the `character` matrix of `deploy.yml`. The limits are the default parameters of `.github/workflows/checkMatrixSize.ps1`. To check an earlier run, start the workflow manually with its run ID.

### AI summary check
The `PostNews` job adds an AI summary to every post, and still creates the post when that fails. The step summary of the job shows how many summaries were generated and failed, with the reason per repository. A repository without a README is counted separately, not as a failure. Posts that could not be created at all are listed in the step summary as well.

The number of dependents is read from the dependents page of the repository. When that fails, the post shows a `?`, and the log and the step summary show what was on the page, to improve the detection in `.github/workflows/dependents.ps1`.

When all summaries of a run failed, the **Check AI summaries** workflow creates an issue with the reasons. It comments on that issue for every next run in which all summaries fail, and closes it after a run that generates summaries again.

### GitHub App for API reads
The deploy workflow reads versions, release notes, commits and READMEs of public repositories with a token of a GitHub App, instead of the `GITHUB_TOKEN`. All workflows in a repository share the rate limit of the `GITHUB_TOKEN`, so a deploy run could make the checks on pull requests fail.

The token expires after an hour, and generating the AI summaries can take longer. The publishing script therefore reads the release notes, commits and READMEs of all updates before it creates the first post. The push to the news repository uses the `PAT` instead.

The app is [gh-marketplace-extension-news](https://github.com/apps/gh-marketplace-extension-news), installed on the `devops-actions` organization. The workflow needs the Actions variable `APPLICATION_ID_4` (the app ID) and the Actions secret `AUTOMATION_APP_KEY4` (the private key). Despite the same names, this is a different app than in actions-marketplace-checks. The run stops in the `Build` job when these are missing or no longer valid.

### Blob storage credentials
Set `BlobStorageConnectionString` locally or the `BLOB_CONNECTION_STRING` Actions secret to either an Azure Storage connection string or the full HTTPS container SAS URL used by `BLOB_SAS_TOKEN` in actions-marketplace-checks. Keep either value secret. A container SAS URL must point to the existing destination container and have read, create, write, and list permissions. It is used as-is and does not create the container; blob-scoped SAS URLs and bare SAS tokens are not supported. Connection strings retain their existing behavior of creating and using the `data` container.

### News publishing credentials
The `PostNews` job reads the repository Actions secret [`PAT`](https://github.com/rajbos/github-azure-devops-marketplace-extension-news/settings/secrets/actions/PAT) through the `NEWS_PUBLISH_TOKEN` environment variable. It must have Contents read/write access to `devops-actions/github-actions-marketplace-news`; a fine-grained token must select that repository and receive any required organization approval. Classic tokens need the appropriate repository scope and any required SSO authorization. The GitHub App token that the script gets as `GITHUB_TOKEN` cannot write to this separate repository; it is used only for release, commit, and README API reads.

The public news repository is cloned without credentials. A dry-run push checks the Git write endpoint before generating posts, and missing credentials fail before cloning. Push authentication is supplied through process-only Git configuration, not command arguments, remote URLs, or `.git/config`. Do not interpolate secrets into PowerShell `run` blocks: error source-line rendering can expose them. When another deploy run pushed news while the posts were created, the script rebases its posts on that and pushes again, with 5 attempts at most. Other push failures are not retried. If authentication fails, the repository owner must replace the `PAT` secret with a valid authorized credential. Secret update age alone does not prove token expiration. If a token has appeared in logs, treat it as compromised and rotate it; changing the scripts does not revoke it or remove historical logs.

To eliminate the long-lived PAT, an owner can install a GitHub App on the news repository with Contents read/write permission (the app for API reads has no such permission) and configure an App ID and private key for this workflow to mint short-lived installation tokens. That requires owner-managed App setup.

Run focused publishing regression checks with `pwsh -NoProfile -File .github/workflows/tests/publishing.Tests.ps1`. They use only synthetic credentials and a temporary local Git remote, without scraping, publishing news, or contacting GitHub.

To test the actual stored classic `PAT`, manually dispatch **Check repository PAT** on `main`. It checks authentication, classic repository scope, repository push access, and unchanged default-branch dry-run pushes to both repositories without scraping or modifying repository data. Pull-request creation permission is inferred from scope/access, not exercised; changed commits may still be rejected by branch rules.

### Organization Actions Scanning
In addition to marketplace actions, the tool also scans specific GitHub organizations for actions that may not be published to the marketplace. This includes:
- github
- actions
- mona-actions
- dependabot

The workflow uses [devops-actions/load-available-actions](https://github.com/devops-actions/load-available-actions) to discover actions in these organizations, fetches the latest semver tags for version information, deduplicates against marketplace actions, and stores the results in blob storage for tracking updates.

## Building the solution
``` shell
dotnet restore AzDoExtensionNews/AzDoExtensionNews.sln --locked-mode
dotnet build AzDoExtensionNews/AzDoExtensionNews.sln
```

If the restore fails with changed dependencies, consider to update the lock files after carefully reviewing the changes:
``` shell
dotnet restore AzDoExtensionNews/AzDoExtensionNews.sln --use-lock-file --force-evaluate
```

**Note for Dependabot PRs:** The CI build is configured to automatically handle lock file updates for Dependabot PRs. When Dependabot updates dependencies in `Directory.Packages.props` or project files (`.csproj`), the build process will automatically update the corresponding `packages.lock.json` files to maintain security while preventing build failures.

### Automated NU1004 Error Resolution
This repository includes automated workflows to detect and resolve NU1004 errors that occur when project reference dependencies change (e.g., when News.Library adds new package dependencies):

1. **Proactive Prevention** (`update-lock-files-dependabot.yml`):
   - Automatically updates all package lock files when Dependabot modifies `.csproj` files or `Directory.Packages.props`
   - Commits lock file updates directly to Dependabot PRs
   - Prevents NU1004 errors from occurring in the first place

2. **Reactive Fix** (`fix-nu1004-errors.yml`):
   - Monitors CI Build workflow failures
   - Detects NU1004 errors in build logs
   - Automatically updates lock files and creates a PR with the fix
   - Can also be manually triggered via workflow dispatch

These workflows ensure that transitive dependencies from project references (especially News.Library) are properly reflected in dependent projects' lock files.

## Running the solution
`dotnet run --project GitHubActionsNews` or just hit F5 in Visual Studio / Code.

