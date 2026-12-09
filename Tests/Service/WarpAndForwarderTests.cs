using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using _1RM.Service;
using _1RM.Service.Warp;
using _1RM.Utils;
using Xunit;

namespace Tests.Service
{
    [Collection("AppPathHelperSerial")]
    public class WarpAndForwarderTests : IDisposable
    {
        private readonly AppPathHelper _originalAppPathHelper;
        private readonly string _tempDir;

        public WarpAndForwarderTests()
        {
            _originalAppPathHelper = AppPathHelper.Instance;
            _tempDir = Path.Combine(Path.GetTempPath(), "RDPFlaredWarpTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            AppPathHelper.Instance = new AppPathHelper(_tempDir, _tempDir);
        }

        public void Dispose()
        {
            Socks5ForwarderService.Instance.StopAll();
            CloudflareWarpService.Instance.Stop();
            MouseGrabService.Instance.Release();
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

        [Fact]
        public async Task WarpBinaryManager_ExtractsAndVerifiesUsqueBinary()
        {
            var exePath = await WarpBinaryManager.EnsureExtractedAsync();
            Assert.True(File.Exists(exePath));
        }

        [Fact]
        public async Task CloudflareWarpService_RegistersAndStartsHttp2MasqueProxy_ThenStopsCleanly()
        {
            var socksPort = await CloudflareWarpService.Instance.StartAsync(useHttp2FirewallSafe: true);
            try
            {
                Assert.True(socksPort > 0);
                Assert.True(CloudflareWarpService.Instance.IsConnected);
                Assert.Equal(WarpStatus.Connected, CloudflareWarpService.Instance.Status);
                Assert.Equal("HTTP/2 TCP", CloudflareWarpService.Instance.ActiveTransport);
                Assert.True(File.Exists(Path.Combine(_tempDir, "Warp", "config.json")));
            }
            finally
            {
                await CloudflareWarpService.Instance.StopAsync();
            }

            Assert.False(CloudflareWarpService.Instance.IsConnected);
            Assert.Equal(WarpStatus.Disconnected, CloudflareWarpService.Instance.Status);
        }

        [Fact]
        public async Task Socks5ForwarderService_SendsDomainAtypAndRelaysTraffic()
        {
            using var mockSocks = new TcpListener(IPAddress.Loopback, 0);
            mockSocks.Start();
            int mockSocksPort = ((IPEndPoint)mockSocks.LocalEndpoint).Port;

            string? capturedHost = null;
            int capturedPort = 0;

            var serverTask = Task.Run(async () =>
            {
                using var conn = await mockSocks.AcceptTcpClientAsync();
                using var s = conn.GetStream();

                // Read greeting: VER=5, NMETHODS=1, METHOD=0
                var greet = new byte[3];
                await s.ReadExactlyAsync(greet);
                Assert.Equal(new byte[] { 0x05, 0x01, 0x00 }, greet);
                await s.WriteAsync(new byte[] { 0x05, 0x00 });

                // Read CONNECT request
                var hdr = new byte[4];
                await s.ReadExactlyAsync(hdr);
                Assert.Equal(0x05, hdr[0]);
                Assert.Equal(0x01, hdr[1]);
                Assert.Equal(0x03, hdr[3]); // Domain ATYP for DDNS remote DNS resolution

                int len = s.ReadByte();
                var hostBuf = new byte[len];
                await s.ReadExactlyAsync(hostBuf);
                capturedHost = Encoding.UTF8.GetString(hostBuf);

                var portBuf = new byte[2];
                await s.ReadExactlyAsync(portBuf);
                capturedPort = (portBuf[0] << 8) | portBuf[1];

                // Reply success
                await s.WriteAsync(new byte[] { 0x05, 0x00, 0x00, 0x01, 127, 0, 0, 1, 0, 0 });

                // Echo payload
                var ping = new byte[4];
                await s.ReadExactlyAsync(ping);
                await s.WriteAsync(ping);
            });

            var fwd = Socks5ForwarderService.Instance.StartForwarder("my-home.ddns.net", 3389, () => mockSocksPort);
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, fwd.LocalPort);
                using var cs = client.GetStream();
                await cs.WriteAsync(Encoding.ASCII.GetBytes("PING"));
                var resp = new byte[4];
                await cs.ReadExactlyAsync(resp);
                Assert.Equal("PING", Encoding.ASCII.GetString(resp));

                await serverTask;
                Assert.Equal("my-home.ddns.net", capturedHost);
                Assert.Equal(3389, capturedPort);
            }
            finally
            {
                Socks5ForwarderService.Instance.StopForwarder(fwd.ForwarderId);
            }
        }
    }
}
