using News.Library;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace GitHubActionsNews
{
    public static class Consolidate
    {
        private const string FullOverview = "Actions-Full-Overview";
        private const string UpdatedOverview = "Actions-Updated-Overview";

        // The PostNews job creates a blog post per reported action, which takes up to 1.5 minutes each (GitHub API calls
        // and an Ollama summary). 100 posts stay well within the 6-hour job limit and the 8 hours between the runs,
        // while being more than the roughly 60 changes that a regular run finds, so that deferred changes get reported.
        internal const int MaxNotificationsPerRun = 100;

        internal sealed record ActionChange(GitHubAction Current, GitHubAction Previous);

        internal sealed record ConsolidationResult(List<ActionChange> Reported, List<GitHubAction> Baseline, int DeferredCount);

        public static async Task Run(Twitter twitter)
        {
            Log.Message($"Consolidating all current state");
            // download all Actions-**.json files from the storage account
            var updatedActions = (await DownloadAllActionsFiles().ConfigureAwait(false)).ToList();

            // download previous overview
            var allActions = await Storage.DownloadAllFilesThatStartWith<GitHubAction>(FullOverview);

            var result = DetermineChanges(updatedActions, allActions, MaxNotificationsPerRun);
            foreach (var change in result.Reported)
            {
                twitter.SendTweet(GetTweetText(change), "", change.Previous == null ? null : $"Old version: [{change.Previous.Version}]");
            }

            Log.Message($"Reporting [{result.Reported.Count}] new or updated actions in this run, deferred [{result.DeferredCount}] to the next run");

            if (updatedActions.Count > 0)
            {
                // store the updated actions as an extra file
                Storage.SaveJson<GitHubAction>(result.Reported.Select(change => change.Current).ToList(), UpdatedOverview);
                // store current set as overview, without the changes that still have to be reported
                Storage.SaveJson<GitHubAction>(result.Baseline, FullOverview);
            }
            else
            {
                Log.Message($"No new actions found, nothing to store");
            }
        }

        /// <summary>
        /// Compares the current actions with the previous baseline. At most <paramref name="maxNotifications"/> changes are
        /// reported, oldest first. The other changes keep their previous state in the new baseline (or stay out of it when
        /// the action is new), so that the next run detects them again.
        /// </summary>
        internal static ConsolidationResult DetermineChanges(List<GitHubAction> currentActions, List<GitHubAction> previousActions, int maxNotifications)
        {
            if (previousActions == null || previousActions.Count == 0)
            {
                // nothing to compare with: start with the current set as the baseline
                return new ConsolidationResult(new List<ActionChange>(), currentActions, 0);
            }

            var previousByUrl = previousActions.ToLookup(item => item.Url);
            var changes = currentActions
                .Select(action => new ActionChange(action, previousByUrl[action.Url].OrderByDescending(item => item.Updated).FirstOrDefault()))
                .Where(ShouldReport)
                .OrderBy(change => change.Current.Updated)
                .ToList();

            var reported = changes.Take(maxNotifications).ToList();
            var deferred = changes.Skip(maxNotifications).ToDictionary(change => change.Current, change => change.Previous);

            var baseline = currentActions
                .Select(action => deferred.TryGetValue(action, out var previous) ? previous : action)
                .Where(action => action != null)
                .ToList();

            return new ConsolidationResult(reported, baseline, deferred.Count);
        }

        private static bool ShouldReport(ActionChange change)
        {
            var (current, previous) = change;
            if (previous != null)
            {
                if (string.IsNullOrWhiteSpace(current.Version) || current.Version.Equals(previous.Version, StringComparison.InvariantCultureIgnoreCase))
                {
                    return false;
                }

                // only report when nothing went wrong with loading the version text of either the current or the previous version
                if (current.Version.Contains(Constants.ErrorText) || previous.Version?.Contains(Constants.ErrorText) == true)
                {
                    return false;
                }
            }

            return !GetTweetText(change).Contains(Constants.ErrorText);
        }

        private static string GetTweetText(ActionChange change)
        {
            var action = change.Current;
            return change.Previous == null
                ? $"A new GitHub Action has been added to the marketplace!" + Environment.NewLine + Environment.NewLine + $"Check out '{action.Title}' from {action.Publisher}. {action.Url}"
                : $"GitHub Action '{action.Title}' from {action.Publisher} has been updated to version {action.Version}. {action.Url}";
        }

        private static async Task<IEnumerable<GitHubAction>> DownloadAllActionsFiles()
        {
            var started = DateTime.Now;
            Log.Message($"DownloadAllActionsFiles");

            var allActions = await Storage.DownloadAllFilesThatStartWith<GitHubAction>("Actions");
            // de-duplicate
            //var actions = allActions.Distinct(new GitHubActionComparer());
            var actions = OnlyLoadLatestUpdatedPerAction(allActions);

            var count = actions.Where(item => !String.IsNullOrEmpty(item.RepoUrl)).Count();
            Log.Message($"Download all files took {(DateTime.Now - started).TotalSeconds:N2}s, we have {actions.Count()} known actions with [{count}] filled repo urls");

            return actions;
        }

        private static IEnumerable<GitHubAction> OnlyLoadLatestUpdatedPerAction(List<GitHubAction> allActions)
        {
            var notEmpty = allActions.Where(item => !String.IsNullOrEmpty(item.RepoUrl)).Count();
            Log.Message($"De-duplicating the consolidated actions list, starting with [{allActions.Count()}] with [{notEmpty}] filled repo urls");
            var latestVersions = new List<GitHubAction>();
            // order the incoming dataset to get the most recent and filled ones on top
            allActions = allActions.OrderByDescending(item => item.Updated)
                                   .OrderByDescending(item => String.IsNullOrEmpty(item.RepoUrl) ? "" : item.RepoUrl)
                                   .ToList();

            foreach (var action in allActions)
            {
                GitHubAction latest = null;
                if (latestVersions.Any())
                {
                    var latest2 = latestVersions.Where(item => item.Url == action.Url)
                                       .OrderByDescending(item => item.Updated)
                                       .OrderByDescending(item => String.IsNullOrEmpty(item.RepoUrl) ? "" : item.RepoUrl);

                    latest = latest2
                                       .FirstOrDefault();
                }

                // prevent adding it twice
                if (latest == null)
                {
                    latestVersions.Add(action);
                }
            }
            notEmpty = latestVersions.Where(item => !String.IsNullOrEmpty(item.RepoUrl)).Count();
            Log.Message($"End of de-dupe we have [{latestVersions.Count()}] actions with [{notEmpty}] filled repo urls");

            return latestVersions;
        }
    }
}
