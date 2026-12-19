#!/usr/bin/env bash
# ==============================================================================
# CEL-TECH-SERV PTY LTD - CTS ZERO TRUST ENGINE LINUX TARBALL BUILDER
# Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
# License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
# ==============================================================================
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(cd "${SCRIPT_DIR}/.." && pwd)"
STAGE_DIR="${SCRIPT_DIR}/staging/linux-x64/cts-zte-1.2.0-linux-x64"
OUT_DIR="${SCRIPT_DIR}/Output"

if [[ "${DEBUG:-false}" == "true" ]]; then
    echo "[Cel-Tech-Serv ZTE Builder] [DEBUG] ROOT_DIR=${ROOT_DIR} STAGE_DIR=${STAGE_DIR}"
fi

rm -rf "${STAGE_DIR}"
mkdir -p "${STAGE_DIR}/daemon" "${STAGE_DIR}/client" "${OUT_DIR}"

echo "[Cel-Tech-Serv ZTE] Publishing CTS.ZeroTrust.Daemon (linux-x64)..."
dotnet publish "${ROOT_DIR}/CTS.ZeroTrust.Daemon/CTS.ZeroTrust.Daemon.csproj" \
    -c Release -r linux-x64 --self-contained true \
    -p:PublishSingleFile=true -p:DebugType=embedded \
    -o "${STAGE_DIR}/daemon"

echo "[Cel-Tech-Serv ZTE] Publishing CTS.ZeroTrust.UI (linux-x64)..."
dotnet publish "${ROOT_DIR}/CTS.ZeroTrust.UI/CTS.ZeroTrust.UI.csproj" \
    -c Release -r linux-x64 --self-contained true \
    -p:PublishSingleFile=true -p:DebugType=embedded \
    -o "${STAGE_DIR}/client"

cp "${SCRIPT_DIR}/install-linux-openrc.sh" "${STAGE_DIR}/install.sh"
chmod 0755 "${STAGE_DIR}/install.sh" \
           "${STAGE_DIR}/daemon/CTS.ZeroTrust.Daemon" \
           "${STAGE_DIR}/client/CTS.ZeroTrust.UI"

tar -C "$(dirname "${STAGE_DIR}")" -czf "${OUT_DIR}/cts-zte-1.2.0-linux-x64.tar.gz" "$(basename "${STAGE_DIR}")"
echo "[Cel-Tech-Serv ZTE] Built ${OUT_DIR}/cts-zte-1.2.0-linux-x64.tar.gz"