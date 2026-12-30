#!/usr/bin/env bash
# ==============================================================================
# CEL-TECH-SERV PTY LTD - UNIVERSAL LINUX (OPENRC & SYSTEMD) ZTE/OSSC INSTALLER
# Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
# License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
# Usage:   sudo ./install.sh --mode daemon   (Headless OSSC Server Node)
#          sudo ./install.sh --mode full     (Daemon + Avalonia Desktop Client)
#          sudo ./install.sh --uninstall     (Remove binaries; keep vault)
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

# Detect active init system (OpenRC vs systemd)
INIT_SYS=""
if [[ -d /run/systemd/system ]] && command -v systemctl >/dev/null 2>&1; then
    INIT_SYS="systemd"
elif [[ -x /sbin/openrc-run || -x /usr/bin/openrc-run ]] && command -v rc-service >/dev/null 2>&1; then
    INIT_SYS="openrc"
else
    echo "[Cel-Tech-Serv ZTE] ERROR: Unsupported init system (requires OpenRC or systemd)." >&2
    exit 1
fi

INSTALL_ROOT="/opt/cel-tech-serv/zte"
PKG_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

# ==============================================================================
# [LANDMARK START: SECTION_LINUX_UNINSTALL]
# Stops active OpenRC or systemd service and removes binaries while preserving
# /var/lib/cts-zte server lock vault and existing config files
# ==============================================================================
if [[ "${MODE}" == "uninstall" ]]; then
    if [[ -f /var/lib/cts-zte/machine.cai.vault && ! -f /var/lib/cts-zte/machine.decommission.lease ]]; then
        echo "[Cel-Tech-Serv ZTE] SECURITY LOCK: Endpoint is server-pinned. Run 'sudo cts-zte-ctl --unlock-vault <token>' first." >&2
        exit 2
    fi
    if [[ "${INIT_SYS}" == "openrc" && -x /etc/init.d/cts-zte-daemon ]]; then
        if ! rc-service cts-zte-daemon stop; then
            pkill -KILL -f "${INSTALL_ROOT}/daemon/CTS.ZeroTrust.Daemon" 2>/dev/null || true
            rc-service cts-zte-daemon zap 2>/dev/null || true
        fi
        rc-update del cts-zte-daemon default || true
        rm -f /etc/init.d/cts-zte-daemon
    elif [[ "${INIT_SYS}" == "systemd" && -f /etc/systemd/system/cts-zte-daemon.service ]]; then
        systemctl stop cts-zte-daemon.service || true
        systemctl disable cts-zte-daemon.service || true
        rm -f /etc/systemd/system/cts-zte-daemon.service /etc/tmpfiles.d/cts-zte.conf
        systemctl daemon-reload || true
    fi

    rm -f /usr/local/bin/cts-zte-ctl /usr/local/bin/cts-zte-ui /usr/share/applications/cts-zte.desktop
    rm -rf "${INSTALL_ROOT}"
    command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database /usr/share/applications >/dev/null 2>&1 || true
    echo "[Cel-Tech-Serv ZTE] Uninstalled binaries via ${INIT_SYS} (preserved /var/lib/cts-zte server lock vault)."
    exit 0
fi
# ==============================================================================
# [LANDMARK END: SECTION_LINUX_UNINSTALL]
# ==============================================================================

if [[ "${MODE}" != "daemon" && "${MODE}" != "full" ]]; then
    echo "[Cel-Tech-Serv ZTE] ERROR: --mode must be 'daemon' or 'full'." >&2
    exit 1
fi

# ==============================================================================
# [LANDMARK START: SECTION_PREINSTALL_STOP_GUARD]
# Stops existing daemon cleanly before overwriting binaries on disk, falling
# back to SIGKILL + OpenRC zap if an older process ignored SIGTERM
# ==============================================================================
if [[ "${INIT_SYS}" == "openrc" && -x /etc/init.d/cts-zte-daemon ]]; then
    if ! rc-service cts-zte-daemon stop; then
        echo "[Cel-Tech-Serv ZTE] Daemon ignored SIGTERM; forcing process teardown..."
        pkill -KILL -f "${INSTALL_ROOT}/daemon/CTS.ZeroTrust.Daemon" 2>/dev/null || true
        rc-service cts-zte-daemon zap 2>/dev/null || true
    fi
elif [[ "${INIT_SYS}" == "systemd" ]] && systemctl is-active --quiet cts-zte-daemon.service 2>/dev/null; then
    systemctl stop cts-zte-daemon.service || true
fi
# ==============================================================================
# [LANDMARK END: SECTION_PREINSTALL_STOP_GUARD]
# ==============================================================================

# ==============================================================================
# [LANDMARK START: SECTION_DAEMON_PAYLOAD_INSTALL]
# Installs Privileged Daemon payload using --remove-destination to avoid Linux
# ETXTBSY ("Text file busy") inode locks, and enforces root:root ownership
# ==============================================================================
install -d -m 0755 "${INSTALL_ROOT}/daemon" /var/log/cts-zte /usr/local/bin
install -d -m 0700 /var/lib/cts-zte

cp -a --remove-destination "${PKG_DIR}/daemon/." "${INSTALL_ROOT}/daemon/"
chown -R root:root "${INSTALL_ROOT}/daemon" /var/log/cts-zte
chown root:root /var/lib/cts-zte
chmod 0755 "${INSTALL_ROOT}/daemon/CTS.ZeroTrust.Daemon"

cat > /usr/local/bin/cts-zte-ctl <<'EOF'
#!/usr/bin/env bash
# Cel-Tech-Serv Pty Ltd - CTS Zero Trust & OSSC Headless CLI Wrapper
exec /opt/cel-tech-serv/zte/daemon/CTS.ZeroTrust.Daemon "$@"
EOF
chown root:root /usr/local/bin/cts-zte-ctl
chmod 0755 /usr/local/bin/cts-zte-ctl
# ==============================================================================
# [LANDMARK END: SECTION_DAEMON_PAYLOAD_INSTALL]
# ==============================================================================

# ==============================================================================
# [LANDMARK START: SECTION_INIT_SERVICE_REGISTRATION]
# Registers either native OpenRC (/etc/init.d + /etc/conf.d) or systemd
# (/etc/systemd/system + /etc/default) service without cross-polluting files.
# Uses 0644 on /etc/conf.d/cts-zte-daemon so unprivileged `rc-service status`
# works cleanly, and sets retry="TERM/10/KILL/5" for clean OpenRC stops.
# ==============================================================================
if [[ "${INIT_SYS}" == "openrc" ]]; then
    if [[ ! -f /etc/conf.d/cts-zte-daemon ]]; then
        cat > /etc/conf.d/cts-zte-daemon <<'EOF'
# Cel-Tech-Serv Pty Ltd - CTS Zero Trust Engine Daemon Configuration (OpenRC)
# Set DEBUG="true" to emit step-by-step routine tracing into /var/log/cts-zte/daemon.log
DEBUG="false"
CTS_DAEMON_SOCKET="/run/cts-zte/daemon.sock"
EOF
        chown root:root /etc/conf.d/cts-zte-daemon
    fi
    chmod 0644 /etc/conf.d/cts-zte-daemon

    cat > /etc/init.d/cts-zte-daemon <<'EOF'
#!/sbin/openrc-run
# Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (AGPL-3.0-or-later)
description="Cel-Tech-Serv Pty Ltd - CTS Zero Trust Engine & OSSC Privileged Daemon"

command="/opt/cel-tech-serv/zte/daemon/CTS.ZeroTrust.Daemon"
command_user="root:root"
command_background="yes"
pidfile="/run/cts-zte-daemon.pid"
retry="TERM/10/KILL/5"
output_log="/var/log/cts-zte/daemon.log"
error_log="/var/log/cts-zte/daemon.log"
start_stop_daemon_args="--env DEBUG=${DEBUG:-false} --env CTS_DAEMON_SOCKET=${CTS_DAEMON_SOCKET:-/run/cts-zte/daemon.sock}"

depend() {
    need net
    after firewall
}

start_pre() {
    checkpath --directory --owner root:root --mode 0755 /run/cts-zte /var/log/cts-zte
    checkpath --directory --owner root:root --mode 0700 /var/lib/cts-zte
}
EOF
    chown root:root /etc/init.d/cts-zte-daemon
    chmod 0755 /etc/init.d/cts-zte-daemon

elif [[ "${INIT_SYS}" == "systemd" ]]; then
    install -d -m 0755 /etc/default /etc/systemd/system
    if [[ ! -f /etc/default/cts-zte-daemon ]]; then
        cat > /etc/default/cts-zte-daemon <<'EOF'
# Cel-Tech-Serv Pty Ltd - CTS Zero Trust Engine Daemon Configuration (Ubuntu/Debian/RHEL)
# Set DEBUG=true to emit step-by-step routine tracing into /var/log/cts-zte/daemon.log
DEBUG=false
CTS_DAEMON_SOCKET=/run/cts-zte/daemon.sock
EOF
        chown root:root /etc/default/cts-zte-daemon
    fi
    chmod 0644 /etc/default/cts-zte-daemon

    cat > /etc/systemd/system/cts-zte-daemon.service <<'EOF'
[Unit]
Description=Cel-Tech-Serv Pty Ltd - CTS Zero Trust Engine & OSSC Privileged Daemon
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
User=root
Group=root
WorkingDirectory=/opt/cel-tech-serv/zte/daemon
Environment="DEBUG=false"
Environment="CTS_DAEMON_SOCKET=/run/cts-zte/daemon.sock"
EnvironmentFile=-/etc/default/cts-zte-daemon
RuntimeDirectory=cts-zte
RuntimeDirectoryMode=0755
RuntimeDirectoryPreserve=restart
LogsDirectory=cts-zte
LogsDirectoryMode=0755
StateDirectory=cts-zte
StateDirectoryMode=0700
ExecStart=/opt/cel-tech-serv/zte/daemon/CTS.ZeroTrust.Daemon
StandardOutput=append:/var/log/cts-zte/daemon.log
StandardError=append:/var/log/cts-zte/daemon.log
Restart=on-failure
RestartSec=5
TimeoutStopSec=10

[Install]
WantedBy=multi-user.target
EOF
    chown root:root /etc/systemd/system/cts-zte-daemon.service
    chmod 0644 /etc/systemd/system/cts-zte-daemon.service
fi
# ==============================================================================
# [LANDMARK END: SECTION_INIT_SERVICE_REGISTRATION]
# ==============================================================================

# ==============================================================================
# [LANDMARK START: SECTION_CLIENT_OPTIONAL]
# Optional Desktop Client installation when --mode full is chosen. Uses an exec
# wrapper rather than ln -sf so .NET resolves libSkiaSharp.so from client/, and
# --remove-destination so open UI windows do not block binary upgrades
# ==============================================================================
if [[ "${MODE}" == "full" ]]; then
    install -d -m 0755 "${INSTALL_ROOT}/client" /usr/share/applications /usr/local/bin
    cp -a --remove-destination "${PKG_DIR}/client/." "${INSTALL_ROOT}/client/"
    chown -R root:root "${INSTALL_ROOT}/client"
    chmod 0755 "${INSTALL_ROOT}/client/CTS.ZeroTrust.UI"

    rm -f /usr/local/bin/cts-zte-ui
    cat > /usr/local/bin/cts-zte-ui <<'EOF'
#!/usr/bin/env bash
# Cel-Tech-Serv Pty Ltd - CTS Zero Trust Avalonia Desktop Client Wrapper
cd /opt/cel-tech-serv/zte/client || exit 1
exec /opt/cel-tech-serv/zte/client/CTS.ZeroTrust.UI "$@"
EOF
    chown root:root /usr/local/bin/cts-zte-ui
    chmod 0755 /usr/local/bin/cts-zte-ui

    cat > /usr/share/applications/cts-zte.desktop <<'EOF'
[Desktop Entry]
Type=Application
Name=CTS Zero Trust Client
Comment=Cel-Tech-Serv Pty Ltd Zero Trust SDUI Workspace
Exec=/opt/cel-tech-serv/zte/client/CTS.ZeroTrust.UI
Path=/opt/cel-tech-serv/zte/client
Icon=security-high
Terminal=false
Categories=Network;Security;System;
StartupNotify=true
EOF
    chown root:root /usr/share/applications/cts-zte.desktop
    chmod 0644 /usr/share/applications/cts-zte.desktop
    command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database /usr/share/applications >/dev/null 2>&1 || true
fi
# ==============================================================================
# [LANDMARK END: SECTION_CLIENT_OPTIONAL]
# ==============================================================================

# ==============================================================================
# [LANDMARK START: SECTION_SERVICE_ACTIVATION]
# Enables and starts the cts-zte-daemon service under the detected init system
# ==============================================================================
if [[ "${INIT_SYS}" == "openrc" ]]; then
    rc-update add cts-zte-daemon default
    rc-service cts-zte-daemon start
    CONF_HINT="/etc/conf.d/cts-zte-daemon"
else
    systemctl daemon-reload
    systemctl enable --now cts-zte-daemon.service
    CONF_HINT="/etc/default/cts-zte-daemon"
fi

echo "=========================================================================="
echo " Cel-Tech-Serv Pty Ltd — CTS Zero Trust Installed (${INIT_SYS} / Mode: ${MODE})"
echo " Debug config : ${CONF_HINT}"
echo " Daemon log   : /var/log/cts-zte/daemon.log"
echo " Check status : sudo cts-zte-ctl --status"
echo " Adopt OSSC   : sudo cts-zte-ctl --adopt-cai /path/to/node.cai"
echo "=========================================================================="
# ==============================================================================
# [LANDMARK END: SECTION_SERVICE_ACTIVATION]
# ==============================================================================