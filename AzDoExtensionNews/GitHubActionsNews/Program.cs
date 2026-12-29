using News.Library;
using Microsoft.Playwright;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GitHubActionsNews
{
    static class Program
    {
        private const string GitHubMarketplaceUrl = "https://github.com/marketplace?type=actions";
        private static readonly string StorageFileName = "Actions";

        // JavaScript expression for the links to all action results on a search page
        private const string ResultHrefsScript =
            @"Array.from(document.querySelectorAll('a'), a => a.getAttribute('href') || '')
                .filter(href => /^(https:\/\/github\.com)?\/marketplace\/actions\//i.test(href))";
        private static Twitter twitter;

        // Created lazily (after Configuration.LoadSettings runs) rather than as an eager static
        // field, so unit tests that touch the Program class without loading configuration keep working.
        private static readonly Lazy<GitHubReleaseApiClient> LazyGitHubApiClient =
            new Lazy<GitHubReleaseApiClient>(() => new GitHubReleaseApiClient(new HttpClient(), Configuration.GitHubApiToken));

        private static GitHubReleaseApiClient GitHubApiClient => LazyGitHubApiClient.Value;

        static async Task Main(string[] args)
        {
            if (args.Length == 0)
            {
                Log.Message("Please add a parameter to the run:");
                Log.Message(" all = run through each action result in the list");
                Log.Message(" one or more comma separated letters = run through each action result that matches the search string");
                Log.Message(" consolidate = download all previous result files and consolidate to 1 file");
                Log.Message(" consolidate-org-actions = consolidate organization actions and enrich with version data");
                Log.Message(" verify = verify all actions in the storage account for overlap");
                Log.Message(" test = run for a single test action to debug");
            }

            Configuration.LoadSettings();

            twitter = new Twitter(Configuration.TwitterConsumerAPIKey,
                                  Configuration.TwitterConsumerAPISecretKey,
                                  Configuration.TwitterAccessToken,
                                  Configuration.TwitterAccessTokenSecret);

            switch (args[0])
            {
                case "all":
                    await RunGroupAction();
                    break;
                case "consolidate":
                    await RunConsolidate();
                    break;
                case "consolidate-org-actions":
                    await RunConsolidateOrgActions();
                    break;
                case "verify":
                    await RunVerify();
                    break;
                case "test":
                    RunTest();
                    break;
                default:
                    // get all actions from the GitHub marketplace for the given letters
                    _ = GetAllActionsFromLetters(args);
                    break;
            }
        }

        private static void RunTest()
        {
            RunTestAsync().GetAwaiter().GetResult();
        }

        private static async Task RunTestAsync()
        {
            using var playwright = await Playwright.CreateAsync();
            var browser = await GetBrowser(playwright);
            var context = await browser.NewContextAsync();
            var page = await context.NewPageAsync();

            try
            {
                // configure for testing either a single action or a search page
                var runSingleActionTest = false;
                if (runSingleActionTest)
                {
                    // run for a single action page
                    await page.GotoAsync("https://github.com/marketplace/actions/glo-parse-card-links");
                    var version = await ActionPageInteraction.GetVersionFromAction(page);
                    var url = await ActionPageInteraction.GetRepoFromAction(page);
                    Log.Message($"Found version [{version}] and url [${url}]");
                }
                else
                {
                    // run fo a search page
                    var twoLetterQuery = "ca";
                    var queriedGitHubMarketplaceUrl = $"{GitHubMarketplaceUrl}&query={twoLetterQuery}";
                    var actions = await GetAllActionsAsync(queriedGitHubMarketplaceUrl);
                }
            }
            finally
            {
                await page.CloseAsync();
                await context.CloseAsync();
                await browser.CloseAsync();
            }
        }

        private static async Task RunConsolidate()
        {
            await Consolidate.Run(twitter);
        }

        private static async Task RunConsolidateOrgActions()
        {
            await ConsolidateOrgActions.Run();
        }

        private static async Task RunVerify()
        {
            await Verify.Run();
        }

        private static async Task RunGroupAction()
        {
            Log.Message("Running group action");
            var allItems = await Storage.DownloadAllFilesThatStartWith<GitHubAction>(StorageFileName);

            var actualList = new List<GitHubAction>();
            foreach (var item in allItems)
            {
                if (!actualList.Any(element => element.Title == item.Title))
                {
                    actualList.Add(item);
                }
            }

            Log.Message($"We currently have {actualList.Count} unique actions stored with their version");
            Log.Message($"");

            // search example
            SearchFor(actualList, "aqua");
            SearchFor(actualList, "Trivy");
            SearchFor(actualList, "Secrets");
        }

        private static void SearchFor(List<GitHubAction> actualList, string startsWith)
        {
            var items = actualList.Where(item => item.Title.Contains(startsWith, StringComparison.InvariantCultureIgnoreCase));
            Log.Message($"Found {items.Count()} items containing '{startsWith}'");
            foreach (var item in items)
            {
                Log.Message($"\t{item.Title}");
            }
        }

        private static List<List<GitHubAction>> GetAllActionsFromLetters(string[] args)
        {
            List<List<GitHubAction>> allActions = new List<List<GitHubAction>>();
            var searchList = args;
            Parallel.ForEach(searchList, item =>
            {
                var actions = GetActionsForSearchQuery(item);
                allActions.Add(actions);
            });
            return allActions;
        }

        private static async Task EnrichActionsWithTypeInfo(List<GitHubAction> actions)
        {
            if (actions == null || actions.Count == 0)
            {
                return;
            }

            Log.Message($"Enriching {actions.Count} new or updated actions with action type information");

            using var playwright = await Playwright.CreateAsync();
            var browser = await GetBrowser(playwright);
            var context = await browser.NewContextAsync();
            var page = await context.NewPageAsync();

            try
            {
                foreach (var action in actions)
                {
                    if (!string.IsNullOrEmpty(action.RepoUrl))
                    {
                        try
                        {
                            Log.Message($"Fetching action type for [{action.Title}] from [{action.RepoUrl}]");
                            (action.ActionType, action.NodeVersion) = await ActionPageInteraction.GetActionTypeAndNodeVersionAsync(page, action.RepoUrl);
                            
                            if (!string.IsNullOrEmpty(action.ActionType))
                            {
                                Log.Message($"Found action type [{action.ActionType}] for [{action.Title}]");
                            }
                            if (!string.IsNullOrEmpty(action.NodeVersion))
                            {
                                Log.Message($"Found node version [{action.NodeVersion}] for [{action.Title}]");
                            }
                        }
                        catch (Exception e)
                        {
                            Log.Message($"Error loading action type for [{action.Title}]: {e.Message}");
                        }
                    }
                }
            }
            finally
            {
                await page.CloseAsync();
                await context.CloseAsync();
                await browser.CloseAsync();
            }
        }

        private static List<GitHubAction> GetActionsForSearchQuery(string query)
        {
            return GetActionsForSearchQueryAsync(query).GetAwaiter().GetResult();
        }

        private static async Task<List<GitHubAction>> GetActionsForSearchQueryAsync(string query)
        {
            var actions = new List<GitHubAction>();
            var started = DateTime.Now;

            var storeFileName = $"{StorageFileName}-{query}";
            // get existing actions for this query up front, so the scrape below can look up
            // actions we already know the RepoUrl for and check their version via the GitHub API
            // instead of loading their marketplace detail page with Playwright.
            var existingActions = Storage.ReadFromJson<GitHubAction>(storeFileName, storeFileName);
            var existingActionsByUrl = BuildExistingActionsByUrlLookup(existingActions);

            // look up the versions of all known actions in batches: loading their marketplace pages takes
            // about 5 seconds per action, which exceeds the 6-hour job limit for the largest queries
            await GitHubApiClient.PrefetchLatestVersionsAsync(existingActionsByUrl.Values.Select(item => item.RepoUrl));

            var metrics = new ShardMetrics { Query = query };

            // check if query is a single letter, but is not a number
            if (query.Length == 1 && !int.TryParse(query, out var a))
            {
                // running the search for individual letters is to slow and has to much results (pagination stops at 1000 results)
                // run for all two letter combinations instead
                var letters = "abcdefghijklmnopqrstuvwxyz".ToCharArray();
                // some letter combos still return over a 1000 results
                var skipLetterCombo = new List<string>() { "ba", "be", "bo", "bu", "by", "ci", "ch", "cl", "co", "gi", "ma", "up", "of", "or", "pa", "pr", "pu", "py", "re", "sa", "se", "to", "te", "lo", "le", "ng", "ns", "on", "or", "ta", "te", "th", "ti", "ub", "up", "et", "el", "er", "en", "ct", "cu", "we", "wi", "wo", };
                foreach (var letter in letters)
                {
                    var twoLetterQuery = $"{query}{letter}";
                    if (!skipLetterCombo.Contains(twoLetterQuery))
                    {
                        Log.Message($"Loading latest states for all actions starting with [{twoLetterQuery}]");
                        var queriedGitHubMarketplaceUrl = $"{GitHubMarketplaceUrl}&query={twoLetterQuery}";
                        var found = await GetAllActionsAsync(queriedGitHubMarketplaceUrl, existingActionsByUrl, GitHubApiClient);
                        metrics.Searches[twoLetterQuery] = found.Count;
                        actions.AddRange(found);
                    }
                }
            }
            else
            {
                Log.Message($"Loading latest states for all actions starting with [{query}]");

                var queriedGitHubMarketplaceUrl = $"{GitHubMarketplaceUrl}&query={query}";
                var found = await GetAllActionsAsync(queriedGitHubMarketplaceUrl, existingActionsByUrl, GitHubApiClient);
                metrics.Searches[query] = found.Count;
                actions.AddRange(found);
            }

            metrics.Save(Environment.GetEnvironmentVariable(ShardMetrics.DirectoryVariable));

            if (actions.Count == 0 && 1 == 3) // this is a temporary fix to avoid an exception when running with the new UI refresh
            {
                // this is strange, we should have found some actions
                // throw so that a run will fail and e.g. a workflow indicates failure
                throw new Exception($"No actions found for query [{query}]");
            }

            // tweet about updates and new actions:
            var repoUrlUpdates = 0;
            var newOrUpdatedActions = new List<GitHubAction>();

            foreach (var action in actions)
            {
                var allActionsWithThisTitle = existingActions
                                        .Where(item => item.Title == action.Title);

                var existingAction = allActionsWithThisTitle
                                        .OrderByDescending(item => item.Updated)
                                        .LastOrDefault();

                if (existingAction == null)
                {
                    Log.Message($"Found a new action: {action.Title}");
                    existingActions.Add(action);
                    newOrUpdatedActions.Add(action);
                }
                else
                {
                    var incomingRepoUrl = action.RepoUrl ?? string.Empty;
                    var existingRepoUrl = existingAction.RepoUrl ?? string.Empty;
                    var repoUrlChanged = !string.Equals(existingRepoUrl, incomingRepoUrl, StringComparison.OrdinalIgnoreCase);

                    // remove any other action from the list that has the same title
                    if (allActionsWithThisTitle.Count() > 1)
                    {
                        var list = allActionsWithThisTitle.ToList();
                        for (var i = 0; i < list.Count(); i++)
                        {
                            var current = list[i];
                            if (current.Title == existingAction.Title && current.Updated != existingAction.Updated)
                            {
                                // delete this one from the list
                                Log.Message($"Removing duplicate entry for [{current.Title}] and [{current.Updated}]");
                                var toRemove = existingActions.First(item => item.Title == current.Title && item.Updated == current.Updated);
                                existingActions.Remove(toRemove);
                            }
                        }
                    }

                    // check version number
                    if (existingAction?.Version != action?.Version && action?.Version?.IndexOf(Constants.ErrorText) == -1)
                    {
                        Log.Message($"Found an updated action: {action.Title}: old version [{existingAction.Version}], new version [{action.Version}]");

                        // update
                        existingAction.Version = action.Version;
                        existingAction.Url = action.Url;
                        existingAction.Publisher = action.Publisher;
                        existingAction.Updated = DateTime.UtcNow;
                        if (repoUrlChanged && !string.IsNullOrWhiteSpace(incomingRepoUrl))
                        {
                            repoUrlUpdates++;
                        }
                        existingAction.RepoUrl = action.RepoUrl;
                        existingAction.Verified = action.Verified;
                        newOrUpdatedActions.Add(existingAction);
                    }
                    else
                    {
                        if (repoUrlChanged)
                        {
                            if (!string.IsNullOrWhiteSpace(incomingRepoUrl))
                            {
                                Log.Message($"Updating repoUrl for [{existingAction.Title}] from [{existingAction.RepoUrl}] to [{action.RepoUrl}]");
                                repoUrlUpdates++;
                            }
                            existingAction.RepoUrl = action.RepoUrl;
                        }
                    }
                }
            }

            // Enrich new or updated actions with action type and node version
            await EnrichActionsWithTypeInfo(newOrUpdatedActions);

            var count = existingActions.Where(item => !String.IsNullOrEmpty(item.RepoUrl)).Count();
            Log.Message($"Found [{existingActions.Count}] unique actions with [{count}] repo urls for query [{query}] in {(DateTime.Now - started).TotalMinutes:N2} minutes", logsummary: true);
            Log.Message($"Summary for query [{query}]: fetched {actions.Count} actions and updated {repoUrlUpdates} repo urls.", logsummary: true);

            // store the new information:
            Storage.SaveJson(existingActions, storeFileName);

            return actions;
        }

        private static List<GitHubAction> GetAllActions(string searchUrl)
        {
            return GetAllActionsAsync(searchUrl).GetAwaiter().GetResult();
        }

        // Builds a lookup of the actions we already know about, keyed by their (normalized)
        // marketplace detail-page url, so ParseActionAsync can find a known RepoUrl to check via
        // the GitHub API instead of opening the detail page with Playwright.
        internal static Dictionary<string, GitHubAction> BuildExistingActionsByUrlLookup(List<GitHubAction> existingActions)
        {
            var lookup = new Dictionary<string, GitHubAction>(StringComparer.OrdinalIgnoreCase);
            foreach (var action in existingActions)
            {
                if (string.IsNullOrWhiteSpace(action.Url))
                {
                    continue;
                }

                // if duplicate urls exist, prefer the most recently updated entry
                if (!lookup.TryGetValue(action.Url, out var current) ||
                    (action.Updated ?? DateTime.MinValue) > (current.Updated ?? DateTime.MinValue))
                {
                    lookup[action.Url] = action;
                }
            }

            return lookup;
        }

        internal static Task<List<GitHubAction>> GetAllActionsAsync(string searchUrl)
        {
            return GetAllActionsAsync(searchUrl, null, null);
        }

        internal static async Task<List<GitHubAction>> GetAllActionsAsync(string searchUrl, IReadOnlyDictionary<string, GitHubAction> existingActionsByUrl, GitHubReleaseApiClient apiClient)
        {
            try
            {
                var actions = await ScrapeGitHubMarketPlaceAsync(searchUrl, existingActionsByUrl, apiClient);

                return actions;
            }
            catch (Exception e)
            {
                Log.Message($"Error getting all actions from GitHub marketplace for searchUrl [{searchUrl}]: {e.Message}");
                // Exit with error code to fail the job
                Environment.Exit(1);
            }
            return [];
        }

        private static async Task<List<GitHubAction>> ScrapeGitHubMarketPlaceAsync(string searchUrl, IReadOnlyDictionary<string, GitHubAction> existingActionsByUrl, GitHubReleaseApiClient apiClient)
        {
            var started = DateTime.Now;
            Console.WriteLine("Running");

            using var playwright = await Playwright.CreateAsync();
            var browser = await GetBrowser(playwright);
            var context = await browser.NewContextAsync();
            var page = await context.NewPageAsync();

            try
            {
                await page.GotoAsync(searchUrl);
                var sb = new StringBuilder();
                var actionList = await ScrapePageAsync(page, 1, sb, existingActionsByUrl, apiClient);
                var emptyRepoUrl = actionList.Where(x => String.IsNullOrEmpty(x.RepoUrl)).Count();

                Log.Message($"Found {actionList.Count} actions for search url [{searchUrl}] in {(DateTime.Now - started).TotalMinutes:N2} minutes, with [{emptyRepoUrl}] not filled repo urls", logsummary: true);
                return actionList;
            }
            catch (Exception e)
            {
                Log.Message($"Error checking the page: {e.Message}");
            }
            finally
            {
                await page.CloseAsync();
                await context.CloseAsync();
                await browser.CloseAsync();
            }

            return [];
        }

        private static async Task<IBrowser> GetBrowser(IPlaywright playwright)
        {
            var launchOptions = new BrowserTypeLaunchOptions();
            Console.WriteLine("Initializing Playwright Chromium browser");
            var ciValue = Environment.GetEnvironmentVariable("CI");
            var codespacesValue = Environment.GetEnvironmentVariable("CODESPACES");
            Console.WriteLine($"CI environment?: [{ciValue}]");
            Console.WriteLine($"Codespaces environment?: [{codespacesValue}]");
            Console.WriteLine($"Debugger attached?: {Debugger.IsAttached}");

            var headlessOverride = Environment.GetEnvironmentVariable("PLAYWRIGHT_HEADLESS");
            if (!string.IsNullOrWhiteSpace(headlessOverride) && bool.TryParse(headlessOverride, out var headlessEnvironmentOverride))
            {
                launchOptions.Headless = headlessEnvironmentOverride;
                Console.WriteLine($"Using headless override from PLAYWRIGHT_HEADLESS = {headlessEnvironmentOverride}");
            }
            else
            {
                var runningInCi = !string.IsNullOrWhiteSpace(ciValue);
                var runningInCodespaces = !string.IsNullOrWhiteSpace(codespacesValue);
                var debuggerAttached = Debugger.IsAttached;

                launchOptions.Headless = !debuggerAttached || runningInCi || runningInCodespaces;

                if (launchOptions.Headless == true)
                {
                    Console.WriteLine("Running headless (CI, Codespaces, or debugger not attached)");
                }
                else
                {
                    Console.WriteLine("Debugger attached and no CI/Codespaces; running headed browser");
                }
            }

            launchOptions.Args = new[] { "--no-sandbox", "--disable-dev-shm-usage" };

            Console.WriteLine("Creating Chromium browser");
            var browser = await playwright.Chromium.LaunchAsync(launchOptions);
            Console.WriteLine("Chromium browser created");
            return browser;
        }

        private static List<GitHubAction> ScrapePage(IPage page, int pageNumber, StringBuilder logger)
        {
            return ScrapePageAsync(page, pageNumber, logger, null, null).GetAwaiter().GetResult();
        }

        internal static async Task<List<GitHubAction>> ScrapePageAsync(IPage page, int pageNumber, StringBuilder logger, IReadOnlyDictionary<string, GitHubAction> existingActionsByUrl, GitHubReleaseApiClient apiClient)
        {
            var actionList = new List<GitHubAction>();
            try
            {
                await ScrollPaginatorIntoView(page);

                // Scrape the page
                var actionHrefs = await GetResultHrefsAsync(page);

                Log.Message($"Page {pageNumber}: Found {actionHrefs.Length} actions, current url: {page.Url}", logger);

                foreach (var actionHref in actionHrefs)
                {
                    var (ghAction, usedMarketplacePage) = await ParseActionAsync(actionHref, page, existingActionsByUrl, apiClient);
                    if (usedMarketplacePage)
                    {
                        Thread.Sleep(2000); // try to cut down on ratelimit messages - only needed when we actually loaded a marketplace page
                    }
                    if (ghAction != null)
                    {
                        actionList.Add(ghAction);

                        logger.AppendLine($"\tFound action:{ghAction.Url}, {ghAction.Title}, {ghAction.Publisher}, Version:{ghAction.Version}, RepoUrl: {ghAction.RepoUrl}, Verified: {ghAction.Verified}");
                    }
                }

                // find the 'next' button using the new paginator markup
                var paginatorSelector = "nav[aria-label='Pagination']";
                var nextButtonLocator = page.Locator($"{paginatorSelector} a[rel='next']");
                if (await nextButtonLocator.CountAsync() > 0)
                {
                    var nextButton = nextButtonLocator.First;

                    // Detect disabled/hidden state instead of waiting for a timeout at the last page
                    var ariaDisabled = await nextButton.GetAttributeAsync("aria-disabled");
                    var ariaHidden = await nextButton.GetAttributeAsync("aria-hidden");
                    var nextHref = await nextButton.GetAttributeAsync("href");
                    var nextUnavailable = string.Equals(ariaDisabled, "true", StringComparison.OrdinalIgnoreCase)
                                          || string.Equals(ariaHidden, "true", StringComparison.OrdinalIgnoreCase)
                                          || string.IsNullOrWhiteSpace(nextHref);

                    if (nextUnavailable)
                    {
                        Log.Message("Next button is disabled or missing a link; reached the final page of results.", logger);
                        return actionList;
                    }

                    var currentPageLocator = page.Locator($"{paginatorSelector} a[aria-current='page']").First;
                    string currentPageNumber = null;
                    if (await currentPageLocator.CountAsync() > 0)
                    {
                        currentPageNumber = (await currentPageLocator.InnerTextAsync())?.Trim();
                    }

                    Log.Message($"Navigating to next page from current page label [{currentPageNumber ?? "unknown"}]", logger);

                    // most actions no longer load a page of their own, so pace the search pages to prevent ratelimiting
                    await Task.Delay(2000);
                    var previousHrefs = await GetResultHrefsAsync(page);
                    await nextButton.ClickAsync(new LocatorClickOptions { Timeout = 10000 });

                    if (!await WaitForNextResultsAsync(page, $"{paginatorSelector} a[aria-current='page']", currentPageNumber, previousHrefs))
                    {
                        Log.Message("The results of the next page did not show in time; loading that page directly", logger);
                        await page.GotoAsync(new Uri(new Uri(page.Url), nextHref).ToString());
                    }

                    await ScrollPaginatorIntoView(page);

                    if (!string.IsNullOrWhiteSpace(currentPageNumber))
                    {
                        var updatedPageLocator = page.Locator($"{paginatorSelector} a[aria-current='page']").First;
                        if (await updatedPageLocator.CountAsync() > 0)
                        {
                            var updatedPageNumber = (await updatedPageLocator.InnerTextAsync())?.Trim();
                            if (string.Equals(updatedPageNumber, currentPageNumber, StringComparison.OrdinalIgnoreCase))
                            {
                                Log.Message($"Pagination still shows the same current page [{updatedPageNumber}]. Stopping to avoid duplicate scraping.", logger);
                                return actionList;
                            }
                        }
                    }

                    // scrape the new page again
                    actionList.AddRange(await ScrapePageAsync(page, pageNumber + 1, logger, existingActionsByUrl, apiClient));
                }
                else
                {
                    Log.Message($"Next button not found, current url = [{page.Url}] on pageNumber [{pageNumber}]", logger);
                }
            }
            catch (Exception e)
            {
                Log.Message($"Error scraping page {pageNumber}. Exception message: {e.Message}{Environment.NewLine}{e.InnerException?.Message}");
                Log.Message($"Logs for run with url [{page.Url}]:");
                Log.Message(logger.ToString());
                await SaveScreenshot(page, $"Error_Page_{pageNumber}_{DateTime.UtcNow:yyyyMMdd_HHmmss}.png");
            }

            return actionList;
        }

        // Reads all result links in one call. Reading them one by one is not safe, since the page can
        // replace its results in between.
        private static Task<string[]> GetResultHrefsAsync(IPage page)
        {
            return page.EvaluateAsync<string[]>($"() => {ResultHrefsScript}");
        }

        // The marketplace updates the url and the paginator right after the click, but keeps showing the
        // results of the previous page until the new ones are loaded. The network can be idle in between,
        // so wait until the result links themselves have changed.
        private static async Task<bool> WaitForNextResultsAsync(IPage page, string currentPageSelector, string previousPageNumber, string[] previousHrefs)
        {
            try
            {
                await page.WaitForFunctionAsync(
                    $@"args => {{
                        const current = document.querySelector(args.selector);
                        const hrefs = {ResultHrefsScript};
                        return current && current.textContent.trim() !== args.previousPage
                            && hrefs.length > 0 && hrefs.join() !== args.previousHrefs;
                    }}",
                    new { selector = currentPageSelector, previousPage = previousPageNumber, previousHrefs = string.Join(",", previousHrefs) },
                    new PageWaitForFunctionOptions { Timeout = 10000 });
                return true;
            }
            catch (Exception e) when (e is TimeoutException or PlaywrightException)
            {
                return false;
            }
        }

        private static async Task ScrollPaginatorIntoView(IPage page)
        {
            var timeoutDurationSeconds = Debugger.IsAttached ? 10000 : 5000;
            var elementName = "nav";
            var elementAriaLabel = "Pagination";
            var selector = $"{elementName}[aria-label='{elementAriaLabel}']";

            try
            {
                var paginator = page.Locator(selector);
                await paginator.WaitForAsync(new LocatorWaitForOptions { Timeout = timeoutDurationSeconds, State = WaitForSelectorState.Visible });
                await paginator.ScrollIntoViewIfNeededAsync();
            }
            catch
            {
                try
                {
                    // wait some time and retry
                    await Task.Delay(1000);
                    var paginator = page.Locator(selector);
                    await paginator.WaitForAsync(new LocatorWaitForOptions { Timeout = timeoutDurationSeconds, State = WaitForSelectorState.Visible });
                    await paginator.ScrollIntoViewIfNeededAsync();
                }
                catch
                {
                    // if we can't find the paginator, just continue
                    Log.Message($"Paginator not found, continuing without scrolling");
                    return;
                }
            }

            try
            {
                var bannerClassName = "hx_cookie-banner";
                var banner = page.Locator($".{bannerClassName}");
                if (await banner.CountAsync() > 0)
                {
                    await banner.EvaluateAsync("el => el.style.display = 'none'");
                }
            }
            catch
            {
                // nom nom nom
            }
        }

        private static GitHubAction ParseAction(string href, IPage page)
        {
            return ParseActionAsync(href, page, null, null).GetAwaiter().GetResult().Action;
        }

        private static async Task<(GitHubAction Action, bool UsedMarketplacePage)> ParseActionAsync(string href, IPage page, IReadOnlyDictionary<string, GitHubAction> existingActionsByUrl, GitHubReleaseApiClient apiClient)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(href))
                {
                    return (null, false);
                }

                var url = NormalizeMarketplaceUrl(href);

                // Fast path: for actions we already know about with a repo url, check for a
                // version change via the GitHub REST API instead of opening a Playwright detail
                // page. Falls through to the full page scrape below when the action is new, has
                // no known repo url, or the API lookup could not be completed (rate limited, no
                // releases/tags found, network error, etc).
                if (existingActionsByUrl != null && apiClient != null &&
                    existingActionsByUrl.TryGetValue(url, out var existingAction) &&
                    !string.IsNullOrWhiteSpace(existingAction.RepoUrl))
                {
                    var lookup = await apiClient.GetLatestVersionAsync(existingAction.RepoUrl);
                    if (lookup.Success)
                    {
                        Log.Message($"Found version [{lookup.Version}] for url [{url}] via GitHub API (RepoUrl [{existingAction.RepoUrl}]), skipped marketplace page load");
                        return (new GitHubAction
                        {
                            Url = url,
                            Title = existingAction.Title,
                            Publisher = existingAction.Publisher,
                            Version = lookup.Version,
                            Updated = DateTime.UtcNow,
                            RepoUrl = existingAction.RepoUrl,
                            Verified = existingAction.Verified,
                            ActionType = existingAction.ActionType,
                            NodeVersion = existingAction.NodeVersion
                        }, false);
                    }

                    if (lookup.RateLimited)
                    {
                        Log.Message($"GitHub API rate limit reached; falling back to marketplace page for [{url}]");
                    }
                    // otherwise: no releases/tags found or a transient API error - fall back below
                }

                var title = "content";
                var publisher = "";

                // open the url in a new tab by using page context
                var context = page.Context;
                var newPage = await context.NewPageAsync();

                var version = "";
                var actionRepoUrl = "";
                var verified = false;

                await newPage.GotoAsync(url);
                await Task.Delay(2000);

                var pageTitle = await newPage.TitleAsync();
                if (pageTitle.StartsWith("about:blank"))
                {
                    await Task.Delay(2000); // we need more time for the page to load
                    pageTitle = await newPage.TitleAsync();
                }

                if (!pageTitle.StartsWith("Page not found"))
                {
                    // act
                    try
                    {
                        // check if the "Verified creator" label exists
                        try
                        {
                            var verifiedCreatorLocator = newPage.Locator("[aria-label='Manually verified']");
                            if (await verifiedCreatorLocator.CountAsync() > 0)
                            {
                                verified = true;
                            }
                        }
                        catch
                        {
                            // verified creator label not found, use default value
                        }

                        version = await ActionPageInteraction.GetVersionFromAction(newPage);
                        Log.Message($"Found version [{version}] for url [{url}]");
                        const int maxRepoUrlAttempts = 3;
                        for (var attempt = 1; attempt <= maxRepoUrlAttempts; attempt++)
                        {
                            try
                            {
                                actionRepoUrl = await ActionPageInteraction.GetRepoFromAction(newPage);
                                if (string.IsNullOrEmpty(actionRepoUrl))
                                    throw new Exception("Did not find action repo url");

                                actionRepoUrl = NormalizeGithubUrl(actionRepoUrl);
                                Log.Message($"Found repoUrl [{actionRepoUrl}] for url [{url}]");
                                break;
                            }
                            catch (Exception e)
                            {
                                if (attempt >= maxRepoUrlAttempts)
                                {
                                    var debugFilePath = await SavePageContentForDebugging(newPage, url);
                                    Log.Message($"Error loading action repo url for action with url [{url}] after {attempt} attempt(s): {e.Message}, Page title:{pageTitle}, the version we got is: [{version}]. Page HTML saved to [{debugFilePath}] for troubleshooting (uploaded as a CI artifact on failure).");
                                }
                                else
                                {
                                    Log.Message($"Attempt {attempt}/{maxRepoUrlAttempts} failed to load action repo url for [{url}]: {e.Message}. Retrying...");
                                    await Task.Delay(1000 * attempt);
                                    await newPage.ReloadAsync();
                                    await Task.Delay(2000);
                                }
                            }
                        }

                        publisher = GetPublisher(actionRepoUrl);

                        title = await ActionPageInteraction.GetTitleFromAction(newPage);
                        Log.Message($"Found title [{title}] for url [{url}]");
                    }
                    catch (Exception e)
                    {
                        Log.Message($"Error loading version for action with url [{url}]: {e.Message}, Page title:{pageTitle}");
                    }
                }
                else
                {
                    Log.Message($"Action detail page 404's with url [{url}], Page title:{pageTitle}");
                }

                // closing the new page
                await newPage.CloseAsync();

                return (new GitHubAction
                {
                    Url = url,
                    Title = title,
                    Publisher = publisher,
                    Version = version,
                    Updated = DateTime.UtcNow,
                    RepoUrl = actionRepoUrl,
                    Verified = verified,
                    ActionType = null,  // Will be populated later for new/updated actions only
                    NodeVersion = null  // Will be populated later for new/updated actions only
                }, true);
            }
            catch (Exception e)
            {
                Log.Message($"Error parsing action: {e.Message}");
                return (null, false);
            }
        }

        private static string NormalizeMarketplaceUrl(string href)
        {
            if (string.IsNullOrWhiteSpace(href))
            {
                return href;
            }

            if (Uri.TryCreate(href, UriKind.Absolute, out var absolute))
            {
                // Handle scheme-relative URLs (e.g. //github.com/...) that TryCreate marks as absolute.
                if (string.IsNullOrWhiteSpace(absolute.Scheme))
                {
                    return new Uri(new Uri("https://github.com"), absolute.PathAndQuery + absolute.Fragment).ToString();
                }

                if (absolute.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
                    absolute.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
                {
                    return absolute.ToString();
                }

                if (absolute.Scheme.Equals("file", StringComparison.OrdinalIgnoreCase))
                {
                    // GitHub sometimes rewrites anchors to file:// when scripts fail to load behind strict egress rules.
                    // Treat these as relative marketplace paths so navigation still points to github.com.
                    var normalizedPath = absolute.AbsolutePath;
                    if (!string.IsNullOrWhiteSpace(normalizedPath))
                    {
                        return new Uri(new Uri("https://github.com"), normalizedPath).ToString();
                    }
                }
            }

            if (href.StartsWith("//", StringComparison.Ordinal))
            {
                return "https:" + href;
            }

            var baseUri = new Uri("https://github.com");
            var combined = new Uri(baseUri, href);
            return combined.ToString();
        }

        private static string NormalizeGithubUrl(string href)
        {
            if (string.IsNullOrWhiteSpace(href))
            {
                return href;
            }

            if (Uri.TryCreate(href, UriKind.Absolute, out var absolute))
            {
                if (string.IsNullOrWhiteSpace(absolute.Scheme))
                {
                    return new Uri(new Uri("https://github.com"), absolute.PathAndQuery + absolute.Fragment).ToString();
                }

                if (absolute.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
                    absolute.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
                {
                    return absolute.ToString();
                }

                if (absolute.Scheme.Equals("file", StringComparison.OrdinalIgnoreCase))
                {
                    var normalizedPath = absolute.AbsolutePath;
                    if (!string.IsNullOrWhiteSpace(normalizedPath))
                    {
                        return new Uri(new Uri("https://github.com"), normalizedPath).ToString();
                    }
                }
            }

            if (href.StartsWith("//", StringComparison.Ordinal))
            {
                return "https:" + href;
            }

            if (Uri.TryCreate(new Uri("https://github.com"), href, out var combined))
            {
                return combined.ToString();
            }

            return href;
        }

        private static string GetPublisher(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return string.Empty;
            }

            var normalizedUrl = NormalizeGithubUrl(url);
            if (!Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var uri))
            {
                return string.Empty;
            }

            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length > 0)
            {
                return segments[0];
            }

            return string.Empty;
        }

        private static async Task SaveScreenshot(IPage page, string fileName)
        {
            try
            {
                await page.ScreenshotAsync(new PageScreenshotOptions { Path = fileName });
                Log.Message($"Screenshot saved to {fileName}");
            }
            catch (Exception ex)
            {
                Log.Message($"Error saving screenshot: {ex.Message}");
            }
        }

        // saves the full page HTML to a file instead of dumping it into the console/CI logs,
        // so CI can pick the folder up and upload it as an artifact for troubleshooting.
        private static async Task<string> SavePageContentForDebugging(IPage page, string url)
        {
            try
            {
                var debugHtmlDirectory = Path.Combine("TestResults", "DebugHtml");
                Directory.CreateDirectory(debugHtmlDirectory);

                var safeName = string.Join("_", url.Split(Path.GetInvalidFileNameChars()));
                if (safeName.Length > 100)
                {
                    safeName = safeName.Substring(0, 100);
                }

                var fileName = $"{DateTime.UtcNow:yyyyMMdd_HHmmss}_{safeName}.html";
                var filePath = Path.Combine(debugHtmlDirectory, fileName);

                var source = await page.ContentAsync();
                await File.WriteAllTextAsync(filePath, source);

                return filePath;
            }
            catch (Exception ex)
            {
                Log.Message($"Error saving page content for debugging: {ex.Message}");
                return "<failed to save>";
            }
        }
    }
}
