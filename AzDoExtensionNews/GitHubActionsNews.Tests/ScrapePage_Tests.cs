using GitHubActionsNews;
using Microsoft.Playwright;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using News.Library;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GitHubActionsNews.Tests
{
    // Runs the scraper against a local copy of the marketplace's paging behavior, without network access.
    [TestClass]
    public class ScrapePage_Tests
    {
        // Like the marketplace: a click on 'next' updates the url and the paginator immediately, and only
        // replaces the results after a delay. The last page has fewer links than the ones before it.
        // With 'stuck' the last click never shows the new results; a direct page load does.
        private const string SearchPage = @"<!DOCTYPE html><html><body>
<div id='results'></div>
<nav aria-label='Pagination'><a id='current' aria-current='page' href='#'></a> <a id='next' rel='next'>Next</a></nav>
<script>
  const sizes = [20, 20, 3];
  const stuck = __STUCK__;
  let page = Number(new URLSearchParams(location.search).get('page') || 1);
  const showResults = p => document.getElementById('results').innerHTML = Array.from({ length: sizes[p - 1] },
    (_, i) => `<a href='/marketplace/actions/p${p}-${i + 1}'>action</a> <a href='/publisher'>publisher</a>`).join('');
  const showPaginator = () => {
    document.getElementById('current').textContent = page;
    const next = document.getElementById('next');
    if (page < sizes.length) next.setAttribute('href', `/marketplace?query=x&page=${page + 1}`);
    else { next.removeAttribute('href'); next.setAttribute('aria-disabled', 'true'); }
  };
  document.getElementById('next').addEventListener('click', e => {
    e.preventDefault();
    page++;
    history.pushState({}, '', `/marketplace?query=x&page=${page}`);
    showPaginator();
    const target = page;
    if (!stuck || target < sizes.length) setTimeout(() => showResults(target), 700);
  });
  showResults(page);
  showPaginator();
</script></body></html>";

        [TestMethod]
        [DataRow(false, DisplayName = "Results replaced after the paginator")]
        [DataRow(true, DisplayName = "Last results never replaced after the click")]
        public async Task ScrapePageAsync_ReadsTheResultsOfEveryPage(bool stuck)
        {
            var expected = new[] { 20, 20, 3 }
                .SelectMany((size, index) => Enumerable.Range(1, size).Select(i => $"https://github.com/marketplace/actions/p{index + 1}-{i}"))
                .ToList();

            // all actions are known, so their versions come from the (fake) API and no detail page is loaded
            var existingActions = expected.ToDictionary(url => url, url => new GitHubAction { Url = url, Title = url, RepoUrl = "https://github.com/owner/repo" });
            var apiClient = new GitHubReleaseApiClient(new HttpClient(new LatestReleaseHandler()), "token");

            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Args = new[] { "--no-sandbox" } });
            var page = await browser.NewPageAsync();
            var html = SearchPage.Replace("__STUCK__", stuck ? "true" : "false");
            await page.RouteAsync("**/*", route => route.FulfillAsync(new RouteFulfillOptions { ContentType = "text/html", Body = html }));
            await page.GotoAsync("https://github.com/marketplace?query=x");

            var actions = await Program.ScrapePageAsync(page, 1, new StringBuilder(), existingActions, apiClient);

            CollectionAssert.AreEqual(expected, actions.Select(action => action.Url).ToList());
        }

        private class LatestReleaseHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"tag_name\":\"v1.0.0\"}") });
            }
        }
    }
}
