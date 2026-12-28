using GitHubActionsNews;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using News.Library;
using System;
using System.Collections.Generic;
using System.Linq;

namespace GitHubActionsNews.Tests
{
    [TestClass]
    public class Consolidate_Tests
    {
        private static readonly DateTime Start = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

        private static GitHubAction Action(int id, string version, int updatedMinute = 0) => new GitHubAction
        {
            Url = $"https://github.com/marketplace/actions/action-{id}",
            Title = $"Action {id}",
            Publisher = "publisher",
            RepoUrl = $"https://github.com/publisher/action-{id}",
            Version = version,
            Updated = Start.AddMinutes(updatedMinute)
        };

        private static List<string> Urls(IEnumerable<GitHubAction> actions) => actions.Select(item => item.Url).ToList();

        [TestMethod]
        public void DetermineChanges_ReportsMoreThan26Changes_InOneRun()
        {
            var previous = Enumerable.Range(0, 60).Select(id => Action(id, "v1")).ToList();
            var current = Enumerable.Range(0, 60).Select(id => Action(id, "v2", 1)).ToList();

            var result = Consolidate.DetermineChanges(current, previous, Consolidate.MaxNotificationsPerRun);

            Assert.AreEqual(60, result.Reported.Count);
            Assert.AreEqual(0, result.DeferredCount);
            CollectionAssert.AreEqual(current, result.Baseline);
        }

        [TestMethod]
        public void DetermineChanges_ReportsEveryChangeExactlyOnce_OverSeveralRuns()
        {
            // 150 updated, 100 new and 10 unchanged actions
            var baseline = Enumerable.Range(0, 160).Select(id => Action(id, "v1")).ToList();
            var current = Enumerable.Range(0, 150).Select(id => Action(id, "v2", 1))
                .Concat(Enumerable.Range(150, 10).Select(id => Action(id, "v1")))
                .Concat(Enumerable.Range(160, 100).Select(id => Action(id, "v1", 1)))
                .ToList();

            var reported = new List<GitHubAction>();
            var reportedPerRun = new List<int>();
            for (var run = 0; run < 4; run++)
            {
                var result = Consolidate.DetermineChanges(current, baseline, Consolidate.MaxNotificationsPerRun);
                reported.AddRange(result.Reported.Select(change => change.Current));
                reportedPerRun.Add(result.Reported.Count);
                baseline = result.Baseline;
            }

            CollectionAssert.AreEqual(new[] { 100, 100, 50, 0 }, reportedPerRun);
            CollectionAssert.AreEquivalent(Urls(current.Where(item => item.Updated > Start)), Urls(reported));
            CollectionAssert.AreEqual(current, baseline);
        }

        [TestMethod]
        public void DetermineChanges_KeepsDeferredActionsAtTheirPreviousState()
        {
            var previous = new List<GitHubAction> { Action(1, "v1"), Action(2, "v1") };
            var current = new List<GitHubAction> { Action(1, "v2", 1), Action(2, "v2", 2), Action(3, "v1", 3) };

            var result = Consolidate.DetermineChanges(current, previous, 1);

            Assert.AreSame(current[0], result.Reported.Single().Current);
            Assert.AreEqual(2, result.DeferredCount);
            // reported: current state, deferred update: previous state, deferred new action: not in the baseline
            CollectionAssert.AreEqual(new List<GitHubAction> { current[0], previous[1] }, result.Baseline);
        }

        [TestMethod]
        public void DetermineChanges_ReportsOldestChangesFirst()
        {
            var previous = Enumerable.Range(0, 3).Select(id => Action(id, "v1")).ToList();
            var current = new List<GitHubAction> { Action(0, "v2", 3), Action(1, "v2", 1), Action(2, "v2", 2) };

            var result = Consolidate.DetermineChanges(current, previous, 2);

            CollectionAssert.AreEqual(new List<GitHubAction> { current[1], current[2] }, result.Reported.Select(change => change.Current).ToList());
        }

        [TestMethod]
        public void DetermineChanges_IgnoresVersionsThatFailedToLoad()
        {
            var previous = new List<GitHubAction> { Action(1, "v1"), Action(2, Constants.ErrorText), Action(3, "v1"), Action(4, "V1") };
            var current = new List<GitHubAction> { Action(1, Constants.ErrorText, 1), Action(2, "v2", 1), Action(3, "", 1), Action(4, "v1", 1) };

            var result = Consolidate.DetermineChanges(current, previous, Consolidate.MaxNotificationsPerRun);

            Assert.AreEqual(0, result.Reported.Count);
            CollectionAssert.AreEqual(current, result.Baseline);
        }

        [TestMethod]
        public void DetermineChanges_WithoutPreviousOverview_OnlyStoresTheBaseline()
        {
            var current = Enumerable.Range(0, 30).Select(id => Action(id, "v1")).ToList();

            var result = Consolidate.DetermineChanges(current, new List<GitHubAction>(), Consolidate.MaxNotificationsPerRun);

            Assert.AreEqual(0, result.Reported.Count);
            CollectionAssert.AreEqual(current, result.Baseline);
        }
    }
}
