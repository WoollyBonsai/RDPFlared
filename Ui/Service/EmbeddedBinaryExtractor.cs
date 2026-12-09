using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Shawn.Utils;

namespace _1RM.Service
{
    public static class EmbeddedBinaryExtractor
    {
        public static async Task<string> EnsureExtractedAsync(
            Assembly assembly,
            string resourceSuffix,
            string targetPath,
            string expectedSha256,
            string displayVersion,
            SemaphoreSlim extractLock,
            CancellationToken cancellationToken = default)
        {
            if (IsValidExistingBinary(targetPath, expectedSha256))
            {
                return targetPath;
            }

            await extractLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (IsValidExistingBinary(targetPath, expectedSha256))
                {
                    return targetPath;
                }

                AppPathHelper.CreateDirIfNotExist(targetPath, isFile: true);

                var resourceName = assembly.GetManifestResourceNames()
                    .FirstOrDefault(n => n.EndsWith(resourceSuffix, StringComparison.OrdinalIgnoreCase));

                if (string.IsNullOrEmpty(resourceName))
                {
                    throw new FileNotFoundException($"Embedded resource ending with '{resourceSuffix}' was not found.");
                }

                var tempPath = targetPath + ".tmp." + Guid.NewGuid().ToString("N");
                try
                {
                    await using (var resourceStream = assembly.GetManifestResourceStream(resourceName)!)
                    await using (var gzipStream = new GZipStream(resourceStream, CompressionMode.Decompress))
                    await using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    {
                        await gzipStream.CopyToAsync(fileStream, cancellationToken).ConfigureAwait(false);
                    }

                    var actualHash = ComputeFileSha256(tempPath);
                    if (!string.Equals(actualHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException($"Extracted binary '{resourceSuffix}' SHA-256 mismatch. Expected {expectedSha256}, got {actualHash}.");
                    }

                    File.Move(tempPath, targetPath, overwrite: true);
                    SimpleLogHelper.Info($"EmbeddedBinaryExtractor: Extracted {displayVersion} to '{targetPath}'.");
                    return targetPath;
                }
                finally
                {
                    if (File.Exists(tempPath))
                    {
                        try { File.Delete(tempPath); } catch { /* ignored */ }
                    }
                }
            }
            finally
            {
                extractLock.Release();
            }
        }

        private static bool IsValidExistingBinary(string path, string expectedSha256)
        {
            if (!File.Exists(path))
            {
                return false;
            }

            try
            {
                var hash = ComputeFileSha256(path);
                return string.Equals(hash, expectedSha256, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                SimpleLogHelper.Warning($"EmbeddedBinaryExtractor: Failed to verify '{path}': {ex.Message}");
                return false;
            }
        }

        private static string ComputeFileSha256(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sha256 = SHA256.Create();
            var hash = sha256.ComputeHash(stream);
            return Convert.ToHexString(hash);
        }
    }
}
