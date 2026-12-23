# CTS Zero Trust Client & Privileged OSSC Daemon 🛡️

**Cross-platform Avalonia SDUI desktop client, server-pinned cryptographic machine vault, and headless Open Source Secure Central (OSSC) agent for the CTS Zero Trust Engine.**

Developed by **Cel-Tech-Serv Pty Ltd** (`https://celtechserv.com`).

## Projects
- **`CTS.ZeroTrust.Core`** — Argon2id / XSalsa20-Poly1305 `.cai` decryption (`libsodium`), ECDSA P-256 CSR generation, CWE-20 input validators, and length-prefixed Named Pipe / `AF_UNIX` IPC transport.
- **`CTS.ZeroTrust.Daemon`** — Privileged background service (`SYSTEM` Windows Service / Linux OpenRC & `systemd` `root` daemon) managing least-privilege WireGuard routes, DPAPI / AES-256-GCM server-pinned machine vaults, mTLS 1.3 connection pooling, and headless `--adopt-cai` / `--status` CLI tooling.
- **`CTS.ZeroTrust.UI`** — Agnostic 24-primitive Avalonia 12 Server-Driven UI (SDUI) desktop client featuring multi-user `.cai` profile selection, Dual-TTL session countdowns, and multi-monitor tear-off workspace tabs.
- **`installer/`** — Windows (`Full Workstation` vs `Headless Daemon Only`) and universal Linux (OpenRC & `systemd`) packaging scripts.

---

## Linux Installation & Operations (`linux-x64` — OpenRC & `systemd`)

The `cts-zte-1.2.0-linux-x64.tar.gz` bundle packages self-contained `linux-x64` binaries for both `CTS.ZeroTrust.Daemon` and `CTS.ZeroTrust.UI`. The included `install.sh` script detects **OpenRC** (Gentoo, Alpine) or **`systemd`** (Ubuntu LTS, Debian, Rocky, Fedora) and registers native service units without cross-polluting init directories.

### Prerequisites
- **WireGuard kernel support & userland tools:** Ensure `CONFIG_WIREGUARD` is enabled in the kernel (`=y` or `=m`) and `wg` (`wireguard-tools`) is installed:
  - **Gentoo Linux:** `sudo emerge -av net-vpn/wireguard-tools`
  - **Ubuntu / Debian:** `sudo apt update && sudo apt install -y wireguard-tools`
- **Desktop Client (`--mode full` only):** An active X11 (or XWayland) desktop session with `libX11`, `libICE`, `libSM`, and `fontconfig` installed.

### 1. Verify Checksum & Extract
```bash
sha256sum -c cts-zte-1.2.0-linux-x64.tar.gz.sha256
tar -xzf cts-zte-1.2.0-linux-x64.tar.gz
cd cts-zte-1.2.0-linux-x64
```

### 2. Run the Universal Installer
Select the installation mode matching the host role:

```bash
# Full Workstation (Privileged Daemon + Avalonia Desktop Client + Desktop Menu Entry)
sudo ./install.sh --mode full

# Headless Server / OSSC Node (Privileged Daemon & CLI Wrapper Only)
sudo ./install.sh --mode daemon

# Uninstall Binaries (Preserves /var/lib/cts-zte Machine Lock Vault)
sudo ./install.sh --uninstall
```

### 3. Service Management & `DEBUG` Routine Tracing
Both init systems write daemon logs to `/var/log/cts-zte/daemon.log` and bind the local IPC socket at `/run/cts-zte/daemon.sock` by default.

#### Gentoo Linux / OpenRC
- **Config & Debug Toggle:** `/etc/conf.d/cts-zte-daemon`
  ```bash
  sudo sed -i 's/^DEBUG="false"/DEBUG="true"/' /etc/conf.d/cts-zte-daemon
  sudo rc-service cts-zte-daemon restart
  ```
- **Service Controls:**
  ```bash
  rc-service cts-zte-daemon status
  sudo rc-service cts-zte-daemon restart
  sudo rc-service cts-zte-daemon stop
  ```

#### Ubuntu LTS / Debian / RHEL (`systemd`)
- **Config & Debug Toggle:** `/etc/default/cts-zte-daemon`
  ```bash
  sudo sed -i 's/^DEBUG=false/DEBUG=true/' /etc/default/cts-zte-daemon
  sudo systemctl restart cts-zte-daemon.service
  ```
- **Service Controls:**
  ```bash
  sudo systemctl status cts-zte-daemon.service
  sudo systemctl restart cts-zte-daemon.service
  sudo systemctl stop cts-zte-daemon.service
  ```

### 4. CLI & Desktop Client Usage
- **Inspect Daemon & Machine Vault Status:**
  ```bash
  sudo cts-zte-ctl --status
  ```
- **Headless `.cai` Node Adoption (Server / OSSC Nodes):**
  ```bash
  sudo cts-zte-ctl --adopt-cai /path/to/node.cai
  ```
- **Launch Desktop Client (`--mode full`):**
  Open **CTS Zero Trust Client** from your desktop application launcher, or run:
  ```bash
  cts-zte-ui
  ```
  - **`F12`** — Toggle the live diagnostic trace console inside the client window.
  - **`F5`** — Hot-reload the active SDUI application layout manifest during an authenticated session.

### 5. Linux Filesystem Layout
Default paths installed on `linux-x64` hosts are listed below (the socket path can be overridden via `CTS_DAEMON_SOCKET`, and OS-specific service unit files vary between `/etc/init.d` on OpenRC and `/etc/systemd/system` on `systemd`):

| Path | Purpose |
| :--- | :--- |
| `/opt/cel-tech-serv/zte/daemon/` | Self-contained `CTS.ZeroTrust.Daemon` binary (`root:root`) |
| `/opt/cel-tech-serv/zte/client/` | Self-contained `CTS.ZeroTrust.UI` and native Skia/HarfBuzz `.so` libraries |
| `/var/lib/cts-zte/` | Server-locked machine vault (`0700`, preserved across upgrades and uninstalls) |
| `/var/log/cts-zte/daemon.log` | Privileged daemon runtime and `DEBUG` trace log |
| `/run/cts-zte/daemon.sock` | Local `AF_UNIX` IPC socket bridging userspace UI and privileged daemon |
| `/usr/local/bin/cts-zte-ctl` | Headless daemon CLI wrapper |
| `/usr/local/bin/cts-zte-ui` | Desktop Avalonia UI launcher wrapper |

---

## Windows Installation (`win-x64`)

Run the compiled Inno Setup installer **`CTS-ZeroTrust-Setup-1.2.0-win-x64.exe`** as Administrator and select either:
- **Full Workstation** — Registers the `CTS Zero Trust Engine Daemon` Windows Service (`SYSTEM`, automatic startup with service recovery), bundles `wireguard.dll` and `wintun.dll`, and installs the `CTS.ZeroTrust.UI` desktop client.
- **Headless Daemon Only** — Registers the background Windows Service and `cts-zte-ctl.cmd` CLI wrapper for headless OSSC server deployments.

---

## Building Release Packages from Source

Requires an installed .NET SDK supporting `net8.0` targets (`.NET 8.0` or newer):

### Build Linux Tarball (`linux-x64`)
```bash
# Gentoo Linux prerequisite:
sudo emerge -av dev-dotnet/dotnet-sdk-bin

cd installer
export DOTNET_CLI_TELEMETRY_OPTOUT=1
DEBUG=true ./build-linux-package.sh
```
Output is written to `installer/Output/cts-zte-1.2.0-linux-x64.tar.gz`.

### Build Windows Installer (`win-x64`)
Requires PowerShell, `wireguard.dll` and `wintun.dll` present in `CTS.ZeroTrust.Daemon\`, and Inno Setup 6 or 7 (`ISCC.exe`) for final `.exe` compilation:
```powershell
cd installer
.\build-windows-installer.ps1 -DebugTrace
```
Output is written to `installer\Output\CTS-ZeroTrust-Setup-1.2.0-win-x64.exe`.

---

## Licence
Copyright (C) 2026 **Cel-Tech-Serv Pty Ltd**.
Licensed under the **GNU Affero General Public License v3.0 or later (`AGPL-3.0-or-later`)**. Attribution to **Cel-Tech-Serv Pty Ltd** must be preserved in all redistributions and derivative works in accordance with AGPLv3 Section 7.