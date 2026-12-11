using System;
using System.Threading.Tasks;
using News.Library;
using NUnit.Framework;
using Microsoft.Azure.Storage;

namespace Tests
{
    public class StorageTests
    {
        private const string Sas = "sv=2023-11-03&sp=rcwl&sr=c&skoid=synthetic-object&sktid=synthetic-tenant&sig=synthetic%2Bsignature";

        [Test]
        public async Task ContainerSasTargetsSpecifiedContainerWithoutInitializingIt()
        {
            var container = await Storage.CreateBlobContainerAsync($"https://example.blob.core.windows.net/other-container?{Sas}");

            Assert.That(container.Name, Is.EqualTo("other-container"));
            Assert.That(container.Uri.AbsoluteUri, Is.EqualTo("https://example.blob.core.windows.net/other-container"));
            var blob = container.GetBlockBlobReference("test.json");
            var signedUri = container.ServiceClient.Credentials.TransformUri(blob.Uri);
            Assert.That(signedUri.AbsolutePath, Is.EqualTo("/other-container/test.json"));
            Assert.That(signedUri.Query, Does.Contain("sig=synthetic%2Bsignature").IgnoreCase);
            Assert.That(signedUri.Query, Does.Contain("skoid=synthetic-object"));
            Assert.That(signedUri.Query, Does.Contain("sktid=synthetic-tenant"));
        }

        [Test]
        public void ConnectionStringStillTargetsDataContainer()
        {
            var container = Storage.ParseBlobContainer("UseDevelopmentStorage=true", out var isContainerSas);

            Assert.That(isContainerSas, Is.False);
            Assert.That(container.Name, Is.EqualTo("data"));
            Assert.That(container.Uri.AbsolutePath, Does.EndWith("/data"));
        }

        [Test]
        public void SasConnectionStringStillTargetsDataContainer()
        {
            var container = Storage.ParseBlobContainer(
                $"BlobEndpoint=https://example.blob.core.windows.net/;SharedAccessSignature={Sas}",
                out var isContainerSas);

            Assert.That(isContainerSas, Is.False);
            Assert.That(container.Uri.AbsoluteUri, Is.EqualTo("https://example.blob.core.windows.net/data"));
            Assert.That(container.ServiceClient.Credentials.TransformUri(container.Uri).Query, Does.Contain("sig="));
        }

        [TestCase("https://example.blob.core.windows.net/container/blob?sv=1&sr=c&sig=secret")]
        [TestCase("https://example.blob.core.windows.net/container?sv=1&sr=b&sig=secret")]
        [TestCase("https://example.blob.core.windows.net/container?sv=1&sr=c")]
        [TestCase("https://example.blob.core.windows.net/container?sv=1&sr=c&sig=secret&sig=other")]
        [TestCase("http://example.blob.core.windows.net/container?sv=1&sr=c&sig=secret")]
        [TestCase("sv=1&sr=c&sig=secret")]
        [TestCase("AccountName=secret;AccountKey=invalid")]
        [TestCase("https://example.blob.core.windows.net/?sv=1&sr=c&sig=secret")]
        public void InvalidConfigurationFailsWithoutExposingCredentials(string value)
        {
            var error = Assert.Throws<ConfigurationException>(() => Storage.ParseBlobContainer(value, out _));
            Assert.That(error.ToString(), Does.Not.Contain("secret"));
            Assert.That(error.ToString(), Does.Not.Contain(value));
        }

        [Test]
        public void StorageErrorsDoNotExposeCredentialDetails()
        {
            var original = new StorageException(null, "sig=secret", new Exception("AccountKey=secret"));
            var error = Storage.SafeStorageException(original);

            Assert.That(error.ToString(), Does.Not.Contain("secret"));
            Assert.That(error.InnerException, Is.Null);
        }
    }
}
