#!/usr/bin/env bash
# ==============================================================================
# CEL-TECH-SERV PTY LTD - CTS ZERO TRUST ENGINE WINDOWS (win-x64) ZIP BUILDER
# Cross-compiles self-contained Windows x64 Daemon + Avalonia UI from Linux/WSL
# Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (AGPL-3.0-or-later)
# ==============================================================================
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(cd "${SCRIPT_DIR}/.." && pwd)"
VERSION="$(tr -d '[:space:]' < "${ROOT_DIR}/VERSION")"
PKG_NAME="cts-zte-${VERSION}-win-x64"
STAGE_ROOT="${SCRIPT_DIR}/staging/win-x64"
STAGE_DIR="${STAGE_ROOT}/${PKG_NAME}"
OUT_DIR="${SCRIPT_DIR}/Output"
ZIP_PATH="${OUT_DIR}/${PKG_NAME}.zip"

rm -rf "${STAGE_DIR}" "${ZIP_PATH}"
mkdir -p "${STAGE_DIR}/daemon" "${STAGE_DIR}/client" "${OUT_DIR}"

echo "[Cel-Tech-Serv ZTE] Cross-publishing CTS.ZeroTrust.Daemon v${VERSION} (win-x64)..."
dotnet publish "${ROOT_DIR}/CTS.ZeroTrust.Daemon/CTS.ZeroTrust.Daemon.csproj" \
    -c Release -r win-x64 --self-contained true \
    -p:PublishSingleFile=true -p:DebugType=embedded \
    -p:Version="${VERSION}" \
    -o "${STAGE_DIR}/daemon"

for dll in wireguard.dll wintun.dll; do
    if [[ -f "${ROOT_DIR}/CTS.ZeroTrust.Daemon/${dll}" ]]; then
        cp -f "${ROOT_DIR}/CTS.ZeroTrust.Daemon/${dll}" "${STAGE_DIR}/daemon/${dll}"
    else
        echo "[Cel-Tech-Serv ZTE] WARNING: ${dll} missing from CTS.ZeroTrust.Daemon/!" >&2
    fi
done

echo "[Cel-Tech-Serv ZTE] Cross-publishing CTS.ZeroTrust.UI v${VERSION} (win-x64)..."
dotnet publish "${ROOT_DIR}/CTS.ZeroTrust.UI/CTS.ZeroTrust.UI.csproj" \
    -c Release -r win-x64 --self-contained true \
    -p:PublishSingleFile=true -p:DebugType=embedded \
    -p:Version="${VERSION}" \
    -o "${STAGE_DIR}/client"

cp "${SCRIPT_DIR}/install-windows.ps1" "${STAGE_DIR}/install-windows.ps1"

if command -v zip >/dev/null 2>&1; then
    (cd "${STAGE_ROOT}" && zip -qr "${ZIP_PATH}" "${PKG_NAME}")
else
    python3 - "${STAGE_ROOT}" "${PKG_NAME}" "${ZIP_PATH}" << 'PYEOF'
import os, sys, zipfile
stage_root, pkg_name, zip_path = sys.argv[1], sys.argv[2], sys.argv[3]
src_dir = os.path.join(stage_root, pkg_name)
with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
    for root, _, files in os.walk(src_dir):
        for f in sorted(files):
            full = os.path.join(root, f)
            zf.write(full, os.path.relpath(full, stage_root))
PYEOF
fi

echo "[Cel-Tech-Serv ZTE] Built ${ZIP_PATH}"
