# RDPFlared

**RDPFlared** is a standalone Windows RDP, SSH & SFTP client with **embedded `cloudflared`** support, built on top of [1Remote](https://github.com/1Remote/1Remote).

Just enter your Cloudflare Tunnel URL/hostname (e.g. `rdp.example.com`, `ssh.example.com`, or `https://...`) and connect — **no need to manually run `cloudflared access rdp/ssh --hostname ... --url ...`**.

## Features

- **Zero External `cloudflared` Setup**: Official Windows `cloudflared` (`2026.12.0`, SHA-256 verified) is embedded directly inside `RDPFlared.exe` and extracted automatically on demand.
- **One-Click Cloudflare RDP, SSH & SFTP Connections**: Enable **Cloudflare Tunnel** on any RDP, SSH, or SFTP server profile (or paste `cf://host.example.com` / `https://host.example.com` in Quick Connect `Alt + M`).
- **Automatic Local Ephemeral Proxy & Cleanup**: Allocates a free `127.0.0.1:<port>`, starts `cloudflared access rdp/ssh --hostname <host> --url 127.0.0.1:<port>`, waits for the local listener, connects the session, and cleanly terminates `cloudflared` when the session closes or the app exits.
- **Cloudflare Access Support**: Works with both interactive browser-based Cloudflare Access logins and headless **Service Tokens** (`Access Client ID` + `Access Secret`, passed via environment variables).
- **Cloudflare 1.1.1.1 WARP Toggle (Firewall-Resilient)**: Built-in **WARP 1.1.1.1** toggle powered by an embedded MASQUE client ([usque](https://github.com/Diniboy1123/usque) v4.2.1, HTTP/2 over TCP port 443 by default with automatic QUIC fallback) so restrictive college/corporate firewalls that block UDP WireGuard or dynamic DDNS domains won't drop connections mid-session. Routes both `cloudflared` and direct DDNS RDP/SSH/SFTP/VNC sessions through WARP with remote DNS (`1.1.1.1` / `1.0.0.1`).
- **Linux Corner/Edge Bezel & Mouse Lock Hotkey**: Configurable viewport bezel (default `6 px`) around embedded RDP/VNC sessions so auto-hide docks and hot corners stay easy to trigger, plus Minecraft-style cursor confinement (`Lock Mouse` toolbar/context option or customizable toggle shortcut — default `Ctrl + Alt + Shift + M`, configurable in **Settings -> General**).
- **Full 1Remote Feature Set**: Tabbed multi-session UI, HiDPI & multi-monitor RDP scaling, credential vault, portable mode, SSH/VNC/SFTP/Telnet, and more.

## Quick Start (Standalone EXE)

1. Download or build `RDPFlared.exe` (self-contained single-file `win-x64` executable).
2. Run `RDPFlared.exe` (pick **Portable mode** to keep all data & extracted `cloudflared.exe` in the same folder).
3. Add an **RDP** connection, check **Use embedded cloudflared**, and enter your Cloudflare URL/hostname (e.g. `rdp.example.com`).
4. Double-click to connect!

## Build From Source (Standalone Clone)

All dependencies (including `cloudflared` and libraries) are included directly in this repository — no `--recursive` flag or separate installs required:

```powershell
git clone https://github.com/WoollyBonsai/RDPFlared.git
cd RDPFlared
```

### Prerequisites
- Windows 10/11 (x64)
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (and Visual Studio 2026 with **.NET desktop development** workload for IDE builds)

### Build & Run
```powershell
dotnet build Ui/Ui.csproj -c Debug
dotnet run --project Ui/Ui.csproj -c Debug
```

### Publish Standalone Single-File `RDPFlared.exe`
```powershell
dotnet publish Ui/Ui.csproj -c Release -p:PublishProfile=x64-net100-self-contained
```
Output executable: `Ui\bin\Release\net10.0-windows-self-contained\publish\win-x64\RDPFlared.exe`

## License & Credits

- Licensed under **GPL-3.0** ([LICENSE](LICENSE)).
- Based on [1Remote](https://github.com/1Remote/1Remote) by Shawn Veck and contributors.
- Embeds [cloudflared](https://github.com/cloudflare/cloudflared) by Cloudflare (Apache-2.0) and [usque](https://github.com/Diniboy1123/usque) (MIT).


https://drive.google.com/file/d/1wSZ0f6HcSVZC_l_d8gt0uBj0x3hYAtHp/view?usp=sharing
