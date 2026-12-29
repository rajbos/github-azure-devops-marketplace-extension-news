using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;

namespace GitHubActionsNews.Tests
{
    [TestClass]
    public class ShardMetrics_Tests
    {
        [TestMethod]
        public void Save_WritesTheTotalAndTheResultsPerSearch()
        {
            var directory = Path.Combine(Path.GetTempPath(), $"shard-metrics-{Guid.NewGuid()}");
            try
            {
                var metrics = new ShardMetrics { Query = "g" };
                metrics.Searches["ge"] = 1559;
                metrics.Searches["ga"] = 859;

                metrics.Save(directory);

                var json = JObject.Parse(File.ReadAllText(Path.Combine(directory, "shard-metrics-g.json")));
                Assert.AreEqual("g", (string)json["query"]);
                Assert.AreEqual(2418, (int)json["results"]);
                Assert.AreEqual(1559, (int)json["searches"]["ge"]);
                Assert.AreEqual(859, (int)json["searches"]["ga"]);
            }
            finally
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }

        [TestMethod]
        public void Save_WithoutDirectory_DoesNothing()
        {
            new ShardMetrics { Query = "g" }.Save(null);
        }
    }
}
