using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Shawn.Utils;

namespace _1RM.Service.Warp
{
    public sealed class Socks5ForwarderHandle : IDisposable
    {
        public string ForwarderId { get; }
        public int LocalPort { get; }
        public string TargetHost { get; }
        public int TargetPort { get; }

        private readonly TcpListener _listener;
        private readonly Func<int> _socksPortProvider;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private int _disposed;

        internal Socks5ForwarderHandle(string forwarderId, TcpListener listener, int localPort, string targetHost, int targetPort, Func<int> socksPortProvider)
        {
            ForwarderId = forwarderId;
            _listener = listener;
            LocalPort = localPort;
            TargetHost = targetHost;
            TargetPort = targetPort;
            _socksPortProvider = socksPortProvider;
            _ = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                    _ = Task.Run(() => RelayClientAsync(client, _cts.Token));
                }
            }
            catch (OperationCanceledException)
            {
                // normal shutdown
            }
            catch (ObjectDisposedException)
            {
                // normal shutdown
            }
            catch (Exception ex)
            {
                SimpleLogHelper.Debug($"Socks5ForwarderHandle: AcceptLoop ended for {TargetHost}:{TargetPort}: {ex.Message}");
            }
        }

        private async Task RelayClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            using (var upstream = new TcpClient())
            {
                try
                {
                    client.NoDelay = true;
                    upstream.NoDelay = true;

                    var socksPort = _socksPortProvider();
                    if (socksPort <= 0)
                    {
                        throw new InvalidOperationException("WARP SOCKS5 proxy is not running.");
                    }

                    await upstream.ConnectAsync(IPAddress.Loopback, socksPort, ct).ConfigureAwait(false);
                    using var clientStream = client.GetStream();
                    using var upstreamStream = upstream.GetStream();

                    await PerformSocks5ConnectAsync(upstreamStream, TargetHost, TargetPort, ct).ConfigureAwait(false);

                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var t1 = PumpAsync(clientStream, upstreamStream, linkedCts.Token);
                    var t2 = PumpAsync(upstreamStream, clientStream, linkedCts.Token);
                    await Task.WhenAny(t1, t2).ConfigureAwait(false);
                    linkedCts.Cancel();
                    await Task.WhenAll(IgnoreErrors(t1), IgnoreErrors(t2)).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // normal close
                }
                catch (Exception ex)
                {
                    SimpleLogHelper.Debug($"Socks5ForwarderHandle: Relay error to {TargetHost}:{TargetPort}: {ex.Message}");
                }
            }
        }

        private static async Task PumpAsync(Stream source, Stream destination, CancellationToken ct)
        {
            await source.CopyToAsync(destination, 65536, ct).ConfigureAwait(false);
            try { await destination.FlushAsync(ct).ConfigureAwait(false); } catch { /* ignored */ }
        }

        private static async Task IgnoreErrors(Task t)
        {
            try { await t.ConfigureAwait(false); } catch { /* ignored */ }
        }

        internal static async Task PerformSocks5ConnectAsync(Stream stream, string targetHost, int targetPort, CancellationToken ct)
        {
            // Greeting: VER=5, NMETHODS=1, METHOD=0 (No Auth)
            await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, ct).ConfigureAwait(false);
            var greetReply = new byte[2];
            await ReadExactAsync(stream, greetReply, 0, 2, ct).ConfigureAwait(false);
            if (greetReply[0] != 0x05 || greetReply[1] != 0x00)
            {
                throw new IOException($"SOCKS5 auth negotiation failed: 0x{greetReply[0]:X2} 0x{greetReply[1]:X2}");
            }

            // CONNECT request
            byte[] addrBytes;
            byte atyp;
            if (IPAddress.TryParse(targetHost, out var ip))
            {
                addrBytes = ip.GetAddressBytes();
                atyp = ip.AddressFamily == AddressFamily.InterNetwork ? (byte)0x01 : (byte)0x04;
            }
            else
            {
                var hostUtf8 = Encoding.UTF8.GetBytes(targetHost);
                if (hostUtf8.Length == 0 || hostUtf8.Length > 255)
                {
                    throw new ArgumentException($"Invalid hostname length for SOCKS5: '{targetHost}'");
                }
                addrBytes = new byte[1 + hostUtf8.Length];
                addrBytes[0] = (byte)hostUtf8.Length;
                Buffer.BlockCopy(hostUtf8, 0, addrBytes, 1, hostUtf8.Length);
                atyp = 0x03; // Domain name (resolved inside WARP)
            }

            var req = new byte[4 + addrBytes.Length + 2];
            req[0] = 0x05; // VER
            req[1] = 0x01; // CMD = CONNECT
            req[2] = 0x00; // RSV
            req[3] = atyp;
            Buffer.BlockCopy(addrBytes, 0, req, 4, addrBytes.Length);
            req[4 + addrBytes.Length] = (byte)((targetPort >> 8) & 0xFF);
            req[5 + addrBytes.Length] = (byte)(targetPort & 0xFF);

            await stream.WriteAsync(req, ct).ConfigureAwait(false);

            var replyHeader = new byte[4];
            await ReadExactAsync(stream, replyHeader, 0, 4, ct).ConfigureAwait(false);
            if (replyHeader[0] != 0x05)
            {
                throw new IOException($"Unexpected SOCKS5 version: {replyHeader[0]}");
            }
            if (replyHeader[1] != 0x00)
            {
                throw new IOException($"SOCKS5 CONNECT to {targetHost}:{targetPort} failed with reply code 0x{replyHeader[1]:X2}.");
            }

            // Drain BND.ADDR + BND.PORT
            int bndLen = replyHeader[3] switch
            {
                0x01 => 4,
                0x04 => 16,
                0x03 => await ReadSingleByteAsync(stream, ct).ConfigureAwait(false),
                _ => throw new IOException($"Unknown SOCKS5 reply ATYP: 0x{replyHeader[3]:X2}")
            };
            if (bndLen + 2 > 0)
            {
                var discard = new byte[bndLen + 2];
                await ReadExactAsync(stream, discard, 0, discard.Length, ct).ConfigureAwait(false);
            }
        }

        private static async Task<int> ReadSingleByteAsync(Stream stream, CancellationToken ct)
        {
            var buf = new byte[1];
            await ReadExactAsync(stream, buf, 0, 1, ct).ConfigureAwait(false);
            return buf[0];
        }

        private static async Task ReadExactAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken ct)
        {
            int readTotal = 0;
            while (readTotal < count)
            {
                int n = await stream.ReadAsync(buffer.AsMemory(offset + readTotal, count - readTotal), ct).ConfigureAwait(false);
                if (n <= 0)
                {
                    throw new EndOfStreamException("Unexpected EOF from SOCKS5 proxy.");
                }
                readTotal += n;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try { _cts.Cancel(); } catch { /* ignored */ }
            try { _listener.Stop(); } catch { /* ignored */ }
            try { _cts.Dispose(); } catch { /* ignored */ }
        }
    }

    public sealed class Socks5ForwarderService
    {
        public static Socks5ForwarderService Instance { get; } = new Socks5ForwarderService();

        private readonly ConcurrentDictionary<string, Socks5ForwarderHandle> _forwarders = new ConcurrentDictionary<string, Socks5ForwarderHandle>();

        private Socks5ForwarderService()
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) => StopAll();
        }

        public Socks5ForwarderHandle StartForwarder(string targetHost, int targetPort, Func<int> socksPortProvider)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var localPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            var id = Guid.NewGuid().ToString("N");
            var handle = new Socks5ForwarderHandle(id, listener, localPort, targetHost, targetPort, socksPortProvider);
            _forwarders[id] = handle;
            SimpleLogHelper.Info($"Socks5ForwarderService: Forwarding 127.0.0.1:{localPort} -> {targetHost}:{targetPort} via WARP SOCKS5 (id={id}).");
            return handle;
        }

        public void StopForwarder(string? forwarderId)
        {
            if (string.IsNullOrWhiteSpace(forwarderId))
                return;

            if (_forwarders.TryRemove(forwarderId, out var handle))
            {
                SimpleLogHelper.Info($"Socks5ForwarderService: Stopping forwarder 127.0.0.1:{handle.LocalPort} -> {handle.TargetHost}:{handle.TargetPort} (id={forwarderId}).");
                handle.Dispose();
            }
        }

        public void StopAll()
        {
            foreach (var key in _forwarders.Keys.ToArray())
            {
                StopForwarder(key);
            }
        }
    }
}
