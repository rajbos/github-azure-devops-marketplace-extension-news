using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace GitHubActionsNews
{
    /// <summary>
    /// The number of search results that one matrix job (shard) of the deploy workflow has to process.
    /// The matrix size check workflow reads these files to warn before a shard no longer fits in the job limit.
    /// </summary>
    internal sealed class ShardMetrics
    {
        internal const string DirectoryVariable = "SHARD_METRICS_DIRECTORY";

        [JsonProperty("query")]
        public string Query { get; init; }

        [JsonProperty("results")]
        public int Results => Searches.Values.Sum();

        // results per marketplace search: a single letter runs one search per two letter combination
        [JsonProperty("searches")]
        public SortedDictionary<string, int> Searches { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Writes the metrics to the given directory. Does nothing when no directory is configured.
        /// </summary>
        internal void Save(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                return;
            }

            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, $"shard-metrics-{Query}.json"), JsonConvert.SerializeObject(this));
        }
    }
}
