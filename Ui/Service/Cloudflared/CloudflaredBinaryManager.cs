using System.Threading;
using System.Threading.Tasks;

namespace _1RM.Service.Cloudflared
{
    public static class CloudflaredBinaryManager
    {
        public const string CLOUDFLARED_VERSION = "2026.12.0";
        public const string EXPECTED_SHA256 = "D0E5EA55D46D0D28E5B55029F5A960B08751594634EB75E43652AEEB0082BCBA";
        private const string RESOURCE_SUFFIX = "cloudflared.exe.gz";

        private static readonly SemaphoreSlim ExtractLock = new SemaphoreSlim(1, 1);

        public static Task<string> EnsureExtractedAsync(CancellationToken cancellationToken = default)
        {
            return EmbeddedBinaryExtractor.EnsureExtractedAsync(
                typeof(CloudflaredBinaryManager).Assembly,
                RESOURCE_SUFFIX,
                AppPathHelper.Instance.CloudflaredExePath,
                EXPECTED_SHA256,
                $"cloudflared {CLOUDFLARED_VERSION}",
                ExtractLock,
                cancellationToken);
        }
    }
}
