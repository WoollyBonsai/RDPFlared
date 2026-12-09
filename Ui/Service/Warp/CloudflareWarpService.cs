using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Service.Cloudflared;
using Shawn.Utils;

namespace _1RM.Service.Warp
{
    public enum WarpStatus
    {
        Disconnected,
        Connecting,
        Connected,
        Error,
    }

    public static class WarpBinaryManager
    {
        public const string USQUE_VERSION = "4.2.1";
        public const string EXPECTED_SHA256 = "122F2E40208E81BB814FCB4BE4FBBBDC9246860F1F3784F72AE4512B97667E91";
        private const string RESOURCE_SUFFIX = "usque.exe.gz";

        private static readonly SemaphoreSlim ExtractLock = new SemaphoreSlim(1, 1);

        public static Task<string> EnsureExtractedAsync(CancellationToken cancellationToken = default)
        {
            return EmbeddedBinaryExtractor.EnsureExtractedAsync(
                typeof(WarpBinaryManager).Assembly,
                RESOURCE_SUFFIX,
                AppPathHelper.Instance.WarpExePath,
                EXPECTED_SHA256,
                $"usque {USQUE_VERSION}",
                ExtractLock,
                cancellationToken);
        }
    }

    public sealed class CloudflareWarpService
    {
        public static CloudflareWarpService Instance { get; } = new CloudflareWarpService();

        private readonly SemaphoreSlim _lifecycleLock = new SemaphoreSlim(1, 1);
        private Process? _process;
        private CancellationTokenSource? _watchdogCts;
        private bool _desiredEnabled;
        private bool _desiredHttp2;

        public WarpStatus Status { get; private set; } = WarpStatus.Disconnected;
        public int SocksPort { get; private set; }
        public string ActiveTransport { get; private set; } = "";
        public string LastError { get; private set; } = "";

        public bool IsConnected => Status == WarpStatus.Connected && SocksPort > 0 && _process is { HasExited: false };

        public event Action<WarpStatus>? StatusChanged;

        private CloudflareWarpService()
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Stop();
        }

        private void SetStatus(WarpStatus status, string error = "")
        {
            Status = status;
            LastError = error;
            StatusChanged?.Invoke(status);
        }

        public async Task<int> StartAsync(bool useHttp2FirewallSafe = true, CancellationToken cancellationToken = default)
        {
            await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                _desiredEnabled = true;
                _desiredHttp2 = useHttp2FirewallSafe;

                if (IsConnected)
                {
                    return SocksPort;
                }

                StopInternal();
                SetStatus(WarpStatus.Connecting);

                var exePath = await WarpBinaryManager.EnsureExtractedAsync(cancellationToken).ConfigureAwait(false);
                var configPath = AppPathHelper.Instance.WarpConfigPath;
                AppPathHelper.CreateDirIfNotExist(configPath, isFile: true);

                if (!File.Exists(configPath))
                {
                    await RegisterDeviceAsync(exePath, configPath, cancellationToken).ConfigureAwait(false);
                }

                try
                {
                    var port = await StartSocksProcessAsync(exePath, configPath, useHttp2FirewallSafe, cancellationToken).ConfigureAwait(false);
                    StartWatchdog();
                    return port;
                }
                catch (Exception ex) when (!useHttp2FirewallSafe && !cancellationToken.IsCancellationRequested)
                {
                    // Auto-fallback to HTTP/2 over TCP 443 if QUIC/UDP is blocked or unstable
                    SimpleLogHelper.Warning($"CloudflareWarpService: QUIC mode failed ({ex.Message}); falling back to HTTP/2 TCP/443.");
                    StopInternal();
                    _desiredHttp2 = true;
                    var port = await StartSocksProcessAsync(exePath, configPath, useHttp2: true, cancellationToken).ConfigureAwait(false);
                    StartWatchdog();
                    return port;
                }
            }
            catch (Exception ex)
            {
                StopInternal();
                SetStatus(WarpStatus.Error, ex.Message);
                throw;
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        public async Task StopAsync()
        {
            await _lifecycleLock.WaitAsync().ConfigureAwait(false);
            try
            {
                _desiredEnabled = false;
                StopInternal();
                SetStatus(WarpStatus.Disconnected);
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        public void Stop()
        {
            _desiredEnabled = false;
            StopInternal();
            SetStatus(WarpStatus.Disconnected);
        }

        private void StopInternal()
        {
            try { _watchdogCts?.Cancel(); } catch { /* ignored */ }
            try { _watchdogCts?.Dispose(); } catch { /* ignored */ }
            _watchdogCts = null;

            if (_process != null)
            {
                try
                {
                    if (!_process.HasExited)
                    {
                        _process.Kill(entireProcessTree: true);
                    }
                }
                catch (Exception ex)
                {
                    SimpleLogHelper.Debug($"CloudflareWarpService: Stop kill error: {ex.Message}");
                }
                finally
                {
                    try { _process.Dispose(); } catch { /* ignored */ }
                    _process = null;
                }
            }

            SocksPort = 0;
            ActiveTransport = "";
        }

        private static async Task RegisterDeviceAsync(string exePath, string configPath, CancellationToken cancellationToken)
        {
            SimpleLogHelper.Info("CloudflareWarpService: Registering new WARP MASQUE device...");
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(configPath) ?? Environment.CurrentDirectory,
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(configPath);
            psi.ArgumentList.Add("register");
            psi.ArgumentList.Add("-a");
            psi.ArgumentList.Add("-n");
            psi.ArgumentList.Add("RDPFlared");

            using var proc = new Process { StartInfo = psi };
            var logs = new ConcurrentQueue<string>();
            proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) logs.Enqueue(e.Data); };
            proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) logs.Enqueue(e.Data); };

            if (!proc.Start())
            {
                throw new InvalidOperationException("Failed to launch usque registration.");
            }
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);

            if (proc.ExitCode != 0 || !File.Exists(configPath))
            {
                var logText = string.Join(Environment.NewLine, logs.ToArray());
                throw new InvalidOperationException($"WARP registration failed (exit {proc.ExitCode}): {logText}");
            }

            SimpleLogHelper.Info("CloudflareWarpService: WARP MASQUE device registered.");
        }

        private async Task<int> StartSocksProcessAsync(string exePath, string configPath, bool useHttp2, CancellationToken cancellationToken)
        {
            var socksPort = CloudflaredTunnelService.AllocateFreeLoopbackPort();
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(configPath) ?? Environment.CurrentDirectory,
            };

            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(configPath);
            psi.ArgumentList.Add("socks");
            psi.ArgumentList.Add("-b");
            psi.ArgumentList.Add("127.0.0.1");
            psi.ArgumentList.Add("-p");
            psi.ArgumentList.Add(socksPort.ToString());
            psi.ArgumentList.Add("-d");
            psi.ArgumentList.Add("1.1.1.1");
            psi.ArgumentList.Add("-d");
            psi.ArgumentList.Add("1.0.0.1");
            psi.ArgumentList.Add("-k");
            psi.ArgumentList.Add("15s");
            psi.ArgumentList.Add("-r");
            psi.ArgumentList.Add("1s");
            psi.ArgumentList.Add("--always-reconnect");
            if (useHttp2)
            {
                psi.ArgumentList.Add("--http2");
            }

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            var logs = new ConcurrentQueue<string>();
            bool sawTunnelConnected = false;

            void OnLine(string? line)
            {
                if (string.IsNullOrWhiteSpace(line))
                    return;
                logs.Enqueue(line.Trim());
                while (logs.Count > 40) logs.TryDequeue(out _);
                SimpleLogHelper.Debug($"[warp:{socksPort}] {line}");
                if (line.Contains("Connected to WARP", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("SOCKS5 proxy listening", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("Connected", StringComparison.OrdinalIgnoreCase))
                {
                    sawTunnelConnected = true;
                }
            }

            proc.OutputDataReceived += (_, e) => OnLine(e.Data);
            proc.ErrorDataReceived += (_, e) => OnLine(e.Data);

            if (!proc.Start())
            {
                proc.Dispose();
                throw new InvalidOperationException("Failed to start embedded usque WARP process.");
            }

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            _process = proc;
            SocksPort = socksPort;
            ActiveTransport = useHttp2 ? "HTTP/2 TCP" : "MASQUE QUIC";

            // Wait for local SOCKS5 listener AND verify a TCP connect through WARP succeeds
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(18);
            bool listenerReady = false;
            bool verifiedThroughTunnel = false;

            try
            {
                while (DateTime.UtcNow < deadline)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (proc.HasExited)
                    {
                        await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
                        var logText = string.Join(Environment.NewLine, logs.ToArray());
                        throw new InvalidOperationException($"WARP exited (code {proc.ExitCode}):{Environment.NewLine}{logText}");
                    }

                    if (!listenerReady)
                    {
                        listenerReady = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                            .Any(ep => ep.Port == socksPort && IPAddress.IsLoopback(ep.Address));
                    }

                    if (listenerReady && (sawTunnelConnected || await ProbeSocks5Async(socksPort, cancellationToken).ConfigureAwait(false)))
                    {
                        verifiedThroughTunnel = true;
                        break;
                    }

                    await Task.Delay(200, cancellationToken).ConfigureAwait(false);
                }

                if (!verifiedThroughTunnel)
                {
                    var logText = string.Join(Environment.NewLine, logs.ToArray());
                    throw new TimeoutException($"Timed out waiting for WARP ({ActiveTransport}) tunnel:{Environment.NewLine}{logText}");
                }

                SetStatus(WarpStatus.Connected);
                SimpleLogHelper.Info($"CloudflareWarpService: 1.1.1.1 WARP ready on socks5://127.0.0.1:{socksPort} via {ActiveTransport}.");
                return socksPort;
            }
            catch
            {
                StopInternal();
                throw;
            }
        }

        private static async Task<bool> ProbeSocks5Async(int socksPort, CancellationToken ct)
        {
            try
            {
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probeCts.CancelAfter(TimeSpan.FromSeconds(3));
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(IPAddress.Loopback, socksPort, probeCts.Token).ConfigureAwait(false);
                using var stream = tcp.GetStream();
                await Socks5ForwarderHandle.PerformSocks5ConnectAsync(stream, "1.1.1.1", 443, probeCts.Token).ConfigureAwait(false);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void StartWatchdog()
        {
            _watchdogCts = new CancellationTokenSource();
            var ct = _watchdogCts.Token;
            _ = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(2500, ct).ConfigureAwait(false);
                        if (!_desiredEnabled || ct.IsCancellationRequested)
                            return;

                        if (_process == null || _process.HasExited)
                        {
                            SimpleLogHelper.Warning("CloudflareWarpService: WARP process exited unexpectedly; restarting...");
                            SetStatus(WarpStatus.Connecting);
                            await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
                            try
                            {
                                if (!_desiredEnabled || ct.IsCancellationRequested)
                                    return;
                                var exePath = await WarpBinaryManager.EnsureExtractedAsync(ct).ConfigureAwait(false);
                                await StartSocksProcessAsync(exePath, AppPathHelper.Instance.WarpConfigPath, _desiredHttp2, ct).ConfigureAwait(false);
                            }
                            finally
                            {
                                _lifecycleLock.Release();
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        SimpleLogHelper.Warning($"CloudflareWarpService watchdog error: {ex.Message}");
                    }
                }
            }, ct);
        }
    }
}
