using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Timers;
using System.Windows;
using _1RM.Model;
using _1RM.Model.Protocol;
using _1RM.Model.Protocol.Base;
using _1RM.Model.ProtocolRunner;
using _1RM.Model.ProtocolRunner.Default;
using _1RM.Service.Cloudflared;
using _1RM.Service.Warp;
using _1RM.Utils;
using _1RM.View;
using _1RM.View.Host;
using _1RM.View.Host.ProtocolHosts;
using Shawn.Utils;
using Shawn.Utils.Wpf;
using Stylet;

namespace _1RM.Service
{
    public partial class SessionControlService
    {
        private static readonly HashSet<Process> _watching = new HashSet<Process>();
        public static void AddUnHostingWatch(Process? process, ProtocolBase protocol)
        {
            if (process == null) return;
            var addrProtocol = protocol as ProtocolBaseWithAddressPort;
            var tunnelId = addrProtocol?.ActiveTunnelId;
            var warpForwarderId = addrProtocol?.ActiveWarpForwarderId;
            var hasAfterScript = !string.IsNullOrWhiteSpace(protocol.CommandAfterDisconnected);
            if (!hasAfterScript && string.IsNullOrWhiteSpace(tunnelId) && string.IsNullOrWhiteSpace(warpForwarderId)) return;
            try
            {
                // 添加对进程 PID 的监控，进程关闭时回调
                process.Exited += (sender, args) =>
                {
                    if (!string.IsNullOrWhiteSpace(tunnelId))
                    {
                        CloudflaredTunnelService.Instance.StopTunnel(tunnelId);
                    }
                    if (!string.IsNullOrWhiteSpace(warpForwarderId))
                    {
                        Socks5ForwarderService.Instance.StopForwarder(warpForwarderId);
                    }
                    if (hasAfterScript)
                    {
                        protocol.RunScriptAfterDisconnected();
                    }
                };
                process.EnableRaisingEvents = true;
                _watching.Add(process);
            }
            catch (Exception e)
            {
                SimpleLogHelper.Warning(e);
            }

            var ps = Process.GetProcesses();
            foreach (var p in _watching.ToArray())
            {
                try
                {
                    // 查找 process.Pid 是否存在
                    if (ps.Any(x => x.Id == p.Id)) continue;
                    _watching.Remove(p);
                }
                catch (Exception)
                {
                    // ignored
                }
            }
        }
    }
}