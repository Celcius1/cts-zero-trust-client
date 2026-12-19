#!/usr/bin/env bash
# ==============================================================================
# CEL-TECH-SERV PTY LTD - GENTOO LINUX (OPENRC) ZERO TRUST & OSSC INSTALLER
# Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
# License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
# Usage:   sudo ./install.sh --mode daemon   (Headless OSSC Server Node)
#          sudo ./install.sh --mode full     (Daemon + Avalonia Desktop Client)
# ==============================================================================
set -euo pipefail

MODE="daemon"
while [[ $# -gt 0 ]]; do
    case "$1" in
        --mode)
            MODE="${2:-daemon}"
            shift 2
            ;;
        --uninstall)
            MODE="uninstall"
            shift
            ;;
        *)
            echo "Usage: sudo $0 [--mode daemon|full] [--uninstall]" >&2
            exit 1
            ;;
    esac
done

if [[ "${EUID}" -ne 0 ]]; then
    echo "[Cel-Tech-Serv ZTE] ERROR: Run this installer with sudo." >&2
    exit 1
fi

INSTALL_ROOT="/opt/cel-tech-serv/zte"
PKG_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

# ==============================================================================
# [LANDMARK START: SECTION_OPENRC_UNINSTALL]
# Stops OpenRC service and removes binaries while preserving /var/lib/cts-zte
# ==============================================================================
if [[ "${MODE}" == "uninstall" ]]; then
    if [[ -x /etc/init.d/cts-zte-daemon ]]; then
        rc-service cts-zte-daemon stop || true
        rc-update del cts-zte-daemon default || true
        rm -f /etc/init.d/cts-zte-daemon
    fi
    rm -f /usr/local/bin/cts-zte-ctl /usr/local/bin/cts-zte-ui /usr/share/applications/cts-zte.desktop
    rm -rf "${INSTALL_ROOT}"
    echo "[Cel-Tech-Serv ZTE] Uninstalled binaries (preserved /var/lib/cts-zte server lock vault)."
    exit 0
fi
# ==============================================================================
# [LANDMARK END: SECTION_OPENRC_UNINSTALL]
# ==============================================================================

if [[ "${MODE}" != "daemon" && "${MODE}" != "full" ]]; then
    echo "[Cel-Tech-Serv ZTE] ERROR: --mode must be 'daemon' or 'full'." >&2
    exit 1
fi

if [[ -x /etc/init.d/cts-zte-daemon ]]; then
    rc-service cts-zte-daemon stop || true
fi

# ==============================================================================
# [LANDMARK START: SECTION_OPENRC_DAEMON_INSTALL]
# Installs Privileged Daemon, /etc/conf.d DEBUG config, and OpenRC init script
# ==============================================================================
install -d -m 0755 "${INSTALL_ROOT}/daemon" /var/log/cts-zte
install -d -m 0700 /var/lib/cts-zte
cp -a "${PKG_DIR}/daemon/." "${INSTALL_ROOT}/daemon/"
chmod 0755 "${INSTALL_ROOT}/daemon/CTS.ZeroTrust.Daemon"

cat > /usr/local/bin/cts-zte-ctl <<'EOF'
#!/usr/bin/env bash
# Cel-Tech-Serv Pty Ltd - CTS Zero Trust & OSSC Headless CLI Wrapper
exec /opt/cel-tech-serv/zte/daemon/CTS.ZeroTrust.Daemon "$@"
EOF
chmod 0755 /usr/local/bin/cts-zte-ctl

if [[ ! -f /etc/conf.d/cts-zte-daemon ]]; then
    cat > /etc/conf.d/cts-zte-daemon <<'EOF'
# Cel-Tech-Serv Pty Ltd - CTS Zero Trust Engine Daemon Configuration (OpenRC)
# Set DEBUG="true" to emit step-by-step routine tracing into /var/log/cts-zte/daemon.log
DEBUG="false"
CTS_DAEMON_SOCKET="/run/cts-zte/daemon.sock"
EOF
    chmod 0640 /etc/conf.d/cts-zte-daemon
fi

cat > /etc/init.d/cts-zte-daemon <<'EOF'
#!/sbin/openrc-run
# Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (AGPL-3.0-or-later)
description="Cel-Tech-Serv Pty Ltd - CTS Zero Trust Engine & OSSC Privileged Daemon"

command="/opt/cel-tech-serv/zte/daemon/CTS.ZeroTrust.Daemon"
command_user="root:root"
command_background="yes"
pidfile="/run/cts-zte-daemon.pid"
output_log="/var/log/cts-zte/daemon.log"
error_log="/var/log/cts-zte/daemon.log"

depend() {
    need net
    after firewall
}

start_pre() {
    export DEBUG="${DEBUG:-false}"
    export CTS_DAEMON_SOCKET="${CTS_DAEMON_SOCKET:-/run/cts-zte/daemon.sock}"
    checkpath --directory --owner root:root --mode 0755 /run/cts-zte /var/log/cts-zte
    checkpath --directory --owner root:root --mode 0700 /var/lib/cts-zte
}
EOF
chmod 0755 /etc/init.d/cts-zte-daemon
# ==============================================================================
# [LANDMARK END: SECTION_OPENRC_DAEMON_INSTALL]
# ==============================================================================

# ==============================================================================
# [LANDMARK START: SECTION_OPENRC_CLIENT_OPTIONAL]
# Optional Desktop Client installation when --mode full is chosen
# ==============================================================================
if [[ "${MODE}" == "full" ]]; then
    install -d -m 0755 "${INSTALL_ROOT}/client" /usr/share/applications
    cp -a "${PKG_DIR}/client/." "${INSTALL_ROOT}/client/"
    chmod 0755 "${INSTALL_ROOT}/client/CTS.ZeroTrust.UI"
    ln -sf "${INSTALL_ROOT}/client/CTS.ZeroTrust.UI" /usr/local/bin/cts-zte-ui

    cat > /usr/share/applications/cts-zte.desktop <<'EOF'
[Desktop Entry]
Type=Application
Name=CTS Zero Trust Client
Comment=Cel-Tech-Serv Pty Ltd Zero Trust SDUI Workspace
Exec=/opt/cel-tech-serv/zte/client/CTS.ZeroTrust.UI
Terminal=false
Categories=Network;Security;
EOF
fi
# ==============================================================================
# [LANDMARK END: SECTION_OPENRC_CLIENT_OPTIONAL]
# ==============================================================================

rc-update add cts-zte-daemon default
rc-service cts-zte-daemon start

echo "=========================================================================="
echo " Cel-Tech-Serv Pty Ltd — CTS Zero Trust Installed (Mode: ${MODE})"
echo " Check status : sudo cts-zte-ctl --status"
echo " Adopt OSSC   : sudo cts-zte-ctl --adopt-cai /path/to/node.cai"
echo "=========================================================================="