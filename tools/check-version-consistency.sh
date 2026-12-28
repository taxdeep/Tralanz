#!/usr/bin/env bash
# -----------------------------------------------------------------------------
# Phase 0 / Guardrail G6: version consistency check (read-only).
#
# Verifies:
#   VERSION == <InformationalVersion> in backend/Directory.Build.props
#   optionally CITUS_APP_VERSION in a deployment env file (--deploy-env PATH)
#
# Usage:
#   bash tools/check-version-consistency.sh
#   bash tools/check-version-consistency.sh --deploy-env /etc/citus/citus.env
#
# CITUS_SKIP_VERSION_HOOK=1 skips the automatic pre-push bump, but never skips
# this manual check — run it explicitly before any deployment or sign-off.
# -----------------------------------------------------------------------------
set -Eeuo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="${CITUS_REPO_ROOT:-$(cd -- "${SCRIPT_DIR}/.." && pwd)}"
VERSION_FILE="${REPO_ROOT}/VERSION"
BUILD_PROPS_FILE="${REPO_ROOT}/backend/Directory.Build.props"

trim() {
  local raw="$1"
  raw="${raw%$'\r'}"
  raw="${raw#"${raw%%[![:space:]]*}"}"
  raw="${raw%"${raw##*[![:space:]]}"}"
  printf '%s' "${raw}"
}

read_version_file() {
  [[ -f "${VERSION_FILE}" ]] || { echo "G6 FAIL: missing ${VERSION_FILE}" >&2; exit 1; }
  trim "$(head -n 1 "${VERSION_FILE}")"
}

read_informational_version() {
  [[ -f "${BUILD_PROPS_FILE}" ]] || { echo "G6 FAIL: missing ${BUILD_PROPS_FILE}" >&2; exit 1; }
  local raw
  raw="$(grep -oE '<InformationalVersion>[^<]+</InformationalVersion>' "${BUILD_PROPS_FILE}" | head -n 1 || true)"
  raw="${raw#<InformationalVersion>}"
  raw="${raw%</InformationalVersion>}"
  trim "${raw}"
}

version_version="$(read_version_file)"
info_version="$(read_informational_version)"

if [[ -z "${info_version}" ]]; then
  echo "G6 FAIL: no <InformationalVersion> found in ${BUILD_PROPS_FILE}" >&2
  exit 1
fi

if [[ "${version_version}" != "${info_version}" ]]; then
  cat <<EOF >&2

  ✗ G6 version consistency check blocked:
    VERSION                       : ${version_version}
    InformationalVersion          : ${info_version}

  Align both to the same X.XX.XX.YY value before pushing or deploying.
  (deploy/git-hooks/bump-version.sh updates both together from VERSION.)

EOF
  exit 1
fi

deploy_env=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --deploy-env)
      deploy_env="${2:-}"
      shift 2
      ;;
    *)
      echo "G6 FAIL: unknown argument '$1'" >&2
      exit 1
      ;;
  esac
done

if [[ -n "${deploy_env}" ]]; then
  [[ -f "${deploy_env}" ]] || { echo "G6 FAIL: missing deploy env file ${deploy_env}" >&2; exit 1; }
  deployed_version="$(trim "$(grep -E '^[[:space:]]*CITUS_APP_VERSION=' "${deploy_env}" | head -n 1 | cut -d= -f2- || true)")"
  deployed_version="${deployed_version%\"}"
  deployed_version="${deployed_version#\"}"
  deployed_version="${deployed_version%\'}"
  deployed_version="${deployed_version#\'}"
  if [[ "${deployed_version}" != "${version_version}" ]]; then
    echo "G6 FAIL: deployed CITUS_APP_VERSION=${deployed_version:-<unset>} != VERSION=${version_version} (${deploy_env})" >&2
    exit 1
  fi
  echo "G6 OK: VERSION = InformationalVersion = CITUS_APP_VERSION = ${version_version}"
else
  echo "G6 OK: VERSION = InformationalVersion = ${version_version}"
fi
