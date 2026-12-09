using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Model.Protocol;
using _1RM.Model.Protocol.Base;
using _1RM.Service.Warp;
using Shawn.Utils;

namespace _1RM.Service.Cloudflared
{
    public static class CloudflaredTunnelHelper
    {
        private static readonly string[] KnownPrefixes =
        {
            "cf://",
            "cloudflared://",
            "https://",
            "http://",
            "tcp://",
            "rdp://",
            "wss://",
            "ws://",
        };

        public static bool HasCloudflareScheme(string? input)
        {
            if (string.IsNullOrWhiteSpace(input))
                return false;
            var trimmed = input.Trim();
            return trimmed.StartsWith("cf://", StringComparison.OrdinalIgnoreCase)
                   || trimmed.StartsWith("cloudflared://", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Normalizes a user-entered Cloudflare URL or hostname into a bare hostname
        /// suitable for `cloudflared access rdp --hostname`.
        /// </summary>
        public static string NormalizeHostname(string? rawInput, string? fallbackAddress = null)
        {
            var candidate = string.IsNullOrWhiteSpace(rawInput) ? fallbackAddress : rawInput;
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return string.Empty;
            }

            var text = candidate.Trim();
            foreach (var prefix in KnownPrefixes)
            {
                if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    text = text.Substring(prefix.Length);
                    break;
                }
            }

            // Strip any path, query string, or fragment before parsing host
            var cutIdx = text.IndexOfAny(new[] { '/', '?', '#' });
            if (cutIdx >= 0)
            {
                text = text.Substring(0, cutIdx);
            }

            text = text.Trim();
            if (string.IsNullOrWhiteSpace(text))
            {
                return string.Empty;
            }

            if (Uri.TryCreate($"tcp://{text}", UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
            {
                return uri.Host.TrimEnd('.');
            }

            return text.TrimEnd('.');
        }

        public static bool IsValidHostname(string? hostname)
        {
            if (string.IsNullOrWhiteSpace(hostname))
                return false;

            if (hostname.Any(char.IsWhiteSpace) || hostname.Length > 253)
                return false;

            return Uri.CheckHostName(hostname) != UriHostNameType.Unknown;
        }
    }

    public sealed class CloudflaredTunnelHandle : IDisposable
    {
        public string TunnelId { get; }
        public string Hostname { get; }
        public int LocalPort { get; }
        public Process Process { get; }

        private readonly ConcurrentQueue<string> _recentLogs = new ConcurrentQueue<string>();
        private int _disposed;

        internal CloudflaredTunnelHandle(string tunnelId, string hostname, int localPort, Process process)
        {
            TunnelId = tunnelId;
            Hostname = hostname;
            LocalPort = localPort;
            Process = process;
        }

        public bool IsAlive
        {
            get
            {
                try
                {
                    return _disposed == 0 && !Process.HasExited;
                }
                catch
                {
                    return false;
                }
            }
        }

        internal void AppendLog(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
                return;

            _recentLogs.Enqueue(line.Trim());
            while (_recentLogs.Count > 50)
            {
                _recentLogs.TryDequeue(out _);
            }
        }

        public string GetRecentLogsText()
        {
            return string.Join(Environment.NewLine, _recentLogs.ToArray());
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try
            {
                if (!Process.HasExited)
                {
                    Process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex)
            {
                SimpleLogHelper.Debug($"CloudflaredTunnelHandle: Kill error for {Hostname}:{LocalPort}: {ex.Message}");
            }
            finally
            {
                try { Process.Dispose(); } catch { /* ignored */ }
            }
        }
    }

    public sealed class CloudflaredTunnelService
    {
        public static CloudflaredTunnelService Instance { get; } = new CloudflaredTunnelService();

        private readonly ConcurrentDictionary<string, CloudflaredTunnelHandle> _tunnels = new ConcurrentDictionary<string, CloudflaredTunnelHandle>();

        private CloudflaredTunnelService()
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) => StopAllTunnels();
        }

        public static int AllocateFreeLoopbackPort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        public bool IsTunnelAlive(string? tunnelId)
        {
            if (string.IsNullOrWhiteSpace(tunnelId))
                return false;

            return _tunnels.TryGetValue(tunnelId, out var handle) && handle.IsAlive;
        }

        public Task<CloudflaredTunnelHandle> EnsureTunnelForRdpAsync(RDP rdp, CancellationToken cancellationToken = default)
        {
            return EnsureTunnelForProtocolAsync(rdp, cancellationToken);
        }

        public async Task<CloudflaredTunnelHandle> EnsureTunnelForProtocolAsync(ProtocolBaseWithAddressPort protocol, CancellationToken cancellationToken = default)
        {
            if (!string.IsNullOrWhiteSpace(protocol.ActiveTunnelId)
                && _tunnels.TryGetValue(protocol.ActiveTunnelId, out var existing)
                && existing.IsAlive
                && IsLoopbackPortListening(existing.LocalPort))
            {
                protocol.Address = "127.0.0.1";
                protocol.Port = existing.LocalPort.ToString();
                return existing;
            }

            if (!string.IsNullOrWhiteSpace(protocol.ActiveTunnelId))
            {
                StopTunnel(protocol.ActiveTunnelId);
                protocol.ActiveTunnelId = null;
            }

            var accessMode = protocol is RDP ? "rdp" : "ssh";
            var hostname = protocol.GetNormalizedCloudflareHostname();
            var handle = await StartTunnelAsync(
                hostname,
                protocol.CloudflareServiceTokenId,
                protocol.CloudflareServiceTokenSecret,
                cancellationToken,
                accessMode: accessMode).ConfigureAwait(false);

            protocol.ActiveTunnelId = handle.TunnelId;
            protocol.Address = "127.0.0.1";
            protocol.Port = handle.LocalPort.ToString();
            return handle;
        }

        public async Task<CloudflaredTunnelHandle> StartTunnelAsync(
            string hostname,
            string? serviceTokenId = null,
            string? serviceTokenSecret = null,
            CancellationToken cancellationToken = default,
            TimeSpan? startupTimeout = null,
            string accessMode = "rdp")
        {
            var normalizedHost = CloudflaredTunnelHelper.NormalizeHostname(hostname);
            if (!CloudflaredTunnelHelper.IsValidHostname(normalizedHost))
            {
                throw new ArgumentException($"Invalid Cloudflare tunnel hostname: '{hostname}'", nameof(hostname));
            }

            var exePath = await CloudflaredBinaryManager.EnsureExtractedAsync(cancellationToken).ConfigureAwait(false);
            var localPort = AllocateFreeLoopbackPort();
            var tunnelId = Guid.NewGuid().ToString("N");

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory,
            };

            psi.ArgumentList.Add("access");
            psi.ArgumentList.Add(string.IsNullOrWhiteSpace(accessMode) ? "tcp" : accessMode);
            psi.ArgumentList.Add("--hostname");
            psi.ArgumentList.Add(normalizedHost);
            psi.ArgumentList.Add("--url");
            psi.ArgumentList.Add($"127.0.0.1:{localPort}");
            psi.ArgumentList.Add("--log-level");
            psi.ArgumentList.Add("info");

            if (!string.IsNullOrWhiteSpace(serviceTokenId) && !string.IsNullOrWhiteSpace(serviceTokenSecret))
            {
                psi.Environment["TUNNEL_SERVICE_TOKEN_ID"] = serviceTokenId.Trim();
                psi.Environment["TUNNEL_SERVICE_TOKEN_SECRET"] = serviceTokenSecret.Trim();
            }

            if (CloudflareWarpService.Instance.IsConnected)
            {
                var proxyUri = $"socks5://127.0.0.1:{CloudflareWarpService.Instance.SocksPort}";
                psi.Environment["ALL_PROXY"] = proxyUri;
                psi.Environment["HTTPS_PROXY"] = proxyUri;
                SimpleLogHelper.Info($"CloudflaredTunnelService: Routing '{normalizedHost}' through WARP ({proxyUri}).");
            }

            var process = new Process
            {
                StartInfo = psi,
                EnableRaisingEvents = true,
            };

            var handle = new CloudflaredTunnelHandle(tunnelId, normalizedHost, localPort, process);
            process.OutputDataReceived += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                {
                    handle.AppendLog(e.Data);
                    SimpleLogHelper.Debug($"[cloudflared:{normalizedHost}:{localPort}] {e.Data}");
                }
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                {
                    handle.AppendLog(e.Data);
                    SimpleLogHelper.Debug($"[cloudflared:{normalizedHost}:{localPort}] {e.Data}");
                }
            };

            if (!process.Start())
            {
                handle.Dispose();
                throw new InvalidOperationException("Failed to start embedded cloudflared process.");
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            _tunnels[tunnelId] = handle;

            var timeout = startupTimeout ?? TimeSpan.FromSeconds(15);
            var deadline = DateTime.UtcNow + timeout;

            try
            {
                while (DateTime.UtcNow < deadline)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (process.HasExited)
                    {
                        // Allow async stderr reader a brief moment to flush remaining lines
                        await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
                        var logs = handle.GetRecentLogsText();
                        var msg = string.IsNullOrWhiteSpace(logs)
                            ? $"cloudflared exited unexpectedly with code {process.ExitCode}."
                            : $"cloudflared exited (code {process.ExitCode}):{Environment.NewLine}{logs}";
                        throw new InvalidOperationException(msg);
                    }

                    if (IsLoopbackPortListening(localPort))
                    {
                        SimpleLogHelper.Info($"CloudflaredTunnelService: Tunnel ready for '{normalizedHost}' on 127.0.0.1:{localPort} (id={tunnelId}).");
                        return handle;
                    }

                    await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                }

                var timeoutLogs = handle.GetRecentLogsText();
                var timeoutMsg = string.IsNullOrWhiteSpace(timeoutLogs)
                    ? $"Timed out waiting for cloudflared listener on 127.0.0.1:{localPort} for '{normalizedHost}'."
                    : $"Timed out waiting for cloudflared listener on 127.0.0.1:{localPort}:{Environment.NewLine}{timeoutLogs}";
                throw new TimeoutException(timeoutMsg);
            }
            catch
            {
                StopTunnel(tunnelId);
                throw;
            }
        }

        public void StopTunnel(string? tunnelId)
        {
            if (string.IsNullOrWhiteSpace(tunnelId))
                return;

            if (_tunnels.TryRemove(tunnelId, out var handle))
            {
                SimpleLogHelper.Info($"CloudflaredTunnelService: Stopping tunnel for '{handle.Hostname}' on 127.0.0.1:{handle.LocalPort} (id={tunnelId}).");
                handle.Dispose();
            }
        }

        public void StopAllTunnels()
        {
            foreach (var key in _tunnels.Keys.ToArray())
            {
                StopTunnel(key);
            }
        }

        private static bool IsLoopbackPortListening(int port)
        {
            try
            {
                var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
                return listeners.Any(ep => ep.Port == port && (IPAddress.IsLoopback(ep.Address) || ep.Address.Equals(IPAddress.Any) || ep.Address.Equals(IPAddress.IPv6Any)));
            }
            catch
            {
                return false;
            }
        }
    }
}
