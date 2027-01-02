#!/usr/bin/env bash
# ==============================================================================
# CEL-TECH-SERV PTY LTD - CTS ZERO TRUST ENGINE LINUX TARBALL BUILDER
# Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
# License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
# ==============================================================================
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(cd "${SCRIPT_DIR}/.." && pwd)"
VERSION="$(tr -d '[:space:]' < "${ROOT_DIR}/VERSION")"
STAGE_DIR="${SCRIPT_DIR}/staging/linux-x64/cts-zte-${VERSION}-linux-x64"
OUT_DIR="${SCRIPT_DIR}/Output"

rm -rf "${STAGE_DIR}"
mkdir -p "${STAGE_DIR}/daemon" "${STAGE_DIR}/client" "${OUT_DIR}"

echo "[Cel-Tech-Serv ZTE] Publishing CTS.ZeroTrust.Daemon v${VERSION} (linux-x64)..."
dotnet publish "${ROOT_DIR}/CTS.ZeroTrust.Daemon/CTS.ZeroTrust.Daemon.csproj" \
    -c Release -r linux-x64 --self-contained true \
    -p:PublishSingleFile=true -p:DebugType=embedded \
    -p:Version="${VERSION}" \
    -o "${STAGE_DIR}/daemon"

echo "[Cel-Tech-Serv ZTE] Compiling libcts_endpoint_native.so (C++20 dlopen shim)..."
g++ -std=c++20 -O2 -Wall -Wextra -shared -fPIC \
    "${ROOT_DIR}/native/linux/cts_endpoint_native.cpp" \
    -o "${STAGE_DIR}/daemon/libcts_endpoint_native.so" \
    -ldl -lutil
chmod 0755 "${STAGE_DIR}/daemon/libcts_endpoint_native.so"

echo "[Cel-Tech-Serv ZTE] Publishing CTS.ZeroTrust.UI v${VERSION} (linux-x64)..."
dotnet publish "${ROOT_DIR}/CTS.ZeroTrust.UI/CTS.ZeroTrust.UI.csproj" \
    -c Release -r linux-x64 --self-contained true \
    -p:PublishSingleFile=true -p:DebugType=embedded \
    -p:Version="${VERSION}" \
    -o "${STAGE_DIR}/client"

cp "${SCRIPT_DIR}/install-linux.sh" "${STAGE_DIR}/install.sh"
chmod 0755 "${STAGE_DIR}/install.sh" \
           "${STAGE_DIR}/daemon/CTS.ZeroTrust.Daemon" \
           "${STAGE_DIR}/client/CTS.ZeroTrust.UI"

tar -C "$(dirname "${STAGE_DIR}")" -czf "${OUT_DIR}/cts-zte-${VERSION}-linux-x64.tar.gz" "$(basename "${STAGE_DIR}")"
echo "[Cel-Tech-Serv ZTE] Built ${OUT_DIR}/cts-zte-${VERSION}-linux-x64.tar.gz"
