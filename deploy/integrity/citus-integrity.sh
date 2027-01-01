#!/usr/bin/env bash
# Daily ledger integrity check (anti-drift layer 1). Run by citus-integrity.timer.
# Writes the full report to $OUT_DIR/integrity-<date>.txt, keeps 30 days and
# points latest.txt at the newest run. Exit 2 (logged by systemd) when any
# error-level issue is found; warnings alone exit 0.
set -Euo pipefail

OUT_DIR=${CITUS_INTEGRITY_DIR:-/var/log/citus/integrity}
CONSOLE=${CITUS_CONSOLE_DIR:-/opt/citus/publish/consoleapp}
DOTNET=${DOTNET:-/usr/local/bin/dotnet}
KEEP_DAYS=${CITUS_INTEGRITY_KEEP_DAYS:-30}

mkdir -p "$OUT_DIR"
out="$OUT_DIR/integrity-$(date +%Y%m%d).txt"

# CITUS_ACCOUNTING_DB comes from the unit's EnvironmentFile.
"$DOTNET" "$CONSOLE/Citus.ConsoleApp.dll" integrity-check > "$out" 2>&1
rc=$?

ln -sfn "$out" "$OUT_DIR/latest.txt"
find "$OUT_DIR" -name 'integrity-*.txt' -mtime +"$KEEP_DAYS" -delete
tail -1 "$out"
exit "$rc"
