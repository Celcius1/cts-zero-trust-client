#!/usr/bin/env bash
# ==============================================================================
# CEL-TECH-SERV PTY LTD - SAFE GIT STAGE, SECRET-CHECK, COMMIT & PUSH HELPER
# Usage: git-push.sh "Commit message"   (or run git-push.sh for interactive prompt)
# ==============================================================================
set -euo pipefail

if [[ "${EUID:-$(id -u)}" -eq 0 ]]; then
    echo "[CTS-GIT] ERROR: Do not run git-push.sh with sudo (SSH keys belong to your user)." >&2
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

if ! REMOTE_URL="$(git remote get-url origin 2>/dev/null)"; then
    echo "[CTS-GIT] ERROR: No 'origin' remote configured for $(basename "${REPO_ROOT}")." >&2
    echo "          Add one first: git remote add origin git@github.com:Celcius1/<RepoName>.git" >&2
    exit 1
fi

BRANCH="$(git symbolic-ref --short HEAD 2>/dev/null || echo "main")"
echo "=========================================================================="
echo " Repo   : $(basename "${REPO_ROOT}") (${REPO_ROOT})"
echo " Branch : ${BRANCH} -> ${REMOTE_URL}"
echo "=========================================================================="

git add -A

# Pre-commit Secret & Large-Binary Safety Net (--diff-filter=d skips staged deletions)
FORBIDDEN=()
OVERSIZED=()
while IFS= read -r -d '' f; do
    case "${f}" in
        *.env.example|*.env.sample|*.env.template)
            ;;
        .env|*/.env|.env.*|*/.env.*|\
        *.cai|*.enc|*.pfx|*.p12|*.key|*.pem|\
        *privatekey*|*presharedkey*|*authority_ed25519.sec|\
        wg0.conf|*/wg0.conf|peer*.conf|*/peer*.conf|\
        installer/staging/*|installer/Output/*|*.tar.gz)
            FORBIDDEN+=("${f}")
            ;;
    esac

    FSIZE="$(git cat-file -s ":${f}" 2>/dev/null || echo 0)"
    if (( FSIZE > 26214400 )); then
        OVERSIZED+=("${f} ($(( FSIZE / 1048576 )) MiB)")
        git reset -q HEAD -- "${f}" || true
    fi
done < <(git diff --cached --diff-filter=d --name-only -z)

if (( ${#FORBIDDEN[@]} > 0 )); then
    for bad in "${FORBIDDEN[@]}"; do
        git reset -q HEAD -- "${bad}" || true
    done
    echo "[CTS-GIT] ABORTED: Unstaged secret or build-artifact file(s):" >&2
    printf '  - %s\n' "${FORBIDDEN[@]}" >&2
    echo "Add them to .gitignore before pushing." >&2
    exit 2
fi

if (( ${#OVERSIZED[@]} > 0 )); then
    echo "[CTS-GIT] ABORTED: Unstaged file(s) larger than 25 MiB:" >&2
    printf '  - %s\n' "${OVERSIZED[@]}" >&2
    echo "Add build output folders to .gitignore before pushing." >&2
    exit 2
fi

if git diff --cached --quiet; then
    echo "[CTS-GIT] No new file changes to commit."
else
    echo "--- Staged Changes ---"
    git status -s
    echo "----------------------"

    MSG="${*:-}"
    if [[ -z "${MSG}" ]]; then
        read -r -p "Enter commit message: " MSG
    fi
    if [[ -z "${MSG}" ]]; then
        echo "[CTS-GIT] Aborted (empty commit message)." >&2
        exit 1
    fi

    git commit -m "${MSG}"
fi

if git rev-parse --abbrev-ref --symbolic-full-name "@{u}" >/dev/null 2>&1; then
    echo "[CTS-GIT] Rebasing onto latest origin/${BRANCH}..."
    git pull --rebase origin "${BRANCH}"
fi

echo "[CTS-GIT] Pushing ${BRANCH} to origin..."
git push -u origin "${BRANCH}"
echo "[CTS-GIT] Push complete ($(git rev-parse --short HEAD))."
