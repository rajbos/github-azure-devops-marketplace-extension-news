using GitHubActionsNews;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace GitHubActionsNews.Tests
{
    // Routes requests to a queue of canned responses, keyed by the requested url, so the API
    // client can be tested without making real network calls.
    internal class FakeHttpMessageHandler : HttpMessageHandler
    {
        private readonly Queue<(string UrlContains, HttpResponseMessage Response)> _responses = new();
        public List<string> RequestedUrls { get; } = new();

        public void Enqueue(string urlContains, HttpResponseMessage response)
        {
            _responses.Enqueue((urlContains, response));
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestedUrls.Add(request.RequestUri.ToString());

            if (_responses.Count == 0)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            var (urlContains, response) = _responses.Dequeue();
            if (!string.IsNullOrEmpty(urlContains) && !request.RequestUri.ToString().Contains(urlContains))
            {
                throw new InvalidOperationException($"Unexpected request to [{request.RequestUri}], expected it to contain [{urlContains}]");
            }

            return Task.FromResult(response);
        }
    }

    [TestClass]
    public class GitHubReleaseApiClient_Tests
    {
        private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string body, int? rateLimitRemaining = 5000)
        {
            var response = new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(body ?? string.Empty)
            };
            if (rateLimitRemaining.HasValue)
            {
                response.Headers.Add("X-RateLimit-Remaining", rateLimitRemaining.Value.ToString());
            }
            return response;
        }

        [TestMethod]
        public async Task GetLatestVersionAsync_ReturnsTagFromReleasesLatest()
        {
            var handler = new FakeHttpMessageHandler();
            handler.Enqueue("/releases/latest", JsonResponse(HttpStatusCode.OK, "{\"tag_name\":\"v4.2.0\"}"));
            var client = new GitHubReleaseApiClient(new HttpClient(handler), "token");

            var result = await client.GetLatestVersionAsync("https://github.com/actions/checkout");

            Assert.IsTrue(result.Success);
            Assert.AreEqual("v4.2.0", result.Version);
            Assert.IsFalse(result.RateLimited);
            Assert.AreEqual(1, handler.RequestedUrls.Count, "Should only need a single API call when releases/latest succeeds");
        }

        [TestMethod]
        public async Task GetLatestVersionAsync_FallsBackToTags_WhenNoReleaseExists()
        {
            var handler = new FakeHttpMessageHandler();
            handler.Enqueue("/releases/latest", JsonResponse(HttpStatusCode.NotFound, null));
            handler.Enqueue("/tags", JsonResponse(HttpStatusCode.OK, "[{\"name\":\"v1.0.0\"}]"));
            var client = new GitHubReleaseApiClient(new HttpClient(handler), "token");

            var result = await client.GetLatestVersionAsync("https://github.com/owner/repo-with-only-tags");

            Assert.IsTrue(result.Success);
            Assert.AreEqual("v1.0.0", result.Version);
            Assert.AreEqual(2, handler.RequestedUrls.Count);
        }

        [TestMethod]
        public async Task GetLatestVersionAsync_ReturnsUnsuccessful_WhenNoReleasesOrTagsFound()
        {
            var handler = new FakeHttpMessageHandler();
            handler.Enqueue("/releases/latest", JsonResponse(HttpStatusCode.NotFound, null));
            handler.Enqueue("/tags", JsonResponse(HttpStatusCode.OK, "[]"));
            var client = new GitHubReleaseApiClient(new HttpClient(handler), "token");

            var result = await client.GetLatestVersionAsync("https://github.com/owner/empty-repo");

            Assert.IsFalse(result.Success);
            Assert.IsFalse(result.RateLimited);
        }

        [TestMethod]
        public async Task GetLatestVersionAsync_ReturnsNotSuccessful_ForInvalidRepoUrl()
        {
            var handler = new FakeHttpMessageHandler();
            var client = new GitHubReleaseApiClient(new HttpClient(handler), "token");

            var result = await client.GetLatestVersionAsync("not-a-url");

            Assert.IsFalse(result.Success);
            Assert.AreEqual(0, handler.RequestedUrls.Count, "An invalid repo url should never trigger an API call");
        }

        [TestMethod]
        public async Task GetLatestVersionAsync_MarksRateLimited_OnForbiddenResponse()
        {
            var handler = new FakeHttpMessageHandler();
            var forbidden = new HttpResponseMessage(HttpStatusCode.Forbidden);
            forbidden.Headers.Add("Retry-After", "30");
            handler.Enqueue("/releases/latest", forbidden);
            var client = new GitHubReleaseApiClient(new HttpClient(handler), "token");

            var result = await client.GetLatestVersionAsync("https://github.com/owner/repo");

            Assert.IsFalse(result.Success);
            Assert.IsTrue(result.RateLimited);
        }

        [TestMethod]
        public async Task GetLatestVersionAsync_StopsCallingApi_OnceRateLimitRemainingIsLow()
        {
            var handler = new FakeHttpMessageHandler();
            handler.Enqueue("/releases/latest", JsonResponse(HttpStatusCode.OK, "{\"tag_name\":\"v1.0.0\"}", rateLimitRemaining: 10));
            var client = new GitHubReleaseApiClient(new HttpClient(handler), "token");

            var first = await client.GetLatestVersionAsync("https://github.com/owner/repo");
            Assert.IsTrue(first.Success);
            Assert.IsTrue(client.IsRateLimited, "Remaining quota of 10 is below the safety threshold and should already flag as rate limited");

            // second call should short-circuit: rate limit remaining (10) is below the safety threshold
            var second = await client.GetLatestVersionAsync("https://github.com/owner/repo2");

            Assert.IsFalse(second.Success);
            Assert.IsTrue(second.RateLimited);
            Assert.AreEqual(1, handler.RequestedUrls.Count, "No further HTTP calls should be made once the remaining quota is below the safety threshold");
        }

        [TestMethod]
        public async Task GetLatestVersionAsync_CallsApiAgain_AfterTheRateLimitReset()
        {
            var handler = new FakeHttpMessageHandler();
            var low = JsonResponse(HttpStatusCode.OK, "{\"tag_name\":\"v1.0.0\"}", rateLimitRemaining: 10);
            low.Headers.Add("X-RateLimit-Reset", DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeSeconds().ToString());
            handler.Enqueue("/releases/latest", low);
            handler.Enqueue("/releases/latest", JsonResponse(HttpStatusCode.OK, "{\"tag_name\":\"v2.0.0\"}"));
            var client = new GitHubReleaseApiClient(new HttpClient(handler), "token");

            await client.GetLatestVersionAsync("https://github.com/owner/repo");
            var second = await client.GetLatestVersionAsync("https://github.com/owner/repo2");

            Assert.IsTrue(second.Success);
            Assert.AreEqual("v2.0.0", second.Version);
        }

        [TestMethod]
        public async Task Prefetch_ServesReleasesTagsAndMissingRepos_WithoutFurtherCalls()
        {
            var handler = new FakeHttpMessageHandler();
            handler.Enqueue("/graphql", JsonResponse(HttpStatusCode.OK, "{\"data\":{\"r0\":{\"latestRelease\":{\"tagName\":\"v3\"}},\"r1\":{\"latestRelease\":null},\"r2\":null},\"errors\":[{\"type\":\"NOT_FOUND\",\"path\":[\"r2\"]}]}"));
            handler.Enqueue("/graphql", JsonResponse(HttpStatusCode.OK, "{\"data\":{\"r0\":{\"refs\":{\"nodes\":[{\"name\":\"v0.9\"}]}}}}"));
            var client = new GitHubReleaseApiClient(new HttpClient(handler), "token");

            await client.PrefetchLatestVersionsAsync(new[] { "https://github.com/a/release", "https://github.com/A/Release/", "https://github.com/a/tag", "https://github.com/a/gone", null, "" });

            Assert.AreEqual("v3", (await client.GetLatestVersionAsync("https://github.com/a/release")).Version);
            Assert.AreEqual("v0.9", (await client.GetLatestVersionAsync("https://github.com/A/tag")).Version);
            var gone = await client.GetLatestVersionAsync("https://github.com/a/gone");
            Assert.IsFalse(gone.Success);
            Assert.IsFalse(gone.RateLimited);
            Assert.AreEqual(2, handler.RequestedUrls.Count);
        }

        [TestMethod]
        public async Task Prefetch_LeavesUnresolvedRepos_ToTheRegularLookup()
        {
            var handler = new FakeHttpMessageHandler();
            handler.Enqueue("/graphql", JsonResponse(HttpStatusCode.OK, "{\"data\":{\"r0\":null},\"errors\":[{\"message\":\"Something went wrong\"}]}"));
            handler.Enqueue("/releases/latest", JsonResponse(HttpStatusCode.OK, "{\"tag_name\":\"v1\"}"));
            var client = new GitHubReleaseApiClient(new HttpClient(handler), "token");

            await client.PrefetchLatestVersionsAsync(new[] { "https://github.com/a/b" });

            Assert.AreEqual("v1", (await client.GetLatestVersionAsync("https://github.com/a/b")).Version);
        }

        [TestMethod]
        public async Task Prefetch_WaitsForTheRateLimit_AndRetriesTheBatch()
        {
            var handler = new FakeHttpMessageHandler();
            var limited = JsonResponse(HttpStatusCode.OK, "{\"errors\":[{\"type\":\"RATE_LIMITED\"}]}", rateLimitRemaining: 0);
            limited.Headers.Add("X-RateLimit-Reset", DateTimeOffset.UtcNow.AddMinutes(20).ToUnixTimeSeconds().ToString());
            handler.Enqueue("/graphql", limited);
            handler.Enqueue("/graphql", JsonResponse(HttpStatusCode.OK, "{\"data\":{\"r0\":{\"latestRelease\":{\"tagName\":\"v3\"}}}}"));
            var waits = new List<TimeSpan>();
            var client = new GitHubReleaseApiClient(new HttpClient(handler), "token", wait => { waits.Add(wait); return Task.CompletedTask; });

            await client.PrefetchLatestVersionsAsync(new[] { "https://github.com/a/b" });

            Assert.AreEqual(1, waits.Count);
            Assert.IsTrue(waits[0] > TimeSpan.FromMinutes(19) && waits[0] < TimeSpan.FromMinutes(21));
            Assert.AreEqual("v3", (await client.GetLatestVersionAsync("https://github.com/a/b")).Version);
        }

        [TestMethod]
        public async Task Prefetch_StopsWaiting_WhenTheRateLimitKeepsFailing()
        {
            var handler = new FakeHttpMessageHandler();
            for (var i = 0; i < 100; i++)
            {
                handler.Enqueue("/graphql", new HttpResponseMessage(HttpStatusCode.Forbidden));
            }
            var waited = TimeSpan.Zero;
            var client = new GitHubReleaseApiClient(new HttpClient(handler), "token", wait => { waited += wait; return Task.CompletedTask; });

            await client.PrefetchLatestVersionsAsync(new[] { "https://github.com/a/b" });

            Assert.AreEqual(TimeSpan.FromMinutes(65), waited);
        }

        [TestMethod]
        public async Task Prefetch_SplitsAFailingBatch()
        {
            var handler = new FakeHttpMessageHandler();
            handler.Enqueue("/graphql", new HttpResponseMessage(HttpStatusCode.BadGateway));
            var repository = "{\"latestRelease\":{\"tagName\":\"v1\"}}";
            var half = "{\"data\":{" + string.Join(",", Enumerable.Range(0, 50).Select(i => $"\"r{i}\":{repository}")) + "}}";
            handler.Enqueue("/graphql", JsonResponse(HttpStatusCode.OK, half));
            handler.Enqueue("/graphql", JsonResponse(HttpStatusCode.OK, half));
            var client = new GitHubReleaseApiClient(new HttpClient(handler), "token");

            await client.PrefetchLatestVersionsAsync(Enumerable.Range(0, 100).Select(i => $"https://github.com/a/repo{i}"));

            Assert.IsTrue((await client.GetLatestVersionAsync("https://github.com/a/repo99")).Success);
            Assert.AreEqual(3, handler.RequestedUrls.Count);
        }

        [TestMethod]
        public async Task Prefetch_DoesNothing_WithoutAToken()
        {
            var handler = new FakeHttpMessageHandler();
            var client = new GitHubReleaseApiClient(new HttpClient(handler), null);

            await client.PrefetchLatestVersionsAsync(new[] { "https://github.com/a/b" });

            Assert.AreEqual(0, handler.RequestedUrls.Count);
        }

        [TestMethod]
        public void ParseOwnerRepo_ExtractsOwnerAndRepo_FromRepoUrl()
        {
            var (owner, repo) = GitHubReleaseApiClient.ParseOwnerRepo("https://github.com/actions/checkout");

            Assert.AreEqual("actions", owner);
            Assert.AreEqual("checkout", repo);
        }

        [TestMethod]
        public void ParseOwnerRepo_ExtractsOwnerAndRepo_IgnoringTrailingSegments()
        {
            var (owner, repo) = GitHubReleaseApiClient.ParseOwnerRepo("https://github.com/actions/checkout/tree/main");

            Assert.AreEqual("actions", owner);
            Assert.AreEqual("checkout", repo);
        }

        [TestMethod]
        public void ParseOwnerRepo_ReturnsNulls_ForMalformedUrl()
        {
            var (owner, repo) = GitHubReleaseApiClient.ParseOwnerRepo("https://github.com/justowner");

            Assert.IsNull(owner);
            Assert.IsNull(repo);
        }
    }
}
