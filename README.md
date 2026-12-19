# CTS Zero Trust Client & Privileged OSSC Daemon 🛡️

**Cross-platform Avalonia SDUI desktop client, server-pinned cryptographic machine vault, and headless Open Source Secure Central (OSSC) agent for the CTS Zero Trust Engine.**

Developed by **Cel-Tech-Serv Pty Ltd** (`https://celtechserv.com`).

## Projects
* **`CTS.ZeroTrust.Core`** — Argon2id / XSalsa20-Poly1305 `.cai` decryption (`libsodium`), ECDSA P-256 CSR generation, CWE-20 input validators, and length-prefixed Named Pipe / `AF_UNIX` IPC transport.
* **`CTS.ZeroTrust.Daemon`** — Privileged background service (`SYSTEM` Windows Service / Gentoo OpenRC `root` daemon) managing least-privilege WireGuard routes, DPAPI / AES-256-GCM server-pinned machine vaults, mTLS 1.3 connection pooling, and headless `--adopt-cai` / `--status` CLI tooling.
* **`CTS.ZeroTrust.UI`** — Agnostic 24-primitive Avalonia 12 Server-Driven UI (SDUI) desktop client featuring multi-user `.cai` profile selection, Dual-TTL session countdowns, and multi-monitor tear-off workspace tabs.
* **`installer/`** — Windows (`Full Workstation` vs `Headless Daemon Only`) and Gentoo Linux (OpenRC) packaging scripts.

## Licence
Copyright (C) 2026 **Cel-Tech-Serv Pty Ltd**.
Licensed under the **GNU Affero General Public License v3.0 or later (`AGPL-3.0-or-later`)**. Attribution to **Cel-Tech-Serv Pty Ltd** must be preserved in all redistributions and derivative works in accordance with AGPLv3 Section 7.