using News.Library;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace GitHubActionsNews
{
    // Batched version lookups over GraphQL. A query for 100 repositories costs a single point of the
    // GraphQL budget, which is separate from the REST budget. The REST lookups need one or two requests
    // per repository, so 1000 requests per hour can never cover all known actions.
    public partial class GitHubReleaseApiClient
    {
        private const string GraphQlUrl = "https://api.github.com/graphql";
        internal const int PrefetchBatchSize = 100;
        // give up on a failing batch below this size, the repositories in it use the regular lookup
        private const int MinimumBatchSize = 25;
        // the primary limit resets every hour, waiting for that is a lot faster than loading thousands of pages
        private static readonly TimeSpan MaximumPrefetchWait = TimeSpan.FromMinutes(65);

        private const string LatestReleaseSelection = "latestRelease{tagName}";
        // same order as the REST tags endpoint, so both lookups return the same version
        private const string FirstTagSelection = "refs(refPrefix:\"refs/tags/\",first:1,orderBy:{field:ALPHABETICAL,direction:DESC}){nodes{name}}";

        private readonly Func<TimeSpan, Task> _delay;
        private readonly Dictionary<string, string> _prefetchedVersions = new(StringComparer.OrdinalIgnoreCase);
        private TimeSpan _prefetchWaited = TimeSpan.Zero;

        private enum BatchStatus { Completed, Failed, RateLimited, Stop }

        /// <summary>
        /// Loads the latest release (or tag) of all given repositories in batches, for
        /// <see cref="GetLatestVersionAsync"/> to return without a call per repository. Never throws:
        /// repositories that could not be looked up are left to the regular lookup.
        /// </summary>
        public async Task PrefetchLatestVersionsAsync(IEnumerable<string> repoUrls)
        {
            if (_httpClient.DefaultRequestHeaders.Authorization == null)
            {
                Log.Message("No GitHub API token configured, skipping the batched version lookup");
                return;
            }

            var repositories = repoUrls.Select(ParseOwnerRepo)
                                       .Where(item => item.Owner != null && item.Repo != null)
                                       .Select(item => $"{item.Owner}/{item.Repo}")
                                       .Distinct(StringComparer.OrdinalIgnoreCase)
                                       .ToList();

            var started = DateTime.UtcNow;
            _prefetchWaited = TimeSpan.Zero;

            var withoutRelease = new List<string>();
            var completed = await PrefetchAsync(repositories, LatestReleaseSelection, (name, repository) =>
            {
                var version = ExtractReleaseTag(repository);
                if (version == null && repository.ValueKind == JsonValueKind.Object)
                {
                    withoutRelease.Add(name);
                }
                else
                {
                    _prefetchedVersions[name] = version;
                }
            });

            if (completed)
            {
                await PrefetchAsync(withoutRelease, FirstTagSelection,
                    (name, repository) => _prefetchedVersions[name] = ExtractFirstRefName(repository));
            }

            Log.Message($"Looked up [{_prefetchedVersions.Count}] of [{repositories.Count}] repositories in batches in {(DateTime.UtcNow - started).TotalMinutes:N2} minutes, [{_prefetchedVersions.Values.Count(version => version == null)}] without a version", logsummary: true);
        }

        // returns false when the lookup had to stop early
        private async Task<bool> PrefetchAsync(List<string> repositories, string selection, Action<string, JsonElement> store)
        {
            var batches = new Queue<string[]>(repositories.Chunk(PrefetchBatchSize));
            while (batches.Count > 0)
            {
                var batch = batches.Peek();
                var (status, wait) = await FetchBatchAsync(batch, selection, store);
                switch (status)
                {
                    case BatchStatus.Stop:
                        return false;
                    case BatchStatus.RateLimited:
                        if (_prefetchWaited + wait > MaximumPrefetchWait)
                        {
                            Log.Message("GitHub GraphQL rate limit does not reset in time, stopping the batched version lookup");
                            return false;
                        }
                        Log.Message($"GitHub GraphQL rate limit reached, waiting {wait.TotalSeconds:N0} seconds");
                        _prefetchWaited += wait;
                        await _delay(wait);
                        break; // retry the same batch
                    case BatchStatus.Failed:
                        batches.Dequeue();
                        if (batch.Length / 2 >= MinimumBatchSize)
                        {
                            // large queries can time out on the server, smaller ones usually succeed
                            foreach (var half in batch.Chunk((batch.Length + 1) / 2))
                            {
                                batches.Enqueue(half);
                            }
                        }
                        break;
                    default:
                        batches.Dequeue();
                        break;
                }
            }

            return true;
        }

        private async Task<(BatchStatus Status, TimeSpan Wait)> FetchBatchAsync(string[] batch, string selection, Action<string, JsonElement> store)
        {
            try
            {
                using var content = new StringContent(JsonSerializer.Serialize(new { query = BuildQuery(batch, selection) }), Encoding.UTF8, "application/json");
                using var response = await _httpClient.PostAsync(GraphQlUrl, content);

                if (response.StatusCode == HttpStatusCode.Forbidden || response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    return (BatchStatus.RateLimited, GetRateLimitWait(response));
                }
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    Log.Message("GitHub GraphQL API does not accept the token, stopping the batched version lookup");
                    return (BatchStatus.Stop, TimeSpan.Zero);
                }
                if (!response.IsSuccessStatusCode)
                {
                    Log.Message($"Batched version lookup for [{batch.Length}] repositories failed with status [{response.StatusCode}]");
                    return (BatchStatus.Failed, TimeSpan.Zero);
                }

                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var notFound = new HashSet<string>();
                if (document.RootElement.TryGetProperty("errors", out var errors))
                {
                    foreach (var error in errors.EnumerateArray())
                    {
                        var type = error.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : null;
                        if (type == "RATE_LIMITED" || type == "RATE_LIMIT")
                        {
                            return (BatchStatus.RateLimited, GetRateLimitWait(response));
                        }
                        if (type == "NOT_FOUND" && error.TryGetProperty("path", out var path) && path.GetArrayLength() > 0)
                        {
                            notFound.Add(path[0].ToString());
                        }
                    }
                }

                if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                {
                    Log.Message($"Batched version lookup for [{batch.Length}] repositories returned no data");
                    return (BatchStatus.Failed, TimeSpan.Zero);
                }

                for (var i = 0; i < batch.Length; i++)
                {
                    // a null without a NOT_FOUND error is a failed lookup, leave that one to the regular lookup
                    if (data.TryGetProperty($"r{i}", out var repository) &&
                        (repository.ValueKind == JsonValueKind.Object || notFound.Contains($"r{i}")))
                    {
                        store(batch[i], repository);
                    }
                }

                return (BatchStatus.Completed, TimeSpan.Zero);
            }
            catch (Exception e)
            {
                Log.Message($"Error in batched version lookup for [{batch.Length}] repositories: {e.Message}");
                return (BatchStatus.Failed, TimeSpan.Zero);
            }
        }

        private static string BuildQuery(string[] batch, string selection)
        {
            var query = new StringBuilder("query{");
            for (var i = 0; i < batch.Length; i++)
            {
                var parts = batch[i].Split('/');
                query.Append($"r{i}:repository(owner:{JsonSerializer.Serialize(parts[0])},name:{JsonSerializer.Serialize(parts[1])}){{{selection}}} ");
            }
            return query.Append('}').ToString();
        }

        private static TimeSpan GetRateLimitWait(HttpResponseMessage response)
        {
            if (response.Headers.TryGetValues("Retry-After", out var values) && int.TryParse(values.FirstOrDefault(), out var seconds))
            {
                return TimeSpan.FromSeconds(Math.Max(seconds, 1));
            }

            var reset = GetRateLimitReset(response);
            if (reset.HasValue && response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.FirstOrDefault() == "0")
            {
                // some extra seconds for clock differences
                var wait = reset.Value - DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
                return wait > TimeSpan.FromSeconds(5) ? wait : TimeSpan.FromSeconds(5);
            }

            return TimeSpan.FromMinutes(1);
        }

        private static DateTimeOffset? GetRateLimitReset(HttpResponseMessage response)
        {
            return response.Headers.TryGetValues("X-RateLimit-Reset", out var values) && long.TryParse(values.FirstOrDefault(), out var epoch)
                ? DateTimeOffset.FromUnixTimeSeconds(epoch)
                : null;
        }

        private static string ExtractReleaseTag(JsonElement repository)
        {
            return repository.ValueKind == JsonValueKind.Object &&
                   repository.TryGetProperty("latestRelease", out var release) && release.ValueKind == JsonValueKind.Object
                ? NullIfEmpty(release.GetProperty("tagName").GetString())
                : null;
        }

        private static string ExtractFirstRefName(JsonElement repository)
        {
            return repository.ValueKind == JsonValueKind.Object &&
                   repository.TryGetProperty("refs", out var refs) && refs.ValueKind == JsonValueKind.Object &&
                   refs.GetProperty("nodes").GetArrayLength() > 0
                ? NullIfEmpty(refs.GetProperty("nodes")[0].GetProperty("name").GetString())
                : null;
        }

        private static string NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
    }
}
