using System;
using System.IO;
using System.Net.NetworkInformation;
using System.Threading.Tasks;
using _1RM.Model.Protocol;
using _1RM.Service;
using _1RM.Service.Cloudflared;
using _1RM.Utils;
using Newtonsoft.Json;
using Xunit;

namespace Tests.Service
{
    [Collection("AppPathHelperSerial")]
    public class CloudflaredTunnelTests : IDisposable
    {
        private readonly AppPathHelper _originalAppPathHelper;
        private readonly string _tempDir;

        public CloudflaredTunnelTests()
        {
            UnSafeStringEncipher.Init("unit-test-salt");
            _originalAppPathHelper = AppPathHelper.Instance;
            _tempDir = Path.Combine(Path.GetTempPath(), "RDPFlaredTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            AppPathHelper.Instance = new AppPathHelper(_tempDir, _tempDir);
        }

        public void Dispose()
        {
            CloudflaredTunnelService.Instance.StopAllTunnels();
            AppPathHelper.Instance = _originalAppPathHelper;
            try
            {
                if (Directory.Exists(_tempDir))
                {
                    Directory.Delete(_tempDir, recursive: true);
                }
            }
            catch
            {
                // ignored
            }
        }

        [Theory]
        [InlineData("rdp.example.com", null, "rdp.example.com")]
        [InlineData("https://rdp.example.com", null, "rdp.example.com")]
        [InlineData("https://rdp.example.com/", null, "rdp.example.com")]
        [InlineData("http://rdp.example.com:443/connect?foo=1", null, "rdp.example.com")]
        [InlineData("cf://rdp.example.com", null, "rdp.example.com")]
        [InlineData("cloudflared://rdp.example.com/session", null, "rdp.example.com")]
        [InlineData("tcp://rdp.example.com:3389", null, "rdp.example.com")]
        [InlineData("  rdp.example.com  ", null, "rdp.example.com")]
        [InlineData("", "fallback.example.com", "fallback.example.com")]
        public void NormalizeHostname_StripsSchemesPortsAndPaths(string raw, string? fallback, string expected)
        {
            var actual = CloudflaredTunnelHelper.NormalizeHostname(raw, fallback);
            Assert.Equal(expected, actual);
        }

        [Theory]
        [InlineData("rdp.example.com", true)]
        [InlineData("my-tunnel.trycloudflare.com", true)]
        [InlineData("192.168.1.10", true)]
        [InlineData("", false)]
        [InlineData("bad host name", false)]
        public void IsValidHostname_ValidatesCorrectly(string hostname, bool expected)
        {
            Assert.Equal(expected, CloudflaredTunnelHelper.IsValidHostname(hostname));
        }

        [Fact]
        public void RdpModel_CloudflareProperties_SurviveJsonAndEncryptionRoundTrip()
        {
            var rdp = new RDP
            {
                DisplayName = "My Tunnel",
                UseCloudflareTunnel = true,
                CloudflareHostname = "https://rdp.example.com/",
                CloudflareServiceTokenId = "client-id-123",
                CloudflareServiceTokenSecret = "super-secret-xyz",
                UserName = "alice",
                Password = "pw",
            };

            Assert.Equal("cf://rdp.example.com (alice)", rdp.SubTitle);
            Assert.Equal(string.Empty, rdp[nameof(RDP.Address)]);
            Assert.Equal(string.Empty, rdp[nameof(RDP.CloudflareHostname)]);
            Assert.Contains("cf://rdp.example.com", rdp.BuildConnectionId());

            rdp.EncryptToDatabaseLevel();
            Assert.NotEqual("super-secret-xyz", rdp.CloudflareServiceTokenSecret);

            var json = JsonConvert.SerializeObject(rdp);
            var deserialized = JsonConvert.DeserializeObject<RDP>(json);
            Assert.NotNull(deserialized);
            deserialized!.DecryptToConnectLevel();

            Assert.True(deserialized.UseCloudflareTunnel);
            Assert.Equal("https://rdp.example.com/", deserialized.CloudflareHostname);
            Assert.Equal("client-id-123", deserialized.CloudflareServiceTokenId);
            Assert.Equal("super-secret-xyz", deserialized.CloudflareServiceTokenSecret);
        }

        [Fact]
        public async Task EmbeddedCloudflared_ExtractsAndStartsLocalProxyListener_ThenStopsCleanly()
        {
            var exePath = await CloudflaredBinaryManager.EnsureExtractedAsync();
            Assert.True(File.Exists(exePath));

            var handle = await CloudflaredTunnelService.Instance.StartTunnelAsync("rdp.example.com");
            try
            {
                Assert.True(handle.IsAlive);
                Assert.True(handle.LocalPort > 0);
                Assert.True(CloudflaredTunnelService.Instance.IsTunnelAlive(handle.TunnelId));

                var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
                Assert.Contains(listeners, ep => ep.Port == handle.LocalPort);
            }
            finally
            {
                CloudflaredTunnelService.Instance.StopTunnel(handle.TunnelId);
            }

            Assert.False(CloudflaredTunnelService.Instance.IsTunnelAlive(handle.TunnelId));
        }

        [Fact]
        public async Task SshAndSftp_SupportCloudflareTunnelModelAndLocalProxy()
        {
            var ssh = new SSH
            {
                DisplayName = "My SSH Tunnel",
                UseCloudflareTunnel = true,
                CloudflareHostname = "https://ssh.example.com/",
                CloudflareServiceTokenId = "ssh-client-id",
                CloudflareServiceTokenSecret = "ssh-secret-123",
                UserName = "ubuntu",
                Password = "pw",
            };

            Assert.True(ssh.CanUseCloudflareTunnel);
            Assert.True(new SFTP().CanUseCloudflareTunnel);
            Assert.Equal("cf://ssh.example.com (ubuntu)", ssh.SubTitle);
            Assert.Equal(string.Empty, ssh[nameof(SSH.Address)]);
            Assert.Equal(string.Empty, ssh[nameof(SSH.CloudflareHostname)]);
            Assert.Contains("cf://ssh.example.com", ssh.BuildConnectionId());

            ssh.EncryptToDatabaseLevel();
            Assert.NotEqual("ssh-secret-123", ssh.CloudflareServiceTokenSecret);
            var sshClone = JsonConvert.DeserializeObject<SSH>(JsonConvert.SerializeObject(ssh));
            Assert.NotNull(sshClone);
            sshClone!.DecryptToConnectLevel();
            Assert.Equal("ssh-secret-123", sshClone.CloudflareServiceTokenSecret);

            var handle = await CloudflaredTunnelService.Instance.EnsureTunnelForProtocolAsync(sshClone);
            try
            {
                Assert.Equal("127.0.0.1", sshClone.Address);
                Assert.Equal(handle.LocalPort.ToString(), sshClone.Port);
                Assert.True(CloudflaredTunnelService.Instance.IsTunnelAlive(sshClone.ActiveTunnelId));
            }
            finally
            {
                CloudflaredTunnelService.Instance.StopTunnel(sshClone.ActiveTunnelId);
            }
        }
    }
}
