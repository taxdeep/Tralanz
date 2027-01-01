#!/usr/bin/env bash
# Golden-dataset report regression (anti-drift layer 3).
#
#   golden-check.sh <consoleapp-dir>            # compare with golden/expected.txt
#   golden-check.sh <consoleapp-dir> --print    # print the actual output instead
#
# Builds a throwaway database from the production schema (no production
# rows), loads golden/golden-company.sql, runs report-fingerprint --expand
# and integrity-check against it with the given console app, and compares the
# output with golden/expected.txt. Production data is only read for its
# schema and the currency list.
#
# Exit codes: 0 identical, 5 report output differs from expected.txt,
# 1 setup failure. Run as root on the server (it uses the postgres OS user).
#
# When a change is meant to alter golden figures, regenerate expected.txt
# with --print, check every changed line by hand, and commit it together
# with the code change, saying why in the commit message.
set -Eeuo pipefail

HERE=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
ENV_FILE=${CITUS_ENV_FILE:-/etc/citus/citus.env}
DOTNET=${DOTNET:-/usr/local/bin/dotnet}
SOURCE_DB=${GOLDEN_SOURCE_DB:-citus_accounting}
GOLDEN_DB=citus_golden_check
COMPANY=CGOLD01
AS_OF_DATES=(2026-03-31 2026-06-30)

dir=${1:?usage: golden-check.sh <consoleapp-dir> [--print]}
mode=${2:-compare}

env_value() {
  sed -n "s/^$1=//p" "$ENV_FILE" | tail -1 | tr -d '\r' | sed "s/^[\"']//; s/[\"']\$//"
}

as_postgres() { sudo -u postgres "$@"; }

cleanup() { as_postgres dropdb --if-exists "$GOLDEN_DB" >/dev/null 2>&1 || true; }
trap cleanup EXIT

cleanup
as_postgres createdb "$GOLDEN_DB"
as_postgres pg_dump --schema-only "$SOURCE_DB" | as_postgres psql -q -X -v ON_ERROR_STOP=1 -d "$GOLDEN_DB" >/dev/null
as_postgres pg_dump --data-only --table=public.currency_catalog "$SOURCE_DB" | as_postgres psql -q -X -v ON_ERROR_STOP=1 -d "$GOLDEN_DB" >/dev/null
tr -d '\r' < "$HERE/golden/golden-company.sql" | as_postgres psql -q -X -v ON_ERROR_STOP=1 -d "$GOLDEN_DB" >/dev/null
as_postgres psql -q -X -d "$GOLDEN_DB" -c 'analyze' >/dev/null

connection=$(env_value CITUS_ACCOUNTING_DB | sed -E "s/(^|;)[[:space:]]*Database[[:space:]]*=[^;]*/\1Database=$GOLDEN_DB/I")
[[ "$connection" == *"Database=$GOLDEN_DB"* ]] || { echo "golden: could not point the connection string at $GOLDEN_DB" >&2; exit 1; }

run_console() { CITUS_ACCOUNTING_DB="$connection" "$DOTNET" "$dir/Citus.ConsoleApp.dll" "$@"; }

actual=$(mktemp)
{
  for as_of in "${AS_OF_DATES[@]}"; do
    echo "== report-fingerprint as of $as_of"
    run_console report-fingerprint --company "$COMPANY" --as-of "$as_of" --expand
  done
  echo "== integrity-check as of ${AS_OF_DATES[-1]}"
  run_console integrity-check --company "$COMPANY" --as-of "${AS_OF_DATES[-1]}" --samples 50 || true
} | tr -d '\r' > "$actual"

if [[ "$mode" == "--print" ]]; then
  cat "$actual"
  rm -f "$actual"
  exit 0
fi

expected="$HERE/golden/expected.txt"
if diff -u <(grep -v '^#' "$expected" | tr -d '\r') "$actual" > "$actual.diff"; then
  echo "golden: report output matches expected.txt ($(wc -l < "$actual") lines)"
  rm -f "$actual" "$actual.diff"
  exit 0
fi

echo "golden: REPORT OUTPUT DIFFERS from expected.txt (- expected, + actual):"
grep -E '^[-+][^-+]' "$actual.diff" | head -60 || true
rm -f "$actual" "$actual.diff"
exit 5
