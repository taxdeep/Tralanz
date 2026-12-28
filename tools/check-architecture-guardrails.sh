#!/usr/bin/env bash
# -----------------------------------------------------------------------------
# Phase 0 / Guardrails G1-G6 (read-only architecture check).
#
#   G1  Dependency direction: Engines !-> Modules/UI; Modules(non-Blazor) !-> UI
#   G2  Unique posting entry: no new direct INSERT/UPDATE/DELETE on
#       journal_entries / ledger_entries outside the registered baseline
#   G3  Schema evolution: inline "alter table" in *Repository.cs/*Store.cs
#       must not exceed ALTER_TABLE_BASELINE=171 (mirrors pre-push hook,
#       formally re-baselined at Phase 0 closeout)
#   G4  Migration filename: deploy/migrations/YYYY-MM-DD-*.sql
#   G5  Naming whitelist: approved roots or registered legacy roots only
#   G6  Version consistency: VERSION == InformationalVersion (delegated)
#
# Baseline exceptions are registered explicitly; the script fails on NEW
# violations. Pass --strict to fail on any baseline exception too (for future
# cleanup batches). No files are modified by this script.
# -----------------------------------------------------------------------------
set -Eeuo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="${CITUS_REPO_ROOT:-$(cd -- "${SCRIPT_DIR}/.." && pwd)}"
STRICT=0
[[ "${1:-}" == "--strict" ]] && STRICT=1

python - "${REPO_ROOT}" "${STRICT}" <<'PY'
import glob, os, re, sys

root, strict = sys.argv[1], int(sys.argv[2])
src = os.path.join(root, "backend", "src")
rel = lambda p: os.path.relpath(p, src).replace("\\", "/")

def csproj_refs(path):
    text = open(path, encoding="utf-8", errors="ignore").read()
    return [m.replace("\\", "/") for m in re.findall(r'<ProjectReference\s+Include="([^"]+)"', text)]

projects = sorted(glob.glob(os.path.join(src, "**", "*.csproj"), recursive=True))
failures = []

# ---- G1: dependency direction ----------------------------------------------
g1_new = []
ui_projects = ("Citus.Business.Blazor", "Citus.Ui.Shared", "Citus.SysAdmin.Blazor")
for p in projects:
    r = rel(p)
    is_engine = r.startswith("Engines/")
    is_module = r.startswith("Modules/")
    is_module_blazor = is_module and re.search(r"\.Blazor\.csproj$", r)
    for ref in csproj_refs(p):
        bad = False
        if is_engine and ("/Modules/" in ref or any(u in ref for u in ui_projects)):
            bad = True
        elif is_module and not is_module_blazor and any(u in ref for u in ui_projects):
            bad = True
        elif is_module_blazor and any(u in ref for u in ui_projects if u != "Citus.Ui.Shared"):
            bad = True
        if bad:
            g1_new.append((r, ref))
if g1_new:
    failures.append("G1")
print(f"G1 dependency direction: violations={len(g1_new)}")
print("  allowed baseline exception: Modules/*/*.Blazor.csproj -> Citus.Ui.Shared (UI atoms/icons only)")
for a, b in g1_new:
    print(f"  VIOLATION: {a} -> {b}")

# ---- G2: unique posting entry ----------------------------------------------
G2_BASELINE = {
    "Infrastructure/PostgreSQL/AP/Expenses/PostgreSqlExpenseStore.cs": 2,
    "Infrastructure/PostgreSQL/Banking/PostgreSqlBankReconciliationStore.cs": 6,
    "Infrastructure/PostgreSQL/GL/PostgreSqlJournalEntryLifecycleStore.cs": 3,
    "Infrastructure/PostgreSQL/GL/PostgreSqlJournalEntryPostingStore.cs": 2,
}
g2_hits = {}
g2_new = []
pattern = re.compile(r"\b(?:insert\s+into|update|delete\s+from)\s+(?:journal_entries|ledger_entries)\b", re.I)
for p in glob.glob(os.path.join(src, "**", "*.cs"), recursive=True):
    r = rel(p)
    if not re.search(r"(?:Repository|Store|Service)\.cs$", r):
        continue
    text = open(p, encoding="utf-8", errors="ignore").read()
    hits = len(pattern.findall(text))
    if hits:
        g2_hits[r] = hits
        if G2_BASELINE.get(r, 0) != hits:
            g2_new.append((r, hits, G2_BASELINE.get(r, 0)))
print(f"G2 unique posting entry: baseline_hits={sum(G2_BASELINE.values())} current_hits={sum(g2_hits.values())} new_or_changed={len(g2_new)}")
for r in sorted(G2_BASELINE):
    print(f"  baseline {G2_BASELINE[r]:2d}  {r}")
for r, h, b in g2_new:
    print(f"  VIOLATION: {r} hits={h} baseline={b}")
    failures.append("G2")

# ---- G3: inline ALTER -------------------------------------------------------
# Exact pre-push semantics: case-sensitive lines containing "alter table" in
# *Repository.cs / *Store.cs. At Phase 0 closeout the pre-push baseline was
# formally ratcheted 168 -> 171 to absorb the net +3 pre-existing runtime
# bootstrap lines accumulated since 5f37d580:
#   +6  Citus.Platform.Infrastructure/Persistence/PostgresPlatformFirstCompanyProvisioningRepository.cs (29 -> 35)
#   +2  Citus.Platform.Infrastructure/Persistence/PostgresSysAdminAuthRepository.cs (1 -> 3)
#   -5  Infrastructure/PostgreSQL/UnitySearch/PostgreSqlUnitySearchProjectionStore.cs (5 -> 0)
# New inline ALTERs beyond 171 remain blocked.
ALTER_TABLE_BASELINE = 171
alter_actual = 0
for p in glob.glob(os.path.join(src, "**", "*.cs"), recursive=True):
    r = rel(p)
    if r.endswith("Repository.cs") or r.endswith("Store.cs"):
        alter_actual += sum(1 for line in open(p, encoding="utf-8", errors="ignore") if "alter table" in line)
print(f"G3 inline ALTER: current={alter_actual} baseline={ALTER_TABLE_BASELINE}")
if alter_actual > ALTER_TABLE_BASELINE:
    failures.append("G3")

# ---- G4: migration filename -------------------------------------------------
migrations = sorted(glob.glob(os.path.join(root, "deploy", "migrations", "*.sql")))
g4_bad = [os.path.basename(m) for m in migrations if not re.match(r"^\d{4}-\d{2}-\d{2}-.+\.sql$", os.path.basename(m))]
print(f"G4 migration filename: checked={len(migrations)} nonconforming={len(g4_bad)}")
for name in g4_bad:
    print(f"  VIOLATION: {name}")
if g4_bad:
    failures.append("G4")

# ---- G5: naming whitelist ---------------------------------------------------
APPROVED_CATEGORIES = {"Web", "SysAdmin", "DbMigrator", "SharedKernel", "Modules", "Engines", "Infrastructure", "Connectors", "Tests"}
LEGACY_ROOTS = {
    "Citus.Accounting.Api", "Citus.Accounting.Application", "Citus.Accounting.Domain",
    "Citus.Accounting.Infrastructure", "Citus.Business.Blazor", "Citus.ConsoleApp",
    "Citus.Gateway", "Citus.Platform.Core", "Citus.Platform.Infrastructure",
    "Citus.SysAdmin.Api", "Citus.SysAdmin.Blazor", "Citus.Ui.Shared",
}
g5_unknown = []
legacy_used = set()
for p in projects:
    top = rel(p).split("/")[0]
    if top in APPROVED_CATEGORIES:
        continue
    if top in LEGACY_ROOTS:
        legacy_used.add(top)
        continue
    g5_unknown.append(rel(p))
print(f"G5 naming whitelist: projects={len(projects)} approved={len(projects)-len(legacy_used)-len(g5_unknown)} legacy_roots={len(legacy_used)}/12 unknown_roots={len(g5_unknown)}")
for u in g5_unknown:
    print(f"  VIOLATION: {u}")
if g5_unknown:
    failures.append("G5")

if strict and (g1_new or g2_hits or alter_actual > 0):
    failures.append("STRICT")

print(f"RESULT: {'FAIL' if failures else 'PASS'} (failed guards: {','.join(failures) or 'none'})")
sys.exit(1 if failures else 0)
PY

echo "=== G6 version consistency ==="
CITUS_REPO_ROOT="${REPO_ROOT}" bash "${REPO_ROOT}/tools/check-version-consistency.sh" || {
  echo "RESULT: FAIL (G6)"
  exit 1
}
echo "RESULT: PASS (G1-G6)"
