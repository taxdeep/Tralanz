#!/usr/bin/env python3
"""Phase 0 / L5 read-only production health probe.

Never deploys, never writes files on the remote host, never prints secrets.
Reads DEPLOY_PASS_FILE (default E:/Temp/pass.txt) for SSH authentication only.
"""
import json
import os
import sys
from datetime import datetime, timezone

import paramiko

HOST = os.environ.get("DEPLOY_SSH_HOST", "192.168.2.97")
USER = os.environ.get("DEPLOY_SSH_USER", "lei")
PORT = int(os.environ.get("DEPLOY_SSH_PORT", "22"))
PASS_FILE = os.environ.get("DEPLOY_PASS_FILE", "E:/Temp/pass.txt")

SERVICES = [
    "citus-web.service",
    "citus-accounting-api.service",
    "citus-sysadmin-api.service",
    "citus-sysadmin-web.service",
]
HEALTH_URLS = [
    "http://127.0.0.1:3000/system/health",
    "http://127.0.0.1:5088/health",
    "http://127.0.0.1:5089/health",
    "http://127.0.0.1:3010/sysadmin/system/health",
]

with open(PASS_FILE, "rb") as fh:
    pw = fh.read().decode("utf-8-sig", "replace").strip()
if not pw:
    print("ERROR: empty password file", file=sys.stderr)
    sys.exit(2)

client = paramiko.SSHClient()
client.set_missing_host_key_policy(paramiko.AutoAddPolicy())
client.connect(HOST, port=PORT, username=USER, password=pw, timeout=15,
               allow_agent=False, look_for_keys=False)


def remote(cmd: str, use_sudo: bool = False):
    if use_sudo:
        full = "echo '" + pw.replace("'", "'\\''") + "' | sudo -S -p '' bash -c " + repr(cmd)
    else:
        full = cmd
    _, out, err = client.exec_command(full, timeout=60)
    text = out.read().decode("utf-8", "replace")
    etext = err.read().decode("utf-8", "replace").replace(pw, "<redacted>")
    rc = out.channel.recv_exit_status()
    return rc, text.strip(), etext.strip()


service_cmd = "systemctl is-active " + " ".join(SERVICES)
health_cmd = "\n".join(
    f'printf "%s -> " "{u}"; curl -s -o /dev/null -w "%{{http_code}}\\n" --max-time 10 "{u}"'
    for u in HEALTH_URLS
)
version_cmd = "grep -E '^[[:space:]]*CITUS_APP_VERSION=' /etc/citus/citus.env || true"
db_inventory_cmd = "su - postgres -c 'psql -lqt' | cut -d'|' -f1 | sed 's/^ *//;s/ *$//' | grep -v '^$' || true"

rc_svc, out_svc, err_svc = remote(service_cmd, use_sudo=True)
rc_h, out_h, err_h = remote(health_cmd, use_sudo=False)
rc_v, out_v, err_v = remote(version_cmd, use_sudo=True)
rc_db, out_db, err_db = remote(db_inventory_cmd, use_sudo=True)
client.close()

services = dict(zip(SERVICES, out_svc.splitlines()))
health = {}
for line in out_h.splitlines():
    if " -> " in line:
        u, code = line.rsplit(" -> ", 1)
        health[u] = code.strip()

result = {
    "checked_at_utc": datetime.now(timezone.utc).isoformat(),
    "host": HOST,
    "services": services,
    "health_endpoints": health,
    "deployed_version_line": out_v,
    "database_inventory": [d for d in out_db.splitlines() if d.strip()],
    "read_only": True,
    "errors": [e for e in (err_svc, err_h, err_v, err_db) if e and "password for" not in e.lower()],
}
print(json.dumps(result, indent=2, ensure_ascii=False))

ok = (
    all(v == "active" for v in services.values())
    and len(services) == len(SERVICES)
    and all(v == "200" for v in health.values())
    and len(health) == len(HEALTH_URLS)
)
sys.exit(0 if ok else 1)
