using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Shawn.Utils;

namespace _1RM.Service.Cloudflared
{
    public static class CloudflaredBinaryManager
    {
        public const string CLOUDFLARED_VERSION = "2026.12.0";
        public const string EXPECTED_SHA256 = "D0E5EA55D46D0D28E5B55029F5A960B08751594634EB75E43652AEEB0082BCBA";
        private const string RESOURCE_SUFFIX = "cloudflared.exe.gz";

        private static readonly SemaphoreSlim ExtractLock = new SemaphoreSlim(1, 1);

        public static async Task<string> EnsureExtractedAsync(CancellationToken cancellationToken = default)
        {
            var targetPath = AppPathHelper.Instance.CloudflaredExePath;
            if (IsValidExistingBinary(targetPath))
            {
                return targetPath;
            }

            await ExtractLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (IsValidExistingBinary(targetPath))
                {
                    return targetPath;
                }

                AppPathHelper.CreateDirIfNotExist(targetPath, isFile: true);

                var assembly = typeof(CloudflaredBinaryManager).Assembly;
                var resourceName = assembly.GetManifestResourceNames()
                    .FirstOrDefault(n => n.EndsWith(RESOURCE_SUFFIX, StringComparison.OrdinalIgnoreCase));

                if (string.IsNullOrEmpty(resourceName))
                {
                    throw new FileNotFoundException($"Embedded resource ending with '{RESOURCE_SUFFIX}' was not found.");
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
                    if (!string.Equals(actualHash, EXPECTED_SHA256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException($"Extracted cloudflared binary SHA-256 mismatch. Expected {EXPECTED_SHA256}, got {actualHash}.");
                    }

                    File.Move(tempPath, targetPath, overwrite: true);
                    SimpleLogHelper.Info($"CloudflaredBinaryManager: Extracted embedded cloudflared {CLOUDFLARED_VERSION} to '{targetPath}'.");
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
                ExtractLock.Release();
            }
        }

        private static bool IsValidExistingBinary(string path)
        {
            if (!File.Exists(path))
            {
                return false;
            }

            try
            {
                var hash = ComputeFileSha256(path);
                return string.Equals(hash, EXPECTED_SHA256, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                SimpleLogHelper.Warning($"CloudflaredBinaryManager: Failed to verify '{path}': {ex.Message}");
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
