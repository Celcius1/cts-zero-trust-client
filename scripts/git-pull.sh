#!/usr/bin/env bash
# ==============================================================================
# CEL-TECH-SERV PTY LTD - SAFE GIT PULL (REBASE + AUTOSTASH) HELPER
# Usage: git-pull.sh
# ==============================================================================
set -euo pipefail

if [[ "${EUID:-$(id -u)}" -eq 0 ]]; then
    echo "[CTS-GIT] ERROR: Do not run git-pull.sh with sudo (keeps files owned by your user)." >&2
    exit 1
fi

if ! REPO_ROOT="$(git rev-parse --show-toplevel 2>/dev/null)"; then
    echo "[CTS-GIT] ERROR: Current directory is not inside a Git repository." >&2
    exit 1
fi
cd "${REPO_ROOT}"

CURRENT_USER="$(id -un)"
if [[ -n "$(find .git -not -user "${CURRENT_USER}" -print -quit 2>/dev/null || true)" ]]; then
    echo "[CTS-GIT] Fixing root-owned metadata inside .git/..."
    sudo chown -R "${CURRENT_USER}:$(id -gn)" .git
fi

BRANCH="$(git symbolic-ref --short HEAD 2>/dev/null || echo "main")"
BEFORE_HEAD="$(git rev-parse HEAD 2>/dev/null || echo "")"

echo "[CTS-GIT] Pulling origin/${BRANCH} into $(basename "${REPO_ROOT}") (--rebase --autostash)..."
git pull --rebase --autostash origin "${BRANCH}"

AFTER_HEAD="$(git rev-parse HEAD 2>/dev/null || echo "")"
if [[ -n "${BEFORE_HEAD}" && "${BEFORE_HEAD}" != "${AFTER_HEAD}" ]]; then
    echo "--- Newly Pulled Commits ---"
    git log --oneline "${BEFORE_HEAD}..${AFTER_HEAD}"
    echo "----------------------------"
else
    echo "[CTS-GIT] Already up to date at $(git rev-parse --short HEAD)."
fi
