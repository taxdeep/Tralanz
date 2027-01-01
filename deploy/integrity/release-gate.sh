#!/usr/bin/env bash
# Report drift gate for releases (anti-drift layer 2).
#
# The deploy runs this twice while the web services are stopped, so no user
# can change data in between:
#
#   release-gate.sh snapshot <consoleapp-dir> <gate-dir> before <yyyy-MM-dd>   # old release
#   ... swap in the new release ...
#   release-gate.sh snapshot <consoleapp-dir> <gate-dir> after  <yyyy-MM-dd>   # new release
#   release-gate.sh compare  <gate-dir>
#
# compare exits 0 when every report figure is identical, 3 when any figure
# changed (the caller rolls back unless ALLOW_REPORT_DRIFT=1 and
# DRIFT_REASON are set), 4 when there is no "before" snapshot to compare
# (first release that ships the fingerprint command).
#
# Both console commands are read-only.
set -Eeuo pipefail

ENV_FILE=${CITUS_ENV_FILE:-/etc/citus/citus.env}
DOTNET=${DOTNET:-/usr/local/bin/dotnet}

# citus.env is written for systemd: connection strings contain ';', which a
# shell `source` would cut. Read the raw value instead.
env_value() {
  sed -n "s/^$1=//p" "$ENV_FILE" | tail -1 | tr -d '\r' | sed "s/^[\"']//; s/[\"']\$//"
}

run_console() {
  local dir=$1; shift
  CITUS_ACCOUNTING_DB="$(env_value CITUS_ACCOUNTING_DB)" "$DOTNET" "$dir/Citus.ConsoleApp.dll" "$@"
}

snapshot() {
  local dir=$1 gate=$2 label=$3 as_of=$4
  mkdir -p "$gate"
  local commands
  commands=$(run_console "$dir" help 2>/dev/null || true)
  if ! grep -q "report-fingerprint" <<<"$commands"; then
    echo "gate: $label release has no report-fingerprint command; snapshot skipped"
    touch "$gate/$label.unavailable"
    return 0
  fi

  run_console "$dir" report-fingerprint --as-of "$as_of" > "$gate/$label.fingerprint.txt"
  echo "gate: $label fingerprint: $(wc -l < "$gate/$label.fingerprint.txt") figures"

  local rc=0
  run_console "$dir" integrity-check --as-of "$as_of" > "$gate/$label.integrity.txt" || rc=$?
  echo "gate: $label integrity: $(tail -1 "$gate/$label.integrity.txt") (exit $rc)"
}

compare() {
  local gate=$1
  if [[ ! -s "$gate/before.fingerprint.txt" ]]; then
    echo "gate: no before snapshot; report drift not checked this time"
    return 4
  fi

  if diff -u "$gate/before.fingerprint.txt" "$gate/after.fingerprint.txt" > "$gate/fingerprint.diff"; then
    echo "gate: report figures identical before and after ($(wc -l < "$gate/after.fingerprint.txt") figures)"
  else
    echo "gate: REPORT FIGURES CHANGED between releases:"
    grep -E '^[-+][^-+]' "$gate/fingerprint.diff" | head -40 || true
    return 3
  fi

  # Same data, so a new integrity error means the checker itself changed.
  if [[ -s "$gate/before.integrity.txt" ]]; then
    local before after
    before=$(grep -c '^  \[error\]' "$gate/before.integrity.txt" || true)
    after=$(grep -c '^  \[error\]' "$gate/after.integrity.txt" || true)
    [[ "$after" -le "$before" ]] || echo "gate: note: integrity error groups $before -> $after (checker changed; review $gate/after.integrity.txt)"
  fi
  return 0
}

case "${1:-}" in
  snapshot) shift; snapshot "$@" ;;
  compare) shift; compare "$@" ;;
  *) echo "usage: $0 snapshot <consoleapp-dir> <gate-dir> <before|after> <yyyy-MM-dd> | compare <gate-dir>" >&2; exit 64 ;;
esac
