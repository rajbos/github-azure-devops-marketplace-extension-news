using Microsoft.Azure.Storage;
using Microsoft.Azure.Storage.Blob;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Linq;
using System.Text.RegularExpressions;

namespace News.Library
{
    public class ActionFile 
    {
        public string FileName { get; set; }
        public List<GitHubAction> Actions { get; set; }
    }
    public static class Storage
    {
        #region LocalStorage

        private static string GetFilePath(string fileName)
        {
            var filePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, $"{fileName}.Json");
            return filePath;
        }

        public static void SaveJson<T>(List<T> extensions, string fileName, bool uploadToAzure = true)
        {
            // rename the old file
            RenameOldFile(fileName);
            
            Log.Message($"Storing [{extensions.Count}] extensions to [{fileName}]");
            var text = JsonConvert.SerializeObject(extensions, Formatting.Indented);
            WriteDataToFile(text, fileName);

            if (uploadToAzure)
            {
                UploadFileAsync(GetFilePath(fileName)).GetAwaiter().GetResult();
            }
        }

        private static void WriteDataToFile(string text, string fileName)
        {
            System.IO.File.WriteAllText(GetFilePath(fileName), text);
            Log.Message($"Wrote all data to file [{fileName}]");
        }

        public static List<T> ReadFromJson<T>(string fileName, string message = "extensions")
        {
            List<T> extensions = null;
            try
            {
                string text = ReadDataFromFile(fileName);

                extensions = JsonConvert.DeserializeObject<List<T>>(text);
                if (typeof(T) == typeof(GitHubAction))
                {
                    var actions = extensions as List<GitHubAction>;
                    var nonEmpty = actions.Where(item => !String.IsNullOrEmpty(item.RepoUrl)).Count();
                    Log.Message($"Found {extensions.Count} previously known {message} with [{nonEmpty}] filled repo urls");
                }
                else
                {
                    Log.Message($"Found {extensions.Count} previously known {message}");
                }
            }
            catch (Exception e)
            {
                // todo:Renaming the file on Storage for backup and analysis and start fresh. 
                Log.Message($"Error loading the file [{fileName}]. Will start as if we have a clean slate Error: {e.Message}");
            }

            return extensions ?? new List<T>();
        }

        private static string ReadDataFromFile(string fileName)
        {
            Log.Message($"Reading data from file [{fileName}]");
            var filePath = GetFilePath(fileName);
            DownloadFileAsync(filePath).GetAwaiter().GetResult();
            var text = File.ReadAllText(filePath);
            return text;
        }

        private static void RenameOldFile(string fileName)
        {
            var fullFileName = $"{fileName}.json";
            var newFileName = $"{GetFileNameTimeStampPrefix()}_{fullFileName}";
            Log.Message($"Renaming file [{fileName}] to [{newFileName}]");
            if (File.Exists(fullFileName))
            {
               File.Move(fullFileName, newFileName);
            }
        }

        public static string GetFileNameTimeStampPrefix()
        {
            return DateTime.UtcNow.ToString("yyyyMMdd_HHmm");
        }

        #endregion
        #region BlobStorage
        private static CloudBlobContainer CloudBlobContainer = null;
        private static async Task<CloudBlobContainer> GetBlobClientAsync(string storageConnectionString)
        {
            if (CloudBlobContainer != null)
            {
                return CloudBlobContainer;
            }

            var container = await CreateBlobContainerAsync(storageConnectionString);
            CloudBlobContainer = container;
            return container;
        }

        internal static async Task<CloudBlobContainer> CreateBlobContainerAsync(string storageConfiguration)
        {
            var container = ParseBlobContainer(storageConfiguration, out var isContainerSas);
            if (!isContainerSas)
            {
                await ExecuteBlobOperationAsync(() => container.CreateIfNotExistsAsync());
            }
            return container;
        }

        private static async Task ExecuteBlobOperationAsync(Func<Task> operation)
        {
            try
            {
                await operation();
            }
            catch (StorageException e)
            {
                throw SafeStorageException(e);
            }
        }

        private static List<IListBlobItem> ListBlobs(CloudBlobContainer container, string prefix)
        {
            try
            {
                return container.ListBlobs(prefix: prefix).ToList();
            }
            catch (StorageException e)
            {
                throw SafeStorageException(e);
            }
        }

        internal static Exception SafeStorageException(StorageException error)
        {
            return new InvalidOperationException($"Azure Blob Storage request failed (HTTP status {error.RequestInformation?.HttpStatusCode ?? 0}).");
        }

        internal static CloudBlobContainer ParseBlobContainer(string storageConfiguration, out bool isContainerSas)
        {
            isContainerSas = false;
            try
            {
                if (Uri.TryCreate(storageConfiguration, UriKind.Absolute, out var uri) &&
                    (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
                {
                    var query = uri.Query.TrimStart('?').Split('&')
                        .Select(part => part.Split(new[] { '=' }, 2))
                        .Where(part => part.Length == 2)
                        .Select(part => new[] { Uri.UnescapeDataString(part[0]), Uri.UnescapeDataString(part[1]) })
                        .ToArray();
                    var resources = query.Where(part => part[0] == "sr").Select(part => part[1]).ToArray();
                    var signatures = query.Where(part => part[0] == "sig").Select(part => part[1]).ToArray();
                    var path = uri.AbsolutePath.Trim('/');
                    if (uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
                        !Regex.IsMatch(path, @"^[a-z0-9](?:[a-z0-9]|-(?!-)){1,61}[a-z0-9]$") ||
                        resources.Length != 1 || resources[0] != "c" ||
                        signatures.Length != 1 || string.IsNullOrWhiteSpace(signatures[0]))
                    {
                        throw new FormatException();
                    }

                    var container = new CloudBlobContainer(uri);
                    isContainerSas = true;
                    return container;
                }

                if (CloudStorageAccount.TryParse(storageConfiguration, out var account))
                {
                    return account.CreateCloudBlobClient().GetContainerReference("data");
                }
            }
            catch (FormatException) { }
            catch (ArgumentException) { }

            throw new ConfigurationException("Invalid blob storage configuration. Provide an Azure Storage connection string or an HTTPS container SAS URL.");
        }

        private static async Task UploadFileAsync(string filePath)
        {
            if (!Configuration.IsBlobStorageConfigured)
            {
                Log.Message("Blob storage connection string not configured. Skipping upload to Azure.");
                return;
            }

            var connectionString = GetConnectionString();
            await GetBlobClientAsync(connectionString);

            string localFileName = Path.GetFileName(filePath);
            
            Console.WriteLine("Uploading to Blob storage as blob '{0}'", localFileName);

            // Get a reference to the blob address, then upload the file to the blob.
            // Use the value of localFileName for the blob name.
            CloudBlockBlob cloudBlockBlob = CloudBlobContainer.GetBlockBlobReference(localFileName);
            await ExecuteBlobOperationAsync(() => cloudBlockBlob.UploadFromFileAsync(filePath));
        }

        private static async Task DownloadFileAsync(string filePath)
        {
            if (!Configuration.IsBlobStorageConfigured)
            {
                Log.Message("Blob storage connection string not configured. Skipping download from Azure.");
                return;
            }

            var connectionString = GetConnectionString();
            await GetBlobClientAsync(connectionString);

            string localFileName = Path.GetFileName(filePath);

            Console.WriteLine("Downloading from Blob storage as blob to '{0}'", filePath);

            // Get a reference to the blob address, then download the file from the blob.
            // Use the value of localFileName for the blob name.
            CloudBlockBlob cloudBlockBlob = CloudBlobContainer.GetBlockBlobReference(localFileName);
            // load the attributes
            await ExecuteBlobOperationAsync(() => cloudBlockBlob.FetchAttributesAsync()).ConfigureAwait(false);

            var cloudLastModified = cloudBlockBlob.Properties.LastModified;

            var lastWriteTime = File.GetLastWriteTimeUtc(filePath);
            if (lastWriteTime < cloudLastModified)
            {
                // cloud file is newer, delete local file and download the newer file
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }
                await ExecuteBlobOperationAsync(() => cloudBlockBlob.DownloadToFileAsync(filePath, FileMode.OpenOrCreate));
            }
        }

        public static async Task<List<T>> DownloadAllFilesThatStartWith<T>(string startsWith)
        {
            if (!Configuration.IsBlobStorageConfigured)
            {
                Log.Message($"Blob storage connection string not configured. Returning empty list for prefix '{startsWith}'.");
                return new List<T>();
            }

            // get all file refs that start with startsWith
            var connectionString = GetConnectionString();
            await GetBlobClientAsync(connectionString);

            var list = ListBlobs(CloudBlobContainer, startsWith);

            var allItems = new List<T>();
            foreach (var item in list)
            {
                // download them all
                var splitted = item.StorageUri.PrimaryUri.ToString().Split('/');
                var fileName = Path.GetFileNameWithoutExtension(splitted[splitted.Length - 1]);

                // prevent the full overview file from being downloaded
                if (list.Count() == 1 && fileName.EndsWith("-Full-Overview.Json"))
                {
                    continue;
                }
             
                // group the results
                var itemsFromFile = ReadFromJson<T>(fileName, $"extensions with [{startsWith}]");

                allItems.AddRange(itemsFromFile);
            }

            return allItems;
        }

        public static async Task<List<ActionFile>> SeparateDownloadAllFilesThatStartWith(string startsWith)
        {
            if (!Configuration.IsBlobStorageConfigured)
            {
                Log.Message($"Blob storage connection string not configured. Returning empty action file list for prefix '{startsWith}'.");
                return new List<ActionFile>();
            }

            // get all file refs that start with startsWith
            var connectionString = GetConnectionString();
            await GetBlobClientAsync(connectionString);

            var list = ListBlobs(CloudBlobContainer, startsWith);

            var allItems = new List<ActionFile>();
            foreach (var item in list)
            {
                // download them all
                var splitted = item.StorageUri.PrimaryUri.ToString().Split('/');
                var fileName = Path.GetFileNameWithoutExtension(splitted[splitted.Length - 1]);

                // prevent the full overview files from being downloaded
                if (fileName.EndsWith("-Full-Overview") || fileName.EndsWith("Updated-Overview"))
                {
                    continue;
                }
             
                // group the results
                var itemsFromFile = ReadFromJson<GitHubAction>(fileName, $"extensions with [{startsWith}]");

                allItems.Add(new ActionFile { FileName = fileName, Actions = itemsFromFile });
            }

            return allItems;
        }

        private static string GetConnectionString()
        {
            var connectionString = Configuration.BlobStorageConnectionString;
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new ConfigurationException("Blob storage connection string is not configured.");
            }

            return connectionString;
        }
        #endregion
    }
}
