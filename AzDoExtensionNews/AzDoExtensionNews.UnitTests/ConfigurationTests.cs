using System;
using System.Collections.Generic;
using News.Library;
using NUnit.Framework;

namespace Tests
{
    [NonParallelizable]
    public class ConfigurationTests
    {
        private static readonly string[] TwitterSettings =
        {
            "TwitterConsumerAPIKey",
            "TwitterConsumerAPISecretKey",
            "TwitterAccessToken",
            "TwitterAccessTokenSecret"
        };

        private readonly Dictionary<string, string> originalValues = new Dictionary<string, string>();

        [SetUp]
        public void SetUp()
        {
            foreach (var name in TwitterSettings)
            {
                Set(name, null);
            }

            Set("BlobStorageConnectionString", "UseDevelopmentStorage=true");
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var setting in originalValues)
            {
                Environment.SetEnvironmentVariable(setting.Key, setting.Value);
            }

            originalValues.Clear();
        }

        [Test]
        public void MissingTwitterSettingsDoNotStopTheRun()
        {
            Assert.DoesNotThrow(Configuration.LoadSettings);

            Assert.That(LoadedTwitterSettings(), Is.All.Null);
            Assert.That(Configuration.BlobStorageConnectionString, Is.EqualTo("UseDevelopmentStorage=true"));
        }

        [Test]
        public void TwitterPlaceholdersAreTreatedAsMissing()
        {
            foreach (var name in TwitterSettings)
            {
                Set(name, name);
            }

            Configuration.LoadSettings();

            Assert.That(LoadedTwitterSettings(), Is.All.Null);
        }

        [Test]
        public void ConfiguredTwitterSettingsAreLoaded()
        {
            foreach (var name in TwitterSettings)
            {
                Set(name, $"synthetic-{name}");
            }

            Configuration.LoadSettings();

            Assert.That(LoadedTwitterSettings(), Is.EqualTo(Array.ConvertAll(TwitterSettings, name => $"synthetic-{name}")));
        }

        [Test]
        public void MissingBlobStorageStillStopsTheRunInCi()
        {
            Set("CI", "true");
            // the placeholder counts as not configured
            Set("BlobStorageConnectionString", "BlobStorageConnectionString");

            Assert.Throws<ConfigurationException>(Configuration.LoadSettings);
        }

        private static string[] LoadedTwitterSettings()
        {
            return new[]
            {
                Configuration.TwitterConsumerAPIKey,
                Configuration.TwitterConsumerAPISecretKey,
                Configuration.TwitterAccessToken,
                Configuration.TwitterAccessTokenSecret
            };
        }

        private void Set(string name, string value)
        {
            if (!originalValues.ContainsKey(name))
            {
                originalValues[name] = Environment.GetEnvironmentVariable(name);
            }

            Environment.SetEnvironmentVariable(name, value);
        }
    }
}
